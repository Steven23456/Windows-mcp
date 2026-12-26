using System.ComponentModel;
using System.Security;
using System.ServiceProcess;
using FluentAssertions;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// The start-type fallback for <c>service list</c> / <c>service status</c>, driven through the
/// internal seam with no real services. Reading <c>ServiceController.StartType</c> opens the
/// service with SERVICE_QUERY_CONFIG; a service whose DACL denies that (McmSvc on some boxes) or
/// one deleted between enumeration and the query throws <see cref="InvalidOperationException"/>,
/// which used to fail the whole list. Real-SCM siblings live in <see cref="ServiceControlServiceTests"/>.
/// </summary>
[Trait("Category", "Unit")]
public class ServiceControlServiceStartTypeTests
{
    private static readonly (string Name, string DisplayName, string Status)[] Three =
    {
        ("Alpha", "Alpha Service", "Running"),
        ("Denied", "Denied Service", "Running"),
        ("Gamma", "Gamma Service", "Stopped"),
    };

    private static InvalidOperationException ScmAccessDenied(string name) =>
        new($"Cannot open {name} service on computer '.'.", new Win32Exception(5));

    private static (string Name, string DisplayName, string Status) DescribeFrom(
        IEnumerable<(string Name, string DisplayName, string Status)> services, string name)
    {
        foreach (var s in services)
        {
            if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        throw new InvalidOperationException($"Service '{name}' was not found on computer '.'.");
    }

    private static ServiceControlService Make(
        IEnumerable<(string Name, string DisplayName, string Status)> services,
        Func<string, string> queryStartType,
        Func<string, object?> readRegistryStart,
        Func<string, (string Name, string DisplayName, string Status)>? describe = null)
    {
        var list = services.ToArray();
        return new ServiceControlService(
            () => list,
            describe ?? (n => DescribeFrom(list, n)),
            queryStartType,
            readRegistryStart);
    }

    // ---- R1: one unreadable start type never fails the list ---------------------------------

    [Fact]
    public async Task List_when_one_start_type_query_is_denied_still_returns_every_service()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Automatic",
            _ => null);

        var result = await svc.ListAsync();

        result.Select(s => (s.Name, s.DisplayName, s.Status)).Should().Equal(
            ("Alpha", "Alpha Service", "Running"),
            ("Denied", "Denied Service", "Running"),
            ("Gamma", "Gamma Service", "Stopped"));
        result.Single(s => s.Name == "Alpha").StartType.Should().Be("Automatic");
        result.Single(s => s.Name == "Gamma").StartType.Should().Be("Automatic");
    }

    [Fact]
    public async Task List_when_every_start_type_query_is_denied_still_returns_every_service()
    {
        var svc = Make(Three, n => throw ScmAccessDenied(n), _ => null);

        var result = await svc.ListAsync();

        result.Select(s => s.Name).Should().Equal("Alpha", "Denied", "Gamma");
        result.Should().OnlyContain(s => s.StartType == "Unknown");
    }

    [Fact]
    public async Task List_service_deleted_between_enumeration_and_query_is_still_listed_as_Unknown()
    {
        // ERROR_SERVICE_DOES_NOT_EXIST (1060) surfaces as InvalidOperationException from StartType,
        // and the Services\<name> key is gone too.
        var svc = Make(Three,
            n => n == "Gamma"
                ? throw new InvalidOperationException("Service Gamma was not found on computer '.'.", new Win32Exception(1060))
                : "Manual",
            _ => null);

        var result = await svc.ListAsync();

        var gamma = result.Single(s => s.Name == "Gamma");
        gamma.DisplayName.Should().Be("Gamma Service");
        gamma.Status.Should().Be("Stopped");
        gamma.StartType.Should().Be("Unknown");
        result.Should().HaveCount(3);
    }

    // ---- R2: registry fallback --------------------------------------------------------------

    [Theory]
    [InlineData(0, "Boot")]
    [InlineData(1, "System")]
    [InlineData(2, "Automatic")]
    [InlineData(3, "Manual")]
    [InlineData(4, "Disabled")]
    public async Task List_when_scm_query_fails_maps_registry_Start_dword_to_start_mode_name(int start, string expected)
    {
        // Same strings as ServiceStartMode.ToString(), so callers see one vocabulary either way.
        ((ServiceStartMode)start).ToString().Should().Be(expected);
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Manual",
            n => n == "Denied" ? start : null);

        var result = await svc.ListAsync();

        result.Single(s => s.Name == "Denied").StartType.Should().Be(expected);
    }

    [Fact]
    public async Task List_when_scm_query_throws_Win32Exception_falls_back_to_registry()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw new Win32Exception(5, "Access is denied") : "Manual",
            n => n == "Denied" ? 2 : null);

        var result = await svc.ListAsync();

        result.Single(s => s.Name == "Denied").StartType.Should().Be("Automatic");
    }

    [Fact]
    public async Task List_reads_registry_only_for_the_service_whose_scm_query_failed()
    {
        var registryReads = new List<string>();
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Disabled",
            n => { registryReads.Add(n); return 2; });

        var result = await svc.ListAsync();

        registryReads.Should().Equal("Denied");
        // A successful SCM answer wins over whatever the registry says.
        result.Single(s => s.Name == "Alpha").StartType.Should().Be("Disabled");
        result.Single(s => s.Name == "Gamma").StartType.Should().Be("Disabled");
        result.Single(s => s.Name == "Denied").StartType.Should().Be("Automatic");
    }

    // ---- R3: Unknown when the registry cannot answer ----------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    [InlineData("2")]
    [InlineData("Automatic")]
    [InlineData(2L)] // REG_QWORD: the SCM only ever writes a DWORD, so a QWORD Start is not trusted.
    public async Task List_registry_value_missing_out_of_range_or_not_an_int_is_Unknown(object? registryValue)
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Manual",
            n => n == "Denied" ? registryValue : null);

        var result = await svc.ListAsync();

        result.Single(s => s.Name == "Denied").StartType.Should().Be("Unknown");
    }

    [Fact]
    public async Task List_registry_value_of_binary_type_is_Unknown()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Manual",
            n => n == "Denied" ? new byte[] { 2, 0, 0, 0 } : null);

        var result = await svc.ListAsync();

        result.Single(s => s.Name == "Denied").StartType.Should().Be("Unknown");
    }

    [Theory]
    [InlineData("security")]
    [InlineData("unauthorized")]
    [InlineData("io")]
    public async Task List_registry_read_that_throws_an_expected_error_is_Unknown(string kind)
    {
        Exception registryError = kind switch
        {
            "security" => new SecurityException("Requested registry access is not allowed."),
            "unauthorized" => new UnauthorizedAccessException("Access to the registry key is denied."),
            _ => new IOException("The registry key has been marked for deletion."),
        };
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Manual",
            n => n == "Denied" ? throw registryError : null);

        var result = await svc.ListAsync();

        result.Should().HaveCount(3);
        result.Single(s => s.Name == "Denied").StartType.Should().Be("Unknown");
        result.Single(s => s.Name == "Alpha").StartType.Should().Be("Manual");
    }

    // ---- R4: only the expected failures are swallowed; cancellation still throws ------------

    [Fact]
    public async Task List_unexpected_exception_from_scm_query_propagates()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw new FormatException("not an SCM failure") : "Manual",
            _ => 2);

        var act = async () => await svc.ListAsync();

        await act.Should().ThrowAsync<FormatException>().WithMessage("not an SCM failure");
    }

    [Fact]
    public async Task List_unexpected_exception_from_registry_read_propagates()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Manual",
            n => n == "Denied" ? throw new FormatException("not a registry failure") : null);

        var act = async () => await svc.ListAsync();

        await act.Should().ThrowAsync<FormatException>().WithMessage("not a registry failure");
    }

    [Fact]
    public async Task List_with_token_cancelled_before_the_call_throws_OperationCanceledException()
    {
        var queries = 0;
        var svc = Make(Three, _ => { queries++; return "Manual"; }, _ => null);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await svc.ListAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        queries.Should().Be(0);
    }

    [Fact]
    public async Task List_with_token_cancelled_while_listing_throws_OperationCanceledException()
    {
        var many = Enumerable.Range(0, 50).Select(i => ($"Svc{i}", $"Service {i}", "Running")).ToArray();
        using var cts = new CancellationTokenSource();
        var queries = 0;
        var svc = Make(many, _ =>
        {
            queries++;
            cts.Cancel();
            return "Manual";
        }, _ => null);

        var act = async () => await svc.ListAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        queries.Should().BeLessThan(many.Length, "the per-service loop must observe the token, not finish the walk");
    }

    [Fact]
    public async Task List_OperationCanceledException_from_the_scm_query_is_not_swallowed()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw new OperationCanceledException() : "Manual",
            _ => 2);

        var act = async () => await svc.ListAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- R5: status gets the same fallback; a missing service still fails -------------------

    [Fact]
    public async Task GetStatus_when_scm_query_is_denied_falls_back_to_registry()
    {
        var svc = Make(Three,
            n => n == "Denied" ? throw ScmAccessDenied(n) : "Manual",
            n => n == "Denied" ? 3 : null);

        var dto = await svc.GetStatusAsync("Denied");

        dto.Name.Should().Be("Denied");
        dto.DisplayName.Should().Be("Denied Service");
        dto.Status.Should().Be("Running");
        dto.StartType.Should().Be("Manual");
    }

    [Fact]
    public async Task GetStatus_when_scm_query_throws_Win32Exception_falls_back_to_registry()
    {
        var svc = Make(Three,
            n => throw new Win32Exception(5, "Access is denied"),
            n => n == "Denied" ? 4 : null);

        var dto = await svc.GetStatusAsync("Denied");

        dto.StartType.Should().Be("Disabled");
    }

    [Fact]
    public async Task GetStatus_when_scm_and_registry_both_fail_reports_Unknown()
    {
        var svc = Make(Three,
            n => throw ScmAccessDenied(n),
            _ => throw new UnauthorizedAccessException("Access to the registry key is denied."));

        var dto = await svc.GetStatusAsync("Denied");

        dto.Name.Should().Be("Denied");
        dto.Status.Should().Be("Running");
        dto.StartType.Should().Be("Unknown");
    }

    [Fact]
    public async Task GetStatus_when_scm_query_succeeds_uses_it_and_skips_registry()
    {
        var registryReads = 0;
        var svc = Make(Three, _ => "Automatic", _ => { registryReads++; return 4; });

        var dto = await svc.GetStatusAsync("Alpha");

        dto.StartType.Should().Be("Automatic");
        registryReads.Should().Be(0);
    }

    [Fact]
    public async Task GetStatus_by_display_name_queries_and_falls_back_with_the_resolved_service_name()
    {
        // ServiceController accepts a display name; the registry key is named after the service
        // name, so the fallback must use the name describe resolved, not the caller's input.
        var queried = new List<string>();
        var registryReads = new List<string>();
        var svc = Make(Three,
            n => { queried.Add(n); throw ScmAccessDenied(n); },
            n => { registryReads.Add(n); return n == "Denied" ? 3 : null; },
            n => n == "Denied Service" ? ("Denied", "Denied Service", "Running") : DescribeFrom(Three, n));

        var dto = await svc.GetStatusAsync("Denied Service");

        dto.Name.Should().Be("Denied");
        dto.StartType.Should().Be("Manual");
        queried.Should().Equal("Denied");
        registryReads.Should().Equal("Denied");
    }

    [Fact]
    public async Task GetStatus_nonexistent_service_throws_InvalidOperationException_naming_it()
    {
        // The start-type fallback must not turn "no such service" into a StartType of Unknown.
        var svc = Make(Three,
            n => throw new InvalidOperationException($"Service {n} was not found on computer '.'.", new Win32Exception(1060)),
            _ => null);

        var act = async () => await svc.GetStatusAsync("NoSuchSvc");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NoSuchSvc*");
    }

    [Fact]
    public async Task GetStatus_unexpected_exception_from_scm_query_propagates()
    {
        var svc = Make(Three, _ => throw new FormatException("not an SCM failure"), _ => 2);

        var act = async () => await svc.GetStatusAsync("Alpha");

        await act.Should().ThrowAsync<FormatException>();
    }

    [Fact]
    public async Task GetStatus_with_token_cancelled_throws_OperationCanceledException()
    {
        var describes = 0;
        var svc = Make(Three, _ => "Manual", _ => null, n => { describes++; return DescribeFrom(Three, n); });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await svc.GetStatusAsync("Alpha", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        describes.Should().Be(0);
    }

    // ---- P5 SVC-3: status agrees with list when the status query is denied ------------------
    // describe opens the service with SERVICE_QUERY_STATUS; list takes Status from enumeration.
    // A service whose DACL denies the first was listed but failed status with "Cannot open X".

    [Theory]
    [InlineData("Denied")]
    [InlineData("denied")]          // GetServices() keys are case-insensitive
    [InlineData("Denied Service")]  // ServiceController accepts a display name
    [InlineData("DENIED SERVICE")]
    public async Task Status_denied_falls_back_to_enumeration(string input)
    {
        var registryReads = new List<string>();
        var svc = Make(Three,
            n => throw ScmAccessDenied(n),
            n => { registryReads.Add(n); return n == "Denied" ? 3 : null; },
            describe: n => throw ScmAccessDenied(n));

        var dto = await svc.GetStatusAsync(input);

        dto.Name.Should().Be("Denied");
        dto.DisplayName.Should().Be("Denied Service");
        dto.Status.Should().Be("Running", "the status comes from the enumeration row, as list shows it");
        dto.StartType.Should().Be("Manual", "the start type goes through the existing #58 fallback");
        registryReads.Should().Equal(new[] { "Denied" }, "the fallback uses the enumerated service name, not the caller's input");
    }

    [Fact]
    public async Task Status_denied_matches_service_name_before_display_name()
    {
        // "Beta" is one service's name and another's display name: the service name wins.
        var rows = new[]
        {
            ("Alpha", "Beta", "Running"),
            ("Beta", "Beta Service", "Stopped"),
        };
        var svc = Make(rows, _ => "Manual", _ => null, describe: n => throw ScmAccessDenied(n));

        var dto = await svc.GetStatusAsync("Beta");

        dto.Name.Should().Be("Beta");
        dto.Status.Should().Be("Stopped");
    }

    [Fact]
    public async Task Status_denied_and_not_enumerated_rethrows_the_denial()
    {
        var denial = ScmAccessDenied("Hidden");
        var svc = Make(Three, _ => "Manual", _ => null, describe: _ => throw denial);

        var ex = (await svc.Invoking(s => s.GetStatusAsync("Hidden"))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Should().BeSameAs(denial, "a denial is never turned into \"not found\"");
        ex.Message.Should().NotContainEquivalentOf("not found");
    }

    /// <summary>Resolved ambiguity: if the fallback enumeration itself fails, the caller still hears the original denial.</summary>
    [Fact]
    public async Task Status_denied_and_enumeration_failing_rethrows_the_denial()
    {
        var denial = ScmAccessDenied("Denied");
        var svc = new ServiceControlService(
            () => throw new Win32Exception(1722, "The RPC server is unavailable"),
            _ => throw denial,
            _ => "Manual",
            _ => null);

        var ex = (await svc.Invoking(s => s.GetStatusAsync("Denied"))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Should().BeSameAs(denial);
    }

    [Fact]
    public async Task Status_readable_by_describe_does_not_enumerate()
    {
        var enumerations = 0;
        var svc = new ServiceControlService(
            () => { enumerations++; return Three; },
            n => DescribeFrom(Three, n),
            _ => "Manual",
            _ => null);

        var dto = await svc.GetStatusAsync("Alpha");

        dto.Status.Should().Be("Running");
        enumerations.Should().Be(0, "the enumeration is a fallback, not a per-status cost");
    }

    [Fact]
    public async Task Status_unexpected_describe_failure_does_not_fall_back()
    {
        var enumerations = 0;
        var svc = new ServiceControlService(
            () => { enumerations++; return Three; },
            _ => throw new FormatException("not an SCM failure"),
            _ => "Manual",
            _ => null);

        await svc.Invoking(s => s.GetStatusAsync("Alpha")).Should().ThrowAsync<FormatException>();
        enumerations.Should().Be(0);
    }

    /// <summary>
    /// Only ERROR_ACCESS_DENIED (5) falls back. "Does not exist" (1060), another SCM error, or an
    /// SCM exception with no Win32 cause is rethrown as is: a service the enumeration happens to
    /// list under that display name must not answer for a name the SCM says is unknown.
    /// </summary>
    [Theory]
    [InlineData(1060)]  // ERROR_SERVICE_DOES_NOT_EXIST
    [InlineData(1722)]  // RPC_S_SERVER_UNAVAILABLE
    [InlineData(null)]
    public async Task Status_describe_failure_other_than_access_denied_does_not_fall_back(int? win32)
    {
        var enumerations = 0;
        var failure = win32 is null
            ? new InvalidOperationException("Cannot open Alpha service on computer '.'.")
            : new InvalidOperationException("Cannot open Alpha service on computer '.'.", new Win32Exception(win32.Value));
        var svc = new ServiceControlService(
            () => { enumerations++; return Three; },
            _ => throw failure,
            _ => "Manual",
            _ => null);

        var ex = (await svc.Invoking(s => s.GetStatusAsync("Alpha"))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Should().BeSameAs(failure);
        enumerations.Should().Be(0, "only a denial is answered from the enumeration");
    }

    [Fact]
    public async Task Status_denied_and_enumeration_failing_with_an_scm_error_rethrows_the_denial()
    {
        var denial = ScmAccessDenied("Denied");
        var svc = new ServiceControlService(
            () => throw new InvalidOperationException("Cannot open Service Control Manager on computer '.'."),
            _ => throw denial,
            _ => "Manual",
            _ => null);

        var ex = (await svc.Invoking(s => s.GetStatusAsync("Denied"))
            .Should().ThrowAsync<InvalidOperationException>()).Which;

        ex.Should().BeSameAs(denial);
    }

    // ---- P5 SVC-4: ListDriversAsync, the same per-entry fallback over GetDevices() ----------

    private static readonly (string Name, string DisplayName, string Status)[] Drivers =
    {
        ("Tcpip", "TCP/IP Protocol Driver", "Running"),
        ("LockedDrv", "Locked Driver", "Running"),
        ("Beep", "Beep", "Running"),
    };

    /// <summary>
    /// The registry-only driver seam (F1) is pinned to an empty list when the constructor has it, so
    /// these rows never read the live registry's Services key; before F1 lands it is simply absent.
    /// </summary>
    private static ServiceControlService MakeWithDrivers(
        Func<string, string> queryStartType,
        Func<string, object?> readRegistryStart,
        Func<IEnumerable<(string Name, string DisplayName, string Status)>>? enumerateDrivers = null)
    {
        Func<IEnumerable<(string Name, string DisplayName, string Status)>> services = () => Three;
        Func<string, (string Name, string DisplayName, string Status)> describe = n => DescribeFrom(Three, n);
        Func<IEnumerable<(string Name, string? DisplayName, int? Type, int? Start)>> noRegistryOnly = () => [];
        return P5Seams.NewService(strict: false,
            ("enumerate", services),
            ("describe", describe),
            ("queryStartType", queryStartType),
            ("readRegistryStart", readRegistryStart),
            ("enumerateDrivers", enumerateDrivers ?? (() => Drivers)),
            ("enumerateRegistryDrivers", noRegistryOnly));
    }

    /// <summary>F1: the same, with the registry-only driver seam REQUIRED (a RED row until it exists).</summary>
    private static ServiceControlService MakeWithRegistryDrivers(
        Func<string, string> queryStartType,
        Func<string, object?> readRegistryStart,
        Func<IEnumerable<(string Name, string DisplayName, string Status)>> enumerateDrivers,
        Func<IEnumerable<(string Name, string? DisplayName, int? Type, int? Start)>> enumerateRegistryDrivers)
    {
        Func<IEnumerable<(string Name, string DisplayName, string Status)>> services = () => Three;
        Func<string, (string Name, string DisplayName, string Status)> describe = n => DescribeFrom(Three, n);
        return P5Seams.NewService(strict: true,
            ("enumerate", services),
            ("describe", describe),
            ("queryStartType", queryStartType),
            ("readRegistryStart", readRegistryStart),
            ("enumerateDrivers", enumerateDrivers),
            ("enumerateRegistryDrivers", enumerateRegistryDrivers));
    }

    [Fact]
    public async Task ListDrivers_returns_the_devices_not_the_services()
    {
        var svc = MakeWithDrivers(_ => "System", _ => null);

        var result = await svc.ListDriversAsync();

        result.Select(d => (d.Name, d.DisplayName, d.Status)).Should().Equal(Drivers);
        result.Should().NotContain(d => d.Name == "Alpha" || d.Name == "Gamma");
    }

    [Theory]
    [InlineData(0, "Boot")]
    [InlineData(1, "System")]
    [InlineData(2, "Automatic")]
    [InlineData(null, "Unknown")]
    public async Task ListDrivers_applies_the_start_type_fallback_per_entry(object? registryStart, string expected)
    {
        var svc = MakeWithDrivers(
            n => n == "LockedDrv" ? throw ScmAccessDenied(n) : "Boot",
            n => n == "LockedDrv" ? registryStart : null);

        var result = await svc.ListDriversAsync();

        result.Should().HaveCount(3, "one unreadable start type never fails the list");
        result.Single(d => d.Name == "LockedDrv").StartType.Should().Be(expected);
        result.Single(d => d.Name == "Tcpip").StartType.Should().Be("Boot");
    }

    [Fact]
    public async Task ListDrivers_with_token_cancelled_throws_before_enumerating()
    {
        var enumerations = 0;
        var svc = MakeWithDrivers(_ => "Boot", _ => null, () => { enumerations++; return Drivers; });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await svc.Invoking(s => s.ListDriversAsync(cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        enumerations.Should().Be(0);
    }

    // ---- P5 review F1: a driver's start type is decided by the registry ---------------------
    // The SCM reports 52 drivers on the dev box as Manual whose registry Start is 0 (stornvme and
    // others the boot loader loads before the SCM exists); SCM-first dropped them from
    // startup_report as "Manual". For drivers the registry's Start value is read first.

    [Theory]
    [InlineData(0, "Manual", "Boot")]
    [InlineData(1, "Manual", "System")]
    [InlineData(2, "Manual", "Automatic")]
    [InlineData(3, "Boot", "Manual")]
    [InlineData(4, "Manual", "Disabled")]
    public async Task ListDrivers_start_type_comes_from_the_registry_before_the_scm(int registryStart, string scm, string expected)
    {
        var svc = MakeWithDrivers(
            n => n == "LockedDrv" ? scm : "System",
            n => n == "LockedDrv" ? registryStart : null);

        var result = await svc.ListDriversAsync();

        result.Single(d => d.Name == "LockedDrv").StartType.Should().Be(expected,
            "the registry Start value decides a driver's start type; the SCM is only the fallback");
        result.Single(d => d.Name == "Tcpip").StartType.Should().Be("System", "no registry value: the SCM answers");
    }

    [Fact]
    public async Task ListDrivers_keeps_a_demoted_boot_driver_as_boot()
    {
        // stornvme on the dev box: registry Start=0, SCM StartType=Manual, Stopped.
        var svc = MakeWithDrivers(
            _ => "Manual",
            n => n == "stornvme" ? 0 : null,
            () => new[] { ("stornvme", "Microsoft NVM Express Storage Driver", "Stopped") });

        var result = await svc.ListDriversAsync();

        result.Should().ContainSingle().Which.Should().Be(
            new WindowsMcp.Abstractions.Models.ServiceDto("stornvme", "Microsoft NVM Express Storage Driver", "Stopped", "Boot"));
    }

    /// <summary>
    /// F1 fallback: the registry value is absent, unreadable, out of range or not a DWORD, so the
    /// SCM's answer stands. Resolved ambiguity: "unreadable" includes a value that is not one of the
    /// five start types (the old registry fallback treated those as unknown too).
    /// </summary>
    [Theory]
    [InlineData("absent")]
    [InlineData("out-of-range")]
    [InlineData("string")]
    [InlineData("unauthorized")]
    [InlineData("security")]
    [InlineData("io")]
    public async Task ListDrivers_falls_back_to_the_scm_when_the_registry_start_is_absent_or_unreadable(string kind)
    {
        Func<string, object?> registry = kind switch
        {
            "absent" => _ => null,
            "out-of-range" => _ => 7,
            "string" => _ => "2",
            "unauthorized" => _ => throw new UnauthorizedAccessException("denied"),
            "security" => _ => throw new SecurityException("Requested registry access is not allowed."),
            _ => _ => throw new IOException("The specified registry key is marked for deletion."),
        };
        var svc = MakeWithDrivers(_ => "System", registry);

        var result = await svc.ListDriversAsync();

        result.Should().HaveCount(3);
        result.Should().OnlyContain(d => d.StartType == "System");
    }

    [Fact]
    public async Task ListDrivers_neither_registry_nor_scm_is_unknown()
    {
        var svc = MakeWithDrivers(n => throw ScmAccessDenied(n), _ => null);

        var result = await svc.ListDriversAsync();

        result.Should().OnlyContain(d => d.StartType == "Unknown");
    }

    /// <summary>F1 is drivers only: Win32 services keep SCM-first, and the registry is not read when the SCM answers.</summary>
    [Fact]
    public async Task List_services_still_ask_the_scm_first()
    {
        var registryReads = 0;
        var svc = Make(Three, _ => "Manual", _ => { registryReads++; return 0; });

        var result = await svc.ListAsync();

        result.Should().OnlyContain(s => s.StartType == "Manual");
        registryReads.Should().Be(0);
    }

    // ---- F1: registry-only drivers (Type 1 or 2, absent from GetDevices) --------------------

    [Fact]
    public async Task ListDrivers_adds_registry_only_kernel_and_file_system_drivers()
    {
        var starts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tcpip"] = 0,
            ["Ghost"] = 2,
            ["GhostFs"] = 0,
        };
        var svc = MakeWithRegistryDrivers(
            n => n == "Tcpip" ? "Boot" : throw new InvalidOperationException($"Service {n} was not found on computer '.'.", new Win32Exception(1060)),
            n => starts.TryGetValue(n, out var s) ? s : null,
            () => new[] { ("Tcpip", "TCP/IP Protocol Driver", "Running") },
            () => new (string, string?, int?, int?)[]
            {
                ("Tcpip", "TCP/IP Protocol Driver", 1, 0),
                ("Ghost", "Ghost Driver", 1, 2),
                ("GhostFs", null, 2, 0),
            });

        var result = await svc.ListDriversAsync();

        result.Should().HaveCount(3, "a driver GetDevices listed is not added a second time");
        result.Single(d => d.Name == "Tcpip").Status.Should().Be("Running");
        var ghost = result.Single(d => d.Name == "Ghost");
        ghost.Should().Be(new WindowsMcp.Abstractions.Models.ServiceDto("Ghost", "Ghost Driver", "NotLoaded", "Automatic"));
        var ghostFs = result.Single(d => d.Name == "GhostFs");
        ghostFs.Should().Be(new WindowsMcp.Abstractions.Models.ServiceDto("GhostFs", "GhostFs", "NotLoaded", "Boot"),
            "no DisplayName value: the key name stands in");
    }

    /// <summary>
    /// F1: only kernel (1) and file-system (2) drivers are added from the registry. Win32 services
    /// (16, 32, 0x110 interactive), adapters (4) and keys with no Type value are not drivers.
    /// Resolved ambiguity: 8 (recognizer driver) is left out of this row; the design names 1 and 2.
    /// </summary>
    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(272)]
    [InlineData(4)]
    [InlineData(null)]
    public async Task ListDrivers_does_not_add_registry_keys_that_are_not_drivers(int? type)
    {
        var svc = MakeWithRegistryDrivers(
            _ => "System",
            _ => 2,
            () => new[] { ("Tcpip", "TCP/IP Protocol Driver", "Running") },
            () => new (string, string?, int?, int?)[] { ("SomeSvc", "Some Service", type, 2) });

        var result = await svc.ListDriversAsync();

        result.Select(d => d.Name).Should().Equal("Tcpip");
    }

    [Fact]
    public async Task ListDrivers_matches_registry_keys_to_devices_case_insensitively()
    {
        var svc = MakeWithRegistryDrivers(
            _ => "Boot",
            _ => 0,
            () => new[] { ("Tcpip", "TCP/IP Protocol Driver", "Running") },
            () => new (string, string?, int?, int?)[] { ("TCPIP", "TCP/IP Protocol Driver", 1, 0) });

        var result = await svc.ListDriversAsync();

        result.Should().ContainSingle().Which.Status.Should().Be("Running", "the registry key is the device GetDevices listed");
    }

    [Fact]
    public async Task ListDrivers_registry_only_driver_with_no_readable_start_is_unknown()
    {
        var svc = MakeWithRegistryDrivers(
            n => throw new InvalidOperationException($"Service {n} was not found on computer '.'.", new Win32Exception(1060)),
            _ => null,
            () => Array.Empty<(string, string, string)>(),
            () => new (string, string?, int?, int?)[] { ("Ghost", "Ghost Driver", 1, null) });

        var result = await svc.ListDriversAsync();

        result.Should().ContainSingle().Which.Should().Be(
            new WindowsMcp.Abstractions.Models.ServiceDto("Ghost", "Ghost Driver", "NotLoaded", "Unknown"));
    }

    [Fact]
    public async Task ListDrivers_with_token_cancelled_reads_neither_enumeration()
    {
        var devices = 0;
        var registry = 0;
        var svc = MakeWithRegistryDrivers(
            _ => "Boot",
            _ => null,
            () => { devices++; return Drivers; },
            () => { registry++; return Array.Empty<(string, string?, int?, int?)>(); });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await svc.Invoking(s => s.ListDriversAsync(cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        devices.Should().Be(0);
        registry.Should().Be(0);
    }
}
