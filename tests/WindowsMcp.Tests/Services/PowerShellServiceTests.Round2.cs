using System.ComponentModel;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 review round 2 (P1-R2) for <see cref="PowerShellService"/>.
/// <para>
/// N1: a child left running that inherited stdout or stderr and keeps writing must not freeze once
/// the call has returned. The decided fix: when <see cref="OutputPump"/> stops (the drain gives up,
/// or a caller cancel) it switches to discard mode - it keeps reading to end of stream, appends
/// nothing, then disposes the reader, closing our end of the pipe. The rows use the cheap
/// <see cref="ChattyChild"/> (one cmd.exe of builtins) through the <c>Launcher</c> seam.
/// </para>
/// <para>
/// N3: a call that shutdown terminated, whose kill did not take effect, and whose clock then fires,
/// returns the shutdown result - not "Process must exit before requested information can be
/// determined" from reading <c>ExitCode</c> of a live process.
/// </para>
/// Every process is tracked by PID plus creation time and killed in teardown; every temp file is
/// deleted. Nothing injects input.
/// </summary>
public partial class PowerShellServiceTests
{
    private static readonly TimeSpan ChattyLimit = TimeSpan.FromSeconds(30);

    /// <summary>Precondition shared by the N1 rows: the chatty child really wrote well past a pipe buffer to the stream it was given.</summary>
    private static void ShouldHaveCapturedTheChatter(PSResult result, bool toStderr)
    {
        var text = toStderr ? result.Stderr : result.Stdout;
        var trimmed = toStderr ? result.StderrTrimmedChars : result.StdoutTrimmedChars;
        text.Should().Contain(ChattyChild.LineMarker, "precondition: the child writes to {0}", toStderr ? "stderr" : "stdout");
        (text.Length + trimmed).Should().BeGreaterThanOrEqualTo(64 * 1024,
            "precondition: the child wrote at least 64 KB, far past a ~4 KB pipe buffer, before the drain gave up");
    }

    /// <summary>
    /// N1 (review round 2), the defect: the script exits on its own and leaves a child that holds
    /// stdout (or stderr) and keeps writing. The call returns <c>OutputIncomplete:true</c> and
    /// <c>ChildrenLeftRunning:1</c> (0 in tree-kill mode, where nothing is counted). Before the fix the
    /// pump stopped reading, the child blocked on the full pipe within milliseconds, and a GC that
    /// finalized our abandoned handle broke its pipe. Now the heartbeat keeps advancing for 3 s
    /// across <c>GC.Collect</c> + <c>WaitForPendingFinalizers</c>, and the child is alive.
    /// Tree-kill mode comes through the <c>JobFactory</c> seam throwing.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Chatty_child_left_running_keeps_writing_after_the_call_returns(bool toStderr, bool treeKill)
    {
        using var chatty = new ChattyChild(toStderr);
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, chatty.NormalExitArgs());
        using var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch };
        if (treeKill) svc.JobFactory = () => throw new Win32Exception(NonExitWin32Error);

        var call = svc.RunAsync("'the Launcher runs the chatty child'", TimeSpan.FromSeconds(60));
        var child = reaper.Track(await chatty.FindAsync(ChattyLimit));
        var result = await call.WaitAsync(ChattyLimit);

        result.ProcessOwnership.Should().Be(treeKill ? "treeKill" : null, "precondition: the ownership mode");
        result.TimedOut.Should().BeFalse("the script exited on its own");
        result.ExitCode.Should().Be(0, "the script's own exit code");
        result.OutputIncomplete.Should().BeTrue("the chatty child still held the {0} pipe when the grace ran out", toStderr ? "stderr" : "stdout");
        result.ChildrenLeftRunning.Should().Be(treeKill ? 0 : 1,
            treeKill ? "tree-kill mode counts nothing (N4)" : "decision 1: the chatty child is detached and counted");
        ShouldHaveCapturedTheChatter(result, toStderr);

        await chatty.ShouldKeepWritingAsync(child, "RunAsync returned");
    }

    /// <summary>
    /// N1, the survivor-of-a-kill sibling (review round 2 row 2, the breakaway case). A child that a
    /// call's kill cannot reach - here an orphan, which <c>Kill(entireProcessTree:true)</c> misses in
    /// tree-kill mode (P1-X2); in job mode a <c>CREATE_BREAKAWAY_FROM_JOB</c> child is the same shape -
    /// inherits stdout and keeps writing; the caller's clock fires. The call returns TimedOut, and the
    /// survivor does not freeze: the timeout path's drain stops the pump the same way, so it too must
    /// discard to end of stream rather than stop reading. A real breakaway child needs powershell.exe
    /// plus Add-Type (minutes under Defender); this row and the OutputPump discard rows cover it.
    /// </summary>
    [Fact]
    public async Task Chatty_survivor_of_a_timeout_kill_keeps_writing_after_the_call_returns()
    {
        using var chatty = new ChattyChild();
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.CmdLine(reaper, chatty.OrphanThenHangArgs(hangSeconds: 60));
        using var svc = new PowerShellService(NullLogger.Instance)
        {
            Launcher = launches.Launch,
            JobFactory = () => throw new Win32Exception(NonExitWin32Error),
        };

        var call = svc.RunAsync("'the Launcher runs the orphaner'", TimeSpan.FromSeconds(3));
        var child = reaper.Track(await chatty.FindAsync(ChattyLimit));
        var result = await call.WaitAsync(ChattyLimit);

        result.ProcessOwnership.Should().Be("treeKill", "precondition: the JobFactory seam failed, so the kill is a tree kill");
        result.TimedOut.Should().BeTrue("precondition: the caller's 3 s clock ended the call");
        result.OutputIncomplete.Should().BeTrue("the orphan survived the tree kill and still held stdout");
        ShouldHaveCapturedTheChatter(result, toStderr: false);

        await chatty.ShouldKeepWritingAsync(child, "the timed-out call returned");
    }

    /// <summary>
    /// N3 (review round 2): shutdown decides first (Terminate("shutdown") wins the state machine), but
    /// its kill does not take effect - here the <c>Assigner</c> seam reports success without assigning,
    /// so the job is empty and TerminateJobObject reaches nothing. The caller's clock then fires and
    /// ends the wait while the process is still alive. The call must return the shutdown result:
    /// Success false, the shutdown message last, ExitCode -1 because the process has not exited, not
    /// TimedOut (shutdown decided first). Before: <c>proc.ExitCode</c> on a live process threw, and the
    /// generic catch returned "Process must exit before requested information can be determined".
    /// </summary>
    [Fact]
    public async Task Shutdown_terminated_call_whose_kill_failed_returns_the_shutdown_result_when_its_clock_fires()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var svc = new PowerShellService(NullLogger.Instance)
        {
            Launcher = launches.Launch,
            Assigner = (_, _) => 0,
            ShutdownWait = TimeSpan.FromMilliseconds(300),
        };
        try
        {
            var call = svc.RunAsync("Start-Sleep -Seconds 60", TimeSpan.FromSeconds(4));
            var parent = await launches.FirstAsync(LaunchBudget);
            reaper.Track(await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10)));

            svc.Dispose();
            parent.IsAlive().Should().BeTrue("precondition: the shutdown kill reached an empty job and did not take effect");
            call.IsCompleted.Should().BeFalse("precondition: the call is still waiting; its 4 s clock has not fired yet");

            var result = await call.WaitAsync(ChattyLimit);

            result.Errors.Should().NotContain(e => e.Contains("Process must exit", StringComparison.OrdinalIgnoreCase),
                "N3: the call must not read ExitCode of a process that has not exited; errors were: {0}", string.Join(" | ", result.Errors));
            result.Success.Should().BeFalse("the call was terminated by shutdown");
            result.Errors.Should().NotBeEmpty();
            result.Errors[^1].Should().Be(ShutdownTerminated, "shutdown decided first; its message comes last, as in Call_terminated_by_shutdown_says_so");
            result.ExitCode.Should().Be(-1, "the process had not exited when the call returned, so there is no exit code to report");
            result.TimedOut.Should().BeFalse("shutdown won the state machine before the clock fired; the clock's late Terminate is a no-op");
        }
        finally
        {
            svc.Dispose();
        }
    }
}
