using System.ComponentModel;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 review round 2 (P1-R2) for <see cref="JobService"/>.
/// <para>
/// N1: a child the job's script left running that inherited stdout or stderr and keeps writing must
/// not freeze once the job is finished: the pumps discard to end of stream after the drain gives up
/// (see <c>OutputPumpTests</c>). Cheap <see cref="ChattyChild"/> through the <c>Launcher</c> seam.
/// </para>
/// <para>
/// N2: the backstop is registered BEFORE the job becomes visible. The monitor starts under the
/// registration lock, so it can finish (and dispose the backstop's CancellationTokenSource) before
/// StartAsync's later <c>backstopCts.Token.Register</c>, which then threw ObjectDisposedException.
/// The <c>AfterRegister</c> seam, awaited right after the registration lock, holds StartAsync there.
/// </para>
/// Every process is tracked by PID plus creation time and killed in teardown; every temp file is
/// deleted. Nothing injects input.
/// </summary>
public sealed partial class JobServiceTests
{
    private static readonly TimeSpan ChattyLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// N1 for jobs: the job's script exits on its own leaving a chatty child that holds stdout (or
    /// stderr). The job finishes <c>completed</c> with <c>OutputIncomplete:true</c> and
    /// <c>ChildrenLeftRunning:1</c> (0 in tree-kill mode, through the <c>JobFactory</c> seam throwing),
    /// and the child keeps writing for 3 s across a GC with finalizers - the job is still retained,
    /// as in the review's repro - and is alive at the end.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Chatty_child_left_running_by_a_completed_job_keeps_writing(bool toStderr, bool treeKill)
    {
        using var chatty = new ChattyChild(toStderr);
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, chatty.NormalExitArgs());
        using var svc = Jobs();
        svc.Launcher = launches.Launch;
        if (treeKill) svc.JobFactory = () => throw new Win32Exception(NonExitWin32Error);

        var info = await svc.StartAsync("'the Launcher runs the chatty child'");
        var child = reaper.Track(await chatty.FindAsync(ChattyLimit));
        (await CompletesWithin(svc.WhenCompleted(info.Id)!, ChattyLimit)).Should().BeTrue("the monitor finishes within its 2 s drain");

        var status = svc.GetStatus(info.Id)!;
        status.ProcessOwnership.Should().Be(treeKill ? "treeKill" : null, "precondition: the ownership mode");
        status.State.Should().Be("completed", "the script exited 0 on its own");
        status.OutputIncomplete.Should().BeTrue("the chatty child still held the {0} pipe when the grace ran out", toStderr ? "stderr" : "stdout");
        status.ChildrenLeftRunning.Should().Be(treeKill ? 0 : 1,
            treeKill ? "tree-kill mode counts nothing (N4)" : "decision 1: the chatty child is detached and counted");
        var output = svc.GetOutput(info.Id)!;
        (toStderr ? output.Stderr : output.Stdout).Should().Contain(ChattyChild.LineMarker,
            "precondition: the child wrote to {0}", toStderr ? "stderr" : "stdout");

        await chatty.ShouldKeepWritingAsync(child, "the job completed");
        svc.GetStatus(info.Id).Should().NotBeNull("the finished job is still retained, as in the review's repro");

        // GREEN: the pump keeps reading, but in discard mode - a finished job's output is what it was
        // when the job finished, though the child wrote megabytes since (review F8b at job level).
        var later = svc.GetOutput(info.Id)!;
        later.Stdout.Should().Be(output.Stdout, "a finished job's stdout does not grow while the child left running writes on");
        later.Stderr.Should().Be(output.Stderr, "a finished job's stderr does not grow while the child left running writes on");
        later.StdoutTrimmedChars.Should().Be(output.StdoutTrimmedChars, "discarded chars are not appended, so none are trimmed");
        later.StderrTrimmedChars.Should().Be(output.StderrTrimmedChars, "discarded chars are not appended, so none are trimmed");
    }

    /// <summary>
    /// N2: the monitor finishes - and disposes the job's backstop CancellationTokenSource - while
    /// StartAsync is held right after the registration lock (<c>AfterRegister</c>). StartAsync must
    /// still return the JobInfo: the backstop was registered before the job became visible, so there is
    /// no later <c>Token.Register</c> on a disposed source to throw ObjectDisposedException.
    /// </summary>
    [Fact]
    public async Task Start_returns_the_job_when_its_monitor_finishes_right_after_registration()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.ExitsAtOnce(reaper);
        using var svc = Jobs();
        svc.Launcher = launches.Launch;
        int hookCalls = 0;
        bool monitorFinishedInHook = false;
        svc.AfterRegister = async id =>
        {
            Interlocked.Increment(ref hookCalls);
            var monitor = svc.WhenCompleted(id);
            if (monitor is null) return; // not registered: the assertions below report it
            monitorFinishedInHook = await CompletesWithin(monitor, SeamBudget);
        };

        JobInfo? info = null;
        var thrown = await Record.ExceptionAsync(async () => info = await svc.StartAsync("'the Launcher exits at once'"));

        hookCalls.Should().Be(1, "StartAsync must await the AfterRegister seam once, right after the registration lock (P1-R2 N2)");
        monitorFinishedInHook.Should().BeTrue("precondition: the job was visible to WhenCompleted and its monitor finished inside the seam");
        thrown.Should().BeNull(
            "N2: the monitor finishing first (and disposing the backstop) must not make StartAsync throw; got {0}", thrown);
        info.Should().NotBeNull();
        info!.Id.Should().StartWith("j");
        svc.GetStatus(info.Id)!.State.Should().Be("completed", "the job ran and exited 0 on its own");
    }

    /// <summary>
    /// N2, GREEN: the JobInfo StartAsync returns is the snapshot taken under the registration lock -
    /// the job as it was registered: <c>running</c>, no exit code, no end time - even when the monitor
    /// has finished (and written the final state under the same lock) before StartAsync returns. The
    /// start contract is already pinned as "running" (<c>StartAsync_echo_job_completes_with_captured_stdout</c>); this is the
    /// one place it can break. A snapshot taken after the seam reads the finished job instead.
    /// </summary>
    [Fact]
    public async Task Start_returns_the_registration_snapshot_when_its_monitor_finishes_first()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.ExitsAtOnce(reaper);
        using var svc = Jobs();
        svc.Launcher = launches.Launch;
        bool monitorFinishedInHook = false;
        svc.AfterRegister = async id =>
        {
            var monitor = svc.WhenCompleted(id);
            if (monitor is null) return;
            monitorFinishedInHook = await CompletesWithin(monitor, SeamBudget);
        };

        var info = await svc.StartAsync("'the Launcher exits at once'");

        monitorFinishedInHook.Should().BeTrue("precondition: the monitor wrote the final state inside the seam");
        svc.GetStatus(info.Id)!.State.Should().Be("completed", "precondition: the job had finished before StartAsync returned");
        info.State.Should().Be("running", "StartAsync returns the job as registered, snapshotted under the registration lock");
        info.ExitCode.Should().BeNull("the registration snapshot predates the exit");
        info.EndedAtUtc.Should().BeNull("the registration snapshot predates the end");
    }

    /// <summary>
    /// N2, the other half: moving the backstop registration must not lose it. A job still running
    /// after StartAsync returned (held at <c>AfterRegister</c> first) is ended by a short backstop:
    /// the state becomes <c>timedOut</c>.
    /// </summary>
    [Fact]
    public async Task Start_arms_the_backstop_of_a_job_that_is_still_running()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        using var svc = Jobs(backstop: TimeSpan.FromSeconds(2));
        svc.Launcher = launches.Launch;
        int hookCalls = 0;
        svc.AfterRegister = _ => { Interlocked.Increment(ref hookCalls); return Task.CompletedTask; };

        var info = await svc.StartAsync("'the Launcher runs a 60 s ping tree'");
        var parent = await launches.FirstAsync(LaunchBudget);
        reaper.Track(await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10)));

        hookCalls.Should().Be(1, "StartAsync must await the AfterRegister seam once (P1-R2 N2)");
        (await CompletesWithin(svc.WhenCompleted(info.Id)!, ChattyLimit)).Should().BeTrue(
            "the 2 s backstop ends a 60 s job; a backstop that was never registered leaves it running");
        svc.GetStatus(info.Id)!.State.Should().Be("timedOut", "the backstop, and nothing else, ended the job");
        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the backstop kills what the job owns");
    }
}
