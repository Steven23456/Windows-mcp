using FluentAssertions;
using Moq;
using WindowsInput;
using WindowsMcp.Services;
using Xunit;
using MouseButton = WindowsMcp.Abstractions.Models.MouseButton;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4 (WMCP-08): the production mouse sink's button and wheel mapping, against a mock of
/// H.InputSimulator's <see cref="IMouseSimulator"/> (the layer that calls SendInput), so nothing is
/// injected. <see cref="SimulatorMouseSink.MoveTo"/> is not driven here: it is SetCursorPos on the
/// real pointer (D-3's read-back), reachable only from a <c>UIAutomation</c> test.
/// </summary>
[Trait("Category", "Unit")]
public class SimulatorMouseSinkTests
{
    private readonly Mock<IMouseSimulator> _mouse = new();

    private SimulatorMouseSink Sink => new(_mouse.Object);

    [Fact]
    public void Left_and_right_buttons_go_down_and_up_on_their_own_button()
    {
        Sink.ButtonDown(MouseButton.Left);
        Sink.ButtonUp(MouseButton.Left);
        Sink.ButtonDown(MouseButton.Right);
        Sink.ButtonUp(MouseButton.Right);

        _mouse.Verify(m => m.LeftButtonDown(), Times.Once);
        _mouse.Verify(m => m.LeftButtonUp(), Times.Once);
        _mouse.Verify(m => m.RightButtonDown(), Times.Once);
        _mouse.Verify(m => m.RightButtonUp(), Times.Once);
        _mouse.VerifyNoOtherCalls();
    }

    [Fact]
    public void The_middle_button_cannot_be_held_or_released_and_nothing_is_sent()
    {
        var down = () => Sink.ButtonDown(MouseButton.Middle);
        var up = () => Sink.ButtonUp(MouseButton.Middle);

        down.Should().Throw<ArgumentException>().WithParameterName("button");
        up.Should().Throw<ArgumentException>().WithParameterName("button");
        _mouse.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(MouseButton.Left)]
    [InlineData(MouseButton.Right)]
    [InlineData(MouseButton.Middle)]
    public void A_click_goes_to_its_own_button_once(MouseButton button)
    {
        Sink.Click(button);

        _mouse.Verify(m => m.LeftButtonClick(), button == MouseButton.Left ? Times.Once() : Times.Never());
        _mouse.Verify(m => m.RightButtonClick(), button == MouseButton.Right ? Times.Once() : Times.Never());
        _mouse.Verify(m => m.MiddleButtonClick(), button == MouseButton.Middle ? Times.Once() : Times.Never());
        _mouse.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void The_wheels_pass_the_notches_through_with_their_sign(int notches)
    {
        Sink.VerticalWheel(notches);
        Sink.HorizontalWheel(-notches);

        _mouse.Verify(m => m.VerticalScroll(notches), Times.Once);
        _mouse.Verify(m => m.HorizontalScroll(-notches), Times.Once);
        _mouse.VerifyNoOtherCalls();
    }
}

/// <summary>
/// Review R1 (P4 final): the production probe behind the drag's origin check is
/// <c>GetAncestor(WindowFromPoint(p), GA_ROOT)</c>. Read-only - nothing moves, nothing is injected -
/// so it is Integration. Called by reflection so this file compiles before the member exists.
/// </summary>
[Trait("Category", "Integration")]
public class SimulatorMouseSinkWindowProbeTests
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);

    private static nint Expected(int x, int y)
    {
        nint hit = WindowFromPoint(new Point { X = x, Y = y });
        return hit == 0 ? 0 : GetAncestor(hit, 2 /* GA_ROOT */);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(400, 300)]
    [InlineData(-32000, -32000)]   // on no monitor: no window
    public void RootWindowAt_is_the_root_ancestor_of_the_window_under_the_point(int x, int y)
    {
        var probe = typeof(SimulatorMouseSink).GetMethod("RootWindowAt", [typeof(int), typeof(int)]);
        probe.Should().NotBeNull("review R1 seam: nint RootWindowAt(int x, int y) on IMouseSink / SimulatorMouseSink");
        var sink = new SimulatorMouseSink(new Mock<IMouseSimulator>().Object);

        nint before = Expected(x, y);
        var actual = (nint)probe!.Invoke(sink, [x, y])!;
        nint after = Expected(x, y);

        actual.Should().BeOneOf([before, after], "GetAncestor(WindowFromPoint(({0},{1})), GA_ROOT), read either side of the call", x, y);
        if (x == -32000) actual.Should().Be(0);
    }
}
