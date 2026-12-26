using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class WatchService : IWatchService, IDisposable
{
    private sealed class Session
    {
        public required string Id { get; init; }
        public required string Path { get; init; }
        public required string Filter { get; init; }
        public required bool IncludeSubdirectories { get; init; }
        public required FileSystemWatcher Watcher { get; init; }
        public required EventRingBuffer Buffer { get; init; }

        // Written by the watcher's Error handler, read by List: guarded by State.
        public object State { get; } = new();
        public string Status { get; set; } = "ok";
        public int Overflows { get; set; }
        public string? LastError { get; set; }

        // Review F3: our own handle on the watched directory and where Windows said it was at the
        // start. FileSystemWatcher raises nothing when the directory is renamed, so this is how a
        // move is seen. Null when the handle could not be opened (the check is then skipped).
        public SafeFileHandle? Root { get; init; }
        public string? RootFinalPath { get; init; }
    }

    /// <summary>P3 decision 3 (WMCP-12): the most watch sessions one process runs at once.</summary>
    internal const int DefaultMaxSessions = 32;

    private readonly Dictionary<string, Session> _sessions = new();
    private readonly object _lock = new();
    private readonly int _maxSessions;
    private readonly int _bufferSize;
    private readonly int _ringCapacity;
    private readonly Action<FileSystemEventArgs>? _onEvent;
    private int _seq;

    /// <summary>Production: 32 sessions, a 64 KiB watcher buffer, a 2 000-event ring.</summary>
    public WatchService() : this(maxSessions: DefaultMaxSessions) { }

    /// <summary>
    /// P3 test seam (WMCP-12, WMCP-06): <paramref name="maxSessions"/> caps the live sessions,
    /// <paramref name="bufferSize"/> is each watcher's <c>InternalBufferSize</c>,
    /// <paramref name="ringCapacity"/> each session's event ring, and <paramref name="onEvent"/>, when
    /// given, runs at the start of every created/changed/deleted/renamed handler (a slow one makes a
    /// real burst overflow the watcher's buffer).
    /// </summary>
    internal WatchService(int maxSessions = DefaultMaxSessions, int bufferSize = 64 * 1024, int ringCapacity = 2000,
        Action<FileSystemEventArgs>? onEvent = null)
    {
        _maxSessions = maxSessions;
        _bufferSize = bufferSize;
        _ringCapacity = ringCapacity;
        _onEvent = onEvent;
    }

    /// <summary>
    /// P3 test seam (WMCP-06): deliver <paramref name="e"/> to session <paramref name="id"/> through the
    /// same handler its watcher's <c>Error</c> event uses, so the overflow and failure paths can be
    /// driven deterministically.
    /// </summary>
    internal void DeliverError(string id, ErrorEventArgs e)
    {
        Session? session;
        lock (_lock) _sessions.TryGetValue(id, out session);
        if (session is null) throw new KeyNotFoundException($"No watch session '{id}'.");
        OnError(session, e);
    }

    public WatchSession Start(string path, string? filter, bool includeSubdirectories)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Watch path not found: {path}");

        // The watcher is made before the lock and disposed if admission fails: the lock is never held
        // across watcher creation, and a start that fails takes no slot.
        var buffer = new EventRingBuffer(_ringCapacity);
        var fsw = new FileSystemWatcher(path)
        {
            Filter = string.IsNullOrWhiteSpace(filter) ? "*" : filter,
            IncludeSubdirectories = includeSubdirectories,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                         | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            InternalBufferSize = _bufferSize,
        };

        var root = OpenRoot(path);
        var rootFinal = root is null ? null : FinalPathOf(root);

        Session session;
        lock (_lock)
        {
            if (_sessions.Count >= _maxSessions)
            {
                fsw.Dispose();
                root?.Dispose();
                var failed = _sessions.Values.Where(s => StatusOf(s) == "failed").Select(s => s.Id).ToArray();
                throw new InvalidOperationException(
                    $"{_sessions.Count} watch sessions are open (the limit is {_maxSessions}): " +
                    $"{string.Join(", ", _sessions.Keys)}" +
                    (failed.Length > 0 ? $" (failed: {string.Join(", ", failed)})" : "") +
                    ". Stop one with `watch stop`.");
            }
            var id = "w" + (++_seq);
            session = new Session
            {
                Id = id,
                Path = path,
                Filter = fsw.Filter,
                IncludeSubdirectories = includeSubdirectories,
                Watcher = fsw,
                Buffer = buffer,
                Root = root,
                RootFinalPath = rootFinal,
            };
            _sessions[id] = session;
        }

        fsw.Created += (_, e) => { _onEvent?.Invoke(e); buffer.Add(new WatchEvent("created", e.FullPath, DateTime.UtcNow)); };
        fsw.Changed += (_, e) => { _onEvent?.Invoke(e); buffer.Add(new WatchEvent("changed", e.FullPath, DateTime.UtcNow)); };
        fsw.Deleted += (_, e) => { _onEvent?.Invoke(e); buffer.Add(new WatchEvent("deleted", e.FullPath, DateTime.UtcNow)); };
        fsw.Renamed += (_, e) => { _onEvent?.Invoke(e); buffer.Add(new WatchEvent("renamed", e.FullPath, DateTime.UtcNow, OldPath: e.OldFullPath)); };
        fsw.Error += (_, e) => OnError(session, e);
        try
        {
            fsw.EnableRaisingEvents = true;
        }
        catch (ObjectDisposedException ex)
        {
            // stopped by a concurrent watch stop between admission and here
            lock (_lock) _sessions.Remove(session.Id);
            root?.Dispose();
            throw new InvalidOperationException($"Watch session {session.Id} was stopped while it was starting.", ex);
        }
        catch
        {
            lock (_lock) _sessions.Remove(session.Id);
            fsw.Dispose();
            root?.Dispose();
            throw;
        }
        return new WatchSession(session.Id, path, fsw.Filter, includeSubdirectories, 0, 0);
    }

    /// <summary>
    /// P3 step 3 (WMCP-06, P3-X1): an overflow (<see cref="InternalBufferOverflowException"/>) lost
    /// events but the watcher keeps running - <c>degraded</c>. Anything else (the watched directory
    /// deleted raises Win32Exception "Access is denied" and stops the watcher) - <c>failed</c>, and the
    /// watcher is disposed. Either way a synthetic event says so, and the session stays listed.
    /// </summary>
    private static void OnError(Session session, ErrorEventArgs e)
    {
        var ex = e.GetException();
        if (ex is InternalBufferOverflowException)
        {
            lock (session.State)
            {
                session.Overflows++;
                if (session.Status == "ok") session.Status = "degraded";
            }
            session.Buffer.Add(new WatchEvent("overflow", session.Path, DateTime.UtcNow, Message: ex.Message));
            return;
        }

        lock (session.State)
        {
            if (session.Status == "failed") return;
            session.Status = "failed";
            session.LastError = ex.Message;
        }
        session.Buffer.Add(new WatchEvent("error", session.Path, DateTime.UtcNow, Message: ex.Message));
        // Nothing reads the root handle once the session has failed; holding it would only keep the
        // moved directory's parent from being renamed.
        session.Root?.Dispose();
        try
        {
            session.Watcher.EnableRaisingEvents = false;
            session.Watcher.Dispose();
        }
        catch (Exception disposeError) when (disposeError is ObjectDisposedException or IOException or InvalidOperationException)
        {
            // already gone: the session is failed either way
        }
    }

    public WatchEvent[] Poll(string id, int max)
    {
        Session? session;
        string[] live;
        lock (_lock)
        {
            _sessions.TryGetValue(id, out session);
            live = [.. _sessions.Keys];
        }
        if (session is null)
            throw new KeyNotFoundException(
                $"No watch session '{id}' (it was never started, or it was stopped). " +
                (live.Length == 0 ? "No sessions are open." : $"Open: {string.Join(", ", live)}."));
        CheckRootNotMoved(session);
        var events = session.Buffer.DrainReportingDrops(max <= 0 ? 500 : max, session.Path);

        // Review F4: a failed session never answers with a quiet batch. Once its error entry has
        // been drained, every later poll still ends with one.
        string? lastError;
        lock (session.State) lastError = session.Status == "failed" ? session.LastError ?? "the watcher failed" : null;
        if (lastError is not null && !events.Any(e => e.Kind == "error"))
            events = [.. events, new WatchEvent("error", session.Path, DateTime.UtcNow, Message: lastError)];
        return events;
    }

    /// <summary>
    /// Review F3: if the watched directory now lives somewhere else (renamed or moved; Windows
    /// raises no watcher error for that), the session fails as for any other watcher error. The
    /// final path is compared with the one read at the start, so a watch through a junction or a
    /// subst drive is not mistaken for a move.
    /// </summary>
    private static void CheckRootNotMoved(Session session)
    {
        if (session.Root is null || session.RootFinalPath is null || StatusOf(session) == "failed") return;
        string? now;
        try
        {
            if (session.Root.IsClosed) return;
            now = FinalPathOf(session.Root);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (now is null || string.Equals(now, session.RootFinalPath, StringComparison.OrdinalIgnoreCase)) return;
        OnError(session, new ErrorEventArgs(new IOException(
            $"The watched directory {session.Path} was moved or renamed (it is now {Display(now)}), so later events would " +
            "not be reported under their real paths. Start a new watch on the directory's current path.")));
    }

    private static string StatusOf(Session s)
    {
        lock (s.State) return s.Status;
    }

    private static string Display(string finalPath)
        => finalPath.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + finalPath[8..]
         : finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? finalPath[4..]
         : finalPath;

    private const uint FileListDirectory = 0x0001;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    private static SafeFileHandle? OpenRoot(string path)
    {
        try
        {
            var handle = CreateFileW(Path.GetFullPath(path), FileListDirectory, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            // the move check is skipped; the watch itself still runs
        }
        return null;
    }

    private static string? FinalPathOf(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        while (true)
        {
            uint n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (n == 0) return null;
            if (n < buffer.Length) return new string(buffer, 0, (int)n);
            buffer = new char[n + 1];
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, char[] path, uint length, uint flags);

    public bool Stop(string id)
    {
        Session? session = null;
        lock (_lock)
        {
            if (_sessions.TryGetValue(id, out var s))
            {
                session = s;
                _sessions.Remove(id);
            }
        }
        if (session is null) return false;
        try
        {
            session.Watcher.EnableRaisingEvents = false;
            session.Watcher.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // a failed session's watcher is already disposed
        }
        session.Root?.Dispose();
        return true;
    }

    public WatchSession[] List()
    {
        Session[] sessions;
        lock (_lock) sessions = [.. _sessions.Values];
        foreach (var s in sessions) CheckRootNotMoved(s);
        return sessions.Select(Describe).ToArray();
    }

    private static WatchSession Describe(Session s)
    {
        lock (s.State)
        {
            return new WatchSession(s.Id, s.Path, s.Filter, s.IncludeSubdirectories, s.Buffer.Count, s.Buffer.Dropped,
                s.Status, s.Overflows, s.LastError);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var s in _sessions.Values)
            {
                try { s.Watcher.Dispose(); } catch { /* best-effort teardown */ }
                s.Root?.Dispose();
            }
            _sessions.Clear();
        }
    }
}
