using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 SR-2: <see cref="StartupFlags.Classify"/> maps a flagged entry to exactly one tier, against
/// folder roots passed in (so the rows do not depend on the host), and
/// <see cref="StartupFlags.Collect"/> produces today's flagged lines, each with Kind, Tag, Path and
/// Severity. The plan names the tier rows StartupHelpersTests.Severity_rules / Folder_match_is_exact;
/// they live here beside the type they test.
/// </summary>
[Trait("Category", "Unit")]
public class StartupFlagsTests
{
    private static readonly KnownFolders F = new(@"C:\Windows", new[] { @"C:\Program Files", @"C:\Program Files (x86)" });

    private static FlaggedEntry E(string kind, string tag, string? path, string? line = null) =>
        new(kind, line ?? $"[{kind}] x -> {path ?? "(none)"}  [{tag}]", tag, path);

    // ---- the tier table --------------------------------------------------------------------

    [Theory]
    // High: untrusted outside SystemRoot and every Program Files root
    [InlineData("run", "UNTRUSTED", @"C:\Users\x\AppData\Roaming\evil.exe", null, "High")]
    [InlineData("task", "UNTRUSTED", @"C:\ProgramData\x\t.exe", null, "High")]
    [InlineData("run", "UNTRUSTED", null, null, "High")]                       // a null path counts as outside
    [InlineData("run", "UNTRUSTED", "bad.exe", null, "High")]                  // so does a relative one
    // High: any untrusted driver, wherever it is
    [InlineData("driver", "UNTRUSTED", @"C:\Windows\System32\drivers\x.sys", null, "High")]
    [InlineData("driver", "UNTRUSTED", @"C:\Program Files\V\x.sys", null, "High")]
    // High: an untrusted IFEO Debugger, even under Program Files
    [InlineData("ifeo", "UNTRUSTED", @"C:\Program Files\D\dbg.exe", @"[ifeo] notepad.exe [Debugger] = C:\Program Files\D\dbg.exe  [UNTRUSTED]", "High")]
    // High: an untrusted Winlogon or AppInit entry, wherever it is
    [InlineData("winlogon", "UNTRUSTED", @"C:\Windows\System32\userinit.exe", @"[winlogon] Userinit = C:\Windows\System32\userinit.exe,  [UNTRUSTED]", "High")]
    [InlineData("appinit", "UNTRUSTED", @"C:\Program Files\V\hook.dll", null, "High")]
    // Medium: untrusted under SystemRoot or Program Files
    [InlineData("run", "UNTRUSTED", @"C:\Program Files\Vendor\app.exe", null, "Medium")]
    [InlineData("run", "UNTRUSTED", @"C:\Program Files (x86)\Vendor\app.exe", null, "Medium")]
    [InlineData("service", "UNTRUSTED", @"C:\Windows\System32\svc.exe", null, "Medium")]
    [InlineData("shellExt", "UNTRUSTED", @"C:\Windows\System32\ext.dll", null, "Medium")]
    // Medium: an IFEO entry that is not a Debugger takes the general rule
    [InlineData("ifeo", "UNTRUSTED", @"C:\Windows\System32\v.dll", @"[ifeo] x.exe [VerifierDlls] = C:\Windows\System32\v.dll  [UNTRUSTED]", "Medium")]
    // Medium: missing outside SystemRoot (Program Files included)
    [InlineData("run", "MISSING", @"C:\Program Files\Gone\app.exe", null, "Medium")]
    [InlineData("startupFolder", "MISSING", @"C:\Users\x\gone.exe", null, "Medium")]
    [InlineData("run", "MISSING", null, null, "Medium")]
    [InlineData("ifeo", "MISSING", @"C:\Tools\dbg.exe", @"[ifeo] notepad.exe [Debugger] = C:\Tools\dbg.exe  [MISSING UNTRUSTED]", "Medium")]
    // Low: missing under SystemRoot; unreadable; unverified
    [InlineData("task", "MISSING", @"C:\Windows\System32\gone.exe", null, "Low")]
    [InlineData("driver", "MISSING", @"C:\Windows\System32\drivers\gone.sys", null, "Low")]
    [InlineData("winlogon", "MISSING", @"C:\Windows\System32\gone.exe", null, "Low")]
    [InlineData("service", "UNREADABLE", null, null, "Low")]
    [InlineData("driver", "UNREADABLE", @"C:\wmcp\locked.sys", null, "Low")]
    [InlineData("task", "UNREADABLE", null, null, "Low")]
    [InlineData("task", "UNVERIFIED", @"C:\Windows\System32\h.dll", null, "Low")]
    [InlineData("task", "UNVERIFIED", @"C:\Users\x\h.dll", null, "Low")]
    public void Severity_rules(string kind, string tag, string? path, string? line, string expected)
    {
        StartupFlags.Classify(E(kind, tag, path, line), F).ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(@"C:\Program FilesX\evil.exe", "UNTRUSTED", "High")]        // not a prefix match on a longer name
    [InlineData(@"C:\Program Files (x86)X\evil.exe", "UNTRUSTED", "High")]
    [InlineData(@"C:\WindowsApps\evil.exe", "UNTRUSTED", "High")]
    [InlineData(@"c:\program files\vendor\app.exe", "UNTRUSTED", "Medium")] // case-insensitive
    [InlineData(@"C:\WINDOWS\system32\x.dll", "UNTRUSTED", "Medium")]
    [InlineData(@"C:\Windows", "UNTRUSTED", "Medium")]                     // the root itself
    [InlineData(@"C:\Windows2\x.exe", "MISSING", "Medium")]
    [InlineData(@"c:\windows\x.exe", "MISSING", "Low")]
    public void Folder_match_is_exact(string path, string tag, string expected)
    {
        StartupFlags.Classify(E("run", tag, path), F).ToString().Should().Be(expected);
    }

    [Fact]
    public void Classify_uses_the_folders_it_is_given_not_the_host()
    {
        var elsewhere = new KnownFolders(@"D:\Win", new[] { @"D:\Apps" });

        StartupFlags.Classify(E("run", "UNTRUSTED", @"C:\Windows\System32\x.dll"), elsewhere).Should().Be(Severity.High);
        StartupFlags.Classify(E("run", "UNTRUSTED", @"D:\Apps\v\x.exe"), elsewhere).Should().Be(Severity.Medium);
        StartupFlags.Classify(E("run", "MISSING", @"D:\Win\System32\x.dll"), elsewhere).Should().Be(Severity.Low);
    }

    [Fact]
    public void KnownFolders_current_is_the_hosts_windows_and_program_files()
    {
        var f = KnownFolders.Current;

        f.SystemRoot.Should().BeEquivalentTo(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        f.ProgramFiles.Should().Contain(p => string.Equals(p, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase));
        string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(x86))
            f.ProgramFiles.Should().Contain(p => string.Equals(p, x86, StringComparison.OrdinalIgnoreCase));
    }

    // ---- Collect: today's lines, with kind / tag / path / severity ---------------------------

    private static StartupReportDto EveryKind() => ReportFixtures.Empty() with
    {
        Processes = new[] { new ProcessEntry(7, "foo", @"C:\x\foo.exe", 1, false, null) },
        RunEntries = new[]
        {
            new RunEntry("HKCU", "Run", "Bad", @"C:\x\bad.exe", true, true, false, null),
            new RunEntry("HKCU", "Run", "Good", @"C:\x\good.exe", true, true, true, "CN=MS"),
        },
        StartupFolders = new[] { new StartupFolderEntry("User", "a.lnk", @"C:\x\a.exe", true, false, false, null) },
        ScheduledTasks = new[] { new StartupTaskEntry(@"\T", "Ready", @"C:\x\t.exe", null, new[] { "Logon" }, true, false, null) },
        Services = new[]
        {
            new StartupServiceEntry("S", "S", "Running", "Automatic", @"C:\x\s.exe", false, null),
            new StartupServiceEntry("L", "L", "Running", "Unknown", null, false, null),
        },
        Drivers = new[] { new StartupDriverEntry("D", "D", "Running", "Boot", @"C:\x\d.sys", true, false, null) },
        Lsp = new[] { new LspProviderEntry(1001, "MSAFD", @"C:\x\l.dll", false, null) },
        ShellExtensions = new[] { new ShellExtensionEntry("ContextMenu", "{AAAA}", @"C:\x\s.dll", false, null) },
        ControlPanelApplets = new[] { new ControlPanelAppletEntry("HKLM", "Foo", @"C:\x\f.cpl", true, false, null) },
        AccessibilityTools = new[] { new AccessibilityToolEntry("Mag", @"C:\x\m.exe", true, false, null) },
        ImageFileExecutionOptions = new[] { new IfeoEntry("notepad.exe", "Debugger", @"C:\x\dbg.exe", true, false, null) },
        WinlogonHooks = new[] { new WinlogonHookEntry("Shell", @"C:\x\sh.exe", true, false, null) },
        AppInitDlls = new[] { new AppInitDllEntry("64-bit", @"C:\x\ai.dll", true, true, false, null) },
        ActiveSetup = new[] { new ActiveSetupEntry("HKLM", "{COMP}", @"C:\x\as.exe", true, false, null) },
    };

    [Fact]
    public void Collect_produces_todays_lines_in_todays_order_with_kind_and_tag()
    {
        var flagged = StartupFlags.Collect(EveryKind(), F);

        flagged.Select(e => (e.Kind, e.Line, e.Tag)).Should().Equal(
            ("process", @"[process] foo C:\x\foo.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("run", @"[run] HKCU Bad = C:\x\bad.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("startupFolder", @"[startupFolder] User a.lnk -> C:\x\a.exe  [MISSING UNTRUSTED]", "MISSING"),
            ("task", @"[task] \T -> C:\x\t.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("service", @"[service] S -> C:\x\s.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("service", "[service] L -> (ImagePath unreadable)  [UNREADABLE]", "UNREADABLE"),
            ("driver", @"[driver] D -> C:\x\d.sys  [UNTRUSTED]", "UNTRUSTED"),
            ("lsp", @"[lsp] #1001 MSAFD -> C:\x\l.dll  [UNTRUSTED]", "UNTRUSTED"),
            ("shellExt", @"[shellExt] ContextMenu {AAAA} -> C:\x\s.dll  [UNTRUSTED]", "UNTRUSTED"),
            ("cpl", @"[cpl] HKLM Foo -> C:\x\f.cpl  [UNTRUSTED]", "UNTRUSTED"),
            ("at", @"[at] Mag -> C:\x\m.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("ifeo", @"[ifeo] notepad.exe [Debugger] = C:\x\dbg.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("winlogon", @"[winlogon] Shell = C:\x\sh.exe  [UNTRUSTED]", "UNTRUSTED"),
            ("appinit", @"[appinit] 64-bit C:\x\ai.dll  [UNTRUSTED]", "UNTRUSTED"),
            ("activeSetup", @"[activeSetup] HKLM {COMP} -> C:\x\as.exe  [UNTRUSTED]", "UNTRUSTED"));
    }

    [Fact]
    public void Collect_carries_each_entrys_path()
    {
        var byKind = StartupFlags.Collect(EveryKind(), F).GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.ToArray());

        byKind["process"].Single().Path.Should().Be(@"C:\x\foo.exe");
        byKind["run"].Single().Path.Should().Be(@"C:\x\bad.exe");
        byKind["startupFolder"].Single().Path.Should().Be(@"C:\x\a.exe");
        byKind["task"].Single().Path.Should().Be(@"C:\x\t.exe");
        byKind["service"].Single(e => e.Tag == "UNTRUSTED").Path.Should().Be(@"C:\x\s.exe");
        byKind["service"].Single(e => e.Tag == "UNREADABLE").Path.Should().BeNull();
        byKind["driver"].Single().Path.Should().Be(@"C:\x\d.sys");
        byKind["lsp"].Single().Path.Should().Be(@"C:\x\l.dll");
        byKind["shellExt"].Single().Path.Should().Be(@"C:\x\s.dll");
        byKind["cpl"].Single().Path.Should().Be(@"C:\x\f.cpl");
        byKind["appinit"].Single().Path.Should().Be(@"C:\x\ai.dll");
    }

    [Fact]
    public void Collect_sets_severity_from_classify_and_omits_trusted_present_entries()
    {
        var flagged = StartupFlags.Collect(EveryKind(), F);

        flagged.Should().NotContain(e => e.Line.Contains("Good"));
        flagged.Should().OnlyContain(e => e.Severity == StartupFlags.Classify(e, F).ToString());
        flagged.Single(e => e.Kind == "service" && e.Tag == "UNREADABLE").Severity.Should().Be("Low");
        flagged.Single(e => e.Kind == "driver").Severity.Should().Be("High");
        flagged.Single(e => e.Kind == "startupFolder").Severity.Should().Be("Medium");
    }

    /// <summary>
    /// A quoted command line under Program Files is Medium, not High: the path Classify sees is the
    /// executable, not the raw command with its leading quote (which would read as relative, so outside).
    /// </summary>
    [Fact]
    public void Collect_uses_the_executable_of_a_quoted_command_line()
    {
        var r = ReportFixtures.Empty() with
        {
            RunEntries = new[] { new RunEntry("HKLM", "Run", "Vendor", "\"C:\\Program Files\\V\\v.exe\" /min", true, true, false, null) },
            Services = new[] { new StartupServiceEntry("VSvc", "V", "Running", "Automatic", "\"C:\\Program Files\\V\\svc.exe\" -k run", false, null) },
        };

        var flagged = StartupFlags.Collect(r, F);

        var run = flagged.Single(e => e.Kind == "run");
        run.Path.Should().Be(@"C:\Program Files\V\v.exe");
        run.Severity.Should().Be("Medium");
        flagged.Single(e => e.Kind == "service").Severity.Should().Be("Medium");
    }

    [Fact]
    public void Collect_on_a_clean_report_is_empty()
    {
        StartupFlags.Collect(ReportFixtures.Empty(), F).Should().BeEmpty();
    }

    // ---- COM-handler tasks (SR-1 into SR-2) ---------------------------------------------------

    private static StartupReportDto WithTask(StartupTaskEntry t) => ReportFixtures.Empty(tasks: new[] { t });

    private static StartupTaskEntry ComTask(string? actionPath, bool exists, bool? trusted, ComResolution res) =>
        new(@"\P7\Com", "Ready", actionPath, $"(COM handler {P7Com.Id})", new[] { "Logon" }, exists, trusted, trusted == true ? "Microsoft Windows" : null)
        {
            ComClassId = P7Com.Id,
            ComResolution = res,
        };

    private static ComResolution Uncertain(string reason, params ComCandidate[] candidates) =>
        new("machine", "64-bit", false, reason, candidates, candidates.FirstOrDefault(c => c.Source == "machine"), null);

    [Fact]
    public void Com_handler_unresolved_is_unreadable_low()
    {
        var t = ComTask(null, false, null, new ComResolution("unresolved", null, true, "CLSID not registered", [], null, null));

        var e = StartupFlags.Collect(WithTask(t), F).Should().ContainSingle().Subject;

        e.Kind.Should().Be("task");
        e.Tag.Should().Be("UNREADABLE");
        e.Path.Should().BeNull();
        e.Severity.Should().Be("Low");
        e.Line.Should().Contain(@"\P7\Com").And.EndWith("[UNREADABLE]");
    }

    [Fact]
    public void Com_handler_uncertain_with_good_candidates_is_unverified_low_with_its_reason()
    {
        var t = ComTask(@"C:\Windows\System32\h.dll", false, null,
            Uncertain("profile not loaded", new ComCandidate("machine", null, @"C:\Windows\System32\h.dll", true, true, "Microsoft Windows")));

        var e = StartupFlags.Collect(WithTask(t), F).Should().ContainSingle().Subject;

        e.Tag.Should().Be("UNVERIFIED");
        e.Severity.Should().Be("Low");
        e.Line.Should().Contain("UNVERIFIED").And.Contain("profile not loaded");
        e.Line.Should().NotContain("UNTRUSTED").And.NotContain("MISSING");
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\evil.dll", true, false, "UNTRUSTED", "High")]
    [InlineData(@"C:\Program Files\V\h.dll", true, false, "UNTRUSTED", "Medium")]
    [InlineData(@"C:\Windows\System32\gone.dll", false, false, "MISSING", "Low")]
    [InlineData(@"C:\Vendor\gone.dll", false, false, "MISSING", "Medium")]
    public void Com_handler_uncertain_with_a_bad_candidate_takes_that_candidates_tier(
        string bad, bool exists, bool trusted, string tag, string severity)
    {
        var t = ComTask(@"C:\Windows\System32\h.dll", false, null,
            Uncertain("per-user override in a loaded profile",
                new ComCandidate("user", P7Com.SidA, bad, exists, trusted, null),
                new ComCandidate("machine", null, @"C:\Windows\System32\h.dll", true, true, "Microsoft Windows")));

        var e = StartupFlags.Collect(WithTask(t), F).Should().ContainSingle().Subject;

        e.Tag.Should().Be(tag);
        e.Path.Should().Be(bad);
        e.Severity.Should().Be(severity);
    }

    [Fact]
    public void Com_handler_uncertain_with_a_bad_machine_candidate_says_the_override_was_not_checked()
    {
        var machine = new ComCandidate("machine", null, @"C:\Vendor\h.dll", true, false, null);
        var t = ComTask(@"C:\Vendor\h.dll", false, null, Uncertain("profile not loaded", machine));

        var e = StartupFlags.Collect(WithTask(t), F).Should().ContainSingle().Subject;

        e.Tag.Should().Be("UNTRUSTED");
        e.Severity.Should().Be("High");
        e.Line.Should().Contain("not checked");
    }

    [Fact]
    public void Com_handler_certain_and_untrusted_is_flagged_like_an_exec_task()
    {
        var t = ComTask(P7Com.EvilDll, true, false,
            new ComResolution("user", "64-bit", true, null, [new ComCandidate("user", P7Com.UserSid, P7Com.EvilDll, null, null, null)], null, null));

        var e = StartupFlags.Collect(WithTask(t), F).Should().ContainSingle().Subject;

        e.Line.Should().Be($@"[task] \P7\Com -> {P7Com.EvilDll}  [UNTRUSTED]");
        e.Tag.Should().Be("UNTRUSTED");
        e.Severity.Should().Be("High");
    }

    [Fact]
    public void Com_handler_certain_and_trusted_is_not_flagged()
    {
        var t = ComTask(@"C:\Windows\System32\h.dll", true, true,
            new ComResolution("machine", "64-bit", true, null, [new ComCandidate("machine", null, @"C:\Windows\System32\h.dll", null, null, null)], null, null));

        StartupFlags.Collect(WithTask(t), F).Should().BeEmpty();
    }

    [Fact]
    public void Task_with_no_action_at_all_is_not_flagged()
    {
        var t = new StartupTaskEntry(@"\P7\Nothing", "Ready", null, null, new[] { "Logon" }, true, false, null);

        StartupFlags.Collect(WithTask(t), F).Should().BeEmpty();
    }

    /// <summary>
    /// GREEN: an uncertain resolution can carry no ActionPath (an elevated task, or a group override,
    /// with no machine registration). Its UNVERIFIED line must still name what it is about, not end
    /// in an empty "->   [UNVERIFIED".
    /// </summary>
    [Fact]
    public void Com_handler_uncertain_with_no_action_path_still_names_its_target()
    {
        string userDll = @"C:\Windows\System32\wmcp-p7-u.dll";
        var t = ComTask(null, false, null, new ComResolution("user", "64-bit", false,
            "elevated task; whether a per-user registration applies is not established",
            [new ComCandidate("user", P7Com.UserSid, userDll, true, true, "Microsoft Windows")], null, null));

        var e = StartupFlags.Collect(WithTask(t), F).Should().ContainSingle().Subject;

        e.Tag.Should().Be("UNVERIFIED");
        e.Line.Should().NotMatchRegex(@"->\s+\[", "the arrow must point at something");
        e.Line.Should().Match(l => l.Contains(userDll) || l.Contains(P7Com.Id));
    }
}
