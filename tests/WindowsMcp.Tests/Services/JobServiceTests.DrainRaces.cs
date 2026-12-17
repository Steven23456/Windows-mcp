using System.Diagnostics;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 review round 1 (P1-R1) for <see cref="JobService"/>: <c>job cancel</c>, the backstop and
/// shutdown firing AFTER the job's script exited on its own, while its monitor is in the 2 s drain.
/// The final state is decided by the state machine: exited on its own -> completed / failed by exit
/// code, the child detached and counted; otherwise the termination reason. Never a mixture
/// (cancel says true but the child is reported as left running; children dead but counted as left).
/// Cheap drain-holder (cmd.exe + a ping holding the pipes) through the <c>Launcher</c> seam; every
/// process is tracked by PID plus creation time and killed in teardown. Nothing injects input.
/// </summary>
public sealed partial class JobServiceTests
{
    private static readonly TimeSpan DrainRowLimit = TimeSpan.FromSeconds(30);

    /// <summary>The backstop of the backstop row: the drain-holder's cmd exits ~1 s after launch, the drain runs to ~3 s.</summary>
    private static readonly TimeSpan DrainRowBackstop = TimeSpan.FromSeconds(2);

    /// <summary>The finished-on-its-own shape: completed (exit 0) or failed (non-zero), the child counted and alive.</summary>
    private static async Task ShouldHaveFinishedOnItsOwnAsync(JobInfo status, int exitCode, ProcessIdentity child, string firedDuringTheDrain)
    {
        status.State.Should().Be(exitCode == 0 ? "completed" : "failed",
            "the script exited {0} on its own before the {1} fired; the {1} does not rewrite that", exitCode, firedDuringTheDrain);
        status.ExitCode.Should().Be(exitCode, "the script's own exit code ({0})", firedDuringTheDrain);
        status.ChildrenLeftRunning.Should().Be(1,
            "decision 1: the child the script left running is detached and counted, not killed by the {0}", firedDuringTheDrain);
        status.OutputIncomplete.Should().BeTrue("the child still held the pipe when the grace ran out - it was not killed");
        await Task.Delay(500);
        child.IsAlive().Should().BeTrue("the {0} firing after a normal exit kills nothing", firedDuringTheDrain);
    }

    /// <summary>
    /// Review row 4: shutdown during the drain after a normal exit. Before: Dispose saw the job still
    /// "running", recorded cancelled and terminated the job - killing the child. Now: the state is the
    /// script's own (completed, or failed for exit 3 - never cancelled) and the child lives.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Dispose_during_the_drain_after_a_normal_exit_leaves_the_child_and_the_state_alone(int exitCode)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30, exitCode: exitCode));
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        try
        {
            var info = await svc.StartAsync("'the Launcher runs the drain-holder'");
            var monitor = svc.WhenCompleted(info.Id)!;
            var (_, child, _) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
            monitor.IsCompleted.Should().BeFalse("precondition: the job's monitor is in its drain (the child holds the pipe)");

            svc.Dispose();
            (await CompletesWithin(monitor, DrainRowLimit)).Should().BeTrue("the monitor finishes");

            var status = svc.GetStatus(info.Id)!;
            status.State.Should().NotBe("cancelled", "shutdown did not end this job; its script had already exited");
            await ShouldHaveFinishedOnItsOwnAsync(status, exitCode, child, "shutdown");
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>
    /// Review row 5: the backstop fires during the drain after a normal exit. Before: KillJob recorded
    /// timedOut... and the state became timedOut with the child dead. Now: completed, exit 0, child alive.
    /// </summary>
    [Fact]
    public async Task Backstop_firing_during_the_drain_after_a_normal_exit_changes_nothing()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        TimeSpan? backstopStartedAt = null;
        using var svc = Jobs(backstop: DrainRowBackstop);
        svc.Launcher = launches.Launch;
        // The backstop's CancellationTokenSource is created right after this seam returns.
        svc.AfterLaunch = _ => { backstopStartedAt = launches.Clock.Elapsed; return Task.CompletedTask; };

        var info = await svc.StartAsync("'the Launcher runs the drain-holder'");
        var monitor = svc.WhenCompleted(info.Id)!;
        var finishedAt = monitor.ContinueWith(_ => launches.Clock.Elapsed, TaskContinuationOptions.ExecuteSynchronously);
        var (_, child, parentExitedAt) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
        (await CompletesWithin(monitor, DrainRowLimit)).Should().BeTrue("the monitor finishes");

        var firedAt = backstopStartedAt!.Value + DrainRowBackstop;
        parentExitedAt.Should().BeLessThan(firedAt, "precondition: the script exited on its own before the backstop fired");
        (await finishedAt).Should().BeGreaterThan(firedAt, "precondition: the backstop fired while the monitor was still draining");

        await ShouldHaveFinishedOnItsOwnAsync(svc.GetStatus(info.Id)!, 0, child, "backstop");
    }

    /// <summary>
    /// Review row 6: <c>job cancel</c> during the drain after a normal exit returns false - there is no
    /// running script to cancel - kills nothing, and the job finishes completed with the child counted.
    /// </summary>
    [Fact]
    public async Task Cancel_during_the_drain_after_a_normal_exit_returns_false_and_kills_nothing()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        using var svc = Jobs();
        svc.Launcher = launches.Launch;

        var info = await svc.StartAsync("'the Launcher runs the drain-holder'");
        var monitor = svc.WhenCompleted(info.Id)!;
        var (_, child, _) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
        monitor.IsCompleted.Should().BeFalse("precondition: the job's monitor is in its drain");

        svc.Cancel(info.Id).Should().BeFalse("the script already exited on its own; Cancel terminates only a Running script");
        (await CompletesWithin(monitor, DrainRowLimit)).Should().BeTrue("the monitor finishes");

        var status = svc.GetStatus(info.Id)!;
        status.State.Should().NotBe("cancelled");
        await ShouldHaveFinishedOnItsOwnAsync(status, 0, child, "cancel");
    }

    /// <summary>
    /// Review row 6, the race: Cancel at several moments around the script's own exit (the drain-holder's
    /// cmd exits ~1 s after launch). Whichever side of the exit it lands on, the outcome is one of two
    /// consistent shapes, never a mixture:
    /// Cancel true  -> cancelled, ChildrenLeftRunning 0, every child dead;
    /// Cancel false -> completed, exit 0, ChildrenLeftRunning 1, the child alive.
    /// </summary>
    [Theory]
    [InlineData(950)]
    [InlineData(1000)]
    [InlineData(1030)]
    [InlineData(1060)]
    [InlineData(1100)]
    [InlineData(1250)]
    public async Task Cancel_around_the_scripts_own_exit_is_never_a_mixture(int cancelAfterLaunchMs)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        var launchedAt = TimeSpan.Zero;
        using var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.AfterLaunch = _ => { launchedAt = launches.Clock.Elapsed; return Task.CompletedTask; };

        var info = await svc.StartAsync("'the Launcher runs the drain-holder'");
        var parent = await launches.FirstAsync(DrainRowLimit);
        var wait = launchedAt + TimeSpan.FromMilliseconds(cancelAfterLaunchMs) - launches.Clock.Elapsed;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        var cancelled = svc.Cancel(info.Id);
        (await CompletesWithin(svc.WhenCompleted(info.Id)!, DrainRowLimit)).Should().BeTrue("the monitor finishes");

        var status = svc.GetStatus(info.Id)!;
        var children = ProcessIdentity.ChildrenOf(parent);
        reaper.Track(children);
        var because = $"Cancel at +{cancelAfterLaunchMs} ms returned {cancelled}; state {status.State}, exit {status.ExitCode}, " +
                      $"childrenLeftRunning {status.ChildrenLeftRunning}, live children {children.Count}";

        if (cancelled)
        {
            status.State.Should().Be("cancelled", because);
            status.ChildrenLeftRunning.Should().Be(0, because);
            foreach (var child in children)
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("a cancel that reported true killed every member; " + because);
        }
        else
        {
            status.State.Should().Be("completed", because);
            status.ExitCode.Should().Be(0, because);
            status.ChildrenLeftRunning.Should().Be(1, because);
            children.Should().ContainSingle(because).Which.IsAlive().Should().BeTrue(because);
        }
    }

    /// <summary>
    /// Decision: the detach happens when the job's script is seen to exit on its own, BEFORE the 2 s
    /// drain, so a hard server death during the drain cannot kill (KILL_ON_JOB_CLOSE) the child the
    /// job then reports as left running. During the drain the job's handle is already closed.
    /// </summary>
    [Fact]
    public async Task Job_detaches_before_the_drain()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        ProcessJob? job = null;
        using var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.JobFactory = () => job = ProcessJob.Create();

        var info = await svc.StartAsync("'the Launcher runs the drain-holder'");
        var monitor = svc.WhenCompleted(info.Id)!;
        var (_, child, _) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
        await Task.Delay(300);

        monitor.IsCompleted.Should().BeFalse("precondition: the monitor is still in its 2 s drain");
        job.Should().NotBeNull("precondition: the job object came through the JobFactory seam");
        child.IsAlive().Should().BeTrue("precondition: the child is running");
        job!.ActiveProcesses.Should().Be(0,
            "the job was detached (flag cleared, handle closed) when the script exited, before the drain; "
            + "an attached job would still show the live child as a member");

        (await CompletesWithin(monitor, DrainRowLimit)).Should().BeTrue();
        await ShouldHaveFinishedOnItsOwnAsync(svc.GetStatus(info.Id)!, 0, child, "nothing");
    }
}
