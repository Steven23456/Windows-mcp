# P3 · Web and watch limits: byte budgets, visible watcher loss, session cap

Covers **WMCP-07** (no byte budget on HTTP bodies), **WMCP-06** (watcher errors invisible) and
**WMCP-12** (no limit on watch sessions). Evidence: [reply](../reviews/2026-12-16-claude-to-astra.md).
Conventions: [index](README.md).

## Goal

1. No web fetch holds more than a fixed number of body bytes in memory. A download limit stays
   distinct from output truncation, and both are visible to the caller.
2. A client polling a watch session can tell when it missed events, and when the session died.
3. The number of watch sessions is bounded, and admission is atomic.

## Files

- **Web:**
  - `src/WindowsMcp/Services/WebService.cs`
  - `src/WindowsMcp/Tools/WebTools.cs`
  - `src/WindowsMcp.Abstractions/Models/` (`HttpResponseDto`, `ScrapeResult`)
- **Watch:**
  - `src/WindowsMcp/Services/WatchService.cs`, `EventRingBuffer.cs`
  - `src/WindowsMcp/Tools/WatchTools.cs`
  - `src/WindowsMcp.Abstractions/Models/` (`WatchEvent`, the session info record)
- **Tests:**
  - `tests/WindowsMcp.Tests/Services/WebService*Tests.cs`, `Fixtures/LocalHttpServerFixture.cs`
  - `Services/WatchServiceTests.cs`, `EventRingBufferTests.cs`, **new** `Tools/WatchToolsTests.cs`

## Decisions (decided 2026-12-16: the recommended options)

1. **Default byte budgets.**
   - **Recommended:** `scrape` reads at most **8 MiB** of HTML. Pages larger than that are rare,
     and the Markdown output cap is 1,000,000 characters.
   - **Recommended:** `http_request` reads at most **4 MiB**, overridable per call with
     `max_bytes`, from 1 KiB to 64 MiB.
2. **`poll` of an unknown or stopped id.**
   - **Recommended:** throw `KeyNotFoundException` naming the id and listing the live ids.
     Caller-facing.
   - Today it returns `[]`, which hides a dead session.
3. **Watch session cap.** **Recommended:** 32 per process, as a constant. It is not a CLI flag until
   someone needs one.

## Step 0 · Experiment (scratchpad)

| ID | Question | Experiment | Changes |
|---|---|---|---|
| **P3-X1** | Which `FileSystemWatcher.Error` exceptions does Windows raise? An overflow is `InternalBufferOverflowException`. When the watched directory is deleted, renamed, or its share goes away, is `Error` raised at all, or do events simply stop? Does `EnableRaisingEvents` turn false? | Watch a temp directory with `InternalBufferSize = 4096`. Create 5,000 files in a tight loop, then delete the directory, and log every event and `Error`. | Sets how step 3 classifies `degraded` against `failed`. |

## Step 1 · Streamed body with a byte budget (WMCP-07)

**Change.** Add one internal reader,
`ReadBodyAsync(HttpResponseMessage r, long maxBytes, CancellationToken ct) → (string Text, long BytesRead, bool Truncated)`:

1. Open `r.Content.ReadAsStreamAsync(ct)`. The response is already `ResponseHeadersRead` (#57).
2. Copy into a pooled buffer up to `maxBytes`. Read **one byte past** the limit to tell "exactly
   the limit" from "more". Stop reading at the limit. The response is disposed by the caller's
   existing `using`, which aborts the rest of the transfer.
3. **Decode to match `ReadAsStringAsync`:**
   - the charset from `Content-Type` if valid;
   - else a BOM (UTF-8, UTF-16 LE/BE, UTF-32);
   - else UTF-8.
4. **Truncation inside a multi-byte sequence:** decode with a `Decoder` and `flush:false`, then
   drop the incomplete tail. Never emit U+FFFD for a sequence the limit cut.
5. `Content-Length` larger than the budget is **not** refused up front. Read to the budget and
   mark it truncated. A server can lie about the length, so the stream read is the only real
   bound.
6. The fetch's time budget (#57) covers the body read, so cancellation runs through body
   consumption.

**`scrape`:**
- Reads at most 8 MiB, then parses, then converts.
- `ScrapeResult` gains `DownloadTruncated` and `BytesRead`.
- The existing `truncated` field keeps its meaning: the Markdown output was cut at `max_chars`.

**`http_request`:**
- Reads at most `max_bytes`.
- `HttpResponseDto` gains `BodyTruncated` and `BytesRead`.
- `WebTools.HttpRequest` takes and passes a `CancellationToken`. Today it passes none.

| Test row | Level | Name |
|---|---|---|
| A chunked body with no `Content-Length` and 20 MiB of data: `scrape` returns `downloadTruncated:true` with `bytesRead` = 8 MiB, and the reader's own buffer stays bounded: an internal `BodyReadStats.PeakBufferedBytes` reported by `ReadBodyAsync` is at most the budget plus one read chunk (64 KiB). This measures the reader directly; per-thread allocation counters miss network work and continuations on other threads, and HTML parsing and conversion are measured separately, not here | Integration (fixture endpoint `/big?bytes=&chunked=`) | `WebServiceScrapeTests.Large_chunked_page_is_read_to_the_budget` |
| A body of exactly `max_bytes` returns `bodyTruncated:false`. One byte more returns `true`. | Integration | `WebServiceRequestTests.Budget_boundary_is_exact` |
| A declared `Content-Length` of 1 GB is not refused up front: the fixture sends 5 MiB (past the 4 MiB budget) and keeps the connection open; the call returns at the budget with `bodyTruncated:true` and does not wait for the rest | Integration (fixture) | `..._Large_declared_length_is_read_to_the_budget` |
| A body that ends **below** its declared `Content-Length` (declared 1 MiB, 100 KiB sent, then the connection closes) is an incomplete message, not a short success: the call fails with a caller-facing `IOException` saying the response ended early | Integration (fixture) | `..._Premature_end_of_body_is_an_error` |
| UTF-8 multi-byte content cut by the budget mid-sequence has no U+FFFD at the end | Unit (`ReadBodyAsync` over a `StreamContent`) | `WebServiceBodyTests.Cut_inside_a_multibyte_sequence_drops_the_fragment` |
| `charset=windows-1252`, a UTF-16 BOM and no charset all decode the same as `ReadAsStringAsync` for a body under the budget | Unit | `WebServiceBodyTests.Decoding_matches_ReadAsStringAsync` (theory) |
| A body that stalls is a `TimeoutException` within the budget (existing #57 test kept) | Integration | existing `/stall-body` test |
| `max_bytes` outside 1 KiB to 64 MiB is an `ArgumentException` naming the range | Unit (tool) | `WebToolsTests.Max_bytes_is_range_checked` |
| A cancelled `http_request` stops reading (the tool passes its token) | Unit (tool, mocked service records the token) | `WebToolsTests.Http_request_passes_its_cancellation_token` |

**Step test:** `FullyQualifiedName~WebService|FullyQualifiedName~WebTools`

## Step 2 · Watch session cap and atomic admission (WMCP-12)

**Change.** `Start` checks `_sessions.Count >= MaxSessions` under the lock that adds the session.
The watcher is created before the lock and disposed if admission fails, so the lock is never held
across watcher creation. The refusal is an `InvalidOperationException`: "N watch sessions are
already running (the limit is 32): <ids>. Stop one with `watch stop`." A watcher that fails to
start (missing directory, as today) adds nothing and takes no slot.

| Test row | Level | Name |
|---|---|---|
| The 33rd `Start` is refused with the limit message listing the ids. After one `Stop`, a start succeeds. | Unit (internal ctor `maxSessions: 3` for speed) | `WatchServiceTests.Sessions_are_capped_and_stopping_frees_a_slot` |
| 10 parallel starts with `maxSessions: 3` from a barrier admit exactly 3 | Integration | `..._Parallel_starts_respect_the_cap` |
| A start on a missing directory takes no slot | Unit | `..._Failed_start_takes_no_slot` |

**Step test:** `FullyQualifiedName~WatchService`

## Step 3 · Watcher loss is visible (WMCP-06)

**Change.**

- `InternalBufferSize = 64 * 1024`, the documented maximum that is useful for local paths.
- Subscribe to `Error`:
  - **`InternalBufferOverflowException`:** append a synthetic event
    `{ kind: "overflow", path: <watched root>, time }` to the ring, increment `Overflows`, and set
    the session `status = "degraded"`. The watcher keeps running.
  - **Any other error**, or `EnableRaisingEvents` found false (per P3-X1): append
    `{ kind: "error", path: <root>, message }`, set `status = "failed"` and dispose the watcher.
    The session stays listed until stopped, so the client can read why.
- `Renamed` events carry `oldPath`, an additive field.
- **`poll`:**
  - The array shape is kept. Synthetic events are ordinary entries, so no client breaks.
  - When the ring dropped events since the last poll, `poll` prepends one synthetic
    `{ kind: "dropped", count: n }`.
  - An unknown or stopped id throws `KeyNotFoundException` (decision 2).
- **`list`** shows per session: `status` (`ok` / `degraded` / `failed`), `buffered`, `dropped`,
  `overflows`, `lastError`.
- `Dropped` is read under the ring's lock.
- **The `watch` `[Description]`** says:
  - `overflow` and `dropped` mean events were missed, so rescan the directory;
  - `error` means the session stopped.

| Test row | Level | Name |
|---|---|---|
| A burst exceeding a small buffer (internal ctor `bufferSize: 4096`, 5,000 creates) yields an `overflow` event in `poll`, `status:"degraded"`, and the session keeps delivering later events | Integration (temp dir) | `WatchServiceTests.Overflow_is_reported_and_the_session_continues` |
| Deleting the watched directory yields an `error` event (or, per P3-X1, the detected stop), `status:"failed"`, and `list` shows `lastError` | Integration | `..._Losing_the_directory_fails_the_session_visibly` |
| Ring drops appear as one `dropped` entry with the right count on the next poll, and are not repeated on the poll after | Unit (ring of 3) | `..._Ring_drops_are_reported_once` |
| `poll` of an unknown id throws `KeyNotFoundException` naming it | Unit | `..._Poll_of_unknown_id_throws` (replaces `Poll_unknown_id_returns_empty`) |
| A rename event carries `oldPath` | Integration | `..._Rename_carries_old_path` |
| The tool output for these cases is the documented JSON | Unit (tool) | `WatchToolsTests.Poll_and_list_show_loss` |

**Step test:** `FullyQualifiedName~WatchService|FullyQualifiedName~EventRingBuffer|FullyQualifiedName~WatchTools`

## Compatibility

- **Added:**
  - web: `downloadTruncated`, `bytesRead`, `bodyTruncated`, `max_bytes`;
  - watch: `oldPath`, the synthetic event kinds, the `list` status fields.
- **Changed:**
  - `http_request` bodies over 4 MiB are cut by default;
  - `poll` of an unknown id is an error;
  - a 33rd watch session is refused.

## Acceptance criteria

1. Every row is green.
2. **Live:** `http_request` against a public large file (any >10 MB download URL that allows
   GET) returns `bodyTruncated:true`. The server's working set (`process list` on its own PID)
   rises by less than 40 MB during the call.
3. **Live:** `watch start` on a scratch directory, then create 20,000 files through `powershell`,
   then `poll`: an `overflow` entry is present, or none if 64 KB sufficed. Either way, `list` is
   consistent with it.
4. **Live:** `poll` of a made-up id returns the error text.

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~WebService|FullyQualifiedName~WebTools|FullyQualifiedName~WatchService|FullyQualifiedName~EventRingBuffer|FullyQualifiedName~WatchTools`
2. **headless**, once.
3. **live:** acceptance 2 to 4. Add rows HTTP_REQUEST-xx, SCRAPE-xx and WATCH-xx to the e2e plan.
4. `review-agent` → `docs-agent` → PR.

## As built (0.9.0)

Where the code differs from the steps above, the code is what shipped. The version is **0.9.0**
(`Directory.Build.props` and `.claude-plugin/plugin.json`), for decision 5's `poll` behaviour
change and the new body budgets.

**Step 0 (P3-X1), measured on this host.**

- An overflow (`InternalBufferOverflowException`) keeps the watcher running.
- Deleting the watched directory, or its parent, raises `Win32Exception` "Access is denied" and
  stops the watcher.
- Renaming the watched directory raises **nothing**, and any later events would not carry the
  directory's real path. Hence the handle check in step 3.
- Renaming the parent is refused by Windows while the directory is watched.

**Step 1 (WMCP-07).**

- **The reader** is `WebService.ReadBodyAsync(r, maxBytes, ct, stats?)`. It reads into **one
  private buffer**, not a pooled one (review F1/F2): a read abandoned by `WaitAsync` can then only
  write into memory nobody else is handed. The buffer starts at the declared `Content-Length` + 1,
  or one 64 KiB chunk when none is declared, doubles as needed, and never grows past the budget
  plus one byte (nor past `Array.MaxLength`). Peak allocation for the body is about **3× the
  budget** with a declared length and about **5×** without one
  (`WebServiceBodyTests.Allocation_*`). `BodyReadStats.PeakBufferedBytes` is the test seam the
  plan named.
- **Every read goes through `WaitAsync(ct)`**, the stream open included, so a content whose stream
  ignores the token (one `HttpContent`'s base class buffers) still ends with the fetch budget.
- **Decoding.** `Decode` takes the `Content-Type` charset when this runtime knows it, with
  `CodePagesEncodingProvider` registered, so `windows-1252` and other code pages work: before
  P3, `ReadAsStringAsync` failed `scrape` on them. An unknown or unusable charset (`utf-7` is
  disabled) falls back to the byte-order mark, then UTF-8, instead of failing the read. A mark
  matching the chosen encoding is skipped. The character count is taken first and the string
  built at exactly that size.
- **An early end.** `ReadBodyOrEndedEarlyAsync` turns an `IOException`, or an
  `HttpRequestException` wrapping one, during the body read into a caller-facing `IOException`:
  `The response from <url> ended early, before its whole body arrived: …`. Other body failures
  keep the existing fetch-failure path.
- **`maxBytes`** is range-checked twice: the tool refuses outside 1 KiB–64 MiB as an
  `ArgumentException` naming the range before anything is sent, and the service refuses a
  non-positive value. `IWebService.RequestAsync` takes it before the token, defaulting to
  `DefaultRequestBudgetBytes` (4 MiB). `scrape`'s budget is `ScrapeBudgetBytes` (8 MiB).
- A redirect returned unfollowed still has its body skipped: `BytesRead` 0, `BodyTruncated`
  false.

**Step 2 (WMCP-12).**

- The refusal reads `N watch sessions are open (the limit is 32): <ids> (failed: <ids>). Stop one
  with `watch stop`.` **Failed sessions count** against the cap until they are stopped, and are
  named separately.
- The cap is `WatchService.DefaultMaxSessions`; the internal constructor also takes the watcher's
  `bufferSize`, the `ringCapacity` and an `onEvent` hook (a slow handler makes a real burst
  overflow), and `DeliverError` drives the `Error` handler directly.
- A `watch stop` that lands between admission and `EnableRaisingEvents` removes the session and
  the start fails with an `InvalidOperationException` saying it was stopped while starting; any
  other failure there disposes the watcher and frees the slot.

**Step 3 (WMCP-06).**

- **Classification** follows P3-X1: an overflow is `degraded` (only from `ok`, so a failed session
  stays failed) and its `overflow` entry carries the exception's `Message`; anything else is
  `failed`, sets `LastError`, adds an `error` entry and disposes the watcher. A second error after
  a failure is ignored.
- **A moved or renamed directory (review F3, not in the plan).** `Start` opens the service's own
  handle on the directory (`CreateFileW` with `FILE_FLAG_BACKUP_SEMANTICS` and every share mode,
  a private `DllImport`) and records its `GetFinalPathNameByHandleW` path. `Poll` and `List`
  compare the current final path with it, ignoring case (so a junction or `subst` spelling is not a
  move), and fail the session with a message naming where the directory is now. When the handle
  cannot be opened the check is skipped and the watch still runs. `Stop`, `Dispose` and the
  failure itself release the handle, so a failed session does not keep the parent from being
  renamed.
- **A failed session never answers quietly (review F4, not in the plan).** Every `poll` of a
  failed session ends with an `error` entry, appended when the drained batch holds none, so a
  poll can return `max` + 2 entries (the leading `dropped` plus the trailing `error`).
- **`dropped`** comes from `EventRingBuffer.DrainReportingDrops(max, root)`, which drains and
  reports under the ring's one lock, so every event is either drained or counted exactly once
  under concurrency (`EventRingBufferTests.Every_event_is_drained_or_reported_once_under_concurrency`).
  It is reported even when nothing else is buffered. `Dropped` (the lifetime total `list` shows)
  is read under the lock.
- `poll` of an unknown or stopped id lists the open ids, or says `No sessions are open.`. `stop`
  of an unknown id still returns `{stopped:false}`.

**Tests.** The plan's rows are spread over these classes:

- `WebServiceBodyTests` (new; the reader's budget, buffer, cancellation and decoding rows);
- `WatchToolsTests` (new);
- `WebServiceRequestTests`, `WebServiceScrapeTests`, `WebToolsTests`, `WatchServiceTests` and
  `EventRingBufferTests`, extended; `LocalHttpServerFixture` gains the endpoints they use;
- `WatchServiceTests.Poll_unknown_id_returns_empty` is replaced by `Poll_of_unknown_id_throws`
  and `Poll_of_a_stopped_id_throws`.

**Live acceptance.** Not yet recorded. The rows are HTTP_REQUEST-09 and HTTP_REQUEST-10
(criterion 2 and the `max_bytes` range), WATCH-10 (criterion 3), WATCH-11 (criterion 4), WATCH-12
(the rename) and SCRAPE-13 in `docs/testing/e2e-test-plan.md`; HTTP_REQUEST-06, WATCH-01,
WATCH-04, WATCH-08 and WATCH-09 have their P3 expectations.
