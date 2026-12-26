using System.ComponentModel;
using System.Security;
using System.ServiceProcess;
using Microsoft.Win32;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using TimeoutException = System.TimeoutException;

namespace WindowsMcp.Services;

public sealed class ServiceControlService : IServiceControlService
{
    private const string Unknown = "Unknown";

    private readonly Func<IEnumerable<(string Name, string DisplayName, string Status)>> _enumerate;
    private readonly Func<string, (string Name, string DisplayName, string Status)> _describe;
    private readonly Func<string, string> _queryStartType;
    private readonly Func<string, object?> _readRegistryStart;

    // P5 seams: null means the real ServiceController call.
    private readonly Func<string, ServiceAction, Task>? _control;
    private readonly Func<string, string>? _readStatus;
    private readonly TimeSpan _waitDeadline;
    private readonly TimeSpan _pollInterval;
    private readonly Func<IEnumerable<(string Name, string DisplayName, string Status)>>? _enumerateDrivers;
    private readonly Func<IEnumerable<(string Name, string? DisplayName, int? Type, int? Start)>>? _enumerateRegistryDrivers;

    /// <summary>P5 SVC-1: how long start/stop wait for the target state (the plan's 15 s).</summary>
    internal static readonly TimeSpan DefaultWaitDeadline = TimeSpan.FromSeconds(15);

    /// <summary>P5 SVC-1: the polling wait's interval (the plan's 250 ms).</summary>
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    public ServiceControlService()
        : this(EnumerateServices, DescribeService, QueryStartType, ReadRegistryStart)
    {
    }

    // Test seam. enumerate = the service list as the SCM enumerates it; describe = one service by
    // name (throws InvalidOperationException naming it when it does not exist); queryStartType =
    // the SCM start-type query (needs SERVICE_QUERY_CONFIG, so it throws for a service whose DACL
    // denies that, or one deleted since enumeration); readRegistryStart = the raw
    // HKLM\SYSTEM\CurrentControlSet\Services\<name>\Start value, or null when missing.
    // P5: control = send
    // Start()/Stop() to the named service (throws InvalidOperationException with an inner
    // Win32Exception when the SCM refuses); readStatus = a refreshed read of the service's Status
    // (sc.Refresh() then Status); waitDeadline / pollInterval = the polling wait's 15 s / 250 ms,
    // shortened by unit tests; enumerateDrivers = ServiceController.GetDevices() as rows.
    internal ServiceControlService(
        Func<IEnumerable<(string Name, string DisplayName, string Status)>> enumerate,
        Func<string, (string Name, string DisplayName, string Status)> describe,
        Func<string, string> queryStartType,
        Func<string, object?> readRegistryStart,
        Func<string, ServiceAction, Task>? control = null,
        Func<string, string>? readStatus = null,
        TimeSpan? waitDeadline = null,
        TimeSpan? pollInterval = null,
        Func<IEnumerable<(string Name, string DisplayName, string Status)>>? enumerateDrivers = null,
        Func<IEnumerable<(string Name, string? DisplayName, int? Type, int? Start)>>? enumerateRegistryDrivers = null)
    {
        _enumerateRegistryDrivers = enumerateRegistryDrivers;
        _enumerate = enumerate;
        _describe = describe;
        _queryStartType = queryStartType;
        _readRegistryStart = readRegistryStart;
        _control = control;
        _readStatus = readStatus;
        _waitDeadline = waitDeadline ?? DefaultWaitDeadline;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _enumerateDrivers = enumerateDrivers;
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

    /// <summary>
    /// P5 SVC-4: kernel and file-system drivers. The start type is the registry's Start value
    /// first - the kernel boots from the registry, while the SCM's cached config can say Manual for
    /// a boot driver it has demoted, or not know a driver written into the registry since boot -
    /// then the SCM's. Drivers present only in the registry (Type 1 or 2, not in GetDevices) are
    /// listed too, with Status "NotLoaded": an entry written since boot is a classic persistence path.
    /// </summary>
    public Task<ServiceDto[]> ListDriversAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var list = new List<ServiceDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, displayName, status) in (_enumerateDrivers ?? EnumerateDrivers)())
        {
            ct.ThrowIfCancellationRequested();
            seen.Add(name);
            list.Add(new ServiceDto(name, displayName, status, DriverStartTypeOf(name)));
        }
        // A seamed device list without a registry seam means no registry-only rows (tests never
        // read the live Services key by accident).
        var registry = _enumerateRegistryDrivers ?? (_enumerateDrivers is null ? EnumerateRegistryDrivers : () => []);
        foreach (var (name, displayName, type, start) in registry())
        {
            ct.ThrowIfCancellationRequested();
            if (type is not (1 or 2) || seen.Contains(name)) continue;
            list.Add(new ServiceDto(name, string.IsNullOrEmpty(displayName) ? name : displayName, "NotLoaded",
                start is int s && Enum.IsDefined(typeof(ServiceStartMode), s) ? ((ServiceStartMode)s).ToString() : Unknown));
        }
        return Task.FromResult(list.ToArray());
    }

    private string DriverStartTypeOf(string name)
    {
        object? raw = null;
        try
        {
            raw = _readRegistryStart(name);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        return raw is int start && Enum.IsDefined(typeof(ServiceStartMode), start)
            ? ((ServiceStartMode)start).ToString()
            : StartTypeOf(name);
    }

    /// <summary>Every Services subkey's Type and Start (and DisplayName); unreadable keys are skipped.</summary>
    private static IEnumerable<(string Name, string? DisplayName, int? Type, int? Start)> EnumerateRegistryDrivers()
    {
        var rows = new List<(string, string?, int?, int?)>();
        RegistryKey? services;
        string[] names;
        try
        {
            // An unreadable Services key loses only the registry-only rows, never the device list.
            services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services is null) return rows;
            names = services.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return rows;
        }
        using var _ = services;
        foreach (var name in names)
        {
            try
            {
                using var key = services.OpenSubKey(name);
                if (key is null) continue;
                rows.Add((name, key.GetValue("DisplayName") as string, key.GetValue("Type") as int?, key.GetValue("Start") as int?));
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }
        return rows;
    }

    public Task<ServiceDto> GetStatusAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // describe runs first and outside the fallback: a nonexistent service must still fail
        // (the SCM throws the same InvalidOperationException for "not found" and "access denied").
        (string Name, string DisplayName, string Status) row;
        try
        {
            row = _describe(name);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 5 })
        {
            // P5 SVC-3: the service denies SERVICE_QUERY_STATUS, but list shows it with its status
            // from enumeration; status answers the same. A denial is never turned into "not found":
            // absent from enumeration (or enumeration failing too), the denial itself is rethrown.
            (string Name, string DisplayName, string Status)? listed = null;
            try
            {
                var all = _enumerate().ToArray();
                listed = all.Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).Cast<(string, string, string)?>().FirstOrDefault()
                      ?? all.Where(s => string.Equals(s.DisplayName, name, StringComparison.OrdinalIgnoreCase)).Cast<(string, string, string)?>().FirstOrDefault();
            }
            catch (Exception enumerateError) when (enumerateError is InvalidOperationException or Win32Exception)
            {
            }
            if (listed is null) throw;
            row = listed.Value;
        }
        return Task.FromResult(new ServiceDto(row.Name, row.DisplayName, row.Status, StartTypeOf(row.Name)));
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

    private static IEnumerable<(string Name, string DisplayName, string Status)> EnumerateDrivers()
    {
        var devices = ServiceController.GetDevices();
        try
        {
            return devices.Select(s => (s.ServiceName, s.DisplayName, s.Status.ToString())).ToArray();
        }
        finally
        {
            foreach (var s in devices)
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

    // ---- P5 SVC-1/SVC-2: control requests and the polling wait -----------------------------

    public async Task StartAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await SendAsync(name, ServiceAction.Start, ct, withState: true).ConfigureAwait(false);
        await WaitForAsync(name, "Running", ct).ConfigureAwait(false);
    }

    public async Task StopAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await SendAsync(name, ServiceAction.Stop, ct, withState: true).ConfigureAwait(false);
        await WaitForAsync(name, "Stopped", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stop, then start. Every failure says what state the service was left in, as read after
    /// the failure (a wait that timed out did not undo the request already sent). Refused up front,
    /// with nothing sent: a cancelled token, and a Disabled service (its start would be refused
    /// after the stop). Once the stop has been sent, the stop wait and one start attempt run to
    /// completion on their own deadlines - a restart must not leave the service stopped because
    /// the caller went away - and only then is the cancellation honoured.
    /// </summary>
    public async Task RestartAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.Equals(StartTypeOf(name), "Disabled", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Service '{name}' is Disabled, so it could not be started again after a stop; nothing was changed. " +
                "Change its start type first, then restart it.");

        try
        {
            await SendAsync(name, ServiceAction.Stop, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"{ex.Message} {StateSentence(name)}", ex);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message} It was not started again. {StateSentence(name)}", ex);
        }

        try
        {
            await WaitForAsync(name, "Stopped", CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"Service '{name}' did not reach Stopped within {Seconds(_waitDeadline)} while restarting, so it was not " +
                $"started again. {StateSentence(name)}", ex);
        }

        try
        {
            await SendAsync(name, ServiceAction.Start, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"Service '{name}' was stopped but could not be started again: {ReasonOf(ex)}. {StateSentence(name)} " +
                "Start it with `service start` once the cause is fixed.", ex);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"Service '{name}' was stopped, but did not respond to the start request within {Seconds(_waitDeadline)}; " +
                $"the request may still complete. {StateSentence(name)} Check it with `service status`.", ex);
        }

        try
        {
            await WaitForAsync(name, "Running", CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"Service '{name}' was stopped and then started, but did not reach Running within {Seconds(_waitDeadline)}. " +
                $"{StateSentence(name)} Check it with `service status`; start it with `service start` if it stopped.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"Service '{name}' was stopped and then started, but it stopped again while starting. {StateSentence(name)} " +
                "Start it with `service start` once the cause is fixed.", ex);
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Sends the request, bounded by the wait deadline and <paramref name="ct"/> (StartService can
    /// block until the service process connects). A refusal from the SCM (access denied, disabled,
    /// running dependants, ...) becomes an InvalidOperationException naming the service, the action
    /// and the Windows reason; the SCM's own "Cannot start service X on computer '.'" hides it.
    /// </summary>
    private async Task SendAsync(string name, ServiceAction action, CancellationToken ct, bool withState = false)
    {
        var verb = action == ServiceAction.Start ? "start" : "stop";
        string State() => withState ? " " + StateSentence(name) : "";
        try
        {
            await (_control ?? Control)(name, action).WaitAsync(_waitDeadline, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or System.ServiceProcess.TimeoutException)
        {
            throw new TimeoutException(
                $"Service '{name}' did not respond to the {verb} request within {Seconds(_waitDeadline)}; " +
                $"the request may still complete.{State()}", ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            throw new InvalidOperationException($"Could not {verb} service '{name}': {ReasonOf(ex)}.{State()}", ex);
        }
    }

    private static string ReasonOf(Exception ex)
    {
        var win32 = ex as Win32Exception ?? ex.InnerException as Win32Exception;
        if (ex is InvalidOperationException { InnerException: InvalidOperationException inner })
            return ReasonOf(inner);
        return (win32?.Message ?? ex.Message).TrimEnd('.');
    }

    /// <summary>
    /// Polls the status every poll interval until it reads <paramref name="target"/>, observing
    /// <paramref name="ct"/>, on a monotonic clock. A read that fails is retried until the deadline.
    /// A start that has been seen pending and then reads Stopped has failed, and says so at once.
    /// On the deadline a caller-facing System.TimeoutException (ServiceController.WaitForStatus
    /// throws System.ServiceProcess.TimeoutException, which the client only ever saw masked).
    /// </summary>
    private async Task WaitForAsync(string name, string target, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool sawPending = false;
        string? status = null;
        Exception? readError = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                status = ReadStatus(name);
                readError = null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                readError = ex;
            }

            if (readError is null)
            {
                if (string.Equals(status, target, StringComparison.OrdinalIgnoreCase)) return;
                if (target == "Running")
                {
                    if (string.Equals(status, "StartPending", StringComparison.OrdinalIgnoreCase)) sawPending = true;
                    else if (sawPending && string.Equals(status, "Stopped", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Service '{name}' stopped while starting; it is now Stopped.");
                }
            }

            var left = _waitDeadline - clock.Elapsed;
            if (left <= TimeSpan.Zero)
                throw new TimeoutException(
                    $"Service '{name}' did not reach {target} within {Seconds(_waitDeadline)}; " +
                    (readError is null ? $"it is now {status}." : $"its state could not be read ({ReasonOf(readError)})."));
            await Task.Delay(left < _pollInterval ? left : _pollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The refreshed status; a service that denies SERVICE_QUERY_STATUS answers from enumeration,
    /// as <see cref="GetStatusAsync"/> does (services, then drivers).
    /// </summary>
    private string ReadStatus(string name)
    {
        try
        {
            return (_readStatus ?? RefreshedStatus)(name);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 5 })
        {
            var row = Enumerated(name);
            if (row is null) throw;
            return row.Value.Status;
        }
    }

    private (string Name, string DisplayName, string Status)? Enumerated(string name)
    {
        foreach (var source in new[] { _enumerate, _enumerateDrivers ?? EnumerateDrivers })
        {
            try
            {
                foreach (var s in source())
                    if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return s;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }
        }
        return null;
    }

    /// <summary>"It is now X." from a fresh read, or that the state could not be read.</summary>
    private string StateSentence(string name)
    {
        try
        {
            return $"It is now {ReadStatus(name)}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"Its current state could not be read ({ReasonOf(ex)}).";
        }
    }

    private static string Seconds(TimeSpan t) =>
        t.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " s";

    // Stop(false): ServiceController.Stop() would first stop every running dependant itself, each
    // with its own 30 s WaitForStatus, outside the deadline and the token, and a restart would then
    // leave them stopped. With false the SCM refuses (1051) and nothing is stopped.
    private static Task Control(string name, ServiceAction action) => Task.Run(() =>
    {
        using var sc = new ServiceController(name);
        if (action == ServiceAction.Start) sc.Start();
        else sc.Stop(stopDependentServices: false);
    });

    private static string RefreshedStatus(string name)
    {
        using var sc = new ServiceController(name);
        sc.Refresh();
        return sc.Status.ToString();
    }
}
/// <summary>P5 test seam: the control request <see cref="ServiceControlService"/> sends.</summary>
internal enum ServiceAction
{
    Start,
    Stop,
}
