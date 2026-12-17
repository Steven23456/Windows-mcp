using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Startup;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 SR-1: an in-memory <see cref="IComRegistry"/> that records every root, subkey and value it is
/// asked about, so a test can prove which hives the resolver read (and which it never touched). A root
/// that is not present reads as absent, the way an unloaded hive does; an unreadable root is listed
/// but every read of it yields nothing. Values are stored and returned raw (unexpanded), as the real
/// reader returns them (DoNotExpandEnvironmentNames).
/// <para>
/// Registry layout, as Windows stores it: <c>TreatAs</c> and <c>AutoTreatAs</c> are SUBKEYS of
/// <c>CLSID\{X}</c> whose default value is the target CLSID (<see cref="TreatAs"/>); <c>AppID</c> is a
/// named value on <c>CLSID\{X}</c> (<see cref="Named"/>).
/// </para>
/// </summary>
internal sealed class FakeComRegistry : IComRegistry
{
    public const string Machine = @"HKLM\SOFTWARE\Classes";

    public static string UserRoot(string sid) => $@"HKU\{sid}_Classes";
    public static string ServiceRoot(string sid) => $@"HKU\{sid}\Software\Classes";
    public static string Clsid(string id) => $@"CLSID\{id}";
    public static string Inproc(string id) => $@"CLSID\{id}\InprocServer32";
    public static string Local(string id) => $@"CLSID\{id}\LocalServer32";
    public static string PackagedClass(string id) => $@"PackagedCom\ClassIndex\{id}";

    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _named = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _roots = new(StringComparer.OrdinalIgnoreCase) { Machine };
    private readonly HashSet<string> _unreadable = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _loaded = new();

    /// <summary>Every <see cref="ReadDefault"/> call, in order.</summary>
    public List<(string Root, string SubKey, ComView View)> Reads { get; } = new();

    /// <summary>Every <see cref="ReadNamed"/> call, in order.</summary>
    public List<(string Root, string SubKey, string Name, ComView View)> NamedReads { get; } = new();

    /// <summary>Every <see cref="KeyExists"/> call, in order.</summary>
    public List<(string Root, string SubKey, ComView View)> KeyChecks { get; } = new();

    /// <summary>Every <see cref="RootExists"/> / <see cref="RootState"/> call, in order.</summary>
    public List<string> RootChecks { get; } = new();

    /// <summary>Every root the resolver asked about, by any call.</summary>
    public IEnumerable<string> TouchedRoots =>
        Reads.Select(r => r.Root).Concat(NamedReads.Select(r => r.Root)).Concat(KeyChecks.Select(r => r.Root)).Concat(RootChecks);

    private static string Key(string root, string subKey, ComView view) => $"{root}|{subKey}|{view}";

    /// <summary>Registers a default value (and marks its root present).</summary>
    public FakeComRegistry Set(string root, string subKey, string value, ComView view = ComView.View64)
    {
        _values[Key(root, subKey, view)] = value;
        _roots.Add(root);
        return this;
    }

    /// <summary>Registers a named value on a key (and marks its root present).</summary>
    public FakeComRegistry Named(string root, string subKey, string name, string value, ComView view = ComView.View64)
    {
        _named[Key(root, subKey, view) + "|" + name] = value;
        _roots.Add(root);
        return this;
    }

    /// <summary>Marks a key present with no values.</summary>
    public FakeComRegistry KeyPresent(string root, string subKey, ComView view = ComView.View64)
    {
        _keys.Add(Key(root, subKey, view));
        _roots.Add(root);
        return this;
    }

    /// <summary>
    /// <c>CLSID\{id}\TreatAs</c> (or <c>AutoTreatAs</c>) with default value <paramref name="target"/>: a
    /// subkey, as Windows stores it, not a named value of <c>CLSID\{id}</c>.
    /// </summary>
    public FakeComRegistry TreatAs(string root, string id, string target, bool auto = false) =>
        Set(root, $@"CLSID\{id}\{(auto ? "AutoTreatAs" : "TreatAs")}", target);

    /// <summary>Marks a root present (a loaded hive) with no registrations.</summary>
    public FakeComRegistry Root(string root)
    {
        _roots.Add(root);
        return this;
    }

    /// <summary>A root that exists (loaded) but cannot be opened by this process.</summary>
    public FakeComRegistry UnreadableRoot(string root)
    {
        _roots.Add(root);
        _unreadable.Add(root);
        return this;
    }

    /// <summary>A user whose <c>HKU\&lt;sid&gt;_Classes</c> hive is loaded (listed by LoadedUserClassesSids).</summary>
    public FakeComRegistry LoadedUser(string sid)
    {
        _loaded.Add(sid);
        _roots.Add(UserRoot(sid));
        return this;
    }

    /// <summary>A SID listed by LoadedUserClassesSids whose hive has gone (unloaded between the two reads).</summary>
    public FakeComRegistry ListedButAbsent(string sid)
    {
        _loaded.Add(sid);
        return this;
    }

    /// <summary>
    /// A user whose classes hive is listed under HKU (loaded) but cannot be opened by this process:
    /// another user's hive to a non-elevated server. RootState is Unreadable and every read is null.
    /// </summary>
    public FakeComRegistry LoadedButUnreadable(string sid)
    {
        _loaded.Add(sid);
        return UnreadableRoot(UserRoot(sid));
    }

    private bool Readable(string root) => _roots.Contains(root) && !_unreadable.Contains(root);

    public string? ReadDefault(string root, string subKey, ComView view)
    {
        Reads.Add((root, subKey, view));
        if (!Readable(root)) return null;
        return _values.TryGetValue(Key(root, subKey, view), out var v) ? v : null;
    }

    public string? ReadNamed(string root, string subKey, string name, ComView view)
    {
        NamedReads.Add((root, subKey, name, view));
        if (!Readable(root)) return null;
        return _named.TryGetValue(Key(root, subKey, view) + "|" + name, out var v) ? v : null;
    }

    /// <summary>True for a key marked with <see cref="KeyPresent"/>, or one that holds (or is an ancestor of) a value set here.</summary>
    public bool KeyExists(string root, string subKey, ComView view)
    {
        KeyChecks.Add((root, subKey, view));
        if (!Readable(root)) return false;
        bool Match(string x)
        {
            var parts = x.Split('|');   // root | subKey | view [| name]
            return parts[0].Equals(root, StringComparison.OrdinalIgnoreCase)
                && parts[2] == view.ToString()
                && (parts[1].Equals(subKey, StringComparison.OrdinalIgnoreCase)
                    || parts[1].StartsWith(subKey + "\\", StringComparison.OrdinalIgnoreCase));
        }
        return _keys.Concat(_values.Keys).Concat(_named.Keys).Any(Match);
    }

    public bool RootExists(string root)
    {
        RootChecks.Add(root);
        return Readable(root);
    }

    public ComRootState RootState(string root)
    {
        RootChecks.Add(root);
        return _unreadable.Contains(root) ? ComRootState.Unreadable
            : _roots.Contains(root) ? ComRootState.Readable
            : ComRootState.Absent;
    }

    public IReadOnlyList<string> LoadedUserClassesSids() => _loaded;
}

/// <summary>A fake existence + signature check: a per-path verdict, every call recorded.</summary>
internal sealed class FakeComInspector
{
    private readonly Dictionary<string, ComInspection> _map = new(StringComparer.OrdinalIgnoreCase);

    public static readonly ComInspection TrustedMs = new(true, true, "Microsoft Windows");
    public static readonly ComInspection Untrusted = new(true, false, null);
    public static readonly ComInspection Missing = new(false, false, null);

    public List<string> Calls { get; } = new();

    /// <summary>The verdict for any path not given one: present and Microsoft-signed.</summary>
    public ComInspection Default { get; set; } = TrustedMs;

    public FakeComInspector With(string path, ComInspection verdict)
    {
        _map[path] = verdict;
        return this;
    }

    public ComInspection Inspect(string path)
    {
        Calls.Add(path);
        return _map.TryGetValue(path, out var v) ? v : Default;
    }
}

/// <summary>Shared ids, SIDs and paths for the P7 COM-handler rows.</summary>
internal static class P7Com
{
    public const string Id = "{0E2D5A8D-7A11-4F2B-9C1A-00C0DE00F7A1}";
    public const string UserSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    public const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-2002";
    public const string SidA = "S-1-5-21-1111111111-2222222222-3333333333-3003";
    public const string SidB = "S-1-5-21-1111111111-2222222222-3333333333-4004";
    public const string UsersGroup = "S-1-5-32-545";

    public const string MachineDllRaw = @"%SystemRoot%\System32\wmcp-p7-good.dll";
    public static string MachineDll => Environment.ExpandEnvironmentVariables(MachineDllRaw);
    public const string EvilDll = @"C:\Users\x\AppData\evil.dll";

    public static string Win => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    /// <summary>The server's own user: the resolver must never read its classes.</summary>
    public static string ServerSid => System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;

    public static ScheduledTaskDetailDto ComTaskDto(
        string? principalSid = UserSid, bool isGroup = false, bool elevated = false,
        string path = @"\P7\ComTask", string id = Id) =>
        new(path.TrimStart('\\'), path, "Ready", null, null, new[] { "Logon" },
            ActionKind: "comHandler", ComClassId: id, ComData: null,
            PrincipalSid: principalSid, PrincipalIsGroup: isGroup, RunsElevated: elevated);

    /// <summary>
    /// A <see cref="StartupReportService"/> whose only non-empty source is the given task list, built
    /// through the P7 internal constructor with the given resolver.
    /// </summary>
    public static Task<StartupReportDto> ReportAsync(ComHandlerResolver resolver, params ScheduledTaskDetailDto[] tasks)
    {
        var process = new Mock<IProcessService>();
        var registry = new Mock<IRegistryService>();
        var services = new Mock<IServiceControlService>();
        var scheduler = new Mock<ITaskSchedulerService>();
        var fs = new Mock<IFileSystemService>();
        var lsp = new Mock<ILspEnumerator>();
        var auth = new Mock<IAuthenticodeInspector>();
        var shortcuts = new Mock<IShortcutResolver>();

        process.Setup(x => x.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ProcessDto>());
        registry.Setup(x => x.EnumerateValuesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegistryValueDto>());
        registry.Setup(x => x.EnumerateSubKeysAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());
        registry.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryValueDto("p", "ImagePath", null, "String"));
        services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceDto>());
        services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceDto>());
        scheduler.Setup(x => x.ListDetailedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(tasks);
        fs.Setup(x => x.ReadTextAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("");
        fs.Setup(x => x.ListAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FileListing(Array.Empty<FileEntry>(), false, int.MaxValue));
        lsp.Setup(x => x.Enumerate()).Returns(Array.Empty<LspProviderDto>());
        auth.Setup(x => x.Inspect(It.IsAny<string?>())).Returns(new AuthenticodeInfo(false, null));
        shortcuts.Setup(x => x.ResolveTarget(It.IsAny<string>())).Returns<string>(p => p);

        var svc = new StartupReportService(
            process.Object, registry.Object, services.Object, scheduler.Object,
            fs.Object, lsp.Object, auth.Object, shortcuts.Object, resolver);
        return svc.BuildAsync();
    }
}
