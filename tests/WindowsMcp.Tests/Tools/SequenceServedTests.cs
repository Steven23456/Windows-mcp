using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Tools;

/// <summary>
/// S-1 rule 7: <c>sequence</c> cannot reach a tool the server is not serving. A step naming one is
/// refused with the step index and the reason ("not served") before any step runs; the allowlist is
/// otherwise unchanged. The pure half is <see cref="SequenceSteps.Parse"/> with a served set; the tool
/// half is <see cref="SequenceTools"/> built with a <see cref="ToolFilterOptions"/>. Every service is a
/// strict mock, so a step that wrongly runs is a recorded call, never real input.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SequenceServedTests
{
    private static readonly string[] Allowlist =
        ["click", "type", "key", "shortcut", "scroll", "drag", "interact_element", "wait", "wait_for", "assert_element", "focus", "switch_to_window"];   // P4-A appends focus and switch_to_window

    private static HashSet<string> AllBut(params string[] excluded) =>
        new(Hosting.DrivingToolsTests.WireNames().Except(excluded), StringComparer.Ordinal);

    private const string KeyStep = """{"tool":"key","args":{"key":"a"}}""";
    private const string ClickStep = """{"tool":"click","args":{"x":1,"y":1}}""";
    private const string WaitStep = """{"tool":"wait","args":{"seconds":0.01}}""";

    private static string Steps(params string[] steps) => "[" + string.Join(",", steps) + "]";

    private static ArgumentException RefusedAt(Action act, int index, string tool)
    {
        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.ParamName.Should().Be("steps_json");
        ex.Message.Should().Contain($"steps_json[{index}]").And.Contain(tool).And.Contain("not served");
        return ex;
    }

    // ---- SequenceSteps.Parse with a served set ------------------------------------------------------

    [Fact]
    public void Parse_refuses_a_step_naming_an_unserved_tool_with_its_index()
    {
        RefusedAt(() => SequenceSteps.Parse(Steps(ClickStep), AllBut("click")), 0, "click");
    }

    [Fact]
    public void Parse_names_the_index_of_the_unserved_step_not_the_first_step()
    {
        RefusedAt(() => SequenceSteps.Parse(Steps(KeyStep, KeyStep, ClickStep), AllBut("click")), 2, "click");
    }

    [Theory]
    [InlineData("click")]
    [InlineData("type")]
    [InlineData("key")]
    [InlineData("shortcut")]
    [InlineData("scroll")]
    [InlineData("drag")]
    [InlineData("interact_element")]
    [InlineData("wait")]
    [InlineData("wait_for")]
    [InlineData("assert_element")]
    public void Parse_refuses_every_allowlisted_tool_when_it_is_not_served(string tool)
    {
        // Args deliberately omitted: the served check is about the tool, so it must not depend on
        // which arguments happen to bind (the refusal still names the step and the tool).
        var json = $$"""[{"tool":"{{tool}}"}]""";

        var ex = FluentActions.Invoking(() => SequenceSteps.Parse(json, AllBut(tool))).Should().Throw<ArgumentException>().Which;
        ex.Message.Should().Contain("steps_json[0]").And.Contain(tool).And.Contain("not served");
    }

    [Fact]
    public void Parse_with_every_tool_served_parses_as_before()
    {
        var steps = SequenceSteps.Parse(Steps(KeyStep, ClickStep), AllBut());

        steps.Select(s => s.Tool).Should().Equal("key", "click");
    }

    [Fact]
    public void Parse_with_no_served_set_parses_as_before()
    {
        SequenceSteps.Parse(Steps(KeyStep, ClickStep), served: null).Select(s => s.Tool).Should().Equal("key", "click");
    }

    [Fact]
    public void Parse_with_a_served_set_holding_only_the_used_tools_parses()
    {
        // sequence itself need not be in the set the test hands in; only the steps' tools matter here.
        var steps = SequenceSteps.Parse(Steps(KeyStep, ClickStep), new HashSet<string>(["key", "click"]));

        steps.Should().HaveCount(2);
    }

    [Fact]
    public void Parse_with_only_sequence_served_refuses_the_first_step()
    {
        // --tools sequence: serving sequence does not serve the tools its steps name.
        var served = WindowsMcp.Hosting.ServerOptions.Parse(["--tools", "sequence"], _ => null).ServedTools;

        RefusedAt(() => SequenceSteps.Parse(Steps(WaitStep, KeyStep), served), 0, "wait");
    }

    [Fact]
    public void Parse_keeps_the_allowlist_refusal_for_a_tool_that_could_never_run_in_a_sequence()
    {
        // "Its allowlist is otherwise unchanged": an unserved non-allowlisted tool is still refused as
        // not allowed (being served would not let it run here), not as "not served".
        var ex = FluentActions.Invoking(() => SequenceSteps.Parse("""[{"tool":"powershell","args":{}}]""", AllBut("powershell")))
            .Should().Throw<ArgumentException>().Which;

        ex.Message.Should().Contain("steps_json[0]").And.Contain("cannot run in a sequence");
    }

    [Fact]
    public void Parse_reports_the_earlier_of_an_unserved_step_and_a_malformed_later_step()
    {
        var json = Steps(KeyStep, ClickStep, """{"tool":"key","args":{"nope":1}}""");

        RefusedAt(() => SequenceSteps.Parse(json, AllBut("click")), 1, "click");
    }

    [Fact]
    public void Parse_refuses_an_unserved_step_even_after_valid_ones_whose_tools_are_served()
    {
        var json = Steps(WaitStep, KeyStep, ClickStep);

        RefusedAt(() => SequenceSteps.Parse(json, AllBut("click", "type")), 2, "click");
    }

    // ---- D4 (review F4): a refusal that lists the allowed tools lists only the served ones -------------
    // Listing an unserved tool invites the caller to try it, only to be refused as "not served". The
    // list keeps the allowlist's order and its ", " separator; unfiltered it is unchanged.

    private const string UnknownToolStep = """[{"tool":"powershell","args":{}}]""";
    private const string MissingToolStep = """[{"args":{}}]""";
    private const string NumberToolStep = """[{"tool":5,"args":{}}]""";

    private static string RefusalOf(string json, IReadOnlySet<string>? served) =>
        FluentActions.Invoking(() => SequenceSteps.Parse(json, served)).Should().Throw<ArgumentException>().Which.Message;

    private static void ShouldListExactly(string message, IEnumerable<string> listed)
    {
        var expected = listed.ToArray();
        if (expected.Length > 0)
            message.Should().Contain(string.Join(", ", expected), "the refusal lists the served allowlisted tools in allowlist order");
        foreach (var tool in Allowlist.Except(expected))
            Regex.IsMatch(message, $@"\b{tool}\b").Should().BeFalse("'{0}' is not served, so it is not offered; the message was: {1}", tool, message);
    }

    [Theory]
    [InlineData(UnknownToolStep)]
    [InlineData(MissingToolStep)]
    [InlineData(NumberToolStep)]
    public void A_refusal_listing_the_allowed_tools_lists_only_the_served_ones(string json)
    {
        var served = AllBut("click", "drag", "wait_for");

        var message = RefusalOf(json, served);

        message.Should().Contain("steps_json[0]");
        ShouldListExactly(message, Allowlist.Where(served.Contains));
    }

    [Theory]
    [InlineData(UnknownToolStep)]
    [InlineData(MissingToolStep)]
    [InlineData(NumberToolStep)]
    public void A_refusal_listing_the_allowed_tools_is_unchanged_when_unfiltered(string json)
    {
        RefusalOf(json, served: null).Should().Contain(SequenceSteps.AllowedNames);
        RefusalOf(json, AllBut()).Should().Contain(SequenceSteps.AllowedNames, "every tool served lists the whole allowlist");
    }

    [Fact]
    public void A_refusal_lists_the_served_allowlisted_tools_from_a_real_toolset()
    {
        // --toolset ui holds every allowlisted tool; --tools sequence,key,wait holds two of them.
        var narrow = WindowsMcp.Hosting.ServerOptions.Parse(["--tools", "sequence,key,wait"], _ => null).ServedTools;

        ShouldListExactly(RefusalOf(UnknownToolStep, narrow), ["key", "wait"]);
    }

    [Fact]
    public void A_refusal_names_no_allowlisted_tool_when_none_is_served()
    {
        // --tools sequence: nothing a step could run is served. Still a refusal for the step (not a crash),
        // and it offers nothing. The wording for "none" is the implementer's.
        var only = new HashSet<string>(["sequence"], StringComparer.Ordinal);

        var message = RefusalOf(UnknownToolStep, only);

        message.Should().Contain("steps_json[0]").And.Contain("powershell");
        ShouldListExactly(message, []);
    }

    [Theory]
    [InlineData(UnknownToolStep)]
    [InlineData(MissingToolStep)]
    [InlineData(NumberToolStep)]
    public void A_refusal_says_none_rather_than_an_empty_list_when_no_step_tool_is_served(string json)
    {
        // GREEN close-out of the "none" branch: an empty list would read "expected one of ." - a refusal
        // that offers no next step and looks like a formatting bug. It must say nothing is runnable.
        var message = RefusalOf(json, new HashSet<string>(["sequence"], StringComparer.Ordinal));

        message.Should().Contain("steps_json[0]").And.ContainEquivalentOf("none");
        Regex.IsMatch(message, @"(one of|lower-case\):)\s*\.").Should().BeFalse("the list is never empty text; the message was: {0}", message);
        ShouldListExactly(message, []);
    }

    [Fact]
    public void The_not_served_refusal_names_the_tool_filter_as_the_reason()
    {
        // The served refusal says why (this server's tool filter), so the caller does not retry the step.
        var message = RefusalOf(Steps(ClickStep), AllBut("click"));

        message.Should().Contain("not served").And.ContainEquivalentOf("tool filter");
    }

    [Fact]
    public async Task Sequence_tool_refusal_lists_only_the_served_allowlisted_tools()
    {
        var rig = new Rig();
        var tools = rig.Build(new ToolFilterOptions(AllBut("click", "drag")));

        var act = () => tools.Sequence(MissingToolStep);

        var message = (await act.Should().ThrowAsync<ArgumentException>()).Which.Message;
        ShouldListExactly(message, Allowlist.Except(["click", "drag"]));
        rig.Input.Invocations.Should().BeEmpty();
    }

    [Fact]
    public void Allowlist_copy_matches_the_production_list()
    {
        // Guards the theory data above against the allowlist drifting.
        SequenceSteps.AllowedNames.Split(", ").Should().BeEquivalentTo(Allowlist);
    }

    // ---- SequenceTools with a ToolFilterOptions -----------------------------------------------------

    private sealed class Rig
    {
        public Mock<IInputService> Input { get; } = new(MockBehavior.Strict);
        public Mock<IClipboardService> Clipboard { get; } = new(MockBehavior.Strict);
        public Mock<IUIAutomationService> Uia { get; } = new(MockBehavior.Strict);
        public Mock<IControlIndicator> Indicator { get; } = new();

        public SequenceTools Build(ToolFilterOptions? filter) =>
            new(Input.Object, Clipboard.Object, Uia.Object, Indicator.Object, filter);
    }

    [Fact]
    public async Task Sequence_refuses_an_unserved_step_before_any_step_runs()
    {
        var rig = new Rig();
        var tools = rig.Build(new ToolFilterOptions(AllBut("click")));

        var act = () => tools.Sequence(Steps(KeyStep, ClickStep));

        var ex = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        ex.ParamName.Should().Be("steps_json");
        ex.Message.Should().Contain("steps_json[1]").And.Contain("click").And.Contain("not served");
        rig.Input.Invocations.Should().BeEmpty("the key step before the refused one must not run: the batch is refused whole");
        rig.Uia.Invocations.Should().BeEmpty();
        rig.Indicator.Invocations.Should().BeEmpty("nothing ran, so no takeover was even checked");
    }

    [Fact]
    public async Task Sequence_runs_a_step_whose_tool_is_served()
    {
        // Positive control with no input at all: wait is served, so the batch runs to completion.
        var rig = new Rig();
        var tools = rig.Build(new ToolFilterOptions(new HashSet<string>(["sequence", "wait"])));

        var json = await tools.Sequence(Steps(WaitStep));

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("completed").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("stoppedBy").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Sequence_refuses_wait_when_only_wait_is_unserved()
    {
        var rig = new Rig();
        var tools = rig.Build(new ToolFilterOptions(AllBut("wait")));

        var act = () => tools.Sequence(Steps(WaitStep));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message
            .Should().Contain("steps_json[0]").And.Contain("wait").And.Contain("not served");
    }

    [Fact]
    public async Task Sequence_with_a_null_served_set_runs_as_before()
    {
        var rig = new Rig();
        var tools = rig.Build(new ToolFilterOptions(null));

        var json = await tools.Sequence(Steps(WaitStep));

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("completed").GetInt32().Should().Be(1);
    }
}
