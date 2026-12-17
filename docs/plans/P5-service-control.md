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

## As built (0.10.0)

Where the code differs from the steps above, the code is what shipped. The version is **0.10.0**
(`Directory.Build.props` and `.claude-plugin/plugin.json`), for the `service` behaviour changes
and the `startup_report` `Drivers` section. `IStartupReportService.cs` did not change: `Drivers`
rides on `StartupReportDto`.

**Step 1 (SVC-1).**

- **The request is bounded too**, not only the wait: `Start()`/`Stop()` run in `Task.Run` under
  `WaitAsync(15 s, ct)`, because `StartService` can block until the service process connects. An
  unanswered request is a caller-facing `System.TimeoutException` saying it may still complete,
  with the state now. So start and stop can take up to 15 s for the request plus 15 s for the
  state.
- **The wait** polls `sc.Refresh()` then `Status` every 250 ms (`DefaultPollInterval`) for up to
  15 s (`DefaultWaitDeadline`) on a `Stopwatch`, the last sleep clamped to what is left. On the
  deadline: `Service 'X' did not reach Running within 15 s; it is now StartPending.`, or `its state
  could not be read (<reason>).`
- **A failed status read is retried** until the deadline. A read denied with Win32 error 5 is
  answered from the service enumeration, then the driver enumeration.
- **A start that has read `StartPending` and then `Stopped` fails at once**: `Service 'X' stopped
  while starting; it is now Stopped.` A `Stopped` read before any pending state keeps waiting.
- **A refusal** reads `Could not <verb> service 'X': <Windows reason>. It is now <state>.`, the
  reason unwrapped from the inner `Win32Exception` (through a nested `InvalidOperationException`).
- **Stop is `Stop(stopDependentServices: false)`** (not in the plan).
  `ServiceController.Stop()` first stops every running dependant itself, each with its own 30 s
  `WaitForStatus`, outside the deadline and the token, and a restart would then leave them
  stopped. Now the SCM refuses (1051) and nothing is stopped.
- **Cancelling a start or stop returns at once** and leaves a request already sent in flight.
- **Seams:** the internal constructor gained `control`, `readStatus`, `waitDeadline`,
  `pollInterval`, `enumerateDrivers` and `enumerateRegistryDrivers`, all optional;
  `ServiceAction` is an internal enum.

**Step 2 (SVC-2).**

- **A Disabled service is refused before anything is sent** (not in the plan): `Service
  'X' is Disabled, so it could not be started again after a stop; nothing was changed. Change its
  start type first, then restart it.` The start type is the SCM's, else the registry's; `Unknown`
  still restarts.
- **Cancellation.** The token is checked once on entry. After the Disabled check, the stop
  request, the stop wait, the start request and the start wait all run on
  `CancellationToken.None` with their own bounds, so the extra time after a cancel is bounded at
  about **60 s** (four 15 s bounds), not the 30 s step 2 estimated. A pending cancel is honoured
  only after them. Nothing is written to stderr for a client that has gone.
- **Every failure ends with a fresh state read** (`It is now X.` or `Its current state could not
  be read (…).`), including a start that stops again while starting.

**Step 3 (SVC-3).** As planned. A service-enumeration that fails as well rethrows the denial.

**Step 4 (SVC-4).**

- **`ListDriversAsync` takes the start type from the registry's `Start` value first** (review F1),
  then the SCM fallback chain: the kernel boots from the registry, while the SCM can report a boot
  driver it has demoted as Manual. Every `Services` subkey of `Type` 1 or 2 that `GetDevices()`
  did not return is added with `Status:"NotLoaded"` (a driver written since boot).
- **`ImagePath` normalisation** goes beyond the plan's forms: a fully quoted path unquoted;
  `\??\UNC\` to `\\`; `\??\`, `\DosDevices\` and `\GLOBAL??\` stripped; `\SystemRoot` and a
  root-less `System32\` under the Windows directory; `\Device\HarddiskVolumeN\…` mapped to its
  drive letter (`QueryDosDeviceW`, a private `DllImport`, not `NativeMethods.txt`). In
  `BuildDriversAsync`, any other root-less relative path goes under `%windir%`, no value means
  `System32\drivers\<name>.sys`, and a denied key gives `ImagePath` null.
- **Only a fully qualified path is probed** (`D:x.sys` and `\dir\x.sys` would otherwise resolve
  against the server's current drive or directory). `File.GetAttributes` access denied is
  `ImageUnreadable:true` rather than missing. Only an existing, readable image is
  signature-checked.
- **The summary** flags `[UNREADABLE]` (no path, or an unreadable image), then `[MISSING]`, then
  `[UNTRUSTED]`. CR and LF in driver fields are flattened in the text and the summary, so a
  registry value cannot forge a line.
- **The services section** (not in the plan) now shares the normaliser: a fully quoted
  `ImagePath` stays quoted for `CommandTarget.ResolveFullPath`, so a path with a space is checked
  whole, and a `\SystemRoot\` path is checked at its resolved location.

**Known limits.**

- **A real start or stop that succeeds is covered live only** (SERVICE-07, operator opt-in). The
  unit rows script the SCM through the seams; the integration rows cover only refusals of a
  missing service.
- **`Stop(false)` is verified by reading the code only.** No test drives a real service with
  running dependants.
- **`service status <driver>` still reports the SCM's start type**, while `startup_report` uses
  the registry's, so the two can disagree for a demoted boot driver.
- **`service status` falls back only to the service list** when a status query is denied; the
  start/stop wait falls back to the services and then the drivers. A driver that denies status
  queries still fails `service status` with the denial.

**Tests.** The plan's rows are spread over these classes:

- `ServiceControlServiceWaitTests` (new; steps 1 and 2, and the review rows);
- `ServiceControlServiceStartTypeTests` (step 3 and the `ListDriversAsync` unit rows);
- `ServiceControlServiceTests` (Integration: `List_drivers_contains_tcpip`,
  `GetStatus_succeeds_for_every_listed_service` and the missing-service refusals);
- `StartupReportServiceTests` and `StartupReportServiceIntegrationTests` (new; holds
  `Real_report_has_drivers_and_trusts_inbox_drivers`, not `StartupReportServiceTests`);
- `StartupHelpersTests` (the normaliser and the renderer rows, `Untrusted_driver_is_flagged`
  among them; there is no `StartupReportRendererTests`);
- `ProcessToolsTests` and `StartupToolsTests` (the tool surface and the `[Description]`s);
- `P5Seams.cs` is a reflection helper for the seam constructor, not a test class.

**Live acceptance.** Not yet recorded. The rows are SERVICE-10 (refusal text), SERVICE-11 (the
Disabled refusal), SERVICE-12 (criterion 2), STARTUP_REPORT-06 to STARTUP_REPORT-08 (criterion 3)
and SERVICE-07 (criterion 4, operator opt-in, never automated) in
`docs/testing/e2e-test-plan.md`; SERVICE-06 and SERVICE-08 have their P5 expectations.
