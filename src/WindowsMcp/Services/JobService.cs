using System.Diagnostics;
using Microsoft.Extensions.Logging;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class JobService : IJobService
{
    private sealed class Job
    {
        public required string Id { get; init; }
        public required string CommandPreview { get; init; }
        public required OwnedProcess Owned { get; init; }
        public required int Pid { get; init; }
        public required DateTime StartedAtUtc { get; init; }
        public required OutputPump Stdout { get; init; }
        public required OutputPump Stderr { get; init; }
        public required string? TempScript { get; init; }
        public required CancellationTokenSource Backstop { get; init; }
        public required PowerShellService.CallTiming Timing { get; init; }

        // Mutable state below is only touched under the service lock.
        public string State = "running";
        public DateTime? EndedAtUtc;
        public int? ExitCode;
        public bool OutputIncomplete;
        public int ChildrenLeftRunning;
        public Task Monitor = Task.CompletedTask;
    }

    private readonly ILogger _log;
    private readonly ILogger _timing;
    private readonly Dictionary<string, Job> _jobs = new();
    private readonly object _lock = new();
    private readonly TimeSpan _backstop;
    private readonly int _maxRunning;
    private readonly int _maxFinishedRetained;
    private readonly int _bufferCapChars;
    private int _seq;

    // WMCP-01 / P1-A, all under _lock: reserved starts count against the limit, and starts past
    // the launch gate are what Dispose waits for before it snapshots the jobs.
    private int _starting;
    private int _launching;
    private TaskCompletionSource? _launchDrained;
    private bool _shutdownWaitOver;
    private volatile bool _disposed;

    // Generous by design: background jobs exist FOR the long stuff (installers, DISM). The
    // backstop only guards against a genuinely runaway/hung child holding a process slot forever.
    private static readonly TimeSpan DefaultBackstop = TimeSpan.FromMinutes(60);

    public JobService(ILogger<JobService> log, ILoggerFactory loggers)
        : this((ILogger)log, timingLog: loggers.CreateLogger(PowerShellService.TimingCategory)) { }

    // Test ctor accepting non-generic ILogger + tunable limits; timingLog receives the per-job
    // timing record (when null, log does).
    internal JobService(
        ILogger log,
        TimeSpan? backstop = null,
        int maxRunning = 8,
        int maxFinishedRetained = 32,
        int bufferCapChars = 1_000_000,
        ILogger? timingLog = null)
    {
        _log = log;
        _timing = timingLog ?? log;
        _backstop = backstop ?? DefaultBackstop;
        _maxRunning = maxRunning;
        _maxFinishedRetained = maxFinishedRetained;
        _bufferCapChars = bufferCapChars;
    }

    // ---- P1 test seams (internal; null = the default behaviour) -----------------------------

    /// <summary>Default <c>ProcessJob.Create</c>; throwing = creation failure, the job runs in treeKill mode.</summary>
    internal Func<ProcessJob>? JobFactory { get; set; }

    /// <summary>Default <c>job.Assign(p)</c>; non-zero = Win32 error (not a failure when the process has exited).</summary>
    internal Func<ProcessJob, Process, int>? Assigner { get; set; }

    /// <summary>Default <c>Process.Start</c>.</summary>
    internal Func<ProcessStartInfo, Process>? Launcher { get; set; }

    /// <summary>Awaited right after the reservation, before the launch gate (arg = job id).</summary>
    internal Func<string, Task>? AfterReserve { get; set; }

    /// <summary>Awaited after Process.Start and before registration (arg = job id).</summary>
    internal Func<string, Task>? AfterLaunch { get; set; }

    /// <summary>Awaited right after the registration lock, before StartAsync returns (arg = job id).</summary>
    internal Func<string, Task>? AfterRegister { get; set; }

    /// <summary>How long Dispose waits for starts that won the launch gate to register.</summary>
    internal TimeSpan ShutdownLaunchWait { get; set; } = TimeSpan.FromSeconds(5);

    public async Task<JobInfo> StartAsync(string command, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(JobService));
        ct.ThrowIfCancellationRequested();

        var timing = new PowerShellService.CallTiming(Stopwatch.GetTimestamp());

        // WMCP-01: admission and reservation in one critical section, so starts in flight count
        // against the limit and a burst of concurrent starts cannot all pass the check.
        string id;
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(JobService));
            int running = _jobs.Values.Count(j => j.State == "running") + _starting;
            if (running >= _maxRunning)
                throw new InvalidOperationException(
                    $"Job limit reached ({running} running, max {_maxRunning}). " +
                    "Cancel a job ('job cancel') or wait for one to finish.");
            _starting++;
            id = "j" + (++_seq);
        }
        timing.GateAcquired = Stopwatch.GetTimestamp();

        bool reserved = true, launching = false, registered = false;
        string? tempScript = null;
        OwnedProcess? owned = null;
        OutputPump? stdout = null, stderr = null;
        CancellationTokenSource? backstopCts = null;
        try
        {
            if (AfterReserve is { } afterReserve) await afterReserve(id);
            ct.ThrowIfCancellationRequested();

            // Same invocation build as the foreground Powershell tool — see PowerShellInvocation.
            string arguments;
            (arguments, tempScript) = await PowerShellInvocation.BuildArgumentsAsync(command, ct);

            // P1-A launch gate: the final decision to launch and the transition to shutdown are
            // both made under _lock. Process.Start itself runs outside it.
            lock (_lock)
            {
                if (_disposed)
                    throw new InvalidOperationException("The server is shutting down; the job was not started.");
                _launching++;
                launching = true;
            }

            owned = OwnedProcess.Start(
                PowerShellInvocation.CreateStartInfo(arguments), JobFactory, Assigner, Launcher, _log, id);
            timing.Started = Stopwatch.GetTimestamp();

            if (AfterLaunch is { } afterLaunch) await afterLaunch(id);

            // GREEN A2: a caller that cancelled while the process was launching gets no job; the
            // finally block terminates what was launched and releases the reservation.
            ct.ThrowIfCancellationRequested();

            // Close stdin immediately — the script rides the command line; an open pipe would make
            // PowerShell wait for input that never comes (and stdin is redirected to keep the child
            // off our MCP JSON-RPC channel).
            owned.Process.StandardInput.Close();

            stdout = new OutputPump(owned.Process.StandardOutput, new BoundedTextBuffer(_bufferCapChars));
            stderr = new OutputPump(owned.Process.StandardError, new BoundedTextBuffer(_bufferCapChars));
            backstopCts = new CancellationTokenSource(_backstop);

            var job = new Job
            {
                Id = id,
                CommandPreview = command.Length <= 120 ? command : command[..120],
                Owned = owned,
                Pid = owned.Process.Id,
                StartedAtUtc = DateTime.UtcNow,
                Stdout = stdout,
                Stderr = stderr,
                TempScript = tempScript,
                Backstop = backstopCts,
                Timing = timing,
            };

            // The backstop (and Cancel, and Dispose) only ask the OwnedProcess to kill; it decides
            // once between that and the script's own exit, and the monitor task alone writes the
            // final state after the process actually exits, so no state is ever written twice.
            // Registered BEFORE the job becomes visible (review N2): once it is, its monitor can
            // finish and dispose the backstop at any moment.
            backstopCts.Token.Register(() => KillJob(job, "timedOut"));

            bool lateWinner;
            JobInfo info = null!;
            lock (_lock)
            {
                _starting--;
                reserved = false;
                _launching--;
                launching = false;
                if (_launching == 0) _launchDrained?.TrySetResult();

                // A winner that registers while Dispose is still waiting is in its snapshot and is
                // terminated by it. One that arrives after the wait gave up terminates itself.
                lateWinner = _shutdownWaitOver;
                if (!lateWinner)
                {
                    _jobs[id] = job;
                    // Review F8a: the monitor is in place in the same critical section that makes
                    // the job visible, so Dispose never snapshots a job it cannot wait for. Run on
                    // the pool so none of the monitor's body executes under this lock.
                    job.Monitor = Task.Run(() => MonitorAsync(job));
                    registered = true;
                    // Taken under the lock: the monitor writes the same fields under it.
                    info = Snapshot(job);
                }
            }

            if (lateWinner)
                throw new InvalidOperationException(
                    "The server is shutting down; the job was started and then terminated.");

            if (AfterRegister is { } afterRegister) await afterRegister(id);
            return info;
        }
        finally
        {
            if (!registered)
            {
                // Exactly once, on every path that did not register: the reservation, the launch
                // count, the process tree (job or tree mode), the pumps and the temp script.
                lock (_lock)
                {
                    if (reserved) _starting--;
                    if (launching)
                    {
                        _launching--;
                        if (_launching == 0) _launchDrained?.TrySetResult();
                    }
                }
                if (owned is not null)
                {
                    owned.Terminate("cancelled");
                    if (stdout is not null) _ = stdout.DrainAsync(TimeSpan.Zero);
                    if (stderr is not null) _ = stderr.DrainAsync(TimeSpan.Zero);
                    try { await owned.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch { /* best effort */ }
                    owned.Dispose();
                }
                backstopCts?.Dispose();
                DeleteTempScript(tempScript);
            }
        }
    }

    public JobInfo? GetStatus(string id)
    {
        lock (_lock)
        {
            return _jobs.TryGetValue(id, out var job) ? Snapshot(job) : null;
        }
    }

    public JobOutput? GetOutput(string id, int tailChars = 0)
    {
        Job? job;
        string state;
        int? exitCode;
        bool outputIncomplete;
        int childrenLeft;
        lock (_lock)
        {
            if (!_jobs.TryGetValue(id, out job)) return null;
            state = job.State;
            exitCode = job.ExitCode;
            outputIncomplete = job.OutputIncomplete;
            childrenLeft = job.ChildrenLeftRunning;
        }
        // A finished job's buffer was decoded once by the monitor, so Tail() is already text. A
        // running job's has not been — decode a copy on the way out (D-9). PowerShell flushes whole
        // <Objs> documents, and the decoder drops a trailing partial one, so this usually succeeds
        // mid-run; when it cannot, the raw stream passes through exactly as before.
        var stderrText = state == "running"
            ? TailOf(ClixmlStderr.Decode(job.Stderr.Buffer.Snapshot()), tailChars)
            : job.Stderr.Buffer.Tail(tailChars);

        return new JobOutput(
            job.Id, state,
            job.Stdout.Buffer.Tail(tailChars), stderrText,
            exitCode,
            job.Stdout.Buffer.TrimmedChars, job.Stderr.Buffer.TrimmedChars,
            outputIncomplete, childrenLeft, job.Owned.ProcessOwnership);
    }

    private static string TailOf(string text, int chars) =>
        chars <= 0 || chars >= text.Length ? text : text[^chars..];

    /// <summary>
    /// Rewrites a finished job's stderr buffer from CLIXML into readable text. Windows PowerShell
    /// 5.1 wraps every non-stdout stream in CLIXML when stderr is redirected; D-8 handles that for
    /// the foreground service, but a job's stream is captured incrementally and can only be decoded
    /// once it is complete. Best-effort by construction: <see cref="ClixmlStderr.Decode"/> returns
    /// the input unchanged for non-CLIXML or unparseable input, and a buffer whose head was trimmed
    /// has lost the "#&lt; CLIXML" marker, so it stays raw.
    /// </summary>
    private static void DecodeStderr(BoundedTextBuffer stderr)
    {
        var raw = stderr.Snapshot();
        if (raw.Length == 0) return;
        var decoded = ClixmlStderr.Decode(raw);
        if (!ReferenceEquals(decoded, raw) && decoded != raw) stderr.ReplaceAll(decoded);
    }

    public bool Cancel(string id)
    {
        Job? job;
        lock (_lock)
        {
            if (!_jobs.TryGetValue(id, out job) || job.State != "running") return false;
        }
        // False once the script has exited on its own: what it left running is not the job's to
        // kill (decision 1; review F4), even while the monitor is still draining.
        return KillJob(job, "cancelled");
    }

    public JobInfo[] List()
    {
        lock (_lock)
        {
            return _jobs.Values.Select(Snapshot).ToArray();
        }
    }

    /// <summary>The monitor task for a job — awaited by tests for deterministic completion. Null when unknown.</summary>
    internal Task? WhenCompleted(string id)
    {
        lock (_lock)
        {
            return _jobs.TryGetValue(id, out var job) ? job.Monitor : null;
        }
    }

    // The OwnedProcess state machine decides between this kill and the script's own exit; true
    // iff this call did the kill. The monitor reads the winner when it writes the final state.
    private static bool KillJob(Job job, string reason) => job.Owned.Terminate(reason);

    private async Task MonitorAsync(Job job)
    {
        bool outputIncomplete = false;
        int childrenLeft = 0;
        string outcome = "failed";
        try
        {
            await job.Owned.Process.WaitForExitAsync(CancellationToken.None);
            job.Timing.Exited = Stopwatch.GetTimestamp();
            int exitCode = job.Owned.Process.ExitCode;

            // Decided once: the script exited on its own unless a kill (cancel, backstop,
            // shutdown) won first. On its own, what it left running is released right now,
            // before the drain, so no later kill source and no server death can reach it.
            bool exitedOnItsOwn = job.Owned.MarkExitedNormally();
            if (exitedOnItsOwn) childrenLeft = job.Owned.DetachLeftovers();

            // WMCP-03: the drain is bounded on every path, so a process the script started that
            // still holds the pipe cannot keep the job "running" or its slot taken.
            var drains = await Task.WhenAll(
                job.Stdout.DrainAsync(OutputPump.DefaultGrace),
                job.Stderr.DrainAsync(OutputPump.DefaultGrace));
            job.Timing.Drained = Stopwatch.GetTimestamp();
            outputIncomplete = drains.Any(d => d == DrainOutcome.Incomplete);

            // D-9: decode the now-complete CLIXML stderr ONCE, before the state flips to a terminal
            // value — so no reader can ever observe a finished job together with raw XML. After this
            // the buffer holds readable text, which keeps Tail(), Length and TrimmedChars consistent
            // with what `job output` returns, at no per-read cost.
            DecodeStderr(job.Stderr.Buffer);

            lock (_lock)
            {
                job.ExitCode = exitCode;
                job.EndedAtUtc = DateTime.UtcNow;
                job.OutputIncomplete = outputIncomplete;
                job.ChildrenLeftRunning = childrenLeft;
                job.State = exitedOnItsOwn
                    ? (exitCode == 0 ? "completed" : "failed")
                    : job.Owned.TerminationReason ?? "failed";
                outcome = job.State;
                EvictFinishedOverRetentionLocked();
            }
        }
        catch (Exception ex)
        {
            // Shutdown races (the process disposed under us) land here; never crash the host.
            _log.LogWarning(ex, "Job {Id} monitor failed", job.Id);
            lock (_lock)
            {
                if (job.State == "running")
                {
                    job.EndedAtUtc = DateTime.UtcNow;
                    job.State = job.Owned.TerminationReason ?? "failed";
                }
                outcome = job.State;
            }
        }
        finally
        {
            job.Timing.Exited ??= Stopwatch.GetTimestamp();
            job.Timing.Drained ??= job.Timing.Exited;
            job.Owned.Dispose();
            DeleteTempScript(job.TempScript);
            try { job.Backstop.Dispose(); } catch { /* best-effort teardown */ }
            job.Timing.CleanedUp = Stopwatch.GetTimestamp();
            PowerShellService.LogTiming(_timing, job.Id, job.Timing, outcome, outputIncomplete, childrenLeft);
        }
    }

    private void DeleteTempScript(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) { _log.LogWarning(ex, "Failed to delete temp script {Path}", path); }
    }

    // Caller must hold _lock.
    private void EvictFinishedOverRetentionLocked()
    {
        var finished = _jobs.Values.Where(j => j.State != "running").ToArray();
        if (finished.Length <= _maxFinishedRetained) return;
        foreach (var victim in finished
                     .OrderBy(j => j.EndedAtUtc ?? DateTime.MinValue)
                     .Take(finished.Length - _maxFinishedRetained))
        {
            _jobs.Remove(victim.Id);
        }
    }

    private static JobInfo Snapshot(Job j) => new(
        j.Id, j.State, j.Pid, j.CommandPreview,
        j.StartedAtUtc, j.EndedAtUtc, j.ExitCode,
        j.Stdout.Buffer.Length, j.Stderr.Buffer.Length,
        j.Stdout.Buffer.TrimmedChars, j.Stderr.Buffer.TrimmedChars,
        j.OutputIncomplete, j.ChildrenLeftRunning, j.Owned.ProcessOwnership);

    /// <summary>
    /// WMCP-10 / P1-A. Sets <c>_disposed</c> under the lock (no reservation is admitted and no
    /// reserved start passes the launch gate from here), waits OUTSIDE the lock — bounded by
    /// <see cref="ShutdownLaunchWait"/> — for starts past the gate to register, then terminates
    /// every running job by its ownership mode and waits (same bound) for the monitors to finish
    /// their cleanup. A start still launching after the bound terminates itself.
    /// </summary>
    public void Dispose()
    {
        Task launchDrained;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _launchDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_launching == 0) _launchDrained.TrySetResult();
            launchDrained = _launchDrained.Task;
        }

        try { launchDrained.Wait(ShutdownLaunchWait); } catch { /* best effort */ }

        Job[] running;
        lock (_lock)
        {
            _shutdownWaitOver = true;
            running = _jobs.Values.Where(j => j.State == "running").ToArray();
        }

        foreach (var job in running) KillJob(job, "cancelled");
        try { Task.WhenAll(running.Select(j => j.Monitor)).Wait(ShutdownLaunchWait); }
        catch { /* best effort */ }
    }
}
