using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 review round (F3, F4, F9, F10): ranking and line-shape inputs the first design never named.
/// </summary>
[Trait("Category", "Unit")]
public class StartupFlagsReviewTests
{
    private static readonly KnownFolders F = new(@"C:\Windows", new[] { @"C:\Program Files", @"C:\Program Files (x86)" });

    private static FlaggedEntry E(string kind, string tag, string? path) =>
        new(kind, $"[{kind}] x -> {path ?? "(none)"}  [{tag}]", tag, path);

    // ---- F3: dot segments and user-writable folders under SystemRoot --------------------------

    [Theory]
    [InlineData(@"C:\Windows\..\Users\Public\evil.exe", "UNTRUSTED", "High")]
    [InlineData(@"C:\Program Files\..\Users\x\evil.exe", "UNTRUSTED", "High")]
    [InlineData(@"C:\Windows\System32\..\..\ProgramData\evil.exe", "UNTRUSTED", "High")]
    [InlineData(@"C:\Windows\System32\.\x.dll", "UNTRUSTED", "Medium")]
    [InlineData(@"C:\Windows\Temp\..\System32\x.dll", "UNTRUSTED", "Medium")]
    [InlineData(@"C:\Windows\..\Windows\System32\gone.dll", "MISSING", "Low")]
    [InlineData(@"C:\Windows\..\Users\x\gone.exe", "MISSING", "Medium")]
    public void F3_dot_segments_are_normalized_before_the_folder_match(string path, string tag, string expected)
    {
        StartupFlags.Classify(E("run", tag, path), F).ToString().Should().Be(expected);
    }

    [Fact]
    public void F3_a_path_that_cannot_be_normalized_is_not_inside_any_known_folder()
    {
        // GetFullPath refuses an embedded NUL: such a path is not credited to Windows.
        StartupFlags.Classify(E("run", "UNTRUSTED", "C:\\Windows\\System32\\x\0.dll"), F).ToString().Should().Be("High");
    }

    [Theory]
    [InlineData(@"C:\Windows\Temp\evil.exe")]
    [InlineData(@"c:\windows\temp\sub\evil.dll")]
    [InlineData(@"C:\Windows\Tasks\evil.exe")]
    [InlineData(@"C:\Windows\tracing\evil.exe")]
    [InlineData(@"C:\Windows\System32\Tasks\evil.exe")]
    [InlineData(@"C:\Windows\System32\spool\drivers\color\evil.dll")]
    [InlineData(@"C:\Windows\SysWOW64\Tasks\evil.exe")]
    public void F3_user_writable_folders_under_SystemRoot_count_as_outside(string path)
    {
        StartupFlags.Classify(E("run", "UNTRUSTED", path), F).ToString().Should().Be("High");
        StartupFlags.Classify(E("run", "MISSING", path), F).ToString().Should().Be("Medium");
    }

    [Theory]
    [InlineData(@"C:\Windows\TempX\x.exe")]
    [InlineData(@"C:\Windows\System32\TasksMgr\x.exe")]
    [InlineData(@"C:\Windows\System32\spool\drivers\x64\x.dll")]
    [InlineData(@"C:\Windows\System32\x.dll")]
    public void F3_a_longer_name_is_not_a_user_writable_folder(string path)
    {
        StartupFlags.Classify(E("run", "UNTRUSTED", path), F).ToString().Should().Be("Medium");
        StartupFlags.Classify(E("run", "MISSING", path), F).ToString().Should().Be("Low");
    }

    [Fact]
    public void F3_user_writable_folders_are_relative_to_the_given_SystemRoot()
    {
        var elsewhere = new KnownFolders(@"D:\Win", new[] { @"D:\Apps" });

        StartupFlags.Classify(E("run", "UNTRUSTED", @"D:\Win\Temp\x.exe"), elsewhere).ToString().Should().Be("High");
        StartupFlags.Classify(E("run", "MISSING", @"D:\Win\System32\Tasks\x.exe"), elsewhere).ToString().Should().Be("Medium");
        StartupFlags.Classify(E("run", "UNTRUSTED", @"D:\Win\System32\x.dll"), elsewhere).ToString().Should().Be("Medium");
    }

    // ---- F4: a process with no path ------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void F4_a_process_with_no_path_is_unreadable_low(string? path)
    {
        var r = ReportFixtures.Empty(processes: new[] { new ProcessEntry(4, "System", path, 0, false, null) });

        var e = StartupFlags.Collect(r, F).Should().ContainSingle().Subject;

        e.Kind.Should().Be("process");
        e.Tag.Should().Be("UNREADABLE");
        e.Line.Should().Be("[process] System (path unreadable)  [UNREADABLE]");
        e.Path.Should().BeNull();
        e.Severity.Should().Be("Low");
    }

    [Fact]
    public void F4_a_process_with_a_path_is_unchanged()
    {
        var r = ReportFixtures.Empty(processes: new[] { new ProcessEntry(7, "foo", @"C:\x\foo.exe", 1, false, null) });

        var e = StartupFlags.Collect(r, F).Should().ContainSingle().Subject;

        e.Line.Should().Be(@"[process] foo C:\x\foo.exe  [UNTRUSTED]");
        e.Tag.Should().Be("UNTRUSTED");
        e.Severity.Should().Be("High");
    }

    // ---- F9: CR / LF never forge a line ----------------------------------------------------------

    private const string Forge = "\r\n  [run] HKLM Fake = C:\\Windows\\System32\\fake.exe  [MISSING]";

    private static StartupTaskEntry ComTask(string path, string? actionPath, string reason, ComCandidate candidate) =>
        new(path, "Ready", actionPath, $"(COM handler {P7Com.Id})", new[] { "Logon" }, false, null, null)
        {
            ComClassId = P7Com.Id,
            ComResolution = new ComResolution("machine", "64-bit", false, reason, [candidate],
                candidate.Source == "machine" ? candidate : null, null),
        };

    private static StartupReportDto Case(string field)
    {
        var empty = ReportFixtures.Empty();
        var good = new ComCandidate("machine", null, @"C:\Windows\System32\h.dll", true, true, "Microsoft Windows");
        return field switch
        {
            "process-name" => empty with { Processes = new[] { new ProcessEntry(1, "p" + Forge, @"C:\x\p.exe", 1, false, null) } },
            "process-name-no-path" => empty with { Processes = new[] { new ProcessEntry(1, "p" + Forge, null, 1, false, null) } },
            "run-command" => empty with { RunEntries = new[] { new RunEntry("HKCU", "Run", "R", @"C:\x\r.exe" + Forge, true, true, false, null) } },
            "run-name" => empty with { RunEntries = new[] { new RunEntry("HKCU", "Run", "R" + Forge, @"C:\x\r.exe", true, true, false, null) } },
            "startup-file" => empty with { StartupFolders = new[] { new StartupFolderEntry("User", "a.lnk" + Forge, @"C:\x\a.exe", true, true, false, null) } },
            "task-path" => empty with { ScheduledTasks = new[] { new StartupTaskEntry(@"\T" + Forge, "Ready", @"C:\x\t.exe", null, new[] { "Logon" }, true, false, null) } },
            "task-action" => empty with { ScheduledTasks = new[] { new StartupTaskEntry(@"\T", "Ready", @"C:\x\t.exe" + Forge, null, new[] { "Logon" }, true, false, null) } },
            "service-path" => empty with { Services = new[] { new StartupServiceEntry("S", "S", "Running", "Automatic", @"C:\x\s.exe" + Forge, false, null) } },
            "service-name" => empty with { Services = new[] { new StartupServiceEntry("S" + Forge, "S", "Running", "Automatic", null, false, null) } },
            "lsp-name" => empty with { Lsp = new[] { new LspProviderEntry(1, "MSAFD" + Forge, @"C:\x\l.dll", false, null) } },
            "shellext-dll" => empty with { ShellExtensions = new[] { new ShellExtensionEntry("ContextMenu", "{A}", @"C:\x\s.dll" + Forge, false, null) } },
            "cpl-name" => empty with { ControlPanelApplets = new[] { new ControlPanelAppletEntry("HKLM", "Foo" + Forge, @"C:\x\f.cpl", true, false, null) } },
            "at-exe" => empty with { AccessibilityTools = new[] { new AccessibilityToolEntry("Mag", @"C:\x\m.exe" + Forge, true, false, null) } },
            "ifeo-value" => empty with { ImageFileExecutionOptions = new[] { new IfeoEntry("n.exe", "Debugger", @"C:\x\d.exe" + Forge, true, false, null) } },
            "winlogon-value" => empty with { WinlogonHooks = new[] { new WinlogonHookEntry("Shell", @"C:\x\sh.exe" + Forge, true, false, null) } },
            "appinit-dll" => empty with { AppInitDlls = new[] { new AppInitDllEntry("64-bit", @"C:\x\ai.dll" + Forge, true, true, false, null) } },
            "activesetup-stub" => empty with { ActiveSetup = new[] { new ActiveSetupEntry("HKLM", "{C}", @"C:\x\as.exe" + Forge, true, false, null) } },
            "com-candidate-path" => empty with
            {
                ScheduledTasks = new[] { ComTask(@"\P7\Com", null, "profile not loaded",
                    new ComCandidate("machine", null, @"C:\Vendor\h.dll" + Forge, true, false, null)) },
            },
            "com-reason" => empty with { ScheduledTasks = new[] { ComTask(@"\P7\Com", @"C:\Windows\System32\h.dll", "profile not loaded" + Forge, good) } },
            "com-task-path" => empty with { ScheduledTasks = new[] { ComTask(@"\P7\Com" + Forge, @"C:\Windows\System32\h.dll", "profile not loaded", good) } },
            "com-unresolved-reason" => empty with
            {
                ScheduledTasks = new[]
                {
                    new StartupTaskEntry(@"\P7\Com", "Ready", null, $"(COM handler {P7Com.Id})", new[] { "Logon" }, false, null, null)
                    {
                        ComClassId = P7Com.Id,
                        ComResolution = new ComResolution("unresolved", null, false, "hosted by AppID {A}" + Forge, [], null, null),
                    },
                },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
    }

    [Theory]
    [InlineData("process-name")]
    [InlineData("process-name-no-path")]
    [InlineData("run-command")]
    [InlineData("run-name")]
    [InlineData("startup-file")]
    [InlineData("task-path")]
    [InlineData("task-action")]
    [InlineData("service-path")]
    [InlineData("service-name")]
    [InlineData("lsp-name")]
    [InlineData("shellext-dll")]
    [InlineData("cpl-name")]
    [InlineData("at-exe")]
    [InlineData("ifeo-value")]
    [InlineData("winlogon-value")]
    [InlineData("appinit-dll")]
    [InlineData("activesetup-stub")]
    [InlineData("com-candidate-path")]
    [InlineData("com-reason")]
    [InlineData("com-task-path")]
    [InlineData("com-unresolved-reason")]
    public void F9_no_field_can_add_a_line_to_the_flagged_list(string field)
    {
        var dto = Case(field);

        var flagged = StartupFlags.Collect(dto, F);

        flagged.Should().ContainSingle("one entry, one line");
        flagged[0].Line.Should().NotContain("\r").And.NotContain("\n");
        var summary = StartupReportRenderer.RenderSummary(dto).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        summary.Should().NotContain(l => l.TrimStart().StartsWith("[run] HKLM Fake"), "a forged line must not appear in the summary");
    }

    [Theory]
    [InlineData("task-path")]
    [InlineData("task-action")]
    [InlineData("com-reason")]
    [InlineData("com-task-path")]
    public void F9_the_full_text_task_line_is_one_line(string field)
    {
        var dto = Case(field);

        var lines = StartupReportRenderer.Render(dto).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

        lines.Should().NotContain(l => l.TrimStart().StartsWith("[run] HKLM Fake"));
        lines.Should().NotContain(l => l.Contains('\r'));
    }

    // ---- F10: the "not checked" note only for an unchecked override --------------------------

    [Theory]
    [InlineData("profile not loaded", true)]
    [InlineData("profile could not be read", true)]
    [InlineData("principal could not be resolved to a SID", true)]
    [InlineData("a loaded profile could not be read", true)]
    [InlineData("elevated task; whether a per-user registration applies is not established", false)]
    [InlineData("per-user override in a loaded profile", false)]
    [InlineData("TreatAs redirection to {11111111-2222-3333-4444-555555555555}", false)]
    [InlineData("host binary; the code it loads is not verified", false)]
    [InlineData("32-bit-only local server; activation by the 64-bit task host is not established", false)]
    public void F10_the_not_checked_note_is_only_for_an_unchecked_override(string reason, bool notChecked)
    {
        var bad = new ComCandidate("machine", null, @"C:\Vendor\h.dll", true, false, null);
        var dto = ReportFixtures.Empty(tasks: new[] { ComTask(@"\P7\Com", @"C:\Vendor\h.dll", reason, bad) });

        var e = StartupFlags.Collect(dto, F).Should().ContainSingle().Subject;

        e.Tag.Should().Be("UNTRUSTED");
        e.Line.Should().Contain(reason);
        if (notChecked) e.Line.Should().Contain("not checked");
        else e.Line.Should().NotContain("not checked", "the reason is not that an override went unchecked");
    }
}
