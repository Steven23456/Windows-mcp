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

    /// <summary>
    /// Independent oracle for the registry fallback: Services\&lt;name&gt;\Start mapped the way R2/R3 say.
    /// A denied read (SecurityException / UnauthorizedAccessException / IOException) and a missing,
    /// non-int or out-of-range value all mean "Unknown", as in production.
    /// </summary>
    private static string RegistryStartType(string name)
    {
        object? raw;
        try
        {
            raw = Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{name}", "Start", null);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return "Unknown";
        }

        return raw is int v and >= 0 and <= 4
            ? ((ServiceStartMode)v).ToString()
            : "Unknown";
    }

    /// <summary>
    /// True when the SCM lets us read <paramref name="name"/>'s status the way GetStatusAsync's describe
    /// step does (a fresh controller: name, display name, SERVICE_QUERY_STATUS). A service can deny
    /// SERVICE_QUERY_CONFIG and SERVICE_QUERY_STATUS independently; status denial is out of scope here.
    /// </summary>
    private static bool StatusIsReadable(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            _ = sc.ServiceName;
            _ = sc.DisplayName;
            _ = sc.Status;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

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
        // GetStatusAsync's describe step needs SERVICE_QUERY_STATUS, which a service may deny on its own.
        var name = denied.FirstOrDefault(StatusIsReadable);
        if (name is null)
            Assert.Skip($"Every service that denies SERVICE_QUERY_CONFIG ({string.Join(", ", denied)}) also denies its status to the current user.");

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

    // ---- P5 SVC-3 / SVC-4 against the real SCM (read-only) ----------------------------------

    /// <summary>
    /// P5 acceptance 2: <c>service status</c> succeeds for every service <c>service list</c> returns.
    /// A service deleted between the two calls is the only allowed miss.
    /// </summary>
    [Fact]
    public async Task GetStatus_succeeds_for_every_listed_service()
    {
        var svc = new ServiceControlService();
        var failures = new List<string>();

        foreach (var listed in await svc.ListAsync())
        {
            try
            {
                var dto = await svc.GetStatusAsync(listed.Name);
                dto.Name.Should().BeEquivalentTo(listed.Name);
            }
            catch (InvalidOperationException ex)
            {
                var stillThere = (await svc.ListAsync()).Any(s => s.Name.Equals(listed.Name, StringComparison.OrdinalIgnoreCase));
                if (stillThere)
                    failures.Add($"{listed.Name}: {ex.Message}");
            }
        }

        failures.Should().BeEmpty("status must agree with list (SVC-3)");
    }

    [Fact]
    public async Task List_drivers_contains_tcpip()
    {
        var drivers = await new ServiceControlService().ListDriversAsync();

        drivers.Should().HaveCountGreaterThan(50);
        drivers.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Name));
        drivers.Select(d => d.StartType).Should().OnlyContain(t => KnownStartTypes.Contains(t));
        drivers.Should().Contain(d => d.Name.Equals("Tcpip", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task List_drivers_and_list_services_do_not_overlap()
    {
        var svc = new ServiceControlService();

        var drivers = (await svc.ListDriversAsync()).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var services = (await svc.ListAsync()).Select(s => s.Name);

        services.Where(drivers.Contains).Should().BeEmpty("GetDevices() and GetServices() partition the SCM database");
        drivers.Should().NotContain("Spooler");
    }

    [Fact]
    public async Task List_drivers_start_type_of_tcpip_matches_the_registry()
    {
        var tcpip = (await new ServiceControlService().ListDriversAsync())
            .Single(d => d.Name.Equals("Tcpip", StringComparison.OrdinalIgnoreCase));

        tcpip.StartType.Should().Be(RegistryStartType("Tcpip"));
    }

    // ---- P5 review F1 against the real SCM and registry (read-only) ------------------------
    // On the dev box 52 drivers have registry Start=0 while the SCM reports them Manual (stornvme
    // among them), and RoutePolicy / ZTDNS exist only in the registry.

    /// <summary>
    /// Every kernel / file-system driver whose registry Start is 0, 1 or 2 is listed with that start
    /// type, and no other driver is listed as Boot, System or Automatic: the two counts agree.
    /// </summary>
    [Fact]
    public async Task List_drivers_start_type_follows_the_registry_for_every_boot_system_and_automatic_driver()
    {
        var oracle = P5Seams.RegistryKernelAndFsDrivers()
            .Where(r => r.Start is >= 0 and <= 2)
            .ToDictionary(r => r.Name, r => P5Seams.StartName(r.Start!.Value), StringComparer.OrdinalIgnoreCase);
        oracle.Should().NotBeEmpty("a Windows machine has boot-start drivers");

        var drivers = await new ServiceControlService().ListDriversAsync();
        var loading = drivers.Where(d => d.StartType is "Boot" or "System" or "Automatic").ToArray();

        var wrong = oracle
            .Select(o => (o.Key, Expected: o.Value, Got: drivers.FirstOrDefault(d => d.Name.Equals(o.Key, StringComparison.OrdinalIgnoreCase))?.StartType))
            .Where(x => x.Got != x.Expected)
            .Select(x => $"{x.Key}: registry {x.Expected}, listed {x.Got ?? "(absent)"}")
            .ToArray();
        wrong.Should().BeEmpty("a driver's registry Start value decides its start type");
        loading.Select(d => d.Name).Should().BeEquivalentTo(oracle.Keys,
            "the drivers listed as loading at boot / system / automatically are exactly those whose registry Start is 0-2");
        loading.Should().HaveCount(oracle.Count);
    }

    [Fact]
    public async Task List_drivers_keeps_a_registry_boot_driver_the_scm_reports_as_manual()
    {
        // stornvme on the dev box; on another host, any driver the SCM demotes the same way.
        var demoted = P5Seams.RegistryKernelAndFsDrivers()
            .Where(r => r.Start == 0)
            .Select(r => r.Name)
            .Where(ScmSaysManual)
            .ToArray();
        if (demoted.Length == 0)
            return;   // nothing demoted on this host: the row above still pins every start type

        var drivers = await new ServiceControlService().ListDriversAsync();

        foreach (var name in demoted)
            drivers.Should().Contain(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && d.StartType == "Boot",
                $"{name} has registry Start=0 although the SCM says Manual");
        if (demoted.Contains("stornvme", StringComparer.OrdinalIgnoreCase))
            drivers.Should().Contain(d => d.Name.Equals("stornvme", StringComparison.OrdinalIgnoreCase) && d.StartType == "Boot");
    }

    private static bool ScmSaysManual(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            return sc.StartType == ServiceStartMode.Manual;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The default registry enumeration: the NotLoaded rows are exactly the Type 1 / 2 Services keys
    /// GetDevices did not list, each with its registry start type.
    /// </summary>
    [Fact]
    public async Task List_drivers_adds_exactly_the_registry_only_drivers_as_not_loaded()
    {
        using var devices = new DisposableControllers(ServiceController.GetDevices());
        var listedBySCM = devices.Items.Select(d => d.ServiceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var registryOnly = P5Seams.RegistryKernelAndFsDrivers()
            .Where(r => !listedBySCM.Contains(r.Name))
            .ToArray();

        var drivers = await new ServiceControlService().ListDriversAsync();

        drivers.Where(d => d.Status == "NotLoaded").Select(d => d.Name)
            .Should().BeEquivalentTo(registryOnly.Select(r => r.Name));
        foreach (var r in registryOnly.Where(r => r.Start is not null))
            drivers.Single(d => d.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase))
                .StartType.Should().Be(P5Seams.StartName(r.Start!.Value));
        drivers.Select(d => d.Name).Should().OnlyHaveUniqueItems("a device is never added again from the registry");
    }

    private sealed class DisposableControllers(ServiceController[] items) : IDisposable
    {
        public ServiceController[] Items { get; } = items;

        public void Dispose()
        {
            foreach (var s in Items)
                s.Dispose();
        }
    }

    // ---- P5 SVC-1 / SVC-2 through the REAL ServiceController, on a name that cannot exist ------
    // The unit tests (ServiceControlServiceWaitTests) script the SCM; these prove the real
    // Start()/Stop()/Refresh() failure shapes become the caller-facing messages. The name carries a
    // fresh GUID, so no service on any machine can be started or stopped.

    private static string NoSuchService() => "wmcp-no-such-svc-" + Guid.NewGuid().ToString("N");

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
            yield return e;
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Control_of_a_missing_service_names_the_windows_reason(string verb)
    {
        var name = NoSuchService();
        var svc = new ServiceControlService();

        var ex = (await svc.Invoking(s => verb == "start" ? s.StartAsync(name) : s.StopAsync(name))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().StartWith($"Could not {verb} service '{name}': ");
        ex.Message.Should().NotContain("on computer '.'", "the SCM's wrapper text is replaced by the Windows reason");
        Chain(ex).OfType<System.ComponentModel.Win32Exception>().Should().Contain(w => w.NativeErrorCode == 1060,
            "ERROR_SERVICE_DOES_NOT_EXIST is the reason the real SCM gives");
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
    }

    /// <summary>
    /// Restart of a missing service: the stop is refused, and the state sentence comes from the real
    /// refreshed-status read, which fails too and says so instead of masking the refusal.
    /// </summary>
    [Fact]
    public async Task Restart_of_a_missing_service_reports_the_refusal_and_an_unreadable_state()
    {
        var name = NoSuchService();

        var ex = (await new ServiceControlService().Invoking(s => s.RestartAsync(name))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Message.Should().StartWith($"Could not stop service '{name}': ");
        ex.Message.Should().Contain("Its current state could not be read (");
        ex.Message.Should().NotContain("It is now");
    }
}
