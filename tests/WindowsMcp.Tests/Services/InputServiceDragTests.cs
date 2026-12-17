using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4 (WMCP-08): <c>drag</c> cancelled mid-way, through the recording mouse sink - the pointer
/// never moves, so the class is Unit. The button that went down always comes up.
/// </summary>
[Trait("Category", "Unit")]
public class InputServiceDragTests
{
    private static (InputService Service, InputLog Log) Recorded()
    {
        var (service, log, _) = RecordedWithMouse();
        return (service, log);
    }

    /// <summary>Also hands back the mouse recorder, to script and read its window probe (review R1).</summary>
    private static (InputService Service, InputLog Log, RecordingMouseSink Mouse) RecordedWithMouse()
    {
        var log = new InputLog();
        var mouse = new RecordingMouseSink(log);
        return (new InputService(null, new RecordingKeyboardSink(log), mouse), log, mouse);
    }

    [Theory]
    [InlineData(0)]      // no pause between moves: the token is checked before each move
    [InlineData(1000)]   // 100 ms between moves: the pause itself is cancellable
    public async Task Cancel_mid_drag_releases_the_button(int durationMs)
    {
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        bool down = false;
        int movesWhileDown = 0;
        log.After = entry =>
        {
            if (entry.StartsWith("button-down:", StringComparison.Ordinal)) down = true;
            else if (down && entry.StartsWith("move:", StringComparison.Ordinal) && ++movesWhileDown == 3) cts.Cancel();
        };

        var act = () => service.DragAsync(0, 0, 500, 500, MouseButton.Left, durationMs, 10, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(TimeSpan.FromSeconds(5));
        var entries = log.Entries;
        entries.Last().Should().Be("button-up:Left", "the button is released, cancelled or not, and nothing follows it");
        entries[^2].Should().Be("move:0,0", "review N1: the pointer goes back to the origin before the release");
        int downAt = Array.IndexOf(entries, "button-down:Left");
        entries.Skip(downAt + 1).Count(e => e.StartsWith("move:", StringComparison.Ordinal)).Should().Be(4,
            "no further path move after the cancel at step 3 of 10, then the one move back");
        entries.Count(e => e == "button-up:Left").Should().Be(1);
    }

    [Fact]
    public async Task An_uncancelled_drag_presses_at_the_origin_and_releases_on_the_destination()
    {
        var (service, log) = Recorded();

        await service.DragAsync(10, 20, 300, 400, MouseButton.Right, 0, 4);

        var entries = log.Entries;
        entries.First().Should().Be("move:10,20");
        entries[1].Should().Be("button-down:Right");
        entries[^2].Should().Be("move:300,400", "the release lands exactly on the destination");
        entries[^1].Should().Be("button-up:Right");
    }

    [Fact]
    public async Task Legacy_drag_releases_the_button_when_the_destination_move_fails()
    {
        // The press-jump-release overload no tool calls (InputService.cs DragAsync without a
        // duration): it pressed the button and then moved, with no finally. P4 either deletes it or
        // gives it the same release; this row pins the second choice. If the overload is deleted
        // instead, delete this row together with the two signature/refusal rows that keep it.
        var (service, log) = Recorded();
        log.After = entry => { if (entry == "move:900,900") throw new ArgumentOutOfRangeException("x", "(900,900) is not on any monitor"); };

        var act = () => service.DragAsync(0, 0, 900, 900, MouseButton.Left);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        log.Entries.Last().Should().Be("button-up:Left", "a refused destination must not leave the button held down");
    }

    [Theory]
    [InlineData(MouseButton.Left)]
    [InlineData(MouseButton.Right)]
    public async Task Legacy_drag_presses_jumps_and_releases_in_order(MouseButton button)
    {
        // Decision 1: the legacy overload is kept; its plain path is unchanged.
        var (service, log) = Recorded();

        var result = await service.DragAsync(1, 2, 30, 40, button);

        log.Entries.Should().Equal("move:1,2", $"button-down:{button}", "move:30,40", $"button-up:{button}");
        result.Should().Be(new DragResult(1, 2, 30, 40, button));
    }

    [Fact]
    public async Task Legacy_drag_cancelled_while_the_button_goes_down_releases_it_at_the_origin()
    {
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        log.After = entry => { if (entry == "button-down:Left") cts.Cancel(); };

        var act = () => service.DragAsync(0, 0, 900, 900, MouseButton.Left, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Entries.Should().Equal("move:0,0", "button-down:Left", "move:0,0", "button-up:Left");   // review N1: home, then release
    }

    // ---- review N1 (round 3): an abandoned drag goes home before it lets go ----------------------------
    //
    // Replaces round 2's Esc-first rule: Esc reaches whatever has keyboard focus, not the drag source,
    // so it can cancel or close the wrong thing. An abnormal exit after the button went down (a cancel
    // or a throw, either overload) moves the pointer back to the ORIGIN and releases the button there -
    // no keyboard input at all. Only when that move back itself throws does Esc go out, then the
    // release. A cancel during the final pause, with the pointer already on the destination, is a drag
    // that arrived: it releases there, with no Esc and no move back.

    public static TheoryData<string> GoHomeExits => new()
    {
        "stepped: cancel between moves", "stepped: cancel during a pause", "stepped: a move throws mid-path",
        "legacy: cancel while the button goes down", "legacy: the destination move throws",
    };

    [Theory]
    [MemberData(nameof(GoHomeExits))]
    public async Task An_abnormal_exit_after_the_button_went_down_moves_back_to_the_origin_and_releases_there(string how)
    {
        // Review R1: only while the origin is still over the SAME root window as at button-down.
        var (service, log, mouse) = RecordedWithMouse();
        mouse.RootWindow = (_, _, _) => RecordingMouseSink.SameWindow;
        using var cts = new CancellationTokenSource();
        bool down = false;
        int moves = 0;
        log.After = entry =>
        {
            if (entry.StartsWith("button-down:", StringComparison.Ordinal))
            {
                down = true;
                if (how.StartsWith("legacy: cancel", StringComparison.Ordinal)) cts.Cancel();
                return;
            }
            if (!down || !entry.StartsWith("move:", StringComparison.Ordinal)) return;
            moves++;
            if (how == "stepped: cancel between moves" && moves == 2) cts.Cancel();
            if (how == "stepped: cancel during a pause" && moves == 2) cts.CancelAfter(20);
            if (how == "stepped: a move throws mid-path" && moves == 2) throw new InvalidOperationException("SetCursorPos(250,250) failed");
            if (how == "legacy: the destination move throws" && entry == "move:900,900") throw new ArgumentOutOfRangeException("x", "(900,900) is not on any monitor");
        };
        Func<Task> act = how.StartsWith("legacy", StringComparison.Ordinal)
            ? () => service.DragAsync(7, 8, 900, 900, MouseButton.Left, cts.Token)
            : () => service.DragAsync(7, 8, 500, 500, MouseButton.Left, how.Contains("pause", StringComparison.Ordinal) ? 2000 : 0, 10, cts.Token);

        await act.Should().ThrowAsync<Exception>().WaitAsync(TimeSpan.FromSeconds(5));

        var entries = log.Entries;
        entries.TakeLast(2).Should().Equal(["move:7,8", "button-up:Left"],
            "back to the origin, then the release, and nothing after: {0}", string.Join(", ", entries));
        entries.Should().NotContain(e => e.StartsWith("key:", StringComparison.Ordinal), "no keyboard input at all: {0}", string.Join(", ", entries));
        entries.Count(e => e == "button-up:Left").Should().Be(1);
        mouse.Probes.Should().HaveCountGreaterThanOrEqualTo(2, "the origin's window is recorded at button-down and checked again before the release")
            .And.OnlyContain(p => p.X == 7 && p.Y == 8, "both probes ask about the origin");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_move_back_that_throws_sends_Esc_then_releases(bool stepped)
    {
        // The pointer cannot go home: only now is Esc the lesser evil, then the button comes up.
        // The caller sees what ended the drag (the cancel), not the failed move back.
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        bool down = false;
        log.After = entry =>
        {
            if (entry.StartsWith("button-down:", StringComparison.Ordinal)) { down = true; cts.Cancel(); return; }
            if (down && entry == "move:7,8") throw new InvalidOperationException("SetCursorPos(7,8) failed");
        };
        Func<Task> act = stepped
            ? () => service.DragAsync(7, 8, 50, 50, MouseButton.Left, 0, 3, cts.Token)
            : () => service.DragAsync(7, 8, 50, 50, MouseButton.Left, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Entries.TakeLast(3).Should().Equal("move:7,8", "key:esc", "button-up:Left");
        log.Entries.Count(e => e == "key:esc").Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_move_back_and_an_Esc_that_both_throw_still_release_the_button(bool stepped)
    {
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        bool down = false;
        log.After = entry =>
        {
            if (entry.StartsWith("button-down:", StringComparison.Ordinal)) { down = true; cts.Cancel(); return; }
            if (down && entry == "move:7,8") throw new InvalidOperationException("SetCursorPos(7,8) failed");
            if (entry == "key:esc") throw new InvalidOperationException("SendInput failed for Esc");
        };
        Func<Task> act = stepped
            ? () => service.DragAsync(7, 8, 50, 50, MouseButton.Left, 0, 3, cts.Token)
            : () => service.DragAsync(7, 8, 50, 50, MouseButton.Left, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("the first fault is what ended the drag");
        log.Entries.Last().Should().Be("button-up:Left");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // review R1: a changed window under the origin changes nothing for a drag that arrived
    public async Task A_cancel_in_the_final_pause_releases_on_the_destination_with_no_Esc_and_no_move_back(bool windowChanged)
    {
        // The pointer has arrived: going home now would drag the payload back out of its target.
        var (service, log, mouse) = RecordedWithMouse();
        if (windowChanged) mouse.RootWindow = (call, _, _) => call == 0 ? RecordingMouseSink.SameWindow : 0x5678;
        using var cts = new CancellationTokenSource();
        log.After = entry => { if (entry == "move:500,500") cts.CancelAfter(20); };

        try { await service.DragAsync(7, 8, 500, 500, MouseButton.Left, 4000, 4, cts.Token).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { /* either outcome is allowed: see the report's ambiguity note */ }

        var entries = log.Entries;
        entries.TakeLast(2).Should().Equal(["move:500,500", "button-up:Left"], "released where it arrived: {0}", string.Join(", ", entries));
        entries.Should().NotContain("key:esc");
        entries.Count(e => e == "move:7,8").Should().Be(1, "only the press at the origin, no move back");
    }

    [Fact]
    public async Task A_completed_drag_sends_no_keys_and_does_not_go_back()
    {
        var (service, log, mouse) = RecordedWithMouse();
        mouse.RootWindow = (call, _, _) => call == 0 ? RecordingMouseSink.SameWindow : 0x5678;   // R1: irrelevant to a completed drag

        await service.DragAsync(7, 8, 50, 50, MouseButton.Left, 0, 3);
        mouse.Probes.Should().HaveCountLessThanOrEqualTo(1, "review R1: a completed drag needs at most the button-down record");
        mouse.Probes.Clear();
        await service.DragAsync(7, 8, 50, 50, MouseButton.Right);
        mouse.Probes.Should().HaveCountLessThanOrEqualTo(1);

        log.Entries.Should().NotContain(e => e.StartsWith("key:", StringComparison.Ordinal));
        log.Entries.Count(e => e == "move:7,8").Should().Be(2, "each drag touches the origin once, at the press");
    }

    // ---- review R1 (P4 final): never release at the origin over a window that was not there ----------
    //
    // The move back assumes the origin is still where the drag started. A hover during the drag can
    // activate another window (a taskbar dwell, a browser tab switch, a popup that closed): releasing
    // at the origin would drop the payload onto it. So the root window under the origin is recorded at
    // button-down and checked again before going back; changed, unknown (0) or unreadable means Esc
    // (the DoDragDrop loop cancels on Esc whatever window has focus), then the release where the
    // pointer is - no move back.

    public static TheoryData<string, bool> WindowNoLongerTheSame => new()
    {
        { "another window", true }, { "another window", false },
        { "the check returns 0", true }, { "the check returns 0", false },
        { "the check throws", true }, { "the check throws", false },
        { "0 at button-down and at the check", true }, { "0 at button-down and at the check", false },
    };

    [Theory]
    [MemberData(nameof(WindowNoLongerTheSame))]
    public async Task An_abnormal_exit_whose_origin_window_changed_sends_Esc_and_releases_where_it_is(string window, bool stepped)
    {
        var (service, log, mouse) = RecordedWithMouse();
        mouse.RootWindow = (call, _, _) => window switch
        {
            "0 at button-down and at the check" => 0,   // two zeros are not the same window: unknown is changed
            _ when call == 0 => RecordingMouseSink.SameWindow,
            "another window" => 0x5678,
            "the check returns 0" => 0,
            _ => throw new InvalidOperationException("window probe failed"),
        };
        using var cts = new CancellationTokenSource();
        bool down = false;
        log.After = entry =>
        {
            if (entry.StartsWith("button-down:", StringComparison.Ordinal)) { down = true; return; }
            if (!down || !entry.StartsWith("move:", StringComparison.Ordinal)) return;
            if (stepped) cts.Cancel();   // the stepped drag: cancelled after its first move away
            else if (entry == "move:900,900") throw new ArgumentOutOfRangeException("x", "(900,900) is not on any monitor");
        };
        Func<Task> act = stepped
            ? () => service.DragAsync(7, 8, 500, 500, MouseButton.Left, 0, 10, cts.Token)
            : () => service.DragAsync(7, 8, 900, 900, MouseButton.Left, cts.Token);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;

        thrown.Should().BeAssignableTo(stepped ? typeof(OperationCanceledException) : typeof(ArgumentOutOfRangeException),
            "the caller sees what ended the drag, not the probe");
        var entries = log.Entries;
        int downAt = Array.IndexOf(entries, "button-down:Left");
        entries.TakeLast(2).Should().Equal(["key:esc", "button-up:Left"], "Esc, then the release where the pointer is: {0}", string.Join(", ", entries));
        entries.Skip(downAt + 1).Should().NotContain("move:7,8", "no move back over a window that may not be the one the drag started on");
        entries.Count(e => e == "key:esc").Should().Be(1);
        entries.Count(e => e == "button-up:Left").Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_abnormal_exit_over_the_same_window_goes_home_with_no_key(bool stepped)
    {
        var (service, log, mouse) = RecordedWithMouse();
        mouse.RootWindow = (_, _, _) => 0x4242;
        using var cts = new CancellationTokenSource();
        log.After = entry => { if (entry.StartsWith("button-down:", StringComparison.Ordinal)) cts.Cancel(); };
        Func<Task> act = stepped
            ? () => service.DragAsync(7, 8, 500, 500, MouseButton.Left, 0, 10, cts.Token)
            : () => service.DragAsync(7, 8, 900, 900, MouseButton.Left, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        log.Entries.Should().Equal("move:7,8", "button-down:Left", "move:7,8", "button-up:Left");
        mouse.Probes.Should().OnlyContain(p => p.X == 7 && p.Y == 8);
    }

    [Fact]
    public async Task A_drag_refused_before_the_button_went_down_sends_nothing()
    {
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => service.DragAsync(0, 0, 50, 50, MouseButton.Left, 0, 3, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Entries.Should().BeEmpty("no button went down, so there is nothing to cancel or release");
    }

    // ---- ClickAsync through the recording sinks --------------------------------------------------

    [Fact]
    public async Task ClickAsync_moves_then_clicks_the_given_number_of_times()
    {
        var (service, log) = Recorded();

        var result = await service.ClickAsync(3, 4, MouseButton.Right, 2);

        log.Entries.Should().Equal("move:3,4", "click:Right", "click:Right");
        result.Should().Be(new ClickResult(3, 4, MouseButton.Right, 2));
    }

    [Fact]
    public async Task ClickAsync_cancelled_between_clicks_stops_there()
    {
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        log.After = entry => { if (entry.StartsWith("click:", StringComparison.Ordinal)) cts.Cancel(); };

        var act = () => service.ClickAsync(3, 4, MouseButton.Left, 3, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Entries.Should().Equal("move:3,4", "click:Left");
    }
}
