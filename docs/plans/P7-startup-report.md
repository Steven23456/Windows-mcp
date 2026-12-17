# P7 · Startup report: COM-handler tasks and ranked findings

Covers the two `todo.md` candidates for `startup_report`:

- **SR-1, COM-handler scheduled tasks.** Tasks such as NGEN and CertificateServicesClient expose a
  CLSID, not a program path. They are reported with no action path, and the summary skips them.
- **SR-2, summary severity tiers.** The summary's flagged list is flat. It mixes an unsigned
  third-party autorun with a missing Microsoft file.

Runs after [P5](P5-service-control.md), whose `drivers` section must be ranked too. Conventions:
[index](README.md).

Revision from [Astra's plan review](../reviews/2026-12-16-astra-plan-review.md): **P7-A** (step 1,
resolve a COM handler in the task's own context, never a guessed path with a verdict).

## Files

- `src/WindowsMcp/Services/TaskSchedulerService.cs` (action extraction: today only `ExecAction`)
- `src/WindowsMcp.Abstractions/Models/FileSystemDtos.cs` (`ScheduledTaskDetailDto`)
- `src/WindowsMcp/Services/StartupReportService.cs` (task building)
- **new** `src/WindowsMcp/Startup/ComHandlerResolver.cs` (pure resolution logic over a registry
  reader seam, so every case is unit-testable without touching the real registry)
- `src/WindowsMcp/Startup/StartupReportRenderer.cs` (summary)
- `src/WindowsMcp.Abstractions/Models/StartupReportDtos.cs` (`StartupTaskEntry`)
- `src/WindowsMcp/Tools/StartupTools.cs` (`[Description]`)
- Tests: `tests/WindowsMcp.Tests/Services/StartupReportServiceTests.cs`,
  `Startup/StartupHelpersTests.cs`, `Services/TaskSchedulerServiceTests.cs`, **new**
  `Startup/ComHandlerResolverTests.cs` and **new** `Startup/StartupReportRendererTests.cs`

## Decision: the tiers (decided 2026-12-16: adopted as written)

**Recommended.** Each flagged entry gets exactly one tier, the highest that applies.

| Tier | Rule | Why |
|---|---|---|
| **High** | The target exists and is **not trusted**, and its path is outside `%SystemRoot%` and `%ProgramFiles%`. Any **untrusted driver**. Any IFEO `Debugger`, Winlogon or AppInit entry that is not trusted. | Classic persistence: unsigned code that runs at boot or logon, from a user-writable place. |
| **Medium** | The target exists, is not trusted, and is under `%ProgramFiles%` or `%SystemRoot%`. A **missing** target outside Windows. | Probably benign (unsigned vendor software, a stale uninstall), but worth a look. |
| **Low** | A **missing** target under `%SystemRoot%` (a Microsoft component removed or never installed). **Unreadable** entries (`[UNREADABLE]`, from #58). **Unverified** COM handlers (`[UNVERIFIED]`, step 1), which carry no trust verdict. | Usually an OS quirk, and actionable only rarely. |

The summary lists High, then Medium, then Low. Each tier has a count in its heading, and every line
keeps its existing text and its `[UNTRUSTED]`/`[MISSING]`/`[UNREADABLE]` tag. The full JSON gains a
`severity` per flagged entry.

## Step 0 · Experiment (scratchpad, not committed)

| ID | Question | Experiment | Changes |
|---|---|---|---|
| **P7-X1** | (a) Does a process running **elevated** honour a per-user `HKCU\Software\Classes\CLSID` registration over the machine one? (b) Does the 64-bit task host activate a COM handler whose `LocalServer32` is registered only in the 32-bit view? | Check Microsoft's documentation on the merged `HKEY_CLASSES_ROOT` view first. Then, in a scratch VM or with a throwaway CLSID and a test task (removed afterwards; never on a shared machine): register the CLSID per user and per machine with two harmless DLLs that write a marker file, run the task non-elevated and elevated, and see which marker appears. Repeat (b) with a 32-bit-only `LocalServer32`. | Sets step 1's rule for elevated tasks and 32-bit-only out-of-process servers. Until then both cases are `certain:false`. |

## Step 1 · Resolve COM-handler tasks (SR-1)

**Change.**
- **First, carry the handler through.** `StartupReportService` never sees the task definition: it
  receives `ScheduledTaskDetailDto`, and `TaskSchedulerService` (`:38-44`) extracts only the first
  `ExecAction`. So:
  1. `TaskSchedulerService` also reads the first `ComHandlerAction` when there is no
     `ExecAction`, taking its `ClassId` (and `Data`).
  2. `ScheduledTaskDetailDto` gains `ActionKind` (`exec` / `comHandler` / `other` / null) and
     `ComClassId`. Additive, so `scheduled_task list` output only grows.
  3. `StartupReportService` passes them into the task entry. Only then does the resolver run.
  4. `TaskSchedulerService` also reads the task's **principal**: `UserId` or `GroupId`,
     `LogonType` and `RunLevel`. The DTO gains `PrincipalSid` (translated with
     `NTAccount.Translate`, null if it does not translate), `PrincipalIsGroup` and
     `RunsElevated`. Additive.
- **Resolve in the task's context (P7-A).** COM resolves a CLSID through the merged
  `HKEY_CLASSES_ROOT` of the process that activates it, and a per-user registration under
  `HKCU\Software\Classes\CLSID` overrides the machine one. Overriding a machine CLSID per user is a
  known persistence technique (COM hijacking), so a machine-only lookup can attribute a handler to
  a trusted Microsoft DLL while another DLL actually runs. `ComHandlerResolver` therefore resolves,
  in order:
  1. **The principal's own classes hive**, `HKU\<PrincipalSid>_Classes\CLSID\{id}`, for a user
     principal, including the service accounts (`S-1-5-18`, `-19`, `-20`), whose hives are loaded
     whenever they run. Per-user registrations for an **elevated** task (`RunsElevated`) follow
     whatever P7-X1 establishes; until it does, a per-user registration found for an elevated task
     makes the result unverified rather than picking either side.
  2. **The machine registration**, `HKLM\SOFTWARE\Classes\CLSID\{id}`.
  - **Registry view.** The task host is 64-bit on 64-bit Windows, so the **64-bit view** is read
    first. A CLSID whose `InprocServer32` exists **only** under `WOW6432Node` cannot load in-process
    there: it is reported unresolved with that reason, never resolved to the 32-bit DLL. A
    32-bit-only `LocalServer32` is resolved only if P7-X1 confirms the 64-bit host activates it,
    and the entry records `registryView:"32-bit"`.
  - Within one registration: `InprocServer32` (default value), then `LocalServer32`. Expand
    environment strings.
  - **Never the server's own `HKCU`.** The MCP server's user is not the task's principal; reading
    `HKEY_CURRENT_USER` would substitute the wrong account. The resolver only ever reads
    `HKU\<sid>_Classes` for the principal's SID.
- **Group principals** (`Users`, `INTERACTIVE`, and the like) run as whoever is logged on. The
  resolver checks the machine registration and **every loaded** `HKU\*_Classes` hive. An override
  in any of them is reported with each candidate path. Profiles that are not loaded cannot be
  checked; the JSON says how many were (`checkedProfiles`), and the `[Description]` states that
  limit.
- **When the effective registration cannot be established** (the principal's hive is not loaded,
  the SID does not translate, the elevated-task case above, or a 32-bit-only registration): the
  entry carries the machine path when there is one, for information, but **no trust verdict**:
  the signature is not reported as trusted or untrusted, and the summary tag is
  `[UNVERIFIED: <reason>]`, ranked Low. **One exception:** if the machine path itself is
  untrusted or missing, that is evidence on its own, so it is flagged at its normal tier, with the
  note that a per-user override could not be checked.
- **Result fields** on the task entry (additive): `ActionPath` (the effective DLL or exe),
  `ActionArguments` = `"(COM handler {id})"`, and
  `ComResolution: { source: "user" | "machine" | "unresolved", registryView, certain: bool,
  reason, candidates[], machineCandidate? }` (`machineCandidate` only when `certain` is false
  and a machine registration exists).
- **Unknown trust in the JSON.** `StartupTaskEntry.Trusted` is a non-nullable `bool` today
  (`StartupReportDtos.cs:42`), and `StartupTools` serializes the DTO directly with default
  options, so adding `ComResolution` alone would still emit a definitive `Trusted:true|false` for
  an uncertain handler. So `StartupTaskEntry.Trusted` becomes **`bool?`**: `null` exactly when
  `ComResolution.certain` is false, and `Signer` is then `null` too. The default serializer writes
  it as `"Trusted": null`, not omitted. Exec tasks and every other entry type keep their `bool`.
  The renderer treats `null` as "no verdict" (the `[UNVERIFIED]` tag, never `[UNTRUSTED]`). This
  is a **type change** to one field, listed under Compatibility, not an additive one.
- **Presented verdict versus internal inspection.** The signature check of the **effective**
  handler (the one reported as `ActionPath`, whose verdict fills `Trusted`) runs **only** when
  `certain` is true. Separately, when the effective registration is uncertain but a machine
  candidate exists, the resolver **inspects that candidate internally** (existence and signature)
  to apply the exception above. That result is never written to `Trusted`; it appears only as
  `ComResolution.machineCandidate: { path, exists, trusted, signer }`, and if it is untrusted or
  missing, it sets the entry's tier with the note that a per-user override could not be checked.
- An unresolvable CLSID gives `ActionPath:null` and the tag `[UNREADABLE]`. It is no longer
  silently skipped.
- The renderer's "skip tasks with no exec action" rule (`StartupReportRenderer.cs`) becomes: flag a
  COM handler when it is resolved and untrusted or missing, **and also when it is unresolved**
  (`ActionPath:null` with a `ComClassId`), as `[UNREADABLE]`. Only tasks with no action at all
  stay skipped.

| Test row | Level | Name |
|---|---|---|
| `TaskSchedulerService` returns `ActionKind:"comHandler"` and the `ComClassId` for a COM-handler task, and `ActionKind:"exec"` with the path for an exec task | Integration (real scheduler, read-only; a built-in COM-handler task) | `TaskSchedulerServiceTests.Com_handler_tasks_carry_their_class_id` |
| The class id reaches the startup report's task entry (mocked `ITaskSchedulerService` returning a COM-handler DTO) | Unit | `StartupReportServiceTests.Com_handler_class_id_reaches_the_entry` |
| A CLSID with `InprocServer32 = %SystemRoot%\System32\x.dll` resolves to the expanded path (registry mocked) | Unit | `StartupReportServiceTests.Com_handler_task_resolves_to_its_dll` |
| The principal is read: a user task, a SYSTEM task, a `Users`-group task and an elevated task give the right `PrincipalSid`, `PrincipalIsGroup` and `RunsElevated` | Integration (real scheduler, read-only) + Unit (mocked definitions) | `TaskSchedulerServiceTests.Principal_is_carried` |
| **Conflicting registrations (P7-A).** Machine `InprocServer32` = a Microsoft DLL; the task principal's `_Classes` hive = `C:\Users\x\AppData\evil.dll`. The effective path is the user one, `source:"user"`, and with an untrusted fake signature the summary classifies it **High** | Unit (`ComHandlerResolver` over a mocked registry reader, fake signature checker) | `ComHandlerResolverTests.User_registration_overrides_machine` |
| **A different account, profile unavailable.** The task runs as user B whose hive is not loaded, and the **server's own** user has a per-user registration for the same CLSID: the server's registration is never read (the reader records every key it opened), the result is `certain:false`, `reason:"profile not loaded"`, no trust verdict, `[UNVERIFIED]`, Low | Unit | `..._Unavailable_profile_is_unverified_and_never_uses_the_server_user` |
| **Machine path untrusted, profile unavailable:** the machine candidate is inspected internally; the entry is flagged at its normal tier with the could-not-check note, `Trusted` is still `null`, and the candidate's verdict appears only under `ComResolution.machineCandidate` | Unit | `..._Untrusted_machine_path_is_flagged_even_when_unverified` |
| **Machine path trusted, profile unavailable:** `machineCandidate.trusted:true`, but the entry stays `[UNVERIFIED]`, Low, with `Trusted:null` | Unit | `..._Trusted_machine_path_does_not_make_an_unverified_entry_trusted` |
| **Serialization.** `JsonSerializer.Serialize` of an uncertain entry contains `"Trusted":null` and no `true`/`false` for that field; a certain entry and an exec task still serialize a boolean | Unit | `StartupReportServiceTests.Uncertain_com_handler_serializes_null_trust` |
| **Registry views.** 64-bit and 32-bit registrations differ: the 64-bit one wins. `InprocServer32` only under `WOW6432Node`: unresolved, reason "32-bit only". `LocalServer32` only 32-bit: per P7-X1, resolved with `registryView:"32-bit"` or unresolved | Unit | `..._Registry_view_rules` (theory) |
| **Group principal.** Two loaded user hives, one overriding the CLSID: both candidates reported, flagged, `checkedProfiles:2` | Unit | `..._Group_principal_checks_every_loaded_hive` |
| **Elevated task with a per-user registration:** `certain:false` until P7-X1 settles it (then pinned to the confirmed rule) | Unit | `..._Elevated_task_with_user_registration` |
| Summary classification for each case above: the tier and tag match the rules, and no unverified entry shows a trusted/untrusted verdict | Unit (renderer) | `StartupReportRendererTests.Com_handler_resolution_cases_render` (theory) |
| An unknown CLSID gives null path and `[UNREADABLE]` in the summary | Unit | `..._Unresolvable_com_handler_is_unreadable` |
| On the real machine, at least one built-in COM-handler task resolves to a trusted Microsoft DLL | Integration | `StartupReportServiceTests.Real_com_handler_tasks_resolve` |

**Step test:** `FullyQualifiedName~StartupReportService|FullyQualifiedName~TaskSchedulerService|FullyQualifiedName~ComHandlerResolver|FullyQualifiedName~StartupReportRenderer`

## Step 2 · Rank the summary (SR-2)

**Change.**
- Add a pure `Severity Classify(FlaggedEntry e, KnownFolders f)` implementing the table. It takes
  the folder roots as a parameter, so tests do not depend on the host.
- `RenderSummary` groups by severity.
- The heading becomes `== Flagged (H high, M medium, L low) ==`, with `-- High (n) --` and so on.

| Test row | Level | Name |
|---|---|---|
| Each rule in the table maps to its tier: one theory case per row, including driver, IFEO and AppInit | Unit | `StartupHelpersTests.Severity_rules` (theory) |
| Path checks are case-insensitive and do not match a prefix of a longer name (`C:\Program FilesX\` is not Program Files) | Unit | `..._Folder_match_is_exact` |
| The summary orders High, Medium, Low with correct counts, and keeps each line's text and tag | Unit (renderer) | `StartupReportRendererTests.Summary_is_grouped_by_severity` |
| The JSON carries `severity` on flagged entries only | Unit | `..._Json_has_severity_on_flagged_entries` |
| Existing renderer rows (UNREADABLE, UNTRUSTED, path n/a) still hold inside their tier | Unit | existing |

**Step test:** `FullyQualifiedName~StartupHelpers|FullyQualifiedName~StartupReportRenderer`

## Compatibility

- **Changed:** the summary text layout (grouped), and COM-handler tasks now appear in the summary
  when flagged.
- **Changed type:** `StartupTaskEntry.Trusted` goes from `bool` to `bool?`. It is `null` only for
  a COM-handler task whose effective registration is uncertain; every existing exec-task entry
  still serializes `true` or `false`. A client that reads the field as a strict boolean must
  accept `null` on those entries. No other entry type changes.
- **Added:** `severity`, `ActionPath` and `ComResolution` for COM-handler tasks, and the
  principal fields on `ScheduledTaskDetailDto`. A new Low-tier tag, `[UNVERIFIED]`, for a handler
  whose effective registration cannot be established.
- The full text and JSON sections are otherwise unchanged.

## Acceptance criteria

1. Every row is green.
2. **Live (T0):** `startup_report format:"summary"` on this machine shows the three tier headings,
   and no Microsoft-signed COM handler appears as High.
3. **Live (T0):** `format:"json"` shows resolved `ActionPath`s for NGEN-style tasks, each with a
   `ComResolution.source`, and every entry with `certain:false` has `"Trusted": null`.

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~StartupReport|FullyQualifiedName~StartupHelpers|FullyQualifiedName~TaskSchedulerService|FullyQualifiedName~ComHandlerResolver`
2. **headless**, once.
3. **live:** acceptance 2 to 3, as rows STARTUP_REPORT-xx.
4. `review-agent` → `docs-agent` (tool description, COMPONENTS row) → PR.

## As built (0.11.0)

Where the code differs from the steps above, the code is what shipped. The version is **0.11.0**
(`Directory.Build.props` and `.claude-plugin/plugin.json`), for the summary layout change and the
`StartupTaskEntry.Trusted` type change. No tool, service or interface was added:
`ComHandlerResolver` and `StartupFlags` are internal classes in `src/WindowsMcp/Startup/`, and the
`startup_report` `[Description]` was updated (`src/WindowsMcp/Tools/StartupTools.cs`).

**Step 0 (P7-X1).** **Not run**: this is a shared machine, and the experiment registers a CLSID
and a task. So both of its cases stay `certain:false`, with no trust verdict: a per-user
registration for an **elevated** task (`elevated task; whether a per-user registration applies is
not established`), and a **32-bit-only `LocalServer32`** (`32-bit-only local server; activation by
the 64-bit task host is not established`). Running P7-X1 in a scratch VM is what would settle them.

**Step 1 (SR-1).**

- **`TaskSchedulerService.ListDetailedAsync`** fills `ActionKind`, `ComClassId` (braced, upper
  case), `ComData`, `PrincipalSid`, `PrincipalIsGroup` and `RunsElevated`, all trailing and
  defaulted. A `GroupId` wins over the `UserId`; a SID string is used as is; `LocalSystem`,
  `LocalService` and `NetworkService` (with or without `NT AUTHORITY\`) map directly, since
  `NTAccount.Translate` does not know them; one lookup per distinct account (a lookup can reach a
  domain controller). `ListDetailedAsync` is called only by the startup report, so
  `scheduled_task list` output did **not** change (the plan expected it to grow).
- **Lookup order** for a user principal: the principal's 64-bit classes, the machine's 64-bit
  classes, then the 32-bit view of each. A service account's classes are
  `HKU\<sid>\Software\Classes` (it has no separate `_Classes` hive), not `HKU\<sid>_Classes`.
  `RegistryComReader` opens HKLM and `HKEY_USERS` only and throws on any other hive, so HKCU is
  never read; values are read raw and only machine-wide variables (`SystemRoot`, `windir`,
  `SystemDrive`, `ProgramFiles`, `ProgramFiles(x86)`, `ProgramW6432`, `CommonProgramFiles`,
  `CommonProgramFiles(x86)`, `ProgramData`) are expanded. A bare file name is looked up in the
  system folder of its view.
- **Group principals** check every loaded `HKU\<sid>_Classes` hive this process can read;
  `CheckedProfiles` counts those. A loaded hive it cannot read makes the result uncertain (`a
  loaded profile could not be read`) and is not counted. A profile that is not loaded is not
  checked at all.
- **More uncertain cases than the plan** (each `certain:false`, `Trusted` and `Signer` null, the
  candidates' verdicts only in `ComResolution.Candidates` / `MachineCandidate`): TreatAs and
  AutoTreatAs, which are **reported, not followed** (`TreatAs redirection to {id}`); a host binary
  (`mscoree.dll`, `scrobj.dll`, `rundll32.exe`), whose signature says nothing about the code it
  loads; a per-user environment variable in the path, and a relative path, neither of which is
  inspected (they would resolve in this server's context). A class with no server registration
  but an `AppID` (`hosted by AppID {id}`) or a `PackagedCom\ClassIndex` entry (`packaged COM
  class`) is `unresolved` and uncertain, so its `Trusted` is null too.
- **Certain but unresolved:** a 32-bit-only `InprocServer32` (`32-bit-only in-process server`; it
  cannot load in the 64-bit task host) and an unregistered CLSID (`CLSID not registered`). These
  have `ActionPath:null`, `TargetExists:false` and `Trusted:false`, and the summary tags them
  `[UNREADABLE]` with the reason in the line.
- **Which COM tasks are listed:** one with a Logon or Boot trigger, one whose handler is
  unresolved, and one with any located candidate that is missing (the exec-task rule for a missing
  target, applied to every candidate).
- **The exception widened:** the plan flagged an uncertain handler at its normal tier only when
  the **machine** path was untrusted or missing. As built, the worst inspected candidate, machine
  or per-user, sets the tier; the line notes that a per-user override was not checked, or names
  the SID whose registration it is.
- **The text format** prints `[unverified: <reason>]` in place of `target=… trusted=…` for a task
  with `Trusted:null`.

**Step 2 (SR-2).**

- `StartupFlags.Classify(FlaggedEntry, KnownFolders)` as planned, `Severity` an internal enum;
  `FlaggedEntry.Severity` is an init-only string. `KnownFolders.Current` is the Windows folder and
  both Program Files roots.
- **Beyond the table:** the user-writable folders under Windows (`Temp`, `Tasks`, `tracing`,
  `System32\Tasks`, `System32\spool\drivers\color`, `SysWOW64\Tasks`) count as outside it; `..`
  segments are normalised before the folder test; a command line is ranked by its executable; and
  only an IFEO entry of kind `Debugger` is High by kind, other IFEO kinds by path.
- **A process with no readable path** is `[process] <name> (path unreadable)  [UNREADABLE]`, Low,
  where it used to be `[UNTRUSTED]`.
- **Every flagged line is one line:** CR and LF are flattened in all of them (P5 did it for
  drivers only), and in the text format's scheduled-task lines.
- `BuildAsync` stores the list in `StartupReportDto.Flagged`; `RenderSummary` recomputes it from
  the entries, so a DTO built elsewhere renders the same. Every tier heading appears, even at 0.

**Known limits.**

- **Every COM-handler task is resolved, and its candidates signature-checked, before the trigger
  filter**, so tasks that are then dropped still cost a check: about 0.5 s for 121 COM-handler
  tasks on the development machine.
- **`AuthenticodeInspector` reports a null `Signer` for a catalog-signed file** (it reads only an
  embedded signature), so a trusted inbox COM handler usually shows `Trusted:true, Signer:null`.
- **TreatAs is reported, not followed**: the class COM would actually activate is not resolved.
- **P7-X1's two cases are uncertain** (see Step 0), and profiles that are not loaded are never
  checked for a group principal.

**Tests.** The plan's rows are spread over these classes:

- `ComHandlerResolverTests`, `ComHandlerResolverReviewTests` (Unit) and
  `ComHandlerResolverRegistryReaderTests` (Integration, read-only), all new, over the fakes in
  `ComFakes.cs`;
- `StartupFlagsTests` (`Severity_rules`, `Folder_match_is_exact`, …) and
  `StartupFlagsReviewTests`, new: the tier rules live there, not in `StartupHelpersTests`;
- `StartupReportRendererTests` (new) and `StartupHelpersTests`;
- `TaskSchedulerServiceTests` (`Com_handler_tasks_carry_their_class_id`, `Principal_is_carried`
  and the `ReadPrincipal` units);
- `StartupReportServiceTests` (Unit) and `StartupReportServiceIntegrationTests`, which holds
  `Real_com_handler_tasks_resolve` and `Real_report_ranks_no_microsoft_signed_com_handler_High`.

**Live acceptance.** Not yet recorded. Criteria 2 and 3 are STARTUP_REPORT-09 and
STARTUP_REPORT-10, with STARTUP_REPORT-11 for the text format, in
`docs/testing/e2e-test-plan.md`.
