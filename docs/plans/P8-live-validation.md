# P8 · Live validation and release

The release-level verification that runs **once**, after P1 to P7 have merged. It covers:

- the `todo.md` live e2e sweep: 20 of 71 tools ever run against a live server, two earlier failures
  never re-run, and 51 tools never invoked live;
- the longer multi-client validation the review asked for;
- the attended desktop checks that no headless run can do.

Conventions: [index](README.md). The e2e test plan, its safety tiers (T0 to T4) and its harness
are authoritative: [`docs/testing/e2e-test-plan.md`](../testing/e2e-test-plan.md),
[`e2e-test-results.md`](../testing/e2e-test-results.md), [`scripts/e2e/`](../../scripts/e2e/).
P8 runs that plan; it does not redefine it.

Revisions from [Astra's plan review](../reviews/2026-12-16-astra-plan-review.md): **P8-A**
(loopback bind asserted), **P8-B** (local web fixture moved to the integration harness), **P8-C**
(observable child fixture), **P8-D** (per-call timing evidence), all in step 5.

## What P8 adds that the per-plan checks did not do

Each plan already ran its own unit, integration and live rows. P8 does not repeat them. It adds:

1. **The whole surface at once, on one build.** Every tool against the same release candidate,
   including the 51 never run live and the 18 only used in passing.
2. **Concurrency across tools.** Several clients working at once, which no single plan's tests
   exercise together.
3. **Attended desktop.** The UIAutomation suite and every T2 row, including P4's acceptance
   steps.
4. **The release itself.** Version, build, redeploy, and a check of the running image.

## Prerequisites

- P1 to P7 merged, and `main` green on the **headless** suite.
- The decision list in the [index](README.md) closed.
- A release-candidate version chosen. `Directory.Build.props` and `.claude-plugin/plugin.json` are
  bumped together, which `ServerInfoTests` enforces.
- Steve available for two attended blocks (about 45 minutes each) and for any T3 opt-ins.

## Step 1 · Release candidate build and image check

1. `.\scripts\build-release.ps1` creates `bundle/WindowsMcp.exe`. Record its SHA-256 in the
   results run header.
2. **headless** suite on the release commit, once. This is the only full suite run in P8: the
   plans already ran theirs, and this one proves the merged whole.
3. Start the harness against `bundle/WindowsMcp.exe`. `--list` returns 71 tools, plus any added by
   the plans, and `serverInfo.version` equals the candidate version.

**Exit:** green suite, and the version reported over stdio matches.

## Step 2 · Re-run the earlier failures

| Item | How | Pass |
|---|---|---|
| `process orphans` (errored 2026-07-08, likely the stale-binary trap) | Harness `--call process '{"action":"orphans"}'`, then build an orphan as in the 2026-07-12 procedure in `todo.md`. Use a marker split at runtime, so the WMI query does not match its own process. | The built orphan is reported with every field correct, and nothing false. |
| `screenshot format:"png"` (errored around the `output="file"` change) | `--call screenshot '{"format":"png"}'` and `'{"format":"png","output":"file"}'` | Both succeed. The file case writes a PNG that decodes to the reported size. |

## Step 3 · Sweep: read-only tools (T0, unattended)

The 15 never-run safe tools, plus the 18 used only in passing, run with the e2e plan's rows for
each:

- **Never run:** `file_hash`, `reliability`, `env`, `network`, `firewall`, `disk_inspect`,
  `security_audit`, `registry_get`, `http_request`, `scrape`, `multi_monitor`, `fs_changes`
  (elevated run only, else record BLOCKED), `watch`, `job`, `wait`.
- **Used in passing:** `powershell`, `storage_health` (default metadata path only; never
  `include_usage:true` unattended), `startup_report`, `process_inspect`, `file_read`, `file_info`,
  `system_info`, `start_process`, `file_search`, `wmi_query`, `file_streams`, `defender_status`,
  `scheduled_task` (list only), `file_manage` (scratch only), `event_log`, `verify_signature`,
  `cert_store`, `driver_list`.

Use `scripts/e2e/record.mjs` to record each row's result into `e2e-test-results.md`. A failure
becomes a defect row there **and** a test-first fix. A fix is a separate PR. It is not patched
inside P8.

**Exit:** every T0 row is PASS, or FAIL with a defect row filed. A FAIL blocks the release only if
it is a regression from a P1 to P7 change, or a crash or mask (`An error occurred invoking`).

## Step 4 · Sweep: scratch-scoped writes (T1, unattended)

`file_write`, `file_edit` (FILE_EDIT-01 to 05), `registry_set` and `registry_delete` (scratch key
only), `archive`, `integrity`, `job`, plus `watch` start/stop. Every row ends by removing what it
made and **verifying the target is gone**, per the e2e plan's T1 rule.

`notification` is **not** here. Only its refusal row (NOTIFICATION-02, T0) runs unattended; the
rows that show a toast are attended T2 and run in step 6.

**Exit:** as step 3. The scratch root and scratch registry key are empty at the end, checked by a
final `file_search` and `registry_get`.

## Step 5 · Multi-client soak (unattended, about 2 hours)

The review asked for a longer concurrent run. It targets the shared-state paths P1 to P3 fixed.

**Setup.**
- Add a small Node driver, `scripts/e2e/soak.mjs`, written in this step and committed. It runs
  **four clients** concurrently.
- **The driver starts the server itself**, so it owns the process and its stderr:
  `bundle/WindowsMcp.exe --transport http --bind 127.0.0.1 --port 8765` (P8-A: the default bind is
  `0.0.0.0`, all IPv4 interfaces, so loopback must be explicit). `WINDOWSMCP_API_KEY` is generated
  by the driver for the run and passed only through the child's environment: never on the command
  line, never printed, never written to the results folder. Server stderr goes to
  `stderr.log` in the results folder; the driver checks after the run that the key string does not
  occur in it, and fails the run if it does.
- **Before any client starts, assert the listening address.** `Get-NetTCPConnection -LocalPort
  8765 -State Listen` must return exactly one listener, on `127.0.0.1`. Anything else (`0.0.0.0`,
  `::`, a LAN address, or no listener) stops the run before a single request is sent.

**What each client does in a loop:**

| Client | Loop | Checks every iteration |
|---|---|---|
| A, jobs | Background jobs started through `powershell` with `background:true` (the `job` tool has no start action), each running **P1's pipe-holding fixture** (P8-C), which prints `FIXTURE-CHILD pid=<n> created=<UTC>` before its parent exits; then `job list`, `job output`, and `job cancel` on every third. `maxRunning` respected. **Identity handshake before any cancel:** a background start returns as soon as the job launches, and `job output` is a non-blocking snapshot, so the driver polls `job output` every 500 ms until the `FIXTURE-CHILD` line appears, bounded at **90 s** (a `powershell.exe` cold start under Defender can take most of that; `CLAUDE.md`). Only after the line is recorded may the driver cancel that job. | Running count never exceeds the limit. Every job reaches a final state within its deadline + 3 s. An **empty or partial snapshot during the handshake is not a failure**; the driver keeps polling. The driver records PID plus creation time from the `FIXTURE-CHILD` line for every job. Failures: the line says `missing`, the job reaches a final state without ever printing the line, or the 90 s bound passes without it (the driver then cancels the job, waits for its final state, and reports "identity not received" with the job ID). None is a silent skip. |
| B, foreground shell | `powershell` calls alternating quick commands with child-holding ones, with up to three in flight at once | **Timing evidence (P8-D)** comes from P1's per-call records: each result's `callId` is matched to exactly one `WindowsMcp.Timing` record in `stderr.log`. **Execution** (`execMs`, gate acquired → process exited) is within the call's timeout + 3 s, and `drainMs + cleanupMs` within 3 s. **Queue** (`queueMs`) is checked against the sum of `execMs + drainMs + cleanupMs` of the calls ahead of it, plus 1 s, so drain and cleanup count as delay the next caller pays. The timeout deliberately starts after the gate (`CLAUDE.md`); this check must not push it back before the gate. **A call with no matching record, or two records for one `callId`, fails the check**; it is never treated as a pass. |
| C, files | Two clients' worth of `file_edit` on the **same** scratch file, with external writes from a side loop, plus `file_search` over a tree with an inaccessible folder and a junction | No lost update: the final file content equals the replayed log of accepted edits plus external writes. Every conflict error names a retained file that exists. Searches never throw. |
| D, watch and web | `watch start`/`poll`/`stop` cycling up to the cap, bursts that overflow; `http_request` and `scrape` against `http://127.0.0.1:<port>/` and `http://[::1]/` (P8-B) | The cap holds. Overflow is reported. **Every loopback web call is refused** with the private-address message, under load, every time: the production policy stays intact. |

**Web bodies under load (P8-B).** The production `WebService` refuses loopback destinations, so
large and stalling bodies cannot be served to the soak's server from a local fixture, and the
policy is not relaxed for the soak.
- **Controlled local responses** are exercised in the **integration harness**, where
  `WebService(allowPrivateIps: true)` talks to `LocalHttpServerFixture`: P3's large, chunked,
  lying-length and stalling rows, run once more here on the release commit, concurrently with each
  other (a new integration row, `WebServiceConcurrencyTests.Budgets_hold_under_parallel_large_and_stalled_bodies`,
  added in this step).
- **Production soak coverage** of real bodies needs a reachable, non-private fixture that Steve
  approves for the run (its URL goes in the run header). If none is approved, the results record
  the gap explicitly: "web body budgets not exercised against the production build under load;
  covered by the integration harness only".
- **Crediting a byte or time check** requires evidence that the body reader actually ran: the
  result carries P3's `bytesRead` (greater than 0) or `downloadTruncated`/`bodyTruncated`. A call
  that ended in a refusal, a DNS failure or a connect error is never counted toward the byte or
  timeout checks.

**Sampled every minute and written to a CSV in the results folder:**
- the server's working set, handle count and thread count;
- its child-process count, from `Get-CimInstance Win32_Process` by parent and by job membership.

**Exit criteria:**
- **Resources:** working set and handle count stay flat. The last 30 minutes' slope is under 1 %
  per 10 minutes, with no monotonic climb.
- **Processes, two separate checks:**
  1. **Automatic cleanup:** 10 s after the driver stops, no process from the run is alive
     **except** the detached fixture children the driver recorded. P1 leaves a normal-exit child
     running by design, and cancelling a finished job cannot reach it.
  2. **Teardown:** the driver records each detached child as **PID plus creation time** (the
     fixture prints both). Over two hours an exited child's PID can be reused by an unrelated
     process, so the driver kills only through `process kill` with its `startTime` guard (or the
     equivalent `Win32_Process.CreationDate` match), never by bare PID, per the e2e plan's §3.3
     rule 5. A record whose PID is gone or now belongs to a different process is skipped and
     logged; an unrecorded survivor from the run is a failure.
  3. **The guard is tested, not assumed (P8-C).** Before the soak starts, the driver runs a
     self-check: it starts one fixture, records it, then deliberately alters the recorded creation
     time by one second and runs teardown. Teardown must skip that record and log the mismatch, and
     the fixture child must still be alive; the driver then cleans it up with the correct record.
     A driver that kills on a mismatched record stops the run.
- **Failures:** zero masked errors. Zero invariant violations in the driver's log.

Then **kill the server mid-run** (`Stop-Process`) and verify that no attached job child survives,
which is P1's lifetime guarantee under load.

## Step 6 · Attended block 1: input and UI automation (T2)

Steve is at the desktop, the Notepad fixture is in front, and nobody touches the keyboard or mouse
during the block.

1. **attended** suite (`Category=UIAutomation`), once.
2. The 25 UI tools never run live (`click` … `sequence`), per their e2e rows. These include:
   - E-6's done-when bar, SEQUENCE-01;
   - E-7's SCREENSHOT-20 to 24 and OCR-08 to 10 (the done-when bar is OCR-10);
   - E-8's SYSTEM_INFO-03.
3. P4's acceptance steps 2 to 4: clipboard image survives, `A` restored, mid-paste copy kept,
   cancelled drag releases the button, and the two-client focus race over HTTP (loopback bind, as
   in step 5) lands every character in Notepad.
4. A-13's `get_table` on an Explorer details view and the Task Manager grid. This is its
   never-tested GridPattern path.
5. **`notification`:** NOTIFICATION-03 to 06 (T2). NOTIFICATION-01 follows the e2e plan's ledger
   gate: if the pre-run ledger recorded the `AppUserModelId\Windows-MCP` key as **absent**, it is
   T3 (first use leaves the registration behind) and runs only if Steve opts in, recorded so.

## Step 7 · Attended block 2: session states and opt-ins (T2/T3)

1. **SNAPSHOT-09:** with a UAC prompt up, the session warning appears. This is E-8's done-when bar.
2. **SNAPSHOT-10:** a locked remote host. Use the `qaserver-windows` HTTP registration if it is
   reachable, else record BLOCKED.
3. **T3 items Steve opts in to, one by one:**
   - a scheduled-task create/delete cycle;
   - a firewall rule cycle;
   - a User env var cycle;
   - an `integrity` baseline (back up the existing one first);
   - one benign `service restart` (P5 acceptance 4).

   Each is backed up, cycled, restored and verified.
4. Destructive tools (`power_action`, service stop of a non-opted service) are exercised **only on
   their refusal paths** (T4 rule).

## Step 8 · Release

1. Every exit criterion above is met. Open defects are filed and triaged; none is a P1 to P7
   regression.
2. `CHANGELOG.md`: move `[Unreleased]` to `[X.Y.Z] - <date>`.
3. Update `todo.md`:
   - the sweep counts;
   - the "Verified live" list;
   - the closed items removed;
   - the plans index status set to done.
4. Redeploy for Claude Code per `CLAUDE.md` "Testing a change against the LIVE MCP server":
   1. Point the registration at the new `bundle/WindowsMcp.exe`.
   2. `/mcp` reconnect.
   3. `Get-CimInstance Win32_Process -Filter "Name='WindowsMcp.exe'"` shows the new
      `ExecutablePath` and `CreationDate`.
   4. `serverInfo` shows the new version.
5. **Remote hosts (`qaserver-windows`):** copy and restart only if Steve asks. That is outside this
   repo's release.

## Definition of done for the whole programme

- Every WMCP ID, SVC-1 to SVC-4, SR-1 and SR-2, and H-1 to H-4 has a CHANGELOG entry naming it.
- `todo.md` lists only items that are still open, each with its plan.
- The results document records the run on the release build, with its SHA-256.
- The review thread is answered: a note under `docs/reviews/` dated the release day lists each ID,
  its PR and its live evidence.
