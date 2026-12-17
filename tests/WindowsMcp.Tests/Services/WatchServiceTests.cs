using System.Collections.Concurrent;
using System.ComponentModel;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// The watch service over a real <see cref="FileSystemWatcher"/> on a temp directory. Categories are
/// per test: the P3 rows that wait on the file system to deliver events (a burst, a deleted
/// directory, a rename, a parallel admission race) are <c>Integration</c>.
/// <para>
/// P3 (WMCP-06) seams: <c>WatchService.DeliverError</c> hands an <see cref="ErrorEventArgs"/> to the
/// same handler the watcher's <c>Error</c> event uses, so the overflow and failure paths run
/// deterministically (P3-X1: a fast handler did not overflow a 4 KiB buffer even with 5 000
/// creates); the internal constructor's <c>onEvent</c> hook slows the handler so one honest burst
/// overflows the real buffer through the real <c>Error</c> event.
/// </para>
/// </summary>
public sealed class WatchServiceTests : IDisposable
{
    private static readonly TimeSpan EventWait = TimeSpan.FromSeconds(15);

    private readonly string _dir;
    private readonly WatchService _svc = new();

    public WatchServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "wmcp-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _svc.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* best-effort */ }
    }

    /// <summary>Polls <paramref name="id"/> until <paramref name="done"/> holds for everything drained so far, or the wait ends.</summary>
    private static async Task<List<WatchEvent>> PollUntil(
        WatchService svc, string id, Func<List<WatchEvent>, bool> done, TimeSpan wait)
    {
        var seen = new List<WatchEvent>();
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            seen.AddRange(svc.Poll(id, 0));
            if (done(seen) || DateTime.UtcNow > deadline) return seen;
            await Task.Delay(50);
        }
    }

    // ---- existing behaviour -------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void Start_returns_a_session_that_appears_in_list()
    {
        var s = _svc.Start(_dir, "*.exe", includeSubdirectories: true);
        s.Id.Should().NotBeNullOrEmpty();
        s.Path.Should().Be(_dir);
        s.Filter.Should().Be("*.exe");
        s.IncludeSubdirectories.Should().BeTrue();

        _svc.List().Should().ContainSingle(x => x.Id == s.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Start_on_missing_directory_throws()
    {
        var missing = Path.Combine(_dir, "does-not-exist");
        var act = () => _svc.Start(missing, null, false);
        act.Should().Throw<DirectoryNotFoundException>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Stop_removes_the_session_and_is_idempotent()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.Stop(s.Id).Should().BeTrue();
        _svc.List().Should().NotContain(x => x.Id == s.Id);
        _svc.Stop(s.Id).Should().BeFalse(); // already gone
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void List_reports_default_filter_star_when_none_given()
    {
        var s = _svc.Start(_dir, null, false);
        s.Filter.Should().Be("*");
    }

    // ---- P3 step 2 (WMCP-12): the session cap and atomic admission --------------------------

    /// <summary>
    /// Past the cap, <c>Start</c> is refused with the limit message listing the live ids and naming
    /// the way out; stopping one frees its slot.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Sessions_are_capped_and_stopping_frees_a_slot()
    {
        using var svc = new WatchService(maxSessions: 3);
        var ids = Enumerable.Range(0, 3).Select(_ => svc.Start(_dir, null, false).Id).ToArray();

        var act = () => svc.Start(_dir, null, false);

        var thrown = act.Should().Throw<InvalidOperationException>().Which;
        thrown.Message.Should().Contain("3 watch sessions are open");
        thrown.Message.Should().Contain("the limit is 3");
        thrown.Message.Should().Contain("watch stop");
        foreach (var id in ids) thrown.Message.Should().Contain(id);
        thrown.Message.Should().NotContain("failed", "no counted session has failed, so none is named as failed");
        svc.List().Should().HaveCount(3, "the refused start added nothing");

        svc.Stop(ids[1]).Should().BeTrue();
        var again = svc.Start(_dir, null, false);

        svc.List().Select(x => x.Id).Should().BeEquivalentTo([ids[0], ids[2], again.Id]);
    }

    /// <summary>Decision 3: the production cap is 32 sessions per process.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Default_cap_is_32()
    {
        for (var i = 0; i < 32; i++) _svc.Start(_dir, null, false);

        var act = () => _svc.Start(_dir, null, false);

        act.Should().Throw<InvalidOperationException>().WithMessage("*the limit is 32*");
        _svc.List().Should().HaveCount(32);
    }

    /// <summary>Admission is atomic: ten starts released together by a barrier admit exactly the cap.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Parallel_starts_respect_the_cap()
    {
        using var svc = new WatchService(maxSessions: 3);
        using var barrier = new Barrier(10);
        var outcomes = new ConcurrentBag<object>();
        var threads = Enumerable.Range(0, 10).Select(_ => new Thread(() =>
        {
            barrier.SignalAndWait();
            try { outcomes.Add(svc.Start(_dir, null, false)); }
            catch (Exception ex) { outcomes.Add(ex); }
        })).ToList();

        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join(TimeSpan.FromSeconds(30)).Should().BeTrue());

        outcomes.OfType<WatchSession>().Should().HaveCount(3);
        outcomes.OfType<Exception>().Should().HaveCount(7).And.AllBeOfType<InvalidOperationException>();
        svc.List().Should().HaveCount(3);
    }

    /// <summary>
    /// A watcher that fails to start (a missing directory) adds nothing and takes no slot: with a cap
    /// of one, a good start still succeeds afterwards — and the one after that is refused, which is
    /// what proves the cap was in force.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Failed_start_takes_no_slot()
    {
        using var svc = new WatchService(maxSessions: 1);

        var missing = () => svc.Start(Path.Combine(_dir, "does-not-exist"), null, false);
        missing.Should().Throw<DirectoryNotFoundException>();
        var s = svc.Start(_dir, null, false);

        svc.List().Should().ContainSingle(x => x.Id == s.Id);
        var past = () => svc.Start(_dir, null, false);
        past.Should().Throw<InvalidOperationException>("the one slot is taken by the good start, not by the failed one");
    }

    // ---- P3 step 3 (WMCP-06): watcher loss is visible -----------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void List_reports_a_healthy_session_as_ok()
    {
        var s = _svc.Start(_dir, null, false);

        var info = _svc.List().Single(x => x.Id == s.Id);

        info.Status.Should().Be("ok");
        info.Overflows.Should().Be(0);
        info.LastError.Should().BeNull();
    }

    /// <summary>
    /// A buffer overflow (delivered through the watcher's own Error handler) appears in <c>poll</c> as
    /// an <c>overflow</c> event on the watched root, <c>list</c> says <c>degraded</c> and counts it,
    /// and the watcher keeps running: a file created afterwards is still delivered.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Overflow_is_reported_and_the_session_continues()
    {
        var s = _svc.Start(_dir, null, false);

        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException($"Too many changes at once in directory:{_dir}.")));

        var first = _svc.Poll(s.Id, 0);
        first.Should().ContainSingle(e => e.Kind == "overflow").Which.Path.Should().Be(_dir);
        var info = _svc.List().Single(x => x.Id == s.Id);
        info.Status.Should().Be("degraded");
        info.Overflows.Should().Be(1);

        var after = Path.Combine(_dir, "after.txt");
        File.WriteAllText(after, "x");
        var later = await PollUntil(_svc, s.Id, seen => seen.Any(e => e.Kind == "created" && e.Path == after), EventWait);

        later.Should().Contain(e => e.Kind == "created" && e.Path == after, "an overflow does not stop the watcher");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Each_overflow_is_counted()
    {
        var s = _svc.Start(_dir, null, false);

        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("one")));
        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("two")));

        _svc.Poll(s.Id, 0).Count(e => e.Kind == "overflow").Should().Be(2);
        var info = _svc.List().Single(x => x.Id == s.Id);
        info.Overflows.Should().Be(2);
        info.Status.Should().Be("degraded");
    }

    /// <summary>
    /// The honest overflow: a 4 KiB watcher buffer, a handler slowed by the test hook, and 5 000
    /// real creates. The overflow arrives through the real <c>Error</c> event (P3-X1: only a slow
    /// handler overflowed on this host), and the session keeps delivering afterwards.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Overflow_from_a_real_burst_is_reported()
    {
        using var svc = new WatchService(bufferSize: 4096, onEvent: _ => Thread.Sleep(2));
        var s = svc.Start(_dir, null, false);

        for (var i = 0; i < 5000; i++)
            File.WriteAllBytes(Path.Combine(_dir, $"burst-{i:D5}.tmp"), []);
        var burst = await PollUntil(svc, s.Id, seen => seen.Any(e => e.Kind == "overflow"), TimeSpan.FromSeconds(30));

        burst.Should().Contain(e => e.Kind == "overflow" && e.Path == _dir);
        var info = svc.List().Single(x => x.Id == s.Id);
        info.Status.Should().Be("degraded");
        info.Overflows.Should().BeGreaterThanOrEqualTo(1);

        // A file written while the burst is still overflowing the buffer is lost with it (that is what
        // an overflow is; measured in GREEN: the first overflow arrives while the backlog is still
        // spilling). So probes go on being written, one a second, until the watcher reports one.
        var probes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var later = new List<WatchEvent>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!later.Any(e => probes.Contains(e.Path)) && DateTime.UtcNow < deadline)
        {
            var probe = Path.Combine(_dir, $"after-burst-{probes.Count}.txt");
            File.WriteAllText(probe, "x");
            probes.Add(probe);
            later.AddRange(await PollUntil(svc, s.Id, seen => seen.Any(e => probes.Contains(e.Path)), TimeSpan.FromSeconds(1)));
        }
        later.Should().Contain(e => probes.Contains(e.Path), "the watcher kept running after the overflow");
    }

    /// <summary>
    /// Deleting the watched directory (P3-X1: a Win32Exception 'Access is denied.' and
    /// EnableRaisingEvents false) yields an <c>error</c> event on the root with the reason, and the
    /// session — still listed until stopped, so the client can read why — says <c>failed</c> with
    /// <c>lastError</c>.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Losing_the_directory_fails_the_session_visibly()
    {
        var target = Path.Combine(_dir, "target");
        Directory.CreateDirectory(target);
        var s = _svc.Start(target, null, false);

        Directory.Delete(target, recursive: true);
        var seen = await PollUntil(_svc, s.Id, evs => evs.Any(e => e.Kind == "error"), EventWait);

        var error = seen.Should().ContainSingle(e => e.Kind == "error").Which;
        error.Path.Should().Be(target);
        error.Message.Should().NotBeNullOrWhiteSpace();
        var info = _svc.List().Should().ContainSingle(x => x.Id == s.Id, "a failed session stays listed until stopped").Which;
        info.Status.Should().Be("failed");
        info.LastError.Should().NotBeNullOrWhiteSpace();
        _svc.Stop(s.Id).Should().BeTrue();
    }

    /// <summary>
    /// Any error other than an overflow fails the session: an <c>error</c> event carrying the
    /// message, <c>failed</c> with <c>lastError</c>, still listed — and the watcher is disposed, so
    /// no file event is delivered after it. (Review F4: the later poll is not empty; it repeats the
    /// error once, and carries nothing else.)
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_watcher_error_fails_the_session_and_stops_its_watcher()
    {
        var s = _svc.Start(_dir, null, false);

        _svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));

        var error = _svc.Poll(s.Id, 0).Should().ContainSingle(e => e.Kind == "error").Which;
        error.Path.Should().Be(_dir);
        error.Message.Should().Contain("Access is denied");
        var info = _svc.List().Should().ContainSingle(x => x.Id == s.Id).Which;
        info.Status.Should().Be("failed");
        info.LastError.Should().Contain("Access is denied");

        File.WriteAllText(Path.Combine(_dir, "after-failure.txt"), "x");
        await Task.Delay(1000);
        var later = _svc.Poll(s.Id, 0);
        later.Should().NotContain(e => FileKinds.Contains(e.Kind), "the failed session's watcher was disposed");
        later.Should().ContainSingle(e => e.Kind == "error", "every later poll of a failed session repeats its error (F4)")
            .Which.Message.Should().Contain("Access is denied");
    }

    /// <summary>The kinds a live watcher raises; anything else in a poll is a synthetic entry.</summary>
    private static readonly HashSet<string> FileKinds = ["created", "changed", "deleted", "renamed"];

    /// <summary>
    /// Events the ring dropped since the last poll appear as ONE <c>dropped</c> entry, first, with the
    /// count — and not again on the next poll.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Ring_drops_are_reported_once()
    {
        using var svc = new WatchService(ringCapacity: 3);
        var s = svc.Start(_dir, null, false);
        for (var i = 0; i < 6; i++) Directory.CreateDirectory(Path.Combine(_dir, $"d{i}"));

        // Wait for all six creates to land, then for the counts to stop moving.
        var deadline = DateTime.UtcNow + EventWait;
        WatchSession info;
        (int, int) last = (-1, -1);
        while (true)
        {
            info = svc.List().Single(x => x.Id == s.Id);
            var now = (info.Buffered, info.Dropped);
            if ((info.Buffered + info.Dropped >= 6 && now == last) || DateTime.UtcNow > deadline) break;
            last = now;
            await Task.Delay(300);
        }

        info.Buffered.Should().Be(3, "the ring holds three");
        info.Dropped.Should().BeGreaterThanOrEqualTo(3, "six creates into a ring of three drop at least three");

        var first = svc.Poll(s.Id, 0);
        first.Should().HaveCount(4, "one dropped entry, then the three buffered events");
        first[0].Kind.Should().Be("dropped");
        first[0].Path.Should().Be(_dir, "the dropped entry names the session root");
        first[0].Count.Should().Be(info.Dropped);
        first.Skip(1).Should().OnlyContain(e => e.Kind == "created");

        svc.Poll(s.Id, 0).Should().BeEmpty("the drops were reported once");

        var more = Path.Combine(_dir, "d6");
        Directory.CreateDirectory(more);
        var later = await PollUntil(svc, s.Id, seen => seen.Any(e => e.Path == more), EventWait);
        later.Should().NotContain(e => e.Kind == "dropped", "nothing was dropped since the last poll");
    }

    /// <summary>Decision 2: poll of an unknown id is a KeyNotFoundException naming it and listing the live ids.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Poll_of_unknown_id_throws()
    {
        var live = _svc.Start(_dir, null, false);

        var act = () => _svc.Poll("nope", 10);

        var thrown = act.Should().Throw<KeyNotFoundException>().Which;
        thrown.Message.Should().Contain("nope");
        thrown.Message.Should().Contain(live.Id, "the live ids are the alternatives");
    }

    /// <summary>A stopped session is gone: polling it says so instead of answering [] for ever.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Poll_of_a_stopped_id_throws()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.Stop(s.Id);

        var act = () => _svc.Poll(s.Id, 10);

        act.Should().Throw<KeyNotFoundException>().Which.Message.Should().Contain(s.Id);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Rename_carries_old_path()
    {
        var before = Path.Combine(_dir, "a.txt");
        var after = Path.Combine(_dir, "b.txt");
        File.WriteAllText(before, "x");
        var s = _svc.Start(_dir, null, false);

        File.Move(before, after);
        var seen = await PollUntil(_svc, s.Id, evs => evs.Any(e => e.Kind == "renamed"), EventWait);

        var renamed = seen.Should().ContainSingle(e => e.Kind == "renamed").Which;
        renamed.Path.Should().Be(after);
        renamed.OldPath.Should().Be(before);
    }

    // ---- P3 GREEN: the implementer's decisions, pinned ----------------------------------------

    /// <summary>
    /// An overflow's event carries the exception's message, and an overflow is not an error:
    /// <c>LastError</c> stays null and the event is not an <c>error</c>.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Overflow_event_carries_the_message_and_sets_no_last_error()
    {
        var s = _svc.Start(_dir, null, false);

        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("too many changes at once")));

        var overflow = _svc.Poll(s.Id, 0).Should().ContainSingle().Which;
        overflow.Kind.Should().Be("overflow");
        overflow.Message.Should().Be("too many changes at once");
        var info = _svc.List().Single(x => x.Id == s.Id);
        info.LastError.Should().BeNull("an overflow degrades the session; it does not fail it");
        info.Status.Should().Be("degraded");
    }

    /// <summary>An overflow after the session failed never downgrades it back to degraded.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Overflow_after_a_failure_keeps_the_session_failed()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));

        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("late overflow")));

        var info = _svc.List().Single(x => x.Id == s.Id);
        info.Status.Should().Be("failed");
        info.LastError.Should().Contain("Access is denied", "the overflow does not overwrite why it failed");
        info.Overflows.Should().Be(1, "the overflow is still counted");
    }

    /// <summary>
    /// A second error after the session failed is ignored: one <c>error</c> event, and LastError is
    /// the first reason.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Second_error_after_a_failure_is_ignored()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));

        _svc.DeliverError(s.Id, new ErrorEventArgs(new IOException("the second failure")));

        var events = _svc.Poll(s.Id, 0);
        events.Should().ContainSingle(e => e.Kind == "error").Which.Message.Should().Contain("Access is denied");
        events.Should().NotContain(e => e.Message == "the second failure");
        var info = _svc.List().Single(x => x.Id == s.Id);
        info.Status.Should().Be("failed");
        info.LastError.Should().Contain("Access is denied");
    }

    /// <summary>
    /// Through the service: the <c>dropped</c> entry leads a poll, names the root, and does not take
    /// one of <c>max</c>'s slots. Overflow events fill the ring deterministically (no file-system wait).
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Poll_dropped_entry_leads_and_is_not_counted_against_max()
    {
        using var svc = new WatchService(ringCapacity: 3);
        var s = svc.Start(_dir, null, false);
        for (var i = 0; i < 5; i++)
            svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException($"o{i}")));

        var batch = svc.Poll(s.Id, 2);

        batch.Select(e => e.Kind).Should().Equal("dropped", "overflow", "overflow");
        batch[0].Path.Should().Be(_dir);
        batch[0].Count.Should().Be(2, "five into a ring of three drops two");
        batch.Skip(1).Select(e => e.Message).Should().Equal("o2", "o3");
        svc.Poll(s.Id, 2).Select(e => e.Message).Should().Equal("o4");
    }

    /// <summary>
    /// A failed session (its watcher already disposed by the error) can still be stopped: Stop is
    /// true, the session leaves the list, and polling it is then the unknown-id error.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Stop_of_a_failed_session_removes_it()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));

        _svc.Stop(s.Id).Should().BeTrue();

        _svc.List().Should().NotContain(x => x.Id == s.Id);
        var act = () => _svc.Poll(s.Id, 0);
        act.Should().Throw<KeyNotFoundException>();
    }

    /// <summary>
    /// A watcher whose start fails after admission is removed again. The real failure: a directory
    /// this user can see but not list.
    /// <c>Directory.Exists</c> is true, so the start is admitted, and the watcher's own open of the
    /// directory is refused. The start fails, and the slot is free for the next one. The deny rule
    /// is removed again before the directory is deleted.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Start_on_a_directory_that_cannot_be_listed_takes_no_slot()
    {
        var locked = Path.Combine(_dir, "locked");
        var info = Directory.CreateDirectory(locked);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(
            user, System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(deny);
        info.SetAccessControl(acl);
        try
        {
            using var svc = new WatchService(maxSessions: 1);

            var act = () => svc.Start(locked, null, false);

            var thrown = act.Should().Throw<Exception>().Which;
            thrown.Should().Match<Exception>(e => e is FileNotFoundException || e is UnauthorizedAccessException,
                "the watcher could not open the directory, and that is what the caller is told; the cap was not the reason");
            WindowsMcp.ToolErrors.IsCallerFacing(thrown).Should().BeTrue(
                "a refusal the client cannot read (masked by the SDK) tells it nothing");
            svc.List().Should().BeEmpty();
            var good = svc.Start(_dir, null, false);
            svc.List().Should().ContainSingle(x => x.Id == good.Id, "the failed start left its slot free");
        }
        finally
        {
            var restore = info.GetAccessControl();
            restore.RemoveAccessRule(deny);
            info.SetAccessControl(restore);
        }
    }

    // ---- review F3: the watched directory renamed or moved ------------------------------------

    /// <summary>
    /// FileSystemWatcher raises nothing when its directory is renamed, and goes on reporting events
    /// under the old, now non-existent path. The service holds its own handle on the directory and
    /// compares its final path on every poll: a rename fails the session like any watcher error,
    /// with a message that says it was moved or renamed and names where it is now. The rename itself
    /// is not blocked by that handle. Events before the error may be stale; after it there are none.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Renaming_the_watched_directory_fails_the_session_naming_its_new_path()
    {
        var d = Path.Combine(_dir, "orig");
        var d2 = Path.Combine(_dir, "zz-second-name");
        Directory.CreateDirectory(d);
        var s = _svc.Start(d, null, false);

        var rename = () => Directory.Move(d, d2);
        rename.Should().NotThrow("the service's handle on the watched directory must not block a rename");
        File.WriteAllText(Path.Combine(d2, "new.txt"), "x");

        var events = _svc.Poll(s.Id, 0).ToList();

        var errorAt = events.FindIndex(e => e.Kind == "error");
        errorAt.Should().BeGreaterThanOrEqualTo(0, "the first poll after the rename reports it");
        var error = events[errorAt];
        error.Path.Should().Be(d, "the error is on the session root");
        error.Message.Should().MatchRegex("(?i)moved|renamed");
        error.Message.Should().Contain("zz-second-name", "the message names the directory's new path");
        var info = _svc.List().Should().ContainSingle(x => x.Id == s.Id).Which;
        info.Status.Should().Be("failed");
        info.LastError.Should().Contain("zz-second-name");

        // After the error nothing more is reported under the stale path.
        File.WriteAllText(Path.Combine(d2, "after-error.txt"), "x");
        await Task.Delay(1000);
        var after = events.Skip(errorAt + 1).Concat(_svc.Poll(s.Id, 0)).ToList();
        after.Should().NotContain(e => FileKinds.Contains(e.Kind), "the session failed and its watcher was disposed");
    }

    /// <summary>
    /// <c>list</c> alone (no poll) is enough to see a rename: it runs the same moved-directory check,
    /// and the error it records is the one the next poll reports. (Moving the watched directory's
    /// parent is not a case: Windows refuses that rename while the watcher's own handle is open —
    /// measured in RED with a bare FileSystemWatcher.)
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Renaming_the_watched_directory_is_seen_by_list_alone()
    {
        var d = Path.Combine(_dir, "listed");
        Directory.CreateDirectory(d);
        var s = _svc.Start(d, null, false);

        Directory.Move(d, Path.Combine(_dir, "zz-listed-elsewhere"));

        var info = _svc.List().Should().ContainSingle(x => x.Id == s.Id).Which;
        info.Status.Should().Be("failed", "list runs the same moved-directory check as poll");
        info.LastError.Should().Contain("zz-listed-elsewhere");
        _svc.Poll(s.Id, 0).Should().ContainSingle(e => e.Kind == "error")
            .Which.Message.Should().Be(info.LastError);
    }

    /// <summary>
    /// The watched directory renamed away and a new one created under its name: the watcher still
    /// follows the old one, so files in the new one would never be reported. The session fails.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Replacing_the_watched_directory_fails_the_session()
    {
        var d = Path.Combine(_dir, "w");
        Directory.CreateDirectory(d);
        var s = _svc.Start(d, null, false);

        Directory.Move(d, Path.Combine(_dir, "old-copy"));
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "x.txt"), "x");

        _svc.Poll(s.Id, 0).Should().ContainSingle(e => e.Kind == "error")
            .Which.Message.Should().Contain("old-copy", "the message says where the watched directory went");
        var info = _svc.List().Should().ContainSingle(x => x.Id == s.Id).Which;
        info.Status.Should().Be("failed");
    }

    /// <summary>
    /// The service's handle blocks neither a rename nor a delete: once renamed, the directory can be
    /// deleted while the (failed) session is still listed, and the session keeps answering its error.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Watched_directory_can_be_renamed_and_then_deleted_while_listed()
    {
        var d = Path.Combine(_dir, "rd");
        var d2 = Path.Combine(_dir, "rd-gone");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "inside.txt"), "x");
        var s = _svc.Start(d, null, false);

        var rename = () => Directory.Move(d, d2);
        rename.Should().NotThrow();
        _svc.Poll(s.Id, 0).Should().Contain(e => e.Kind == "error");
        var delete = () => Directory.Delete(d2, recursive: true);
        delete.Should().NotThrow("a failed session still holding its handle must not pin the directory");

        Directory.Exists(d2).Should().BeFalse();
        _svc.Poll(s.Id, 0).Should().Contain(e => e.Kind == "error");
        _svc.Stop(s.Id).Should().BeTrue();
    }

    /// <summary>
    /// No false positive: a healthy session polled and listed many times, with files arriving, stays
    /// <c>ok</c> — however its path was spelled at start (other case, trailing separator, forward
    /// slashes) and when it was started through a junction (the final path is compared with the final
    /// path, never with the spelling the caller gave).
    /// </summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("exact")]
    [InlineData("other-case")]
    [InlineData("trailing-separator")]
    [InlineData("forward-slashes")]
    [InlineData("junction")]
    public async Task Healthy_session_polled_many_times_stays_ok(string spelling)
    {
        var d = Path.Combine(_dir, "Healthy");
        Directory.CreateDirectory(d);
        var start = spelling switch
        {
            "exact" => d,
            "other-case" => d.ToUpperInvariant() is var up && up != d ? up : d.ToLowerInvariant(),
            "trailing-separator" => d + Path.DirectorySeparatorChar,
            "forward-slashes" => d.Replace('\\', '/'),
            "junction" => Junction(Path.Combine(_dir, "via-junction"), d),
            _ => throw new ArgumentOutOfRangeException(nameof(spelling)),
        };
        var s = _svc.Start(start, null, false);

        var seen = new List<WatchEvent>();
        for (var i = 0; i < 20; i++)
        {
            File.WriteAllText(Path.Combine(d, $"f{i}.txt"), "x");
            await Task.Delay(50);
            seen.AddRange(_svc.Poll(s.Id, 0));
            _svc.List().Single(x => x.Id == s.Id).Status.Should().Be("ok", $"poll {i} of a healthy session through '{spelling}'");
        }
        seen.AddRange(await PollUntil(_svc, s.Id, evs => evs.Any(e => e.Kind == "created"), EventWait));

        seen.Should().NotContain(e => e.Kind == "error");
        seen.Should().Contain(e => e.Kind == "created", "the session is really watching");
        var info = _svc.List().Single(x => x.Id == s.Id);
        info.Status.Should().Be("ok");
        info.LastError.Should().BeNull();
    }

    /// <summary>
    /// Stop releases every handle the session held on the directory: afterwards it can be opened
    /// exclusively (no other handle at all) and deleted at once. Before Stop the same exclusive open
    /// is refused, which shows the probe sees a held handle.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Stop_releases_the_directory_handle()
    {
        var d = Path.Combine(_dir, "released");
        Directory.CreateDirectory(d);
        var s = _svc.Start(d, null, false);
        CanOpenExclusively(d).Should().BeFalse("while watched, the directory has open handles");

        _svc.Stop(s.Id).Should().BeTrue();

        CanOpenExclusively(d).Should().BeTrue("after Stop no handle on the directory is left open");
        var delete = () => Directory.Delete(d);
        delete.Should().NotThrow();
        Directory.Exists(d).Should().BeFalse();
    }

    /// <summary>The same for a session failed by a move: Stop releases the moved directory's handle too.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Stop_of_a_session_failed_by_a_move_releases_the_handle()
    {
        var d = Path.Combine(_dir, "mv");
        var d2 = Path.Combine(_dir, "mv-2");
        Directory.CreateDirectory(d);
        var s = _svc.Start(d, null, false);
        Directory.Move(d, d2);
        _svc.Poll(s.Id, 0).Should().Contain(e => e.Kind == "error");

        _svc.Stop(s.Id).Should().BeTrue();

        CanOpenExclusively(d2).Should().BeTrue();
    }

    /// <summary>Disposing the service (process shutdown) releases every session's directory handle.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void Dispose_releases_every_directory_handle()
    {
        var a = Directory.CreateDirectory(Path.Combine(_dir, "da")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_dir, "db")).FullName;
        var svc = new WatchService();
        svc.Start(a, null, false);
        svc.Start(b, null, true);

        svc.Dispose();

        CanOpenExclusively(a).Should().BeTrue();
        CanOpenExclusively(b).Should().BeTrue();
    }

    // ---- review F4: a failed session's poll is never quiet -----------------------------------

    /// <summary>
    /// Once a session has failed, every poll ends with an <c>error</c> entry carrying LastError: the
    /// first (the buffered one) and every later one (synthetic), exactly one per poll. The session is
    /// listed as failed until it is stopped.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Every_poll_of_a_failed_session_ends_with_its_error()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));

        var batches = new[] { _svc.Poll(s.Id, 0), _svc.Poll(s.Id, 0), _svc.Poll(s.Id, 10) };

        foreach (var batch in batches)
        {
            batch.Should().ContainSingle(e => e.Kind == "error");
            batch[^1].Kind.Should().Be("error", "the error ends the batch");
            batch[^1].Path.Should().Be(_dir);
            batch[^1].Message.Should().Contain("Access is denied");
        }
        _svc.List().Should().ContainSingle(x => x.Id == s.Id).Which.Status.Should().Be("failed");
        _svc.Stop(s.Id).Should().BeTrue();
        var act = () => _svc.Poll(s.Id, 0);
        act.Should().Throw<KeyNotFoundException>();
    }

    /// <summary>
    /// The buffered error itself was pushed out of the ring (a later overflow into a ring of one):
    /// the poll still ends with the error, after the dropped entry and the overflow.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Failed_session_whose_error_left_the_ring_still_reports_it()
    {
        using var svc = new WatchService(ringCapacity: 1);
        var s = svc.Start(_dir, null, false);
        svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));
        svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("late overflow")));

        var batch = svc.Poll(s.Id, 0);

        batch.Select(e => e.Kind).Should().Equal("dropped", "overflow", "error");
        batch[^1].Message.Should().Contain("Access is denied");
    }

    /// <summary>
    /// A max smaller than the backlog: the batch that does not reach the buffered error still ends
    /// with one, and so does the batch that does (once, not twice).
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Failed_session_polled_in_small_batches_ends_every_batch_with_the_error()
    {
        var s = _svc.Start(_dir, null, false);
        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("o1")));
        _svc.DeliverError(s.Id, new ErrorEventArgs(new InternalBufferOverflowException("o2")));
        _svc.DeliverError(s.Id, new ErrorEventArgs(new Win32Exception(5)));

        var b1 = _svc.Poll(s.Id, 1);
        var b2 = _svc.Poll(s.Id, 1);
        var b3 = _svc.Poll(s.Id, 1);

        b1.Select(e => e.Kind).Should().Equal("overflow", "error");
        b1[0].Message.Should().Be("o1");
        b2.Select(e => e.Kind).Should().Equal("overflow", "error");
        b2[0].Message.Should().Be("o2");
        b3.Should().ContainSingle().Which.Kind.Should().Be("error");
        foreach (var b in new[] { b1, b2, b3 }) b[^1].Message.Should().Contain("Access is denied");
    }

    /// <summary>The real failure (the directory deleted): every poll after it still carries the error.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Deleted_directory_session_keeps_reporting_its_error()
    {
        var target = Path.Combine(_dir, "deleted-later");
        Directory.CreateDirectory(target);
        var s = _svc.Start(target, null, false);

        Directory.Delete(target, recursive: true);
        var first = await PollUntil(_svc, s.Id, evs => evs.Any(e => e.Kind == "error"), EventWait);
        first.Should().Contain(e => e.Kind == "error");
        var lastError = _svc.List().Single(x => x.Id == s.Id).LastError;
        lastError.Should().NotBeNullOrWhiteSpace();

        for (var i = 0; i < 2; i++)
        {
            var again = _svc.Poll(s.Id, 0);
            again.Should().ContainSingle(e => e.Kind == "error").Which.Message.Should().Be(lastError);
            again[^1].Kind.Should().Be("error");
        }
        _svc.List().Should().ContainSingle(x => x.Id == s.Id).Which.Status.Should().Be("failed");
    }

    // ---- review F5: the cap refusal names the failed sessions --------------------------------

    /// <summary>
    /// A failed session still counts against the cap until it is stopped, so the refusal says which
    /// of the counted ones are failed (they are the ones to stop first) — and only those.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void Cap_refusal_names_the_failed_sessions()
    {
        using var svc = new WatchService(maxSessions: 2);
        var healthy = svc.Start(_dir, null, false);
        var broken = svc.Start(_dir, null, false);
        svc.DeliverError(broken.Id, new ErrorEventArgs(new Win32Exception(5)));

        var act = () => svc.Start(_dir, null, false);

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("2 watch sessions are open").And.Contain("the limit is 2");
        message.Should().Contain(healthy.Id).And.Contain(broken.Id);
        message.Should().Contain($"(failed: {broken.Id})");
        message.Should().NotMatchRegex($@"failed:[^)]*\b{healthy.Id}\b", "the healthy session is not named as failed");
        svc.List().Should().HaveCount(2);
    }

    // ---- helpers --------------------------------------------------------------------------------

    /// <summary>Makes a directory junction at <paramref name="link"/> to <paramref name="target"/> (no elevation needed).</summary>
    private static string Junction(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit(30_000).Should().BeTrue();
        p.ExitCode.Should().Be(0, "mklink /J needs no elevation");
        Directory.Exists(link).Should().BeTrue();
        return link;
    }

    /// <summary>
    /// True when the directory can be opened with no sharing at all — which Windows refuses while any
    /// other handle on it is open.
    /// </summary>
    private static bool CanOpenExclusively(string directory)
    {
        using var handle = CreateFileW(directory, 0x0001 /* FILE_LIST_DIRECTORY */, 0 /* no sharing */,
            IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);
        return !handle.IsInvalid;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
