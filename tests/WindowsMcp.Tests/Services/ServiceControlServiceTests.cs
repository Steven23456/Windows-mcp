using System.ServiceProcess;
using FluentAssertions;
using Microsoft.Win32;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

[Trait("Category", "Integration")]
public class ServiceControlServiceTests
{
    private static readonly string[] KnownStartTypes = { "Boot", "System", "Automatic", "Manual", "Disabled", "Unknown" };

    /// <summary>Independent oracle for the registry fallback: Services\&lt;name&gt;\Start mapped the way R2/R3 say.</summary>
    private static string RegistryStartType(string name) =>
        Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{name}", "Start", null) is int v and >= 0 and <= 4
            ? ((ServiceStartMode)v).ToString()
            : "Unknown";

    /// <summary>Services on this box whose SERVICE_QUERY_CONFIG is denied to us (McmSvc on the dev box).</summary>
    private static List<string> ServicesWithUnreadableStartType()
    {
        var denied = new List<string>();
        foreach (var s in ServiceController.GetServices())
        {
            using (s)
            {
                try
                {
                    _ = s.StartType;
                }
                catch (InvalidOperationException)
                {
                    denied.Add(s.ServiceName);
                }
            }
        }
        return denied;
    }

    [Fact]
    public async Task List_includes_print_spooler_service()
    {
        var svc = new ServiceControlService();
        var services = await svc.ListAsync();
        services.Should().Contain(s => s.Name.Equals("Spooler", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task List_reports_a_known_start_type_for_every_service()
    {
        var services = await new ServiceControlService().ListAsync();

        services.Should().NotBeEmpty();
        services.Should().OnlyContain(s => !string.IsNullOrEmpty(s.Name));
        services.Select(s => s.StartType).Should().OnlyContain(t => KnownStartTypes.Contains(t));
    }

    [Fact]
    public async Task List_spooler_start_type_matches_the_scm()
    {
        using var sc = new ServiceController("Spooler");
        var expected = sc.StartType.ToString();

        var services = await new ServiceControlService().ListAsync();

        services.Single(s => s.Name.Equals("Spooler", StringComparison.OrdinalIgnoreCase)).StartType.Should().Be(expected);
    }

    [Fact]
    public async Task List_reports_registry_start_type_for_services_whose_scm_config_is_unreadable()
    {
        var denied = ServicesWithUnreadableStartType();
        if (denied.Count == 0)
            Assert.Skip("No service on this machine denies SERVICE_QUERY_CONFIG to the current user.");

        var services = await new ServiceControlService().ListAsync();

        foreach (var name in denied)
        {
            var dto = services.SingleOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            dto.Should().NotBeNull($"'{name}' was enumerated by the SCM and must still be listed");
            dto!.StartType.Should().Be(RegistryStartType(name), $"'{name}' falls back to Services\\{name}\\Start");
        }
    }

    [Fact]
    public async Task GetStatus_returns_state_for_spooler()
    {
        var svc = new ServiceControlService();
        var state = await svc.GetStatusAsync("Spooler");
        state.Status.Should().BeOneOf("Running", "Stopped", "StartPending", "StopPending", "Paused");
    }

    [Fact]
    public async Task GetStatus_spooler_start_type_matches_the_scm()
    {
        using var sc = new ServiceController("Spooler");

        var state = await new ServiceControlService().GetStatusAsync("Spooler");

        state.StartType.Should().Be(sc.StartType.ToString());
    }

    [Fact]
    public async Task GetStatus_by_display_name_resolves_the_service_name_and_its_start_type()
    {
        using var sc = new ServiceController("Spooler");
        var displayName = sc.DisplayName;

        var state = await new ServiceControlService().GetStatusAsync(displayName);

        state.Name.Should().Be(sc.ServiceName);
        state.StartType.Should().Be(sc.StartType.ToString());
    }

    [Fact]
    public async Task GetStatus_of_service_whose_scm_config_is_unreadable_succeeds_with_registry_start_type()
    {
        var denied = ServicesWithUnreadableStartType();
        if (denied.Count == 0)
            Assert.Skip("No service on this machine denies SERVICE_QUERY_CONFIG to the current user.");
        var name = denied[0];

        var state = await new ServiceControlService().GetStatusAsync(name);

        state.Name.Should().BeEquivalentTo(name);
        state.StartType.Should().Be(RegistryStartType(name));
    }

    [Fact]
    public async Task GetStatus_nonexistent_service_throws_InvalidOperationException_naming_it()
    {
        var name = "wmcp-no-such-svc-" + Guid.NewGuid().ToString("N");

        var act = async () => await new ServiceControlService().GetStatusAsync(name);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{name}*");
    }

    [Fact]
    public void ReadRegistryStart_for_spooler_matches_the_scm_start_mode()
    {
        using var sc = new ServiceController("Spooler");

        var raw = ServiceControlService.ReadRegistryStart("Spooler");

        raw.Should().BeOfType<int>().Which.Should().Be((int)sc.StartType);
    }

    [Fact]
    public void ReadRegistryStart_for_missing_service_returns_null()
    {
        var raw = ServiceControlService.ReadRegistryStart("wmcp-no-such-svc-" + Guid.NewGuid().ToString("N"));

        raw.Should().BeNull();
    }
}
