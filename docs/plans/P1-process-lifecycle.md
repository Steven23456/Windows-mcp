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
4. A job is never started after shutdown begins, and no process the server started outlives a
   timeout, a cancel, or the server's own exit unless it was deliberately detached.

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
| **P1-X1** | Can a test reliably make a child hold the pipe after the parent exits? | Run `powershell -Command "cmd /c start /b ping -n 20 127.0.0.1; 'done'"` with redirected streams. Measure the time from `WaitForExitAsync` to stdout end-of-stream. Repeat 20 times. Expect about 19 s. | Turns WMCP-03's "cannot be provoked from a test" into a fixture (step 1). |
| **P1-X2** | Does `Process.Kill(entireProcessTree:true)` on an exited parent reach that orphaned `ping`? | Same setup, call `Kill(true)` after the parent exits, check whether `ping` is alive. | If not (expected), only a job object owns orphans. That confirms step 2. |
| **P1-X3** | Does cancelling or abandoning a pending `StreamReader.ReadAsync` on `Process.StandardOutput` release it, and does disposing the `Process` while a read is pending unblock it or hang? | Hold the pipe as in X1. (a) `ReadAsync(buffer, ct)` with ct cancelled at 1 s; (b) `WaitAsync(1 s)` and then `Dispose()`; measure. | Decides how step 1's drain stops a reader: cancellation, closing our handle, or abandoning the task. |
| **P1-X4** | Does the MCP SDK run two `tools/call` requests over **stdio** concurrently? | Send two `wait` calls (`{"seconds":2}`; the existing tool honours cancellation, so no new code is needed) back to back through `scripts/e2e/raw.mjs` (it writes lines without waiting and timestamps every reply; `mcp-stdio.mjs` awaits each response before sending the next, so it cannot show overlap), then compare timestamps. | Says whether WMCP-01 is reachable over stdio or only over HTTP. Does not change the fix. |
| **P1-X5** | With the server process in no job, does a child assigned to a job with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` die when the server is killed (`taskkill /F`)? Does a grandchild started with ShellExecute escape it unless `BREAKAWAY_OK` is set? If the flag is cleared with `SetInformationJobObject` and the handle then closed, does the child survive, and does it survive a later server kill? | Three runs, check with `Get-CimInstance Win32_Process`. | Confirms step 2's detach sequence (clear the flag, then close). |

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
   - **Closing it would need `CreateProcess` with `CREATE_SUSPENDED`,** which `Process` cannot do.
     It is out of scope.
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
| A timed-out `powershell` call leaves no member process alive (checked through the job's count, not by name) | Integration | `PowerShellServiceTests.Timeout_leaves_no_member_alive` |
| `job cancel` and the backstop leave no member alive | Integration | `JobServiceTests.Cancel_terminates_every_member` |

**Step test:** `FullyQualifiedName~ProcessJob|FullyQualifiedName~PowerShellService|FullyQualifiedName~JobService`

## Step 3 · Atomic job admission (WMCP-01)

**Change.** In `StartAsync`, admission and reservation happen in one critical section:

- Under `_lock`, check `_disposed`, then compute `running + _starting`. If that is at least
  `_maxRunning`, throw the existing "Job limit reached" `InvalidOperationException`. The count in
  its message now includes starting jobs.
- Otherwise increment `_starting` and assign the ID.
- Preparation and `Process.Start` run outside the lock, as today.
- Registration is under the lock: decrement `_starting`, add the job.
- A `try/finally` with a `registered` flag decrements `_starting` exactly once when preparation,
  start, or registration throws or is cancelled. On those paths it also deletes the temp script and
  terminates the `ProcessJob`.

**Test seam:** `internal Func<string, Task>? AfterReserve`, awaited right after the reservation. It
lets a test hold the first start inside the window.

| Test row | Level | Name |
|---|---|---|
| With `maxRunning:1`, the first start is held at `AfterReserve` and two more starts are submitted: both are refused immediately with the limit message. Release the first: it registers. | Unit (seam) + real process | `JobServiceTests.Concurrent_starts_cannot_exceed_the_limit_while_one_is_starting` |
| With 8 parallel starts from a barrier and `maxRunning:3`, exactly 3 are accepted, 5 refused, and `List()` shows 3 | Integration | `JobServiceTests.Barrier_released_starts_respect_the_limit` |
| A start whose preparation throws frees its reservation: the next start is accepted | Unit (seam throws) | `JobServiceTests.Failed_start_releases_its_reservation` |
| A start cancelled at `AfterReserve` frees its reservation and leaves no process and no temp script | Unit | `JobServiceTests.Cancelled_start_releases_its_reservation_and_temp_script` |
| A finished job frees its slot (existing test, kept) | Integration | `StartAsync_rejects_when_running_cap_is_reached_then_recovers` |

**Step test:** `FullyQualifiedName~JobService`

## Step 4 · One lifecycle for shutdown (WMCP-10)

**Change.**
- `Dispose` takes `_lock` and sets `_disposed`, so no new reservation can follow.
- It snapshots the registered jobs and then **waits** (bounded at 5 s) for `_starting` to reach 0.
  It uses a `TaskCompletionSource` signalled when `_starting` drops.
- Registration re-checks `_disposed` under the lock. If disposal has begun, that start terminates
  its own `ProcessJob`, deletes its temp script and throws
  `InvalidOperationException("The server is shutting down; the job was not started.")`, which is
  caller-facing.
- `Dispose` then terminates every snapshotted job's `ProcessJob` and disposes the backstops.
- **Server lifetime:** no separate process-wide job is needed. Each active call's `ProcessJob`
  (step 2) has `KILL_ON_JOB_CLOSE` set until the call ends, so a server death kills every
  still-attached tree. A call that detached has already cleared the flag. The rule: **a process
  the server reported as left running is not killed by the server's exit; everything else is.**
- `_disposed` becomes `volatile` for the early, unlocked check at entry.

| Test row | Level | Name |
|---|---|---|
| A start is held at `AfterReserve`, `Dispose` is called, then the start is released: it throws the shutting-down message, and no process from it is alive (job count 0) and no temp script remains | Unit (seam) + real process | `JobServiceTests.Dispose_during_a_start_leaves_nothing_unowned` |
| `Dispose` with registered running jobs terminates all of them within 5 s | Integration | `JobServiceTests.Dispose_terminates_running_jobs` |
| `StartAsync` after `Dispose` throws without reserving | Unit | `JobServiceTests.Start_after_dispose_is_refused` |
| A `powershell` call in flight during host shutdown ends and releases the gate (`Dispose` of `PowerShellService` waits up to 5 s for it) | Integration | `PowerShellServiceTests.Dispose_waits_for_an_in_flight_call` |
| The server killed hard (`Process.Kill` of a child `WindowsMcp.exe` started by the test over stdio) **while** a background job's tree is still attached leaves no process from that tree alive | Live-style integration, Category=Integration, about 10 s | `HostLifetimeTests.Killed_server_takes_its_attached_children_with_it` |
| The server killed hard **after** a call returned with `outputIncomplete:true` leaves that detached child alive (the test kills it by PID in teardown) | Live-style integration, Category=Integration | `HostLifetimeTests.Killed_server_leaves_a_detached_child_running` |
| Clearing the flag on detach and then disposing the job does not kill the leftover process | Integration (real job object) | `ProcessJobTests.Detach_clears_kill_on_close_before_closing` |
| **Complete output, live descendant:** the script starts a child with its stdout/stderr redirected to `NUL` (so the pipes close normally) that runs 30 s, then exits. The call returns with `outputIncomplete:false` and `childrenLeftRunning:1`, and that child is still alive afterwards (killed by PID in teardown) | Integration (real process) | `PowerShellServiceTests.Live_descendant_with_complete_output_is_left_running` |

**Step test:** `FullyQualifiedName~JobService|FullyQualifiedName~PowerShellService|FullyQualifiedName~HostLifetime`

## Compatibility

- **JSON:** additive only (`outputIncomplete`, `childrenLeftRunning`).
- **Behaviour changes, each a CHANGELOG *Changed* entry:**
  - A normal exit no longer waits for children that hold the pipe. It returns after 2 s with
    `outputIncomplete`.
  - The job limit counts starting jobs.
  - On server exit, attached children are killed. Before, they were orphaned.
- No new tool parameters and no new CLI flags.

## Acceptance criteria

1. Every test row above is green.
2. **Live:** `powershell` running `dotnet build` on a small project in a temp directory returns in
   under (build time + 3 s), with `outputIncomplete:true` if MSBuild nodes linger. A second
   `powershell` call right after it starts within 1 s.
3. **Live:** a background job (`powershell` with `background:true`) whose child holds the pipe
   reaches `completed`, and `job list` shows the slot freed.
4. **Live:** killing the server mid-`job` (`Stop-Process` on `WindowsMcp.exe`) leaves no process
   from that job (checked with `Get-CimInstance Win32_Process`, by the PIDs recorded before the
   kill).

## Plan verification (once, at the end)

1. **plan** filter: `FullyQualifiedName~OutputPump|FullyQualifiedName~ProcessJob|FullyQualifiedName~PowerShellService|FullyQualifiedName~JobService|FullyQualifiedName~HostLifetime|FullyQualifiedName~ShellTools`
2. **headless** suite, once.
3. **live** checks: acceptance criteria 2 to 4, through `scripts/e2e/mcp-stdio.mjs` against a fresh
   `bundle/WindowsMcp.exe`. Record them as new rows in `docs/testing/e2e-test-plan.md`
   (POWERSHELL and JOB sections).
4. `review-agent`, then `docs-agent`. Then the PR, version 0.8.0 if P2's shape change ships in the
   same release, otherwise 0.7.4.

## Experiment results

*(Filled in by step 0.)*
