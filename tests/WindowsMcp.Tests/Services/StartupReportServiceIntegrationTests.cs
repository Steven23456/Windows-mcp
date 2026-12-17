using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WindowsMcp.Abstractions;
using WindowsMcp.Hosting;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P5 SVC-4 through the REAL collaborators: the production service graph (<c>AddWindowsMcp</c>), the
/// real SCM's <c>GetDevices()</c>, the real registry and the real catalog-aware
/// <see cref="IAuthenticodeInspector"/>. Read-only. The mocked rows in
/// <see cref="StartupReportServiceTests"/> cannot show that in-box drivers, which are
/// catalog-signed rather than embedded-signed, come back trusted.
/// <para>
/// Slow: the whole report runs (every section's signature checks plus one per kept driver, about a
/// hundred on a typical machine).
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public class StartupReportServiceIntegrationTests
{
    private static readonly string[] KeptStartTypes = { "Boot", "System", "Automatic", "Unknown" };

    private static ServiceProvider RealServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddWindowsMcp(ServerOptions.Stdio);
        return builder.Services.BuildServiceProvider();
    }

    [Fact]
    public async Task Real_report_has_drivers_and_trusts_inbox_drivers()
    {
        using var services = RealServices();
        var sw = Stopwatch.StartNew();
        var report = await services.GetRequiredService<IStartupReportService>().BuildAsync();
        sw.Stop();
        TestContext.Current.SendDiagnosticMessage($"Real_report_has_drivers_and_trusts_inbox_drivers: BuildAsync took {sw.Elapsed.TotalSeconds:0.0} s for {report.Drivers.Length} drivers");

        report.Errors.Should().NotContain(e => e.StartsWith("drivers:"));
        report.Drivers.Should().HaveCountGreaterThan(20, "a Windows machine loads dozens of drivers at boot / system start");
        report.Drivers.Select(d => d.StartType).Should().OnlyContain(t => KeptStartTypes.Contains(t));
        report.Drivers.Should().Contain(d => d.Name.Equals("Tcpip", StringComparison.OrdinalIgnoreCase));

        // Null has no ImagePath value on current Windows: the kernel default path is used.
        var nul = report.Drivers.Single(d => d.Name.Equals("Null", StringComparison.OrdinalIgnoreCase));
        nul.ImagePath.Should().EndWithEquivalentOf(@"\System32\drivers\Null.sys");
        nul.TargetExists.Should().BeTrue();

        // The catalog check works: every in-box driver image that exists is trusted.
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var untrustedInbox = report.Drivers
            .Where(d => d.ImagePath is not null && d.TargetExists && !d.Trusted
                        && d.ImagePath.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
            .Select(d => $"{d.Name} -> {d.ImagePath}")
            .ToArray();
        untrustedInbox.Should().BeEmpty("in-box drivers are catalog-signed; any listed here is a real finding to report, not to loosen");

        var summary = StartupReportRenderer.RenderSummary(report);
        summary.Should().Contain($"drivers={report.Drivers.Length}");
        summary.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l.TrimStart().StartsWith("[driver]") && l.Contains("UNTRUSTED") && l.Contains(win, StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("on a clean box the summary has no UNTRUSTED in-box driver lines");

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(report));
        json.RootElement.GetProperty("Drivers").GetArrayLength().Should().Be(report.Drivers.Length);
    }

    /// <summary>
    /// P5 review F1 through the real graph: the report keeps every kernel / file-system driver whose
    /// registry Start is 0, 1 or 2, with that start type. On the dev box 52 of them are ones the SCM
    /// reports as Manual (stornvme among them), which SCM-first dropped.
    /// </summary>
    [Fact]
    public async Task Real_report_keeps_every_driver_whose_registry_start_loads_it()
    {
        var oracle = P5Seams.RegistryKernelAndFsDrivers()
            .Where(r => r.Start is >= 0 and <= 2)
            .ToArray();
        oracle.Should().NotBeEmpty();

        using var services = RealServices();
        var report = await services.GetRequiredService<IStartupReportService>().BuildAsync();

        report.Errors.Should().NotContain(e => e.StartsWith("drivers:"));
        var kept = report.Drivers.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        var dropped = oracle
            .Where(o => !kept.TryGetValue(o.Name, out var d) || d.StartType != P5Seams.StartName(o.Start!.Value))
            .Select(o => $"{o.Name} (registry Start={o.Start}, report: {(kept.TryGetValue(o.Name, out var d) ? d.StartType : "absent")})")
            .ToArray();
        dropped.Should().BeEmpty("the registry Start value decides which drivers load at boot / system start / automatically");
        report.Drivers.Count(d => d.StartType is "Boot" or "System" or "Automatic").Should().Be(oracle.Length,
            "and no driver whose registry Start is 3 or 4 is reported as loading");
    }
}
