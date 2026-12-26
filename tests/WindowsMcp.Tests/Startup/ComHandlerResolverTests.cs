using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 SR-1 (P7-A): <see cref="ComHandlerResolver"/> resolves a COM-handler task's CLSID in the task's
/// own context, over a fake registry reader that records every key it opened and a fake signature
/// check. Order: the principal's classes root, then HKLM\SOFTWARE\Classes; within a root, 64-bit
/// InprocServer32, 64-bit LocalServer32, then the 32-bit rules. P7-X1 was not run, so an elevated task
/// with a per-user registration and a 32-bit-only LocalServer32 are certain:false.
/// </summary>
[Trait("Category", "Unit")]
public class ComHandlerResolverTests
{
    private static (ComHandlerResolver Resolver, FakeComInspector Inspector) Make(FakeComRegistry reg, FakeComInspector? inspector = null)
    {
        var ins = inspector ?? new FakeComInspector();
        return (new ComHandlerResolver(reg, ins.Inspect), ins);
    }

    private static string Sys32(string file) => Path.Combine(P7Com.Win, "System32", file);
    private static string SysWow(string file) => Path.Combine(P7Com.Win, "SysWOW64", file);

    // ---- machine registration, the base case -------------------------------------------------

    [Fact]
    public void Machine_registration_resolves_to_the_expanded_path_with_one_inspection()
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, principalIsGroup: false, runsElevated: false);

        r.ActionPath.Should().Be(P7Com.MachineDll, "%SystemRoot% is expanded");
        r.Resolution.Source.Should().Be("machine");
        r.Resolution.RegistryView.Should().Be("64-bit");
        r.Resolution.Certain.Should().BeTrue();
        r.Resolution.Reason.Should().BeNull();
        r.Resolution.MachineCandidate.Should().BeNull("machineCandidate is only for an uncertain resolution");
        r.Resolution.Candidates.Should().OnlyContain(c => c.Exists == null && c.Trusted == null && c.Signer == null,
            "candidate verdicts are null when the resolution is certain");
        r.Effective.Should().Be(FakeComInspector.TrustedMs);
        ins.Calls.Should().Equal(new[] { P7Com.MachineDll }, "the effective path, and only it, is inspected when certain");
        reg.Reads.Should().Contain((FakeComRegistry.Machine, @"CLSID\" + P7Com.Id + @"\InprocServer32", ComView.View64),
            "the subkey carries the class id braced exactly as the task gives it");
    }

    [Fact]
    public void Quoted_inproc_value_is_unquoted()
    {
        // Resolved ambiguity: some registrations quote the DLL path; the existing shell-extension
        // resolver trims the quotes, and so must this one, or the path never matches a file.
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), "\"" + P7Com.MachineDllRaw + "\"");
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().Be(P7Com.MachineDll);
    }

    // ---- P7-A: the principal's own registration wins ------------------------------------------

    [Fact]
    public void User_registration_overrides_machine()
    {
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, ins) = Make(reg, new FakeComInspector().With(P7Com.EvilDll, FakeComInspector.Untrusted));

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().Be(P7Com.EvilDll);
        r.Resolution.Source.Should().Be("user");
        r.Resolution.Certain.Should().BeTrue();
        r.Effective.Should().Be(FakeComInspector.Untrusted);
        ins.Calls.Should().Equal(new[] { P7Com.EvilDll }, "the machine DLL is not the one that runs, so it is not inspected");
        reg.Reads.First().Root.Should().Be(FakeComRegistry.UserRoot(P7Com.UserSid), "the principal's classes root is read first");
    }

    [Fact]
    public async Task User_registration_override_that_is_untrusted_is_flagged_High()
    {
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg, new FakeComInspector().With(P7Com.EvilDll, FakeComInspector.Untrusted));

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto());

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.ActionPath.Should().Be(P7Com.EvilDll);
        entry.Trusted.Should().BeFalse();
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "task").Subject;
        flag.Tag.Should().Be("UNTRUSTED");
        flag.Path.Should().Be(P7Com.EvilDll);
        flag.Severity.Should().Be("High");
    }

    [Theory]
    [InlineData("S-1-5-18")]
    [InlineData("S-1-5-19")]
    [InlineData("S-1-5-20")]
    public void Service_account_principal_uses_its_software_classes_key(string sid)
    {
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.ServiceRoot(sid), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, sid, false, false);

        r.ActionPath.Should().Be(P7Com.EvilDll);
        r.Resolution.Source.Should().Be("user");
        r.Resolution.Certain.Should().BeTrue();
        reg.TouchedRoots.Should().NotContain(FakeComRegistry.UserRoot(sid),
            "a service SID has no <sid>_Classes hive; its classes are HKU\\<sid>\\Software\\Classes");
    }

    // ---- profile not available ---------------------------------------------------------------

    [Fact]
    public async Task Unavailable_profile_is_unverified_and_never_uses_the_server_user()
    {
        string serverSid = P7Com.ServerSid;
        const string hijack = @"C:\Users\server\AppData\hijack.dll";
        var reg = new FakeComRegistry()
            .LoadedUser(serverSid)
            .Set(FakeComRegistry.UserRoot(serverSid), FakeComRegistry.Inproc(P7Com.Id), hijack)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.OtherSid, false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("profile not loaded");
        r.Effective.Should().BeNull("no trust verdict for an unverified handler");
        r.ActionPath.Should().Be(P7Com.MachineDll, "the machine path is carried for information");
        r.Resolution.Source.Should().Be("machine");
        r.Resolution.MachineCandidate.Should().NotBeNull();
        r.Resolution.MachineCandidate!.Path.Should().Be(P7Com.MachineDll);
        r.Resolution.MachineCandidate.Trusted.Should().BeTrue("the machine candidate is inspected internally");
        reg.TouchedRoots.Should().NotContain(root => root.Contains(serverSid, StringComparison.OrdinalIgnoreCase),
            "the server's own user is not the task's principal");
        reg.TouchedRoots.Should().NotContain(root => root.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase));
        ins.Calls.Should().NotContain(hijack);
        r.Resolution.Candidates.Should().NotContain(c => c.Path == hijack);

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto(principalSid: P7Com.OtherSid));

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.Trusted.Should().BeNull();
        entry.Signer.Should().BeNull();
        entry.TargetExists.Should().BeFalse("TargetExists comes from the effective inspection, which an uncertain entry has not got");
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "task").Subject;
        flag.Tag.Should().Be("UNVERIFIED");
        flag.Severity.Should().Be("Low");
        flag.Line.Should().Contain("UNVERIFIED").And.Contain("profile not loaded").And.NotContain("UNTRUSTED");
    }

    [Fact]
    public void Service_account_whose_profile_is_not_loaded_is_unverified()
    {
        // LOCAL SERVICE's hive is not loaded on the reference host.
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, "S-1-5-19", false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("profile not loaded");
        r.Effective.Should().BeNull();
    }

    [Fact]
    public void Principal_that_did_not_translate_is_unverified()
    {
        var reg = new FakeComRegistry()
            .LoadedUser(P7Com.SidA)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, principalSid: null, principalIsGroup: false, runsElevated: false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("principal could not be resolved to a SID");
        r.Effective.Should().BeNull();
        r.ActionPath.Should().Be(P7Com.MachineDll);
        r.Resolution.MachineCandidate!.Path.Should().Be(P7Com.MachineDll);
        r.Resolution.MachineCandidate.Exists.Should().NotBeNull("the machine candidate carries its internal verdict");
    }

    [Theory]
    [InlineData("untrusted-outside")]
    [InlineData("untrusted-programfiles")]
    [InlineData("missing-systemroot")]
    public async Task Untrusted_machine_path_is_flagged_even_when_unverified(string scenario)
    {
        var (path, verdict, tag, severity) = scenario switch
        {
            "untrusted-outside" => (@"C:\Vendor-wmcp\handler.dll", FakeComInspector.Untrusted, "UNTRUSTED", "High"),
            "untrusted-programfiles" => (Path.Combine(P7Com.ProgramFiles, "Vendor", "handler.dll"), FakeComInspector.Untrusted, "UNTRUSTED", "Medium"),
            _ => (Path.Combine(P7Com.Win, "System32", "wmcp-gone.dll"), FakeComInspector.Missing, "MISSING", "Low"),
        };
        var reg = new FakeComRegistry().Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), path);
        var (resolver, _) = Make(reg, new FakeComInspector().With(path, verdict));

        var r = resolver.Resolve(P7Com.Id, P7Com.OtherSid, false, false);

        r.Resolution.Certain.Should().BeFalse();
        r.Effective.Should().BeNull();
        r.Resolution.MachineCandidate!.Exists.Should().Be(verdict.Exists);
        r.Resolution.MachineCandidate.Trusted.Should().Be(verdict.Trusted);

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto(principalSid: P7Com.OtherSid));

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.Trusted.Should().BeNull("the candidate's verdict appears only under ComResolution.machineCandidate");
        entry.ComResolution!.MachineCandidate!.Trusted.Should().Be(verdict.Trusted);
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "task").Subject;
        flag.Tag.Should().Be(tag);
        flag.Severity.Should().Be(severity, "flagged at the candidate's normal tier");
        flag.Path.Should().Be(path);
        flag.Line.Should().Contain("not checked", "the line says a per-user override could not be checked");
    }

    [Fact]
    public async Task Trusted_machine_path_does_not_make_an_unverified_entry_trusted()
    {
        var reg = new FakeComRegistry().Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.OtherSid, false, false);
        r.Resolution.MachineCandidate!.Trusted.Should().BeTrue();

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto(principalSid: P7Com.OtherSid));

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.Trusted.Should().BeNull();
        entry.Signer.Should().BeNull();
        entry.ComResolution!.MachineCandidate!.Trusted.Should().BeTrue();
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "task").Subject;
        flag.Tag.Should().Be("UNVERIFIED");
        flag.Severity.Should().Be("Low");
    }

    // ---- registry views --------------------------------------------------------------------

    [Theory]
    [InlineData("64-bit-wins")]
    [InlineData("inproc-32-only")]
    [InlineData("local-32-only")]
    [InlineData("local-64-before-32-bit")]
    [InlineData("inproc-before-local")]
    [InlineData("local-unquoted-with-args")]
    public void Registry_view_rules(string scenario)
    {
        var reg = new FakeComRegistry().Root(FakeComRegistry.UserRoot(P7Com.UserSid));
        string M = FakeComRegistry.Machine, inproc = FakeComRegistry.Inproc(P7Com.Id), local = FakeComRegistry.Local(P7Com.Id);
        const string dll64 = @"%SystemRoot%\System32\wmcp-p7-64.dll";
        const string dll32 = @"%SystemRoot%\SysWOW64\wmcp-p7-32.dll";
        switch (scenario)
        {
            case "64-bit-wins":
                reg.Set(M, inproc, dll64, ComView.View64).Set(M, inproc, dll32, ComView.View32);
                break;
            case "inproc-32-only":
                reg.Set(M, inproc, dll32, ComView.View32);
                break;
            case "local-32-only":
                reg.Set(M, local, "\"%SystemRoot%\\SysWOW64\\cmd.exe\" -Embedding", ComView.View32);
                break;
            case "local-64-before-32-bit":
                reg.Set(M, local, "\"%SystemRoot%\\System32\\cmd.exe\" -Embedding", ComView.View64).Set(M, inproc, dll32, ComView.View32);
                break;
            case "inproc-before-local":
                reg.Set(M, inproc, dll64, ComView.View64).Set(M, local, "\"%SystemRoot%\\System32\\cmd.exe\"", ComView.View64);
                break;
            case "local-unquoted-with-args":
                reg.Set(M, local, @"%SystemRoot%\System32\cmd.exe /k wmcp", ComView.View64);
                break;
        }
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        switch (scenario)
        {
            case "64-bit-wins":
            case "inproc-before-local":
                r.ActionPath.Should().Be(Environment.ExpandEnvironmentVariables(dll64));
                r.Resolution.RegistryView.Should().Be("64-bit");
                r.Resolution.Certain.Should().BeTrue();
                break;
            case "inproc-32-only":
                r.ActionPath.Should().BeNull("a 32-bit-only DLL cannot load in the 64-bit task host");
                r.Resolution.Source.Should().Be("unresolved");
                r.Resolution.Reason.Should().Be("32-bit-only in-process server");
                r.Effective.Should().BeNull();
                break;
            case "local-32-only":
                r.Resolution.Certain.Should().BeFalse("P7-X1 has not established that the 64-bit host activates it");
                r.Resolution.RegistryView.Should().Be("32-bit");
                r.Resolution.Reason.Should().Be("32-bit-only local server; activation by the 64-bit task host is not established");
                r.Resolution.MachineCandidate!.Path.Should().BeEquivalentTo(SysWow("cmd.exe"), "the 32-bit path is the machine candidate, arguments dropped");
                r.ActionPath.Should().BeEquivalentTo(SysWow("cmd.exe"));
                r.Effective.Should().BeNull();
                break;
            case "local-64-before-32-bit":
            case "local-unquoted-with-args":
                r.ActionPath.Should().BeEquivalentTo(Sys32("cmd.exe"), "a LocalServer32 command line resolves to its exe");
                r.Resolution.RegistryView.Should().Be("64-bit");
                r.Resolution.Certain.Should().BeTrue();
                break;
        }
    }

    [Fact]
    public void Local_server_whose_exe_is_missing_keeps_its_path_so_it_can_be_flagged_missing()
    {
        // Resolved ambiguity: "resolved the way ResolveFullPath does" must not turn a missing exe into
        // "unresolved" (ResolveFullPath returns null for a rooted path that does not exist); a missing
        // local server is the MISSING signal, like a missing InprocServer32 DLL.
        const string exe = @"C:\wmcp-p7-missing\server.exe";
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Local(P7Com.Id), "\"" + exe + "\" -Embedding");
        var (resolver, _) = Make(reg, new FakeComInspector().With(exe, FakeComInspector.Missing));

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().Be(exe);
        r.Resolution.Certain.Should().BeTrue();
        r.Effective.Should().Be(FakeComInspector.Missing);
    }

    // ---- group principals -------------------------------------------------------------------

    [Fact]
    public async Task Group_principal_checks_every_loaded_hive()
    {
        var reg = new FakeComRegistry()
            .LoadedUser(P7Com.SidA)
            .LoadedUser(P7Com.SidB)
            .Set(FakeComRegistry.UserRoot(P7Com.SidA), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, ins) = Make(reg, new FakeComInspector().With(P7Com.EvilDll, FakeComInspector.Untrusted));

        var r = resolver.Resolve(P7Com.Id, P7Com.UsersGroup, principalIsGroup: true, runsElevated: false);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.Reason.Should().Be("per-user override in a loaded profile");
        r.Resolution.CheckedProfiles.Should().Be(2);
        r.Effective.Should().BeNull();
        r.Resolution.Candidates.Should().ContainEquivalentOf(new ComCandidate("user", P7Com.SidA, P7Com.EvilDll, true, false, null));
        r.Resolution.Candidates.Should().ContainEquivalentOf(new ComCandidate("machine", null, P7Com.MachineDll, true, true, "Microsoft Windows"));
        reg.TouchedRoots.Should().Contain(FakeComRegistry.UserRoot(P7Com.SidA)).And.Contain(FakeComRegistry.UserRoot(P7Com.SidB));
        ins.Calls.Should().Contain(P7Com.EvilDll).And.Contain(P7Com.MachineDll, "every candidate is inspected internally");

        var report = await P7Com.ReportAsync(resolver, P7Com.ComTaskDto(principalSid: P7Com.UsersGroup, isGroup: true));

        var entry = report.ScheduledTasks.Should().ContainSingle().Subject;
        entry.Trusted.Should().BeNull();
        entry.ComResolution!.Candidates.Should().HaveCount(2);
        var flag = report.Flagged.Should().ContainSingle(e => e.Kind == "task").Subject;
        flag.Tag.Should().Be("UNTRUSTED");
        flag.Path.Should().Be(P7Com.EvilDll);
        flag.Severity.Should().Be("High");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void Group_principal_without_an_override_is_certain_on_the_machine_path(int loaded)
    {
        var reg = new FakeComRegistry().Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        if (loaded >= 1) reg.LoadedUser(P7Com.SidA);
        if (loaded >= 2) reg.LoadedUser(P7Com.SidB);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UsersGroup, principalIsGroup: true, runsElevated: false);

        r.Resolution.Certain.Should().BeTrue();
        r.Resolution.Source.Should().Be("machine");
        r.ActionPath.Should().Be(P7Com.MachineDll);
        r.Resolution.CheckedProfiles.Should().Be(loaded);
        r.Effective.Should().Be(FakeComInspector.TrustedMs);
        ins.Calls.Should().Equal(P7Com.MachineDll);
        reg.TouchedRoots.Should().NotContain(FakeComRegistry.UserRoot(P7Com.UsersGroup), "a group SID has no classes hive of its own");
    }

    // ---- elevated tasks (P7-X1 not run) -----------------------------------------------------

    [Fact]
    public void Elevated_task_with_user_registration()
    {
        var reg = new FakeComRegistry()
            .Set(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, principalIsGroup: false, runsElevated: true);

        r.Resolution.Certain.Should().BeFalse("P7-X1 has not established whether an elevated process honours HKCU classes");
        r.Resolution.Reason.Should().Be("elevated task; whether a per-user registration applies is not established");
        r.Effective.Should().BeNull();
        r.Resolution.Candidates.Should().Contain(c => c.Source == "user" && c.Path == P7Com.EvilDll && c.Trusted != null);
        r.Resolution.Candidates.Should().Contain(c => c.Source == "machine" && c.Path == P7Com.MachineDll && c.Trusted != null);
        ins.Calls.Should().Contain(P7Com.EvilDll).And.Contain(P7Com.MachineDll);
    }

    [Fact]
    public void Elevated_task_without_a_user_registration_is_certain()
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, principalIsGroup: false, runsElevated: true);

        r.Resolution.Certain.Should().BeTrue();
        r.ActionPath.Should().Be(P7Com.MachineDll);
        r.Effective.Should().NotBeNull();
    }

    // ---- unknown CLSID ------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unknown_clsid_is_unresolved(bool group)
    {
        var reg = new FakeComRegistry().Root(FakeComRegistry.UserRoot(P7Com.UserSid)).LoadedUser(P7Com.SidA);
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, group ? P7Com.UsersGroup : P7Com.UserSid, principalIsGroup: group, runsElevated: false);

        r.ActionPath.Should().BeNull();
        r.Resolution.Source.Should().Be("unresolved");
        r.Resolution.Reason.Should().Be("CLSID not registered");
        r.Resolution.Certain.Should().BeTrue();
        r.Resolution.Candidates.Should().BeEmpty();
        r.Effective.Should().BeNull();
        ins.Calls.Should().BeEmpty();
    }

    // ---- GREEN close-out: edges the implementation revealed --------------------------------

    [Fact]
    public void Profile_not_loaded_and_no_machine_registration_is_unresolved_and_uncertain()
    {
        var reg = new FakeComRegistry();
        var (resolver, ins) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.OtherSid, false, false);

        r.ActionPath.Should().BeNull();
        r.Resolution.Source.Should().Be("unresolved");
        r.Resolution.Certain.Should().BeFalse("the principal's own hive could not be read, so 'not registered' is not established");
        r.Resolution.Reason.Should().Be("profile not loaded");
        r.Effective.Should().BeNull();
        ins.Calls.Should().BeEmpty();
    }

    [Fact]
    public void Empty_quoted_inproc_value_is_treated_as_absent()
    {
        var reg = new FakeComRegistry()
            .Root(FakeComRegistry.UserRoot(P7Com.UserSid))
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), "\"\"")
            .Set(FakeComRegistry.Machine, FakeComRegistry.Local(P7Com.Id), "\"%SystemRoot%\\System32\\cmd.exe\" -Embedding");
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, false, false);

        r.ActionPath.Should().BeEquivalentTo(Sys32("cmd.exe"), "an empty InprocServer32 falls through to LocalServer32");
    }

    [Fact]
    public void Elevated_task_with_only_a_user_registration_lists_the_user_candidate()
    {
        var reg = new FakeComRegistry().Set(FakeComRegistry.UserRoot(P7Com.UserSid), FakeComRegistry.Inproc(P7Com.Id), P7Com.EvilDll);
        var (resolver, _) = Make(reg, new FakeComInspector().With(P7Com.EvilDll, FakeComInspector.Untrusted));

        var r = resolver.Resolve(P7Com.Id, P7Com.UserSid, principalIsGroup: false, runsElevated: true);

        r.Resolution.Certain.Should().BeFalse();
        r.Resolution.MachineCandidate.Should().BeNull("there is no machine registration");
        r.Resolution.Candidates.Should().ContainSingle()
            .Which.Should().Be(new ComCandidate("user", P7Com.UserSid, P7Com.EvilDll, true, false, null));
    }

    /// <summary>
    /// COM in the 64-bit task host reads the merged 64-bit view: HKCU then HKLM. A per-user registration
    /// that exists only under WOW6432Node is not in that view, so it neither overrides nor hides the
    /// machine's 64-bit registration. Found in GREEN: Lookup applies the 32-bit rules inside the user
    /// root before HKLM is read, so the machine 64-bit DLL is never reached.
    /// </summary>
    [Theory]
    [InlineData("user-inproc32")]
    [InlineData("user-local32")]
    [InlineData("group-inproc32")]
    [InlineData("elevated-inproc32")]
    public void User_32bit_only_registration_does_not_hide_the_machine_64bit_one(string scenario)
    {
        bool group = scenario.StartsWith("group"), elevated = scenario.StartsWith("elevated");
        string sid = group ? P7Com.SidA : P7Com.UserSid;
        var reg = new FakeComRegistry().Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        if (group) reg.LoadedUser(P7Com.SidA);
        if (scenario.EndsWith("local32"))
            reg.Set(FakeComRegistry.UserRoot(sid), FakeComRegistry.Local(P7Com.Id), "\"%SystemRoot%\\SysWOW64\\cmd.exe\"", ComView.View32);
        else
            reg.Set(FakeComRegistry.UserRoot(sid), FakeComRegistry.Inproc(P7Com.Id), @"%SystemRoot%\SysWOW64\wmcp-p7-32.dll", ComView.View32);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, group ? P7Com.UsersGroup : sid, principalIsGroup: group, runsElevated: elevated);

        r.ActionPath.Should().Be(P7Com.MachineDll, "the machine's 64-bit registration is what the 64-bit host loads");
        r.Resolution.Source.Should().Be("machine");
        if (scenario.EndsWith("inproc32"))
        {
            // A WOW6432Node-only in-process registration is neither visible to nor loadable by the
            // 64-bit host: it is not an override (group) and not a per-user registration that might
            // apply (elevated), so nothing is left uncertain.
            r.Resolution.Certain.Should().BeTrue();
            r.Effective.Should().NotBeNull();
        }
    }

    /// <summary>
    /// Found in GREEN on the reference host: HKU lists another user's _Classes hive that a non-elevated
    /// server cannot open. That profile was not checked, so it must not count in CheckedProfiles (the
    /// JSON's statement of how many profiles an override was looked for in).
    /// </summary>
    [Fact]
    public void Group_principal_does_not_count_a_loaded_hive_it_could_not_read()
    {
        var reg = new FakeComRegistry()
            .LoadedUser(P7Com.SidA)
            .LoadedButUnreadable(P7Com.SidB)
            .Set(FakeComRegistry.Machine, FakeComRegistry.Inproc(P7Com.Id), P7Com.MachineDllRaw);
        var (resolver, _) = Make(reg);

        var r = resolver.Resolve(P7Com.Id, P7Com.UsersGroup, principalIsGroup: true, runsElevated: false);

        r.ActionPath.Should().Be(P7Com.MachineDll);
        r.Resolution.CheckedProfiles.Should().Be(1, "SidB's hive is loaded but could not be read, so it was not checked");
        r.Resolution.Certain.Should().BeFalse("review F1: an override in the unreadable hive cannot be ruled out");
        r.Resolution.Reason.Should().Be("a loaded profile could not be read");
    }
}
