using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class PowerShellService : IPowerShellService
{
    private readonly ILogger _log;
    private readonly ILogger _timing;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _backstop;

    // P1-A launch gate: the _disposed check and the decision to launch are made under this lock,
    // and Dispose sets _disposed under it, so a call either launches before shutdown (and is
    // terminated by it) or launches nothing.
    private readonly object _lifecycle = new();
    private readonly HashSet<OwnedProcess> _inFlight = new();
    private int _launching; // past the launch gate, Process.Start not yet returned
    private TaskCompletionSource? _drained;
    private volatile bool _disposed;

    private static long s_callSeq;

    /// <summary>The logger category of the per-call timing record (P8-D).</summary>
    public const string TimingCategory = "WindowsMcp.Timing";

    // Backstop so a runaway script (e.g. an accidental `while($true){}`) can't hold the
    // serialization gate forever and wedge every PowerShell-backed tool. Deliberately generous —
    // longer than any legitimate caller budget (storage_health caps its own CTS at 300s). The
    // normal cancellation path is the caller's CancellationToken; this is the last-resort teardown.
    private static readonly TimeSpan DefaultBackstop = TimeSpan.FromMinutes(15);

    // C-6 (review F1): each stream is bounded exactly like a background job's — the most recent
    // tail is kept and the result says how much was dropped. A script that floods stdout and
    // hangs used to hand the client everything it wrote until the clock fired (49 MB in 3 s).
    internal const int BufferCapacityChars = 1_000_000;

    public PowerShellService(ILogger<PowerShellService> log, ILoggerFactory loggers)
        : this((ILogger)log, null, loggers.CreateLogger(TimingCategory)) { }

    /// <summary>Test ctor: a non-generic logger, an optional shorter backstop, and an optional timing logger (else <paramref name="log"/>).</summary>
    public PowerShellService(ILogger log, TimeSpan? backstopTimeout = null, ILogger? timingLog = null)
    {
        _log = log;
        _timing = timingLog ?? log;
        _backstop = backstopTimeout ?? DefaultBackstop;
    }

    // ---- P1 test seams (internal; null = the default behaviour) -----------------------------

    /// <summary>Default <c>ProcessJob.Create</c>; throwing = creation failure, the call runs in tree-kill mode.</summary>
    internal Func<ProcessJob>? JobFactory { get; set; }

    /// <summary>Default <c>job.Assign(p)</c>; non-zero = Win32 error (not a failure when the process has exited).</summary>
    internal Func<ProcessJob, Process, int>? Assigner { get; set; }

    /// <summary>Default <c>Process.Start</c>.</summary>
    internal Func<ProcessStartInfo, Process>? Launcher { get; set; }

    /// <summary>Awaited after the serialization gate is acquired, before the launch gate.</summary>
    internal Func<Task>? AfterGate { get; set; }

    /// <summary>How long Dispose waits for an in-flight call (past the launch gate) to end.</summary>
    internal TimeSpan ShutdownWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The overload every internal caller uses (disk, storage, security, firewall, network,
    /// audio, file streams, …): none of them asked for a clock, all of them parse stdout, so a
    /// backstop expiry has to be loud. It surfaces as a caller-facing <see cref="TimeoutException"/>
    /// whose message is the reason — never as a plausible-looking parse of partial output.
    /// </summary>
    public async Task<PSResult> RunAsync(string command, CancellationToken ct = default)
    {
        var result = await RunAsync(command, null, ct);
        if (result.TimedOut)
            throw new TimeoutException(result.Errors.Length > 0 ? result.Errors[^1] : "timed out (execution backstop)");
        return result;
    }

    /// <inheritdoc />
    public async Task<PSResult> RunAsync(string command, TimeSpan? timeout, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PowerShellService));
        if (timeout is { } requested && requested <= TimeSpan.Zero)
            throw new ArgumentException(
                $"timeout must be positive, got {requested}; pass null for the execution backstop only.",
                nameof(timeout));
        ct.ThrowIfCancellationRequested();

        var callId = "ps-" + Interlocked.Increment(ref s_callSeq).ToString(CultureInfo.InvariantCulture);
        var timing = new CallTiming(Stopwatch.GetTimestamp());

        // Acquire the gate under the CALLER's token only. Both clocks — the per-call timeout and
        // the backstop — must bound this call's *execution*, not the time it spends queued behind
        // other callers; otherwise a caller deep in the queue can burn its entire budget just
        // waiting, and be cut off before its own (perfectly fine) command ever runs.
        await _gate.WaitAsync(ct);
        timing.GateAcquired = Stopwatch.GetTimestamp();

        string? scriptFileToDelete = null;
        OwnedProcess? owned = null;
        bool launched = false;
        string outcome = "failed";
        bool outputIncomplete = false;
        int childrenLeft = 0;
        try
        {
            if (AfterGate is { } afterGate) await afterGate();

            // Now that we hold the gate, start the clock: the earlier of the caller's timeout and
            // the backstop. The result says which one fired; a timeout equal to the backstop is
            // the caller's own clock (review F7).
            var (budget, backstopWon) = timeout is { } wanted && wanted <= _backstop
                ? (wanted, false)
                : (_backstop, true);
            using var clock = new CancellationTokenSource(budget);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
            var token = linkedCts.Token;

            // Build the invocation under the CALLER's token only (review F14): the temp-script
            // write is ours, not the script's, and a clock that fired during it would leave
            // through the exception path instead of returning TimedOut. See PowerShellInvocation
            // for why stdin is NOT used and how the EncodedCommand / temp-file fallback works.
            var (arguments, tempScript) = await PowerShellInvocation.BuildArgumentsAsync(command, ct);
            scriptFileToDelete = tempScript;

            // P1-A launch gate: decided under the lock, launched outside it.
            lock (_lifecycle)
            {
                if (_disposed)
                    throw new InvalidOperationException("The server is shutting down; the call was not started.");
                launched = true;
                _launching++;
            }

            bool shutDownMeanwhile = false;
            try
            {
                owned = OwnedProcess.Start(
                    PowerShellInvocation.CreateStartInfo(arguments), JobFactory, Assigner, Launcher, _log, callId);
            }
            finally
            {
                lock (_lifecycle)
                {
                    _launching--;
                    if (owned is not null)
                    {
                        _inFlight.Add(owned);
                        // Dispose ran while this call was launching and could not see it: the
                        // call terminates itself, and Dispose's wait covers it through _inFlight.
                        shutDownMeanwhile = _disposed;
                    }
                    else ReleaseInFlightLocked(null);
                }
            }
            if (shutDownMeanwhile) owned.Terminate("shutdown");
            timing.Started = Stopwatch.GetTimestamp();
            var proc = owned.Process;

            // Register the kills BEFORE any await: if a clock or the caller fires early, the
            // child must still be torn down or it orphans. Each source names itself, and the
            // OwnedProcess state machine decides once between it and the script's own exit
            // (review F1): a source that fires after the script exited on its own does nothing.
            var ownedForKill = owned;
            using var ctReg = ct.Register(() => ownedForKill.Terminate("cancelled"));
            using var clockReg = clock.Token.Register(() => ownedForKill.Terminate("timedOut"));

            // Close stdin immediately — the script is passed via the command line, and leaving
            // the pipe open would make PowerShell wait for input that never comes.
            proc.StandardInput.Close();

            // Read both streams concurrently to avoid pipe deadlock on large output. The pumps
            // are not tied to any token: a kill closes the write ends, and the drain below then
            // takes what the script wrote before it was killed — usually the diagnosis.
            var stdoutPump = new OutputPump(proc.StandardOutput, new BoundedTextBuffer(BufferCapacityChars));
            var stderrPump = new OutputPump(proc.StandardError, new BoundedTextBuffer(BufferCapacityChars));

            try
            {
                await proc.WaitForExitAsync(token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || clock.IsCancellationRequested)
            {
                // The wait can end before the source's own kill registration ran; make sure the
                // source has had its say (a no-op if it already did, or if the script exited).
                owned.Terminate(ct.IsCancellationRequested ? "cancelled" : "timedOut");
            }
            timing.Exited = Stopwatch.GetTimestamp();

            // The script exited on its own unless a kill source won first. Decided once, here.
            bool exitedOnItsOwn = owned.MarkExitedNormally();
            string? killedBy = exitedOnItsOwn ? null : owned.TerminationReason;

            // Decision 1: a normal exit never kills what the script left running. The job's flag
            // is cleared and the handle closed right now, before the drain, so neither a later
            // kill source nor a server death in the next 2 s can reach those processes.
            if (exitedOnItsOwn) childrenLeft = owned.DetachLeftovers();

            if (killedBy == "cancelled")
            {
                outcome = "cancelled";
                // The tree is dead; switch the readers to discard without waiting.
                await Task.WhenAll(stdoutPump.DrainAsync(TimeSpan.Zero), stderrPump.DrainAsync(TimeSpan.Zero));
                timing.Drained = Stopwatch.GetTimestamp();
                // "cancelled" is only ever recorded by the caller's own token, so this throws. If
                // that ever stops being true, the call must still not fall through to a plausible
                // normal result for a process that was killed.
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The call was cancelled and its process was terminated.");
            }

            // WMCP-03: every other exit path drains with the same bound. A process the script
            // started can hold the pipe open long after the script exits; it no longer holds the
            // caller.
            var drains = await Task.WhenAll(
                stdoutPump.DrainAsync(OutputPump.DefaultGrace),
                stderrPump.DrainAsync(OutputPump.DefaultGrace));
            timing.Drained = Stopwatch.GetTimestamp();
            outputIncomplete = drains.Any(d => d == DrainOutcome.Incomplete);

            var stdout = stdoutPump.Buffer.Snapshot();
            var stderr = stderrPump.Buffer.Snapshot();

            if (killedBy == "timedOut")
            {
                outcome = "timedOut";
                var seconds = budget.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                var reason = backstopWon
                    ? $"timed out after {seconds}s (execution backstop)"
                    : $"timed out after {seconds}s";
                return new PSResult(
                    Success: false,
                    Stdout: stdout,
                    Stderr: ClixmlStderr.Decode(stderr),
                    ExitCode: -1,
                    // Review F6: an error the script wrote before it hung is still an error; the
                    // reason for the stop comes last so a caller can always find it at the end.
                    Errors: [.. ExtractErrors(stderr), reason],
                    TimedOut: true,
                    StdoutTrimmedChars: stdoutPump.Buffer.TrimmedChars,
                    StderrTrimmedChars: stderrPump.Buffer.TrimmedChars,
                    OutputIncomplete: outputIncomplete,
                    CallId: callId,
                    ProcessOwnership: owned.ProcessOwnership);
            }

            outcome = killedBy == "shutdown" ? "cancelled" : "completed";

            var errors = ExtractErrors(stderr);
            // A1 / review F6: only a call that shutdown actually terminated says so.
            if (killedBy == "shutdown")
                errors = [.. errors, "The server is shutting down; the call was terminated."];

            // Review N3: a shutdown kill that did not take effect leaves a process that has not
            // exited; its exit code cannot be read, and the shutdown result still stands.
            int exitCode = proc.HasExited ? proc.ExitCode : -1;
            return new PSResult(
                Success: killedBy is null && exitCode == 0 && errors.Length == 0,
                Stdout: stdout,
                // D-8: the raw CLIXML blob never reaches the model. Progress records are dropped
                // (there is no console to draw them on) and the remaining streams become prefixed
                // text; non-CLIXML stderr passes through untouched.
                Stderr: ClixmlStderr.Decode(stderr),
                ExitCode: exitCode,
                Errors: errors,
                StdoutTrimmedChars: stdoutPump.Buffer.TrimmedChars,
                StderrTrimmedChars: stderrPump.Buffer.TrimmedChars,
                OutputIncomplete: outputIncomplete,
                ChildrenLeftRunning: childrenLeft,
                CallId: callId,
                ProcessOwnership: owned.ProcessOwnership);
        }
        catch (OperationCanceledException) { outcome = "cancelled"; throw; }
        catch (InvalidOperationException) when (!launched && _disposed) { outcome = "failed"; throw; }
        catch (Exception ex)
        {
            outcome = "failed";
            _log.LogError(ex, "PowerShell execution failed ({CallId})", callId);
            return new PSResult(false, "", ex.Message, -1, new[] { ex.Message }, CallId: callId);
        }
        finally
        {
            timing.Exited ??= Stopwatch.GetTimestamp();
            timing.Drained ??= timing.Exited;
            if (owned is not null)
            {
                owned.Dispose();
                lock (_lifecycle) ReleaseInFlightLocked(owned);
            }
            if (scriptFileToDelete is not null)
            {
                try { File.Delete(scriptFileToDelete); }
                catch (Exception ex) { _log.LogWarning(ex, "Failed to delete temp script {Path}", scriptFileToDelete); }
            }
            timing.CleanedUp = Stopwatch.GetTimestamp();
            LogTiming(_timing, callId, timing, outcome, outputIncomplete, childrenLeft);
            _gate.Release();
        }
    }

    // Caller must hold _lifecycle.
    private void ReleaseInFlightLocked(OwnedProcess? owned)
    {
        if (owned is not null) _inFlight.Remove(owned);
        if (_inFlight.Count == 0 && _launching == 0) _drained?.TrySetResult();
    }

    /// <summary>
    /// P8-D: one record per call at Information, from one monotonic clock. Never the command,
    /// the script path, arguments, environment or output.
    /// </summary>
    internal static void LogTiming(
        ILogger logger, string callId, CallTiming t, string outcome, bool outputIncomplete, int childrenLeftRunning)
    {
        logger.LogInformation(
            "Timing {CallId} queueMs={QueueMs} execMs={ExecMs} drainMs={DrainMs} cleanupMs={CleanupMs} outcome={Outcome} outputIncomplete={OutputIncomplete} childrenLeftRunning={ChildrenLeftRunning}",
            callId,
            Ms(t.Submitted, t.GateAcquired ?? t.Submitted),
            Ms(t.GateAcquired ?? t.Submitted, t.Exited ?? t.Submitted),
            Ms(t.Exited ?? t.Submitted, t.Drained ?? t.Submitted),
            Ms(t.Drained ?? t.Submitted, t.CleanedUp ?? t.Submitted),
            outcome, outputIncomplete, childrenLeftRunning);
    }

    private static long Ms(long from, long to) =>
        to <= from ? 0 : (long)Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

    /// <summary>Monotonic timestamps (<see cref="Stopwatch.GetTimestamp"/>) of one call's phases.</summary>
    internal sealed class CallTiming(long submitted)
    {
        public long Submitted { get; } = submitted;
        public long? GateAcquired { get; set; }
        public long? Started { get; set; }
        public long? Exited { get; set; }
        public long? Drained { get; set; }
        public long? CleanedUp { get; set; }
    }

    /// <summary>
    /// Extracts the lines that should count as errors from a child's raw stderr.
    /// </summary>
    /// <remarks>
    /// Windows PowerShell 5.1 with redirected stderr wraps its error/warning/progress/verbose
    /// streams in a CLIXML document (a <c>#&lt; CLIXML</c> header line followed by
    /// <c>&lt;Objs&gt;</c> XML). Benign records land there too — e.g. an <c>Obj S="progress"</c>
    /// "Preparing modules for first use." on first-touch module import, or <c>S S="warning"</c>
    /// from Write-Warning — so non-empty stderr does NOT mean the command failed. Only genuine
    /// <c>&lt;S S="Error"&gt;</c> records count against Success. Non-CLIXML stderr (native children
    /// write raw bytes) and unparseable CLIXML (raw bytes interleaved with it) fall back to the
    /// plain line split. Parsing lives in <see cref="ClixmlStderr"/>, shared with the stderr
    /// decoder so the two cannot drift.
    /// </remarks>
    internal static string[] ExtractErrors(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return Array.Empty<string>();

        if (!ClixmlStderr.TryParseRecords(stderr, out var records))
            return stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return records
            .Where(r => string.Equals(r.Stream, "Error", StringComparison.OrdinalIgnoreCase))
            .SelectMany(r => r.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
    }

    /// <summary>
    /// P1-A / WMCP-10: no call launches after this; every call already launched is terminated
    /// (job or tree, <see cref="OwnedProcess.Terminate"/>) and waited for, up to
    /// <see cref="ShutdownWait"/>. The wait happens outside the lock the calls need to finish.
    /// The serialization gate is not disposed, so a call that finishes late can still release it.
    /// </summary>
    public void Dispose()
    {
        OwnedProcess[] running;
        Task drained;
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            running = _inFlight.ToArray();
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_inFlight.Count == 0 && _launching == 0) _drained.TrySetResult();
            drained = _drained.Task;
        }

        foreach (var owned in running) owned.Terminate("shutdown");
        try { drained.Wait(ShutdownWait); } catch { /* best effort */ }
    }
}
