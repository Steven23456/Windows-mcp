using WindowsInput;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using MouseButton = WindowsMcp.Abstractions.Models.MouseButton;

namespace WindowsMcp.Tests.Fixtures;

/// <summary>
/// P4 (WMCP-08): one ordered log that the recording keyboard and mouse sinks write to, with a hook
/// that runs after every entry (a test cancels its token from there, "on the 50th character").
/// Thread-safe: the coordinator tests write to it from several flows.
/// </summary>
internal sealed class InputLog
{
    private readonly List<string> _entries;

    public InputLog(List<string>? entries = null) => _entries = entries ?? [];

    /// <summary>Runs after every recorded entry, with the entry; may throw to fail that input.</summary>
    public Action<string>? After { get; set; }

    public void Add(string entry)
    {
        lock (_entries) _entries.Add(entry);
        After?.Invoke(entry);
    }

    public string[] Entries { get { lock (_entries) return _entries.ToArray(); } }

    public List<string> Backing => _entries;

    public int Count(Func<string, bool> match) { lock (_entries) return _entries.Count(match); }
}

/// <summary>
/// The <see cref="IKeyboardSink"/> recorder: <c>shortcut:</c>, <c>key:</c>, <c>down:</c>, <c>up:</c>,
/// and <c>text:</c> per chunk. Like the production sink it types a chunk one character at a time
/// when <see cref="PerCharacter"/> is set (<c>char:x</c> per character) and then honours the token
/// between characters; by default it records the chunk whole and ignores the token, which is what
/// a sink that is not under test needs.
/// </summary>
internal sealed class RecordingKeyboardSink(InputLog log) : IKeyboardSink
{
    public InputLog Log { get; } = log;

    public bool PerCharacter { get; init; }

    /// <summary>Runs when Ctrl+V is sent, before it is logged: a test copies "during the paste" here.</summary>
    public Action? OnPaste { get; set; }

    public void Shortcut(string chord)
    {
        if (chord == "ctrl+v") OnPaste?.Invoke();
        Log.Add($"shortcut:{chord}");
    }

    public void Key(string key) => Log.Add($"key:{key}");

    public void Text(string text, CancellationToken ct = default)
    {
        if (!PerCharacter)
        {
            Log.Add($"text:{text}");
            return;
        }
        foreach (char c in text)
        {
            ct.ThrowIfCancellationRequested();
            Log.Add($"char:{c}");
        }
    }

    public void KeyDown(string key) => Log.Add($"down:{key}");

    public void KeyUp(string key) => Log.Add($"up:{key}");
}

/// <summary>
/// The <see cref="IMouseSink"/> recorder: <c>move:x,y</c>, <c>button-down:Left</c>,
/// <c>button-up:Left</c>, <c>click:Left</c>, <c>wheel-v:n</c>, <c>wheel-h:n</c>. Nothing reaches the real pointer.
/// </summary>
internal sealed class RecordingMouseSink(InputLog log) : IMouseSink
{
    public InputLog Log { get; } = log;

    public void MoveTo(int x, int y) => Log.Add($"move:{x},{y}");

    public void ButtonDown(MouseButton button) => Log.Add($"button-down:{button}");

    public void ButtonUp(MouseButton button) => Log.Add($"button-up:{button}");

    public void Click(MouseButton button) => Log.Add($"click:{button}");

    public void VerticalWheel(int notches) => Log.Add($"wheel-v:{notches}");

    public void HorizontalWheel(int notches) => Log.Add($"wheel-h:{notches}");

    // ---- review R1 (P4 final): the root window under a point ------------------------------------

    /// <summary>The root window every probe reports unless <see cref="RootWindow"/> scripts another.</summary>
    public static readonly nint SameWindow = 0x1234;

    /// <summary>
    /// Scripts the probe per call: the 0-based call number and the point, in; the root window handle
    /// (0 = none) out, or throw. Unset: always <see cref="SameWindow"/>.
    /// </summary>
    public Func<int, int, int, nint>? RootWindow { get; set; }

    /// <summary>Every probe, in order: the point asked about. Kept out of <see cref="Log"/>, so exact-log rows stay valid.</summary>
    public List<(int X, int Y)> Probes { get; } = [];

    /// <summary>
    /// The round-3 seam, implicitly <c>IMouseSink.RootWindowAt</c> once it is on the interface: the
    /// root window under (x, y) - in production <c>GetAncestor(WindowFromPoint(p), GA_ROOT)</c>.
    /// </summary>
    public nint RootWindowAt(int x, int y)
    {
        int call;
        lock (Probes) { call = Probes.Count; Probes.Add((x, y)); }
        return RootWindow is { } script ? script(call, x, y) : SameWindow;
    }
}

/// <summary>
/// H.InputSimulator's <see cref="IKeyboardSimulator"/> - the layer that calls SendInput - as a
/// recorder, for <see cref="SimulatorKeyboardSink"/>: <c>text:x</c> per TextEntry, <c>down:VK</c> /
/// <c>up:VK</c> per key event. A <c>ModifiedKeyStroke</c> is ONE SendInput call on Windows (atomic:
/// nothing can land between its events), so it is recorded as its expansion - modifiers down, key
/// down and up, modifiers up in reverse - inside <c>[stroke</c> ... <c>stroke]</c> markers, and the
/// <see cref="InputLog.After"/> hook runs only once the whole stroke is logged.
/// </summary>
internal sealed class RecordingKeyboardSimulator(InputLog log) : IKeyboardSimulator
{
    public InputLog Log { get; } = log;

    public IMouseSimulator Mouse => throw new InvalidOperationException("the keyboard recorder has no mouse");

    public IKeyboardSimulator KeyDown(VirtualKeyCode keyCode) { Log.Add($"down:{keyCode}"); return this; }

    public IKeyboardSimulator KeyDown(params VirtualKeyCode[] keyCodes) { foreach (var k in keyCodes) KeyDown(k); return this; }

    public IKeyboardSimulator KeyPress(VirtualKeyCode keyCode) => Stroke([], [keyCode]);

    public IKeyboardSimulator KeyPress(params VirtualKeyCode[] keyCodes) => Stroke([], keyCodes);

    public IKeyboardSimulator KeyUp(VirtualKeyCode keyCode) { Log.Add($"up:{keyCode}"); return this; }

    public IKeyboardSimulator KeyUp(params VirtualKeyCode[] keyCodes) { foreach (var k in keyCodes) KeyUp(k); return this; }

    public IKeyboardSimulator ModifiedKeyStroke(IEnumerable<VirtualKeyCode> modifierKeyCodes, IEnumerable<VirtualKeyCode> keyCodes)
        => Stroke(modifierKeyCodes.ToArray(), keyCodes.ToArray());

    public IKeyboardSimulator ModifiedKeyStroke(IEnumerable<VirtualKeyCode> modifierKeyCodes, VirtualKeyCode keyCode)
        => Stroke(modifierKeyCodes.ToArray(), [keyCode]);

    public IKeyboardSimulator ModifiedKeyStroke(VirtualKeyCode modifierKey, IEnumerable<VirtualKeyCode> keyCodes)
        => Stroke([modifierKey], keyCodes.ToArray());

    public IKeyboardSimulator ModifiedKeyStroke(VirtualKeyCode modifierKeyCode, VirtualKeyCode keyCode)
        => Stroke([modifierKeyCode], [keyCode]);

    public IKeyboardSimulator TextEntry(string text) { Log.Add($"text:{text}"); return this; }

    public IKeyboardSimulator TextEntry(char character) { Log.Add($"text:{character}"); return this; }

    public IKeyboardSimulator Sleep(int millsecondsTimeout) { Log.Add($"sleep:{millsecondsTimeout}"); return this; }

    public IKeyboardSimulator Sleep(TimeSpan timeout) { Log.Add($"sleep:{(int)timeout.TotalMilliseconds}"); return this; }

    /// <summary>One atomic SendInput: logged whole under the lock, the hook run once at the end.</summary>
    private RecordingKeyboardSimulator Stroke(VirtualKeyCode[] modifiers, VirtualKeyCode[] keys)
    {
        var hook = Log.After;
        Log.After = null;
        try
        {
            Log.Add("[stroke");
            foreach (var m in modifiers) Log.Add($"down:{m}");
            foreach (var k in keys) { Log.Add($"down:{k}"); Log.Add($"up:{k}"); }
            foreach (var m in Enumerable.Reverse(modifiers)) Log.Add($"up:{m}");
        }
        finally
        {
            Log.After = hook;
        }
        Log.Add("stroke]");
        return this;
    }

    /// <summary>
    /// Every key that went down was released after it, counting a stroke's own up events: the
    /// invariant "every key and button it pressed is released, cancelled or not".
    /// </summary>
    public static string[] Unreleased(IEnumerable<string> entries)
    {
        var down = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.StartsWith("down:", StringComparison.Ordinal)) down[e[5..]] = down.GetValueOrDefault(e[5..]) + 1;
            else if (e.StartsWith("up:", StringComparison.Ordinal) && down.GetValueOrDefault(e[3..]) > 0) down[e[3..]]--;
        }
        return down.Where(kv => kv.Value > 0).Select(kv => kv.Key).ToArray();
    }
}
