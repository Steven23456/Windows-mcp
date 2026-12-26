using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Startup;
using Xunit;

namespace WindowsMcp.Tests.Startup;

/// <summary>
/// P7 SR-2 (and SR-1 in the summary): the flagged list is grouped High, Medium, Low under
/// <c>== Flagged (H high, M medium, L low) ==</c>, each tier with a <c>-- Tier (n) --</c> heading that
/// is always present; lines keep today's text and order within a tier. The summary classifies with
/// the host's <see cref="KnownFolders.Current"/>, so these paths are built from the host's folders.
/// The pre-P7 renderer rows are in StartupHelpersTests.cs (same partial class).
/// </summary>
public partial class StartupReportRendererTests
{
    private static string WinPath(params string[] parts) => Path.Combine(new[] { P7Com.Win }.Concat(parts).ToArray());
    private static string PfPath(params string[] parts) => Path.Combine(new[] { P7Com.ProgramFiles }.Concat(parts).ToArray());

    /// <summary>The flagged block: from its heading up to the next blank line.</summary>
    private static string[] FlaggedBlock(string summary)
    {
        var lines = Lines(summary);
        int start = Array.FindIndex(lines, l => l.StartsWith("== Flagged (", StringComparison.Ordinal));
        start.Should().BeGreaterThan(-1, "the summary has a flagged heading");
        int end = Array.FindIndex(lines, start + 1, l => l.Length == 0);
        return lines[start..(end < 0 ? lines.Length : end)];
    }

    /// <summary>Lines of the flagged block by tier name (High / Medium / Low).</summary>
    private static Dictionary<string, List<string>> Tiers(string summary)
    {
        var tiers = new Dictionary<string, List<string>>();
        string? current = null;
        foreach (var line in FlaggedBlock(summary).Skip(1))
        {
            if (line.StartsWith("-- ", StringComparison.Ordinal))
            {
                current = line[3..line.IndexOf(' ', 3)];
                tiers[current] = new List<string>();
            }
            else if (current is not null)
            {
                tiers[current].Add(line);
            }
        }
        return tiers;
    }

    [Fact]
    public void Summary_is_grouped_by_severity()
    {
        string vendor = PfPath("V", "v.exe");
        string gone = WinPath("System32", "wmcp-p7-gone.exe");
        var dto = ReportFixtures.Empty(
            run: new[]
            {
                new RunEntry("HKCU", "Run", "Evil", @"C:\Users\x\evil.exe", true, true, false, null),
                new RunEntry("HKLM", "Run", "Vendor", vendor, true, true, false, null),
            },
            tasks: new[] { new StartupTaskEntry(@"\Gone", "Ready", gone, null, new[] { "Logon" }, false, false, null) })
            with
        {
            Services = new[] { new StartupServiceEntry("L", "L", "Running", "Unknown", null, false, null) },
            Drivers = new[] { new StartupDriverEntry("D", "D", "Running", "Boot", @"C:\wmcp\d.sys", true, false, null) },
        };

        var block = FlaggedBlock(StartupReportRenderer.RenderSummary(dto));

        block.Should().Equal(
            "== Flagged (2 high, 1 medium, 2 low) ==",
            "-- High (2) --",
            @"  [run] HKCU Evil = C:\Users\x\evil.exe  [UNTRUSTED]",
            @"  [driver] D -> C:\wmcp\d.sys  [UNTRUSTED]",
            "-- Medium (1) --",
            $"  [run] HKLM Vendor = {vendor}  [UNTRUSTED]",
            "-- Low (2) --",
            $@"  [task] \Gone -> {gone}  [MISSING UNTRUSTED]",
            "  [service] L -> (ImagePath unreadable)  [UNREADABLE]");
    }

    [Fact]
    public void Summary_shows_every_tier_heading_even_at_zero()
    {
        var block = FlaggedBlock(StartupReportRenderer.RenderSummary(ReportFixtures.Empty()));

        block.Should().Equal(
            "== Flagged (0 high, 0 medium, 0 low) ==",
            "-- High (0) --",
            "-- Medium (0) --",
            "-- Low (0) --");
    }

    [Fact]
    public void Summary_no_longer_has_the_flat_heading()
    {
        var text = StartupReportRenderer.RenderSummary(ReportFixtures.Empty());

        text.Should().NotContain("== Flagged: untrusted or missing target");
    }

    [Fact]
    public void Summary_ranks_from_the_entries_even_when_Flagged_was_not_filled()
    {
        // Callers (and every pre-P7 renderer row) hand RenderSummary a DTO whose Flagged is empty: the
        // renderer ranks the entries itself rather than trusting a pre-filled list.
        var dto = ReportFixtures.Empty(run: new[] { new RunEntry("HKCU", "Run", "Evil", @"C:\Users\x\evil.exe", true, true, false, null) });
        dto.Flagged.Should().BeEmpty();

        Tiers(StartupReportRenderer.RenderSummary(dto))["High"].Should().ContainSingle()
            .Which.Should().Be(@"  [run] HKCU Evil = C:\Users\x\evil.exe  [UNTRUSTED]");
    }

    // ---- COM-handler tasks -----------------------------------------------------------------

    private static StartupTaskEntry ComEntry(string? actionPath, bool exists, bool? trusted, ComResolution res) =>
        new(@"\P7\Com", "Ready", actionPath, $"(COM handler {P7Com.Id})", new[] { "Logon" }, exists, trusted, trusted == true ? "Microsoft Windows" : null)
        {
            ComClassId = P7Com.Id,
            ComResolution = res,
        };

    private static ComCandidate Machine(string path, bool exists, bool trusted) =>
        new("machine", null, path, exists, trusted, trusted ? "Microsoft Windows" : null);

    private static StartupTaskEntry ComCase(string scenario)
    {
        string sysDll = WinPath("System32", "wmcp-p7-h.dll");
        return scenario switch
        {
            "certain-user-untrusted" => ComEntry(P7Com.EvilDll, true, false,
                new ComResolution("user", "64-bit", true, null, [new ComCandidate("user", P7Com.UserSid, P7Com.EvilDll, null, null, null)], null, null)),
            "certain-trusted" => ComEntry(sysDll, true, true,
                new ComResolution("machine", "64-bit", true, null, [new ComCandidate("machine", null, sysDll, null, null, null)], null, null)),
            "profile-not-loaded-trusted" => ComEntry(sysDll, false, null,
                new ComResolution("machine", "64-bit", false, "profile not loaded", [Machine(sysDll, true, true)], Machine(sysDll, true, true), null)),
            "profile-not-loaded-untrusted" => ComEntry(@"C:\Vendor-wmcp\h.dll", false, null,
                new ComResolution("machine", "64-bit", false, "profile not loaded", [Machine(@"C:\Vendor-wmcp\h.dll", true, false)], Machine(@"C:\Vendor-wmcp\h.dll", true, false), null)),
            "profile-not-loaded-missing" => ComEntry(WinPath("System32", "wmcp-p7-gone.dll"), false, null,
                new ComResolution("machine", "64-bit", false, "profile not loaded",
                    [Machine(WinPath("System32", "wmcp-p7-gone.dll"), false, false)], Machine(WinPath("System32", "wmcp-p7-gone.dll"), false, false), null)),
            "group-override" => ComEntry(sysDll, false, null,
                new ComResolution("machine", "64-bit", false, "per-user override in a loaded profile",
                    [new ComCandidate("user", P7Com.SidA, P7Com.EvilDll, true, false, null), Machine(sysDll, true, true)], Machine(sysDll, true, true), 2)),
            "elevated-trusted" => ComEntry(sysDll, false, null,
                new ComResolution("machine", "64-bit", false, "elevated task; whether a per-user registration applies is not established",
                    [new ComCandidate("user", P7Com.UserSid, WinPath("System32", "wmcp-p7-u.dll"), true, true, "Microsoft Windows"), Machine(sysDll, true, true)],
                    Machine(sysDll, true, true), null)),
            "local-32-only" => ComEntry(WinPath("SysWOW64", "cmd.exe"), false, null,
                new ComResolution("machine", "32-bit", false, "32-bit-only local server; activation by the 64-bit task host is not established",
                    [Machine(WinPath("SysWOW64", "cmd.exe"), true, true)], Machine(WinPath("SysWOW64", "cmd.exe"), true, true), null)),
            "unresolved" => ComEntry(null, false, null,
                new ComResolution("unresolved", null, true, "CLSID not registered", [], null, null)),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
    }

    /// <summary>Tier and tag for each resolution case; null tier = not flagged.</summary>
    [Theory]
    [InlineData("certain-user-untrusted", "High", "[UNTRUSTED]")]
    [InlineData("certain-trusted", null, null)]
    [InlineData("profile-not-loaded-trusted", "Low", "UNVERIFIED")]
    [InlineData("profile-not-loaded-untrusted", "High", "UNTRUSTED")]
    [InlineData("profile-not-loaded-missing", "Low", "MISSING")]
    [InlineData("group-override", "High", "UNTRUSTED")]
    [InlineData("elevated-trusted", "Low", "UNVERIFIED")]
    [InlineData("local-32-only", "Low", "UNVERIFIED")]
    [InlineData("unresolved", "Low", "[UNREADABLE]")]
    public void Com_handler_resolution_cases_render(string scenario, string? tier, string? tag)
    {
        var dto = ReportFixtures.Empty(tasks: new[] { ComCase(scenario) });

        var tiers = Tiers(StartupReportRenderer.RenderSummary(dto));
        var placed = tiers.SelectMany(kv => kv.Value.Where(l => l.Contains(@"\P7\Com")).Select(l => (Tier: kv.Key, Line: l))).ToArray();

        if (tier is null)
        {
            placed.Should().BeEmpty("a certain, trusted, present handler is not flagged");
            return;
        }
        placed.Should().ContainSingle();
        placed[0].Tier.Should().Be(tier);
        placed[0].Line.Should().Contain(tag!);
        if (tag == "UNVERIFIED")
        {
            placed[0].Line.Should().NotContain("UNTRUSTED", "an unverified entry shows no trust verdict");
            placed[0].Line.Should().NotContain("trusted=");
            placed[0].Line.Should().Contain(dto.ScheduledTasks[0].ComResolution!.Reason!, "the reason is in the line");
        }
    }

    [Fact]
    public void Unresolvable_com_handler_is_unreadable()
    {
        var dto = ReportFixtures.Empty(tasks: new[] { ComCase("unresolved") });

        var low = Tiers(StartupReportRenderer.RenderSummary(dto))["Low"];

        low.Should().ContainSingle(l => l.Contains(@"\P7\Com"))
            .Which.Should().EndWith("[UNREADABLE]").And.NotContain("UNTRUSTED").And.NotContain("MISSING");
    }

    [Fact]
    public void Full_render_of_an_uncertain_com_handler_shows_no_trust_verdict()
    {
        var dto = ReportFixtures.Empty(tasks: new[] { ComCase("profile-not-loaded-trusted") });

        var line = Lines(StartupReportRenderer.Render(dto)).Single(l => l.Contains(@"\P7\Com"));

        line.Should().NotContain("trusted=N").And.NotContain("trusted=Y").And.NotContain("trusted=Microsoft");
        line.Should().ContainEquivalentOf("unverified", "null Trusted renders as no verdict");
    }
}
