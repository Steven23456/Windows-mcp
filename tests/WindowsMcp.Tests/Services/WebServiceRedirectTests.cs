using System.Globalization;
using System.Net;
using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// Redirect SSRF (todo.md "SSRF guard is one hop deep"): the real client against a real server.
/// <see cref="LocalHttpServerFixture"/> on 127.0.0.1 redirects wherever <c>/redirect-to</c> is told
/// to; a <see cref="TrapHttpServer"/> on 127.0.0.2 stands in for the internal host a public page
/// would bounce the fetch to, and counts what reaches it. The seam's predicate blocks 127.0.0.2
/// only, so the first hop is allowed and the second is the production rule's job — which is the
/// shape of the bug: one check, on the URL as given, and an <c>HttpClient</c> that follows the
/// 302 by itself. The scripted-handler unit net is <see cref="WebServiceRedirectHandlerTests"/>.
/// </summary>
[Trait("Category", "Integration")]
public class WebServiceRedirectTests : IClassFixture<LocalHttpServerFixture>
{
    private static readonly IPAddress Blocked = IPAddress.Parse("127.0.0.2");

    private readonly LocalHttpServerFixture _fixture;

    public WebServiceRedirectTests(LocalHttpServerFixture fixture) => _fixture = fixture;

    /// <summary>The policy under test: 127.0.0.2 (however it is spelled) is internal, nothing else is.</summary>
    private static bool IsBlocked(IPAddress address)
        => (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).Equals(Blocked);

    // allowPrivateIps: the fixture binds to 127.0.0.1, which the SSRF guard blocks by design.
    private static WebService Open(TimeSpan? timeout = null) => new(allowPrivateIps: true, httpTimeout: timeout);

    private string RedirectTo(string location, int status = 302)
        => _fixture.UrlFor($"/redirect-to?status={status}&location={Uri.EscapeDataString(location)}");

    private static string Limit => WebService.MaxRedirects.ToString(CultureInfo.InvariantCulture);

    // ---- R1: the blocked hop is refused before it is requested ----------------------------------

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ScrapeAsync_refuses_a_redirect_to_a_blocked_address_and_the_blocked_host_sees_nothing(int status)
    {
        using var trap = new TrapHttpServer(Blocked);
        var target = trap.UrlFor("/secret");
        var svc = new WebService(IsBlocked);

        Func<Task> act = () => svc.ScrapeAsync(RedirectTo(target, status));

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>(
            "a redirect into the internal network is refused, as the URL itself would have been");
        thrown.Which.Message.Should().Contain(target, "the message names the redirect target that was refused");
        thrown.Which.Message.Should().Contain("127.0.0.2", "and the address it resolved to");
        thrown.Which.Message.Should().ContainEquivalentOf("redirect");
        trap.Requests.Should().BeEmpty("the blocked hop must be refused BEFORE it is requested, not after");
    }

    [Theory]
    [InlineData(301, "GET")]
    [InlineData(302, "GET")]
    [InlineData(303, "GET")]
    [InlineData(307, "GET")]
    [InlineData(308, "GET")]
    [InlineData(307, "POST")]
    public async Task RequestAsync_refuses_a_redirect_to_a_blocked_address_and_the_blocked_host_sees_nothing(int status, string method)
    {
        using var trap = new TrapHttpServer(Blocked);
        var target = trap.UrlFor("/secret");
        var svc = new WebService(IsBlocked);

        Func<Task> act = () => svc.RequestAsync(RedirectTo(target, status), method, null, method == "POST" ? "{}" : null);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain(target);
        thrown.Which.Message.Should().Contain("127.0.0.2");
        trap.Requests.Should().BeEmpty("http_request is the same SSRF primitive, with a method and a body");
    }

    /// <summary>R1: the seam is the policy for the URL as given, too — not only for the hops.</summary>
    [Fact]
    public async Task ScrapeAsync_refuses_a_blocked_url_given_directly_and_the_blocked_host_sees_nothing()
    {
        using var trap = new TrapHttpServer(Blocked);
        var svc = new WebService(IsBlocked);

        Func<Task> act = () => svc.ScrapeAsync(trap.UrlFor("/"));

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("127.0.0.2");
        trap.Requests.Should().BeEmpty();
    }

    /// <summary>R1/R2: the per-hop check does not over-block — a chain that stays on allowed addresses is followed.</summary>
    [Fact]
    public async Task ScrapeAsync_with_a_blocking_policy_still_follows_a_chain_that_stays_on_allowed_addresses()
    {
        var result = await new WebService(IsBlocked).ScrapeAsync(_fixture.UrlFor("/chain/3"));

        result.Title.Should().Be("Chain end");
        result.Url.Should().Be(_fixture.UrlFor("/chain/0"));
    }

    // ---- R2: redirects to allowed addresses work exactly as before ------------------------------

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ScrapeAsync_follows_each_redirect_status_and_reports_the_final_url(int status)
    {
        var result = await Open().ScrapeAsync(RedirectTo(_fixture.UrlFor("/one"), status));

        result.Url.Should().Be(_fixture.UrlFor("/one"));
        result.Title.Should().Be("One");
    }

    [Theory]
    [InlineData("/one")]
    [InlineData("one")]
    public async Task ScrapeAsync_resolves_a_relative_location_against_the_current_url(string location)
    {
        var result = await Open().ScrapeAsync(RedirectTo(location));

        result.Url.Should().Be(_fixture.UrlFor("/one"), "'one' and '/one' both resolve against /redirect-to to /one");
        result.Title.Should().Be("One");
    }

    [Fact]
    public async Task ScrapeAsync_follows_a_chain_of_redirects_to_its_end()
    {
        var result = await Open().ScrapeAsync(_fixture.UrlFor("/chain/3"));

        result.Url.Should().Be(_fixture.UrlFor("/chain/0"));
        result.Title.Should().Be("Chain end");
    }

    [Fact]
    public async Task ScrapeAsync_after_a_redirect_still_reports_no_user_info()
    {
        var withCredentials = RedirectTo("/one").Replace("http://", "http://alice:s3cr3t@", StringComparison.Ordinal);

        var result = await Open().ScrapeAsync(withCredentials);

        result.Url.Should().Be(_fixture.UrlFor("/one"));
        result.Url.Should().NotContain("alice").And.NotContain("s3cr3t");
    }

    [Fact]
    public async Task RequestAsync_follows_a_redirect_and_reports_the_final_response()
    {
        var result = await Open().RequestAsync(RedirectTo("/echo"), "GET", null, null);

        result.Status.Should().Be(201, "the status is the final page's, not the 302's");
        result.Headers["X-Echo-Method"].Should().Be("GET");
    }

    // ---- R3: a redirect to a scheme that is not http(s) -----------------------------------------

    [Theory]
    [InlineData("file:///C:/Windows/win.ini", "file")]
    [InlineData("ftp://127.0.0.1/x", "ftp")]
    public async Task ScrapeAsync_refuses_a_redirect_to_a_scheme_it_does_not_fetch(string location, string scheme)
    {
        Func<Task> act = () => Open().ScrapeAsync(RedirectTo(location));

        var message = (await act.Should().ThrowAsync<ArgumentException>(
            "the same refusal as a first URL with that scheme, not a 302 the caller cannot read")).Which.Message;
        message.Should().Contain(scheme).And.Contain("http").And.Contain("https");
    }

    /// <summary>
    /// Review F4 (replaces "RequestAsync_refuses_a_redirect_to_a_scheme_it_does_not_fetch"): through
    /// the real client, http_request returns a redirect to a scheme it does not fetch as the answer,
    /// unfollowed — status and Location — as it does https down to http.
    /// </summary>
    [Theory]
    [InlineData("file:///C:/Windows/win.ini", "file")]
    [InlineData("ftp://127.0.0.1/x", "ftp")]
    [InlineData("myapp://callback?code=X", "myapp")]
    [InlineData("mailto:a@b.c", "mailto")]
    public async Task RequestAsync_returns_a_redirect_to_a_scheme_it_does_not_fetch_unfollowed(string location, string scheme)
    {
        var result = await Open().RequestAsync(RedirectTo(location), "GET", null, null);

        result.Status.Should().Be(302, "the redirect is the answer");
        result.Headers.Should().ContainKey("Location").WhoseValue.Should().StartWith(scheme + ":");
    }

    // ---- R4: method, body, Authorization ---------------------------------------------------------

    [Theory]
    [InlineData(301, "POST", "GET", false)]
    [InlineData(302, "POST", "GET", false)]
    [InlineData(303, "POST", "GET", false)]
    [InlineData(303, "PUT", "GET", false)]
    [InlineData(302, "PUT", "PUT", true)]
    [InlineData(307, "POST", "POST", true)]
    [InlineData(308, "POST", "POST", true)]
    [InlineData(307, "PATCH", "PATCH", true)]
    public async Task RequestAsync_carries_the_method_and_body_across_a_redirect_as_httpclient_does(
        int status, string method, string expectedMethod, bool bodyKept)
    {
        const string body = "{\"a\":1}";

        var result = await Open().RequestAsync(RedirectTo("/echo", status), method, null, body);

        result.Status.Should().Be(201);
        result.Headers["X-Echo-Method"].Should().Be(expectedMethod);
        result.Body.Should().Be(bodyKept ? body : "");
    }

    /// <summary>
    /// GREEN G1/G2 through the real client: a same-origin hop keeps the caller's Cookie and custom
    /// headers and drops Authorization. The real <c>HttpClientHandler</c> runs with its own cookie
    /// container on (UseCookies), so this is also the proof that the handler does not swallow or
    /// replace a Cookie header the caller set by hand.
    /// </summary>
    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    public async Task RequestAsync_same_origin_redirect_keeps_cookie_and_custom_headers_and_drops_authorization(int status)
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer s3cr3t-token",
            ["Cookie"] = "session=s3cr3t",
            ["X-Custom"] = "custom value",
        };

        var result = await Open().RequestAsync(RedirectTo("/echo", status), "GET", headers, null);

        result.Status.Should().Be(201, "the hop to /echo was followed");
        result.Headers["X-Echo-Cookie"].Should().Be("session=s3cr3t");
        result.Headers["X-Echo-Custom"].Should().Be("custom value");
        result.Headers["X-Echo-Auth"].Should().Be("(none)", "Authorization is never re-sent on a redirect");
    }

    /// <summary>
    /// Review F3 through the real client: a POST carrying a caller's <c>Transfer-Encoding: chunked</c>
    /// and <c>Expect</c>, redirected by 303, lands as a plain GET. Re-sending the chunked header on
    /// a request with no content is refused by the real handler — the fetch failed outright.
    /// </summary>
    [Fact]
    public async Task RequestAsync_post_with_body_headers_redirected_by_303_lands_as_a_plain_get()
    {
        var headers = new Dictionary<string, string>
        {
            ["Transfer-Encoding"] = "chunked",
            ["Expect"] = "100-continue",
        };

        var result = await Open().RequestAsync(RedirectTo("/echo", 303), "POST", headers, "{\"a\":1}");

        result.Status.Should().Be(201, "the GET hop to /echo was sent and answered");
        result.Headers["X-Echo-Method"].Should().Be("GET");
        result.Headers["X-Echo-Transfer-Encoding"].Should().Be("(none)", "the body it described was dropped");
        result.Headers["X-Echo-Expect"].Should().Be("(none)");
        result.Body.Should().BeEmpty();
    }

    /// <summary>GREEN G1 through the real client: the cookie does not reach another origin.</summary>
    [Fact]
    public async Task RequestAsync_does_not_forward_a_cookie_header_to_another_origin()
    {
        using var trap = new TrapHttpServer(Blocked);   // 127.0.0.2: another origin, allowed by Open()
        var headers = new Dictionary<string, string>
        {
            ["Cookie"] = "session=s3cr3t",
            ["X-Custom"] = "custom value",
        };

        var result = await Open().RequestAsync(RedirectTo(trap.UrlFor("/landing"), 307), "GET", headers, null);

        result.Status.Should().Be(200);
        var head = trap.Requests.Should().ContainSingle().Which;
        head.Should().NotContain("s3cr3t", "a session cookie is for the origin the caller named");
        head.Should().Contain("custom value", "other caller headers still travel");
    }

    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    public async Task RequestAsync_does_not_forward_the_authorization_header_to_another_origin(int status)
    {
        using var trap = new TrapHttpServer(Blocked);   // 127.0.0.2: another origin, allowed by Open()
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer s3cr3t-token",
            ["X-Custom"] = "custom value",
        };

        var result = await Open().RequestAsync(RedirectTo(trap.UrlFor("/landing"), status), "GET", headers, null);

        result.Status.Should().Be(200);
        var head = trap.Requests.Should().ContainSingle().Which;
        head.Should().NotContainEquivalentOf("Authorization:", "a bearer token is for the origin the caller named");
        head.Should().NotContain("s3cr3t-token");
    }

    // ---- R5: the fixed maximum ------------------------------------------------------------------

    [Fact]
    public async Task ScrapeAsync_follows_exactly_MaxRedirects_redirects()
    {
        var result = await Open().ScrapeAsync(_fixture.UrlFor($"/chain/{WebService.MaxRedirects}"));

        result.Title.Should().Be("Chain end", "the last legal chain is followed");
    }

    [Fact]
    public async Task ScrapeAsync_refuses_one_redirect_more_than_MaxRedirects_naming_the_limit()
    {
        Func<Task> act = () => Open().ScrapeAsync(_fixture.UrlFor($"/chain/{WebService.MaxRedirects + 1}"));

        var message = (await act.Should().ThrowAsync<InvalidOperationException>(
            "HttpClient's own limit is 50; the service's is MaxRedirects")).Which.Message;
        message.Should().ContainEquivalentOf("redirect");
        message.Should().Contain(Limit);
    }

    [Fact]
    public async Task RequestAsync_refuses_one_redirect_more_than_MaxRedirects_naming_the_limit()
    {
        Func<Task> act = () => Open().RequestAsync(_fixture.UrlFor($"/chain/{WebService.MaxRedirects + 1}"), "GET", null, null);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().ContainEquivalentOf("redirect");
        message.Should().Contain(Limit);
    }

    [Fact]
    public async Task ScrapeAsync_of_a_redirect_loop_is_refused_naming_the_limit()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Func<Task> act = () => Open().ScrapeAsync(_fixture.UrlFor("/loop"));

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().ContainEquivalentOf("redirect", "not 'could not be fetched: 302' after 50 hops");
        message.Should().Contain(Limit);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RequestAsync_of_a_redirect_loop_is_refused_naming_the_limit()
    {
        Func<Task> act = () => Open().RequestAsync(_fixture.UrlFor("/loop"), "GET", null, null);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>(
            "a loop is not an answer the caller can use, unlike a single 3xx")).Which.Message;
        message.Should().ContainEquivalentOf("redirect");
        message.Should().Contain(Limit);
    }

    // ---- Review F1: a redirect is followed on its headers; the final body is read under the budget -

    /// <summary>
    /// Review F1 through the real client and a real socket: a 302 whose body promises 100 000 bytes
    /// and stalls is followed on its headers alone, well inside the budget. Buffered (HttpClient's
    /// default completion option), the hop would wait for a body that never comes and time out.
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task A_redirect_whose_body_stalls_is_followed_on_its_headers(string tool)
    {
        var svc = Open(TimeSpan.FromSeconds(8));
        var url = _fixture.UrlFor($"/stall-body?status=302&location={Uri.EscapeDataString("/one")}");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (tool == "scrape")
        {
            var page = await svc.ScrapeAsync(url);
            page.Title.Should().Be("One", "the hop after the stalled redirect was fetched and read");
        }
        else
        {
            var answer = await svc.RequestAsync(url, "GET", null, null);
            answer.Status.Should().Be(200);
            answer.Body.Should().Contain("<title>One</title>");
        }

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6), "the stalled redirect body was never waited for");
    }

    /// <summary>
    /// Review F1, the other half: the FINAL response's body is read under the same budget. A page
    /// whose headers arrive and whose body then stalls is a TimeoutException naming the URL within
    /// the budget — not a call that hangs for as long as the server keeps the socket open.
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task A_final_body_that_stalls_times_out_within_the_budget(string tool)
    {
        var svc = Open(TimeSpan.FromSeconds(1));
        var url = _fixture.UrlFor("/stall-body");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Func<Task> act = tool == "scrape"
            ? () => svc.ScrapeAsync(url)
            : () => svc.RequestAsync(url, "GET", null, null);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain(url);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the server holds the body for 15 s; the budget is 1 s");
    }

    // ---- R7: cancellation during the chain -------------------------------------------------------

    [Fact]
    public async Task ScrapeAsync_cancelled_while_a_redirected_hop_is_in_flight_is_a_cancellation()
    {
        var svc = Open(TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        Func<Task> act = () => svc.ScrapeAsync(RedirectTo("/slow"), 100000, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "the caller's cancellation, two hops in, is still a cancellation - not a timeout, not a refusal");
    }

    [Fact]
    public async Task RequestAsync_cancelled_while_a_redirected_hop_is_in_flight_is_a_cancellation()
    {
        var svc = Open(TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        Func<Task> act = () => svc.RequestAsync(RedirectTo("/slow"), "GET", null, null, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- PR #57 review R2: an unfollowed redirect is answered on its headers -------------------

    /// <summary>
    /// Review R2 through the real client and a real socket: a 302 to an app callback whose body
    /// promises 100 000 bytes and stalls is returned unfollowed on its headers — status, Location,
    /// an empty Body — well inside the budget. Read, the body held the call until the budget ran
    /// out and the caller got a timeout instead of the Location. Disposing the unread response on
    /// a live connection must not wait on the body either.
    /// </summary>
    [Fact]
    public async Task RequestAsync_returns_an_unfollowed_redirect_whose_body_stalls_on_its_headers()
    {
        const string callback = "myapp://callback?code=X";
        var svc = Open(TimeSpan.FromSeconds(8));
        var url = _fixture.UrlFor($"/stall-body?status=302&location={Uri.EscapeDataString(callback)}");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var answer = await svc.RequestAsync(url, "GET", null, null);

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6), "the stalled body of the unfollowed redirect was never waited for");
        answer.Status.Should().Be(302);
        answer.Headers.Should().ContainKey("Location").WhoseValue.Should().Be(callback);
        answer.Body.Should().BeEmpty("the body of an unfollowed redirect is not read");
    }
}
