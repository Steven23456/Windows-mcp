using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Startup;
using WindowsMcp.Tests.Services;
using Xunit;

namespace WindowsMcp.Tests.Startup;

[Trait("Category", "Unit")]
public class StartupApprovalTests
{
    [Theory]
    [InlineData(2, true)]   // 0x02 enabled
    [InlineData(6, true)]   // 0x06 enabled
    [InlineData(3, false)]  // 0x03 disabled
    [InlineData(7, false)]  // 0x07 disabled
    public void IsEnabled_decodes_first_byte_parity(byte first, bool expected)
    {
        StartupApproval.IsEnabled(new byte[] { first, 0, 0, 0 }).Should().Be(expected);
    }

    [Fact]
    public void IsEnabled_treats_absent_or_empty_flag_as_enabled()
    {
        StartupApproval.IsEnabled(null).Should().BeTrue();
        StartupApproval.IsEnabled(Array.Empty<byte>()).Should().BeTrue();
    }
}

[Trait("Category", "Unit")]
public class CommandTargetTests
{
    [Fact]
    public void ResolveExe_handles_quoted_executable()
    {
        CommandTarget.ResolveExe("\"C:\\Program Files\\App\\foo.exe\" --arg")
            .Should().Be("C:\\Program Files\\App\\foo.exe");
    }

    [Fact]
    public void ResolveExe_handles_unquoted_path_with_spaces_via_exe_suffix()
    {
        CommandTarget.ResolveExe("C:\\Program Files\\Adobe\\Creative Cloud.exe --showwindow=false")
            .Should().Be("C:\\Program Files\\Adobe\\Creative Cloud.exe");
    }

    [Fact]
    public void ResolveExe_handles_bare_token()
    {
        CommandTarget.ResolveExe("MessengerHelper.exe --lassie").Should().Be("MessengerHelper.exe");
    }

    [Fact]
    public void ResolveExe_returns_null_for_blank()
    {
        CommandTarget.ResolveExe(null).Should().BeNull();
        CommandTarget.ResolveExe("   ").Should().BeNull();
    }

    [Fact]
    public void Exists_is_true_for_real_system_binary_and_false_for_missing()
    {
        CommandTarget.Exists($"\"{Path.Combine(Environment.SystemDirectory, "kernel32.dll")}\"").Should().BeTrue();
        CommandTarget.Exists("C:\\nope\\definitely_missing_wmcp.exe --x").Should().BeFalse();
    }

    [Fact]
    public void Exists_resolves_bare_exe_via_PATH_not_just_system32()
    {
        // powershell.exe is on PATH (System32\WindowsPowerShell\v1.0) but NOT directly in
        // System32 — the case that made ResumeClaudeCode report a missing target.
        CommandTarget.Exists("powershell.exe").Should().BeTrue();
        CommandTarget.Exists("definitely_missing_wmcp_bare.exe").Should().BeFalse();
    }

    [Fact]
    public void ResolveFullPath_turns_a_bare_name_into_an_absolute_existing_path()
    {
        // Needed so a signature check on a bare command (e.g. Winlogon Shell = "explorer.exe")
        // can locate the real file instead of failing on a relative path.
        var p = CommandTarget.ResolveFullPath("explorer.exe");

        p.Should().NotBeNull();
        Path.IsPathRooted(p!).Should().BeTrue();
        File.Exists(p).Should().BeTrue();
        CommandTarget.ResolveFullPath("definitely_missing_wmcp_zzz.exe").Should().BeNull();
    }
}

[Trait("Category", "Unit")]
public partial class StartupReportRendererTests
{
    [Fact]
    public void Render_includes_header_section_titles_and_entries()
    {
        var dto = ReportFixtures.Empty(
            processes: new[] { new ProcessEntry(123, "foo", "C:\\foo.exe", 10, true, null) },
            run: new[] { new RunEntry("HKCU", "Software\\...\\Run", "Zoom", "zoom.exe", false, true, false, null) },
            errors: new[] { "lsp: boom" });

        var text = StartupReportRenderer.Render(dto);

        text.Should().Contain("Windows-mcp Startup Report");
        text.Should().Contain("Elevated: True");
        text.Should().Contain("Boot: Normal");                       // enriched header
        text.Should().Contain("== Processes (1) ==");
        text.Should().Contain("Zoom = zoom.exe");
        text.Should().Contain("enabled=N");
        text.Should().Contain("== Image File Execution Options (0) =="); // a new section renders
        text.Should().Contain("== Errors (1) ==").And.Contain("lsp: boom");
    }

    [Fact]
    public void RenderSummary_lists_only_flagged_entries_plus_counts()
    {
        var dto = ReportFixtures.Empty(run: new[]
        {
            new RunEntry("HKCU", "...\\Run", "Trusted", "good.exe", true, true, true, "CN=MS"),  // not flagged
            new RunEntry("HKLM", "...\\Run", "Sketchy", "bad.exe", true, true, false, null),     // untrusted -> flagged
        });

        var text = StartupReportRenderer.RenderSummary(dto);

        text.Should().Contain("SUMMARY");
        text.Should().Contain("== Section counts ==").And.Contain("run=2");
        text.Should().Contain("== Flagged (1 high, 0 medium, 0 low) ==");
        text.Should().Contain("Sketchy").And.Contain("UNTRUSTED");
        text.Should().NotContain("Trusted = good.exe");   // trusted entries are omitted from the summary
    }

    [Fact]
    public void RenderSummary_does_not_flag_tasks_without_an_exec_action()
    {
        // A task with no action at all (null ActionPath and no ComClassId) has nothing to verify:
        // it must not pollute the flagged list even though it carries no signer. P7: a COM-handler
        // task now carries a ComClassId and is flagged when unresolved (StartupReportRendererTests,
        // Unresolvable_com_handler_is_unreadable); only a task with no action stays unflagged.
        var dto = ReportFixtures.Empty(tasks: new[]
        {
            new StartupTaskEntry("\\MS\\ComHandlerTask", "Ready", null, null, new[] { "Logon" }, true, false, null),
        });

        var text = StartupReportRenderer.RenderSummary(dto);

        text.Should().Contain("== Flagged (0 high, 0 medium, 0 low) ==");
        text.Should().NotContain("ComHandlerTask");
    }

    // ---- services with no readable ImagePath (review F1) -----------------------------------
    // A null/empty BinaryPath means nothing was read, so no signature was checked: the summary
    // must say UNREADABLE, never claim UNTRUSTED. Reachable for every "Unknown" start-type service
    // (its Services key is often locked too) and for an autostart service with no ImagePath.

    private static StartupReportDto WithServices(params StartupServiceEntry[] services) =>
        ReportFixtures.Empty() with { Services = services };

    private static string[] Lines(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    [Theory]
    [InlineData("Unknown", null, false)]
    [InlineData("Unknown", "", false)]
    [InlineData("Automatic", null, false)]
    [InlineData("Automatic", "", false)]
    [InlineData("Boot", null, false)]
    [InlineData("Unknown", null, true)]
    public void RenderSummary_service_without_a_binary_path_is_flagged_unreadable_not_untrusted(
        string startType, string? binaryPath, bool trusted)
    {
        var dto = WithServices(new StartupServiceEntry("Locked", "Locked Service", "Running", startType, binaryPath, trusted, null));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain("== Flagged (0 high, 0 medium, 1 low) ==");
        lines.Should().Contain("  [service] Locked -> (ImagePath unreadable)  [UNREADABLE]");
        lines.Where(l => l.Contains("Locked")).Should().NotContain(l => l.Contains("UNTRUSTED"));
    }

    [Fact]
    public void RenderSummary_service_with_a_binary_path_keeps_untrusted_flag_and_omits_trusted()
    {
        var dto = WithServices(
            new StartupServiceEntry("Sketchy", "Sketchy Service", "Running", "Automatic", @"C:\wmcp\bad.exe", false, null),
            new StartupServiceEntry("Good", "Good Service", "Running", "Automatic", @"C:\wmcp\good.exe", true, "CN=MS"),
            new StartupServiceEntry("UnknownSigned", "Unknown Signed", "Running", "Unknown", @"C:\wmcp\ok.exe", true, "CN=MS"),
            new StartupServiceEntry("UnknownUnsigned", "Unknown Unsigned", "Running", "Unknown", @"C:\wmcp\meh.exe", false, null));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain("== Flagged (2 high, 0 medium, 0 low) ==");
        lines.Should().Contain(@"  [service] Sketchy -> C:\wmcp\bad.exe  [UNTRUSTED]");
        lines.Should().Contain(@"  [service] UnknownUnsigned -> C:\wmcp\meh.exe  [UNTRUSTED]");
        lines.Should().NotContain(l => l.Contains("[service] Good ") || l.Contains("[service] UnknownSigned "));
        lines.Should().NotContain(l => l.Contains("UNREADABLE"));
    }

    [Fact]
    public void RenderSummary_mixes_unreadable_and_untrusted_services_each_with_its_own_flag()
    {
        var dto = WithServices(
            new StartupServiceEntry("Locked", "Locked Service", "Running", "Unknown", null, false, null),
            new StartupServiceEntry("Sketchy", "Sketchy Service", "Running", "Automatic", @"C:\wmcp\bad.exe", false, null));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain("== Flagged (1 high, 0 medium, 1 low) ==");
        lines.Should().Contain("  [service] Locked -> (ImagePath unreadable)  [UNREADABLE]");
        lines.Should().Contain(@"  [service] Sketchy -> C:\wmcp\bad.exe  [UNTRUSTED]");
    }

    [Fact]
    public void Render_full_report_service_without_a_binary_path_still_prints_path_na()
    {
        // The per-section line is out of scope for F1 and must not change.
        var dto = WithServices(new StartupServiceEntry("Locked", "Locked Service", "Running", "Unknown", null, false, null));

        var lines = Lines(StartupReportRenderer.Render(dto));

        lines.Should().Contain("  Locked (Locked Service) [Running/Unknown] -> (path n/a)  trusted=N");
    }

    // ---- P5 SVC-4: drivers ------------------------------------------------------------------
    // Only untrusted, missing or unreadable drivers reach the summary; a trusted one never does.

    private static StartupReportDto WithDrivers(params StartupDriverEntry[] drivers) =>
        ReportFixtures.Empty() with { Drivers = drivers };

    private static StartupDriverEntry Driver(string name, string? path, bool exists, bool trusted, string startType = "System") =>
        new(name, name + " Driver", "Running", startType, path, exists, trusted, trusted ? "Microsoft Windows" : null);

    [Fact]
    public void Untrusted_driver_is_flagged()
    {
        var dto = WithDrivers(
            Driver("Evil", @"C:\wmcp\evil.sys", exists: true, trusted: false),
            Driver("Good", @"C:\Windows\System32\drivers\good.sys", exists: true, trusted: true));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain("== Flagged (1 high, 0 medium, 0 low) ==");
        lines.Should().Contain(@"  [driver] Evil -> C:\wmcp\evil.sys  [UNTRUSTED]");
        lines.Should().NotContain(l => l.Contains("[driver] Good"), "a trusted driver is not flagged");
    }

    [Fact]
    public void Missing_driver_image_is_flagged_missing_not_untrusted()
    {
        // No file means no signature was checked: MISSING, like UNREADABLE (#58), never UNTRUSTED.
        var dto = WithDrivers(Driver("Gone", @"C:\Windows\System32\drivers\gone.sys", exists: false, trusted: false));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain("== Flagged (0 high, 0 medium, 1 low) ==");
        lines.Should().Contain(@"  [driver] Gone -> C:\Windows\System32\drivers\gone.sys  [MISSING]");
    }

    [Fact]
    public void Driver_with_an_unreadable_image_path_is_flagged_unreadable_not_untrusted()
    {
        var dto = WithDrivers(Driver("Locked", null, exists: false, trusted: false, startType: "Unknown"));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain("  [driver] Locked -> (ImagePath unreadable)  [UNREADABLE]");
        lines.Where(l => l.Contains("Locked")).Should().NotContain(l => l.Contains("UNTRUSTED") || l.Contains("MISSING"));
    }

    [Fact]
    public void Summary_adds_nothing_when_every_driver_is_trusted_except_the_count()
    {
        var withDrivers = WithDrivers(
            Driver("A", @"C:\Windows\System32\drivers\a.sys", exists: true, trusted: true),
            Driver("B", @"C:\Windows\System32\drivers\b.sys", exists: true, trusted: true));

        var lines = Lines(StartupReportRenderer.RenderSummary(withDrivers));

        lines.Should().Contain(l => l.Contains("drivers=2"), "the summary carries a drivers count (acceptance 3)");
        lines.Should().Contain("== Flagged (0 high, 0 medium, 0 low) ==");
        lines.Should().NotContain(l => l.Contains("[driver]"));
    }

    [Fact]
    public void Render_full_report_has_a_drivers_section()
    {
        var dto = WithDrivers(
            Driver("Evil", @"C:\wmcp\evil.sys", exists: true, trusted: false, startType: "Boot"),
            Driver("Good", @"C:\Windows\System32\drivers\good.sys", exists: true, trusted: true));

        var text = StartupReportRenderer.Render(dto);
        var lines = Lines(text);

        lines.Should().Contain("== Drivers (2) ==");
        lines.Should().Contain(l => l.Contains("Evil") && l.Contains(@"C:\wmcp\evil.sys") && l.Contains("Boot") && l.Contains("trusted=N"));
        lines.Should().Contain(l => l.Contains("Good") && l.Contains("trusted=Microsoft Windows"));
        text.Should().Contain("== Auto-start services (0) ==", "the services section is unchanged and separate");
    }

    [Fact]
    public void Render_driver_lines_have_the_service_line_shape_plus_a_target_flag()
    {
        var dto = WithDrivers(
            Driver("Evil", @"C:\wmcp\evil.sys", exists: true, trusted: false, startType: "Boot"),
            Driver("Good", @"C:\Windows\System32\drivers\good.sys", exists: true, trusted: true),
            Driver("Locked", null, exists: false, trusted: false, startType: "Unknown"));

        var lines = Lines(StartupReportRenderer.Render(dto));

        lines.Should().Contain(@"  Evil (Evil Driver) [Running/Boot] -> C:\wmcp\evil.sys  target=Y trusted=N");
        lines.Should().Contain(@"  Good (Good Driver) [Running/System] -> C:\Windows\System32\drivers\good.sys  target=Y trusted=Microsoft Windows");
        lines.Should().Contain("  Locked (Locked Driver) [Running/Unknown] -> (path n/a)  target=N trusted=N");
    }

    [Fact]
    public void Render_puts_drivers_after_services_and_before_hosts()
    {
        var text = StartupReportRenderer.Render(WithDrivers(Driver("A", @"C:\a.sys", exists: true, trusted: true)));

        int services = text.IndexOf("== Auto-start services (", StringComparison.Ordinal);
        int drivers = text.IndexOf("== Drivers (1) ==", StringComparison.Ordinal);
        int hosts = text.IndexOf("== Hosts file (", StringComparison.Ordinal);

        services.Should().BeGreaterThan(-1);
        drivers.Should().BeGreaterThan(services);
        hosts.Should().BeGreaterThan(drivers);
    }

    [Fact]
    public void Summary_counts_line_puts_drivers_between_services_and_hosts()
    {
        var dto = WithDrivers(
            Driver("A", @"C:\a.sys", exists: true, trusted: true),
            Driver("B", @"C:\b.sys", exists: true, trusted: true));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain(l => l.Contains("services=0 drivers=2 hosts=0"));
    }

    /// <summary>Precedence UNREADABLE, then MISSING, then UNTRUSTED: one flag per driver, the strongest.</summary>
    [Theory]
    [InlineData(null, true, false, "[UNREADABLE]")]
    [InlineData(null, true, true, "[UNREADABLE]")]
    [InlineData(@"C:\gone.sys", false, true, "[MISSING]")]
    [InlineData(@"C:\gone.sys", false, false, "[MISSING]")]
    [InlineData(@"C:\evil.sys", true, false, "[UNTRUSTED]")]
    public void Summary_driver_flag_precedence(string? path, bool exists, bool trusted, string flag)
    {
        var dto = WithDrivers(Driver("D", path, exists, trusted));

        var flagged = Lines(StartupReportRenderer.RenderSummary(dto)).Where(l => l.Contains("[driver] D ")).ToArray();

        flagged.Should().ContainSingle().Which.Should().EndWith("  " + flag);
        string[] all = { "[UNREADABLE]", "[MISSING]", "[UNTRUSTED]" };
        flagged[0].Should().NotContainAny(all.Where(f => f != flag));
    }

    // ---- P5 review F5: an image the probe could not read is UNREADABLE --------------------

    /// <summary>
    /// ImageUnreadable (access denied on the image) is neither MISSING nor UNTRUSTED: nothing was
    /// read, so nothing was signature-checked. Whatever TargetExists says.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Summary_flags_an_unreadable_driver_image_as_unreadable(bool targetExists)
    {
        var dto = WithDrivers(P5Seams.DriverEntry(
            "Locked", "Locked Driver", "Running", "System", @"C:\wmcp\locked.sys", targetExists, false, null, imageUnreadable: true));

        var flagged = Lines(StartupReportRenderer.RenderSummary(dto)).Where(l => l.Contains("[driver] Locked")).ToArray();

        flagged.Should().ContainSingle().Which.Should().Be(@"  [driver] Locked -> C:\wmcp\locked.sys  [UNREADABLE]");
    }

    /// <summary>
    /// The full text render says so too. Resolved ambiguity ("rendered [UNREADABLE]"): the driver's
    /// line must not read as an existing, untrusted image ("target=Y trusted=N"), which is what a
    /// failed signature check looks like; it carries UNREADABLE instead.
    /// </summary>
    [Fact]
    public void Render_marks_an_unreadable_driver_image_unreadable()
    {
        var dto = WithDrivers(P5Seams.DriverEntry(
            "Locked", "Locked Driver", "Running", "System", @"C:\wmcp\locked.sys", true, false, null, imageUnreadable: true));

        var line = Lines(StartupReportRenderer.Render(dto)).Single(l => l.StartsWith("  Locked "));

        line.Should().ContainEquivalentOf("unreadable");
        line.Should().NotEndWith("target=Y trusted=N");
    }

    // ---- P5 review F9 (renderer): CR / LF in driver fields cannot forge a line --------------
    // Name, DisplayName and ImagePath come from the registry, which anyone who can write a
    // Services key controls. A CR or LF in them is replaced by a space in both renders.
    // Resolved ambiguity: whether CRLF becomes one space or two is not pinned; only that no line
    // is added and no CR survives inside a line.

    private const string Forged = "  [driver] Fake -> C:\\Windows\\System32\\drivers\\fake.sys  [MISSING]";

    [Theory]
    [InlineData("Name", "\n")]
    [InlineData("Name", "\r")]
    [InlineData("Name", "\r\n")]
    [InlineData("DisplayName", "\n")]
    [InlineData("DisplayName", "\r\n")]
    [InlineData("ImagePath", "\n")]
    [InlineData("ImagePath", "\r")]
    [InlineData("ImagePath", "\r\n")]
    public void Driver_fields_with_line_breaks_cannot_add_a_line(string field, string separator)
    {
        string Value(string clean) => clean + separator + Forged;
        StartupDriverEntry Make(Func<string, string> v) => new(
            field == "Name" ? v("Evil") : "Evil",
            field == "DisplayName" ? v("Evil Driver") : "Evil Driver",
            "Running", "Boot",
            field == "ImagePath" ? v(@"C:\wmcp\evil.sys") : @"C:\wmcp\evil.sys",
            true, false, null);
        var forged = WithDrivers(Make(Value));
        var flat = WithDrivers(Make(c => c + " " + Forged));

        foreach (var render in new Func<StartupReportDto, string>[] { StartupReportRenderer.Render, StartupReportRenderer.RenderSummary })
        {
            var lines = Lines(render(forged));
            lines.Should().NotContain(l => l.TrimStart().StartsWith("[driver] Fake"), "a forged line must not appear");
            lines.Should().HaveCount(Lines(render(flat)).Length, "the line breaks became spaces, so the line count is unchanged");
            lines.Should().NotContain(l => l.Contains('\r'), "no CR survives inside a line either");
        }
    }

    [Fact]
    public void Summary_driver_name_with_a_newline_stays_on_one_line()
    {
        var dto = WithDrivers(Driver("Evil\n  [driver] Fake", @"C:\wmcp\evil.sys", exists: true, trusted: false));

        var lines = Lines(StartupReportRenderer.RenderSummary(dto));

        lines.Should().Contain(@"  [driver] Evil   [driver] Fake -> C:\wmcp\evil.sys  [UNTRUSTED]");
        lines.Should().Contain("== Flagged (1 high, 0 medium, 0 low) ==");
    }
}

/// <summary>
/// P5 SVC-4: <c>StartupReportService.NormalizeImagePath</c> turns each driver <c>ImagePath</c> form the
/// SCM stores into the absolute path the signature check needs. The registry service already
/// expands REG_EXPAND_SZ, so <c>%SystemRoot%</c> never reaches it.
/// </summary>
[Trait("Category", "Unit")]
public class StartupHelpersTests
{
    [Theory]
    [InlineData(@"\SystemRoot\System32\drivers\x.sys", @"{win}\System32\drivers\x.sys")]
    [InlineData(@"\systemroot\system32\drivers\x.sys", @"{win}\system32\drivers\x.sys")]
    [InlineData(@"System32\drivers\x.sys", @"{win}\System32\drivers\x.sys")]
    [InlineData(@"system32\DRIVERS\x.sys", @"{win}\system32\DRIVERS\x.sys")]
    [InlineData(@"\??\C:\x.sys", @"C:\x.sys")]
    [InlineData(@"""C:\Program Files\Vendor\x.sys""", @"C:\Program Files\Vendor\x.sys")]
    [InlineData(@"""\SystemRoot\System32\drivers\x.sys""", @"{win}\System32\drivers\x.sys")]
    [InlineData(@"C:\Windows\System32\drivers\x.sys", @"C:\Windows\System32\drivers\x.sys")]
    public void Driver_image_paths_normalize(string raw, string expected)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        var normalized = StartupReportService.NormalizeImagePath(raw);

        normalized.Should().BeEquivalentTo(expected.Replace("{win}", win));
        Path.IsPathFullyQualified(normalized!).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NormalizeImagePath_passes_null_and_empty_through(string? raw)
    {
        StartupReportService.NormalizeImagePath(raw).Should().Be(raw);
    }

    [Theory]
    [InlineData("  C:\\x.sys  ", @"C:\x.sys")]
    [InlineData("\tC:\\x.sys\r\n", @"C:\x.sys")]
    [InlineData(@"  ""C:\Program Files\Vendor\x.sys""  ", @"C:\Program Files\Vendor\x.sys")]
    public void NormalizeImagePath_trims_surrounding_whitespace(string raw, string expected)
    {
        StartupReportService.NormalizeImagePath(raw).Should().Be(expected);
    }

    /// <summary>
    /// Only the forms the kernel and SCM write are rewritten; a device path no drive letter maps to,
    /// a UNC path, a root-relative path, another root-less path, a drive-relative path, or a
    /// look-alike prefix is returned as is. (P5 review F5: this row used to pin
    /// <c>\Device\HarddiskVolume3\...</c> as untouched, which on the dev box is C: and now maps.)
    /// </summary>
    [Theory]
    [InlineData(@"\Device\HarddiskVolume9999\Windows\System32\drivers\x.sys")]
    [InlineData(@"\Device\wmcp-no-such-device\x.sys")]
    [InlineData(@"C:x.sys")]
    [InlineData(@"c:drivers\x.sys")]
    [InlineData(@"drivers\x.sys")]
    [InlineData(@"\\server\share\x.sys")]
    [InlineData(@"\Windows\System32\drivers\x.sys")]
    [InlineData(@"\SystemRootX\System32\drivers\x.sys")]
    [InlineData(@"System32x\drivers\x.sys")]
    [InlineData(@"SysWOW64\drivers\x.sys")]
    public void NormalizeImagePath_leaves_other_paths_untouched(string raw)
    {
        StartupReportService.NormalizeImagePath(raw).Should().Be(raw);
    }

    /// <summary>
    /// Service regression guard: a service ImagePath is a command line. Quotes around the
    /// executable with arguments after it (or a second quoted argument) are left for
    /// <c>CommandTarget.ResolveFullPath</c>; stripping them would glue the arguments onto the path.
    /// </summary>
    [Theory]
    [InlineData(@"""C:\Program Files\Vendor\svc.exe"" -k netsvcs")]
    [InlineData(@"""C:\Program Files\Vendor\svc.exe"" ""C:\Program Files\Vendor\cfg.ini""")]
    [InlineData(@"""C:\Program Files\Vendor\svc.exe")]
    [InlineData(@"C:\Windows\System32\svchost.exe -k netsvcs -p")]
    public void NormalizeImagePath_leaves_a_quoted_command_line_with_arguments_alone(string raw)
    {
        StartupReportService.NormalizeImagePath(raw).Should().Be(raw);
    }

    [Fact]
    public void NormalizeImagePath_strips_the_nt_prefix_from_a_quoted_path()
    {
        StartupReportService.NormalizeImagePath(@"""\??\C:\Vendor\x.sys""").Should().Be(@"C:\Vendor\x.sys");
    }

    // ---- P5 review F5: NT namespace forms and device paths ---------------------------------

    [Theory]
    [InlineData(@"\??\UNC\s\sh\x.sys", @"\\s\sh\x.sys")]
    [InlineData(@"\DosDevices\C:\x.sys", @"C:\x.sys")]
    [InlineData(@"\GLOBAL??\C:\x.sys", @"C:\x.sys")]
    [InlineData(@"\Global??\C:\x.sys", @"C:\x.sys")]
    public void NormalizeImagePath_maps_nt_namespace_prefixes_to_win32_paths(string raw, string expected)
    {
        StartupReportService.NormalizeImagePath(raw).Should().Be(expected);
    }

    [Fact]
    public void NormalizeImagePath_maps_SystemRoot_alone_to_the_windows_directory()
    {
        StartupReportService.NormalizeImagePath(@"\SystemRoot").Should()
            .BeEquivalentTo(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }

    /// <summary>
    /// <c>\Device\HarddiskVolumeN\...</c> maps to the drive letter whose QueryDosDevice target is
    /// that device. The device name of the real system drive is computed here, so the row holds on
    /// any machine: the device form of <c>%windir%\System32\drivers\null.sys</c> maps back to it.
    /// </summary>
    [Fact]
    public void NormalizeImagePath_maps_a_device_volume_path_back_to_its_drive_letter()
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string win32 = Path.Combine(win, "System32", "drivers", "null.sys");
        string device = P5Seams.DeviceOf(P5Seams.SystemDrive);            // e.g. \Device\HarddiskVolume3
        string devicePath = device + win32[P5Seams.SystemDrive.Length..];   // \Device\HarddiskVolume3\Windows\...

        StartupReportService.NormalizeImagePath(devicePath).Should().BeEquivalentTo(win32);
    }

    /// <summary>The volume match is on a whole path component: HarddiskVolume3 must not claim HarddiskVolume30.</summary>
    [Fact]
    public void NormalizeImagePath_does_not_map_a_longer_volume_number_to_the_system_drive()
    {
        string device = P5Seams.DeviceOf(P5Seams.SystemDrive);
        string raw = device + @"0\wmcp-x.sys";

        StartupReportService.NormalizeImagePath(raw).Should().NotStartWithEquivalentOf(P5Seams.SystemDrive);
    }
}
