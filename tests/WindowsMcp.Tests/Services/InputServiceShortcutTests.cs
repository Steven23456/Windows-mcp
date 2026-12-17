using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4 (WMCP-08): a cancelled <c>shortcut</c> leaves no key down. Driven through the production
/// <see cref="SimulatorKeyboardSink"/> into a recorder of what SendInput would get.
/// </summary>
[Trait("Category", "Unit")]
public class InputServiceShortcutTests
{
    [Theory]
    [InlineData("ctrl+shift+s", true)]
    [InlineData("ctrl+shift+s", false)]
    [InlineData("alt+f4", false)]
    [InlineData("win+r", false)]
    public async Task Cancel_releases_every_key(string chord, bool cancelledBefore)
    {
        var log = new InputLog();
        var service = new InputService(null, new SimulatorKeyboardSink(new RecordingKeyboardSimulator(log)));
        using var cts = new CancellationTokenSource();
        if (cancelledBefore) cts.Cancel();
        else log.After = _ => cts.Cancel();   // cancelled by the first key event the chord sends

        try
        {
            await service.PressShortcutAsync(chord, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // allowed: what matters is the keyboard it leaves behind
        }

        RecordingKeyboardSimulator.Unreleased(log.Entries).Should().BeEmpty("every key the shortcut pressed is released");
        if (cancelledBefore) log.Entries.Should().BeEmpty("a shortcut cancelled before it started presses nothing");
    }
}
