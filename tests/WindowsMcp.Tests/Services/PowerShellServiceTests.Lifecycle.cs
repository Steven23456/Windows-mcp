using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 (process lifecycle) rows for <see cref="PowerShellService"/>: the bounded drain on every
/// exit path (step 1), per-call timing evidence (P8-D), the per-call job object and its tree-kill
/// fallback (step 2), and the launch gate against <c>Dispose</c> (steps 3-4).
/// <para>
/// Real-process rows run powershell.exe (slow under Defender, as the rest of this class). The seam
/// rows swap the child for a cheap cmd.exe + ping.exe tree through <c>Launcher</c>, so they cost
/// milliseconds; they still spawn a real process, so they stay <c>Integration</c>. Every process a
/// test creates is tracked by PID plus creation time and killed in teardown. Nothing injects input.
/// </para>
/// <para>
/// Joined to <see cref="PowerShellTempScriptCollection"/> with <c>JobServiceTests</c>: both write
/// <c>winmcp-*.ps1</c> temp scripts, and this class's F14 rows diff that directory.
/// </para>
/// </summary>
[Collection(PowerShellTempScriptCollection.Name)]
public partial class PowerShellServiceTests
{
    /// <summary>"returns within grace + 1 s": the plan's 2-second OutputDrainGrace plus a second.</summary>
    private static readonly TimeSpan GracePlusOne = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LaunchBudget = TimeSpan.FromSeconds(90);

    private const string CallIdPattern = @"^ps-\d+$";

    /// <summary>A Win32 error that is not "the process already exited": ERROR_NO_SYSTEM_RESOURCES.</summary>
    private const int NonExitWin32Error = 1450;

    private static bool NamesTheError(LogEntry entry) =>
        entry.Text.Contains(NonExitWin32Error.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        || entry.Text.Contains(new Win32Exception(NonExitWin32Error).Message, StringComparison.OrdinalIgnoreCase);

    // ==== Step 1 · the bounded drain ============================================================

    /// <summary>
    /// WMCP-03: a normal exit used to read both pipes to end-of-stream, so a grandchild holding
    /// them (MSBuild node reuse, <c>npm run dev &amp;</c>) held the call - and the gate - for its
    /// whole life. Now the drain is bounded: the call returns within grace + 1 s of the parent's
    /// exit (timed on the test's own handle to the parent, not the service's clocks), with the
    /// parent's output and <c>OutputIncomplete</c>, while the child is still alive.
    /// </summary>
    [Fact]
    public async Task RunAsync_normal_exit_with_a_child_holding_the_pipe_returns_within_the_grace()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.Real(reaper);
        using var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch };

        var result = await svc.RunAsync(PipeHoldingFixture.Script(childSeconds: 30), TimeSpan.FromSeconds(300));
        var returnedAt = launches.Clock.Elapsed;
        var child = reaper.Track(PipeHoldingFixture.ParseChild(result.Stdout));

        result.OutputIncomplete.Should().BeTrue(
            "a process the command started still held the output open when the grace ran out");
        result.TimedOut.Should().BeFalse("the script itself exited normally");
        result.ExitCode.Should().Be(0);
        result.Stdout.Should().Contain("done", "the parent's output is kept whole");
        result.ProcessOwnership.Should().BeNull("the job object owns the call; treeKill is only for a failed job");
        child.IsAlive().Should().BeTrue(
            "the call returned without waiting for the child to let go of the pipe (detach, not kill)");

        var parentExitedAt = await launches.FirstExitedAsync(TimeSpan.FromSeconds(5));
        (returnedAt - parentExitedAt).Should().BeLessThan(GracePlusOne,
            "a normal exit never waits on its output streams longer than the drain grace");
    }

    /// <summary>
    /// The same bound, seen by the next caller: the gate is released in the <c>finally</c> after the
    /// bounded drain, so a call queued behind the pipe-holder acquires the gate within grace + 1 s
    /// of the first call's parent exiting - not when the grandchild finally dies.
    /// </summary>
    [Fact]
    public async Task RunAsync_normal_exit_with_a_child_holding_the_pipe_does_not_hold_the_gate()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.Real(reaper);
        var gateAcquired = new ConcurrentQueue<TimeSpan>();
        using var svc = new PowerShellService(NullLogger.Instance)
        {
            Launcher = launches.Launch,
            AfterGate = () => { gateAcquired.Enqueue(launches.Clock.Elapsed); return Task.CompletedTask; },
        };

        var first = svc.RunAsync(PipeHoldingFixture.Script(childSeconds: 60), TimeSpan.FromSeconds(300));
        var second = svc.RunAsync("'second'", TimeSpan.FromSeconds(300));
        var results = await Task.WhenAll(first, second);
        reaper.Track(PipeHoldingFixture.ParseChild(results[0].Stdout));

        results[1].Stdout.Trim().Should().Be("second");
        gateAcquired.Should().HaveCount(2, "AfterGate runs once per call, right after the gate is acquired");
        var parentExitedAt = await launches.FirstExitedAsync(TimeSpan.FromSeconds(5));
        (gateAcquired.ElementAt(1) - parentExitedAt).Should().BeLessThan(GracePlusOne,
            "the queued call gets the gate once the first call's bounded drain is over - the grandchild "
            + "still holding the pipe no longer holds every PowerShell-backed tool");
    }

    // ==== Step 1 · per-call timing evidence (P8-D) ==============================================

    [Fact]
    public async Task Overlapping_calls_have_their_own_timing_records()
    {
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = new PowerShellService(NullLogger.Instance, null, timing);

        var a = svc.RunAsync("Start-Sleep -Milliseconds 500; 'a'", null);
        var b = svc.RunAsync("'b'", null);
        var results = await Task.WhenAll(a, b);

        results[0].CallId.Should().MatchRegex(CallIdPattern, "every powershell call gets a server-generated ps-<n> id");
        results[1].CallId.Should().MatchRegex(CallIdPattern);
        results[0].CallId.Should().NotBe(results[1].CallId, "call ids are unique per process");

        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 2, TimeSpan.FromSeconds(5));
        timing.Entries.Should().HaveCount(2, "exactly one record per call, and nothing else on the timing logger");
        timing.Entries.Should().OnlyContain(e => e.Level == LogLevel.Information, "timing records are Information");
        var recA = records.Should().ContainSingle(r => r.CallId == results[0].CallId).Subject;
        var recB = records.Should().ContainSingle(r => r.CallId == results[1].CallId).Subject;

        recA.Outcome.Should().Be("completed");
        recB.Outcome.Should().Be("completed");
        recB.QueueMs.Should().BeGreaterThanOrEqualTo(recA.ExecMs + recA.DrainMs + recA.CleanupMs - 50,
            "the second call queued behind the first, and the gate is released only after the first's drain and cleanup");
    }

    /// <summary>
    /// The one-argument overload every internal service uses, through the DI constructor: the
    /// record goes to the <c>WindowsMcp.Timing</c> category, and the result still carries its id.
    /// </summary>
    [Fact]
    public async Task Di_constructor_sends_timing_records_to_the_WindowsMcp_Timing_category()
    {
        using var factory = new CapturingLoggerFactory();
        using var svc = new PowerShellService(factory.CreateLogger<PowerShellService>(), factory);

        var result = await svc.RunAsync("'x'");

        result.CallId.Should().MatchRegex(CallIdPattern, "the call id is set on every returned result, whichever overload");
        var records = await TimingRecord.AwaitAsync(
            () => factory.Entries.Where(e => e.Category == "WindowsMcp.Timing"), 1, TimeSpan.FromSeconds(5));
        records.Should().ContainSingle().Which.CallId.Should().Be(result.CallId);
    }

    /// <summary>
    /// The records are evidence an operator reads on stderr: never the command text, the script
    /// path, or the output. A recognisable secret goes in through a normal call, a timed-out call,
    /// a failing call and an oversized (temp-file) call, and must appear in no record at all.
    /// </summary>
    [Fact]
    public async Task Timing_records_never_contain_the_command()
    {
        var secret = "wmcp-secret-" + Guid.NewGuid().ToString("N");
        var log = new CapturingLogger("WindowsMcp.Services.PowerShellService");
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = new PowerShellService(log, null, timing);

        var ok = await svc.RunAsync($"'{secret}'", null);
        var timedOut = await svc.RunAsync($"'{secret}'; Start-Sleep -Seconds 30", TimeSpan.FromSeconds(3));
        var failed = await svc.RunAsync($"Write-Error '{secret}'", null);
        var oversized = await svc.RunAsync(TempScriptFiles.Oversized($"'{secret}'", secret), null);

        ok.Stdout.Should().Contain(secret, "precondition: the secret really went through the call");
        timedOut.TimedOut.Should().BeTrue();
        failed.Success.Should().BeFalse();
        oversized.Stdout.Should().Contain(secret);

        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 4, TimeSpan.FromSeconds(5));
        records.Should().HaveCount(4, "one record per call, so the check below is not vacuous");
        log.Entries.Concat(timing.Entries).Should().NotContain(e => e.Text.Contains(secret, StringComparison.Ordinal),
            "no log record - timing or otherwise - carries the command or its output");
        timing.Entries.Should().NotContain(e => e.Text.Contains("winmcp-", StringComparison.OrdinalIgnoreCase),
            "nor the temp script path");
    }

    [Fact]
    public async Task Timed_out_call_records_drain_and_cleanup()
    {
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = new PowerShellService(NullLogger.Instance, null, timing);

        var result = await svc.RunAsync("Start-Sleep -Seconds 30", TimeSpan.FromSeconds(2));

        result.TimedOut.Should().BeTrue();
        result.CallId.Should().MatchRegex(CallIdPattern, "a timed-out result carries its id too");
        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 1, TimeSpan.FromSeconds(5));
        var record = records.Should().ContainSingle(r => r.CallId == result.CallId).Subject;
        record.Outcome.Should().Be("timedOut");
        record.ExecMs.Should().BeGreaterThanOrEqualTo(1900, "execution ran until the 2-second clock");
        record.DrainMs.Should().BeInRange(0, 2250, "the drain is bounded by the grace on the timeout path too");
        record.CleanupMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Cancelled_call_records_outcome_cancelled()
    {
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = new PowerShellService(NullLogger.Instance, null, timing);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        Func<Task> act = () => svc.RunAsync("Start-Sleep -Seconds 30", null, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 1, TimeSpan.FromSeconds(5));
        var record = records.Should().ContainSingle("a cancelled call still leaves exactly one record").Subject;
        record.Outcome.Should().Be("cancelled");
        record.CallId.Should().MatchRegex(CallIdPattern);
    }

    /// <summary>A call whose child cannot even be started still returns a result with its id, and its record says failed.</summary>
    [Fact]
    public async Task Failed_call_records_outcome_failed_and_still_returns_a_CallId()
    {
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = new PowerShellService(NullLogger.Instance, null, timing)
        {
            Launcher = _ => throw new Win32Exception(2),
        };

        var result = await svc.RunAsync("'never runs'", null);

        result.Success.Should().BeFalse("the child could not be started");
        result.CallId.Should().MatchRegex(CallIdPattern, "CallId is always present on a returned result");
        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 1, TimeSpan.FromSeconds(5));
        records.Should().ContainSingle(r => r.CallId == result.CallId).Which.Outcome.Should().Be("failed");
    }

    // ==== Step 2 · a job object per call, and the tree-kill fallback ============================

    /// <summary>
    /// Job creation failing is never the call's failure: the call runs, a clock still kills its
    /// tree through <c>Kill(entireProcessTree)</c>, the result says <c>treeKill</c>, and stderr gets
    /// one line naming the Win32 error and never the command.
    /// </summary>
    [Fact]
    public async Task Job_object_failure_falls_back_to_tree_kill()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var log = new CapturingLogger("WindowsMcp.Services.PowerShellService");
        var secret = "wmcp-secret-" + Guid.NewGuid().ToString("N");
        using var svc = new PowerShellService(log)
        {
            JobFactory = () => throw new Win32Exception(NonExitWin32Error),
            Launcher = launches.Launch,
        };

        var call = svc.RunAsync($"'{secret}'; Start-Sleep -Seconds 60", TimeSpan.FromSeconds(8));
        var parent = await launches.FirstAsync(LaunchBudget);
        var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(6));
        reaper.Track(children);
        var result = await call;

        result.TimedOut.Should().BeTrue("the call still ran - until its clock");
        result.ProcessOwnership.Should().Be("treeKill", "the result tells the operator the guarantee is weaker");
        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the clock killed the tree");
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("Kill(entireProcessTree) reached child {0}", child.Pid);

        var complaints = log.Entries.Where(e => e.Level >= LogLevel.Warning).ToArray();
        complaints.Should().ContainSingle("the fallback is logged once per call").Which.Should().Match<LogEntry>(e => NamesTheError(e),
            "the line names the Win32 error");
        log.Entries.Should().NotContain(e => e.Text.Contains(secret, StringComparison.Ordinal), "and never the command");
    }

    [Fact]
    public async Task Assignment_failure_runs_in_tree_kill_mode_and_says_so()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var log = new CapturingLogger("WindowsMcp.Services.PowerShellService");
        var secret = "wmcp-secret-" + Guid.NewGuid().ToString("N");
        using var svc = new PowerShellService(log)
        {
            Assigner = (_, _) => NonExitWin32Error,
            Launcher = launches.Launch,
        };

        var call = svc.RunAsync($"'{secret}'; Start-Sleep -Seconds 60", TimeSpan.FromSeconds(8));
        var parent = await launches.FirstAsync(LaunchBudget);
        var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(6));
        reaper.Track(children);
        var result = await call;

        result.TimedOut.Should().BeTrue("the call still ran - assignment failure never fails the call");
        result.ProcessOwnership.Should().Be("treeKill");
        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("Kill(entireProcessTree) reached child {0}", child.Pid);

        var complaints = log.Entries.Where(e => e.Level >= LogLevel.Warning).ToArray();
        complaints.Should().ContainSingle("one stderr line per call").Which.Should().Match<LogEntry>(e => NamesTheError(e),
            "the line names the Win32 error");
        log.Entries.Should().NotContain(e => e.Text.Contains(secret, StringComparison.Ordinal), "and never the command");
    }

    [Fact]
    public async Task Assignment_failure_does_not_fail_a_call_that_completes()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.ExitsAtOnce(reaper);
        using var svc = new PowerShellService(NullLogger.Instance)
        {
            Assigner = (_, p) => p.HasExited ? 0 : NonExitWin32Error,
            Launcher = launches.Launch,
        };

        var result = await svc.RunAsync("'x'", TimeSpan.FromSeconds(30));

        launches.Count.Should().Be(1);
        result.Success.Should().BeTrue("the child ran and exited 0; ownership mode does not change the outcome");
        result.Stdout.Should().Contain("cheap");
        result.ProcessOwnership.Should().Be("treeKill");
    }

    /// <summary>
    /// The exception the plan carves out: assignment fails because the child already exited. That is
    /// an empty job, not a weaker guarantee - no tree-kill mode, no stderr line.
    /// </summary>
    [Fact]
    public async Task Assignment_after_exit_is_not_a_failure()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.ExitsAtOnce(reaper);
        var log = new CapturingLogger("WindowsMcp.Services.PowerShellService");
        using var svc = new PowerShellService(log)
        {
            Assigner = (_, p) => { p.WaitForExit(); return 5; },   // ERROR_ACCESS_DENIED, after the exit
            Launcher = launches.Launch,
        };

        var result = await svc.RunAsync("'x'", TimeSpan.FromSeconds(30));

        launches.Count.Should().Be(1, "the call went through the Launcher seam");
        result.Stdout.Should().Contain("cheap");
        result.Success.Should().BeTrue();
        result.ProcessOwnership.Should().BeNull("an exited process in an empty job is not tree-kill mode");
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "and nothing is logged for it");
    }

    /// <summary>
    /// A timed-out call kills every process in its job - including the fixture's orphan, whose parent
    /// (cmd /c start /b) exited long before, which <c>Kill(entireProcessTree)</c> cannot reach
    /// (P1-X2). Checked by the orphan's PID and creation time, never by name.
    /// </summary>
    [Fact]
    public async Task Timeout_leaves_no_member_alive()
    {
        using var reaper = new ProcessReaper();
        using var svc = new PowerShellService(NullLogger.Instance);

        var result = await svc.RunAsync(
            PipeHoldingFixture.Script(childSeconds: 180, parentSleepsAfterSeconds: 180), TimeSpan.FromSeconds(25));
        var orphan = reaper.Track(PipeHoldingFixture.ParseChild(result.Stdout));

        result.TimedOut.Should().BeTrue();
        result.ProcessOwnership.Should().BeNull("the job object owned this call");
        (await orphan.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue(
            "TerminateJobObject reaches the orphaned grandchild; a tree kill would have left it running");
    }

    // ==== Steps 3-4 · the launch gate and Dispose ===============================================

    /// <summary>
    /// A call that is past the gate but not yet launched when <c>Dispose</c> begins loses: it
    /// launches nothing, writes nothing, leaves no temp script, and says it was not started. Dispose
    /// does not wait for it (only calls past the launch gate are waited for).
    /// </summary>
    [Fact]
    public async Task Call_that_loses_to_shutdown_launches_nothing()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.Real(reaper);
        var hold = new SeamHold();
        var marker = "wmcp-p1-" + Guid.NewGuid().ToString("N");
        var sideEffect = Path.Combine(Path.GetTempPath(), marker + ".marker");
        var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch, AfterGate = hold.Enter };
        try
        {
            var call = svc.RunAsync(
                TempScriptFiles.Oversized($"New-Item -ItemType File -Path '{sideEffect}' | Out-Null", marker), TimeSpan.FromSeconds(60));
            await hold.WaitEnteredAsync("AfterGate", TimeSpan.FromSeconds(30));

            var dispose = Task.Run(svc.Dispose);
            (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(3)))).Should().BeSameAs(dispose,
                "Dispose waits only for calls past the launch gate; this one is not");
            hold.Release();

            var thrown = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(30)));
            thrown.Should().BeOfType<InvalidOperationException>()
                .Which.Message.Should().Be("The server is shutting down; the call was not started.");
            launches.Count.Should().Be(0, "a call that loses the launch gate launches nothing");
            File.Exists(sideEffect).Should().BeFalse("the command never ran");
            TempScriptFiles.Containing(marker).Should().BeEmpty("a prepared temp script is deleted on the losing path");
        }
        finally
        {
            hold.Release();
            svc.Dispose();
            TempScriptFiles.DeleteContaining(marker);
            try { File.Delete(sideEffect); } catch (IOException) { /* best effort */ }
        }
    }

    /// <summary>
    /// Host shutdown with a call in flight: <c>Dispose</c> terminates it and waits (up to
    /// <c>ShutdownWait</c>, 5 s) for it to end and release the gate - without the gate's own
    /// disposal surfacing to the caller as <c>ObjectDisposedException</c>.
    /// </summary>
    [Fact]
    public async Task Dispose_waits_for_an_in_flight_call()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.Real(reaper);
        var svc = new PowerShellService(NullLogger.Instance) { Launcher = launches.Launch };
        try
        {
            var call = svc.RunAsync("Start-Sleep -Seconds 60", null);
            var child = await launches.FirstAsync(LaunchBudget);

            var sw = Stopwatch.StartNew();
            svc.Dispose();
            sw.Stop();

            sw.Elapsed.Should().BeLessThan(svc.ShutdownWait + TimeSpan.FromSeconds(2), "the wait is bounded");
            // 500 ms of slack: the call's task completes just after the finally that Dispose waits on.
            (await Task.WhenAny(call, Task.Delay(500))).Should().BeSameAs(call,
                "Dispose waited for the in-flight call to end and release the gate");
            var thrown = await Record.ExceptionAsync(() => call);
            if (thrown is not null)
            {
                thrown.Should().NotBeOfType<ObjectDisposedException>(
                    "the call ends cleanly - it does not trip over a gate disposed under it");
                thrown.Should().NotBeOfType<SemaphoreFullException>();
            }
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(2))).Should().BeTrue("shutdown terminated the call's child");
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>A call in tree-kill mode has no job object; Dispose still kills its whole tree.</summary>
    [Fact]
    public async Task Dispose_kills_a_tree_kill_mode_call()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var svc = new PowerShellService(NullLogger.Instance)
        {
            Assigner = (_, _) => NonExitWin32Error,
            Launcher = launches.Launch,
        };
        try
        {
            var call = svc.RunAsync("Start-Sleep -Seconds 60", null);
            var parent = await launches.FirstAsync(LaunchBudget);
            var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
            reaper.Track(children);

            var sw = Stopwatch.StartNew();
            svc.Dispose();
            sw.Elapsed.Should().BeLessThan(svc.ShutdownWait + TimeSpan.FromSeconds(2));

            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(2))).Should().BeTrue("Dispose killed the tree-kill-mode call's process");
            foreach (var child in children)
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(2))).Should().BeTrue("and its child {0}, through Kill(entireProcessTree)", child.Pid);
            (await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(call, "the in-flight call ends");
            _ = await Record.ExceptionAsync(() => call);
        }
        finally
        {
            svc.Dispose();
        }
    }

    // ==== Step 4 · the two signals, and the detach ==============================================

    /// <summary>
    /// <c>OutputIncomplete</c> is about the pipes; <c>ChildrenLeftRunning</c> is about live members
    /// of the job. Neither implies the other. Defaults are omitted from the JSON.
    /// </summary>
    [Theory]
    [InlineData("holds-pipe", true, 1)]
    [InlineData("closes-pipe", false, 1)]
    [InlineData("child-exited", false, 0)]
    public async Task Output_and_children_signals_are_independent(string shape, bool outputIncomplete, int childrenLeftRunning)
    {
        using var reaper = new ProcessReaper();
        using var svc = new PowerShellService(NullLogger.Instance);
        var script = shape switch
        {
            "holds-pipe" => PipeHoldingFixture.Script(childSeconds: 30),
            "closes-pipe" => PipeHoldingFixture.Script(childSeconds: 30, childHoldsPipe: false),
            _ => "cmd /c exit 0; 'only child exited'",
        };

        var result = await svc.RunAsync(script, TimeSpan.FromSeconds(300));
        if (PipeHoldingFixture.TryParseChild(result.Stdout) is { } child) reaper.Track(child);

        result.ExitCode.Should().Be(0, "precondition: the script itself ran to the end ({0})", result.Stdout);
        result.OutputIncomplete.Should().Be(outputIncomplete, "{0}: the pipes", shape);
        result.ChildrenLeftRunning.Should().Be(childrenLeftRunning, "{0}: live processes left in the job", shape);

        var json = JsonSerializer.Serialize(result);
        if (!outputIncomplete) json.Should().NotContain("OutputIncomplete", "false is omitted from the JSON");
        if (childrenLeftRunning == 0) json.Should().NotContain("ChildrenLeftRunning", "0 is omitted from the JSON");
    }

    /// <summary>
    /// The detach trigger is live processes, not the pipes: a child with its own (non-inherited)
    /// handles lets the output complete normally and keeps running. The call reports it, clears
    /// KILL_ON_JOB_CLOSE, closes the job, and the child survives.
    /// </summary>
    [Fact]
    public async Task Live_descendant_with_complete_output_is_left_running()
    {
        using var reaper = new ProcessReaper();
        using var svc = new PowerShellService(NullLogger.Instance);

        var result = await svc.RunAsync(PipeHoldingFixture.Script(childSeconds: 30, childHoldsPipe: false), TimeSpan.FromSeconds(300));
        var child = reaper.Track(PipeHoldingFixture.ParseChild(result.Stdout));

        result.OutputIncomplete.Should().BeFalse("the child holds no handle to our pipes");
        result.ChildrenLeftRunning.Should().Be(1, "one process the command started is still alive in the job");
        await Task.Delay(1000);
        child.IsAlive().Should().BeTrue("the flag was cleared before the job handle closed, so closing it killed nothing");
    }

    // ==== GREEN · Dispose against a call inside Process.Start ===================================

    /// <summary>
    /// A call past the launch gate but still inside <c>Process.Start</c> when <c>Dispose</c> runs: it
    /// is not in Dispose's snapshot (it has no process yet), so Dispose waits for it, and when its
    /// launch returns the call sees shutdown and terminates its own process. Without that, the
    /// process would run for its whole life after the server said it had shut down.
    /// </summary>
    [Fact]
    public async Task Call_launching_while_Dispose_runs_terminates_its_own_process()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var inLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var svc = new PowerShellService(NullLogger.Instance)
        {
            Launcher = psi =>
            {
                inLaunch.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(60));
                return launches.Launch(psi);
            },
        };
        try
        {
            var call = Task.Run(() => svc.RunAsync("Start-Sleep -Seconds 60", null));
            (await Task.WhenAny(inLaunch.Task, Task.Delay(LaunchBudget))).Should().BeSameAs(inLaunch.Task,
                "precondition: the call reached Process.Start");

            var dispose = Task.Run(svc.Dispose);
            await Task.Delay(300);
            dispose.IsCompleted.Should().BeFalse("Dispose waits for a call past the launch gate, even before its process exists");

            release.Set();
            var parent = await launches.FirstAsync(TimeSpan.FromSeconds(10));
            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(3))).Should().BeTrue(
                "the call saw shutdown when its launch returned and terminated its own process");
            foreach (var child in ProcessIdentity.ChildrenOf(parent))
            {
                reaper.Track(child);
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(3))).Should().BeTrue("and its child {0}", child.Pid);
            }

            (await Task.WhenAny(dispose, Task.Delay(svc.ShutdownWait + TimeSpan.FromSeconds(2)))).Should().BeSameAs(dispose,
                "Dispose's wait ends when the call does");
            var result = await call.WaitAsync(TimeSpan.FromSeconds(10));
            result.Success.Should().BeFalse("the command was terminated by shutdown; it did not run to completion");
            result.CallId.Should().MatchRegex(CallIdPattern);
        }
        finally
        {
            release.Set();
            svc.Dispose();
        }
    }

    /// <summary>
    /// A launch that fails while Dispose is waiting for it leaves nothing in flight: Dispose stops
    /// waiting at once instead of sitting out <c>ShutdownWait</c>, and the caller gets the failure.
    /// </summary>
    [Fact]
    public async Task Launch_failure_while_Dispose_waits_ends_the_wait()
    {
        var inLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var svc = new PowerShellService(NullLogger.Instance)
        {
            Launcher = _ =>
            {
                inLaunch.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(60));
                throw new Win32Exception(2);
            },
            ShutdownWait = TimeSpan.FromSeconds(20),
        };
        try
        {
            var call = Task.Run(() => svc.RunAsync("'never runs'", null));
            (await Task.WhenAny(inLaunch.Task, Task.Delay(LaunchBudget))).Should().BeSameAs(inLaunch.Task,
                "precondition: the call reached Process.Start");

            var dispose = Task.Run(svc.Dispose);
            await Task.Delay(300);
            dispose.IsCompleted.Should().BeFalse("precondition: Dispose is waiting for the launching call");

            release.Set();
            (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(3)))).Should().BeSameAs(dispose,
                "the failed launch released Dispose's wait; it did not sit out ShutdownWait (20 s)");

            var result = await call.WaitAsync(TimeSpan.FromSeconds(10));
            result.Success.Should().BeFalse();
            result.Errors.Should().ContainSingle().Which.Should().Be(new Win32Exception(2).Message, "the launch failure is the answer");
            result.CallId.Should().MatchRegex(CallIdPattern);
        }
        finally
        {
            release.Set();
            svc.Dispose();
        }
    }
}
