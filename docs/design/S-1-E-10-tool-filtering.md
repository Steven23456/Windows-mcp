# S-1 / E-10 — Tool allow/deny lists and named toolsets

Status: implemented 2026-12-15 on branch `feat/s1-e10-tool-filtering` (not yet merged; in
`CHANGELOG.md [Unreleased]`).
Checklist: [S-1](../upstream-parity-checklist.md) (P2 · S), [E-10](../upstream-parity-checklist.md) (P3 · S, needs S-1).

## Why

All 71 tools are always served. An operator cannot run a screenshot-only or a no-PowerShell server,
and every client pays for every tool description (`screenshot`'s alone is about 2 500 characters).
Upstream has `--tools` / `--exclude-tools` (`__main__.py` `_apply_tool_filter()`); E-10 adds named
sets on top so the common shapes don't need a 30-name list.

## Surface

| Option | Environment | Value |
|---|---|---|
| `--tools <a,b,...>` | `WINDOWSMCP_TOOLS` | tool names to serve |
| `--exclude-tools <x,y,...>` | `WINDOWSMCP_EXCLUDE_TOOLS` | tool names never to serve |
| `--toolset <set,...>` | `WINDOWSMCP_TOOLSET` | one or more of `ui`, `files`, `admin`, `forensics` |

- Valid under **both** transports (they are not HTTP-only options).
- **The command line owns the filter as a unit** (review F1): if any of the three flags is on the
  command line, all three environment variables are ignored (not read, not validated). Otherwise
  the three variables apply together. Per-option precedence would let a User-level
  `WINDOWSMCP_TOOLSET=admin` (which `EnvironmentRepair` restores even into a stripped environment)
  widen `--tools screenshot` into a server with `powershell`, and nothing on the command line could
  cancel it.
- A whitespace-only environment value means unset, as for every other option; on the command line
  a blank value is an empty entry and is refused.
- "Repeatable" toolsets are a comma list (`--toolset ui,files`): the parser keeps its rule that an
  option given twice is an error.

## Rules

1. **List syntax.** Split on `,`; trim whitespace around each entry; match names
   case-insensitively and store them canonical (the wire name, lower-case). An empty entry
   (`a,,b`, a trailing comma, a value of only commas or spaces) is an error. A name repeated within
   one list is accepted once. A refusal for a value from the environment names the variable.
2. **Unknown names are a startup refusal**, not a warning (exit code 2 with usage, like any
   `OptionsException`). The message names every unknown entry and lists the valid names (tool
   names for `--tools` / `--exclude-tools`, set names for `--toolset`): the message is the answer.
3. **Composition.**
   `served = (any of --tools / --toolset given ? members(--toolset) ∪ --tools : all) − --exclude-tools`.
   Excluding a name that the allow side never included is fine (it must still be a real tool).
4. **Nothing served is a refusal.** If `served` is empty, startup fails naming the options that
   emptied it.
5. **No filter options = today's behaviour**: all 71 tools, byte-for-byte the same tool list.
6. **Filtered tools are absent**, not refused: they are missing from `tools/list` and a
   `tools/call` for one gets the SDK's unknown-tool error, on both transports.
7. **`sequence` cannot reach an unserved tool.** A step naming a tool the server is not serving is
   refused with the step index and the reason (the tool is not served by this server), before any
   step runs. Its allowlist is otherwise unchanged. The served set crosses into the tool layer as a
   registered public options record (CLAUDE.md, "Adding a tool" step 4), never read from the
   environment inside the tool.
8. **Startup log.** When a filter is active, one stderr line says how many of the 71 tools are
   served and which options chose them, naming each by its source (the flag, or the environment
   variable). The empty-served refusal names them the same way. Nothing on stdout.
9. `--help` documents the three options, the four set names and the composition rule.
10. **An unserved tool never reaches the control indicator** (review F2). The call-tool filter runs
    before the SDK looks the tool up, so it shows the S-11 indicator only for a served driving tool.
11. **`sequence` refusals list only the served steps.** Where a refusal lists the allowed tools, it
    lists the allowlisted tools this server serves.

## Sets (E-10)

One table in code (`Hosting/Toolsets.cs`), beside C-7's classification. A tool may be in several
sets. A test asserts every discovered tool is in at least one set and every name in a set is a
discovered tool, so a new tool cannot be left out and a renamed one cannot dangle.

| Set | Tools |
|---|---|
| `ui` (31) | snapshot, click, drag, hover, key, shortcut, type, scroll, focus, get_state, get_element, get_text, get_table, find_element, assert_element, interact_element, multi_select, multi_edit, wait, wait_for, switch_to_window, window, multi_monitor, screenshot, ocr, clipboard, file_dialog, notification, launch, audio, sequence |
| `files` (9) | file_read, file_write, file_edit, file_manage, file_search, file_info, file_hash, file_streams, archive |
| `admin` (23) | process, process_inspect, start_process, powershell, job, system_info, wmi_query, env, power_action, service, scheduled_task, registry_get, registry_set, registry_delete, network, firewall, http_request, scrape, disk_inspect, storage_health, reliability, event_log, driver_list |
| `forensics` (17) | startup_report, security_audit, defender_status, verify_signature, cert_store, integrity, fs_changes, watch, event_log, reliability, driver_list, process_inspect, file_hash, file_streams, file_info, registry_get, disk_inspect |

`ui` shares no tool with `forensics` (E-10's "Done when": `--toolset ui` serves the UI-automation
tools and nothing forensic).

## Known limitations

- **Filtering is by tool name, not by capability** (review F3). Excluding `powershell` does not stop
  `start_process`, `launch`, `scheduled_task` or `service` from running programs, and the `ui` set's
  `launch` plus `type`/`key` can open and drive a shell. Excluding `snapshot`/`screenshot` leaves
  the action tools' `observe` argument, `wait_for`, `assert_element` and `ocr` able to read the
  screen; excluding `click`/`type` leaves `interact_element`. `--help` says so (for the
  program-running tools); a no-code-execution server must exclude every one.
- The E-1 server instructions and some tool descriptions (`sequence`'s step list, `job`'s mention of
  `powershell`) describe the whole server and may name a tool that a filter removed. The client's
  tool list is authoritative; that text is not rewritten per filter.

## Tests (owned by test-agent)

- `ServerOptions` parsing: each option and its environment fallback, CLI-wins, both transports,
  every syntax refusal, unknown tool and set names, composition, empty result, defaults unchanged.
- Toolset table invariants (coverage both ways; `ui` ∩ `forensics` = ∅).
- Host: the registered tool collection equals `served`; unfiltered equals all 71.
- `sequence`: a step naming an unserved tool is refused before any step runs.
- `HttpTransportTests`: `ListToolsAsync` with an exclusion lacks the excluded tool, and calling it
  fails; `--toolset ui` lists exactly the `ui` set.
