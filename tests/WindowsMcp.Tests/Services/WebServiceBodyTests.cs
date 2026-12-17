using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using FluentAssertions;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P3 (WMCP-07): <c>WebService.ReadBodyAsync</c>, the one reader both <c>scrape</c> and
/// <c>http_request</c> take their body through, over an in-memory <see cref="StreamContent"/>. What
/// is under test is the reader's own contract: it stops at the byte budget, says whether there was
/// more, never turns a multi-byte sequence the budget cut into U+FFFD, decodes as
/// <c>ReadAsStringAsync</c> does, and lets cancellation run through the body. The network versions
/// of the same rows live in <see cref="WebServiceRequestTests"/> and <see cref="WebServiceScrapeTests"/>.
/// </summary>
[Trait("Category", "Unit")]
public class WebServiceBodyTests
{
    /// <summary>The plan's read chunk: the reader may hold the budget plus at most one of these.</summary>
    private const long Chunk = 64 * 1024;

    private static HttpResponseMessage Response(Stream body, string? contentType)
    {
        var content = new StreamContent(body);
        if (contentType is not null) content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Response(byte[] body, string? contentType)
        => Response(new OneWayStream(body), contentType);

    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    // ---- the budget ------------------------------------------------------------------------------

    /// <summary>
    /// The plan reads one byte past the limit to tell "exactly the limit" from "more": a body of
    /// exactly the budget is whole, one byte more is cut — and the cut body is the budget's bytes.
    /// </summary>
    [Theory]
    [InlineData(1024, 1024, false)]
    [InlineData(1025, 1024, true)]
    [InlineData(1023, 1024, false)]
    [InlineData(5000, 1024, true)]
    [InlineData(0, 0, false)]
    [InlineData(5, 0, true)]
    public async Task Budget_boundary_is_exact(int length, int maxBytes, bool truncated)
    {
        var body = Encoding.ASCII.GetBytes(new string('x', length));
        using var response = Response(body, "text/plain; charset=utf-8");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, maxBytes, CancellationToken.None);

        cut.Should().Be(truncated);
        bytesRead.Should().Be(Math.Min(length, maxBytes));
        text.Should().Be(new string('x', Math.Min(length, maxBytes)));
    }

    [Fact]
    public async Task Empty_body_is_empty_and_not_truncated()
    {
        using var response = Response([], "text/html");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, 1024, CancellationToken.None);

        text.Should().BeEmpty();
        bytesRead.Should().Be(0);
        cut.Should().BeFalse();
    }

    /// <summary>
    /// The stream read is the only real bound: a body that never ends must still come back at the
    /// budget, having pulled no more than the budget plus one read chunk from the source.
    /// </summary>
    [Fact]
    public async Task Reader_stops_at_the_budget_on_an_endless_stream()
    {
        const long Budget = 100_000;
        var source = new EndlessStream();
        using var response = Response(source, "text/plain");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, Budget, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        cut.Should().BeTrue();
        bytesRead.Should().Be(Budget);
        text.Length.Should().Be((int)Budget, "ASCII: one character per byte");
        source.TotalRead.Should().BeLessThanOrEqualTo(Budget + Chunk,
            "the reader stops at the budget instead of draining the stream");
    }

    /// <summary>
    /// The reader's own buffer stays within the budget plus one read chunk, and it reports it.
    /// Review F2: <c>PeakBufferedBytes</c> is the buffer's capacity (what was allocated), not the bytes
    /// it held — a MemoryStream that held budget+1 bytes in a 2×budget array used to pass this.
    /// On an endless body the buffer must hold budget+1 bytes, so its capacity is exactly that.
    /// </summary>
    [Fact]
    public async Task Peak_buffer_stays_within_the_budget_plus_one_chunk()
    {
        const long Budget = 1024 * 1024;
        using var response = Response(new EndlessStream(), "text/plain");
        var stats = new BodyReadStats();

        await WebService.ReadBodyAsync(response, Budget, CancellationToken.None, stats).WaitAsync(TimeSpan.FromSeconds(30));

        stats.PeakBufferedBytes.Should().BeLessThanOrEqualTo(Budget + Chunk);
        stats.PeakBufferedBytes.Should().Be(Budget + 1,
            "the capacity is capped at budget+1, and an endless body needs all of it");
    }

    /// <summary>
    /// The fetch's time budget covers the body: a body that stops sending is ended by the token,
    /// not waited on for as long as the server keeps the socket open.
    /// </summary>
    [Fact]
    public async Task Cancellation_runs_through_the_body_read()
    {
        using var response = Response(new StallingStream(Encoding.ASCII.GetBytes("<html><head>")), "text/html");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Func<Task> act = () => WebService.ReadBodyAsync(response, 1024 * 1024, cts.Token).WaitAsync(TimeSpan.FromSeconds(10));

        await act.Should().ThrowAsync<OperationCanceledException>(
            "the token reaches the body read; a TimeoutException from WaitAsync would mean it never did");
    }

    // ---- a cut inside a character ----------------------------------------------------------------

    /// <summary>
    /// A budget that lands inside a multi-byte UTF-8 sequence drops the partial sequence: the text
    /// ends at the last whole character, never with U+FFFD for bytes the limit (not the server) cut.
    /// </summary>
    [Theory]
    [InlineData("é", 1)]
    [InlineData("€", 1)]
    [InlineData("€", 2)]
    [InlineData("\U0001F600", 1)]
    [InlineData("\U0001F600", 2)]
    [InlineData("\U0001F600", 3)]
    public async Task Cut_inside_a_multibyte_sequence_drops_the_fragment(string character, int bytesOfIt)
    {
        var body = Encoding.UTF8.GetBytes("abcd" + character + "tail");
        var maxBytes = 4 + bytesOfIt;
        using var response = Response(body, "text/html; charset=utf-8");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, maxBytes, CancellationToken.None);

        text.Should().Be("abcd");
        text.Should().NotContain("�");
        bytesRead.Should().Be(maxBytes, "BytesRead counts the bytes read, the dropped fragment included");
        cut.Should().BeTrue();
    }

    [Fact]
    public async Task Cut_that_ends_on_a_whole_character_keeps_it()
    {
        var body = Encoding.UTF8.GetBytes("abcd€tail");
        using var response = Response(body, "text/html; charset=utf-8");

        var (text, _, cut) = await WebService.ReadBodyAsync(response, 7, CancellationToken.None);

        text.Should().Be("abcd€");
        cut.Should().BeTrue();
    }

    /// <summary>The same rule for UTF-16: an odd byte the budget left dangling is dropped, not decoded.</summary>
    [Fact]
    public async Task Cut_inside_a_utf16_code_unit_drops_the_fragment()
    {
        // BOM, 'A', 'B' in UTF-16 LE; the budget keeps the BOM, 'A' and half of 'B'.
        using var response = Response(Hex("FFFE41004200"), "text/plain");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, 5, CancellationToken.None);

        text.Should().Be("A");
        bytesRead.Should().Be(5);
        cut.Should().BeTrue();
    }

    // ---- decoding --------------------------------------------------------------------------------

    /// <summary>
    /// Under the budget the reader decodes exactly as <c>ReadAsStringAsync</c> did before it: the
    /// Content-Type charset when there is one (it wins over a BOM), else a BOM (UTF-8, UTF-16 LE/BE,
    /// UTF-32 LE), else UTF-8 — the BOM itself not part of the text. Each expected string is what
    /// <c>ReadAsStringAsync</c> returns for the same bytes and header, computed in the test.
    /// </summary>
    [Theory]
    [InlineData("FFFE4100E900", "text/html")]                     // UTF-16 LE BOM, no charset
    [InlineData("FEFF004100E9", "text/html")]                     // UTF-16 BE BOM, no charset
    [InlineData("EFBBBF41C3A9", "text/html")]                     // UTF-8 BOM, no charset
    [InlineData("FFFE000041000000", "text/html")]                 // UTF-32 LE BOM, no charset
    [InlineData("41C3A9", "text/html")]                           // no charset, no BOM: UTF-8
    [InlineData("41C3A9", null)]                                  // no Content-Type at all
    [InlineData("41C3A9", "text/html; charset=utf-8")]
    [InlineData("80E941", "text/html; charset=iso-8859-1")]
    [InlineData("FFFE4100", "text/plain; charset=utf-8")]         // the charset wins over a BOM
    [InlineData("EFBBBF41C3A9", "text/html; charset=utf-8")]      // a BOM matching the charset is skipped
    [InlineData("FFFE4100E900", "text/html; charset=utf-16")]     // the same for UTF-16 LE
    [InlineData("FEFF004100E9", "text/html; charset=utf-16BE")]   // and UTF-16 BE
    [InlineData("41E9", "text/html; charset=\"iso-8859-1\"")]     // a quoted charset
    [InlineData("80E941", "text/html; charset=windows-1252")]     // a code page (the provider is registered)
    public async Task Decoding_matches_ReadAsStringAsync(string hex, string? contentType)
    {
        var bytes = Hex(hex);
        var reference = new ByteArrayContent(bytes);
        if (contentType is not null) reference.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        var expected = await reference.ReadAsStringAsync();
        using var response = Response(bytes, contentType);

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, 1024 * 1024, CancellationToken.None);

        text.Should().Be(expected);
        bytesRead.Should().Be(bytes.Length);
        cut.Should().BeFalse();
    }

    /// <summary>
    /// <c>charset=windows-1252</c> is a valid charset and is decoded as one: 0x80 is the euro sign.
    /// On .NET without the code-pages provider <c>ReadAsStringAsync</c> refuses this charset with an
    /// InvalidOperationException (measured in RED); the plan's rule is "the charset from Content-Type
    /// if valid", so the reader must decode it — not throw, and not fall back to UTF-8 (U+FFFD).
    /// </summary>
    [Fact]
    public async Task Windows_1252_charset_is_decoded_as_windows_1252()
    {
        using var response = Response(Hex("80E941"), "text/html; charset=windows-1252");

        var (text, _, _) = await WebService.ReadBodyAsync(response, 1024, CancellationToken.None);

        text.Should().Be("€éA");
    }

    /// <summary>A charset no encoding answers to is not valid: the reader falls back (BOM, then UTF-8) instead of failing the fetch.</summary>
    [Fact]
    public async Task Unknown_charset_falls_back_to_utf8()
    {
        using var response = Response(Hex("41C3A9"), "text/html; charset=bogus-xyz");

        var (text, bytesRead, _) = await WebService.ReadBodyAsync(response, 1024, CancellationToken.None);

        text.Should().Be("Aé");
        bytesRead.Should().Be(3);
    }

    // ---- P3 GREEN: decoding decisions, pinned ------------------------------------------------------

    /// <summary>
    /// An unknown charset falls back to the BOM before UTF-8: a UTF-16 LE body with a BOM and a
    /// bogus charset is read as UTF-16, the BOM not part of the text.
    /// </summary>
    [Theory]
    [InlineData("FFFE4100E900")]
    [InlineData("FEFF004100E9")]
    public async Task Unknown_charset_falls_back_to_the_bom(string hex)
    {
        using var response = Response(Hex(hex), "text/html; charset=bogus-xyz");

        var (text, _, _) = await WebService.ReadBodyAsync(response, 1024, CancellationToken.None);

        text.Should().Be("Aé");
    }

    /// <summary>
    /// A charset the runtime refuses to hand out (UTF-7 is disabled on .NET 5+) is treated as
    /// unknown, not allowed to fail the fetch.
    /// </summary>
    [Theory]
    [InlineData("utf-7")]
    [InlineData("x-no-such-encoding")]
    public async Task Unusable_charset_does_not_fail_the_read(string charset)
    {
        using var response = Response(Hex("41C3A9"), $"text/html; charset={charset}");

        var (text, _, _) = await WebService.ReadBodyAsync(response, 1024, CancellationToken.None);

        text.Should().Be("Aé");
    }

    /// <summary>
    /// The plan lists the UTF-32 BOM without an endianness; the reader honours both. (UTF-32 BE is
    /// one ReadAsStringAsync does not detect, so this case is pinned explicitly, not by reference.)
    /// </summary>
    [Fact]
    public async Task Utf32_big_endian_bom_is_honoured()
    {
        using var response = Response(Hex("0000FEFF00000041"), "text/plain");

        var (text, _, _) = await WebService.ReadBodyAsync(response, 1024, CancellationToken.None);

        text.Should().Be("A");
    }

    /// <summary>A windows-1252 body cut by the budget keeps every byte it read: a single-byte code page has no partial character.</summary>
    [Fact]
    public async Task Windows_1252_cut_keeps_every_byte_read()
    {
        using var response = Response(Hex("80E94142"), "text/html; charset=windows-1252");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, 3, CancellationToken.None);

        text.Should().Be("€éA");
        bytesRead.Should().Be(3);
        cut.Should().BeTrue();
    }

    /// <summary>
    /// The budget is a bound, not a sentinel: the largest budget a caller can name reads the whole
    /// body. DEFECT (P3 GREEN): <c>maxBytes + 1</c> overflows to <see cref="long.MinValue"/>, the read
    /// loop never runs, and the reader returns an empty body marked complete.
    /// </summary>
    [Fact]
    public async Task Budget_of_long_MaxValue_reads_the_whole_body()
    {
        using var response = Response(Encoding.ASCII.GetBytes("whole"), "text/plain");

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, long.MaxValue, CancellationToken.None);

        text.Should().Be("whole");
        bytesRead.Should().Be(5);
        cut.Should().BeFalse();
    }

    // ---- P3 GREEN: the token reaches a body that ignores it ----------------------------------------

    /// <summary>
    /// A response stream whose read ignores its token (it waits for ever) is still ended by the
    /// token: the reader waits on the token itself, not only on the stream.
    /// </summary>
    /// <para>
    /// Review F1: the read the reader walked away from still holds the reader's buffer and may write
    /// into it later. That buffer must never be one <see cref="ArrayPool{T}.Shared"/> hands to anyone
    /// else (the reader used to return a pooled chunk in <c>finally</c> while the read was pending).
    /// </para>
    [Fact]
    public async Task Stream_that_ignores_the_token_still_ends_with_it()
    {
        var deaf = new DeafStream(Encoding.ASCII.GetBytes("<html>"));
        using var response = Response(deaf, "text/html");
        using var cts = new CancellationTokenSource();

        var read = WebService.ReadBodyAsync(response, 1024 * 1024, cts.Token);
        await deaf.Pending.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        var heldByTheAbandonedRead = deaf.CapturedArray!;
        var handedOutHere = PoolHandsOut(heldByTheAbandonedRead);   // this thread first: a finally run by Cancel() returns here
        try
        {
            Func<Task> act = () => read.WaitAsync(TimeSpan.FromSeconds(10));

            await act.Should().ThrowAsync<OperationCanceledException>("a TimeoutException from the test's own WaitAsync means the reader never let go");
            handedOutHere.Should().BeFalse("the abandoned read still writes into that array");
            (await PoolHandsOutOnAnyThread(heldByTheAbandonedRead)).Should().BeFalse("the abandoned read still writes into that array");
        }
        finally
        {
            deaf.Release();
        }
    }

    /// <summary>
    /// A content that only implements the token-less serialize (HttpContent's base class then buffers
    /// it without the token) is still ended by the token: opening the stream is waited on with it.
    /// </summary>
    [Fact]
    public async Task Content_buffered_without_the_token_still_ends_with_it()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new DeafContent() };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Func<Task> act = () => WebService.ReadBodyAsync(response, 1024 * 1024, cts.Token).WaitAsync(TimeSpan.FromSeconds(10));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- review F1: the reader's buffer is never pooled -----------------------------------------

    /// <summary>
    /// Review F1: a response stream whose read ignores the token holds the buffer it was given, and
    /// writes into it (or fails) after the reader has been cancelled. The reader reads into its own
    /// private array, so no later renter of <see cref="ArrayPool{T}.Shared"/> — on this thread or any
    /// other — can be handed that array. (It used to be a pooled chunk returned in <c>finally</c>
    /// while the read was still pending; the next renter saw the late bytes.)
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoned_read_never_writes_into_a_pooled_array(bool lateReadFaults)
    {
        var late = new LateStream(lateReadFaults);
        using var response = Response(late, "text/plain");
        using var cts = new CancellationTokenSource();

        var read = WebService.ReadBodyAsync(response, 1024 * 1024, cts.Token);
        await late.Pending.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        var captured = late.CapturedArray!;
        var handedOutHere = PoolHandsOut(captured);   // this thread first: a finally run by Cancel() returns here
        try
        {
            Func<Task> act = () => read.WaitAsync(TimeSpan.FromSeconds(10));
            await act.Should().ThrowAsync<OperationCanceledException>();

            captured.Should().NotBeNull("the stream saw the reader's buffer as an array");
            handedOutHere.Should().BeFalse("the abandoned read still holds that array and will write into it");
            (await PoolHandsOutOnAnyThread(captured)).Should().BeFalse("the abandoned read still holds that array and will write into it");
        }
        finally
        {
            late.Release();
        }

        // The late read really did happen into the captured array (the scenario is the real one).
        if (lateReadFaults)
        {
            Func<Task> lateRead = () => late.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await lateRead.Should().ThrowAsync<IOException>();
        }
        else
        {
            await late.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            captured[0].Should().Be((byte)'X');
        }
    }

    // ---- review F2: one growing buffer, capacity reported, exact-size string -----------------------

    /// <summary>
    /// Review F2: <c>PeakBufferedBytes</c> is the buffer's capacity, capped at budget+1 — the reader
    /// never allocates past what one byte over the budget needs — at the two production budgets.
    /// </summary>
    [Theory]
    [InlineData(4L * 1024 * 1024)]
    [InlineData(8L * 1024 * 1024)]
    public async Task Capacity_on_an_endless_body_is_budget_plus_one(long budget)
    {
        using var response = Response(new EndlessStream(), "text/plain");
        var stats = new BodyReadStats();

        var (_, bytesRead, cut) = await WebService.ReadBodyAsync(response, budget, CancellationToken.None, stats)
            .WaitAsync(TimeSpan.FromSeconds(60));

        bytesRead.Should().Be(budget);
        cut.Should().BeTrue();
        stats.PeakBufferedBytes.Should().BeLessThanOrEqualTo(budget + 1);
        stats.PeakBufferedBytes.Should().Be(budget + 1, "an endless body fills the buffer to budget+1");
    }

    /// <summary>
    /// A small body of undeclared length: the buffer starts at 64 KiB (or budget+1 when that is
    /// smaller) and never grows, so its capacity — not the 100 bytes it holds — is what is reported,
    /// and no budget-sized array is allocated up front.
    /// </summary>
    [Theory]
    [InlineData(4L * 1024 * 1024, 64 * 1024)]
    [InlineData(1000, 1001)]
    public async Task Small_body_of_unknown_length_starts_at_one_chunk(long budget, long capacity)
    {
        using var response = Response(Encoding.ASCII.GetBytes(new string('s', 100)), "text/plain");
        response.Content.Headers.ContentLength.Should().BeNull("the stream is not seekable: no length is declared");
        var stats = new BodyReadStats();

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, budget, CancellationToken.None, stats);

        text.Should().Be(new string('s', 100));
        bytesRead.Should().Be(100);
        cut.Should().BeFalse();
        stats.PeakBufferedBytes.Should().Be(capacity, "PeakBufferedBytes is the allocated capacity, not the bytes held");
    }

    /// <summary>
    /// A small body with a declared Content-Length: the buffer is sized to the length plus the one
    /// byte that tells "exactly" from "more" — no 64 KiB chunk, and nothing budget-sized.
    /// </summary>
    [Fact]
    public async Task Small_body_with_a_declared_length_is_sized_to_it()
    {
        using var response = Response(Encoding.ASCII.GetBytes(new string('s', 100)), "text/plain");
        response.Content.Headers.ContentLength = 100;
        var stats = new BodyReadStats();

        var (text, _, cut) = await WebService.ReadBodyAsync(response, 4L * 1024 * 1024, CancellationToken.None, stats);

        text.Should().Be(new string('s', 100));
        cut.Should().BeFalse();
        stats.PeakBufferedBytes.Should().BeLessThanOrEqualTo(Chunk, "no budget-sized allocation up front");
        stats.PeakBufferedBytes.Should().Be(101, "the declared length plus the one byte past it");
    }

    /// <summary>
    /// The declared length is a sizing hint, never a bound: a body longer than its Content-Length
    /// (in memory nothing enforces the header) is read to the end, the buffer growing past the hint.
    /// A declared 0 must not leave a zero-length buffer whose read looks like the end of the body.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Declared_length_that_undercounts_does_not_cut_the_body(long declared)
    {
        var body = new string('u', 70_000);
        using var response = Response(Encoding.ASCII.GetBytes(body), "text/plain");
        response.Content.Headers.ContentLength = declared;

        var (text, bytesRead, cut) = await WebService.ReadBodyAsync(response, 1024 * 1024, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        text.Should().Be(body);
        bytesRead.Should().Be(body.Length);
        cut.Should().BeFalse();
    }

    /// <summary>A declared length past the budget does not size the buffer: its capacity is still budget+1.</summary>
    [Fact]
    public async Task Declared_length_past_the_budget_is_capped_at_budget_plus_one()
    {
        const long Budget = 1024 * 1024;
        using var response = Response(new EndlessStream(), "text/plain");
        response.Content.Headers.ContentLength = 100L * 1024 * 1024;
        var stats = new BodyReadStats();

        var (_, bytesRead, cut) = await WebService.ReadBodyAsync(response, Budget, CancellationToken.None, stats)
            .WaitAsync(TimeSpan.FromSeconds(30));

        bytesRead.Should().Be(Budget);
        cut.Should().BeTrue();
        stats.PeakBufferedBytes.Should().Be(Budget + 1);
    }

    /// <summary>
    /// What one read allocates, measured on this thread (the stream completes every read
    /// synchronously, so the whole read runs here). A body of declared length B read with budget B
    /// is one B+1 buffer plus the 2B string (UTF-16): ≤ 3.5·B. The old reader (a doubling
    /// MemoryStream, then <c>char[GetMaxCharCount]</c>, then a string) took about 6·B here.
    /// A declared length past the budget allocates the same: the buffer starts at budget+1.
    /// </summary>
    [Theory]
    [InlineData(1L * 1024 * 1024, false)]
    [InlineData(4L * 1024 * 1024, false)]
    [InlineData(1L * 1024 * 1024, true)]
    [InlineData(4L * 1024 * 1024, true)]
    public void Allocation_with_a_declared_length_is_about_three_times_the_budget(long budget, bool declaredPastBudget)
    {
        var allocated = AllocatedByOneRead(budget, declared: declaredPastBudget ? budget * 100 : budget, finiteLength: declaredPastBudget ? null : budget);

        allocated.Should().BeLessThanOrEqualTo((long)(3.5 * budget),
            $"one {budget + 1}-byte buffer and a {2 * budget}-byte string; measured {allocated} bytes");
    }

    /// <summary>
    /// An endless body of undeclared length: the buffer doubles from 64 KiB to its budget+1 cap
    /// (≤ 3·B allocated over its growth, the worst case being a power-of-two budget) plus the 2B
    /// string: ≤ 5·B and a little. The old reader took about 8·B (a MemoryStream doubled to 2·B, a
    /// <c>char[GetMaxCharCount]</c> of 2·B, and the string). See the report: 3.5·B is not reachable
    /// with a doubling buffer here.
    /// </summary>
    [Theory]
    [InlineData(1L * 1024 * 1024)]
    [InlineData(4L * 1024 * 1024)]
    public void Allocation_on_an_endless_body_stays_within_five_times_the_budget(long budget)
    {
        var allocated = AllocatedByOneRead(budget, declared: null, finiteLength: null);

        allocated.Should().BeLessThanOrEqualTo(5 * budget + 256 * 1024,
            $"the doubling buffer (≤ 3·B) and the exact-size string (2·B); measured {allocated} bytes");
    }

    /// <summary>
    /// Bytes allocated on this thread by one <c>ReadBodyAsync</c> of an ASCII body: endless when
    /// <paramref name="finiteLength"/> is null, with Content-Length <paramref name="declared"/> when given.
    /// The read must complete synchronously, or the per-thread measure would miss part of it.
    /// </summary>
    private static long AllocatedByOneRead(long budget, long? declared, long? finiteLength)
    {
        // Warm up: static constructors, the encoding provider and the JIT allocate on first use.
        using (var warm = Response(new SyncAsciiStream(10), "text/plain"))
            WebService.ReadBodyAsync(warm, 100, CancellationToken.None).GetAwaiter().GetResult();

        using var response = Response(new SyncAsciiStream(finiteLength), "text/plain");
        if (declared is not null) response.Content.Headers.ContentLength = declared;
        GC.Collect();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var task = WebService.ReadBodyAsync(response, budget, CancellationToken.None);
        var after = GC.GetAllocatedBytesForCurrentThread();

        task.IsCompletedSuccessfully.Should().BeTrue("the measure is only valid when the whole read ran on this thread");
        var (text, bytesRead, _) = task.Result;
        bytesRead.Should().Be(budget);
        text.Length.Should().Be((int)budget);
        return after - before;
    }

    // ---- P3 GREEN: a body that ends early, through the service ------------------------------------

    private const string Url = "http://192.0.2.1/page";   // TEST-NET-1: an IP literal, nothing resolved

    private sealed class OneAnswer(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(), RequestMessage = request });
    }

    private static Func<Task> Fetch(string tool, Exception failure)
    {
        var svc = new WebService(_ => false, new OneAnswer(() => new FailingContent(failure)), TimeSpan.FromSeconds(10));
        return tool == "scrape"
            ? () => svc.ScrapeAsync(Url)
            : () => svc.RequestAsync(Url, "GET", null, null);
    }

    /// <summary>
    /// The body read failing with an <see cref="IOException"/>, or an <see cref="HttpRequestException"/>
    /// whose inner exception is one, is the response ending early: a caller-facing IOException that
    /// names the URL, says so, and keeps the cause.
    /// </summary>
    [Theory]
    [InlineData("scrape", false)]
    [InlineData("scrape", true)]
    [InlineData("request", false)]
    [InlineData("request", true)]
    public async Task Body_that_ends_early_is_an_IOException_naming_the_url(string tool, bool wrapped)
    {
        var io = new IOException("The response ended prematurely.");
        Exception failure = wrapped ? new HttpRequestException("Error while copying content to a stream.", io) : io;

        var thrown = (await Fetch(tool, failure).Should().ThrowAsync<IOException>()).Which;

        thrown.Message.Should().Contain(Url);
        thrown.Message.Should().Contain("ended early");
        thrown.Message.Should().Contain("The response ended prematurely.", "the cause's own words are kept");
        thrown.InnerException.Should().BeSameAs(failure);
        WindowsMcp.ToolErrors.IsCallerFacing(thrown).Should().BeTrue();
    }

    /// <summary>
    /// An HttpRequestException during the body with no IOException inside is not an early end: it is
    /// the fetch failing, reported as such (the "could not be fetched" InvalidOperationException).
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task Body_failure_that_is_not_an_early_end_is_a_fetch_failure(string tool)
    {
        var failure = new HttpRequestException("The SSL connection could not be established.");

        var thrown = (await Fetch(tool, failure).Should().ThrowAsync<InvalidOperationException>()).Which;

        thrown.Message.Should().Contain(Url).And.Contain("could not be fetched");
        thrown.Message.Should().NotContain("ended early");
    }

    // ---- streams ---------------------------------------------------------------------------------

    /// <summary>
    /// A content whose stream opens and then fails its first read with the given exception, as is —
    /// not through HttpContent's buffering, which would wrap an IOException in an HttpRequestException.
    /// </summary>
    private sealed class FailingContent(Exception failure) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException("the body is read through its stream");

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new ThrowingStream(failure));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new ThrowingStream(failure));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw failure;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(failure);
    }

    /// <summary>Implements only the token-less serialize, and never finishes it.</summary>
    private sealed class DeafContent : HttpContent
    {
        private readonly TaskCompletionSource _never = new();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _never.Task;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>
    /// Sends a prefix, then every read waits whatever its token says — for ever, unless the test
    /// calls <see cref="Release"/>, which writes into the buffer the pending read was given (as a late
    /// network read would) and completes it. <see cref="Pending"/> completes when that read starts.
    /// </summary>
    private sealed class DeafStream(byte[] prefix) : Stream
    {
        private readonly TaskCompletionSource<int> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Memory<byte> _held;
        private bool _sent;

        public Task Pending => _pending.Task;

        /// <summary>The array behind the buffer the pending read holds.</summary>
        public byte[]? CapturedArray { get; private set; }

        public void Release()
        {
            if (_never.Task.IsCompleted || CapturedArray is null) return;
            _held.Span.Fill((byte)'X');
            _never.TrySetResult(_held.Length);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("the reader must read asynchronously");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                _held = buffer;
                CapturedArray = MemoryMarshal.TryGetArray<byte>(buffer, out var segment) ? segment.Array : null;
                _pending.TrySetResult();
                return new ValueTask<int>(_never.Task);
            }
            _sent = true;
            var n = Math.Min(buffer.Length, prefix.Length);
            prefix.AsMemory(0, n).CopyTo(buffer);
            return new ValueTask<int>(n);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // ---- review F1 helpers ------------------------------------------------------------------------

    /// <summary>
    /// Rents 64 KiB arrays from <see cref="ArrayPool{T}.Shared"/> on the calling thread (holding them
    /// all, so the pool cannot hand the same one back twice) and reports whether
    /// <paramref name="captured"/> was among them. It is never returned to the pool; the rest are.
    /// </summary>
    private static bool PoolHandsOut(byte[] captured)
    {
        var rented = new List<byte[]>();
        for (var i = 0; i < 32; i++) rented.Add(ArrayPool<byte>.Shared.Rent(64 * 1024));
        var hit = rented.Any(a => ReferenceEquals(a, captured));
        foreach (var a in rented)
            if (!ReferenceEquals(a, captured)) ArrayPool<byte>.Shared.Return(a);
        return hit;
    }

    /// <summary><see cref="PoolHandsOut"/> on this thread, eight pool threads and two dedicated threads.</summary>
    private static async Task<bool> PoolHandsOutOnAnyThread(byte[] captured)
    {
        var hits = new ConcurrentBag<bool> { PoolHandsOut(captured) };
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => hits.Add(PoolHandsOut(captured)))));
        var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() => hits.Add(PoolHandsOut(captured)))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return hits.Any(h => h);
    }

    /// <summary>
    /// Sends nothing; its first read ignores the token, holds the buffer it was given, and when the
    /// test calls <see cref="Release"/> writes 'X' into it (or fails with an IOException) — the late
    /// completion of a read the reader had already walked away from.
    /// </summary>
    private sealed class LateStream(bool fault) : Stream
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Pending => _pending.Task;
        public Task Completion { get; private set; } = Task.CompletedTask;
        public byte[]? CapturedArray { get; private set; }

        public void Release() => _gate.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("the reader must read asynchronously");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            CapturedArray = MemoryMarshal.TryGetArray<byte>(buffer, out var segment) ? segment.Array : null;
            var late = LateAsync(buffer);
            Completion = late;
            _pending.TrySetResult();
            return new ValueTask<int>(late);
        }

        private async Task<int> LateAsync(Memory<byte> buffer)
        {
            await _gate.Task;   // the token is ignored on purpose
            if (fault) throw new IOException("the late read failed");
            buffer.Span.Fill((byte)'X');
            return buffer.Length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>
    /// An ASCII stream ('x') whose async reads complete synchronously — endless, or
    /// <paramref name="length"/> bytes long — so a whole read stays on one thread.
    /// </summary>
    private sealed class SyncAsciiStream(long? length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = length is null ? buffer.Length : (int)Math.Min(buffer.Length, length.Value - _position);
            buffer[..n].Fill((byte)'x');
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer.AsSpan(offset, count)));
    }

    // ---- streams (RED) ---------------------------------------------------------------------------

    /// <summary>A forward-only stream over a byte array: no Length, no Seek, so the reader cannot shortcut.</summary>
    private sealed class OneWayStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }

    /// <summary>An ASCII stream that never ends, counting what was pulled from it.</summary>
    private sealed class EndlessStream : Stream
    {
        private long _total;

        public long TotalRead => Interlocked.Read(ref _total);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)'x');
            Interlocked.Add(ref _total, count);
            return count;
        }
    }

    /// <summary>Sends a prefix, then blocks every read until its token is cancelled.</summary>
    private sealed class StallingStream(byte[] prefix) : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("the reader must read asynchronously, with its token");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                var n = Math.Min(buffer.Length, prefix.Length);
                prefix.AsMemory(0, n).CopyTo(buffer);
                return n;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
