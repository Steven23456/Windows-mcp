using System.Diagnostics;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 review round 1 (P1-R1) for <see cref="PowerShellService"/>: a kill source - the caller's
/// clock, the backstop, the caller's token, shutdown - that fires AFTER the script has exited on its
/// own, while the call is in its 2 s drain. Decision 1 says what the script left running is left
/// running; the call returns the normal completed result. The rows use the cheap drain-holder
/// (cmd.exe + a ping that holds the pipes) through the <c>Launcher</c> seam, so the drain lasts its
/// full grace and the window is hit deterministically; the clock rows stamp the clock's start with
/// <c>AfterGate</c> and check the timing preconditions they rely on. Every process is tracked by
/// PID plus creation time and killed in teardown. Nothing injects input.
/// </summary>
public partial class PowerShellServiceTests
{
    private const string ShutdownTerminated = "The server is shutting down; the call was terminated.";

    /// <summary>The clock / backstop budget of the clock rows: the drain-holder's cmd exits ~1 s after launch, its drain runs to ~3 s.</summary>
    private static readonly TimeSpan DrainRowBudget = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan DrainRowLimit = TimeSpan.FromSeconds(30);

    /// <summary>The normal completed result for a drain-holder whose script exited on its own with <paramref name="exitCode"/>.</summary>
    private static void ShouldBeTheCompletedResult(PSResult result, int exitCode, string firedDuringTheDrain)
    {
        result.TimedOut.Should().BeFalse("the script exited on its own before the {0} fired", firedDuringTheDrain);
        result.ExitCode.Should().Be(exitCode, "the script's own exit code, not a kill's ({0})", firedDuringTheDrain);
        result.ChildrenLeftRunning.Should().Be(1,
            "decision 1: the child the script left running is detached and reported, not killed by the {0}", firedDuringTheDrain);
        result.OutputIncomplete.Should().BeTrue("the child still held the pipe when the grace ran out - it was not killed");
        result.Errors.Should().NotContain(e => e.Contains("timed out", StringComparison.OrdinalIgnoreCase), "nothing timed out");
        result.Errors.Should().NotContain(e => e.Contains("shutting down", StringComparison.OrdinalIgnoreCase),
            "the call was not terminated by shutdown (F6: the message is keyed on the termination reason only)");
        result.ProcessOwnership.Should().BeNull("precondition: the job object owned the call");
        if (exitCode == 0) result.Success.Should().BeTrue("exit 0 and no error records");
    }

    /// <summary>
    /// Review row 1: the caller's clock (or the backstop) fires during the drain after a normal exit.
    /// Before: the still-registered token callback terminated the job, killing the child the call
    /// then reported as not left running. Now: TimedOut false, ExitCode 0, ChildrenLeftRunning 1,
    /// the child alive.
    /// </summary>
    [Theory]
    [InlineData("timeout")]
    [InlineData("backstop")]
    public async Task Clock_firing_during_the_drain_after_a_normal_exit_returns_the_completed_result(string clock)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        TimeSpan? clockStartedAt = null;
        using var svc = new PowerShellService(NullLogger.Instance, clock == "backstop" ? DrainRowBudget : null)
        {
            Launcher = launches.Launch,
            AfterGate = () => { clockStartedAt = launches.Clock.Elapsed; return Task.CompletedTask; },
        };

        var call = svc.RunAsync("'the Launcher runs the drain-holder'", clock == "timeout" ? DrainRowBudget : null);
        var (_, child, parentExitedAt) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
        var result = await call.WaitAsync(DrainRowLimit);
        var returnedAt = launches.Clock.Elapsed;

        var firedAt = clockStartedAt!.Value + DrainRowBudget;
        parentExitedAt.Should().BeLessThan(firedAt, "precondition: the script exited on its own before the {0} fired", clock);
        returnedAt.Should().BeGreaterThan(firedAt, "precondition: the {0} fired while the call was still in its drain", clock);

        ShouldBeTheCompletedResult(result, 0, clock);
        await Task.Delay(500);
        child.IsAlive().Should().BeTrue("the {0} firing after a normal exit kills nothing", clock);
    }

    /// <summary>
    /// Review row 2: the caller cancels during the drain after a normal exit. The work finished, so the
    /// call returns the completed result - not OperationCanceledException - and the child lives.
    /// </summary>
    [Fact]
    public async Task Caller_cancel_during_the_drain_after_a_normal_exit_returns_the_completed_result()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        using var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch };
        using var cts = new CancellationTokenSource();

        var call = svc.RunAsync("'the Launcher runs the drain-holder'", TimeSpan.FromSeconds(60), cts.Token);
        var (_, child, parentExitedAt) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
        call.IsCompleted.Should().BeFalse("precondition: the call is in its drain (the child holds the pipe)");
        cts.Cancel();

        var thrown = await Record.ExceptionAsync(() => call.WaitAsync(DrainRowLimit));
        var returnedAt = launches.Clock.Elapsed;
        thrown.Should().BeNull("the script had already exited on its own; a cancel during the drain does not turn a finished call into a cancelled one");
        // Decision 4: the completed result comes after the drain, and the drain keeps its bound -
        // the cancel neither waits for the child (alive ~30 s) nor extends the grace.
        (returnedAt - parentExitedAt).Should().BeLessThan(OutputPump.DefaultGrace + TimeSpan.FromSeconds(1.5),
            "a cancel during the drain still returns within the 2 s drain grace of the script's own exit");
        ShouldBeTheCompletedResult(await call, 0, "caller's cancel");
        await Task.Delay(500);
        child.IsAlive().Should().BeTrue("the caller's cancel after a normal exit kills nothing");
    }

    /// <summary>
    /// Review row 3: shutdown (Dispose) during the drain after a normal exit. Dispose waits for the call
    /// as before, but terminates nothing: the call returns the completed result and the child lives.
    /// </summary>
    [Fact]
    public async Task Dispose_during_the_drain_after_a_normal_exit_returns_the_completed_result()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch };
        try
        {
            var call = svc.RunAsync("'the Launcher runs the drain-holder'", TimeSpan.FromSeconds(60));
            var (_, child, _) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
            call.IsCompleted.Should().BeFalse("precondition: the call is in its drain (the child holds the pipe)");

            var dispose = Task.Run(svc.Dispose);
            var result = await call.WaitAsync(DrainRowLimit);
            await dispose.WaitAsync(DrainRowLimit);

            ShouldBeTheCompletedResult(result, 0, "shutdown");
            await Task.Delay(500);
            child.IsAlive().Should().BeTrue("shutdown after a normal exit does not kill what the script left running");
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>
    /// Review row 9 (F6), the negative: a script that exits 3 ON ITS OWN while the service is being
    /// disposed is the script's failure, not shutdown's. The A1 message is keyed on the termination
    /// reason, never on "disposed and non-zero exit".
    /// </summary>
    [Fact]
    public async Task Script_exiting_nonzero_on_its_own_during_shutdown_gets_no_shutdown_message()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30, exitCode: 3));
        var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch };
        try
        {
            var call = svc.RunAsync("'the Launcher runs the drain-holder'", TimeSpan.FromSeconds(60));
            var (_, child, _) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
            call.IsCompleted.Should().BeFalse("precondition: the call is in its drain");

            var dispose = Task.Run(svc.Dispose);
            var result = await call.WaitAsync(DrainRowLimit);
            await dispose.WaitAsync(DrainRowLimit);

            result.ExitCode.Should().Be(3, "the script's own exit code");
            result.Success.Should().BeFalse("exit 3 is a failure");
            result.Errors.Should().NotContain(ShutdownTerminated,
                "the script was not terminated by shutdown; it exited 3 by itself (F6)");
            ShouldBeTheCompletedResult(result, 3, "shutdown");
            await Task.Delay(500);
            child.IsAlive().Should().BeTrue();
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>
    /// Review row 9 (A1), the positive: a call that shutdown DID terminate says so, in either ownership
    /// mode - Success false and the shutdown message last, not TimedOut.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_terminated_by_shutdown_says_so(bool treeKill)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var timing = new CapturingLogger(PowerShellService.TimingCategory);
        var svc = new PowerShellService(NullLogger.Instance, null, timing) { Launcher = launches.Launch };
        if (treeKill) svc.Assigner = (_, _) => NonExitWin32Error;
        try
        {
            var call = svc.RunAsync("Start-Sleep -Seconds 60", TimeSpan.FromSeconds(60));
            var parent = await launches.FirstAsync(LaunchBudget);
            reaper.Track(await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10)));

            var dispose = Task.Run(svc.Dispose);
            var result = await call.WaitAsync(DrainRowLimit);
            await dispose.WaitAsync(DrainRowLimit);

            result.ProcessOwnership.Should().Be(treeKill ? "treeKill" : null, "precondition: the ownership mode");
            result.Success.Should().BeFalse("the command was terminated by shutdown");
            result.TimedOut.Should().BeFalse("shutdown is not a timeout");
            result.Errors.Should().NotBeEmpty();
            result.Errors[^1].Should().Be(ShutdownTerminated, "the reason for the stop comes last, like a timeout's");
            result.ChildrenLeftRunning.Should().Be(0, "a terminated call leaves nothing running");
            var records = await TimingRecord.AwaitAsync(() => timing.Entries, 1, TimeSpan.FromSeconds(5));
            records.Should().ContainSingle("one timing record per call").Which.Should().Match<TimingRecord>(
                r => r.CallId == result.CallId && r.Outcome == "cancelled",
                "a call shutdown terminated is recorded with outcome 'cancelled' - there is no separate shutdown outcome");
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>
    /// Decision: the detach happens as soon as the script is seen to exit on its own - BEFORE the
    /// 2 s drain - so a hard server death during the drain no longer kills (KILL_ON_JOB_CLOSE) the
    /// child the call is about to report as left running. Observed on the call's own job: during the
    /// drain its handle is already closed (no members visible) while the child is alive.
    /// </summary>
    [Fact]
    public async Task Detach_happens_before_the_drain()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, DrainHolder.Args(childSeconds: 30));
        ProcessJob? job = null;
        using var svc = new PowerShellService(NullLogger.Instance)
        {
            Launcher = launches.Launch,
            JobFactory = () => job = ProcessJob.Create(),
        };

        var call = svc.RunAsync("'the Launcher runs the drain-holder'", TimeSpan.FromSeconds(60));
        var (_, child, _) = await DrainHolder.LeftoverAsync(launches, reaper, DrainRowLimit);
        await Task.Delay(300);

        call.IsCompleted.Should().BeFalse("precondition: the call is still in its 2 s drain");
        job.Should().NotBeNull("precondition: the call created its job through the JobFactory seam");
        child.IsAlive().Should().BeTrue("precondition: the child is running");
        job!.ActiveProcesses.Should().Be(0,
            "the job was detached (flag cleared, handle closed) when the script exited, before the drain; "
            + "an attached job would still show the live child as a member");

        ShouldBeTheCompletedResult(await call.WaitAsync(DrainRowLimit), 0, "nothing");
    }

    /// <summary>
    /// Review row 7 (F3) end to end: a script that explicitly asks for <c>CREATE_BREAKAWAY_FROM_JOB</c>
    /// gets it, as before P1 (inside a job without BREAKAWAY_OK it fails with error 5). Real
    /// powershell.exe and Add-Type. NOT skipped for the test runner's own job: measured 2026-12-16
    /// under a runner job with limit flags 0x0, a breakaway from the call's (nested) job still
    /// succeeds, and removing BREAKAWAY_OK from <c>ProcessJob.Create</c> turns this row red - so a
    /// runner-flags skip only made the row vacuous. Skipped only when the call could not be placed
    /// in its job at all (tree-kill mode), where there is no job to break away from. The flag itself
    /// is also pinned by <c>ProcessJobTests.Create_sets_kill_on_close_and_breakaway_ok_but_not_silent_breakaway</c>.
    /// </summary>
    [Fact]
    public async Task Explicit_breakaway_from_a_call_still_succeeds()
    {
        var runner = JobObjectProbe.LimitFlagsOfCurrentProcessJob();

        const string script = """
            Add-Type -TypeDefinition @"
            using System; using System.Runtime.InteropServices;
            public static class WmcpBreakaway {
              [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] public struct SI { public int cb; public string r,d,t; public int x,y,xs,ys,xc,yc,fa,f; public short sw, r2; public IntPtr r3,i,o,e; }
              [StructLayout(LayoutKind.Sequential)] public struct PI { public IntPtr hp, ht; public int pid, tid; }
              [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool CreateProcess(string a, string c, IntPtr pa, IntPtr ta, bool inh, uint flags, IntPtr env, string dir, ref SI si, out PI pi);
              [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
              public static string Run(uint flags) { var si = new SI(); si.cb = Marshal.SizeOf(si); PI pi;
                bool ok = CreateProcess(null, "cmd.exe /d /c exit 0", IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, null, ref si, out pi);
                if (!ok) return "FAILED err=" + Marshal.GetLastWin32Error();
                CloseHandle(pi.hp); CloseHandle(pi.ht); return "ok"; }
            }
            "@
            'plain: ' + [WmcpBreakaway]::Run(0x08000000)
            'breakaway: ' + [WmcpBreakaway]::Run(0x08000000 -bor 0x01000000)
            """;
        using var svc = new PowerShellService(NullLogger.Instance);

        var result = await svc.RunAsync(script, TimeSpan.FromSeconds(240));

        if (result.ProcessOwnership is not null)
            Assert.Skip($"the call ran in {result.ProcessOwnership} mode (runner job flags {(runner is uint r ? $"0x{r:X}" : "none")}), so there was no job to break away from");
        result.Stdout.Should().Contain("plain: ok", "precondition: the script can start a process at all; stdout:\n{0}\nerrors: {1}",
            result.Stdout, string.Join(" | ", result.Errors));
        result.Stdout.Should().Contain("breakaway: ok",
            "the call's job allows an explicit CREATE_BREAKAWAY_FROM_JOB (F3); runner job flags {0}; stdout:\n{1}",
            runner is uint f ? $"0x{f:X}" : "none (not in a job)", result.Stdout);
    }
}
