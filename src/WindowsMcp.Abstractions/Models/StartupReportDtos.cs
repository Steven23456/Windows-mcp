namespace WindowsMcp.Abstractions.Models;

/// <summary>Aggregated boot/persistence report (the HiJackThis-style snapshot).</summary>
public record StartupReportDto(
    StartupHeader Header,
    ProcessEntry[] Processes,
    RunEntry[] RunEntries,
    StartupFolderEntry[] StartupFolders,
    StartupTaskEntry[] ScheduledTasks,
    StartupServiceEntry[] Services,
    HostsEntry[] Hosts,
    DnsEntry[] Dns,
    LspProviderEntry[] Lsp,
    ShellExtensionEntry[] ShellExtensions,
    ControlPanelAppletEntry[] ControlPanelApplets,
    AccessibilityToolEntry[] AccessibilityTools,
    IfeoEntry[] ImageFileExecutionOptions,
    WinlogonHookEntry[] WinlogonHooks,
    AppInitDllEntry[] AppInitDlls,
    ActiveSetupEntry[] ActiveSetup,
    BrowserProxyEntry[] BrowserProxy,
    TrustedZoneEntry[] TrustedZone,
    string[] Errors)
{
    /// <summary>
    /// P5 SVC-4: Boot, System, Automatic and Unknown kernel / file-system drivers. Additive: an
    /// init-only member with an empty default, so existing constructions and the JSON keys already
    /// served are unchanged.
    /// </summary>
    public StartupDriverEntry[] Drivers { get; init; } = [];
}

public record StartupHeader(
    string Machine, string OsVersion, bool Elevated, DateTime TimestampUtc,
    string BootMode, string User, string? DefaultBrowser);

public record ProcessEntry(int Pid, string Name, string? Path, long MemoryMb, bool Trusted, string? Signer);

/// <summary>A Run/RunOnce value, with its effective enabled state (StartupApproved-decoded).</summary>
public record RunEntry(
    string Hive, string KeyPath, string Name, string Command,
    bool Enabled, bool TargetExists, bool Trusted, string? Signer);

public record StartupFolderEntry(
    string Scope, string FileName, string Target,
    bool Enabled, bool TargetExists, bool Trusted, string? Signer);

public record StartupTaskEntry(
    string Path, string State, string? ActionPath, string? ActionArguments,
    string[] Triggers, bool TargetExists, bool Trusted, string? Signer);

public record StartupServiceEntry(
    string Name, string DisplayName, string Status, string StartType,
    string? BinaryPath, bool Trusted, string? Signer);

/// <summary>
/// P5 SVC-4: a kernel or file-system driver that loads at boot / system start / automatically (or
/// whose start type is unreadable). <see cref="ImagePath"/> is the normalized absolute image path
/// (<c>\SystemRoot\</c>, root-less <c>System32\drivers\…</c>, <c>\??\</c> and quotes resolved), or
/// null when the driver's Services key could not be read. ImageUnreadable: the image path resolved but Windows refused to
/// let this process look at it (so neither its existence nor its signature is known).
/// </summary>
public record StartupDriverEntry(
    string Name, string DisplayName, string Status, string StartType,
    string? ImagePath, bool TargetExists, bool Trusted, string? Signer, bool ImageUnreadable = false);

public record HostsEntry(string Ip, string Host);

/// <summary>A configured DNS server on an active network adapter (rogue-DNS check).</summary>
public record DnsEntry(string Adapter, string Server);

public record LspProviderEntry(
    int CatalogEntryId, string ProtocolName, string? ProviderPath, bool Trusted, string? Signer);

public record ShellExtensionEntry(
    string Category, string Clsid, string? Dll, bool Trusted, string? Signer);

/// <summary>
/// A Control Panel applet (.cpl) — a rogue-applet persistence vector. <see cref="Source"/> is
/// the registry hive it was registered under (HKLM/HKCU) or the directory it was found in
/// (System32/SysWOW64) for filesystem-discovered applets.
/// </summary>
public record ControlPanelAppletEntry(
    string Source, string Name, string Path, bool TargetExists, bool Trusted, string? Signer);

/// <summary>An Accessibility Technology "StartExe" hook (utilman/AT-style hijack vector).</summary>
public record AccessibilityToolEntry(
    string Name, string? StartExe, bool TargetExists, bool Trusted, string? Signer);

/// <summary>An Image File Execution Options hook (Debugger / GlobalFlag / VerifierDlls).</summary>
public record IfeoEntry(string Image, string Kind, string Value, bool TargetExists, bool Trusted, string? Signer);

/// <summary>A Winlogon hook value (Shell / Userinit / Taskman / Notify).</summary>
public record WinlogonHookEntry(string Name, string Value, bool TargetExists, bool Trusted, string? Signer);

/// <summary>An AppInit_DLLs injection entry (per architecture view).</summary>
public record AppInitDllEntry(string Scope, string Dll, bool Enabled, bool TargetExists, bool Trusted, string? Signer);

/// <summary>An Active Setup "Installed Components" StubPath that runs once per user at logon.</summary>
public record ActiveSetupEntry(string Hive, string Component, string StubPath, bool TargetExists, bool Trusted, string? Signer);

/// <summary>Per-hive browser proxy configuration (proxy/PAC hijack check).</summary>
public record BrowserProxyEntry(string Hive, bool ProxyEnable, string? ProxyServer, string? AutoConfigUrl);

/// <summary>A site/domain mapped into a non-default IE/Edge security zone (e.g. Trusted, Local).</summary>
public record TrustedZoneEntry(string Hive, string Domain, string Zone);
