using System.Diagnostics;
using System.Globalization;
using System.Management;
using FluentAssertions;

namespace WindowsMcp.Tests.Fixtures;

/// <summary>
/// P1 review round 2 (N1): a child left running that inherited the call's stdout or stderr and
/// KEEPS WRITING. A Windows anonymous pipe holds about 4 KB, so once nothing reads our end the
/// child blocks in its next write and freezes; when a GC then finalizes our abandoned handle it gets
/// a broken pipe. Decision 1 ("left running, never killed") only holds if our end keeps being read
/// (and is closed only at end of stream).
/// <para>
/// The child is one cmd.exe running <c>chatty.cmd</c> from a per-test temp directory: an unthrottled
/// loop of builtins only (no ping, so it is the single live job member and <c>ChildrenLeftRunning</c>
/// is exactly 1), writing 40 lines (~2.4 KB) per iteration to the chosen stream and the iteration
/// number to <c>hb.txt</c> before each batch. Measured 2026-12-16: ~1 MB/s and ~600 heartbeats/s
/// while read, so "at least 64 KB" arrives in well under a second and a frozen child is visible as
/// a heartbeat that stops moving. A throttled writer would need a sleeping child process (ping),
/// which would make the job count 2 most of the time.
/// </para>
/// <para>
/// The child is found by the per-test GUID in its command line (never by image name alone) and
/// identified by PID plus creation time; the test tracks it in its <see cref="ProcessReaper"/>.
/// <see cref="Dispose"/> deletes the directory (best effort, after the reaper has run - declare this
/// fixture BEFORE the reaper so it is disposed after it).
/// </para>
/// </summary>
internal sealed class ChattyChild : IDisposable
{
    /// <summary>Text every chatty line carries; a test checks the expected stream received it.</summary>
    public const string LineMarker = "wmcp-n1-padding";

    private readonly string _marker = "wmcp-n1-" + Guid.NewGuid().ToString("N");

    public ChattyChild(bool toStderr = false)
    {
        Dir = Path.Combine(Path.GetTempPath(), _marker);
        Directory.CreateDirectory(Dir);
        var redirect = toStderr ? ">&2 " : "";
        File.WriteAllText(ChattyPath,
            "@echo off\r\n" +
            "for /L %%i in (1,1,500000) do (\r\n" +
            $"  >\"{HeartbeatPath}\" echo %%i\r\n" +
            $"  for /L %%j in (1,1,40) do {redirect}echo %%i.%%j-{LineMarker}-padding-padding-padding-padding\r\n" +
            ")\r\n" +
            "exit\r\n");
        // An intermediate that starts the chatty child and exits at once, so the child is an
        // orphan: Process.Kill(entireProcessTree:true) walks parent PIDs and cannot reach it (P1-X2).
        File.WriteAllText(OrphanerPath,
            "@echo off\r\n" +
            $"start \"\" /b cmd /d /c \"{ChattyPath}\"\r\n" +
            "exit\r\n");
    }

    public string Dir { get; }

    public string HeartbeatPath => Path.Combine(Dir, "hb.txt");

    private string ChattyPath => Path.Combine(Dir, "chatty.cmd");

    private string OrphanerPath => Path.Combine(Dir, "orphaner.cmd");

    /// <summary>
    /// cmd args (after <c>/d /c</c>) for a script that waits ~1 s (so it is in its job before it starts
    /// anything), starts the chatty child with <c>start /b</c> (inheriting stdout and stderr), and exits 0.
    /// </summary>
    public string NormalExitArgs() =>
        $"ping -n 2 127.0.0.1 >NUL & start \"\" /b cmd /d /c \"{ChattyPath}\" & exit 0";

    /// <summary>
    /// cmd args for a script that orphans the chatty child (through an intermediate that exits) and then
    /// sleeps <paramref name="hangSeconds"/>, so a clock ends the call while the orphan holds the pipe.
    /// </summary>
    public string OrphanThenHangArgs(int hangSeconds) =>
        $"start \"\" /b cmd /d /c \"{OrphanerPath}\" & ping -n {hangSeconds + 1} 127.0.0.1 >NUL";

    /// <summary>The running chatty cmd.exe (its command line ends with this test's chatty.cmd).</summary>
    public async Task<ProcessIdentity> FindAsync(TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var found = Query();
            if (found is not null) return found;
            if (sw.Elapsed > limit)
            {
                found.Should().NotBeNull("the chatty child ({0}) should have started within {1}", ChattyPath, limit);
                return found!;
            }
            await Task.Delay(100);
        }
    }

    private ProcessIdentity? Query()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT ProcessId, CreationDate, CommandLine FROM Win32_Process WHERE Name = 'cmd.exe' AND CommandLine LIKE '%" + _marker + "%'");
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using var mo = (ManagementObject)o;
            var commandLine = ((string?)mo["CommandLine"] ?? "").TrimEnd().TrimEnd('"');
            if (!commandLine.EndsWith("chatty.cmd", StringComparison.OrdinalIgnoreCase)) continue; // the parent or the orphaner
            var created = ManagementDateTimeConverter.ToDateTime((string)mo["CreationDate"]).ToUniversalTime();
            return new ProcessIdentity((int)(uint)mo["ProcessId"], created, "cmd.exe");
        }
        return null;
    }

    /// <summary>
    /// The heartbeat (the iteration the child last started). The file is rewritten hundreds of
    /// times a second, so a read can see it empty or locked; retried for up to 2 s.
    /// </summary>
    public async Task<long?> ReadHeartbeatAsync()
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(2))
        {
            try
            {
                using var stream = new FileStream(HeartbeatPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var text = (await reader.ReadToEndAsync()).Trim();
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var beat)) return beat;
            }
            catch (IOException) { /* being rewritten */ }
            catch (UnauthorizedAccessException) { /* being rewritten */ }
            await Task.Delay(20);
        }
        return null;
    }

    /// <summary>
    /// N1: the child keeps writing for at least 3 s after the call (or job) has returned, across a
    /// full GC with finalizers, and is alive at the end. A frozen child (nobody reads our end of the
    /// pipe, so its ~4 KB buffer is full) shows a heartbeat that stops; a child whose pipe was
    /// finalized shut dies or stops at the GC.
    /// </summary>
    public async Task ShouldKeepWritingAsync(ProcessIdentity child, string afterWhat)
    {
        var h0 = await ReadHeartbeatAsync();
        h0.Should().NotBeNull("precondition: the chatty child writes its heartbeat ({0})", HeartbeatPath);

        await Task.Delay(1000);
        var h1 = await ReadHeartbeatAsync();
        h1.Should().BeGreaterThan(h0!.Value,
            "N1: the child left running must keep writing 1 s after {0}; a heartbeat stuck at {1} means it is blocked "
            + "on a full pipe that nothing reads any more (decision 1: left running, never frozen)", afterWhat, h0);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await Task.Delay(1000);
        var h2 = await ReadHeartbeatAsync();
        h2.Should().BeGreaterThan(h1!.Value,
            "N1: a GC with finalizers must not close our end of the pipe under a child that is still writing ({0})", afterWhat);

        await Task.Delay(1200);
        var h3 = await ReadHeartbeatAsync();
        h3.Should().BeGreaterThan(h2!.Value, "the child is still writing more than 3 s after {0}", afterWhat);

        child.IsAlive().Should().BeTrue("the child left running is alive after {0} and a GC", afterWhat);
    }

    public void Dispose()
    {
        // The reaper has killed the child by now; its last write to hb.txt can still be closing.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}
