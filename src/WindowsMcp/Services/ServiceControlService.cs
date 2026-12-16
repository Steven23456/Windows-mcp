using System.ComponentModel;
using System.Security;
using System.ServiceProcess;
using Microsoft.Win32;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class ServiceControlService : IServiceControlService
{
    private const string Unknown = "Unknown";

    private readonly Func<IEnumerable<(string Name, string DisplayName, string Status)>> _enumerate;
    private readonly Func<string, (string Name, string DisplayName, string Status)> _describe;
    private readonly Func<string, string> _queryStartType;
    private readonly Func<string, object?> _readRegistryStart;

    public ServiceControlService()
        : this(EnumerateServices, DescribeService, QueryStartType, ReadRegistryStart)
    {
    }

    // Test seam. enumerate = the service list as the SCM enumerates it; describe = one service by
    // name (throws InvalidOperationException naming it when it does not exist); queryStartType =
    // the SCM start-type query (needs SERVICE_QUERY_CONFIG, so it throws for a service whose DACL
    // denies that, or one deleted since enumeration); readRegistryStart = the raw
    // HKLM\SYSTEM\CurrentControlSet\Services\<name>\Start value, or null when missing.
    internal ServiceControlService(
        Func<IEnumerable<(string Name, string DisplayName, string Status)>> enumerate,
        Func<string, (string Name, string DisplayName, string Status)> describe,
        Func<string, string> queryStartType,
        Func<string, object?> readRegistryStart)
    {
        _enumerate = enumerate;
        _describe = describe;
        _queryStartType = queryStartType;
        _readRegistryStart = readRegistryStart;
    }

    public Task<ServiceDto[]> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var list = new List<ServiceDto>();
        foreach (var (name, displayName, status) in _enumerate())
        {
            ct.ThrowIfCancellationRequested();
            list.Add(new ServiceDto(name, displayName, status, StartTypeOf(name)));
        }
        return Task.FromResult(list.ToArray());
    }

    public Task<ServiceDto> GetStatusAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // describe runs first and outside the fallback: a nonexistent service must still fail
        // (the SCM throws the same InvalidOperationException for "not found" and "access denied").
        var (serviceName, displayName, status) = _describe(name);
        return Task.FromResult(new ServiceDto(serviceName, displayName, status, StartTypeOf(serviceName)));
    }

    // The SCM's start type, else the registry's Start value, else "Unknown". One service whose
    // config the caller may not query (e.g. McmSvc's DACL) must not fail the whole list.
    private string StartTypeOf(string name)
    {
        try
        {
            return _queryStartType(name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }

        object? raw;
        try
        {
            raw = _readRegistryStart(name);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return Unknown;
        }

        return raw is int start && Enum.IsDefined(typeof(ServiceStartMode), start)
            ? ((ServiceStartMode)start).ToString()
            : Unknown;
    }

    private static IEnumerable<(string Name, string DisplayName, string Status)> EnumerateServices()
    {
        var services = ServiceController.GetServices();
        try
        {
            // Materialized before the finally disposes the controllers (each holds an SCM handle).
            return services.Select(s => (s.ServiceName, s.DisplayName, s.Status.ToString())).ToArray();
        }
        finally
        {
            foreach (var s in services)
                s.Dispose();
        }
    }

    private static (string Name, string DisplayName, string Status) DescribeService(string name)
    {
        using var sc = new ServiceController(name);
        return (sc.ServiceName, sc.DisplayName, sc.Status.ToString());
    }

    private static string QueryStartType(string name)
    {
        using var sc = new ServiceController(name);
        return sc.StartType.ToString();
    }

    // The raw HKLM\SYSTEM\CurrentControlSet\Services\<name>\Start value, or null when the key or
    // value is missing. The Services key is readable by ordinary users for most services even
    // when the service's own DACL denies SERVICE_QUERY_CONFIG.
    internal static object? ReadRegistryStart(string serviceName)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
        return key?.GetValue("Start");
    }

    public async Task StartAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var sc = new ServiceController(name);
        sc.Start();
        // WaitForStatus is sync-blocking; wrap in Task.Run to avoid starving the thread pool.
        await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15)), ct);
    }

    public async Task StopAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var sc = new ServiceController(name);
        sc.Stop();
        await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15)), ct);
    }

    public async Task RestartAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await StopAsync(name, ct);
        await StartAsync(name, ct);
    }
}
