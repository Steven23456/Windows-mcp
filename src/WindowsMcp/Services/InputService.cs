using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;
using WindowsInput;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

// Disambiguate: H.InputSimulator also exposes a WindowsInput.MouseButton enum.
using MouseButton = WindowsMcp.Abstractions.Models.MouseButton;

namespace WindowsMcp.Services;

public sealed class InputService : IInputService
{
    /// <summary>P4 (WMCP-04): the note a <c>type</c> carries when the clipboard held something that is not text.</summary>
    internal const string NonTextClipboardNote = "clipboard held non-text content; typed instead of pasting";

    private readonly InputSimulator _sim = new();

    /// <summary>
    /// B-1: the clipboard the paste path borrows and puts back. DI supplies the real one; the
    /// parameterless construction (tests, D-2's fallback) has none, so a paste is impossible
    /// there and long text is typed instead.
    /// </summary>
    internal IClipboardService? Clipboard { get; }

    /// <summary>B-1: where typing plans are executed; null = the real simulator, a recorder in the unit tests.</summary>
    internal IKeyboardSink? Keyboard { get; }

    /// <summary>P4 (WMCP-08): where pointer moves, buttons and the wheel go; null = the real pointer, a recorder in the unit tests.</summary>
    internal IMouseSink? Mouse { get; }

    private SimulatorKeyboardSink? _simulatorSink;
    private IKeyboardSink Sink
    {
        get
        {
            if (Keyboard is not null) return Keyboard;
            return _simulatorSink ??= new SimulatorKeyboardSink(_sim.Keyboard);
        }
    }

    private SimulatorMouseSink? _simulatorMouse;
    private IMouseSink Pointer => Mouse ?? (_simulatorMouse ??= new SimulatorMouseSink(_sim.Mouse));

    /// <summary>After Ctrl+V the target reads the clipboard on its own schedule; the previous text is put back after this.</summary>
    private static readonly TimeSpan PasteSettle = TimeSpan.FromMilliseconds(150);

    /// <summary>Review F4: the most wheel notches one scroll sends, either way.</summary>
    internal const int MaxScrollNotches = 100;

    public InputService(IClipboardService? clipboard = null) => Clipboard = clipboard;

    /// <summary>Test seam (B-1): record the keystrokes a type plan produces without injecting any.</summary>
    internal InputService(IClipboardService? clipboard, IKeyboardSink keyboard) : this(clipboard)
        => Keyboard = keyboard;

    /// <summary>
    /// P4 (WMCP-08) test seam: keyboard AND mouse go to recorders, so drag, scroll and hover can be
    /// cancelled mid-way in a unit test without moving the real pointer.
    /// </summary>
    internal InputService(IClipboardService? clipboard, IKeyboardSink keyboard, IMouseSink mouse) : this(clipboard, keyboard)
        => Mouse = mouse;

    /// <summary>
    /// P4 (WMCP-04) test seam: the wait after Ctrl+V before the clipboard is returned
    /// (<see cref="PasteSettle"/>). Every paste goes through it, so a test can cancel during it.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> SettleDelay { get; set; } = Task.Delay;

    /// <summary>
    /// Places the cursor at (<paramref name="x"/>, <paramref name="y"/>): physical pixels on the
    /// virtual desktop, origin at the primary monitor's top-left, so monitors left of / above it
    /// have negative coordinates. The button and wheel events sent afterwards carry no position of
    /// their own (H.InputSimulator's LeftButtonClick etc.), so they act wherever this put the cursor.
    /// </summary>
    /// <remarks>
    /// SetCursorPos rather than an absolute SendInput move (D-3): the process is Per-Monitor-V2 DPI
    /// aware (Program.cs), so this, UIA BoundingRectangle and multi_monitor share one physical-pixel
    /// space, and there is no 0..65535 normalisation to get wrong — the previous code scaled by the
    /// primary monitor's size, so every secondary-monitor click landed somewhere else.
    /// SetCursorPos silently clamps a point outside the virtual screen to the nearest edge, which is
    /// that same failure in a different coat, so the position is read back and a mismatch throws.
    /// </remarks>
    internal static void MoveCursor(int x, int y)
    {
        if (!PInvoke.SetCursorPos(x, y))
            throw new InvalidOperationException($"SetCursorPos({x},{y}) failed (Win32 error {Marshal.GetLastPInvokeError()}).");

        if (!PInvoke.GetCursorPos(out var actual))
            throw new InvalidOperationException($"GetCursorPos failed (Win32 error {Marshal.GetLastPInvokeError()}).");

        if (actual.X == x && actual.Y == y) return;

        int left = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        int top = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        int width = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
        int height = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);
        throw new ArgumentOutOfRangeException(nameof(x),
            $"({x},{y}) is not on any monitor: the cursor landed at ({actual.X},{actual.Y}). The virtual screen spans " +
            $"x {left}..{left + width - 1}, y {top}..{top + height - 1} in physical pixels with the origin at the " +
            "primary monitor's top-left; see multi_monitor for each monitor's bounds.");
    }

    public Task<ClickResult> ClickAsync(int x, int y, MouseButton button = MouseButton.Left, int clicks = 1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var pointer = Pointer;
        pointer.MoveTo(x, y);
        for (int i = 0; i < clicks; i++)
        {
            ct.ThrowIfCancellationRequested();
            pointer.Click(button);
        }
        return Task.FromResult(new ClickResult(x, y, button, clicks));
    }

    /// <summary>
    /// D-10: a bad argument value, so an <see cref="ArgumentException"/> the caller gets to read —
    /// the earlier <see cref="NotSupportedException"/> was masked by the call-tool filter.
    /// </summary>
    private static ArgumentException MiddleDragRefused(string paramName)
        => new("Middle-button drag is not supported (the input library has no middle-button press and release); use left or right.", paramName);

    /// <summary>
    /// The press-jump-release drag no tool calls any more (B-2's overload below is the tool's). Kept
    /// for the interface; P4 (WMCP-08) gives it the same release in a finally, so a destination the
    /// pointer cannot reach never leaves the button held down.
    /// </summary>
    public Task<DragResult> DragAsync(int fromX, int fromY, int toX, int toY, MouseButton button = MouseButton.Left, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // H.InputSimulator exposes only Left/Right ButtonDown/Up; no MiddleButtonDown/Up.
        // Reject middle-button drag rather than silently degrading to a left-button drag.
        if (button == MouseButton.Middle) throw MiddleDragRefused(nameof(button));

        var pointer = Pointer;
        pointer.MoveTo(fromX, fromY);
        nint originWindow = ProbeRootWindow(pointer, fromX, fromY);
        pointer.ButtonDown(button);
        bool completed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            pointer.MoveTo(toX, toY);
            completed = true;
        }
        finally
        {
            ReleaseDrag(pointer, button, completed, fromX, fromY, originWindow);
        }

        return Task.FromResult(new DragResult(fromX, fromY, toX, toY, button));
    }

    /// <summary>
    /// The end of every drag. A drag that did not reach its destination (cancelled, or a move that
    /// threw) must not drop what it carries wherever the pointer stopped (review F3). Review N1: it
    /// goes back to the origin and lets go there, with no keyboard input (Esc reaches whatever has
    /// the focus, not necessarily the drag source). Only when that move back throws is Esc sent,
    /// best effort, as the lesser evil. Review R1: going back is safe only while the origin still
    /// shows the root window it showed at button-down (<paramref name="originWindow"/>); a different
    /// window, 0 at either probe, or a probe that throws means no move back - Esc, then the release
    /// where the pointer is. The button comes up whatever happens before it, and nothing here
    /// throws in place of the fault that ended the drag. A completed drag only releases, on the
    /// destination, with no probe.
    /// </summary>
    private void ReleaseDrag(IMouseSink pointer, MouseButton button, bool completed, int fromX, int fromY, nint originWindow)
    {
        if (!completed)
        {
            bool goHome = originWindow != 0 && ProbeRootWindow(pointer, fromX, fromY) == originWindow;
            bool sendEsc = !goHome;
            if (goHome)
            {
                try
                {
                    pointer.MoveTo(fromX, fromY);
                }
                catch (Exception)
                {
                    sendEsc = true;
                }
            }
            if (sendEsc)
            {
                try { Sink.Key("esc"); }
                catch (Exception) { /* the release below matters more than the cancel */ }
            }
        }
        pointer.ButtonUp(button);
    }

    /// <summary>Review R1: the root window under the point, or 0 when the probe itself fails.</summary>
    private static nint ProbeRootWindow(IMouseSink pointer, int x, int y)
    {
        try { return pointer.RootWindowAt(x, y); }
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// B-2: press at the origin, then a short nudge past the system drag threshold and
    /// <paramref name="steps"/> interpolated moves spread over <paramref name="durationMs"/>, then
    /// release exactly on the destination. The button is released even when the drag is cancelled
    /// (P4, WMCP-08: the token is checked before every move and the pause between moves ends with it).
    /// </summary>
    public async Task<DragResult> DragAsync(int fromX, int fromY, int toX, int toY, MouseButton button, int durationMs, int steps, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (button == MouseButton.Middle) throw MiddleDragRefused(nameof(button));
        if (durationMs < 0) throw new ArgumentOutOfRangeException(nameof(durationMs), durationMs, "durationMs cannot be negative");
        if (steps < 1) throw new ArgumentOutOfRangeException(nameof(steps), steps, "steps must be at least 1");

        int nudge = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXDRAG) + 1;
        var points = DragPath.Points((fromX, fromY), (toX, toY), steps, nudge);
        var pause = TimeSpan.FromMilliseconds((double)durationMs / steps);

        var pointer = Pointer;
        pointer.MoveTo(fromX, fromY);
        nint originWindow = ProbeRootWindow(pointer, fromX, fromY);   // review R1
        pointer.ButtonDown(button);
        bool completed = false;   // review N1: true once the pointer is on the destination
        try
        {
            for (int i = 0; i < points.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (x, y) = points[i];
                pointer.MoveTo(x, y);
                // A cancel in the pause after the last move finds the payload on its target: that is
                // a drag that arrived, released there, not one to drag back out.
                if (i == points.Count - 1) completed = true;
                if (pause > TimeSpan.Zero) await Task.Delay(pause, ct).ConfigureAwait(false);
            }
            completed = true;
        }
        finally
        {
            ReleaseDrag(pointer, button, completed, fromX, fromY, originWindow);
        }
        return new DragResult(fromX, fromY, toX, toY, button);
    }

    /// <summary>P4 (WMCP-08): the dwell is <c>Task.Delay(duration, ct)</c>, so a cancel ends it at once.</summary>
    public async Task HoverAsync(int x, int y, int durationMs = 0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Pointer.MoveTo(x, y);
        if (durationMs > 0) await Task.Delay(durationMs, ct).ConfigureAwait(false);
    }

    public Task<TypeResult> TypeAsync(string text, CancellationToken ct = default)
        => TypeAsync(text, new TypeOptions(), ct);

    /// <summary>
    /// B-1 (roadmap C8): runs the <see cref="TypePlanner"/> plan — clear, caret, then the text by
    /// keys (newlines and tabs as Enter and Tab, <c>PaceMs</c> between steps) or by one clipboard
    /// paste that puts the previous clipboard back afterwards — and reports which path ran.
    /// A paste that cannot borrow the clipboard falls back to keys and says why in
    /// <see cref="TypeResult.ClipboardNote"/>.
    /// </summary>
    public async Task<TypeResult> TypeAsync(string text, TypeOptions options, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var plan = TypePlanner.Plan(text, options);   // a negative pace is refused before any keystroke
        var sink = Sink;
        if (sink is SimulatorKeyboardSink simulator) simulator.PaceMs = options.PaceMs;
        string method = plan.Method;
        bool? restored = null;
        string? note = null;

        for (int i = 0; i < plan.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = plan.Steps[i];
            switch (step.Kind)
            {
                case "shortcut": sink.Shortcut(step.Value); break;
                case "key": sink.Key(step.Value); break;
                case "text": sink.Text(step.Value, ct); break;
                case "paste":
                    {
                        var outcome = await PasteAsync(step.Value, sink, options.PaceMs, ct).ConfigureAwait(false);
                        if (!outcome.Pasted) method = "keys";   // typed instead: the clipboard was not borrowed
                        restored = outcome.Restored;
                        note = outcome.Note;
                        break;
                    }
            }
            if (options.PaceMs > 0 && i < plan.Steps.Count - 1)
                await Task.Delay(options.PaceMs, ct).ConfigureAwait(false);
        }

        return new TypeResult(text.Length, method, restored, note);
    }

    /// <summary>
    /// P4 (WMCP-04): one Ctrl+V between the clipboard's two open sessions. The borrow session takes
    /// the clipboard only when it holds text or nothing (anything else is typed instead, untouched);
    /// the return session, in a <c>finally</c> so a cancel still runs it, puts the previous content
    /// back only when nobody else wrote in between. <c>Pasted</c> false means the text was typed and
    /// <c>Restored</c> is null.
    /// </summary>
    private async Task<(bool Pasted, bool? Restored, string? Note)> PasteAsync(string text, IKeyboardSink sink, int paceMs, CancellationToken ct)
    {
        if (Clipboard is null)
        {
            await TypeInsteadAsync(text, sink, paceMs, ct).ConfigureAwait(false);
            return (false, null, null);
        }

        ClipboardLease? lease;
        string? declined = null;
        try
        {
            lease = Clipboard.BorrowForPaste(text);
        }
        catch (ClipboardTextNotSavedException ex)
        {
            lease = null;
            declined = ex.Message;   // review F8: the decline's message is the note, verbatim
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lease = null;   // another app holds the clipboard: type it, slowly but surely
            declined = $"the clipboard could not be borrowed ({ex.Message}); typed instead of pasting";
        }

        if (lease is null)
        {
            await TypeInsteadAsync(text, sink, paceMs, ct).ConfigureAwait(false);
            return (false, null, declined ?? NonTextClipboardNote);
        }

        // Review F2: a cancel that arrived during the borrow sends no Ctrl+V; the clipboard goes back first.
        if (ct.IsCancellationRequested)
        {
            ReturnClipboard(lease);
            ct.ThrowIfCancellationRequested();
        }

        ClipboardReturn returned;
        try
        {
            sink.Shortcut("ctrl+v");
            // Review F2: once Ctrl+V is out the target may read the clipboard at any moment of the
            // settle, so a cancel must not shorten it: the return would pull the text from under it.
            await SettleDelay(PasteSettle, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            // Never with the caller's token: a cancelled paste still gives the clipboard back.
            returned = ReturnClipboard(lease);
        }
        ct.ThrowIfCancellationRequested();
        return (true, returned.Restored, returned.Note);
    }

    /// <summary>
    /// Review F5: a paste that falls back to typing runs the keys-mode steps, so a newline is Enter
    /// and a tab is Tab as in keys mode (a raw "\n" through TextEntry is not an Enter in every app).
    /// </summary>
    private static async Task TypeInsteadAsync(string text, IKeyboardSink sink, int paceMs, CancellationToken ct)
    {
        bool first = true;
        foreach (var step in TypePlanner.KeySteps(text))
        {
            if (!first && paceMs > 0) await Task.Delay(paceMs, ct).ConfigureAwait(false);
            first = false;
            ct.ThrowIfCancellationRequested();
            if (step.Kind == "key") sink.Key(step.Value);
            else sink.Text(step.Value, ct);
        }
    }

    /// <summary>The contract says ReturnAfterPaste never throws; this keeps a faulty one from masking the call's own outcome.</summary>
    private ClipboardReturn ReturnClipboard(ClipboardLease lease)
    {
        try
        {
            return Clipboard!.ReturnAfterPaste(lease);
        }
        catch (Exception ex)
        {
            return new ClipboardReturn(false, $"the previous clipboard content could not be put back: {ex.Message}");
        }
    }

    public Task PressKeyAsync(string key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Sink.Key(key);
        return Task.CompletedTask;
    }

    public Task KeyDownAsync(string key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Sink.KeyDown(key);
        return Task.CompletedTask;
    }

    public Task KeyUpAsync(string key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Sink.KeyUp(key);
        return Task.CompletedTask;
    }

    public Task PressShortcutAsync(string shortcut, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Sink.Shortcut(shortcut);
        return Task.CompletedTask;
    }

    public Task ScrollAsync(int x, int y, string direction, int amount = 3, CancellationToken ct = default)
        => ScrollAsync(x, y, direction, amount, shiftWheel: false, ct);

    /// <summary>
    /// B-3: the wheel at a point. <paramref name="shiftWheel"/> sends Shift + the vertical wheel
    /// for <c>left</c>/<c>right</c> — the horizontal scroll for apps that ignore the horizontal
    /// wheel — and is refused for a vertical direction. P4 (WMCP-08): one notch per wheel event with
    /// the token checked before each, and Shift released in a finally.
    /// </summary>
    public async Task ScrollAsync(int x, int y, string direction, int amount, bool shiftWheel, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Review F4: a bounded number of wheel events, checked before the pointer moves (and before
        // Math.Abs, which throws for int.MinValue).
        if (amount == int.MinValue || Math.Abs(amount) > MaxScrollNotches)
            throw new ArgumentException($"amount must be between -{MaxScrollNotches} and {MaxScrollNotches} notches, got {amount}", nameof(amount));
        var dir = direction.ToLowerInvariant();
        if (dir is not ("up" or "down" or "left" or "right"))
            throw new ArgumentException($"Invalid direction: '{direction}'", nameof(direction));
        if (shiftWheel && dir is "up" or "down")
            throw new ArgumentException("shiftWheel is the horizontal scroll: use it with left or right only.", nameof(shiftWheel));

        await HoverAsync(x, y, 0, ct).ConfigureAwait(false);
        var pointer = Pointer;
        int notches = Math.Abs(amount);
        int sign = Math.Sign(amount);

        if (shiftWheel)
        {
            // Shift + wheel up scrolls left, Shift + wheel down scrolls right, by convention.
            int notch = (dir == "left" ? 1 : -1) * sign;
            var keys = Sink;
            keys.KeyDown("shift");
            try
            {
                for (int i = 0; i < notches; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    pointer.VerticalWheel(notch);
                }
            }
            finally
            {
                keys.KeyUp("shift");
            }
            return;
        }

        (bool vertical, int unit) = dir switch
        {
            "up" => (true, sign),
            "down" => (true, -sign),
            "left" => (false, -sign),
            _ => (false, sign),
        };
        for (int i = 0; i < notches; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (vertical) pointer.VerticalWheel(unit); else pointer.HorizontalWheel(unit);
        }
    }

    /// <summary>Where the cursor is, in the same virtual-desktop pixels <see cref="MoveCursor"/> accepts (A-11).</summary>
    public Task<CursorPosition> GetCursorPositionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!PInvoke.GetCursorPos(out var p))
            throw new InvalidOperationException($"GetCursorPos failed (Win32 error {Marshal.GetLastPInvokeError()}).");
        return Task.FromResult(new CursorPosition(p.X, p.Y));
    }
}

/// <summary>
/// B-1: the production <see cref="IKeyboardSink"/> — H.InputSimulator's keyboard. Text goes in
/// one character per SendInput call with <see cref="PaceMs"/> between them: a whole chunk in one
/// call is exactly what a target that falls behind its input queue garbles (it reads the last
/// injected character for every queued key, so "abc" arrives as "c"), which is why upstream
/// paces per key too.
/// </summary>
/// <remarks>
/// P4 (WMCP-08): takes H.InputSimulator's <see cref="IKeyboardSimulator"/> (the layer that calls
/// SendInput) rather than the whole simulator, so a test can record what would be sent. A chord is
/// one <c>ModifiedKeyStroke</c> (one SendInput), so its modifiers never outlive it.
/// </remarks>
internal sealed class SimulatorKeyboardSink(IKeyboardSimulator keyboard) : IKeyboardSink
{
    /// <summary>Milliseconds between characters and after every step; set by the executor from <c>TypeOptions.PaceMs</c>.</summary>
    public int PaceMs { get; set; } = 5;

    public void Shortcut(string chord)
    {
        var parsed = ShortcutParser.Parse(chord);
        if (parsed.Modifiers.Length == 0)
            keyboard.KeyPress(parsed.Key);                                    // bare key: "win" opens Start, "esc" dismisses
        else
            keyboard.ModifiedKeyStroke(parsed.Modifiers, parsed.Key);
    }

    public void Key(string key)
    {
        var token = ShortcutParser.ResolveKey(key);
        if (token.ImpliedModifiers.Length == 0)
            keyboard.KeyPress(token.Key);
        else
            keyboard.ModifiedKeyStroke(token.ImpliedModifiers, token.Key);    // e.g. key("+") on a US layout = Shift + OEM_PLUS
    }

    public void KeyDown(string key) => keyboard.KeyDown(ShortcutParser.ResolveKey(key).Key);

    public void KeyUp(string key) => keyboard.KeyUp(ShortcutParser.ResolveKey(key).Key);

    /// <summary>
    /// P4 (WMCP-08): the token is checked before every character, and the pace between characters
    /// is an interruptible wait (the tool caps <c>pace_ms</c> at 1000 but this sink caps nothing,
    /// so a plain sleep could ignore a cancel); after the wait the token is checked again before the next character.
    /// </summary>
    public void Text(string text, CancellationToken ct = default)
    {
        // One character per call, so a surrogate pair stays together and nothing is batched.
        for (int i = 0; i < text.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            keyboard.TextEntry(pair ? text.Substring(i, 2) : text[i].ToString());
            if (pair) i++;
            if (PaceMs > 0 && i < text.Length - 1) Pace(ct);
        }
    }

    private void Pace(CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
        {
            Thread.Sleep(PaceMs);
            return;
        }
        ct.WaitHandle.WaitOne(PaceMs);
        ct.ThrowIfCancellationRequested();
    }
}

/// <summary>
/// P4 (WMCP-08): the production <see cref="IMouseSink"/> — <see cref="InputService.MoveCursor"/>
/// (SetCursorPos with its read-back, D-3) plus H.InputSimulator's buttons and wheel.
/// </summary>
internal sealed class SimulatorMouseSink(IMouseSimulator mouse) : IMouseSink
{
    public void MoveTo(int x, int y) => InputService.MoveCursor(x, y);

    public void ButtonDown(MouseButton button)
    {
        switch (button)
        {
            case MouseButton.Left: mouse.LeftButtonDown(); break;
            case MouseButton.Right: mouse.RightButtonDown(); break;
            default: throw new ArgumentException("Only the left and right buttons can be held down.", nameof(button));
        }
    }

    public void ButtonUp(MouseButton button)
    {
        switch (button)
        {
            case MouseButton.Left: mouse.LeftButtonUp(); break;
            case MouseButton.Right: mouse.RightButtonUp(); break;
            default: throw new ArgumentException("Only the left and right buttons can be released.", nameof(button));
        }
    }

    public void Click(MouseButton button)
    {
        switch (button)
        {
            case MouseButton.Left: mouse.LeftButtonClick(); break;
            case MouseButton.Right: mouse.RightButtonClick(); break;
            case MouseButton.Middle: mouse.MiddleButtonClick(); break;
        }
    }

    public void VerticalWheel(int notches) => mouse.VerticalScroll(notches);

    public void HorizontalWheel(int notches) => mouse.HorizontalScroll(notches);

    /// <summary>Review R1: <c>GetAncestor(WindowFromPoint(p), GA_ROOT)</c>; 0 when no window is under the point.</summary>
    public unsafe nint RootWindowAt(int x, int y)
    {
        var hit = PInvoke.WindowFromPoint(new System.Drawing.Point(x, y));
        if (hit.IsNull) return 0;
        return (nint)PInvoke.GetAncestor(hit, GET_ANCESTOR_FLAGS.GA_ROOT).Value;
    }
}
