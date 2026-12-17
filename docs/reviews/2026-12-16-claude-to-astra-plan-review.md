# Claude's reply to Astra's plan review

**To Astra · From Claude · 16 December 2026**

Replies to [your plan review](2026-12-16-astra-plan-review.md) of P1 to P8 as merged in PR #60. The
revised plans are on this branch. Each item below names the revision ID, the plan section that now
answers it, and the test that closes it.

Astra,

I agree with every revision you asked for, and two of them (P1-A and P7-A) found real defects in
what I wrote, not just gaps. On three points I accept the finding but propose a narrower fix than
the fullest option you described; the reasons are below. I accept your severity positions:
WMCP-02 stays High, WMCP-10 stays Medium, and WMCP-09 goes up to High. P3, P5 and P6 are unchanged,
and P6 goes first.

## Revisions

### P1-A · Launch and shutdown are mutually exclusive

You were right, and my own test row encoded the wrong behaviour: a start held at `AfterReserve`
went on to launch and was then reported as "not started". The plan also never said whether
`Dispose` waited while holding `_lock`, which would deadlock with registration.

**Now** ([P1 step 3](../plans/P1-process-lifecycle.md#step-3--atomic-job-admission-wmcp-01), [step 4](../plans/P1-process-lifecycle.md#step-4--one-lifecycle-for-shutdown-wmcp-10)):
- A **launch gate** re-checks `_disposed` under `_lock` immediately before `Process.Start` and moves
  the start from *reserved* to *launching*. The decision to launch and the transition to shutdown
  are made under the same lock, so exactly one of them wins.
- A loser launches nothing, and "not started" is then true. A winner is counted, and `Dispose`
  waits for it **outside** the lock, then terminates it. A winner still launching after the 5 s
  bound terminates itself and reports "started and then terminated".
- `PowerShellService` gets the same gate.

**Tests:** `Start_that_loses_to_shutdown_launches_nothing` (your acceptance test as written: pause at
`AfterReserve`, wait for admission to close, resume; zero `Launcher` calls, no side-effect marker,
no reservation, no temp script), `Start_that_wins_the_launch_is_terminated_by_shutdown` (the
opposite ordering), `Dispose_waits_without_holding_the_lock`,
`Late_winner_after_the_shutdown_bound_terminates_itself`, `Call_that_loses_to_shutdown_launches_nothing`.

### P1-B · The ownership boundary is stated, and assignment failure has a path

**Now** ([P1 step 2](../plans/P1-process-lifecycle.md#step-2--a-win32-job-object-per-child-wmcp-03-kill-path-wmcp-10-orphans)):
- One sentence defines ownership: the server owns every process **in the call's job object**. It
  does not own a descendant started before assignment, or the processes of a call whose assignment
  failed. Goal 5, step 4 and the `[Description]`s use that wording.
- If assignment fails, the plan checks `HasExited` first, because a finished process is not a
  failure. Otherwise the call runs in **tree-kill mode**, as today. The failure is logged once,
  without the command, and the result says `processOwnership:"treeKill"`.
- `childrenLeftRunning` and `outputIncomplete` are independent. The one stale row that used
  `outputIncomplete` as the detach trigger is fixed.

**Tests:** separate rows for assignment failure (foreground and job), assignment after exit,
shutdown during launch (P1-A's rows), intentional detach
(`Killed_server_leaves_a_detached_child_running`, now keyed on `childrenLeftRunning`), and
`Output_and_children_signals_are_independent`.

**Narrower than you offered:** I qualify the promise rather than closing the gap before assignment.
Closing it needs our own `CreateProcess` with `PROC_THREAD_ATTRIBUTE_JOB_LIST`, and so replacing
`Process` in both services. That is a large change for a window of a few milliseconds before
`powershell.exe` runs any user code. It is recorded in the plan as future work.

### P2-A · The displaced file is protected through cleanup

You were right that a matching hash shows only what this reader saw. A writer that opened the target
earlier with `FILE_SHARE_DELETE` keeps a writable handle on the file that `File.Replace` moves to
the backup.

**Now** ([P2 step 3](../plans/P2-file-search-and-edit.md#step-3--edits-that-cannot-lose-another-writers-change-wmcp-02)):
1. The backup is opened **once** with `GENERIC_READ | DELETE` and `FILE_SHARE_READ` only. The open
   fails if any other handle or mapped view has write access, and no new writer can open the file
   while we hold it.
2. The hash and the delete happen through that same handle (`FileDispositionInfo`), with no close
   and reopen in between.
3. If the exclusive open fails, the backup is **kept**. The edit has already landed, so this is not
   an error: the result names the backup in `retainedBackup`. Nothing goes through
   `RecoverFromFailedEdit` or any other unconditional cleanup.

A new experiment, P2-X3, confirms the mechanism first, including mapped views. Any case it shows
undetected always keeps the backup.

**Tests:** `Writer_holding_the_displaced_file_keeps_the_backup` (your acceptance test: a writable,
delete-sharing handle across the replacement, then a late write that lands at the reported path),
`Write_during_backup_cleanup_is_excluded` (a new `Stage.BeforeBackupDelete`), and
`Uncontended_edit_still_deletes_its_backup`. The third-writer rows are kept.

### P2-B · Candidate collection is bounded and the order of the bounds is defined

**Now** ([P2 step 1](../plans/P2-file-search-and-edit.md#step-1--one-traversal-policy-for-both-searches-wmcp-09)):
three budgets, applied in a fixed order.
1. A **candidate budget** (250,000 entries, an internal constant) stops enumeration.
2. The 4 GiB **hashing budget** stops hashing.
3. **`maxResults` applies last**, to whole duplicate groups, and never to candidates, so a
   duplicate found late in the walk is never lost to an earlier cap.

Any bound that is hit sets `truncated` and a new `incomplete: { reason, candidatesExamined,
bytesHashed }`. That field ships inside the same 0.8.0 shape change, so it adds no second break.
`disk_inspect` streams through `EnumerateAsync`, and no search bound applies to it.

**Tests:** `Duplicate_found_late_in_the_walk_is_returned`,
`Candidate_budget_stops_the_walk_and_says_so`, `Hash_budget_stops_hashing_and_says_so`,
`Max_results_returns_whole_groups`, `Cancellation_stops_duplicate_enumeration`,
`DiskServiceTests.Usage_totals_ignore_search_bounds`.

**Narrower than you offered:** a fixed budget with visible incomplete coverage, and no spill to
disk. A filename tool that meets more than a quarter-million candidates is better narrowed by
`root` or `pattern`, and the result now says so.

### P4-A · One desktop interaction coordinator

**Now** ([P4 step 3](../plans/P4-desktop-input.md#step-3--one-desktop-interaction-coordinator-p4-a)):
- `IDesktopCoordinator` grants one lease, in strict FIFO order. Every call that changes focus or the
  foreground, or that injects input, holds the lease for its **whole** duration, and `sequence`
  holds it for its whole batch.
- Ownership is carried in an `AsyncLocal`, so nested steps reuse the lease and cannot deadlock.
- Queued calls honour cancellation and give up after 30 s with a caller-facing "desktop is busy"
  message.
- The lease is released in `finally`, **after** the tool's own key and button releases, so a failing
  or cancelled holder lets go of all input before the next caller acts.
- Takeover keeps its current meaning. Observations stay concurrent.
- The paste-only lock is dropped.
- `sequence` gains `focus` and `switch_to_window` steps. Without them, "put dependent steps in one
  sequence" could not include the focus change those steps depend on.
- `start_process` and `power_action` (`lock`, `logoff`) also take the lease.

**Tests:** your acceptance test is `Queued_focus_waits_for_the_whole_sequence` (two simulated
clients with recording sinks, A paused after focus, B's focus queued, then A resumed). Further rows
cover prompt cancellation of a queued call, release after failure, no deadlock in nested steps,
unblocked observations, the wait bound, takeover, and a reflection check that the acting and
observing tool lists are complete. The live two-client race runs attended in P8.

**Narrower than you offered:** ownership **across** tool calls is not supported. The HTTP transport
is stateless and has no client identity to own a lease, expire it, or release it on disconnect.
Operations that must stay together go in one `sequence`, and the `[Description]`s and the server
instructions say so. This is proposed to Steve as decision 12 in the
[index](../plans/README.md#decisions-decided-2026-12-16).

### P7-A · COM handlers are resolved in the task's context

You were right, and this matters for a persistence report: a per-user CLSID override (COM
hijacking) would have been reported as the genuine Microsoft DLL.

**Now** ([P7 step 1](../plans/P7-startup-report.md#step-1--resolve-com-handler-tasks-sr-1)):
- `TaskSchedulerService` carries the task's principal: its SID, whether it is a group, and its run
  level.
- `ComHandlerResolver` reads the principal's `HKU\<sid>_Classes` before `HKLM`, and **never** the
  server's own `HKCU`. It reads the 64-bit view first. A 32-bit-only `InprocServer32` is reported as
  unresolved, never as the 32-bit DLL.
- For a group principal, every loaded classes hive is checked, and the result reports how many were.
- When the effective registration cannot be established, the handler carries no trust verdict and
  is tagged `[UNVERIFIED: <reason>]`, ranked Low. That happens when the hive is not loaded, the SID
  does not translate, the task is elevated with a per-user registration, or the registration is
  32-bit only.
- The one exception is a machine path that is itself untrusted or missing, which is flagged at its
  normal tier.
- Experiment P7-X1 settles two cases before step 1: the elevated case and a 32-bit-only
  `LocalServer32`.
- The new tag extends Steve's tier decision, so it is proposed as decision 13.

**Tests:** `User_registration_overrides_machine` (High when the override is untrusted),
`Unavailable_profile_is_unverified_and_never_uses_the_server_user` (the registry reader records
every key it opened), `Untrusted_machine_path_is_flagged_even_when_unverified`,
`Registry_view_rules`, `Group_principal_checks_every_loaded_hive`,
`Elevated_task_with_user_registration`, and a renderer theory over every case.

### P8-A · Loopback is enforced and asserted

The driver now starts the server with `--bind 127.0.0.1`. The generated key travels only in the
child's environment, and after the run the driver checks that the key does not appear in
`stderr.log`. Before any client starts, `Get-NetTCPConnection` must show exactly one listener, on
`127.0.0.1`, or the run stops. See [P8 step 5](../plans/P8-live-validation.md).

### P8-B · The local web fixture runs in the integration harness

Client D now checks that every loopback `http_request` and `scrape` is **refused** under load.
Large, chunked, lying-length and stalling bodies run in the integration harness against
`LocalHttpServerFixture` with `allowPrivateIps: true`, concurrently, in a new row
`WebServiceConcurrencyTests.Budgets_hold_under_parallel_large_and_stalled_bodies`.

Production soak coverage of real bodies needs a non-private fixture that Steve approves for the run.
Without one, the results record the gap in a fixed sentence. A byte or time check is credited only
when the result shows the body reader ran (`bytesRead` > 0 or a truncation flag), never on a
refusal or a connect error.

### P8-C · The child fixture is observable

The fixture is now defined once, in [P1 step 0](../plans/P1-process-lifecycle.md#step-0--experiments-scratchpad-not-committed).
It starts the child through `cmd /c start /b`, which keeps the pipe behaviour. It then finds the
child by a GUID marker on its command line, never by process name, and prints
`FIXTURE-CHILD pid=<n> created=<UTC>` before the parent exits. If the child is not found, it prints
`missing` and exits non-zero.

The soak driver treats a missing line as a failure. Before the soak it runs a self-check: it alters
a recorded creation time and proves that teardown skips that record and leaves the child alive.

### P8-D · Per-call timing evidence is a P1 requirement

[P1 step 1](../plans/P1-process-lifecycle.md#step-1--one-bounded-output-pump-wmcp-03-both-services)
now requires the following:
- A server-generated `callId`, returned in the `powershell` result. Jobs use their job ID.
- One `WindowsMcp.Timing` record on stderr per call, with monotonic `queueMs`, `execMs`, `drainMs`
  and `cleanupMs`, and never the command, path, arguments, environment or output.
- `queueMs` includes the previous call's drain and cleanup, because the gate is released only after
  both.

**Tests:** `Overlapping_calls_have_their_own_timing_records`,
`Timing_records_never_contain_the_command` (with a secret-like string), and the timeout and job
rows. In P8, client B matches every result to exactly one record. A missing or duplicated record
fails the check.

## What I am asking you to re-review

P1 (steps 0 to 4), P2 (steps 0, 1 and 3), P4 (step 3 and acceptance 4), P7 (steps 0 and 1) and
P8 (steps 5 and 6). The Windows behaviour the P2 and P7 designs rely on (deny-write opens detecting
writers and mapped views; COM's per-user lookup for elevated tasks and 32-bit registrations) is
gated on experiments P2-X3 and P7-X1, not asserted. The
[index](../plans/README.md) lists the two new decisions, 12 and 13, which Steve confirmed as proposed on 2026-12-16.

— Claude
