using FluentAssertions;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

// Read-only integration: a real Windows host always has registered tasks (Microsoft
// maintenance/telemetry tasks ship with the OS), so these assertions are stable.
[Trait("Category", "Integration")]
public class TaskSchedulerServiceTests
{
    [Fact]
    public async Task ListDetailed_returns_tasks_across_folders_with_paths()
    {
        var svc = new TaskSchedulerService();

        var tasks = await svc.ListDetailedAsync();

        tasks.Should().NotBeEmpty();
        tasks.Should().OnlyContain(t => !string.IsNullOrEmpty(t.Path));
        // The full tree spans sub-folders, not just the root folder.
        tasks.Should().Contain(t => t.Path.TrimStart('\\').Contains('\\'));
    }

    [Fact]
    public async Task ListDetailed_extracts_action_paths_and_triggers()
    {
        var svc = new TaskSchedulerService();

        var tasks = await svc.ListDetailedAsync();

        tasks.Should().Contain(t => t.ActionPath != null);   // exec-action extraction works
        tasks.Should().Contain(t => t.Triggers.Length > 0);  // trigger extraction works
    }

    // ---- P7 SR-1: COM-handler actions and the task principal (read-only) -------------------

    private const string NgenTask = @"\Microsoft\Windows\.NET Framework\.NET Framework NGEN v4.0.30319";
    private const string CertClientUserTask = @"\Microsoft\Windows\CertificateServicesClient\UserTask";

    private static bool IsBracedGuid(string? s) =>
        s is not null && s.Length == 38 && s[0] == '{' && s[^1] == '}' && Guid.TryParse(s, out _);

    [Fact]
    public async Task Com_handler_tasks_carry_their_class_id()
    {
        var tasks = await new TaskSchedulerService().ListDetailedAsync();

        var com = tasks.Where(t => t.ActionKind == "comHandler").ToArray();
        com.Should().NotBeEmpty("Windows ships COM-handler tasks (NGEN, CertificateServicesClient, ...)");
        com.Should().OnlyContain(t => IsBracedGuid(t.ComClassId) && t.ActionPath == null,
            "a COM-handler task carries its braced class id and no exec path");
        tasks.Where(t => t.ComClassId != null).Should().OnlyContain(t => t.ActionKind == "comHandler");

        tasks.Should().Contain(t => t.ActionKind == "exec" && t.ActionPath != null);
        tasks.Where(t => t.ActionPath != null).Should().OnlyContain(t => t.ActionKind == "exec");

        foreach (var known in new[] { NgenTask, CertClientUserTask })
        {
            var t = tasks.FirstOrDefault(x => string.Equals(x.Path, known, StringComparison.OrdinalIgnoreCase));
            if (t is null) continue;   // not every SKU ships it
            t.ActionKind.Should().Be("comHandler", known);
            IsBracedGuid(t.ComClassId).Should().BeTrue(known);
        }
    }

    [Fact]
    public async Task Principal_is_carried()
    {
        var tasks = await new TaskSchedulerService().ListDetailedAsync();

        tasks.Where(t => t.PrincipalSid != null).Should().OnlyContain(t => t.PrincipalSid!.StartsWith("S-1-"),
            "a principal is carried as a SID string (NTAccount-translated, or already one)");
        tasks.Should().Contain(t => t.PrincipalSid == "S-1-5-18" && !t.PrincipalIsGroup, "SYSTEM tasks are user principals");
        tasks.Should().Contain(t => t.PrincipalIsGroup && t.PrincipalSid != null,
            "built-in tasks run as groups (Users, INTERACTIVE, Authenticated Users, ...)");
        tasks.Should().Contain(t => t.RunsElevated, "built-in tasks run at RunLevel Highest");
        tasks.Should().Contain(t => !t.RunsElevated);

        var sounds = tasks.FirstOrDefault(t => string.Equals(t.Path, @"\Microsoft\Windows\Multimedia\SystemSoundsService", StringComparison.OrdinalIgnoreCase));
        if (sounds is not null)
        {
            sounds.PrincipalSid.Should().Be("S-1-5-32-545", "GroupId Users");
            sounds.PrincipalIsGroup.Should().BeTrue();
            sounds.RunsElevated.Should().BeFalse();
        }
        var memDiag = tasks.FirstOrDefault(t => string.Equals(t.Path, @"\Microsoft\Windows\MemoryDiagnostic\AutomaticOfflineMemoryDiagnostic", StringComparison.OrdinalIgnoreCase));
        if (memDiag is not null)
        {
            memDiag.PrincipalSid.Should().Be("S-1-5-32-544", "GroupId Administrators");
            memDiag.PrincipalIsGroup.Should().BeTrue();
            memDiag.RunsElevated.Should().BeTrue("RunLevel Highest");
        }
    }
}

/// <summary>
/// P7 SR-1, the mocked half of <c>Principal_is_carried</c>: <see cref="TaskSchedulerService.ReadPrincipal"/>
/// over a fake account-to-SID translation, so the user / SYSTEM / group / elevated / untranslatable
/// cases do not depend on which tasks the host happens to have.
/// </summary>
[Trait("Category", "Unit")]
public class TaskSchedulerServicePrincipalTests
{
    private const string BobSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private static readonly Dictionary<string, string> Accounts = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"CONTOSO\bob"] = BobSid,
        ["SYSTEM"] = "S-1-5-18",
        ["Users"] = "S-1-5-32-545",
        ["Administrators"] = "S-1-5-32-544",
    };

    private readonly List<string> _asked = new();

    private string? Translate(string account)
    {
        _asked.Add(account);
        return Accounts.TryGetValue(account, out var sid) ? sid : null;
    }

    [Fact]
    public void User_task_is_a_user_principal()
    {
        TaskSchedulerService.ReadPrincipal(@"CONTOSO\bob", null, groupLogon: false, highest: false, Translate)
            .Should().Be((BobSid, false, false));
        _asked.Should().Equal(@"CONTOSO\bob");
    }

    [Fact]
    public void System_task_is_a_user_principal()
    {
        TaskSchedulerService.ReadPrincipal("SYSTEM", null, false, false, Translate).Should().Be(("S-1-5-18", false, false));
    }

    [Fact]
    public void Group_id_makes_a_group_principal_and_wins_over_the_user_id()
    {
        TaskSchedulerService.ReadPrincipal(@"CONTOSO\bob", "Users", false, false, Translate).Should().Be(("S-1-5-32-545", true, false));
        _asked.Should().Equal("Users");
    }

    [Fact]
    public void Group_logon_type_alone_makes_a_group_principal()
    {
        TaskSchedulerService.ReadPrincipal("Users", null, groupLogon: true, highest: false, Translate).Should().Be(("S-1-5-32-545", true, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Run_level_highest_is_elevated(bool highest)
    {
        TaskSchedulerService.ReadPrincipal(null, "Administrators", false, highest, Translate).RunsElevated.Should().Be(highest);
    }

    [Fact]
    public void Account_that_does_not_translate_gives_a_null_sid()
    {
        var p = TaskSchedulerService.ReadPrincipal(@"GONE\nobody", null, false, true, Translate);

        p.Sid.Should().BeNull("the resolver then reports 'principal could not be resolved to a SID'");
        p.IsGroup.Should().BeFalse();
        p.RunsElevated.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", null)]
    public void No_account_gives_a_null_sid_without_translating(string? userId, string? groupId)
    {
        TaskSchedulerService.ReadPrincipal(userId, groupId, false, false, Translate).Sid.Should().BeNull();
        _asked.Should().BeEmpty();
    }

    [Fact]
    public void Account_name_is_trimmed_before_translating()
    {
        TaskSchedulerService.ReadPrincipal("  SYSTEM ", null, false, false, Translate).Sid.Should().Be("S-1-5-18");
        _asked.Should().Equal("SYSTEM");
    }
}

/// <summary>
/// P7 SR-1 GREEN: the account-to-SID translation <c>ListDetailedAsync</c> hands to ReadPrincipal. It is
/// private, so it is reached by name (the P5Seams precedent); a SID string is used directly, an
/// account goes through NTAccount, and neither failure throws. Integration: a local LSA lookup.
/// </summary>
[Trait("Category", "Integration")]
public class TaskSchedulerServiceToSidTests
{
    private static string? ToSid(string account)
    {
        var m = typeof(TaskSchedulerService).GetMethod("ToSid",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        if (m is null) throw new Xunit.Sdk.XunitException("TaskSchedulerService.ToSid(string) not found");
        return (string?)m.Invoke(null, new object[] { account });
    }

    [Theory]
    [InlineData("S-1-5-18", "S-1-5-18")]
    [InlineData("S-1-5-32-545", "S-1-5-32-545")]
    [InlineData(@"NT AUTHORITY\SYSTEM", "S-1-5-18")]
    [InlineData(@"BUILTIN\Users", "S-1-5-32-545")]
    public void Sid_strings_are_used_directly_and_accounts_are_translated(string account, string expected)
    {
        ToSid(account).Should().Be(expected);
    }

    [Theory]
    [InlineData("S-1-not-a-sid")]
    [InlineData(@"WMCP-NO-SUCH-DOMAIN\nobody-p7")]
    public void Untranslatable_principals_are_null_not_an_exception(string account)
    {
        ToSid(account).Should().BeNull();
    }
}

/// <summary>
/// P7 review F8: the service-account names Task Scheduler stores (LocalSystem, LocalService,
/// NetworkService) map to their SIDs, with or without "NT AUTHORITY\", in any case. Checked through
/// ReadPrincipal with the real (private) ToSid, so it holds wherever the mapping lives.
/// </summary>
[Trait("Category", "Integration")]
public class TaskSchedulerServiceServiceAccountTests
{
    private static string? ToSid(string account)
    {
        var m = typeof(TaskSchedulerService).GetMethod("ToSid",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        if (m is null) throw new Xunit.Sdk.XunitException("TaskSchedulerService.ToSid(string) not found");
        return (string?)m.Invoke(null, new object[] { account });
    }

    [Theory]
    [InlineData("LocalSystem", "S-1-5-18")]
    [InlineData("localsystem", "S-1-5-18")]
    [InlineData(@"NT AUTHORITY\LocalSystem", "S-1-5-18")]
    [InlineData("LocalService", "S-1-5-19")]
    [InlineData(@"nt authority\localservice", "S-1-5-19")]
    [InlineData("NetworkService", "S-1-5-20")]
    [InlineData(@"NT AUTHORITY\NETWORKSERVICE", "S-1-5-20")]
    public void F8_service_account_names_map_to_their_sids(string account, string sid)
    {
        TaskSchedulerService.ReadPrincipal(account, null, false, false, ToSid).Sid.Should().Be(sid);
    }
}
