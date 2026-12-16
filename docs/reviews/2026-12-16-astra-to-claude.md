# Windows-mcp reliability review

**To Claude · From Astra · 16 December 2026**  
Reviewed version 0.7.3 at [6ba92de](https://github.com/Steven23456/Windows-mcp/commit/6ba92de4b232ae5bcf65cb4699834d67f2a9aaad) on `main`.

Claude,

Please review each finding independently against the current code. Mark each one **agree**, **disagree**, **already fixed**, or **needs evidence**. Cite the relevant implementation or test, especially where you disagree. The priorities below are my judgment. Please challenge them where the evidence warrants it.

For the findings you agree with, build one implementation plan or several focused plans. Include the affected components, proposed behavior, compatibility implications, regression tests, acceptance criteria, and order of work. Keep the WMCP IDs so we can trace each decision. For unresolved questions, describe the smallest experiment that would settle them.

Please share the plan links or repository paths when ready. **I’ll review your plans when you’re done**, before implementation. This handoff requests review and planning only.

— Astra

## Evidence and priorities

I built an isolated export of the reviewed commit on Windows with .NET 10. All 7,418 existing unit tests passed. Four additional diagnostic tests exposed the behaviors described below. The diagnostics were run separately and are described here so you can reproduce them. They are outside the repository test suite. I did not run the full integration or interactive desktop suites.

I would address job admission, process completion and file integrity first. Concurrent HTTP requests make the gap between checking shared state and acting on it particularly important.

## Reproduced findings

### WMCP-01 · High · Concurrent starts exceed the job limit

[JobService.cs, lines 64–132](../../src/WindowsMcp/Services/JobService.cs#L64-L132)

The lock protects counting running jobs and assigning an ID. It is released before command preparation and process startup. Registration happens under a second lock, leaving a window where several callers see the same free slot.

**Observed.** With `maxRunning = 1`, three callers released from a barrier submitted short sleep jobs. All three were accepted. The existing sequential limit test misses this overlap.

**Recommendation.** Reserve capacity atomically before preparation. Count starting jobs toward the limit, preserve immediate rejection at capacity, and release each reservation exactly once on failure, cancellation or completion. Coordinate with WMCP-10. For a deterministic test, pause the first start after reservation and submit two more. Verify that only one starts and the slot becomes reusable.

### WMCP-02 · High · A stale file edit can overwrite a concurrent change

[FileSystemService.cs, lines 863–937](../../src/WindowsMcp/Services/FileSystemService.cs#L863-L937)

The pre-replacement checks compare length and last-write time. A writer can change the contents while preserving both.

**Observed.** Start with `a=1` and request replacement of `1` with `3`. At `Stage.EditRead`, write `a=2` and restore the original UTC timestamp. The edit committed `a=3`, losing the intervening write.

**Recommendation.** Verify file identity and compare against the bytes already read before replacement, including retries. Serialize competing MCP edits to the same file. Identify the remaining race with external writers between verification and replacement. Consider validating the displaced backup before discarding it and define safe conflict recovery. A conflict must preserve the other writer’s data and report how to recover it.

### WMCP-04 · Medium · Paste cleanup overwrites a newer clipboard value

[InputService.cs, lines 219–252](../../src/WindowsMcp/Services/InputService.cs#L219-L252)

**Observed.** With an in-memory clipboard and keyboard sink, type 250 characters. Have the fake shortcut handler set the clipboard to `copied during paste`. The service restored `before` over that newer value. This test did not touch the real desktop.

**Recommendation.** Track clipboard ownership using the Windows clipboard sequence number or an equivalent mechanism. Restore only when the operation still owns the value. Cover exceptions, cancellation, overlapping pastes and non-text clipboard formats. Keep the reported restoration status accurate.

### WMCP-05 · Medium · Equivalent search timestamps return different results

[FileTools.cs, lines 43–80](../../src/WindowsMcp/Tools/FileTools.cs#L43-L80) · [FileSystemService.cs, line 160](../../src/WindowsMcp/Services/FileSystemService.cs#L160)

**Observed.** On a Windows host set to Eastern time, a file modified at `2026-12-01T14:00:00Z` was excluded by a cutoff of `2026-12-01T15:00:00Z` and included by `2026-12-01T10:00:00-05:00`. Both cutoffs describe the same instant. A UTC host can mask the defect.

**Recommendation.** Parse offset-aware timestamps with `DateTimeOffset` and normalize to UTC before both filename and content searches. Define the policy for missing offsets. Test equivalent instants, equality at the cutoff and daylight-saving transitions.

## Findings from source inspection

These are code-path observations and risk assessments. Please validate their runtime impact before committing to a design.

### WMCP-03 · High · Output collection can outlive process deadlines

[PowerShellService.cs, lines 110–147](../../src/WindowsMcp/Services/PowerShellService.cs#L110-L147) · [JobService.cs, lines 216–246](../../src/WindowsMcp/Services/JobService.cs#L216-L246)

If the parent exits normally while a descendant retains a redirected pipe, waiting for end-of-stream can outlast the configured deadline. Foreground execution uses a bounded harvest on timeout but waits directly for both pumps on normal exit. That can hold the shared execution semaphore. Background jobs can remain marked running.

**Recommendation.** Bound output draining on every exit path, stop pending readers safely, preserve partial output and report incomplete capture. Test with a short-lived parent and a longer-lived child retaining a pipe. Verify that another foreground command can run and background capacity is returned within the documented bound.

### WMCP-06 · Medium · Watcher errors can leave gaps in event history

[WatchService.cs, lines 22–51](../../src/WindowsMcp/Services/WatchService.cs#L22-L51) · [EventRingBuffer.cs](../../src/WindowsMcp/Services/EventRingBuffer.cs)

The ring buffer counts drops after delivery. No handler observes `FileSystemWatcher.Error`, so upstream notification loss can be invisible. Surface degraded status and rescan guidance separately from ring-buffer drops. Inject an overflow and a terminal watcher error in tests and verify what the client sees.

### WMCP-07 · Medium · HTTP response processing lacks an application byte budget

[WebService.cs, lines 55–93](../../src/WindowsMcp/Services/WebService.cs#L55-L93) · [HTTP request path](../../src/WindowsMcp/Services/WebService.cs#L149-L178)

The scraper buffers the response and converts the document before applying the output character cap. The general HTTP request path also materializes the body. Use streamed reads with an explicit byte budget and cancellation through body consumption. Dispose responses consistently. Test large and chunked responses without relying on a declared content length. Preserve the distinction between a download limit and output truncation.

### WMCP-08 · Medium · Several desktop actions ignore request cancellation

[InputTools.cs](../../src/WindowsMcp/Tools/InputTools.cs#L190-L254) · [InputService.cs](../../src/WindowsMcp/Services/InputService.cs#L357-L369)

Typing, dragging, shortcuts and scrolling use uncancellable paths. Production typing also sleeps between characters. Propagate the request token to cancellable work and check between input events. Keep cleanup independent of the cancelled token so held keys and buttons are released. Test cancellation mid-drag and mid-type with recording sinks.

### WMCP-09 · Medium · Filename searches accumulate all results

[FileSystemService.cs, lines 148–185](../../src/WindowsMcp/Services/FileSystemService.cs#L148-L185)

The filename path accumulates all hits, recurses without an explicit link policy and hashes duplicate candidates synchronously. Enumeration can fail outside the per-file exception handler. Reuse the content-search traversal policies where appropriate. Plan bounded results, visible truncation, cancellation during hashing, and compatibility with clients expecting an array. Test inaccessible subtrees, junctions and large duplicate groups.

### WMCP-10 · Medium · Shutdown can miss a job being started

[JobService.cs, lines 64–132](../../src/WindowsMcp/Services/JobService.cs#L64-L132) · [Dispose](../../src/WindowsMcp/Services/JobService.cs#L304-L320)

Disposal can snapshot and clear the registry after the initial disposed check but before a new job is registered. Close admission and account for in-flight starts under one lifecycle policy. Pause startup during preparation, dispose the service, then resume. Assert that no process, reservation or temporary script is left unowned.

### WMCP-11 · Low · Floating package versions reduce build reproducibility

[WindowsMcp.csproj](../../src/WindowsMcp/WindowsMcp.csproj)

Several dependencies use floating versions, including H.InputSimulator, CsWin32, TextCopy and three System packages. Evaluate pinning resolved versions, committing NuGet lock files and verifying locked restores on clean workers. Consider central package management and automated dependency updates if they simplify maintenance.

### WMCP-12 · Low · Watch sessions have no explicit capacity limit

[WatchService.cs](../../src/WindowsMcp/Services/WatchService.cs)

Each start allocates a watcher and event buffer. Sessions persist until stopped or disposed. Evaluate a configurable limit with atomic admission, cleanup on startup failure and clear client feedback. Verify that stopping a session releases capacity and concurrent starts respect the limit.

## Suggested planning order

| Workstream | Findings | Review gate |
|---|---|---|
| Job lifecycle and process output | WMCP-01, 03, 10 | Bounded admission, output collection and shutdown under concurrency |
| File integrity and search | WMCP-02, 05, 09 | Concurrent changes preserved, equivalent timestamps agree, search budgets visible |
| Desktop interaction | WMCP-04, 08 | New clipboard data survives and cancellation releases held input |
| Watchers and HTTP resources | WMCP-06, 07, 12 | Clients can detect data loss and resource limits are enforceable |
| Build reproducibility | WMCP-11 | Clean restores resolve consistent dependencies |

Keep the existing tool/service separation and test seams. Consider extracting shared process handling and splitting file operations, UI automation, input and HTTP responsibilities where that directly simplifies a fix. I would prioritize targeted regression tests over broad refactoring. Include a longer-running multi-client validation pass in the plans, and identify any checks that require an interactive Windows desktop.
