using Microsoft.Win32;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Startup;

/// <summary>Which registry view a COM registration is read from.</summary>
internal enum ComView { View64, View32 }

/// <summary>
/// The registry reads <see cref="ComHandlerResolver"/> needs, so every case is unit-testable without
/// touching the real registry.
/// </summary>
internal interface IComRegistry
{
    /// <summary>
    /// Default value of <c>&lt;root&gt;\&lt;subKey&gt;</c> in the given view; null when the key or value
    /// is absent. root is "HKLM\SOFTWARE\Classes", "HKU\&lt;sid&gt;_Classes" or "HKU\&lt;sid&gt;\Software\Classes".
    /// </summary>
    string? ReadDefault(string root, string subKey, ComView view);

    /// <summary>Is that hive/key present (loaded).</summary>
    bool RootExists(string root);

    /// <summary>SIDs having <c>HKU\&lt;sid&gt;_Classes</c>.</summary>
    IReadOnlyList<string> LoadedUserClassesSids();

    /// <summary>Absent (not loaded), Readable, or loaded but this process may not open it.</summary>
    ComRootState RootState(string root) => RootExists(root) ? ComRootState.Readable : ComRootState.Absent;

    /// <summary>A named value of <c>&lt;root&gt;\&lt;subKey&gt;</c>, raw (unexpanded); null when absent.</summary>
    string? ReadNamed(string root, string subKey, string name, ComView view) => null;

    /// <summary>Whether <c>&lt;root&gt;\&lt;subKey&gt;</c> exists.</summary>
    bool KeyExists(string root, string subKey, ComView view) => false;
}

/// <summary>Whether a classes root can be consulted.</summary>
internal enum ComRootState { Absent, Readable, Unreadable }

/// <summary>Existence and catalog-aware signature of one candidate file.</summary>
internal sealed record ComInspection(bool Exists, bool Trusted, string? Signer);

/// <summary>
/// The resolved handler: <paramref name="ActionPath"/> is the effective path when certain, the machine
/// path (for information) when not, null when unresolved. <paramref name="Effective"/> is the
/// inspection of the effective path, present only when the resolution is certain.
/// </summary>
internal sealed record ComHandlerResult(string? ActionPath, ComResolution Resolution, ComInspection? Effective);

/// <summary>
/// P7 SR-1 (P7-A): resolves a COM-handler task's CLSID in the task's own context. COM resolves a CLSID
/// through the activating process's merged HKEY_CLASSES_ROOT, where a per-user registration overrides
/// the machine one (the COM-hijacking persistence technique), so the principal's own classes are read
/// first, then HKLM. The MCP server's own HKCU is never read: its user is not the task's principal.
/// P7-X1 (does an elevated host honour a per-user registration; does the 64-bit task host activate a
/// 32-bit-only LocalServer32) was not run, so both cases are reported uncertain, with no trust verdict.
/// </summary>
internal sealed class ComHandlerResolver
{
    internal const string MachineRoot = @"HKLM\SOFTWARE\Classes";

    private const string ProfileNotLoaded = "profile not loaded";
    private const string ProfileUnreadable = "profile could not be read";
    private const string LoadedProfileUnreadable = "a loaded profile could not be read";
    private const string NoSid = "principal could not be resolved to a SID";
    private const string ElevatedUnknown = "elevated task; whether a per-user registration applies is not established";
    private const string Local32Unknown = "32-bit-only local server; activation by the 64-bit task host is not established";
    private const string Inproc32Only = "32-bit-only in-process server";
    private const string GroupOverride = "per-user override in a loaded profile";
    private const string NotRegistered = "CLSID not registered";
    private const string PerUserVariable = "path uses a per-user environment variable";
    private const string RelativePath = "relative handler path";
    private const string HostBinary = "host binary; the code it loads is not verified";

    /// <summary>The reasons under which a per-user override could not be looked for at all.</summary>
    internal static readonly string[] OverrideNotChecked = [ProfileNotLoaded, ProfileUnreadable, NoSid, LoadedProfileUnreadable];

    // Variables that mean the same thing for every account; anything else (LOCALAPPDATA, APPDATA,
    // USERPROFILE, TEMP, ...) would be expanded in this server's context, not the principal's.
    private static readonly HashSet<string> MachineVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "ProgramData",
    };

    // Signed hosts that load code named elsewhere (an assembly CodeBase, a scriptlet URL, a DLL on
    // rundll32's command line): their own signature says nothing about what runs.
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase) { "mscoree.dll", "scrobj.dll", "rundll32.exe" };

    private readonly IComRegistry _registry;
    private readonly Func<string, ComInspection> _inspect;

    public ComHandlerResolver(IComRegistry registry, Func<string, ComInspection> inspect)
    {
        _registry = registry;
        _inspect = inspect;
    }

    /// <summary>
    /// One root's registration for the class. Problem, when set, is why it cannot be taken as the
    /// effective handler with a verdict (and, for a per-user variable or relative path, why its
    /// file is not inspected at all).
    /// </summary>
    private sealed record Registration(string? Path, string View, string? Problem)
    {
        public bool Inspectable => Path is not null && Problem is not (PerUserVariable or RelativePath or Inproc32Only);
    }

    public ComHandlerResult Resolve(string classId, string? principalSid, bool principalIsGroup, bool runsElevated)
    {
        // The 64-bit task host sees the merged 64-bit view: the principal's registrations, then the
        // machine's. A WOW6432Node-only registration is not in that view, so the 32-bit rules apply only
        // when neither has a 64-bit registration. The principal's classes are read first.
        Registration? Machine64() => Lookup(MachineRoot, classId, ComView.View64);
        Registration? MachineAny() => Machine64() ?? Lookup(MachineRoot, classId, ComView.View32);

        if (principalIsGroup)
            return ResolveGroup(classId, MachineAny);

        if (principalSid is null)
            return Uncertain(MachineAny(), NoSid, overrides: []);

        string userRoot = ClassesRoot(principalSid);
        switch (_registry.RootState(userRoot))
        {
            case ComRootState.Absent: return Uncertain(MachineAny(), ProfileNotLoaded, overrides: []);
            case ComRootState.Unreadable: return Uncertain(MachineAny(), ProfileUnreadable, overrides: []);
        }

        // TreatAs / AutoTreatAs: COM activates the other class instead (T1546.015); not followed.
        if (Redirect(userRoot, classId) is { } userRedirect)
            return Uncertain(MachineAny(), userRedirect, overrides: []);

        var user = Lookup(userRoot, classId, ComView.View64);
        if (user is not null)
        {
            if (runsElevated)
                return Uncertain(MachineAny(), ElevatedUnknown, overrides: [("user", principalSid, user)]);
            return Decide("user", principalSid, user, MachineAny);
        }
        if (Redirect(MachineRoot, classId) is { } machineRedirect)
            return Uncertain(MachineAny(), machineRedirect, overrides: []);
        if (Machine64() is { } machine) return Decide("machine", null, machine, () => null);

        if (Lookup(userRoot, classId, ComView.View32) is { } user32) return Decide("user", principalSid, user32, MachineAny);
        var machine32 = Lookup(MachineRoot, classId, ComView.View32);
        return machine32 is null ? Unregistered(classId, null, userRoot) : Decide("machine", null, machine32, () => null);
    }

    private ComHandlerResult ResolveGroup(string classId, Func<Registration?> machineAny)
    {
        // A group principal runs as whoever is logged on: check the machine registration and every
        // loaded user classes hive. A loaded hive this process cannot read leaves the result uncertain;
        // a hive that is not loaded cannot be checked at all (the [Description] says so).
        var overrides = new List<(string Source, string? Sid, Registration Reg)>();
        string? redirect = null;
        int checkedProfiles = 0, unreadable = 0;
        var readableRoots = new List<string>();
        foreach (var sid in _registry.LoadedUserClassesSids())
        {
            string root = $@"HKU\{sid}_Classes";
            switch (_registry.RootState(root))
            {
                case ComRootState.Absent: continue;
                case ComRootState.Unreadable: unreadable++; continue;
            }
            checkedProfiles++;
            readableRoots.Add(root);
            redirect ??= Redirect(root, classId);
            if (Lookup(root, classId, ComView.View64) is { } reg) overrides.Add(("user", sid, reg));
        }
        if (redirect is not null) return Uncertain(machineAny(), redirect, overrides, checkedProfiles);
        if (overrides.Count > 0) return Uncertain(machineAny(), GroupOverride, overrides, checkedProfiles);
        if (unreadable > 0) return Uncertain(machineAny(), LoadedProfileUnreadable, [], checkedProfiles);
        if (Redirect(MachineRoot, classId) is { } machineRedirect) return Uncertain(machineAny(), machineRedirect, [], checkedProfiles);
        var machine = machineAny();
        return machine is null ? Unregistered(classId, checkedProfiles, readableRoots.ToArray()) : Decide("machine", null, machine, () => null, checkedProfiles);
    }

    /// <summary>The effective registration is known: inspect it, unless it cannot run, load or be judged.</summary>
    private ComHandlerResult Decide(string source, string? sid, Registration reg, Func<Registration?> machineAny, int? checkedProfiles = null)
    {
        if (reg.Problem == Inproc32Only)
            return new ComHandlerResult(null, new ComResolution("unresolved", reg.View, true, Inproc32Only, [], null, checkedProfiles), null);
        if (reg.Problem is not null)
            return source == "machine"
                ? Uncertain(reg, reg.Problem, [], checkedProfiles)
                : Uncertain(machineAny(), reg.Problem, [(source, sid, reg)], checkedProfiles);
        if (Hosts.Contains(Path.GetFileName(reg.Path!)))
            return source == "machine"
                ? Uncertain(reg, HostBinary, [], checkedProfiles)
                : Uncertain(machineAny(), HostBinary, [(source, sid, reg)], checkedProfiles);

        var inspection = _inspect(reg.Path!);
        var candidate = new ComCandidate(source, sid, reg.Path!, null, null, null);
        return new ComHandlerResult(reg.Path, new ComResolution(source, reg.View, true, null, [candidate], null, checkedProfiles), inspection);
    }

    /// <summary>
    /// No trust verdict: every candidate whose file can be located is inspected internally, and its
    /// verdict appears only in Candidates / MachineCandidate. ActionPath carries the machine path for
    /// information.
    /// </summary>
    private ComHandlerResult Uncertain(Registration? machine, string reason,
        IReadOnlyList<(string Source, string? Sid, Registration Reg)> overrides, int? checkedProfiles = null)
    {
        var candidates = new List<ComCandidate>();
        foreach (var (source, sid, reg) in overrides)
            if (reg.Path is not null) candidates.Add(Candidate(source, sid, reg));

        ComCandidate? machineCandidate = null;
        if (machine?.Path is not null && machine.Problem != Inproc32Only)
        {
            machineCandidate = Candidate("machine", null, machine);
            candidates.Add(machineCandidate);
        }

        if (candidates.Count == 0)
            return new ComHandlerResult(null,
                new ComResolution("unresolved", machine?.View, false, reason, [], null, checkedProfiles), null);

        // A machine registration that is itself 32-bit-only local says so in its reason.
        string effectiveReason = machine?.Problem == Local32Unknown && overrides.Count == 0 ? Local32Unknown : reason;
        return new ComHandlerResult(machineCandidate?.Path,
            new ComResolution(machineCandidate is null ? "user" : "machine", machine?.View ?? overrides[0].Reg.View, false,
                effectiveReason, candidates.ToArray(), machineCandidate, checkedProfiles),
            null);
    }

    private ComCandidate Candidate(string source, string? sid, Registration reg)
    {
        if (!reg.Inspectable) return new ComCandidate(source, sid, reg.Path!, null, null, null);
        var i = _inspect(reg.Path!);
        return new ComCandidate(source, sid, reg.Path!, i.Exists, i.Trusted, i.Signer);
    }

    /// <summary>
    /// No server registration anywhere: a class hosted by an AppID (a service or surrogate) or a
    /// packaged COM class is real but not resolvable here (uncertain); otherwise it is not registered.
    /// </summary>
    private ComHandlerResult Unregistered(string classId, int? checkedProfiles, params string[] principalRoots)
    {
        // COM activates through the merged view, so an AppID in a principal's classes also hosts it.
        string clsidKey = $@"CLSID\{classId}";
        string? appId = principalRoots.Append(MachineRoot)
            .Select(root => _registry.ReadNamed(root, clsidKey, "AppID", ComView.View64))
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));
        if (appId is not null)
            return new(null, new ComResolution("unresolved", null, false, $"hosted by AppID {appId}", [], null, checkedProfiles), null);
        if (_registry.KeyExists(MachineRoot, $@"PackagedCom\ClassIndex\{classId}", ComView.View64))
            return new(null, new ComResolution("unresolved", null, false, "packaged COM class", [], null, checkedProfiles), null);
        return new(null, new ComResolution("unresolved", null, true, NotRegistered, [], null, checkedProfiles), null);
    }

    private string? Redirect(string root, string classId)
    {
        string clsidKey = $@"CLSID\{classId}";
        if (_registry.ReadDefault(root, $@"{clsidKey}\TreatAs", ComView.View64) is { Length: > 0 } treatAs)
            return $"TreatAs redirection to {treatAs}";
        if (_registry.ReadDefault(root, $@"{clsidKey}\AutoTreatAs", ComView.View64) is { Length: > 0 } auto)
            return $"AutoTreatAs redirection to {auto}";
        return null;
    }

    /// <summary>
    /// The registration in one root and view: InprocServer32, then LocalServer32. In the 32-bit view
    /// an InprocServer32 cannot load in the 64-bit host (unresolved), and a LocalServer32 is kept with
    /// its path but marked unestablished. Null when the class is not registered there.
    /// </summary>
    private Registration? Lookup(string root, string classId, ComView view)
    {
        string inproc = $@"CLSID\{classId}\InprocServer32", local = $@"CLSID\{classId}\LocalServer32";
        string label = view == ComView.View64 ? "64-bit" : "32-bit";
        if (Parse(_registry.ReadDefault(root, inproc, view), view, commandLine: false) is { } dll)
            return new(dll.Path, label, view == ComView.View32 ? Inproc32Only : dll.Problem);
        if (Parse(_registry.ReadDefault(root, local, view), view, commandLine: true) is { } exe)
            return new(exe.Path, label, exe.Problem ?? (view == ComView.View32 ? Local32Unknown : null));
        return null;
    }

    /// <summary>
    /// A raw (unexpanded) registry value as a file path. Only machine-wide variables are expanded; a
    /// per-user one would be expanded for this server's user, not the principal's. A bare file name is
    /// what LoadLibrary finds in the system directory; anything else not fully qualified is never
    /// resolved against this process's working directory.
    /// </summary>
    private static (string Path, string? Problem)? Parse(string? raw, ComView view, bool commandLine)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim();
        if (UsesPerUserVariable(value))
        {
            string shown = commandLine ? ExeToken(value) ?? value : value.Trim('"').Trim();
            return shown.Length == 0 ? null : (shown, PerUserVariable);
        }
        string expanded = Environment.ExpandEnvironmentVariables(value);
        string? path = commandLine ? ExeToken(expanded) : expanded.Trim('"').Trim();
        if (string.IsNullOrEmpty(path)) return null;
        if (Path.IsPathFullyQualified(path)) return (path, null);

        if (path.IndexOfAny(['\\', '/', ':']) < 0)
        {
            string system = Environment.GetFolderPath(view == ComView.View64 ? Environment.SpecialFolder.System : Environment.SpecialFolder.SystemX86);
            string candidate = System.IO.Path.Combine(system, path);
            if (File.Exists(candidate)) return (candidate, null);
        }
        return (path, RelativePath);
    }

    // The executable of a LocalServer32 command line, as CommandTarget.ResolveExe cuts it, but on an
    // already-expanded (or deliberately unexpanded) value.
    private static string? ExeToken(string cmd)
    {
        cmd = cmd.Trim();
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            string quoted = end >= 1 ? cmd[1..end] : cmd[1..];
            return quoted.Length == 0 ? null : quoted;
        }
        int exe = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe >= 0) return cmd[..(exe + 4)];
        int space = cmd.IndexOf(' ');
        return space < 0 ? cmd : cmd[..space];
    }

    private static bool UsesPerUserVariable(string value)
    {
        int i = 0;
        while ((i = value.IndexOf('%', i)) >= 0)
        {
            int end = value.IndexOf('%', i + 1);
            if (end < 0) return false;
            string name = value[(i + 1)..end];
            if (name.Length > 0 && !MachineVariables.Contains(name)) return true;
            i = end + 1;
        }
        return false;
    }

    /// <summary>
    /// A user principal's classes: HKU\&lt;sid&gt;_Classes, except the service accounts, whose classes
    /// are HKU\&lt;sid&gt;\Software\Classes (they have no separate _Classes hive).
    /// </summary>
    private static string ClassesRoot(string sid) =>
        sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20" ? $@"HKU\{sid}\Software\Classes" : $@"HKU\{sid}_Classes";
}

/// <summary>The real registry behind <see cref="IComRegistry"/>: HKLM and HKEY_USERS only, never HKCU.</summary>
internal sealed class RegistryComReader : IComRegistry
{
    // Raw values: a REG_EXPAND_SZ is expanded by the resolver (machine-wide variables only), never
    // with this server's environment by the registry API.
    public string? ReadDefault(string root, string subKey, ComView view) => ReadNamed(root, subKey, null, view);

    public string? ReadNamed(string root, string subKey, string? name, ComView view)
    {
        try
        {
            using var key = Open(root, view);
            using var sub = key?.OpenSubKey(subKey);
            return sub?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public bool KeyExists(string root, string subKey, ComView view)
    {
        try
        {
            using var key = Open(root, view);
            using var sub = key?.OpenSubKey(subKey);
            return sub is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public bool RootExists(string root) => RootState(root) == ComRootState.Readable;

    public ComRootState RootState(string root)
    {
        try
        {
            using var key = Open(root, ComView.View64);
            return key is null ? ComRootState.Absent : ComRootState.Readable;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return ComRootState.Unreadable;
        }
    }

    public IReadOnlyList<string> LoadedUserClassesSids()
    {
        try
        {
            using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
            return users.GetSubKeyNames()
                .Where(n => n.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                .Select(n => n[..^"_Classes".Length])
                .ToArray();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    private static RegistryKey? Open(string root, ComView view)
    {
        var rv = view == ComView.View32 ? RegistryView.Registry32 : RegistryView.Registry64;
        int slash = root.IndexOf('\\');
        string hive = slash < 0 ? root : root[..slash];
        string path = slash < 0 ? "" : root[(slash + 1)..];
        var baseHive = hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase) ? RegistryHive.LocalMachine
            : hive.Equals("HKU", StringComparison.OrdinalIgnoreCase) ? RegistryHive.Users
            : throw new ArgumentException($"COM roots are HKLM or HKU only, not '{hive}'.", nameof(root));
        using var b = RegistryKey.OpenBaseKey(baseHive, rv);
        return path.Length == 0 ? b.OpenSubKey("") : b.OpenSubKey(path);
    }
}