using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P2 step 1 (WMCP-09, docs/plans/P2-file-search-and-edit.md): the name search and the duplicate
/// search walk any tree to the end. Inaccessible folders, links and cloud-only files are skipped and
/// counted, never fatal; results are bounded and the bound is visible; cancellation is honoured in
/// the walk and in the hashing. Real files in one fresh temp directory; denied ACLs and junctions
/// are undone in <see cref="Dispose"/> before the tree is removed.
/// <para>
/// Seams used (all on <see cref="FileSystemService"/>): <see cref="FileSystemService.StageHook"/> at
/// <c>Stage.SearchEntry</c> (the shared walk, every entry, both modes and EnumerateAsync),
/// <c>Stage.DuplicateCandidate</c> (a candidate was added), <c>Stage.HashFile</c> (a candidate is
/// about to be hashed); <see cref="FileSystemService.MaxDuplicateCandidates"/> and
/// <see cref="FileSystemService.MaxDuplicateHashBytes"/> lowered per test.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public class FileSystemServiceSearchTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "wmcp-search-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly List<(DirectoryInfo Dir, FileSystemAccessRule Rule)> _denied = [];

    public FileSystemServiceSearchTests()
    {
        _root = Path.Combine(_tmp, "root");
        Directory.CreateDirectory(_root);
    }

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
                // best effort: the restore in the test's own finally ran first
            }
        }
        try
        {
            RemoveLinks(_tmp);
            ClearAttributes(_tmp);
            Directory.Delete(_tmp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort: Dispose must not throw
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>Removes every directory link as a link, never descending into one.</summary>
    private static void RemoveLinks(string dir)
    {
        foreach (var sub in new DirectoryInfo(dir).EnumerateDirectories())
        {
            if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) sub.Delete();
            else RemoveLinks(sub.FullName);
        }
    }

    /// <summary>The Offline bit a cloud-only row sets is cleared again before the delete.</summary>
    private static void ClearAttributes(string dir)
    {
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if ((file.Attributes & (FileAttributes.Offline | FileAttributes.ReadOnly)) != 0)
                file.Attributes = FileAttributes.Normal;
        }
    }

    private static FileSystemService Svc() => new();

    private string File_(string relative, byte[] bytes)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string File_(string relative, int length, byte fill = (byte)'x') =>
        File_(relative, Enumerable.Repeat(fill, length).ToArray());

    /// <summary>Denies the current user ListDirectory on <paramref name="dir"/>; restored in Dispose (and by the caller's finally).</summary>
    private FileSystemAccessRule Deny(string dir)
    {
        var info = new DirectoryInfo(dir);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        _denied.Add((info, rule));
        return rule;
    }

    private static void Allow(string dir, FileSystemAccessRule rule)
    {
        var info = new DirectoryInfo(dir);
        var security = info.GetAccessControl();
        security.RemoveAccessRuleSpecific(rule);
        info.SetAccessControl(security);
    }

    /// <summary><paramref name="count"/> files of one byte, spread over ten folders.</summary>
    private void ManyFiles(int count, string extension = ".txt")
    {
        for (int i = 0; i < count; i++)
            File_(Path.Combine($"d{i % 10}", $"f{i:D5}{extension}"), 1);
    }

    // ==== the walk finishes ==========================================================================

    /// <summary>
    /// P2 step 1: "Inaccessible folders ... are skipped and counted, never fatal." Today the
    /// AllDirectories enumeration throws UnauthorizedAccessException at the denied folder and the
    /// whole search fails.
    /// </summary>
    [Fact]
    public async Task Inaccessible_folder_is_skipped_and_counted()
    {
        var open1 = File_("open1.txt", 3);
        var open2 = File_(Path.Combine("sub", "open2.txt"), 3);
        var denied = Path.Combine(_root, "denied");
        File_(Path.Combine("denied", "inside.txt"), 3);
        var rule = Deny(denied);
        try
        {
            var result = await Svc().SearchAsync(_root, "*.txt", null, null, false, 1000);

            result.Hits.Select(h => h.Path).Should().BeEquivalentTo([open1, open2]);
            result.Skipped.Inaccessible.Should().BeGreaterThanOrEqualTo(1, "the denied folder is counted, not silently dropped");
            result.Truncated.Should().BeFalse();
        }
        finally
        {
            Allow(denied, rule);
        }
    }

    /// <summary>
    /// P2-X1: a junction loop under the old AllDirectories walk throws PathTooLongException after
    /// ~300 ms. The shared walk's ShouldRecursePredicate refuses directory links and counts them.
    /// </summary>
    [JunctionFact]
    public async Task Junction_loop_is_not_followed()
    {
        var inside = File_("inside.txt", 3);
        JunctionFactAttribute.TryCreateJunction(Path.Combine(_root, "loop"), _root, out var error).Should().BeTrue(error);

        var result = await Svc().SearchAsync(_root, "*", null, null, false, 1000).WaitAsync(TimeSpan.FromSeconds(30));

        result.Hits.Select(h => h.Path).Should().Equal([inside], "the file is found once, not once per trip round the loop");
        result.Skipped.Links.Should().Be(1);
    }

    /// <summary>
    /// P2 step 1: "A file that vanishes or throws IOException mid-walk is counted under
    /// inaccessible, not thrown." Three identical files form one size group; the walk's
    /// SearchEntry hook deletes the middle one as the walk reaches it, so the hash of that
    /// candidate cannot open it. The other two are still a duplicate pair.
    /// </summary>
    [Fact]
    public async Task File_vanishing_mid_walk_is_counted()
    {
        var a = File_("a.bin", 64);
        var b = File_("b.bin", 64);
        var c = File_("c.bin", 64);
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage == FileSystemService.Stage.SearchEntry && arg == b && File.Exists(b)) File.Delete(b);
            },
        };

        var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 1000);

        File.Exists(b).Should().BeFalse("the hook ran: the scenario has to be real");
        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, c]);
        result.Skipped.Inaccessible.Should().Be(1, "the vanished candidate is counted where the caller can see it");
    }

    /// <summary>
    /// The same vanishing file in a name search. The contract (P2 review, lying test 2): the name
    /// search does not stat or open what the walk lists, so a file that vanishes after the walk has
    /// read its directory entry may still be listed, and it is not counted anywhere. What is
    /// required is that the search does not throw and the files still there are listed. Unlike the
    /// duplicate search (<see cref="File_vanishing_mid_walk_is_counted"/>), nothing here says the
    /// vanished file is counted.
    /// </summary>
    [Fact]
    public async Task File_vanishing_mid_walk_does_not_fail_a_name_search_and_may_still_be_listed()
    {
        var a = File_("a.txt", 4);
        var b = File_("b.txt", 4);
        var c = File_("c.txt", 4);
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage == FileSystemService.Stage.SearchEntry && arg == b && File.Exists(b)) File.Delete(b);
            },
        };

        var act = () => svc.SearchAsync(_root, "*.txt", null, null, false, 1000);

        var result = (await act.Should().NotThrowAsync("a file vanishing mid-walk never fails the name search")).Subject;
        File.Exists(b).Should().BeFalse("the hook ran: the SearchEntry stage is called by the name search's walk too");
        result.Hits.Select(h => h.Path).Should().Contain([a, c], "the files still there are listed; b may or may not be (the name search does not stat)");
    }

    // ==== bounded and visibly truncated ==============================================================

    /// <summary>
    /// P2 step 1 / decision 1: hits stop at maxResults and truncated says so. Exactly maxResults
    /// matching files is NOT truncated (nothing was left behind) - the convention
    /// <c>file_manage list</c> already follows.
    /// </summary>
    [Theory]
    [InlineData(1500, 1000, true)]
    [InlineData(999, 999, false)]
    [InlineData(1000, 1000, false)]
    public async Task Results_are_capped_and_truncation_is_visible(int files, int expectedHits, bool truncated)
    {
        ManyFiles(files);

        var result = await Svc().SearchAsync(_root, "*.txt", null, null, false, 1000);

        result.Hits.Should().HaveCount(expectedHits);
        result.Truncated.Should().Be(truncated);
        result.MaxResults.Should().Be(1000);
        result.Hits.Select(h => h.Path).Should().OnlyHaveUniqueItems();
        if (truncated)
            result.Incomplete.Should().BeEquivalentTo(new { Reason = "maxResults" }, "name mode uses only \"maxResults\"");
        else
            result.Incomplete.Should().BeNull("incomplete is omitted when the pass was complete");
    }

    // ==== cancellation ===============================================================================

    /// <summary>"Cancellation mid-walk throws OperationCanceledException within 200 ms."</summary>
    [Fact]
    public async Task Cancellation_stops_the_walk()
    {
        ManyFiles(2000);
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        TimeSpan? cancelledAt = null;
        int seen = 0, seenAfterCancel = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.SearchEntry) return;
                if (cts.IsCancellationRequested) seenAfterCancel++;
                if (++seen == 100)
                {
                    cancelledAt = clock.Elapsed;
                    cts.Cancel();
                }
            },
        };

        var act = () => svc.SearchAsync(_root, "*.txt", null, null, false, 10_000, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        cancelledAt.Should().NotBeNull("the name search's walk calls the SearchEntry stage for every entry");
        (clock.Elapsed - cancelledAt!.Value).Should().BeLessThan(TimeSpan.FromMilliseconds(200));
        seenAfterCancel.Should().BeLessThanOrEqualTo(1, "the walk stops at the next entry once the token is cancelled");
    }

    /// <summary>
    /// "Cancellation during the hash of a 512 MiB sparse file stops within 500 ms." Two equal-size
    /// sparse files form a size group; the token is cancelled 50 ms after the first HashFile stage,
    /// which is well inside the hash of 512 MiB.
    /// </summary>
    [Fact]
    public async Task Cancellation_stops_hashing()
    {
        const long Size = 512L * 1024 * 1024;
        Sparse(Path.Combine(_root, "big1.bin"), Size);
        Sparse(Path.Combine(_root, "big2.bin"), Size);
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        TimeSpan? cancelledAt = null;
        var hashing = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                // The instant is taken BEFORE Cancel: a Register callback runs after the token is
                // already cancelled, so the search could throw and the assertion below read it unset.
                if (stage == FileSystemService.Stage.HashFile && Interlocked.Increment(ref hashing) == 1)
                    Task.Delay(50).ContinueWith(t => { cancelledAt = clock.Elapsed; cts.Cancel(); }, TaskScheduler.Default);
            },
        };

        var act = () => svc.SearchAsync(_root, "*.bin", null, null, true, 1000, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        cancelledAt.Should().NotBeNull("the token was cancelled while a candidate was being hashed");
        (clock.Elapsed - cancelledAt!.Value).Should().BeLessThan(TimeSpan.FromMilliseconds(500),
            "the hash reads the token as it goes (SHA256.HashDataAsync(stream, ct)), not only between files");
    }

    /// <summary>"Cancellation during duplicate enumeration (before any hashing) throws within 200 ms."</summary>
    [Fact]
    public async Task Cancellation_stops_duplicate_enumeration()
    {
        ManyFiles(2000);
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        TimeSpan? cancelledAt = null;
        int seen = 0, hashed = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.HashFile) hashed++;
                if (stage != FileSystemService.Stage.SearchEntry || ++seen != 100) return;
                cancelledAt = clock.Elapsed;
                cts.Cancel();
            },
        };

        var act = () => svc.SearchAsync(_root, "*.txt", null, null, true, 1000, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        cancelledAt.Should().NotBeNull("the duplicate search's walk calls the SearchEntry stage for every entry");
        (clock.Elapsed - cancelledAt!.Value).Should().BeLessThan(TimeSpan.FromMilliseconds(200));
        hashed.Should().Be(0, "the cancel came during enumeration, before any hashing");
    }

    // ==== cloud-only files ===========================================================================

    /// <summary>
    /// P2-X2: a cloud-only file is never opened (opening one makes the sync provider download it).
    /// Offline is one of the NotOnDisk bits and, unlike RecallOnDataAccess, can be set on an
    /// ordinary temp file - so the walk sees a real "not on disk" entry with no cloud provider
    /// involved. Three identical files; the offline one is never handed to the hasher.
    /// </summary>
    [Fact]
    public async Task Cloud_only_files_are_not_hashed()
    {
        var a = File_("a.bin", 64);
        var b = File_("b.bin", 64);
        var cloud = File_("cloud.bin", 64);
        File.SetAttributes(cloud, FileAttributes.Offline | FileAttributes.Archive);
        var hashed = new List<string>();
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) => { if (stage == FileSystemService.Stage.HashFile) lock (hashed) hashed.Add(arg); },
        };

        var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 1000);

        hashed.Should().BeEquivalentTo([a, b], "the HashFile stage is reached for each candidate that is hashed, and never for a cloud-only one");
        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, b]);
        result.Skipped.CloudOnly.Should().Be(1);
    }

    /// <summary>
    /// The plan's walk applies the NotOnDisk skip in both modes: a name search does not list a
    /// cloud-only file, and counts it.
    /// </summary>
    [Fact]
    public async Task A_cloud_only_file_is_counted_not_listed_by_a_name_search()
    {
        var plain = File_("plain.txt", 4);
        var cloud = File_("cloud.txt", 4);
        File.SetAttributes(cloud, FileAttributes.Offline | FileAttributes.Archive);

        var result = await Svc().SearchAsync(_root, "*.txt", null, null, false, 1000);

        result.Hits.Select(h => h.Path).Should().Equal([plain]);
        result.Skipped.CloudOnly.Should().Be(1);
    }

    /// <summary>A file symlink is not followed: counted under links, like the content search's.</summary>
    [FileSymlinkFact]
    public async Task A_file_symlink_is_counted_under_links()
    {
        var outside = Path.Combine(_tmp, "outside");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "target.txt");
        File.WriteAllText(target, "x");
        File.CreateSymbolicLink(Path.Combine(_root, "link.txt"), target);
        var real = File_("real.txt", 1);

        var result = await Svc().SearchAsync(_root, "*.txt", null, null, false, 1000);

        result.Hits.Select(h => h.Path).Should().Equal([real]);
        result.Skipped.Links.Should().Be(1);
    }

    // ==== P2-B: the duplicate search's three budgets =================================================

    /// <summary>2,000 files of distinct sizes, then one identical pair whose names sort last (written last).</summary>
    private (string A, string B) DistinctSizesThenAPair()
    {
        for (int i = 0; i < 2000; i++)
            File_(Path.Combine("bulk", $"f{i:D4}.bin"), i + 1);
        var a = File_(Path.Combine("zz", "pair-a.bin"), 5000, (byte)'p');
        var b = File_(Path.Combine("zz", "pair-b.bin"), 5000, (byte)'p');
        return (a, b);
    }

    /// <summary>
    /// P2-B: "a duplicate pair found near the end of a walk is never lost to an earlier cap on
    /// candidates" - maxResults applies to the groups returned, never to candidates.
    /// </summary>
    [Fact]
    public async Task Duplicate_found_late_in_the_walk_is_returned()
    {
        var (a, b) = DistinctSizesThenAPair();

        var result = await Svc().SearchAsync(_root, "*.bin", null, null, true, 2);

        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, b]);
        result.Truncated.Should().BeFalse();
        result.Incomplete.Should().BeNull();
        result.MaxResults.Should().Be(2);
    }

    /// <summary>
    /// P2-B budget 1: with the candidate budget lowered to 1,000 the walk stops, says so, and never
    /// holds more than the budget (Stage.DuplicateCandidate is called once per candidate added).
    /// </summary>
    [Fact]
    public async Task Candidate_budget_stops_the_walk_and_says_so()
    {
        DistinctSizesThenAPair();
        var added = 0;
        var svc = new FileSystemService
        {
            MaxDuplicateCandidates = 1000,
            StageHook = (stage, _) => { if (stage == FileSystemService.Stage.DuplicateCandidate) Interlocked.Increment(ref added); },
        };

        var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 2);

        result.Truncated.Should().BeTrue();
        result.Incomplete.Should().NotBeNull();
        result.Incomplete!.Reason.Should().Be("candidateBudget");
        result.Incomplete.CandidatesExamined.Should().Be(1000);
        added.Should().Be(1000, "the candidate list never grows past the budget");
        result.Hits.Should().BeEmpty("the pair at the end of the walk was never reached, and no false group is reported");
    }

    /// <summary>
    /// P2-B budget 2: hashing stops at the byte budget (lowered to 1 MiB) and says how far it got.
    /// No group is reported from a partial hash: neither 2 MiB pair can be fully hashed.
    /// </summary>
    [Fact]
    public async Task Hash_budget_stops_hashing_and_says_so()
    {
        const int TwoMiB = 2 * 1024 * 1024;
        const long Budget = 1024 * 1024;
        const long OneBuffer = 128 * 1024;   // tolerance: the read that crosses the budget
        File_("a1.bin", TwoMiB, (byte)'a');
        File_("a2.bin", TwoMiB, (byte)'a');
        File_("b1.bin", TwoMiB + 1, (byte)'b');
        File_("b2.bin", TwoMiB + 1, (byte)'b');
        var svc = new FileSystemService { MaxDuplicateHashBytes = Budget };

        var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 1000);

        result.Truncated.Should().BeTrue();
        result.Incomplete.Should().NotBeNull();
        result.Incomplete!.Reason.Should().Be("hashBudget");
        result.Incomplete.BytesHashed.Should().BeLessThanOrEqualTo(Budget + OneBuffer);
        result.Incomplete.CandidatesExamined.Should().Be(4);
        result.Hits.Should().BeEmpty("a group is only reported once every member is fully hashed");
    }

    /// <summary>P2-B budget 3: maxResults returns whole groups, in walk order, and says so.</summary>
    [Fact]
    public async Task Max_results_returns_whole_groups()
    {
        var g1 = new[] { File_("g1a.bin", 100, (byte)'1'), File_("g1b.bin", 100, (byte)'1') };
        var g2 = new[] { File_("g2a.bin", 200, (byte)'2'), File_("g2b.bin", 200, (byte)'2') };
        File_("g3a.bin", 300, (byte)'3');
        File_("g3b.bin", 300, (byte)'3');

        var result = await Svc().SearchAsync(_root, "*.bin", null, null, true, 5);

        result.Hits.Select(h => h.Path).Should().BeEquivalentTo(g1.Concat(g2), "two whole groups fit in 5; a third would make 6");
        result.Truncated.Should().BeTrue();
        result.Incomplete.Should().NotBeNull();
        result.Incomplete!.Reason.Should().Be("maxResults");
        result.Incomplete.CandidatesExamined.Should().Be(6, "the walk itself was complete");
    }

    /// <summary>The other side of the same bound: every group fits, so the pass is complete.</summary>
    [Fact]
    public async Task Max_results_that_fits_every_group_is_complete()
    {
        File_("g1a.bin", 100, (byte)'1');
        File_("g1b.bin", 100, (byte)'1');
        File_("g2a.bin", 200, (byte)'2');
        File_("g2b.bin", 200, (byte)'2');

        var result = await Svc().SearchAsync(_root, "*.bin", null, null, true, 4);

        result.Hits.Should().HaveCount(4);
        result.Truncated.Should().BeFalse();
        result.Incomplete.Should().BeNull();
    }

    // ==== step 2: the service pins the cutoff's kind =================================================

    /// <summary>
    /// P2 step 2: "The service asserts that kind: ArgumentException if not Utc, which pins the
    /// contract for future callers." Both search modes.
    /// </summary>
    [Theory]
    [InlineData(DateTimeKind.Local, false)]
    [InlineData(DateTimeKind.Unspecified, false)]
    [InlineData(DateTimeKind.Local, true)]
    [InlineData(DateTimeKind.Unspecified, true)]
    public async Task A_cutoff_that_is_not_utc_is_refused(DateTimeKind kind, bool content)
    {
        File_("a.txt", 4);
        var cutoff = new DateTime(2026, 12, 1, 15, 0, 0, kind);

        Func<Task> act = content
            ? () => Svc().SearchContentAsync(new ContentSearchRequest(_root, "x", ModifiedSince: cutoff))
            : () => Svc().SearchAsync(_root, "*", null, cutoff, false, 1000);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().MatchRegex("(?i)utc");
    }

    /// <summary>
    /// "Both search modes compare LastWriteTimeUtc &gt;= cutoff, inclusive" - at the service, to
    /// the tick. (The tool-level row is FileToolsTimeIntegrationTests.Cutoff_is_inclusive_in_both_modes.)
    /// </summary>
    [Fact]
    public async Task The_cutoff_is_inclusive_to_the_tick_in_both_modes()
    {
        var cutoff = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        var at = File_("at.txt", "needle\n"u8.ToArray());
        var before = File_("before.txt", "needle\n"u8.ToArray());
        File.SetLastWriteTimeUtc(at, cutoff);
        File.SetLastWriteTimeUtc(before, cutoff.AddTicks(-1));

        var names = await Svc().SearchAsync(_root, "*.txt", null, cutoff, false, 1000);
        var lines = await Svc().SearchContentAsync(new ContentSearchRequest(_root, "needle", ModifiedSince: cutoff));

        names.Hits.Select(h => h.Path).Should().Equal([at]);
        lines.Matches.Select(m => m.Path).Should().Equal([at]);
    }

    // ==== the root ===================================================================================

    /// <summary>A missing root is an IOException naming it, not an empty result (today's behaviour, kept).</summary>
    [Fact]
    public async Task A_root_that_does_not_exist_is_refused_naming_it()
    {
        var missing = Path.Combine(_tmp, "no-such-root");

        var act = () => Svc().SearchAsync(missing, "*", null, null, false, 1000);

        (await act.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain(missing);
    }

    // ==== EnumerateAsync: the same walk, streamed, unbounded =========================================

    private static async Task<List<FileSearchHit>> Drain(IAsyncEnumerable<FileSearchHit> stream)
    {
        var all = new List<FileSearchHit>();
        await foreach (var hit in stream) all.Add(hit);
        return all;
    }

    /// <summary>P2: "EnumerateAsync ... uses the same walk": a denied folder is passed over, not fatal.</summary>
    [Fact]
    public async Task EnumerateAsync_yields_every_readable_file_past_an_inaccessible_folder()
    {
        var a = File_("a.bin", 10);
        var b = File_(Path.Combine("sub", "b.bin"), 20);
        var denied = Path.Combine(_root, "denied");
        File_(Path.Combine("denied", "c.bin"), 30);
        var rule = Deny(denied);
        try
        {
            var all = await Drain(Svc().EnumerateAsync(_root, "*"));

            all.Select(h => (h.Path, h.Size)).Should().BeEquivalentTo([(a, 10L), (b, 20L)]);
        }
        finally
        {
            Allow(denied, rule);
        }
    }

    /// <summary>The streamed walk refuses a junction loop as the bounded one does.</summary>
    [JunctionFact]
    public async Task EnumerateAsync_does_not_follow_a_junction_loop()
    {
        var inside = File_("inside.bin", 5);
        JunctionFactAttribute.TryCreateJunction(Path.Combine(_root, "loop"), _root, out var error).Should().BeTrue(error);

        var all = await Drain(Svc().EnumerateAsync(_root, "*")).WaitAsync(TimeSpan.FromSeconds(30));

        all.Select(h => h.Path).Should().Equal([inside]);
    }

    /// <summary>"DiskService must not be capped": neither maxResults nor the candidate budget applies to the stream.</summary>
    [Fact]
    public async Task EnumerateAsync_is_not_bounded_by_the_search_caps()
    {
        ManyFiles(1500, ".bin");
        var svc = new FileSystemService { MaxDuplicateCandidates = 100 };

        var all = await Drain(svc.EnumerateAsync(_root, "*"));

        all.Should().HaveCount(1500);
    }

    [Fact]
    public async Task EnumerateAsync_observes_cancellation_mid_walk()
    {
        ManyFiles(500);
        using var cts = new CancellationTokenSource();
        var seen = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) => { if (stage == FileSystemService.Stage.SearchEntry && ++seen == 20) cts.Cancel(); },
        };

        var act = () => Drain(svc.EnumerateAsync(_root, "*", cts.Token));

        await act.Should().ThrowAsync<OperationCanceledException>();
        seen.Should().BeLessThan(500, "the walk stopped once the token was cancelled");
    }

    // ==== P2 GREEN: the service's own argument rules, the pattern split, the stream's tokens =======

    /// <summary>P2 implementation note 10: the service refuses maxResults below 1, naming it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task The_service_refuses_max_results_below_one(int maxResults)
    {
        File_("a.txt", 1);

        var act = () => Svc().SearchAsync(_root, "*.txt", null, null, false, maxResults);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("maxResults");
    }

    /// <summary>
    /// "Name mode returns incomplete:{reason:maxResults, candidatesExamined: hits.Count,
    /// bytesHashed:0} when truncated" - every field, not only the reason.
    /// </summary>
    [Fact]
    public async Task A_truncated_name_search_says_how_far_it_got()
    {
        ManyFiles(12);

        var result = await Svc().SearchAsync(_root, "*.txt", null, null, false, 5);

        result.Hits.Should().HaveCount(5);
        result.Truncated.Should().BeTrue();
        result.Incomplete.Should().Be(new SearchCoverage("maxResults", 5, 0));
    }

    /// <summary>
    /// P2 implementation note 1: a pattern with a folder is split (the folder joins root, the rest is
    /// the glob), for either separator, and the walk recurses under that folder as
    /// Directory.EnumerateFiles with AllDirectories did. A trailing separator means every file.
    /// </summary>
    [Theory]
    [InlineData(@"sub\*.txt", new[] { "sub/in.txt", "sub/deeper/deep.txt" })]
    [InlineData("sub/*.txt", new[] { "sub/in.txt", "sub/deeper/deep.txt" })]
    [InlineData(@"sub\deeper\*.txt", new[] { "sub/deeper/deep.txt" })]
    [InlineData(@"sub\", new[] { "sub/in.txt", "sub/in.log", "sub/deeper/deep.txt" })]
    public async Task A_folder_in_the_pattern_searches_under_that_folder_only(string pattern, string[] expected)
    {
        File_("top.txt", 1);
        File_(Path.Combine("sub", "in.txt"), 1);
        File_(Path.Combine("sub", "in.log"), 1);
        File_(Path.Combine("sub", "deeper", "deep.txt"), 1);
        File_(Path.Combine("other", "in.txt"), 1);

        var names = await Svc().SearchAsync(_root, pattern, null, null, false, 1000);
        var streamed = await Drain(Svc().EnumerateAsync(_root, pattern));

        var want = expected.Select(e => Path.Combine(_root, e.Replace('/', Path.DirectorySeparatorChar))).ToArray();
        names.Hits.Select(h => h.Path).Should().BeEquivalentTo(want, "the name search walks only the named folder");
        streamed.Select(h => h.Path).Should().BeEquivalentTo(want, "EnumerateAsync splits the pattern the same way");
    }

    /// <summary>No pattern (null or empty) is every file: the glob defaults to '*'.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task No_pattern_matches_every_file(string? pattern)
    {
        var a = File_("a.txt", 1);
        var b = File_(Path.Combine("s", "b.log"), 1);

        var result = await Svc().SearchAsync(_root, pattern, null, null, false, 1000);

        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, b]);
    }

    /// <summary>
    /// P2 implementation note 1: "A rooted pattern is refused with ArgumentException" - in the name
    /// search, the duplicate search and EnumerateAsync, naming 'pattern' and quoting it. A
    /// drive-relative root ('\x') is rooted too.
    /// </summary>
    [Theory]
    [InlineData(@"C:\Windows\*.dll")]
    [InlineData(@"\Windows\*.dll")]
    [InlineData("C:/Windows/*.dll")]
    public async Task A_rooted_pattern_is_refused(string pattern)
    {
        File_("a.txt", 1);

        var names = () => Svc().SearchAsync(_root, pattern, null, null, false, 1000);
        var dups = () => Svc().SearchAsync(_root, pattern, null, null, true, 1000);
        var stream = () => Svc().EnumerateAsync(_root, pattern);

        (await names.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("'pattern'").And.Contain(pattern);
        (await dups.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("pattern");
        stream.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("pattern");
    }

    /// <summary>
    /// P2 review F7 - REVERSES the P2 GREEN row (G10, implementation note 1) that expected "a folder
    /// in the pattern that does not exist yields no files instead of throwing". A missing folder in
    /// the pattern is a <see cref="DirectoryNotFoundException"/> naming that folder, as
    /// Directory.EnumerateFiles threw before P2 - in the name search, the duplicate search and
    /// EnumerateAsync (at the call or at the first read). An empty result would read as "no such
    /// files" when the caller mistyped the folder. The nested row has an existing parent.
    /// </summary>
    [Theory]
    [InlineData("names", "no-such-folder")]
    [InlineData("duplicates", "no-such-folder")]
    [InlineData("enumerate", "no-such-folder")]
    [InlineData("names", @"sub\missing")]
    [InlineData("duplicates", @"sub\missing")]
    [InlineData("enumerate", @"sub\missing")]
    public async Task A_missing_folder_in_the_pattern_is_refused_naming_it(string mode, string folder)
    {
        File_("a.txt", 1);
        File_(Path.Combine("sub", "b.txt"), 1);

        var act = Run(mode, _root, folder + @"\*.txt");

        (await act.Should().ThrowAsync<DirectoryNotFoundException>()).Which.Message.Should().Contain(Path.Combine(_root, folder),
            "the error names the folder that is not there");
    }

    /// <summary>min_size at the service, both modes: a smaller file is not a hit and not a candidate.</summary>
    [Fact]
    public async Task Min_size_filters_both_modes()
    {
        var small1 = File_("s1.bin", 10, (byte)'s');
        File_("s2.bin", 10, (byte)'s');
        var big1 = File_("b1.bin", 100, (byte)'b');
        var big2 = File_("b2.bin", 100, (byte)'b');
        var hashed = new List<string>();
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) => { if (stage == FileSystemService.Stage.HashFile) lock (hashed) hashed.Add(arg); },
        };

        var names = await svc.SearchAsync(_root, "*.bin", 50, null, false, 1000);
        var dups = await svc.SearchAsync(_root, "*.bin", 50, null, true, 1000);
        var exact = await svc.SearchAsync(_root, "*.bin", 100, null, false, 1000);

        names.Hits.Select(h => h.Path).Should().BeEquivalentTo([big1, big2]);
        dups.Hits.Select(h => h.Path).Should().BeEquivalentTo([big1, big2], "the small pair is not a duplicate group: it is not a candidate");
        dups.Incomplete.Should().BeNull();
        hashed.Should().NotContain(small1, "a file below min_size is never hashed");
        exact.Hits.Should().HaveCount(2, "min_size is inclusive: a file of exactly min_size bytes is kept");
    }

    /// <summary>A missing root is refused by EnumerateAsync as by the search, naming it.</summary>
    [Fact]
    public void EnumerateAsync_on_a_missing_root_is_refused_naming_it()
    {
        var missing = Path.Combine(_tmp, "no-such-root");

        var act = () => Svc().EnumerateAsync(missing, "*");

        act.Should().Throw<DirectoryNotFoundException>().Which.Message.Should().Contain(missing);
    }

    /// <summary>
    /// P2 implementation note 2: "cloud-only files are skipped in EnumerateAsync too, so
    /// disk_inspect no longer counts online-only files".
    /// </summary>
    [Fact]
    public async Task EnumerateAsync_does_not_yield_a_cloud_only_file()
    {
        var plain = File_("plain.bin", 4);
        var cloud = File_("cloud.bin", 4);
        File.SetAttributes(cloud, FileAttributes.Offline | FileAttributes.Archive);

        var all = await Drain(Svc().EnumerateAsync(_root, "*"));

        all.Select(h => h.Path).Should().Equal([plain]);
    }

    /// <summary>EnumerateAsync passes over a file symlink as the search does.</summary>
    [FileSymlinkFact]
    public async Task EnumerateAsync_does_not_yield_a_file_symlink()
    {
        var outside = Path.Combine(_tmp, "outside");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "target.bin");
        File.WriteAllText(target, "x");
        File.CreateSymbolicLink(Path.Combine(_root, "link.bin"), target);
        var real = File_("real.bin", 1);

        var all = await Drain(Svc().EnumerateAsync(_root, "*"));

        all.Select(h => h.Path).Should().Equal([real]);
    }

    /// <summary>
    /// P2 implementation note 9: "the method's token and the enumerator's token (WithCancellation)
    /// are linked" - cancelling ONLY the WithCancellation token stops the walk, the way DiskService
    /// consumes the stream.
    /// </summary>
    [Fact]
    public async Task EnumerateAsync_stops_when_only_the_WithCancellation_token_is_cancelled()
    {
        ManyFiles(500);
        using var outer = new CancellationTokenSource();
        using var inner = new CancellationTokenSource();
        var seen = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) => { if (stage == FileSystemService.Stage.SearchEntry && ++seen == 20) inner.Cancel(); },
        };

        async Task Walk()
        {
            await foreach (var _ in svc.EnumerateAsync(_root, "*", outer.Token).WithCancellation(inner.Token)) { }
        }

        await FluentActions.Awaiting(Walk).Should().ThrowAsync<OperationCanceledException>();
        outer.IsCancellationRequested.Should().BeFalse("only the enumerator's token was cancelled");
        seen.Should().BeLessThan(500, "the walk stopped once the WithCancellation token was cancelled");
    }

    /// <summary>The same stream with both tokens live and neither cancelled walks to the end.</summary>
    [Fact]
    public async Task EnumerateAsync_with_two_live_tokens_walks_to_the_end()
    {
        ManyFiles(30);
        using var outer = new CancellationTokenSource();
        using var inner = new CancellationTokenSource();
        var count = 0;

        await foreach (var _ in Svc().EnumerateAsync(_root, "*", outer.Token).WithCancellation(inner.Token)) count++;

        count.Should().Be(30);
    }

    // ==== P2 review: one runner per search mode =======================================================

    /// <summary>The paths a search mode returns: hits, duplicate-group members, content-match files, or streamed entries.</summary>
    private static async Task<string[]> Paths(string mode, string root, string? pattern, FileSystemService? svc = null)
    {
        svc ??= Svc();
        return mode switch
        {
            "names" => (await svc.SearchAsync(root, pattern, null, null, false, 1000)).Hits.Select(h => h.Path).ToArray(),
            "duplicates" => (await svc.SearchAsync(root, pattern, null, null, true, 1000)).Hits.Select(h => h.Path).ToArray(),
            "content" => (await svc.SearchContentAsync(new ContentSearchRequest(root, "needle", pattern))).Matches.Select(m => m.Path).Distinct().ToArray(),
            "enumerate" => (await Drain(svc.EnumerateAsync(root, pattern))).Select(h => h.Path).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "names | duplicates | content | enumerate"),
        };
    }

    private static Func<Task> Run(string mode, string root, string? pattern) => () => Paths(mode, root, pattern);

    // ==== P2 review F3: a root the walk cannot open ==================================================

    /// <summary>
    /// F3: a root the walk cannot open (ListDirectory denied on the root itself) throws the runtime's
    /// own <see cref="UnauthorizedAccessException"/> naming it - in the name search, the duplicate
    /// search, the content search and EnumerateAsync (when first enumerated). Never a
    /// NullReferenceException, and never an empty result that reads as "no files here". (A denied
    /// folder BELOW the root is still passed over and counted:
    /// <see cref="Inaccessible_folder_is_skipped_and_counted"/>.)
    /// </summary>
    [Theory]
    [InlineData("names")]
    [InlineData("duplicates")]
    [InlineData("content")]
    [InlineData("enumerate")]
    public async Task A_root_that_cannot_be_opened_throws_unauthorized_access(string mode)
    {
        File_("a.txt", "needle\n"u8.ToArray());
        File_("b.txt", "needle\n"u8.ToArray());
        var rule = Deny(_root);
        try
        {
            var act = Run(mode, _root, "*.txt");

            (await act.Should().ThrowAsync<UnauthorizedAccessException>()).Which.Message.Should().Contain(_root,
                "the runtime's access-denied error names the root the walk could not open");
        }
        finally
        {
            Allow(_root, rule);
        }
    }

    /// <summary>
    /// F3: the same for a folder named in the pattern ('denied\*.txt'): that folder is where the walk
    /// starts, so it cannot be "passed over and counted" - it is the runtime's
    /// UnauthorizedAccessException naming it. (Content search refuses a folder in the pattern.)
    /// </summary>
    [Theory]
    [InlineData("names")]
    [InlineData("duplicates")]
    [InlineData("enumerate")]
    public async Task A_folder_in_the_pattern_that_cannot_be_opened_throws_unauthorized_access(string mode)
    {
        File_("top.txt", 1);
        var denied = Path.Combine(_root, "denied");
        File_(Path.Combine("denied", "in.txt"), 1);
        var rule = Deny(denied);
        try
        {
            var act = Run(mode, _root, @"denied\*.txt");

            (await act.Should().ThrowAsync<UnauthorizedAccessException>()).Which.Message.Should().Contain(denied);
        }
        finally
        {
            Allow(denied, rule);
        }
    }

    /// <summary>
    /// F3: a root that vanishes after the <c>Directory.Exists</c> check is the runtime's
    /// <see cref="DirectoryNotFoundException"/>, not an empty stream. EnumerateAsync checks the root
    /// when it is called and walks only when first enumerated, so deleting the root in between
    /// reaches that window with no seam. (The search modes have no stage between their
    /// Directory.Exists and the walk's first open; their half of F3 is the denied-root rows above.)
    /// </summary>
    [Fact]
    public async Task EnumerateAsync_on_a_root_removed_before_the_first_read_throws_directory_not_found()
    {
        var gone = Path.Combine(_tmp, "gone");
        Directory.CreateDirectory(gone);
        File.WriteAllText(Path.Combine(gone, "a.txt"), "x");
        var stream = Svc().EnumerateAsync(gone, "*");   // the root exists when the call is made
        Directory.Delete(gone, recursive: true);

        var act = () => Drain(stream);

        (await act.Should().ThrowAsync<DirectoryNotFoundException>()).Which.Message.Should().Contain(gone);
    }

    /// <summary>
    /// F3 / F7: the same window for a folder named in the pattern - it exists when EnumerateAsync is
    /// called and is gone at the first read. A DirectoryNotFoundException naming it, not an empty stream.
    /// </summary>
    [Fact]
    public async Task EnumerateAsync_on_a_pattern_folder_removed_before_the_first_read_throws_directory_not_found()
    {
        var sub = Path.Combine(_root, "sub");
        File_(Path.Combine("sub", "a.txt"), 1);
        File_("top.txt", 1);
        var stream = Svc().EnumerateAsync(_root, @"sub\*.txt");
        Directory.Delete(sub, recursive: true);

        var act = () => Drain(stream);

        (await act.Should().ThrowAsync<DirectoryNotFoundException>()).Which.Message.Should().Contain(sub);
    }

    // ==== P2 review F4: an oversize duplicate group does not hide later groups =========================

    /// <summary>
    /// F4: "Groups that do not fit in the remaining max_results are skipped over, and later groups
    /// that fit are still returned." Three empty files are one group of three (walked first); with
    /// max_results 2 it does not fit, and the pair after it does. Today the first group that does
    /// not fit stops the loop and the pair is lost. Truncated, reason maxResults: a group was left out.
    /// </summary>
    [Fact]
    public async Task An_oversize_duplicate_group_is_skipped_and_a_later_group_that_fits_is_returned()
    {
        File_("a1.bin", 0);
        File_("a2.bin", 0);
        File_("a3.bin", 0);
        var p1 = File_("p1.bin", 10, (byte)'p');
        var p2 = File_("p2.bin", 10, (byte)'p');

        var result = await Svc().SearchAsync(_root, "*.bin", null, null, true, 2);

        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([p1, p2], "the group of three does not fit in 2; the pair after it does");
        result.Truncated.Should().BeTrue("a group was left out");
        result.Incomplete.Should().NotBeNull();
        result.Incomplete!.Reason.Should().Be("maxResults");
        result.Incomplete.CandidatesExamined.Should().Be(5, "the walk itself was complete");
    }

    /// <summary>
    /// F4, the family: the remaining room is what decides, group by group. max_results 5: a pair
    /// (2, fits), a group of four (6 would exceed 5: skipped), a pair (4, fits), a pair (6: skipped).
    /// </summary>
    [Fact]
    public async Task Each_duplicate_group_is_fitted_into_the_room_that_is_left()
    {
        var g1 = new[] { File_("a-g1x.bin", 100, (byte)'1'), File_("a-g1y.bin", 100, (byte)'1') };
        for (int i = 0; i < 4; i++) File_($"b-big{i}.bin", 200, (byte)'b');
        var g3 = new[] { File_("c-g3x.bin", 300, (byte)'3'), File_("c-g3y.bin", 300, (byte)'3') };
        File_("d-g4x.bin", 400, (byte)'4');
        File_("d-g4y.bin", 400, (byte)'4');

        var result = await Svc().SearchAsync(_root, "*.bin", null, null, true, 5);

        result.Hits.Select(h => h.Path).Should().BeEquivalentTo(g1.Concat(g3),
            "the group of four never fits beside the first pair, the third pair does, the fourth would make 6");
        result.Truncated.Should().BeTrue();
        result.Incomplete!.Reason.Should().Be("maxResults");
    }

    /// <summary>F4 edge: the only group does not fit. No hits, and still truncated: something was left out.</summary>
    [Fact]
    public async Task A_lone_duplicate_group_larger_than_max_results_is_left_out_and_says_so()
    {
        File_("a1.bin", 0);
        File_("a2.bin", 0);
        File_("a3.bin", 0);

        var result = await Svc().SearchAsync(_root, "*.bin", null, null, true, 2);

        result.Hits.Should().BeEmpty();
        result.Truncated.Should().BeTrue();
        result.Incomplete!.Reason.Should().Be("maxResults");
    }

    // ==== P2 review F7: patterns that silently returned nothing =======================================

    /// <summary>
    /// F7: "." as the glob means every file, as Directory.EnumerateFiles treated it before P2 - the
    /// whole pattern '.', or a folder then '.' ('sub\.'). Today the shared walk matches '.' against
    /// each name literally and finds nothing. '*.*' (every file, with or without an extension) is a
    /// guard for the same normalisation.
    /// </summary>
    [Theory]
    [InlineData("names", ".", new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("duplicates", ".", new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("content", ".", new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("enumerate", ".", new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("names", @"sub\.", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("duplicates", @"sub\.", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("enumerate", @"sub\.", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("names", "*.*", new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })]
    public async Task A_dot_glob_means_every_file(string mode, string pattern, string[] expected)
    {
        // Identical content: every file is in one duplicate group, and every file has a content match.
        foreach (var name in new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })
            File_(name.Replace('/', Path.DirectorySeparatorChar), "needle\n"u8.ToArray());

        var paths = await Paths(mode, _root, pattern);

        paths.Should().BeEquivalentTo(expected.Select(e => Path.Combine(_root, e.Replace('/', Path.DirectorySeparatorChar))));
    }

    /// <summary>
    /// F7, NameGlob's other half: an empty name glob means every file too. A folder followed by a
    /// separator and nothing after it ('sub\', 'sub/') leaves an empty glob after the split, and an
    /// empty content-search pattern is a name glob of "" - each is every file under that folder,
    /// never a glob that matches no name.
    /// </summary>
    [Theory]
    [InlineData("names", @"sub\", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("duplicates", @"sub\", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("enumerate", @"sub\", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("names", "sub/", new[] { "sub/b.log", "sub/deeper/c.dat" })]
    [InlineData("content", "", new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })]
    public async Task An_empty_glob_means_every_file(string mode, string pattern, string[] expected)
    {
        foreach (var name in new[] { "a.txt", "noext", "sub/b.log", "sub/deeper/c.dat" })
            File_(name.Replace('/', Path.DirectorySeparatorChar), "needle\n"u8.ToArray());

        var paths = await Paths(mode, _root, pattern);

        paths.Should().BeEquivalentTo(expected.Select(e => Path.Combine(_root, e.Replace('/', Path.DirectorySeparatorChar))));
    }

    /// <summary>
    /// F7: a pattern containing ':' ('C:*.txt' is drive-relative; 'a.txt:s' names a stream) is
    /// refused like a rooted pattern - ArgumentException naming 'pattern' and quoting it - in every
    /// mode that takes a pattern, content search included. Today it matches no file name and
    /// returns an empty result.
    /// </summary>
    [Theory]
    [InlineData("names", "C:*.txt")]
    [InlineData("duplicates", "C:*.txt")]
    [InlineData("content", "C:*.txt")]
    [InlineData("enumerate", "C:*.txt")]
    [InlineData("names", "a.txt:secret")]
    [InlineData("names", @"sub\C:*.txt")]
    [InlineData("enumerate", @"sub\C:*.txt")]
    public async Task A_pattern_with_a_colon_is_refused(string mode, string pattern)
    {
        File_("a.txt", "needle\n"u8.ToArray());
        File_(Path.Combine("sub", "b.txt"), "needle\n"u8.ToArray());

        var act = Run(mode, _root, pattern);

        var ex = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        ex.ParamName.Should().Be("pattern");
        ex.Message.Should().Contain(pattern, "the refusal quotes what was sent");
    }

    // ==== P2 review F8: the duplicate search re-reads a candidate's attributes before hashing ==========

    /// <summary>
    /// F8: a candidate that has become cloud-only since the walk listed it is counted under
    /// cloudOnly and never opened. The HashFile hook (which fires before the re-check) sets Offline
    /// on b and then holds it with FileShare.None: had the search opened b anyway, the open would
    /// fail and be counted as inaccessible instead - so cloudOnly 1 / inaccessible 0 proves it was
    /// not opened. Today b is opened (counted inaccessible) and cloudOnly stays 0.
    /// </summary>
    [Fact]
    public async Task A_candidate_that_became_cloud_only_before_its_hash_is_counted_and_not_opened()
    {
        var a = File_("a.bin", 64);
        var b = File_("b.bin", 64);
        var c = File_("c.bin", 64);
        FileStream? holder = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.HashFile || arg != b || holder is not null) return;
                File.SetAttributes(b, FileAttributes.Offline | FileAttributes.Archive);
                holder = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.None);
            },
        };
        try
        {
            var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 1000);

            holder.Should().NotBeNull("the HashFile stage was reached for b");
            result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, c]);
            result.Skipped.CloudOnly.Should().Be(1, "b is cloud-only now, and is counted as such");
            result.Skipped.Inaccessible.Should().Be(0, "b was not opened: an open would have met the exclusive holder");
        }
        finally
        {
            holder?.Dispose();
        }
    }

    /// <summary>
    /// F8: a candidate that has become a file symlink since the walk is counted under links and not
    /// followed. The hook swaps b for a symlink to a file with the same bytes outside the root: if it
    /// were followed, b would hash equal to a and c and be reported in their group.
    /// </summary>
    [FileSymlinkFact]
    public async Task A_candidate_that_became_a_link_before_its_hash_is_counted_and_not_followed()
    {
        var a = File_("a.bin", 64);
        var b = File_("b.bin", 64);
        var c = File_("c.bin", 64);
        var outside = Path.Combine(_tmp, "outside");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "same.bin");
        File.WriteAllBytes(target, Enumerable.Repeat((byte)'x', 64).ToArray());
        var swapped = false;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.HashFile || arg != b || swapped) return;
                File.Delete(b);
                File.CreateSymbolicLink(b, target);
                swapped = true;
            },
        };

        var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 1000);

        swapped.Should().BeTrue("the HashFile stage was reached for b");
        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, c], "a link is not followed into the group");
        result.Skipped.Links.Should().Be(1);
        result.Skipped.Inaccessible.Should().Be(0);
    }

    /// <summary>
    /// F8: a candidate that is gone at the re-check is counted under inaccessible (the pair that is
    /// left is still reported). Already true today through the hash's failed open; pinned so the
    /// re-check keeps it.
    /// </summary>
    [Fact]
    public async Task A_candidate_gone_before_its_hash_is_counted_inaccessible()
    {
        var a = File_("a.bin", 64);
        var b = File_("b.bin", 64);
        var c = File_("c.bin", 64);
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) => { if (stage == FileSystemService.Stage.HashFile && arg == b && File.Exists(b)) File.Delete(b); },
        };

        var result = await svc.SearchAsync(_root, "*.bin", null, null, true, 1000);

        File.Exists(b).Should().BeFalse("the hook ran");
        result.Hits.Select(h => h.Path).Should().BeEquivalentTo([a, c]);
        result.Skipped.Inaccessible.Should().Be(1);
        result.Skipped.CloudOnly.Should().Be(0);
        result.Skipped.Links.Should().Be(0);
    }

    // ==== helpers ====================================================================================

    private const uint FsctlSetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize,
        IntPtr outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    /// <summary>A file of <paramref name="length"/> zero bytes that takes no disk space (NTFS sparse).</summary>
    private static void Sparse(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        if (!DeviceIoControl(stream.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            Assert.Skip($"The temp volume cannot make a sparse file (FSCTL_SET_SPARSE failed, error {Marshal.GetLastPInvokeError()}).");
        stream.SetLength(length);
    }
}

/// <summary>
/// P2-X2, the attribute half of "Cloud_only_files_are_not_hashed": the shared walk's per-file rule
/// fed synthetic attributes, so a real OneDrive file is never needed (or opened). 0x401620 is what
/// P2-X2 measured on an online-only file: RecallOnDataAccess | Offline | ReparsePoint | Sparse | Archive.
/// </summary>
[Trait("Category", "Unit")]
public class FileSystemServiceSearchClassifyTests
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    [Theory]
    [InlineData(0x00401620)]                                        // OneDrive online-only, measured (P2-X2)
    [InlineData((int)(FileAttributes.Offline | FileAttributes.Archive))]
    [InlineData((int)(RecallOnOpen | FileAttributes.Archive))]
    [InlineData((int)(RecallOnDataAccess | FileAttributes.Archive))]
    public void A_file_whose_data_is_not_on_disk_is_cloud_only(int attributes)
    {
        FileSystemService.ClassifyFile((FileAttributes)attributes, () => false)
            .Should().Be(FileSystemService.WalkSkip.CloudOnly);
    }

    /// <summary>"whether or not it is a reparse point": not-on-disk wins over a link probe that says yes.</summary>
    [Fact]
    public void Not_on_disk_is_cloud_only_even_when_the_reparse_point_is_a_link()
    {
        FileSystemService.ClassifyFile((FileAttributes)0x00401620, () => true)
            .Should().Be(FileSystemService.WalkSkip.CloudOnly);
    }

    [Fact]
    public void A_reparse_point_that_is_a_link_is_a_link()
    {
        FileSystemService.ClassifyFile(FileAttributes.ReparsePoint | FileAttributes.Archive, () => true)
            .Should().Be(FileSystemService.WalkSkip.Link);
    }

    /// <summary>"Other file reparse points (hydrated cloud files, deduplicated files) are kept."</summary>
    [Theory]
    [InlineData((int)(FileAttributes.ReparsePoint | FileAttributes.Archive))]                               // dedup
    [InlineData((int)(FileAttributes.ReparsePoint | FileAttributes.SparseFile | FileAttributes.Archive))]   // hydrated cloud file
    public void A_reparse_point_that_is_not_a_link_is_kept(int attributes)
    {
        FileSystemService.ClassifyFile((FileAttributes)attributes, () => false)
            .Should().Be(FileSystemService.WalkSkip.None);
    }

    [Theory]
    [InlineData((int)FileAttributes.Archive)]
    [InlineData((int)(FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive))]
    [InlineData((int)FileAttributes.Normal)]
    public void An_ordinary_file_is_kept_and_the_link_probe_is_not_asked(int attributes)
    {
        var asked = false;

        FileSystemService.ClassifyFile((FileAttributes)attributes, () => asked = true)
            .Should().Be(FileSystemService.WalkSkip.None);
        asked.Should().BeFalse("the link probe touches the disk and is for reparse points only");
    }
}
