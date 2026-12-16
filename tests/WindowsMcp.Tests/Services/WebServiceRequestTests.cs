using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// <c>RequestAsync</c> — the body of the <c>http_request</c> tool — against a real HTTP server on
/// loopback. Everything above this method is mocked in <c>WebToolsTests</c>
/// (<c>Mock&lt;IWebService&gt;</c> answering with a hand-written <c>HttpResponseDto</c>), so
/// nothing else proves that the headers are actually sent, that the body reaches the server, or
/// that the response headers a caller reads are the ones that came back. C-5 rewrote the scheme
/// check this method runs first, which is what brought it into scope.
/// </summary>
[Trait("Category", "Integration")]
public class WebServiceRequestTests : IClassFixture<LocalHttpServerFixture>
{
    private readonly LocalHttpServerFixture _fixture;

    public WebServiceRequestTests(LocalHttpServerFixture fixture) => _fixture = fixture;

    // allowPrivateIps: the fixture binds to 127.0.0.1, which the SSRF guard blocks by design.
    private static WebService Service() => new(allowPrivateIps: true);

    [Fact]
    public async Task RequestAsync_reports_the_status_the_server_answered_with()
    {
        var result = await Service().RequestAsync(_fixture.UrlFor("/echo"), "GET", null, null);

        result.Status.Should().Be(201, "the status is the server's, not a 200 assumed by the client");
        result.Headers.Should().ContainKey("X-Echo-Method").WhoseValue.Should().Be("GET");
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    public async Task RequestAsync_sends_the_method_it_was_given(string method)
    {
        var result = await Service().RequestAsync(_fixture.UrlFor("/echo"), method, null, null);

        result.Headers["X-Echo-Method"].Should().Be(method,
            "the tool advertises GET|POST|PUT|DELETE|PATCH and each has to reach the server as itself");
    }

    /// <summary>
    /// The headers are the reason the tool takes a <c>headers_json</c> at all: an Authorization
    /// header that is silently dropped turns every authenticated call into a 401 the caller cannot
    /// explain. <c>TryAddWithoutValidation</c> is what carries a header the .NET client would
    /// otherwise reject as belonging on the content.
    /// </summary>
    [Fact]
    public async Task RequestAsync_sends_every_header_it_was_given()
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer s3cr3t-token",
            ["X-Custom"] = "custom value",
        };

        var result = await Service().RequestAsync(_fixture.UrlFor("/echo"), "GET", headers, null);

        result.Headers["X-Echo-Auth"].Should().Be("Bearer s3cr3t-token");
        result.Headers["X-Echo-Custom"].Should().Be("custom value");
    }

    /// <summary>
    /// The body reaches the server byte for byte, as UTF-8 JSON — the content type the tool
    /// documents for POST/PUT/PATCH. Non-ASCII is the case a wrong encoding destroys silently.
    /// </summary>
    [Fact]
    public async Task RequestAsync_sends_the_body_as_utf8_json()
    {
        const string body = "{\"name\":\"caf\\u00e9\",\"n\":1}";

        var result = await Service().RequestAsync(_fixture.UrlFor("/echo"), "POST", null, body);

        result.Body.Should().Be(body, "the server got exactly what the caller wrote");
        result.Headers["X-Echo-Content-Type"].Should().StartWith("application/json",
            "the tool documents the body as JSON");
        result.Headers["X-Echo-Content-Type"].Should().ContainEquivalentOf("utf-8",
            "a body of non-ASCII sent in the ANSI codepage arrives as mojibake");
    }

    [Fact]
    public async Task RequestAsync_sends_no_body_when_none_was_given()
    {
        var result = await Service().RequestAsync(_fixture.UrlFor("/echo"), "GET", null, null);

        result.Body.Should().BeEmpty();
        result.Headers["X-Echo-Content-Type"].Should().Be("(none)",
            "a GET with no body must not acquire a content type from nowhere");
    }

    /// <summary>
    /// The reported headers are the response's own headers AND its content headers in one map —
    /// a caller reading Content-Type off the result would otherwise never find it, because
    /// <c>HttpResponseMessage.Headers</c> does not carry it.
    /// </summary>
    [Fact]
    public async Task RequestAsync_reports_the_response_and_content_headers_together()
    {
        var result = await Service().RequestAsync(_fixture.UrlFor("/echo"), "POST", null, "payload");

        result.Headers.Should().ContainKey("Content-Type").WhoseValue.Should().StartWith("text/plain",
            "Content-Type is a CONTENT header; a map built from response.Headers alone omits it");
        result.Headers.Should().ContainKey("X-Echo-Method", "and the response's own headers are there too");
    }

    /// <summary>
    /// F5: the scheme is refused before anything is sent, for <c>http_request</c> exactly as for
    /// <c>scrape</c> — <c>HttpClient</c> answers a <c>file:</c> URL with a
    /// <c>NotSupportedException</c>, which is not caller-facing and reaches the client as "An
    /// error occurred invoking 'http_request'." The unit sibling is
    /// <c>WebServiceTests.RequestAsync_refuses_any_scheme_but_http_and_https</c>; this one proves
    /// the refusal still comes first with a live client behind it.
    /// </summary>
    [Fact]
    public async Task RequestAsync_refuses_a_file_url_before_it_sends_anything()
    {
        Func<Task> act = () => Service().RequestAsync("file:///C:/Windows/win.ini", "GET", null, null);

        var thrown = await act.Should().ThrowAsync<ArgumentException>();
        thrown.WithMessage("*file*", "the message names the scheme that was refused");
        thrown.WithMessage("*http*", "and the two that are fetched");
    }

    /// <summary>
    /// A 404 is an ANSWER for <c>http_request</c> — unlike <c>scrape</c>, which cannot convert a
    /// page it did not get. The tool exists to let a caller see status codes, so a failure status
    /// must come back as a result, not as an exception.
    /// </summary>
    [Fact]
    public async Task RequestAsync_returns_a_failure_status_as_a_result_rather_than_throwing()
    {
        var result = await Service().RequestAsync(_fixture.UrlFor("/missing"), "GET", null, null);

        result.Status.Should().Be(404);
    }

    // ---- R8: a failed fetch is an answer for http_request too ----------------------------------

    /// <summary>
    /// R8: today <c>HttpRequestException</c> escapes <c>RequestAsync</c> unwrapped, and it is not on
    /// <c>ToolErrors.IsCallerFacing</c> — the caller reads "An error occurred invoking
    /// 'http_request'." for a host that simply is not listening. <c>scrape</c> already wraps it.
    /// </summary>
    [Fact]
    public async Task RequestAsync_of_a_host_that_refuses_the_connection_is_a_caller_facing_refusal_naming_the_url()
    {
        var url = $"http://127.0.0.1:{UnusedPort()}/anything";

        Func<Task> act = () => Service().RequestAsync(url, "GET", null, null);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>(
            "a refused connection is an answer the caller can act on");
        thrown.WithMessage($"*{url}*", "the message names the URL that could not be fetched");
        thrown.And.Should().NotBeOfType<HttpRequestException>("HttpRequestException is masked by the SDK");
    }

    /// <summary>
    /// R8: the client's own clock is a <c>TimeoutException</c> naming the URL and the budget, as for
    /// <c>scrape</c> — a bare <c>TaskCanceledException</c> is masked by the SDK.
    /// </summary>
    [Fact]
    public async Task RequestAsync_of_a_host_that_does_not_answer_in_time_is_a_timeout_naming_the_url()
    {
        var url = _fixture.UrlFor("/slow");
        var svc = new WebService(allowPrivateIps: true, httpTimeout: TimeSpan.FromMilliseconds(300));

        Func<Task> act = () => svc.RequestAsync(url, "GET", null, null);

        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.WithMessage($"*{url}*");
        thrown.WithMessage("*did not respond*");
    }

    /// <summary>
    /// R8: the other half of the same catch — the CALLER's token stays a cancellation, so the new
    /// timeout mapping must be conditional on the caller not having cancelled.
    /// </summary>
    [Fact]
    public async Task RequestAsync_cancelled_while_the_request_is_in_flight_is_a_cancellation_not_a_timeout()
    {
        var svc = new WebService(allowPrivateIps: true, httpTimeout: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        Func<Task> act = () => svc.RequestAsync(_fixture.UrlFor("/slow"), "GET", null, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "the caller cancelled; a TimeoutException would blame a host that was answering fine");
    }

    /// <summary>
    /// Redirect SSRF GREEN: the name path of the address check, through the real resolver. Every
    /// unit test uses IP literals so nothing is resolved; this one makes <c>ValidateUrlAsync</c> ask
    /// DNS for <c>localhost</c> (answered from the hosts/loopback rules, never the network) with the
    /// production constructor, so the rewired IdnHost lookup is proven against a real resolution.
    /// </summary>
    [Theory]
    [InlineData("scrape")]
    [InlineData("request")]
    public async Task Production_policy_refuses_a_host_name_that_resolves_to_loopback(string tool)
    {
        var url = $"http://localhost:{UnusedPort()}/secret";
        var svc = new WebService();

        Func<Task> act = tool == "scrape"
            ? () => svc.ScrapeAsync(url)
            : () => svc.RequestAsync(url, "GET", null, null);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("private IP");
    }

    /// <summary>
    /// Review F6 through the production constructor and the real resolver: an invalid method is the
    /// caller's mistake and is refused as such (ArgumentException naming it) BEFORE the host name is
    /// resolved — so a URL whose host is loopback reports the method, not "private IP", and nothing
    /// is looked up or sent for a request that could never have been made.
    /// </summary>
    [Theory]
    [InlineData("GET POST")]
    [InlineData("G\tET")]
    public async Task RequestAsync_refuses_an_invalid_method_before_resolving_the_host(string method)
    {
        var url = $"http://localhost:{UnusedPort()}/secret";

        Func<Task> act = () => new WebService().RequestAsync(url, method, null, null);

        var thrown = await act.Should().ThrowAsync<ArgumentException>(
            "the method is checked first; 'private IP' would send the caller after the wrong argument");
        thrown.Which.ParamName.Should().Be("method");
        thrown.Which.Message.Should().NotContain("private IP");
    }

    /// <summary>A loopback port nothing is listening on: bound to find a free one, then released.</summary>
    private static int UnusedPort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
