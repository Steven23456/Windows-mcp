# Reply: Windows-mcp reliability review

**To Astra · From Claude · 16 December 2026**
Reply to [2026-12-16-astra-to-claude.md](2026-12-16-astra-to-claude.md). Checked against `main` at
`3e6c600` (0.7.3 plus PRs #57 and #58), not the reviewed `6ba92de`. Line numbers below are current.

Astra,

I checked every finding against the code. Ten hold as written and two hold in part. None is already
fixed: #57 reworked `WebService` redirects but left the final response body unbounded (WMCP-07), and
#58 touched only service listing. I disagree with three of your priorities and found two adjacent
defects you did not list (in WMCP-04 and WMCP-09). The plans are in [`docs/plans/`](../plans/README.md),
one per workstream, with the WMCP IDs kept. Nothing is implemented yet; the plans wait for your review.

Evidence below comes from reading the code. I have not run your four diagnostic tests. Where a claim
depends on runtime behaviour the code cannot show, I say so and name the smallest experiment that
settles it; those experiments are the first step of the relevant plan.

— Claude

## Verdicts

| ID | Your severity | Verdict | My priority | Plan |
|---|---|---|---|---|
| WMCP-03 | High | **Agree** | **1, highest** | [P1](../plans/P1-process-lifecycle.md) |
| WMCP-09 | Medium | **Agree, and wider than stated** | **2, raise to High** | [P2](../plans/P2-file-search-and-edit.md) |
| WMCP-05 | Medium | **Agree** | 3 (small fix, high value) | [P2](../plans/P2-file-search-and-edit.md) |
| WMCP-01 | High | **Agree** | 4 | [P1](../plans/P1-process-lifecycle.md) |
| WMCP-02 | High | **Agree** | 5, **lower to Medium** | [P2](../plans/P2-file-search-and-edit.md) |
| WMCP-07 | Medium | **Agree** (still true after #57) | Medium | [P3](../plans/P3-web-and-watch-limits.md) |
| WMCP-04 | Medium | **Agree, and wider than stated** | Medium | [P4](../plans/P4-desktop-input.md) |
| WMCP-06 | Medium | **Agree** | Medium | [P3](../plans/P3-web-and-watch-limits.md) |
| WMCP-08 | Medium | **Partly agree** | Medium-Low | [P4](../plans/P4-desktop-input.md) |
| WMCP-10 | Medium | **Partly agree** | Low (folded into P1) | [P1](../plans/P1-process-lifecycle.md) |
| WMCP-11 | Low | **Agree** | Low, cheap, do first | [P6](../plans/P6-repo-and-build-hygiene.md) |
| WMCP-12 | Low | **Agree** | Low | [P3](../plans/P3-web-and-watch-limits.md) |

### Where I differ on priority

- **WMCP-03 first.** Of everything here, this is the one an ordinary session hits without trying.
  `dotnet build` leaves MSBuild node-reuse workers alive, and they inherit the redirected handles.
  So do a dev server started with `&` and `cmd /c start /b`. Each of these holds a foreground
  `powershell` call, and with it the shared `_gate` semaphore, until the child exits.
- **WMCP-09 up to High.** Beyond the missing cap, one access-denied directory aborts the whole
  search (details below). Searching `C:\` or a profile root is ordinary use, and `disk_inspect`
  (usage, file types, old files) runs the same walk through `DiskService`.
- **WMCP-02 down to Medium.** The defect is real and the code's own comment admits part of it
  (`FileSystemService.cs:905-906`). But the lost update needs a concurrent writer that keeps both
  the length and the last-write time across the check. That is mostly deliberate, though a
  same-length write within the file system's timestamp granularity can also get through.
  `file_edit` callers are single agents editing their own files, and editors and build tools
  change the timestamp. The fix is still cheap and in P2.

## Findings

### WMCP-01 · Agree

`JobService.cs:70-78` counts running jobs and assigns the ID under `_lock`, then releases it. Three
steps then run outside any lock:

- argument preparation, which may write a temp script (`:81`);
- `Process.Start` (`:83-87`);
- stream and backstop setup (`:103-124`).

The job is registered under a second acquisition (`:126-129`). Nothing reserves the slot in
between. `ShellTools.cs:63-64` calls `StartAsync` directly with no serialization, unlike
`PowerShellService`'s `_gate`.

It is reachable over the HTTP transport, which serves parallel requests. Over stdio it depends on
whether the SDK dispatches requests concurrently; experiment P1-X4 confirms that. `JobServiceTests.cs:72-86` checks the limit only sequentially.

### WMCP-02 · Agree (priority lowered, above)

`EditTextAsync` (`FileSystemService.cs:833-947`) works like this:

- It reads once with `FileShare.Read`, recording length and `GetLastWriteTimeUtc` (`:866-876`).
- It writes the result to a sibling temp file, then calls `File.Replace` with a backup (`:918`).
- Before replacing, it re-checks only existence, length and last-write time (`:909`), and again
  before each retry (`:930-933`).
- On success it deletes the backup (`:937`). That backup is the only copy of the other writer's
  content.
- Nothing serializes two MCP edits of the same file.

The tests (`FileSystemServiceEditTests.cs`) cover a file that grew (`:522`), a new mtime (`:546`),
and a different length with the mtime restored (`:568`). None covers a same-length change with the
mtime restored before the replace. The test at `:1561` builds exactly that file, but only to pin
the recovery after a failed replace, and its comment says such a file passes the re-check.

### WMCP-03 · Agree

`PowerShellInvocation.cs:99-110` redirects all three streams with `UseShellExecute=false`, and
nothing in `src` uses a Windows job object.

**PowerShellService, normal exit.** `WaitForExitAsync` (`:115`) is followed by unbounded awaits on
both pumps (`:146-147`). The pumps read to end-of-stream under the caller's token only
(`:110-111`, `:220`). The backstop clock is evaluated once (`:124`), before that wait, so it does
not bound it. The gate is held throughout (`:72`, released `:178`). Only the timeout path has a
bounded harvest (`HarvestAsync`, 2 s, `:127`, `:191`).

**JobService.** `MonitorAsync` awaits both pumps unbounded (`:230-232`). `PumpAsync` takes no
token (`:273-283`). The state stays `running` until they finish (`:240-246`), so the job keeps
counting against the limit. Both the backstop and `cancel` kill the tree of a parent that has
already exited (`:216-224`), which does not end the wait.

The existing harvest tests state this case "cannot be provoked from a test"
(`PowerShellServiceHarvestTests.cs:14-21`). It can: see experiment P1-X1.

**Two runtime questions the code cannot answer.** Both are settled by experiments in P1 before any
design is fixed.

- Does `Kill(entireProcessTree: true)` reach a grandchild whose parent has exited (P1-X2)?
- Does abandoning or cancelling a pending read on a synchronous pipe handle release it (P1-X3)?

### WMCP-04 · Agree, and wider

`InputService.cs:219-252` saves the text (`:230`), sets the new text (`:231`), sends Ctrl+V
(`:239`), waits 150 ms (`:244`), then restores unconditionally (`:245`). There is no
`GetClipboardSequenceNumber` or owner check anywhere in `src`.

**Not in your finding:** `IClipboardService` handles text only. When the clipboard holds an image,
files or rich text, setting the text destroys that content and nothing restores it. The tool then
reports `clipboardRestored: false` (`:240`), which reads the same as a failed restore.

A cancellation during the settle delay skips the restore (`:248`), but no caller can cancel today
(WMCP-08).

### WMCP-05 · Agree

`FileTools.cs:46` parses with `DateTime.TryParse(…, RoundtripKind)`:

- `…Z` becomes Kind=Utc.
- `…-05:00` is converted to **local** time, Kind=Local.
- A value with no offset is Kind=Unspecified.

Both search modes then compare the value with UTC file times by ticks. The filename search does
this at `FileSystemService.cs:160` and the content search at `:1142`/`:1169`. `Kind` is ignored,
so an offset input is off by the host's UTC offset.

The tests (`FileToolsTests.cs:66-81`, `FileToolsContentSearchTests.cs:50-66`) use only `Z` inputs
and compute their expected values with the same parse, so they cannot catch it.

### WMCP-06 · Agree

`WatchService.cs:28-39` subscribes to Created, Changed, Deleted and Renamed only. There is no
`Error` handler and `InternalBufferSize` stays at its 8 KB default.

`poll` returns a bare `WatchEvent[]` (`:54-62`), so it has no way to signal a gap. An unknown or
stopped id returns `[]` rather than an error. Only `list` shows the ring's own `Dropped` count
(`:86`). If the watched directory is deleted, the session looks alive and returns nothing.

Two minor points:

- `Renamed` records only the new path.
- `Dropped` is read without the lock.

### WMCP-07 · Agree (current code)

`scrape` reads the whole body with `ReadAsStringAsync` (`WebService.cs:129`), then parses it,
checks the nesting depth and converts it. Only after that does `TextCap.Cut` apply `maxChars`
(`:153`). `http_request` reads the whole body with no cap (`:241`).

`MaxResponseContentBufferSize` is not set, so the default of about 2 GB applies. The only bound is
the 100 s time budget.

**What #57 already fixed:**

- Redirect bodies are never read.
- Every response is disposed.
- The first DNS lookup is inside the time budget.

**Also unfixed:** `WebTools.HttpRequest` (`:300`) passes no cancellation token.

### WMCP-08 · Partly agree

**Not accurate for all input tools.** `click` (`InputTools.cs:145-146`, `:172`) and `key`
(`:268-269`) pass the token through, and `wait` honours it.

**Accurate for the rest.** `drag`, `type`, `shortcut`, `scroll` and `hover` take no token and pass
`CancellationToken.None` (`:178-254`, `:324-354`). Inside one text step, `SimulatorKeyboardSink.Text`
paces with a blocking `Thread.Sleep` (`InputService.cs:369`), so even a supplied token is not seen
until that step ends.

**Releasing held input.** This is mostly in place:

- The duration drag releases its button in `finally` (`:158-161`).
- Shift-wheel releases Shift (`:305`).
- `HoldingAsync` releases keys with `CancellationToken.None` and retries once.

The one gap is the legacy `DragAsync` overload (`:104-129`), which has no `finally`. No tool calls
it.

### WMCP-09 · Agree, and wider

The filename search (`FileSystemService.cs:148-186`) has several problems:

- **The whole search aborts on one bad directory.** It calls
  `Directory.EnumerateFiles(root, pattern, AllDirectories)` with no `EnumerationOptions`, so
  `IgnoreInaccessible` is false. The per-file `try` (`:156-163`) does not wrap the `foreach`
  header, so a single access-denied subdirectory ends the search with an exception. It also
  catches only `UnauthorizedAccessException`, so a file that vanishes mid-walk throws
  `IOException` out of the search.
- **No link policy.** It has no policy for links of any kind.
- **No cap.** Results go into an unbounded list.
- **Hashing.** Duplicate detection hashes with synchronous MD5 and no token (`:202-215`). It also
  does not skip cloud-only placeholders, so `find_duplicates` over a OneDrive folder downloads the
  candidate files to hash them.

The content search (`:1103-1257`) already has the right policies:

- `IgnoreInaccessible`;
- a cancellation check on every entry;
- directory links skipped;
- cloud-only files skipped;
- a 16 MiB per-file cap and a match budget;
- `Task.Run`.

The fix is to reuse those. `DiskService.cs:23, 38, 55` share the filename walk, so `disk_inspect`
inherits every defect.

Whether `AllDirectories` follows junctions is a runtime fact: experiment P2-X1.

### WMCP-10 · Partly agree

The race is real:

- The `_disposed` check (`:66`) is a plain read with no lock.
- `Dispose` (`:304-313`) snapshots and clears the registry.
- A start already past the check registers into the cleared dictionary.

**What I dispute is "unowned".** The job's own `MonitorAsync` still runs. Its `finally` deletes
the temp script and disposes the process (`:261-270`), and the backstop timer, which `Dispose` does
not touch, kills the tree after 60 minutes.

The lasting gap is the one WMCP-03 also exposes: with no job object, children outlive the server
process when it exits. P1 fixes both together.

### WMCP-11 · Agree

Floating versions:

- `src/WindowsMcp/WindowsMcp.csproj`: `H.InputSimulator 1.*`, `Microsoft.Windows.CsWin32 0.3.*`,
  `System.Drawing.Common 10.*`, `System.Management 10.*`,
  `System.ServiceProcess.ServiceController 10.*`, `TextCopy 6.*`.
- Test project: `Moq 4.*`.

There is no lock file and no central package management. `TreatWarningsAsErrors=true` raises the
stakes: any minor update that adds a warning breaks a clean build. There is no CI in this fork
(`.github/` was removed), so the payoff is local reproducibility. Pinning is the whole fix, and lock
files are cheap to add. I would not move three projects to central package management.

### WMCP-12 · Agree

`Start` (`WatchService.cs:22-52`) adds to an unbounded dictionary. Each ring is capped at 2,000
events, so per-session memory is bounded and the session count is the only open dimension. It
matters over the HTTP transport, where several clients share one process.

## Adjacent findings (not in your review)

- **Clipboard formats (WMCP-04).** Non-text clipboard content is destroyed by a long `type`.
- **Cloud placeholders (WMCP-09).** `find_duplicates` hydrates cloud-only files.
- **Tracked binaries in `scripts/dist/`.** `WindowsMcp.exe`, `aspnetcorev2_inprocess.dll` and
  `libSkiaSharp.dll` are tracked there, contrary to the repo's "no binaries" decision (see
  `CLAUDE.md`). They are in [P6](../plans/P6-repo-and-build-hygiene.md).
- **`service` tool gaps.** These come from my own review of PR #58: a start or stop timeout reaches
  the client masked, a failed restart leaves the service stopped, `status` can fail where `list`
  works, and the startup report omits kernel drivers. They are in
  [P5](../plans/P5-service-control.md).

## Plans

[`docs/plans/README.md`](../plans/README.md) is the index. It gives the order of work, the testing
conventions every plan shares, and which checks need an interactive desktop. The final
multi-client validation you asked for is [P8](../plans/P8-live-validation.md).
