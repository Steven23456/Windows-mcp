using System.ComponentModel;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 step 2: <see cref="OwnedProcess"/>, the launch-and-own helper both services share - create
/// the job, launch, assign, fall back to tree-kill mode - and its <c>Terminate</c> /
/// <c>DetachLeftovers</c> / <c>Dispose</c>. Driven directly through its seams with cheap cmd.exe +
/// ping.exe trees (no powershell.exe), so a failure here names the helper rather than a service.
/// Every process is tracked by PID plus creation time and killed in teardown. Nothing injects input.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OwnedProcessTests : IDisposable
{
    private readonly ProcessReaper _reaper = new();

    public void Dispose() => _reaper.Dispose();

    private static ProcessStartInfo Cmd(string args) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c " + args)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };

    /// <summary>The default launcher, plus teardown tracking of what it launched.</summary>
    private Process TrackedStart(ProcessStartInfo psi)
    {
        var p = Process.Start(psi)!;
        _reaper.Track(ProcessIdentity.Of(p));
        return p;
    }

    private static Win32Exception Win32(int code) => new(code);

    /// <summary>
    /// An assigner that THROWS (rather than returning a Win32 error) is still an assignment failure:
    /// the call runs in tree-kill mode, logs once naming the call id, and Terminate takes the tree
    /// down through Kill(entireProcessTree).
    /// </summary>
    [Fact]
    public async Task Assigner_that_throws_runs_in_tree_kill_mode_and_logs_once()
    {
        var log = new CapturingLogger("WindowsMcp.Services.OwnedProcess");
        using var owned = OwnedProcess.Start(
            Cmd("ping -n 61 127.0.0.1 >NUL"), null, (_, _) => throw new InvalidOperationException("assign blew up"), TrackedStart, log, "t-assign");
        var parent = ProcessIdentity.Of(owned.Process);
        var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
        _reaper.Track(children);

        owned.ProcessOwnership.Should().Be(OwnedProcess.TreeKillMode);
        log.Entries.Where(e => e.Level >= LogLevel.Warning).Should().ContainSingle("the fallback is logged once")
            .Which.Message.Should().Contain("t-assign", "the line names the call");
        owned.DetachLeftovers().Should().Be(0, "tree-kill mode owns no job, so it has nothing to count or detach");

        owned.Terminate("timedOut").Should().BeTrue("the call was running, so this Terminate did the kill");

        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("Kill(entireProcessTree) reached child {0}", child.Pid);
    }

    /// <summary>A job factory failing with something other than a Win32Exception is still a creation failure, not the call's.</summary>
    [Fact]
    public async Task Job_factory_that_throws_a_non_Win32_exception_runs_in_tree_kill_mode()
    {
        var log = new CapturingLogger("WindowsMcp.Services.OwnedProcess");
        using var owned = OwnedProcess.Start(
            Cmd("ping -n 61 127.0.0.1 >NUL"), () => throw new InvalidOperationException("no job for you"), null, TrackedStart, log, "t-create");
        var parent = ProcessIdentity.Of(owned.Process);
        var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
        _reaper.Track(children);

        owned.ProcessOwnership.Should().Be(OwnedProcess.TreeKillMode);
        log.Entries.Where(e => e.Level >= LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("t-create");

        owned.Terminate("timedOut").Should().BeTrue("the call was running, so this Terminate did the kill");

        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("child {0}", child.Pid);
    }

    /// <summary>A launch failure rethrows the launcher's exception and disposes the job it already created (no handle leak).</summary>
    [Fact]
    public async Task Launch_failure_disposes_the_job_it_created_and_rethrows()
    {
        ProcessJob? created = null;

        Action act = () => OwnedProcess.Start(
            Cmd("echo never"), () => created = ProcessJob.Create(), null, _ => throw Win32(2), NullLogger.Instance, "t-launch");

        act.Should().Throw<Win32Exception>().Which.NativeErrorCode.Should().Be(2, "the launcher's own exception reaches the caller");
        created.Should().NotBeNull("precondition: the job is created before the launch");

        using var probe = TrackedStart(Cmd("ping -n 31 127.0.0.1 >NUL"));
        var probeChildren = await ProcessIdentity.WaitForChildrenAsync(ProcessIdentity.Of(probe), TimeSpan.FromSeconds(10));
        _reaper.Track(probeChildren);
        created!.Assign(probe).Should().Be(6, "ERROR_INVALID_HANDLE: the job was disposed when the launch failed");
    }

    /// <summary>
    /// Decision 1 and <c>ProcessJob.Detach</c>'s contract ("Terminate after Detach is a no-op: the
    /// server no longer owns those processes") carried up to <c>OwnedProcess</c>: once
    /// <c>DetachLeftovers</c> has let a child outlive the call, no later <c>Terminate</c> - a caller's
    /// cancel or a clock firing in the window before the registration is disposed, <c>job cancel</c>
    /// or <c>Dispose</c> racing a job's monitor - may kill it. The child here is a DIRECT child of the
    /// exited script (<c>start /b</c>), the shape <c>Kill(entireProcessTree)</c> still finds by parent
    /// PID even after the parent has exited.
    /// </summary>
    [Fact]
    public async Task Terminate_after_DetachLeftovers_leaves_the_detached_child_alone()
    {
        // The 1-second ping first, so the script is assigned before it starts the one it leaves behind.
        using var owned = OwnedProcess.Start(
            Cmd("ping -n 2 127.0.0.1 >NUL & start \"\" /b ping -n 61 127.0.0.1 >NUL"), null, null, TrackedStart, NullLogger.Instance, "t-detach");
        var parent = ProcessIdentity.Of(owned.Process);
        owned.ProcessOwnership.Should().BeNull("precondition: the job owns the call");
        owned.Process.WaitForExit(30_000).Should().BeTrue("precondition: the script exits, leaving its child");
        var leftovers = ProcessIdentity.ChildrenOf(parent);
        _reaper.Track(leftovers);
        leftovers.Should().ContainSingle("precondition: one ping is still running");

        owned.MarkExitedNormally().Should().BeTrue("the script exited on its own while Running");
        owned.DetachLeftovers().Should().Be(1, "the ping is alive in the job");

        owned.Terminate("cancelled").Should().BeFalse("after the detach the call owns nothing, so nothing is killed");
        await Task.Delay(1000);
        leftovers[0].IsAlive().Should().BeTrue(
            "after DetachLeftovers the call owns nothing; Terminate must not fall back to Kill(entireProcessTree) on the exited parent, " +
            "which still reaches a direct child by its parent PID");

        owned.Dispose();
        await Task.Delay(500);
        leftovers[0].IsAlive().Should().BeTrue("and Dispose after the detach does not kill it either");
    }

    /// <summary>
    /// The plan's carve-out, through the REAL <c>AssignProcessToJobObject</c> (the service rows fake it
    /// with an assigner returning 5): a process that exited before assignment makes the assignment
    /// fail, and that is an empty job, not tree-kill mode - no fallback, no warning. The Win32 code
    /// is not pinned (the plan: "not something to rely on").
    /// </summary>
    [Fact]
    public void Real_assignment_of_an_already_exited_process_is_not_tree_kill_mode()
    {
        var log = new CapturingLogger("WindowsMcp.Services.OwnedProcess");
        var assignResult = int.MinValue;

        using var owned = OwnedProcess.Start(
            Cmd("echo done"), null,
            (job, p) => assignResult = job.Assign(p),
            psi =>
            {
                var p = TrackedStart(psi);
                p.WaitForExit(30_000).Should().BeTrue("precondition: the process exits before it is assigned");
                return p;
            },
            log, "t-exited");

        assignResult.Should().NotBe(0, "Windows refuses to assign a process that has already exited");
        owned.ProcessOwnership.Should().BeNull("an exited process in an empty job is not tree-kill mode");
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "and nothing is logged for it");
        owned.DetachLeftovers().Should().Be(0);
    }

    /// <summary>When nothing is left running, DetachLeftovers reports 0 and keeps the job, so Terminate still owns the (empty) job.</summary>
    [Fact]
    public void DetachLeftovers_with_nothing_left_reports_zero()
    {
        using var owned = OwnedProcess.Start(Cmd("echo done"), null, null, TrackedStart, NullLogger.Instance, "t-none");
        owned.Process.WaitForExit(30_000).Should().BeTrue();

        owned.DetachLeftovers().Should().Be(0);
        owned.ProcessOwnership.Should().BeNull("an exited script in an empty job is not tree-kill mode");
    }

    // ==== P1-R1 · the OwnedProcess state machine ================================================
    //
    // Running -> Terminated(reason) | ExitedNormally -> (Detached). One lock; Terminate kills only
    // from Running and returns true iff it did the kill; after ExitedNormally, a detach or Dispose
    // every Terminate is a no-op returning false. Review family: "a kill source fires AFTER the
    // script has already exited on its own, and kills children decision 1 says are left running".

    private const int NonExitWin32Error = 1450;

    /// <summary>cmd that waits ~1 s (so it is assigned first), leaves a ping running ~60 s and exits 0.</summary>
    private static ProcessStartInfo LeavesAChild(string marker = "") =>
        Cmd((marker.Length > 0 ? $"echo {marker}>NUL & " : "") + "ping -n 2 127.0.0.1 >NUL & start \"\" /b ping -n 61 127.0.0.1 >NUL");

    /// <summary>Starts <see cref="LeavesAChild"/>, waits for the cmd to exit on its own, and returns the child it left.</summary>
    private (OwnedProcess Owned, ProcessIdentity Child) ExitedLeavingAChild(
        bool treeKill, string callId, ILogger? log = null, string marker = "")
    {
        var owned = OwnedProcess.Start(
            LeavesAChild(marker), null, treeKill ? (_, _) => NonExitWin32Error : null, TrackedStart, log ?? NullLogger.Instance, callId);
        owned.ProcessOwnership.Should().Be(treeKill ? OwnedProcess.TreeKillMode : null, "precondition: the ownership mode");
        var parent = ProcessIdentity.Of(owned.Process);
        owned.Process.WaitForExit(30_000).Should().BeTrue("precondition: the script exits on its own, leaving its child");
        var leftovers = ProcessIdentity.ChildrenOf(parent);
        _reaper.Track(leftovers);
        leftovers.Should().ContainSingle("precondition: one ping is still running");
        return (owned, leftovers[0]);
    }

    /// <summary>
    /// Review rows 1-6 at the source: the script exited on its own and the service marked it, then a
    /// clock, a caller's cancel, the backstop, <c>job cancel</c> or shutdown fires during the drain.
    /// That Terminate must do nothing and say so (false) - in job mode (the child is a job member
    /// TerminateJobObject would reach) AND in tree-kill mode (where Kill(entireProcessTree) on the
    /// exited script still reaches a direct child by its parent PID, GREEN D1).
    /// </summary>
    [Theory]
    [InlineData(false, "timedOut")]
    [InlineData(false, "cancelled")]
    [InlineData(false, "shutdown")]
    [InlineData(true, "timedOut")]
    [InlineData(true, "shutdown")]
    public async Task Terminate_after_MarkExitedNormally_returns_false_and_kills_nothing(bool treeKill, string reason)
    {
        var (owned, child) = ExitedLeavingAChild(treeKill, "t-exited-" + reason);
        using var _ = owned;

        owned.MarkExitedNormally().Should().BeTrue("the script exited on its own while the call was Running");
        owned.TerminationReason.Should().BeNull("nothing terminated the call");

        owned.Terminate(reason).Should().BeFalse("a kill source that fires after the script exited on its own does nothing");
        await Task.Delay(1000);

        child.IsAlive().Should().BeTrue(
            "decision 1: a normal exit never kills what the script left running, whichever kill source fires afterwards ({0})",
            treeKill ? "tree-kill mode" : "job mode");
        owned.TerminationReason.Should().BeNull("a refused Terminate records no reason");
        owned.MarkExitedNormally().Should().BeFalse("the transition happens once");
    }

    /// <summary>
    /// The opposite order: a Terminate that won while Running is final. The script dying from it is
    /// not "exited normally", and the reason it recorded is what the services report
    /// (timedOut -> TimedOut result / job state, cancelled -> OCE / cancelled, shutdown -> the
    /// shutdown message).
    /// </summary>
    [Theory]
    [InlineData("timedOut")]
    [InlineData("cancelled")]
    [InlineData("shutdown")]
    public async Task MarkExitedNormally_after_Terminate_returns_false_and_keeps_the_reason(string reason)
    {
        using var owned = OwnedProcess.Start(Cmd("ping -n 61 127.0.0.1 >NUL"), null, null, TrackedStart, NullLogger.Instance, "t-term-" + reason);
        var parent = ProcessIdentity.Of(owned.Process);
        var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
        _reaper.Track(children);
        owned.TerminationReason.Should().BeNull("precondition: Running, nothing has terminated it");

        owned.Terminate(reason).Should().BeTrue("Running -> Terminated: this call did the kill");
        owned.Process.WaitForExit(10_000).Should().BeTrue("the kill ended the script");

        owned.MarkExitedNormally().Should().BeFalse("the script exited because it was terminated, not on its own");
        owned.TerminationReason.Should().Be(reason, "the winning Terminate's reason is kept");
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the job's members died with it ({0})", child.Pid);
    }

    /// <summary>Only the first Terminate kills; a later one (another source firing) returns false and does not overwrite the reason.</summary>
    [Fact]
    public async Task Second_Terminate_returns_false_and_keeps_the_first_reason()
    {
        using var owned = OwnedProcess.Start(Cmd("ping -n 61 127.0.0.1 >NUL"), null, null, TrackedStart, NullLogger.Instance, "t-twice");
        _reaper.Track(await ProcessIdentity.WaitForChildrenAsync(ProcessIdentity.Of(owned.Process), TimeSpan.FromSeconds(10)));

        owned.Terminate("cancelled").Should().BeTrue();
        owned.Terminate("timedOut").Should().BeFalse("the call is already Terminated");
        owned.Terminate("shutdown").Should().BeFalse();

        owned.TerminationReason.Should().Be("cancelled", "the first (winning) reason is the one reported");
    }

    /// <summary>
    /// The race the lock exists for: the service sees the exit (MarkExitedNormally) at the same moment
    /// a clock / cancel / shutdown fires (Terminate). Exactly one transition wins, and the recorded
    /// reason agrees with the winner - never "exited normally" with a reason, never two winners.
    /// </summary>
    [Fact]
    public async Task Concurrent_Terminate_and_MarkExitedNormally_have_exactly_one_winner()
    {
        var winners = new Dictionary<string, int> { ["exited"] = 0, ["timedOut"] = 0, ["shutdown"] = 0 };
        for (int i = 0; i < 25; i++)
        {
            using var owned = OwnedProcess.Start(Cmd("echo raced"), null, null, TrackedStart, NullLogger.Instance, "t-race-" + i);
            owned.Process.WaitForExit(30_000).Should().BeTrue("precondition: the script has exited, as when the service races its own exit check");

            using var start = new Barrier(3);
            var mark = Task.Run(() => { start.SignalAndWait(); return owned.MarkExitedNormally(); });
            var clock = Task.Run(() => { start.SignalAndWait(); return owned.Terminate("timedOut"); });
            var shutdown = Task.Run(() => { start.SignalAndWait(); return owned.Terminate("shutdown"); });
            var results = await Task.WhenAll(mark, clock, shutdown);

            results.Count(r => r).Should().Be(1, "exactly one transition out of Running wins (iteration {0}: mark={1} timedOut={2} shutdown={3})",
                i, results[0], results[1], results[2]);
            var winner = results[0] ? "exited" : results[1] ? "timedOut" : "shutdown";
            owned.TerminationReason.Should().Be(winner == "exited" ? null : winner,
                "the recorded reason is the winner's (iteration {0})", i);
            winners[winner]++;
        }
        winners.Values.Sum().Should().Be(25);
    }

    // ==== P1-R1 · F7: the tree-kill fallback is the ownership mode, never "the job is gone" =======

    /// <summary>
    /// Job mode with a child started BEFORE the assignment, so it is outside the job (the documented
    /// ownership boundary). A tree kill would reach it by parent PID; a job-mode termination must not.
    /// </summary>
    private (OwnedProcess Owned, ProcessIdentity Parent, ProcessIdentity Escaped) JobModeWithAnEscapedChild(string callId)
    {
        ProcessIdentity? escaped = null;
        var owned = OwnedProcess.Start(
            Cmd("ping -n 61 127.0.0.1 >NUL"), null,
            (job, p) =>
            {
                var parent = ProcessIdentity.Of(p);
                var sw = Stopwatch.StartNew();
                IReadOnlyList<ProcessIdentity> kids;
                while ((kids = ProcessIdentity.ChildrenOf(parent)).Count == 0 && sw.Elapsed < TimeSpan.FromSeconds(10))
                    Thread.Sleep(50);
                _reaper.Track(kids);
                kids.Should().ContainSingle("precondition: cmd started its ping before the assignment");
                escaped = kids[0];
                return job.Assign(p);
            },
            TrackedStart, NullLogger.Instance, callId);
        owned.ProcessOwnership.Should().BeNull("precondition: the assignment succeeded, so this is job mode");
        return (owned, ProcessIdentity.Of(owned.Process), escaped!);
    }

    /// <summary>Job mode owns the job's members and nothing else: Terminate from Running kills the script, not the escaped child.</summary>
    [Fact]
    public async Task Job_mode_Terminate_kills_job_members_only()
    {
        var (owned, parent, escaped) = JobModeWithAnEscapedChild("t-jobonly");
        using var _ = owned;

        owned.Terminate("timedOut").Should().BeTrue();

        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the script was a job member");
        await Task.Delay(500);
        escaped.IsAlive().Should().BeTrue("a job-mode termination is TerminateJobObject only; it never falls back to Kill(entireProcessTree)");
    }

    /// <summary>
    /// Review F7, sequential: Dispose ends the state machine. A Terminate after it - a clock, a cancel or
    /// shutdown racing the call's own cleanup - returns false in either mode.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminate_after_Dispose_returns_false(bool treeKill)
    {
        var owned = OwnedProcess.Start(
            Cmd("ping -n 61 127.0.0.1 >NUL"), null, treeKill ? (_, _) => NonExitWin32Error : null, TrackedStart, NullLogger.Instance, "t-after-dispose");
        _reaper.Track(await ProcessIdentity.WaitForChildrenAsync(ProcessIdentity.Of(owned.Process), TimeSpan.FromSeconds(10)));

        owned.Dispose();

        owned.Terminate("shutdown").Should().BeFalse("after Dispose every Terminate is a no-op");
        owned.TerminationReason.Should().BeNull("and records nothing");
    }

    /// <summary>
    /// Review F7, concurrent: Dispose clears the job reference before it closes the job and the
    /// process handle. A Terminate that read "no job" in that window used to take the tree-kill path
    /// on a job-mode call - reaching, by parent PID, a child the job never owned. Whichever of the
    /// two wins, the escaped child survives and at most one Terminate reports a kill.
    /// </summary>
    [Fact]
    public async Task Terminate_racing_Dispose_never_tree_kills_in_job_mode()
    {
        for (int i = 0; i < 8; i++)
        {
            var (owned, _, escaped) = JobModeWithAnEscapedChild("t-race-dispose-" + i);

            using var start = new Barrier(2);
            var dispose = Task.Run(() => { start.SignalAndWait(); owned.Dispose(); });
            var terminate = Task.Run(() => { start.SignalAndWait(); return owned.Terminate("shutdown"); });
            await Task.WhenAll(dispose, terminate);
            _ = await terminate;

            await Task.Delay(300);
            escaped.IsAlive().Should().BeTrue(
                "iteration {0}: a job-mode call never takes the tree-kill path, even when Terminate races Dispose", i);
            owned.Terminate("timedOut").Should().BeFalse("iteration {0}: after Dispose, Terminate is a no-op", i);
            escaped.KillIfAlive();
        }
    }

    // ==== P1-R1 · F5: a detach that fails is logged, and the count is still reported =============

    /// <summary>
    /// When KILL_ON_JOB_CLOSE cannot be cleared (<c>ProcessJob.Detach</c> returns false) the child must
    /// still outlive the call: the job is kept open, the live count is reported, and ONE warning is
    /// logged - the call id, never the command. Forced through the <c>Detacher</c> seam.
    /// </summary>
    [Fact]
    public async Task Failed_detach_logs_one_warning_and_still_reports_the_live_count()
    {
        var marker = "wmcp-secret-" + Guid.NewGuid().ToString("N");
        var log = new CapturingLogger("WindowsMcp.Services.OwnedProcess");
        var (owned, child) = ExitedLeavingAChild(treeKill: false, "t-detach-fails", log, marker);
        var detachCalls = 0;
        owned.Detacher = _ => { Interlocked.Increment(ref detachCalls); return false; };
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "precondition: job mode started cleanly");

        owned.MarkExitedNormally().Should().BeTrue();
        owned.DetachLeftovers().Should().Be(1, "the live count is reported even though the detach failed");

        detachCalls.Should().Be(1, "DetachLeftovers detaches through the Detacher seam");
        var warning = log.Entries.Where(e => e.Level >= LogLevel.Warning).Should()
            .ContainSingle("a failed detach is logged once").Subject;
        warning.Text.Should().Contain("t-detach-fails", "the line names the call");
        warning.Text.Should().NotContain(marker, "and never the command");

        owned.Terminate("shutdown").Should().BeFalse("the call has exited normally; nothing is killed");
        owned.Dispose();
        await Task.Delay(1000);
        child.IsAlive().Should().BeTrue(
            "a job whose flag could not be cleared is kept open, so neither Terminate nor Dispose kills the child reported as left running");
    }

    // ==== P1-R1 GREEN · decisions 2 and 3 =========================================================

    /// <summary>
    /// Decision 2: the script has exited on its own but the service has not yet recorded it (its
    /// wait continuation is still pending) when a kill source fires. That exit belongs to the script:
    /// Terminate returns false, records nothing and kills nothing - in job mode (the child is a job
    /// member) and in tree-kill mode (Kill(entireProcessTree) on the exited parent still reaches a
    /// direct child by its parent PID) - and MarkExitedNormally still wins afterwards.
    /// </summary>
    [Theory]
    [InlineData(false, "timedOut")]
    [InlineData(false, "cancelled")]
    [InlineData(false, "shutdown")]
    [InlineData(true, "cancelled")]
    public async Task Terminate_after_the_process_exited_but_before_MarkExitedNormally_returns_false_and_kills_nothing(bool treeKill, string reason)
    {
        var (owned, child) = ExitedLeavingAChild(treeKill, "t-exited-unmarked-" + reason);
        using var _ = owned;
        owned.TerminationReason.Should().BeNull("precondition: still Running, nothing has terminated it");

        owned.Terminate(reason).Should().BeFalse(
            "the process has already exited on its own; an exit the service has not recorded yet still belongs to the script");
        owned.TerminationReason.Should().BeNull("a refused Terminate records no reason");
        await Task.Delay(1000);
        child.IsAlive().Should().BeTrue(
            "decision 2: a kill source that fires after the script exited, before MarkExitedNormally, kills nothing ({0})",
            treeKill ? "tree-kill mode" : "job mode");

        owned.MarkExitedNormally().Should().BeTrue("the state was left Running, so the script's own exit still wins");
        owned.DetachLeftovers().Should().Be(treeKill ? 0 : 1,
            treeKill ? "tree-kill mode owns no job to count" : "the child is still a live job member, detached and reported");
    }

    /// <summary>
    /// Decision 3: DetachLeftovers acts only after MarkExitedNormally. Called while the state is still
    /// Running - the script has exited and left a live child in the job - it returns 0 and does not
    /// detach: the Detacher is never called, and the job (KILL_ON_JOB_CLOSE still set) still owns the
    /// child, so Dispose kills it.
    /// </summary>
    [Fact]
    public async Task DetachLeftovers_before_MarkExitedNormally_returns_zero_and_detaches_nothing()
    {
        var (owned, child) = ExitedLeavingAChild(treeKill: false, "t-detach-running");
        var detachCalls = 0;
        owned.Detacher = j => { Interlocked.Increment(ref detachCalls); return j.Detach(); };

        owned.DetachLeftovers().Should().Be(0, "decision 3: no detach (and no count) unless the state is ExitedNormally");
        detachCalls.Should().Be(0, "nothing was detached from Running");

        owned.Dispose();
        (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue(
            "the job was never detached, so closing it (KILL_ON_JOB_CLOSE) kills the child it still owns");
    }
}
