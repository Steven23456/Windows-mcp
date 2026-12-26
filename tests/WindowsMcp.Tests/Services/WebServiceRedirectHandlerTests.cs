using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// Redirect SSRF (todo.md "SSRF guard is one hop deep"): the redirect loop <see cref="WebService"/>
/// runs itself once the client stops auto-following, driven through a scripted
/// <see cref="HttpMessageHandler"/> that answers each request with what the test says and records
/// what it was asked. Every host is an IP literal, so the address check resolves nothing and no
/// packet leaves the machine. This is the fast net and the only place the cases that need a far end
/// this machine cannot be — a public host, an https origin — can be asserted; the real client
/// against a real server is <see cref="WebServiceRedirectTests"/>.
/// </summary>
[Trait("Category", "Unit")]
public class WebServiceRedirectHandlerTests
{
    private const string Start = "http://192.0.2.1/start";   // TEST-NET-1: public by IsPrivateAddress

    private const string PageHtml = "<html><head><title>Landed</title></head><body><p>Landed.</p></body></html>";

    private sealed record SentRequest(
        string Method, Uri Uri, string? Authorization, string? Body, IReadOnlyDictionary<string, string> Headers)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>
    /// Answers every request with <c>respond(request)</c> and records what was sent. With a
    /// <paramref name="delay"/>, each answer takes that long (observing the token), as a slow
    /// server's would: the budget tests chain hops that are each quick but together are not.
    /// </summary>
    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond, TimeSpan delay = default)
        : HttpMessageHandler
    {
        private readonly List<SentRequest> _sent = [];

        public IReadOnlyList<SentRequest> Sent
        {
            get { lock (_sent) return [.. _sent]; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // A real handler observes the token before it sends; a cancelled hop is never "sent".
            ct.ThrowIfCancellationRequested();
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.ToDictionary(
                h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            lock (_sent)
                _sent.Add(new SentRequest(request.Method.Method, request.RequestUri!,
                    request.Headers.Authorization?.ToString(), body, headers));
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct);
            var response = respond(request);
            response.RequestMessage = request;
            return response;
        }
    }

    private static HttpResponseMessage Redirect(int status, string? location)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("") };
        if (location is not null)
            response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    private static HttpResponseMessage Ok(string html = PageHtml)
        => new(HttpStatusCode.OK) { Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html") };

    /// <summary>One redirect from <see cref="Start"/> to <paramref name="location"/>, then a page.</summary>
    private static ScriptedHandler OneRedirect(string location, int status = 302)
        => new(r => r.RequestUri!.AbsoluteUri == Start ? Redirect(status, location) : Ok());

    private static bool NeverBlocked(IPAddress _) => false;

    // ---- R1: a redirect to a blocked address is refused before that hop is requested ------------

    /// <summary>
    /// R1: the whole point. The URL the caller gave is public; its server answers 302 to a private
    /// address — the cloud metadata endpoint is the classic target — and the hop is refused BEFORE
    /// it is requested, with the production policy, by an exception the caller sees.
    /// </summary>
    [Theory]
    [InlineData("http://10.0.0.5/admin", "10.0.0.5")]
    [InlineData("http://169.254.169.254/latest/meta-data/", "169.254.169.254")]
    [InlineData("http://127.0.0.1:8080/", "127.0.0.1")]
    [InlineData("http://192.168.1.1/", "192.168.1.1")]
    [InlineData("http://[::1]/", "::1")]
    [InlineData("http://[fd00::1]/", "fd00::1")]
    [InlineData("http://[::ffff:192.168.1.1]/", "192.168.1.1")]   // IPv4-mapped: the rebinding dodge
    public async Task ScrapeAsync_refuses_a_redirect_to_a_private_address_before_requesting_it(string target, string address)
    {
        var handler = OneRedirect(target);
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>(
            "InvalidOperationException is caller-facing (ToolErrors); the hop is a refusal, not a fault");
        thrown.Which.Message.Should().Contain(target, "the message names the redirect target that was refused");
        thrown.Which.Message.Should().Contain(address, "and the address it resolved to");
        thrown.Which.Message.Should().ContainEquivalentOf("redirect",
            "the caller typed a public URL: without the word, 'private IP' reads as a mistake about THEIR url");
        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start],
            "the blocked hop is refused before it is requested: one request, to the URL as given");
    }

    /// <summary>
    /// Review F4, the deliberate other half: http_request returns an https→http downgrade and a
    /// redirect to a scheme it does not fetch as an unfollowed 3xx, but a hop to a private address
    /// still THROWS. It is a security refusal — returning the 3xx would read as "the server said
    /// 302" and hide that the fetch was steered at the internal network — so it must be visible.
    /// </summary>
    [Theory]
    [InlineData("http://10.0.0.5/admin", "10.0.0.5")]
    [InlineData("http://169.254.169.254/latest/meta-data/", "169.254.169.254")]
    [InlineData("http://[::1]/", "::1")]
    public async Task RequestAsync_refuses_a_redirect_to_a_private_address_before_requesting_it(string target, string address)
    {
        var handler = OneRedirect(target);
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.RequestAsync(Start, "GET", null, null);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>(
            "http_request follows redirects too, so it has to check them too");
        thrown.Which.Message.Should().Contain(target);
        thrown.Which.Message.Should().Contain(address);
        handler.Sent.Should().ContainSingle().Which.Uri.AbsoluteUri.Should().Be(Start);
    }

    /// <summary>
    /// R1: EVERY hop, not just the first redirect — a public hop in between must not launder the
    /// private one behind it.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_refuses_a_private_address_two_redirects_deep()
    {
        const string middle = "http://192.0.2.2/middle";
        const string target = "http://169.254.169.254/latest/meta-data/";
        var handler = new ScriptedHandler(r => r.RequestUri!.AbsoluteUri switch
        {
            Start => Redirect(302, middle),
            middle => Redirect(301, target),
            _ => Ok(),
        });
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(target);
        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start, middle],
            "the public middle hop is fetched; the private one after it is not");
    }

    /// <summary>R1: the seam's predicate is the policy for the URL as given as well, not only for hops.</summary>
    [Fact]
    public async Task ScrapeAsync_refuses_a_blocked_url_given_directly_without_requesting_it()
    {
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.ScrapeAsync("http://10.0.0.5/admin");

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Sent.Should().BeEmpty();
    }

    // ---- R2: redirects to allowed addresses still work ------------------------------------------

    [Theory]
    [InlineData("http://192.0.2.1/a/b?q=1", "../c?x=1", "http://192.0.2.1/c?x=1")]
    [InlineData("http://192.0.2.1/a/b", "c", "http://192.0.2.1/a/c")]
    [InlineData("http://192.0.2.1/a/b", "/root", "http://192.0.2.1/root")]
    [InlineData("http://192.0.2.1/a/b", "//192.0.2.2/p", "http://192.0.2.2/p")]
    [InlineData("https://192.0.2.1/a/b", "//192.0.2.2/p", "https://192.0.2.2/p")]
    public async Task ScrapeAsync_resolves_a_relative_location_against_the_current_url(string start, string location, string expected)
    {
        var handler = new ScriptedHandler(r => r.RequestUri!.AbsoluteUri == start ? Redirect(302, location) : Ok());
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.ScrapeAsync(start);

        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([start, expected]);
        result.Url.Should().Be(expected, "the result names the URL the content came from");
        result.Title.Should().Be("Landed");
    }

    [Fact]
    public async Task ScrapeAsync_reports_the_final_url_of_a_chain_without_the_user_info_a_location_carried()
    {
        var handler = OneRedirect("http://bob:pw@192.0.2.2/x");
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.ScrapeAsync(Start);

        result.Url.Should().Be("http://192.0.2.2/x", "F12: credentials never come back in the result, wherever they came from");
        result.Content.Should().Contain("Landed");
    }

    /// <summary>
    /// R2: a 3xx with no Location is not a redirect anyone can follow. HttpClient returns it as the
    /// answer; the loop must too — not a NullReferenceException the SDK masks.
    /// </summary>
    [Fact]
    public async Task RequestAsync_returns_a_redirect_status_that_carries_no_location_as_the_answer()
    {
        var handler = new ScriptedHandler(_ => Redirect(302, null));
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(302);
        handler.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task ScrapeAsync_of_a_redirect_status_that_carries_no_location_is_a_caller_facing_refusal_naming_the_url()
    {
        var handler = new ScriptedHandler(_ => Redirect(302, null));
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(Start);
        handler.Sent.Should().ContainSingle();
    }

    // ---- R3: a redirect to a scheme that is not http(s) -----------------------------------------

    [Theory]
    [InlineData("file:///C:/Windows/win.ini", "file")]
    [InlineData("ftp://192.0.2.2/x", "ftp")]
    [InlineData("data:text/plain,hi", "data")]
    [InlineData("myapp://callback?code=X", "myapp")]   // review F4: scrape still refuses an app callback
    [InlineData("mailto:a@b.c", "mailto")]
    public async Task ScrapeAsync_refuses_a_redirect_to_a_scheme_it_does_not_fetch(string location, string scheme)
    {
        var handler = OneRedirect(location);
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        var message = (await act.Should().ThrowAsync<ArgumentException>(
            "the same refusal as a first URL with that scheme")).Which.Message;
        message.Should().Contain(scheme).And.Contain("http").And.Contain("https");
        handler.Sent.Should().ContainSingle();
    }

    /// <summary>
    /// Review F4 (replaces "RequestAsync_refuses_a_redirect_to_a_scheme_it_does_not_fetch"): for
    /// http_request a redirect to a scheme it does not fetch is an ANSWER, exactly like https down to
    /// http — an OAuth flow that ends in <c>myapp://callback?code=X</c> carries its result in the
    /// Location. The 3xx comes back unfollowed, status and Location, after one request. scrape, which
    /// cannot turn a 3xx into a page, still refuses (above).
    /// </summary>
    [Theory]
    [InlineData("myapp://callback?code=X", "myapp", "code=X")]
    [InlineData("mailto:a@b.c", "mailto", "a@b.c")]
    [InlineData("file:///C:/Windows/win.ini", "file", "win.ini")]
    [InlineData("ftp://192.0.2.2/x", "ftp", "192.0.2.2")]
    public async Task RequestAsync_returns_a_redirect_to_a_scheme_it_does_not_fetch_unfollowed(
        string location, string scheme, string marker)
    {
        var handler = OneRedirect(location);
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(302, "the redirect is the answer, not a refusal");
        result.Headers.Should().ContainKey("Location").WhoseValue
            .Should().StartWith(scheme + ":", "the caller can see where it was being sent")
            .And.Contain(marker);
        handler.Sent.Should().ContainSingle("the hop to a scheme it does not fetch is never requested");
    }

    // ---- R4: method, body and Authorization across a hop, as HttpClient does them ---------------

    /// <summary>
    /// R4: HttpClient's rules (RedirectHandler.RequestRequiresForceGet): 303 turns anything but GET
    /// and HEAD into a bodiless GET; 301/302 do that to POST only; 307/308 keep method and body.
    /// </summary>
    [Theory]
    [InlineData(301, "POST", "GET", false)]
    [InlineData(302, "POST", "GET", false)]
    [InlineData(303, "POST", "GET", false)]
    [InlineData(303, "PUT", "GET", false)]
    [InlineData(303, "DELETE", "GET", false)]
    [InlineData(303, "HEAD", "HEAD", false)]
    [InlineData(302, "PUT", "PUT", true)]
    [InlineData(301, "PATCH", "PATCH", true)]
    [InlineData(307, "POST", "POST", true)]
    [InlineData(308, "POST", "POST", true)]
    [InlineData(307, "PUT", "PUT", true)]
    [InlineData(308, "PATCH", "PATCH", true)]
    public async Task RequestAsync_carries_the_method_and_body_across_a_redirect_as_httpclient_does(
        int status, string method, string expectedMethod, bool bodyKept)
    {
        const string body = "{\"a\":1}";
        var handler = OneRedirect("http://192.0.2.1/next", status);
        var svc = new WebService(NeverBlocked, handler);

        await svc.RequestAsync(Start, method, null, method == "HEAD" ? null : body);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[1].Uri.AbsoluteUri.Should().Be("http://192.0.2.1/next");
        handler.Sent[1].Method.Should().Be(expectedMethod);
        if (bodyKept)
            handler.Sent[1].Body.Should().Be(body, "307/308 promise the same request at the new address");
        else
            handler.Sent[1].Body.Should().BeNullOrEmpty("a request turned into a GET carries no body");
    }

    /// <summary>
    /// R4: a bearer token for one origin is not handed to another — a different host, a different
    /// port, or a different scheme is a different origin.
    /// </summary>
    [Theory]
    [InlineData("http://192.0.2.2/next")]
    [InlineData("http://192.0.2.1:8080/next")]
    [InlineData("https://192.0.2.1/next")]
    public async Task RequestAsync_does_not_forward_the_authorization_header_to_another_origin(string target)
    {
        var handler = OneRedirect(target, 307);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer s3cr3t-token" };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[0].Authorization.Should().Be("Bearer s3cr3t-token", "the origin the caller named gets the token");
        handler.Sent[1].Authorization.Should().BeNull("the origin it was redirected to does not");
    }

    // ---- R5: a fixed maximum of redirects -------------------------------------------------------

    private static ScriptedHandler Chain(int redirects, TimeSpan delay = default)
        => new(r =>
        {
            var path = r.RequestUri!.AbsolutePath;   // /hop/N
            var n = int.Parse(path["/hop/".Length..], System.Globalization.CultureInfo.InvariantCulture);
            return n < redirects ? Redirect(302, $"/hop/{n + 1}") : Ok();
        }, delay);

    [Fact]
    public async Task ScrapeAsync_follows_exactly_MaxRedirects_redirects()
    {
        var handler = Chain(WebService.MaxRedirects);
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.ScrapeAsync("http://192.0.2.1/hop/0");

        result.Title.Should().Be("Landed", "the last legal chain is followed to its end");
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1, "the URL as given plus every hop");
    }

    [Fact]
    public async Task ScrapeAsync_refuses_the_redirect_after_MaxRedirects_without_requesting_it()
    {
        var handler = Chain(WebService.MaxRedirects + 1);
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync("http://192.0.2.1/hop/0");

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1,
            "the one redirect too many is refused, not requested and then discarded");
    }

    /// <summary>
    /// Review F4, pinned on purpose: unlike a downgrade or a foreign scheme, the redirect limit still
    /// THROWS for http_request. Returning the eleventh 3xx would hand the caller one arbitrary step of
    /// a loop as if it were the server's answer; a loop has to be visible as a loop.
    /// </summary>
    [Fact]
    public async Task RequestAsync_refuses_the_redirect_after_MaxRedirects_without_requesting_it()
    {
        var handler = Chain(WebService.MaxRedirects + 1);
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.RequestAsync("http://192.0.2.1/hop/0", "GET", null, null);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1);
    }

    /// <summary>R5: a loop ends at the limit, and says so — the URL here has no digits to fake the number.</summary>
    [Fact]
    public async Task ScrapeAsync_of_a_redirect_loop_is_refused_naming_the_limit()
    {
        const string loop = "http://192.0.2.1/loop";
        var handler = new ScriptedHandler(_ => Redirect(302, loop));
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(loop);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().ContainEquivalentOf("redirect");
        message.Should().Contain(WebService.MaxRedirects.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "the caller is told the limit it ran into");
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1);
    }

    // ---- R6: https -> http is not followed --------------------------------------------------------

    /// <summary>
    /// R6: HttpClient never follows an https page down to http — the content would arrive over a
    /// channel anyone on the path can rewrite. Choice (as asked): scrape refuses, because it cannot
    /// convert a 3xx into a page; http_request returns the 3xx unfollowed, because a status is an
    /// answer there.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_refuses_a_redirect_from_https_down_to_http()
    {
        const string secure = "https://192.0.2.1/secure";
        const string plain = "http://192.0.2.1/plain";
        var handler = new ScriptedHandler(r => r.RequestUri!.AbsoluteUri == secure ? Redirect(302, plain) : Ok());
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(secure);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain(plain, "the message names the hop that was not followed");
        message.Should().Contain("https", "and why: it leaves https");
        handler.Sent.Should().ContainSingle("the http hop is never requested");
    }

    [Fact]
    public async Task RequestAsync_returns_a_redirect_from_https_down_to_http_unfollowed()
    {
        const string secure = "https://192.0.2.1/secure";
        const string plain = "http://192.0.2.1/plain";
        var handler = new ScriptedHandler(r => r.RequestUri!.AbsoluteUri == secure ? Redirect(302, plain) : Ok());
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(secure, "GET", null, null);

        result.Status.Should().Be(302, "the redirect is the answer");
        result.Headers.Should().ContainKey("Location").WhoseValue.Should().Be(plain,
            "the caller can see where it was being sent");
        handler.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task ScrapeAsync_follows_a_redirect_from_http_up_to_https()
    {
        const string secure = "https://192.0.2.1/start";
        var handler = OneRedirect(secure, 301);
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.ScrapeAsync(Start);

        result.Url.Should().Be(secure, "an upgrade is followed, and the result says it landed on https");
        handler.Sent.Should().HaveCount(2);
    }

    // ---- R7: cancellation between hops ----------------------------------------------------------

    /// <summary>
    /// R7: the caller cancels while the first hop is answering; the 302 still comes back. The next
    /// hop must not be requested, and the answer is a cancellation — not a timeout and not a
    /// wrapped InvalidOperationException.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_cancelled_between_hops_is_a_cancellation_and_the_next_hop_is_not_requested()
    {
        using var cts = new CancellationTokenSource();
        var handler = new ScriptedHandler(r =>
        {
            if (r.RequestUri!.AbsoluteUri != Start) return Ok();
            cts.Cancel();
            return Redirect(302, "http://192.0.2.2/next");
        });
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start, 100000, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task RequestAsync_cancelled_between_hops_is_a_cancellation_and_the_next_hop_is_not_requested()
    {
        using var cts = new CancellationTokenSource();
        var handler = new ScriptedHandler(r =>
        {
            if (r.RequestUri!.AbsoluteUri != Start) return Ok();
            cts.Cancel();
            return Redirect(307, "http://192.0.2.2/next");
        });
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.RequestAsync(Start, "POST", null, "{}", ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Sent.Should().ContainSingle();
    }

    // ---- GREEN G1: a caller-supplied Cookie stays with the origin the caller named ---------------

    /// <summary>
    /// G1: a Cookie header the caller put on an http_request is a session for the origin they
    /// named; a redirect to another host, port or scheme must not carry it there. Every other
    /// caller header still travels (HttpClient's behaviour), so the drop is specific to Cookie.
    /// </summary>
    [Theory]
    [InlineData("http://192.0.2.2/next")]        // another host
    [InlineData("http://192.0.2.1:8080/next")]   // another port
    [InlineData("https://192.0.2.1/next")]       // another scheme
    public async Task RequestAsync_does_not_forward_a_cookie_header_to_another_origin(string target)
    {
        var handler = OneRedirect(target, 307);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string> { ["Cookie"] = "session=s3cr3t", ["X-Custom"] = "kept" };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[0].Header("Cookie").Should().Be("session=s3cr3t", "the origin the caller named gets its cookie");
        handler.Sent[1].Header("Cookie").Should().BeNull("a different origin does not");
        handler.Sent[1].Header("X-Custom").Should().Be("kept", "only the credential is dropped, not every header");
    }

    /// <summary>G1: the other half — a hop that stays on the caller's origin keeps the session.</summary>
    [Theory]
    [InlineData("/next")]                       // relative: same origin by construction
    [InlineData("http://192.0.2.1/next")]       // absolute, same origin
    [InlineData("http://192.0.2.1:80/next")]    // the default port spelled out is the same origin
    public async Task RequestAsync_keeps_a_cookie_header_on_a_same_origin_redirect(string location)
    {
        var handler = OneRedirect(location, 302);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string> { ["Cookie"] = "session=s3cr3t" };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[1].Uri.AbsoluteUri.Should().Be("http://192.0.2.1/next");
        handler.Sent[1].Header("Cookie").Should().Be("session=s3cr3t");
    }

    /// <summary>
    /// G1: the origin compared against is the one the CALLER named, not the previous hop — so a
    /// chain that leaves and comes back sends the cookie at both ends and not in the middle.
    /// </summary>
    [Fact]
    public async Task RequestAsync_sends_the_cookie_only_on_the_hops_that_are_on_the_start_origin()
    {
        const string away = "http://192.0.2.2/away";
        const string back = "http://192.0.2.1/back";
        var handler = new ScriptedHandler(r => r.RequestUri!.AbsoluteUri switch
        {
            Start => Redirect(302, away),
            away => Redirect(302, back),
            _ => Ok(),
        });
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string> { ["Cookie"] = "session=s3cr3t" };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start, away, back]);
        handler.Sent.Select(s => s.Header("Cookie")).Should().Equal(["session=s3cr3t", null, "session=s3cr3t"],
            "a cookie for the start origin is sent to it, and only to it, however the chain wanders");
    }

    /// <summary>
    /// G1/G2: header names are case-insensitive on the wire, so the credential rules must be too —
    /// a caller writing <c>cookie</c> or <c>AUTHORIZATION</c> is not exempt from them.
    /// </summary>
    [Theory]
    [InlineData("cookie")]
    [InlineData("COOKIE")]
    [InlineData("authorization")]
    [InlineData("AUTHORIZATION")]
    public async Task RequestAsync_applies_the_credential_rules_whatever_the_header_names_case(string name)
    {
        var handler = OneRedirect("http://192.0.2.2/next", 307);
        var svc = new WebService(NeverBlocked, handler);
        var value = name.Equals("cookie", StringComparison.OrdinalIgnoreCase) ? "session=s3cr3t" : "Bearer s3cr3t";
        var headers = new Dictionary<string, string> { [name] = value };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[0].Header(name).Should().Be(value);
        handler.Sent[1].Header(name).Should().BeNull();
    }

    // ---- GREEN G2: Authorization is dropped on every hop, same origin included -------------------

    /// <summary>
    /// G2: HttpClient's RedirectHandler clears Authorization on every redirect, whatever the
    /// origin; the service matches it. Pinned so that relaxing it to "same origin keeps the token"
    /// is a deliberate change, not an accident. Other caller headers still travel.
    /// </summary>
    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RequestAsync_drops_the_authorization_header_even_on_a_same_origin_redirect(int status)
    {
        var handler = OneRedirect("/next", status);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer s3cr3t-token",
            ["X-Custom"] = "kept",
        };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[1].Uri.AbsoluteUri.Should().Be("http://192.0.2.1/next", "the hop stayed on the same origin");
        handler.Sent[0].Authorization.Should().Be("Bearer s3cr3t-token");
        handler.Sent[1].Authorization.Should().BeNull("Authorization is never re-sent on a redirect, as in HttpClient");
        handler.Sent[1].Header("X-Custom").Should().Be("kept");
    }

    // ---- GREEN G3: the budget is one clock for the whole fetch -----------------------------------

    /// <summary>
    /// G3: each hop answers well inside the budget, the chain as a whole does not. A per-hop clock
    /// would let this finish (8 x 150 ms against 500 ms); the per-fetch budget stops it part-way
    /// with a TimeoutException naming the URL the caller gave and the budget.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_budget_spans_every_hop_so_a_chain_of_quick_hops_that_is_slow_overall_times_out()
    {
        const string url = "http://192.0.2.1/hop/0";
        var handler = Chain(8, delay: TimeSpan.FromMilliseconds(150));
        var svc = new WebService(NeverBlocked, handler, TimeSpan.FromMilliseconds(500));

        Func<Task> act = () => svc.ScrapeAsync(url);

        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain(url).And.Contain("0.5s");
        handler.Sent.Should().HaveCountGreaterThan(1, "at least one hop answered inside the budget")
            .And.HaveCountLessThan(9, "the chain did not run to its end");
    }

    [Fact]
    public async Task RequestAsync_budget_spans_every_hop_so_a_chain_of_quick_hops_that_is_slow_overall_times_out()
    {
        const string url = "http://192.0.2.1/hop/0";
        var handler = Chain(8, delay: TimeSpan.FromMilliseconds(150));
        var svc = new WebService(NeverBlocked, handler, TimeSpan.FromMilliseconds(500));

        Func<Task> act = () => svc.RequestAsync(url, "GET", null, null);

        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain(url).And.Contain("0.5s");
        handler.Sent.Should().HaveCountGreaterThan(1).And.HaveCountLessThan(9);
    }

    /// <summary>A body that never finishes arriving: headers are in, the content stalls.</summary>
    private sealed class StallingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.Delay(TimeSpan.FromSeconds(10));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>
    /// G3: the budget covers the body as well as the hops — a server that sends its headers and
    /// then stalls is a timeout naming the URL, not a call that hangs past the budget.
    /// Review F1: while the loop sent with HttpClient's default (ResponseContentRead), the client
    /// buffered this body inside SendAsync under the budget token, so the test passed whether or not
    /// ReadAsStringAsync was given the token. With ResponseHeadersRead the body is read only by that
    /// call: without the budget token it waits out StallingContent's 10 s and returns a 200, and this
    /// test fails — it is the guard on that token now.
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task A_body_that_stalls_after_the_headers_times_out_within_the_budget(string tool)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent() });
        var svc = new WebService(NeverBlocked, handler, TimeSpan.FromMilliseconds(300));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Func<Task> act = tool == "scrape"
            ? () => svc.ScrapeAsync(Start)
            : () => svc.RequestAsync(Start, "GET", null, null);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain(Start);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the budget, not the stalled body, decides when the call ends");
    }

    // ---- GREEN G4: a Location that is not a URL --------------------------------------------------

    /// <summary>
    /// G4: a 3xx whose Location cannot be parsed is not a redirect anyone can follow. As with a
    /// missing Location, http_request returns it as the answer, Location and all, and nothing
    /// further is requested.
    /// </summary>
    [Theory]
    [InlineData("http://192.0.2.2:99999/")]   // port out of range
    [InlineData("http://[::1/")]              // unclosed IPv6 literal
    public async Task RequestAsync_returns_a_redirect_whose_location_is_not_a_url_as_the_answer(string location)
    {
        var handler = new ScriptedHandler(_ => Redirect(302, location));
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(302);
        result.Headers.Should().ContainKey("Location").WhoseValue.Should().Be(location);
        handler.Sent.Should().ContainSingle();
    }

    [Theory]
    [InlineData("http://192.0.2.2:99999/")]
    [InlineData("http://[::1/")]
    public async Task ScrapeAsync_of_a_redirect_whose_location_is_not_a_url_is_a_caller_facing_refusal_naming_the_url(string location)
    {
        var handler = new ScriptedHandler(_ => Redirect(302, location));
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(Start);
        handler.Sent.Should().ContainSingle();
    }

    /// <summary>
    /// G4: only the five redirect statuses are followed. A 304 (or the unused 305/306) with a
    /// Location is an answer, not an instruction to go elsewhere.
    /// </summary>
    [Theory]
    [InlineData(304)]
    [InlineData(305)]
    [InlineData(306)]
    public async Task RequestAsync_does_not_follow_a_3xx_that_is_not_a_redirect(int status)
    {
        var handler = OneRedirect("http://192.0.2.2/next", status);
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(status);
        handler.Sent.Should().ContainSingle();
    }

    // ---- GREEN G5: refusals never quote credentials -------------------------------------------

    /// <summary>
    /// G5 (review F12's rule, applied to the new messages): every refusal the redirect loop writes
    /// names its URLs without user info — the hop it refused, the page that sent it there, and the
    /// URL the caller started from.
    /// </summary>
    [Theory]
    [InlineData("private")]
    [InlineData("scheme")]
    [InlineData("limit")]
    [InlineData("downgrade")]
    public async Task ScrapeAsync_redirect_refusals_do_not_quote_user_info(string refusal)
    {
        string start;
        ScriptedHandler handler;
        switch (refusal)
        {
            case "private":
                start = "http://alice:s3cr3t@192.0.2.1/start";
                handler = new ScriptedHandler(_ => Redirect(302, "http://bob:hunter2@10.0.0.5/admin"));
                break;
            case "scheme":
                start = "http://alice:s3cr3t@192.0.2.1/start";
                handler = new ScriptedHandler(_ => Redirect(302, "ftp://bob:hunter2@192.0.2.2/x"));
                break;
            case "limit":
                start = "http://alice:s3cr3t@192.0.2.1/loop";
                handler = new ScriptedHandler(_ => Redirect(302, "http://bob:hunter2@192.0.2.1/loop"));
                break;
            default:
                start = "https://alice:s3cr3t@192.0.2.1/secure";
                handler = new ScriptedHandler(_ => Redirect(302, "http://bob:hunter2@192.0.2.1/plain"));
                break;
        }
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.ScrapeAsync(start);

        var message = (await act.Should().ThrowAsync<Exception>()).Which.Message;
        message.Should().NotContain("s3cr3t").And.NotContain("hunter2");
        message.Should().Contain("192.0.2", "the URLs are still named, without their credentials");
    }

    // ---- GREEN G6: every response the loop moves past is disposed --------------------------------

    private sealed class TrackedContent() : StringContent("")
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// G6: an intermediate 3xx holds a pooled connection until it is disposed. The hop the loop
    /// follows and the hop it refuses both release theirs; only the answer is the caller's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrapeAsync_disposes_every_redirect_response_it_does_not_return(bool refuseTheLastHop)
    {
        const string middle = "http://192.0.2.2/middle";
        var target = refuseTheLastHop ? "http://10.0.0.5/admin" : "http://192.0.2.3/end";
        var contents = new List<TrackedContent>();
        HttpResponseMessage Tracked(string location)
        {
            var content = new TrackedContent();
            contents.Add(content);
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = content };
            response.Headers.TryAddWithoutValidation("Location", location);
            return response;
        }
        var handler = new ScriptedHandler(r => r.RequestUri!.AbsoluteUri switch
        {
            Start => Tracked(middle),
            middle => Tracked(target),
            _ => Ok(),
        });
        var svc = new WebService(WebService.IsPrivateAddress, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        if (refuseTheLastHop)
            await act.Should().ThrowAsync<InvalidOperationException>();
        else
            await act.Should().NotThrowAsync();
        contents.Should().HaveCount(2).And.OnlyContain(c => c.Disposed, "both 302s were consumed by the loop");
    }

    // ---- Review F1: a redirect's own body is never read --------------------------------------------

    /// <summary>
    /// The body of a 3xx the loop moves past: it throws when read, or it never finishes arriving.
    /// <see cref="Touched"/> records any attempt to read it.
    /// </summary>
    private sealed class UnreadableContent(bool stalls) : HttpContent
    {
        public bool Touched { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Touched = true;
            if (!stalls)
                throw new IOException("review F1: the body of a redirect response was read");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>
    /// Review F1: the loop sends with <c>ResponseHeadersRead</c>, so a 3xx with a usable Location is
    /// followed on its headers alone. A redirect whose body stalls (or is huge, or breaks) must not
    /// cost the fetch: the next hop is requested, the page arrives, and the 3xx body is never read.
    /// Buffering it — HttpClient's default — would hang until the budget (stalls) or fail the fetch
    /// (throws).
    /// </summary>
    [Theory]
    [InlineData("scrape", true)]
    [InlineData("scrape", false)]
    [InlineData("request", true)]
    [InlineData("request", false)]
    public async Task The_body_of_a_redirect_it_follows_is_never_read(string tool, bool stalls)
    {
        var content = new UnreadableContent(stalls);
        var handler = new ScriptedHandler(r =>
        {
            if (r.RequestUri!.AbsoluteUri != Start) return Ok();
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = content };
            response.Headers.TryAddWithoutValidation("Location", "/next");
            return response;
        });
        var svc = new WebService(NeverBlocked, handler, TimeSpan.FromSeconds(3));

        if (tool == "scrape")
        {
            var page = await svc.ScrapeAsync(Start);
            page.Title.Should().Be("Landed", "the hop after the redirect was fetched and read");
        }
        else
        {
            var answer = await svc.RequestAsync(Start, "GET", null, null);
            answer.Status.Should().Be(200, "the final response is the answer");
            answer.Body.Should().Contain("Landed");
        }

        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start, "http://192.0.2.1/next"]);
        content.Touched.Should().BeFalse("only the final response's body is read; a redirect's is discarded unread");
    }

    // ---- Review F2: a 3xx with no usable Location is the answer, not a redirect to follow -----------

    /// <summary>
    /// Review F2 (narrowed): a 3xx whose Location is empty, blank or unparseable names nowhere to go.
    /// It is the answer after one request — not a redirect resolved against the current URL (the typed
    /// header turns a blank into a relative path) and requested again until the limit refuses it.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("http://[bad")]
    public async Task RequestAsync_returns_a_redirect_with_an_empty_or_unusable_location_as_the_answer_after_one_request(string location)
    {
        var handler = new ScriptedHandler(_ => Redirect(302, location));
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(302, "a redirect that names nowhere is the server's answer");
        handler.Sent.Should().ContainSingle("there is no next hop to request");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("http://[bad")]
    public async Task ScrapeAsync_of_a_redirect_with_an_empty_or_unusable_location_is_a_caller_facing_refusal_after_one_request(string location)
    {
        var handler = new ScriptedHandler(_ => Redirect(302, location));
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(Start);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>("InvalidOperationException is caller-facing");
        thrown.Which.Message.Should().Contain(Start).And.Contain("302");
        handler.Sent.Should().ContainSingle("there is no next hop to request");
    }

    /// <summary>
    /// Review F2, the other half of the decision: a redirect back to the very same URL IS followed.
    /// A server that sets a cookie and sends the client back is common, and HttpClient follows it; a
    /// real loop is ended by <see cref="WebService.MaxRedirects"/> (the R5 loop tests).
    /// </summary>
    [Theory]
    [InlineData(Start)]
    [InlineData("/start")]
    [InlineData("#x")]
    public async Task RequestAsync_follows_a_single_redirect_to_the_same_url_and_returns_what_it_answers_next(string location)
    {
        var calls = 0;
        var handler = new ScriptedHandler(_ => Interlocked.Increment(ref calls) == 1 ? Redirect(302, location) : Ok());
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(200, "the second answer from the same URL is the page");
        result.Body.Should().Contain("Landed");
        handler.Sent.Select(s => s.Uri.GetLeftPart(UriPartial.Query)).Should().Equal([Start, Start],
            "the same URL is requested a second time, as HttpClient would");
    }

    [Fact]
    public async Task ScrapeAsync_follows_a_single_redirect_to_the_same_url_and_reads_the_page()
    {
        var calls = 0;
        var handler = new ScriptedHandler(_ => Interlocked.Increment(ref calls) == 1 ? Redirect(302, Start) : Ok());
        var svc = new WebService(NeverBlocked, handler);

        var page = await svc.ScrapeAsync(Start);

        page.Title.Should().Be("Landed");
        handler.Sent.Should().HaveCount(2);
    }

    /// <summary>
    /// Review F2, the boundary: <c>?</c> is not the same URL — <c>/start?</c> is a different request
    /// target — so it is followed like any other redirect.
    /// </summary>
    [Fact]
    public async Task RequestAsync_follows_a_redirect_whose_location_only_adds_an_empty_query()
    {
        var handler = OneRedirect("?");
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(200);
        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start, Start + "?"]);
    }

    // ---- Review F3: headers that describe a body are not sent once the body is dropped --------------

    /// <summary>
    /// Review F3: a redirect that forces a bodiless GET (303; 301/302 after POST) must not carry the
    /// caller's <c>Transfer-Encoding</c> or <c>Expect</c>: they describe a body that is no longer
    /// there, and the real handler refuses a chunked request with no content. Other caller headers
    /// still travel. Header names match case-insensitively.
    /// </summary>
    [Theory]
    [InlineData(303, "POST", "Transfer-Encoding", "Expect")]
    [InlineData(303, "PUT", "Transfer-Encoding", "Expect")]
    [InlineData(302, "POST", "transfer-encoding", "expect")]
    [InlineData(301, "POST", "TRANSFER-ENCODING", "EXPECT")]
    public async Task RequestAsync_does_not_send_body_headers_on_a_hop_that_dropped_the_body(
        int status, string method, string transferEncoding, string expect)
    {
        var handler = OneRedirect("/next", status);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string>
        {
            [transferEncoding] = "chunked",
            [expect] = "100-continue",
            ["X-Custom"] = "kept",
        };

        var result = await svc.RequestAsync(Start, method, headers, "{\"a\":1}");

        result.Status.Should().Be(200, "the GET hop was sent and answered");
        handler.Sent.Should().HaveCount(2);
        handler.Sent[0].Header("Transfer-Encoding").Should().Be("chunked", "the request that had a body carries them");
        handler.Sent[0].Header("Expect").Should().Be("100-continue");
        handler.Sent[1].Method.Should().Be("GET");
        handler.Sent[1].Body.Should().BeNullOrEmpty();
        handler.Sent[1].Header("Transfer-Encoding").Should().BeNull("the body it described was dropped");
        handler.Sent[1].Header("Expect").Should().BeNull("there is no body left to ask permission to send");
        handler.Sent[1].Header("X-Custom").Should().Be("kept", "only the body's headers go with the body");
    }

    /// <summary>
    /// Review F3, the other half: a 307/308 keeps the method AND the body, so the headers that
    /// describe the body travel with it. Dropping them on every redirect hop would be the wrong rule.
    /// </summary>
    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RequestAsync_keeps_body_headers_on_a_hop_that_kept_the_body(int status)
    {
        var handler = OneRedirect("/next", status);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string>
        {
            ["Transfer-Encoding"] = "chunked",
            ["Expect"] = "100-continue",
        };

        var result = await svc.RequestAsync(Start, "POST", headers, "{\"a\":1}");

        result.Status.Should().Be(200);
        handler.Sent.Should().HaveCount(2);
        handler.Sent[1].Method.Should().Be("POST");
        handler.Sent[1].Body.Should().Be("{\"a\":1}");
        handler.Sent[1].Header("Transfer-Encoding").Should().Be("chunked", "the body it describes is still sent");
        handler.Sent[1].Header("Expect").Should().Be("100-continue");
    }

    // ---- Review F5: the nesting refusal does not quote credentials ----------------------------------

    /// <summary>
    /// Review F5 (F12's rule): scrape's nesting-depth refusal quotes the URL; it must quote it without
    /// the user info the caller put in it, and still name the host and path.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_nesting_depth_refusal_does_not_quote_user_info()
    {
        const string url = "http://alice:s3cr3t@192.0.2.1/deep";
        var handler = new ScriptedHandler(_ => Ok(LocalHttpServerFixture.DeepPage(WebService.MaxNestingDepth + 1)));
        var svc = new WebService(NeverBlocked, handler);

        Func<Task> act = () => svc.ScrapeAsync(url);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().NotContain("s3cr3t").And.NotContain("alice");
        message.Should().Contain("192.0.2.1/deep", "the URL is still named, without its credentials");
        message.Should().Contain(WebService.MaxNestingDepth.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // ---- Review F6: an invalid method is refused before anything is resolved or sent -------------

    /// <summary>
    /// Review F6: <c>new HttpMethod("GET POST")</c> throws a FormatException the client never sees
    /// (it is not caller-facing), and it used to run AFTER the URL was resolved and checked. The
    /// method is the caller's to fix: an ArgumentException naming it, before the address policy is
    /// consulted and before anything is sent.
    /// </summary>
    [Theory]
    [InlineData("GET POST", "GET POST")]
    [InlineData("G\tET", "ET")]
    [InlineData("GET\r\nX-Injected: 1", "X-Injected")]
    public async Task RequestAsync_refuses_an_invalid_method_before_checking_the_address_or_sending(string method, string quoted)
    {
        var consulted = new List<IPAddress>();
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(a => { lock (consulted) consulted.Add(a); return false; }, handler);

        Func<Task> act = () => svc.RequestAsync(Start, method, null, null);

        var thrown = await act.Should().ThrowAsync<ArgumentException>("ArgumentException is caller-facing (ToolErrors)");
        thrown.Which.ParamName.Should().Be("method");
        thrown.Which.Message.Should().Contain(quoted, "the refusal quotes the method it could not send");
        consulted.Should().BeEmpty("the method is checked before the URL's address is resolved or checked");
        handler.Sent.Should().BeEmpty();
    }

    // ---- Review F7: Proxy-Authorization follows the Authorization rule ------------------------------

    /// <summary>
    /// Review F7: <c>Proxy-Authorization</c> is a credential like Authorization and is dropped on
    /// every redirect hop, same origin or not, whatever its case. A custom key header (X-Api-Key)
    /// is still forwarded — that is the documented behaviour, not an oversight.
    /// </summary>
    [Theory]
    [InlineData("Proxy-Authorization", 307, "/next")]
    [InlineData("proxy-authorization", 302, "/next")]
    [InlineData("PROXY-AUTHORIZATION", 308, "http://192.0.2.2/next")]
    public async Task RequestAsync_drops_the_proxy_authorization_header_on_every_redirect(string name, int status, string location)
    {
        var handler = OneRedirect(location, status);
        var svc = new WebService(NeverBlocked, handler);
        var headers = new Dictionary<string, string>
        {
            [name] = "Basic czNjcjN0",
            ["X-Api-Key"] = "k3y",
        };

        await svc.RequestAsync(Start, "GET", headers, null);

        handler.Sent.Should().HaveCount(2);
        handler.Sent[0].Header("Proxy-Authorization").Should().Be("Basic czNjcjN0", "the URL the caller named gets it");
        handler.Sent[1].Header("Proxy-Authorization").Should().BeNull("a redirect hop never does, as with Authorization");
        handler.Sent[1].Header("X-Api-Key").Should().Be("k3y", "custom key headers stay forwarded (documented)");
    }

    // ---- PR #57 review R1: the fetch budget covers the first URL's address check ---------------

    private const string SlowHost = "slow-dns.example";

    /// <summary>
    /// The resolver the address check is given (the R1 seam): records every host it is asked for,
    /// then answers <paramref name="answer"/> — or, with no answer, never finishes. A resolver that
    /// <paramref name="observesCancellation"/> stops when its token is cancelled, as
    /// <c>Dns.GetHostAddressesAsync</c> on Windows does; one that does not keeps going for 10 s.
    /// </summary>
    private sealed class ScriptedResolver(IPAddress[]? answer = null, bool observesCancellation = true, Exception? fails = null)
    {
        private readonly List<string> _hosts = [];

        public IReadOnlyList<string> Hosts
        {
            get { lock (_hosts) return [.. _hosts]; }
        }

        public async Task<IPAddress[]> Resolve(string host, CancellationToken ct)
        {
            lock (_hosts) _hosts.Add(host);
            if (fails is not null) throw fails;
            if (answer is not null) return answer;
            if (observesCancellation)
                await Task.Delay(Timeout.Infinite, ct);
            else
                await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);
            return [IPAddress.Parse("192.0.2.1")];
        }
    }

    private static Func<Task> Call(WebService svc, string tool, string url, CancellationToken ct = default)
        => tool == "scrape"
            ? () => svc.ScrapeAsync(url, 100000, ct)
            : () => svc.RequestAsync(url, "GET", null, null, ct: ct);

    /// <summary>
    /// R1: the first URL's host takes longer to resolve than the whole fetch is allowed. The budget
    /// is one clock for the fetch, so it covers that lookup too: the call ends inside the budget
    /// with the caller-facing TimeoutException naming the URL and the budget — not after however
    /// long the lookup takes, and not with nothing requested and no answer. The resolver that does
    /// not observe its token is the stricter row: the budget, not the resolver, decides when the
    /// call ends (flagged in the RED report).
    /// </summary>
    [Theory]
    [InlineData("scrape", true)]
    [InlineData("request", true)]
    [InlineData("scrape", false)]
    [InlineData("request", false)]
    public async Task The_budget_covers_resolving_the_first_url_so_a_lookup_that_outlasts_it_is_a_timeout(
        string tool, bool resolverObservesCancellation)
    {
        var url = $"http://{SlowHost}/start";
        var resolver = new ScriptedResolver(observesCancellation: resolverObservesCancellation);
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(NeverBlocked, handler, resolver.Resolve, TimeSpan.FromMilliseconds(300));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var thrown = await Call(svc, tool, url).Should().ThrowAsync<TimeoutException>(
            "TimeoutException is caller-facing (ToolErrors); the lookup is part of the fetch the budget bounds");
        thrown.Which.Message.Should().Contain(url).And.Contain("0.3s");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the budget, not the lookup, decides when the call ends");
        resolver.Hosts.Should().Equal([SlowHost], "the first URL's host was the one being resolved");
        handler.Sent.Should().BeEmpty("nothing is requested from a host whose address was never checked");
    }

    /// <summary>
    /// R1: the caller cancelling while the first host is still resolving is a cancellation — the
    /// SDK's to report — not a TimeoutException blaming a server that was never asked.
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task Caller_cancellation_while_the_first_url_resolves_is_a_cancellation_not_a_timeout(string tool)
    {
        using var cts = new CancellationTokenSource();
        var resolver = new ScriptedResolver();
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(NeverBlocked, handler, resolver.Resolve, TimeSpan.FromSeconds(30));
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await Call(svc, tool, $"http://{SlowHost}/start", cts.Token).Should().ThrowAsync<OperationCanceledException>();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        resolver.Hosts.Should().ContainSingle();
        handler.Sent.Should().BeEmpty();
    }

    /// <summary>
    /// R1, the order that must not change: a URL that is not one, or names a scheme the service
    /// does not fetch, is refused before any lookup or request — and before the budget can turn
    /// it into a timeout. The resolver here never answers and the budget is short, so a refusal
    /// that waited on either would come back as a TimeoutException.
    /// </summary>
    [Theory]
    [InlineData("scrape", "not a url", typeof(InvalidOperationException), "Invalid URL")]
    [InlineData("request", "not a url", typeof(InvalidOperationException), "Invalid URL")]
    [InlineData("scrape", "ftp://slow-dns.example/x", typeof(ArgumentException), "ftp")]
    [InlineData("request", "ftp://slow-dns.example/x", typeof(ArgumentException), "ftp")]
    [InlineData("scrape", "file:///C:/Windows/win.ini", typeof(ArgumentException), "file")]
    [InlineData("request", "file:///C:/Windows/win.ini", typeof(ArgumentException), "file")]
    public async Task A_malformed_url_or_unsupported_scheme_is_refused_before_any_lookup_or_request(
        string tool, string url, Type expected, string fragment)
    {
        var resolver = new ScriptedResolver();
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(NeverBlocked, handler, resolver.Resolve, TimeSpan.FromMilliseconds(50));

        var thrown = await Call(svc, tool, url).Should().ThrowAsync<Exception>();
        thrown.Which.Should().BeOfType(expected, "the refusal is the answer, not a timeout or a cancellation");
        thrown.Which.Message.Should().Contain(fragment);
        resolver.Hosts.Should().BeEmpty("nothing is resolved for a URL that was refused on its form");
        handler.Sent.Should().BeEmpty();
    }

    /// <summary>
    /// R1: moving the first check under the budget must not turn its refusal into something else:
    /// a first URL whose host resolves to a private address is still the InvalidOperationException
    /// naming the address — not a TimeoutException, not a wrapped "could not be fetched".
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task A_first_url_that_resolves_to_a_private_address_is_still_refused_as_such(string tool)
    {
        var resolver = new ScriptedResolver(answer: [IPAddress.Parse("10.0.0.5")]);
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(WebService.IsPrivateAddress, handler, resolver.Resolve, TimeSpan.FromSeconds(5));

        var thrown = await Call(svc, tool, "http://internal.example/admin").Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("10.0.0.5").And.ContainEquivalentOf("private");
        thrown.Which.Message.Should().NotContain("could not be fetched", "the refusal is not wrapped as a fetch failure");
        resolver.Hosts.Should().Equal(["internal.example"]);
        handler.Sent.Should().BeEmpty();
    }

    /// <summary>
    /// R1, behaviour the seam must keep: a host that does not resolve is left to the client to fail
    /// on ("let the HTTP client fail naturally") — the lookup failure is not itself a refusal.
    /// </summary>
    [Fact]
    public async Task A_first_url_whose_lookup_fails_is_still_handed_to_the_client()
    {
        var resolver = new ScriptedResolver(fails: new SocketException((int)SocketError.HostNotFound));
        var handler = new ScriptedHandler(_ => Ok());
        var svc = new WebService(WebService.IsPrivateAddress, handler, resolver.Resolve, TimeSpan.FromSeconds(5));

        var result = await svc.RequestAsync("http://nowhere.example/", "GET", null, null);

        result.Status.Should().Be(200);
        handler.Sent.Should().ContainSingle().Which.Uri.Host.Should().Be("nowhere.example");
    }

    /// <summary>R1: the seam is the resolver for every hop, not only the first URL.</summary>
    [Fact]
    public async Task A_redirect_to_a_host_that_resolves_to_a_private_address_is_refused_through_the_resolver()
    {
        const string target = "http://internal.example/admin";
        var resolver = new ScriptedResolver(answer: [IPAddress.Parse("10.0.0.5")]);
        var handler = OneRedirect(target);
        var svc = new WebService(WebService.IsPrivateAddress, handler, resolver.Resolve, TimeSpan.FromSeconds(5));

        var thrown = await svc.Awaiting(s => s.ScrapeAsync(Start)).Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain(target).And.Contain("10.0.0.5");
        resolver.Hosts.Should().Equal(["internal.example"], "Start is an IP literal; only the hop's host is resolved");
        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start]);
    }

    /// <summary>R1: a hop whose host outlasts the budget is a timeout too, naming the URL the caller gave.</summary>
    [Theory]
    [InlineData("scrape", true)]
    [InlineData("request", true)]
    [InlineData("scrape", false)]
    [InlineData("request", false)]
    public async Task A_redirect_hop_whose_lookup_outlasts_the_budget_is_a_timeout(string tool, bool resolverObservesCancellation)
    {
        var resolver = new ScriptedResolver(observesCancellation: resolverObservesCancellation);
        var handler = OneRedirect($"http://{SlowHost}/next");
        var svc = new WebService(NeverBlocked, handler, resolver.Resolve, TimeSpan.FromMilliseconds(300));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        (await Call(svc, tool, Start).Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain(Start);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        handler.Sent.Select(s => s.Uri.AbsoluteUri).Should().Equal([Start]);
    }

    // ---- PR #57 review R2: an unfollowed redirect is answered on its headers -------------------

    /// <summary>
    /// The body of a 3xx http_request returns unfollowed: it stalls for ever or throws when read,
    /// and it records whether it was read and whether it was disposed.
    /// </summary>
    private sealed class UnreadRedirectContent(bool stalls) : HttpContent
    {
        public bool Touched { get; private set; }

        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Touched = true;
            if (!stalls)
                throw new IOException("review R2: the body of an unfollowed redirect was read");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static HttpResponseMessage RedirectWith(int status, string? location, HttpContent content)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        if (location is not null)
            response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    /// <summary>
    /// R2: a 3xx http_request returns unfollowed — https down to http, or a Location in a scheme it
    /// does not fetch (an OAuth callback) — is answered on its headers: status and Location at once,
    /// Body empty. Its body is never read, so one that never ends (or breaks) costs nothing — read,
    /// it ran the call into the budget and the caller lost the Location it needed. The response is
    /// still disposed, releasing the connection.
    /// </summary>
    [Theory]
    [InlineData("downgrade", 302, true)]
    [InlineData("downgrade", 302, false)]
    [InlineData("downgrade", 301, true)]
    [InlineData("downgrade", 307, true)]
    [InlineData("scheme", 302, true)]
    [InlineData("scheme", 302, false)]
    [InlineData("scheme", 303, true)]
    [InlineData("scheme", 308, true)]
    public async Task RequestAsync_returns_an_unfollowed_redirect_without_reading_its_body(string kind, int status, bool stalls)
    {
        var start = kind == "downgrade" ? "https://192.0.2.1/secure" : Start;
        var location = kind == "downgrade" ? "http://192.0.2.1/plain" : "myapp://callback?code=X";
        var content = new UnreadRedirectContent(stalls);
        var handler = new ScriptedHandler(_ => RedirectWith(status, location, content));
        var svc = new WebService(NeverBlocked, handler, TimeSpan.FromSeconds(3));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var result = await svc.RequestAsync(start, "GET", null, null);

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "the answer is the headers; nothing waits on the body");
        result.Status.Should().Be(status, "the redirect is the answer");
        result.Headers.Should().ContainKey("Location").WhoseValue.Should().Be(location);
        result.Body.Should().BeEmpty("the body of an unfollowed redirect is not read");
        result.BytesRead.Should().Be(0, "P3: no body byte of an unfollowed redirect is read");
        result.BodyTruncated.Should().BeFalse("nothing was read, so nothing was cut");
        content.Touched.Should().BeFalse("not one byte of it is asked for");
        content.Disposed.Should().BeTrue("the response is still disposed, releasing its connection");
        handler.Sent.Should().ContainSingle("the unfollowed hop is never requested");
    }

    /// <summary>
    /// R2, the other half: a 3xx that is the answer because it has no usable Location (missing,
    /// empty, blank, unparseable) still returns its body, as today — it may be the only
    /// explanation the server gave. Only the two unfollowed-by-policy cases skip the body.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://[bad")]
    [InlineData("http://192.0.2.2:99999/")]
    public async Task RequestAsync_still_returns_the_body_of_a_redirect_with_no_usable_location(string? location)
    {
        var handler = new ScriptedHandler(_ => RedirectWith(302, location, new StringContent("moved, but not saying where")));
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(302);
        result.Body.Should().Be("moved, but not saying where");
        result.BytesRead.Should().Be("moved, but not saying where".Length, "P3: a body that is read is counted");
        result.BodyTruncated.Should().BeFalse();
    }

    /// <summary>
    /// R2, the other half: a response that is not a redirect — a page, an error, a 3xx that is not
    /// one of the five redirect statuses even with a Location — returns its body as today.
    /// </summary>
    [Theory]
    [InlineData(200, null)]
    [InlineData(404, null)]
    [InlineData(500, null)]
    [InlineData(304, "http://192.0.2.2/next")]
    [InlineData(305, "myapp://callback?code=X")]
    public async Task RequestAsync_still_returns_the_body_of_a_response_that_is_not_a_redirect(int status, string? location)
    {
        var handler = new ScriptedHandler(_ => RedirectWith(status, location, new StringContent("the body")));
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(Start, "GET", null, null);

        result.Status.Should().Be(status);
        result.Body.Should().Be("the body");
    }

    // ---- PR #57 review R3: the redirect limit is decided after "will this hop be followed" ------

    private const string LoopStart = "http://192.0.2.1/loop";

    private const string SecureLoopStart = "https://192.0.2.1/loop";

    private static string Limit => WebService.MaxRedirects.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Exactly <see cref="WebService.MaxRedirects"/> followed redirects (each back to the same
    /// path, so no URL carries a digit that could fake the limit in a message), then
    /// <paramref name="last"/> as the next answer; anything after that is a page.
    /// </summary>
    private static ScriptedHandler LimitThen(Func<HttpResponseMessage> last)
    {
        var calls = 0;
        return new ScriptedHandler(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n <= WebService.MaxRedirects) return Redirect(302, "/loop");
            return n == WebService.MaxRedirects + 1 ? last() : Ok();
        });
    }

    /// <summary>
    /// R3: after exactly MaxRedirects followed hops, an answer that http_request would return
    /// unfollowed anyway — an app callback, or https down to http — needs no further request, so
    /// the limit has nothing to refuse: it is returned, status and Location, after MaxRedirects + 1
    /// requests. The limit is for the hop that WOULD be requested next.
    /// </summary>
    [Theory]
    [InlineData(LoopStart, "myapp://callback?code=X")]
    [InlineData(LoopStart, "mailto:a@b.c")]
    [InlineData(SecureLoopStart, "http://192.0.2.1/plain")]
    public async Task RequestAsync_after_exactly_MaxRedirects_returns_a_final_unfollowed_redirect(string start, string location)
    {
        var handler = LimitThen(() => Redirect(302, location));
        var svc = new WebService(NeverBlocked, handler);

        var result = await svc.RequestAsync(start, "GET", null, null);

        result.Status.Should().Be(302, "the eleventh answer is the server's, and it asks for nothing more");
        result.Headers.Should().ContainKey("Location").WhoseValue.Should().Be(location);
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1);
    }

    /// <summary>R2 x R3: that final unfollowed redirect is answered on its headers too.</summary>
    [Fact]
    public async Task RequestAsync_after_exactly_MaxRedirects_returns_a_final_unfollowed_redirect_without_reading_its_body()
    {
        var content = new UnreadRedirectContent(stalls: true);
        var handler = LimitThen(() => RedirectWith(302, "myapp://callback?code=X", content));
        var svc = new WebService(NeverBlocked, handler, TimeSpan.FromSeconds(3));

        var result = await svc.RequestAsync(LoopStart, "GET", null, null);

        result.Status.Should().Be(302);
        result.Body.Should().BeEmpty();
        content.Touched.Should().BeFalse();
        content.Disposed.Should().BeTrue();
    }

    /// <summary>
    /// R3, the limit itself unchanged: after exactly MaxRedirects followed hops, a redirect to an
    /// http(s) URL it WOULD follow is refused, naming the limit and the hop, and that hop is never
    /// requested.
    /// </summary>
    [Theory]
    [InlineData("request")]
    [InlineData("scrape")]
    public async Task After_exactly_MaxRedirects_a_final_followable_redirect_is_refused_naming_the_limit_and_not_requested(string tool)
    {
        const string next = "http://192.0.2.9/elsewhere";
        var handler = LimitThen(() => Redirect(302, next));
        var svc = new WebService(NeverBlocked, handler);

        var message = (await Call(svc, tool, LoopStart).Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().ContainEquivalentOf("redirect").And.Contain(Limit).And.Contain(next);
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1);
        handler.Sent.Should().NotContain(s => s.Uri.AbsoluteUri == next, "the hop past the limit is refused before it is requested");
    }

    /// <summary>
    /// R3 for scrape (which refuses rather than returns): after exactly MaxRedirects followed hops,
    /// https down to http is refused for being a downgrade — the true reason — not reported as a
    /// redirect loop; nothing further is requested.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_after_exactly_MaxRedirects_refuses_a_final_downgrade_as_a_downgrade()
    {
        const string plain = "http://192.0.2.1/plain";
        var handler = LimitThen(() => Redirect(302, plain));
        var svc = new WebService(NeverBlocked, handler);

        var message = (await svc.Awaiting(s => s.ScrapeAsync(SecureLoopStart)).Should()
            .ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain(plain).And.Contain("https");
        message.Should().NotContain(Limit, "it is the downgrade refusal, not the redirect-limit refusal");
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1);
    }

    /// <summary>
    /// R3 for scrape, pinned as the moved check produces it: after exactly MaxRedirects followed
    /// hops, a redirect to a scheme it does not fetch reaches the limit check before the scheme
    /// refusal (which lives in the hop's address check), so it is the redirect-limit refusal naming
    /// the target. Either refusal would do; what matters is that it is refused and not requested.
    /// </summary>
    [Fact]
    public async Task ScrapeAsync_after_exactly_MaxRedirects_refuses_a_final_foreign_scheme_redirect()
    {
        const string callback = "myapp://callback?code=X";
        var handler = LimitThen(() => Redirect(302, callback));
        var svc = new WebService(NeverBlocked, handler);

        var message = (await svc.Awaiting(s => s.ScrapeAsync(LoopStart)).Should()
            .ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain(Limit).And.Contain("myapp");
        handler.Sent.Should().HaveCount(WebService.MaxRedirects + 1);
    }
}
