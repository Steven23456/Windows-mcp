# P1 · Process lifecycle: bounded output, atomic job admission, owned children

Covers **WMCP-03** (output collection outlives deadlines), **WMCP-01** (concurrent starts exceed
the job limit) and **WMCP-10** (shutdown misses a starting job). Evidence: see the
[reply](../reviews/2026-12-16-claude-to-astra.md). Conventions, commands and definition of done:
see the [index](README.md).

## Goal

These guarantees hold under concurrent requests:

1. No `powershell` call or background job waits on its output streams longer than a fixed bound
   past its own deadline.
2. The shared `powershell` gate and the job slots are always returned.
3. Never more than `maxRunning` jobs exist, counting jobs that are starting.
4. A job is never launched after shutdown begins. A start that loses to shutdown launches
   nothing; a start that wins is accounted for and terminated by shutdown.
5. Every process **in a call's job object** is killed on timeout, cancel, or the server's own exit,
   unless the call deliberately detached it. The ownership boundary is stated in step 2: a
   descendant started before assignment, or the processes of a call whose assignment failed, are
   not in the job and get only the tree-kill fallback.

Revisions from [Astra's plan review](../reviews/2026-12-16-astra-plan-review.md): **P1-A** (step 3
launch gate, step 4), **P1-B** (step 2 ownership boundary and assignment failure), **P8-C** (P1-X1
fixture identity), **P8-D** (step 1 per-call timing).

## Files

- `src/WindowsMcp/Services/PowerShellService.cs`
- `src/WindowsMcp/Services/JobService.cs`
- `src/WindowsMcp/Services/PowerShellInvocation.cs`
- `src/WindowsMcp/NativeMethods.txt` (CsWin32)
- **new** `src/WindowsMcp/Services/ProcessJob.cs` (Win32 job object wrapper)
- **new** `src/WindowsMcp/Services/OutputPump.cs`, extracted from the two services' pump copies
- `src/WindowsMcp.Abstractions/Models/JobDtos.cs`
- the PowerShell result record `PSResult`
- `src/WindowsMcp/Tools/ShellTools.cs` (`[Description]` text only)
- Tests:
  - `tests/WindowsMcp.Tests/Services/PowerShellService*Tests.cs`
  - `JobServiceTests.cs`
  - **new** `ProcessJobTests.cs`
  - **new** `OutputPumpTests.cs`

## Decision (decided 2026-12-16: the recommended option)

**A child that outlives a normal exit.** When the script exits normally but a process it started
still holds the redirected pipe, should the server detach it or kill it?

- **Detach (recommended).** Stop reading after the drain bound, report `outputIncomplete: true`,
  leave the process running.
- **Kill.** Terminate the job object.

An agent running `npm run dev &` or `dotnet build` (MSBuild node reuse) does not want those
killed. On timeout or cancel, the tree is always killed, as today.

The rest of the plan assumes detach. Under kill, step 2 would simply keep `KILL_ON_JOB_CLOSE` set
when a call returns with leftovers.

## Step 0 · Experiments (scratchpad, not committed)

Each experiment is a ~30-line console program. Record each result in this file under
"Experiment results" before step 1 starts.

| ID | Question | Smallest experiment | Changes |
|---|---|---|---|
| **P1-X1** | Can a test reliably make a child hold the pipe after the parent exits, **and name that child before the parent exits**? | The fixture script (below) with redirected streams. Measure the time from `WaitForExitAsync` to stdout end-of-stream, and check that the printed PID and creation time match `Get-CimInstance Win32_Process` for the live child. Repeat 20 times. Expect about 19 s and a match every time. | Turns WMCP-03's "cannot be provoked from a test" into a fixture (step 1) that P8's soak can also clean up safely. |
| **P1-X2** | Does `Process.Kill(entireProcessTree:true)` on an exited parent reach that orphaned `ping`? | Same setup, call `Kill(true)` after the parent exits, check whether `ping` is alive. | If not (expected), only a job object owns orphans. That confirms step 2. |
| **P1-X3** | Does cancelling or abandoning a pending `StreamReader.ReadAsync` on `Process.StandardOutput` release it, and does disposing the `Process` while a read is pending unblock it or hang? | Hold the pipe as in X1. (a) `ReadAsync(buffer, ct)` with ct cancelled at 1 s; (b) `WaitAsync(1 s)` and then `Dispose()`; measure. | Decides how step 1's drain stops a reader: cancellation, closing our handle, or abandoning the task. |
| **P1-X4** | Does the MCP SDK run two `tools/call` requests over **stdio** concurrently? | Send two `wait` calls (`{"seconds":2}`; the existing tool honours cancellation, so no new code is needed) back to back through `scripts/e2e/raw.mjs` (it writes lines without waiting and timestamps every reply; `mcp-stdio.mjs` awaits each response before sending the next, so it cannot show overlap), then compare timestamps. | Says whether WMCP-01 is reachable over stdio or only over HTTP. Does not change the fix. |
| **P1-X5** | With the server process in no job, does a child assigned to a job with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` die when the server is killed (`taskkill /F`)? Does a grandchild started with ShellExecute escape it unless `BREAKAWAY_OK` is set? If the flag is cleared with `SetInformationJobObject` and the handle then closed, does the child survive, and does it survive a later server kill? | Three runs, check with `Get-CimInstance Win32_Process`. | Confirms step 2's detach sequence (clear the flag, then close). |

**The pipe-holding fixture (P1-X1, P8-C).** One script, committed with step 1 as a test asset and
reused by P8's soak. It must keep the pipe behaviour and identify the child **before the parent
exits**:

1. Generate a marker GUID.
2. Start the child with `cmd /c start /b powershell -NoProfile -Command "Start-Sleep 20 # wmcp-fixture-<guid>"`.
   `start /b` makes the child inherit the redirected handles, so it holds the pipe.
3. Poll `Get-CimInstance Win32_Process` for a `CommandLine` containing the marker (up to 5 s).
4. Print one line, `FIXTURE-CHILD pid=<ProcessId> created=<CreationDate as UTC ISO-8601>`, then
   `done`, and exit.

If the child is not found within 5 s the fixture prints `FIXTURE-CHILD missing` and exits non-zero,
so a run never proceeds with an identity it does not have. The marker matches on the command line,
never on a process name, so an unrelated `powershell.exe` can never be picked up.

## Step 1 · One bounded output pump (WMCP-03, both services)

**Today.**
- `PowerShellService` and `JobService` each have their own pump. Both read to end-of-stream.
- **PowerShellService:** bounded only on the timeout path (`HarvestAsync`, 2 s).
- **JobService:** never bounded; `PumpAsync` takes no token.

**Change.** Extract an `OutputPump` used by both services:

- It reads into the existing bounded buffer: the job's tail buffer, or the foreground capture.
- `DrainAsync(TimeSpan grace)` returns `Complete`, or `Incomplete` with the partial output kept.
  `Incomplete` means the stream was still open when the grace ran out.
- Stopping a reader uses whatever P1-X3 proved works:
  - **Expected:** stop awaiting the read task, then close our end of the pipe so the pending read
    completes.
  - **Fallback:** abandon the task and hold the reader alive in a static set until it completes,
    so it is not collected mid-read. Its buffer must already be detached from the result.
- A new constant `OutputDrainGrace` = 2 s replaces `HarvestGrace`. It applies on **every** exit
  path: normal exit, timeout, cancel, backstop.

**PowerShellService.**
- After `WaitForExitAsync`, call `DrainAsync(OutputDrainGrace)` on both pumps, on every path.
  Normal exit never waits unbounded again.
- The gate is released in the existing `finally`, so the gate wait is bounded by
  timeout + grace + kill time.

**JobService.**
- `MonitorAsync` drains with the same grace after the process exits, then sets the final state.
- The state is set even when capture is incomplete, so the slot is freed.

**Result shape (additive).**
- `PSResult` gains `OutputIncomplete` (bool).
- `JobInfo` and `JobOutput` gain `OutputIncomplete`.
- Step 2 adds `ChildrenLeftRunning` (int) to the same three records, set when the job object still
  has live processes after the script exits.
- `PSResult` also gains `CallId` (string), always present; see "Per-call timing evidence" below.
- JSON adds `"outputIncomplete": true` only when true (omit-nulls/default style as elsewhere).
- The `powershell` and `job` `[Description]`s say what it means: "a process the command started
  still held the output open; it was left running (see `process list`)".

| Test row | Level | Name (indicative) |
|---|---|---|
| A stream still open after the grace returns `Incomplete` within grace + 250 ms, with the bytes already read kept | Unit (fake stream that never ends) | `OutputPumpTests.Drain_of_a_stream_that_never_ends_is_incomplete_within_the_grace` |
| A stream that ends inside the grace is `Complete`, with every byte | Unit | `OutputPumpTests.Drain_of_a_stream_that_ends_is_complete` |
| The buffer cap and trimming are unchanged | Unit | existing pump/trim tests, moved |
| Normal exit with a child holding the pipe (P1-X1 fixture): `RunAsync` returns within timeout + grace + 1 s with `OutputIncomplete=true` and the parent's output | Integration | `PowerShellServiceTests.RunAsync_normal_exit_with_a_child_holding_the_pipe_returns_within_the_grace` |
| A second `RunAsync` queued behind it starts within the same bound (the gate is released) | Integration | same class, `..._does_not_hold_the_gate` |
| A background job whose child holds the pipe reaches `completed` with `OutputIncomplete=true` within grace + 1 s of the parent exiting, and its slot is reusable | Integration | `JobServiceTests.Job_whose_child_holds_the_pipe_completes_and_frees_its_slot` |
| No regression: the timeout path still kills, harvests and reports `timedOut` | Integration | existing `RunAsync_backstop_timeout_tears_down_a_runaway_script` |

**Per-call timing evidence (P8-D).** P8's soak judges queue delay and execution bounds from the
server's own measurements, so this step makes them a requirement, not a debug afterthought.

- Every `powershell` call gets a server-generated **call ID** (`ps-<counter>`, unique per process).
  Background jobs use their existing job ID.
- Timestamps come from one monotonic clock (`Stopwatch.GetTimestamp`), never wall time:
  submitted, gate acquired, process started, process exited, drain finished, cleanup finished
  (job object terminated or detached, temp script deleted), gate released.
- One stderr record per call at the end, at `Information` under the logger category
  `WindowsMcp.Timing`:
  `callId, queueMs, execMs, drainMs, cleanupMs, outcome` (`completed` / `timedOut` / `cancelled` /
  `failed`), plus `outputIncomplete` and `childrenLeftRunning`. **Never** the command text, the
  script path, arguments, environment or output.
- The call ID is also returned to the caller as `callId` in the `powershell` result and is already
  present as the job ID for jobs, so a client can match an overlapping call to its own record.
- `queueMs` covers submission to gate acquisition, which includes the previous call's drain and
  cleanup, because the gate is released only after both.

| Test row | Level | Name (indicative) |
|---|---|---|
| Two overlapping calls (the second queued behind the first) each produce exactly one timing record, matched to the right result by `callId`; the second's `queueMs` is at least the first's `execMs + drainMs + cleanupMs` minus 50 ms | Integration | `PowerShellServiceTests.Overlapping_calls_have_their_own_timing_records` |
| A command containing a recognisable secret-like string (`wmcp-secret-<guid>`) never appears in any log record, timing or otherwise | Integration (captured logger) | `PowerShellServiceTests.Timing_records_never_contain_the_command` |
| A timed-out call's record says `timedOut`, and its `drainMs` and `cleanupMs` are present | Integration | `PowerShellServiceTests.Timed_out_call_records_drain_and_cleanup` |
| A background job's record is keyed by its job ID | Integration | `JobServiceTests.Job_timing_record_uses_the_job_id` |

**Step test:** `FullyQualifiedName~OutputPump|FullyQualifiedName~PowerShellService|FullyQualifiedName~JobService`

## Step 2 · A Win32 job object per child (WMCP-03 kill path, WMCP-10 orphans)

**Today.**
- `Kill(entireProcessTree:true)` walks live parent links.
- Per P1-X2 (expected), it misses a grandchild whose parent has already exited.
- Nothing ties children to the server's lifetime.

**Change.** Add `ProcessJob`, a `SafeHandle`-based wrapper over:

- `CreateJobObjectW`, `SetInformationJobObject` with `JOBOBJECT_EXTENDED_LIMIT_INFORMATION`,
  `AssignProcessToJobObject`, `TerminateJobObject`;
- `QueryInformationJobObject` with `JobObjectBasicAccountingInformation`, used to tell whether any
  process is still alive.

These are generated by CsWin32 through `NativeMethods.txt`, with no hand-written COM or P/Invoke
beyond that.

**How each child uses it.**
1. Each `powershell` call and each job creates one `ProcessJob`.
2. It assigns the child immediately after `Process.Start()`.
   - **Gap:** a grandchild started in the few milliseconds before assignment escapes.
     `powershell.exe` takes hundreds of milliseconds before it runs user code, so this is
     documented, not closed.
   - **Closing it would need our own `CreateProcess`** with `PROC_THREAD_ATTRIBUTE_JOB_LIST` (or
     `CREATE_SUSPENDED` then assign then resume), which `Process` cannot do. It means replacing
     `Process` for both services, so it is recorded as future work, not done here.
   - **Assignment failure (P1-B).** If `AssignProcessToJobObject` fails:
     - **The process has already exited** (checked with `HasExited` when assignment fails, since
       the error code for a terminated process is not something to rely on): treat the job as empty
       and continue normally.
     - **Any other failure:** log once per call to stderr with the Win32 error (no command text),
       dispose the empty job, and run that call in **tree-kill mode**: timeout, cancel and backstop
       use `Kill(entireProcessTree:true)` as today. The call still runs and is never failed for
       it, and its result says `"processOwnership": "treeKill"` (additive, omitted when the job
       owns the process) so an operator can see the weaker guarantee.
   - **The ownership boundary, stated once.** The server owns, and kills on timeout, cancel or its
     own exit, **every process in the call's job object**. It does not own (a) a descendant
     started before assignment, or (b) any process of a call in tree-kill mode, whose orphans
     survive a server exit exactly as they do today. Goal 5, step 4 and the `[Description]`s use
     this wording; none promises more.
3. **Timeout, cancel and backstop** call `TerminateJobObject`. That replaces `Kill(entireProcessTree)`
   and also reaches the orphans.
4. **`KILL_ON_JOB_CLOSE` is set on every per-call job** from creation. The server holds the only
   handle, so if the server dies at any point while the call is active, including a hard kill,
   Windows closes the handle and kills the whole tree.
   - **Deliberate detach (the decision):** the trigger is **live processes, not the pipes**. After
     the script process exits normally, the server reads `ActiveProcesses` from
     `QueryInformationJobObject(JobObjectBasicAccountingInformation)`. A descendant can stay alive
     with its own stdout/stderr handles while the output pipes complete normally, so pipe state
     alone would miss it. If `ActiveProcesses > 0`, the server first clears the flag
     (`SetInformationJobObject` with the limit removed), then closes the handle, and reports
     `childrenLeftRunning: <n>` (additive, omitted when 0). `outputIncomplete` stays a separate
     signal about the pipes. The leftover processes stay in the now-handleless job and keep
     running; a later server exit does not touch them.
   - **Why not "move them out":** Windows cannot remove a process from a job it already belongs
     to, and breakaway only applies when a child is created. Clearing the flag is the only way to
     let an associated process outlive the handle.
   - **Normal exit with nothing left over** (`ActiveProcesses == 0`): the handle is closed with
     the flag still set, which is harmless because the tree is empty.

**Fallback.** If job creation fails (for example, the server already runs inside a job that forbids
nesting before Windows 8; Windows 10+ nests), log once to stderr and fall back to
`Kill(entireProcessTree:true)`. Never fail the call for it.

| Test row | Level | Name |
|---|---|---|
| `ProcessJob` assigns a process. `TerminateJob` kills it and a grandchild whose parent has exited (the P1-X1 setup). | Integration | `ProcessJobTests.Terminate_kills_an_orphaned_grandchild` |
| `ActiveProcesses` reports live members and reaches 0 after `Terminate` | Integration | `ProcessJobTests.Active_count_tracks_members` |
| Creation failure falls back without throwing (seam: a factory that throws) | Unit | `PowerShellServiceTests.Job_object_failure_falls_back_to_tree_kill` |
| **Assignment failure** (seam: an assigner that fails with a non-exit error): the call still runs, a timeout still kills its tree through `Kill(entireProcessTree)`, the result carries `processOwnership:"treeKill"`, and one stderr line names the error without the command | Unit (seam) + real process | `PowerShellServiceTests.Assignment_failure_runs_in_tree_kill_mode_and_says_so` |
| The same for a background job | Unit (seam) + real process | `JobServiceTests.Assignment_failure_runs_in_tree_kill_mode_and_says_so` |
| Assignment to a process that has already exited is not a failure: no tree-kill mode, no stderr line | Unit (seam) | `PowerShellServiceTests.Assignment_after_exit_is_not_a_failure` |
| A timed-out `powershell` call leaves no member process alive (checked through the job's count, not by name) | Integration | `PowerShellServiceTests.Timeout_leaves_no_member_alive` |
| `job cancel` and the backstop leave no member alive | Integration | `JobServiceTests.Cancel_terminates_every_member` |

**Step test:** `FullyQualifiedName~ProcessJob|FullyQualifiedName~PowerShellService|FullyQualifiedName~JobService`

## Step 3 · Atomic job admission (WMCP-01)

**Change.** In `StartAsync`, admission and reservation happen in one critical section:

- Under `_lock`, check `_disposed`, then compute `running + _starting`. If that is at least
  `_maxRunning`, throw the existing "Job limit reached" `InvalidOperationException`. The count in
  its message now includes starting jobs.
- Otherwise increment `_starting` and assign the ID. The start is now **reserved**.
- Preparation (temp script, `ProcessStartInfo`) runs outside the lock, as today.
- **Launch gate (P1-A).** Immediately before `Process.Start`, take `_lock` again:
  - if `_disposed` is set, the start **loses**: release the reservation, delete the temp script,
    and throw `InvalidOperationException("The server is shutting down; the job was not started.")`.
    Nothing was launched, so the message is true;
  - otherwise the start **wins**: increment `_launching`. From here shutdown must account for it.
  The final launch decision and the transition to shutdown are both made under `_lock`, so they
  are mutually exclusive. `Process.Start` itself runs **outside** the lock, so a slow start never
  blocks `List`, `GetOutput` or `Dispose`.
- Registration is under the lock: decrement `_starting` and `_launching`, add the job, and signal
  the launch-drained `TaskCompletionSource` if `_launching` reached 0.
- A `try/finally` with a `registered` flag releases the reservation (and `_launching`, if taken)
  exactly once when preparation, start, or registration throws or is cancelled. On those paths it
  also deletes the temp script and terminates the `ProcessJob`.
- `PowerShellService` applies the same gate: its `_disposed` check and the decision to call
  `Process.Start` happen under one lock, and `Dispose` waits only for calls past that point.

**Test seams:**
- `internal Func<string, Task>? AfterReserve`, awaited right after the reservation (before the
  launch gate). It lets a test hold a start inside the window.
- `internal Func<string, Task>? AfterLaunch`, awaited after `Process.Start` and before
  registration. It lets a test hold a start that has already won.
- `internal Func<ProcessStartInfo, Process>? Launcher` (defaults to `Process.Start`), so a test can
  count launches.

| Test row | Level | Name |
|---|---|---|
| With `maxRunning:1`, the first start is held at `AfterReserve` and two more starts are submitted: both are refused immediately with the limit message. Release the first: it registers. | Unit (seam) + real process | `JobServiceTests.Concurrent_starts_cannot_exceed_the_limit_while_one_is_starting` |
| With 8 parallel starts from a barrier and `maxRunning:3`, exactly 3 are accepted, 5 refused, and `List()` shows 3 | Integration | `JobServiceTests.Barrier_released_starts_respect_the_limit` |
| A start whose preparation throws frees its reservation: the next start is accepted | Unit (seam throws) | `JobServiceTests.Failed_start_releases_its_reservation` |
| A start cancelled at `AfterReserve` frees its reservation and leaves no process and no temp script | Unit | `JobServiceTests.Cancelled_start_releases_its_reservation_and_temp_script` |
| A finished job frees its slot (existing test, kept) | Integration | `StartAsync_rejects_when_running_cap_is_reached_then_recovers` |

**Step test:** `FullyQualifiedName~JobService`

## Step 4 · One lifecycle for shutdown (WMCP-10)

**Change (revised for P1-A).**
- `Dispose` takes `_lock`, sets `_disposed` and reads `_launching`, then **releases the lock**.
  From this point no reservation is admitted and no reserved start can pass the launch gate.
- Outside the lock it **waits** (bounded at 5 s) for `_launching` to reach 0, on the
  launch-drained `TaskCompletionSource`. It never waits while holding `_lock`, because the starts
  it waits for need `_lock` to register.
- Starts that were only **reserved** need no waiting: each one reaches the launch gate, sees
  `_disposed`, and throws "not started" without launching.
- After the wait, `Dispose` takes `_lock` once more, snapshots the registered jobs (which now
  include every start that won the gate), releases it, then **terminates every snapshotted job by
  its ownership mode** and disposes the backstops:
  - **job-owned:** `TerminateJobObject` on its `ProcessJob`;
  - **tree-kill mode** (step 2: job creation or assignment failed, so it has no `ProcessJob`):
    `Kill(entireProcessTree:true)` on its process, exactly as `Dispose` does today.
  One helper, `TerminateOwned(job)`, makes that choice and is the only termination path used by
  timeout, cancel, the backstop and `Dispose`, so no path can forget the tree-kill case.
- **A winner still launching after the 5 s bound:** its registration sees `_disposed`, terminates
  itself through the same `TerminateOwned` (job or tree), deletes its temp script and throws
  `InvalidOperationException("The server is shutting down; the job was started and then terminated.")`.
  The message says it ran, because it did.
- **Server lifetime:** no separate process-wide job is needed. Each active call's `ProcessJob`
  (step 2) has `KILL_ON_JOB_CLOSE` set until the call ends, so a server death kills every
  still-attached tree. A call that detached has already cleared the flag. The rule, within the
  ownership boundary of step 2: **a process the server reported as left running
  (`childrenLeftRunning`) is not killed by the server's exit; every other process in a call's job
  is.** A call in tree-kill mode (`processOwnership:"treeKill"`) has no job, so a hard server kill
  does not reach its processes.
- `_disposed` becomes `volatile` for the early, unlocked check at entry.

| Test row | Level | Name |
|---|---|---|
| **Shutdown wins (P1-A).** A start is held at `AfterReserve`; `Dispose` begins on another thread; the test waits until admission is closed (a second `StartAsync` is refused); then the start is released. It throws "not started", the `Launcher` was called **zero** times, the fixture command's side effect (it would create a marker file) is absent, `_starting` is back to 0 (a fresh service-state probe shows no reservation), and no temp script remains | Unit (seams) | `JobServiceTests.Start_that_loses_to_shutdown_launches_nothing` |
| **Launch wins (P1-A, opposite order).** A start is held at `AfterLaunch` (its process is running); `Dispose` begins: it waits, the start is released and registers, and `Dispose` terminates it. The caller gets a normal `JobInfo` (the job ran), the job's final state is cancelled/terminated, and no member process is alive afterwards | Unit (seams) + real process | `JobServiceTests.Start_that_wins_the_launch_is_terminated_by_shutdown` |
| **No lock held while waiting.** With a start held at `AfterLaunch` and `Dispose` waiting, `List()` on another thread returns within 1 s | Unit (seams) | `JobServiceTests.Dispose_waits_without_holding_the_lock` |
| A winner held at `AfterLaunch` past the 5 s bound: on release its registration terminates its own job and throws "started and then terminated"; no member process is alive and no temp script remains | Unit (seams, short bound via an internal constant) + real process | `JobServiceTests.Late_winner_after_the_shutdown_bound_terminates_itself` |
| `PowerShellService`: a call that loses the launch gate to `Dispose` launches nothing and says so | Unit (seams) | `PowerShellServiceTests.Call_that_loses_to_shutdown_launches_nothing` |
| `Dispose` with registered running jobs terminates all of them within 5 s | Integration | `JobServiceTests.Dispose_terminates_running_jobs` |
| **Tree-kill mode at shutdown.** A job whose assignment failed (step 2 seam) is running when `Dispose` runs: its process and its child are terminated through `Kill(entireProcessTree)`, and none is alive afterwards. The same holds for a job whose job-object creation failed | Unit (seam) + real process | `JobServiceTests.Dispose_terminates_tree_kill_mode_jobs` |
| A late winner in tree-kill mode (assignment fails, held at `AfterLaunch` past the bound): on release it kills its own tree and throws "started and then terminated"; no process from it is alive | Unit (seams) + real process | `JobServiceTests.Late_winner_in_tree_kill_mode_terminates_itself` |
| `PowerShellService.Dispose` with an in-flight call in tree-kill mode kills that call's tree | Unit (seam) + real process | `PowerShellServiceTests.Dispose_kills_a_tree_kill_mode_call` |
| `StartAsync` after `Dispose` throws without reserving | Unit | `JobServiceTests.Start_after_dispose_is_refused` |
| A `powershell` call in flight during host shutdown ends and releases the gate (`Dispose` of `PowerShellService` waits up to 5 s for it) | Integration | `PowerShellServiceTests.Dispose_waits_for_an_in_flight_call` |
| The server killed hard (`Process.Kill` of a child `WindowsMcp.exe` started by the test over stdio) **while** a background job's tree is still attached leaves no process from that tree alive | Live-style integration, Category=Integration, about 10 s | `HostLifetimeTests.Killed_server_takes_its_attached_children_with_it` |
| The server killed hard **after** a call returned with `childrenLeftRunning:1` leaves that detached child alive (the test kills it in teardown by PID plus creation time). The trigger is `childrenLeftRunning`, never `outputIncomplete`: the fixture redirects the child's output to `NUL`, so `outputIncomplete` is `false` | Live-style integration, Category=Integration | `HostLifetimeTests.Killed_server_leaves_a_detached_child_running` |
| **Independence of the two signals.** The P1-X1 fixture (child holds the pipe *and* stays alive) returns `outputIncomplete:true, childrenLeftRunning:1`; a child that closes the pipe and stays alive returns `false, 1`; a script whose only child exited returns `false, 0` (field omitted) | Integration (real process) | `PowerShellServiceTests.Output_and_children_signals_are_independent` |
| Clearing the flag on detach and then disposing the job does not kill the leftover process | Integration (real job object) | `ProcessJobTests.Detach_clears_kill_on_close_before_closing` |
| **Complete output, live descendant:** the script starts a child with its stdout/stderr redirected to `NUL` (so the pipes close normally) that runs 30 s, then exits. The call returns with `outputIncomplete:false` and `childrenLeftRunning:1`, and that child is still alive afterwards (killed in teardown by PID plus creation time) | Integration (real process) | `PowerShellServiceTests.Live_descendant_with_complete_output_is_left_running` |

**Step test:** `FullyQualifiedName~JobService|FullyQualifiedName~PowerShellService|FullyQualifiedName~HostLifetime`

## Compatibility

- **JSON:** additive only (`outputIncomplete`, `childrenLeftRunning`, `callId`, `processOwnership`).
- **Logs:** one `WindowsMcp.Timing` record per `powershell` call and job on stderr, with no
  command text.
- **Behaviour changes, each a CHANGELOG *Changed* entry:**
  - A normal exit no longer waits for children that hold the pipe. It returns after 2 s with
    `outputIncomplete`.
  - The job limit counts starting jobs.
  - On server exit, attached children are killed. Before, they were orphaned.
  - A job start that loses to shutdown is refused with "not started"; one that already launched
    is terminated and reported as "started and then terminated".
- No new tool parameters and no new CLI flags.

## Acceptance criteria

1. Every test row above is green.
2. **Live:** `powershell` running `dotnet build` on a small project in a temp directory returns in
   under (build time + 3 s), with `outputIncomplete:true` if MSBuild nodes linger. A second
   `powershell` call right after it starts within 1 s.
3. **Live:** a background job (`powershell` with `background:true`) whose child holds the pipe
   reaches `completed`, and `job list` shows the slot freed.
4. **Live:** killing the server mid-`job` (`Stop-Process` on `WindowsMcp.exe`) leaves no process
   from that job (checked with `Get-CimInstance Win32_Process`, by the PIDs and creation times
   recorded before the kill).
5. **Live:** two overlapping `powershell` calls over HTTP each return a `callId` that matches
   exactly one `WindowsMcp.Timing` record on the server's stderr, and neither record contains the
   command.

## Plan verification (once, at the end)

1. **plan** filter: `FullyQualifiedName~OutputPump|FullyQualifiedName~ProcessJob|FullyQualifiedName~PowerShellService|FullyQualifiedName~JobService|FullyQualifiedName~HostLifetime|FullyQualifiedName~ShellTools`
2. **headless** suite, once.
3. **live** checks: acceptance criteria 2 to 5, through `scripts/e2e/mcp-stdio.mjs` against a fresh
   `bundle/WindowsMcp.exe`. Record them as new rows in `docs/testing/e2e-test-plan.md`
   (POWERSHELL and JOB sections).
4. `review-agent`, then `docs-agent`. Then the PR, version 0.8.0 if P2's shape change ships in the
   same release, otherwise 0.7.4.

## Experiment results

Run on 2026-12-16 on the development box (Windows 11, Windows PowerShell 5.1). Scripts in the
session scratchpad, not committed; the fixture became `tests/WindowsMcp.Tests/Assets/pipe-holding-fixture.ps1`.

- **P1-X1 (the fixture is reliable).** `cmd /c "start /b powershell ... Start-Sleep 20"` plus a
  CIM poll for the marker printed `FIXTURE-CHILD pid=… created=…` 20 of 20 runs. Stdout reached
  end-of-stream 19.5-19.6 s after the parent exited: the grandchild holds the pipe.
- **P1-X2 (tree kill misses the orphan).** `Kill(entireProcessTree:true)` on a parent that has
  already exited leaves the `start /b` grandchild alive. A job object is required.
- **P1-X3 (how to stop a reader).** A pending `StreamReader.ReadAsync(buffer, ct)` on the
  redirected pipe throws `OperationCanceledException` about 1.0 s after `ct` fires.
  `Process.Dispose` does not complete the read. `OutputPump` therefore stops its reader through
  its own token, and abandons a reader that ignores it.
- **P1-X4 (stdio concurrency).** Not run: its outcome does not change the fix.
- **P1-X5 (job-object lifetime).** A job with `KILL_ON_JOB_CLOSE` kills the child and its
  `start /b` grandchild when the owner is killed with `taskkill /F`. Clearing the flag with
  `SetInformationJobObject` and then closing the handle lets the child survive a later owner kill.

Found while writing the RED tests:

- **Console hosts are job members.** A child started with its own console brings a
  `conhost.exe` into the job, and the script's own conhost can still be exiting just after the
  script does. The raw `ActiveProcesses` count would report a child that is not there and detach
  for nothing. `childrenLeftRunning` and the detach decision count the job's live members from
  `JobObjectBasicProcessIdList`, excluding `conhost.exe`.
- **Redirecting a child to `NUL` does not release the pipe.** `start /b … >NUL 2>NUL <NUL` still
  held the pipe for 19.5 s, because the child inherits every inheritable handle whatever its own
  standard handles are. The "closes the pipe, stays alive" fixtures use
  `Start-Process -WindowStyle Hidden` instead (no inherited handles); the rows above that say
  "redirected to `NUL`" mean that variant.
- **JSON names.** The new fields follow the records' existing PascalCase serialization
  (`OutputIncomplete`, `ChildrenLeftRunning`, `CallId`, `ProcessOwnership`); the camelCase
  spellings in this plan are the same fields.

## As built (0.7.5)

Where the code differs from the steps above, the code is what shipped:

- **The review rounds added three mechanisms.** `Services/OwnedProcess.cs` (not in the file list)
  holds the process and its `ProcessJob` for both services and is a state machine: `Running →
  Terminated(reason) | ExitedNormally → Detached`, any → `Disposed`, under one lock. The script's
  own exit (`MarkExitedNormally`) and every kill source (clock, backstop, caller cancel,
  `job cancel`, shutdown) are decided once, and `OwnedProcess.Terminate(reason)` is the single
  termination path that step 4 calls `TerminateOwned(job)`. A normal exit **detaches** what is
  still alive **before** the drain, not after it, so a kill source or a server death during the
  2 s cannot reach it. And the drain never cancels the read: after it gives up, `OutputPump`
  switches to **discard**, reading on to end of stream without appending, so a child left running
  never blocks on a full pipe, and closes our end there. This replaces step 1's "stop the reader"
  options and the P1-X3 conclusion that the pump stops its reader through a token. The constant
  is `OutputPump.DefaultGrace` (2 s), not `OutputDrainGrace`.
- **`BREAKAWAY_OK`.** The job is created with `KILL_ON_JOB_CLOSE | BREAKAWAY_OK`, so a script's
  explicit `CREATE_BREAKAWAY_FROM_JOB` still succeeds as before P1; `SILENT_BREAKAWAY_OK` is not
  set, so plain `Start-Process` children stay in the job.
- **`job cancel` after a normal exit returns `false`**, even while the job is still `running`
  through its drain: the state machine has already recorded the exit, and what the script left
  running is not the job's to kill (decision 1).
- **A caller's cancel during the drain after a normal exit returns the completed result**
  instead of killing anything or throwing; only a cancel that wins before the exit throws.
- **The shutdown timing outcome is `cancelled`.** A `powershell` call that shutdown terminated
  records `outcome=cancelled` (its result still carries `The server is shutting down; the call
  was terminated.`), and a job terminated by shutdown ends in state `cancelled`.
- **Version 0.7.5**, not 0.7.4 (plan verification step 4): P6 took 0.7.4.
- **Live acceptance 2** returned `ChildrenLeftRunning:2` with `OutputIncomplete` absent: the
  MSBuild and compiler server nodes stayed alive but did not hold the pipe. The live results are
  rows POWERSHELL-11, POWERSHELL-12, JOB-11 and JOB-12 in `docs/testing/e2e-test-plan.md`.
