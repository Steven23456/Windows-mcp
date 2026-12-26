namespace WindowsMcp.Abstractions.Models;

/// <summary>A single live filesystem event. Kind is one of: created | changed | deleted | renamed.</summary>
// OldPath: a rename's previous
// path; Message: why an "error" event stopped the session; Count: how many events a "dropped" entry
// stands for.
public record WatchEvent(string Kind, string Path, DateTime AtUtc,
    string? OldPath = null, string? Message = null, int? Count = null);

/// <summary>An active watch session. Buffered = events waiting to be polled; Dropped = events lost to the ring cap.</summary>
// Status: ok | degraded | failed;
// Overflows: buffer overflows seen; LastError: the error that failed the session.
public record WatchSession(string Id, string Path, string Filter, bool IncludeSubdirectories, int Buffered, int Dropped,
    string Status = "ok", int Overflows = 0, string? LastError = null);
