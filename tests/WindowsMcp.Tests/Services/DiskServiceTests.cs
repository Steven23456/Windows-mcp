using System.Reflection;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

[Trait("Category", "Unit")]
public class DiskServiceTests
{
    private static PSResult Ok(string stdout) => new(true, stdout, "", 0, Array.Empty<string>());

    private static DiskService Make(Mock<IFileSystemService>? fs = null, Mock<IPowerShellService>? ps = null)
        => new((fs ?? new Mock<IFileSystemService>()).Object, (ps ?? new Mock<IPowerShellService>()).Object);

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1_048_576, "1.0 MB")]
    [InlineData(1_610_612_736, "1.5 GB")]
    public void FormatBytes_scales_units(long bytes, string expected)
        => DiskService.FormatBytes(bytes).Should().Be(expected);

    [Fact]
    public void GetTopLevelDir_returns_first_segment_under_root()
        => DiskService.GetTopLevelDir(@"C:\", @"C:\Windows\System32\x.dll")
            .Should().Be(@"C:\Windows");

    [Fact]
    public void GetTopLevelDir_returns_root_for_a_file_directly_in_root()
        => DiskService.GetTopLevelDir(@"C:\", @"C:\pagefile.sys")
            .Should().Be(@"C:\");

    /// <summary>
    /// P2: disk_inspect's reports aggregate over EVERY file, so they stream through
    /// <see cref="IFileSystemService.EnumerateAsync"/> and never call the bounded
    /// <see cref="IFileSystemService.SearchAsync"/> (whose 1,000-hit default would cap the totals).
    /// </summary>
    private static Mock<IFileSystemService> Streaming(params FileSearchHit[] hits)
    {
        var fs = new Mock<IFileSystemService>();
        fs.Setup(f => f.EnumerateAsync(@"C:\", It.Is<string?>(p => p == null || p == "*"), It.IsAny<CancellationToken>()))
          .Returns(() => ToAsync(hits));
        fs.Setup(f => f.SearchAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<DateTime?>(),
                It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
          .ThrowsAsync(new InvalidOperationException("P2: disk_inspect must stream through EnumerateAsync, not the bounded SearchAsync"));
        return fs;
    }

    private static async IAsyncEnumerable<FileSearchHit> ToAsync(IEnumerable<FileSearchHit> hits)
    {
        foreach (var hit in hits)
        {
            await Task.Yield();
            yield return hit;
        }
    }

    [Fact]
    public async Task GetUsageAsync_groups_by_top_dir_sorted_desc()
    {
        var fs = Streaming(
            new FileSearchHit(@"C:\Windows\a", 100, DateTime.UtcNow),
            new FileSearchHit(@"C:\Windows\b", 200, DateTime.UtcNow),
            new FileSearchHit(@"C:\Users\c", 50, DateTime.UtcNow));

        var result = await Make(fs).GetUsageAsync(@"C:\");

        result.Should().HaveCount(2);
        result[0].Dir.Should().Be(@"C:\Windows");
        result[0].SizeBytes.Should().Be(300);
        result[1].Dir.Should().Be(@"C:\Users");
    }

    [Fact]
    public async Task GetStaleAsync_returns_only_files_older_than_threshold()
    {
        var fs = Streaming(
            new FileSearchHit(@"C:\old", 1, DateTime.UtcNow.AddDays(-400)),
            new FileSearchHit(@"C:\new", 1, DateTime.UtcNow.AddDays(-10)));

        var result = await Make(fs).GetStaleAsync(@"C:\", olderThanDays: 365);

        result.Should().ContainSingle();
        result[0].Path.Should().Be(@"C:\old");
    }

    /// <summary>
    /// P2: the file-type report is complete over more files than the name search's default cap.
    /// 3,000 streamed hits in three extensions: every one is counted and summed.
    /// </summary>
    [Fact]
    public async Task GetFileTypesAsync_counts_every_streamed_file()
    {
        var when = DateTime.UtcNow;
        string[] extensions = [".log", ".txt", ""];
        var hits = Enumerable.Range(0, 3000)
            .Select(i => new FileSearchHit(@"C:\d\f" + i + extensions[i % 3], 2, when))
            .ToArray();
        var fs = Streaming(hits);

        var result = await Make(fs).GetFileTypesAsync(@"C:\");

        result.Select(e => (e.Extension, e.Count, e.SizeBytes)).Should().BeEquivalentTo(new[]
        {
            (".log", 1000, 2000L), (".txt", 1000, 2000L), ("(none)", 1000, 2000L),
        });
        fs.Verify(f => f.EnumerateAsync(@"C:\", It.Is<string?>(p => p == null || p == "*"), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>P2: none of the three file reports asks the bounded search.</summary>
    [Fact]
    public async Task The_file_reports_never_call_the_bounded_search()
    {
        var fs = Streaming(new FileSearchHit(@"C:\a.txt", 1, DateTime.UtcNow.AddDays(-400)));
        var svc = Make(fs);

        await svc.GetUsageAsync(@"C:\");
        await svc.GetFileTypesAsync(@"C:\");
        await svc.GetStaleAsync(@"C:\", 365);

        fs.Verify(f => f.SearchAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<DateTime?>(),
            It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        fs.Verify(f => f.EnumerateAsync(@"C:\", It.Is<string?>(p => p == null || p == "*"), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    /// <summary>P2: the caller's token reaches the stream, so a cancelled disk_inspect stops walking.</summary>
    [Fact]
    public async Task GetUsageAsync_forwards_the_cancellation_token_to_the_stream()
    {
        var fs = Streaming(new FileSearchHit(@"C:\a.txt", 1, DateTime.UtcNow));
        using var cts = new CancellationTokenSource();

        await Make(fs).GetUsageAsync(@"C:\", cts.Token);

        fs.Verify(f => f.EnumerateAsync(@"C:\", It.IsAny<string?>(), cts.Token), Times.Once);
    }

    // ==== P2 review F1: stale returns at most the 1,000 oldest ========================================

    /// <summary>Stale hits (all older than 365 days), oldest at index count-1, handed out in a fixed shuffled order.</summary>
    private static FileSearchHit[] ShuffledStale(int count, DateTime now)
    {
        var hits = Enumerable.Range(0, count)
            .Select(i => new FileSearchHit($@"C:\stale\f{i:D5}.bin", i + 1, now.AddDays(-400 - i)))
            .ToArray();
        new Random(20261216).Shuffle(hits);
        return hits;
    }

    /// <summary>
    /// F1: "GetStaleAsync returns at most the 1,000 oldest stale files, oldest first." 1,005 stale
    /// files streamed in shuffled order: exactly the 1,000 oldest come back, oldest first, and the 5
    /// newest stale files are the ones left out. (Today every stale file is returned, unbounded.)
    /// No seam: this is the production cap.
    /// </summary>
    [Fact]
    public async Task GetStaleAsync_returns_the_1000_oldest_oldest_first()
    {
        var now = DateTime.UtcNow;
        var hits = ShuffledStale(1005, now);
        var fs = Streaming(hits);

        var result = await Make(fs).GetStaleAsync(@"C:\", 365);

        var expected = hits.OrderBy(h => h.Modified).Take(1000).Select(h => h.Path).ToArray();
        result.Should().HaveCount(1000);
        result.Select(e => e.Path).Should().Equal(expected, "the 1,000 oldest, oldest first");
        result.Select(e => e.Modified).Should().BeInAscendingOrder();
    }

    /// <summary>F1 seam: DiskService.MaxStaleEntries exists and defaults to 1,000.</summary>
    [Fact]
    public void MaxStaleEntries_defaults_to_1000()
    {
        DiskServiceSeams.GetMaxStaleEntries(Make()).Should().Be(1000);
    }

    /// <summary>
    /// F1 (decided row): with the cap lowered to 5 and 12 stale files (plus fresh ones, which are not
    /// stale at all), exactly the 5 oldest come back, in order.
    /// </summary>
    [Fact]
    public async Task GetStaleAsync_with_the_cap_lowered_returns_exactly_the_oldest_in_order()
    {
        var now = DateTime.UtcNow;
        var hits = ShuffledStale(12, now)
            .Append(new FileSearchHit(@"C:\fresh\new1.bin", 1, now.AddDays(-1)))
            .Append(new FileSearchHit(@"C:\fresh\new2.bin", 1, now.AddDays(-30)))
            .ToArray();
        var svc = Make(Streaming(hits));
        using var _ = DiskServiceSeams.MaxStaleEntries(svc, 5);

        var result = await svc.GetStaleAsync(@"C:\", 365);

        result.Select(e => e.Path).Should().Equal(
            [@"C:\stale\f00011.bin", @"C:\stale\f00010.bin", @"C:\stale\f00009.bin", @"C:\stale\f00008.bin", @"C:\stale\f00007.bin"],
            "the 5 oldest of the 12 stale files, oldest first");
        result.Select(e => e.SizeBytes).Should().Equal([12L, 11L, 10L, 9L, 8L], "each entry keeps its own size");
    }

    /// <summary>F1 edges at the cap: fewer stale files than the cap, and exactly the cap - all of them, oldest first.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task GetStaleAsync_at_or_under_the_cap_returns_every_stale_file_oldest_first(int count)
    {
        var now = DateTime.UtcNow;
        var hits = ShuffledStale(count, now);
        var svc = Make(Streaming(hits));
        using var _ = DiskServiceSeams.MaxStaleEntries(svc, 5);

        var result = await svc.GetStaleAsync(@"C:\", 365);

        result.Select(e => e.Path).Should().Equal(hits.OrderBy(h => h.Modified).Select(h => h.Path));
    }

    /// <summary>
    /// F1: "holds at most 1,000 entries while it walks" (cap lowered to 5). 200 stale hits stream in,
    /// each older than the one before, so a bounded keeper must keep replacing what it holds. Every
    /// hit's path is a fresh string, weakly referenced; when the stream ends (DiskService has seen
    /// every hit) a full GC runs and the paths still alive are counted. A keeper bounded to the cap
    /// holds about 5 (slack 2 for the hit in flight); a list of every stale file holds 200.
    /// </summary>
    [Fact]
    public async Task GetStaleAsync_holds_no_more_than_the_cap_while_it_walks()
    {
        const int Count = 200, Cap = 5;
        var now = DateTime.UtcNow;
        var paths = new List<WeakReference>();
        int? aliveAtEnd = null;

        async IAsyncEnumerable<FileSearchHit> Stream()
        {
            for (int i = 0; i < Count; i++)
            {
                await Task.Yield();
                var path = string.Concat(@"C:\stale\f", i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture), ".bin");
                paths.Add(new WeakReference(path));
                yield return new FileSearchHit(path, 1, now.AddDays(-400 - i));
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            aliveAtEnd = paths.Count(w => w.IsAlive);
        }

        var fs = new Mock<IFileSystemService>();
        fs.Setup(f => f.EnumerateAsync(@"C:\", It.IsAny<string?>(), It.IsAny<CancellationToken>())).Returns(() => Stream());
        var svc = Make(fs);
        using var _ = DiskServiceSeams.MaxStaleEntries(svc, Cap);

        var result = await svc.GetStaleAsync(@"C:\", 365);

        result.Should().HaveCount(Cap);
        aliveAtEnd.Should().NotBeNull("the stream ran to its end");
        aliveAtEnd!.Value.Should().BeLessThanOrEqualTo(Cap + 2, "only the cap's worth of stale files is held while the walk runs");
    }

    // ==== P2 round 2, decision C (R2-4): ties at the cap break by path ===============================

    /// <summary>
    /// R2-4: 1,500 stale files with one identical Modified, cap 1,000 (production). Ties break by
    /// Path, ordinal case-insensitive ascending: exactly the first 1,000 paths in that order come
    /// back, in that order, whatever order the walk handed them out - the same on two runs with two
    /// different shuffles. The names alternate f/F so ordinal and ordinal-ignore-case disagree
    /// (ordinal puts every 'F' first); today the survivors are whichever 1,000 came first.
    /// </summary>
    [Fact]
    public async Task GetStaleAsync_breaks_ties_at_the_cap_by_path_ignoring_case_and_is_repeatable()
    {
        var when = DateTime.UtcNow.AddDays(-500);
        var hits = Enumerable.Range(0, 1500)
            .Select(i => new FileSearchHit($@"C:\stale\{(i % 2 == 0 ? "f" : "F")}{i:D5}.bin", 1, when))
            .ToArray();
        var expected = hits.Select(h => h.Path).Order(StringComparer.OrdinalIgnoreCase).Take(1000).ToArray();
        expected.Should().NotEqual(hits.Select(h => h.Path).Order(StringComparer.Ordinal).Take(1000),
            "precondition: the set tells ordinal from ordinal-ignore-case");

        async Task<string[]> Run(int seed)
        {
            var shuffled = hits.ToArray();
            new Random(seed).Shuffle(shuffled);
            var result = await Make(Streaming(shuffled)).GetStaleAsync(@"C:\", 365);
            return result.Select(e => e.Path).ToArray();
        }

        var first = await Run(1);
        var second = await Run(2);

        first.Should().Equal(expected, "the earliest 1,000 paths, ordinal ignoring case, in (Modified, Path) order");
        second.Should().Equal(first, "the same files in the same order on another run");
    }

    /// <summary>
    /// R2-4, the family with the cap lowered to 5: ties both inside the kept set and straddling the
    /// cap. Output is (Modified, Path ignoring case): the two oldest tie (a, B: ignore-case order,
    /// where ordinal would put B first), then c, then the boundary instant keeps D and e of
    /// D/e/f/G (ordinal would keep D and G). Fed forwards and backwards: the same result.
    /// </summary>
    [Fact]
    public async Task GetStaleAsync_orders_ties_by_path_inside_the_result_and_at_the_cap()
    {
        var now = DateTime.UtcNow;
        var t1 = now.AddDays(-900);
        var t2 = now.AddDays(-800);
        var t3 = now.AddDays(-700);
        FileSearchHit[] hits =
        [
            new(@"C:\s\G.bin", 1, t3), new(@"C:\s\B.bin", 1, t1), new(@"C:\s\fresh.bin", 1, now.AddDays(-1)),
            new(@"C:\s\e.bin", 1, t3), new(@"C:\s\c.bin", 1, t2), new(@"C:\s\f.bin", 1, t3),
            new(@"C:\s\a.bin", 1, t1), new(@"C:\s\D.bin", 1, t3),
        ];
        string[] expected = [@"C:\s\a.bin", @"C:\s\B.bin", @"C:\s\c.bin", @"C:\s\D.bin", @"C:\s\e.bin"];

        foreach (var order in new[] { hits, Enumerable.Reverse(hits).ToArray() })
        {
            var svc = Make(Streaming(order));
            using var _ = DiskServiceSeams.MaxStaleEntries(svc, 5);

            var result = await svc.GetStaleAsync(@"C:\", 365);

            result.Select(e => e.Path).Should().Equal(expected, "ties break by path, ordinal ignoring case, inside the result and at the cap");
        }
    }

    /// <summary>
    /// GREEN C3 (defect, low severity): R2-4's promise is "the same files in the same order whatever
    /// order the walk met them in". Two paths that differ only in case (a case-sensitive directory -
    /// <c>fsutil file setCaseSensitiveInfo</c>, WSL - holds both <c>a.bin</c> and <c>A.bin</c>) with
    /// the same Modified compare EQUAL under OrdinalIgnoreCase, so the heap keeps whichever came
    /// first and the stable sort keeps the walk's order. The total order needs one more key after
    /// the case-insensitive one (ordinal), so the result does not depend on the walk.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task GetStaleAsync_orders_paths_that_differ_only_in_case_the_same_whatever_the_walk_order(int cap)
    {
        var when = DateTime.UtcNow.AddDays(-500);
        FileSearchHit[] hits = [new(@"C:\cs\a.bin", 1, when), new(@"C:\cs\A.bin", 2, when)];

        async Task<string[]> Run(FileSearchHit[] order)
        {
            var svc = Make(Streaming(order));
            using var _ = DiskServiceSeams.MaxStaleEntries(svc, cap);
            return (await svc.GetStaleAsync(@"C:\", 365)).Select(e => e.Path).ToArray();
        }

        var forwards = await Run(hits);
        var backwards = await Run(Enumerable.Reverse(hits).ToArray());

        forwards.Should().HaveCount(Math.Min(cap, 2));
        backwards.Should().Equal(forwards, "the walk order must not decide which of two case-variant paths survives the cap, or their order");
    }

    [Fact]
    public async Task GetReclaimableAsync_parses_powershell_json()
    {
        var ps = new Mock<IPowerShellService>();
        ps.Setup(p => p.RunAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync(Ok("""{"TempBytes":100,"InetCacheBytes":200,"RecycleBinBytes":300,"TotalBytes":600}"""));

        var result = await Make(ps: ps).GetReclaimableAsync();

        result.TempBytes.Should().Be(100);
        result.TotalBytes.Should().Be(600);
    }

    [Fact]
    public async Task GetReclaimableAsync_throws_on_empty_output()
    {
        var ps = new Mock<IPowerShellService>();
        ps.Setup(p => p.RunAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync(Ok(""));

        var act = () => Make(ps: ps).GetReclaimableAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no output*");
    }
}

/// <summary>
/// P2 review F1: the test seam <c>DiskService.MaxStaleEntries</c> (internal, settable, default
/// 1,000), reached by reflection so the suite compiles before the implementer adds it. A static
/// seam is put back when the scope ends; an instance one needs no restore.
/// </summary>
internal static class DiskServiceSeams
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static (Func<object?, object?> Get, Action<object?, object?> Set, bool Static) Seam()
    {
        var property = typeof(DiskService).GetProperty("MaxStaleEntries", Any);
        if (property is { CanWrite: true })
            return (property.GetValue, property.SetValue, property.SetMethod!.IsStatic);
        var field = typeof(DiskService).GetField("MaxStaleEntries", Any)
            ?? typeof(DiskService).GetFields(Any).FirstOrDefault(f => f.Name.Contains("<MaxStaleEntries>", StringComparison.Ordinal));
        field.Should().NotBeNull("F1: DiskService.MaxStaleEntries (internal, settable, default 1000) is the seam that lowers the stale cap");
        return (field!.GetValue, field.SetValue, field.IsStatic);
    }

    public static int GetMaxStaleEntries(DiskService svc)
    {
        var (get, _, isStatic) = Seam();
        return (int)get(isStatic ? null : svc)!;
    }

    public static IDisposable MaxStaleEntries(DiskService svc, int cap)
    {
        var (get, set, isStatic) = Seam();
        var target = isStatic ? null : svc;
        var before = get(target);
        set(target, cap);
        return new Restore(() => { if (isStatic) set(null, before); });
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
