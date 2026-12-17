using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace WindowsMcp.Tests.Fixtures;

// P1 (process lifecycle) test plumbing: process identities that survive PID reuse, the
// pipe-holding fixture, a recording Launcher seam, cheap child trees, a capturing logger and the
// WindowsMcp.Timing record parser. Nothing here injects input; every process a test creates is
// tracked by PID plus creation time and killed in teardown (ProcessReaper).

/// <summary>
/// A process named by PID <b>and</b> creation time, so a check or a kill can never land on an
/// unrelated process that reused the PID (P8-C). Never matched by image name.
/// </summary>
internal sealed record ProcessIdentity(int Pid, DateTime CreatedUtc, string Name = "")
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1);

    public static ProcessIdentity Of(Process process) =>
        new(process.Id, process.StartTime.ToUniversalTime(), SafeName(process));

    public static ProcessIdentity OfPid(int pid)
    {
        using var p = Process.GetProcessById(pid);
        return Of(p);
    }

    private static string SafeName(Process p)
    {
        try { return p.ProcessName; }
        catch (InvalidOperationException) { return ""; }
    }

    private bool Matches(Process p) =>
        (p.StartTime.ToUniversalTime() - CreatedUtc).Duration() <= Tolerance;

    public bool IsAlive()
    {
        try
        {
            using var p = Process.GetProcessById(Pid);
            return !p.HasExited && Matches(p);
        }
        catch (ArgumentException) { return false; }          // no such PID
        catch (InvalidOperationException) { return false; }  // exited while we looked
        catch (Win32Exception) { return false; }             // not ours to inspect, so not ours
    }

    public async Task<bool> WaitUntilDeadAsync(TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (IsAlive())
        {
            if (sw.Elapsed > limit) return false;
            await Task.Delay(100);
        }
        return true;
    }

    public void KillIfAlive()
    {
        try
        {
            using var p = Process.GetProcessById(Pid);
            if (!p.HasExited && Matches(p)) p.Kill();
        }
        catch (ArgumentException) { /* gone */ }
        catch (InvalidOperationException) { /* exited meanwhile */ }
        catch (Win32Exception) { /* exiting, or not ours */ }
    }

    /// <summary>
    /// The live children of <paramref name="parent"/> (by ParentProcessId, created after it, so a
    /// reused parent PID cannot adopt strangers). conhost.exe is left out: it is console plumbing
    /// that exits with its last client, not a process the command started.
    /// </summary>
    public static IReadOnlyList<ProcessIdentity> ChildrenOf(ProcessIdentity parent)
    {
        var found = new List<ProcessIdentity>();
        using var searcher = new ManagementObjectSearcher(
            $"SELECT ProcessId, CreationDate, Name FROM Win32_Process WHERE ParentProcessId = {parent.Pid}");
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using var mo = (ManagementObject)o;
            var name = (string?)mo["Name"] ?? "";
            if (name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)) continue;
            var created = ManagementDateTimeConverter.ToDateTime((string)mo["CreationDate"]).ToUniversalTime();
            if (created < parent.CreatedUtc - Tolerance) continue;
            found.Add(new ProcessIdentity((int)(uint)mo["ProcessId"], created, name));
        }
        return found;
    }

    /// <summary>Polls until <paramref name="parent"/> has at least one (non-conhost) child.</summary>
    public static async Task<IReadOnlyList<ProcessIdentity>> WaitForChildrenAsync(ProcessIdentity parent, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var children = ChildrenOf(parent);
            if (children.Count > 0) return children;
            if (sw.Elapsed > limit)
            {
                children.Should().NotBeEmpty("process {0} should have started a child within {1}", parent.Pid, limit);
                return children;
            }
            await Task.Delay(100);
        }
    }
}

/// <summary>Kills every tracked process (by identity) at the end of a test, pass or fail.</summary>
internal sealed class ProcessReaper : IDisposable
{
    private readonly ConcurrentQueue<ProcessIdentity> _tracked = new();

    public ProcessIdentity Track(ProcessIdentity identity)
    {
        _tracked.Enqueue(identity);
        return identity;
    }

    public void Track(IEnumerable<ProcessIdentity> identities)
    {
        foreach (var identity in identities) _tracked.Enqueue(identity);
    }

    public void Dispose()
    {
        foreach (var identity in _tracked.Reverse()) identity.KillIfAlive();
    }
}

/// <summary>
/// The committed pipe-holding fixture (P1-X1, P8-C): <c>Assets/pipe-holding-fixture.ps1</c>, and the
/// few variants the P1 rows need, built from the same text so they cannot drift from it.
/// </summary>
internal static class PipeHoldingFixture
{
    public static string AssetPath => Path.Combine(AppContext.BaseDirectory, "Assets", "pipe-holding-fixture.ps1");

    private static readonly Regex ChildLine = new(
        @"FIXTURE-CHILD pid=(?<pid>\d+) created=(?<created>\S+)", RegexOptions.CultureInvariant);

    /// <param name="childSeconds">How long the child lives (the asset's is 20).</param>
    /// <param name="childHoldsPipe">
    /// true: the asset's <c>cmd /c start /b</c>, which inherits the redirected handles and holds the
    /// pipe. false: <c>Start-Process -WindowStyle Hidden</c> (ShellExecute, no inherited handles), so
    /// the pipes close normally while the child stays alive - "complete output, live descendant".
    /// Measured 2026-12-16: a <c>start /b ... &gt;NUL</c> redirect does NOT release the pipe (every
    /// inheritable handle is inherited), so the redirect cannot be used for this variant.
    /// </param>
    /// <param name="parentSleepsAfterSeconds">0: the parent exits after 'done' (the asset). Otherwise it then sleeps, so a clock or a cancel ends it.</param>
    public static string Script(int childSeconds = 20, bool childHoldsPipe = true, int parentSleepsAfterSeconds = 0)
    {
        File.Exists(AssetPath).Should().BeTrue("the fixture is copied beside the tests ({0})", AssetPath);
        var lines = File.ReadAllText(AssetPath).Replace("\r\n", "\n").Split('\n').ToList();
        var launch = lines.FindIndex(l => l.StartsWith("cmd /c \"start /b powershell", StringComparison.Ordinal));
        launch.Should().BeGreaterThanOrEqualTo(0, "the fixture starts its child with 'cmd /c start /b'; the variants edit that line");
        lines[launch].Should().Contain("Start-Sleep 20 # $marker", "the variants edit the child's sleep");

        lines[launch] = childHoldsPipe
            ? lines[launch].Replace("Start-Sleep 20 #", $"Start-Sleep {childSeconds} #", StringComparison.Ordinal)
            : $"Start-Process -FilePath powershell.exe -ArgumentList \"-NoProfile -Command `\"Start-Sleep {childSeconds} # $marker`\"\" -WindowStyle Hidden";
        if (parentSleepsAfterSeconds > 0)
            lines.Add($"Start-Sleep -Seconds {parentSleepsAfterSeconds}");
        return string.Join("\n", lines);
    }

    /// <summary>powershell.exe running <paramref name="script"/>, every stream redirected (the service's shape).</summary>
    public static ProcessStartInfo StartInfo(string script) => new(
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    public static ProcessIdentity? TryParseChild(string? stdout)
    {
        if (stdout is null) return null;
        var m = ChildLine.Match(stdout);
        if (!m.Success) return null;
        var created = DateTime.Parse(m.Groups["created"].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            .ToUniversalTime();
        return new ProcessIdentity(int.Parse(m.Groups["pid"].Value, CultureInfo.InvariantCulture), created, "powershell.exe");
    }

    public static ProcessIdentity ParseChild(string? stdout)
    {
        var child = TryParseChild(stdout);
        child.Should().NotBeNull(
            "the fixture prints 'FIXTURE-CHILD pid=<n> created=<utc>' before its parent exits (P1-X1); stdout was:\n{0}", stdout);
        return child!;
    }
}

/// <summary>Cheap real process trees for the seam tests: cmd.exe and one ping child, no input, no window.</summary>
internal static class CheapProcesses
{
    private static ProcessStartInfo Cmd(string args) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c " + args)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    /// <summary>cmd.exe whose child ping.exe lives about <paramref name="seconds"/> seconds.</summary>
    public static Process PingTree(int seconds) => Process.Start(Cmd($"ping -n {seconds + 1} 127.0.0.1 >NUL"))!;

    /// <summary>cmd.exe that prints 'cheap' and exits at once.</summary>
    public static Process ExitsAtOnce() => Process.Start(Cmd("echo cheap"))!;

    /// <summary>cmd.exe running <paramref name="args"/> (after <c>/d /c</c>), every stream redirected.</summary>
    public static Process CmdLine(string args) => Process.Start(Cmd(args))!;
}

/// <summary>
/// P1-R1: a cheap drain-window fixture (cmd.exe + ping.exe, no powershell.exe), so a test can fire a
/// kill source while a call or job is inside its 2 s drain after the script exited ON ITS OWN.
/// cmd waits ~1 s first (so it is in its job before it starts anything), then starts a ping with
/// <c>start /b</c> and no redirect - it inherits the redirected stdout/stderr and holds them for
/// <c>childSeconds</c>, so the drain runs its full grace - then optionally waits
/// <c>exitAfterSeconds</c> more and exits with <c>exitCode</c>. The child is the only live
/// (non-conhost) child of cmd once cmd has exited.
/// </summary>
internal static class DrainHolder
{
    public static string Args(int childSeconds = 30, int exitAfterSeconds = 0, int exitCode = 0, string marker = "")
    {
        var tail = exitAfterSeconds > 0 ? $"ping -n {exitAfterSeconds + 1} 127.0.0.1 >NUL & " : "";
        var tag = marker.Length > 0 ? $"echo {marker}>NUL & " : "";
        return $"{tag}ping -n 2 127.0.0.1 >NUL & start \"\" /b ping -n {childSeconds + 1} 127.0.0.1 & {tail}exit {exitCode}";
    }

    /// <summary>
    /// Waits for the first launched process (the cmd) to exit, then returns - and tracks - the one
    /// child it left running. Call it while the drain is in progress: the child is alive then.
    /// </summary>
    public static async Task<(ProcessIdentity Parent, ProcessIdentity Child, TimeSpan ParentExitedAt)> LeftoverAsync(
        LaunchRecorder launches, ProcessReaper reaper, TimeSpan limit)
    {
        var parent = await launches.FirstAsync(limit);
        var exitedAt = await launches.FirstExitedAsync(limit);
        var children = ProcessIdentity.ChildrenOf(parent);
        reaper.Track(children);
        children.Should().ContainSingle("precondition: the drain-holder's cmd left exactly one ping running (found {0})",
            string.Join(", ", children.Select(c => c.Name + ":" + c.Pid)));
        return (parent, children[0], exitedAt);
    }
}

/// <summary>
/// A <c>Launcher</c> seam (P1 step 3) that counts launches, records every launched identity (and
/// tracks it for teardown), and timestamps the first launched process's exit on its own handle,
/// so a test can measure "returned within the grace of the parent exiting" independently of the
/// service's own clocks.
/// </summary>
internal sealed class LaunchRecorder
{
    private readonly Func<ProcessStartInfo, Process> _start;
    private readonly ProcessReaper _reaper;
    private readonly ConcurrentQueue<ProcessIdentity> _launched = new();
    private readonly ConcurrentQueue<ProcessStartInfo> _startInfos = new();
    private readonly TaskCompletionSource<ProcessIdentity> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<TimeSpan> _firstExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;

    private LaunchRecorder(Func<ProcessStartInfo, Process> start, ProcessReaper reaper)
    {
        _start = start;
        _reaper = reaper;
    }

    public static LaunchRecorder Real(ProcessReaper reaper) => new(psi => Process.Start(psi)!, reaper);

    public static LaunchRecorder PingTree(ProcessReaper reaper, int seconds = 60) => new(_ => CheapProcesses.PingTree(seconds), reaper);

    public static LaunchRecorder ExitsAtOnce(ProcessReaper reaper) => new(_ => CheapProcesses.ExitsAtOnce(), reaper);

    /// <summary>Every launch runs <c>cmd /d /c <paramref name="args"/></c> instead of the service's powershell.exe.</summary>
    public static LaunchRecorder CmdLine(ProcessReaper reaper, string args) => new(_ => CheapProcesses.CmdLine(args), reaper);

    /// <summary>One clock for every timestamp a test compares.</summary>
    public Stopwatch Clock { get; } = Stopwatch.StartNew();

    public int Count => Volatile.Read(ref _count);

    public IReadOnlyList<ProcessIdentity> Launched => _launched.ToArray();

    public IReadOnlyList<ProcessStartInfo> StartInfos => _startInfos.ToArray();

    public Process Launch(ProcessStartInfo psi)
    {
        var process = _start(psi);
        Interlocked.Increment(ref _count);
        _startInfos.Enqueue(psi);
        var identity = _reaper.Track(ProcessIdentity.Of(process));
        _launched.Enqueue(identity);
        if (_first.TrySetResult(identity))
            _ = WatchExitAsync(process.Id);
        return process;
    }

    private async Task WatchExitAsync(int pid)
    {
        try
        {
            // Our own handle: the service owns (and disposes) the Process it was given.
            using var watcher = Process.GetProcessById(pid);
            await watcher.WaitForExitAsync();
        }
        catch (ArgumentException) { /* already gone */ }
        catch (InvalidOperationException) { /* already gone */ }
        _firstExited.TrySetResult(Clock.Elapsed);
    }

    public async Task<ProcessIdentity> FirstAsync(TimeSpan limit)
    {
        var done = await Task.WhenAny(_first.Task, Task.Delay(limit));
        done.Should().BeSameAs(_first.Task,
            "the service must start its child through the Launcher seam (P1); it was not called within {0}", limit);
        return await _first.Task;
    }

    /// <summary>When the first launched process exited, on <see cref="Clock"/>.</summary>
    public async Task<TimeSpan> FirstExitedAsync(TimeSpan limit)
    {
        var done = await Task.WhenAny(_firstExited.Task, Task.Delay(limit));
        done.Should().BeSameAs(_firstExited.Task, "the first launched process should have exited within {0}", limit);
        return await _firstExited.Task;
    }
}

/// <summary>A held seam: <see cref="Enter"/> is the seam body; the test waits for it and releases it.</summary>
internal sealed class SeamHold
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The first call holds until <see cref="Release"/>; later calls pass straight through.</summary>
    public Task Enter()
    {
        if (Interlocked.Increment(ref _calls) != 1) return Task.CompletedTask;
        _entered.TrySetResult();
        return _released.Task;
    }

    public Task Enter(string _) => Enter();

    public async Task WaitEnteredAsync(string seam, TimeSpan limit)
    {
        var done = await Task.WhenAny(_entered.Task, Task.Delay(limit));
        done.Should().BeSameAs(_entered.Task, "the service must await the {0} seam (P1); it was not reached within {1}", seam, limit);
    }

    public void Release() => _released.TrySetResult();
}

internal sealed record LogEntry(string Category, LogLevel Level, string Message, string? Exception)
{
    public string Text => Exception is null ? Message : Message + "\n" + Exception;
}

/// <summary>Records every entry with its category, level, rendered message and exception text.</summary>
internal sealed class CapturingLogger : ILogger
{
    private readonly string _category;
    private readonly ConcurrentQueue<LogEntry> _sink;

    public CapturingLogger(string category, ConcurrentQueue<LogEntry>? sink = null)
    {
        _category = category;
        _sink = sink ?? new ConcurrentQueue<LogEntry>();
    }

    public IReadOnlyList<LogEntry> Entries => _sink.ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
        => _sink.Enqueue(new LogEntry(_category, logLevel, formatter(state, exception), exception?.ToString()));
}

/// <summary>An <see cref="ILoggerFactory"/> whose loggers all record into one list, by category.</summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<LogEntry> _sink = new();

    public IReadOnlyList<LogEntry> Entries => _sink.ToArray();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _sink);

    public void AddProvider(ILoggerProvider provider) { }

    public void Dispose() { }
}

/// <summary>
/// One <c>WindowsMcp.Timing</c> record (P8-D), parsed from the agreed message template:
/// <c>Timing {CallId} queueMs={QueueMs} execMs={ExecMs} drainMs={DrainMs} cleanupMs={CleanupMs}
/// outcome={Outcome} outputIncomplete={OutputIncomplete} childrenLeftRunning={ChildrenLeftRunning}</c>.
/// </summary>
internal sealed record TimingRecord(
    string CallId, double QueueMs, double ExecMs, double DrainMs, double CleanupMs,
    string Outcome, bool OutputIncomplete, int ChildrenLeftRunning)
{
    private static readonly Regex Shape = new(
        @"^Timing (?<id>\S+) queueMs=(?<q>[0-9.]+) execMs=(?<e>[0-9.]+) drainMs=(?<d>[0-9.]+) cleanupMs=(?<c>[0-9.]+) " +
        @"outcome=(?<o>\w+) outputIncomplete=(?<oi>\w+) childrenLeftRunning=(?<n>\d+)$",
        RegexOptions.CultureInvariant);

    public static TimingRecord? TryParse(string message)
    {
        var m = Shape.Match(message);
        if (!m.Success) return null;
        static double D(Group g) => double.Parse(g.Value, CultureInfo.InvariantCulture);
        return new TimingRecord(
            m.Groups["id"].Value, D(m.Groups["q"]), D(m.Groups["e"]), D(m.Groups["d"]), D(m.Groups["c"]),
            m.Groups["o"].Value, bool.Parse(m.Groups["oi"].Value),
            int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>The timing records among <paramref name="entries"/> (Information level only).</summary>
    public static IReadOnlyList<TimingRecord> In(IEnumerable<LogEntry> entries) =>
        entries.Where(e => e.Level == LogLevel.Information)
               .Select(e => TryParse(e.Message))
               .OfType<TimingRecord>()
               .ToArray();

    /// <summary>Waits (bounded) until <paramref name="count"/> records are present, then returns them.</summary>
    public static async Task<IReadOnlyList<TimingRecord>> AwaitAsync(Func<IEnumerable<LogEntry>> entries, int count, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (In(entries()).Count < count && sw.Elapsed < limit)
            await Task.Delay(50);
        return In(entries());
    }
}

/// <summary>The <c>winmcp-*.ps1</c> temp scripts the services write for oversized commands.</summary>
internal static class TempScriptFiles
{
    /// <summary>A command too long for -EncodedCommand (so it takes the temp-file path), tagged with <paramref name="marker"/>.</summary>
    public static string Oversized(string tail, string marker) =>
        "# " + marker + "\n" +
        string.Join("\n", Enumerable.Range(0, 1500).Select(i => $"# filler comment line {i} ----------")) +
        "\n" + tail;

    public static string[] Containing(string marker) =>
        Directory.EnumerateFiles(Path.GetTempPath(), "winmcp-*.ps1")
            .Where(f =>
            {
                try { return File.ReadAllText(f).Contains(marker, StringComparison.Ordinal); }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            })
            .ToArray();

    public static void DeleteContaining(string marker)
    {
        foreach (var file in Containing(marker))
        {
            try { File.Delete(file); }
            catch (IOException) { /* best effort */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }
}

/// <summary>
/// Classes whose tests write or look for <c>winmcp-*.ps1</c> temp scripts run one at a time:
/// <c>PowerShellServiceTests</c>' F14 rows diff the temp directory across a call, so a job test
/// writing its own temp script at the same moment would show up as their leftover.
/// </summary>
[CollectionDefinition(Name)]
public sealed class PowerShellTempScriptCollection
{
    public const string Name = "winmcp temp scripts";
}

internal static class Eventually
{
    public static async Task<bool> TrueAsync(Func<bool> condition, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > limit) return false;
            await Task.Delay(50);
        }
        return true;
    }
}
