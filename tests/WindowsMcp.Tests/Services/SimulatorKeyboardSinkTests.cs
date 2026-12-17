using System.Diagnostics;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4 (WMCP-08): the production keyboard sink, driven against a recorder of H.InputSimulator's
/// <c>IKeyboardSimulator</c> (the layer that calls SendInput), so its own per-character loop, its
/// pace wait and its key balance are what is tested - nothing is injected.
/// </summary>
[Trait("Category", "Unit")]
public class SimulatorKeyboardSinkTests
{
    [Fact]
    public async Task Cancel_during_a_long_pace_is_prompt()
    {
        // The type tool caps pace_ms at 1000, but the sink itself caps nothing: a
        // Thread.Sleep(PaceMs) between characters would ignore the cancel for the whole pause. The
        // wait is ct.WaitHandle.WaitOne(PaceMs), and the token is checked again before the next
        // character; 5000 makes a missed cancel obvious.
        var log = new InputLog();
        var sink = new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)) { PaceMs = 5000 };
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        TimeSpan cancelledAt = default;
        cts.Token.Register(() => cancelledAt = clock.Elapsed);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        var typing = Task.Run(() => sink.Text("abc", cts.Token));
        var act = () => typing.WaitAsync(TimeSpan.FromSeconds(2));

        await act.Should().ThrowAsync<OperationCanceledException>("a cancelled pace wait ends the call");
        var ended = clock.Elapsed;
        (ended - cancelledAt).Should().BeLessThan(TimeSpan.FromMilliseconds(200), "the pace wait is interruptible");
        log.Entries.Where(e => e.StartsWith("text:", StringComparison.Ordinal)).Should().Equal(["text:a"],
            "no further character is typed after the cancel");
    }

    [Fact]
    public void Text_checks_the_token_before_the_first_character()
    {
        var log = new InputLog();
        var sink = new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)) { PaceMs = 0 };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => sink.Text("abc", cts.Token);

        act.Should().Throw<OperationCanceledException>();
        log.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Text_keeps_a_surrogate_pair_in_one_entry_and_types_every_character()
    {
        // Regression net for the per-character loop the cancellation check now lives in.
        var log = new InputLog();
        var sink = new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)) { PaceMs = 0 };

        sink.Text("a\U0001F600b", CancellationToken.None);

        log.Entries.Should().Equal("text:a", "text:\U0001F600", "text:b");
    }

    [Fact]
    public void A_paced_text_with_a_live_token_types_every_character()
    {
        // The interruptible pace (WaitHandle.WaitOne) must return normally when nobody cancels.
        var log = new InputLog();
        var sink = new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)) { PaceMs = 1 };
        using var cts = new CancellationTokenSource();

        sink.Text("abc", cts.Token);

        log.Entries.Should().Equal("text:a", "text:b", "text:c");
    }

    [Fact]
    public void A_paced_text_with_no_token_types_every_character()
    {
        var log = new InputLog();
        var sink = new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)) { PaceMs = 1 };

        sink.Text("abc");

        log.Entries.Should().Equal("text:a", "text:b", "text:c");
    }

    [Fact]
    public void Bare_keys_and_chords_go_to_the_simulator_as_one_press_or_one_stroke()
    {
        var keyboard = new Moq.Mock<WindowsInput.IKeyboardSimulator>();
        var sink = new SimulatorKeyboardSink(keyboard.Object);

        sink.Shortcut("win");
        sink.Shortcut("ctrl+c");
        sink.Key("enter");
        sink.KeyDown("ctrl");
        sink.KeyUp("ctrl");

        keyboard.Verify(k => k.KeyPress(WindowsInput.VirtualKeyCode.LWIN), Moq.Times.Once);
        keyboard.Verify(k => k.ModifiedKeyStroke(
            Moq.It.Is<IEnumerable<WindowsInput.VirtualKeyCode>>(m => m.SequenceEqual(new[] { WindowsInput.VirtualKeyCode.CONTROL })),
            WindowsInput.VirtualKeyCode.VK_C), Moq.Times.Once);
        keyboard.Verify(k => k.KeyPress(WindowsInput.VirtualKeyCode.RETURN), Moq.Times.Once);
        keyboard.Verify(k => k.KeyDown(WindowsInput.VirtualKeyCode.CONTROL), Moq.Times.Once);
        keyboard.Verify(k => k.KeyUp(WindowsInput.VirtualKeyCode.CONTROL), Moq.Times.Once);
        keyboard.VerifyNoOtherCalls();
    }

    public static TheoryData<int> CancelPoints => new() { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };

    [Theory]
    [MemberData(nameof(CancelPoints))]
    public async Task Cancel_releases_held_modifiers(int cancelAfter)
    {
        // A type plan with chords (ctrl+a, ctrl+end), keys and text, cancelled after each of its
        // input events in turn: whatever was pressed is released. A chord is one SendInput
        // (ModifiedKeyStroke) so its modifier never outlives it; this pins that it stays so - a sink
        // that split a chord into a free-standing key-down would leave Ctrl down here.
        var log = new InputLog();
        var service = new InputService(null, new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)));
        using var cts = new CancellationTokenSource();
        int events = 0;
        log.After = entry => { if (entry is "stroke]" || entry.StartsWith("text:", StringComparison.Ordinal)) { if (++events == cancelAfter) cts.Cancel(); } };

        try
        {
            await service.TypeAsync("Hello\nWorld", new TypeOptions(Clear: true, Caret: CaretPosition.End, PressEnter: true, PaceMs: 0), cts.Token);
        }
        catch (OperationCanceledException)
        {
            // the cancel is allowed to end the call; what matters is the keyboard it leaves behind
        }

        RecordingKeyboardSimulator.Unreleased(log.Entries).Should().BeEmpty("every key that went down came up again");
        var afterCancel = log.Entries.SkipWhile((_, i) => CountEvents(log.Entries, i) < cancelAfter).Skip(1)
            .Count(e => e is "[stroke" || e.StartsWith("text:", StringComparison.Ordinal));
        afterCancel.Should().BeLessThanOrEqualTo(1, "the call stops at the next input event after the cancel");
    }

    private static int CountEvents(string[] entries, int upTo)
        => entries.Take(upTo + 1).Count(e => e is "stroke]" || e.StartsWith("text:", StringComparison.Ordinal));
}
