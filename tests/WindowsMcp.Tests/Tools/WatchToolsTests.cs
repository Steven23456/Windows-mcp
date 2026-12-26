using System.ComponentModel;
using System.Text.Json;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Tools;

/// <summary>
/// P3 (WMCP-06, WMCP-12): the <c>watch</c> tool over a mocked <see cref="IWatchService"/>. The
/// tool is a thin pass-through, so what is pinned here is the JSON a client reads for each loss case
/// (the synthetic <c>dropped</c> / <c>overflow</c> / <c>error</c> entries and the <c>list</c> status
/// fields), that the service's refusals reach the client unmasked, and that the description tells a
/// client what the loss entries mean.
/// </summary>
[Trait("Category", "Unit")]
public class WatchToolsTests
{
    private static readonly DateTime At = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    /// <summary>
    /// The documented JSON for the loss cases: poll keeps its array shape with the synthetic entries
    /// as ordinary members (a rename's OldPath alongside), and list carries Status, Buffered, Dropped,
    /// Overflows and LastError per session. Property names are the DTOs' (PascalCase, as every other
    /// field this tool has always returned).
    /// </summary>
    [Fact]
    public void Poll_and_list_show_loss()
    {
        const string root = @"C:\watched";
        var watch = new Mock<IWatchService>();
        watch.Setup(s => s.Poll("w1", 500)).Returns(
        [
            new WatchEvent("dropped", root, At, Count: 7),
            new WatchEvent("overflow", root, At),
            new WatchEvent("renamed", root + @"\b.txt", At, OldPath: root + @"\a.txt"),
            new WatchEvent("error", root, At, Message: "Access is denied."),
        ]);
        watch.Setup(s => s.List()).Returns(
        [
            new WatchSession("w1", root, "*", false, Buffered: 0, Dropped: 7, Status: "failed", Overflows: 1, LastError: "Access is denied."),
            new WatchSession("w2", @"C:\other", "*", false, Buffered: 2, Dropped: 0, Status: "degraded", Overflows: 3),
        ]);
        var tool = new WatchTools(watch.Object);

        var events = Json(tool.Watch("poll", id: "w1"));
        var sessions = Json(tool.Watch("list"));

        events.ValueKind.Should().Be(JsonValueKind.Array, "the poll shape is unchanged: no client breaks");
        events.GetArrayLength().Should().Be(4);
        events[0].GetProperty("Kind").GetString().Should().Be("dropped");
        events[0].GetProperty("Count").GetInt32().Should().Be(7);
        events[1].GetProperty("Kind").GetString().Should().Be("overflow");
        events[1].GetProperty("Path").GetString().Should().Be(root);
        events[2].GetProperty("OldPath").GetString().Should().Be(root + @"\a.txt");
        events[3].GetProperty("Kind").GetString().Should().Be("error");
        events[3].GetProperty("Message").GetString().Should().Be("Access is denied.");

        sessions[0].GetProperty("Status").GetString().Should().Be("failed");
        sessions[0].GetProperty("Dropped").GetInt32().Should().Be(7);
        sessions[0].GetProperty("Overflows").GetInt32().Should().Be(1);
        sessions[0].GetProperty("LastError").GetString().Should().Be("Access is denied.");
        sessions[1].GetProperty("Status").GetString().Should().Be("degraded");
        sessions[1].GetProperty("Buffered").GetInt32().Should().Be(2);
        sessions[1].GetProperty("Overflows").GetInt32().Should().Be(3);
        watch.Verify(s => s.Poll("w1", 500), Times.Once);
        watch.Verify(s => s.List(), Times.Once);
    }

    /// <summary>Decision 2: the service's KeyNotFoundException for an unknown id reaches the client as itself (caller-facing).</summary>
    [Fact]
    public void Poll_of_unknown_id_is_a_caller_facing_error()
    {
        var watch = new Mock<IWatchService>();
        watch.Setup(s => s.Poll("nope", 500))
             .Throws(new KeyNotFoundException("No watch session 'nope'. Live sessions: w1."));

        var act = () => new WatchTools(watch.Object).Watch("poll", id: "nope");

        var thrown = act.Should().Throw<KeyNotFoundException>().Which;
        thrown.Message.Should().Contain("nope");
        WindowsMcp.ToolErrors.IsCallerFacing(thrown).Should().BeTrue();
    }

    /// <summary>The cap refusal is an InvalidOperationException, which the client sees word for word.</summary>
    [Fact]
    public void Start_past_the_cap_is_a_caller_facing_refusal()
    {
        var watch = new Mock<IWatchService>();
        watch.Setup(s => s.Start(@"C:\x", null, false))
             .Throws(new InvalidOperationException("32 watch sessions are open (the limit is 32): w1, w2 (failed: w2). Stop one with `watch stop`."));

        var act = () => new WatchTools(watch.Object).Watch("start", path: @"C:\x");

        var thrown = act.Should().Throw<InvalidOperationException>().Which;
        WindowsMcp.ToolErrors.IsCallerFacing(thrown).Should().BeTrue();
        watch.Verify(s => s.Start(@"C:\x", null, false), Times.Once);
    }

    /// <summary>stop passes the id through and answers {stopped}; a stopped (or unknown) id answers false, not an error.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_reports_whether_the_session_was_stopped(bool known)
    {
        var watch = new Mock<IWatchService>();
        watch.Setup(s => s.Stop("w1")).Returns(known);

        var json = Json(new WatchTools(watch.Object).Watch("stop", id: "w1"));

        json.GetProperty("stopped").GetBoolean().Should().Be(known);
        watch.Verify(s => s.Stop("w1"), Times.Once);
    }

    /// <summary>Each mode's required argument is checked at the tool, naming it, before the service is called.</summary>
    [Theory]
    [InlineData("start", "path")]
    [InlineData("poll", "id")]
    [InlineData("stop", "id")]
    public void Mode_without_its_argument_is_refused_naming_it(string mode, string argument)
    {
        var watch = new Mock<IWatchService>();

        var act = () => new WatchTools(watch.Object).Watch(mode, path: "  ", id: "");

        act.Should().Throw<ArgumentException>().WithMessage($"*{mode}*'{argument}'*");
        watch.VerifyNoOtherCalls();
    }

    [Fact]
    public void Unknown_mode_is_refused_listing_the_modes()
    {
        var watch = new Mock<IWatchService>();

        var act = () => new WatchTools(watch.Object).Watch("pause");

        act.Should().Throw<ArgumentException>().WithMessage("*'pause'*start|poll|stop|list*");
        watch.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The description is how a client learns what the loss entries mean: overflow and dropped are
    /// missed events (rescan the directory), error is a session that stopped, and list's status says
    /// ok / degraded / failed.
    /// </summary>
    [Fact]
    public void Watch_description_says_what_the_loss_entries_mean()
    {
        var description = typeof(WatchTools).GetMethod(nameof(WatchTools.Watch))!
            .GetCustomAttributes(typeof(DescriptionAttribute), inherit: false)
            .Cast<DescriptionAttribute>().Single().Description;

        description.Should().Contain("overflow");
        description.Should().Contain("dropped");
        description.Should().MatchRegex("(?i)rescan", "a missed event can only be recovered by rescanning");
        description.Should().MatchRegex("(?i)\\berror\\b[^.]*\\bstop", "an error entry means the session stopped");
        description.Should().Contain("degraded").And.Contain("failed");
        description.Should().Contain("32", "the session cap is stated before a client runs into it");
        description.Should().Contain("OldPath", "a rename's previous path is a documented field");
        description.Should().MatchRegex("(?i)unknown[^.]*\\berror", "poll of an unknown id is an error now, not []");
        description.Should().MatchRegex(@"(?i)dropped[^.]*\bmax\s*\+\s*1|\bmax\s*\+\s*1[^.]*dropped",
            "the leading dropped entry is extra to max, so a poll can return max+1 entries (review F5)");
        description.Should().MatchRegex(@"(?i)\berror\b[^.]*every later poll",
            "a failed session's error is repeated on every poll (review F4)");
        description.Should().MatchRegex(@"(?i)renamed or moved|moved or renamed",
            "a renamed or moved directory fails the session (review F3)");
    }
}
