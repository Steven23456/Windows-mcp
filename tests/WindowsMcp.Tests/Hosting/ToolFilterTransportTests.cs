using System.IO.Pipelines;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Hosting;
using Xunit;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// S-1 / E-10 rule 6 over the real transports: a filtered tool is absent from <c>tools/list</c> and a
/// <c>tools/call</c> for it gets the SDK's unknown-tool error, exactly as a name that never existed
/// does. HTTP is the real <see cref="WindowsMcpHost.BuildHttpApp"/> on an ephemeral loopback port;
/// the <c>Stream_*</c> tests are the production <c>AddWindowsMcp</c> wiring over in-memory pipes (the
/// <see cref="StreamTransportTests"/> technique) - the same server options and call-tool filter the
/// stdio host builds, but not <c>Program.RunStdioAsync</c> and not a real stdin/stdout. The real
/// process over real stdio is <see cref="ToolFilterStdioProcessTests"/>. The tool excluded for the
/// call is <c>wait</c>: if the filter regressed, the call would only sleep 10 ms - nothing is
/// injected, nothing is written. The control indicator is off throughout, and where a test needs to
/// see it (review F2) it is a <see cref="RecordingIndicator"/>, never the real one.
/// </summary>
[Trait("Category", "Integration")]
public class ToolFilterTransportTests
{
    private static readonly Func<string, string?> NoEnv = _ => null;

    private static ServerOptions HttpOptions(params string[] filter) =>
        ServerOptions.Parse(["--transport", "http", "--bind", "127.0.0.1", "--control-indicator", "off", .. filter], NoEnv)
            with
        { Port = 0 };

    private static ServerOptions StdioOptions(params string[] filter) =>
        ServerOptions.Parse(["--control-indicator", "off", .. filter], NoEnv);

    private static readonly Dictionary<string, object?> WaitArgs = new() { ["seconds"] = 0.01 };

    // ---- harnesses ------------------------------------------------------------------------------------

    private sealed class HttpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public McpClient Client { get; }

        private HttpServer(WebApplication app, McpClient client)
        {
            _app = app;
            Client = client;
        }

        public static async Task<HttpServer> StartAsync(ServerOptions options, Action<IServiceCollection>? configureServices = null)
        {
            var app = WindowsMcpHost.BuildHttpApp(options, cert: null, configureServices);
            await app.StartAsync();
            try
            {
                var address = WindowsMcpHost.GetListeningAddress(app)
                    ?? throw new InvalidOperationException("Kestrel reported no listening address");
                var client = await HttpTransportTests.ConnectAsync(new Uri(new Uri(address), WindowsMcpHost.McpPath));
                return new HttpServer(app, client);
            }
            catch
            {
                await app.StopAsync();
                await app.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class StreamServer : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly McpServer _server;
        private readonly Task _run;
        private readonly CancellationTokenSource _cts;
        public McpClient Client { get; }

        private StreamServer(IHost host, McpServer server, Task run, McpClient client, CancellationTokenSource cts)
        {
            _host = host;
            _server = server;
            _run = run;
            Client = client;
            _cts = cts;
        }

        public static async Task<StreamServer> StartAsync(ServerOptions options, Action<IServiceCollection>? configureServices = null)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.AddWindowsMcp(options);
            configureServices?.Invoke(builder.Services);   // after AddWindowsMcp, so a registration here wins
            var host = builder.Build();

            var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
            var serverOptions = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
            var toServer = new Pipe();
            var toClient = new Pipe();
            var server = McpServer.Create(
                new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "tool-filter-test", loggerFactory),
                serverOptions, loggerFactory, host.Services);
            var cts = new CancellationTokenSource();
            var run = server.RunAsync(cts.Token);
            try
            {
                var client = await McpClient.CreateAsync(
                    new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream(), loggerFactory),
                    clientOptions: null, loggerFactory, cts.Token);
                return new StreamServer(host, server, run, client, cts);
            }
            catch
            {
                await cts.CancelAsync();
                await server.DisposeAsync();
                host.Dispose();
                cts.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _cts.CancelAsync();
            await _server.DisposeAsync();
            try { await _run; }
            catch (OperationCanceledException) { /* the harness ended the session */ }
            catch (IOException) { /* the pipes were torn down under the reader */ }
            _host.Dispose();
            _cts.Dispose();
        }
    }

    /// <summary>What a tools/call for <paramref name="name"/> produces: the exception the client threw, or an error result's text.</summary>
    private static async Task<string> CallFailureAsync(McpClient client, string name, Dictionary<string, object?>? args = null)
    {
        try
        {
            var result = await client.CallToolAsync(name, args ?? WaitArgs);
            result.IsError.Should().BeTrue("a call to '{0}' must not succeed", name);
            return "result: " + string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        }
        catch (McpException ex)
        {
            return "exception: " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    // ---- HTTP -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Http_unfiltered_lists_all_seventy_one_tools()
    {
        await using var server = await HttpServer.StartAsync(HttpOptions());

        var names = (await server.Client.ListToolsAsync()).Select(t => t.Name);

        names.Should().BeEquivalentTo(DrivingToolsTests.WireNames()).And.HaveCount(71);
    }

    [Fact]
    public async Task Http_list_tools_with_an_exclusion_lacks_the_excluded_tool()
    {
        await using var server = await HttpServer.StartAsync(HttpOptions("--exclude-tools", "wait"));

        var names = (await server.Client.ListToolsAsync()).Select(t => t.Name).ToArray();

        names.Should().NotContain("wait").And.Contain("wait_for", "only the named tool goes, not every name it prefixes");
        names.Should().BeEquivalentTo(DrivingToolsTests.WireNames().Except(["wait"]));
    }

    [Fact]
    public async Task Http_calling_an_excluded_tool_fails_like_calling_an_unknown_one()
    {
        await using var server = await HttpServer.StartAsync(HttpOptions("--exclude-tools", "wait"));

        var excluded = await CallFailureAsync(server.Client, "wait");
        var unknown = await CallFailureAsync(server.Client, "no_such_tool");

        excluded.Should().Contain("wait");
        excluded.Replace("'wait'", "'X'").Should().Be(unknown.Replace("'no_such_tool'", "'X'"),
            "a filtered tool is absent, not refused: the SDK's unknown-tool error, the same as a name that never existed");
    }

    [Fact]
    public async Task Http_toolset_ui_lists_exactly_the_ui_set()
    {
        await using var server = await HttpServer.StartAsync(HttpOptions("--toolset", "ui"));

        var names = (await server.Client.ListToolsAsync()).Select(t => t.Name).ToArray();

        names.Should().BeEquivalentTo(ToolsetsTests.DesignSets["ui"]);
        names.Intersect(ToolsetsTests.DesignSets["forensics"]).Should().BeEmpty("E-10 'Done when': nothing forensic");
    }

    [Fact]
    public async Task Http_tools_list_serves_only_the_named_tools()
    {
        await using var server = await HttpServer.StartAsync(HttpOptions("--tools", "screenshot,ocr"));

        (await server.Client.ListToolsAsync()).Select(t => t.Name).Should().BeEquivalentTo(["screenshot", "ocr"]);
    }

    // ---- rule 7 through the SDK's own tool activation ----------------------------------------------------
    // SequenceServedTests and ToolFilterHostTests build SequenceTools themselves; these let the SDK
    // build it per call, as it does in production, so the served set reaching it is what is proved.
    // The step is a 10 ms wait: a regression would sleep, never inject input.

    private static readonly Dictionary<string, object?> WaitSequence = new()
    {
        ["steps_json"] = """[{"tool":"wait","args":{"seconds":0.01}}]""",
    };

    private static async Task<(bool IsError, string Text)> CallSequenceAsync(McpClient client)
    {
        var result = await client.CallToolAsync("sequence", WaitSequence);
        return (result.IsError == true, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text)));
    }

    [Fact]
    public async Task Stream_sequence_refuses_a_step_naming_an_excluded_tool()
    {
        await using var server = await StreamServer.StartAsync(StdioOptions("--exclude-tools", "wait"));

        var (isError, text) = await CallSequenceAsync(server.Client);

        isError.Should().BeTrue("the step names a tool this server does not serve; the result was: {0}", text);
        text.Should().Contain("steps_json[0]").And.Contain("wait").And.Contain("not served");
    }

    [Fact]
    public async Task Http_sequence_refuses_a_step_naming_an_excluded_tool()
    {
        await using var server = await HttpServer.StartAsync(HttpOptions("--exclude-tools", "wait"));

        var (isError, text) = await CallSequenceAsync(server.Client);

        isError.Should().BeTrue("the step names a tool this server does not serve; the result was: {0}", text);
        text.Should().Contain("steps_json[0]").And.Contain("wait").And.Contain("not served");
    }

    [Fact]
    public async Task Stream_sequence_runs_a_served_step_when_another_tool_is_excluded()
    {
        // Positive control for the two above: the refusal is about the excluded tool, not the filter.
        await using var server = await StreamServer.StartAsync(StdioOptions("--exclude-tools", "powershell"));

        var (isError, text) = await CallSequenceAsync(server.Client);

        isError.Should().BeFalse("wait is served; the result was: {0}", text);
        text.Should().Contain("\"completed\":1");
    }

    // ---- the stdio wiring over in-memory pipes -----------------------------------------------------------
    // Renamed from Stdio_* (D8): these build the stdio host's options and filters, not the stdio process.

    [Fact]
    public async Task Stream_list_tools_with_an_exclusion_lacks_the_excluded_tool()
    {
        await using var server = await StreamServer.StartAsync(StdioOptions("--exclude-tools", "wait"));

        var names = (await server.Client.ListToolsAsync()).Select(t => t.Name).ToArray();

        names.Should().BeEquivalentTo(DrivingToolsTests.WireNames().Except(["wait"]));
    }

    [Fact]
    public async Task Stream_calling_an_excluded_tool_fails_like_calling_an_unknown_one()
    {
        await using var server = await StreamServer.StartAsync(StdioOptions("--exclude-tools", "wait"));

        var excluded = await CallFailureAsync(server.Client, "wait");
        var unknown = await CallFailureAsync(server.Client, "no_such_tool");

        excluded.Replace("'wait'", "'X'").Should().Be(unknown.Replace("'no_such_tool'", "'X'"));
    }

    [Fact]
    public async Task Stream_toolset_ui_lists_exactly_the_ui_set()
    {
        await using var server = await StreamServer.StartAsync(StdioOptions("--toolset", "ui"));

        (await server.Client.ListToolsAsync()).Select(t => t.Name).Should().BeEquivalentTo(ToolsetsTests.DesignSets["ui"]);
    }

    // ---- review F2 (D3): an unserved tool never reaches the control indicator ------------------------------
    // The call-tool filter runs before the SDK looks the tool up, so it must key the S-11 indicator on a
    // SERVED driving tool. The indicator is a RecordingIndicator registered after AddWindowsMcp (nothing is
    // drawn, no hotkey is registered) and the input service is a mock (nothing is injected).

    /// <summary>A fake <see cref="IControlIndicator"/> that only counts; never the real, on-screen one.</summary>
    private sealed class RecordingIndicator : IControlIndicator
    {
        private int _begins, _ends;

        public int Begins => Volatile.Read(ref _begins);
        public int Ends => Volatile.Read(ref _ends);

        public void BeginAction() => Interlocked.Increment(ref _begins);
        public void EndAction() => Interlocked.Increment(ref _ends);
        public bool IsVisible => false;
        public bool IsCaptureExcluded => true;
        public IDisposable SuspendForCapture() => new Scope();
        public TakeoverRecord? ConsumeTakeover() => null;
        public bool TakeoverPending => false;
        public long TakeoverCount => 0;

        private sealed class Scope : IDisposable
        {
            public void Dispose() { /* nothing was suspended */ }
        }
    }

    /// <summary>The fakes a driving call could reach. <see cref="Input"/> answers a click at (10, 20) and records it.</summary>
    private sealed class IndicatorRig
    {
        public RecordingIndicator Indicator { get; } = new();
        public Mock<IInputService> Input { get; } = new();
        public Mock<IUIAutomationService> Uia { get; } = new();
        public Mock<IClipboardService> Clipboard { get; } = new();
        public Mock<IWindowService> Window { get; } = new();

        public IndicatorRig()
        {
            Input.Setup(i => i.ClickAsync(10, 20, MouseButton.Left, 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ClickResult(10, 20, MouseButton.Left, 1));
        }

        public void Register(IServiceCollection services)
        {
            services.AddSingleton<IControlIndicator>(Indicator);
            services.AddSingleton(Input.Object);
            services.AddSingleton(Uia.Object);
            services.AddSingleton(Clipboard.Object);
            services.AddSingleton(Window.Object);
        }
    }

    private static readonly Dictionary<string, object?> ClickArgs = new() { ["x"] = 10, ["y"] = 20 };

    /// <summary>Starts the named transport with <paramref name="filter"/> and the rig's fakes; returns the client and the server to dispose.</summary>
    private static async Task<(McpClient Client, IAsyncDisposable Server)> StartWithRigAsync(string transport, IndicatorRig rig, params string[] filter)
    {
        if (transport == "http")
        {
            var http = await HttpServer.StartAsync(HttpOptions(filter), rig.Register);
            return (http.Client, http);
        }
        var stream = await StreamServer.StartAsync(StdioOptions(filter), rig.Register);
        return (stream.Client, stream);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("stream")]
    public async Task Calling_an_excluded_driving_tool_never_touches_the_control_indicator(string transport)
    {
        var rig = new IndicatorRig();
        var (client, server) = await StartWithRigAsync(transport, rig, "--exclude-tools", "click");
        await using (server)
        {
            var failure = await CallFailureAsync(client, "click", ClickArgs);

            failure.Should().Contain("click");
            rig.Indicator.Begins.Should().Be(0, "click is not served, so the S-11 indicator must not show for it; the call got: {0}", failure);
            rig.Indicator.Ends.Should().Be(0);
            rig.Input.Invocations.Should().BeEmpty("an unserved tool injects nothing");

            // Positive control on the same server: a served driving tool (sequence, one 10 ms wait step)
            // is still bracketed, so the fake is the indicator the filter reads.
            var (isError, text) = await CallSequenceAsync(client);
            isError.Should().BeFalse("sequence and wait are served; the result was: {0}", text);
            rig.Indicator.Begins.Should().Be(1, "a served driving tool still shows the indicator");
            rig.Indicator.Ends.Should().Be(1);
        }
    }

    [Theory]
    [InlineData("http")]
    [InlineData("stream")]
    public async Task Calling_an_excluded_sequence_never_touches_the_control_indicator(string transport)
    {
        var rig = new IndicatorRig();
        var (client, server) = await StartWithRigAsync(transport, rig, "--exclude-tools", "sequence");
        await using (server)
        {
            var failure = await CallFailureAsync(client, "sequence", WaitSequence);

            failure.Should().Contain("sequence");
            rig.Indicator.Begins.Should().Be(0, "sequence is not served, so the S-11 indicator must not show for it; the call got: {0}", failure);
            rig.Indicator.Ends.Should().Be(0);

            // Positive control: a served driving tool, against the mock input.
            var clicked = await client.CallToolAsync("click", ClickArgs);
            clicked.IsError.Should().NotBe(true);
            rig.Input.Verify(i => i.ClickAsync(10, 20, MouseButton.Left, 1, It.IsAny<CancellationToken>()), Times.Once);
            rig.Indicator.Begins.Should().Be(1, "a served driving tool still shows the indicator");
            rig.Indicator.Ends.Should().Be(1);
        }
    }

    [Fact]
    public async Task Calling_an_unknown_tool_name_never_touches_the_control_indicator()
    {
        // The same guard for a name that never existed: only served driving tools reach the indicator.
        var rig = new IndicatorRig();
        await using var server = await HttpServer.StartAsync(HttpOptions("--exclude-tools", "powershell"), rig.Register);

        await CallFailureAsync(server.Client, "no_such_tool");

        rig.Indicator.Begins.Should().Be(0);
        rig.Indicator.Ends.Should().Be(0);
    }
}
