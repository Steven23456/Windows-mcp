# P7 · Startup report: COM-handler tasks and ranked findings

Covers the two `todo.md` candidates for `startup_report`:

- **SR-1, COM-handler scheduled tasks.** Tasks such as NGEN and CertificateServicesClient expose a
  CLSID, not a program path. They are reported with no action path, and the summary skips them.
- **SR-2, summary severity tiers.** The summary's flagged list is flat. It mixes an unsigned
  third-party autorun with a missing Microsoft file.

Runs after [P5](P5-service-control.md), whose `drivers` section must be ranked too. Conventions:
[index](README.md).

## Files

- `src/WindowsMcp/Services/StartupReportService.cs` (task building, a new CLSID resolver)
- `src/WindowsMcp/Startup/StartupReportRenderer.cs` (summary)
- `src/WindowsMcp.Abstractions/Models/StartupReportDtos.cs` (`StartupTaskEntry`)
- `src/WindowsMcp/Tools/StartupTools.cs` (`[Description]`)
- Tests: `tests/WindowsMcp.Tests/Services/StartupReportServiceTests.cs`,
  `Startup/StartupHelpersTests.cs`

## Decision: the tiers (decided 2026-12-16: adopted as written)

**Recommended.** Each flagged entry gets exactly one tier, the highest that applies.

| Tier | Rule | Why |
|---|---|---|
| **High** | The target exists and is **not trusted**, and its path is outside `%SystemRoot%` and `%ProgramFiles%`. Any **untrusted driver**. Any IFEO `Debugger`, Winlogon or AppInit entry that is not trusted. | Classic persistence: unsigned code that runs at boot or logon, from a user-writable place. |
| **Medium** | The target exists, is not trusted, and is under `%ProgramFiles%` or `%SystemRoot%`. A **missing** target outside Windows. | Probably benign (unsigned vendor software, a stale uninstall), but worth a look. |
| **Low** | A **missing** target under `%SystemRoot%` (a Microsoft component removed or never installed). **Unreadable** entries (`[UNREADABLE]`, from #58). | Usually an OS quirk, and actionable only rarely. |

The summary lists High, then Medium, then Low. Each tier has a count in its heading, and every line
keeps its existing text and its `[UNTRUSTED]`/`[MISSING]`/`[UNREADABLE]` tag. The full JSON gains a
`severity` per flagged entry.

## Step 1 · Resolve COM-handler tasks (SR-1)

**Change.**
- For a task whose action is a `ComHandler`, read the `ClassId` from the task definition. The
  current task enumeration already has it; it is unused today.
- Resolve `HKLM\SOFTWARE\Classes\CLSID\{id}\InprocServer32` (default value), falling back to
  `LocalServer32` and then the `WOW6432Node` view. Expand environment strings.
- Set `ActionPath` to the DLL or exe, and `ActionArguments` to `"(COM handler {id})"`.
- Check the signature like any other target.
- An unresolvable CLSID gives `ActionPath:null` and the tag `[UNREADABLE]`. It is no longer
  silently skipped.
- The renderer's "skip tasks with no exec action" rule (`StartupReportRenderer.cs`) becomes "flag
  COM handlers only when resolved and untrusted or missing".

| Test row | Level | Name |
|---|---|---|
| A CLSID with `InprocServer32 = %SystemRoot%\System32\x.dll` resolves to the expanded path (registry mocked) | Unit | `StartupReportServiceTests.Com_handler_task_resolves_to_its_dll` |
| `LocalServer32` and the `WOW6432Node` fallbacks resolve | Unit | `..._Com_handler_fallbacks_resolve` (theory) |
| An unknown CLSID gives null path and `[UNREADABLE]` in the summary | Unit | `..._Unresolvable_com_handler_is_unreadable` |
| On the real machine, at least one built-in COM-handler task resolves to a trusted Microsoft DLL | Integration | `StartupReportServiceTests.Real_com_handler_tasks_resolve` |

**Step test:** `FullyQualifiedName~StartupReportService`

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
- **Added:** `severity`, and `ActionPath` for COM-handler tasks.
- The full text and JSON sections are otherwise unchanged.

## Acceptance criteria

1. Every row is green.
2. **Live (T0):** `startup_report format:"summary"` on this machine shows the three tier headings,
   and no Microsoft-signed COM handler appears as High.
3. **Live (T0):** `format:"json"` shows resolved `ActionPath`s for NGEN-style tasks.

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~StartupReport|FullyQualifiedName~StartupHelpers`
2. **headless**, once.
3. **live:** acceptance 2 to 3, as rows STARTUP_REPORT-xx.
4. `review-agent` → `docs-agent` (tool description, COMPONENTS row) → PR.
