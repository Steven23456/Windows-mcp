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
}
