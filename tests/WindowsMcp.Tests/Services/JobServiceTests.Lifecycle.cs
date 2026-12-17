using System.ComponentModel;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 (process lifecycle) rows for <see cref="JobService"/>: the bounded drain (step 1), the per-job
/// job object and tree-kill fallback (step 2), atomic admission (step 3, WMCP-01) and one shutdown
/// lifecycle (step 4, WMCP-10).
/// <para>
/// Seam rows use <c>AfterReserve</c> / <c>AfterLaunch</c> to hold a start inside the window, and a
/// cheap cmd.exe + ping.exe tree through <c>Launcher</c>; the rows that need PowerShell semantics
/// (the pipe-holding fixture, a real command's side effect) run powershell.exe. Every process a test
/// creates is tracked by PID plus creation time and killed in teardown. Nothing injects input.
/// </para>
/// <para>
/// Joined to <see cref="PowerShellTempScriptCollection"/>: several rows write oversized commands, so
/// a temp script exists, and <c>PowerShellServiceTests</c>' F14 rows diff <c>%TEMP%</c>.
/// </para>
/// </summary>
[Collection(PowerShellTempScriptCollection.Name)]
public sealed partial class JobServiceTests
{
    private static readonly TimeSpan SeamBudget = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan LaunchBudget = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan GracePlusOne = TimeSpan.FromSeconds(3);

    /// <summary>A Win32 error that is not "the process already exited": ERROR_NO_SYSTEM_RESOURCES.</summary>
    private const int NonExitWin32Error = 1450;

    private const string NotStarted = "The server is shutting down; the job was not started.";

    private const string StartedThenTerminated = "The server is shutting down; the job was started and then terminated.";

    private static JobService Jobs(int maxRunning = 8, TimeSpan? backstop = null, ILogger? log = null, ILogger? timing = null)
        => new(log ?? NullLogger.Instance, backstop, maxRunning, 32, 1_000_000, timing);

    private static async Task<bool> CompletesWithin(Task task, TimeSpan limit)
        => await Task.WhenAny(task, Task.Delay(limit)) == task;

    // ==== Step 1 · the bounded drain ============================================================

    /// <summary>
    /// WMCP-03 for jobs: <c>MonitorAsync</c> read to end-of-stream with no bound, so a grandchild
    /// holding the pipe kept the job "running" - and its slot taken - for the grandchild's life.
    /// </summary>
    [Fact]
    public async Task Job_whose_child_holds_the_pipe_completes_and_frees_its_slot()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.Real(reaper);
        using var svc = Jobs(maxRunning: 1);
        svc.Launcher = launches.Launch;

        var info = await svc.StartAsync(PipeHoldingFixture.Script(childSeconds: 60));
        var monitor = svc.WhenCompleted(info.Id)!;
        var completedAt = monitor.ContinueWith(_ => launches.Clock.Elapsed, TaskContinuationOptions.ExecuteSynchronously);
        (await CompletesWithin(monitor, TimeSpan.FromSeconds(150))).Should().BeTrue("the job finishes");

        var output = svc.GetOutput(info.Id)!;
        var status = svc.GetStatus(info.Id)!;
        var child = reaper.Track(PipeHoldingFixture.ParseChild(output.Stdout));

        status.State.Should().Be("completed", "the script exited 0; capture being incomplete does not change that");
        status.OutputIncomplete.Should().BeTrue("the child still held the output open when the grace ran out");
        output.OutputIncomplete.Should().BeTrue();
        status.ChildrenLeftRunning.Should().Be(1, "the fixture's child is alive in the job when the parent exits");
        output.Stdout.Should().Contain("done");
        child.IsAlive().Should().BeTrue("the job completed without waiting for the child to let go of the pipe");

        var parentExitedAt = await launches.FirstExitedAsync(TimeSpan.FromSeconds(5));
        ((await completedAt) - parentExitedAt).Should().BeLessThan(GracePlusOne,
            "the job reaches its final state within grace + 1 s of the parent exiting");

        var next = await svc.StartAsync("'slot free'");
        next.State.Should().Be("running", "maxRunning is 1, so the slot was reusable");
        await svc.WhenCompleted(next.Id)!;
    }

    [Fact]
    public async Task Job_timing_record_uses_the_job_id()
    {
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = Jobs(timing: timing);

        var info = await svc.StartAsync("'x'");
        await svc.WhenCompleted(info.Id)!;

        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 1, TimeSpan.FromSeconds(5));
        var record = records.Should().ContainSingle("one record per job").Subject;
        record.CallId.Should().Be(info.Id, "a job's record is keyed by its job id");
        record.Outcome.Should().Be("completed");
    }

    [Fact]
    public async Task Cancelled_job_timing_record_says_cancelled()
    {
        var timing = new CapturingLogger("WindowsMcp.Timing");
        using var svc = Jobs(timing: timing);

        var info = await svc.StartAsync("Start-Sleep -Seconds 60");
        svc.Cancel(info.Id).Should().BeTrue();
        await svc.WhenCompleted(info.Id)!;

        var records = await TimingRecord.AwaitAsync(() => timing.Entries, 1, TimeSpan.FromSeconds(5));
        records.Should().ContainSingle(r => r.CallId == info.Id).Which.Outcome.Should().Be("cancelled");
    }

    // ==== Step 2 · a job object per job, and the tree-kill fallback ============================

    [Fact]
    public async Task Assignment_failure_runs_in_tree_kill_mode_and_says_so()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var log = new CapturingLogger("WindowsMcp.Services.JobService");
        var secret = "wmcp-secret-" + Guid.NewGuid().ToString("N");
        using var svc = Jobs(backstop: TimeSpan.FromSeconds(6), log: log);
        svc.Assigner = (_, _) => NonExitWin32Error;
        svc.Launcher = launches.Launch;

        var info = await svc.StartAsync($"'{secret}'; Start-Sleep -Seconds 60");
        info.ProcessOwnership.Should().Be("treeKill", "the start reports the weaker guarantee");
        var parent = await launches.FirstAsync(LaunchBudget);
        var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(5));
        reaper.Track(children);

        (await CompletesWithin(svc.WhenCompleted(info.Id)!, TimeSpan.FromSeconds(30))).Should().BeTrue("the backstop ends it");

        var status = svc.GetStatus(info.Id)!;
        status.State.Should().Be("timedOut", "the job still ran, until its backstop");
        status.ProcessOwnership.Should().Be("treeKill");
        svc.GetOutput(info.Id)!.ProcessOwnership.Should().Be("treeKill");
        (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("Kill(entireProcessTree) reached child {0}", child.Pid);

        var line = log.Entries.Where(e => e.Level >= LogLevel.Warning).Should().ContainSingle("one stderr line for the job").Subject;
        (line.Text.Contains("1450", StringComparison.Ordinal)
         || line.Text.Contains(new Win32Exception(NonExitWin32Error).Message, StringComparison.OrdinalIgnoreCase))
            .Should().BeTrue("the line names the Win32 error; it was: {0}", line.Text);
        log.Entries.Should().NotContain(e => e.Text.Contains(secret, StringComparison.Ordinal), "and never the command");
    }

    /// <summary>
    /// <c>job cancel</c> and the backstop kill every member of the job - including the fixture's
    /// orphan, whose parent exited before, which a tree kill cannot reach (P1-X2).
    /// </summary>
    [Theory]
    [InlineData("cancel")]
    [InlineData("backstop")]
    public async Task Cancel_terminates_every_member(string how)
    {
        using var reaper = new ProcessReaper();
        using var svc = Jobs(backstop: how == "backstop" ? TimeSpan.FromSeconds(45) : null);

        var info = await svc.StartAsync(PipeHoldingFixture.Script(childSeconds: 180, parentSleepsAfterSeconds: 180));
        var named = await Eventually.TrueAsync(
            () => PipeHoldingFixture.TryParseChild(svc.GetOutput(info.Id)?.Stdout) is not null, TimeSpan.FromSeconds(44));
        var orphan = reaper.Track(PipeHoldingFixture.ParseChild(svc.GetOutput(info.Id)?.Stdout));
        named.Should().BeTrue();

        if (how == "cancel") svc.Cancel(info.Id).Should().BeTrue();
        (await CompletesWithin(svc.WhenCompleted(info.Id)!, TimeSpan.FromSeconds(60))).Should().BeTrue();

        svc.GetStatus(info.Id)!.State.Should().Be(how == "cancel" ? "cancelled" : "timedOut");
        (await orphan.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue(
            "TerminateJobObject reaches the orphaned grandchild; a tree kill leaves it running");
    }

    // ==== Step 3 · atomic admission (WMCP-01) ===================================================

    [Fact]
    public async Task Concurrent_starts_cannot_exceed_the_limit_while_one_is_starting()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var hold = new SeamHold();
        using var svc = Jobs(maxRunning: 1);
        svc.Launcher = launches.Launch;
        svc.AfterReserve = hold.Enter;
        try
        {
            var first = svc.StartAsync("Start-Sleep -Seconds 60");
            await hold.WaitEnteredAsync("AfterReserve", SeamBudget);

            var sw = Stopwatch.StartNew();
            var refused1 = await Record.ExceptionAsync(() => svc.StartAsync("'second'"));
            var refused2 = await Record.ExceptionAsync(() => svc.StartAsync("'third'"));
            sw.Stop();

            foreach (var refused in new[] { refused1, refused2 })
                refused.Should().BeOfType<InvalidOperationException>()
                    .Which.Message.Should().StartWith("Job limit reached (1 running, max 1)",
                        "the count includes the start that is reserved but not yet registered");
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "refusal is immediate");
            hold.Calls.Should().Be(1, "a refused start reserves nothing");
            launches.Count.Should().Be(0, "nothing has launched while the first start is held");

            hold.Release();
            var info = await first.WaitAsync(SeamBudget);
            info.State.Should().Be("running");
            launches.Count.Should().Be(1);
            svc.List().Should().ContainSingle();
        }
        finally
        {
            hold.Release();
        }
    }

    [Fact]
    public async Task Barrier_released_starts_respect_the_limit()
    {
        using var svc = Jobs(maxRunning: 3);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => { await go.Task; return await svc.StartAsync("Start-Sleep -Seconds 60"); }))
            .ToArray();

        go.SetResult();
        try { await Task.WhenAll(starts); }
        catch (InvalidOperationException) { /* the refusals are counted below */ }

        var accepted = starts.Where(t => t.IsCompletedSuccessfully).ToArray();
        var refused = starts.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException).ToArray();

        accepted.Should().HaveCount(3, "never more than maxRunning jobs exist, counting starting ones");
        refused.Should().HaveCount(5).And.AllSatisfy(e =>
            e.Should().BeOfType<InvalidOperationException>().Which.Message.Should().StartWith("Job limit reached"));
        svc.List().Should().HaveCount(3);
    }

    /// <summary>A start that fails after reserving (preparation or launch) frees its reservation exactly once.</summary>
    [Theory]
    [InlineData("prepare")]
    [InlineData("launch")]
    public async Task Failed_start_releases_its_reservation(string where)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        using var svc = Jobs(maxRunning: 1);
        var calls = 0;
        if (where == "prepare")
        {
            svc.AfterReserve = _ => Interlocked.Increment(ref calls) == 1
                ? Task.FromException(new IOException("preparation failed"))
                : Task.CompletedTask;
            svc.Launcher = launches.Launch;
        }
        else
        {
            svc.Launcher = psi => Interlocked.Increment(ref calls) == 1
                ? throw new Win32Exception(2)
                : launches.Launch(psi);
        }

        var failed = await Record.ExceptionAsync(() => svc.StartAsync("'first'"));

        failed.Should().NotBeNull("the {0} seam threw", where);
        failed.Should().BeOfType(where == "prepare" ? typeof(IOException) : typeof(Win32Exception));
        svc.List().Should().BeEmpty("nothing was registered");

        var next = await svc.StartAsync("Start-Sleep -Seconds 60");
        next.State.Should().Be("running", "the failed start released its reservation, so the only slot is free");
        calls.Should().Be(2);
        launches.Count.Should().Be(1);
    }

    [Fact]
    public async Task Cancelled_start_releases_its_reservation_and_temp_script()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var marker = "wmcp-p1-" + Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource();
        using var svc = Jobs(maxRunning: 1);
        svc.Launcher = launches.Launch;
        var reserved = 0;
        svc.AfterReserve = _ =>
        {
            if (Interlocked.Increment(ref reserved) == 1) cts.Cancel();
            return Task.CompletedTask;
        };
        try
        {
            var thrown = await Record.ExceptionAsync(() => svc.StartAsync(TempScriptFiles.Oversized("Start-Sleep -Seconds 60", marker), cts.Token));

            reserved.Should().Be(1, "the start reached AfterReserve");
            thrown.Should().BeAssignableTo<OperationCanceledException>("the caller cancelled inside the window");
            launches.Count.Should().Be(0, "a cancelled start launches no process");
            svc.List().Should().BeEmpty();
            TempScriptFiles.Containing(marker).Should().BeEmpty("and leaves no temp script");

            var next = await svc.StartAsync("Start-Sleep -Seconds 60");
            next.State.Should().Be("running", "the reservation was released, so the only slot is free");
        }
        finally
        {
            TempScriptFiles.DeleteContaining(marker);
        }
    }

    // ==== Step 4 · one lifecycle for shutdown (WMCP-10) =========================================

    /// <summary>
    /// Shutdown wins (P1-A): a start held after its reservation, Dispose begins, admission closes;
    /// released, the start reaches the launch gate, sees shutdown, launches nothing and says so.
    /// </summary>
    [Fact]
    public async Task Start_that_loses_to_shutdown_launches_nothing()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.Real(reaper);
        var hold = new SeamHold();
        var marker = "wmcp-p1-" + Guid.NewGuid().ToString("N");
        var sideEffect = Path.Combine(Path.GetTempPath(), marker + ".marker");
        var svc = Jobs(maxRunning: 1);
        svc.Launcher = launches.Launch;
        svc.AfterReserve = hold.Enter;
        try
        {
            var start = svc.StartAsync(
                TempScriptFiles.Oversized($"New-Item -ItemType File -Path '{sideEffect}' | Out-Null; Start-Sleep -Seconds 60", marker));
            await hold.WaitEnteredAsync("AfterReserve", SeamBudget);

            var dispose = Task.Run(svc.Dispose);
            // Admission is closed once a fresh start is refused as disposed. maxRunning is 1, so a
            // probe that slipped in before Dispose would be refused by the limit, never launched.
            var admissionClosed = false;
            var probing = Stopwatch.StartNew();
            while (!admissionClosed && probing.Elapsed < TimeSpan.FromSeconds(5))
            {
                var probe = await Record.ExceptionAsync(() => svc.StartAsync("'probe'"));
                admissionClosed = probe is ObjectDisposedException;
                if (!admissionClosed) await Task.Delay(50);
            }
            admissionClosed.Should().BeTrue("Dispose closes admission: a fresh start is refused as disposed");
            (await CompletesWithin(dispose, TimeSpan.FromSeconds(3))).Should().BeTrue(
                "a start that is only reserved needs no waiting");

            hold.Release();
            var thrown = await Record.ExceptionAsync(() => start.WaitAsync(SeamBudget));

            thrown.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(NotStarted);
            launches.Count.Should().Be(0, "the Launcher was never called");
            await Task.Delay(500);
            File.Exists(sideEffect).Should().BeFalse("the command never ran");
            TempScriptFiles.Containing(marker).Should().BeEmpty("the prepared temp script was deleted");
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
    /// Launch wins (P1-A, the opposite order): a start that already launched is waited for, registers,
    /// and is then terminated by the same Dispose. The caller gets a normal JobInfo - the job ran.
    /// </summary>
    [Fact]
    public async Task Start_that_wins_the_launch_is_terminated_by_shutdown()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var hold = new SeamHold();
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.AfterLaunch = hold.Enter;
        try
        {
            var start = svc.StartAsync("Start-Sleep -Seconds 60");
            await hold.WaitEnteredAsync("AfterLaunch", SeamBudget);
            var parent = await launches.FirstAsync(SeamBudget);
            var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
            reaper.Track(children);

            var dispose = Task.Run(svc.Dispose);
            await Task.Delay(500);
            dispose.IsCompleted.Should().BeFalse("Dispose waits for a start that won the launch gate");

            hold.Release();
            var info = await start.WaitAsync(SeamBudget);
            (await CompletesWithin(dispose, TimeSpan.FromSeconds(10))).Should().BeTrue();

            info.Pid.Should().Be(parent.Pid, "the caller gets a normal JobInfo for the process that ran");
            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("Dispose terminated the winner");
            foreach (var child in children)
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("child {0} was a member", child.Pid);
            var status = svc.GetStatus(info.Id);
            if (status is not null)
                status.State.Should().BeOneOf(["cancelled", "timedOut", "failed"], "a terminated job is not left 'running'");
        }
        finally
        {
            hold.Release();
            svc.Dispose();
        }
    }

    /// <summary>Dispose never waits while holding the lock the starts it waits for need.</summary>
    [Fact]
    public async Task Dispose_waits_without_holding_the_lock()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var hold = new SeamHold();
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.AfterLaunch = hold.Enter;
        try
        {
            var start = svc.StartAsync("Start-Sleep -Seconds 60");
            await hold.WaitEnteredAsync("AfterLaunch", SeamBudget);

            var dispose = Task.Run(svc.Dispose);
            await Task.Delay(300);
            dispose.IsCompleted.Should().BeFalse("precondition: Dispose is waiting for the launching start");

            var list = Task.Run(() => svc.List());
            var status = Task.Run(() => svc.GetStatus("j999"));
            (await CompletesWithin(list, TimeSpan.FromSeconds(1))).Should().BeTrue("List() is not blocked by a waiting Dispose");
            (await CompletesWithin(status, TimeSpan.FromSeconds(1))).Should().BeTrue("nor is GetStatus()");

            hold.Release();
            _ = await Record.ExceptionAsync(() => start.WaitAsync(SeamBudget));
            await dispose.WaitAsync(SeamBudget);
        }
        finally
        {
            hold.Release();
            svc.Dispose();
        }
    }

    [Fact]
    public async Task Late_winner_after_the_shutdown_bound_terminates_itself()
        => await LateWinnerTerminatesItselfAsync(treeKill: false);

    [Fact]
    public async Task Late_winner_in_tree_kill_mode_terminates_itself()
        => await LateWinnerTerminatesItselfAsync(treeKill: true);

    /// <summary>
    /// A winner still launching after Dispose's bounded wait: its registration sees shutdown,
    /// terminates itself through the same path as every other termination (job object, or the tree
    /// in tree-kill mode), deletes its temp script and says it ran and was terminated.
    /// </summary>
    private async Task LateWinnerTerminatesItselfAsync(bool treeKill)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var hold = new SeamHold();
        var marker = "wmcp-p1-" + Guid.NewGuid().ToString("N");
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.AfterLaunch = hold.Enter;
        svc.ShutdownLaunchWait = TimeSpan.FromMilliseconds(500);
        if (treeKill) svc.Assigner = (_, _) => NonExitWin32Error;
        try
        {
            var start = svc.StartAsync(TempScriptFiles.Oversized("Start-Sleep -Seconds 60", marker));
            await hold.WaitEnteredAsync("AfterLaunch", SeamBudget);
            var parent = await launches.FirstAsync(SeamBudget);
            var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
            reaper.Track(children);

            var dispose = Task.Run(svc.Dispose);
            (await CompletesWithin(dispose, TimeSpan.FromSeconds(5))).Should().BeTrue(
                "Dispose's wait for launching starts is bounded (ShutdownLaunchWait)");
            start.IsCompleted.Should().BeFalse("precondition: the winner is still held past the bound");

            hold.Release();
            var thrown = await Record.ExceptionAsync(() => start.WaitAsync(SeamBudget));

            thrown.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(StartedThenTerminated,
                "the message says it ran, because it did");
            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the late winner terminated its own process");
            foreach (var child in children)
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("and child {0}", child.Pid);
            TempScriptFiles.Containing(marker).Should().BeEmpty("and deleted its temp script");
        }
        finally
        {
            hold.Release();
            svc.Dispose();
            TempScriptFiles.DeleteContaining(marker);
        }
    }

    /// <summary>
    /// Registered running jobs are all terminated by Dispose within 5 s - including an orphaned
    /// grandchild a tree kill cannot reach (the fixture with its parent still sleeping).
    /// </summary>
    [Fact]
    public async Task Dispose_terminates_running_jobs()
    {
        using var reaper = new ProcessReaper();
        var svc = Jobs();
        try
        {
            var plain = await svc.StartAsync("Start-Sleep -Seconds 120");
            var plainId = reaper.Track(ProcessIdentity.OfPid(plain.Pid));
            var fixture = await svc.StartAsync(PipeHoldingFixture.Script(childSeconds: 180, parentSleepsAfterSeconds: 180));
            var fixtureId = reaper.Track(ProcessIdentity.OfPid(fixture.Pid));
            (await Eventually.TrueAsync(
                () => PipeHoldingFixture.TryParseChild(svc.GetOutput(fixture.Id)?.Stdout) is not null, LaunchBudget))
                .Should().BeTrue("precondition: the fixture named its child");
            var orphan = reaper.Track(PipeHoldingFixture.ParseChild(svc.GetOutput(fixture.Id)!.Stdout));

            var sw = Stopwatch.StartNew();
            svc.Dispose();

            foreach (var (what, id) in new[] { ("plain job", plainId), ("fixture parent", fixtureId), ("orphaned grandchild", orphan) })
                (await id.WaitUntilDeadAsync(TimeSpan.FromSeconds(5) - sw.Elapsed)).Should().BeTrue(
                    "Dispose terminates every registered job's members within 5 s ({0})", what);

            // P1-R1 decision 1: shutdown terminates through Terminate("cancelled") - there is no
            // separate shutdown state - and Dispose has waited for the monitors that write it.
            foreach (var (what, id) in new[] { ("plain job", plain.Id), ("fixture", fixture.Id) })
                svc.GetStatus(id)!.State.Should().Be("cancelled", "a job shutdown terminated reads 'cancelled' once Dispose returns ({0})", what);
        }
        finally
        {
            svc.Dispose();
        }
    }

    /// <summary>Tree-kill-mode jobs (assignment or job creation failed) have no job object; Dispose still kills their trees.</summary>
    [Theory]
    [InlineData("assign")]
    [InlineData("create")]
    public async Task Dispose_terminates_tree_kill_mode_jobs(string failure)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        if (failure == "assign") svc.Assigner = (_, _) => NonExitWin32Error;
        else svc.JobFactory = () => throw new Win32Exception(NonExitWin32Error);
        try
        {
            var info = await svc.StartAsync("Start-Sleep -Seconds 60");
            info.ProcessOwnership.Should().Be("treeKill");
            var parent = await launches.FirstAsync(SeamBudget);
            var children = await ProcessIdentity.WaitForChildrenAsync(parent, TimeSpan.FromSeconds(10));
            reaper.Track(children);

            svc.Dispose();

            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("Kill(entireProcessTree) on the job's process");
            foreach (var child in children)
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("and its child {0}", child.Pid);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task Start_after_dispose_is_refused()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var hold = new SeamHold();
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.AfterReserve = hold.Enter;
        svc.Dispose();

        Func<Task> act = () => svc.StartAsync("'never'");

        await act.Should().ThrowAsync<ObjectDisposedException>();
        hold.Calls.Should().Be(0, "a refused start reserves nothing");
        launches.Count.Should().Be(0);
    }

    // ==== GREEN · a start that fails after its process launched =================================

    /// <summary>
    /// A start whose process is already running when it fails (here: the <c>AfterLaunch</c> seam
    /// throws, standing in for anything between <c>Process.Start</c> and registration) never
    /// registers, so nothing else will ever end that process: the start terminates it itself, frees
    /// its reservation and its launch count, and deletes its temp script.
    /// </summary>
    [Theory]
    [InlineData("io", false)]
    [InlineData("cancelled", false)]
    [InlineData("io", true)]
    public async Task Start_that_fails_after_launch_terminates_its_process_and_frees_its_slot(string how, bool treeKill)
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var marker = "wmcp-p1-" + Guid.NewGuid().ToString("N");
        var svc = Jobs(maxRunning: 1);
        svc.Launcher = launches.Launch;
        svc.ShutdownLaunchWait = TimeSpan.FromSeconds(20);
        if (treeKill) svc.Assigner = (_, _) => NonExitWin32Error;
        var calls = 0;
        svc.AfterLaunch = _ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException(how == "io" ? new IOException("after launch") : new OperationCanceledException())
            : Task.CompletedTask;
        try
        {
            var failing = Stopwatch.StartNew();
            var thrown = await Record.ExceptionAsync(() => svc.StartAsync(TempScriptFiles.Oversized("Start-Sleep -Seconds 60", marker)));
            failing.Stop();

            thrown.Should().BeAssignableTo(how == "io" ? typeof(IOException) : typeof(OperationCanceledException),
                "the failure reaches the caller unchanged");
            failing.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4),
                "the start terminates its process at once; it does not wait out the process's 60 s or its own 5 s exit wait");
            var parent = launches.Launched.Should().ContainSingle("precondition: the process was launched").Subject;
            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue(
                "a start that launched and then failed terminates what it launched");
            foreach (var child in ProcessIdentity.ChildrenOf(parent))
            {
                reaper.Track(child);
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("and its child {0}", child.Pid);
            }
            svc.List().Should().BeEmpty("nothing was registered");
            TempScriptFiles.Containing(marker).Should().BeEmpty("the temp script is deleted on this path too");

            var next = await svc.StartAsync("'slot free'");
            next.State.Should().Be("running", "the reservation was released, so the only slot is free");

            var sw = Stopwatch.StartNew();
            svc.Dispose();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10),
                "the failed start released its launch count, so Dispose does not sit out its 20 s wait for launching starts");
        }
        finally
        {
            svc.Dispose();
            TempScriptFiles.DeleteContaining(marker);
        }
    }

    /// <summary>The same failure while Dispose is waiting for the start: the release wakes Dispose at once.</summary>
    [Fact]
    public async Task Start_that_fails_after_launch_while_Dispose_waits_ends_the_wait()
    {
        using var reaper = new ProcessReaper();
        var launches = LaunchRecorder.PingTree(reaper, 60);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = Jobs();
        svc.Launcher = launches.Launch;
        svc.ShutdownLaunchWait = TimeSpan.FromSeconds(20);
        svc.AfterLaunch = _ =>
        {
            entered.TrySetResult();
            return afterLaunch.Task;
        };
        try
        {
            var start = svc.StartAsync("Start-Sleep -Seconds 60");
            (await CompletesWithin(entered.Task, SeamBudget)).Should().BeTrue("precondition: the start is held after its launch");
            var parent = await launches.FirstAsync(SeamBudget);

            var dispose = Task.Run(svc.Dispose);
            await Task.Delay(300);
            dispose.IsCompleted.Should().BeFalse("precondition: Dispose is waiting for the launched start");

            afterLaunch.SetException(new IOException("after launch"));
            (await CompletesWithin(dispose, TimeSpan.FromSeconds(5))).Should().BeTrue(
                "the failed start signalled Dispose's wait; Dispose did not sit out ShutdownLaunchWait (20 s)");

            var thrown = await Record.ExceptionAsync(() => start.WaitAsync(SeamBudget));
            thrown.Should().BeOfType<IOException>();
            (await parent.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the start terminated what it launched");
            foreach (var child in ProcessIdentity.ChildrenOf(parent))
            {
                reaper.Track(child);
                (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("and its child {0}", child.Pid);
            }
        }
        finally
        {
            afterLaunch.TrySetResult();
            svc.Dispose();
        }
    }

    /// <summary>The DI constructor routes the per-job timing record to <c>WindowsMcp.Timing</c>, like the foreground service's.</summary>
    [Fact]
    public async Task Di_constructor_sends_job_timing_records_to_the_WindowsMcp_Timing_category()
    {
        using var factory = new CapturingLoggerFactory();
        using var svc = new JobService(factory.CreateLogger<JobService>(), factory);

        var info = await svc.StartAsync("'x'");
        await svc.WhenCompleted(info.Id)!;

        var records = await TimingRecord.AwaitAsync(
            () => factory.Entries.Where(e => e.Category == "WindowsMcp.Timing"), 1, TimeSpan.FromSeconds(5));
        records.Should().ContainSingle().Which.CallId.Should().Be(info.Id);
        TimingRecord.In(factory.Entries.Where(e => e.Category != "WindowsMcp.Timing")).Should().BeEmpty(
            "the record goes to the timing category only, not the service's own");
    }
}
