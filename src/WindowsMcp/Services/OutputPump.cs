namespace WindowsMcp.Services;

/// <summary>The result of <see cref="OutputPump.DrainAsync"/>.</summary>
internal enum DrainOutcome { Complete, Incomplete }

/// <summary>
/// P1 (WMCP-03): one redirected stream, read in 4096-char chunks into a bounded buffer that can be
/// inspected while the read is still running, with a bounded drain. Shared by the foreground
/// <see cref="PowerShellService"/> and the background <see cref="JobService"/>, which used to read
/// to end-of-stream with no bound: a process the script started could hold the pipe open after the
/// script exited, and the caller (and the serialization gate, or the job slot) waited with it.
/// </summary>
/// <remarks>
/// Giving up on a stream (review N1): the drain never cancels the read. A process the script left
/// running may still hold the pipe and write to it; if nobody read our end it would block once the
/// pipe buffer filled (about 4 KB), and die of a broken pipe when the handle was finalized. So after
/// the drain gives up, the pump switches to discard: <see cref="Completion"/> completes at once,
/// the read loop keeps the pipe drained but appends nothing, and our end is closed at end of stream.
/// </remarks>
internal sealed class OutputPump
{
    /// <summary>"OutputDrainGrace": the bound on every drain, on every exit path.</summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(2);

    // Completes at end of stream or at the stop, whichever comes first; never faults. The read
    // loop itself (review N1) goes on past the stop until end of stream, so a process left running
    // that still writes to the pipe never blocks on a full buffer, and our end is closed only then.
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _appendLock = new();
    private volatile bool _completed;
    private bool _stopped; // guarded by _appendLock

    /// <summary>Starts reading at once.</summary>
    public OutputPump(TextReader reader, BoundedTextBuffer buffer)
    {
        Buffer = buffer;
        _ = RunAsync(reader);
    }

    public BoundedTextBuffer Buffer { get; }

    /// <summary>Completes at end of stream, or when stopped; never faults.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Reached end of stream with every char appended (false once a drain gave up).</summary>
    public bool Completed => _completed;

    private async Task RunAsync(TextReader reader)
    {
        var chunk = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(chunk.AsMemory(), CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                // After the stop the pump discards (review N1): it keeps the pipe drained but adds
                // nothing. The check and the append are one step with Stop() (review F8b), so
                // nothing lands in the buffer once a drain has returned Incomplete.
                lock (_appendLock)
                {
                    if (!_stopped) Buffer.Append(chunk.AsSpan(0, read));
                }
            }
            lock (_appendLock)
            {
                if (!_stopped) _completed = true;
            }
        }
        catch
        {
            // The stream was torn down with the process: what was read so far is kept, and the
            // pump completes rather than faults.
        }
        finally
        {
            // End of stream (or a dead stream): close our end of the pipe now rather than at
            // finalization.
            try { reader.Dispose(); } catch { /* best effort */ }
            _completion.TrySetResult();
        }
    }

    /// <summary>
    /// <see cref="DrainOutcome.Complete"/> if end-of-stream is reached within <paramref name="grace"/>;
    /// otherwise switches the pump to discard and returns <see cref="DrainOutcome.Incomplete"/>,
    /// keeping every char already appended. <paramref name="ct"/> cancels the wait and throws
    /// <see cref="OperationCanceledException"/>; the pump switches to discard either way.
    /// </summary>
    public async Task<DrainOutcome> DrainAsync(TimeSpan grace, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            await Completion.WaitAsync(grace, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { /* still open after the grace */ }
        catch (OperationCanceledException)
        {
            Stop();
            throw;
        }

        // Decide and stop in one step with the read loop's end-of-stream check: an EOF that lands in
        // between must not leave Completed true after this drain returned Incomplete.
        lock (_appendLock)
        {
            if (_completed) return DrainOutcome.Complete;
            _stopped = true;
        }
        _completion.TrySetResult();
        return DrainOutcome.Incomplete;
    }

    private void Stop()
    {
        lock (_appendLock) _stopped = true;
        _completion.TrySetResult();
    }
}