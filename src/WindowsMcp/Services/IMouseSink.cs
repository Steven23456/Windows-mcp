using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

/// <summary>
/// P4 (WMCP-08): the mouse half of <see cref="IKeyboardSink"/>. The production sink is
/// <c>SetCursorPos</c> with its read-back check (D-3) plus H.InputSimulator's buttons and wheel;
/// the unit tests pass a recorder, so drag, scroll and hover cancellation can be pinned without
/// moving the real pointer.
/// </summary>
internal interface IMouseSink
{
    /// <summary>Put the cursor at (x, y), physical virtual-desktop pixels; a point on no monitor throws (D-3).</summary>
    void MoveTo(int x, int y);

    /// <summary>Press <paramref name="button"/> and hold it.</summary>
    void ButtonDown(MouseButton button);

    /// <summary>Release <paramref name="button"/>.</summary>
    void ButtonUp(MouseButton button);

    /// <summary>One click of <paramref name="button"/> where the cursor is.</summary>
    void Click(MouseButton button);

    /// <summary>Vertical wheel notches: positive scrolls up.</summary>
    void VerticalWheel(int notches);

    /// <summary>Horizontal wheel notches: positive scrolls right.</summary>
    void HorizontalWheel(int notches);

    /// <summary>
    /// Review R1: the root window under (x, y) - <c>GetAncestor(WindowFromPoint(p), GA_ROOT)</c> - or 0
    /// when no window is there. Read only; a drag uses it to tell whether its origin still shows the
    /// window it started on before it goes back there to let go.
    /// </summary>
    nint RootWindowAt(int x, int y);
}
