using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Hosting;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// S-1 / E-10 in the host: <c>AddWindowsMcp</c> registers exactly the served tools (rules 5 and 6) and
/// hands the served set to the tool layer as a registered <see cref="ToolFilterOptions"/> (rule 7). The
/// seam is the one both transports read: <c>IOptions&lt;McpServerOptions&gt;.Value.ToolCollection</c>,
/// which the SDK fills from the registered <see cref="McpServerTool"/>s and which the stdio host and
/// every stateless HTTP request build their server from. Nothing is started and no tool is invoked,
/// except <c>sequence</c> against strict mocks (it must refuse before any step runs).
/// </summary>
[Trait("Category", "Unit")]
public class ToolFilterHostTests
{
    private static readonly Func<string, string?> NoEnv = _ => null;

    private static ServerOptions Options(params string[] args) => ServerOptions.Parse(args, NoEnv);

    private static ServiceProvider Build(ServerOptions options, Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddWindowsMcp(options);
        configure?.Invoke(builder.Services);
        return builder.Services.BuildServiceProvider();
    }

    private static McpServerPrimitiveCollection<McpServerTool> ToolsOf(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection
        ?? throw new InvalidOperationException("WithToolsFromAssembly registers tools, so the collection exists");

    private static string[] NamesOf(ServiceProvider provider) => ToolsOf(provider).Select(t => t.ProtocolTool.Name).ToArray();

    /// <summary>Each tool's protocol definition (name, title, description, schemas, annotations) as the client receives it.</summary>
    private static Dictionary<string, string> WireForm(IEnumerable<McpServerTool> tools) =>
        tools.ToDictionary(t => t.ProtocolTool.Name, t => JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions), StringComparer.Ordinal);

    // ---- Rule 5: no filter = today -----------------------------------------------------------------

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Unfiltered_host_registers_all_seventy_one_tools(string transport)
    {
        using var provider = Build(Options("--transport", transport));

        NamesOf(provider).Should().BeEquivalentTo(DrivingToolsTests.WireNames()).And.HaveCount(71);
    }

    [Fact]
    public void Unfiltered_host_serves_byte_for_byte_the_tool_list_of_a_bare_assembly_scan()
    {
        // "Today" is WithToolsFromAssembly with nothing removed: the reference host below has no
        // filter code path at all, so any rewrite of a definition by the filter shows up as a diff.
        using var provider = Build(ServerOptions.Stdio);
        var reference = new ServiceCollection();
        reference.AddMcpServer().WithToolsFromAssembly(typeof(WindowsMcpHost).Assembly);
        using var referenceProvider = reference.BuildServiceProvider();

        WireForm(ToolsOf(provider)).Should().BeEquivalentTo(WireForm(ToolsOf(referenceProvider)));
    }

    // ---- Rule 6: the registered collection is the served set ----------------------------------------

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Exclusion_removes_the_tool_from_the_registered_collection(string transport)
    {
        using var provider = Build(Options("--transport", transport, "--exclude-tools", "powershell"));

        NamesOf(provider).Should().BeEquivalentTo(DrivingToolsTests.WireNames().Except(["powershell"]));
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Toolset_ui_registers_exactly_the_ui_set(string transport)
    {
        using var provider = Build(Options("--transport", transport, "--toolset", "ui"));

        NamesOf(provider).Should().BeEquivalentTo(ToolsetsTests.DesignSets["ui"]);
    }

    [Fact]
    public void Tools_list_registers_exactly_those_tools()
    {
        using var provider = Build(Options("--tools", "screenshot,ocr"));

        NamesOf(provider).Should().BeEquivalentTo(["screenshot", "ocr"]);
    }

    [Fact]
    public void Registered_collection_equals_the_parsed_served_set_for_a_composed_filter()
    {
        var options = Options("--toolset", "files", "--tools", "screenshot", "--exclude-tools", "file_write");
        using var provider = Build(options);

        var expected = ToolsetsTests.DesignSets["files"].Append("screenshot").Except(["file_write"]).ToArray();
        NamesOf(provider).Should().BeEquivalentTo(expected);
        NamesOf(provider).Should().BeEquivalentTo(options.ServedTools);
    }

    [Fact]
    public void A_served_tool_keeps_its_unfiltered_definition()
    {
        // Filtering removes tools; it never rewrites the ones it keeps.
        using var filtered = Build(Options("--toolset", "ui"));
        using var unfiltered = Build(ServerOptions.Stdio);

        var all = WireForm(ToolsOf(unfiltered));
        foreach (var (name, json) in WireForm(ToolsOf(filtered)))
            json.Should().Be(all[name], "the served '{0}' is the same definition the unfiltered server sends", name);
    }

    [Fact]
    public void Catalog_names_are_exactly_the_names_the_unfiltered_host_registers()
    {
        // --tools / --exclude-tools are validated against ToolCatalog; the SDK serves what it registered.
        // Compared directly, so the catalog's naming rule is pinned to the SDK's, not to a test's copy of it.
        using var provider = Build(ServerOptions.Stdio);

        ToolCatalog.AllNames.Should().BeEquivalentTo(NamesOf(provider));
    }

    [Fact]
    public void Filtered_host_with_no_registered_tools_resolves_its_options_without_failing()
    {
        // The trim must tolerate the SDK leaving ToolCollection unset (it does when no tool is
        // registered): a filter is never the reason the server cannot build its options.
        using var provider = Build(Options("--toolset", "ui"), services => services.RemoveAll<McpServerTool>());

        var act = () => provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        act.Should().NotThrow().Which.ToolCollection.Should().BeNullOrEmpty();
    }

    // ---- Rule 7: the served set crosses into the tool layer -------------------------------------------

    [Fact]
    public void Filtered_host_registers_the_served_set_for_the_tool_layer()
    {
        var options = Options("--exclude-tools", "click");
        using var provider = Build(options);

        var filter = provider.GetRequiredService<ToolFilterOptions>();
        filter.Served.Should().NotBeNull();
        filter.Served.Should().BeEquivalentTo(DrivingToolsTests.WireNames().Except(["click"]));
    }

    [Fact]
    public void Unfiltered_host_registers_a_filter_that_serves_everything()
    {
        using var provider = Build(ServerOptions.Stdio);

        var served = provider.GetRequiredService<ToolFilterOptions>().Served;
        (served is null || served.SetEquals(DrivingToolsTests.WireNames())).Should().BeTrue(
            "null means every tool is served; a set, if given, must hold all of them");
    }

    [Fact]
    public void Tool_filter_options_are_a_singleton()
    {
        using var provider = Build(Options("--toolset", "ui"));

        provider.GetRequiredService<ToolFilterOptions>().Should().BeSameAs(provider.GetRequiredService<ToolFilterOptions>());
    }

    /// <summary>
    /// The wiring end to end: <c>sequence</c> built the way the SDK builds a tool instance (from the
    /// container) refuses a step naming an excluded tool before any step runs. Every service it could
    /// reach is a strict mock registered after <c>AddWindowsMcp</c>, so a regression fails here as a
    /// recorded mock call, never as real input.
    /// </summary>
    [Fact]
    public async Task Sequence_resolved_from_the_host_refuses_a_step_naming_an_unserved_tool_before_any_step_runs()
    {
        var input = new Mock<IInputService>(MockBehavior.Strict);
        var clipboard = new Mock<IClipboardService>(MockBehavior.Strict);
        var uia = new Mock<IUIAutomationService>(MockBehavior.Strict);
        var indicator = new Mock<IControlIndicator>(MockBehavior.Strict);
        using var provider = Build(Options("--exclude-tools", "click"), services =>
        {
            services.AddSingleton(input.Object);
            services.AddSingleton(clipboard.Object);
            services.AddSingleton(uia.Object);
            services.AddSingleton(indicator.Object);
        });
        var sequence = ActivatorUtilities.CreateInstance<SequenceTools>(provider);

        var act = () => sequence.Sequence("""[{"tool":"key","args":{"key":"a"}},{"tool":"click","args":{"x":1,"y":1}}]""");

        var ex = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        ex.ParamName.Should().Be("steps_json");
        ex.Message.Should().Contain("steps_json[1]").And.Contain("click").And.Contain("not served");
        input.Invocations.Should().BeEmpty("the key step before the refused one must not have run");
        uia.Invocations.Should().BeEmpty();
        indicator.Invocations.Should().BeEmpty();
    }
}
