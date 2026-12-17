using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using WindowsMcp.Abstractions;

namespace WindowsMcp.Tools;

[McpServerToolType]
public sealed class WatchTools
{
    private readonly IWatchService _watch;

    public WatchTools(IWatchService watch) => _watch = watch;

    [McpServerTool(Title = "Watch directory", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false), Description(
        "Live directory watching (FileSystemWatcher) with server-side event buffering. " +
        "mode: start (watch a directory; returns a session id), poll (drain buffered created/changed/deleted/renamed events for a session), " +
        "stop (end a session), list (open sessions, failed ones included, with buffered/dropped counts). " +
        "path: directory to watch (start). filter: glob like *.exe (start; default *). subdirs: recurse (start). " +
        "id: session id (poll/stop). max: cap poll batch (default 500; a leading dropped entry is extra, giving max+1, and a failed session's trailing error entry is extra too, giving up to max+2). " +
        "Events buffer in a bounded ring between polls (oldest dropped when full). At most 32 sessions are open at once, failed ones included until stopped; start past that is refused naming the open and failed ids. " +
        "poll of an unknown or stopped id is an error listing the open ids. A renamed event carries OldPath. " +
        "Besides file events, poll can return: overflow (the watcher's buffer overflowed and events were missed: rescan the directory; the session keeps running), " +
        "dropped (Count events were dropped from the ring since the last poll: rescan the directory), and error (the watcher failed and the session stopped delivering events, for example because the directory was deleted, renamed or moved; Message says why, every later poll repeats it; stop the session). " +
        "list shows each session's Status (ok, degraded after an overflow, failed after an error), Buffered, Dropped, Overflows and LastError.")]
    public string Watch(
        [Description("Mode: start, poll, stop, list")] string mode,
        [Description("Directory to watch (start mode)")] string? path = null,
        [Description("Filename glob, e.g. *.exe (start mode; default *)")] string? filter = null,
        [Description("Recurse into subdirectories (start mode)")] bool subdirs = false,
        [Description("Session id (poll/stop modes)")] string? id = null,
        [Description("Max events per poll (default 500)")] int max = 500)
    {
        switch (mode.ToLowerInvariant())
        {
            case "start":
                if (string.IsNullOrWhiteSpace(path))
                    throw new ArgumentException("start mode requires 'path'");
                return JsonSerializer.Serialize(_watch.Start(path, filter, subdirs));
            case "poll":
                if (string.IsNullOrWhiteSpace(id))
                    throw new ArgumentException("poll mode requires 'id'");
                return JsonSerializer.Serialize(_watch.Poll(id, max));
            case "stop":
                if (string.IsNullOrWhiteSpace(id))
                    throw new ArgumentException("stop mode requires 'id'");
                return JsonSerializer.Serialize(new { stopped = _watch.Stop(id) });
            case "list":
                return JsonSerializer.Serialize(_watch.List());
            default:
                throw new ArgumentException($"Unknown mode '{mode}'; expected start|poll|stop|list");
        }
    }
}
