using System.ComponentModel;
using System.Reflection;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Tools;

[Trait("Category", "Unit")]
public class DiskToolsTests
{
    [Fact]
    public async Task DiskInspect_rejects_unknown_mode()
    {
        var tools = new DiskTools(new Mock<IDiskService>().Object);

        Func<Task> act = () => tools.DiskInspect("bogus_mode", @"C:\");

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*mode*");
    }

    [Fact]
    public async Task DiskInspect_usage_serializes_concrete_entries_not_empty_objects()
    {
        var disk = new Mock<IDiskService>();
        disk.Setup(d => d.GetUsageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new DiskUsageEntry(@"C:\Windows", 2048, "2.0 KB") });
        var tools = new DiskTools(disk.Object);

        var json = await tools.DiskInspect("usage", @"C:\");

        // Regression guard for the JsonSerializer.Serialize(object) -> "{}" trap.
        json.Should().Contain("Windows").And.Contain("2048");
    }

    private static string Description =>
        typeof(DiskTools).GetMethod(nameof(DiskTools.DiskInspect))!.GetCustomAttribute<DescriptionAttribute>()!.Description;

    /// <summary>
    /// P2 review F1: mode stale returns at most the 1,000 oldest stale files, oldest first, and the
    /// [Description] says so ("the 1,000 oldest"), so a caller does not read 1,000 rows as all of them.
    /// </summary>
    [Fact]
    public void DiskInspect_description_says_stale_returns_the_1000_oldest()
    {
        Description.Should().Contain("the 1,000 oldest");
    }

    /// <summary>
    /// P2 review F7: the totals leave out cloud-only files (never downloaded) and folders that
    /// cannot be listed, and the [Description] says so.
    /// </summary>
    [Fact]
    public void DiskInspect_description_says_cloud_only_files_and_unlistable_folders_are_left_out()
    {
        Description.Should().ContainEquivalentOf("cloud-only");
        Description.Should().MatchRegex(@"(?i)unlistable|cannot be listed|can't be listed|could not be listed",
            "folders the walk cannot list are named");
        Description.Should().MatchRegex(@"(?i)left out|leaves out|not counted|excluded",
            "and the description says they are not in the totals");
        // P2 round 2, decision D (R2-5): links (junctions, directory and file symlinks) are left out too.
        Description.Should().MatchRegex(@"(?i)\blinks?\b",
            "the walk does not follow junctions or symlinks, and the description says links are left out");
    }
}
