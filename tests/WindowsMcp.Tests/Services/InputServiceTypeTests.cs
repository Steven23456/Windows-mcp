using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// B-1 (R3): the EXECUTOR half of <c>type</c> — the part that turns a <c>TypePlan</c> into
/// keystrokes and a clipboard round-trip. Every test here drives a recording sink instead of
/// H.InputSimulator, so nothing is injected and the class stays Unit (roadmap C10); what it pins
/// is the ORDER of what would have been injected, which is the only thing a mocked
/// <c>IInputService</c> in a tool test cannot see. The B-2/B-3 guards that fire BEFORE any
/// injection (a bad drag budget, a bad scroll direction) live here too, for the same reason:
/// they are reachable without a desktop.
/// <para>
/// P4 (WMCP-04): the paste borrows the clipboard through the REAL <see cref="ClipboardService"/>
/// over <see cref="FakeClipboardNative"/>, which models open sessions (a write attempted while the
/// server holds the clipboard open is refused, as on Windows), and the keyboard recorder writes
/// to the same log, so a row can say which clipboard calls shared a session and where Ctrl+V fell.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public class InputServiceTypeTests
{
    private static readonly TypeOptions Fast = new(PaceMs: 0);

    /// <summary>A keyboard recorder and, for the paste rows, the real clipboard service over the fake.</summary>
    private sealed class Rig
    {
        public List<string> Log { get; } = [];
        public RecordingKeyboardSink Keys { get; }
        public FakeClipboardNative Clip { get; }
        public ClipboardService Clipboard { get; }
        public InputService Service { get; }

        /// <summary>What the clipboard held, and whether it was open, at the moment Ctrl+V went out.</summary>
        public (string? Text, bool Open)? AtPaste { get; private set; }

        /// <param name="setup">Puts the world before the call on the fake (which logs into <see cref="Log"/>).</param>
        public Rig(Action<FakeClipboardNative>? setup = null, int openAttempts = 3)
        {
            Keys = new RecordingKeyboardSink(new InputLog(Log));
            Clip = new FakeClipboardNative(Log);
            setup?.Invoke(Clip);
            Keys.OnPaste = () => AtPaste = (Clip.Text, Clip.IsOpen);
            Clipboard = new ClipboardService(Clip, openAttempts, TimeSpan.Zero);
            Service = new InputService(Clipboard, Keys)
            {
                SettleDelay = (_, _) => { Log.Add("settle"); return Task.CompletedTask; },
            };
        }

        public int IndexOf(string entry) => Log.IndexOf(entry);
    }

    /// <summary>A clipboard no keys-mode call may touch: every member of a strict mock throws.</summary>
    private static Mock<IClipboardService> Untouchable() => new(MockBehavior.Strict);

    private static (InputService Service, InputLog Log) KeysOnly(IClipboardService? clipboard = null)
    {
        var log = new InputLog();
        return (new InputService(clipboard, new RecordingKeyboardSink(log)), log);
    }

    // ---- keys mode ---------------------------------------------------------------------------

    [Fact]
    public async Task TypeAsync_executes_the_whole_plan_in_order_on_the_keyboard()
    {
        var (service, log) = KeysOnly(Untouchable().Object);

        var result = await service.TypeAsync("a\nb", new TypeOptions(Clear: true, PressEnter: true, PaceMs: 0));

        log.Entries.Should().Equal(
            "shortcut:ctrl+a", "key:backspace",
            "text:a", "key:enter", "text:b",
            "key:enter");
        result.Method.Should().Be("keys");
        result.CharsTyped.Should().Be(3, "the count is the text the caller gave, not the steps taken");
        result.ClipboardRestored.Should().BeNull("no paste happened, so there was nothing to restore");
        result.ClipboardNote.Should().BeNull();
    }

    [Fact]
    public async Task TypeAsync_keys_mode_never_touches_the_clipboard()
    {
        // A strict mock: any clipboard call at all throws, and the call would fail.
        var clipboard = Untouchable();
        var (service, _) = KeysOnly(clipboard.Object);

        await service.TypeAsync("short", Fast);

        clipboard.Invocations.Should().BeEmpty("borrowing the user's clipboard for five characters is a side effect nobody asked for");
    }

    [Fact]
    public async Task TypeAsync_moves_the_caret_with_a_chord_the_shortcut_parser_can_resolve()
    {
        // A "key" step goes through PressKeyAsync, which resolves ONE key; ctrl+end must therefore
        // arrive as a chord or the caret move throws at runtime on every call.
        var (service, log) = KeysOnly();

        await service.TypeAsync("hi", new TypeOptions(Caret: CaretPosition.End, PaceMs: 0));

        log.Entries.Should().Equal("shortcut:ctrl+end", "text:hi");
    }

    // ---- paste mode (P4 / WMCP-04: two clipboard-open sessions) -----------------------------------

    [Fact]
    public async Task TypeAsync_paste_borrows_the_clipboard_pastes_and_puts_the_old_text_back()
    {
        var rig = new Rig(c => c.WithText("the user's own text"));
        var text = new string('a', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("paste");
        result.CharsTyped.Should().Be(300);
        result.ClipboardRestored.Should().BeTrue();
        result.ClipboardNote.Should().BeNull();
        rig.Clip.Text.Should().Be("the user's own text",
            "the clipboard is the user's, not ours - what we found there is what they must find there");
        rig.AtPaste.Should().Be(((string?)text, false), "Ctrl+V finds our text on a clipboard the server has released");

        int paste = rig.IndexOf("shortcut:ctrl+v");
        rig.Log.FindIndex(e => e.StartsWith("set@", StringComparison.Ordinal) && e.EndsWith(":" + text, StringComparison.Ordinal))
            .Should().BeInRange(0, paste - 1, "our text is set before Ctrl+V");
        rig.IndexOf("settle").Should().BeGreaterThan(paste, "the target reads the clipboard while the paste settles");
        rig.Log.FindIndex(e => e.StartsWith("set@", StringComparison.Ordinal) && e.EndsWith(":the user's own text", StringComparison.Ordinal))
            .Should().BeGreaterThan(rig.IndexOf("settle"), "the old text goes back only after the settle");
        rig.Clip.Closes.Should().Be(rig.Clip.SessionsOpened, "every session is closed");
    }

    [Fact]
    public async Task Empty_clipboard_is_left_empty()
    {
        // Before P4 an empty clipboard reported clipboardRestored:false and was left holding OUR
        // text. "Was empty" and "failed" no longer share an answer.
        var rig = new Rig();
        var text = new string('b', 250);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("paste");
        result.ClipboardRestored.Should().BeTrue("an empty clipboard emptied again is restored");
        result.ClipboardNote.Should().BeNull();
        rig.Clip.CurrentFormats.Should().BeEmpty("the clipboard is left as empty as it was found");
        rig.Clip.Text.Should().BeNull();
        rig.AtPaste!.Value.Text.Should().Be(text);
    }

    [Fact]
    public async Task Non_text_clipboard_is_not_borrowed()
    {
        var rig = new Rig(c => c.WithImage());
        var image = rig.Clip.CurrentFormats;
        var sequence = rig.Clip.Sequence;
        var text = new string('i', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("keys", "the text was typed key by key");
        result.CharsTyped.Should().Be(300);
        result.ClipboardRestored.Should().BeNull("the clipboard was never borrowed");
        result.ClipboardNote.Should().Be("clipboard held non-text content; typed instead of pasting");
        rig.Log.Should().Contain($"text:{text}");
        rig.Log.Should().NotContain("shortcut:ctrl+v");
        rig.Clip.ServerWrites.Should().Be(0, "the fake shows no write: the image is untouched");
        rig.Clip.CurrentFormats.Should().Equal(image);
        rig.Clip.Sequence.Should().Be(sequence);
    }

    [Fact]
    public async Task Paste_does_not_overwrite_a_value_copied_during_it()
    {
        // Astra's repro (WMCP-04): the user copies something while our Ctrl+V is in flight. The
        // old code put its saved text back over it.
        var rig = new Rig(c => c.WithText("the user's own text"));
        rig.Keys.OnPaste += () => rig.Clip.ExternalCopyText("copied during paste").Should().BeTrue("precondition: the clipboard is released for the paste");

        var result = await rig.Service.TypeAsync(new string('c', 300), Fast);

        rig.Clip.Text.Should().Be("copied during paste", "a value someone else put there is never overwritten");
        result.Method.Should().Be("paste");
        result.ClipboardRestored.Should().BeFalse();
        result.ClipboardNote.Should().Be("the clipboard changed during the paste; left as is");
    }

    [Fact]
    public async Task External_copy_between_sessions_is_kept()
    {
        // The write lands after the borrow session closed and before the return session opens.
        var rig = new Rig(c => c.WithText("the user's own text"));
        var clip = rig.Clip;
        clip.OnClosed = session =>
        {
            if (session == clip.SessionOf("set:" + new string('d', 300)))
                clip.ExternalCopyText("copied between sessions").Should().BeTrue();
        };

        var result = await rig.Service.TypeAsync(new string('d', 300), Fast);

        clip.AcceptedExternalWrites.Should().Be(1, "precondition: the external copy landed between the sessions");
        clip.Text.Should().Be("copied between sessions");
        result.ClipboardRestored.Should().BeFalse();
        result.ClipboardNote.Should().Be("the clipboard changed during the paste; left as is");
    }

    [Fact]
    public async Task Writes_cannot_split_a_clipboard_session()
    {
        // Another application tries to copy INSIDE each of our sessions. Windows refuses it (we hold
        // the clipboard open); the fake does too. Our set and the sequence read that proves it, and
        // our compare and the restore that depends on it, must each sit in one session.
        var rig = new Rig(c => c.WithText("the user's own text"));
        var clip = rig.Clip;
        clip.OnOpened = session => clip.ExternalCopyText($"intruder {session}").Should().BeFalse("refused while the server holds the clipboard");
        var text = new string('e', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        clip.RefusedExternalWrites.Should().Be(clip.SessionsOpened).And.BeGreaterThanOrEqualTo(2, "one attempt per session, both sessions");
        clip.AcceptedExternalWrites.Should().Be(0);

        int borrow = clip.SessionOf("set:" + text);
        var borrowEntries = clip.EntriesOf(borrow);
        Array.IndexOf(borrowEntries, "seq", Array.IndexOf(borrowEntries, "set:" + text)).Should().BeGreaterThan(0,
            "the sequence read that identifies our set is in the set's own session: {0}", string.Join(", ", borrowEntries));

        int restore = clip.SessionOf("set:the user's own text");
        restore.Should().BeGreaterThan(borrow);
        var restoreEntries = clip.EntriesOf(restore);
        Array.IndexOf(restoreEntries, "seq").Should().BeInRange(0, Array.IndexOf(restoreEntries, "set:the user's own text") - 1,
            "the compare and the restore share one session: {0}", string.Join(", ", restoreEntries));

        result.ClipboardRestored.Should().BeTrue("nobody got a write in, so the restore is correct");
        clip.Text.Should().Be("the user's own text");
    }

    [Fact]
    public async Task Cancelled_paste_still_restores()
    {
        // Review F2: once Ctrl+V is out, the target may read the clipboard at any moment during the
        // settle. A cancel there must not cut the settle short (the return would pull the text from
        // under the paste): the settle runs in full with CancellationToken.None, then the return,
        // then the OperationCanceledException.
        var rig = new Rig(c => c.WithText("the user's own text"));
        using var cts = new CancellationTokenSource();
        TimeSpan? span = null;
        CancellationToken? token = null;
        rig.Service.SettleDelay = async (d, t) =>
        {
            span = d;
            token = t;
            rig.Log.Add("settle-start");
            await cts.CancelAsync();
            await Task.Delay(50, CancellationToken.None);
            rig.Log.Add("settle-end");
        };

        var act = () => rig.Service.TypeAsync(new string('f', 300), Fast, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        await act.Should().ThrowAsync<OperationCanceledException>("the caller cancelled");
        token.Should().NotBeNull("precondition: the settle ran");
        token!.Value.CanBeCanceled.Should().BeFalse("the settle is given CancellationToken.None, so a cancel cannot shorten it");
        span.Should().Be(TimeSpan.FromMilliseconds(150), "the full settle");
        int paste = rig.IndexOf("shortcut:ctrl+v"), end = rig.IndexOf("settle-end"), reopen = rig.Log.FindLastIndex(e => e.StartsWith("open@", StringComparison.Ordinal));
        paste.Should().BeGreaterThan(-1);
        end.Should().BeGreaterThan(paste);
        reopen.Should().BeGreaterThan(end, "the return session opens only after the whole settle");
        rig.Clip.Text.Should().Be("the user's own text", "the clipboard was returned anyway");
        rig.Clip.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task A_cancel_during_the_borrow_sends_no_paste_and_returns_the_clipboard()
    {
        // Review F2: the token is checked after the borrow and immediately before Ctrl+V.
        var rig = new Rig(c => c.WithText("the user's own text"));
        using var cts = new CancellationTokenSource();
        rig.Clip.OnOpened = session => { if (session == 1) cts.Cancel(); };

        var act = () => rig.Service.TypeAsync(new string('g', 300), Fast, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        await act.Should().ThrowAsync<OperationCanceledException>();
        rig.Log.Should().NotContain("shortcut:ctrl+v", "nothing is pasted after the caller cancelled");
        rig.Log.Should().NotContain(e => e.StartsWith("text:", StringComparison.Ordinal), "and nothing is typed instead");
        rig.Clip.SessionsOpened.Should().Be(2, "the borrow's session, then the return's");
        rig.Clip.Text.Should().Be("the user's own text");
        rig.Clip.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task A_borrow_whose_close_failed_pastes_once_and_never_types_the_text()
    {
        // Review F8: our text is on the clipboard although CloseClipboard failed. Typing it as well
        // would enter it twice.
        var rig = new Rig(c =>
        {
            c.WithText("the user's own text");
            c.CloseFaultIn = session => session == 1 ? new IOException("CloseClipboard failed") : null;
        });
        var text = new string('h', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("paste");
        rig.Log.Count(e => e == "shortcut:ctrl+v").Should().Be(1);
        rig.Log.Should().NotContain(e => e.StartsWith("text:", StringComparison.Ordinal));
        result.ClipboardRestored.Should().BeTrue();
        rig.Clip.Text.Should().Be("the user's own text");
    }

    [Fact]
    public async Task Text_with_an_embedded_NUL_is_borrowed_and_its_text_up_to_the_NUL_is_put_back()
    {
        // Review N3 (round 3, replaces round 2's decline): the user's text is what precedes the NUL.
        var rig = new Rig(c => c.WithText("PREV\0ZZZZ"));
        var text = new string('n', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("paste");
        result.ClipboardRestored.Should().Be(true);
        result.ClipboardNote.Should().BeNull();
        rig.Log.Should().Contain("shortcut:ctrl+v");
        rig.Clip.Text.Should().Be("PREV");
    }

    [Fact]
    public async Task Text_marked_by_another_application_is_typed_and_left_untouched()
    {
        // Review N2 (round 3): a password manager's ExcludeClipboardContentFromMonitorProcessing on the
        // clipboard is someone else's protection - not borrowed, typed by keys, nothing written.
        var rig = new Rig(c => c.WithTextAndMarkers("s3cret", (FakeClipboardNative.ExcludeFromMonitor, [])));
        var sequence = rig.Clip.Sequence;
        var formats = rig.Clip.CurrentFormats.ToArray();

        var result = await rig.Service.TypeAsync(Lines, Fast);

        result.Method.Should().Be("keys");
        result.ClipboardRestored.Should().BeNull();
        result.ClipboardNote.Should().Be("clipboard holds protected content; typed instead of pasting");
        rig.Log.Where(e => e.StartsWith("text:", StringComparison.Ordinal) || e.StartsWith("key:", StringComparison.Ordinal))
            .Should().Equal(LinesAsKeys, "the fallback types through the keys-mode steps");
        rig.Log.Should().NotContain("shortcut:ctrl+v");
        rig.Clip.ServerWrites.Should().Be(0);
        rig.Clip.Sequence.Should().Be(sequence);
        rig.Clip.CurrentFormats.Should().Equal(formats);
        rig.Clip.Text.Should().Be("s3cret");
    }

    // ---- review F5: a keyed fallback types like keys mode ---------------------------------------

    private static readonly string Lines = new string('a', 150) + "\n" + new string('b', 60) + "\t" + new string('c', 10);

    private static readonly string[] LinesAsKeys =
        [$"text:{new string('a', 150)}", "key:enter", $"text:{new string('b', 60)}", "key:tab", $"text:{new string('c', 10)}"];

    [Theory]
    [InlineData("non-text clipboard")]
    [InlineData("clipboard held by another application")]
    [InlineData("no clipboard service")]
    public async Task A_keyed_fallback_turns_newlines_and_tabs_into_Enter_and_Tab(string why)
    {
        // The paste plan allows \n and \t (the clipboard carries them). Typed instead, they must
        // become Enter and Tab as in keys mode; TextEntry("\n") is not an Enter in every app.
        IEnumerable<string> entries;
        if (why == "no clipboard service")
        {
            var (service, log) = KeysOnly();
            (await service.TypeAsync(Lines, Fast)).Method.Should().Be("keys");
            entries = log.Entries;
        }
        else
        {
            var rig = why == "non-text clipboard"
                ? new Rig(c => c.WithImage())
                : new Rig(c => { c.WithText("user"); c.HeldByOther = true; });
            (await rig.Service.TypeAsync(Lines, Fast)).Method.Should().Be("keys");
            entries = rig.Log;
        }

        entries.Where(e => e.StartsWith("text:", StringComparison.Ordinal) || e.StartsWith("key:", StringComparison.Ordinal))
            .Should().Equal(LinesAsKeys);
    }

    [Fact]
    public async Task A_keyed_fallback_paces_between_its_steps_as_keys_mode_does()
    {
        // Implementer decision (P4 round 2): the fallback's five key steps (text, Enter, text, Tab,
        // text) are pace_ms apart, as in keys mode, so a slow target keeps up either way. Lower
        // bound only: four pauses of 60 ms cannot take less than ~240 ms.
        var rig = new Rig(c => c.WithImage());
        var clock = Stopwatch.StartNew();

        var result = await rig.Service.TypeAsync(Lines, new TypeOptions(PaceMs: 60));

        clock.Stop();
        result.Method.Should().Be("keys");
        clock.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(4 * 60 - 15),
            "four pace_ms pauses separate the fallback's five steps");
    }

    [Fact]
    public async Task A_cancel_during_a_fallback_pause_stops_the_typing()
    {
        // The fallback's pause takes the caller's token: a cancel after the first chunk ends the call
        // there, and no later step is typed.
        var (service, log) = KeysOnly();   // no clipboard service: the same keyed fallback
        using var cts = new CancellationTokenSource();
        log.After = entry => { if (entry.StartsWith("text:a", StringComparison.Ordinal)) cts.Cancel(); };

        var act = () => service.TypeAsync(Lines, new TypeOptions(PaceMs: 5000), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>().WaitAsync(TimeSpan.FromSeconds(3));
        log.Entries.Should().NotContain("key:enter").And.NotContain(e => e.StartsWith("text:b", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TypeAsync_falls_back_to_keys_when_the_clipboard_cannot_be_opened()
    {
        // ClipboardServiceTests' real-clipboard rows are flaky for exactly this reason (another app
        // holding the clipboard). A failed borrow must not fail the call - it must type instead and
        // say so.
        var rig = new Rig(c => { c.WithText("before"); c.HeldByOther = true; });
        var clip = rig.Clip;
        var text = new string('c', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("keys", "the response tells the truth about which path ran");
        result.CharsTyped.Should().Be(300);
        result.ClipboardRestored.Should().BeNull("nothing was borrowed");
        result.ClipboardNote.Should().Contain("could not be borrowed").And.Contain("held open by another application")
            .And.Contain("typed instead of pasting", "the note says why the slower path ran");
        rig.Log.Should().Contain($"text:{text}");
        rig.Log.Should().NotContain("shortcut:ctrl+v", "nothing was ever put on the clipboard");
        clip.ServerWrites.Should().Be(0);
        clip.Text.Should().Be("before");
    }

    [Fact]
    public async Task Unreadable_text_on_the_clipboard_is_typed_and_says_it_could_not_be_read()
    {
        // Decision 3 as revised by review F8: not borrowed (nothing could be put back), and the note
        // says the TEXT could not be read: it is not non-text content.
        var rig = new Rig(c => c.WithFormats(FakeClipboardNative.CF_TEXT, FakeClipboardNative.CF_LOCALE));
        var text = new string('u', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("keys");
        result.ClipboardRestored.Should().BeNull();
        result.ClipboardNote.Should().Be("clipboard text could not be read; typed instead of pasting");
        rig.Log.Should().Contain($"text:{text}").And.NotContain("shortcut:ctrl+v");
        rig.Clip.ServerWrites.Should().Be(0);
    }

    [Fact]
    public async Task A_return_that_throws_is_reported_in_the_result_not_thrown()
    {
        // The contract says ReturnAfterPaste never throws; a faulty implementation must still not turn
        // a paste that landed into a failed call.
        var clipboard = new Mock<IClipboardService>(MockBehavior.Strict);
        var lease = new ClipboardLease(7, WasEmpty: false, Previous: "user");
        clipboard.Setup(c => c.BorrowForPaste(It.IsAny<string>())).Returns(lease);
        clipboard.Setup(c => c.ReturnAfterPaste(lease)).Throws(new InvalidOperationException("restore exploded"));
        var log = new InputLog();
        var service = new InputService(clipboard.Object, new RecordingKeyboardSink(log)) { SettleDelay = (_, _) => Task.CompletedTask };

        var result = await service.TypeAsync(new string('r', 300), Fast);

        result.Method.Should().Be("paste");
        result.ClipboardRestored.Should().BeFalse();
        result.ClipboardNote.Should().Contain("could not be put back").And.Contain("restore exploded");
        log.Entries.Should().Contain("shortcut:ctrl+v");
        clipboard.Verify(c => c.ReturnAfterPaste(lease), Times.Once);
    }

    [Fact]
    public async Task TypeAsync_without_a_clipboard_service_types_long_text_instead_of_pasting()
    {
        // `new InputService()` call sites (tests, D-2's fallback) have no clipboard; paste is
        // simply not available there and the text must still arrive.
        var (service, log) = KeysOnly();
        var text = new string('d', 400);

        var result = await service.TypeAsync(text, Fast);

        result.Method.Should().Be("keys");
        log.Entries.Should().Equal($"text:{text}");
    }

    [Fact]
    public async Task TypeAsync_paste_still_honours_clear_and_press_enter_around_the_paste()
    {
        var rig = new Rig(c => c.WithText("old"));
        var text = new string('e', 200);

        await rig.Service.TypeAsync(text, new TypeOptions(Clear: true, PressEnter: true, PaceMs: 0));

        rig.Log.Where(e => e.StartsWith("shortcut:", StringComparison.Ordinal) || e.StartsWith("key:", StringComparison.Ordinal))
            .Should().Equal("shortcut:ctrl+a", "key:backspace", "shortcut:ctrl+v", "key:enter");
        rig.Log.FindIndex(e => e.StartsWith("set@", StringComparison.Ordinal) && e.EndsWith(":old", StringComparison.Ordinal))
            .Should().BeInRange(rig.IndexOf("shortcut:ctrl+v") + 1, rig.IndexOf("key:enter") - 1,
                "the clipboard is returned before the next step");
    }

    [Fact]
    public async Task TypeAsync_paste_reports_a_clipboard_it_could_not_put_back()
    {
        // The borrow succeeded, Ctrl+V went out, and only the restore failed. The text IS typed, so
        // the call succeeds - but the user's clipboard now holds ours, and clipboardRestored:false
        // with the error is the only honest way to say so.
        var rig = new Rig(c => c.WithText("the user's own text"));
        var clip = rig.Clip;
        clip.SetTextFault = t => t == "the user's own text" ? new System.Runtime.InteropServices.ExternalException("SetClipboardData failed: access denied") : null;
        var text = new string('f', 300);

        var result = await rig.Service.TypeAsync(text, Fast);

        result.Method.Should().Be("paste", "the paste itself happened; only the tidy-up failed");
        result.CharsTyped.Should().Be(300);
        result.ClipboardRestored.Should().BeFalse();
        result.ClipboardNote.Should().Contain("SetClipboardData failed: access denied", "the note carries the error");
    }

    [Fact]
    public async Task Overlapping_pastes_serialize()
    {
        // Two long `type` calls at once. The desktop coordinator every `type` call holds (P4-A) is
        // what serializes them; there is no paste-only lock. The second must find the user's text
        // on the clipboard, not the first call's text.
        var rig = new Rig(c => c.WithText("the user's own text"));
        var clip = rig.Clip;
        var coordinator = new DesktopCoordinator();
        var tools = new InputTools(rig.Service, rig.Clipboard, new Mock<IUIAutomationService>().Object, coordinator);
        var firstSettling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int settles = 0;
        rig.Service.SettleDelay = async (_, _) =>
        {
            lock (rig.Log) rig.Log.Add("settle");
            if (Interlocked.Increment(ref settles) == 1)
            {
                firstSettling.SetResult();
                await releaseFirst.Task;
            }
        };
        var a = new string('a', 300);
        var b = new string('b', 300);

        var first = Task.Run(() => tools.Type(a));
        await firstSettling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Task.Run(() => tools.Type(b));
        await Eventually(() => coordinator.QueuedCount == 1, "the second type call is queued behind the first");
        clip.SessionOf("set:" + b).Should().Be(0, "the second call has not touched the clipboard while the first is pasting");
        releaseFirst.SetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        int firstRestore = clip.Log.FindIndex(e => e.StartsWith("set@", StringComparison.Ordinal) && e.EndsWith(":the user's own text", StringComparison.Ordinal));
        int secondBorrow = clip.Log.FindIndex(e => e.StartsWith("set@", StringComparison.Ordinal) && e.EndsWith(":" + b, StringComparison.Ordinal));
        firstRestore.Should().BeInRange(0, secondBorrow - 1, "the first call's restore completed before the second borrowed");
        clip.Text.Should().Be("the user's own text");
        foreach (var json in results)
            InputVerbJson(json).GetProperty("clipboardRestored").GetBoolean().Should().BeTrue("each call put back what it found: the user's text");
    }

    // ---- WMCP-08: cancellation inside a long text ----------------------------------------------

    [Theory]
    [InlineData(500)]   // no clipboard: the paste step is typed through the sink
    [InlineData(199)]   // under the paste threshold: a keys-mode text step
    public async Task Cancel_mid_text_stops_within_one_character(int length)
    {
        // The REAL sink, typing into a recorder of what it would send: the cancellation is checked by
        // the production loop, not by a test double.
        var log = new InputLog();
        var sink = new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log));
        var service = new InputService(null, sink);
        using var cts = new CancellationTokenSource();
        int typed = 0;
        log.After = entry => { if (entry.StartsWith("text:", StringComparison.Ordinal) && ++typed == 50) cts.Cancel(); };

        var act = () => service.TypeAsync(new string('x', length), Fast, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Count(e => e.StartsWith("text:", StringComparison.Ordinal)).Should().BeInRange(50, 51,
            "at most one more character after the cancel");
    }

    // ---- pace, cancellation, and the overload D-2 depends on ---------------------------------

    [Fact]
    public async Task TypeAsync_paces_the_keys_it_sends()
    {
        // The pace exists because TextEntry bursts drop keys in some apps. A pace of 25 ms over
        // five chunks cannot come back in under 100 ms unless it is being ignored.
        var (service, _) = KeysOnly();
        var stopwatch = Stopwatch.StartNew();

        await service.TypeAsync("a\nb\nc\nd\ne", new TypeOptions(PaceMs: 25));

        stopwatch.Stop();
        stopwatch.Elapsed.TotalMilliseconds.Should().BeGreaterThanOrEqualTo(100);
        stopwatch.Elapsed.TotalMilliseconds.Should().BeLessThan(3000, "nine steps at 25 ms is not seconds of work");
    }

    [Fact]
    public async Task TypeAsync_with_options_throws_when_cancellation_is_already_requested()
    {
        var (service, log) = KeysOnly();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => service.TypeAsync("hi", Fast, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Entries.Should().BeEmpty("the token is checked before the first keystroke, as everywhere else");
    }

    [Fact]
    public async Task TypeAsync_with_a_negative_pace_is_refused_before_anything_is_typed()
    {
        var (service, log) = KeysOnly();

        var act = () => service.TypeAsync("hi", new TypeOptions(PaceMs: -1));

        await act.Should().ThrowAsync<ArgumentException>();
        log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task The_single_argument_overload_means_the_same_as_default_options()
    {
        // D-2's interact_element(type) keyboard fallback calls TypeAsync(text, ct). B-1 ADDS an
        // overload; it does not replace one, and the old call must keep behaving.
        var (service, log) = KeysOnly();

        var result = await service.TypeAsync("hi");

        result.Method.Should().Be("keys");
        result.CharsTyped.Should().Be(2);
        result.ClipboardRestored.Should().BeNull();
        log.Entries.Should().Equal("text:hi");
    }

    [Fact]
    public void Both_TypeAsync_overloads_are_on_the_interface()
    {
        // A signature test, because the D-2 call site (UIAutomationService's PendingText hand-off
        // off the STA thread) is only covered by UIAutomation-category tests: turning the old
        // overload into an optional parameter would compile there and break every other caller.
        var type = typeof(IInputService);

        type.GetMethod(nameof(IInputService.TypeAsync), [typeof(string), typeof(CancellationToken)])
            .Should().NotBeNull("D-2's keyboard fallback calls TypeAsync(text, ct)");
        type.GetMethod(nameof(IInputService.TypeAsync), [typeof(string), typeof(TypeOptions), typeof(CancellationToken)])
            .Should().NotBeNull("B-1 adds the options overload beside it");
    }

    [Fact]
    public void The_old_scroll_and_drag_overloads_survive_beside_the_new_ones()
    {
        // Same rule for B-2 and B-3: the pre-B overloads stay, byte-compatible, so nothing that
        // already calls them changes behaviour.
        var type = typeof(IInputService);

        type.GetMethod(nameof(IInputService.ScrollAsync),
                [typeof(int), typeof(int), typeof(string), typeof(int), typeof(CancellationToken)])
            .Should().NotBeNull();
        type.GetMethod(nameof(IInputService.ScrollAsync),
                [typeof(int), typeof(int), typeof(string), typeof(int), typeof(bool), typeof(CancellationToken)])
            .Should().NotBeNull("B-3 adds the shift-wheel overload");

        type.GetMethod(nameof(IInputService.DragAsync),
                [typeof(int), typeof(int), typeof(int), typeof(int), typeof(MouseButton), typeof(CancellationToken)])
            .Should().NotBeNull();
        type.GetMethod(nameof(IInputService.DragAsync),
                [typeof(int), typeof(int), typeof(int), typeof(int), typeof(MouseButton), typeof(int), typeof(int), typeof(CancellationToken)])
            .Should().NotBeNull("B-2 adds the duration/steps overload");
    }

    [Fact]
    public void InputService_takes_the_clipboard_from_DI_and_still_has_a_parameterless_construction()
    {
        // The registration is AddSingleton<IInputService, InputService>(): DI has to be able to
        // pick a public constructor, and the paste path needs the clipboard through it.
        var ctors = typeof(InputService).GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        ctors.Should().ContainSingle("one public constructor keeps DI's choice unambiguous");
        var parameters = ctors[0].GetParameters();
        parameters.Should().HaveCount(1);
        parameters[0].ParameterType.Should().Be(typeof(IClipboardService));
        parameters[0].HasDefaultValue.Should().BeTrue("every existing `new InputService()` must keep compiling");
    }

    [Fact]
    public void There_is_no_paste_only_lock_left_in_the_input_service()
    {
        // P4-A: overlapping pastes are serialized by the desktop coordinator the `type` TOOL holds.
        // A SemaphoreSlim inside the service would protect the paste but not the focus the keys
        // land in, and would deadlock nothing today but hide the real ordering tomorrow.
        typeof(InputService).GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(f => f.FieldType == typeof(SemaphoreSlim))
            .Should().BeEmpty("the paste-only lock is dropped");
    }

    // ---- B-2: the rejection that survives the new overload ------------------------------------

    [Fact]
    public async Task DragAsync_with_duration_and_steps_still_refuses_the_middle_button()
    {
        // Checked before the cursor moves, so this injects nothing and stays Unit.
        // H.InputSimulator has no MiddleButtonDown/Up; degrading to a left drag would silently do
        // the wrong thing to the desktop.
        // D-10 (R2): the refusal used to be a NotSupportedException, which the call-tool filter
        // masks; a bad argument value is an ArgumentException naming the button.
        var act = () => new InputService().DragAsync(0, 0, 10, 10, MouseButton.Middle, 300, 20);

        var ex = (await act.Should().ThrowAsync<ArgumentException>().WithMessage("*iddle*")).Which;
        ex.ParamName.Should().Be("button");
        ToolErrors.IsCallerFacing(ex).Should().BeTrue("a refusal the caller cannot read is indistinguishable from a crash");
    }

    [Fact]
    public async Task DragAsync_without_duration_refuses_the_middle_button_as_a_caller_facing_argument_error()
    {
        // D-10 (R2), the other overload: same check, same type. Checked before the cursor moves,
        // so this injects nothing and stays Unit.
        var act = () => new InputService().DragAsync(0, 0, 10, 10, MouseButton.Middle);

        var ex = (await act.Should().ThrowAsync<ArgumentException>().WithMessage("*iddle*")).Which;
        ex.ParamName.Should().Be("button");
        ToolErrors.IsCallerFacing(ex).Should().BeTrue();
    }

    [Fact]
    public async Task TypeAsync_does_not_pace_after_the_last_step()
    {
        // A one-step plan with a 1.5 s pace must return at once: pacing BETWEEN keys is the point,
        // and a trailing sleep would add pace_ms to every single call for nothing.
        var (service, log) = KeysOnly();
        var stopwatch = Stopwatch.StartNew();

        await service.TypeAsync("hi", new TypeOptions(PaceMs: 1500));

        stopwatch.Stop();
        log.Entries.Should().Equal(["text:hi"], "one step, so there is no gap to pace");
        stopwatch.Elapsed.TotalMilliseconds.Should().BeLessThan(750,
            "the pace is applied between steps only, so a single-step plan waits for nothing");
    }

    // ---- B-1: the key and chord verbs now go through the same sink ----------------------------

    [Fact]
    public async Task PressKeyAsync_goes_through_the_keyboard_sink()
    {
        // Not cosmetic: a "key" step of a type plan and the `key` tool must reach the keyboard the
        // same way, or the plan's Enter and the tool's Enter can diverge.
        var (service, log) = KeysOnly();

        await service.PressKeyAsync("enter");

        log.Entries.Should().Equal("key:enter");
    }

    [Fact]
    public async Task PressShortcutAsync_goes_through_the_keyboard_sink()
    {
        var (service, log) = KeysOnly();

        await service.PressShortcutAsync("ctrl+shift+s");

        log.Entries.Should().Equal("shortcut:ctrl+shift+s");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_key_verbs_check_cancellation_before_they_touch_the_keyboard(bool shortcut)
    {
        var (service, log) = KeysOnly();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => shortcut ? service.PressShortcutAsync("ctrl+c", cts.Token) : service.PressKeyAsync("a", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Entries.Should().BeEmpty();
    }

    // ---- B-2: the budget guards, all checked before the pointer moves -------------------------

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task DragAsync_with_duration_and_steps_refuses_a_negative_duration(int durationMs)
    {
        // Checked before SetCursorPos and before the button goes down, which is what makes this
        // Unit: a guard that fired after the press would leave a button held down on the desktop.
        var act = () => new InputService().DragAsync(0, 0, 10, 10, MouseButton.Left, durationMs, 20);

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).WithMessage("*durationMs*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task DragAsync_with_duration_and_steps_refuses_fewer_than_one_step(int steps)
    {
        var act = () => new InputService().DragAsync(0, 0, 10, 10, MouseButton.Left, 300, steps);

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).WithMessage("*steps*");
    }

    [Fact]
    public async Task DragAsync_with_duration_and_steps_checks_cancellation_before_the_button_goes_down()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => new InputService().DragAsync(0, 0, 10, 10, MouseButton.Left, 300, 20, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- B-3: the scroll guards, likewise before the pointer moves ----------------------------

    [Theory]
    [InlineData("sideways")]
    [InlineData("")]
    [InlineData("upp")]
    public async Task ScrollAsync_refuses_an_unknown_direction_before_it_moves_the_pointer(string direction)
    {
        // Through the FOUR-argument overload, so the pre-B-3 signature is proven to still validate
        // (it now delegates to the shift-wheel one, and a delegation that skipped the guard would
        // send a wheel event in no direction at all).
        var act = () => new InputService().ScrollAsync(0, 0, direction, 3);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message
            .Should().Contain("direction").And.Contain($"'{direction}'", "the refusal quotes back what it was given");
    }

    [Theory]
    [InlineData("up")]
    [InlineData("DOWN")]
    public async Task ScrollAsync_refuses_the_shift_wheel_for_a_vertical_direction(string direction)
    {
        // Shift+wheel IS the vertical wheel with Shift held: honouring it for up/down would scroll
        // sideways. The service refuses it itself, not only the tool, because D-2 and any future
        // caller reach the service directly.
        var act = () => new InputService().ScrollAsync(0, 0, direction, 3, shiftWheel: true);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message
            .Should().ContainEquivalentOf("shiftwheel").And.ContainEquivalentOf("left");
    }

    [Fact]
    public async Task ScrollAsync_checks_cancellation_before_anything_else()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => new InputService().ScrollAsync(0, 0, "down", 3, shiftWheel: false, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static System.Text.Json.JsonElement InputVerbJson(string text) => WindowsMcp.Tests.Tools.InputVerb.Json(text);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException($"timed out waiting until {what}");
            await Task.Delay(5);
        }
    }
}
