using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Hosting;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// H-3 (P6 step 5): the stdio host gets the same seam as the HTTP one.
/// <see cref="WindowsMcpHost.BuildStdioHost"/> builds (never runs) what <c>Program.RunStdioAsync</c>
/// used to build inline - <c>Host.CreateApplicationBuilder</c> with no args, stderr logging,
/// <c>AddWindowsMcp(options).WithStdioServerTransport()</c>, the caller's services - so a regression
/// that dropped the parsed options on the stdio path (falling back to <c>ServerOptions.Stdio</c>
/// defaults) no longer keeps the suite green. Nothing here starts a host: no stdin/stdout is
/// opened, nothing is drawn, no input is injected. The process tests spawn the test-bin
/// <c>WindowsMcp.exe</c> (and, when current, <c>bundle/WindowsMcp.exe</c>) and only list tools.
/// </summary>
public class StdioHostTests
{
    private static readonly Func<string, string?> NoEnv = _ => null;

    private static ServerOptions Options(params string[] args) => ServerOptions.Parse(args, NoEnv);

    private static string[] ToolNamesOf(IServiceProvider services) =>
        (services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection
            ?? throw new InvalidOperationException("WithToolsFromAssembly registers tools, so the collection exists"))
        .Select(t => t.ProtocolTool.Name)
        .ToArray();

    // ---- Row 1: the parsed options reach the services -------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void Options_reach_the_services()
    {
        var options = Options("--screenshot-scale", "0.5");
        options.ScreenshotScale.Should().Be(0.5, "precondition: the parser reads the flag");

        using var host = WindowsMcpHost.BuildStdioHost(options);

        host.Services.GetRequiredService<ScreenshotOptions>().Scale.Should().Be(0.5,
            "--screenshot-scale must reach the tool layer under stdio, not fall back to ServerOptions.Stdio's 1.0");
        host.Services.GetRequiredService<TransportOptions>().Stateless.Should().BeFalse(
            "the stdio transport is stateful (sampling can reach the client), unlike the HTTP one");
    }

    // ---- Row 2: the tool filter is the same on both transports ----------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Tool_filter_matches_the_http_host()
    {
        string[] filter = ["--toolset", "ui", "--exclude-tools", "launch"];
        var stdioOptions = Options(filter);
        // ServerOptions.Parse refuses --port 0 (1-65535), so the ephemeral port is set on the record.
        // It is never bound either way: the HTTP app is built, not started.
        var httpOptions = Options([.. filter, "--transport", "http", "--bind", "127.0.0.1"]) with { Port = 0 };

        using var stdio = WindowsMcpHost.BuildStdioHost(stdioOptions);
        await using var http = WindowsMcpHost.BuildHttpApp(httpOptions, cert: null);

        var stdioNames = ToolNamesOf(stdio.Services);
        var httpNames = ToolNamesOf(http.Services);

        var expected = Toolsets.Sets["ui"].Except(["launch"]).ToArray();
        stdioNames.Should().BeEquivalentTo(expected,
            "--toolset ui --exclude-tools launch serves the ui set without launch under stdio");
        stdioNames.Should().BeEquivalentTo(httpNames, "both transports build their server from the same AddWindowsMcp filter");
    }

    // ---- Row 4: configureServices runs after AddWindowsMcp, so its registration wins -------------

    [Fact]
    [Trait("Category", "Unit")]
    public void Configure_services_runs_after_AddWindowsMcp_so_its_registration_wins()
    {
        var replacement = new ScreenshotOptions(0.25);
        var calls = 0;

        using var host = WindowsMcpHost.BuildStdioHost(Options("--screenshot-scale", "0.5"), services =>
        {
            calls++;
            services.AddSingleton(replacement);
        });

        calls.Should().Be(1, "the seam is invoked exactly once, while the host is being built");
        host.Services.GetRequiredService<ScreenshotOptions>().Should().BeSameAs(replacement,
            "a registration made in configureServices replaces the one AddWindowsMcp made (the BuildHttpApp contract)");
    }

    // ---- Row 5: the stdio transport is wired, and building does not start it --------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void Stdio_transport_is_registered_and_not_started()
    {
        // Self-check of the probe: the wiring Program.RunStdioAsync used inline registers an
        // ITransport. Checked through IServiceProviderIsService, which never constructs it, because
        // constructing StdioServerTransport opens the process's stdin/stdout.
        var reference = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        reference.AddWindowsMcp(ServerOptions.Stdio).WithStdioServerTransport();
        using (var referenceHost = reference.Build())
        {
            referenceHost.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ITransport))
                .Should().BeTrue("precondition: WithStdioServerTransport registers an ITransport");
        }

        using var host = WindowsMcpHost.BuildStdioHost(ServerOptions.Stdio);

        host.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ITransport))
            .Should().BeTrue("BuildStdioHost appends WithStdioServerTransport");
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested
            .Should().BeFalse("BuildStdioHost builds the host; Program runs it");
    }

    // ---- Row 6: logs go to stderr, and stdio does not apply the HTTP-only SDK filter ------------

    /// <summary>
    /// Integration, like <see cref="HttpHostLoggingIntegrationTests"/>: <c>Host.CreateApplicationBuilder</c>
    /// reads the ambient environment and any appsettings*.json, and a <c>Logging:LogLevel</c> set
    /// there legitimately changes what is enabled.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Logs_go_to_stderr_only_and_the_sdk_is_not_quieted()
    {
        using var host = WindowsMcpHost.BuildStdioHost(ServerOptions.Stdio);

        host.Services.GetServices<ILoggerProvider>().Should().ContainSingle(
                "ClearProviders drops the Debug, EventSource and EventLog providers CreateApplicationBuilder adds")
            .Which.Should().BeOfType<ConsoleLoggerProvider>();
        host.Services.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue.LogToStandardErrorThreshold
            .Should().Be(LogLevel.Trace, "stdout is the JSON-RPC channel: every level goes to stderr");

        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger(WindowsMcpHostTests.SdkCategory).IsEnabled(LogLevel.Information).Should().BeTrue(
            "ConfigureStderrLogging(http: false): the SDK Warning filter is for stateless HTTP only");
        factory.CreateLogger(WindowsMcpHostTests.OwnCategory).IsEnabled(LogLevel.Debug).Should().BeFalse(
            "the minimum level is Information");
    }

    // ---- Row 3: the real exe honours --toolset over real stdio ----------------------------------

    /// <summary>Generous: the first launch of a fresh exe can be held up by Defender scanning.</summary>
    private static readonly TimeSpan StartupBudget = TimeSpan.FromSeconds(90);

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Windows-mcp.slnx")))
                return dir.FullName;
        }
        return null;
    }

    /// <summary>
    /// Primary row (review F2). The test project references the exe project, so every build drops
    /// the current <c>WindowsMcp.exe</c> (apphost + dll + runtimeconfig) beside the test assembly:
    /// this row always runs against the code under test, so a regression in
    /// <c>Program.RunStdioAsync</c> - e.g. building the host from <c>ServerOptions.Stdio</c> instead
    /// of the parsed options - turns it red. Missing is a build defect, so it fails rather than skips.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Real_exe_honours_the_toolset()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "WindowsMcp.exe");
        File.Exists(exe).Should().BeTrue(
            "the test project references src/WindowsMcp, so the build copies WindowsMcp.exe beside the test assembly ({0})",
            AppContext.BaseDirectory);

        await RunFilesToolsetAsync(exe, serverInfo =>
            serverInfo.Version.Should().Be(Program.ServerVersion,
                "the test-bin exe is the same build as the WindowsMcp.dll this test assembly loaded"));
    }

    /// <summary>
    /// Secondary row: the published single-file <c>bundle/WindowsMcp.exe</c>, which is gitignored and
    /// only as new as the last <c>scripts/build-release.ps1</c>. Skips when it is absent, and skips
    /// (never fails) when its reported version differs from this build's - a stale artifact is not a
    /// regression. When it is current it must honour the toolset exactly like the test-bin exe.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Bundle_exe_honours_the_toolset_when_current()
    {
        var root = FindRepoRoot();
        var exe = root is null ? null : Path.Combine(root, "bundle", "WindowsMcp.exe");
        Assert.SkipUnless(exe is not null && File.Exists(exe),
            "bundle/WindowsMcp.exe is absent (it is gitignored); run scripts/build-release.ps1 to produce it.");

        await RunFilesToolsetAsync(exe!, serverInfo =>
            Assert.SkipUnless(serverInfo.Version == Program.ServerVersion,
                $"stale bundle: bundle/WindowsMcp.exe reports {serverInfo.Version}, this build is {Program.ServerVersion}; " +
                "rerun scripts/build-release.ps1."));
    }

    /// <summary>
    /// Spawns <paramref name="exe"/> over stdio with <c>--toolset files</c>, hands the initialize
    /// result's server info to <paramref name="checkServerInfo"/> (which may assert or skip), then
    /// asserts the listed tools are exactly <c>Toolsets.Sets["files"]</c>.
    /// </summary>
    private static async Task RunFilesToolsetAsync(string exe, Action<Implementation> checkServerInfo)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "wmcp-stdiohost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var stderr = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try
        {
            // Every WINDOWSMCP_* variable is removed (null) so the child sees only the flags given here.
            // The indicator and the flash are off: nothing is drawn and no hotkey is registered.
            var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
                .Where(k => k.StartsWith(ServerOptions.EnvPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(k => k, string? (_) => null);
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "wmcp-stdiohost-test",
                Command = exe,
                Arguments = ["--transport", "stdio", "--toolset", "files", "--control-indicator", "off", "--flash", "off"],
                WorkingDirectory = workDir,
                EnvironmentVariables = environment,
                StandardErrorLines = stderr.Enqueue,
            });

            McpClient client;
            try
            {
                client = await McpClient.CreateAsync(transport, new McpClientOptions { InitializationTimeout = StartupBudget });
            }
            catch (Exception ex)
            {
                Assert.Fail($"{exe} did not complete the MCP initialize over stdio ({ex.GetType().Name}: {ex.Message}). " +
                            $"An exe older than S-1 rejects --toolset. stderr:\n{string.Join("\n", stderr)}");
                return;
            }

            await using (client)
            {
                var serverInfo = client.ServerInfo;
                serverInfo.Should().NotBeNull("initialize returns serverInfo");
                serverInfo!.Name.Should().Be("Windows-mcp");
                checkServerInfo(serverInfo);

                var names = (await client.ListToolsAsync()).Select(t => t.Name).ToArray();

                names.Should().BeEquivalentTo(Toolsets.Sets["files"],
                    "--toolset files serves exactly the files set over the real stdio transport; stderr:\n{0}", string.Join("\n", stderr));
            }
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); }
            catch (IOException) { /* best effort */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }
}
