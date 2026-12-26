using System.IO.Enumeration;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class FileSystemService : IFileSystemService
{
    private readonly IFinalPathNative _finalPath;

    public FileSystemService() : this(Win32FinalPathNative.Instance) { }

    /// <summary>C-1 round 4d: the volume seam behind the containment check's canonical paths.</summary>
    internal FileSystemService(IFinalPathNative finalPath) => _finalPath = finalPath;

    /// <summary>E-9 test seam: the points <see cref="StageHook"/> is called at.</summary>
    internal enum Stage
    {
        /// <summary>file_edit: the file has been read and the edit computed; nothing written yet. Argument: the target path.</summary>
        EditRead,
        /// <summary>file_edit: the temp file is complete; the change check and the replace come next. Argument: the temp path.</summary>
        EditTempWritten,
        /// <summary>content search: a file that passed the name/size/date filters is about to be opened. Argument: its path.</summary>
        SearchFile,
        /// <summary>file_edit: the refusals have passed and the file is about to be opened and read. Argument: its path.</summary>
        EditOpen,
        /// <summary>content search: the walk is looking at an entry (a file or a folder, matching the name or not). Argument: its path.</summary>
        SearchEntry,
        /// <summary>find_duplicates: a file has been added to the candidate list. Argument: its path.</summary>
        DuplicateCandidate,
        /// <summary>find_duplicates: a candidate is about to be opened and hashed. Argument: its path.</summary>
        HashFile,
        /// <summary>file_edit: the change and identity checks have passed; the replace comes next. Argument: the target path.</summary>
        BeforeReplace,
        /// <summary>file_edit: the backup is open exclusively and its hash matched; the delete comes next. Argument: the backup path.</summary>
        BeforeBackupDelete,
        /// <summary>file_edit conflict recovery: our edit has been moved aside; restoring the other writer's content comes next. Argument: the target path.</summary>
        ConflictMovedAside,
        /// <summary>file_edit: the backup's shared-read hash matched; the exclusive open comes next. Argument: the backup path.</summary>
        BeforeBackupOpen,
    }

    /// <summary>P2-B test seam: the duplicate search's candidate budget (250,000 in production).</summary>
    internal int MaxDuplicateCandidates { get; init; } = 250_000;

    /// <summary>P2-B test seam: the duplicate search's hashing budget in bytes (4 GiB in production).</summary>
    internal long MaxDuplicateHashBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// P2 step 3 test seam: the non-overwriting move that restores the other writer's content from
    /// the backup during conflict recovery, as (backup, target). Production is
    /// <c>File.Move(backup, target, overwrite: false)</c>.
    /// </summary>
    internal Action<string, string> ConflictRestoreMove { get; init; } =
        static (backup, target) => File.Move(backup, target, overwrite: false);

    /// <summary>P2 step 3 test seam: how many per-file edit locks are held right now.</summary>
    internal int EditLockCount { get { lock (_editLocks) return _editLocks.Count; } }

    /// <summary>P2: what the shared walk does with a file entry.</summary>
    internal enum WalkSkip { None, Link, CloudOnly }

    /// <summary>
    /// P2 test seam (P2-X2): the per-file attribute rule of the shared walk. <paramref name="isLink"/>
    /// is consulted for a reparse point only. A file whose data is not on disk is
    /// <see cref="WalkSkip.CloudOnly"/> whether or not it is a reparse point.
    /// </summary>
    internal static WalkSkip ClassifyFile(FileAttributes attributes, Func<bool> isLink) =>
        (attributes & NotOnDisk) != 0 ? WalkSkip.CloudOnly
        : (attributes & FileAttributes.ReparsePoint) != 0 && isLink() ? WalkSkip.Link
        : WalkSkip.None;

    /// <summary>E-9 test seam: called at each <see cref="Stage"/>; null in production.</summary>
    internal Action<Stage, string>? StageHook { get; init; }

    /// <summary>E-9 test seam: the content search's per-line regex timeout (2 s in production).</summary>
    internal TimeSpan ContentMatchTimeout { get; init; } = ContentSearch.MatchTimeout;

    /// <summary>
    /// E-9 R2 test seam: the replace step of <c>file_edit</c> as (source = the temp file,
    /// destination = the target, backup = <c>~wmcp-&lt;16 hex&gt;.bak</c> beside it). Production is
    /// <c>File.Replace</c>; a test swaps in a replace that fails part-way (error 1176 / 1177 shapes).
    /// </summary>
    internal Action<string, string, string?> ReplaceFile { get; init; } =
        static (source, destination, backup) => File.Replace(source, destination, backup, ignoreMetadataErrors: true);

    public async Task<string> ReadTextAsync(string path, long maxBytes, string encoding, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        if (info.Length > maxBytes)
            throw new InvalidOperationException($"File size {info.Length} exceeds max_bytes {maxBytes}");
        var enc = ResolveEncoding(encoding, info);
        return await File.ReadAllTextAsync(path, enc, ct);
    }

    /// <summary>C-1: the file decoded as <see cref="ReadTextAsync"/> does, then cut by <see cref="LineWindow"/>.</summary>
    public async Task<TextWindow> ReadLinesAsync(string path, long maxBytes, string encoding, int offsetLines, int limitLines, CancellationToken ct = default)
    {
        var text = await ReadTextAsync(path, maxBytes, encoding, ct);
        return LineWindow.Slice(text, offsetLines, limitLines);
    }

    public async Task<byte[]> ReadBytesAsync(string path, long maxBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        if (info.Length > maxBytes)
            throw new InvalidOperationException($"File size {info.Length} exceeds max_bytes {maxBytes}");
        return await File.ReadAllBytesAsync(path, ct);
    }

    public async Task WriteTextAsync(string path, string content, string encoding, bool append, bool createParents, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var enc = encoding.ToLowerInvariant() switch
        {
            "utf-16" => Encoding.Unicode,
            "ascii" => Encoding.ASCII,
            _ => new UTF8Encoding(false)   // utf-8, no BOM
        };

        // C-1: the parent directory is created unless the caller said not to, in which case a
        // missing one is refused naming the flag that would allow it.
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            if (!createParents)
                throw new DirectoryNotFoundException(
                    $"Directory '{directory}' does not exist; pass create_parents:true to create it");
            Directory.CreateDirectory(directory);
        }

        if (append)
        {
            // An append must not rewrite the file, so no temp-file rename here.
            await File.AppendAllTextAsync(path, content, enc, ct);
            return;
        }

        var tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tmp, content, enc, ct);
            // Atomic rename with retry on Windows EBUSY.
            for (int i = 0; ; i++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (IOException) when (i < 2)
                {
                    await Task.Delay(50 * (i + 1), ct);
                }
            }
        }
        catch
        {
            // Round 4: whatever stopped the rename — the third IOException, an access-denied
            // target, a cancel during the retry delay — the temp file must not be left beside it.
            try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
            throw;
        }
    }

    public Task<FileInfoDto> GetInfoAsync(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        FileSystemInfo info = Directory.Exists(path)
            ? new DirectoryInfo(path)
            : new FileInfo(path);
        var size = info is FileInfo fi ? fi.Length : 0;
        return Task.FromResult(new FileInfoDto(
            Path: info.FullName,
            Size: size,
            Created: info.CreationTimeUtc,
            Modified: info.LastWriteTimeUtc,
            Accessed: info.LastAccessTimeUtc,
            Attributes: info.Attributes.ToString(),
            IsDirectory: info is DirectoryInfo));
    }

    /// <summary>
    /// P2 (WMCP-09): the name search over the shared walk (<see cref="Walk"/>): links are not
    /// followed, unreadable folders and cloud-only files are passed over and counted, and the hits
    /// stop at <paramref name="maxResults"/>. With <paramref name="findDuplicates"/> the bounds are
    /// applied in the P2-B order: candidate budget, hashing budget, then whole groups up to
    /// <paramref name="maxResults"/>.
    /// </summary>
    public Task<FileSearchResult> SearchAsync(string root, string? pattern, long? minSize, DateTime? modifiedSince, bool findDuplicates, int maxResults, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireUtc(modifiedSince);
        if (maxResults < 1)
            throw new ArgumentException($"maxResults must be at least 1, got {maxResults}", nameof(maxResults));
        var (directory, glob) = SplitPattern(root, pattern);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Directory '{root}' does not exist");

        // The walk and the hashing are synchronous I/O: keep them off the caller's thread.
        return Task.Run(() => findDuplicates
            ? SearchDuplicates(directory, glob, minSize, modifiedSince, maxResults, ct)
            : SearchNames(directory, glob, minSize, modifiedSince, maxResults, ct), ct);
    }

    /// <summary>
    /// P2: every file the search walk yields, streamed: no cap, no hit list held. Links and
    /// cloud-only files are passed over exactly as the search passes over them.
    /// </summary>
    public IAsyncEnumerable<FileSearchHit> EnumerateAsync(string root, string? pattern, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (directory, glob) = SplitPattern(root, pattern);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Directory '{root}' does not exist");
        return new WalkStream(this, directory, glob, ct);
    }

    /// <summary>
    /// <see cref="EnumerateAsync"/>'s sequence: the synchronous walk, started off the caller's
    /// thread, with the method's token and the enumerator's token both observed on every entry.
    /// </summary>
    private sealed class WalkStream(FileSystemService owner, string directory, string glob, CancellationToken ct) : IAsyncEnumerable<FileSearchHit>
    {
        public IAsyncEnumerator<FileSearchHit> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Enumerator(owner, directory, glob, ct, cancellationToken);

        private sealed class Enumerator : IAsyncEnumerator<FileSearchHit>
        {
            private readonly CancellationTokenSource? _linked;
            private readonly IEnumerator<WalkEntry> _walk;
            private bool _started;

            public Enumerator(FileSystemService owner, string directory, string glob, CancellationToken first, CancellationToken second)
            {
                var token = first;
                if (second.CanBeCanceled && second != first)
                {
                    _linked = CancellationTokenSource.CreateLinkedTokenSource(first, second);
                    token = _linked.Token;
                }
                _walk = owner.Walk(directory, glob, new WalkCounts(), token).GetEnumerator();
            }

            public FileSearchHit Current { get; private set; } = null!;

            public async ValueTask<bool> MoveNextAsync()
            {
                if (!_started)
                {
                    _started = true;
                    await Task.Yield();   // the walk is synchronous: never run it on the caller's thread
                }
                while (_walk.MoveNext())
                {
                    var entry = _walk.Current;
                    if (entry.Skip != WalkSkip.None) continue;   // passed over exactly as the search passes over it
                    Current = new FileSearchHit(entry.Path, entry.Length, entry.Modified);
                    return true;
                }
                return false;
            }

            public ValueTask DisposeAsync()
            {
                _walk.Dispose();
                _linked?.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private FileSearchResult SearchNames(string directory, string glob, long? minSize, DateTime? since, int maxResults, CancellationToken ct)
    {
        var counts = new WalkCounts();
        var hits = new List<FileSearchHit>();
        bool truncated = false;
        foreach (var entry in Walk(directory, glob, counts, ct))
        {
            if (!Passes(entry, minSize, since) || !Kept(entry, counts)) continue;
            if (hits.Count == maxResults)
            {
                truncated = true;   // one more than the cap exists: exactly maxResults is not truncated
                break;
            }
            hits.Add(new FileSearchHit(entry.Path, entry.Length, entry.Modified));
        }
        return new FileSearchResult(hits.ToArray(), truncated, maxResults, counts.ToSkips(),
            truncated ? new SearchCoverage("maxResults", hits.Count, 0) : null);
    }

    private FileSearchResult SearchDuplicates(string directory, string glob, long? minSize, DateTime? since, int maxResults, CancellationToken ct)
    {
        var counts = new WalkCounts();
        string? stoppedBy = null;

        // Budget 1: candidates. The walk stops; what was collected is still grouped and hashed.
        var candidates = new List<FileSearchHit>();
        foreach (var entry in Walk(directory, glob, counts, ct))
        {
            if (!Passes(entry, minSize, since) || !Kept(entry, counts)) continue;
            if (candidates.Count >= MaxDuplicateCandidates)
            {
                stoppedBy = "candidateBudget";
                break;
            }
            candidates.Add(new FileSearchHit(entry.Path, entry.Length, entry.Modified));
            StageHook?.Invoke(Stage.DuplicateCandidate, entry.Path);
        }

        // Budget 2: bytes hashed. Only size groups of two or more are hashed, and a size group
        // that is not hashed to the end contributes nothing: no group from a partial hash.
        long hashed = 0;
        var groups = new List<List<FileSearchHit>>();
        var buffer = new byte[64 * 1024];
        foreach (var sizeGroup in candidates.GroupBy(h => h.Size).Where(g => g.Skip(1).Any()))
        {
            var byHash = new Dictionary<string, List<FileSearchHit>>(StringComparer.Ordinal);
            bool overBudget = false;
            foreach (var hit in sizeGroup)
            {
                ct.ThrowIfCancellationRequested();
                StageHook?.Invoke(Stage.HashFile, hit.Path);
                // The walk can be well ahead of the hashing: look at the file again right before
                // it is opened, so one that has become cloud-only or a link since is not
                // downloaded or followed (as the content search does). Two steps: this narrows
                // the window, it cannot close it.
                FileAttributes now;
                try
                {
                    now = File.GetAttributes(hit.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    counts.Inaccessible++;   // gone or denied since the walk saw it
                    continue;
                }
                var path = hit.Path;
                switch (ClassifyFile(now, () => IsLink(path)))
                {
                    case WalkSkip.Link: counts.Links++; continue;
                    case WalkSkip.CloudOnly: counts.CloudOnly++; continue;
                }
                var digest = HashCandidate(hit.Path, buffer, ref hashed, MaxDuplicateHashBytes, ct, out overBudget);
                if (overBudget) break;
                if (digest is null)
                {
                    counts.Inaccessible++;   // locked, denied, or gone since the walk saw it
                    continue;
                }
                if (!byHash.TryGetValue(digest, out var same)) byHash[digest] = same = [];
                same.Add(hit);
            }
            if (overBudget)
            {
                stoppedBy = "hashBudget";
                break;
            }
            groups.AddRange(byHash.Values.Where(g => g.Count > 1));   // insertion order: the walk's
        }

        // Bound 3: maxResults applies last, to whole groups, never to candidates. A group that
        // does not fit in the room left is skipped over, not a stop: one oversized group (every
        // empty file, say) must not hide the smaller groups after it.
        var hits = new List<FileSearchHit>();
        foreach (var group in groups)
        {
            if (hits.Count + group.Count > maxResults)
            {
                stoppedBy ??= "maxResults";
                continue;
            }
            hits.AddRange(group);
        }

        return new FileSearchResult(hits.ToArray(), stoppedBy is not null, maxResults, counts.ToSkips(),
            stoppedBy is null ? null : new SearchCoverage(stoppedBy, candidates.Count, hashed));
    }

    /// <summary>
    /// P2-B: SHA-256 of one candidate, read a buffer at a time so the token and the byte budget are
    /// both checked as it goes. Null when the file cannot be opened or read; <paramref name="overBudget"/>
    /// when the budget ran out before the end of the file.
    /// </summary>
    private static string? HashCandidate(string path, byte[] buffer, ref long hashed, long budget, CancellationToken ct, out bool overBudget)
    {
        overBudget = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (hashed >= budget)
                {
                    overBudget = true;
                    return null;
                }
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                hashed += read;
                hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;   // one unreadable file must not abort the whole duplicate search
        }
    }

    private static bool Passes(WalkEntry entry, long? minSize, DateTime? since) =>
        !(minSize is { } min && entry.Length < min) && !(since is { } cutoff && entry.Modified < cutoff);

    /// <summary>Counts a link or cloud-only file the filters chose, and says whether to keep it.</summary>
    private static bool Kept(WalkEntry entry, WalkCounts counts)
    {
        switch (entry.Skip)
        {
            case WalkSkip.Link: counts.Links++; return false;
            case WalkSkip.CloudOnly: counts.CloudOnly++; return false;
            default: return true;
        }
    }

    /// <summary>P2 step 2: the service compares instants; a cutoff of any other kind is a caller bug.</summary>
    private static void RequireUtc(DateTime? cutoff)
    {
        if (cutoff is { Kind: not DateTimeKind.Utc } c)
            throw new ArgumentException(
                $"The modified-since cutoff must be a UTC instant (DateTimeKind.Utc), got {c.Kind} '{c:O}'.", "modifiedSince");
    }

    /// <summary>
    /// A name pattern may name a folder under the root ('sub\*.txt', as Directory.EnumerateFiles
    /// allowed): the folder joins the root and the rest is the name glob.
    /// </summary>
    private static (string Directory, string Glob) SplitPattern(string root, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return (root, "*");
        // A drive ('C:*.txt' is relative to C:'s current folder) or a stream name ('a.txt:s') is
        // never a name glob: refused like a rooted pattern, not silently matched against nothing.
        if (pattern.Contains(':') || Path.IsPathRooted(pattern))
            throw new ArgumentException($"'pattern' must be a name glob relative to root, got '{pattern}'; put the folder in root.", "pattern");
        if (pattern.AsSpan().IndexOfAny('\\', '/') < 0) return (root, NameGlob(pattern));
        var folder = Path.GetDirectoryName(pattern);
        var glob = Path.GetFileName(pattern);
        return (string.IsNullOrEmpty(folder) ? root : Path.Combine(root, folder), NameGlob(glob));
    }

    /// <summary>'.' meant every file to Directory.EnumerateFiles, and still does; empty is every file too.</summary>
    private static string NameGlob(string glob) => glob is "" or "." ? "*" : glob;

    /// <summary>What the shared walk passed over, counted where the caller can see it.</summary>
    private sealed class WalkCounts
    {
        public int Inaccessible, Links, CloudOnly;
        public SearchSkips ToSkips() => new(Inaccessible, Links, CloudOnly);
    }

    private readonly record struct WalkEntry(string Path, long Length, DateTime Modified, WalkSkip Skip);

    /// <summary>
    /// P2 step 1: the one walk behind the name search, the duplicate search, the content search
    /// and <see cref="EnumerateAsync"/>. Every file whose name matches is yielded with its
    /// <see cref="WalkSkip"/>; the caller decides what to count. Directory links are not entered
    /// (counted under links). A folder that cannot be listed is passed over and counted.
    /// </summary>
    private IEnumerable<WalkEntry> Walk(string directory, string glob, WalkCounts counts, CancellationToken ct)
    {
        // The root was checked by the caller, but a folder named in the pattern was not, and
        // either can go between that check and here: refused naming it, as Directory.EnumerateFiles
        // did - an empty result would make a typo look like "no files".
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Directory '{directory}' does not exist");
        using var walker = new Walker(directory, FileSystemName.TranslateWin32Expression(glob), counts, StageHook, ct);
        while (walker.MoveNext()) yield return walker.Current;
    }

    private sealed class Walker : FileSystemEnumerator<WalkEntry>
    {
        private readonly string _glob;
        private readonly WalkCounts _counts;
        private readonly Action<Stage, string>? _hook;
        private readonly CancellationToken _ct;

        public Walker(string directory, string glob, WalkCounts counts, Action<Stage, string>? hook, CancellationToken ct)
            : base(directory, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                // Not ignored: every folder that cannot be listed reaches ContinueOnError, which counts it.
                IgnoreInaccessible = false,
                AttributesToSkip = 0,   // hidden and system files are walked
                ReturnSpecialDirectories = false,
            })
        {
            _glob = glob;
            _counts = counts;
            _hook = hook;
            _ct = ct;
            _opened = true;
        }

        /// <summary>
        /// False while the base constructor runs, which is when the folder the walk starts in is
        /// opened: an error there is the caller's to see (the runtime's UnauthorizedAccess /
        /// DirectoryNotFound naming it), never a count - and the fields above are not set yet.
        /// </summary>
        private readonly bool _opened;

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            _hook?.Invoke(Stage.SearchEntry, entry.ToFullPath());
            // Every entry, not only the files the name matches: a walk that finds nothing must
            // still stop when the caller cancels.
            _ct.ThrowIfCancellationRequested();
            return !entry.IsDirectory && FileSystemName.MatchesWin32Expression(_glob, entry.FileName, ignoreCase: true);
        }

        // A junction or directory symlink is not followed: a loop must not run the walk until the
        // path is too long (P2-X1). A reparse folder that is not a link (OneDrive) is walked.
        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0 || !IsDirectoryLink(entry.ToFullPath())) return true;
            _counts.Links++;
            return false;
        }

        protected override WalkEntry TransformEntry(ref FileSystemEntry entry)
        {
            var path = entry.ToFullPath();
            return new WalkEntry(path, entry.Length, entry.LastWriteTimeUtc.UtcDateTime,
                ClassifyFile(entry.Attributes, () => IsLink(path)));
        }

        protected override bool ContinueOnError(int error)
        {
            if (!_opened) return false;
            _counts.Inaccessible++;
            return true;
        }
    }

    public async Task<string> HashFileAsync(string path, string algorithm = "sha256", CancellationToken ct = default)
    {
        using System.Security.Cryptography.HashAlgorithm hasher = algorithm.ToLowerInvariant() switch
        {
            "sha256" => System.Security.Cryptography.SHA256.Create(),
            "sha1" => System.Security.Cryptography.SHA1.Create(),
            "md5" => System.Security.Cryptography.MD5.Create(),
            _ => throw new ArgumentException($"Unknown algorithm '{algorithm}'; expected sha256|sha1|md5")
        };
        await using var stream = File.OpenRead(path);
        var hash = await hasher.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // C-1 (roadmap R2): copy and move refuse an existing destination unless told to replace it;
    // delete refuses a non-empty directory unless told to take the tree. Each refusal names the
    // flag that would allow it, so the caller fixes the call instead of guessing.
    //
    // Round 4 (review-agent): every check runs before anything is touched — the source must
    // exist, a volume root is never a source or a destination, the two paths are canonicalised
    // (\\?\ stripped, links resolved) before the containment check — and an existing destination
    // is never deleted up front: it is moved aside, the operation runs, and only success removes
    // the aside; any failure or cancel removes the partial result and puts the aside back.

    public Task CopyAsync(string src, string dst, bool overwrite, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RefuseRootsAndSelfContainment(src, dst);
        RequireSource(src);
        RefuseExistingDestination(dst, overwrite);

        var aside = Aside.Take(dst);
        var created = new List<string>();
        try
        {
            CreateParent(dst, created);
            if (Directory.Exists(src))
                CopyDirectory(src, dst, ct);
            else
                File.Copy(src, dst, overwrite: true);
        }
        catch (Exception ex)
        {
            RollBack(aside, created, ex);
            throw;
        }
        aside.Commit();   // after the try: a failure here must not run Restore over a finished copy
        return Task.CompletedTask;
    }

    /// <summary>
    /// The one rollback for copy and move: put the destination back; when that is not possible,
    /// the caller's failure goes out wrapped so the message says so (<see cref="Aside.NotRestored"/>);
    /// otherwise the caller's own <c>throw;</c> re-raises it unchanged.
    /// </summary>
    private static void RollBack(Aside aside, List<string> created, Exception cause)
    {
        var restored = aside.Restore();
        RemoveCreated(created);   // on every failure path, including the one that could not restore (round 4e)
        if (!restored) throw aside.NotRestored(cause);
    }

    /// <summary>Round 4d: a cause without terminal punctuation still reads as two sentences.</summary>
    internal static string TwoSentences(string cause, string tail)
    {
        var first = cause.Trim();
        if (first.Length == 0) return tail;
        if (!".!?:;…".Contains(first[^1])) first += ".";
        return first + " " + tail;
    }

    public Task MoveAsync(string src, string dst, bool overwrite, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RefuseRootsAndSelfContainment(src, dst);
        RequireSource(src);
        RefuseExistingDestination(dst, overwrite);

        var aside = Aside.Take(dst);
        bool copiedAcrossVolumes = false;
        var created = new List<string>();
        try
        {
            CreateParent(dst, created);
            if (!Directory.Exists(src))
            {
                File.Move(src, dst);   // handles a cross-volume move itself
            }
            else
            {
                try
                {
                    Directory.Move(src, dst);
                }
                catch (IOException) when (!SameRoot(src, dst))
                {
                    // Directory.Move refuses a different volume: copy now, remove the source
                    // only once the copy is complete and the aside is gone (below).
                    CopyDirectory(src, dst, ct);
                    copiedAcrossVolumes = true;
                }
            }
        }
        catch (Exception ex)
        {
            RollBack(aside, created, ex);
            throw;
        }
        try
        {
            aside.Commit();
        }
        catch (InvalidOperationException ex) when (copiedAcrossVolumes)
        {
            // Round 4c: the source has not been removed yet, so this is not a finished move.
            throw new InvalidOperationException(
                $"Move of '{src}' to '{dst}' did not complete: the copy landed at '{dst}', but the previous " +
                $"destination could not be removed ({ex.Message}); the source is still at '{src}' and nothing was deleted from it.", ex);
        }

        if (copiedAcrossVolumes)
        {
            // Round 4b: the destination is complete, so nothing is ever in zero places — a source
            // that cannot be fully removed is reported, and what remains stays where it was.
            try
            {
                DeleteTree(src);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"Moved '{src}' to '{dst}' (the copy is complete) but the source could not be fully removed: " +
                    $"{ex.Message} What remains is still at '{src}'.", ex);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// A missing destination parent is created, for a file as for a directory copy. Returns the
    /// directories this call created, shallowest first, so a failure can take them away again
    /// (round 4d) without touching a parent that was already there.
    /// </summary>
    private static void CreateParent(string dst, List<string> created)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dst)));
        if (string.IsNullOrEmpty(parent) || Directory.Exists(parent)) return;

        var missing = new Stack<string>();
        for (var p = parent; !string.IsNullOrEmpty(p) && !Directory.Exists(p); p = Path.GetDirectoryName(p))
            missing.Push(p);
        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            Directory.CreateDirectory(dir);
            created.Add(dir);   // recorded as made, so a chain that fails part-way is still undone (round 4e)
        }
    }

    /// <summary>Removes the parents a failed copy or move created, deepest first and only while empty.</summary>
    private static void RemoveCreated(List<string> created)
    {
        for (int i = created.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(created[i]) && !Directory.EnumerateFileSystemEntries(created[i]).Any())
                    Directory.Delete(created[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left in place; the original failure is what the caller hears about.
            }
        }
    }

    public Task DeleteAsync(string path, bool recursive, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(PlainPath(path, nameof(path)));
        if (IsRoot(full))
            throw new InvalidOperationException($"'{path}' is a volume root and cannot be deleted");

        if (Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                // A junction or directory symlink: the link goes, its target is not touched and
                // is never enumerated through — so no recursive is needed either.
                Directory.Delete(path, recursive: false);
                return Task.CompletedTask;
            }
            if (!recursive && Directory.EnumerateFileSystemEntries(path).Any())
                throw new InvalidOperationException(
                    $"'{path}' is a directory that is not empty; pass recursive:true to delete the whole tree");
            DeleteTree(path, ct);   // an empty directory too: the remover clears a read-only bit and removes it
        }
        else if (File.Exists(path))
        {
            DeleteTarget(path);   // clears a read-only bit first: the caller confirmed the delete
        }
        // A path that is not there (its parent may be missing too) is a no-op; the tool says so.
        return Task.CompletedTask;
    }

    /// <summary>
    /// Round 4b: the one tree remover. A directory reparse point (junction, symlink) goes as a
    /// link without being descended into — its target is never touched; the read-only attribute
    /// is cleared on files first (the caller confirmed the delete; a read-only file is not a
    /// second gate); files go, then directories. Used by <c>delete recursive:true</c>, the aside's
    /// commit and restore, and the cross-volume source removal, so none of them trips on the
    /// framework's recursive delete refusing a junction or a read-only file.
    /// </summary>
    private static void DeleteTree(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var dir = new DirectoryInfo(path);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            dir.Delete();
            return;
        }
        foreach (var file in dir.EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                file.Attributes &= ~FileAttributes.ReadOnly;
            file.Delete();
        }
        foreach (var sub in dir.EnumerateDirectories())
            DeleteTree(sub.FullName, ct);
        if ((dir.Attributes & FileAttributes.ReadOnly) != 0)
            dir.Attributes &= ~FileAttributes.ReadOnly;
        dir.Delete();
    }

    /// <summary>Removes whatever is at <paramref name="path"/>: a tree through <see cref="DeleteTree"/>, a file with its read-only bit cleared.</summary>
    private static void DeleteTarget(string path)
    {
        if (Directory.Exists(path))
        {
            DeleteTree(path);
        }
        else if (File.Exists(path))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
    }

    // ---- the checks, in the order the verbs run them ------------------------------------------

    /// <summary>
    /// The first check on every copy and move: a volume or share root as either end, the same
    /// path, a destination inside the source (a copy into its own subtree recurses into what it
    /// just created until the path length runs out; with <c>overwrite</c> the aside step would
    /// take part of the source), or a destination that contains the source (replacing it would
    /// delete what is being copied). Both paths are canonical first — see <see cref="Canonical"/>
    /// — and compared segment-wise, so <c>pre</c> and <c>prefix</c> are unrelated.
    /// </summary>
    private void RefuseRootsAndSelfContainment(string src, string dst)
    {
        var srcFull = Path.GetFullPath(PlainPath(src, nameof(src)));
        var dstFull = Path.GetFullPath(PlainPath(dst, nameof(dst)));
        if (IsRoot(srcFull))
            throw new InvalidOperationException($"'{src}' is a volume root; a whole volume cannot be the source of a copy or move");
        if (IsRoot(dstFull))
            throw new InvalidOperationException($"'{dst}' is a volume root and cannot be the destination of a copy or move");

        var s = Canonical(srcFull);
        var d = Canonical(dstFull);
        if (IsRoot(s))
            throw new InvalidOperationException($"'{src}' resolves to the volume root '{s}'; a whole volume cannot be the source of a copy or move");
        if (IsRoot(d))
            throw new InvalidOperationException($"'{dst}' resolves to the volume root '{d}' and cannot be the destination of a copy or move");

        // Round 4e: three spellings of each end — as written, canonical, and the literal place
        // (canonical parent plus the leaf as written). A destination that is itself a link
        // inside the source resolves to its target outside it, but its literal place is inside,
        // and that is where the copy would land once the aside had moved the link away.
        string[] sources = [Path.TrimEndingDirectorySeparator(srcFull), s, LiteralPlace(srcFull)];
        string[] destinations = [Path.TrimEndingDirectorySeparator(dstFull), d, LiteralPlace(dstFull)];
        foreach (var a in sources)
        {
            foreach (var b in destinations)
            {
                if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"'{src}' and '{dst}' are the same path");
                if (IsInside(b, a))
                    throw new InvalidOperationException(
                        $"'{dst}' is inside the source '{src}'; a copy or move into its own subtree is refused");
                if (IsInside(a, b))
                    throw new InvalidOperationException(
                        $"'{dst}' contains the source '{src}'; replacing it would delete what is being copied");
            }
        }
    }

    /// <summary>The canonical parent with the last segment as written: where the path literally sits, links at the leaf unresolved.</summary>
    private string LiteralPlace(string full)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent)) return trimmed;
        return Path.Combine(PathCanonical.Canonical(parent, _finalPath), Path.GetFileName(trimmed));
    }

    private static void RequireSource(string src)
    {
        if (!File.Exists(src) && !Directory.Exists(src))
            throw new FileNotFoundException($"Source '{src}' does not exist", src);
    }

    private static void RefuseExistingDestination(string dst, bool overwrite)
    {
        if (!overwrite && (File.Exists(dst) || Directory.Exists(dst)))
            throw new InvalidOperationException($"'{dst}' already exists; pass overwrite:true to replace it");
    }

    /// <summary>
    /// The <c>\\?\</c> and <c>\\?\UNC\</c> forms skip normalisation; compare the plain form. Every
    /// spelling counts — <c>GetFullPath</c> turns <c>//?/</c> into <c>\\?\</c> too (round 4b).
    /// </summary>
    /// <summary>
    /// Round 4d: the plain absolute form or a refusal. <c>\\?\C:</c> and <c>\\?\C:relative</c>
    /// strip to a drive reference, which is the current directory on that drive, not a path;
    /// <c>\\?\Volume{…}\</c> has no plain form and is kept (and refused as a root by the caller).
    /// </summary>
    private static string PlainPath(string path, string name)
    {
        var p = StripExtendedPrefix(path);
        if (p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return p;
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(p))
            throw new ArgumentException($"'{path}' is not a plain absolute path", name);
        return p;
    }

    private static string StripExtendedPrefix(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + p[8..];
        // Round 4c: only a drive path follows the prefix in the plain form; \\?\Volume{…}\ has no
        // plain spelling and is left as it is (it is a root, and refused as one).
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) && p.Length >= 6 && char.IsLetter(p[4]) && p[5] == ':')
            return p[4..];
        return p;
    }

    /// <summary>A volume or share root however it is spelled: <c>C:\</c>, <c>\\host\share</c>, <c>\\host\share\</c> (round 4c: trimmed forms compared).</summary>
    private static bool IsRoot(string full)
    {
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return false;
        return string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(full), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether <c>Directory.Move</c> can rename between the two: only when the roots agree both
    /// as written (the framework refuses a textual mismatch, so a <c>subst</c> alias of one volume
    /// must take the copy-then-delete path — round 4f) and canonically (a junction to another
    /// volume must too — round 4e).
    /// </summary>
    private bool SameRoot(string a, string b)
    {
        var aFull = Path.GetFullPath(StripExtendedPrefix(a));
        var bFull = Path.GetFullPath(StripExtendedPrefix(b));
        bool asWritten = string.Equals(Path.GetPathRoot(aFull), Path.GetPathRoot(bFull), StringComparison.OrdinalIgnoreCase);
        bool canonical = string.Equals(
            Path.GetPathRoot(PathCanonical.Canonical(aFull, _finalPath)),
            Path.GetPathRoot(PathCanonical.Canonical(bFull, _finalPath)),
            StringComparison.OrdinalIgnoreCase);
        return asWritten && canonical;
    }

    /// <summary><paramref name="child"/> is strictly below <paramref name="parent"/>, segment-wise.</summary>
    private static bool IsInside(string child, string parent)
    {
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A full path with every existing ancestor that is a reparse point resolved to its final
    /// target, so <c>C:\j\x</c> with <c>C:\j → C:\a</c> compares as <c>C:\a\x</c>. Segments past
    /// the last existing one are appended as written. A link that cannot be resolved (a cycle,
    /// too many levels) refuses the call rather than guessing.
    /// </summary>
    private string Canonical(string full)
    {
        RefuseLeafLinkToRoot(full);
        return PathCanonical.Canonical(full, _finalPath);
    }

    /// <summary>
    /// The one thing the final path cannot tell: whether the path's own last segment is a link
    /// to a volume root (the final path of a link to a <c>subst</c> drive is the underlying
    /// directory). Walks that chain hop by hop; a loop or an absurd chain is refused too.
    /// </summary>
    private static void RefuseLeafLinkToRoot(string full)
    {
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var segments = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists)
            {
                for (int j = i + 1; j < segments.Length; j++) current = Path.Combine(current, segments[j]);
                break;
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0) continue;
            // Round 4b/4c: a link to a volume root is the root — but only when the link is the
            // path itself; an ancestor that is a root link makes the rest an ordinary path on
            // that volume. The chain is walked hop by hop because the final target of a link to
            // a subst drive is the underlying directory, not the root.
            bool isLeaf = i == segments.Length - 1;
            FileSystemInfo hop = info;
            string? resolved = null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { hop.FullName };
            try
            {
                while (true)
                {
                    var next = hop.ResolveLinkTarget(returnFinalTarget: false);
                    if (next is null) break;
                    if (isLeaf && IsRoot(next.FullName))
                        throw new InvalidOperationException(
                            $"'{full}' is a link to the volume root '{next.FullName}'; a whole volume cannot be copied, moved or deleted");
                    // A cycle (A → B → A) or an absurd chain cannot be resolved; refuse rather than guess.
                    if (!seen.Add(next.FullName) || seen.Count > 32)
                        throw new IOException($"the link chain at '{next.FullName}' loops or is too deep");
                    resolved = next.FullName;
                    if ((next.Attributes & FileAttributes.ReparsePoint) == 0 || !next.Exists) break;
                    hop = next;
                }
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException($"'{full}' goes through a link that cannot be resolved ({ex.Message}); refusing", ex);
            }
            if (resolved is not null) current = resolved;
        }
    }

    /// <summary>
    /// Copies a tree. Does not descend into a directory reparse point (a junction or symlink)
    /// and does not recreate it: a self-referencing junction would copy itself until the reparse
    /// limit, and one pointing outside the tree would copy that tree in. Observes the token
    /// before every directory as well as every file.
    /// </summary>
    private static void CopyDirectory(string src, string dst, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(src))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)), ct);
        }
    }

    /// <summary>
    /// Round 4: an existing destination is moved to a sibling (<c>&lt;dst&gt;.replaced.&lt;guid&gt;</c>)
    /// for the duration of the operation. <see cref="Commit"/> removes it; <see cref="Restore"/>
    /// removes whatever partial result is at the destination and puts it back. A destination
    /// that did not exist has no aside, and a failed operation still removes the partial result.
    /// </summary>
    private sealed class Aside
    {
        private readonly string _dst;
        private readonly string? _aside;

        private Aside(string dst, string? aside) { _dst = dst; _aside = aside; }

        public static Aside Take(string dst)
        {
            if (!Directory.Exists(dst) && !File.Exists(dst))
                return new Aside(dst, null);
            var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dst));
            var aside = trimmed + ".replaced." + Guid.NewGuid().ToString("N");
            if (Directory.Exists(dst)) Directory.Move(dst, aside);
            else File.Move(dst, aside);
            return new Aside(dst, aside);
        }

        /// <summary>
        /// Removes the aside once the operation has succeeded. Never called from a failure path
        /// (round 4b): a Commit that cannot remove the aside reports where it is and leaves the
        /// finished result in place.
        /// </summary>
        public void Commit()
        {
            if (_aside is null) return;
            try
            {
                DeleteTarget(_aside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"'{_dst}' was replaced, but the previous destination could not be removed and remains at " +
                    $"'{_aside}': {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Best effort, and never throws: it runs inside a <c>catch</c> whose <c>throw;</c> must
        /// carry the original failure, not a second one from here. A partial result that cannot
        /// be removed, or an aside that cannot be moved back, is left where it is — the aside's
        /// name (<c>&lt;dst&gt;.replaced.&lt;guid&gt;</c>) beside the destination is the trace.
        /// </summary>
        public bool Restore()
        {
            bool partialRemoved;
            try
            {
                DeleteTarget(_dst);
                partialRemoved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The partial result could not be removed; the put-back below still runs if the
                // name is free.
                partialRemoved = false;
            }
            if (_aside is null) return partialRemoved;
            try
            {
                if (Directory.Exists(_aside)) Directory.Move(_aside, _dst);
                else File.Move(_aside, _dst);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The aside stays beside the destination under its .replaced. name.
                return false;
            }
        }

        /// <summary>Round 4c: the caller's failure, wrapped so the message says the destination is not as it was and where the previous content is.</summary>
        public InvalidOperationException NotRestored(Exception cause) =>
            new(
                TwoSentences(cause.Message, _aside is null
                    ? $"A partial result could not be removed and was left at '{_dst}'."
                    : $"The destination '{_dst}' could not be put back as it was; its previous content is at '{_aside}'."),
                cause);
    }

    /// <summary>
    /// C-1 (roadmap R3): the entries with their type and size. <paramref name="pattern"/> is a
    /// name glob (<c>*</c>, <c>?</c>, case-insensitive) applied to files and directories alike;
    /// hidden and system entries are skipped unless asked for, and a skipped directory is not
    /// descended into; an inaccessible entry is skipped rather than failing the listing.
    /// </summary>
    /// <remarks>
    /// Round 4: the walk observes the token before every entry and stops at
    /// <paramref name="maxEntries"/> — a recursive listing of <c>C:\Windows</c> was 160 000
    /// entries and 42 MB in one response — reporting <see cref="FileListing.Truncated"/> when
    /// more remained.
    /// </remarks>
    public Task<FileListing> ListAsync(string path, string? pattern, bool recursive, bool includeHidden, int maxEntries, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (maxEntries < 1)
            throw new ArgumentException("'max_entries' must be at least 1", nameof(maxEntries));
        if (File.Exists(path.TrimEnd('\\', '/')))   // every trailing separator, any mix (round 4f)
            throw new IOException($"'{path}' is a file, not a directory; list its parent, or read it with file_read");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            AttributesToSkip = includeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
        };
        const FileAttributes HiddenOrSystem = FileAttributes.Hidden | FileAttributes.System;
        var glob = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern;
        if (glob.IndexOfAny(['\\', '/']) >= 0)
            throw new ArgumentException(
                $"'pattern' is a name glob such as '*.txt', got '{pattern}'; a path separator is not allowed — pass recursive:true to descend",
                nameof(pattern));
        // Round 4b: a FileSystemEnumerable so the recursion predicate can refuse to walk into a
        // reparse point — a junction or symlink is listed (IsLink) but never descended into, so a
        // self-referencing junction cannot run the walk into the path limit.
        var walk = new FileSystemEnumerable<FileEntry>(
            path,
            (ref FileSystemEntry entry) => new FileEntry(
                entry.ToFullPath(),
                entry.FileName.ToString(),
                entry.IsDirectory,
                entry.IsDirectory ? 0 : entry.Length,
                entry.LastWriteTimeUtc.UtcDateTime,
                (entry.Attributes & HiddenOrSystem) != 0,
                (entry.Attributes & FileAttributes.ReparsePoint) != 0),
            options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                FileSystemName.MatchesSimpleExpression(glob, entry.FileName, ignoreCase: true),
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        };

        var entries = new List<FileEntry>(Math.Min(maxEntries, 4096));
        bool truncated = false;
        foreach (var entry in walk)
        {
            ct.ThrowIfCancellationRequested();
            if (entries.Count >= maxEntries) { truncated = true; break; }
            entries.Add(entry);
        }
        return Task.FromResult(new FileListing(entries.ToArray(), truncated, maxEntries));
    }

    /// <summary>
    /// E-9: one replacement in one existing text file. The file's bytes are read once, decoded
    /// strictly, edited by the pure <see cref="TextEdit"/>, and swapped back in with
    /// <c>File.Replace</c> - which, unlike a move, keeps the target's ACL, attributes, creation
    /// time and alternate data streams. Any refusal, failure or cancel leaves the file in place:
    /// the replace is given a backup name, and the cleanup restores before it deletes.
    /// P2 (WMCP-02): edits of one file are serialized; the file's identity and content hash are
    /// checked before every replace attempt, and the displaced file is checked after it, so a
    /// change made by another program is never silently discarded.
    /// </summary>
    public async Task<FileEditResult> EditTextAsync(string path, string oldString, string newString, bool replaceAll, string encoding, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = EditLockKey(path);
        var gate = AcquireEditLock(key);
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            ReleaseEditLock(key, gate, entered: false);
            throw;
        }
        try
        {
            return await EditTextLockedAsync(path, oldString, newString, replaceAll, encoding, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseEditLock(key, gate, entered: true);
        }
    }

    private sealed class EditLock
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Holders;
    }

    /// <summary>P2 step 3: one entry per file being edited, reference-counted and removed at zero.</summary>
    private readonly Dictionary<string, EditLock> _editLocks = new(StringComparer.OrdinalIgnoreCase);

    private SemaphoreSlim AcquireEditLock(string key)
    {
        lock (_editLocks)
        {
            if (!_editLocks.TryGetValue(key, out var entry)) _editLocks[key] = entry = new EditLock();
            entry.Holders++;
            return entry.Gate;
        }
    }

    private void ReleaseEditLock(string key, SemaphoreSlim gate, bool entered)
    {
        lock (_editLocks)
        {
            if (entered) gate.Release();
            var entry = _editLocks[key];
            if (--entry.Holders == 0)
            {
                _editLocks.Remove(key);
                entry.Gate.Dispose();
            }
        }
    }

    /// <summary>
    /// The lock key: the full path with its folder resolved by the volume (so a short name, a
    /// different case or a mapped spelling of the same folder share one lock), compared
    /// case-insensitively.
    /// </summary>
    private string EditLockKey(string path)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder)) return full;
        return Path.Combine(_finalPath.FinalPathOf(folder) ?? folder, Path.GetFileName(full));
    }

    private async Task<FileEditResult> EditTextLockedAsync(string path, string oldString, string newString, bool replaceAll, string encoding, CancellationToken ct)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException(
                $"File '{path}' does not exist; file_edit changes an existing file (file_write creates one).", path);
        }
        // "Reparse point" is not "link": OneDrive and deduplicated files are reparse points too,
        // and are edited like any file. A link is refused: replacing it would replace the link,
        // not what it points at.
        bool directory = attributes.HasFlag(FileAttributes.Directory);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)
            && (directory ? new DirectoryInfo(path).LinkTarget : new FileInfo(path).LinkTarget) is not null)
            throw new InvalidOperationException(
                $"'{path}' is a symbolic link or junction; file_edit does not write through links. Edit its target instead.");
        if (directory)
            throw new InvalidOperationException($"'{path}' is a directory, not a file.");

        RefuseHardLinks(path);

        // One handle for the size, the bytes, the write time and the identity: a size checked on
        // the path and a read that reopens it are two different moments, and the file can grow in
        // between. No writer can have the file open while this handle is (FileShare.Read).
        StageHook?.Invoke(Stage.EditOpen, path);
        byte[] bytes;
        DateTime lastWrite;
        FileIdentity? identity;
        await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            long length = source.Length;
            if (length > TextEdit.MaxFileBytes)
                throw new InvalidOperationException(
                    $"File '{path}' is {length} bytes; file_edit edits files of up to {TextEdit.MaxFileBytes} bytes (16 MiB).");
            bytes = new byte[length];
            await source.ReadExactlyAsync(bytes, ct);
            lastWrite = File.GetLastWriteTimeUtc(source.SafeFileHandle);
            identity = IdentityOf(source.SafeFileHandle);
        }
        var readHash = System.Security.Cryptography.SHA256.HashData(bytes);
        var detected = TextEdit.Detect(bytes, encoding);
        var text = TextEdit.Decode(bytes, detected);
        var outcome = TextEdit.Apply(text, oldString, newString, replaceAll, path);
        var edited = TextEdit.Encode(outcome.Text, detected);
        // The same limit on the way out as on the way in: a file this call wrote can be edited again.
        if (edited.Length > TextEdit.MaxFileBytes)
            throw new InvalidOperationException(
                $"The edit would make '{path}' {edited.Length} bytes; file_edit writes files of up to {TextEdit.MaxFileBytes} bytes (16 MiB), " +
                "so nothing was changed. Make a smaller replacement, or rewrite the file with file_write.");

        StageHook?.Invoke(Stage.EditRead, path);
        ct.ThrowIfCancellationRequested();

        // Beside the target (the replace needs the same volume), but not built from its name: a
        // 250-character file name is valid, and the same name plus a suffix is not.
        var sibling = Path.Combine(Path.GetDirectoryName(path)!, "~wmcp-" + Guid.NewGuid().ToString("N")[..16]);
        var tmp = sibling + ".tmp";
        var backup = sibling + ".bak";
        bool replaceStarted = false;
        // The name as the folder stores it: File.Replace gives the result the destination's spelling,
        // so an edit through another case (or a short name) must not rename the file.
        var target = OnDiskSpelling(path);
        string changed = $"File '{path}' changed while it was being edited; nothing was written. Read it again and retry the edit.";
        try
        {
            await using (var stream = CreateTempLike(path, tmp))
            {
                await stream.WriteAsync(edited, ct);
            }
            StageHook?.Invoke(Stage.EditTempWritten, tmp);
            ct.ThrowIfCancellationRequested();

            // Someone else wrote the file since it was read: their content wins. Size and write
            // time are the fast check; the file ID and the content hash catch a same-length write
            // with the write time put back, and a different file renamed over this one.
            await CheckUnchangedAsync(path, bytes.Length, lastWrite, identity, readHash, changed, ct);
            RefuseHardLinks(path);   // a second name added since the read would keep the old content

            replaceStarted = true;
            for (int i = 0; ; i++)
            {
                try
                {
                    StageHook?.Invoke(Stage.BeforeReplace, path);
                    ReplaceFile(tmp, target, backup);
                    break;
                }
                // A sharing violation: someone has the file open. The same patience file_write
                // has - but only while the target is still there to be replaced.
                catch (IOException) when (i < 2 && File.Exists(path))
                {
                    await Task.Delay(50 * (i + 1), ct);

                    // Whoever held the file may have written it, or removed it, during the wait:
                    // every attempt gets the same check the first one had. A file that is gone
                    // is not retried (the recovery below reports it); one that changed is theirs.
                    if (!File.Exists(path)) throw;
                    await CheckUnchangedAsync(path, bytes.Length, lastWrite, identity, readHash, changed, ct);
                    RefuseHardLinks(path);
                }
            }
        }
        catch (Exception failure)
        {
            RecoverFromFailedEdit(path, tmp, backup, replaceStarted, bytes, failure);
            throw;
        }

        // The edit has landed. What File.Replace moved to the backup decides what happens to it;
        // this never goes through RecoverFromFailedEdit, and it deletes nothing it has not checked.
        var retained = SettleBackup(path, target, backup, sibling + ".edit", readHash, new ReadState(bytes.Length, lastWrite, identity));

        return new FileEditResult(path, outcome.Replacements, outcome.FirstLine, detected.Name,
            detected.BomLength > 0, outcome.LineEndings, bytes.Length, edited.Length, retained);
    }

    /// <summary>
    /// P2 step 3.4: the file File.Replace displaced to <paramref name="backup"/>.
    /// <list type="bullet">
    /// <item>It holds what was read: it is deleted only through a handle that shuts out every
    /// writer (GENERIC_READ | DELETE, FILE_SHARE_READ) and re-checks the content through that
    /// same handle. If that open fails - a program still has the previous version open for writing
    /// (P2-A, P2-X3) - the backup is kept and returned: its later writes go there.</item>
    /// <item>It holds something else: another program wrote the file between the check and the
    /// replace. Its content is put back at the path, ours is moved aside, and the caller gets an
    /// IOException naming every file. Nothing is deleted or overwritten.</item>
    /// </list>
    /// </summary>
    private string? SettleBackup(string path, string target, string backup, string aside, byte[] readHash, ReadState read)
    {
        // Nothing was displaced, or it is already gone. File.Exists would also say false for a
        // file that is there but cannot be opened (an ACL, a dropped share), leaving it unreported.
        if (IsGone(backup)) return null;

        byte[]? displaced = null;
        try
        {
            using var shared = File.OpenHandle(backup, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            displaced = ContentHashOf(shared);   // null: unreadable part-way (a byte-range lock)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable: gone, delete-pending, denied to us by its ACL, or held by a program that
            // denies reading. The content cannot decide; the attributes below do.
        }

        if (displaced is null)
        {
            // What can still be read without read access: its file ID, size and write time.
            // Gone or being deleted - nothing to keep. All three as read - the previous version,
            // held by someone: kept and named (P2-A). Any of them different - another program
            // changed it during the edit: a conflict, never a silent success.
            switch (Compare(backup, read))
            {
                case Displaced.Gone: return null;
                case Displaced.AsRead: return backup;
            }
        }
        else if (displaced.AsSpan().SequenceEqual(readHash))
        {
            return DeleteBackupExclusively(backup, readHash);
        }

        // Conflict. Move our edit aside first, so the restore needs no overwrite.
        try
        {
            File.Move(target, aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"'{path}' was changed by another program while it was being edited. Your edit is at '{path}'; the other program's version is saved as '{backup}'. " +
                $"Nothing was deleted: decide which to keep, then re-apply the edit if needed. ({ex.Message})", ex);
        }
        StageHook?.Invoke(Stage.ConflictMovedAside, path);

        try
        {
            ConflictRestoreMove(backup, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(path))
                throw new IOException(
                    $"'{path}' was changed by another program while it was being edited, and was then created again before its content could be restored. " +
                    $"The file at that path was left as it is; your edit is saved as '{aside}', and the other program's earlier version is saved as '{backup}'. " +
                    "Nothing was deleted. Re-read the file and re-apply the edit.", ex);
            throw new IOException(
                $"'{path}' was changed by another program while it was being edited, and its content could not be put back: it is in '{backup}' " +
                $"(rename it to '{Path.GetFileName(path)}'). Your edit is saved as '{aside}'. Nothing was deleted. ({ex.Message})", ex);
        }

        throw new IOException(
            $"'{path}' was changed by another program while it was being edited. Its content is kept; your edit is saved as '{aside}'. " +
            "Re-read the file and re-apply the edit.");
    }

    /// <summary>
    /// P2-A: delete the backup only while every writer is shut out. The open denies write and
    /// delete sharing, so it fails while any handle or mapped view can write the file, and no new
    /// writer can open it until the handle closes; the content is re-checked and the delete is set
    /// through that same handle. False when the backup must be kept.
    /// </summary>
    private string? DeleteBackupExclusively(string backup, byte[] readHash)
    {
        StageHook?.Invoke(Stage.BeforeBackupOpen, backup);
        // A raw CreateFileW: the extended-length form, or a backup path over MAX_PATH could never
        // be opened and every such edit would keep its backup.
        using var handle = CreateFileW(ExtendedLengthPath(backup), GenericRead | DeleteAccess, FileShareRead, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            // Gone or being deleted: nothing to keep. Anything else - a sharing violation from a
            // program that still has it open, an ACL that denies us - keeps it. Error 5 alone
            // cannot tell delete-pending from denied; an attributes-only open can.
            int error = Marshal.GetLastPInvokeError();
            return error is 2 or 3 || (error == 5 && IsGone(backup)) ? null : backup;
        }

        if (ContentHashOf(handle) is not { } again || !again.AsSpan().SequenceEqual(readHash)) return backup;
        StageHook?.Invoke(Stage.BeforeBackupDelete, backup);

        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        return SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>())
            ? null
            : backup;
    }

    /// <summary>What the edit read: the file's size, write time and (where the volume has them) ID.</summary>
    private readonly record struct ReadState(long Length, DateTime LastWrite, FileIdentity? Identity);

    private enum Displaced { Gone, AsRead, Changed }

    /// <summary>
    /// The displaced file judged by what an attributes-only open can read. FILE_READ_ATTRIBUTES
    /// is granted even where the ACL denies reading the data (through the folder's list right),
    /// and it shares everything. A failed open is "gone" only when it says so (see
    /// <see cref="SaysGone"/>); any other failure keeps the file, named.
    /// </summary>
    private Displaced Compare(string backup, ReadState read)
    {
        var (handle, error, status) = OpenAttributes(backup);
        using (handle)
        {
            if (handle.IsInvalid) return SaysGone(error, status) ? Displaced.Gone : Displaced.AsRead;
            try
            {
                if (RandomAccess.GetLength(handle) != read.Length || File.GetLastWriteTimeUtc(handle) != read.LastWrite)
                    return Displaced.Changed;
                // A file ID that survives a rename only where the volume says so: on FAT it is the
                // directory entry's position, and ReplaceFile's rename to the backup name moves it.
                if (read.Identity is { } was && HasPersistentIds(handle) && IdentityOf(handle) is { } now && now != was)
                    return Displaced.Changed;
                return Displaced.AsRead;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Displaced.AsRead;   // opened but unreadable even so: keep it, move nothing
            }
        }
    }

    /// <summary>True only when an attributes-only open of the file fails saying it is gone.</summary>
    private bool IsGone(string path)
    {
        var (handle, error, status) = OpenAttributes(path);
        using (handle) return handle.IsInvalid && SaysGone(error, status);
    }

    /// <summary>
    /// Not found (2, 3), or being deleted: error 5 alone is ambiguous - an ACL says the same -
    /// but the NT status is not (STATUS_DELETE_PENDING, not STATUS_ACCESS_DENIED).
    /// </summary>
    private static bool SaysGone(int error, uint status) =>
        error is 2 or 3 || (error == 5 && status == StatusDeletePending);

    private const uint StatusDeletePending = 0xC0000056;

    /// <summary>Test seam: replaces the attributes-only open (handle, Win32 error, NT status).</summary>
    internal Func<string, (Microsoft.Win32.SafeHandles.SafeFileHandle Handle, int Error, uint NtStatus)>? AttributesOpen { get; set; }

    /// <summary>Test seam: replaces the volume query for file IDs that survive a rename.</summary>
    internal Func<Microsoft.Win32.SafeHandles.SafeFileHandle, bool>? PersistentFileIds { get; set; }

    private (Microsoft.Win32.SafeHandles.SafeFileHandle Handle, int Error, uint NtStatus) OpenAttributes(string path)
    {
        if (AttributesOpen is { } seam) return seam(path);
        var handle = CreateFileW(ExtendedLengthPath(path), FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return (handle, 0, 0);
        int error = Marshal.GetLastPInvokeError();
        return (handle, error, RtlGetLastNtStatus());
    }

    private bool HasPersistentIds(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (PersistentFileIds is { } seam) return seam(handle);
        return GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var flags, IntPtr.Zero, 0)
            && (flags & FileSupportsOpenByFileId) != 0;
    }

    private const uint FileSupportsOpenByFileId = 0x01000000;

    [DllImport("ntdll.dll")]
    private static extern uint RtlGetLastNtStatus();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, IntPtr volumeName, uint volumeNameSize,
        IntPtr serialNumber, IntPtr maxComponentLength, out uint fileSystemFlags, IntPtr fileSystemName, uint fileSystemNameSize);

    /// <summary>
    /// The \\?\ form of an absolute path, for the raw Win32 calls (.NET's own file APIs add it
    /// themselves): a long path is opened instead of failing with ERROR_PATH_NOT_FOUND.
    /// </summary>
    internal static string ExtendedLengthPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>
    /// <see cref="ThrowIfChanged"/> with the replace's patience: the check opens the file, so a
    /// program holding it exclusively for a moment is waited for (50 ms, then 100 ms) as the
    /// replace itself would be, not turned into a failure. One that never lets go is reported as
    /// in use, with nothing written.
    /// </summary>
    private static async Task CheckUnchangedAsync(string path, long length, DateTime lastWrite, FileIdentity? identity, byte[] readHash, string changed, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                ThrowIfChanged(path, length, lastWrite, identity, readHash, changed);
                return;
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                if (i >= 2)
                    throw new IOException(
                        $"File '{path}' is in use by another program, so it could not be checked before the edit; nothing was written. " +
                        $"Try again once it is closed. ({ex.Message})", ex);
                await Task.Delay(50 * (i + 1), ct);
            }
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33).</summary>
    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>
    /// P2 step 3.3: the target is still the file that was read - same size and write time (the
    /// fast check), same file ID, same content. Anything else throws <paramref name="changed"/>.
    /// </summary>
    private static void ThrowIfChanged(string path, long length, DateTime lastWrite, FileIdentity? identity, byte[] readHash, string changed)
    {
        var now = new FileInfo(path);
        if (!now.Exists || now.Length != length || now.LastWriteTimeUtc != lastWrite)
            throw new IOException(changed);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (identity is { } read && IdentityOf(handle) is { } current && current != read)
                throw new IOException(changed);
            if (ContentHashOf(handle, surfaceInUse: true) is not { } hash || !hash.AsSpan().SequenceEqual(readHash))
                throw new IOException(changed);
        }
        catch (FileNotFoundException)
        {
            throw new IOException(changed);
        }
    }

    /// <summary>SHA-256 of a file's content, read without shutting anyone out; null when it cannot be read.</summary>
    private static byte[]? ContentHashOf(Microsoft.Win32.SafeHandles.SafeFileHandle handle, bool surfaceInUse = false)
    {
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long offset = 0;
            int read;
            while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
            return hash.GetHashAndReset();
        }
        // A byte-range lock (33) or sharing violation (32) mid-read is a program busy with the file,
        // not a change: the change check lets it through to CheckUnchangedAsync's retries.
        catch (IOException ex) when (surfaceInUse && IsSharingViolation(ex))
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The file's name as its folder stores it (case, long name); the path as given when that cannot be read.</summary>
    private static string OnDiskSpelling(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(path);
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(folder) || name.AsSpan().IndexOfAny('*', '?') >= 0) return path;
            var stored = new DirectoryInfo(folder).EnumerateFiles(name, new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = 0,
                RecurseSubdirectories = false,
            }).FirstOrDefault();
            return stored is null ? path : Path.Combine(folder, stored.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }

    /// <summary>A file's identity on its volume: the volume serial and the 128-bit file ID.</summary>
    private readonly record struct FileIdentity(ulong Volume, ulong IdLow, ulong IdHigh);

    /// <summary>
    /// The handle's FILE_ID_INFO (128-bit, right for ReFS too), else the 64-bit index from
    /// GetFileInformationByHandle; null when Windows will not say (then identity is not compared).
    /// </summary>
    private static FileIdentity? IdentityOf(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, out var id, (uint)Marshal.SizeOf<FileIdInfo>()))
            return new FileIdentity(id.VolumeSerialNumber, id.IdLow, id.IdHigh);
        if (GetFileInformationByHandle(handle, out var info))
            return new FileIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, 0);
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong IdLow;
        public ulong IdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    private const int FileIdInfoClass = 18;             // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo
    private const int FileDispositionInfoClass = 4;     // FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfo
    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareAll = 0x00000007;   // read, write, delete

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, ref FileDispositionInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    /// <summary>
    /// E-9: the cleanup after a failed edit. A replace can fail after it has already moved the
    /// original to the backup name (ReplaceFile error 1177): then the backup is put back before
    /// anything is deleted. It never RECREATES a file: with a backup name every documented failure
    /// leaves the target or the backup, so "neither" means someone else deleted the target while
    /// it was being edited - their deletion wins, and the caller is told where the edited content is.
    /// </summary>
    private static void RecoverFromFailedEdit(string path, string tmp, string backup, bool replaceStarted, byte[] original, Exception failure)
    {
        if (!replaceStarted)
        {
            // Nothing of the target was touched (a changed file, a cancel, a failed temp write):
            // the temp is ours alone and goes, whatever became of the target meanwhile.
            try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
            return;
        }

        if (!File.Exists(path))
        {
            if (File.Exists(backup))
            {
                try
                {
                    File.Move(backup, path);
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    throw new IOException(
                        $"The edit of '{path}' failed part-way and the original could not be put back: it is in '{backup}'. " +
                        $"Rename that file to '{Path.GetFileName(path)}'. ({failure.Message})", failure);
                }
            }
            else if (File.Exists(tmp))
            {
                throw new IOException(
                    $"File '{path}' was removed while it was being edited, so the edit was not applied and the file was not recreated. " +
                    $"The edited content is in '{tmp}'. ({failure.Message})", failure);
            }
        }

        // Nothing is deleted unless a file is at the path - and the backup only when that file
        // is the original. A replace can move the original aside and fail, and someone else can
        // put a new file at the path before this runs: then the backup is the only copy left.
        var at = new FileInfo(path);
        if (!at.Exists) return;

        try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
        if (!File.Exists(backup)) return;
        if (HoldsExactly(path, original))
        {
            try { File.Delete(backup); } catch { /* best-effort cleanup */ }
            return;
        }

        throw new IOException(
            $"The edit of '{path}' failed part-way, and a different file was at that path before the original could be put back. " +
            $"The original is in '{backup}'; nothing was deleted. ({failure.Message})", failure);
    }

    /// <summary>
    /// E-9: true only when the file at <paramref name="path"/> has exactly these bytes. Size and
    /// write time can both be copied; the content is what must not be lost. Unreadable is "no".
    /// </summary>
    private static bool HoldsExactly(string path, byte[] expected)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length != expected.Length) return false;
            var actual = new byte[expected.Length];
            stream.ReadExactly(actual);
            return actual.AsSpan().SequenceEqual(expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// E-9: the replace gives the path a new file record, so a file's other names would keep the
    /// old content - one file would silently become two.
    /// </summary>
    private static void RefuseHardLinks(string path)
    {
        if (HardLinkCount(path) is > 1 and var links)
            throw new InvalidOperationException(
                $"File '{path}' has {links} hard links (other names for the same file); an edit through this name would leave " +
                "the other names with the old content, so it was not edited. Rewrite it with file_write, or remove the extra links first.");
    }

    /// <summary>
    /// E-9: the temp file, created with the target's own access rules where they can be read and
    /// applied - so the edited content of a file with a restrictive ACL is never briefly readable
    /// through the folder's inherited one. Otherwise an ordinary file: the edit still works.
    /// </summary>
    private static FileStream CreateTempLike(string path, string tmp)
    {
        try
        {
            var rules = new FileInfo(path).GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var security = new FileSecurity();
            security.SetSecurityDescriptorSddlForm(rules, AccessControlSections.Access);
            return new FileInfo(tmp).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.Asynchronous, security);
        }
        // Best effort by design: whatever stops the ACL being read or applied (no READ_CONTROL, a
        // file system without ACLs, a privilege not held) must not stop the edit.
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException
                                       or ArgumentException or NotSupportedException)
        {
            try { File.Delete(tmp); } catch { /* nothing was created, or it will be overwritten */ }
            return new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        }
    }

    /// <summary>How many names the file has, or null when Windows will not say.</summary>
    private static int? HardLinkCount(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info) ? (int)info.NumberOfLinks : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out ByHandleFileInformation information);

    /// <summary>
    /// E-9: <c>file_search</c>'s content mode. The name/size/date filters choose the files; each
    /// is read a line at a time by the pure <see cref="ContentSearch"/>. Inaccessible directories
    /// are skipped and reparse points are not followed (a junction loop must not hang a search).
    /// </summary>
    public Task<ContentSearchResult> SearchContentAsync(ContentSearchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // The walk matches each file's NAME: a folder in the pattern would silently match nothing.
        if (request.Pattern is { } glob && glob.AsSpan().IndexOfAny('\\', '/') >= 0)
            throw new ArgumentException(
                $"'pattern' is a file-name glob in a content search and cannot contain a folder (got '{glob}'); put the folder in root.", "pattern");
        if (request.Pattern is { } named && named.Contains(':'))
            throw new ArgumentException(
                $"'pattern' must be a name glob relative to root, got '{named}'; put the folder in root.", "pattern");
        RequireUtc(request.ModifiedSince);
        if (!Directory.Exists(request.Root))
            throw new DirectoryNotFoundException($"Directory '{request.Root}' does not exist");

        Regex regex;
        try
        {
            regex = new Regex(request.Content, RegexOptions.CultureInvariant, ContentMatchTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"'content' is not a valid regular expression: {ex.Message}", "content");
        }

        // The walk and the reads are synchronous I/O: keep them off the caller's thread.
        return Task.Run(() => SearchContent(request, regex, ct), ct);
    }

    /// <summary>Files whose data is not on disk: opening one would make the sync provider download it.</summary>
    private const FileAttributes NotOnDisk = FileAttributes.Offline | (FileAttributes)0x00040000 /* RecallOnOpen */ | (FileAttributes)0x00400000 /* RecallOnDataAccess */;

    private ContentSearchResult SearchContent(ContentSearchRequest request, Regex regex, CancellationToken ct)
    {
        // P2: the same walk as the name search (links not entered, unlistable folders passed over).
        var files = Walk(request.Root, NameGlob(request.Pattern ?? "*"), new WalkCounts(), ct);

        var matches = new List<ContentMatch>();
        int searched = 0, skipped = 0;
        long chars = 0;
        bool truncated = false;
        var head = new byte[ContentSearch.BinaryProbeBytes];

        foreach (var (file, length, modified, skip) in files)
        {
            ct.ThrowIfCancellationRequested();
            if (request.MinSize is { } min && length < min) continue;
            if (request.ModifiedSince is { } since && modified < since) continue;

            // A file symlink is not followed, and a cloud file that is not on disk is not
            // downloaded: both are skipped where the caller can see it.
            if (skip != WalkSkip.None)
            {
                skipped++;
                continue;
            }

            StageHook?.Invoke(Stage.SearchFile, file);
            ct.ThrowIfCancellationRequested();

            // The attributes above are the walk's, and the walk can be well ahead of the reads:
            // the entry is looked at again right before it is opened, so one that has become a
            // link or a cloud-only file since is not followed or downloaded. Two steps, so this
            // narrows the window; it cannot close it.
            try
            {
                var current = File.GetAttributes(file);
                if ((current & NotOnDisk) != 0 || (current & FileAttributes.Directory) != 0
                    || ((current & FileAttributes.ReparsePoint) != 0 && IsLink(file)))
                {
                    skipped++;
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;   // gone or denied since the walk saw it
                continue;
            }

            if (length > ContentSearch.MaxFileBytes)
            {
                skipped++;
                continue;
            }

            ContentScan scan;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // The walk's length is from the directory entry, some time ago: a log can have
                // grown past the cap since. Writers are not shut out, so the read is bounded too.
                if (stream.Length > ContentSearch.MaxFileBytes)
                {
                    skipped++;
                    continue;
                }
                int read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (ContentSearch.LooksBinary(head.AsSpan(0, read)))
                {
                    skipped++;
                    continue;
                }
                stream.Position = 0;
                // BOM decides, else UTF-8 - leniently: this only reads.
                var capped = new CappedReadStream(stream, ContentSearch.MaxFileBytes);
                using var reader = new StreamReader(capped, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                scan = ContentSearch.Scan(reader, file, regex, request.ContextLines, request.MaxMatches - matches.Count, ct,
                    (int)(ContentSearch.MaxResultChars - chars));
                if (capped.Exceeded)
                {
                    skipped++;   // it grew past the cap while it was being read: oversized, like any other
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;   // locked, denied, or vanished mid-read
                continue;
            }

            searched++;
            matches.AddRange(scan.Matches);
            foreach (var m in scan.Matches)
            {
                chars += m.Text.Length + (m.Before?.Sum(l => (long)l.Length) ?? 0) + (m.After?.Sum(l => (long)l.Length) ?? 0);
            }
            if (scan.Truncated || matches.Count >= request.MaxMatches || chars >= ContentSearch.MaxResultChars)
            {
                truncated = true;
                break;
            }
        }

        return new ContentSearchResult(matches.ToArray(), searched, skipped, truncated, request.MaxMatches);
    }

    private static bool IsDirectoryLink(string directory)
    {
        try { return new DirectoryInfo(directory).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }   // cannot tell: do not enter it
    }

    private static bool IsLink(string file)
    {
        try { return new FileInfo(file).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }   // cannot tell: do not follow it
    }

    public Task ZipAsync(string srcDir, string dstZip, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Round 4: ZipFile.CreateFromDirectory creates the archive before it reads the source, so
        // a failing zip used to leave a valid empty archive where the caller's previous one was.
        // Build beside the target and move into place only when it is complete.
        var tmp = dstZip + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            ZipFile.CreateFromDirectory(srcDir, tmp);
            File.Move(tmp, dstZip, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
            throw;
        }
        return Task.CompletedTask;
    }

    public Task UnzipAsync(string srcZip, string dstDir, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ZipFile.ExtractToDirectory(srcZip, dstDir, overwriteFiles: true);
        return Task.CompletedTask;
    }

    private static Encoding ResolveEncoding(string encoding, FileInfo info) =>
        encoding.ToLowerInvariant() switch
        {
            "utf-8" => Encoding.UTF8,
            "utf-16" => Encoding.Unicode,
            "ascii" => Encoding.ASCII,
            "auto" => DetectEncodingFromBom(info) ?? Encoding.UTF8,
            _ => Encoding.UTF8
        };

    private static Encoding? DetectEncodingFromBom(FileInfo info)
    {
        using var s = info.OpenRead();
        var bom = new byte[4];
        var read = s.Read(bom, 0, 4);
        if (read >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF) return Encoding.UTF8;
        if (read >= 2 && bom[0] == 0xFF && bom[1] == 0xFE) return Encoding.Unicode;
        if (read >= 2 && bom[0] == 0xFE && bom[1] == 0xFF) return Encoding.BigEndianUnicode;
        return null;
    }
}
