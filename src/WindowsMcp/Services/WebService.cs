using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed partial class WebService : IWebService
{
    // One HttpClient per service, and the service is a process singleton — the standard
    // guidance for the .NET HttpClient lifecycle. An instance field rather than a static so a
    // test can give it a short timeout (C-5) without touching every other test's client.
    // Its handler never follows a redirect itself: SendFollowingRedirectsAsync does, so every hop is
    // checked against the address policy before it is requested (todo.md: the guard was one hop deep).
    private readonly HttpClient _client;

    // The address policy: a resolved address for which this is true is refused. Null when private
    // addresses are allowed (tests against the loopback fixture), which skips resolution entirely.
    private readonly Func<IPAddress, bool>? _isBlocked;

    // The budget for one whole fetch, every redirect hop and the body included — not per hop, so a
    // chain of slow hops cannot stretch a call to MaxRedirects times the limit.
    private readonly TimeSpan _timeout;

    private readonly ILogger? _log;

    // The host-name lookup the address check uses (Dns.GetHostAddressesAsync in production).
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    /// <summary>HttpClient's own default, kept as the budget for a whole fetch.</summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(100);

    /// <summary>
    /// The most redirects one fetch follows. The next one is refused before it is requested: a loop,
    /// or a chain too long to be an honest one. HttpClient's own default is 50.
    /// </summary>
    internal const int MaxRedirects = 10;

    /// <summary>
    /// C-5 (review F9): the deepest element nesting below <c>&lt;body&gt;</c> the HTML→Markdown
    /// conversion is asked to walk. ReverseMarkdown recurses once per level and overflows the
    /// stack near 900 — which no <c>catch</c> can stop and which takes the whole server with it —
    /// so a deeper document is refused with an answer the caller can read. Measured iteratively
    /// on the parsed tree before the converter sees it.
    /// </summary>
    internal const int MaxNestingDepth = 300;

    /// <summary>Production constructor: SSRF protection is active (allowPrivateIps = false).</summary>
    public WebService(ILogger<WebService>? log = null)
        : this(allowPrivateIps: false, log) { }

    /// <summary>
    /// Test-accessible constructor. Set allowPrivateIps: true when using LocalHttpServerFixture
    /// (which binds to 127.0.0.1, otherwise blocked by SSRF protection).
    /// </summary>
    public WebService(bool allowPrivateIps, ILogger<WebService>? log = null)
        : this(allowPrivateIps, httpTimeout: null, log) { }

    /// <summary>
    /// C-5: the timeout the client applies to every request (its 100-second default when null),
    /// so a test can prove that a host that never answers is reported as a <see cref="TimeoutException"/>.
    /// </summary>
    internal WebService(bool allowPrivateIps, TimeSpan? httpTimeout, ILogger<WebService>? log = null)
        : this(handler: null, allowPrivateIps ? null : (Func<IPAddress, bool>)IsPrivateAddress, httpTimeout, log) { }

    /// <summary>
    /// Test seam: the address policy as a predicate (production is <see cref="IsPrivateAddress"/>),
    /// applied to the URL as given and to every redirect hop before it is requested.
    /// </summary>
    internal WebService(Func<IPAddress, bool> isBlocked, TimeSpan? httpTimeout = null, ILogger<WebService>? log = null)
        : this(handler: null, isBlocked, httpTimeout, log) { }

    /// <summary>
    /// Test seam: as above, with the handler the client sends through (a scripted handler that never
    /// follows redirects itself), so a redirect from https to http — which needs TLS on the far end —
    /// and the request sequence of a redirect chain can be tested without a network.
    /// </summary>
    internal WebService(Func<IPAddress, bool> isBlocked, HttpMessageHandler handler, TimeSpan? httpTimeout = null, ILogger<WebService>? log = null)
        : this((HttpMessageHandler?)handler, isBlocked, httpTimeout, log) { }

    /// <summary>
    /// Test seam (review R1): as above, with the resolver the address check uses for a host name
    /// (production is <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>), so a
    /// resolution that outlasts the fetch budget can be tested without a slow DNS server.
    /// </summary>
    internal WebService(Func<IPAddress, bool> isBlocked, HttpMessageHandler handler,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, TimeSpan? httpTimeout = null, ILogger<WebService>? log = null)
        : this((HttpMessageHandler?)handler, isBlocked, httpTimeout, log, resolve) { }

    private WebService(HttpMessageHandler? handler, Func<IPAddress, bool>? isBlocked, TimeSpan? httpTimeout, ILogger<WebService>? log,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _isBlocked = isBlocked;
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _log = log;
        _timeout = httpTimeout ?? DefaultTimeout;
        // The budget is enforced per fetch (FetchBudget), so the client's own per-request clock is off.
        _client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc />
    public async Task<ScrapeResult> ScrapeAsync(string url, int maxChars = 100000, CancellationToken ct = default)
    {
        if (maxChars < 1)
            throw new ArgumentException($"maxChars must be positive, got {maxChars}.", nameof(maxChars));
        ct.ThrowIfCancellationRequested();
        var start = ParseUrl(url);

        string html;
        string finalUrl;
        long bytesRead;
        bool downloadTruncated;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_timeout);
        try
        {
            // PR #57 review: the first URL's address check (a DNS lookup) is inside the budget too.
            await ValidateUrlAsync(start, redirectFrom: null, budget.Token);
            var (response, final, _) = await SendFollowingRedirectsAsync(
                start, HttpMethod.Get, headers: null, body: null, refuseDowngrade: true, budget.Token);
            using (response)
            {
                response.EnsureSuccessStatusCode();
                // P3 (WMCP-07): at most 8 MiB of HTML is held, however large the page says it is.
                (html, bytesRead, downloadTruncated) = await ReadBodyOrEndedEarlyAsync(response, ScrapeBudgetBytes, Display(url, start), budget.Token);
            }
            // After redirects: the URL the content actually answered — without any credentials
            // the caller or a Location put in it (review F12), which the model would quote back.
            finalUrl = WithoutUserInfo(final) ?? url;
        }
        catch (HttpRequestException ex)
        {
            // Caller-facing (ToolErrors): a 404 or a refused connection is an answer, not a fault.
            throw new InvalidOperationException($"{Display(url, start)} could not be fetched: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TimedOut(Display(url, start), ex);
        }

        var document = new HtmlParser().ParseDocument(html);
        var depth = NestingDepth(document);
        if (depth > MaxNestingDepth)
            throw new InvalidOperationException(
                $"{Display(url, start)} nests its elements {depth} levels deep, past the {MaxNestingDepth}-level limit the " +
                "HTML-to-Markdown conversion can walk. Read the raw HTML with http_request instead.");

        var markdown = new ReverseMarkdown.Converter().Convert(html);
        var content = TextCap.Cut(markdown, maxChars, out var truncated);
        return new ScrapeResult("http", finalUrl, TitleOf(document), markdown.Length, truncated, content,
            DownloadTruncated: downloadTruncated, BytesRead: bytesRead);
    }

    /// <summary>
    /// The document's own title — the first HTML <c>&lt;title&gt;</c> element, as a browser
    /// resolves it (an SVG tooltip, a commented-out tag or a string inside a script is not one) —
    /// entities decoded and whitespace collapsed; null when the page has none or it is blank.
    /// </summary>
    internal static string? HtmlTitle(string html) => TitleOf(new HtmlParser().ParseDocument(html));

    private static string? TitleOf(IDocument document)
    {
        var title = Whitespace().Replace(document.Title ?? "", " ").Trim();
        return title.Length == 0 ? null : title;
    }

    /// <summary>
    /// How deep the elements below <c>&lt;body&gt;</c> nest (its own children are level 1),
    /// walked with an explicit stack so the measurement itself cannot overflow.
    /// </summary>
    internal static int NestingDepth(IDocument document)
    {
        var body = document.Body;
        if (body is null) return 0;
        int deepest = 0;
        var stack = new Stack<(IElement Element, int Depth)>();
        stack.Push((body, 0));
        while (stack.Count > 0)
        {
            var (element, depth) = stack.Pop();
            if (depth > deepest) deepest = depth;
            foreach (var child in element.Children)
                stack.Push((child, depth + 1));
        }
        return deepest;
    }

    /// <summary>
    /// The URL as it was fetched (<see cref="Uri.AbsoluteUri"/>, every escape intact — not the
    /// display form <c>ToString()</c> gives, which unescapes <c>%20</c>), minus any user info.
    /// </summary>
    private static string? WithoutUserInfo(Uri? uri)
    {
        if (uri is null) return null;
        if (string.IsNullOrEmpty(uri.UserInfo)) return uri.AbsoluteUri;
        return new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.AbsoluteUri;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public async Task<HttpResponseDto> RequestAsync(
        string url,
        string method,
        IDictionary<string, string>? headers,
        string? body,
        long maxBytes = DefaultRequestBudgetBytes,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (maxBytes < 1)
            throw new ArgumentException($"maxBytes must be positive, got {maxBytes}.", nameof(maxBytes));
        // Review F6: the method is an argument, decided before any lookup leaves the machine; an
        // invalid one threw FormatException, which the SDK masked.
        HttpMethod httpMethod;
        try
        {
            httpMethod = new HttpMethod(method);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException(
                $"Invalid HTTP method {System.Text.Json.JsonSerializer.Serialize(method)}: a method is a single token " +
                "such as GET, POST, PUT, PATCH, DELETE or HEAD.", nameof(method), ex);
        }
        var start = ParseUrl(url);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_timeout);
        try
        {
            await ValidateUrlAsync(start, redirectFrom: null, budget.Token);
            // An https page redirecting down to http is not followed (HttpClient's rule too): the
            // 3xx itself is the answer, Location and all.
            var (response, _, unfollowed) = await SendFollowingRedirectsAsync(
                start, httpMethod, headers, body, refuseDowngrade: false, budget.Token);
            using (response)
            {
                // PR #57 review: a redirect returned unfollowed is answered by its status and
                // Location; its body is never read, so one that stalls cannot hide them.
                var (responseBody, bytesRead, bodyTruncated) = unfollowed
                    ? ("", 0L, false)
                    : await ReadBodyOrEndedEarlyAsync(response, maxBytes, Display(url, start), budget.Token);

                // Raw, as the server sent them: the typed collection rewrites a Location such as
                // myapp://callback?code=X into myapp://callback/?code=X.
                var responseHeaders = response.Headers.NonValidated
                    .Concat(response.Content.Headers.NonValidated)
                    .ToDictionary(
                        h => h.Key,
                        h => string.Join(", ", h.Value));

                return new HttpResponseDto(
                    Status: (int)response.StatusCode,
                    Headers: responseHeaders,
                    Body: responseBody,
                    BodyTruncated: bodyTruncated,
                    BytesRead: bytesRead);
            }
        }
        catch (HttpRequestException ex)
        {
            // Caller-facing (ToolErrors), as scrape's: a refused connection or a name that does not
            // resolve is an answer. Escaping as HttpRequestException, the SDK masked it.
            throw new InvalidOperationException($"{Display(url, start)} could not be fetched: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TimedOut(Display(url, start), ex);
        }
    }

    /// <summary>
    /// P3 (WMCP-07): read the body of <paramref name="r"/> (already <c>ResponseHeadersRead</c>) to at most
    /// <paramref name="maxBytes"/>, reading one byte past it to tell "exactly the limit" from "more", and
    /// decode it as <c>ReadAsStringAsync</c> would, dropping a multi-byte sequence the limit cut.
    /// <paramref name="stats"/>, when given, receives what the reader buffered (a test seam).
    /// </summary>
    internal static async Task<(string Text, long BytesRead, bool Truncated)> ReadBodyAsync(
        HttpResponseMessage r, long maxBytes, CancellationToken ct, BodyReadStats? stats = null)
    {
        // WaitAsync: a content whose stream ignores the token (one buffered by HttpContent's base
        // class) still ends when the budget does.
        await using var stream = await r.Content.ReadAsStreamAsync(ct).WaitAsync(ct).ConfigureAwait(false);
        // One byte past the budget tells "exactly the budget" from "more"; nothing past that is read.
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "The body budget cannot be negative.");
        long limit = maxBytes == long.MaxValue ? long.MaxValue : maxBytes + 1;
        // One array can hold no more than Array.MaxLength; a larger budget is cut there.
        int cap = (int)Math.Min(limit, Array.MaxLength);

        // Review F1/F2 (P3): one private buffer, read into directly. It is never pooled, so a read
        // abandoned by WaitAsync can only ever write into memory nobody else is handed; it grows by
        // doubling but never past the cap, and starts at the declared length when that is smaller.
        long? declared = r.Content.Headers.ContentLength;
        int initial = (int)Math.Min(cap, declared is >= 0 ? Math.Max(declared.Value + 1, 1) : ReadChunkBytes);
        var buffer = new byte[Math.Max(initial, 1)];
        int held = 0;
        if (stats is not null) stats.PeakBufferedBytes = buffer.Length;
        while (held < cap)
        {
            if (held == buffer.Length)
            {
                Array.Resize(ref buffer, (int)Math.Min(cap, Math.Max((long)buffer.Length * 2, ReadChunkBytes)));
                if (stats is not null) stats.PeakBufferedBytes = Math.Max(stats.PeakBufferedBytes, buffer.Length);
            }
            int want = Math.Min(ReadChunkBytes, buffer.Length - held);
            int read = await stream.ReadAsync(buffer.AsMemory(held, want), ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            if (read == 0) break;
            held += read;
        }

        bool truncated = held > maxBytes || (held == cap && cap < limit);
        var bytes = buffer.AsSpan(0, (int)Math.Min(held, maxBytes));
        return (Decode(bytes, r.Content.Headers.ContentType?.CharSet, truncated), bytes.Length, truncated);
    }
    /// <summary>The body bytes read per stream read: the reader holds at most the budget plus this.</summary>
    private const int ReadChunkBytes = 64 * 1024;

    /// <summary>P3 decision 1: scrape reads at most 8 MiB of HTML.</summary>
    internal const long ScrapeBudgetBytes = 8L * 1024 * 1024;

    /// <summary>P3 decision 1: http_request reads at most 4 MiB unless max_bytes says otherwise.</summary>
    internal const long DefaultRequestBudgetBytes = 4L * 1024 * 1024;

    /// <summary>
    /// <see cref="ReadBodyAsync"/>, with a body that stops short of its Content-Length (the server
    /// closed or reset the connection) reported as what it is - an incomplete response - instead of
    /// a fetch failure or, worse, a short body passed off as the whole one.
    /// </summary>
    private static async Task<(string Text, long BytesRead, bool Truncated)> ReadBodyOrEndedEarlyAsync(
        HttpResponseMessage r, long maxBytes, string url, CancellationToken ct)
    {
        try
        {
            return await ReadBodyAsync(r, maxBytes, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new IOException($"The response from {url} ended early, before its whole body arrived: {ex.Message}", ex);
        }
        catch (HttpRequestException ex) when (ex.InnerException is IOException io)
        {
            throw new IOException($"The response from {url} ended early, before its whole body arrived: {io.Message}", ex);
        }
    }

    static WebService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>
    /// The body as text, as <c>ReadAsStringAsync</c> would read it: the Content-Type charset when it
    /// names an encoding this runtime knows (code pages included, so windows-1252 works), else a
    /// byte-order mark, else UTF-8; a mark matching the chosen encoding is skipped. A body the budget
    /// cut is decoded without flushing, so a multi-byte sequence the cut split is dropped, never
    /// turned into U+FFFD.
    /// </summary>
    private static string Decode(ReadOnlySpan<byte> bytes, string? charset, bool truncated)
    {
        Encoding? encoding = null;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                // an unknown or unusable charset (utf-7 is disabled): fall through to the mark, then UTF-8
            }
        }
        int skip = 0;
        if (encoding is null)
        {
            (encoding, skip) = FromByteOrderMark(bytes);
        }
        else
        {
            var preamble = encoding.GetPreamble();
            if (preamble.Length > 0 && bytes.StartsWith(preamble)) skip = preamble.Length;
        }

        // Exactly the string's own size (review F2): count first, then decode into the string.
        var body = bytes[skip..];
        int count = encoding.GetDecoder().GetCharCount(body, flush: !truncated);
        unsafe
        {
            fixed (byte* start = body)
            {
                var state = (Address: (IntPtr)start, body.Length, Encoding: encoding, Flush: !truncated);
                return string.Create(count, state, static (chars, s) =>
                {
                    var source = new ReadOnlySpan<byte>((byte*)s.Address, s.Length);
                    s.Encoding.GetDecoder().GetChars(source, chars, s.Flush);
                });
            }
        }
    }

    private static (Encoding Encoding, int Skip) FromByteOrderMark(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xFE && b[2] == 0 && b[3] == 0) return (new UTF32Encoding(false, true), 4);
        if (b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 0xFE && b[3] == 0xFF) return (new UTF32Encoding(true, true), 4);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return (new UTF8Encoding(false), 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return (new UnicodeEncoding(false, true), 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return (new UnicodeEncoding(true, true), 2);
        return (new UTF8Encoding(false), 0);
    }

    private TimeoutException TimedOut(string url, Exception inner)
    {
        var seconds = _timeout.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        return new TimeoutException($"{url} did not respond within {seconds}s.", inner);
    }

    /// <summary>
    /// Sends <paramref name="method"/> to <paramref name="start"/> and follows redirects itself, as
    /// HttpClient would — but every hop's URL passes <see cref="ValidateUrlAsync"/> (scheme, then
    /// address) before it is requested, so a public page cannot bounce the fetch onto a private
    /// address. Returns the last response (the caller disposes it) and the URL that answered.
    /// <list type="bullet">
    /// <item>301/302 turn POST into a bodiless GET; 303 turns anything but GET/HEAD into one;
    /// 307/308 keep method and body (HttpClient's RedirectHandler rules).</item>
    /// <item>Authorization and Proxy-Authorization are never re-sent on a redirect (HttpClient drops
    /// Authorization on every hop); a caller-supplied Cookie is not sent to a different origin than
    /// the one the caller named; Transfer-Encoding and Expect go with a dropped body.</item>
    /// <item>A 3xx without a usable Location, or one pointing at the same URL, is the answer.
    /// https → http, and a hop to a scheme other than http(s), are refused when
    /// <paramref name="refuseDowngrade"/>, else returned unfollowed.</item>
    /// <item>Only headers are read from a redirect; its body never is.</item>
    /// <item>The redirect after <see cref="MaxRedirects"/> is refused before it is requested.</item>
    /// </list>
    /// </summary>
    private async Task<(HttpResponseMessage Response, Uri Url, bool Unfollowed)> SendFollowingRedirectsAsync(
        Uri start, HttpMethod method, IDictionary<string, string>? headers, string? body,
        bool refuseDowngrade, CancellationToken ct)
    {
        var current = start;
        var redirects = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, current);
            if (headers is not null)
            {
                foreach (var (name, value) in headers)
                {
                    if (redirects > 0 && (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))) continue;
                    // Review F3: headers that describe a body go when a redirect dropped it.
                    if (body is null && (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Expect", StringComparison.OrdinalIgnoreCase))) continue;
                    if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) && !SameOrigin(start, current)) continue;
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }
            if (body is not null)
                request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

            // Review F1: headers only. A redirect's own body is never read — buffered, a 3xx could
            // hold any amount in memory before its Location was followed. The caller reads the final
            // body under the same budget.
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            // Review F2: a Location that is missing, empty, blank or unparseable is not a redirect
            // anyone can follow: the 3xx is the answer. Read raw — the typed header turns blanks into
            // a relative path. A redirect to this very URL IS followed (a server that sets a cookie
            // and sends the client back is common); a loop ends at MaxRedirects.
            string? location = response.Headers.NonValidated.TryGetValues("Location", out var locations)
                ? locations.FirstOrDefault() : null;
            if (status is not (300 or 301 or 302 or 303 or 307 or 308)
                || string.IsNullOrWhiteSpace(location)
                || !Uri.TryCreate(current, location.Trim(), out var next))
                return (response, current, false);

            try
            {
                ct.ThrowIfCancellationRequested();

                // Review F4: a hop to another scheme (an app callback, mailto:, file:) is not
                // followed; for http_request the 3xx is the answer, as for a downgrade below.
                if (!refuseDowngrade && next.Scheme is not ("http" or "https"))
                    return (response, current, true);

                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                {
                    if (!refuseDowngrade) return (response, current, true);
                    throw new InvalidOperationException(
                        $"{WithoutUserInfo(current)} redirected from https down to plain http " +
                        $"({WithoutUserInfo(next)}); a redirect that leaves https is not followed.");
                }

                // PR #57 review: the limit applies only to a redirect that would be followed; one
                // returned unfollowed above needs no further request.
                if (redirects == MaxRedirects)
                    throw new InvalidOperationException(
                        $"{WithoutUserInfo(start)} redirected more than {MaxRedirects} times (a redirect loop, or a " +
                        $"chain too long to follow); the redirect from {WithoutUserInfo(current)} to " +
                        $"{WithoutUserInfo(next)} was not followed.");

                await ValidateUrlAsync(next, redirectFrom: current, ct);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            response.Dispose();
            redirects++;
            if ((status == 303 && method != HttpMethod.Get && method != HttpMethod.Head)
                || (status is 300 or 301 or 302 && method == HttpMethod.Post))
            {
                method = HttpMethod.Get;
                body = null;
            }
            current = next;
        }
    }

    /// <summary>
    /// The URL to quote in a message: as the caller wrote it, unless it carries user info, which is
    /// stripped (review F12) — the model would quote the credentials back.
    /// </summary>
    private static string Display(string url, Uri uri) =>
        string.IsNullOrEmpty(uri.UserInfo) ? url : WithoutUserInfo(uri) ?? url;

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme == b.Scheme && a.Port == b.Port
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The URL as an absolute http(s) <see cref="Uri"/> whose host resolves to no address the policy
    /// blocks, else a caller-facing refusal. <paramref name="redirectFrom"/> is the page that sent
    /// the fetch here, named in the refusal so the caller can tell a hop from the URL they gave.
    /// </summary>
    private static Uri ParseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : throw new InvalidOperationException("Invalid URL format");

    private async Task ValidateUrlAsync(Uri uri, Uri? redirectFrom, CancellationToken ct)
    {
        var hop = redirectFrom is null ? "" : $"Redirect from {WithoutUserInfo(redirectFrom)} refused. ";

        // Review F5: the scheme is decided before the address. HttpClient refuses ftp:, file:,
        // data:, ws: and the rest with a NotSupportedException the client never sees, and a
        // scheme with no host would otherwise resolve "" — this machine — for the address check.
        if (uri.Scheme is not ("http" or "https"))
            throw new ArgumentException(
                $"{hop}Unsupported URL scheme '{uri.Scheme}' in '{Display(uri.OriginalString, uri)}': only http and https are fetched.",
                "url");

        if (_isBlocked is null) return;

        // Resolve hostname and check ALL resolved IPs (defends against DNS rebinding). IdnHost is
        // the host without the brackets an IPv6 literal carries in a URL.
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(uri.IdnHost, out var literal)
                ? [literal]
                // WaitAsync: the budget ends the lookup even if the resolver ignores its token.
                : await _resolve(uri.IdnHost, ct).WaitAsync(ct);
        }
        catch (SocketException)
        {
            // If resolution fails, let the HTTP client fail naturally
            return;
        }

        foreach (var addr in addresses)
        {
            if (_isBlocked(addr))
                throw new InvalidOperationException(redirectFrom is null
                    ? $"URL targets a private IP address; refusing (resolved: {addr})"
                    : $"{hop}It redirected to {WithoutUserInfo(uri)}, which targets a private IP address " +
                      $"(resolved: {addr}).");
        }
    }

    // internal for white-box testing of the SSRF range logic (InternalsVisibleTo).
    internal static bool IsPrivateAddress(IPAddress addr)
    {
        // Normalize IPv4-mapped IPv6 addresses (e.g. ::ffff:127.0.0.1)
        if (addr.IsIPv4MappedToIPv6)
            addr = addr.MapToIPv4();

        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = addr.GetAddressBytes();
            // 127.0.0.0/8 — loopback
            if (bytes[0] == 127) return true;
            // 10.0.0.0/8
            if (bytes[0] == 10) return true;
            // 172.16.0.0/12 — 172.16.x.x to 172.31.x.x
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            // 192.168.0.0/16
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            // 169.254.0.0/16 — link-local
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            // 0.0.0.0/8
            if (bytes[0] == 0) return true;
            return false;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // ::1 — IPv6 loopback
            if (addr.Equals(IPAddress.IPv6Loopback)) return true;
            var bytes = addr.GetAddressBytes();
            // fc00::/7 — unique local (fc00:: and fd00::)
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            // fe80::/10 — link-local
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
            return false;
        }

        return false;
    }
}

/// <summary>
/// P3 (WMCP-07) test seam: what <see cref="WebService.ReadBodyAsync"/> held in memory while it read,
/// so a test can prove the reader's own buffer stays bounded by the budget plus one read chunk.
/// </summary>
internal sealed class BodyReadStats
{
    /// <summary>The most body bytes the reader held at once.</summary>
    public long PeakBufferedBytes { get; set; }
}
