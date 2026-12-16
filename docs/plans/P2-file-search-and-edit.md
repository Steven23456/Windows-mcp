# P2 · File search and edit: bounded walks, correct instants, no lost updates

Covers **WMCP-09** (filename search walk), **WMCP-05** (timestamps with an offset) and **WMCP-02**
(a stale edit overwrites a concurrent change). Evidence: [reply](../reviews/2026-12-16-claude-to-astra.md).
Conventions: [index](README.md).

Revisions from [Astra's plan review](../reviews/2026-12-16-astra-plan-review.md): **P2-A** (step 3,
the matching-hash cleanup), **P2-B** (step 1, the duplicate candidate budget).

## Goal

1. **Search:** `file_search` and `disk_inspect` finish over any tree. Inaccessible folders, links and
   cloud placeholders are skipped and counted, never fatal. Results are bounded and visibly
   truncated. Cancellation is honoured everywhere, hashing included.
2. **Timestamps:** two strings that describe the same instant give the same result on any host time
   zone.
3. **Edits:** `file_edit` never silently discards a change it did not read. If another writer
   changes the file at any point, that writer's content survives. The caller gets an error that
   says where it is.

## Files

- **Services:**
  - `src/WindowsMcp/Services/FileSystemService.cs`: `SearchAsync`, `HashFile`, `EditTextAsync`,
    the content-search walk.
  - `src/WindowsMcp/Services/DiskService.cs`: a consumer of `SearchAsync`.
- **Tools:** `src/WindowsMcp/Tools/FileTools.cs` (`file_search` parsing and shape, `file_edit`).
- **Abstractions:**
  - `src/WindowsMcp.Abstractions/IFileSystemService.cs`
  - `Models/FileSystemDtos.cs`: `FileSearchHit`, and a new `FileSearchResult`.
- **Tests:**
  - `tests/WindowsMcp.Tests/Services/FileSystemService*Tests.cs`
  - `Tools/FileTools*Tests.cs`
  - `Services/DiskServiceTests.cs`

## Decisions (decided 2026-12-16: the recommended options)

1. **`file_search` (name mode) shape.**
   - **Recommended:** `{ "hits": [...], "truncated": bool, "maxResults": n, "skipped": { "inaccessible": n, "links": n, "cloudOnly": n } }`,
     in a minor version (0.8.0), recorded under CHANGELOG *Changed*.
   - **Alternative:** keep the bare array, cap it silently, and log truncation to stderr only.
     I advise against it: a cap the caller cannot see is the defect we are fixing.
   - Content mode already returns an object, so the two modes become consistent.
2. **A timestamp with no offset.**
   - **Recommended:** a value like `2026-12-01T10:00` or `2026-12-01` means host local time.
   - **Alternative:** it means UTC, which is today's accidental behaviour.
   - Either way, the `[Description]` states the rule.

## Step 0 · Experiments (scratchpad)

| ID | Question | Experiment | Changes |
|---|---|---|---|
| **P2-X1** | Does `Directory.EnumerateFiles(root, "*", AllDirectories)` follow a directory junction and a directory symlink? Does a junction loop (`a\loop` → `a`) recurse until `PathTooLongException`? | In a temp tree, run `mklink /J` and `mklink /D` (the second needs Developer Mode or elevation; the junction alone is enough), then enumerate. | Confirms the size of the WMCP-09 link risk. The fix (skip links, as content search does) is the same either way. |
| **P2-X2** | Does reading a cloud-only file's attributes through `FileSystemInfo` hydrate it, and does opening it hydrate it? | On a OneDrive "online-only" file: check `Attributes` (`RecallOnDataAccess`, `Offline`), then open it and watch the cloud icon. | Confirms the attributes to skip before hashing. |
| **P2-X3** | With another handle open on the target for **write** with `FILE_SHARE_DELETE` (and read/write sharing): does `File.Replace` succeed, does that handle then write into the displaced (backup) file, and does a `CreateFile(GENERIC_READ \| DELETE, FILE_SHARE_READ)` on the backup fail with a sharing violation while that handle is open and succeed once it closes? Repeat with a writable memory-mapped view instead of a handle. | A ~40-line console program in a temp folder. | Confirms the mechanism step 3 relies on to exclude writers before deleting a backup (P2-A). If the deny-write open does **not** detect a writer in some case, that case always keeps the backup. |

## Step 1 · One traversal policy for both searches (WMCP-09)

**Change.** Extract the content search's walk (`FileSystemService.cs:1128-1180`) into one internal
`EnumerateCandidates(root, pattern, ct)` used by both modes. It keeps the existing rules exactly,
including what they deliberately do **not** skip:

- `EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }`;
- `ShouldRecursePredicate`, which skips only directory **links** (a junction or directory
  symlink, `IsDirectoryLink`) and counts them as `links`. A reparse directory that is not a link,
  such as a OneDrive folder, is walked as an ordinary folder, as today;
- `ShouldIncludePredicate`, which checks cancellation on every entry, and the per-file skip that
  today runs in the loop (`:1173`). Two separate checks, as today:
  - a file that is a **link** (`ReparsePoint` and `IsLink`) is counted as `links`. Other file
    reparse points (hydrated cloud files, deduplicated files) are kept;
  - a file that is **not on disk** (`NotOnDisk`: `Offline`, `RecallOnOpen` or
    `RecallOnDataAccess`) is counted as `cloudOnly`, whether or not it is a reparse point;
- a count of the inaccessible directories `IgnoreInaccessible` swallows. Enumerate with a custom
  `FileSystemEnumerable` whose `ShouldRecursePredicate` probes access, or count the entries whose
  transform throws. Pick whichever the step-0 tree shows is reliable.

A file that vanishes or throws `IOException` mid-walk is counted under `inaccessible`, not thrown.

`SearchAsync` runs on `Task.Run` like the content search, collects hits up to `maxResults`
(default 1,000, range 1 to 10,000, new tool parameter `max_results`), and sets `truncated`.

**Duplicates.**
- `find_duplicates` groups by size first (as today).
- It hashes only size groups of two or more, with `SHA256.HashDataAsync(stream, ct)` (cancellable,
  async), on files opened `FileShare.ReadWrite | FileShare.Delete`.
- Cloud-only files are never hashed.
- **Order of the bounds (P2-B).** Three separate budgets, applied in this order:
  1. **Candidate budget** (enumeration). Every file the walk yields is held as a `(size, path)`
     candidate, up to `MaxDuplicateCandidates` = 250,000 (an internal constant, about 50–80 MB of
     paths at worst; tests lower it). When the walk would exceed it, enumeration **stops**: the
     pass groups and hashes only what it collected, and reports the coverage as incomplete. No
     spill to disk: a filename tool over a quarter-million files is better narrowed by `root` or
     `pattern`, and the result says so.
  2. **Hashing budget.** Only size groups of two or more are hashed, up to 4 GiB of bytes hashed
     in total (a constant). Past it, hashing stops and the coverage is incomplete.
  3. **`maxResults` applies last, to the duplicate groups returned**, never to candidates. Groups
     are returned whole, in today's order, until the next group would exceed
     `maxResults` hits. So a duplicate pair found near the end of a walk is never lost to an
     earlier cap on candidates.
- **Visible coverage.** `truncated` is true whenever any bound was hit. A new field,
  `incomplete` (omitted when complete), says which and how far the pass got:
  `{ "reason": "candidateBudget" | "hashBudget" | "maxResults", "candidatesExamined": n,
  "bytesHashed": n }`. It ships inside the same 0.8.0 shape change as decision 1, so it adds no
  second break. Name mode uses only `"maxResults"`.

**Service shape.** `IFileSystemService.SearchAsync` returns `FileSearchResult(FileSearchHit[] Hits, bool Truncated, int MaxResults, SearchSkips Skipped, SearchCoverage? Incomplete)`.
`DiskService` must not be capped. Its usage, file-type and old-file reports aggregate over every
file. They move to a new streaming overload, `IAsyncEnumerable<FileSearchHit> EnumerateAsync(root,
pattern, ct)`, which uses the same walk and holds no hit list in memory. They stop calling
`SearchAsync`.

| Test row | Level | Name |
|---|---|---|
| A tree with an inaccessible subfolder: the search completes, returns the other hits, `skipped.inaccessible ≥ 1` (folder ACL set to deny the current user; restored in teardown) | Integration | `FileSystemServiceSearchTests.Inaccessible_folder_is_skipped_and_counted` |
| A junction loop is skipped, counted under `links`, and the search terminates | Integration | `..._Junction_loop_is_not_followed` |
| A file deleted between enumeration and stat is counted, not thrown (seam: an enumeration hook deletes it) | Unit + temp dir | `..._File_vanishing_mid_walk_is_counted` |
| 1,500 matching files with `max_results:1000` return 1,000 hits and `truncated:true`. 999 files return `truncated:false`. | Integration (temp dir) | `..._Results_are_capped_and_truncation_is_visible` |
| Cancellation mid-walk throws `OperationCanceledException` within 200 ms | Integration | `..._Cancellation_stops_the_walk` |
| Cancellation during the hash of a 512 MiB sparse file stops within 500 ms | Integration | `..._Cancellation_stops_hashing` |
| A cloud-only attribute (simulated: the attribute predicate is fed a synthetic `FileSystemEntry` through the seam) is skipped and never opened | Unit | `..._Cloud_only_files_are_not_hashed` |
| Duplicate groups are found as today (existing tests kept). A locked file is skipped (existing test at `FileSystemServiceTests.cs:121`). | Integration | existing |
| `file_search` returns the object shape, and content mode is unchanged | Unit (tool, mocked service) | `FileToolsTests.Name_search_returns_hits_truncated_and_skipped` |
| `disk_inspect` usage over a tree with an inaccessible folder completes, and its totals match the readable files | Integration | `DiskServiceTests.Usage_completes_over_an_inaccessible_folder` |
| **Duplicate near the end (P2-B).** 2,000 files of distinct sizes plus one duplicate pair written last, `max_results:2`, candidate budget above 2,002: the pair is returned and `truncated:false` | Integration (temp dir) | `FileSystemServiceSearchTests.Duplicate_found_late_in_the_walk_is_returned` |
| **Candidate budget hit.** The same tree with the budget lowered to 1,000: the walk stops, `truncated:true`, `incomplete.reason:"candidateBudget"`, `candidatesExamined:1000`, and memory held is bounded (the candidate list's count never exceeds the budget, asserted through an internal counter) | Integration | `..._Candidate_budget_stops_the_walk_and_says_so` |
| **Hash budget hit.** Budget lowered to 1 MiB with two 2 MiB duplicate groups: `incomplete.reason:"hashBudget"` and `bytesHashed` ≤ budget + one buffer | Integration | `..._Hash_budget_stops_hashing_and_says_so` |
| `maxResults` returns whole groups: three groups of 2, `max_results:5` returns two groups (4 hits), `incomplete.reason:"maxResults"` | Integration | `..._Max_results_returns_whole_groups` |
| Cancellation during duplicate **enumeration** (before any hashing) throws within 200 ms | Integration | `..._Cancellation_stops_duplicate_enumeration` |
| `disk_inspect` totals over a tree larger than both the candidate budget and `maxResults` (both lowered) are complete, because it streams through `EnumerateAsync` and no search bound applies | Integration | `DiskServiceTests.Usage_totals_ignore_search_bounds` |

**Step test:** `FullyQualifiedName~FileSystemServiceSearch|FullyQualifiedName~FileSystemServiceTests|FullyQualifiedName~FileToolsTests|FullyQualifiedName~DiskService`

## Step 2 · Instants, not wall-clock strings (WMCP-05)

**Change.** Add `internal static DateTime ParseCutoffUtc(string s, TimeZoneInfo zone)` in `FileTools`:

- `DateTimeOffset.TryParse(s, InvariantCulture, DateTimeStyles.None, out var dto)` succeeds and
  the string contains an explicit offset or `Z`: use `dto.UtcDateTime`.
- No offset: interpret the value in `zone` per the decision (recommended: local), with
  `TimeZoneInfo.ConvertTimeToUtc`.
  - **Invalid local time** (inside the spring-forward gap): `ArgumentException` naming the gap.
  - **Ambiguous local time** (the fall-back hour): use the **earlier** UTC instant, which is the
    one with the **daylight** offset (for Eastern, `01:30` → `-04:00` → `05:30Z`, not `06:30Z`).
    Do not rely on `ConvertTimeToUtc`, whose default for an ambiguous time is the standard offset:
    take `zone.GetAmbiguousTimeOffsets(local)`, convert with each, and pick the smaller UTC value.
    Say so in the `[Description]`.
- The tool passes `TimeZoneInfo.Local`, and tests pass `"Eastern Standard Time"`.

The result is a `DateTime` with `Kind=Utc`. The service asserts that kind: `ArgumentException` if
not `Utc`, which pins the contract for future callers. Both search modes compare
`LastWriteTimeUtc >= cutoff`, inclusive. Today it is `< since` excluded, which is the same rule.
Pin it.

| Test row | Level | Name |
|---|---|---|
| `2026-12-01T15:00:00Z`, `2026-12-01T10:00:00-05:00` and `2026-12-01T16:00:00+01:00` give the same UTC instant | Unit | `FileToolsTimeTests.Equivalent_instants_parse_equal` (theory) |
| Under the Eastern zone, `2026-12-01T10:00` (no offset) is 15:00Z (local), or 10:00Z under the UTC alternative | Unit | `..._No_offset_is_local_time` |
| `2026-03-08T02:30` (Eastern) is refused as a nonexistent local time | Unit | `..._Spring_forward_gap_is_refused` |
| `2026-11-01T01:30` (Eastern) is the earlier instant, 05:30Z | Unit | `..._Fall_back_hour_takes_the_earlier_instant` |
| A file modified exactly at the cutoff is included, and one 1 tick earlier is excluded, in both modes | Integration (temp file, `File.SetLastWriteTimeUtc`) | `FileToolsTests.Cutoff_is_inclusive_in_both_modes` |
| The Astra repro: a file at 14:00Z with cutoffs `15:00Z` and `10:00-05:00` is excluded by both, in both modes | Integration | `FileToolsTests.Equivalent_cutoffs_agree_on_a_non_utc_zone` |
| The existing tests that computed their expected value with the old parse are rewritten to use literal UTC values | Unit | `FileToolsTests.cs:66-81`, `FileToolsContentSearchTests.cs:50-66` |

**Step test:** `FullyQualifiedName~FileToolsTime|FullyQualifiedName~FileToolsTests|FullyQualifiedName~FileToolsContentSearch`

## Step 3 · Edits that cannot lose another writer's change (WMCP-02)

**Change.**

1. **Read identity.** While the read handle is open, record:
   - the file ID (`GetFileInformationByHandleEx(FileIdInfo)`: volume serial + 128-bit ID; CsWin32);
   - the length and last-write time (fast pre-check);
   - a **SHA-256 of the bytes read**. They are already in memory for the edit.
2. **Serialize MCP edits.** Use a keyed `SemaphoreSlim`:
   - The key is the canonical path: `Path.GetFullPath`, case-insensitive, after resolving the final
     path through the handle (`GetFinalPathNameByHandle`), so two spellings share one lock.
   - It is held from the read until the replace or recovery completes.
   - Entries are reference-counted and removed at zero, so the dictionary does not grow.
3. **Check before replacing**, on the first attempt and on every retry:
   - **Fast check:** existence, length, mtime.
   - **Then identity:** open the target with `FileShare.ReadWrite | FileShare.Delete`, compare the
     file ID, hash the content and compare it with the recorded hash.
   - Any difference throws the existing caller-facing "changed since it was read" `IOException`.
4. **Verify after replacing.** `File.Replace` moves the displaced file to the backup.
   - **Backup hash matches:** nobody wrote between check and replace, **as far as this reader
     saw**. That alone does not make the backup safe to delete (P2-A): a program that opened the
     target earlier for write, with `FILE_SHARE_DELETE`, still holds a writable handle that
     `File.Replace` moved along with the file, so its next write lands in the backup. Deletion
     therefore needs write-exclusion that lasts until the delete itself:
     1. Open the backup **once** with `CreateFile(GENERIC_READ | DELETE, FILE_SHARE_READ)` (CsWin32).
        Denying write and delete sharing means the open **fails** if any other handle or mapped
        view has write access, and no new writer can open it while we hold it.
     2. Through that same handle, hash the content and compare it with the recorded hash.
     3. Still through that handle, mark it for deletion
        (`SetFileInformationByHandle(FileDispositionInfo)`), then close it. There is no close and
        reopen between the check and the delete.
     4. **If the exclusive open fails** (sharing violation or anything else), or the hash differs
        on this second read: **keep the backup**. The edit has landed, so this is not an error:
        the result adds `"retainedBackup": "<path>"` and a sentence: "another program still had the
        previous version open for writing; anything it writes now goes to `<path>`". The backup is
        never routed through `RecoverFromFailedEdit` or any other unconditional cleanup.
   - **Backup hash differs:** another writer won the gap. Do not delete it.
     1. Move our edited file aside to a **short sibling name independent of the target's
        basename**, like the existing temp and backup names (`~wmcp-<16 hex>.edit`, built as at
        `FileSystemService.cs:890-894`), so a 250-character file name cannot push it past the
        limit.
     2. Restore the other writer's content with a **non-overwriting** move:
        `File.Move(backup, target, overwrite: false)`. The target path is empty after step 1, so
        this needs no `File.Replace` (which requires an existing destination).
     3. If the move fails because the target has **reappeared** (a third writer recreated it),
        do not overwrite it. Keep the backup under its `~wmcp-` name as a second recovery file.
     4. Throw `IOException`: "`<path>` was changed by another program while it was being edited.
        Its content is kept; your edit is saved as `<aside>`" plus, in case 3, "the other
        program's earlier version is saved as `<backup>`". Re-read the file and re-apply. This is
        caller-facing.
   - **Any step fails:** leave every file where it is and name every path in the message. Never
     delete or overwrite a recovery file.
   - **This path never calls `RecoverFromFailedEdit`.** That cleanup (`FileSystemService.cs:997-999`)
     deletes the backup when the target holds the originally read bytes, which is right for a
     replace that failed, but wrong here: if a third writer puts the original bytes back during
     conflict recovery, the backup is the only copy of the intervening writer's change. Post-replace
     conflict recovery deletes nothing.
5. The existing hard-link refusal, the retry and `RecoverFromFailedEdit` stay.

The `[Description]` of `file_edit` gains one sentence on the conflict behaviour.

| Test row | Level | Name |
|---|---|---|
| Astra's repro: at `Stage.EditRead`, write same-length content and restore the mtime. The edit is refused, and the file holds the other writer's bytes. | Integration (existing StageHook) | `FileSystemServiceEditTests.Same_length_change_with_mtime_restored_is_refused` |
| The same change made during a sharing-violation retry is refused | Integration | `..._Same_length_change_during_retry_is_refused` |
| The file is replaced by a different file with the same length, mtime and content hash (rename-over), which a file-ID check catches | Integration | `..._Replaced_file_is_refused_by_identity` |
| **The gap after the check:** a new stage `Stage.BeforeReplace` writes same-length content. The edit restores the other writer's content, keeps our result as the `.wmcp-edit-` file, and throws the conflict message naming both. | Integration | `..._Write_in_the_check_replace_gap_is_recovered` |
| The restore fails (seam: the restoring move throws): both files are kept and both paths named | Unit seam + temp dir | `..._Failed_conflict_restore_keeps_both_files` |
| The target is recreated between moving our edit aside and restoring (seam stage): nothing is overwritten, three files remain (the new target, our edit, the earlier version), and the message names both recovery files | Integration | `..._Recreated_target_during_restore_is_not_overwritten` |
| During conflict recovery, a third writer recreates the target with the **originally read** bytes (seam stage): the backup holding the intervening writer's change is kept and named, and nothing is deleted | Integration | `..._Original_bytes_recreated_during_recovery_keep_the_backup` |
| A 250-character target name still gets a valid recovery file name | Integration | `..._Recovery_name_fits_a_long_target_name` |
| **Writer holding the old file (P2-A).** At `Stage.EditRead` (after the edit's initial `FileShare.Read` handle, `FileSystemService.cs:866`, has closed; opening earlier would make that read fail and the test would never reach the replace) the stage hook opens the target for write with `FileShare.ReadWrite \| FileShare.Delete`, writes nothing, and keeps the handle open across the replace. The edit succeeds, the backup is **kept**, and `retainedBackup` names it. The test then writes through its handle: those bytes are in the file at the reported path | Integration | `..._Writer_holding_the_displaced_file_keeps_the_backup` |
| **Late write against the matching-hash path (P2-A).** A new stage `Stage.BeforeBackupDelete`, reached after the exclusive open and hash: the stage hook tries to open the backup for write and gets a sharing violation (the write is excluded), and the delete then completes | Integration (StageHook) | `..._Write_during_backup_cleanup_is_excluded` |
| With no other handle open, the matching-hash path deletes the backup as today and adds no `retainedBackup` | Integration | `..._Uncontended_edit_still_deletes_its_backup` |
| Two concurrent `EditTextAsync` calls on the same file through different spellings (`C:\x\A.txt` and `c:\X\a.TXT`) serialize, and both edits land in order | Integration | `..._Concurrent_edits_of_one_file_serialize` |
| Edits to two different files run in parallel (the second is not blocked by the first's held StageHook) | Integration | `..._Edits_of_different_files_do_not_block` |
| The lock dictionary is empty after 100 sequential edits of distinct files | Unit (internal count) | `..._Edit_locks_are_released` |
| Every existing `FileSystemServiceEditTests` row stays green | Integration | existing |

**Step test:** `FullyQualifiedName~FileSystemServiceEdit|FullyQualifiedName~FileToolsEdit`

## Compatibility

- **Changed** (0.8.0): the shape of a name-mode `file_search`, and its default cap of 1,000.
- **Changed:** a timestamp without an offset is local time (if decided).
- **Added:** `max_results`, the conflict-recovery file, `incomplete` on `file_search`, and
  `retainedBackup` on `file_edit` (omitted when the backup was deleted).
- `disk_inspect` output: unchanged shape. Totals now complete over inaccessible folders, where
  before the call failed.

## Acceptance criteria

1. Every row is green.
2. **Live:** `file_search root:"C:\\" pattern:"*.log" max_results:50` completes with
   `truncated:true` and `skipped.inaccessible > 0`, with no error.
3. **Live:** `disk_inspect mode:usage path:"C:\\Users"` completes.
4. **Live:** a `file_search` with `modified_since` of `…-05:00` and one of the equivalent `…Z`
   return identical hits on this machine.
5. **Live:** a `file_edit` whose target changes during the call. This needs a second client:
   P8's multi-client run covers it, not repeated here.

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~FileSystemService|FullyQualifiedName~FileTools|FullyQualifiedName~DiskService`
2. **headless**, once.
3. **live:** acceptance 2 to 4. Add rows FILE_SEARCH-xx and DISK_INSPECT-xx to `docs/testing/e2e-test-plan.md`.
4. `review-agent` → `docs-agent` (README tool table, `docs/architecture/COMPONENTS.md`
   FileSystem/Disk rows, SKILL.md if it shows `file_search` output) → PR.
