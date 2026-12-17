using System.Net;

namespace WindowsMcp.Tests.Fixtures;

public sealed class LocalHttpServerFixture : IDisposable
{
    private readonly HttpListener _listener;
    public string BaseUrl { get; }
    private readonly Task _serverTask;

    public LocalHttpServerFixture()
    {
        // Pick a random free port
        var tmp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tmp.Start();
        var port = ((IPEndPoint)tmp.LocalEndpoint).Port;
        tmp.Stop();

        BaseUrl = $"http://127.0.0.1:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _serverTask = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }

                // C-5: a real 404 status (the catch-all below answers "404" with status 200), so a
                // scrape can prove a failed fetch is a caller-facing refusal naming the URL.
                if (ctx.Request.Url!.AbsolutePath == "/missing")
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }

                // C-5: a 302 to /one, so a scrape can prove it reports the URL it ENDED at.
                if (ctx.Request.Url!.AbsolutePath == "/redirect")
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.RedirectLocation = BaseUrl + "/one";
                    ctx.Response.Close();
                    continue;
                }

                // Redirect SSRF: a redirect the test spells out — /redirect-to?status=307&location=<url>
                // answers that status (302 when absent) with that Location verbatim, absolute or
                // relative, any scheme. So a test can point a hop at a blocked address, a file: URL,
                // or back at /echo to see which method and body the next hop carried.
                if (ctx.Request.Url!.AbsolutePath == "/redirect-to")
                {
                    ctx.Response.StatusCode = int.TryParse(ctx.Request.QueryString["status"], out var status) ? status : 302;
                    ctx.Response.RedirectLocation = ctx.Request.QueryString["location"] ?? "/";
                    ctx.Response.Close();
                    continue;
                }

                // Redirect SSRF: /chain/N redirects to /chain/N-1 and /chain/0 is a page, so N is the
                // number of redirects a fetch has to follow — the test names it relative to
                // WebService.MaxRedirects instead of the fixture hard-coding a limit.
                if (ctx.Request.Url!.AbsolutePath.StartsWith("/chain/", StringComparison.Ordinal)
                    && int.TryParse(ctx.Request.Url!.AbsolutePath["/chain/".Length..], out var hops)
                    && hops is >= 0 and <= 1000)
                {
                    if (hops == 0)
                    {
                        var end = System.Text.Encoding.UTF8.GetBytes(
                            "<html><head><title>Chain end</title></head><body><p>End of the chain.</p></body></html>");
                        ctx.Response.ContentType = "text/html";
                        ctx.Response.OutputStream.Write(end, 0, end.Length);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 302;
                        ctx.Response.RedirectLocation = $"/chain/{hops - 1}";
                    }
                    ctx.Response.Close();
                    continue;
                }

                // Redirect SSRF: a redirect to itself, for ever.
                if (ctx.Request.Url!.AbsolutePath == "/loop")
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.RedirectLocation = "/loop";
                    ctx.Response.Close();
                    continue;
                }

                // Review F1: the headers arrive at once, then the body stalls — it promises 100 000
                // bytes, sends a few, and goes quiet. /stall-body?status=302&location=/one is a
                // redirect whose body never finishes (a client that buffers it hangs until its
                // budget runs out); with no query it is a 200 page whose body never finishes. On
                // its own task, as /slow, so the accept loop keeps serving.
                if (ctx.Request.Url!.AbsolutePath == "/stall-body")
                {
                    var stalled = ctx;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            stalled.Response.StatusCode =
                                int.TryParse(stalled.Request.QueryString["status"], out var code) ? code : 200;
                            if (stalled.Request.QueryString["location"] is { } target)
                                stalled.Response.RedirectLocation = target;
                            stalled.Response.ContentType = "text/html";
                            stalled.Response.ContentLength64 = 100_000;
                            var prefix = System.Text.Encoding.UTF8.GetBytes("<html><head><title>Stalled");
                            await stalled.Response.OutputStream.WriteAsync(prefix);
                            await stalled.Response.OutputStream.FlushAsync();
                            await Task.Delay(15_000);
                            stalled.Response.Abort();
                        }
                        catch
                        {
                            // The client gave up on the body (the point of this path) or the fixture
                            // was disposed while the delay was running.
                        }
                    });
                    continue;
                }

                // P3 (WMCP-07): /big?bytes=N&chunked=1 answers N bytes of ASCII HTML (BigBody), chunked
                // with no Content-Length when chunked=1, else with Content-Length N. Written in 64 KiB
                // pieces on its own task: a client that stops at its byte budget leaves the writer
                // blocked until it disposes the response, and the accept loop must keep serving.
                if (ctx.Request.Url!.AbsolutePath == "/big"
                    && long.TryParse(ctx.Request.QueryString["bytes"], out var bigBytes) && bigBytes >= 0)
                {
                    var big = ctx;
                    var chunked = big.Request.QueryString["chunked"] is "1" or "true";
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            big.Response.ContentType = "text/html; charset=utf-8";
                            if (chunked) big.Response.SendChunked = true;
                            else big.Response.ContentLength64 = bigBytes;
                            await WriteBigAsync(big.Response.OutputStream, bigBytes);
                            big.Response.Close();
                        }
                        catch
                        {
                            // The client stopped reading at its budget and closed the connection.
                        }
                    });
                    continue;
                }

                // P3 (WMCP-07): /declared-length?declared=D&send=S declares a Content-Length of D, sends
                // S bytes of BigBody and then holds the connection open for 30 s before aborting it, so
                // a reader that waits for the declared length (or for the end of the stream) is caught
                // by the clock. A Content-Length is a claim, not a bound.
                if (ctx.Request.Url!.AbsolutePath == "/declared-length"
                    && long.TryParse(ctx.Request.QueryString["declared"], out var declared)
                    && long.TryParse(ctx.Request.QueryString["send"], out var declaredSend))
                {
                    var held = ctx;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            held.Response.ContentType = "text/html; charset=utf-8";
                            held.Response.ContentLength64 = declared;
                            await WriteBigAsync(held.Response.OutputStream, declaredSend);
                            await held.Response.OutputStream.FlushAsync();
                            await Task.Delay(30_000);
                            held.Response.Abort();
                        }
                        catch
                        {
                            // The client disposed the response at its budget (the point of this path).
                        }
                    });
                    continue;
                }

                // P3 (WMCP-07): /premature-end?declared=D&send=S declares a Content-Length of D, sends S
                // bytes (S < D) and then closes the connection: an incomplete message, which a reader
                // must report as an error rather than return as a short success. The pause before the
                // abort lets the client parse the headers first, so the failure lands in the body read.
                if (ctx.Request.Url!.AbsolutePath == "/premature-end"
                    && long.TryParse(ctx.Request.QueryString["declared"], out var prematureDeclared)
                    && long.TryParse(ctx.Request.QueryString["send"], out var prematureSend))
                {
                    var cut = ctx;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            cut.Response.ContentType = "text/html; charset=utf-8";
                            cut.Response.ContentLength64 = prematureDeclared;
                            await WriteBigAsync(cut.Response.OutputStream, prematureSend);
                            await cut.Response.OutputStream.FlushAsync();
                            await Task.Delay(500);
                            cut.Response.Abort();
                        }
                        catch
                        {
                            // The client went away first.
                        }
                    });
                    continue;
                }

                // C-5: a path that answers only after a long delay, so a scrape with a short
                // client timeout can prove a host that does not respond in time is reported as a
                // TimeoutException. Answered on its own task: the accept loop must keep serving
                // the other paths while this one sleeps, or every test sharing the fixture stalls
                // behind it.
                if (ctx.Request.Url!.AbsolutePath == "/slow")
                {
                    var slow = ctx;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(3000);
                            var late = System.Text.Encoding.UTF8.GetBytes(
                                "<html><head><title>Slow</title></head><body><p>Eventually.</p></body></html>");
                            slow.Response.ContentType = "text/html";
                            await slow.Response.OutputStream.WriteAsync(late);
                            slow.Response.Close();
                        }
                        catch
                        {
                            // The client gave up (that is the point of this path) or the fixture
                            // was disposed while the delay was running.
                        }
                    });
                    continue;
                }

                // F9: a document nested N levels deep, so a scrape can prove that HTML deeper than
                // the converter's limit is refused with an answer rather than taken into a
                // recursive walk. The depth is in the path (/deep/301) so the test names the
                // number relative to WebService.MaxNestingDepth instead of the fixture hard-coding
                // one that can drift away from it.
                if (ctx.Request.Url!.AbsolutePath.StartsWith("/deep/", StringComparison.Ordinal)
                    && int.TryParse(ctx.Request.Url!.AbsolutePath["/deep/".Length..], out var levels)
                    && levels is > 0 and <= 100_000)
                {
                    var deep = System.Text.Encoding.UTF8.GetBytes(DeepPage(levels));
                    ctx.Response.ContentType = "text/html";
                    ctx.Response.OutputStream.Write(deep, 0, deep.Length);
                    ctx.Response.Close();
                    continue;
                }

                // C-5 GREEN: the request read back to the caller, so http_request's real service
                // path — headers forwarded, body sent, status and headers reported — can be proven
                // against a server instead of a mock. The method and a chosen request header come
                // back as RESPONSE headers; the request body comes back as the response body.
                if (ctx.Request.Url!.AbsolutePath == "/echo")
                {
                    string sent;
                    using (var reader = new StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8))
                        sent = reader.ReadToEnd();
                    ctx.Response.StatusCode = 201;
                    ctx.Response.AddHeader("X-Echo-Method", ctx.Request.HttpMethod);
                    ctx.Response.AddHeader("X-Echo-Auth", ctx.Request.Headers["Authorization"] ?? "(none)");
                    ctx.Response.AddHeader("X-Echo-Custom", ctx.Request.Headers["X-Custom"] ?? "(none)");
                    ctx.Response.AddHeader("X-Echo-Cookie", ctx.Request.Headers["Cookie"] ?? "(none)");
                    ctx.Response.AddHeader("X-Echo-Content-Type", ctx.Request.ContentType ?? "(none)");
                    // Review F3: the headers that describe a body, so a hop that dropped it can be checked.
                    ctx.Response.AddHeader("X-Echo-Transfer-Encoding", ctx.Request.Headers["Transfer-Encoding"] ?? "(none)");
                    ctx.Response.AddHeader("X-Echo-Expect", ctx.Request.Headers["Expect"] ?? "(none)");
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    var echoed = System.Text.Encoding.UTF8.GetBytes(sent);
                    ctx.Response.OutputStream.Write(echoed, 0, echoed.Length);
                    ctx.Response.Close();
                    continue;
                }

                // P3 GREEN: a page in windows-1252, declared as such, so scrape and http_request can be
                // shown to decode a code-page charset end to end (0x80 is the euro sign, 0x93/0x94 curly quotes).
                if (ctx.Request.Url!.AbsolutePath == "/cp1252")
                {
                    var page = Cp1252PageBytes;
                    ctx.Response.ContentType = "text/html; charset=windows-1252";
                    ctx.Response.OutputStream.Write(page, 0, page.Length);
                    ctx.Response.Close();
                    continue;
                }

                var body = ctx.Request.Url!.AbsolutePath switch
                {
                    "/" => "<html><body><h1>Hello</h1></body></html>",
                    "/a5" => A5ProbePage,
                    "/one" => "<html><head><title>One</title></head><body><p>One</p></body></html>",
                    "/titled" => TitledPage,
                    _ => "404"
                };
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "text/html";
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.Close();
            }
        });
    }

    public string UrlFor(string path) => BaseUrl + path;

    /// <summary>
    /// P3 (WMCP-07): the repeating line the <c>/big</c>, <c>/declared-length</c> and
    /// <c>/premature-end</c> bodies are made of — ASCII, so a byte count is a character count.
    /// </summary>
    internal const string BigLine = "<p>lorem ipsum dolor sit amet, consectetur adipiscing elit</p>\n";

    /// <summary>P3 GREEN: the <c>/cp1252</c> page as text — what a windows-1252 decoder must produce.</summary>
    internal const string Cp1252Page =
        "<html><head><title>Café € 5</title></head><body><p>naïve “quoted”</p></body></html>";

    /// <summary>
    /// P3 GREEN: the <c>/cp1252</c> page's bytes, spelled out so the fixture needs no code-pages provider:
    /// é and ï are their Latin-1 bytes, € is 0x80, the curly quotes are 0x93 and 0x94.
    /// </summary>
    internal static byte[] Cp1252PageBytes => System.Text.Encoding.Latin1.GetBytes(
        "<html><head><title>Café \u0080 5</title></head><body><p>naïve \u0093quoted\u0094</p></body></html>");

    /// <summary>P3: the first <paramref name="length"/> bytes of the endless <see cref="BigLine"/> stream.</summary>
    internal static string BigBody(int length)
    {
        var text = new System.Text.StringBuilder(length + BigLine.Length);
        while (text.Length < length) text.Append(BigLine);
        return text.ToString(0, length);
    }

    /// <summary>P3: writes <paramref name="count"/> bytes of <see cref="BigLine"/>s in 64 KiB pieces.</summary>
    private static async Task WriteBigAsync(Stream output, long count)
    {
        const int Piece = 64 * 1024;
        var line = System.Text.Encoding.ASCII.GetBytes(BigLine);
        var piece = new byte[Piece];
        for (var i = 0; i < Piece; i++) piece[i] = line[i % line.Length];
        // Every piece starts where the previous one stopped in the line pattern.
        long written = 0;
        while (written < count)
        {
            var offset = (int)(written % line.Length);
            var n = (int)Math.Min(Piece - line.Length, count - written);
            await output.WriteAsync(piece.AsMemory(offset, n));
            written += n;
        }
    }

    /// <summary>
    /// F9: a page whose body is <paramref name="levels"/> nested <c>&lt;div&gt;</c> elements around
    /// one word. Valid HTML that any browser renders — the depth is the only unusual thing about
    /// it, which is what makes it the input a converter that recurses per element cannot survive.
    /// </summary>
    internal static string DeepPage(int levels)
        => "<html><head><title>Deep</title></head><body>"
           + string.Concat(Enumerable.Repeat("<div>", levels))
           + "bottom"
           + string.Concat(Enumerable.Repeat("</div>", levels))
           + "</body></html>";

    /// <summary>
    /// C-5: a &lt;title&gt; that needs both of the rules the scrape result promises — an HTML entity
    /// to decode and whitespace (a newline, runs of spaces, leading and trailing padding) to
    /// collapse. Read as <c>A &amp; B C</c>.
    /// </summary>
    internal const string TitledPage =
        "<html><head><title>  A &amp; B\n  C </title></head><body><p>Body text.</p></body></html>";

    /// <summary>
    /// A-5 phase 1: the probe page <see cref="EdgeFixture"/> opens. One of each shape the DOM walk
    /// has to classify — Chromium maps them to Text / Hyperlink / Button / Edit / CheckBox /
    /// ComboBox / List+ListItem — a labelled input carrying a value, and a 3000 px spacer so the
    /// last paragraph is below the fold and must NOT appear in the page text until it is scrolled
    /// to (the off-screen rule the rest of the snapshot already applies, D-7).
    /// </summary>
    internal const string A5ProbePage = """
        <!doctype html>
        <html><head><meta charset="utf-8"><title>A5 Probe Page</title></head>
        <body>
          <h1>Probe heading</h1>
          <p>First paragraph of body text.</p>
          <p><span>inline span text</span></p>
          <p><a id="one" href="/one">A link to one</a></p>
          <p><button type="button">Press me</button></p>
          <p><label for="q">Search</label><input id="q" type="text" value="prefilled"></p>
          <p><label for="c">Tick</label><input id="c" type="checkbox" checked></p>
          <p><label for="s">Pick</label><select id="s"><option>Alpha</option><option>Beta</option></select></p>
          <ul><li>Item one</li><li>Item two</li></ul>
          <div style="height:3000px">tall spacer</div>
          <p>Last paragraph.</p>
        </body></html>
        """;

    public void Dispose()
    {
        _listener.Stop();
        try { _serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }
}
