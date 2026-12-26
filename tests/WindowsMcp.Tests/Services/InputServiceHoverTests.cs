using System.Diagnostics;
using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>P4 (WMCP-08): <c>hover</c>'s dwell is <c>Task.Delay(duration, ct)</c>. Recording mouse sink: the pointer never moves.</summary>
[Trait("Category", "Unit")]
public class InputServiceHoverTests
{
    [Fact]
    public async Task Cancel_ends_the_dwell()
    {
        var log = new InputLog();
        var service = new InputService(null, new RecordingKeyboardSink(log), new RecordingMouseSink(log));
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        TimeSpan cancelledAt = default;
        cts.Token.Register(() => cancelledAt = clock.Elapsed);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        var act = () => service.HoverAsync(5, 6, 5000, cts.Token).WaitAsync(TimeSpan.FromSeconds(2));

        await act.Should().ThrowAsync<OperationCanceledException>();
        (clock.Elapsed - cancelledAt).Should().BeLessThan(TimeSpan.FromMilliseconds(200), "the 5 s dwell ends with the cancel");
        log.Entries.Should().Equal("move:5,6");
    }
}
