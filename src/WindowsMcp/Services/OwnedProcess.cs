using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace WindowsMcp.Services;

/// <summary>
/// P1 (WMCP-03, WMCP-10): a launched PowerShell process and the <see cref="ProcessJob"/> that owns
/// it, shared by <see cref="PowerShellService"/> and <see cref="JobService"/> so the two cannot
/// disagree about ownership.
/// </summary>
/// <remarks>
/// The ownership boundary (plan step 2, P1-B): the server owns every process in the job. When the
/// job object cannot be created, or the process cannot be assigned to it while still running, the
/// call runs in <b>tree-kill mode</b>: no job, termination is <c>Kill(entireProcessTree:true)</c> as
/// before P1, and the result says <c>ProcessOwnership: "treeKill"</c>. <see cref="Terminate"/> is
/// the single termination path for timeout, cancel, the backstop and shutdown, so no path can
/// forget the tree-kill case.
/// </remarks>
internal sealed class OwnedProcess : IDisposable
{
    public const string TreeKillMode = "treeKill";

    private ProcessJob? _job;

    private OwnedProcess(Process process, ProcessJob? job)
    {
        Process = process;
        _job = job;
        ProcessOwnership = job is null ? TreeKillMode : null;
    }

    public Process Process { get; }

    /// <summary>Null when the job owns the process; <see cref="TreeKillMode"/> otherwise.</summary>
    public string? ProcessOwnership { get; }

    /// <summary>
    /// Creates the job, launches the process and assigns it. Never fails the call for the job: a
    /// creation or assignment failure is logged once (the Win32 error, never the command) and the
    /// call continues in tree-kill mode. A launch failure throws, with the job already disposed.
    /// </summary>
    public static OwnedProcess Start(
        ProcessStartInfo startInfo,
        Func<ProcessJob>? jobFactory,
        Func<ProcessJob, Process, int>? assigner,
        Func<ProcessStartInfo, Process>? launcher,
        ILogger log,
        string callId)
    {
        ProcessJob? job = null;
        try
        {
            job = (jobFactory ?? ProcessJob.Create)();
        }
        catch (Exception ex)
        {
            log.LogWarning(
                "{CallId}: the job object could not be created (Win32 error {Error}); this call runs in tree-kill mode",
                callId, ex is Win32Exception w ? w.NativeErrorCode : ex.HResult);
        }

        Process process;
        try
        {
            process = (launcher ?? StartProcess)(startInfo);
        }
        catch
        {
            job?.Dispose();
            throw;
        }

        if (job is not null)
        {
            int error;
            try { error = (assigner ?? ((j, p) => j.Assign(p)))(job, process); }
            catch (Exception ex) { error = ex.HResult == 0 ? -1 : ex.HResult; }

            if (error != 0 && !HasExited(process))
            {
                log.LogWarning(
                    "{CallId}: the process could not be assigned to its job object (Win32 error {Error}); this call runs in tree-kill mode",
                    callId, error);
                job.Dispose();
                job = null;
            }
            // An assignment that failed because the process already exited is not a failure: the
            // (empty) job stays, and there is nothing to own.
        }

        return new OwnedProcess(process, job).WithLog(log, callId);
    }

    private static Process StartProcess(ProcessStartInfo startInfo) =>
        Process.Start(startInfo) ?? throw new InvalidOperationException("The process could not be started.");

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch { return false; }
    }

    // ---- P1-R1 ownership state machine ------------------------------------------------------
    // Running → Terminated(reason) | ExitedNormally → (Detached); any → Disposed. One lock, so the
    // script's own exit and every kill source (clock, backstop, caller cancel, job cancel,
    // shutdown) are decided once: a kill that arrives after the script exited on its own never
    // touches what the script left running (decision 1; review F1, F2, F4, F7).
    private enum State { Running, Terminated, ExitedNormally, Detached, Disposed }

    private readonly object _stateLock = new();
    private State _state = State.Running;
    private string? _terminationReason;
    private ILogger? _log;
    private string? _callId;

    // GREEN D2: a job whose KILL_ON_JOB_CLOSE flag could not be cleared must never be closed or
    // finalized while the server runs, or the children reported as left running would die at an
    // arbitrary GC. They stay attached and go with the server, like any other attached member.
    private static readonly List<ProcessJob> s_undetachable = new();

    /// <summary>Where the failed-detach warning goes (review F5). Set by the services after <see cref="Start"/>.</summary>
    internal OwnedProcess WithLog(ILogger log, string callId)
    {
        _log = log;
        _callId = callId;
        return this;
    }

    /// <summary>
    /// Kills what this call owns — the job's members, or the live tree in tree-kill mode (chosen by
    /// <see cref="ProcessOwnership"/>, never by a null job) — only from Running, records
    /// <paramref name="reason"/> ("timedOut" | "cancelled" | "shutdown") and returns true iff this
    /// call did the kill. False after <see cref="MarkExitedNormally"/>, a detach, <see cref="Dispose"/>,
    /// or once the process has already exited: an exit the continuation has not yet recorded still
    /// belongs to the script, not to the kill source.
    /// </summary>
    public bool Terminate(string reason)
    {
        lock (_stateLock)
        {
            if (_state != State.Running) return false;
            if (HasExited(Process)) return false;
            _state = State.Terminated;
            _terminationReason = reason;

            if (ProcessOwnership == TreeKillMode)
            {
                try { Process.Kill(entireProcessTree: true); } catch { /* exited meanwhile */ }
            }
            else
            {
                try { _job?.Terminate(); } catch { /* best effort */ }
            }
            return true;
        }
    }

    /// <summary>Running → ExitedNormally; false from any other state (a kill source won first).</summary>
    public bool MarkExitedNormally()
    {
        lock (_stateLock)
        {
            if (_state != State.Running) return false;
            _state = State.ExitedNormally;
            return true;
        }
    }

    /// <summary>The reason the winning <see cref="Terminate(string)"/> recorded; null when none won.</summary>
    public string? TerminationReason
    {
        get { lock (_stateLock) return _terminationReason; }
    }

    /// <summary>Test seam (F5): default <c>job.Detach()</c>; false = the flag could not be cleared.</summary>
    internal Func<ProcessJob, bool>? Detacher { get; set; }

    /// <summary>
    /// Only after <see cref="MarkExitedNormally"/>: if any child is still alive in the job, let it
    /// outlive the call (decision 1: detach, never kill) and return how many. 0 from any other
    /// state, and in tree-kill mode, where the server owns nothing to count.
    /// </summary>
    public int DetachLeftovers()
    {
        lock (_stateLock)
        {
            if (_state != State.ExitedNormally) return 0;
            var job = _job;
            if (job is null) return 0;
            int live = job.LiveChildProcesses();
            if (live == 0) return 0;

            _state = State.Detached;
            _job = null;
            if (!(Detacher ?? (j => j.Detach()))(job))
            {
                lock (s_undetachable) s_undetachable.Add(job);
                _log?.LogWarning(
                    "{CallId}: {Count} process(es) left running could not be released from the job object; they keep running but end when the server exits",
                    _callId, live);
            }
            return live;
        }
    }

    /// <summary>Close the job handle (killing any member still attached) and the process handle.</summary>
    public void Dispose()
    {
        ProcessJob? job;
        lock (_stateLock)
        {
            if (_state == State.Disposed) return;
            _state = State.Disposed;
            job = _job;
            _job = null;
        }
        job?.Dispose();
        try { Process.Dispose(); } catch { /* best effort */ }
    }
}
