using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using Moq;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P2 step 1 (WMCP-09): <c>disk_inspect</c>'s file reports through the real
/// <see cref="FileSystemService"/> walk. The plan lists these rows as
/// <c>DiskServiceTests.Usage_completes_over_an_inaccessible_folder</c> and
/// <c>DiskServiceTests.Usage_totals_ignore_search_bounds</c>; they live here because
/// <c>DiskServiceTests</c> is a mocked, <c>Category=Unit</c> class (the
/// <c>FullyQualifiedName~DiskService</c> step filter still selects them). The mocked half - the
/// reports stream through EnumerateAsync and never call SearchAsync - is in DiskServiceTests.
/// </summary>
[Trait("Category", "Integration")]
public class DiskServiceUsageIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wmcp-disk-" + Guid.NewGuid().ToString("N"));
    private readonly List<(DirectoryInfo Dir, FileSystemAccessRule Rule)> _denied = [];

    public DiskServiceUsageIntegrationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var (dir, rule) in _denied)
        {
            try
            {
                var security = dir.GetAccessControl();
                security.RemoveAccessRuleSpecific(rule);
                dir.SetAccessControl(security);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // best effort: the test's own finally restored it first
            }
        }
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private string File_(string relative, int length)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    private static DiskService Disk(IFileSystemService fs) => new(fs, new Mock<IPowerShellService>().Object);

    /// <summary>
    /// "disk_inspect usage over a tree with an inaccessible folder completes, and its totals match
    /// the readable files." Today the AllDirectories walk throws UnauthorizedAccessException and the
    /// whole report fails.
    /// </summary>
    [Fact]
    public async Task Usage_completes_over_an_inaccessible_folder()
    {
        File_(Path.Combine("a", "one.bin"), 100);
        File_(Path.Combine("a", "two.bin"), 200);
        File_(Path.Combine("b", "three.bin"), 50);
        File_(Path.Combine("b", "denied", "hidden.bin"), 4000);
        File_("top.bin", 25);
        var denied = new DirectoryInfo(Path.Combine(_root, "b", "denied"));
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = denied.GetAccessControl();
        security.AddAccessRule(rule);
        denied.SetAccessControl(security);
        _denied.Add((denied, rule));
        try
        {
            var usage = await Disk(new FileSystemService()).GetUsageAsync(_root);

            usage.Select(e => (e.Dir, e.SizeBytes)).Should().BeEquivalentTo(new[]
            {
                (Path.Combine(_root, "a"), 300L),
                (Path.Combine(_root, "b"), 50L),
                (_root, 25L),
            }, "the readable files are totalled; the denied folder is passed over");
        }
        finally
        {
            var restore = denied.GetAccessControl();
            restore.RemoveAccessRuleSpecific(rule);
            denied.SetAccessControl(restore);
        }
    }

    /// <summary>
    /// "disk_inspect totals over a tree larger than both the candidate budget and maxResults (both
    /// lowered) are complete, because it streams through EnumerateAsync and no search bound
    /// applies." 1,500 files (over the name search's default 1,000) with the candidate budget at
    /// 100. The real service is reached through a pass-through mock whose SearchAsync refuses, so
    /// a report that still used the bounded search fails here rather than happening to be uncapped.
    /// Decision F1: stale is the one report with a bound of its own, the 1,000 oldest files, oldest
    /// first; each file gets a distinct time (f0000 oldest) so "the oldest" is a fixed set.
    /// </summary>
    [Fact]
    public async Task Usage_totals_ignore_search_bounds()
    {
        var old = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 1500; i++)
        {
            var path = File_(Path.Combine($"d{i % 3}", $"f{i:D4}.bin"), 2);
            File.SetLastWriteTimeUtc(path, old.AddMinutes(i));
        }
        var real = new FileSystemService { MaxDuplicateCandidates = 100 };
        var fs = new Mock<IFileSystemService>(MockBehavior.Strict);
        fs.Setup(f => f.EnumerateAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
          .Returns((string root, string? pattern, CancellationToken ct) => real.EnumerateAsync(root, pattern, ct));
        fs.Setup(f => f.SearchAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<DateTime?>(),
                It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
          .ThrowsAsync(new InvalidOperationException("P2: disk_inspect must stream through EnumerateAsync, not the bounded SearchAsync"));
        var disk = Disk(fs.Object);

        var usage = await disk.GetUsageAsync(_root);
        var types = await disk.GetFileTypesAsync(_root);
        var stale = await disk.GetStaleAsync(_root, olderThanDays: 365);

        usage.Select(e => (e.Dir, e.SizeBytes)).Should().BeEquivalentTo(new[]
        {
            (Path.Combine(_root, "d0"), 1000L), (Path.Combine(_root, "d1"), 1000L), (Path.Combine(_root, "d2"), 1000L),
        });
        types.Should().ContainSingle().Which.Should().BeEquivalentTo(new FileTypeEntry(".bin", 1500, 3000, DiskService.FormatBytes(3000)));
        stale.Should().HaveCount(1000, "F1: stale returns the 1,000 oldest, while usage and file_types still total all 1,500");
        stale.Select(e => e.Path).Should().Equal(
            Enumerable.Range(0, 1000).Select(i => Path.Combine(_root, $"d{i % 3}", $"f{i:D4}.bin")),
            "the oldest 1,000 (f0000..f0999), oldest first");
        stale.Select(e => e.Modified).Should().BeInAscendingOrder();
        stale[0].Modified.Should().Be(old);
        stale[^1].Modified.Should().Be(old.AddMinutes(999));
    }

    /// <summary>
    /// P2 implementation note 2: cloud-only files are skipped by EnumerateAsync, "so disk_inspect no
    /// longer counts online-only files" - in usage, file types and stale alike, through the real walk.
    /// (Offline is one of the not-on-disk bits and can be set on an ordinary temp file.)
    /// </summary>
    [Fact]
    public async Task The_file_reports_do_not_count_cloud_only_files()
    {
        var old = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var local = File_(Path.Combine("a", "local.bin"), 100);
        var cloud = File_(Path.Combine("a", "cloud.dat"), 7000);
        File.SetLastWriteTimeUtc(local, old);
        File.SetLastWriteTimeUtc(cloud, old);
        File.SetAttributes(cloud, FileAttributes.Offline | FileAttributes.Archive);
        try
        {
            var disk = Disk(new FileSystemService());

            var usage = await disk.GetUsageAsync(_root);
            var types = await disk.GetFileTypesAsync(_root);
            var stale = await disk.GetStaleAsync(_root, olderThanDays: 365);

            usage.Select(e => (e.Dir, e.SizeBytes)).Should().Equal([(Path.Combine(_root, "a"), 100L)]);
            types.Select(e => e.Extension).Should().Equal([".bin"], "the cloud-only .dat file is not counted");
            stale.Select(e => e.Path).Should().Equal([local]);
        }
        finally
        {
            File.SetAttributes(cloud, FileAttributes.Normal);
        }
    }

    // ==== P2 review F1: stale through the real walk ===================================================

    /// <summary>
    /// F1 through the real <see cref="FileSystemService"/> walk: 12 stale files with distinct write
    /// times (written in an order unrelated to their age) and two fresh ones; with the cap lowered to
    /// 5 exactly the 5 oldest come back, oldest first, with their sizes.
    /// </summary>
    [Fact]
    public async Task Stale_returns_the_oldest_files_through_the_real_walk()
    {
        var oldest = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var order = new[] { 7, 2, 11, 0, 9, 4, 1, 10, 5, 3, 8, 6 };   // file i is i days newer than the oldest
        var byAge = new string[12];
        foreach (var i in order)
        {
            var path = File_(Path.Combine($"d{i % 3}", $"s{i:D2}.bin"), i + 1);
            File.SetLastWriteTimeUtc(path, oldest.AddDays(i));
            byAge[i] = path;
        }
        File_(Path.Combine("d0", "fresh1.bin"), 1);
        File_("fresh2.bin", 1);
        var disk = Disk(new FileSystemService());
        using var _ = DiskServiceSeams.MaxStaleEntries(disk, 5);

        var stale = await disk.GetStaleAsync(_root, olderThanDays: 365);

        stale.Select(e => e.Path).Should().Equal(byAge.Take(5), "the 5 oldest stale files, oldest first");
        stale.Select(e => e.SizeBytes).Should().Equal([1L, 2L, 3L, 4L, 5L]);
        stale.Select(e => e.Modified).Should().Equal(Enumerable.Range(0, 5).Select(d => oldest.AddDays(d)));
    }

    // ==== P2 review F3: a root the walk cannot open ===================================================

    /// <summary>
    /// F3: disk_inspect over a root the walk cannot open (ListDirectory denied on the root itself)
    /// throws the runtime's UnauthorizedAccessException naming it - in usage, file_types and stale -
    /// never a NullReferenceException and never an empty report that reads as "nothing here".
    /// </summary>
    [Theory]
    [InlineData("usage")]
    [InlineData("file_types")]
    [InlineData("stale")]
    public async Task A_root_that_cannot_be_opened_fails_the_report_with_unauthorized_access(string mode)
    {
        var old = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(File_(Path.Combine("a", "one.bin"), 100), old);
        File.SetLastWriteTimeUtc(File_("top.bin", 25), old);
        var root = new DirectoryInfo(_root);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = root.GetAccessControl();
        security.AddAccessRule(rule);
        root.SetAccessControl(security);
        _denied.Add((root, rule));
        try
        {
            var disk = Disk(new FileSystemService());
            Func<Task> act = mode switch
            {
                "usage" => () => disk.GetUsageAsync(_root),
                "file_types" => () => disk.GetFileTypesAsync(_root),
                _ => () => disk.GetStaleAsync(_root, olderThanDays: 365),
            };

            (await act.Should().ThrowAsync<UnauthorizedAccessException>()).Which.Message.Should().Contain(_root);
        }
        finally
        {
            var restore = root.GetAccessControl();
            restore.RemoveAccessRuleSpecific(rule);
            root.SetAccessControl(restore);
        }
    }
}
