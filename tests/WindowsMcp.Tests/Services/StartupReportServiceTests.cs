using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Startup;
using WindowsMcp.Tests.Startup;
using Xunit;

namespace WindowsMcp.Tests.Services;

[Trait("Category", "Unit")]
public class StartupReportServiceTests
{
    private const string RunHkcu = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
    private const string ApprovedHkcu = "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\Run";

    private sealed class Fakes
    {
        public readonly Mock<IProcessService> Process = new();
        public readonly Mock<IRegistryService> Registry = new();
        public readonly Mock<IServiceControlService> Services = new();
        public readonly Mock<ITaskSchedulerService> Tasks = new();
        public readonly Mock<IFileSystemService> Fs = new();
        public readonly Mock<ILspEnumerator> Lsp = new();
        public readonly Mock<IAuthenticodeInspector> Auth = new();
        public readonly Mock<IShortcutResolver> Shortcuts = new();

        public Fakes()
        {
            Process.Setup(x => x.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ProcessDto>());
            Registry.Setup(x => x.EnumerateValuesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<RegistryValueDto>());
            Registry.Setup(x => x.EnumerateSubKeysAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<string>());
            Registry.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RegistryValueDto("p", "ImagePath", null, "String"));
            Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceDto>());
            Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ServiceDto>());
            Tasks.Setup(x => x.ListDetailedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ScheduledTaskDetailDto>());
            Fs.Setup(x => x.ReadTextAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("");
            // C-1 R4-5: the listing is bounded now, so the startup scan takes FileListing.Entries.
            Fs.Setup(x => x.ListAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                    It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FileListing(Array.Empty<FileEntry>(), false, int.MaxValue));
            Lsp.Setup(x => x.Enumerate()).Returns(Array.Empty<LspProviderDto>());
            Auth.Setup(x => x.Inspect(It.IsAny<string?>())).Returns(new AuthenticodeInfo(false, null));
            Shortcuts.Setup(x => x.ResolveTarget(It.IsAny<string>())).Returns<string>(p => p);
        }

        public StartupReportService Build() => new(
            Process.Object, Registry.Object, Services.Object, Tasks.Object,
            Fs.Object, Lsp.Object, Auth.Object, Shortcuts.Object);

        /// <summary>P7: through the internal seam that takes the COM-handler resolver.</summary>
        internal StartupReportService Build(ComHandlerResolver resolver) => new(
            Process.Object, Registry.Object, Services.Object, Tasks.Object,
            Fs.Object, Lsp.Object, Auth.Object, Shortcuts.Object, resolver);
    }

    [Fact]
    public async Task RunEntries_join_StartupApproved_for_enabled_state()
    {
        var f = new Fakes();
        f.Registry.Setup(x => x.EnumerateValuesAsync("HKCU", RunHkcu, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new RegistryValueDto(RunHkcu, "Zoom", "zoom.exe", "String"),
                new RegistryValueDto(RunHkcu, "Keep", "keep.exe", "String"),
            });
        f.Registry.Setup(x => x.EnumerateValuesAsync("HKCU", ApprovedHkcu, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new RegistryValueDto(ApprovedHkcu, "Zoom", new byte[] { 3, 0, 0, 0 }, "Binary") });

        var report = await f.Build().BuildAsync();

        report.RunEntries.Single(e => e.Name == "Zoom" && e.Hive == "HKCU").Enabled.Should().BeFalse();
        report.RunEntries.Single(e => e.Name == "Keep" && e.Hive == "HKCU").Enabled.Should().BeTrue();
        report.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task WowRun_entries_use_the_standard_StartupApproved_key()
    {
        const string wowRun = "Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Run";
        var f = new Fakes();
        f.Registry.Setup(x => x.EnumerateValuesAsync("HKLM", wowRun, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new RegistryValueDto(wowRun, "OldApp", "old.exe", "String") });
        // The disabled flag lives in the single (non-WOW) StartupApproved\Run key under HKLM.
        f.Registry.Setup(x => x.EnumerateValuesAsync("HKLM", ApprovedHkcu, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new RegistryValueDto(ApprovedHkcu, "OldApp", new byte[] { 3, 0, 0, 0 }, "Binary") });

        var report = await f.Build().BuildAsync();

        report.RunEntries.Single(e => e.Name == "OldApp").Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Services_only_includes_autostart_and_applies_signer()
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ServiceDto("AutoSvc", "Auto Service", "Running", "Automatic"),
            new ServiceDto("ManualSvc", "Manual Service", "Stopped", "Manual"),
        });
        f.Auth.Setup(x => x.Inspect(It.IsAny<string?>())).Returns(new AuthenticodeInfo(true, "CN=Test"));

        var report = await f.Build().BuildAsync();

        report.Services.Should().ContainSingle(s => s.Name == "AutoSvc");
        report.Services.Should().NotContain(s => s.Name == "ManualSvc");
        report.Services.Single().Trusted.Should().BeTrue();
    }

    [Theory]
    [InlineData("Automatic")]
    [InlineData("Boot")]
    [InlineData("System")]
    [InlineData("Unknown")]
    public async Task Services_includes_autostart_and_unclassifiable_start_types(string startType)
    {
        // A security report must not silently drop a service it cannot classify: "Unknown" (start
        // type unreadable from both the SCM and the registry) is listed alongside the autostarts.
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ServiceDto("TargetSvc", "Target Service", "Running", startType),
            new ServiceDto("ManualSvc", "Manual Service", "Stopped", "Manual"),
        });

        var report = await f.Build().BuildAsync();

        report.Services.Should().ContainSingle();
        var entry = report.Services.Single();
        entry.Name.Should().Be("TargetSvc");
        entry.DisplayName.Should().Be("Target Service");
        entry.Status.Should().Be("Running");
        entry.StartType.Should().Be(startType);
        report.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Services_unknown_start_type_entry_is_kept_with_or_without_a_readable_ImagePath()
    {
        // A service whose config the caller cannot read often has an unreadable Services key too:
        // the entry must stay in the report with a null BinaryPath, not vanish or fail the section.
        const string svcKey = "SYSTEM\\CurrentControlSet\\Services\\";
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ServiceDto("Readable", "Readable Service", "Running", "Unknown"),
            new ServiceDto("Locked", "Locked Service", "Running", "Unknown"),
        });
        f.Registry.Setup(x => x.GetAsync("HKLM", svcKey + "Readable", "ImagePath", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryValueDto(svcKey + "Readable", "ImagePath", @"C:\wmcp-nope\readable.exe", "String"));
        f.Registry.Setup(x => x.GetAsync("HKLM", svcKey + "Locked", "ImagePath", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("Access to the registry key is denied."));

        var report = await f.Build().BuildAsync();

        report.Services.Select(s => s.Name).Should().BeEquivalentTo("Readable", "Locked");
        report.Services.Single(s => s.Name == "Readable").BinaryPath.Should().Be(@"C:\wmcp-nope\readable.exe");
        var locked = report.Services.Single(s => s.Name == "Locked");
        locked.BinaryPath.Should().BeNull();
        locked.StartType.Should().Be("Unknown");
        report.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Manual")]
    [InlineData("Disabled")]
    public async Task Services_excludes_manual_and_disabled_start_types(string startType)
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ServiceDto("OffSvc", "Off Service", "Stopped", startType),
            new ServiceDto("AutoSvc", "Auto Service", "Running", "Automatic"),
        });

        var report = await f.Build().BuildAsync();

        report.Services.Should().NotContain(s => s.Name == "OffSvc");
        report.Services.Should().ContainSingle(s => s.Name == "AutoSvc");
    }

    [Fact]
    public async Task Tasks_includes_logon_or_missing_target_and_excludes_the_rest()
    {
        var f = new Fakes();
        string realExe = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        f.Tasks.Setup(x => x.ListDetailedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ScheduledTaskDetailDto("Logon", "\\Logon", "Ready", realExe, null, new[] { "Logon" }),
            new ScheduledTaskDetailDto("TimeOnly", "\\TimeOnly", "Ready", realExe, null, new[] { "Daily" }),
            new ScheduledTaskDetailDto("Dead", "\\Dead", "Ready", @"C:\nope\missing_wmcp.exe", null, new[] { "Daily" }),
        });

        var report = await f.Build().BuildAsync();

        report.ScheduledTasks.Select(t => t.Path).Should().BeEquivalentTo("\\Logon", "\\Dead");
        report.ScheduledTasks.Single(t => t.Path == "\\Dead").TargetExists.Should().BeFalse();
    }

    [Fact]
    public async Task Task_with_no_exec_action_is_not_marked_missing_target()
    {
        var f = new Fakes();
        f.Tasks.Setup(x => x.ListDetailedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            // COM-handler logon task: no ExecAction => ActionPath null.
            new ScheduledTaskDetailDto("ComTask", "\\MS\\ComTask", "Ready", null, null, new[] { "Logon" }),
        });

        var report = await f.Build().BuildAsync();

        report.ScheduledTasks.Single(t => t.Path == "\\MS\\ComTask").TargetExists.Should().BeTrue();
    }

    [Fact]
    public async Task ControlPanel_scans_System32_for_cpl_files_not_just_the_registry()
    {
        // Registry Cpls key is empty (default mock), so any applets come from the filesystem scan.
        var report = await new Fakes().Build().BuildAsync();

        report.ControlPanelApplets.Should().Contain(a =>
            a.Source == "System32" && a.Path.EndsWith(".cpl", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Accessibility_reports_only_real_exe_ATs_not_setting_codes()
    {
        const string atKey = "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Accessibility\\ATs";
        var f = new Fakes();
        f.Registry.Setup(x => x.EnumerateSubKeysAsync("HKLM", atKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { "narrator", "animations" });
        f.Registry.Setup(x => x.GetAsync("HKLM", $"{atKey}\\narrator", "StartExe", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryValueDto(atKey, "StartExe", "C:\\Windows\\System32\\Narrator.exe", "String"));
        f.Registry.Setup(x => x.GetAsync("HKLM", $"{atKey}\\animations", "StartExe", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryValueDto(atKey, "StartExe", "13", "String"));   // setting code, not an exe

        var report = await f.Build().BuildAsync();

        report.AccessibilityTools.Select(a => a.Name).Should().BeEquivalentTo("narrator");
    }

    [Fact]
    public async Task Proxy_parses_proxyenable_stored_as_a_string_dword()
    {
        const string internetSettings = "Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";
        var f = new Fakes();
        f.Registry.Setup(x => x.GetAsync("HKCU", internetSettings, "ProxyEnable", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryValueDto(internetSettings, "ProxyEnable", "1", "String"));   // string, not int

        var report = await f.Build().BuildAsync();

        report.BrowserProxy.Should().Contain(p => p.Hive == "HKCU" && p.ProxyEnable);
    }

    [Fact]
    public async Task Section_failure_is_isolated_and_other_sections_still_populate()
    {
        var f = new Fakes();
        f.Process.Setup(x => x.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        f.Lsp.Setup(x => x.Enumerate()).Returns(new[] { new LspProviderDto(1, "MSAFD", @"C:\x.dll") });

        var report = await f.Build().BuildAsync(includeProcesses: true);

        report.Processes.Should().BeEmpty();
        report.Errors.Should().Contain(e => e.StartsWith("processes:"));
        report.Lsp.Should().ContainSingle(p => p.ProtocolName == "MSAFD");
    }

    // ---- P5 SVC-4: the drivers section ------------------------------------------------------

    private const string SvcKey = "SYSTEM\\CurrentControlSet\\Services\\";

    private static string Win => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static void ImagePath(Fakes f, string name, string? value) =>
        f.Registry.Setup(x => x.GetAsync("HKLM", SvcKey + name, "ImagePath", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegistryValueDto(SvcKey + name, "ImagePath", value, "ExpandString"));

    [Fact]
    public async Task Drivers_keeps_load_at_boot_start_types()
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ServiceDto("BootDrv", "Boot Driver", "Running", "Boot"),
            new ServiceDto("SystemDrv", "System Driver", "Running", "System"),
            new ServiceDto("AutoDrv", "Auto Driver", "Running", "Automatic"),
            new ServiceDto("UnknownDrv", "Unknown Driver", "Running", "Unknown"),
            new ServiceDto("ManualDrv", "Manual Driver", "Stopped", "Manual"),
            new ServiceDto("DisabledDrv", "Disabled Driver", "Stopped", "Disabled"),
        });

        var report = await f.Build().BuildAsync();

        report.Drivers.Select(d => d.Name).Should().BeEquivalentTo("BootDrv", "SystemDrv", "AutoDrv", "UnknownDrv");
        var boot = report.Drivers.Single(d => d.Name == "BootDrv");
        boot.DisplayName.Should().Be("Boot Driver");
        boot.Status.Should().Be("Running");
        boot.StartType.Should().Be("Boot");
        report.Errors.Should().BeEmpty();
        f.Services.Verify(x => x.ListDriversAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Drivers_are_a_separate_section_and_leave_services_unchanged()
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("AutoSvc", "Auto Service", "Running", "Automatic") });
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("BootDrv", "Boot Driver", "Running", "Boot") });

        var report = await f.Build().BuildAsync();

        report.Services.Select(s => s.Name).Should().Equal("AutoSvc");
        report.Drivers.Select(d => d.Name).Should().Equal("BootDrv");
    }

    [Theory]
    [InlineData(@"\SystemRoot\System32\kernel32.dll")]
    [InlineData(@"System32\kernel32.dll")]
    [InlineData(@"\??\{win}\System32\kernel32.dll")]
    public async Task Drivers_check_the_signature_of_the_normalized_image_path(string raw)
    {
        // kernel32.dll stands in for a driver image that exists on every Windows machine.
        string expected = Path.Combine(Win, "System32", "kernel32.dll");
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Drv", "Driver", "Running", "System") });
        ImagePath(f, "Drv", raw.Replace("{win}", Win));
        f.Auth.Setup(x => x.Inspect(It.Is<string?>(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase))))
            .Returns(new AuthenticodeInfo(true, "CN=Microsoft Windows"));

        var report = await f.Build().BuildAsync();

        var drv = report.Drivers.Single();
        drv.ImagePath.Should().BeEquivalentTo(expected);
        drv.TargetExists.Should().BeTrue();
        drv.Trusted.Should().BeTrue("the catalog-aware inspector is asked about the resolved absolute path");
        drv.Signer.Should().Be("CN=Microsoft Windows");
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase))), Times.Once);
    }

    [Fact]
    public async Task Drivers_with_a_missing_image_are_marked_missing()
    {
        string missing = $@"\SystemRoot\System32\drivers\wmcp-missing-{Guid.NewGuid():N}.sys";
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Gone", "Gone Driver", "Stopped", "System") });
        ImagePath(f, "Gone", missing);

        var report = await f.Build().BuildAsync();

        var gone = report.Drivers.Single();
        gone.TargetExists.Should().BeFalse();
        gone.ImagePath.Should().StartWithEquivalentOf(Win).And.EndWith(".sys");
    }

    /// <summary>
    /// Added requirement (not in the plan's table): a driver with no ImagePath VALUE is loaded by the
    /// kernel from <c>\SystemRoot\System32\drivers\&lt;name&gt;.sys</c>. On the dev box Beep, CimFS,
    /// Msfs, Npfs, Null and Wof have none; treating them as unreadable would flag six in-box drivers
    /// on a clean machine, against "the summary grows by nothing when all drivers are trusted".
    /// </summary>
    [Fact]
    public async Task Drivers_without_an_ImagePath_value_resolve_to_the_kernel_default_path()
    {
        string expected = Path.Combine(Win, "System32", "drivers", "Null.sys");
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Null", "Null", "Running", "System") });
        ImagePath(f, "Null", null);

        var report = await f.Build().BuildAsync();

        report.Drivers.Single().ImagePath.Should().BeEquivalentTo(expected);
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase))), Times.Once);
    }

    [Fact]
    public async Task Drivers_with_an_unreadable_services_key_are_kept_with_no_image_path()
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Locked", "Locked Driver", "Running", "Unknown") });
        f.Registry.Setup(x => x.GetAsync("HKLM", SvcKey + "Locked", "ImagePath", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("Access to the registry key is denied."));

        var report = await f.Build().BuildAsync();

        var locked = report.Drivers.Single();
        locked.Name.Should().Be("Locked");
        locked.ImagePath.Should().BeNull("nothing was read, so nothing was signature-checked");
        locked.Trusted.Should().BeFalse();
        report.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Drivers_section_failure_is_isolated()
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("AutoSvc", "Auto Service", "Running", "Automatic") });
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GetDevices failed"));

        var report = await f.Build().BuildAsync();

        report.Drivers.Should().BeEmpty();
        report.Errors.Should().ContainSingle(e => e.StartsWith("drivers:") && e.Contains("GetDevices failed"));
        report.Services.Should().ContainSingle(s => s.Name == "AutoSvc");
    }

    [Fact]
    public async Task Services_signature_path_is_unchanged_for_a_quoted_command_line()
    {
        // Regression guard for extending NormalizeImagePath: a service command line still resolves to its exe.
        string exe = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Quoted", "Quoted Service", "Running", "Automatic") });
        ImagePath(f, "Quoted", $"\"{exe}\" -k netsvcs");

        await f.Build().BuildAsync();

        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, exe, StringComparison.OrdinalIgnoreCase))), Times.Once);
    }

    // ---- GREEN close-out: the drivers section's edges ----------------------------------------

    private static Fakes OneDriver(string name, string startType = "System")
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto(name, name + " Driver", "Running", startType) });
        return f;
    }

    [Fact]
    public async Task Drivers_with_a_missing_image_are_not_signature_checked()
    {
        string missing = $@"\SystemRoot\System32\drivers\wmcp-missing-{Guid.NewGuid():N}.sys";
        var f = OneDriver("Gone");
        ImagePath(f, "Gone", missing);

        var report = await f.Build().BuildAsync();

        var gone = report.Drivers.Single();
        gone.TargetExists.Should().BeFalse();
        gone.Trusted.Should().BeFalse();
        gone.Signer.Should().BeNull();
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => p != null && p.Contains("wmcp-missing-"))), Times.Never,
            "there is no file to inspect");
    }

    /// <summary>Both access-denied shapes the registry can raise mean "unreadable": no path, no signature check.</summary>
    [Theory]
    [InlineData("unauthorized")]
    [InlineData("security")]
    public async Task Drivers_with_a_denied_services_key_are_unreadable(string kind)
    {
        Exception denied = kind == "security"
            ? new System.Security.SecurityException("Requested registry access is not allowed.")
            : new UnauthorizedAccessException("Access to the registry key is denied.");
        var f = OneDriver("Locked", "Unknown");
        f.Registry.Setup(x => x.GetAsync("HKLM", SvcKey + "Locked", "ImagePath", It.IsAny<CancellationToken>()))
            .ThrowsAsync(denied);

        var report = await f.Build().BuildAsync();

        var locked = report.Drivers.Single();
        locked.Should().Be(new StartupDriverEntry("Locked", "Locked Driver", "Running", "Unknown", null, false, false, null));
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => p != null && p.Contains("Locked", StringComparison.OrdinalIgnoreCase))), Times.Never);
        report.Errors.Should().BeEmpty();
    }

    /// <summary>
    /// A missing ImagePath VALUE (the real RegistryService throws IOException from GetValueKind), a
    /// missing key (KeyNotFoundException) or any other read failure that is not a denial falls back
    /// to the kernel default, System32\drivers\&lt;name&gt;.sys.
    /// </summary>
    [Theory]
    [InlineData("io")]
    [InlineData("keynotfound")]
    [InlineData("invalidop")]
    public async Task Drivers_whose_image_path_read_fails_otherwise_use_the_kernel_default(string kind)
    {
        Exception failure = kind switch
        {
            "io" => new IOException("The system cannot find the file specified."),
            "keynotfound" => new KeyNotFoundException("Registry path not found"),
            _ => new InvalidOperationException("odd"),
        };
        string expected = Path.Combine(Environment.SystemDirectory, "drivers", "Null.sys");
        var f = OneDriver("Null");
        f.Registry.Setup(x => x.GetAsync("HKLM", SvcKey + "Null", "ImagePath", It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var report = await f.Build().BuildAsync();

        var nul = report.Drivers.Single();
        nul.ImagePath.Should().BeEquivalentTo(expected);
        nul.TargetExists.Should().BeTrue();
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase))), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Drivers_with_a_blank_image_path_use_the_kernel_default(string blank)
    {
        string expected = Path.Combine(Environment.SystemDirectory, "drivers", "Null.sys");
        var f = OneDriver("Null");
        ImagePath(f, "Null", blank);

        var report = await f.Build().BuildAsync();

        report.Drivers.Single().ImagePath.Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// Consequence of sharing the normalizer: a service whose ImagePath uses the kernel's
    /// \SystemRoot\ form is now checked at the real path instead of being passed to the signature
    /// check as an unresolvable rooted path (null).
    /// </summary>
    [Fact]
    public async Task Services_with_a_SystemRoot_image_path_are_checked_at_the_resolved_path()
    {
        string exe = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var f = new Fakes();
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("SysRoot", "SysRoot Service", "Running", "Automatic") });
        ImagePath(f, "SysRoot", @"\SystemRoot\System32\kernel32.dll");

        var report = await f.Build().BuildAsync();

        report.Services.Single().BinaryPath.Should().Be(@"\SystemRoot\System32\kernel32.dll", "the raw ImagePath is what the report shows");
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, exe, StringComparison.OrdinalIgnoreCase))), Times.Once);
    }

    // ---- P5 review F5: driver image paths that are not fully qualified ---------------------

    /// <summary>
    /// A path still not fully qualified after normalizing (drive-relative, an unmapped device, a
    /// root-relative path) is reported as is with TargetExists=false: the kernel would not resolve it
    /// against %windir% or the server's current directory, so neither does the report.
    /// </summary>
    [Theory]
    [InlineData(@"\Device\wmcp-no-such-device\x.sys")]
    [InlineData(@"\Device\HarddiskVolume9999\Windows\System32\drivers\null.sys")]
    [InlineData(@"\Windows\System32\drivers\null.sys")]
    public async Task Drivers_with_a_path_that_is_not_fully_qualified_are_not_put_under_windir(string raw)
    {
        var f = OneDriver("Odd");
        ImagePath(f, "Odd", raw);

        var report = await f.Build().BuildAsync();

        var odd = report.Drivers.Single();
        odd.ImagePath.Should().Be(raw, "an unresolvable path is shown as the registry has it");
        odd.ImagePath.Should().NotStartWithEquivalentOf(Win);
        odd.TargetExists.Should().BeFalse();
        odd.Trusted.Should().BeFalse();
        f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => p != null && p.EndsWith("null.sys", StringComparison.OrdinalIgnoreCase))), Times.Never);
    }

    /// <summary>
    /// A drive-relative path (<c>D:x.sys</c>) or a root-relative one (<c>\dir\x.sys</c>) is never
    /// probed against the server's current drive or directory. The file is created in the test
    /// process's current directory, so a probe that resolved either form would find it.
    /// </summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("drive-relative")]
    [InlineData("root-relative")]
    public async Task Drivers_with_a_drive_or_root_relative_path_are_not_resolved_against_the_current_directory(string form)
    {
        string cwd = Environment.CurrentDirectory;
        string file = $"wmcp-drive-relative-{Guid.NewGuid():N}.sys";
        string bait = Path.Combine(cwd, file);
        File.WriteAllText(bait, "not a driver");
        try
        {
            string raw = form == "drive-relative"
                ? cwd[..2] + file      // e.g. D:wmcp-drive-relative-....sys
                : bait[2..];           // e.g. \NewDevelopment\...\wmcp-drive-relative-....sys
            var f = OneDriver("Rel");
            ImagePath(f, "Rel", raw);

            var report = await f.Build().BuildAsync();

            var rel = report.Drivers.Single();
            rel.ImagePath.Should().Be(raw);
            rel.TargetExists.Should().BeFalse("the kernel has no current directory to resolve it against");
            f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => p != null && p.Contains(file))), Times.Never);
        }
        finally
        {
            try { File.Delete(bait); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Drivers_with_a_root_less_relative_path_are_put_under_windir()
    {
        string file = $"wmcp-rootless-{Guid.NewGuid():N}.sys";
        var f = OneDriver("RootLess");
        ImagePath(f, "RootLess", @"Temp\" + file);

        var report = await f.Build().BuildAsync();

        var d = report.Drivers.Single();
        d.ImagePath.Should().BeEquivalentTo(Path.Combine(Win, "Temp", file), "the kernel loads a root-less path from under %SystemRoot%");
        d.TargetExists.Should().BeFalse();
    }

    [Fact]
    public async Task Drivers_with_a_device_path_on_the_system_volume_resolve_to_the_drive_letter()
    {
        string expected = Path.Combine(Win, "System32", "kernel32.dll");
        string raw = P5Seams.DeviceOf(P5Seams.SystemDrive) + expected[P5Seams.SystemDrive.Length..];
        var f = OneDriver("Dev");
        ImagePath(f, "Dev", raw);
        f.Auth.Setup(x => x.Inspect(It.Is<string?>(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase))))
            .Returns(new AuthenticodeInfo(true, "CN=Microsoft Windows"));

        var report = await f.Build().BuildAsync();

        var d = report.Drivers.Single();
        d.ImagePath.Should().BeEquivalentTo(expected);
        d.TargetExists.Should().BeTrue();
        d.Trusted.Should().BeTrue();
    }

    // ---- P5 review F5: image existence is a probe; access denied is ImageUnreadable --------

    [Fact]
    public async Task Drivers_with_a_readable_image_are_not_unreadable()
    {
        var f = OneDriver("K32");
        ImagePath(f, "K32", @"\SystemRoot\System32\kernel32.dll");

        var report = await f.Build().BuildAsync();

        var d = report.Drivers.Single();
        d.TargetExists.Should().BeTrue();
        P5Seams.ImageUnreadable(d).Should().BeFalse();
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    public async Task Drivers_whose_image_or_its_directory_is_missing_are_missing_not_unreadable(string what)
    {
        string path = what == "file"
            ? Path.Combine(Win, "System32", "drivers", $"wmcp-missing-{Guid.NewGuid():N}.sys")
            : Path.Combine(Path.GetTempPath(), $"wmcp-startup-nodir-{Guid.NewGuid():N}", "x.sys");
        var f = OneDriver("Gone");
        ImagePath(f, "Gone", path);

        var report = await f.Build().BuildAsync();

        var d = report.Drivers.Single();
        d.TargetExists.Should().BeFalse();
        P5Seams.ImageUnreadable(d).Should().BeFalse("FileNotFound / DirectoryNotFound mean missing");
    }

    /// <summary>
    /// The image exists but the server may not read it: ImageUnreadable, no signature check (a
    /// failed check would read as UNTRUSTED), and not MISSING. A real file under a temp directory,
    /// with deny ACEs for the current user on the directory (list) and the file (read data and
    /// attributes); both are removed in finally.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Drivers_whose_image_is_access_denied_are_unreadable_and_not_signature_checked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "wmcp-startup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string image = Path.Combine(dir, "locked.sys");
        File.WriteAllText(image, "not a driver");
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var fileRule = new System.Security.AccessControl.FileSystemAccessRule(user,
            System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes
            | System.Security.AccessControl.FileSystemRights.ReadExtendedAttributes,
            System.Security.AccessControl.AccessControlType.Deny);
        var dirRule = new System.Security.AccessControl.FileSystemAccessRule(user,
            System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny);
        var fileInfo = new FileInfo(image);
        var dirInfo = new DirectoryInfo(dir);
        try
        {
            var fileSecurity = fileInfo.GetAccessControl();
            fileSecurity.AddAccessRule(fileRule);
            fileInfo.SetAccessControl(fileSecurity);
            var dirSecurity = dirInfo.GetAccessControl();
            dirSecurity.AddAccessRule(dirRule);
            dirInfo.SetAccessControl(dirSecurity);

            // Precondition: the ACEs really deny this process (not, e.g., bypassed by a privilege).
            ((Action)(() => File.GetAttributes(image))).Should().Throw<UnauthorizedAccessException>("setup: the deny ACEs must bite");

            var f = OneDriver("Locked");
            ImagePath(f, "Locked", image);

            var report = await f.Build().BuildAsync();

            var d = report.Drivers.Single();
            d.ImagePath.Should().BeEquivalentTo(image);
            P5Seams.ImageUnreadable(d).Should().BeTrue("access denied is not a missing file");
            d.Trusted.Should().BeFalse();
            d.Signer.Should().BeNull();
            f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => p != null && p.Contains("locked.sys", StringComparison.OrdinalIgnoreCase))), Times.Never,
                "an image that could not be read is not signature-checked");
        }
        finally
        {
            try
            {
                var dirSecurity = dirInfo.GetAccessControl();
                dirSecurity.RemoveAccessRuleSpecific(dirRule);
                dirInfo.SetAccessControl(dirSecurity);
                var fileSecurity = fileInfo.GetAccessControl();
                fileSecurity.RemoveAccessRuleSpecific(fileRule);
                fileInfo.SetAccessControl(fileSecurity);
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // ---- P5 review F6: a fully quoted service ImagePath stays quoted for ResolveFullPath ---
    // NormalizeImagePath unquotes a fully quoted path (right for drivers); the services section then
    // handed the bare path to CommandTarget.ResolveFullPath, which cuts an unquoted path at its first
    // space or its first ".exe". Real files under a temp directory, since ResolveFullPath checks them.

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(@"Program Files\V\svc.bin", null)]
    [InlineData(@"Tools\setup.exe-files\svc.exe", @"Tools\setup.exe")]
    public async Task Services_fully_quoted_image_path_reaches_the_signature_check_whole(string relative, string? decoy)
    {
        string root = Path.Combine(Path.GetTempPath(), "wmcp-startup-" + Guid.NewGuid().ToString("N"));
        try
        {
            string exe = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllText(exe, "svc");
            string? decoyPath = decoy is null ? null : Path.Combine(root, decoy);
            if (decoyPath is not null)
                File.WriteAllText(decoyPath, "decoy");   // what a cut at the first ".exe" would find
            var f = new Fakes();
            f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new[] { new ServiceDto("Quoted", "Quoted Service", "Running", "Automatic") });
            ImagePath(f, "Quoted", $"\"{exe}\"");

            await f.Build().BuildAsync();

            f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, exe, StringComparison.OrdinalIgnoreCase))), Times.Once,
                "the quoted path is one path, spaces and inner \".exe\" included");
            if (decoyPath is not null)
                f.Auth.Verify(x => x.Inspect(It.Is<string?>(p => string.Equals(p, decoyPath, StringComparison.OrdinalIgnoreCase))), Times.Never);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Report-level guard for F1: a registry-only driver (NotLoaded) that loads automatically is kept.</summary>
    [Fact]
    public async Task Drivers_keeps_a_registry_only_driver_that_loads_automatically()
    {
        var f = new Fakes();
        f.Services.Setup(x => x.ListDriversAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Ghost", "Ghost Driver", "NotLoaded", "Automatic") });

        var report = await f.Build().BuildAsync();

        report.Drivers.Should().ContainSingle().Which.Status.Should().Be("NotLoaded");
    }

    // ---- P7 SR-1: COM-handler tasks ----------------------------------------------------------
    // The resolver comes in through the internal seam over a fake registry (ComFakes.cs); its own
    // rules are ComHandlerResolverTests. These rows pin what the service does with the result.

    private static ComHandlerResolver Resolver(FakeComRegistry reg, FakeComInspector? ins = null) =>
        new(reg, (ins ?? new FakeComInspector()).Inspect);

    private static FakeComRegistry MachineOnly(string value = P7Com.MachineDllRaw) =>
        new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), value);

    private static void Tasks(Fakes f, params ScheduledTaskDetailDto[] tasks) =>
        f.Tasks.Setup(x => x.ListDetailedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(tasks);

    [Fact]
    public async Task Com_handler_class_id_reaches_the_entry()
    {
        var f = new Fakes();
        Tasks(f, P7Com.ComTaskDto());

        var report = await f.Build(Resolver(MachineOnly())).BuildAsync();

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.ComClassId.Should().Be(P7Com.Id);
        entry.ActionArguments.Should().Be($"(COM handler {P7Com.Id})");
        entry.ComResolution.Should().NotBeNull();
    }

    [Fact]
    public async Task Com_handler_task_resolves_to_its_dll()
    {
        // The DLL does not exist on disk: TargetExists, Trusted and Signer come from the resolver's
        // effective inspection, not from a File.Exists or the report's own signature check.
        var f = new Fakes();
        Tasks(f, P7Com.ComTaskDto());
        var reg = MachineOnly(@"%SystemRoot%\System32\x.dll");

        var report = await f.Build(Resolver(reg)).BuildAsync();

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.ActionPath.Should().Be(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\x.dll"));
        entry.ComResolution!.Source.Should().Be("machine");
        entry.ComResolution.Certain.Should().BeTrue();
        entry.TargetExists.Should().BeTrue();
        entry.Trusted.Should().BeTrue();
        entry.Signer.Should().Be("Microsoft Windows");
    }

    [Theory]
    [InlineData("elevated", "elevated task; whether a per-user registration applies is not established")]
    [InlineData("group", "per-user override in a loaded profile")]
    [InlineData("unknown-principal", "principal could not be resolved to a SID")]
    public async Task Com_handler_principal_and_elevation_reach_the_resolver(string scenario, string reason)
    {
        var f = new Fakes();
        var reg = MachineOnly();
        ScheduledTaskDetailDto task;
        switch (scenario)
        {
            case "elevated":
                reg.Set(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll);
                task = P7Com.ComTaskDto(elevated: true);
                break;
            case "group":
                reg.LoadedUser(P7Com.SidA).Set(FakeComRegistry.UserRoot(P7Com.SidA), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll);
                task = P7Com.ComTaskDto(principalSid: P7Com.UsersGroup, isGroup: true);
                break;
            default:
                task = P7Com.ComTaskDto(principalSid: null);
                break;
        }
        Tasks(f, task);

        var report = await f.Build(Resolver(reg)).BuildAsync();

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.ComResolution!.Certain.Should().BeFalse();
        entry.ComResolution.Reason.Should().Be(reason);
        entry.Trusted.Should().BeNull();
        entry.Signer.Should().BeNull();
        entry.TargetExists.Should().BeFalse("an uncertain entry has no effective inspection");
    }

    [Fact]
    public async Task Unresolved_com_handler_entry_has_no_path_and_no_target()
    {
        var f = new Fakes();
        Tasks(f, P7Com.ComTaskDto());
        var reg = new FakeComRegistry().Root(FakeComRegistry.UserRoot(P7Com.UserSid));

        var report = await f.Build(Resolver(reg)).BuildAsync();

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.ActionPath.Should().BeNull();
        entry.ComClassId.Should().Be(P7Com.Id);
        entry.ActionArguments.Should().Be($"(COM handler {P7Com.Id})");
        entry.TargetExists.Should().BeFalse();
        entry.ComResolution!.Source.Should().Be("unresolved");
        report.Flagged.Should().ContainSingle(e => e.Kind == "task").Which.Tag.Should().Be("UNREADABLE");
    }

    [Fact]
    public async Task Uncertain_com_handler_serializes_null_trust()
    {
        var f = new Fakes();
        string exe = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var reg = MachineOnly();   // UserSid's hive is loaded; OtherSid's is not
        Tasks(f,
            P7Com.ComTaskDto(principalSid: P7Com.OtherSid, path: @"\P7\Uncertain"),
            P7Com.ComTaskDto(path: @"\P7\Certain"),
            new ScheduledTaskDetailDto("Exec", @"\P7\Exec", "Ready", exe, null, new[] { "Logon" }, ActionKind: "exec"));

        var report = await f.Build(Resolver(reg)).BuildAsync();

        // The entry's own Trusted / Signer, not the nested candidate verdicts: an uncertain entry's
        // ComResolution.MachineCandidate and Candidates[] legitimately carry "Trusted":true|false.
        System.Text.Json.JsonElement Top(string path, string property)
        {
            string json = System.Text.Json.JsonSerializer.Serialize(report.ScheduledTasks.Single(t => t.Path == path));
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.GetProperty(property).Clone();
        }
        Top(@"\P7\Uncertain", "Trusted").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "written as null, not omitted and not a boolean");
        Top(@"\P7\Uncertain", "Signer").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        Top(@"\P7\Uncertain", "ComResolution").GetProperty("MachineCandidate").GetProperty("Trusted").ValueKind
            .Should().Be(System.Text.Json.JsonValueKind.True, "the internal verdict lives only under machineCandidate");
        Top(@"\P7\Certain", "Trusted").ValueKind.Should().Be(System.Text.Json.JsonValueKind.True);
        Top(@"\P7\Exec", "Trusted").ValueKind.Should().Be(System.Text.Json.JsonValueKind.False, "an exec task still serializes a boolean");
        Top(@"\P7\Exec", "ComResolution").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        System.Text.Json.JsonSerializer.Serialize(report).Should().Contain("\"ComResolution\":{");
    }

    [Fact]
    public async Task Exec_task_is_not_sent_to_the_com_resolver()
    {
        var f = new Fakes();
        string exe = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var reg = MachineOnly();
        Tasks(f,
            new ScheduledTaskDetailDto("Exec", @"\P7\Exec", "Ready", exe, "/x", new[] { "Logon" }, ActionKind: "exec", PrincipalSid: P7Com.UserSid),
            new ScheduledTaskDetailDto("None", @"\P7\None", "Ready", null, null, new[] { "Logon" }, ActionKind: "other"));

        var report = await f.Build(Resolver(reg)).BuildAsync();

        reg.Reads.Should().BeEmpty("only a comHandler task with a class id is resolved");
        var exec = report.ScheduledTasks.Single(t => t.Path == @"\P7\Exec");
        exec.ActionPath.Should().Be(exe);
        exec.ActionArguments.Should().Be("/x");
        exec.ComClassId.Should().BeNull();
        exec.ComResolution.Should().BeNull();
        exec.Trusted.Should().NotBeNull();
        var none = report.ScheduledTasks.Single(t => t.Path == @"\P7\None");
        none.TargetExists.Should().BeTrue("a task with no action at all is still not 'missing'");
        report.Flagged.Should().NotContain(e => e.Line.Contains(@"\P7\None"));
    }

    // ---- P7 SR-2: the report carries its ranked findings -------------------------------------

    [Fact]
    public async Task Json_has_severity_on_flagged_entries()
    {
        var f = new Fakes();
        f.Registry.Setup(x => x.EnumerateValuesAsync("HKCU", RunHkcu, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new RegistryValueDto(RunHkcu, "Evil", @"C:\Users\x\wmcp-p7-evil.exe", "String") });

        var report = await f.Build().BuildAsync();

        // (The unit fakes leave the real System32 *.cpl scan in place, so cpl lines are flagged too.)
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "run").Subject;
        flag.Tag.Should().Be("MISSING", "the file does not exist, so the line says [MISSING UNTRUSTED] and the tag is MISSING");
        flag.Line.Should().Be(@"[run] HKCU Evil = C:\Users\x\wmcp-p7-evil.exe  [MISSING UNTRUSTED]");
        flag.Severity.Should().Be("Medium");
        string json = System.Text.Json.JsonSerializer.Serialize(report);
        json.Should().Contain("\"Flagged\":[{");
        json.Should().Contain("\"Severity\":\"Medium\"");
        report.Flagged.Should().OnlyContain(e => e.Severity == "High" || e.Severity == "Medium" || e.Severity == "Low");
        System.Text.RegularExpressions.Regex.Matches(json, "\"Severity\"").Count.Should().Be(report.Flagged.Length,
            "severity is on flagged entries only, once each");
    }

    [Fact]
    public async Task BuildAsync_fills_Flagged_with_what_Collect_ranks()
    {
        var f = new Fakes();
        f.Registry.Setup(x => x.EnumerateValuesAsync("HKCU", RunHkcu, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new RegistryValueDto(RunHkcu, "A", @"C:\Users\x\wmcp-p7-a.exe", "String") });
        f.Services.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ServiceDto("Locked", "Locked", "Running", "Unknown") });

        var report = await f.Build().BuildAsync();

        var expected = StartupFlags.Collect(report with { Flagged = [] }, KnownFolders.Current);
        report.Flagged.Should().Equal(expected);
        report.Flagged.Should().Contain(e => e.Kind == "run").And.Contain(e => e.Kind == "service" && e.Tag == "UNREADABLE");
    }

    // ---- P7 GREEN: which COM tasks are listed, and the unresolved verdicts ------------------

    [Theory]
    [InlineData(true, true)]     // handler missing: listed even without a logon/boot trigger
    [InlineData(false, false)]   // handler present, daily only: not startup-relevant
    public async Task Com_task_without_a_startup_trigger_is_listed_only_when_its_handler_is_missing(bool missing, bool listed)
    {
        var f = new Fakes();
        var dto = P7Com.ComTaskDto() with { Triggers = new[] { "Daily" } };
        Tasks(f, dto);
        var ins = new FakeComInspector().With(P7Com.MachineDll, missing ? FakeComInspector.Missing : FakeComInspector.TrustedMs);

        var report = await f.Build(Resolver(MachineOnly(), ins)).BuildAsync();

        report.ScheduledTasks.Any(t => t.Path == dto.Path).Should().Be(listed);
        if (listed)
            report.Flagged.Should().ContainSingle(e => e.Kind == "task").Which.Tag.Should().Be("MISSING");
    }

    [Fact]
    public async Task Trusted_is_null_exactly_when_the_resolution_is_uncertain()
    {
        // Unresolved but certain (no registration anywhere): a definite "nothing to trust" (false).
        // Unresolved and uncertain (profile not loaded, no machine registration): no verdict (null).
        var f = new Fakes();
        Tasks(f,
            P7Com.ComTaskDto(path: @"\P7\CertainUnresolved"),
            P7Com.ComTaskDto(principalSid: P7Com.OtherSid, path: @"\P7\UncertainUnresolved"));
        var reg = new FakeComRegistry().Root(FakeComRegistry.UserRoot(P7Com.UserSid));

        var report = await f.Build(Resolver(reg)).BuildAsync();

        var certain = report.ScheduledTasks.Single(t => t.Path == @"\P7\CertainUnresolved");
        certain.ComResolution!.Certain.Should().BeTrue();
        certain.Trusted.Should().BeFalse();
        var uncertain = report.ScheduledTasks.Single(t => t.Path == @"\P7\UncertainUnresolved");
        uncertain.ComResolution!.Certain.Should().BeFalse();
        uncertain.Trusted.Should().BeNull();
        uncertain.ActionPath.Should().BeNull();
        report.Flagged.Where(e => e.Kind == "task").Should().HaveCount(2).And.OnlyContain(e => e.Tag == "UNREADABLE" && e.Severity == "Low");
        report.Flagged.Single(e => e.Line.Contains("UncertainUnresolved")).Line.Should().Contain("profile not loaded");
    }

    // ---- P7 review F11 / F12 -------------------------------------------------------------------

    /// <summary>
    /// F11: a COM task with no Logon/Boot trigger is listed when its handler is unresolved (any
    /// reason), when the effective handler is missing, or when it is uncertain and an inspected
    /// candidate is missing; a resolved, present one, or an uncertain one whose candidates are all
    /// present, is not.
    /// </summary>
    [Theory]
    [InlineData("unresolved-not-registered", true)]
    [InlineData("unresolved-appid", true)]
    [InlineData("unresolved-profile-not-loaded", true)]
    [InlineData("uncertain-candidate-missing", true)]
    [InlineData("uncertain-candidates-present", false)]
    [InlineData("resolved-present", false)]
    public async Task F11_non_startup_com_task_inclusion(string scenario, bool listed)
    {
        var f = new Fakes();
        var reg = new FakeComRegistry().Root(FakeComRegistry.UserRoot(P7Com.UserSid));
        var ins = new FakeComInspector();
        string sid = P7Com.UserSid;
        switch (scenario)
        {
            case "unresolved-not-registered":
                break;
            case "unresolved-appid":
                reg.Named(FakeComRegistry.Machine, FakeComRegistry.Clsid(P7Com.Id), "AppID", "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}");
                break;
            case "unresolved-profile-not-loaded":
                sid = P7Com.OtherSid;
                break;
            case "uncertain-candidate-missing":
                sid = P7Com.OtherSid;
                reg.Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
                ins.With(P7Com.MachineDll, FakeComInspector.Missing);
                break;
            case "uncertain-candidates-present":
                sid = P7Com.OtherSid;
                reg.Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
                break;
            default:
                reg.Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
                break;
        }
        var dto = P7Com.ComTaskDto(principalSid: sid) with { Triggers = new[] { "Daily" } };
        Tasks(f, dto);

        var report = await f.Build(Resolver(reg, ins)).BuildAsync();

        report.ScheduledTasks.Any(t => t.Path == dto.Path).Should().Be(listed);
    }

    /// <summary>F12: BuildTasksAsync stops between tasks once the token is cancelled; Safe records it.</summary>
    [Fact]
    public async Task F12_cancelling_stops_resolving_further_tasks()
    {
        using var cts = new CancellationTokenSource();
        var f = new Fakes();
        Tasks(f,
            P7Com.ComTaskDto(path: @"\P7\One"),
            P7Com.ComTaskDto(path: @"\P7\Two"),
            P7Com.ComTaskDto(path: @"\P7\Three"));
        int inspections = 0;
        var resolver = new ComHandlerResolver(MachineOnly(), path =>
        {
            inspections++;
            cts.Cancel();   // cancelled while the first task is being resolved
            return FakeComInspector.TrustedMs;
        });

        var report = await f.Build(resolver).BuildAsync(ct: cts.Token);

        inspections.Should().Be(1, "no further task is resolved after the token is cancelled");
        report.Errors.Should().Contain(e => e.StartsWith("scheduled_tasks: OperationCanceledException"));
        report.ScheduledTasks.Should().BeEmpty("the section's fallback is empty");
    }
}
