using System.Text.Json;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Services;
using WindowsMcp.Tools;
using Xunit;

namespace WindowsMcp.Tests.Tools;

/// <summary>
/// P2 step 2 (WMCP-05) end to end: <c>file_search</c> through the real
/// <see cref="FileSystemService"/> over temp files whose last-write times are set with
/// <see cref="File.SetLastWriteTimeUtc"/>. The plan lists these rows as
/// <c>FileToolsTests.Cutoff_is_inclusive_in_both_modes</c> and
/// <c>FileToolsTests.Equivalent_cutoffs_agree_on_a_non_utc_zone</c>; they live here because
/// <c>FileToolsTests</c> is a mocked, <c>Category=Unit</c> class (the
/// <c>FullyQualifiedName~FileToolsTime</c> step filter still selects them).
/// <para>
/// The Astra repro only bites on a host whose zone is not UTC: on a UTC host the old parse
/// happens to agree, and the row is a regression guard there.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public class FileToolsTimeIntegrationTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "wmcp-time-" + Guid.NewGuid().ToString("N"));

    public FileToolsTimeIntegrationTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private static FileTools Tools() => new(
        new FileSystemService(),
        new Mock<IInputService>().Object,
        new Mock<IFileStreamService>().Object);

    private string FileAt(string name, DateTime modifiedUtc)
    {
        var path = Path.Combine(_tmp, name);
        File.WriteAllText(path, "needle\n");
        File.SetLastWriteTimeUtc(path, modifiedUtc);
        return path;
    }

    /// <summary>The paths of a name-mode reply (P2 decision 1: {hits:[...], ...}).</summary>
    private static string[] NamePaths(string json)
    {
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.ValueKind.Should().Be(JsonValueKind.Object, "P2 decision 1: the name search returns {hits, truncated, maxResults, skipped}");
        return doc.RootElement.GetProperty("hits").EnumerateArray()
            .Select(h => h.EnumerateObject().Single(p => string.Equals(p.Name, "path", StringComparison.OrdinalIgnoreCase)).Value.GetString()!)
            .ToArray();
    }

    private static string[] ContentPaths(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("matches").EnumerateArray().Select(m => m.GetProperty("path").GetString()!).ToArray();
    }

    /// <summary>
    /// "A file modified exactly at the cutoff is included, and one 1 tick earlier is excluded, in
    /// both modes." The cutoff is sent with seven fractional digits so the instant is exact, once
    /// as Z and once as the same instant with an offset.
    /// </summary>
    [Theory]
    [InlineData("2026-06-01T12:00:00.1234567Z")]
    [InlineData("2026-06-01T08:00:00.1234567-04:00")]
    public async Task Cutoff_is_inclusive_in_both_modes(string cutoff)
    {
        var instant = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        var at = FileAt("at.txt", instant);
        FileAt("before.txt", instant.AddTicks(-1));

        var names = NamePaths(await Tools().FileSearch(_tmp, "*.txt", modified_since: cutoff));
        var lines = ContentPaths(await Tools().FileSearch(_tmp, "*.txt", modified_since: cutoff, content: "needle"));

        names.Should().Equal([at], "name mode: at the cutoff is in, one tick before is out");
        lines.Should().Equal([at], "content mode: the same rule");
    }

    /// <summary>
    /// The Astra repro: a file written at 14:00Z, and two cutoffs that are both 15:00Z. Both
    /// exclude it in both modes; a file at 16:00Z is included by both.
    /// </summary>
    [Theory]
    [InlineData("2026-12-01T15:00:00Z")]
    [InlineData("2026-12-01T10:00:00-05:00")]
    [InlineData("2026-12-01T16:00:00+01:00")]
    public async Task Equivalent_cutoffs_agree_on_a_non_utc_zone(string cutoff)
    {
        FileAt("early.txt", new DateTime(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc));
        var late = FileAt("late.txt", new DateTime(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc));

        var names = NamePaths(await Tools().FileSearch(_tmp, "*.txt", modified_since: cutoff));
        var lines = ContentPaths(await Tools().FileSearch(_tmp, "*.txt", modified_since: cutoff, content: "needle"));

        names.Should().Equal([late], $"'{cutoff}' is 15:00Z on any host zone (this host: {TimeZoneInfo.Local.Id})");
        lines.Should().Equal([late], $"'{cutoff}' is 15:00Z on any host zone (this host: {TimeZoneInfo.Local.Id})");
    }
}
