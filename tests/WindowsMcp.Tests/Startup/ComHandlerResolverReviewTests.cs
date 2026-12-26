using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 review round (F1, F2a, F2b, F5 to F8): the resolver inputs the first design never named. Each
/// row is "given this registry, the result is uncertain (or resolved) for this reason". The fake stores
/// raw values (unexpanded) and lays TreatAs / AutoTreatAs out as Windows does: a SUBKEY of
/// <c>CLSID\{X}</c> whose default value is the target CLSID, not a named value.
/// </summary>
[Trait("Category", "Unit")]
public class ComHandlerResolverReviewTests
{
    private const string Target = "{11111111-2222-3333-4444-555555555555}";
    private const string AppId = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";

    private static (ComHandlerResolver Resolver, FakeComInspector Inspector) Make(FakeComRegistry reg, FakeComInspector? inspector = null)
    {
        var ins = inspector ?? new FakeComInspector();
        return (new ComHandlerResolver(reg, ins.Inspect), ins);
    }

    private static FakeComRegistry MachineGood() =>
        new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);

    private static void NeverInspectedRelativeOrRaw(FakeComInspector ins) =>
        ins.Calls.Should().OnlyContain(p => Path.IsPathFullyQualified(p) && !p.Contains('%'),
            "the inspector is only ever handed a fully qualified, expanded path");

    // ---- F1: a group with a loaded hive it could not read ----------------------------------

    [Fact]
    public async Task F1_group_with_an_unreadable_loaded_hive_is_uncertain_and_counts_only_readable_hives()
    {
        var reg = new FakeComRegistry()
            .LoadedUser(P7Com.SidA)
            .LoadedButUnreadable(P7Com.SidB)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UsersGroup, principalIsGroup: true, runsElevated: false);

        r.Resolution.Certain.Should().BeFalse("an override in the unreadable hive cannot be ruled out");
        r.Resolution.Reason.Should().Be("a loaded profile could not be read");
        r.Resolution.CheckedProfiles.Should().Be(1);
        r.Effective.Should().BeNull();
        r.Resolution.MachineCandidate!.Trusted.Should().NotBeNull("the machine candidate is still inspected internally");

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto(principalSid: P7Com.UsersGroup, isGroup: true));

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.Trusted.Should().BeNull();
        entry.Signer.Should().BeNull();
    }

    // ---- F2a: TreatAs / AutoTreatAs ----------------------------------------------------------

    [Theory]
    [InlineData("user", false)]
    [InlineData("machine", false)]
    [InlineData("machine", true)]
    [InlineData("group-hive", false)]
    [InlineData("group-machine", true)]
    public void F2a_TreatAs_redirection_is_never_certain_on_the_original_class(string where, bool auto)
    {
        bool group = where.StartsWith("group");
        var reg = new FakeComRegistry().Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        if (group) reg.LoadedUser(P7Com.SidA);
        else reg.Root(FakeComRegistry.UserRoot(P7Com.UserSid));
        string root = where switch
        {
            "user" => FakeComRegistry.UserRoot(P7Com.UserSid),
            "group-hive" => FakeComRegistry.UserRoot(P7Com.SidA),
            _ => FakeComRegistry.Machine,
        };
        reg.TreatAs(root, P7Com.Id, Target, auto);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, group ? P7Com.UsersGroup : P7Com.UserSid, principalIsGroup: group, runsElevated: false);

        r.Resolution.Certain.Should().BeFalse("COM activates {0} instead", Target);
        r.Resolution.Reason.Should().Be($"{(auto ? "AutoTreatAs" : "TreatAs")} redirection to {Target}");
        r.Effective.Should().BeNull();
        r.Resolution.MachineCandidate.Should().NotBeNull();
        r.Resolution.MachineCandidate!.Path.Should().Be(P7Com.MachineDll);
        r.Resolution.MachineCandidate.Trusted.Should().NotBeNull("the machine candidate is still inspected");
        ins.Calls.Should().Contain(P7Com.MachineDll);
    }

    [Fact]
    public void F2a_TreatAs_on_a_class_with_no_server_of_its_own_is_not_reported_as_unregistered()
    {
        // The common real shape (e.g. Excel.Sheet.5 on the reference host): CLSID\{X} has only a
        // TreatAs subkey, no InprocServer32 or LocalServer32.
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .TreatAs(FakeComRegistry.Machine, P7Com.Id, Target);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be($"TreatAs redirection to {Target}");
        r.ActionPath.Should().BeNull();
        ins.Calls.Should().BeEmpty();
    }

    // ---- F2b: host binaries --------------------------------------------------------------------

    [Theory]
    [InlineData("inproc", @"%SystemRoot%\System32\mscoree.dll")]
    [InlineData("inproc", @"C:\WINDOWS\system32\SCROBJ.DLL")]
    [InlineData("local", "\"%SystemRoot%\\System32\\rundll32.exe\" shell32.dll,Control_RunDLL")]
    [InlineData("local", @"%SystemRoot%\System32\RunDll32.EXE wmcp.dll,Entry")]
    public void F2b_a_host_binary_is_never_a_certain_verdict(string kind, string raw)
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, kind == "inproc" ? FakeComRegistry.Inproc(P7Com.Id) : FakeComRegistry.Local(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Certain.Should().BeFalse("the signature of the host says nothing about the code it loads");
        r.Resolution.Reason.Should().Be("host binary; the code it loads is not verified");
        r.Effective.Should().BeNull();
        var candidate = r.Resolution.MachineCandidate;
        candidate.Should().NotBeNull();
        Path.GetFileName(candidate!.Path).ToLowerInvariant().Should().BeOneOf("mscoree.dll", "scrobj.dll", "rundll32.exe");
        candidate.Exists.Should().NotBeNull("the candidate is inspected internally");
        ins.Calls.Should().Contain(candidate.Path);
    }

    [Fact]
    public void F2b_a_per_user_host_binary_registration_is_uncertain_too()
    {
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Inproc(P7Com.Id), @"%SystemRoot%\System32\mscoree.dll");
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("host binary; the code it loads is not verified");
        r.Resolution.Candidates.Should().Contain(c => c.Source == "user" && c.Exists != null);
        NeverInspectedRelativeOrRaw(ins);
    }

    // ---- F5: environment variables -----------------------------------------------------------

    [Theory]
    [InlineData("SystemRoot")]
    [InlineData("systemroot")]
    [InlineData("windir")]
    [InlineData("SystemDrive")]
    [InlineData("ProgramFiles")]
    [InlineData("ProgramFiles(x86)")]
    [InlineData("ProgramW6432")]
    [InlineData("CommonProgramFiles")]
    [InlineData("CommonProgramFiles(x86)")]
    [InlineData("ProgramData")]
    public void F5_machine_wide_variables_are_expanded(string variable)
    {
        string raw = $@"%{variable}%\wmcp-p7\h.dll";
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        string expected = Environment.ExpandEnvironmentVariables(raw);
        expected.Should().NotContain("%", "setup: {0} is defined in the test process", variable);
        r.ActionPath.Should().BeEquivalentTo(expected);
        r.Resolution.Certain.Should().BeTrue();
        ins.Calls.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData("machine-inproc", "LOCALAPPDATA")]
    [InlineData("machine-inproc", "APPDATA")]
    [InlineData("machine-inproc", "USERPROFILE")]
    [InlineData("machine-inproc", "TEMP")]
    [InlineData("machine-inproc", "tmp")]
    [InlineData("machine-inproc", "HOMEPATH")]
    [InlineData("machine-inproc", "WMCP_P7_UNDEFINED")]
    [InlineData("machine-local", "LOCALAPPDATA")]
    [InlineData("user-inproc", "APPDATA")]
    [InlineData("user-local", "LOCALAPPDATA")]
    public void F5_a_per_user_variable_is_left_unexpanded_and_uncertain(string where, string variable)
    {
        bool local = where.EndsWith("local");
        string raw = local ? $"\"%{variable}%\\wmcp-p7\\srv.exe\" -Embedding" : $@"%{variable}%\wmcp-p7\h.dll";
        string root = where.StartsWith("user") ? FakeComRegistry.UserRoot(P7Com.UserSid) : FakeComRegistry.Machine;
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(root, local ? FakeComRegistry.Local(P7Com.Id) : FakeComRegistry.Inproc(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Certain.Should().BeFalse("the server's own environment is not the principal's");
        r.Resolution.Reason.Should().Be("path uses a per-user environment variable");
        r.Effective.Should().BeNull();
        var candidate = r.Resolution.Candidates.Should().ContainSingle().Subject;
        candidate.Path.Should().ContainEquivalentOf($"%{variable}%", "the candidate path is left unexpanded");
        candidate.Exists.Should().BeNull("an unexpanded path is not inspected");
        candidate.Trusted.Should().BeNull();
        candidate.Signer.Should().BeNull();
        ins.Calls.Should().BeEmpty();
        if (r.ActionPath is not null)
            r.ActionPath.Should().ContainEquivalentOf($"%{variable}%", "never the server's expansion of it");
    }

    [Fact]
    public void F5_a_per_user_variable_in_a_group_hive_is_not_inspected()
    {
        var reg = new FakeComRegistry()
            .LoadedUser(P7Com.SidA)
            .Set(FakeComRegistry.UserRoot(P7Com.SidA), FakeComRegistry.Inproc(P7Com.Id), @"%LOCALAPPDATA%\wmcp-p7\h.dll")
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UsersGroup, principalIsGroup: true, runsElevated: false);

        r.Resolution.Certain.Should().BeFalse();
        var user = r.Resolution.Candidates.Should().ContainSingle(c => c.Source == "user").Subject;
        user.Path.Should().ContainEquivalentOf("%LOCALAPPDATA%");
        user.Exists.Should().BeNull();
        user.Trusted.Should().BeNull();
        NeverInspectedRelativeOrRaw(ins);
    }

    // ---- F6: relative handler paths ----------------------------------------------------------

    [Theory]
    [InlineData("inproc", "kernel32.dll", "kernel32.dll")]
    [InlineData("inproc", "KERNEL32.DLL", "KERNEL32.DLL")]
    [InlineData("local", "cmd.exe /c wmcp", "cmd.exe")]
    public void F6_a_bare_name_found_in_System32_resolves_there(string kind, string raw, string file)
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, kind == "inproc" ? FakeComRegistry.Inproc(P7Com.Id) : FakeComRegistry.Local(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().BeEquivalentTo(Path.Combine(Environment.SystemDirectory, file));
        r.Resolution.Certain.Should().BeTrue();
        NeverInspectedRelativeOrRaw(ins);
    }

    [Fact]
    public void F6_a_bare_32bit_local_server_name_is_tried_in_SysWOW64()
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Local(P7Com.Id), "cmd.exe -Embedding", ComView.View32);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.MachineCandidate!.Path.Should().BeEquivalentTo(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "cmd.exe"));
        NeverInspectedRelativeOrRaw(ins);
    }

    [Theory]
    [InlineData("bare-not-found")]
    [InlineData("subdirectory")]
    [InlineData("root-relative")]
    [InlineData("drive-relative")]
    [InlineData("local-bare-not-found")]
    public void F6_a_relative_handler_path_is_uncertain_and_not_inspected(string scenario)
    {
        string name = $"wmcp-p7-{Guid.NewGuid():N}";
        (string raw, string written, bool local) = scenario switch
        {
            "bare-not-found" => ($"{name}.dll", $"{name}.dll", false),
            "subdirectory" => ($@"sub\{name}.dll", $@"sub\{name}.dll", false),
            "root-relative" => ($@"\{name}\h.dll", $@"\{name}\h.dll", false),
            "drive-relative" => ($"C:{name}.dll", $"C:{name}.dll", false),
            _ => ($"{name}.exe -Embedding", $"{name}.exe", true),
        };
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, local ? FakeComRegistry.Local(P7Com.Id) : FakeComRegistry.Inproc(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("relative handler path");
        r.Effective.Should().BeNull();
        var candidate = r.Resolution.Candidates.Should().ContainSingle().Subject;
        candidate.Path.Should().Be(written, "the path as written");
        candidate.Exists.Should().BeNull("a relative path is not inspected");
        ins.Calls.Should().BeEmpty();
    }

    // ---- F7: no server key, but hosted ---------------------------------------------------------

    [Theory]
    [InlineData("machine-appid")]
    [InlineData("user-appid")]
    [InlineData("packaged")]
    public async Task F7_a_class_hosted_elsewhere_is_unresolved_but_not_certain(string scenario)
    {
        var reg = new FakeComRegistry().Root(FakeComRegistry.UserRoot(P7Com.UserSid));
        string reason;
        switch (scenario)
        {
            case "machine-appid":
                reg.Named(FakeComRegistry.Machine, FakeComRegistry.Clsid(P7Com.Id), "AppID", AppId);
                reason = $"hosted by AppID {AppId}";
                break;
            case "user-appid":
                reg.Named(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Clsid(P7Com.Id), "AppID", AppId);
                reason = $"hosted by AppID {AppId}";
                break;
            default:
                reg.KeyPresent(FakeComRegistry.Machine, FakeComRegistry.PackagedClass(P7Com.Id));
                reason = "packaged COM class";
                break;
        }
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().BeNull();
        r.Resolution.Source.Should().Be("unresolved");
        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be(reason);
        ins.Calls.Should().BeEmpty();

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto());

        report.ScheduledTasks.Should().ContainSingle().Which.Trusted.Should().BeNull();
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "task").Subject;
        flag.Tag.Should().Be("UNREADABLE");
        flag.Severity.Should().Be("Low");
        flag.Line.Should().Contain(reason);
    }

    // ---- F8: a classes root that exists but cannot be read ------------------------------------

    [Theory]
    [InlineData(P7Com.UserSid)]
    [InlineData("S-1-5-19")]
    public void F8_an_unreadable_principal_root_says_could_not_be_read(string sid)
    {
        string root = sid.StartsWith("S-1-5-21") ? FakeComRegistry.UserRoot(sid) : FakeComRegistry.ServiceRoot(sid);
        var reg = new FakeComRegistry()
            .UnreadableRoot(root)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, sid, false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("profile could not be read", "the hive is loaded; it is not 'profile not loaded'");
        r.Resolution.MachineCandidate!.Path.Should().Be(P7Com.MachineDll);
    }

    // ---- GREEN close-out: branches the review rows did not reach -------------------------------

    [Theory]
    [InlineData("inproc", "unresolved", true, "32-bit-only in-process server")]
    [InlineData("local", "user", false, "32-bit-only local server; activation by the 64-bit task host is not established")]
    public void A_user_32bit_only_registration_with_no_machine_registration_is_decided_on_its_own(
        string kind, string source, bool certain, string reason)
    {
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.UserRoot(P7Com.UserSid),
                kind == "inproc" ? FakeComRegistry.Inproc(P7Com.Id) : FakeComRegistry.Local(P7Com.Id),
                kind == "inproc" ? @"C:\Users\x\AppData\h32.dll" : @"C:\Users\x\AppData\srv32.exe", ComView.View32);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Source.Should().Be(source);
        r.Resolution.Certain.Should().Be(certain);
        r.Resolution.Reason.Should().Be(reason);
        r.Effective.Should().BeNull();
        if (kind == "local")
        {
            r.Resolution.Candidates.Should().ContainSingle(c => c.Source == "user" && c.Sid == P7Com.UserSid);
            ins.Calls.Should().Equal(@"C:\Users\x\AppData\srv32.exe");
        }
        else
        {
            ins.Calls.Should().BeEmpty("a 32-bit DLL cannot load in the 64-bit host; nothing to inspect");
        }
    }

    [Fact]
    public void A_group_hive_that_is_listed_but_gone_is_not_counted_and_does_not_make_it_uncertain()
    {
        var reg = new FakeComRegistry()
            .ListedButAbsent(P7Com.SidA)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UsersGroup, principalIsGroup: true, runsElevated: false);

        r.Resolution.Certain.Should().BeTrue();
        r.Resolution.CheckedProfiles.Should().Be(0);
        r.ActionPath.Should().Be(P7Com.MachineDll);
    }

    [Theory]
    [InlineData("\"C:\\Vendor P7\\srv.exe", @"C:\Vendor P7\srv.exe")]     // unclosed quote
    [InlineData(@"C:\Vendor\srv.com -Embedding", @"C:\Vendor\srv.com")]   // no .exe: cut at the first space
    [InlineData(@"C:\Vendor\srv", @"C:\Vendor\srv")]                       // no .exe, no space
    public void A_local_server_command_line_is_cut_to_its_executable(string raw, string exe)
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Local(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().Be(exe);
        r.Resolution.Certain.Should().BeTrue();
        ins.Calls.Should().Equal(exe);
    }

    [Fact]
    public void An_empty_quoted_local_server_is_treated_as_absent()
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Local(P7Com.Id), "\"\" -Embedding");
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Source.Should().Be("unresolved");
        r.Resolution.Reason.Should().Be("CLSID not registered");
        ins.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(@"C:\Vendor\100%\h.dll")]      // a lone percent sign is not a variable
    [InlineData(@"C:\Vendor\a%%b\h.dll")]      // an empty name is not a variable
    public void A_percent_sign_that_is_not_a_variable_is_a_plain_path(string raw)
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), raw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.Resolution.Certain.Should().BeTrue();
        r.ActionPath.Should().Be(raw);
        ins.Calls.Should().Equal(raw);
    }
}
