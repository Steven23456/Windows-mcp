using System.Diagnostics;
using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 step 2: <see cref="ProcessJob"/>, the Win32 job object each <c>powershell</c> call and each
/// background job owns. Real job objects and real processes (cmd.exe + ping.exe, and the committed
/// pipe-holding fixture); every process is tracked by PID plus creation time and killed in
/// teardown. Nothing here injects input.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ProcessJobTests : IDisposable
{
    private readonly ProcessReaper _reaper = new();

    public void Dispose() => _reaper.Dispose();

    /// <summary>Starts a cmd.exe + ping.exe tree, assigns it to <paramref name="job"/>, and returns both identities.</summary>
    private async Task<(Process Parent, ProcessIdentity ParentId, IReadOnlyList<ProcessIdentity> Children)> AssignedPingTreeAsync(ProcessJob job)
    {
        var parent = CheapProcesses.PingTree(60);
        var parentId = _reaper.Track(ProcessIdentity.Of(parent));
        job.Assign(parent).Should().Be(0, "assigning a live process we started succeeds (0 = no Win32 error)");
        var children = await ProcessIdentity.WaitForChildrenAsync(parentId, TimeSpan.FromSeconds(10));
        _reaper.Track(children);
        return (parent, parentId, children);
    }

    [Fact]
    public void Create_returns_a_job_with_no_members()
    {
        using var job = ProcessJob.Create();

        job.ActiveProcesses.Should().Be(0);
    }

    [Fact]
    public async Task Active_count_tracks_members()
    {
        using var job = ProcessJob.Create();
        var (parent, _, children) = await AssignedPingTreeAsync(job);
        using var _p = parent;

        job.ActiveProcesses.Should().BeGreaterThanOrEqualTo(2,
            "cmd.exe and the ping.exe it started after assignment are both members - a child joins its parent's job");

        job.Terminate();

        (await Eventually.TrueAsync(() => job.ActiveProcesses == 0, TimeSpan.FromSeconds(5)))
            .Should().BeTrue("Terminate ends every member, and the count says so");
        parent.WaitForExit(5000).Should().BeTrue();
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("child {0} was a member", child.Pid);
    }

    /// <summary>
    /// P1-X2 says <c>Kill(entireProcessTree:true)</c> cannot reach a grandchild whose parent already
    /// exited (it walks live parent links). The job object can: membership is inherited at creation
    /// and does not depend on the parent being alive.
    /// </summary>
    [Fact]
    public async Task Terminate_kills_an_orphaned_grandchild()
    {
        using var job = ProcessJob.Create();
        using var parent = Process.Start(PipeHoldingFixture.StartInfo(PipeHoldingFixture.Script(childSeconds: 120)))!;
        _reaper.Track(ProcessIdentity.Of(parent));
        job.Assign(parent).Should().Be(0);
        parent.StandardInput.Close();
        _ = parent.StandardError.ReadToEndAsync();   // drained so the child never blocks on a full stderr pipe

        // The child holds the pipe, so read line by line rather than to the end.
        ProcessIdentity? child = null;
        var budget = Stopwatch.StartNew();
        while (child is null && budget.Elapsed < TimeSpan.FromSeconds(120))
        {
            var line = await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(120));
            if (line is null) break;
            child = PipeHoldingFixture.TryParseChild(line);
        }
        child.Should().NotBeNull("the fixture prints 'FIXTURE-CHILD pid=<n> created=<utc>' before its parent exits (P1-X1)");
        var orphan = _reaper.Track(child!);

        (await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ContinueWith(t => t.IsCompletedSuccessfully))
            .Should().BeTrue("the fixture's parent exits right after naming its child");
        orphan.IsAlive().Should().BeTrue("precondition: the grandchild outlived its parent (an orphan)");

        job.Terminate();

        (await orphan.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue(
            "TerminateJobObject reaches the orphan, which a tree kill cannot");
        (await Eventually.TrueAsync(() => job.ActiveProcesses == 0, TimeSpan.FromSeconds(5))).Should().BeTrue();
    }

    /// <summary>
    /// KILL_ON_JOB_CLOSE is set from creation: closing the only handle with the flag still set
    /// kills the members. This is what takes an attached tree down with a server that dies.
    /// </summary>
    [Fact]
    public async Task Dispose_with_kill_on_close_still_set_kills_the_members()
    {
        var job = ProcessJob.Create();
        var (parent, _, children) = await AssignedPingTreeAsync(job);
        using var _p = parent;

        job.Dispose();

        parent.WaitForExit(5000).Should().BeTrue("closing the handle with KILL_ON_JOB_CLOSE set kills the members");
        foreach (var child in children)
            (await child.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("child {0} was a member", child.Pid);

        // After Dispose the wrapper is inert: no throw, nothing counted.
        job.Terminate();
        job.ActiveProcesses.Should().Be(0, "ActiveProcesses is 0 after Dispose");
    }

    /// <summary>
    /// The deliberate detach (the plan's decision): clear the flag, THEN close. Windows cannot move a
    /// process out of a job, so this is the only way a member outlives the handle.
    /// </summary>
    [Fact]
    public async Task Detach_clears_kill_on_close_before_closing()
    {
        var job = ProcessJob.Create();
        var (parent, parentId, children) = await AssignedPingTreeAsync(job);
        using var _p = parent;

        job.Detach();
        await Task.Delay(1000);

        parent.HasExited.Should().BeFalse("a detached member keeps running after the handle is closed");
        parentId.IsAlive().Should().BeTrue();
        foreach (var child in children)
            child.IsAlive().Should().BeTrue("child {0} was detached with its parent", child.Pid);
        job.ActiveProcesses.Should().Be(0, "the wrapper has no handle after Detach");
        job.LiveChildProcesses().Should().Be(0,
            "the server no longer owns the detached processes, so it counts none of them although they are alive");

        job.Terminate();
        await Task.Delay(500);
        parent.HasExited.Should().BeFalse("Terminate after Detach is a no-op: the server no longer owns those processes");
        job.Dispose();
        await Task.Delay(500);
        parent.HasExited.Should().BeFalse("and Dispose after Detach does not kill them either");
    }

    // ==== GREEN · LiveChildProcesses and Assign edges ===========================================

    /// <summary>ping.exe started directly (no cmd parent), with its own windowless console.</summary>
    private Process StartPing(int seconds)
    {
        var ping = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), $"-n {seconds + 1} 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        _reaper.Track(ProcessIdentity.Of(ping));
        return ping;
    }

    /// <summary>The conhost.exe a console program was given (its child, by parent PID and creation time).</summary>
    private static async Task<ProcessIdentity?> ConsoleHostOfAsync(ProcessIdentity owner, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < limit)
        {
            using (var searcher = new System.Management.ManagementObjectSearcher(
                       $"SELECT ProcessId, CreationDate FROM Win32_Process WHERE ParentProcessId = {owner.Pid} AND Name = 'conhost.exe'"))
            using (var results = searcher.Get())
            {
                foreach (var o in results)
                {
                    using var mo = (System.Management.ManagementObject)o;
                    var created = System.Management.ManagementDateTimeConverter.ToDateTime((string)mo["CreationDate"]).ToUniversalTime();
                    if (created < owner.CreatedUtc - TimeSpan.FromSeconds(1)) continue;
                    return new ProcessIdentity((int)(uint)mo["ProcessId"], created, "conhost.exe");
                }
            }
            await Task.Delay(100);
        }
        return null;
    }

    /// <summary>
    /// P1 decision on problem #1: a member started with its own console brings a conhost.exe into the
    /// job. The raw <c>ActiveProcesses</c> counts it; <c>LiveChildProcesses</c> - what
    /// <c>ChildrenLeftRunning</c> reports and what decides the detach - must not.
    /// </summary>
    [Fact]
    public async Task Live_child_count_leaves_out_console_hosts()
    {
        using var job = ProcessJob.Create();
        using var ping = StartPing(60);
        var pingId = ProcessIdentity.Of(ping);
        var host = await ConsoleHostOfAsync(pingId, TimeSpan.FromSeconds(10));
        host.Should().NotBeNull("precondition: a console program started without a window gets its own conhost.exe");
        _reaper.Track(host!);

        job.Assign(ping).Should().Be(0);
        using (var conhost = Process.GetProcessById(host!.Pid))
            job.Assign(conhost).Should().Be(0, "precondition: the console host can be a member, as it is when a member starts it");

        job.ActiveProcesses.Should().Be(2, "precondition: the raw count includes the console host");
        job.LiveChildProcesses().Should().Be(1, "the console host is plumbing, not a process the command started");

        job.Terminate();
        (await pingId.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        (await Eventually.TrueAsync(() => job.LiveChildProcesses() == 0, TimeSpan.FromSeconds(5))).Should().BeTrue(
            "only live members are counted");
    }

    /// <summary>
    /// <c>JobObjectBasicProcessIdList</c> is read into a 32-id buffer first; a job with more members
    /// answers ERROR_MORE_DATA and the buffer must grow. A count that stops at the first page (or
    /// gives up and says 0) would report the wrong number - and could skip the detach entirely.
    /// </summary>
    [Fact]
    public async Task Live_child_count_reads_every_member_past_the_first_page()
    {
        const int Many = 40;
        using var job = ProcessJob.Create();
        // The 1-second ping first, so cmd is assigned before it starts the 40 (a child started
        // before assignment would not be a member).
        using var cmd = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c ping -n 2 127.0.0.1 >NUL & for /l %i in (1,1,{Many}) do @start \"\" /b ping -n 60 127.0.0.1 >NUL")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var cmdId = _reaper.Track(ProcessIdentity.Of(cmd));
        job.Assign(cmd).Should().Be(0);
        cmd.WaitForExit(30_000).Should().BeTrue("cmd exits once it has started the pings");

        var pings = ProcessIdentity.ChildrenOf(cmdId);
        _reaper.Track(pings);
        pings.Should().HaveCount(Many, "precondition: cmd left {0} pings running", Many);

        job.LiveChildProcesses().Should().Be(Many, "every member is counted, not only the first 32 the first query has room for");

        job.Terminate();
        foreach (var p in pings)
            (await p.WaitUntilDeadAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("ping {0} was a member", p.Pid);
    }

    [Fact]
    public void Assign_of_a_process_with_no_handle_returns_invalid_handle()
    {
        using var job = ProcessJob.Create();
        using var never = new Process();

        job.Assign(never).Should().Be(6, "ERROR_INVALID_HANDLE: a Process that never started has nothing to assign, and Assign never throws");
        job.ActiveProcesses.Should().Be(0);
    }

    [Fact]
    public async Task Assign_after_dispose_returns_invalid_handle_and_leaves_the_process_alone()
    {
        var job = ProcessJob.Create();
        job.Dispose();
        using var ping = StartPing(30);

        job.Assign(ping).Should().Be(6, "ERROR_INVALID_HANDLE: the job is gone");
        job.LiveChildProcesses().Should().Be(0, "a disposed job counts nothing");
        await Task.Delay(300);
        ping.HasExited.Should().BeFalse("a failed assignment does not touch the process");
    }

    // ==== P1-R1 · F3: an explicit breakaway still works inside the job ===========================

    /// <summary>
    /// Review F3: before P1 a script's own <c>CreateProcess(CREATE_BREAKAWAY_FROM_JOB)</c> succeeded;
    /// inside a job without JOB_OBJECT_LIMIT_BREAKAWAY_OK it fails with ERROR_ACCESS_DENIED (5). The
    /// job is created with BREAKAWAY_OK as well as KILL_ON_JOB_CLOSE - and NOT SILENT_BREAKAWAY_OK, so
    /// a plain Start-Process / child stays in the job (owned) exactly as before. Pinned on the job's
    /// own flags, so the row means the same thing whether or not the test runner's job allows a
    /// breakaway end to end (<c>PowerShellServiceTests.Explicit_breakaway_from_a_call_still_succeeds</c>).
    /// </summary>
    [Fact]
    public void Create_sets_kill_on_close_and_breakaway_ok_but_not_silent_breakaway()
    {
        using var job = ProcessJob.Create();

        var flags = JobObjectProbe.LimitFlagsOf(job);

        (flags & JobObjectProbe.KillOnJobClose).Should().Be(JobObjectProbe.KillOnJobClose,
            "KILL_ON_JOB_CLOSE: a server that dies takes its calls' processes with it (P1-X5)");
        (flags & JobObjectProbe.BreakawayOk).Should().Be(JobObjectProbe.BreakawayOk,
            "BREAKAWAY_OK: a script that explicitly asks to break away (CREATE_BREAKAWAY_FROM_JOB) may, as before P1 (F3); flags were 0x{0:X}", flags);
        (flags & JobObjectProbe.SilentBreakawayOk).Should().Be(0u,
            "SILENT_BREAKAWAY_OK would let every child escape the job, and the job would own nothing");
        flags.Should().Be(JobObjectProbe.KillOnJobClose | JobObjectProbe.BreakawayOk, "no other limit is set");
    }
}
