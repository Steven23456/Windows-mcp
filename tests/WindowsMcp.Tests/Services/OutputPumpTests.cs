using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P1 step 1 (WMCP-03): the one bounded output pump both services use. A pipe that a surviving
/// grandchild holds open must never hold a <c>powershell</c> call, the shared gate, or a job slot
/// longer than <see cref="OutputPump.DefaultGrace"/> past the process's exit. Pinned on an
/// in-memory <see cref="Pipe"/> whose writer the test controls, and on fake streams; the real
/// pipe-holding grandchild is <c>PowerShellServiceTests</c>' and <c>JobServiceTests</c>' job.
/// <para>
/// The pump/harvest rows that used to live in <c>PowerShellServiceHarvestTests</c> (against
/// <c>PowerShellService.Pump</c>/<c>HarvestAsync</c>/<c>HarvestGrace</c>, removed by P1) moved here.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public class OutputPumpTests
{
    /// <summary>The plan's bound on drain overshoot: grace + 250 ms.</summary>
    private static readonly TimeSpan Overshoot = TimeSpan.FromMilliseconds(250);

    private static (Pipe Pipe, StreamReader Reader) OpenPipe()
    {
        var pipe = new Pipe();
        return (pipe, new StreamReader(pipe.Reader.AsStream(), Encoding.UTF8));
    }

    // ---- the constant --------------------------------------------------------------------------

    /// <summary>
    /// "OutputDrainGrace" replaces <c>HarvestGrace</c> and applies on every exit path. A change here
    /// changes how long every call with a lingering child blocks the gate.
    /// </summary>
    [Fact]
    public void DefaultGrace_is_two_seconds()
    {
        OutputPump.DefaultGrace.Should().Be(TimeSpan.FromSeconds(2));
    }

    // ---- DrainAsync: incomplete --------------------------------------------------------------

    [Fact]
    public async Task Drain_of_a_stream_that_never_ends_is_incomplete_within_the_grace()
    {
        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);
        try
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("partial"));
            (await Eventually.TrueAsync(() => buffer.Snapshot() == "partial", TimeSpan.FromSeconds(2)))
                .Should().BeTrue("the chunk reaches the buffer while the writer is still open");

            var grace = TimeSpan.FromMilliseconds(500);
            var sw = Stopwatch.StartNew();
            var outcome = await pump.DrainAsync(grace);
            sw.Stop();

            outcome.Should().Be(DrainOutcome.Incomplete, "the stream was still open when the grace ran out");
            sw.Elapsed.Should().BeLessThan(grace + Overshoot, "the drain is bounded by the grace, not by the writer");
            sw.Elapsed.Should().BeGreaterThan(grace - TimeSpan.FromMilliseconds(100),
                "the grace is waited out; a drain that gives up at once throws away output that was about to arrive");
            buffer.Snapshot().Should().Be("partial", "the bytes already read are kept - they are the diagnosis");
            pump.Buffer.Should().BeSameAs(buffer, "the pump reads into the buffer it was given (the job's tail buffer or the capture)");
            pump.Completed.Should().BeFalse("end of stream was never reached");

            (await Task.WhenAny(pump.Completion, Task.Delay(TimeSpan.FromSeconds(1)))).Should().BeSameAs(pump.Completion,
                "an incomplete drain stops the pump - Completion completes at the stop (P1-R2: the discard tail is not waited for)");
            pump.Completion.IsCompletedSuccessfully.Should().BeTrue("a stopped pump completes; it never faults");

            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("late"));
            await Task.Delay(200);
            buffer.Snapshot().Should().Be("partial",
                "a stopped pump appends nothing more (it discards): the result built from the buffer must not change under the caller");
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    /// <summary>
    /// The fallback the plan names: a read that does not honour its token (a stream the runtime
    /// cannot cancel). The drain must stop AWAITING it, not wait for it to give up.
    /// </summary>
    [Fact]
    public async Task Drain_returns_within_the_grace_even_when_the_read_ignores_cancellation()
    {
        using var reader = new StreamReader(new DeafStream(), Encoding.UTF8);
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);

        var grace = TimeSpan.FromMilliseconds(300);
        var sw = Stopwatch.StartNew();
        var outcome = await pump.DrainAsync(grace).WaitAsync(TimeSpan.FromSeconds(10));
        sw.Stop();

        outcome.Should().Be(DrainOutcome.Incomplete);
        sw.Elapsed.Should().BeLessThan(grace + Overshoot,
            "the drain abandons a read that ignores cancellation instead of waiting for it");
        buffer.Snapshot().Should().BeEmpty();
    }

    // ---- DrainAsync: complete ----------------------------------------------------------------

    [Fact]
    public async Task Drain_of_a_stream_that_ends_is_complete()
    {
        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("every "));
        var closer = Task.Run(async () =>
        {
            await Task.Delay(100);
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("byte"));
            await pipe.Writer.CompleteAsync();
        });

        var sw = Stopwatch.StartNew();
        var outcome = await pump.DrainAsync(TimeSpan.FromSeconds(5));
        sw.Stop();
        await closer;

        outcome.Should().Be(DrainOutcome.Complete, "end of stream arrived inside the grace");
        buffer.Snapshot().Should().Be("every byte", "a complete drain has every byte, including what arrived during the grace");
        pump.Completed.Should().BeTrue();
        pump.Completion.IsCompletedSuccessfully.Should().BeTrue();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2),
            "the drain returns at end of stream; it does not sit out the 5-second grace");
    }

    /// <summary>Moved from <c>Pump_over_a_pipe_that_is_already_closed_completes_with_empty_text</c>.</summary>
    [Fact]
    public async Task Drain_of_a_stream_that_already_ended_is_complete_and_empty()
    {
        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        await pipe.Writer.CompleteAsync();
        var buffer = new BoundedTextBuffer(1000);

        var pump = new OutputPump(reader, buffer);
        var outcome = await pump.DrainAsync(TimeSpan.FromSeconds(5));

        outcome.Should().Be(DrainOutcome.Complete);
        buffer.Snapshot().Should().BeEmpty("a child that wrote nothing leaves an empty capture - not a null, and not a hang");
        pump.Completed.Should().BeTrue();
    }

    // ---- DrainAsync: the caller's cancellation -----------------------------------------------

    /// <summary>
    /// P1-R2 contract change (was <c>Drain_rethrows_the_callers_cancellation_and_still_stops_the_reader</c>,
    /// which pinned "nothing keeps reading a pipe nobody will collect"). Review round 2 N1: a reader
    /// that stops reading freezes a child still writing to the pipe (a ~4 KB buffer fills), and a GC
    /// of the abandoned handle then breaks its pipe. A caller cancel now stops the pump the same way a
    /// drain that gives up does: Completion completes at once, nothing more is appended, but the pump
    /// keeps reading - discarding - to end of stream, then disposes the reader.
    /// </summary>
    [Fact]
    public async Task Drain_rethrows_the_callers_cancellation_and_switches_the_pump_to_discard()
    {
        var (pipe, inner) = OpenPipe();
        var reader = new TrackingReader(inner);
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);
        try
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("before"));
            (await Eventually.TrueAsync(() => buffer.Snapshot() == "before", TimeSpan.FromSeconds(2))).Should().BeTrue("precondition: the chunk is read");

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var sw = Stopwatch.StartNew();
            Func<Task> act = () => pump.DrainAsync(TimeSpan.FromSeconds(30), cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>(
                "a caller that walks away is answered with cancellation, not with a drained result");
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the token ended the wait, not the 30-second grace");
            (await Task.WhenAny(pump.Completion, Task.Delay(TimeSpan.FromSeconds(1)))).Should().BeSameAs(pump.Completion,
                "the pump is stopped on this path too: Completion completes at the stop, not at the end of the discard");

            await ShouldDiscardToEndOfStreamAsync(pipe, reader, buffer, "before", "a caller cancel");
        }
        finally
        {
            pipe.Writer.CancelPendingFlush();
            await pipe.Writer.CompleteAsync();
        }
    }

    [Fact]
    public async Task Drain_with_an_already_cancelled_token_throws_without_waiting()
    {
        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        var pump = new OutputPump(reader, new BoundedTextBuffer(1000));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        try
        {
            var sw = Stopwatch.StartNew();
            Func<Task> act = () => pump.DrainAsync(TimeSpan.FromSeconds(30), cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    // ---- a read that faults ------------------------------------------------------------------

    /// <summary>
    /// A read that throws (the pipe broken as the child dies): the chars already buffered are still
    /// the best answer, so the fault must neither escape the drain nor fault <c>Completion</c>, and
    /// a fault is known at once - there is nothing left to wait for. Which outcome a fault reports
    /// (Complete or Incomplete) is not specified; this row does not pin it.
    /// </summary>
    [Fact]
    public async Task A_read_that_faults_keeps_what_was_read_and_does_not_fault_the_pump()
    {
        using var reader = new StreamReader(new FaultingStream("abc"), Encoding.UTF8);
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);

        var sw = Stopwatch.StartNew();
        Func<Task> drain = () => pump.DrainAsync(TimeSpan.FromSeconds(30));

        await drain.Should().NotThrowAsync("a broken pipe is not a failure of the call");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "a fault ends the read at once; the grace is not sat out");
        buffer.Snapshot().Should().Be("abc");
        (await Task.WhenAny(pump.Completion, Task.Delay(TimeSpan.FromSeconds(1)))).Should().BeSameAs(pump.Completion);
        pump.Completion.IsCompletedSuccessfully.Should().BeTrue("Completion never faults");
    }

    // ---- the buffer (moved from PowerShellServiceHarvestTests) -------------------------------

    /// <summary>
    /// The property the pump exists for: the text read SO FAR, while the read is still running.
    /// <c>ReadToEndAsync</c> returns only at EOF, so on a timeout - where the child is killed and
    /// its pipe may never cleanly close - it would return nothing at all.
    /// </summary>
    [Fact]
    public async Task Buffer_exposes_what_has_been_read_while_the_writer_is_still_open()
    {
        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("before"));
        (await Eventually.TrueAsync(() => buffer.Length > 0, TimeSpan.FromSeconds(1)))
            .Should().BeTrue("the chunk reaches the buffer");

        buffer.Snapshot().Should().Be("before",
            "the buffer is readable before the read has finished - this is what a ReadToEndAsync cannot give");
        pump.Completion.IsCompleted.Should().BeFalse(
            "the write end is still open, so the read has NOT finished - the point of the previous assertion");

        await pipe.Writer.CompleteAsync();

        await pump.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        pump.Completion.IsCompletedSuccessfully.Should().BeTrue("EOF ends the pump, it does not fault it");
        pump.Completed.Should().BeTrue();
        buffer.Snapshot().Should().Be("before", "closing the pipe ends the read; it does not change what was read");
    }

    /// <summary>
    /// The pump reads 4096 chars at a time and appends each chunk to one buffer, so a character
    /// whose UTF-8 bytes straddle two reads must survive. 5000 'é' is 10 000 bytes, split here at
    /// an ODD offset so the split lands between the two bytes of one 'é'.
    /// </summary>
    [Fact]
    public async Task Pump_reassembles_multi_byte_text_split_across_a_chunk_boundary()
    {
        var text = new string('é', 5000);
        var bytes = Encoding.UTF8.GetBytes(text);
        bytes.Length.Should().Be(10_000, "two bytes per 'é' - the write has to be bigger than one 4096-char chunk");

        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1_000_000);
        var pump = new OutputPump(reader, buffer);

        await pipe.Writer.WriteAsync(bytes.AsMemory(0, 5001));
        (await Eventually.TrueAsync(() => buffer.Length > 0, TimeSpan.FromSeconds(1))).Should().BeTrue("the first half is read");
        buffer.Length.Should().BeGreaterThan(0).And.BeLessThan(5000,
            "the first write is consumed on its own, so the trailing half-character is genuinely held over");

        await pipe.Writer.WriteAsync(bytes.AsMemory(5001));
        await pipe.Writer.CompleteAsync();

        (await pump.DrainAsync(TimeSpan.FromSeconds(5))).Should().Be(DrainOutcome.Complete);
        buffer.Snapshot().Should().Be(text, "no replacement character at the seam, nothing dropped, nothing doubled");
    }

    /// <summary>The cap and the trimming are the buffer's and are unchanged: the tail is kept, the rest counted.</summary>
    [Fact]
    public async Task Buffer_cap_keeps_the_tail_and_counts_what_was_trimmed()
    {
        var (pipe, reader) = OpenPipe();
        using var _ = reader;
        var buffer = new BoundedTextBuffer(10);
        var pump = new OutputPump(reader, buffer);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNO"));
        await pipe.Writer.CompleteAsync();

        (await pump.DrainAsync(TimeSpan.FromSeconds(5))).Should().Be(DrainOutcome.Complete);
        buffer.Snapshot().Should().Be("FGHIJKLMNO", "the most recent tail is what is kept");
        buffer.TrimmedChars.Should().Be(15, "and the caller is told how much went");
    }

    // ---- a reader that answers after the stop --------------------------------------------------

    /// <summary>
    /// The other half of the abandoned-reader rule: a read that ignored its token and completes AFTER
    /// the drain gave up must add nothing. The caller has already built its result from the buffer
    /// (and a job's buffer is what <c>job output</c> returns), so a chunk landing afterwards would
    /// change an answer already given.
    /// <para>
    /// P1-R2 contract change (was <c>A_chunk_a_deaf_reader_returns_after_the_stop_is_not_kept</c>, which
    /// pinned "a stopped pump does not issue another read" and Completion waiting for the late read).
    /// Review round 2 N1: a pump that stops reading freezes a child still writing to the pipe. Now
    /// Completion completes at the stop (the drain never waits for the discard tail), the late chunk
    /// and every later one are read and discarded - a reader that ignores its token simply keeps the
    /// discard loop going - and at end of stream the reader is disposed.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_chunk_a_deaf_reader_returns_after_the_stop_is_not_kept_and_reading_continues_to_end_of_stream()
    {
        var reader = new LateReader(followUps: 3);
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);
        (await Eventually.TrueAsync(() => reader.Reads == 1, TimeSpan.FromSeconds(2))).Should().BeTrue("precondition: the pump is reading");

        var outcome = await pump.DrainAsync(TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(10));
        outcome.Should().Be(DrainOutcome.Incomplete, "precondition: the read is still pending when the grace runs out");
        (await Task.WhenAny(pump.Completion, Task.Delay(TimeSpan.FromSeconds(1)))).Should().BeSameAs(pump.Completion,
            "Completion completes at the stop, though the read the pump issued has not returned (P1-R2: the discard loop's task is internal)");
        reader.Disposed.Should().BeFalse("the stream has not ended, so our end stays open");

        reader.Deliver("late");
        (await Eventually.TrueAsync(() => reader.Disposed, TimeSpan.FromSeconds(2))).Should().BeTrue(
            "N1: the stopped pump keeps reading - discarding - to end of stream, then disposes the reader (reads so far: {0})", reader.Reads);

        reader.Reads.Should().Be(5,
            "the late read, the three chunks after it (each ignoring its token) and the end-of-stream read: a stopped pump reads on");
        buffer.Snapshot().Should().BeEmpty("a chunk returned after the stop is discarded, not appended");
        buffer.TrimmedChars.Should().Be(0, "discarded chars never reach the buffer, so nothing is trimmed either");
        pump.Completed.Should().BeFalse("end of stream was reached only in discard mode: the buffer does not hold the stream");
        pump.Completion.IsCompletedSuccessfully.Should().BeTrue("Completion never faults");
    }

    // ---- P1-R2 (review round 2, N1): discard mode ------------------------------------------------

    /// <summary>
    /// N1, the defect at unit level: a drain that gives up used to cancel the read and stop, so a child
    /// still writing blocked once the OS pipe's ~4 KB filled. Here the writer is a <see cref="Pipe"/>,
    /// which pauses its writer at 64 KB unread (the in-memory analogue of that full pipe). After the
    /// drain returns Incomplete the writer must still get 256 KB through, nothing of it lands in the
    /// buffer, and at end of stream the reader is disposed. This is also the unit-level row for the
    /// breakaway sibling: every exit path (normal, timeout, cancel) stops the pump through
    /// <see cref="OutputPump.DrainAsync"/>.
    /// </summary>
    [Fact]
    public async Task Drain_that_gives_up_switches_the_pump_to_discard_until_end_of_stream()
    {
        var (pipe, inner) = OpenPipe();
        var reader = new TrackingReader(inner);
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);
        try
        {
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("kept"));
            (await Eventually.TrueAsync(() => buffer.Snapshot() == "kept", TimeSpan.FromSeconds(2))).Should().BeTrue("precondition: the chunk is read");

            var outcome = await pump.DrainAsync(TimeSpan.FromMilliseconds(200));
            outcome.Should().Be(DrainOutcome.Incomplete, "precondition: the writer is still open");
            (await Task.WhenAny(pump.Completion, Task.Delay(TimeSpan.FromSeconds(1)))).Should().BeSameAs(pump.Completion,
                "Completion completes at the stop; the drain does not wait for the discard tail");

            await ShouldDiscardToEndOfStreamAsync(pipe, reader, buffer, "kept", "a drain that gave up");

            pump.Completed.Should().BeFalse(
                "end of stream reached in discard mode is not a complete capture: the buffer lacks the discarded bytes");
            (await pump.DrainAsync(TimeSpan.FromSeconds(1))).Should().Be(DrainOutcome.Incomplete,
                "a later drain must not report Complete for output that was discarded (OutputIncomplete must not flip)");
        }
        finally
        {
            pipe.Writer.CancelPendingFlush();
            await pipe.Writer.CompleteAsync();
        }
    }

    /// <summary>
    /// "Completion still completes when the stop happens": a read that ignores its token and NEVER
    /// returns must not hold Completion. Before P1-R2 Completion was the read loop itself, so it waited
    /// for the abandoned read; now the discard loop's task is internal.
    /// </summary>
    [Fact]
    public async Task Completion_completes_at_the_stop_even_while_an_ignored_read_never_returns()
    {
        using var reader = new StreamReader(new DeafStream(), Encoding.UTF8);
        var pump = new OutputPump(reader, new BoundedTextBuffer(1000));

        (await pump.DrainAsync(TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(DrainOutcome.Incomplete);

        (await Task.WhenAny(pump.Completion, Task.Delay(TimeSpan.FromSeconds(1)))).Should().BeSameAs(pump.Completion,
            "Completion completes when the stop happens, not when the ignored read returns (it never does)");
        pump.Completion.IsCompletedSuccessfully.Should().BeTrue("Completion never faults");
        pump.Completed.Should().BeFalse();
    }

    /// <summary>
    /// "At end of stream, normal or after discard, the reader is disposed" - the normal half: closing
    /// our end is the pump's job, so a finished call or job does not leave a pipe handle for the GC.
    /// </summary>
    [Fact]
    public async Task At_end_of_stream_the_pump_disposes_the_reader()
    {
        var (pipe, inner) = OpenPipe();
        var reader = new TrackingReader(inner);
        using var _ = reader;
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("all of it"));
        await pipe.Writer.CompleteAsync();

        (await pump.DrainAsync(TimeSpan.FromSeconds(5))).Should().Be(DrainOutcome.Complete);
        (await Eventually.TrueAsync(() => reader.Disposed, TimeSpan.FromSeconds(2))).Should().BeTrue(
            "at end of stream the pump disposes the reader, closing our end of the pipe");
        buffer.Snapshot().Should().Be("all of it", "disposing the reader does not touch what was read");
        pump.Completed.Should().BeTrue();
    }

    /// <summary>
    /// The N1 discard check: 256 KB written after the stop gets through (a Pipe pauses its writer at
    /// 64 KB unread), nothing reaches the buffer, our end stays open until the writer completes, and
    /// then the reader is disposed.
    /// </summary>
    private static async Task ShouldDiscardToEndOfStreamAsync(Pipe pipe, TrackingReader reader, BoundedTextBuffer buffer, string kept, string stoppedBy)
    {
        var chunk = Encoding.UTF8.GetBytes(new string('x', 4096));
        var writer = Task.Run(async () =>
        {
            for (int i = 0; i < 64; i++)
            {
                var flushed = await pipe.Writer.WriteAsync(chunk);
                if (flushed.IsCanceled || flushed.IsCompleted) return false;
            }
            return true;
        });
        try
        {
            (await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(writer,
                "N1: after {0} the pump keeps reading, so a writer that is still writing never blocks on a full pipe "
                + "(a Pipe pauses at 64 KB unread; 256 KB was written)", stoppedBy);
            (await writer).Should().BeTrue("every write after {0} was consumed", stoppedBy);
        }
        finally
        {
            if (!writer.IsCompleted)
            {
                pipe.Writer.CancelPendingFlush();
                await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(5)));
            }
        }

        buffer.Snapshot().Should().Be(kept, "discard mode appends nothing after {0}", stoppedBy);
        buffer.TrimmedChars.Should().Be(0, "the discarded bytes never reach the buffer, so nothing is trimmed either");
        reader.Disposed.Should().BeFalse("the stream has not ended: our end stays open while the writer lives");

        await pipe.Writer.CompleteAsync();
        (await Eventually.TrueAsync(() => reader.Disposed, TimeSpan.FromSeconds(5))).Should().BeTrue(
            "at end of stream after discard the pump disposes the reader, closing our end of the pipe");
        buffer.Snapshot().Should().Be(kept, "end of stream in discard mode adds nothing either");
    }

    /// <summary>
    /// Review F8b, the atomic half: a chunk that has already passed the "stopped?" check when the
    /// drain gives up is mid-append. The drain must not return Incomplete until that append has
    /// landed, or the caller builds its result from a buffer that changes afterwards. Forced
    /// deterministically by holding the buffer's own lock, so the pump's append is parked between
    /// the check and the write while the drain runs.
    /// </summary>
    [Fact]
    public async Task A_drain_that_gives_up_while_a_chunk_is_mid_append_returns_only_after_the_append_lands()
    {
        var reader = new LateReader();
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);
        (await Eventually.TrueAsync(() => reader.Reads == 1, TimeSpan.FromSeconds(2))).Should().BeTrue("precondition: the pump is reading");

        var lockField = typeof(BoundedTextBuffer).GetField("_lock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        lockField.Should().NotBeNull("BoundedTextBuffer keeps its monitor in a private '_lock' field (update this test if it moved)");
        var bufferLock = lockField!.GetValue(buffer)!;

        // Monitor ownership is per thread, so one dedicated thread holds the buffer's lock.
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (bufferLock)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        })
        { IsBackground = true };
        holder.Start();
        held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("precondition: the test holds the buffer's lock");

        Task<DrainOutcome>? drain = null;
        try
        {
            reader.Deliver("late");
            await Task.Delay(300); // the pump's continuation passes the stop check and parks in Buffer.Append

            drain = Task.Run(() => pump.DrainAsync(TimeSpan.Zero));
            var early = await Task.WhenAny(drain, Task.Delay(500));
            early.Should().NotBeSameAs(drain,
                "the drain may not report Incomplete while a chunk that passed the stop check is still being appended (F8b)");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }

        (await drain!.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(DrainOutcome.Incomplete, "end of stream was never seen before the stop");
        var atReturn = buffer.Snapshot();
        atReturn.Should().Be("late", "the chunk that was mid-append when the drain began is part of what the drain returned");
        await pump.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        buffer.Snapshot().Should().Be(atReturn, "nothing lands after the drain has returned");
    }

    /// <summary>
    /// GREEN (P1-R2): the outcome a drain returns and <see cref="OutputPump.Completed"/> agree, even
    /// when end of stream races the stop. Forced with the F8b setup: a chunk is parked mid-append
    /// (the test holds the buffer's lock) when a zero-grace drain begins; the drain finds no end of
    /// stream and goes to stop, waiting for the append. The reader's next read is end of stream, so
    /// when the append is released the read loop may reach end of stream and set Completed before the
    /// stop takes the lock. Either answer is defensible - Incomplete (the stop won) or Complete (every
    /// char was appended) - but not both at once: a drain that said Incomplete while Completed is true
    /// makes a second drain say Complete, and the "false once a drain gave up" contract is broken.
    /// </summary>
    [Fact]
    public async Task A_drain_whose_stop_races_end_of_stream_agrees_with_Completed()
    {
        var reader = new LateReader();
        var buffer = new BoundedTextBuffer(1000);
        var pump = new OutputPump(reader, buffer);
        (await Eventually.TrueAsync(() => reader.Reads == 1, TimeSpan.FromSeconds(2))).Should().BeTrue("precondition: the pump is reading");

        var lockField = typeof(BoundedTextBuffer).GetField("_lock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        lockField.Should().NotBeNull("BoundedTextBuffer keeps its monitor in a private '_lock' field (update this test if it moved)");
        var bufferLock = lockField!.GetValue(buffer)!;

        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (bufferLock)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        })
        { IsBackground = true };
        holder.Start();
        held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("precondition: the test holds the buffer's lock");

        Task<DrainOutcome>? drain = null;
        try
        {
            reader.Deliver("late");
            await Task.Delay(300); // the pump parks in Buffer.Append, holding the pump's own lock
            drain = Task.Run(() => pump.DrainAsync(TimeSpan.Zero));
            // The drain has seen no end of stream and waits to stop. Kept short on purpose: a waiter
            // blocked for ~100 ms or more puts the runtime's Monitor into anti-starvation mode, which
            // hands the lock to the waiting stop and hides the race (measured: 300 ms passes 5/5 on
            // the unfixed pump, 20 ms fails 7/8). A pump that decides and stops atomically passes
            // either way, so this is not flaky against a correct pump.
            await Task.Delay(20);
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }

        var outcome = await drain!.WaitAsync(TimeSpan.FromSeconds(5));
        await pump.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        (await Eventually.TrueAsync(() => reader.Disposed, TimeSpan.FromSeconds(2))).Should().BeTrue("precondition: the read loop reached end of stream");

        buffer.Snapshot().Should().Be("late", "precondition: the parked chunk landed before the drain returned (F8b)");
        pump.Completed.Should().Be(outcome == DrainOutcome.Complete,
            "the drain returned {0}; Completed must say the same, or a later drain contradicts it", outcome);
        (await pump.DrainAsync(TimeSpan.Zero)).Should().Be(outcome, "a second drain must not change the answer the first one gave");
    }

    // ---- fakes ---------------------------------------------------------------------------------

    /// <summary>
    /// A reader whose first read ignores its token and completes only when the test calls
    /// <see cref="Deliver"/>, writing into the buffer the pump handed it. The next
    /// <paramref name="followUps"/> reads return "more" at once (also ignoring their token); later
    /// reads are end of stream. Records whether it was disposed.
    /// </summary>
    private sealed class LateReader(int followUps = 0) : TextReader
    {
        private readonly TaskCompletionSource<int> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Memory<char> _target;
        private int _reads;
        private volatile bool _disposed;

        public int Reads => Volatile.Read(ref _reads);

        public bool Disposed => _disposed;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            var n = Interlocked.Increment(ref _reads);
            if (n == 1)
            {
                _target = buffer;
                return new ValueTask<int>(_pending.Task);
            }
            if (n <= 1 + followUps)
            {
                "more".AsSpan().CopyTo(buffer.Span);
                return new ValueTask<int>(4);
            }
            return new ValueTask<int>(0);
        }

        public void Deliver(string text)
        {
            text.AsSpan().CopyTo(_target.Span);
            _pending.TrySetResult(text.Length);
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Delegates every read to <paramref name="inner"/> and records whether it was disposed (P1-R2).</summary>
    private sealed class TrackingReader(TextReader inner) : TextReader
    {
        private volatile bool _disposed;

        public bool Disposed => _disposed;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(char[] buffer, int index, int count)
            => inner.ReadAsync(buffer, index, count);

        public override int Read(char[] buffer, int index, int count) => inner.Read(buffer, index, count);

        public override int Read(Span<char> buffer) => inner.Read(buffer);

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>A stream whose reads never complete and ignore their token.</summary>
    private sealed class DeafStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async only");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => new TaskCompletionSource<int>().Task;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(new TaskCompletionSource<int>().Task);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A stream that returns <paramref name="first"/> once and then throws a broken-pipe IOException.</summary>
    private sealed class FaultingStream(string first) : Stream
    {
        private bool _served;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_served) throw new IOException("The pipe has been ended.");
            _served = true;
            var bytes = Encoding.UTF8.GetBytes(first);
            bytes.CopyTo(buffer);
            return bytes.Length;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer.AsSpan(offset, count)));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
