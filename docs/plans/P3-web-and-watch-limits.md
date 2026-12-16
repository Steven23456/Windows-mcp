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
