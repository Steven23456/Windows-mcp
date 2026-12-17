using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Startup;

/// <summary>P7 SR-2: the tier of a flagged startup entry. Lower value = more urgent.</summary>
internal enum Severity { High, Medium, Low }

/// <summary>
/// The folder roots the tier rules test against, passed in so the rules do not depend on the host.
/// </summary>
internal sealed record KnownFolders(string SystemRoot, string[] ProgramFiles)
{
    /// <summary>The host's Windows folder and both Program Files roots (x86 when there is one).</summary>
    public static KnownFolders Current { get; } = new(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
}

/// <summary>
/// P7 SR-2: collects the summary's flagged entries (the same lines, in the same order, as before P7)
/// and ranks each one. High: unsigned code that runs at boot or logon from a user-writable place, any
/// untrusted driver, an untrusted IFEO Debugger / Winlogon / AppInit entry. Medium: untrusted under
/// Windows or Program Files, or missing outside Windows. Low: missing under Windows, unreadable, or an
/// unverified COM handler.
/// </summary>
internal static class StartupFlags
{
    public static Severity Classify(FlaggedEntry e, KnownFolders f)
    {
        switch (e.Tag)
        {
            case "UNREADABLE":
            case "UNVERIFIED":
                return Severity.Low;
            case "MISSING":
                return InWindows(e.Path, f) ? Severity.Low : Severity.Medium;
        }
        // UNTRUSTED: the target exists and is not signed by a trusted publisher.
        if (e.Kind is "driver" or "winlogon" or "appinit") return Severity.High;
        if (e.Kind == "ifeo" && e.Line.Contains(" [Debugger] ", StringComparison.Ordinal)) return Severity.High;
        return InWindows(e.Path, f) || f.ProgramFiles.Any(pf => Under(e.Path, pf)) ? Severity.Medium : Severity.High;
    }

    // Folders under Windows that a standard user can create files in: as user-writable as anywhere.
    private static readonly string[] UserWritableUnderWindows =
    [
        "Temp", "Tasks", "tracing", @"System32\Tasks", @"System32\spool\drivers\color", @"SysWOW64\Tasks",
    ];

    /// <summary>Under the Windows folder and not in one of its user-writable folders.</summary>
    private static bool InWindows(string? path, KnownFolders f) =>
        Under(path, f.SystemRoot)
        && !UserWritableUnderWindows.Any(sub => Under(path, Path.Combine(f.SystemRoot, sub)));

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="root"/> itself or inside it, compared
    /// case-insensitively; "C:\Program FilesX" is not under "C:\Program Files". A null or relative path
    /// is never under anything.
    /// </summary>
    private static bool Under(string? path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(path)) return false;
        // ".." segments are the writer's choice: C:\Windows\..\Users\x is not under Windows.
        try { path = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        var r = root.TrimEnd('\\');
        return path.Equals(r, StringComparison.OrdinalIgnoreCase)
            || (path.Length > r.Length && path.StartsWith(r, StringComparison.OrdinalIgnoreCase) && path[r.Length] == '\\');
    }

    public static FlaggedEntry[] Collect(StartupReportDto r, KnownFolders f)
    {
        var flagged = new List<FlaggedEntry>();
        void Add(string kind, string line, string tag, string? path)
        {
            // Every field in a line comes from the registry, the file system or a task definition:
            // a CR or LF in any of them must not forge a line.
            var e = new FlaggedEntry(kind, OneLine(line)!, tag, path);
            flagged.Add(e with { Severity = Classify(e, f).ToString() });
        }
        void Consider(string kind, bool trusted, bool targetExists, string line, string? path)
        {
            if (trusted && targetExists) return;
            string note = (targetExists ? "" : "MISSING ") + (trusted ? "" : "UNTRUSTED");
            Add(kind, $"{line}  [{note.Trim()}]", targetExists ? "UNTRUSTED" : "MISSING", path);
        }

        // A process whose image path could not be read (protected processes, for a non-elevated
        // server) had no file to check: unreadable, not untrusted.
        foreach (var e in r.Processes)
        {
            if (string.IsNullOrWhiteSpace(e.Path))
                Add("process", $"[process] {e.Name} (path unreadable)  [UNREADABLE]", "UNREADABLE", null);
            else
                Consider("process", e.Trusted, true, $"[process] {e.Name} {e.Path}", e.Path);
        }
        foreach (var e in r.RunEntries) Consider("run", e.Trusted, e.TargetExists, $"[run] {e.Hive} {e.Name} = {e.Command}", Exe(e.Command));
        foreach (var e in r.StartupFolders) Consider("startupFolder", e.Trusted, e.TargetExists, $"[startupFolder] {e.Scope} {e.FileName} -> {e.Target}", e.Target);
        foreach (var e in r.ScheduledTasks) CollectTask(e, f, Add, Consider);
        // A service whose ImagePath could not be read (or has none) had no binary to check: say so,
        // rather than reporting a failed signature check as UNTRUSTED.
        foreach (var e in r.Services)
        {
            if (string.IsNullOrWhiteSpace(e.BinaryPath))
                Add("service", $"[service] {e.Name} -> (ImagePath unreadable)  [UNREADABLE]", "UNREADABLE", null);
            else
                Consider("service", e.Trusted, true, $"[service] {e.Name} -> {e.BinaryPath}", Exe(e.BinaryPath));
        }
        // Drivers (P5 SVC-4): a missing image had no signature to check, so it is MISSING alone; an
        // unreadable key had no path at all. Names and paths come from the registry: a CR or LF in one
        // must not forge a line.
        foreach (var d in r.Drivers)
        {
            string name = OneLine(d.Name)!, path = OneLine(d.ImagePath) ?? "";
            if (d.ImagePath is null)
                Add("driver", $"[driver] {name} -> (ImagePath unreadable)  [UNREADABLE]", "UNREADABLE", null);
            else if (d.ImageUnreadable)
                Add("driver", $"[driver] {name} -> {path}  [UNREADABLE]", "UNREADABLE", d.ImagePath);
            else if (!d.TargetExists)
                Add("driver", $"[driver] {name} -> {path}  [MISSING]", "MISSING", d.ImagePath);
            else if (!d.Trusted)
                Add("driver", $"[driver] {name} -> {path}  [UNTRUSTED]", "UNTRUSTED", d.ImagePath);
        }
        foreach (var e in r.Lsp) Consider("lsp", e.Trusted, true, $"[lsp] #{e.CatalogEntryId} {e.ProtocolName} -> {e.ProviderPath}", e.ProviderPath);
        foreach (var e in r.ShellExtensions) Consider("shellExt", e.Trusted, true, $"[shellExt] {e.Category} {e.Clsid} -> {e.Dll}", e.Dll);
        foreach (var e in r.ControlPanelApplets) Consider("cpl", e.Trusted, e.TargetExists, $"[cpl] {e.Source} {e.Name} -> {e.Path}", e.Path);
        foreach (var e in r.AccessibilityTools) Consider("at", e.Trusted, e.TargetExists, $"[at] {e.Name} -> {e.StartExe}", Exe(e.StartExe));
        foreach (var e in r.ImageFileExecutionOptions) Consider("ifeo", e.Trusted, e.TargetExists, $"[ifeo] {e.Image} [{e.Kind}] = {e.Value}", Exe(e.Value));
        foreach (var e in r.WinlogonHooks) Consider("winlogon", e.Trusted, e.TargetExists, $"[winlogon] {e.Name} = {e.Value}", Exe(e.Value));
        foreach (var e in r.AppInitDlls) Consider("appinit", e.Trusted, e.TargetExists, $"[appinit] {e.Scope} {e.Dll}", e.Dll);
        foreach (var e in r.ActiveSetup) Consider("activeSetup", e.Trusted, e.TargetExists, $"[activeSetup] {e.Hive} {e.Component} -> {e.StubPath}", Exe(e.StubPath));
        return flagged.ToArray();
    }

    /// <summary>
    /// A task: an exec task is flagged as before. A COM-handler task (SR-1) is flagged when its
    /// resolved handler is untrusted or missing, when it could not be resolved ([UNREADABLE]), and when
    /// its effective registration is uncertain ([UNVERIFIED], no trust verdict) - unless a candidate
    /// inspected internally is itself untrusted or missing, which is evidence on its own and is flagged
    /// at that candidate's tier. A task with no action at all stays unflagged.
    /// </summary>
    private static void CollectTask(StartupTaskEntry e, KnownFolders f, Action<string, string, string, string?> add,
        Action<string, bool, bool, string, string?> consider)
    {
        var res = e.ComResolution;
        if (res is null || e.ComClassId is null)
        {
            if (!string.IsNullOrEmpty(e.ActionPath))
                consider("task", e.Trusted == true, e.TargetExists, $"[task] {e.Path} -> {e.ActionPath}", Exe(e.ActionPath));
            return;
        }

        if (e.ActionPath is null && (res.Source == "unresolved" || res.Candidates.Length == 0))
        {
            add("task", $"[task] {e.Path} -> (COM handler {e.ComClassId}: {res.Reason ?? "not resolved"})  [UNREADABLE]", "UNREADABLE", null);
            return;
        }

        if (res.Certain)
        {
            consider("task", e.Trusted == true, e.TargetExists, $"[task] {e.Path} -> {e.ActionPath}", e.ActionPath);
            return;
        }

        // Uncertain: the worst inspected candidate, if any is bad, sets the tier.
        var bad = res.Candidates
            .Where(c => c.Exists == false || c.Trusted == false)
            .Select(c => (Candidate: c, Tag: c.Exists == false ? "MISSING" : "UNTRUSTED"))
            .Select(x => (x.Candidate, x.Tag, Severity: Classify(new FlaggedEntry("task", "", x.Tag, x.Candidate.Path), f)))
            .OrderBy(x => x.Severity)
            .FirstOrDefault();
        if (bad.Candidate is not null)
        {
            string note = bad.Candidate.Source != "machine"
                ? $"per-user registration for {bad.Candidate.Sid}; {res.Reason}"
                : ComHandlerResolver.OverrideNotChecked.Contains(res.Reason)
                    ? $"{res.Reason}; a per-user override was not checked"
                    : $"{res.Reason}";
            add("task", $"[task] {e.Path} -> {bad.Candidate.Path}  [{bad.Tag}] ({note})", bad.Tag, bad.Candidate.Path);
            return;
        }
        // With no machine registration the effective path is unknown: name a candidate, or the class.
        string target = e.ActionPath ?? res.Candidates.FirstOrDefault()?.Path ?? $"(COM handler {e.ComClassId})";
        add("task", $"[task] {e.Path} -> {target}  [UNVERIFIED: {res.Reason}]", "UNVERIFIED", e.ActionPath ?? res.Candidates.FirstOrDefault()?.Path);
    }

    /// <summary>The executable of a command line: located on disk when possible, else as written.</summary>
    private static string? Exe(string? command) => CommandTarget.ResolveFullPath(command) ?? CommandTarget.ResolveExe(command);

    internal static string? OneLine(string? s) => s?.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
}