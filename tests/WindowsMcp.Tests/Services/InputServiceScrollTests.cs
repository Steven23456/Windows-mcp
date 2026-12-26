using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4 (WMCP-08): <c>scroll</c> sends one wheel notch at a time and checks the token between them;
/// the Shift of a horizontal shift-wheel scroll goes through the keyboard sink and is released in a
/// finally. Recorders only: nothing reaches the real wheel or keyboard.
/// </summary>
[Trait("Category", "Unit")]
public class InputServiceScrollTests
{
    private static (InputService Service, InputLog Log) Recorded()
    {
        var log = new InputLog();
        return (new InputService(null, new RecordingKeyboardSink(log), new RecordingMouseSink(log)), log);
    }

    private static bool IsNotch(string entry) => entry.StartsWith("wheel-", StringComparison.Ordinal);

    [Theory]
    [InlineData("left", true)]
    [InlineData("right", true)]
    [InlineData("down", false)]
    [InlineData("right", false)]
    public async Task Cancel_mid_scroll_stops_and_releases_shift(string direction, bool shiftWheel)
    {
        var (service, log) = Recorded();
        using var cts = new CancellationTokenSource();
        int notches = 0;
        log.After = entry => { if (IsNotch(entry) && ++notches == 5) cts.Cancel(); };

        var act = () => service.ScrollAsync(10, 20, direction, 20, shiftWheel, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        log.Count(IsNotch).Should().BeInRange(5, 6, "at most one more notch after the cancel at 5 of 20");
        if (shiftWheel)
        {
            log.Entries.Should().Contain("down:shift", "precondition: Shift went through the keyboard sink");
            log.Entries.Last().Should().Be("up:shift", "Shift is released, cancelled or not, and nothing follows it");
        }
        else
        {
            log.Entries.Should().NotContain(e => e.StartsWith("down:", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("up", false, "wheel-v:1")]
    [InlineData("down", false, "wheel-v:-1")]
    [InlineData("left", false, "wheel-h:-1")]
    [InlineData("right", false, "wheel-h:1")]
    [InlineData("left", true, "wheel-v:1")]     // Shift + wheel up scrolls left
    [InlineData("right", true, "wheel-v:-1")]   // Shift + wheel down scrolls right
    public async Task Scroll_moves_to_the_point_then_sends_one_notch_at_a_time(string direction, bool shiftWheel, string notch)
    {
        var (service, log) = Recorded();

        await service.ScrollAsync(10, 20, direction, 3, shiftWheel);

        var entries = log.Entries;
        entries.First().Should().Be("move:10,20");
        entries.Where(IsNotch).Should().Equal([notch, notch, notch], "three notches, one per wheel event, same axis and sign as before");
        if (shiftWheel)
        {
            Array.IndexOf(entries, "down:shift").Should().BeLessThan(Array.IndexOf(entries, notch));
            entries.Last().Should().Be("up:shift");
        }
    }

    [Theory]
    [InlineData("up", false, "wheel-v:-1")]
    [InlineData("down", false, "wheel-v:1")]
    [InlineData("left", false, "wheel-h:1")]
    [InlineData("right", false, "wheel-h:-1")]
    [InlineData("left", true, "wheel-v:-1")]
    [InlineData("right", true, "wheel-v:1")]
    public async Task A_negative_amount_scrolls_the_other_way_as_it_did_before(string direction, bool shiftWheel, string notch)
    {
        // Before P4 the whole amount went to one wheel call with its sign (down -2 = VerticalScroll(+2)).
        // One notch per event must keep that meaning.
        var (service, log) = Recorded();

        await service.ScrollAsync(10, 20, direction, -2, shiftWheel);

        log.Entries.Where(IsNotch).Should().Equal([notch, notch]);
    }

    [Fact]
    public async Task A_zero_amount_moves_the_pointer_and_sends_no_notch()
    {
        var (service, log) = Recorded();

        await service.ScrollAsync(10, 20, "down", 0, shiftWheel: false);

        log.Entries.Should().Equal("move:10,20");
    }

    [Theory]
    [InlineData(int.MinValue, false)]
    [InlineData(int.MinValue, true)]
    public async Task An_amount_with_no_absolute_value_is_refused_before_the_pointer_moves(int amount, bool shiftWheel)
    {
        // Review F4: Math.Abs(int.MinValue) throws OverflowException - a masked fault, after the
        // pointer already moved. The bound is checked first, as an argument refusal.
        var (service, log) = Recorded();

        var act = () => service.ScrollAsync(10, 20, shiftWheel ? "left" : "down", amount, shiftWheel);

        await act.Should().ThrowAsync<ArgumentException>();
        log.Entries.Should().BeEmpty("nothing moves and no key goes down");
    }
}
