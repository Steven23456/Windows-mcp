using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using WindowsMcp.Abstractions;

namespace WindowsMcp.Tools;

[McpServerToolType]
public sealed class SystemTools
{
    private readonly IWmiService _wmi;
    private readonly IEnvService _env;
    private readonly IPowerService _power;
    private readonly INotificationService _notification;
    private readonly IAudioService _audio;
    private readonly ISecurityService _security;
    private readonly IReliabilityService _reliability;
    private readonly IDriverService _drivers;
    private readonly ISessionService _session;

    /// <summary>P4-A: power_action holds a lease from this (lock and logoff end the session's desktop); the private one when constructed directly.</summary>
    private readonly IDesktopCoordinator _desk;

    public SystemTools(
        IWmiService wmi,
        IEnvService env,
        IPowerService power,
        INotificationService notification,
        IAudioService audio,
        ISecurityService security,
        IReliabilityService reliability,
        IDriverService drivers,
        ISessionService session,
        IDesktopCoordinator? coordinator = null)
    {
        _desk = coordinator ?? new Services.DesktopCoordinator();
        _session = session;
        _wmi = wmi;
        _env = env;
        _power = power;
        _notification = notification;
        _audio = audio;
        _security = security;
        _reliability = reliability;
        _drivers = drivers;
    }

    private static readonly Dictionary<string, string> WmiClassMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["os"]      = "Win32_OperatingSystem",
        ["memory"]  = "Win32_PhysicalMemory",
        ["disk"]    = "Win32_LogicalDisk",
        ["gpu"]     = "Win32_VideoController",
        ["battery"] = "Win32_Battery",
    };

    [McpServerTool(Title = "System info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Query system information. category: os|memory|disk|gpu|battery (WMI rows) | session. session reports the server's own session without WMI: {Elevated, IntegrityLevel (Untrusted|Low|Medium|MediumPlus|High|System|Protected|Unknown), UserName, SessionId, Interactive, ConnectState (Active|Disconnected|...), Locked (true|false|null when Windows does not say), InputDesktop (the desktop receiving input: 'Default' is the user's; null when it was not read), InputDesktopAccess (Opened | Denied: Windows refused to open it, which is what a secure desktop looks like | Unknown: it could not be read, which raises no note), InputDesktopError (the Win32 error when opening it failed: 5 is the access-denied refusal; null otherwise), InputAvailable, Note}. Elevated is true when the server's process token is in the Administrators role (a full administrator token). IntegrityLevel is what decides whether the windows of elevated programs can be driven: Windows drops the input a Medium server sends to a High window. InputAvailable:false means the workstation is locked, the session is disconnected, a secure desktop (a UAC prompt, the sign-in screen) has the input, or the server has no interactive desktop: UI tools cannot see or drive the user's desktop then, and Note says which and what the user must do. Not detected: a UAC prompt that is configured not to use the secure desktop, an elevated window in the foreground, and a minimised remote-desktop client (input is dropped or the picture is stale with InputAvailable still true). It only reports: nothing is elevated, unlocked or dismissed.")]
    public async Task<string> SystemInfo(
        [Description("Category of system info: os, memory, disk, gpu, battery, session")] string category,
        CancellationToken ct = default)
    {
        // E-8: the server's own session, read directly - no WMI query.
        if (string.Equals(category, "session", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(await _session.GetAsync(ct));

        if (category is null || !WmiClassMap.TryGetValue(category, out var className))
            throw new ArgumentException($"Unknown category '{category}'; expected os|memory|disk|gpu|battery|session");

        var rows = await _wmi.QueryAsync(className, ct: ct);
        return JsonSerializer.Serialize(rows);
    }

    [McpServerTool(Title = "Audio", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Control audio. action: get|set|mute|unmute. 'set' requires level (0-100).")]
    public async Task<string> Audio(
        [Description("Action: get, set, mute, unmute")] string action,
        [Description("Volume level 0-100 (required for set)")] int? level = null,
        CancellationToken ct = default)
    {
        switch (action.ToLowerInvariant())
        {
            case "get":
                var state = await _audio.GetAsync(ct);
                return JsonSerializer.Serialize(state);

            case "set":
                if (!level.HasValue)
                    throw new ArgumentException("'set' requires level");
                await _audio.SetVolumeAsync(level.Value, ct);
                return $"volume set to {level.Value}";

            case "mute":
                await _audio.SetMutedAsync(true, ct);
                return "muted";

            case "unmute":
                await _audio.SetMutedAsync(false, ct);
                return "unmuted";

            default:
                throw new ArgumentException($"Unknown action '{action}'; expected get|set|mute|unmute");
        }
    }

    [McpServerTool(Title = "Show notification", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false),
     Description("Show a Windows toast notification, in-process (no PowerShell). app_id is the AppUserModelId the " +
                 "toast is shown under: the default 'Windows-MCP' is registered under HKCU by the server on first " +
                 "use; a packaged app's AUMID (the form 'Package_hash!App') shows the toast under that app; any " +
                 "other id must already be registered or Windows drops the toast, reported as shown:false with a " +
                 "note. Returns {shown, appId, registered, note?}.")]
    public async Task<string> Notification(
        [Description("Notification title")] string title,
        [Description("Notification message body")] string message,
        [Description("AppUserModelId the toast is shown under (default: the server's own, registered on first use)")] string app_id = "Windows-MCP",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(app_id))
            throw new ArgumentException("'app_id' must not be blank; omit it for the server's own id", nameof(app_id));
        var result = await _notification.ShowAsync(title, message, app_id, ct);
        return JsonSerializer.Serialize(new
        {
            shown = result.Shown,
            appId = result.AppId,
            registered = result.Registered,
            note = result.Note,
        }, OmitNulls);
    }

    private static readonly JsonSerializerOptions OmitNulls = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    [McpServerTool(Title = "Security audit", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Run a Windows security audit and return firewall, Defender, UAC, and BitLocker status. Probes that require admin (Get-BitLockerVolume, some firewall profiles) return null when run unelevated; non-null fields are still useful.")]
    public async Task<string> SecurityAudit(CancellationToken ct = default)
    {
        var audit = await _security.AuditAsync(ct);
        return JsonSerializer.Serialize(audit);
    }

    [McpServerTool(Title = "Reliability report", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Report system stability: crash minidumps in C:\\Windows\\Minidump (name, size, time) plus recent reliability failure records (app/OS/hardware failures). Useful for investigating BSODs and instability.")]
    public async Task<string> Reliability(
        [Description("Max reliability failure records to return (default 50)")] int max_records = 50,
        CancellationToken ct = default)
    {
        var report = await _reliability.GetAsync(max_records, ct);
        return JsonSerializer.Serialize(report);
    }

    [McpServerTool(Title = "Driver list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("List installed PnP device drivers with version, date, manufacturer, signed-state, and INF name. Old or unsigned drivers are a real attack surface (BYOVD - bring-your-own-vulnerable-driver).")]
    public async Task<string> DriverList(CancellationToken ct = default)
    {
        var drivers = await _drivers.ListAsync(ct);
        return JsonSerializer.Serialize(drivers);
    }

    [McpServerTool(Title = "WMI query", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Run a raw WMI query. class_name: WMI class, e.g. Win32_OperatingSystem.")]
    public async Task<string> WmiQuery(
        [Description("WMI class name, e.g. Win32_Process")] string class_name,
        [Description("WMI namespace (default: root\\cimv2)")] string? @namespace = null,
        [Description("WHERE clause, e.g. ProcessId=1234")] string? where = null,
        CancellationToken ct = default)
    {
        var rows = await _wmi.QueryAsync(class_name, @namespace, where, ct);
        return JsonSerializer.Serialize(rows);
    }

    // Env vars whose NAME matches any of these (case-insensitive) are redacted in
    // list/get output unless include_secrets:true. Developer machines routinely
    // have API keys + tokens in the process environment; a default list dump would
    // leak them into LLM transcripts. Tokens still pass through Set as plain values
    // since the caller supplied them explicitly.
    private static readonly string[] SecretNamePatterns =
    {
        "KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "AUTH",
        "CREDENTIAL", "PRIVATE", "API_KEY", "APIKEY", "ACCESS_TOKEN", "PAT"
    };

    private static bool IsSecretName(string name)
    {
        foreach (var pat in SecretNamePatterns)
        {
            if (name.Contains(pat, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    [McpServerTool(Title = "Environment variables", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false), Description("Get, set, or list environment variables. action: get|set|list. scope: Process|User|Machine. 'set' requires confirm:true. By default values for variables whose name contains KEY/TOKEN/SECRET/PASSWORD/AUTH/CREDENTIAL/PRIVATE/PAT are redacted; pass include_secrets:true to return them raw.")]
    public async Task<string> Env(
        [Description("Action: get, set, list")] string action,
        [Description("Variable name (required for get/set)")] string? name = null,
        [Description("Variable value (for set; null to delete)")] string? value = null,
        [Description("Scope: Process, User, Machine")] string scope = "Process",
        [Description("Must be true to confirm set/delete")] bool confirm = false,
        [Description("Set true to return raw values for secret-named vars. Default false redacts them as '***REDACTED***'.")] bool include_secrets = false,
        CancellationToken ct = default)
    {
        var target = scope.ToLowerInvariant() switch
        {
            "process" => EnvironmentVariableTarget.Process,
            "user"    => EnvironmentVariableTarget.User,
            "machine" => EnvironmentVariableTarget.Machine,
            _         => throw new ArgumentException($"Unknown scope '{scope}'; expected Process|User|Machine")
        };

        switch (action.ToLowerInvariant())
        {
            case "get":
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("'get' requires name");
                var val = await _env.GetAsync(name, target, ct);
                if (val is not null && !include_secrets && IsSecretName(name))
                    val = "***REDACTED***";
                return JsonSerializer.Serialize(val);

            case "set":
                if (!confirm)
                    throw new ArgumentException("'confirm: true' is required for set");
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("'set' requires name");
                await _env.SetAsync(name, value, target, ct);
                return value is null ? $"deleted '{name}' from {scope}" : $"set '{name}' in {scope}";

            case "list":
                var vars = await _env.ListAsync(target, ct);
                if (!include_secrets)
                {
                    var redacted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in vars)
                        redacted[kv.Key] = IsSecretName(kv.Key) ? "***REDACTED***" : kv.Value;
                    vars = redacted;
                }
                return JsonSerializer.Serialize(vars);

            default:
                throw new ArgumentException($"Unknown action '{action}'; expected get|set|list");
        }
    }

    [McpServerTool(Title = "Power action", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description("Execute a system power action. action: shutdown|reboot|logoff|lock|sleep|hibernate. Requires confirm:true.")]
    [DesktopAction]
    public async Task<string> PowerAction(
        [Description("Power action: shutdown, reboot, logoff, lock, sleep, hibernate")] string action,
        [Description("Must be true to confirm the power action")] bool confirm = false,
        CancellationToken ct = default)
    {
        if (!confirm)
            throw new ArgumentException("'confirm: true' is required for power actions");
        Services.PowerService.CheckAction(action);

        // After the refusals: an unconfirmed or unknown call is refused at once, not after waiting for the desktop.
        using var lease = await _desk.AcquireAsync("power_action", ct);
        await _power.ExecuteAsync(action, ct);
        return $"power action '{action}' executed";
    }
}
