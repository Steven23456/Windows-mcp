using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Tests.Startup;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Tools;

[Trait("Category", "Unit")]
public class StartupToolsTests
{
    private static (StartupTools tools, Mock<IStartupReportService> mock) Make()
    {
        var dto = ReportFixtures.Empty(processes: new[] { new ProcessEntry(1, "p", "C:\\p.exe", 5, true, null) });
        var mock = new Mock<IStartupReportService>();
        mock.Setup(x => x.BuildAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(dto);
        return (new StartupTools(mock.Object), mock);
    }

    [Fact]
    public async Task StartupReport_defaults_to_compact_summary()
    {
        var (tools, _) = Make();
        var result = await tools.StartupReport();

        result.Should().Contain("Windows-mcp Startup Report — SUMMARY");
        result.Should().Contain("== Section counts ==");
        result.Should().NotContain("\"Header\"");   // not the full JSON dump
    }

    [Fact]
    public async Task StartupReport_json_format_emits_full_structured_json()
    {
        var (tools, _) = Make();
        var result = await tools.StartupReport(format: "json");

        result.Should().Contain("\"Header\"").And.Contain("\"ActiveSetup\"");
        result.Should().NotContain("SUMMARY");
    }

    [Fact]
    public async Task StartupReport_text_format_renders_full_human_readable()
    {
        var (tools, _) = Make();
        var result = await tools.StartupReport(format: "text");

        result.Should().Contain("== DNS servers (0) ==");   // a full-render section
        result.Should().NotContain("\"Header\"");
    }

    [Fact]
    public async Task StartupReport_both_format_includes_json_and_text()
    {
        var (tools, _) = Make();
        var result = await tools.StartupReport(format: "both");

        result.Should().Contain("\"Header\"").And.Contain("Windows-mcp Startup Report");
    }

    [Fact]
    public async Task StartupReport_passes_includeProcesses_through()
    {
        var (tools, mock) = Make();
        await tools.StartupReport(includeProcesses: true);

        mock.Verify(x => x.BuildAsync(true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartupReport_rejects_unknown_format()
    {
        var (tools, _) = Make();
        Func<Task> act = () => tools.StartupReport(format: "xml");
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*format*");
    }

    // ---- P5 SVC-4: drivers ------------------------------------------------------------------

    private static (StartupTools tools, Mock<IStartupReportService> mock) MakeWithDriver()
    {
        var dto = ReportFixtures.Empty() with
        {
            Drivers = new[]
            {
                new StartupDriverEntry("Tcpip", "TCP/IP Protocol Driver", "Running", "Boot",
                    @"C:\Windows\System32\drivers\tcpip.sys", true, true, "Microsoft Windows"),
            },
        };
        var mock = new Mock<IStartupReportService>();
        mock.Setup(x => x.BuildAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(dto);
        return (new StartupTools(mock.Object), mock);
    }

    [Fact]
    public async Task StartupReport_json_adds_drivers_and_keeps_every_existing_key()
    {
        var (tools, _) = MakeWithDriver();

        var json = await tools.StartupReport(format: "json");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        keys.Should().Contain(new[]
        {
            "Header", "Processes", "RunEntries", "StartupFolders", "ScheduledTasks", "Services", "Hosts", "Dns",
            "Lsp", "ShellExtensions", "ControlPanelApplets", "AccessibilityTools", "ImageFileExecutionOptions",
            "WinlogonHooks", "AppInitDlls", "ActiveSetup", "BrowserProxy", "TrustedZone", "Errors",
        }, "JSON is additive: nothing already served is renamed or dropped");
        var driver = doc.RootElement.GetProperty("Drivers").EnumerateArray().Single();
        driver.GetProperty("Name").GetString().Should().Be("Tcpip");
        driver.GetProperty("StartType").GetString().Should().Be("Boot");
        driver.GetProperty("Trusted").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task StartupReport_summary_counts_drivers()
    {
        var (tools, _) = MakeWithDriver();

        var summary = await tools.StartupReport();

        summary.Should().Contain("drivers=1");
    }

    [Fact]
    public async Task StartupReport_text_renders_the_drivers_section()
    {
        var (tools, _) = MakeWithDriver();

        var text = await tools.StartupReport(format: "text");

        text.Should().Contain("== Drivers (1) ==").And.Contain(@"C:\Windows\System32\drivers\tcpip.sys");
    }

    [Fact]
    public void StartupReport_description_names_the_drivers_section()
    {
        var description = typeof(StartupTools).GetMethod(nameof(StartupTools.StartupReport))!
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
            .Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

        description.Should().MatchEquivalentOf("*driver*", "the new section is part of what the report covers");
    }

    /// <summary>
    /// P5 review F1: drivers are chosen by their registry Start value (the SCM demotes boot drivers
    /// to Manual), and drivers that exist only in the registry are included.
    /// </summary>
    [Fact]
    public void StartupReport_description_says_drivers_are_chosen_by_their_registry_start_value()
    {
        var description = typeof(StartupTools).GetMethod(nameof(StartupTools.StartupReport))!
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
            .Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

        description.Should().MatchRegex(@"(?i)driver[^.]*registry[^.]*start|registry[^.]*start[^.]*driver",
            "the registry Start value, not the SCM's start type, picks the drivers");
        description.Should().MatchRegex(@"(?i)registry[- ]only|only in the registry|(in|to) the registry but not loaded|not loaded",
            "drivers present only in the registry are included");
    }
}
