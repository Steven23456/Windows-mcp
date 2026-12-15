using FluentAssertions;
using WindowsMcp.Hosting;
using Xunit;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// E-10: the named toolsets (<see cref="Toolsets.Sets"/>) and S-1's catalog of wire names
/// (<see cref="ToolCatalog.AllNames"/>). The design note's "Sets" table is copied here literally so a
/// change to a set is a visible diff in two places; the invariants are the note's own: every
/// discovered tool is in at least one set, every name in a set is a discovered tool, and <c>ui</c>
/// shares nothing with <c>forensics</c> (E-10 "Done when"). The discovered names come from
/// <see cref="DrivingToolsTests.WireNames"/> - reflection over the assembly, independent of the
/// production catalog under test.
/// </summary>
[Trait("Category", "Unit")]
public class ToolsetsTests
{
    /// <summary>docs/design/S-1-E-10-tool-filtering.md, "Sets", verbatim.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> DesignSets = new Dictionary<string, string[]>
    {
        ["ui"] =
        [
            "snapshot", "click", "drag", "hover", "key", "shortcut", "type", "scroll", "focus", "get_state", "get_element",
            "get_text", "get_table", "find_element", "assert_element", "interact_element", "multi_select", "multi_edit",
            "wait", "wait_for", "switch_to_window", "window", "multi_monitor", "screenshot", "ocr", "clipboard",
            "file_dialog", "notification", "launch", "audio", "sequence",
        ],
        ["files"] =
        [
            "file_read", "file_write", "file_edit", "file_manage", "file_search", "file_info", "file_hash", "file_streams",
            "archive",
        ],
        ["admin"] =
        [
            "process", "process_inspect", "start_process", "powershell", "job", "system_info", "wmi_query", "env",
            "power_action", "service", "scheduled_task", "registry_get", "registry_set", "registry_delete", "network",
            "firewall", "http_request", "scrape", "disk_inspect", "storage_health", "reliability", "event_log", "driver_list",
        ],
        ["forensics"] =
        [
            "startup_report", "security_audit", "defender_status", "verify_signature", "cert_store", "integrity",
            "fs_changes", "watch", "event_log", "reliability", "driver_list", "process_inspect", "file_hash",
            "file_streams", "file_info", "registry_get", "disk_inspect",
        ],
    };

    private static HashSet<string> Discovered() => new(DrivingToolsTests.WireNames(), StringComparer.Ordinal);

    // ---- the test's own copy of the table is the design note's ----------------------------------

    [Fact]
    public void Design_table_copy_has_the_counts_the_note_states()
    {
        // Guards the literal above: the note heads each row with its size.
        DesignSets["ui"].Should().HaveCount(31).And.OnlyHaveUniqueItems();
        DesignSets["files"].Should().HaveCount(9).And.OnlyHaveUniqueItems();
        DesignSets["admin"].Should().HaveCount(23).And.OnlyHaveUniqueItems();
        DesignSets["forensics"].Should().HaveCount(17).And.OnlyHaveUniqueItems();
    }

    // ---- ToolCatalog --------------------------------------------------------------------------------

    [Fact]
    public void AllNames_is_every_discovered_wire_name()
    {
        ToolCatalog.AllNames.Should().BeEquivalentTo(Discovered(),
            "--tools and --exclude-tools are validated against exactly what WithToolsFromAssembly serves");
    }

    [Fact]
    public void AllNames_holds_the_seventy_one_tools()
    {
        ToolCatalog.AllNames.Should().HaveCount(71);
    }

    [Fact]
    public void AllNames_are_wire_names_not_method_names()
    {
        ToolCatalog.AllNames.Should().Contain(["file_read", "switch_to_window", "registry_delete", "sequence"])
            .And.NotContain(["FileRead", "SwitchToWindow"]);
        ToolCatalog.AllNames.Should().OnlyContain(n => n == n.ToLowerInvariant(), "the canonical form is the lower-case wire name");
    }

    // ---- Toolsets: names and exact membership -------------------------------------------------------

    [Fact]
    public void Sets_are_exactly_the_four_named_in_the_design()
    {
        Toolsets.Sets.Keys.Should().BeEquivalentTo(["ui", "files", "admin", "forensics"]);
    }

    [Theory]
    [InlineData("ui")]
    [InlineData("files")]
    [InlineData("admin")]
    [InlineData("forensics")]
    public void Each_set_has_exactly_the_design_tables_members(string set)
    {
        Toolsets.Sets.Should().ContainKey(set);
        Toolsets.Sets[set].Should().BeEquivalentTo(DesignSets[set],
            "the table in Hosting/Toolsets.cs is the design note's 'Sets' table, member for member");
    }

    // ---- Toolsets: invariants ------------------------------------------------------------------------

    [Fact]
    public void Every_discovered_tool_is_in_at_least_one_set()
    {
        var inSomeSet = Toolsets.Sets.Values.SelectMany(s => s).ToHashSet(StringComparer.Ordinal);

        Discovered().Where(t => !inSomeSet.Contains(t))
            .Should().BeEmpty("a new tool must be put in a set, or --toolset can never serve it");
    }

    [Fact]
    public void Every_name_in_a_set_is_a_discovered_tool()
    {
        var discovered = Discovered();
        Toolsets.Sets.Should().HaveCount(4, "an empty table would make the sweep below vacuous");

        Toolsets.Sets.SelectMany(kv => kv.Value.Select(t => $"{kv.Key}:{t}"))
            .Where(entry => !discovered.Contains(entry[(entry.IndexOf(':') + 1)..]))
            .Should().BeEmpty("a renamed tool must not dangle in a set (matched against the exact wire name)");
    }

    [Fact]
    public void The_sets_together_cover_all_seventy_one_tools()
    {
        Toolsets.Sets.Values.SelectMany(s => s).Distinct(StringComparer.Ordinal).Should().HaveCount(71);
    }

    [Fact]
    public void Ui_shares_no_tool_with_forensics()
    {
        // E-10 "Done when": --toolset ui serves the UI-automation tools and nothing forensic.
        Toolsets.Sets.Should().ContainKeys("ui", "forensics");
        Toolsets.Sets["ui"].Should().NotBeEmpty("an empty ui set would make the disjointness vacuous");
        Toolsets.Sets["ui"].Intersect(Toolsets.Sets["forensics"], StringComparer.Ordinal).Should().BeEmpty();
    }

    [Fact]
    public void Set_members_are_canonical_lower_case()
    {
        Toolsets.Sets.Values.SelectMany(s => s).Should().NotBeEmpty()
            .And.OnlyContain(n => n == n.ToLowerInvariant());
    }
}
