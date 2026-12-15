using System.Text.RegularExpressions;
using FluentAssertions;
using WindowsMcp.Hosting;
using Xunit;

namespace WindowsMcp.Tests.Hosting;

/// <summary>
/// S-1 / E-10: <c>--tools</c>, <c>--exclude-tools</c>, <c>--toolset</c> and their
/// <c>WINDOWSMCP_*</c> fallbacks, as <see cref="ServerOptions.Parse"/> reads them -
/// docs/design/S-1-E-10-tool-filtering.md "Surface" and "Rules" 1-5 and 8-9. Every expected served
/// set is computed from <see cref="ToolsetsTests.DesignSets"/> and <see cref="DrivingToolsTests.WireNames"/>
/// (the test's own copies), never from the production table under test.
/// </summary>
[Trait("Category", "Unit")]
public class ServerOptionsToolFilterTests
{
    private static readonly Func<string, string?> NoEnv = _ => null;

    private static Func<string, string?> Env(params (string Name, string Value)[] pairs) =>
        name => pairs.FirstOrDefault(p => p.Name == name).Value;

    private static ServerOptions Parse(params string[] args) => ServerOptions.Parse(args, NoEnv);

    private static string[] All() => DrivingToolsTests.WireNames();

    private static string[] Set(string name) => ToolsetsTests.DesignSets[name];

    private static OptionsException Refused(string[] args, Func<string, string?>? env = null)
    {
        var act = () => ServerOptions.Parse(args, env ?? NoEnv);
        var ex = act.Should().Throw<OptionsException>().Which;
        ex.Message.Should().NotStartWith("Unknown option '--", "the three options are known; the refusal must be about the value");
        return ex;
    }

    // ---- Rule 5: no filter option = today ---------------------------------------------------------

    [Fact]
    public void No_filter_option_leaves_all_three_lists_unset()
    {
        var o = Parse();

        o.Tools.Should().BeNull();
        o.ExcludeTools.Should().BeNull();
        o.Toolsets.Should().BeNull();
    }

    [Fact]
    public void No_filter_option_serves_every_tool()
    {
        Parse().ServedTools.Should().BeEquivalentTo(All()).And.HaveCount(71);
        Parse("--transport", "http").ServedTools.Should().BeEquivalentTo(All());
    }

    [Fact]
    public void The_stdio_default_serves_every_tool()
    {
        ServerOptions.Stdio.ServedTools.Should().BeEquivalentTo(All());
    }

    // ---- each option, its environment fallback, both transports -----------------------------------

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Tools_flag_serves_exactly_the_named_tools(string transport)
    {
        var o = Parse("--transport", transport, "--tools", "screenshot,ocr");

        o.Tools.Should().BeEquivalentTo(["screenshot", "ocr"]);
        o.ServedTools.Should().BeEquivalentTo(["screenshot", "ocr"]);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Exclude_tools_flag_serves_everything_but_the_named_tools(string transport)
    {
        var o = Parse("--transport", transport, "--exclude-tools", "powershell,registry_set");

        o.ExcludeTools.Should().BeEquivalentTo(["powershell", "registry_set"]);
        o.Tools.Should().BeNull();
        o.ServedTools.Should().BeEquivalentTo(All().Except(["powershell", "registry_set"])).And.HaveCount(69);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Toolset_flag_serves_exactly_the_set(string transport)
    {
        var o = Parse("--transport", transport, "--toolset", "files");

        o.Toolsets.Should().BeEquivalentTo(["files"]);
        o.ServedTools.Should().BeEquivalentTo(Set("files"));
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Tools_environment_variable_is_the_fallback(string transport)
    {
        var o = ServerOptions.Parse(["--transport", transport], Env(("WINDOWSMCP_TOOLS", "screenshot,ocr")));

        o.Tools.Should().BeEquivalentTo(["screenshot", "ocr"]);
        o.ServedTools.Should().BeEquivalentTo(["screenshot", "ocr"]);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Exclude_tools_environment_variable_is_the_fallback(string transport)
    {
        var o = ServerOptions.Parse(["--transport", transport], Env(("WINDOWSMCP_EXCLUDE_TOOLS", "powershell")));

        o.ExcludeTools.Should().BeEquivalentTo(["powershell"]);
        o.ServedTools.Should().BeEquivalentTo(All().Except(["powershell"]));
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void Toolset_environment_variable_is_the_fallback(string transport)
    {
        var o = ServerOptions.Parse(["--transport", transport], Env(("WINDOWSMCP_TOOLSET", "ui")));

        o.Toolsets.Should().BeEquivalentTo(["ui"]);
        o.ServedTools.Should().BeEquivalentTo(Set("ui"));
    }

    [Fact]
    public void Filter_environment_variables_apply_in_stdio_mode_unlike_the_http_only_ones()
    {
        // They are not HTTP-only options: the plain no-argument stdio launch honours them.
        var o = ServerOptions.Parse([], Env(("WINDOWSMCP_EXCLUDE_TOOLS", "powershell")));

        o.Transport.Should().Be(TransportKind.Stdio);
        o.ServedTools.Should().NotContain("powershell").And.HaveCount(70);
    }

    [Fact]
    public void Filter_flags_are_not_refused_without_transport_http()
    {
        var act = () => Parse("--tools", "screenshot", "--exclude-tools", "ocr", "--toolset", "files");

        act.Should().NotThrow("the filter options are valid under both transports");
    }

    // ---- the command line owns the filter as a unit (review F1, decision D1) ------------------------
    // If ANY of --tools / --exclude-tools / --toolset is on the command line, all three filter variables
    // are ignored: not read, not validated. Otherwise the three variables apply together. Per-option
    // precedence (the rule before D1) let a User-level WINDOWSMCP_TOOLSET=admin, which EnvironmentRepair
    // restores even into a stripped environment, widen `--tools screenshot` into a server with powershell.

    private static readonly string[] FilterVariables = ["WINDOWSMCP_TOOLS", "WINDOWSMCP_EXCLUDE_TOOLS", "WINDOWSMCP_TOOLSET"];

    /// <summary>An environment that serves <paramref name="pairs"/> and records every name the parser asked for.</summary>
    private static Func<string, string?> RecordingEnv(List<string> read, params (string Name, string Value)[] pairs) =>
        name =>
        {
            read.Add(name);
            return pairs.FirstOrDefault(p => p.Name == name).Value;
        };

    [Fact]
    public void Tools_flag_beats_its_environment_variable()
    {
        var o = ServerOptions.Parse(["--tools", "screenshot"], Env(("WINDOWSMCP_TOOLS", "ocr")));

        o.Tools.Should().BeEquivalentTo(["screenshot"]);
        o.ServedTools.Should().BeEquivalentTo(["screenshot"]);
    }

    [Fact]
    public void Exclude_tools_flag_replaces_the_environment_exclusion_rather_than_adding_to_it()
    {
        // D1 case: env WINDOWSMCP_EXCLUDE_TOOLS=start_process + --exclude-tools powershell -> only powershell is excluded.
        var o = ServerOptions.Parse(["--exclude-tools", "powershell"], Env(("WINDOWSMCP_EXCLUDE_TOOLS", "start_process")));

        o.ExcludeTools.Should().BeEquivalentTo(["powershell"]);
        o.ServedTools.Should().Contain("start_process").And.NotContain("powershell").And.HaveCount(70);
    }

    [Fact]
    public void Toolset_flag_beats_its_environment_variable()
    {
        var o = ServerOptions.Parse(["--toolset", "files"], Env(("WINDOWSMCP_TOOLSET", "ui")));

        o.Toolsets.Should().BeEquivalentTo(["files"]);
        o.ServedTools.Should().BeEquivalentTo(Set("files"));
    }

    [Fact]
    public void A_toolset_environment_variable_does_not_widen_a_tools_flag()
    {
        // D1 case: the review's F1 reproduction. env TOOLSET=admin + --tools screenshot -> {screenshot}.
        var o = ServerOptions.Parse(["--tools", "screenshot"], Env(("WINDOWSMCP_TOOLSET", "admin")));

        o.Toolsets.Should().BeNull("a filter flag on the command line means WINDOWSMCP_TOOLSET is not read");
        o.ServedTools.Should().BeEquivalentTo(["screenshot"]).And.NotContain("powershell");
    }

    [Fact]
    public void A_tools_environment_variable_does_not_narrow_an_exclude_tools_flag()
    {
        var o = ServerOptions.Parse(["--exclude-tools", "powershell"], Env(("WINDOWSMCP_TOOLS", "ocr")));

        o.Tools.Should().BeNull("a filter flag on the command line means WINDOWSMCP_TOOLS is not read");
        o.ServedTools.Should().BeEquivalentTo(All().Except(["powershell"])).And.HaveCount(70);
    }

    [Fact]
    public void An_exclude_tools_environment_variable_does_not_trim_a_tools_flag()
    {
        var o = ServerOptions.Parse(["--tools", "screenshot,ocr"], Env(("WINDOWSMCP_EXCLUDE_TOOLS", "screenshot")));

        o.ExcludeTools.Should().BeNull("a filter flag on the command line means WINDOWSMCP_EXCLUDE_TOOLS is not read");
        o.ServedTools.Should().BeEquivalentTo(["screenshot", "ocr"]);
    }

    [Fact]
    public void A_filter_flag_on_the_command_line_ignores_all_three_environment_variables()
    {
        // Replaces A_flag_wins_only_for_its_own_option_the_other_environment_variables_still_apply (D1).
        var env = Env(("WINDOWSMCP_TOOLS", "ocr"), ("WINDOWSMCP_EXCLUDE_TOOLS", "file_write"), ("WINDOWSMCP_TOOLSET", "ui"));

        var o = ServerOptions.Parse(["--toolset", "files"], env);

        o.Toolsets.Should().BeEquivalentTo(["files"]);
        o.Tools.Should().BeNull();
        o.ExcludeTools.Should().BeNull();
        o.ServedTools.Should().BeEquivalentTo(Set("files"));
    }

    [Theory]
    [InlineData("--tools", "screenshot")]
    [InlineData("--exclude-tools", "powershell")]
    [InlineData("--toolset", "files")]
    [InlineData("--TOOLS", "screenshot")]            // option names are case-insensitive, so this is a filter flag too
    [InlineData("--Exclude-Tools", "powershell")]
    public void Any_filter_flag_means_no_filter_environment_variable_is_even_read(string flag, string value)
    {
        var read = new List<string>();
        var env = RecordingEnv(read, ("WINDOWSMCP_TOOLS", "ocr"), ("WINDOWSMCP_EXCLUDE_TOOLS", "file_write"), ("WINDOWSMCP_TOOLSET", "ui"));

        ServerOptions.Parse([flag, value], env);

        read.Should().NotContain(FilterVariables, "D1: with {0} on the command line the filter variables are not read", flag);
    }

    [Theory]
    [InlineData("--tools=screenshot", "WINDOWSMCP_TOOLS", "no_such_tool,,")]
    [InlineData("--tools=screenshot", "WINDOWSMCP_EXCLUDE_TOOLS", "no_such_tool")]
    [InlineData("--tools=screenshot", "WINDOWSMCP_TOOLSET", "nope_set")]
    [InlineData("--exclude-tools=powershell", "WINDOWSMCP_TOOLS", "no_such_tool")]
    [InlineData("--exclude-tools=powershell", "WINDOWSMCP_EXCLUDE_TOOLS", ",,")]
    [InlineData("--exclude-tools=powershell", "WINDOWSMCP_TOOLSET", "ui,,files")]
    [InlineData("--toolset=files", "WINDOWSMCP_TOOLS", "screenshot,")]
    [InlineData("--toolset=files", "WINDOWSMCP_EXCLUDE_TOOLS", "nope_x")]
    [InlineData("--toolset=files", "WINDOWSMCP_TOOLSET", "nope_set")]
    public void An_invalid_filter_environment_value_is_not_refused_when_any_filter_flag_is_given(string flag, string variable, string value)
    {
        // D1: "not validated". An operator who types a filter flag must be able to start the server
        // whatever a stale User-level variable holds.
        var act = () => ServerOptions.Parse([flag], Env((variable, value)));

        act.Should().NotThrow("{0} on the command line means {1} is ignored, not validated", flag, variable);
    }

    [Fact]
    public void An_environment_exclusion_that_would_empty_the_served_set_is_ignored_when_a_filter_flag_is_given()
    {
        var o = ServerOptions.Parse(["--toolset", "files"], Env(("WINDOWSMCP_EXCLUDE_TOOLS", string.Join(",", All()))));

        o.ServedTools.Should().BeEquivalentTo(Set("files"));
    }

    [Fact]
    public void Without_a_filter_flag_the_three_environment_variables_apply_together()
    {
        var env = Env(("WINDOWSMCP_TOOLS", "ocr"), ("WINDOWSMCP_EXCLUDE_TOOLS", "file_write"), ("WINDOWSMCP_TOOLSET", "files"));

        var o = ServerOptions.Parse([], env);

        o.Toolsets.Should().BeEquivalentTo(["files"]);
        o.Tools.Should().BeEquivalentTo(["ocr"]);
        o.ExcludeTools.Should().BeEquivalentTo(["file_write"]);
        o.ServedTools.Should().BeEquivalentTo(Set("files").Append("ocr").Except(["file_write"]));
    }

    [Fact]
    public void A_non_filter_flag_does_not_take_the_filter_away_from_the_environment()
    {
        // Only the three filter flags own the filter; --flash or --transport on the command line do not.
        var env = Env(("WINDOWSMCP_TOOLSET", "ui"), ("WINDOWSMCP_EXCLUDE_TOOLS", "wait"));

        var o = ServerOptions.Parse(["--transport", "http", "--bind", "127.0.0.1", "--flash", "off"], env);

        o.ServedTools.Should().BeEquivalentTo(Set("ui").Except(["wait"]));
    }

    [Fact]
    public void Non_filter_environment_variables_still_apply_when_a_filter_flag_is_given()
    {
        var env = Env(("WINDOWSMCP_SCREENSHOT_SCALE", "0.5"), ("WINDOWSMCP_MAX_TREE_ELEMENTS", "200"),
                      ("WINDOWSMCP_FLASH", "off"), ("WINDOWSMCP_CONTROL_INDICATOR", "off"), ("WINDOWSMCP_TOOLSET", "admin"));

        var o = ServerOptions.Parse(["--tools", "screenshot"], env);

        o.ScreenshotScale.Should().Be(0.5);
        o.MaxTreeElements.Should().Be(200);
        o.Flash.Should().BeFalse();
        o.ControlIndicator.Should().BeFalse();
        o.ServedTools.Should().BeEquivalentTo(["screenshot"]);
    }

    [Theory]
    [InlineData("WINDOWSMCP_TOOLS")]
    [InlineData("WINDOWSMCP_EXCLUDE_TOOLS")]
    [InlineData("WINDOWSMCP_TOOLSET")]
    public void Blank_filter_environment_values_count_as_unset(string variable)
    {
        // D6: the existing rule for every WINDOWSMCP_* variable; a value of commas is NOT blank (see below).
        var o = ServerOptions.Parse([], Env((variable, "   ")));

        o.Tools.Should().BeNull();
        o.ExcludeTools.Should().BeNull();
        o.Toolsets.Should().BeNull();
        o.ServedTools.Should().HaveCount(71);
        o.ToolFilterSummary().Should().BeNull("a blank variable is no filter, so there is no filter line");
    }

    // ---- Rule 1: list syntax -----------------------------------------------------------------------

    [Fact]
    public void Entries_are_trimmed()
    {
        var o = Parse("--tools", "  screenshot , ocr\t", "--exclude-tools", " powershell ", "--toolset", " files , ui ");

        o.Tools.Should().BeEquivalentTo(["screenshot", "ocr"]);
        o.ExcludeTools.Should().BeEquivalentTo(["powershell"]);
        o.Toolsets.Should().BeEquivalentTo(["files", "ui"]);
    }

    [Fact]
    public void Names_match_case_insensitively_and_are_stored_canonical()
    {
        var o = Parse("--tools", "ScreenShot,FILE_READ", "--exclude-tools", "PowerShell", "--toolset", "UI,Files");

        o.Tools.Should().BeEquivalentTo(["screenshot", "file_read"]);
        o.ExcludeTools.Should().BeEquivalentTo(["powershell"]);
        o.Toolsets.Should().BeEquivalentTo(["ui", "files"]);
        o.ServedTools.Should().Contain(["screenshot", "file_read"]).And.OnlyContain(n => n == n.ToLowerInvariant());
    }

    [Fact]
    public void A_name_repeated_within_a_list_is_accepted_once()
    {
        var o = Parse("--tools", "screenshot,SCREENSHOT, screenshot,ocr",
                      "--exclude-tools", "powershell,powershell",
                      "--toolset", "files,FILES");

        o.Tools.Should().HaveCount(2).And.BeEquivalentTo(["screenshot", "ocr"]);
        o.ExcludeTools.Should().ContainSingle().Which.Should().Be("powershell");
        o.Toolsets.Should().ContainSingle().Which.Should().Be("files");
    }

    [Theory]
    [InlineData("--tools", "screenshot,,ocr")]
    [InlineData("--tools", "screenshot,")]
    [InlineData("--tools", ",screenshot")]
    [InlineData("--tools", "screenshot, ,ocr")]
    [InlineData("--tools", ",")]
    [InlineData("--tools", " , ")]
    [InlineData("--tools", " ")]
    [InlineData("--exclude-tools", "powershell,,ocr")]
    [InlineData("--exclude-tools", "powershell,")]
    [InlineData("--exclude-tools", ",,")]
    [InlineData("--toolset", "ui,,files")]
    [InlineData("--toolset", "ui,")]
    [InlineData("--toolset", " ")]
    public void An_empty_entry_is_refused(string option, string value)
    {
        var ex = Refused([option, value]);

        ex.Message.Should().Contain(option, "the refusal names the option").And.ContainEquivalentOf("empty");
        ex.Message.Should().NotContain("Unknown option");
    }

    [Theory]
    [InlineData("WINDOWSMCP_TOOLS", "screenshot,,ocr")]
    [InlineData("WINDOWSMCP_TOOLS", " , ")]
    [InlineData("WINDOWSMCP_EXCLUDE_TOOLS", "powershell,")]
    [InlineData("WINDOWSMCP_TOOLSET", ",ui")]
    public void An_empty_entry_in_an_environment_variable_is_refused(string variable, string value)
    {
        var ex = Refused([], Env((variable, value)));

        ex.Message.Should().ContainEquivalentOf("empty");
        // D2 / rule 1: a refusal for an environment value names the variable, not only the flag it stands in for.
        Regex.IsMatch(ex.Message, $@"\b{variable}\b").Should().BeTrue(
            "the value came from {0}, so the refusal names that variable; the message was: {1}", variable, ex.Message);
    }

    [Theory]
    [InlineData("--tools")]
    [InlineData("--exclude-tools")]
    [InlineData("--toolset")]
    public void An_option_with_no_value_is_refused_like_every_other(string option)
    {
        Refused([option + "="]).Message.Should().Contain("requires a value");
        Refused([option]).Message.Should().Contain("requires a value");
    }

    [Theory]
    [InlineData("--tools", "screenshot", "ocr")]
    [InlineData("--exclude-tools", "powershell", "ocr")]
    [InlineData("--toolset", "ui", "files")]
    public void An_option_given_twice_is_refused_a_comma_list_is_the_way_to_repeat(string option, string first, string second)
    {
        Refused([option, first, option, second]).Message.Should().Contain("more than once");
    }

    [Fact]
    public void Equals_form_is_accepted()
    {
        var o = Parse("--tools=screenshot,ocr", "--exclude-tools=ocr", "--toolset=files");

        o.ServedTools.Should().BeEquivalentTo(Set("files").Append("screenshot"));
    }

    [Fact]
    public void Help_still_wins_over_a_filter_option()
    {
        Parse("--tools", "no_such_tool", "--help").ShowHelp.Should().BeTrue();
    }

    // ---- Rule 2: unknown names are a startup refusal ----------------------------------------------

    [Theory]
    [InlineData("--tools")]
    [InlineData("--exclude-tools")]
    public void Unknown_tool_names_are_refused_naming_every_bad_entry_and_listing_the_valid_tools(string option)
    {
        var ex = Refused([option, "screenshot,nope_one,nope_two"]);

        ex.Message.Should().Contain("nope_one").And.Contain("nope_two").And.Contain(option);
        foreach (var tool in All())
            ex.Message.Should().Contain(tool, "the message lists the valid tool names: it is the answer");
    }

    [Theory]
    [InlineData("--tools", "screenshot,nope_x,nope_x")]
    [InlineData("--tools", "nope_x, NOPE_X ,Nope_X,ocr")]
    [InlineData("--exclude-tools", "nope_x,powershell,nope_x")]
    [InlineData("--toolset", "ui,nope_x,NOPE_X")]
    public void A_repeated_unknown_name_is_named_once_whatever_its_case(string option, string value)
    {
        // Rule 1 (a repeat is accepted once, case-insensitively) applies to the refusal's list too.
        var ex = Refused([option, value]);

        Regex.Matches(ex.Message, "nope_x", RegexOptions.IgnoreCase).Should().ContainSingle(
            "the unknown entry is reported once, however often and in whatever case it was given; the message was: {0}", ex.Message);
    }

    [Fact]
    public void An_unknown_name_is_reported_as_typed_trimmed()
    {
        var ex = Refused(["--tools", "  NoSuchTool  "]);

        ex.Message.Should().Contain("NoSuchTool", "the operator's own spelling is what they search their config for")
            .And.NotContain("  NoSuchTool");
    }

    [Theory]
    [InlineData("WINDOWSMCP_TOOLS")]
    [InlineData("WINDOWSMCP_EXCLUDE_TOOLS")]
    public void Unknown_tool_names_from_the_environment_are_refused_too(string variable)
    {
        var ex = Refused([], Env((variable, "screenshot,nope_one")));

        ex.Message.Should().Contain("nope_one").And.Contain("registry_delete");
        Regex.IsMatch(ex.Message, $@"\b{variable}\b").Should().BeTrue(
            "D2: the unknown name came from {0}, so the refusal names that variable; the message was: {1}", variable, ex.Message);
    }

    [Theory]
    [InlineData("file-read")]        // hyphen for underscore
    [InlineData("FileRead")]         // the method name, not the wire name
    [InlineData("ui")]               // a set name is not a tool name
    [InlineData("screenshot*")]
    public void Near_miss_tool_names_are_unknown(string name)
    {
        Refused(["--tools", name]).Message.Should().Contain(name);
    }

    [Fact]
    public void Excluding_an_unknown_name_is_refused_even_though_it_would_change_nothing()
    {
        // Rule 3: an exclusion outside the allow side is fine, "it must still be a real tool".
        Refused(["--tools", "screenshot", "--exclude-tools", "no_such_tool"]).Message.Should().Contain("no_such_tool");
    }

    [Fact]
    public void Unknown_set_names_are_refused_naming_every_bad_entry_and_listing_the_valid_sets()
    {
        var ex = Refused(["--toolset", "ui,nope_set,screenshot"]);

        ex.Message.Should().Contain("nope_set").And.Contain("screenshot", "a tool name is not a set name").And.Contain("--toolset");
        foreach (var set in new[] { "ui", "files", "admin", "forensics" })
            Regex.IsMatch(ex.Message, $@"\b{set}\b").Should().BeTrue("the message lists the valid set names; it said: {0}", ex.Message);
    }

    [Fact]
    public void Unknown_set_names_from_the_environment_are_refused_too()
    {
        Refused([], Env(("WINDOWSMCP_TOOLSET", "nope_set"))).Message.Should().Contain("nope_set").And.Contain("forensics")
            .And.Contain("WINDOWSMCP_TOOLSET", "D2: the value came from the variable, so the refusal names it");
    }

    // ---- Rule 3: composition -----------------------------------------------------------------------

    [Fact]
    public void Tools_and_toolset_together_serve_their_union()
    {
        var o = Parse("--toolset", "files", "--tools", "screenshot,ocr");

        o.ServedTools.Should().BeEquivalentTo(Set("files").Concat(["screenshot", "ocr"]));
    }

    [Fact]
    public void Several_toolsets_serve_their_union_once()
    {
        var o = Parse("--toolset", "admin,forensics");

        var expected = Set("admin").Union(Set("forensics")).ToArray();
        expected.Should().HaveCount(34, "admin and forensics share six tools");
        o.ServedTools.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void A_tool_named_in_both_tools_and_its_toolset_is_served_once()
    {
        var o = Parse("--toolset", "files", "--tools", "file_read");

        o.ServedTools.Should().BeEquivalentTo(Set("files"));
    }

    [Fact]
    public void Exclude_is_applied_after_the_union()
    {
        var o = Parse("--toolset", "forensics", "--tools", "screenshot", "--exclude-tools", "event_log,screenshot");

        o.ServedTools.Should().BeEquivalentTo(Set("forensics").Except(["event_log"]));
    }

    [Fact]
    public void Exclude_of_a_set_member_removes_it_even_if_another_set_also_holds_it()
    {
        var o = Parse("--toolset", "admin,forensics", "--exclude-tools", "event_log");

        o.ServedTools.Should().NotContain("event_log").And.HaveCount(33);
    }

    [Fact]
    public void Excluding_a_tool_the_allow_side_never_included_is_fine()
    {
        var o = Parse("--tools", "screenshot", "--exclude-tools", "powershell");

        o.ServedTools.Should().BeEquivalentTo(["screenshot"]);
        o.ExcludeTools.Should().BeEquivalentTo(["powershell"]);
    }

    [Fact]
    public void Ui_toolset_serves_nothing_forensic()
    {
        // E-10 "Done when".
        var o = Parse("--toolset", "ui");

        o.ServedTools.Should().BeEquivalentTo(Set("ui"));
        o.ServedTools.Intersect(Set("forensics")).Should().BeEmpty();
    }

    // ---- Rule 4: nothing served is a refusal --------------------------------------------------------

    [Fact]
    public void Tools_all_excluded_is_refused_naming_both_options()
    {
        var ex = Refused(["--tools", "screenshot", "--exclude-tools", "screenshot"]);

        ex.Message.Should().Contain("--tools").And.Contain("--exclude-tools");
        ex.Message.Should().NotContain("--toolset", "--toolset played no part");
    }

    [Fact]
    public void A_toolset_all_excluded_is_refused_naming_both_options()
    {
        var ex = Refused(["--toolset", "files", "--exclude-tools", string.Join(",", Set("files"))]);

        ex.Message.Should().Contain("--toolset").And.Contain("--exclude-tools");
    }

    [Fact]
    public void Excluding_every_tool_is_refused_naming_the_exclusion()
    {
        var ex = Refused(["--exclude-tools", string.Join(",", All())]);

        ex.Message.Should().Contain("--exclude-tools");
    }

    [Fact]
    public void Excluding_every_tool_from_the_environment_is_refused()
    {
        var ex = Refused([], Env(("WINDOWSMCP_EXCLUDE_TOOLS", string.Join(",", All()))));

        // D2: the empty-served refusal names each option by its source - here the variable, not the flag.
        ex.Message.Should().Contain("WINDOWSMCP_EXCLUDE_TOOLS").And.NotContain("--exclude-tools",
            "nothing was on the command line; naming the flag sends the operator to the wrong place");
    }

    [Fact]
    public void An_empty_served_set_from_the_environment_names_exactly_the_variables_that_emptied_it()
    {
        var ex = Refused([], Env(("WINDOWSMCP_TOOLS", "screenshot"), ("WINDOWSMCP_EXCLUDE_TOOLS", "screenshot")));

        Regex.IsMatch(ex.Message, @"\bWINDOWSMCP_TOOLS\b").Should().BeTrue("WINDOWSMCP_TOOLS chose the allow side; the message was: {0}", ex.Message);
        ex.Message.Should().Contain("WINDOWSMCP_EXCLUDE_TOOLS").And.NotContain("WINDOWSMCP_TOOLSET", "WINDOWSMCP_TOOLSET was not set");
        Regex.IsMatch(ex.Message, "--tools(?!et)|--exclude-tools").Should().BeFalse(
            "D2: an environment-sourced option is named by its variable; the message was: {0}", ex.Message);
    }

    [Fact]
    public void An_empty_served_set_from_the_command_line_names_the_flags_not_the_variables()
    {
        var ex = Refused(["--tools", "screenshot", "--exclude-tools", "screenshot"]);

        ex.Message.Should().Contain("--tools").And.Contain("--exclude-tools").And.NotContain("WINDOWSMCP_");
    }

    [Fact]
    public void Excluding_all_but_one_tool_is_fine()
    {
        // Off-by-one at the cap: one served tool is not "nothing served".
        var o = Parse("--exclude-tools", string.Join(",", All().Where(t => t != "screenshot")));

        o.ServedTools.Should().BeEquivalentTo(["screenshot"]);
    }

    // ---- Rule 8: the startup line -------------------------------------------------------------------

    [Fact]
    public void No_filter_has_no_summary_line()
    {
        Parse().ToolFilterSummary().Should().BeNull();
        Parse("--transport", "http").ToolFilterSummary().Should().BeNull();
    }

    [Fact]
    public void Summary_says_how_many_of_the_seventy_one_are_served_and_which_option_chose_them()
    {
        var line = Parse("--exclude-tools", "powershell").ToolFilterSummary();

        line.Should().NotBeNull();
        line.Should().Contain("70").And.Contain("71").And.Contain("--exclude-tools");
        line.Should().NotContain("--toolset").And.NotContain("\n");
    }

    [Fact]
    public void Summary_names_every_option_that_chose_the_served_set()
    {
        var line = Parse("--toolset", "files", "--tools", "screenshot").ToolFilterSummary();

        line.Should().Contain("10").And.Contain("71").And.Contain("--toolset");
        Regex.IsMatch(line!, "--tools(?!et)").Should().BeTrue("--tools chose 'screenshot' and is named too; the line was: {0}", line);
        line.Should().NotContain("--exclude-tools");
    }

    [Fact]
    public void Summary_names_all_three_options_when_all_three_were_given()
    {
        var line = Parse("--toolset", "files", "--tools", "screenshot", "--exclude-tools", "file_write").ToolFilterSummary();

        line.Should().NotBeNull();
        Regex.IsMatch(line!, @"\b9\b").Should().BeTrue("files (9) + screenshot - file_write = 9 served; the line was: {0}", line);
        line.Should().Contain("71").And.Contain("--toolset").And.Contain("--exclude-tools").And.NotContain("\n");
        Regex.IsMatch(line!, "--tools(?!et)").Should().BeTrue("--tools is named too; the line was: {0}", line);
    }

    [Fact]
    public void Summary_counts_the_served_set_not_the_allow_side()
    {
        // An exclusion of a tool the allow side never held changes nothing: 2 served, not 1.
        var line = Parse("--tools", "screenshot,ocr", "--exclude-tools", "powershell").ToolFilterSummary();

        Regex.IsMatch(line!, @"\b2\b").Should().BeTrue("two tools are served; the line was: {0}", line);
        Regex.IsMatch(line!, @"\b1\b").Should().BeFalse("the line was: {0}", line);
    }

    [Fact]
    public void Summary_is_given_for_a_filter_from_the_environment_too()
    {
        var line = ServerOptions.Parse([], Env(("WINDOWSMCP_TOOLSET", "ui"))).ToolFilterSummary();

        line.Should().NotBeNull().And.Contain("31").And.Contain("71");
    }

    [Theory]
    [InlineData("WINDOWSMCP_TOOLSET", "ui", "--toolset")]
    [InlineData("WINDOWSMCP_TOOLS", "screenshot", "--tools(?!et)")]
    [InlineData("WINDOWSMCP_EXCLUDE_TOOLS", "powershell", "--exclude-tools")]
    public void Summary_names_an_environment_sourced_option_by_its_variable(string variable, string value, string flagPattern)
    {
        // D2: a CLI option is named as its flag, an environment one as its variable - so the operator
        // knows where to look when the served set is not what they expected.
        var line = ServerOptions.Parse([], Env((variable, value))).ToolFilterSummary();

        line.Should().NotBeNull();
        Regex.IsMatch(line!, $@"\b{variable}\b").Should().BeTrue("the filter came from {0}; the line was: {1}", variable, line);
        Regex.IsMatch(line!, flagPattern).Should().BeFalse("nothing was on the command line; the line was: {0}", line);
    }

    [Fact]
    public void Summary_names_every_environment_variable_that_chose_the_served_set()
    {
        var env = Env(("WINDOWSMCP_TOOLS", "screenshot"), ("WINDOWSMCP_EXCLUDE_TOOLS", "file_write"), ("WINDOWSMCP_TOOLSET", "files"));

        var line = ServerOptions.Parse([], env).ToolFilterSummary();

        line.Should().NotBeNull().And.Contain("WINDOWSMCP_TOOLSET").And.Contain("WINDOWSMCP_EXCLUDE_TOOLS").And.NotContain("\n");
        Regex.IsMatch(line!, @"\bWINDOWSMCP_TOOLS\b").Should().BeTrue("the line was: {0}", line);
        Regex.IsMatch(line!, @"\b9\b").Should().BeTrue("files (9) + screenshot - file_write = 9 served; the line was: {0}", line);
        line.Should().NotContain("--", "no option came from the command line");
    }

    [Fact]
    public void Summary_names_command_line_options_by_their_flags_not_their_variables()
    {
        // Under D1 a filter flag means the variables were ignored, so even with them set the line names only flags.
        var env = Env(("WINDOWSMCP_TOOLS", "ocr"), ("WINDOWSMCP_EXCLUDE_TOOLS", "file_read"), ("WINDOWSMCP_TOOLSET", "ui"));

        var line = ServerOptions.Parse(["--toolset", "files", "--exclude-tools", "file_write"], env).ToolFilterSummary();

        line.Should().NotBeNull().And.Contain("--toolset").And.Contain("--exclude-tools").And.NotContain("WINDOWSMCP_");
        Regex.IsMatch(line!, @"\b8\b").Should().BeTrue("files (9) - file_write = 8 served, the variables ignored; the line was: {0}", line);
    }

    // ---- D1/D2: ToolFilterFromEnvironment records the one source of the whole filter -------------------

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void A_filter_from_the_environment_is_marked_as_such_on_both_transports(string transport)
    {
        var o = ServerOptions.Parse(["--transport", transport], Env(("WINDOWSMCP_TOOLSET", "ui")));

        o.ToolFilterFromEnvironment.Should().BeTrue("the only filter option came from WINDOWSMCP_TOOLSET");
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void A_filter_from_the_command_line_is_not_marked_as_from_the_environment_even_with_the_variables_set(string transport)
    {
        var env = Env(("WINDOWSMCP_TOOLS", "ocr"), ("WINDOWSMCP_EXCLUDE_TOOLS", "file_read"), ("WINDOWSMCP_TOOLSET", "ui"));

        var o = ServerOptions.Parse(["--transport", transport, "--toolset", "files"], env);

        o.ToolFilterFromEnvironment.Should().BeFalse("a filter flag owns the filter and the variables were not read");
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("http")]
    public void No_filter_is_not_marked_as_from_the_environment(string transport)
    {
        // Nothing filtered means no source: a true here would leak into record equality (see below).
        ServerOptions.Parse(["--transport", transport], NoEnv).ToolFilterFromEnvironment.Should().BeFalse();
        ServerOptions.Parse(["--transport", transport], Env(("WINDOWSMCP_TOOLSET", "  "))).ToolFilterFromEnvironment
            .Should().BeFalse("a blank variable is unset (D6), so there is no filter to have a source");
    }

    [Theory]
    [InlineData("WINDOWSMCP_TOOLS")]
    [InlineData("WINDOWSMCP_EXCLUDE_TOOLS")]
    [InlineData("WINDOWSMCP_TOOLSET")]
    public void Blank_filter_environment_values_leave_the_stdio_default_equal_to_Stdio(string variable)
    {
        // The stdio default is compared by record equality elsewhere (ServerOptionsTests); the new init
        // property must not make an unfiltered parse differ from ServerOptions.Stdio.
        ServerOptions.Parse([], Env((variable, " "))).Should().Be(ServerOptions.Stdio);
    }

    [Fact]
    public void Http_summary_names_an_environment_sourced_option_by_its_variable()
    {
        // The http branch builds its own record; it must carry the source too, or the startup line
        // sends an http operator to a flag they never typed.
        var line = ServerOptions.Parse(["--transport", "http"], Env(("WINDOWSMCP_EXCLUDE_TOOLS", "powershell"))).ToolFilterSummary();

        line.Should().NotBeNull().And.Contain("WINDOWSMCP_EXCLUDE_TOOLS").And.NotContain("--exclude-tools");
    }

    [Fact]
    public void Http_summary_names_command_line_options_by_their_flags()
    {
        var line = ServerOptions.Parse(["--transport", "http", "--exclude-tools", "powershell"], Env(("WINDOWSMCP_TOOLSET", "ui")))
            .ToolFilterSummary();

        line.Should().NotBeNull().And.Contain("--exclude-tools").And.NotContain("WINDOWSMCP_");
    }

    [Theory]
    [InlineData("--tools", "no_such_tool")]
    [InlineData("--exclude-tools", "no_such_tool")]
    [InlineData("--toolset", "nope_set")]
    public void A_refused_flag_value_names_the_flag_not_its_variable(string flag, string value)
    {
        // D2 the other way round: the value came from the command line, so the refusal points there.
        var ex = Refused([flag, value]);

        Regex.IsMatch(ex.Message, $@"{Regex.Escape(flag)}(?![-a-z])").Should().BeTrue("the message was: {0}", ex.Message);
        ex.Message.Should().NotContain("WINDOWSMCP_");
    }

    // ---- Rule 9: --help --------------------------------------------------------------------------------

    [Fact]
    public void Usage_documents_the_three_options_and_their_environment_variables()
    {
        foreach (var text in new[] { "--tools", "--exclude-tools", "--toolset",
                                     "WINDOWSMCP_TOOLS", "WINDOWSMCP_EXCLUDE_TOOLS", "WINDOWSMCP_TOOLSET" })
            ServerOptions.Usage.Should().Contain(text);
    }

    [Fact]
    public void Usage_states_the_composition_rule()
    {
        // Rule 9: one sentence of --help says the allow side is --toolset members plus --tools (every
        // tool when neither is given) and that --exclude-tools is taken away from it.
        var rule = Regex.Match(ServerOptions.Usage, @"[^.]*--toolset[^.]*--tools(?!et)[^.]*every tool[^.]*--exclude-tools[^.]*\.");

        rule.Success.Should().BeTrue("--help states served = (--toolset + --tools, or every tool) - --exclude-tools");
        rule.Value.Should().MatchRegex(@"(?i)minus|except|without|removed|subtract", "the exclusion is subtracted, not added");
    }

    [Theory]
    [InlineData("ui")]
    [InlineData("files")]
    [InlineData("admin")]
    [InlineData("forensics")]
    public void Usage_names_each_toolset(string set)
    {
        Regex.IsMatch(ServerOptions.Usage, $@"\b{set}\b").Should().BeTrue("--help lists the set names: {0}", set);
    }

    /// <summary>The "Tool filter" block of --help: from its heading to the environment-fallback paragraph.</summary>
    private static string ToolFilterHelp()
    {
        var usage = ServerOptions.Usage;
        var start = usage.IndexOf("Tool filter", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "--help has a Tool filter section");
        var end = usage.IndexOf("Environment fallbacks", start, StringComparison.Ordinal);
        return end > start ? usage[start..end] : usage[start..];
    }

    /// <summary>The section with its line wrapping and indentation collapsed to single spaces, so a phrase may wrap.</summary>
    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ");

    [Fact]
    public void Usage_says_filtering_is_by_tool_name_not_by_capability()
    {
        // D5 (review F3): an operator who excludes powershell must not think code execution is off.
        Flat(ToolFilterHelp()).Should().MatchRegex(@"(?i)by (tool )?name,? not by capability",
            "--help says the filter removes tools by name, not capabilities");
    }

    [Theory]
    [InlineData("start_process")]
    [InlineData("launch")]
    [InlineData("scheduled_task")]
    [InlineData("service")]
    public void Usage_names_the_tools_that_still_run_programs_when_powershell_is_excluded(string tool)
    {
        // D5: "tools such as start_process, launch, scheduled_task and service can still run programs
        // when powershell is excluded". Named in the Tool filter section, in the sentence about powershell.
        var help = Flat(ToolFilterHelp());

        Regex.IsMatch(help, $@"\b{tool}\b").Should().BeTrue("the Tool filter section names {0}; it said: {1}", tool, help);
        Regex.IsMatch(help, $@"[^.]*\bpowershell\b[^.]*\b{tool}\b[^.]*\.|[^.]*\b{tool}\b[^.]*\bpowershell\b[^.]*\.")
            .Should().BeTrue("{0} is named in the same sentence as powershell; the section said: {1}", tool, help);
    }

    [Fact]
    public void Usage_says_a_filter_flag_on_the_command_line_sets_aside_all_three_filter_variables()
    {
        // D1 in --help (rule 9 documents the options): the generic "a flag on the command line wins"
        // reads as per-option precedence, which is exactly the rule D1 replaced.
        var flat = Flat(ServerOptions.Usage);

        Regex.IsMatch(flat, @"(?i)[^.]*\b(ignor\w*|overrid\w*|set aside)\b[^.]*\bWINDOWSMCP_(TOOLS|EXCLUDE_TOOLS|TOOLSET)\b[^.]*\."
                          + @"|[^.]*\bWINDOWSMCP_(TOOLS|EXCLUDE_TOOLS|TOOLSET)\b[^.]*\b(ignor\w*|overrid\w*|set aside)\b[^.]*\.")
            .Should().BeTrue("--help says a filter flag on the command line makes the three filter variables ignored; it said: {0}", flat);
    }
}
