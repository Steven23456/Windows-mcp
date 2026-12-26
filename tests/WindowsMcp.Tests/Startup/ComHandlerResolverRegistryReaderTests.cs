using System.Security.Principal;
using FluentAssertions;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 SR-1 GREEN: <see cref="RegistryComReader"/>, the real registry behind the resolver, read-only.
/// Every resolver rule is unit-tested over <see cref="FakeComRegistry"/>; these rows prove the real
/// reader agrees with the fake's contract (root strings, the two views, absent = null, HKCU refused).
/// </summary>
[Trait("Category", "Integration")]
public class ComHandlerResolverRegistryReaderTests
{
    // CLSID_ShellLink: registered in both views on every 64-bit Windows, with a different DLL in each.
    private const string ShellLink = @"CLSID\{00021401-0000-0000-C000-000000000046}\InprocServer32";

    private readonly RegistryComReader _reader = new();

    [Fact]
    public void ReadDefault_reads_the_requested_view()
    {
        string? v64 = _reader.ReadDefault(ComHandlerResolver.MachineRoot, ShellLink, ComView.View64);
        string? v32 = _reader.ReadDefault(ComHandlerResolver.MachineRoot, ShellLink, ComView.View32);

        v64.Should().NotBeNull().And.EndWithEquivalentOf(".dll");
        v32.Should().NotBeNull();
        v64.Should().ContainEquivalentOf(@"\System32\");
        v32.Should().ContainEquivalentOf(@"\SysWOW64\", "View32 is the WOW6432Node view, not the 64-bit one again");
    }

    [Fact]
    public void ReadDefault_of_an_absent_key_is_null()
    {
        _reader.ReadDefault(ComHandlerResolver.MachineRoot, @"CLSID\{" + Guid.NewGuid() + @"}\InprocServer32", ComView.View64)
            .Should().BeNull();
    }

    [Fact]
    public void ReadDefault_under_an_unloaded_user_hive_is_null()
    {
        _reader.ReadDefault(@"HKU\S-1-5-21-1-2-3-999999_Classes", ShellLink, ComView.View64).Should().BeNull();
    }

    [Fact]
    public void RootExists_distinguishes_present_and_absent_roots()
    {
        _reader.RootExists(ComHandlerResolver.MachineRoot).Should().BeTrue();
        _reader.RootExists(@"HKU\S-1-5-21-1-2-3-999999_Classes").Should().BeFalse();
        _reader.RootExists(@"HKU\S-1-5-18\Software\Classes").Should().BeTrue("SYSTEM's hive is always loaded");
    }

    [Fact]
    public void LoadedUserClassesSids_are_bare_sids()
    {
        var sids = _reader.LoadedUserClassesSids();

        // Another user's loaded hive is listed but, to a non-elevated process, cannot be opened (on the
        // reference host the built-in Administrator's -500 hive): listed is not the same as readable.
        sids.Should().OnlyContain(s => s.StartsWith("S-1-") && !s.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase));
        string me = WindowsIdentity.GetCurrent().User!.Value;
        if (_reader.RootExists($@"HKU\{me}_Classes"))
            sids.Should().Contain(me, "an interactive user's classes hive is loaded");
    }

    [Theory]
    [InlineData(@"HKCU\Software\Classes")]
    [InlineData(@"HKEY_CURRENT_USER\Software\Classes")]
    [InlineData(@"HKCR")]
    public void The_reader_never_opens_HKCU(string root)
    {
        // The server's own user is not the task's principal: a root outside HKLM / HKU is refused.
        ((Action)(() => _reader.ReadDefault(root, ShellLink, ComView.View64))).Should().Throw<ArgumentException>();
        ((Action)(() => _reader.RootExists(root))).Should().Throw<ArgumentException>();
    }

    // ---- P7 review: the raw-value and TreatAs contracts against the real registry ---------------

    [Fact]
    public void ReadDefault_returns_the_raw_unexpanded_value()
    {
        // CLSID_ShellDesktop's InprocServer32 is REG_EXPAND_SZ "%SystemRoot%\system32\windows.storage.dll".
        const string desktop = @"CLSID\{00021400-0000-0000-C000-000000000046}\InprocServer32";
        using var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64)
            .OpenSubKey(@"SOFTWARE\Classes\" + desktop);
        string? raw = key?.GetValue(null, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (raw is null || !raw.Contains('%')) return;   // precondition: the host stores it with a variable

        _reader.ReadDefault(ComHandlerResolver.MachineRoot, desktop, ComView.View64).Should().Be(raw);
    }

    /// <summary>
    /// TreatAs is a SUBKEY of CLSID\{X} whose default value is the target class, as the real registry
    /// shows (31 such classes under HKLM on the reference host, e.g. {00020810-…} TreatAs {00020820-…}).
    /// The resolver over the real reader must report the redirection, read-only.
    /// </summary>
    [Fact]
    public void A_real_TreatAs_class_resolves_uncertain_with_its_redirection()
    {
        using var clsid = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64)
            .OpenSubKey(@"SOFTWARE\Classes\CLSID");
        string? id = null, target = null;
        foreach (var name in clsid!.GetSubKeyNames())
        {
            using var treatAs = clsid.OpenSubKey(name + @"\TreatAs");
            if (treatAs?.GetValue(null) is string t && Guid.TryParse(t, out _)) { id = name; target = t; break; }
        }
        id.Should().NotBeNull("setup: Windows ships classes with a TreatAs subkey");
        var resolver = new ComHandlerResolver(_reader, _ => FakeComInspector.TrustedMs);

        var r = resolver.Resolve(id!, "S-1-5-18", principalIsGroup: false, runsElevated: false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be($"TreatAs redirection to {target}");
    }

    /// <summary>
    /// A hive listed under HKU is either readable or, to this process, unreadable; never absent. The
    /// oracle is an independent OpenSubKey: where that throws, RootState is Unreadable and every read
    /// of the hive is null / false, without an exception (on the reference host, non-elevated, the
    /// built-in Administrator's -500 hive).
    /// </summary>
    [Fact]
    public void Every_listed_classes_hive_is_readable_or_unreadable_and_an_unreadable_one_reads_nothing()
    {
        using var users = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.Users, Microsoft.Win32.RegistryView.Registry64);
        foreach (var sid in _reader.LoadedUserClassesSids())
        {
            string root = $@"HKU\{sid}_Classes";
            bool opens;
            try { using var k = users.OpenSubKey(sid + "_Classes"); opens = k is not null; }
            catch (System.Security.SecurityException) { opens = false; }

            var state = _reader.RootState(root);
            state.Should().Be(opens ? ComRootState.Readable : ComRootState.Unreadable, sid);
            if (state != ComRootState.Unreadable) continue;
            _reader.RootExists(root).Should().BeFalse();
            _reader.ReadDefault(root, ShellLink, ComView.View64).Should().BeNull();
            _reader.ReadNamed(root, @"CLSID\{00021401-0000-0000-C000-000000000046}", "AppID", ComView.View64).Should().BeNull();
            _reader.KeyExists(root, "CLSID", ComView.View64).Should().BeFalse();
        }
    }

    [Fact]
    public void ReadNamed_reads_a_real_AppID_value_and_KeyExists_a_real_packaged_class()
    {
        using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var clsid = hklm.OpenSubKey(@"SOFTWARE\Classes\CLSID")!;
        string? id = null, appId = null;
        foreach (var name in clsid.GetSubKeyNames())
        {
            using var k = clsid.OpenSubKey(name);
            if (k?.GetValue("AppID") is string a && a.Length > 0) { id = name; appId = a; break; }
        }
        id.Should().NotBeNull("setup: Windows ships AppID-hosted classes");
        _reader.ReadNamed(ComHandlerResolver.MachineRoot, $@"CLSID\{id}", "AppID", ComView.View64).Should().Be(appId);
        _reader.ReadNamed(ComHandlerResolver.MachineRoot, $@"CLSID\{id}", "WmcpP7NoSuchValue", ComView.View64).Should().BeNull();

        using var index = hklm.OpenSubKey(@"SOFTWARE\Classes\PackagedCom\ClassIndex");
        string? packaged = index?.GetSubKeyNames().FirstOrDefault();
        if (packaged is not null)
            _reader.KeyExists(ComHandlerResolver.MachineRoot, $@"PackagedCom\ClassIndex\{packaged}", ComView.View64).Should().BeTrue();
        _reader.KeyExists(ComHandlerResolver.MachineRoot, $@"PackagedCom\ClassIndex\{{{Guid.NewGuid()}}}", ComView.View64).Should().BeFalse();
    }
}
