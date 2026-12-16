# P5 · Service control: readable waits, honest restarts, consistent status, kernel drivers

Covers the four existing gaps found while reviewing PR #58. They are recorded in that PR's
description and in the [reply](../reviews/2026-12-16-claude-to-astra.md) under "Adjacent findings".
They have no WMCP IDs, so this plan uses **SVC-1** to **SVC-4**. Conventions: [index](README.md).

| ID | Defect today |
|---|---|
| **SVC-1** | `service start/stop` waits with `ServiceController.WaitForStatus(…, 15 s)`. On timeout that throws `System.ServiceProcess.TimeoutException`, which derives from `SystemException`, not `System.TimeoutException`, so the client sees the masked "An error occurred invoking 'service'". The `ct` given to `Task.Run` is not seen inside the wait. |
| **SVC-2** | `restart` is stop then start. If start fails, because the caller may stop but not start, or the start times out, the service is left stopped and the error does not say so. |
| **SVC-3** | `status` reads Status through a new handle, which needs `SERVICE_QUERY_STATUS`. `list` takes Status from enumeration. A service that denies status queries is listed but fails `status` with "Cannot open X service". |
| **SVC-4** | `ServiceController.GetServices()` returns Win32 services only. Kernel drivers (`GetDevices()`), a classic persistence point, never reach `startup_report`. |

## Files

- **Services and tools:**
  - `src/WindowsMcp/Services/ServiceControlService.cs`
  - `src/WindowsMcp/Tools/ProcessTools.cs` (`service` `[Description]`)
- **Startup report:**
  - `src/WindowsMcp/Services/StartupReportService.cs`
  - `src/WindowsMcp/Startup/StartupReportRenderer.cs`
  - `src/WindowsMcp.Abstractions/Models/StartupReportDtos.cs`
  - `IStartupReportService.cs`
- **Tests:**
  - `tests/WindowsMcp.Tests/Services/ServiceControlService*Tests.cs`
  - `StartupReportServiceTests.cs`
  - `Startup/StartupHelpersTests.cs`

## Decision (decided 2026-12-16: the recommended option)

**Drivers in `startup_report`.**

- **Recommended:** a new `drivers` section holding Boot, System and Automatic kernel and file-system
  drivers, with signature checks. Only untrusted or missing drivers are flagged in the summary.
- **Alternative:** fold them into `services` with a `type` field.

The separate section keeps the services list, and anything that reads it, unchanged.

## Step 1 · Waits that end in a caller-facing answer (SVC-1)

**Change.** Replace `WaitForStatus` with a polling wait:

- It runs `sc.Refresh()`, then checks the status, then `await Task.Delay(250 ms, ct)`, with a
  15 s deadline.
- It is a cancellable loop on the request token.
- On the deadline it throws `System.TimeoutException`: "Service 'X' did not reach Running within
  15 s; it is now StartPending." This is caller-facing.
- **Wrap errors from `Start()`/`Stop()` as caller-facing errors.** These are
  `InvalidOperationException` with an inner `Win32Exception`: access denied, already running,
  disabled, dependent services. The new message names the service, the action and the Win32 reason.
  `InvalidOperationException` is already caller-facing, but today's message is "Cannot start
  service X on computer '.'", which hides the reason.
- **Test seam:** extend the existing internal constructor with `Func<string, ServiceAction, Task>`
  for start/stop and `Func<string, string>` for status, so unit tests can script transitions.

| Test row | Level | Name |
|---|---|---|
| A service that never reaches Running: `StartAsync` throws `System.TimeoutException` naming the service, the target state, the 15 s limit and the current state (seam: status stays StartPending; deadline shortened through the internal ctor) | Unit | `ServiceControlServiceWaitTests.Start_timeout_is_a_caller_facing_timeout` |
| The same for stop | Unit | `..._Stop_timeout_is_a_caller_facing_timeout` |
| Cancellation during the wait throws `OperationCanceledException` within 300 ms | Unit | `..._Cancel_ends_the_wait` |
| Access denied on start gives an `InvalidOperationException` whose message contains the service name and "Access is denied" | Unit (seam throws `IOE(Win32Exception(5))`) | `..._Start_denied_names_the_reason` |
| The tool surfaces the timeout text, not the masked message, through the real `ToolErrors` filter | Unit (host-level, like other filter tests) | `ProcessToolsTests.Service_start_timeout_reaches_the_client` |

**Step test:** `FullyQualifiedName~ServiceControlServiceWait|FullyQualifiedName~ProcessToolsTests`

## Step 2 · Restart says what state it left (SVC-2)

**Change.** `RestartAsync`:

A wait timeout does not undo the control request already sent: a stop that times out may leave
the service `StopPending` (or reach `Stopped` later), and a start that times out may leave it
`StartPending` (or reach `Running` later). So no restart message asserts a state it did not read.
Every failure message ends with the **refreshed** status (`sc.Refresh()` then `Status`), or "its
current state could not be read" if that query fails too.

- **Stop is refused** (access denied, dependants, and so on, before any state change): report as
  step 1, with the refreshed status. Start is not attempted.
- **Stop times out:** `TimeoutException` naming the refreshed status (for example `StopPending`).
  Start is not attempted.
- **Stop succeeds and start fails or times out:** throw `InvalidOperationException` (or
  `TimeoutException` for the timeout): "Service 'X' was stopped but could not be started again:
  <reason>. It is now <refreshed status>; start it with `service start` once the cause is fixed."
  The inner exception is kept.
- **Cancelled once the stop request is accepted:** from the moment `Stop()` returns (the request
  is accepted and the service may already be `StopPending`), the rest of the restart no longer
  observes the request token. Cancellation **during the stop wait** would otherwise throw out of
  the stop polling before the start step is reached, and the accepted stop would still finish,
  leaving the service stopped. So, once the stop is accepted:
  1. the stop wait runs with `CancellationToken.None` and its own 15 s deadline;
  2. then one start attempt runs with `CancellationToken.None` and its own 15 s deadline;
  3. only then is a pending cancellation honoured (`OperationCanceledException`). The total
     extra time is bounded at 30 s.
  Cancellation **before** `Stop()` is called still cancels at once, with nothing changed. The
  outcome goes to stderr if the client is gone. Document this in the `[Description]`.

| Test row | Level | Name |
|---|---|---|
| Stop succeeds, start throws access denied: the message says "was stopped but could not be started" and names the reason | Unit (seam) | `ServiceControlServiceWaitTests.Restart_reports_a_service_left_stopped` |
| Cancelled after stop: start is still attempted. The seam records a start call. | Unit | `..._Restart_cancelled_after_stop_still_starts` |
| Cancelled **while `StopPending`** (the seam keeps the status `StopPending` for 2 s, the token is cancelled at 0.5 s): the stop wait continues, start is attempted once it is `Stopped`, and the call then throws `OperationCanceledException` | Unit (seam) | `..._Restart_cancelled_during_stop_pending_still_starts` |
| Cancelled before `Stop()` is called: neither stop nor start is attempted | Unit (seam) | `..._Restart_cancelled_before_stop_changes_nothing` |
| Stop fails: start is never attempted | Unit | `..._Restart_does_not_start_when_stop_failed` |
| Stop times out with the service left `StopPending`: a `TimeoutException` naming `StopPending`, start never attempted | Unit (seam) | `..._Restart_stop_timeout_reports_the_refreshed_state` |
| Stop succeeds, start times out with the service `StartPending`: the message says it was stopped and is now `StartPending` (not "Stopped") | Unit (seam) | `..._Restart_start_timeout_reports_the_refreshed_state` |
| The refreshed status query itself fails: the message says the state could not be read | Unit (seam) | `..._Restart_reports_an_unreadable_state` |

**Step test:** `FullyQualifiedName~ServiceControlServiceWait`

## Step 3 · `status` agrees with `list` (SVC-3)

**Change.** `GetStatusAsync` handles a denied status query (`describe` throws `IOE(Win32(5))`) as
follows:

- It falls back to the enumeration row for that name. `GetServices()` is case-insensitive on the
  key name, so it matches by `ServiceName`, then by `DisplayName`.
- The start type goes through the existing #58 fallback.
- A name absent from enumeration still throws the existing "not found" message. A denial is never
  turned into "not found".

| Test row | Level | Name |
|---|---|---|
| Describe denied, and the service is in enumeration: the status is returned from enumeration | Unit (seam) | `ServiceControlServiceStartTypeTests.Status_denied_falls_back_to_enumeration` |
| Describe denied, and the service is not in enumeration: the original denial is re-thrown, not "not found" | Unit | `..._Status_denied_and_not_enumerated_rethrows_the_denial` |
| Not found stays not found (existing R5 test) | Unit | existing `GetStatus_nonexistent_service_throws_InvalidOperationException_naming_it` |

**Step test:** `FullyQualifiedName~ServiceControlServiceStartType`

## Step 4 · Kernel drivers in `startup_report` (SVC-4)

**Change.**

- `IServiceControlService` gains `ListDriversAsync`, which uses `ServiceController.GetDevices()`
  with the same per-entry start-type fallback (registry `Start`) and disposal as `ListAsync`.
- `StartupReportService` builds `Drivers`:
  - It keeps Boot, System, Automatic and Unknown entries.
  - It resolves `ImagePath`: the registry value, normalized for `\SystemRoot\`,
    `System32\drivers\…` with no root, and `\??\` prefixes. `NormalizeImagePath` handles some of
    these today; extend it and unit-test each form.
  - It checks the signature, which is catalog-aware: in-box drivers are catalog-signed.
- **The renderer:**
  - The full report gets a `Drivers` section.
  - The summary flags untrusted drivers as `[driver] name -> path [UNTRUSTED]`, and missing images
    as `[MISSING]`.
  - Unreadable paths get `[UNREADABLE]`, consistent with #58.
- `StartupReport` gains `Drivers`. JSON is additive.
- **The text format grows by about 200 to 400 lines** on a typical machine, and the summary by
  nothing when all drivers are trusted.

| Test row | Level | Name |
|---|---|---|
| `NormalizeImagePath` maps `\SystemRoot\System32\drivers\x.sys`, `System32\drivers\x.sys`, `\??\C:\x.sys` and a quoted path to absolute paths | Unit | `StartupHelpersTests.Driver_image_paths_normalize` (theory) |
| Drivers with Manual or Disabled start are excluded, and Boot, System, Automatic and Unknown are kept | Unit (mocked service) | `StartupReportServiceTests.Drivers_keeps_load_at_boot_start_types` |
| An unsigned driver is flagged in the summary, and a trusted one is not | Unit (renderer) | `StartupReportRendererTests.Untrusted_driver_is_flagged` |
| The real machine: `ListDriversAsync` returns more than 50 entries, every one with a non-empty name and a known start type, and contains `Tcpip` (Integration, read-only) | Integration | `ServiceControlServiceTests.List_drivers_contains_tcpip` |
| The real report: the `drivers` section is present and, on a clean box, the summary has no `[driver]` UNTRUSTED lines for Microsoft drivers (the catalog check works) | Integration | `StartupReportServiceTests.Real_report_has_drivers_and_trusts_inbox_drivers` |

**Step test:** `FullyQualifiedName~StartupHelpers|FullyQualifiedName~StartupReport|FullyQualifiedName~ServiceControlService`

## Compatibility

- **Changed (error text only):**
  - `service start`/`stop` timeouts and denials now read as caller-facing messages.
  - A failed restart reports the service's refreshed state (or that it could not be read).
- **Added:** the `startup_report` `drivers` section and summary lines.

## Acceptance criteria

1. Every row is green.
2. **Live (T0):** `service status` on every service from `service list` succeeds. Run through
   `powershell` looping the e2e harness. No "Cannot open" error.
3. **Live (T0):** `startup_report format:"summary"` includes a drivers count. `format:"json"`
   includes `drivers`. Neither has UNTRUSTED Microsoft drivers.
4. **Live (T3, operator opt-in only, per the e2e plan's safety tiers):** `service restart` of one
   benign service the operator names (e.g. `Spooler`) succeeds, and `service stop` with a
   deliberately short internal deadline is not reachable live. That is covered by the unit rows.

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~ServiceControlService|FullyQualifiedName~StartupReport|FullyQualifiedName~StartupHelpers|FullyQualifiedName~ProcessToolsTests`
2. **headless**, once.
3. **live:** acceptance 2 to 3. Item 4 only with opt-in. Rows SERVICE-xx and STARTUP_REPORT-xx.
4. `review-agent` → `docs-agent` → PR.
