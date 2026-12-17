# Windows-MCP Overview

## Introduction

Windows-MCP is a lightweight, open-source Model Context Protocol (MCP) server that enables AI agents to interact directly with the Windows operating system. Built on .NET 10 and C#, it exposes 71 MCP tools covering UI automation, file operations, process management, system monitoring, persistence/startup reporting, and more — over the standard MCP stdio transport by default, or Streamable HTTP/HTTPS (`--transport http`) for clients on other machines.

## Purpose

The primary goal of Windows-MCP is to provide AI agents with the ability to:

- **Understand Desktop Context**: Capture UI element trees from running applications via the Windows Accessibility API
- **Interact with UI Elements**: Click, type, scroll, drag, and manipulate interface elements programmatically
- **Control Windows**: Enumerate the open windows and the foreground one, then focus, minimize, maximize, restore, or close them
- **Execute System Commands**: Run PowerShell commands for advanced system operations
- **Capture Screens**: Take screenshots the model sees inline (any monitor, region, window or element, auto-downscaled, cursor drawn, GDI or Windows.Graphics.Capture frames) and perform OCR on the same targets, with word positions a click can use
- **Manage System Resources**: Control processes, registry, services, scheduled tasks, and event logs

## Key Features

| Feature | Description |
|---------|-------------|
| **Native Windows Integration** | Direct access to Windows UI Automation API via `FlaUI.UIA3` |
| **Dependency Injection** | All 42 services are singleton-scoped, registered in `Hosting/WindowsMcpHost.AddWindowsMcp` via `Microsoft.Extensions.Hosting` |
| **Source-Generated Tool Discovery** | `[McpServerTool]` attributes are discovered at compile time by the MCP SDK source generator |
| **Annotated Tools** | Every tool declares a title and all four MCP hints (`readOnlyHint`, `destructiveHint`, `idempotentHint`, `openWorldHint`) so clients can auto-approve reads and confirm destructive calls |
| **Interface-Driven Architecture** | Every service backed by an `IXxxService` interface in a separate Abstractions assembly |
| **DPI-Aware** | Per-Monitor DPI Awareness V2 enabled at startup for correct multi-monitor coordinate handling |
| **UTF-8 Stdio** | Output encoding forced to UTF-8 before host starts — prevents buffering bugs on Windows |
| **Dual Transport** | stdio (default) or Streamable HTTP/HTTPS on a TCP port, gated by a bearer API key — opt-in via `--transport http` |
| **Tool Filter** | `--tools`, `--exclude-tools` and named `--toolset`s (`ui`, `files`, `admin`, `forensics`; env `WINDOWSMCP_TOOLS` / `_EXCLUDE_TOOLS` / `_TOOLSET`) serve a subset of the 71 tools on either transport (S-1 / E-10, `Hosting/Toolsets.cs`); a filtered tool is absent from the tool list and from `sequence`. By name, not capability: excluding `powershell` leaves `start_process`, `launch`, `scheduled_task` and `service` |
| **Act and Observe** | `click`, `type`, `key`, `shortcut`, `scroll`, `drag` and `interact_element` take `observe` (`none` default \| `foreground` \| `window`) and `settle_ms`: after the action the tool waits, takes a snapshot — including the observed process's open menus, dropdowns and tooltips — and appends it to the same result, so one UI step is one call (E-5, `Tools/Observation.cs`) |
| **Batched UI Steps** | `sequence` runs up to 20 allowlisted input, UI Automation, wait and (P4) `focus` / `switch_to_window` steps in one call, validated whole before the first runs and stopping at the first failure, unsatisfied `wait_for`, failed `assert_element`, failed activation or takeover (E-6, `Tools/SequenceTools.cs`) |
| **One Actor at a Time** | Every tool call that changes focus or the foreground, or injects input, holds the `IDesktopCoordinator` lease for its whole call (P4-A, strict FIFO across callers on both transports, re-entrant inside a `sequence`); a queued call waits up to 30 s and then gets a "desktop is busy" error with nothing performed. Observations never wait for it |
| **Server Instructions** | The `initialize` result carries a sub-2 000-character playbook (`Hosting/ServerInstructions.cs`) on both transports — the snapshot → act → confirm loop and the safety rails — so a client without the plugin skill still gets them |
| **Visible Control** | While a tool drives the mouse or keyboard, a person at the machine sees a ring around the pointer and a banner naming the takeover hotkey (default Ctrl+Alt+Shift+Backspace); pressing it hides them and the agent's next result says so. Never in a capture, never refuses or blocks anything — only a `sequence` batch stops before its next step; `--control-indicator off` turns it off |

## Platform Requirements

- **Operating System**: Windows 10 or 11 (some features require Windows 10 1703+)
- **.NET Runtime**: .NET 10 or higher
- **Architecture**: x64 (64-bit)

## High-Level Architecture

```
┌─────────────────────────────────────────────────────────────────┐
│                        AI Agent / LLM                           │
└─────────────────────────────────────────────────────────────────┘
                                │
                  MCP Protocol (stdio | HTTP/HTTPS)
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────┐
│              Windows-MCP Server (Program.cs / Host)             │
│  ┌─────────────────────────────────────────────────────────────┐│
│  │         ModelContextProtocol SDK (Stdio or Streamable-HTTP) ││
│  └─────────────────────────────────────────────────────────────┘│
│  ┌─────────────────────────────────────────────────────────────┐│
│  │        MCP Tool Layer  (20 [McpServerToolType] classes)     ││
│  │   InputTools · UIAutomationTools · FileTools · ShellTools   ││
│  │   SystemTools · WindowTools · ProcessTools · ScreenTools    ││
│  │   NetworkTools · RegistryTools · WebTools · DiskTools       ││
│  │   StorageTools · StartupTools · SecurityTools · JobTools    ││
│  │   IntegrityTools · UsnTools · WatchTools · SequenceTools    ││
│  └─────────────────────────────────────────────────────────────┘│
│  ┌─────────────────────────────────────────────────────────────┐│
│  │   Service Abstraction Layer  (WindowsMcp.Abstractions)      ││
│  │        41 IXxxService interfaces + Model DTOs               ││
│  └─────────────────────────────────────────────────────────────┘│
│  ┌─────────────────────────────────────────────────────────────┐│
│  │   Service Implementation Layer  (WindowsMcp.Services)       ││
│  │        41 XxxService singletons registered via DI           ││
│  └─────────────────────────────────────────────────────────────┘│
└─────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────┐
│                   Windows Operating System                      │
│  ┌────────────────┐  ┌────────────────┐  ┌────────────────────┐ │
│  │  FlaUI.UIA3    │  │H.InputSimulator│  │  CsWin32 / WinAPI  │ │
│  │ (UI Automation)│  │(keyboard/mouse)│  │  (DPI, WMI, etc.)  │ │
│  └────────────────┘  └────────────────┘  └────────────────────┘ │
└─────────────────────────────────────────────────────────────────┘
```

## Available Tools

Windows-MCP exposes **71 MCP tools** across 20 tool classes:

### Input Tools (`InputTools` — 11 tools)
| Tool | Purpose |
|------|---------|
| `Click` | Click at coordinates *or* on a snapshot element (`element_id` → its centre): left/right/middle, single/double/triple, `clicks:0` = hover only; `modifiers` (`ctrl`/`shift`/`alt`, e.g. `shift` for a range select, `ctrl` to add to a selection) are held around the click and always released |
| `Drag` | Drag from a point, an element, or the current cursor to a point or an element — a nudge past the drag threshold then `steps` interpolated moves over `duration_ms` |
| `Hover` | Hover cursor at coordinates with an optional dwell (`duration_ms` 0-10000) |
| `Type` | Type into a target (`x`/`y`, `element_id`) or the focused input: optional `clear`, `caret` (start/end), `press_enter`, `pace_ms` (0-1000); keys or a clipboard paste for long text. The paste borrows the clipboard only when it holds text or nothing (P4): a newer value copied during the paste is kept, and `clipboardRestored` / `clipboardNote` say what happened |
| `Key` | Press one key: a character (`a`, `7`, `/`), `f1`-`f24`, or a name (enter, tab, esc, arrows, win, printscreen, …); `repeat` (1-100) presses it N times in one call, or `hold_ms` (0-10000) holds a non-modifier key down and releases it |
| `Shortcut` | Press a chord (`ctrl+c`, `ctrl+shift+s`, `win+r`); a single key such as `win` also works |
| `Scroll` | Scroll the mouse wheel (up/down/left/right, `amount` -100 to 100 notches) at a point, an element's centre, or wherever the cursor is; `shift_wheel` for sideways scrolling with the vertical wheel |
| `Wait` | Pause for `seconds` (more than 0, at most 60) in-process, instead of a PowerShell sleep; returns `{"waited": seconds}` |
| `MultiSelect` | Click a JSON array of `{x,y}` / `{element_id}` targets in one call with Ctrl held for the whole batch (`ctrl:false` to click without it); every target is resolved before the first click, and the batch stops at the first failure reporting `failedIndex`/`error` with the results so far |
| `MultiEdit` | Click and type a JSON array of entries — a target plus `text` and the optional `clear`/`press_enter` — through the same path as `type`; same resolve-first and stop-at-first-failure rules, `method` per entry |
| `Clipboard` | Get or set clipboard text |

`Click`, `Drag`, `Type`, `Key`, `Shortcut` and `Scroll` — and `InteractElement` below — also take
`observe` and `settle_ms` (E-5): `none` (default) returns exactly the result described here;
`foreground`, or `window` (the top-level window the target element belongs to, resolved before
the action; not on `Key`/`Shortcut`), waits `settle_ms` (0–5000, default 250) and appends a header
and a fresh snapshot of that window and its process's popups to the same text. The observation
replaces every earlier snapshot's `el_N` ids; a snapshot that fails afterwards is a note after
the result, never an error.

### UI Automation Tools (`UIAutomationTools` — 9 tools)
| Tool | Purpose |
|------|---------|
| `Snapshot` | One call for the whole desktop: window list, foreground window, cursor, every interactive element with its centre coordinates and an action hint, and the scrollable regions with their percentages; compact text by default, `format:"json"` for the DTOs (`include_tree` adds the element tree). `scope`: desktop / foreground / window; `max_elements` caps the walk; `use_dom:true` walks every Chromium browser window from its web page (the `RootWebArea` document) instead of the window and adds a `Pages` section with each page's id, title, URL, scroll percent and visible text |
| `GetState` | Capture the UI element tree of the foreground window (three levels deep, bounded by the element budget) |
| `FindElement` | Find elements whose name contains text (optional), narrowed by kind (any / interactive / text / scrollable), `automation_id` (exact), `control_type` and `class_name`, in the foreground window, a named window, the desktop or `within` an element already held (its descendants); returns a page `{Matches, Total, Offset, Truncated}` (`max_results` 1–100, default 20, and `offset`), each match carrying `AutomationId`/`ClassName` when the control has them |
| `GetElement` | Get properties of a specific UI element by id, answered under that id |
| `InteractElement` | Act on a UI element by id: click / invoke / toggle / select / focus / type / expand / collapse / set_value / scroll_into_view, through the UIA pattern or a physical fallback; returns which one fired and what the control shows afterwards. An unsupported pattern, or a control that reports disabled, is refused naming the control — the disabled one before anything is touched (`scroll_into_view`, which moves only the view, is allowed on a disabled control). `observe`/`settle_ms` as on the input tools above (E-5) |
| `GetText` | Extract text content from a UI element |
| `GetTable` | Extract tabular data from a grid/table element |
| `AssertElement` | Assert element state (exists / enabled / checked / visible / focused / value with `expected`); `PASS` or `FAIL: <state> — observed <what was found>` |
| `WaitFor` | Poll until a condition holds: `element_exists` (default) / `element_enabled` (the same `find_element` filters, `automation_id`/`control_type`/`class_name`/`within` included — with one of the first three, `text` may be empty) / `focused_element` / `text_exists` (anywhere in a snapshot of the scope, `use_dom:true` reading the browser page) / `active_window` (the foreground title, exact → substring → fuzzy 70+, no element walk); aliases `element\|enabled\|focused\|text\|window`. Always returns `{Satisfied, Condition, ElapsedMs, Attempts, Detail, Element?}` — a timeout is `Satisfied:false` with the last `Detail`, never an exception |

### Window Tools (`WindowTools` — 5 tools)
| Tool | Purpose |
|------|---------|
| `Window` | `list` the user-visible top-level windows in z-order (each with its `DesktopId`) or `active` the foreground one; `desktops` the virtual-desktop inventory and the current one; minimize, maximize, restore, or close a window named by `title` (exact → substring → fuzzy) or by `hwnd`, which wins; the result carries the matched title, hwnd, match strategy and score, and no match throws listing the open windows. `move` (x, y), `resize` (width, height) and `set_bounds` (all four) place a window with `SetWindowPos` and never raise or activate it; the target is matched the same way or is the foreground window when neither `title` nor `hwnd` is given, a minimized or maximized window is refused naming its state unless `restore_first:true`, and the result is `{Window, Before, After, MatchStrategy, Score, Restored}` with `After` re-read from the window |
| `SwitchToWindow` | Bring a window to the foreground by `title` (exact → substring → fuzzy, score ≥ 70) or `hwnd`; restores a minimised window, then climbs the SetForegroundWindow → AttachThreadInput → ALT-nudge ladder, re-reading `GetForegroundWindow` after each rung. Returns `{Window, MatchStrategy, Score, Restored, Strategy, Success}` |
| `Focus` | Alias of `SwitchToWindow` — same parameters, same result |
| `Launch` | Launch an app by its Start Menu name, a packaged app's display name, or a path: a path or an existing executable name starts outright, anything else resolves against the in-process app catalog (exact → prefix → fuzzy 70+). `wait_for_window` (default true) polls the window inventory up to `timeout_ms` for the app's window. Returns `{MatchedName, Kind, Score, Pid, Hwnd, Title, WindowDetected, Strategy}` |
| `MultiMonitor` | Enumerate monitors: geometry, primary flag, and per-monitor `WorkArea`, `Orientation` (0/90/180/270), `EffectiveDpi` and `Scale` |

### File Tools (`FileTools` — 10 tools)
| Tool | Purpose |
|------|---------|
| `FileRead` | Read a file as text (`max_bytes`, `encoding`); `offset_lines`/`limit_lines` return a JSON line window instead (C-1) |
| `FileWrite` | Write text to a file (`confirm:true`), `append` to it, and create the parent directory unless `create_parents:false` |
| `FileManage` | Copy, move (`overwrite:true` replaces an existing destination — set aside first, removed only once the copy or move has landed, put back on any failure or cancel), delete (`confirm:true`, plus `recursive:true` for a non-empty directory; a junction is unlinked, a missing path says so), or list `{Entries:[{Path, Name, IsDirectory, Size, Modified, Hidden, IsLink}], Truncated, MaxEntries}` (`pattern`, `recursive`, `include_hidden`, `max_entries`). Volume roots, device paths and a destination inside its own source are refused before anything is touched |
| `FileInfo` | Get file/directory metadata |
| `FileSearch` | Search for files by pattern, size and date — `{hits, truncated, maxResults, skipped, incomplete?}`, capped by `max_results`, unreadable folders, links and cloud-only files skipped and counted, duplicates by SHA-256 within a candidate and a hash budget (P2); with `content` (E-9), search inside them by regex, line by line, with context and a match cap |
| `FileEdit` | Replace one exact string in an existing text file (`confirm:true`), keeping its encoding, BOM and line endings — only the two strings cross the wire (E-9). Edits of one file are serialized, and a change another program makes during the edit is kept, never overwritten (P2) |
| `FileHash` | Compute SHA256/SHA1/MD5 hex digest |
| `FileStreams` | NTFS alternate data streams + reparse target |
| `FileDialog` | Interact with open/save dialogs |
| `Archive` | Zip a directory or unzip an archive |

### System Tools (`SystemTools` — 9 tools)
| Tool | Purpose |
|------|---------|
| `SystemInfo` | WMI system info by category (os/memory/disk/gpu/battery), or `session` (E-8): elevation, integrity level, lock state and which desktop has the input — whether UI tools can reach the user's desktop, and why not |
| `Audio` | Get/set volume or mute/unmute |
| `Notification` | Show a Windows toast in-process (WinRT) under an `app_id` AUMID; the default id is registered under HKCU on first use |
| `SecurityAudit` | Firewall/Defender/UAC/BitLocker posture snapshot |
| `Reliability` | Crash minidumps + recent reliability failure records |
| `DriverList` | Installed PnP drivers with version/date/signer/signed-state (BYOVD surface) |
| `WmiQuery` | Execute WMI queries for system data |
| `Env` | Get, set, or list environment variables (secret-name redaction) |
| `PowerAction` | Shutdown, reboot, logoff, lock, sleep, hibernate |

### Security Tools (`SecurityTools` — 3 tools)
| Tool | Purpose |
|------|---------|
| `VerifySignature` | Catalog-aware Authenticode trust verdict for a file |
| `DefenderStatus` | Microsoft Defender posture (real-time/tamper protection, signature age, scans) |
| `CertStore` | Enumerate a cert store; flags self-signed (rogue-root) and expired certs |

### Screen Tools (`ScreenTools` — 2 tools)
| Tool | Purpose |
|------|---------|
| `Screenshot` | Capture the primary display, other monitors (`display`), a region, or (E-7) the screen rectangle of a `window`/`hwnd`/`element_id`; returns MCP image content plus metadata (captured rect, monitor inventory, cursor, coordinate scale, the `backend` that produced the frame, `flash` when the post-capture glow was shown, `stages` when profiling is on). `backend`: `auto` (default) / `gdi` / `wgc` — `wgc` reads the compositor's own frames, which show the GPU-accelerated and DRM surfaces `gdi` returns black. `annotate:true` also walks the desktop and returns labelled boxes on the picture with the matching `el_N` element list as a second text block; `grid_columns`/`grid_rows` overlay guide lines captioned with virtual-desktop coordinates |
| `Ocr` | Extract text from a screen region via OCR (same `region`/`display`/`window`/`hwnd`/`element_id` selection, always full resolution); `format:"json"` adds every line and word with its virtual-desktop rectangle and centre, so text in an app with no UI tree can be clicked |

### Process Tools (`ProcessTools` — 6 tools)
| Tool | Purpose |
|------|---------|
| `Process` | List/inspect/kill processes: plain list with a `CpuPercent` column, `sort_by` and `limit` (C-3), recycle-aware lineage + orphan detection (`orphans`), root-grouping, name/cmdline filtering, and recycle-safe kill by PID/name or whole tree — `graceful:true` asks the pid's windows to close and waits `grace_ms` before forcing |
| `ProcessInspect` | Deep per-process detail: parent PID, command line, start time, loaded modules |
| `StartProcess` | Start a detached process from a command line, or an executable plus an `args_json` array passed verbatim, with an optional `cwd` and `use_shell_execute`; returns `{pid, executable, args, cwd}` |
| `Service` | List/status/start/stop/restart Windows services. Start/stop wait up to 15 s for the request and 15 s for the state; a timeout or refusal names the Windows reason and the state the service is in now; `stop` never stops dependants and `restart` refuses a Disabled service (P5) |
| `ScheduledTask` | List/get/run/create/delete scheduled tasks |
| `EventLog` | Query the Windows Event Log |

### Shell Tool (`ShellTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `Powershell` | Execute a PowerShell command; returns stdout, stderr, exit code and the trimmed-character counts. Emits MCP progress heartbeats on long foreground calls; `timeout_seconds` (1–900) bounds one call — expiry kills the call's processes and returns `TimedOut: true` with the partial stdout — and `background: true` starts a job (see `JobTools`) instead of waiting. Each call runs in its own Win32 job object (killed with the server); output waits at most 2 s after the script exits (`OutputIncomplete`), and processes the script left running are reported (`ChildrenLeftRunning`), not killed |

### Job Tool (`JobTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `Job` | Manage background PowerShell jobs (`status`/`output`/`cancel`/`list`): jobs run concurrently outside the foreground PowerShell gate (at most 8 running or starting), each in its own job object, with bounded output capture, a 2 s output drain after the exit and a per-job backstop |

### Registry Tools (`RegistryTools` — 3 tools)
| Tool | Purpose |
|------|---------|
| `RegistryGet` | Read a named value, or the whole key when no name is given — `{Path, Values, SubKeys}` |
| `RegistrySet` | Write a value (String / DWord / QWord / Binary / MultiString / ExpandString); `confirm:true` |
| `RegistryDelete` | Delete a value, or the key itself (`recursive:true` when it has sub-keys); `confirm:true`, and the hive root and the profile/OS roots are refused |

### Network Tools (`NetworkTools` — 2 tools)
| Tool | Purpose |
|------|---------|
| `Network` | Adapters, listening ports (with owning process), Wi-Fi, DNS lookup, ping |
| `Firewall` | List, add, or remove firewall rules (`confirm:true` for add/remove) |

### Web Tools (`WebTools` — 2 tools)
| Tool | Purpose |
|------|---------|
| `Scrape` | Read a page as text → JSON `{Source, Url, Title, Chars, Truncated, Content, Summarized, Model, Note, DownloadTruncated, BytesRead}`: `source:"http"` fetches the URL (at most 8 MiB of HTML; `DownloadTruncated` says it was cut there) and converts the HTML to Markdown, `source:"dom"` reads the page already open in a Chromium browser with a scroll hint, `max_chars` caps the text, and `summarize:true` asks the client's own model through MCP sampling (http/https only, private address ranges rejected on the URL and every redirect hop) |
| `HttpRequest` | HTTP request (GET/POST/PUT/DELETE/PATCH) with optional headers and body (http/https only, private address ranges rejected on the URL and every redirect hop; at most 10 redirects, an https→http or other-scheme redirect returned unfollowed); the body is read up to `max_bytes` (default 4 MiB, 1 KiB–64 MiB), with `BodyTruncated` and `BytesRead` in the reply |

### Disk Tool (`DiskTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `DiskInspect` | Disk usage analysis: `usage` (top folders by size), `reclaimable` (temp/cache/recycle bin), `file_types` (by extension), `stale` (the 1,000 oldest files older than 365 days); the walking modes stream every file, with no search cap |

### Storage Tool (`StorageTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `StorageHealth` | Diagnose disk/drive health: physical disks (model, bus/media type, SMART health + reliability counters), per-disk online/offline, volume→disk/partition map, and recent disk-stack error/warning events. Metadata-first + hang-safe; free space only when `include_usage:true` (time-boxed). |

### Startup Tools (`StartupTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `StartupReport` | HiJackThis-style boot/persistence report. Sections: Run/RunOnce (all hives incl. per-user SIDs, with enabled state), Startup folders, scheduled tasks, auto-start services (plus any whose start type is unreadable), kernel and file-system drivers that load at boot, system start or automatically (P5 `Drivers`, chosen by the registry `Start` value, registry-only ones included), hosts, DNS, Winsock LSP, shell extensions, Control Panel applets (registry + `System32`/`SysWOW64` `*.cpl`), accessibility ATs, Image File Execution Options, Winlogon hooks, AppInit_DLLs, Active Setup, browser proxy, trusted-zone sites. Every file-backed entry has a catalog-aware code-signing trust flag; COM-handler scheduled tasks are resolved in the task principal's own registry context, with no trust verdict (`Trusted:null`, `[UNVERIFIED: reason]`) when the effective handler cannot be established (P7). `format=summary` (default — counts + only flagged entries, grouped High / Medium / Low, inline) \| `json` \| `text` \| `both`; `includeProcesses` opt-in |

### Integrity Tool (`IntegrityTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `Integrity` | File-integrity tripwire over a curated watch-list (hosts file, Startup folders, `~/.claude/settings.json`, `~/.gitconfig`, `C:\` governance files): `baseline` (SHA-256 snapshot to `%LOCALAPPDATA%\windows-mcp\integrity`), `check` (added / removed / modified vs. baseline), `list`; extra `paths` can be added |

### USN Tool (`UsnTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `FsChanges` | NTFS USN change journal: `status` (journal id + USN range) and `since` (change records from a USN forward). Requires elevation |

### Watch Tool (`WatchTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `Watch` | Live directory watching via `FileSystemWatcher`: `start` (returns a session id; at most 32 open sessions), `poll` (drain buffered events, plus `overflow`, `dropped` and `error` entries when events were missed or the watcher failed; an unknown id is an error), `stop`, `list` (each session's `Status`, `Overflows`, `LastError`); events buffer in a bounded ring between polls |

### Sequence Tool (`SequenceTools` — 1 tool)
| Tool | Purpose |
|------|---------|
| `Sequence` | Run up to 20 UI steps in order in one call (E-6): `steps_json` is a JSON array of `{"tool", "args"}` steps drawn from `click`, `type`, `key`, `shortcut`, `scroll`, `drag`, `interact_element`, `wait`, `wait_for`, `assert_element`, `focus`, `switch_to_window` only, each run through that tool's own method. The whole array, each step's argument values included, is validated before step 0; the batch holds the desktop lease for its whole run and stops at the first step that throws, a `wait_for` not satisfied, an `assert_element` not `PASS`, a `focus` / `switch_to_window` whose window did not become the foreground, or a takeover between steps, returning `{count, completed, results, failedIndex, error, stoppedBy}`. `observe:foreground` appends one snapshot after the batch; `observe:window` is refused |

## Core NuGet Dependencies

| Package | Purpose | Replaces (Python) |
|---------|---------|------------------|
| `ModelContextProtocol` + `.AspNetCore` | MCP server SDK — stdio and Streamable HTTP transports | `fastmcp` |
| `FlaUI.UIA3` | Windows UI Automation API | `uiautomation` |
| `H.InputSimulator` | Keyboard and mouse simulation | `pyautogui` + `humancursor` |
| `SkiaSharp` | Image capture and processing | `Pillow` |
| `CsWin32` | P/Invoke code generation for Win32 APIs | `ctypes` |
| `Microsoft.Extensions.Hosting` | DI container and application host | N/A |
| `ReverseMarkdown` | HTML → Markdown conversion | `markdownify` |
| `TaskScheduler` | Windows Task Scheduler COM wrapper | N/A |
| `TextCopy` | Clipboard access | `pyperclip` |

## Use Cases

1. **Desktop Automation**: Automate repetitive Windows tasks via AI
2. **UI Testing**: AI-driven UI verification and regression testing
3. **Accessibility Analysis**: Extract UI element trees for accessibility auditing
4. **AI Agent Development**: Enable LLM agents to fully control Windows applications
5. **RPA (Robotic Process Automation)**: Business process automation through AI
6. **System Administration**: AI-assisted process, service, and registry management
