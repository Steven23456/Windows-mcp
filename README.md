# Windows-mcp

An MCP server for Windows desktop automation, written in C# on the official
[`ModelContextProtocol`](https://www.nuget.org/packages/ModelContextProtocol)
SDK. See [Tool reference](#tool-reference) for the 71 tools.

## Build

```powershell
git clone https://github.com/Steven23456/Windows-mcp.git
cd Windows-mcp
.\build.ps1
```

Output: one file, `bundle/WindowsMcp.exe` (~77 MB self-contained — bundles the .NET and
ASP.NET Core runtimes plus the native SkiaSharp library; nothing to install on the target
machine). `build.ps1` is a repo-root shortcut that calls `scripts/build-release.ps1`, where
the publish flags live (either works from any directory). That script runs this publish:

```powershell
dotnet publish src/WindowsMcp -c Release -o bundle -r win-x64 --self-contained `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -p:RestoreLockedMode=true
```

`RestoreLockedMode` makes the publish fail rather than resolve a package version other than
the one in the committed `packages.lock.json` (every package is pinned; WMCP-11).

`IncludeNativeLibrariesForSelfExtract` is what makes it genuinely one file — without it
`libSkiaSharp.dll` and `aspnetcorev2_inprocess.dll` are left loose next to the exe. One
file survives every publish flag, `libSkiaSharp.pdb` (a native asset of the SkiaSharp
package); the script deletes it afterwards. `bundle/` is gitignored — binaries are never
committed.

Requires the .NET 10 SDK for building. End users only need Windows 10 1703+
(for per-monitor DPI awareness V2) and System PowerShell (always present on
Windows 7+ at `C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe`).

## Register with Claude Code (or any MCP host)

Point your MCP host at the published exe. With Claude Code:

```powershell
claude mcp add --transport stdio Windows-mcp -- C:\path\to\Windows-mcp\bundle\WindowsMcp.exe
```

or in a `.mcp.json`:

The `env` block is belt-and-braces: `Hosting/EnvironmentRepair` already repairs a host-stripped
`PATHEXT` at startup, so setting it here is no longer required.

```json
"Windows-mcp": {
  "type": "stdio",
  "command": "C:/Development/Windows-mcp/bundle/WindowsMcp.exe",
  "args": [],
  "env": {
    "PATHEXT": ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC;.CPL"
  }
}
```

Reconnect (`/mcp`) or start a new session. Tools appear as `mcp__Windows-mcp__*`.

The `.mcp.json` at the repo root is the **plugin** manifest: its
`${CLAUDE_PLUGIN_ROOT}/bundle/WindowsMcp.exe` path only resolves when the repo is installed
as a Claude Code plugin **and** a locally built `bundle/WindowsMcp.exe` is present (`bundle/`
is gitignored, so a fresh clone has none). Opening this repo as a plain project shows that
server as disconnected. Register the exe explicitly as above instead.

### From a clone

No binaries are published, so a clone has to build the exe before the plugin or a registration can
start it:

1. Install the .NET 10 SDK.
2. From the repo root, run `.\scripts\build-release.ps1` (or `.\build.ps1`). It creates
   `bundle/WindowsMcp.exe`, which takes about 3 minutes on a cold machine.
3. Then install the repo as a Claude Code plugin, or register `bundle\WindowsMcp.exe` directly as
   above.

Until step 2 has run, the plugin's `Windows-mcp` entry shows as disconnected. That is expected, not
a fault.

## Run over HTTP/HTTPS (remote)

The same exe can listen on a TCP port instead of stdin/stdout — for example inside
an RDP session on a remote Windows box, driven by Claude Code on your own machine:

```powershell
# On the remote machine, inside the interactive (RDP) session:
$env:WINDOWSMCP_API_KEY = "<a long random secret>"
.\WindowsMcp.exe --transport http --port 8765 --cert-thumbprint <thumbprint>
```

| Option | Env fallback | Default | Meaning |
|---|---|---|---|
| `--transport stdio\|http` | `WINDOWSMCP_TRANSPORT` | `stdio` | `http` = Streamable HTTP at `/mcp` |
| `--port <n>` | `WINDOWSMCP_PORT` | `8765` | TCP port |
| `--bind <ip>` | `WINDOWSMCP_BIND` | `0.0.0.0` | Listen address; `127.0.0.1` = this machine only |
| `--cert-thumbprint <hex>` | `WINDOWSMCP_CERT_THUMBPRINT` | — | Certificate in `LocalMachine\My` or `CurrentUser\My`; makes the port **HTTPS only** |
| `--api-key <key>` | `WINDOWSMCP_API_KEY` | — | Bearer token (≥ 16 printable ASCII chars). **Required** unless `--bind` is loopback |
| `--screenshot-scale <0.1-1.0>` | `WINDOWSMCP_SCREENSHOT_SCALE` | `1.0` | Multiplies every `screenshot` call's own `scale`; also applies to **stdio** |
| `--max-tree-elements <n>` | `WINDOWSMCP_MAX_TREE_ELEMENTS` | `500` | Element budget for `snapshot`/`get_state`, and for `scrape(source:"dom")`'s page walk, when a call names none; also applies to **stdio** |
| `--flash <on\|off>` | `WINDOWSMCP_FLASH` | `on` | Orange glow around the captured area for ~3.5 s after every `screenshot` — the signal to a person at the machine; also applies to **stdio** |
| `--profile-snapshot <on\|off>` | `WINDOWSMCP_PROFILE_SNAPSHOT` | `off` | Per-stage timings on `snapshot`/`screenshot` results, also logged to stderr; also applies to **stdio** |
| `--screenshot-backend <auto\|gdi\|wgc>` | `WINDOWSMCP_SCREENSHOT_BACKEND` | `auto` | Which backend reads the screen when a `screenshot` call says `auto`: `wgc` = Windows.Graphics.Capture, `gdi` = the classic screen copy; also applies to **stdio** |
| `--control-indicator <on\|off>` | `WINDOWSMCP_CONTROL_INDICATOR` | `on` | Pointer ring and takeover banner while a tool drives the mouse or keyboard (see [When the AI drives the mouse](#when-the-ai-drives-the-mouse)); also applies to **stdio** |
| `--control-hotkey <combo>` | `WINDOWSMCP_CONTROL_HOTKEY` | `ctrl+alt+shift+backspace` | The combination a person presses to take over; ctrl, alt or win must be written out (shift alone is refused) plus one key; also applies to **stdio** |
| `--tools <a,b,...>` | `WINDOWSMCP_TOOLS` | — (every tool) | Serve only these tools, plus any `--toolset` members (see [Serve a subset of tools](#serve-a-subset-of-tools)); also applies to **stdio** |
| `--toolset <set,...>` | `WINDOWSMCP_TOOLSET` | — | Serve these named sets: `ui`, `files`, `admin`, `forensics`; also applies to **stdio** |
| `--exclude-tools <x,y,...>` | `WINDOWSMCP_EXCLUDE_TOOLS` | — | Never serve these tools; also applies to **stdio** |

`WindowsMcp.exe --help` prints the same options (it lists `--screenshot-scale`,
`--max-tree-elements`, `--flash`, `--profile-snapshot` and `--screenshot-backend` under a
"Capture options (both transports)" heading, `--control-indicator` and `--control-hotkey`
under "Control indicator (both transports)", and `--tools`, `--toolset` and `--exclude-tools`
under "Tool filter (both transports)", since none of them is HTTP-only). No arguments =
stdio, unchanged.

One tool behaves differently on this transport: `scrape(summarize: true)` asks *your* client's
model through MCP sampling, which needs a session for the answer to come back on, and the
Streamable HTTP transport is stateless by design (a fresh server per request). Over HTTP the
client is never asked — `scrape` returns the page text with a `Note` naming the transport. Run
the server over stdio when you want the summary.

**Security model.** Every tool — `powershell`, `file_write`, `registry_set`,
`process kill`, … — is reachable on that port (unless a [tool filter](#serve-a-subset-of-tools)
leaves it out, which is by name, not by capability). So the server refuses to start on a
non-loopback address without an API key, and warns when it serves plain HTTP
off-loopback (the key and all tool traffic would cross the network in the clear).
Use HTTPS, and put the port behind a VPN or a firewall rule scoped to your client's
IP. The bearer check is constant-time; there is no rate limiting, so keep the key long.

**Logs.** Both transports log to stderr. Over HTTP each entry starts with the local time, to
the millisecond, and its UTC offset — `2026-10-20 13:06:34.223 -04:00 info: …` (time separator
and calendar follow the machine's culture); over stdio the MCP host stamps the lines it
captures, so the server adds none. The plain-HTTP warning above is one of these entries
(`warn:`); a `Logging:LogLevel` filter that would hide it only turns it back into a raw
`Windows-mcp: WARNING: …` line. Standard `Logging:Console` configuration wins over the defaults
where set: `$env:Logging__Console__FormatterName = "json"` (which has no timestamp unless you
also set `Logging__Console__FormatterOptions__TimestampFormat`), or
`Logging__Console__FormatterOptions__UseUtcTimestamp`. Over HTTP the deprecated flat
`Logging:Console:Format`, `TimestampFormat`, `IncludeScopes`, `DisableColors` and
`UseUtcTimestamp` settings are ignored; use `FormatterName` and `FormatterOptions:*`.

**Setup on the remote machine**

1. **Certificate** (for HTTPS). A self-signed one is fine for a private box — create
   it in the *current user* store so its private key is readable without elevation:
   ```powershell
   $cert = New-SelfSignedCertificate -DnsName "<remote-host-name>" -CertStoreLocation Cert:\CurrentUser\My
   $cert.Thumbprint                                            # → --cert-thumbprint
   Export-Certificate -Cert $cert -FilePath windows-mcp.cer    # public part, for the client
   certutil -encode windows-mcp.cer windows-mcp.pem            # Node wants PEM
   ```
   A `LocalMachine\My` certificate made from an elevated prompt has a key ACL of
   SYSTEM + Administrators; the server's startup error says so if it can't open the key.
2. **Firewall**:
   `New-NetFirewallRule -DisplayName "Windows-mcp" -Direction Inbound -Protocol TCP -LocalPort 8765 -Action Allow`
   (add `-RemoteAddress <client-ip>` to scope it).
3. **Session**. The input, screenshot, window and UI-automation tools need the
   **interactive desktop**, so run the exe inside the logged-in RDP session — not as a
   service or a Session-0 scheduled task. Disconnecting RDP keeps the session alive but
   can leave it without a rendered desktop (black screenshots, failed input): stay
   connected, or hand the session to the physical console first with
   `tscon $env:SESSIONNAME /dest:console` (elevated).

**Client (Claude Code on your machine)**

```powershell
$env:NODE_EXTRA_CA_CERTS = "C:\path\to\windows-mcp.pem"   # trust the self-signed cert
claude mcp add --transport http windows-mcp-remote https://<remote-host-name>:8765/mcp `
    --header "Authorization: Bearer <the api key>"
```

or in `.mcp.json`:

```json
{
  "mcpServers": {
    "windows-mcp-remote": {
      "type": "http",
      "url": "https://<remote-host-name>:8765/mcp",
      "headers": { "Authorization": "Bearer <the api key>" }
    }
  }
}
```

The host name in the URL must match the certificate's `-DnsName`.

## Serve a subset of tools

By default all 71 tools are served. On either transport, `--tools`, `--toolset` and
`--exclude-tools` (or `WINDOWSMCP_TOOLS`, `WINDOWSMCP_TOOLSET`, `WINDOWSMCP_EXCLUDE_TOOLS`)
narrow that, which also saves every client the descriptions of the tools it will not use:

```powershell
WindowsMcp.exe --tools screenshot,ocr                       # a screenshot-only server
WindowsMcp.exe --toolset ui                                 # the 31 UI-automation tools
WindowsMcp.exe --toolset files,forensics --tools system_info
WindowsMcp.exe --exclude-tools powershell,start_process,launch,scheduled_task,service
```

- **Composition.** Served = (the `--toolset` members plus `--tools`, or every tool when neither
  is given) minus `--exclude-tools`. Lists are comma-separated; names are case-insensitive.
- **Sets** (`Hosting/Toolsets.cs`; a tool may be in several): `ui` (31 — input, UI Automation,
  windows, screen, clipboard, `file_dialog`, `notification`, `launch`, `audio`, `sequence`),
  `files` (9 — the `file_*` tools and `archive`), `admin` (23 — processes, `powershell`, `job`,
  system, services, scheduled tasks, registry, network, web, power, disk, drivers and logs) and
  `forensics` (17 — `startup_report`, `security_audit`, `defender_status`, signatures,
  certificates, integrity, USN, watch, logs, drivers, disk and the read-only file, process and
  registry tools). `ui` shares no tool with `forensics`.
- **Refusals stop startup** (exit code 2 with usage): an unknown tool or set name (the message
  lists the valid ones), an empty entry such as `a,,b`, or a filter that leaves no tool.
- **The command line owns the filter as a unit.** If any of the three flags is on the command
  line, all three `WINDOWSMCP_*` filter variables are ignored, so a user-level
  `WINDOWSMCP_TOOLSET` cannot widen `--tools screenshot`. Otherwise the three variables apply
  together.
- A filtered tool is **absent**: it is missing from the tool list, a call to it gets the SDK's
  unknown-tool error, and `sequence` refuses a step naming it before any step runs. When a filter
  is active, one stderr line says how many of the 71 tools are served and which options chose
  them.

**Filtering is by tool name, not by capability.** Excluding `powershell` does not stop
`start_process`, `launch`, `scheduled_task` or `service` from running programs, and the `ui`
set's `launch` plus `type`/`key` can open and drive a shell. Excluding `snapshot`/`screenshot`
leaves `wait_for`, `assert_element`, `ocr` and the action tools' `observe` argument able to read
the screen; excluding `click`/`type` leaves `interact_element`. A no-code-execution server must
exclude every one. The server instructions and a few tool descriptions describe the whole server
and may still name a tool the filter removed; the client's tool list is authoritative.

## When the AI drives the mouse

While a tool that moves the pointer, presses keys or changes focus is running (`click`, `drag`,
`hover`, `type`, `key`, `shortcut`, `scroll`, `multi_select`, `multi_edit`, `interact_element`,
`file_dialog`, `focus`, `switch_to_window`, `sequence`), a person at the machine sees a blue ring around the
pointer and a dark banner at the top of the pointer's monitor:

> AI is controlling mouse & keyboard · Ctrl+Alt+Shift+Backspace to take over

It stays up while any of those calls is running and fades 5 s after the last one ends. Pressing
the combination hides it at once, and the agent's next tool result — from any tool — ends with
one extra block, once:

> Note: the user pressed Ctrl+Alt+Shift+Backspace at 14:03:12 (4 s ago) and took over the mouse
> and keyboard; the screen may have changed since your last snapshot.

That is all a takeover does. **Nothing is ever refused, delayed or cancelled, and your own mouse
and keyboard are never blocked**: the indicator informs, it does not gate the agent the way
upstream's desktop-control layer does. The one exception is a `sequence` batch, which the server
itself steps through: a takeover stops it before its next step (the step in progress finishes). Moving the mouse is not a takeover; only the combination
is. The combination is registered only while the indicator is showing, so other applications
have it the rest of the time; if another application already holds it, the banner leaves the hint
out and the server logs a warning.

The ring and banner are click-through, never take focus, are not listed by `window` or
`snapshot`, and never appear in a `screenshot` or `ocr` capture (on Windows 10 before 2004 they
are hidden for the moment of each capture instead). The indicator is on by default under both
transports. Turn it off with `--control-indicator off` (`WINDOWSMCP_CONTROL_INDICATOR=off`), or
choose another combination with `--control-hotkey <combo>` (`WINDOWSMCP_CONTROL_HOTKEY`), such as
`ctrl+alt+f12`. Like the other desktop tools it needs the interactive session: run as a service
or a Session-0 task, there is no desktop to draw on and it does nothing.

## Companion skill

The plugin also ships a `windows` skill (`windows-mcp:windows`, `/windows`) —
a playbook that steers Claude toward these tools over raw PowerShell, with
composed workflows for common tasks and safety rails for destructive
operations. See [`skills/windows/SKILL.md`](skills/windows/SKILL.md).

Clients that never load the skill (Claude Desktop, an HTTP client, any other MCP host) still get
its core: the server's `initialize` result carries `instructions` on both transports — the loop
(snapshot → act by id → confirm → re-snapshot), the calls that retire snapshot ids, reading
`Truncated` and error text, stopping on a takeover note, and which changes are and are not
gated by `confirm` (`Hosting/ServerInstructions.cs`, under 2 000 characters).

## Tool reference

71 tools, grouped:

| Category | Tools |
|---|---|
| Input | `click`, `drag`, `hover`, `type`, `key`, `shortcut`, `scroll`, `wait`, `multi_select`, `multi_edit`, `clipboard`, `sequence` (up to 20 UI steps in one call) |
| Screen | `screenshot`, `ocr` |
| Window | `window`, `switch_to_window`, `launch`, `focus`, `multi_monitor` |
| UI Automation | `snapshot`, `get_state`, `find_element`, `get_element`, `get_text`, `assert_element`, `interact_element`, `get_table`, `wait_for` |
| Process / Shell | `process`, `process_inspect`, `start_process`, `powershell` (with `background: true` for jobs, `timeout_seconds` to bound one call), `job`, `service`, `scheduled_task`, `event_log` |
| File | `file_search` (by name, or inside files with `content`), `file_edit`, `file_manage`, `file_dialog`, `file_read`, `file_write`, `file_info`, `file_hash`, `file_streams`, `archive` |
| Disk | `disk_inspect`, `storage_health` |
| System | `system_info` (incl. `category: "session"`), `audio`, `notification`, `security_audit`, `reliability`, `driver_list`, `wmi_query`, `env`, `power_action` |
| Security | `verify_signature`, `defender_status`, `cert_store` |
| Startup | `startup_report` |
| Network | `network`, `firewall` |
| Registry | `registry_get`, `registry_set`, `registry_delete` |
| Web | `scrape` (a URL, or the page open in the browser), `http_request` |
| Monitoring | `integrity` (file-integrity tripwire), `fs_changes` (NTFS USN journal), `watch` (live directory watch) |

`click`, `type`, `scroll` and `drag` take a target the same way: `x` and `y` in virtual-desktop
pixels, or an `el_N` `element_id` from `snapshot`/`find_element` whose centre they aim at (an
off-screen element, or one with no bounds, is refused with the reason instead of clicking a
meaningless point — bring an off-screen one into view with `interact_element`
`scroll_into_view`). Giving both, or half a coordinate pair, is an error. `scroll` with no target
scrolls under the current cursor and `drag`'s origin defaults to it; each response says which of
`point`/`element`/`cursor` was used and where. `click(clicks: 0)` hovers,
`click(modifiers: "shift")` (or `ctrl`, `alt`, `ctrl+shift`) holds those keys around the click —
Shift-click for a range, Ctrl-click to add to a selection — and always releases them, `scroll(shift_wheel:
true)` holds Shift and uses the vertical wheel for `left`/`right`, and `drag(duration_ms, steps)`
presses, nudges past the system drag threshold, moves through interpolated points and releases —
which is what file managers, canvases and browser drag-and-drop need to see.
`type(text, element_id?, clear?, caret?, press_enter?)` does the whole field edit in one call:
click the target, `clear` (Ctrl+A, Backspace), place the caret (`start`/`end`), type, press
Enter. Newlines are typed as Enter and tabs as Tab, `pace_ms` (0–1000, default 5) apart; text of
200+ characters with no other control characters goes through the clipboard as one paste and the
previous clipboard text is put back (the result's `method` says `keys` or `paste`). The paste
borrows the clipboard only when it holds text or nothing: an image, a file list, rich text, text
another application marked as protected (a password manager's) or text that cannot be read is
left alone and the text is typed key by key instead, which is slower for long text. If anyone
copies something while the paste is in flight, that newer value is kept and not overwritten.
`clipboardRestored` is `true` or `false` after a paste and `null` when the clipboard was not
borrowed, and `clipboardNote` says why it was not borrowed or not put back. `key(key, repeat: 10)`
presses a key up to 100 times in one call (ten Down arrows), and `key(key, hold_ms: 2000)` holds a
non-modifier key down for up to 10 s and then releases it; the two cannot be combined. `hover`
dwells for at most 10 s (`duration_ms` 0–10000) and `scroll`'s `amount` is -100 to 100 notches.

**Clipboard privacy.** The text a long `type` puts on the clipboard for its paste, and the
previous text it puts back, carry the three Windows clipboard-history exclusion formats
(`ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory` = 0,
`CanUploadToCloudClipboard` = 0), so neither is added to clipboard history (Win+V), synced to the
cloud clipboard, or passed to clipboard monitors that honour the formats. Restoring your text this
way also means a restore does not add it to history a second time. The `clipboard` tool's `set`
does not add the markers.

**Cancellation.** Cancelling an input call stops it at the next keystroke, notch or pointer move,
and every key and mouse button it pressed is released. A drag that is cancelled before it reaches
its destination goes back to its origin and lets go there, so nothing is dropped on the way —
provided the window under the origin is still the one it started on. If another window is there
now (or that cannot be checked), the drag does not go back: it sends `esc`, which ends a
drag-and-drop whatever has the focus, and lets go where the pointer is; `esc` is also sent if the
move back fails. A drag cancelled before its first move is a click at the origin. A long `type` cancelled before its Ctrl+V sends no
paste; once Ctrl+V is out, the short settle and the clipboard's return always run.

**One actor at a time.** Every call that changes focus or the foreground or sends input (`click`,
`drag`, `hover`, `type`, `key`, `shortcut`, `scroll`, `multi_select`, `multi_edit`,
`interact_element`, `file_dialog`, `focus`, `switch_to_window`, `launch`, `start_process`,
`power_action`, the `window` actions that change a window, `clipboard` `set` and a whole
`sequence`) holds the desktop for its whole run, so another client's input or focus change waits
for it, in arrival order, on both transports. A call that waits more than 30 s fails with "the
desktop is busy with another call (…); nothing was performed". Argument errors come back at once,
without waiting. Read-only calls (`snapshot`, `screenshot`, `find_element`, `wait_for`, …) never
wait. Nothing holds the desktop *between* calls: a `focus` in one call does not protect a `type`
in the next, so put dependent steps in one `sequence`.

`click`, `type`, `key`, `shortcut`, `scroll`, `drag` and `interact_element` take
`observe: "none" | "foreground" | "window"` and `settle_ms` (0–5000, default 250). With
`none` (the default) the result is exactly as before. Otherwise the tool waits `settle_ms` after
the action, takes a snapshot, and appends it to the same text result after a blank line and a
one-line header, so the first line is still the action's own answer — one call instead of act,
`wait`, `snapshot`. The observation also lists the popups of the observed window's process (an
open menu, a dropdown, a tooltip), which `snapshot` does not, so clicking a menu returns its items.
`window` is the window the target element belongs to — an owned dialog is its own window — looked
up before the action; it needs an `element_id` (`drag`: the destination element, else the
origin), so `key`, `shortcut` and coordinate targets refuse it, and if the action closed that
window the foreground window is observed instead. The observation is a real snapshot: it
replaces the `el_N` ids of every earlier one. A snapshot that fails afterwards does not fail the
action — the result ends with a note saying the action was performed and must not be repeated. When a popup says something — a tooltip, a message box's question — the
observation ends with a `Popup text (not controls, no ids):` section of `<popup label>: <text>`
lines, so `click(clicks: 0, observe: "foreground")` on a control returns its tooltip.

When the user's desktop cannot be seen or driven — the workstation is locked, the session is
disconnected, a secure desktop (a UAC prompt, the sign-in or lock screen) has the input, or the
server has no interactive desktop — `snapshot`'s text starts with a `Warning: <reason>` line
(`SessionNote` in its JSON), because the rows below are empty or stale. When the snapshot could
not be taken at all (on a locked or secure desktop the cursor read is refused) it returns an
empty snapshot under that line (`Unavailable: true` in JSON) instead of the error; `wait_for`
`text_exists`/`focused_element` then ends at once with the note as `Detail`, and
`scrape(source: "dom")` is refused with it. The same line opens an observation's
snapshot and an annotated screenshot's element list. Other tools carry no warning.
`system_info(category: "session")` reports the server's own session without WMI: `{Elevated,
IntegrityLevel, UserName, SessionId, Interactive, ConnectState, Locked, InputDesktop,
InputDesktopAccess, InputDesktopError, InputAvailable, Note}`. `IntegrityLevel` decides whether elevated windows
can be driven (Windows drops a Medium server's input to a High window); a UAC prompt not on the
secure desktop, an elevated foreground window and a minimised remote-desktop client are not
detected. It only reports — nothing is elevated, unlocked or dismissed.

`multi_select(targets_json, ctrl?)` and `multi_edit(entries_json)` do a whole batch in one call.
`targets_json` is a JSON array of `{x, y}` points or `{element_id}` objects (a JSON string holding
that array is accepted too); `multi_edit`'s entries add `text` (required) plus optional `clear`
and `press_enter`, and each entry clicks its target then types through the same path as `type`.
Every target is resolved before any input is sent, so an off-screen element refuses the whole
batch with nothing done, and `multi_select` holds Ctrl from before the first click until after the
last and always releases it. Neither is atomic: they stop at the first failure and return
`failedIndex` and `error` alongside the per-entry `results` produced so far.

`sequence(steps_json, observe?, settle_ms?)` runs up to 20 UI steps in order in one call — a menu
path, a wizard page, File → Save As → a name → Enter. `steps_json` is a JSON array (or a JSON
string holding one) of `{"tool": name, "args": {...}}` steps; `tool` is one of `click`, `type`,
`key`, `shortcut`, `scroll`, `drag`, `interact_element`, `wait`, `wait_for`, `assert_element`,
`focus`, `switch_to_window` (exact, lower-case; nothing else can run in a sequence), and `args`
are that tool's own arguments under their own names, with its defaults. A step may not carry
`observe` or `settle_ms`: they belong to `sequence`. The whole array is validated before the first
step runs — an unknown tool or argument, a missing required argument, a wrong JSON type (no
coercion: `"5"` is not `5`) or a value the tool itself would refuse (`pace_ms: 5000`, an unknown
`direction`) is refused naming `steps_json[i]`, with nothing done. Steps then run through the
standalone tools' own code and stop at the first that throws (`stoppedBy: "error"`), a `wait_for`
that is not `Satisfied` (`"wait_for"`), an `assert_element` that is not `PASS`
(`"assert_element"`), or a `focus` / `switch_to_window` whose window did not become the
foreground (`"focus"` / `"switch_to_window"`, "activation failed"), so no later input lands in
the wrong window; the steps before it were performed, so the batch is not atomic. The batch holds
the desktop for its whole run (see "One actor at a time" above). If the person at the machine presses
the takeover hotkey, the remaining steps are not run (`stoppedBy: "takeover"`, `failedIndex:
null`) — the step in progress finishes first. The result is `{count, completed, results:[{index,
tool, ok, result | error}], failedIndex, error, stoppedBy}`. No snapshot is taken between steps,
so an `el_N` id only works for an element that survives the earlier steps — address later steps
by coordinates or keyboard, with `wait_for` between them — and a `wait_for` with `text_exists` or
`focused_element` takes a snapshot itself, which retires every earlier id. `observe: "foreground"`
appends one fresh snapshot after the batch ends, complete or stopped early; `observe: "window"`
is refused (a sequence has no single target element).

Name a window by `Title` — matched exact, then substring, then fuzzy (score ≥ 70), so
`switch_to_window("notepad")` finds `Untitled - Notepad` — or by the `Hwnd` from
`window(action:"list")`, which wins over a title. `switch_to_window`/`focus` return
`{Window, MatchStrategy, Score, Restored, Strategy, Success}`: a minimised window is restored
first, then the tool climbs a `SetForegroundWindow` → `AttachThreadInput` → ALT-nudge ladder and
re-reads the foreground window after each rung, so `Success` is observed rather than assumed. A
title that matches nothing is an error listing the open windows.

`screenshot` and `ocr` capture the primary display by default, or a `region` (`x,y,w,h` in
virtual-desktop pixels) or `display` (indices from `multi_monitor`). Instead they can take a
`window` title (matched as above), an `hwnd`, or an `element_id`, and capture that target's screen
rectangle; one kind of target per call, two kinds are refused. It is the rectangle the target
occupies, not its own surface, so whatever covers it is in the picture (`switch_to_window` first);
nothing is focused or restored, a minimised window or an element with no on-screen rectangle is
refused, a target on no monitor is refused as off-screen, and one partly off the virtual screen is
clipped. The result names the `target` used, adds `targetClipped: true` when clipping removed part
of it (a maximised window normally does: its frame overhangs the monitor), and `region` is always
the rect actually captured. `ocr(format: "json")` returns `{coordinateSpace, region, target?, textAngle?,
text, lines:[{text, x, y, width, height, words:[{text, x, y, width, height, centerX, centerY}]}]}`
with every rectangle in virtual-desktop pixels, so a word's `centerX`/`centerY` go straight to
`click` — text in a remote-desktop session, a game or a canvas, which has no UI tree, can be
clicked. For tilted text the engine reports words in its deskewed frame; they are rotated back by
`textAngle`, which appears only when non-zero; each rectangle is then the upright bounding box
around its tilted word or line, larger than the text and possibly reaching past `region`, while
`centerX`/`centerY` are still the words' centres. The default `format: "text"` returns the recognised text only, as before. `ocr` hides an
earlier capture's glow before it reads the screen.

`launch(app_name, wait_for_window?, timeout_ms?)` takes the name a person would say. A path, or
an executable name that exists, is started outright; anything else is resolved against an
in-process catalog of Start Menu shortcuts and packaged (Store/MSIX) apps — matched exact, then
by prefix, then fuzzy (score ≥ 70) — so `launch("calc")` opens Calculator and `launch("vs code")`
opens Visual Studio Code, with no PowerShell anywhere in the path. It then polls the window
inventory for up to `timeout_ms` (default 10 s) for a window of the launched process, or a new
window whose title matches, and returns `{MatchedName, Kind, Score, Strategy, Pid, Hwnd, Title,
WindowDetected}`. A wait that runs out is `WindowDetected: false` with the pid, not an error; a
name that matches nothing lists the five nearest apps with their scores, and an abbreviation
that fits two apps equally (`wt`: Windows Terminal, Windows Tools) is an error naming both,
with nothing launched.

`window(action: "move" | "resize" | "set_bounds", ...)` places a window: `move` needs `x`/`y`,
`resize` needs `width`/`height`, `set_bounds` all four. The target is a `title`/`hwnd` matched the
same way, or the foreground window when neither is given; a minimized or maximized window is
refused naming its state unless `restore_first: true`. The window is never raised or activated,
and the `After` bounds in `{Window, Before, After, MatchStrategy, Score, Restored}` are re-read
from the window rather than echoed back from the request.

`find_element(text?, kind?, scope?, window?, include_offscreen?, automation_id?, control_type?,
class_name?, within?, max_results?, offset?)` searches the foreground window (or `scope: "window"`
with a title, or the whole desktop) for elements whose name contains `text`. `automation_id`
(exact, case-sensitive) addresses an unnamed control such as an icon button directly, with `text`
left out; `control_type` (a UIA type name: `Button`, `Edit`, `TreeItem`, …) and `class_name`
(exact, any case) narrow further, and every match — like `get_element` and `get_state` — carries
the control's `AutomationId` and `ClassName` when it has them. `within: "el_N"` searches only the
descendants of an element you already hold, such as a dialog, instead of a scope. The result is a
page, `{Matches, Total, Offset, Truncated}`: `max_results` (1–100, default 20) matches from
`offset`, with `Truncated: true` when there are more; `TotalIsLowerBound: true` means the search
stopped counting once the page was full, so `Total` is a floor.

`wait(seconds)` pauses in-process (more than 0, at most 60) — use it between an action and the
next `snapshot` instead of a PowerShell sleep. `wait_for(text, …, condition?, use_dom?)` is the
conditional wait: `element_exists` (default), `element_enabled`, `focused_element`, `text_exists`
(the text anywhere in a snapshot of the scope, `use_dom: true` reading a browser page instead of
the window chrome) or `active_window` (the foreground window's title, exact → substring → fuzzy
70+); the aliases `element`, `enabled`, `focused`, `text` and `window` are accepted. The two
element conditions take `find_element`'s `automation_id`, `control_type`, `class_name` and
`within` too (with one of the first three, `text` may be empty); the others refuse them. It always
returns `{Satisfied, Condition, ElapsedMs, Attempts, Detail, Element?}` — a timeout is
`Satisfied: false` carrying the last `Detail`, not an error and not the string `"null"`.
`timeout_ms` is 0–120000 and `interval_ms` 0–5000.
`start_process(command, args_json?, cwd?, use_shell_execute?)` passes a JSON array of arguments
verbatim (no quoting) and returns `{pid, executable, args, cwd}`. `multi_monitor` reports each
monitor's `WorkArea`, `Orientation` (0/90/180/270), `EffectiveDpi` and `Scale` alongside its
bounds and primary flag.

`process(action: "list")` rows carry `CpuPercent` beside `Pid`, `Name`, `Path` and `MemoryMb` —
two `TotalProcessorTime` readings 250 ms apart, normalised across **all** cores, so a process
saturating one of eight reads `12.5`, as Task Manager shows. `sort_by`
(`memory` default | `cpu` | `name` | `pid`) and `limit` (`0` = all) order and cap that plain
list; both are refused with `includeLineage`, `groupByRoot` or `orphans`, which have their own
shapes and no CPU column. `process(action: "kill", …, graceful?, grace_ms?)` asks first: it posts
`WM_CLOSE` to every visible top-level window of the pid, waits up to `grace_ms` (default 3000,
max 60000) and only then forces the process, so an editor can show its save prompt. A process
with no window is forced at once and says so; `graceful` cannot be combined with `tree`, and
`includeLineage` cannot be combined with `groupByRoot`. `grace_ms` applies **per process** on a
name kill; a process that answers just as the clock runs out is reported
`exitedGracefully: true, forced: false`, and cancelling the request during the wait leaves the
process asked to close but not killed. Kills by
pid or name return `{killed:[{pid, name, graceful, exitedGracefully, forced, waitedMs}]}` (the
tree kill keeps its text count).

Every file tool takes **plain absolute** paths — `file_read`, `file_write`, `file_edit`, `file_manage`'s `src`
and `dst`, `file_search`'s `root`, `file_hash`, `file_info`, `file_streams` and `archive` refuse
a relative one naming the parameter, since the server's working directory is not the caller's,
and refuse the `\\?\` / `\\.\` device forms in every spelling, since they bypass the
normalisation the containment guards rely on. `file_read(path, max_bytes?, encoding?,
offset_lines?, limit_lines?)` returns plain text by default and a JSON window
`{path, totalLines, offset, returned, truncated, content}` when either window parameter is given
(`offset_lines` is 1-based, `limit_lines: 0` runs to the end) — the way to page a large log,
since `max_bytes` bounds the file, not the window. `file_write(…, append?, create_parents?)`
appends instead of replacing and creates a missing parent directory unless `create_parents:
false` refuses it. `file_manage(action, src, dst?, confirm?, overwrite?, recursive?, pattern?,
include_hidden?, max_entries?)`: `copy`/`move` refuse an existing destination unless
`overwrite: true`, which **replaces** it — the old destination is moved aside, the copy or move
runs, and only then is it removed; a failure or a cancel puts it back (best effort: if it cannot,
the error says so and names where the previous content is). A directory is copied as a tree
without descending into junctions or symlinks, a cross-volume move is a copy then a delete (links
are dropped, and the destination is complete before the source goes), a missing destination
parent is created, and a volume root, the same path, a destination inside the source or one that
contains it are refused before anything is touched — judged on the volume's own spelling of both
paths, so a `subst` letter or a junction cannot smuggle one inside the other. `delete` refuses a
non-empty directory unless `recursive: true`; deleting a junction removes the link only
(`removed link …`), and deleting what is not there answers `nothing at … to delete`. `list`
returns `{Entries:[{Path, Name, IsDirectory, Size, Modified, Hidden, IsLink}], Truncated,
MaxEntries}` — `pattern` is a case-insensitive name glob (a path separator in it is refused),
`recursive` descends but never into a junction or symlink, hidden or system entries are skipped
unless `include_hidden: true`, and the walk stops at `max_entries` (default 1000, range
1–100000) with `Truncated: true`.

`file_edit(path, old_string, new_string, replace_all?, encoding?, confirm)` changes part of an
existing text file without sending it: only the two strings cross the wire, which is what makes
a one-line config change on a remote host one small call. It needs `confirm: true`.
`old_string` must occur exactly once (copy it from `file_read`); zero matches, or several without
`replace_all: true`, is refused saying how many, with nothing written; an empty `new_string`
deletes. A `\n` in the strings matches a CRLF file's `\r\n` (never half of a pair) and is written
in the file's own convention. The file's encoding, byte-order mark and line endings are kept,
every byte outside the replaced text is left as it was, and the new content — in a temp file with
the target's access rules — is swapped in with `File.Replace` and a backup, which keeps the file's
ACL, attributes, creation time and alternate data streams where the file system supports it; if
the swap fails the original is left in place or put back, and a file removed meanwhile is not
recreated. `encoding` (`auto` = UTF-8, `utf-8`,
`utf-16`, `ascii`, `latin1`) only matters for a file with no BOM (`auto` refuses one containing
NULs: pass `utf-16`). Refused with nothing written: a missing file (`file_write` creates one), a
directory, a symlink or junction, a file with more than one hard link, a read-only file, a file
over 16 MiB or an edit that would make it larger than 16 MiB, bytes not valid in the encoding, a
`new_string` the encoding cannot hold, and a file that changed while it was being edited
(size, write time, file ID and SHA-256 of the content, checked again after each retry of a
sharing violation; a program that holds the file exclusively for longer than the 50 ms + 100 ms
retries gets "in use … nothing was written"). Edits of one file are serialized in the server
(whatever the case, and whatever spelling of its folder), and an edit through another case of the name (`a.TXT` for `A.txt`)
keeps the stored name. Another program's change is never overwritten: if one writes the file
between the check and the swap, its content is put back, your edit is saved beside it as
`~wmcp-<16 hex>.edit`, and the error names both (re-read and re-apply). A displaced original the
server cannot read (held without read sharing, denied by its ACL, byte-range locked) is judged by
its file ID (on NTFS and ReFS only), size and write time instead: unchanged, it is kept; changed,
it is that conflict. One the server cannot even open is kept and named unless the open says it is
gone or being deleted (an ACL denial, a dropped share or a device not ready keeps it). The
reply is `{path, replacements, firstLine, encoding, bom, lineEndings, bytesBefore, bytesAfter}`,
plus `retainedBackup` and `note` when another program still had the previous version open: that
backup is kept, because anything the program writes to it now goes there.

`file_search(root, pattern?, min_size?, modified_since?, find_duplicates?, content?,
max_matches?, context_lines?, max_results?)` searches by name, size and date, or — with `content`, a .NET
regex matched per line (`(?i)` for case-insensitive) — inside the files those filters choose,
instead of `powershell`'s `Select-String`. `modified_since` is ISO 8601 / RFC 3339 only
(`yyyy-MM-dd[(T|t| )HH:mm[:ss[(.|,)f]]][Z|z|±HH[[:]mm]]`; `T24:00` is 00:00 the next day, a date
with an offset is midnight at that offset, and US-style forms such as `12/01/2026` are refused) and
inclusive; without an offset it is this host's local time: a date alone (or `T24:00`) is the start
of that day, which where midnight is skipped at the spring-forward change (Chile, Cuba) is the end
of the gap; an explicit local time in the gap is refused, and one in the fall-back hour means the
earlier instant. Without `content` the reply (0.8.0; it was a bare
array) is `{hits:[{Path, Size, Modified}], truncated, maxResults, skipped:{inaccessible, links,
cloudOnly}, incomplete?}`: `max_results` (1–10,000, default 1,000) caps the hits. A folder that
cannot be listed is skipped and counted, junctions, directory symlinks and file symlinks are not
followed (`links`), and cloud-only files are counted, never downloaded; a root, or a folder named
in the pattern (`sub\*.txt`), that cannot be opened is refused, as is a rooted pattern or one with
a `:`. `find_duplicates` hashes with SHA-256 and returns whole groups; `incomplete` says which
bound stopped it — `maxResults`, `candidateBudget` (250,000 files) or `hashBudget` (4 GiB). The content reply is `{matches:[{path, line, text,
before?, after?}], filesSearched, filesSkipped, truncated, maxMatches}`: `max_matches` (1–1000,
default 100) stops the search with `truncated: true`, `context_lines` (0–5) adds the lines
around each match, lines are clipped at 400 characters, and the search also stops with
`truncated: true` once the returned lines total 60,000 characters. Hidden and system files are
read. Binary files, files over 16 MiB, files that cannot be opened, file symlinks and cloud-only
files (never downloaded) are skipped and counted; unreadable folders are passed over and
junctions are not entered (other folders, OneDrive's included, are); with `content`, `pattern`
is a file-name glob and a folder in it is refused. A pattern that takes over 2 s on one line stops the search with an
error. `content` cannot be combined with `find_duplicates`.

`disk_inspect`'s `usage`, `file_types` and `stale` modes stream the same walk with no search cap:
cloud-only files, links (junctions, directory and file symlinks) and folders that cannot be listed
are left out of the totals, and a root that cannot be opened is refused. `stale` returns the 1,000
oldest files, oldest first, files with the same write time ordered by path (repeatable).

`registry_get(hive, path)` without `value_name` returns the whole key —
`{Path, Values: [{Path, Name, Data, Kind}], SubKeys: [...]}`, an empty path listing the hive
root — instead of the value names joined with commas; with a `value_name` it is unchanged.
`registry_delete(hive, path, value_name?, recursive?, confirm)` removes that one value, or the
key itself when no `value_name` is given: a key with sub-keys also needs `recursive: true`, the
hive root and the profile/OS roots (`Software`, `Software\Microsoft`, `System`,
`SYSTEM\CurrentControlSet`, `Environment`, …) are refused outright, and deleting what is not
there is `existed: false` rather than an error. It returns
`{hive, path, valueName?, deleted, existed, subKeysRemoved?}`.

`notification(title, message, app_id?)` shows the toast in-process through WinRT — no PowerShell
— under an AppUserModelId. The default `Windows-MCP` is registered under
`HKCU\Software\Classes\AppUserModelId` by the server on first use; a packaged app's AUMID (the
`Package_hash!App` form) shows the toast under that app, and any other id must already be
registered or Windows drops the toast. Returns `{shown, appId, registered, note?}`, where a
dropped toast is `shown: false` with the reason in `note`.

`powershell(command, background?, timeout_seconds?)` passes the script whole. `timeout_seconds`
(1–900) bounds one call: on expiry the child tree is killed and the result comes back with
`TimedOut: true`, `ExitCode: -1` and whatever stdout the script wrote before it hung, rather than
an error. `0` (the default) leaves the 15-minute execution backstop as the only clock, and the
parameter cannot be combined with `background: true` — a job runs until it finishes or
`job(cancel)` stops it. Each foreground stream is capped at 1 000 000 characters with the most
recent tail kept, as a job's output already was; `StdoutTrimmedChars`/`StderrTrimmedChars` say how
much was dropped.

Every `powershell` call and background job runs in its own Win32 job object, so a timeout,
`job(cancel)`, server shutdown or the server's own death — even a hard kill — ends every process
the script started that is still attached, including one whose parent has already exited. A
script's explicit `CREATE_BREAKAWAY_FROM_JOB` still leaves the job. A normal exit never kills
anything: processes the script left running (an MSBuild node, a dev server) are detached and
counted in `ChildrenLeftRunning`, and output waits at most 2 s after the script exits —
`OutputIncomplete: true` means one of them still held stdout or stderr open. When the job object
is unavailable the call falls back to the old tree kill and says `ProcessOwnership: "treeKill"`
(the count is then not taken). Each result carries a `CallId` (`ps-<n>`) that matches one
`WindowsMcp.Timing` record on stderr (`queueMs`, `execMs`, `drainMs`, `cleanupMs`, `outcome`;
never the command). At most 8 jobs run at once, counting jobs still starting; a call or job start
during shutdown is refused with `The server is shutting down; …`.

`scrape(url?, query?, source?, summarize?, max_chars?, window?)` returns
`{Source, Url, Title, Chars, Truncated, Content, Summarized, Model, Note, DownloadTruncated,
BytesRead}`. `source: "http"` (the default) fetches `url` and converts the HTML to markdown,
reporting the URL it ended up at after any redirect; it reads at most 8 MiB of HTML, and
`DownloadTruncated` says a larger page was cut there (`BytesRead` is how much was read);
`source: "dom"` reads the page already open in a Chromium browser (Edge,
Chrome, Brave, Opera, Vivaldi — not Firefox, which exposes no page to UI Automation): the window
named by `window`, else the frontmost one, ending with a scroll hint saying whether there is more
of the page above or below. `Chars` is the size before `max_chars` (default 100 000, max
1 000 000) cut the text, and `Truncated` covers both that cut and a page walk the element budget
stopped early — `Note` then names `--max-tree-elements`. `summarize: true` hands the text to
*your* client's model through MCP sampling, with `query` as the question to answer from it, and
falls back to the plain text with a `Note` whenever the client cannot or will not answer.

`http_request(url, method?, headers_json?, body?, max_bytes?)` reads the response body up to
`max_bytes` (default 4 MiB, 1 KiB–64 MiB) and returns `{Status, Headers, Body, BodyTruncated,
BytesRead}`; `BodyTruncated` says the body was longer and was cut there. Both web tools decode the
body by its `charset`, then a byte-order mark, then UTF-8, and a body that ends before its
`Content-Length` is an error, not a short answer.

`watch(mode, path?, filter?, subdirs?, id?, max?)` buffers a directory's events between `poll`s.
At most 32 sessions are open at once (a failed one counts until it is stopped), and `poll` of an
unknown or stopped id is an error listing the open ids. Besides `created`/`changed`/`deleted`/
`renamed` (with `OldPath`), `poll` can return `overflow` (the watcher missed events; it keeps
running), one leading `dropped` with a `Count` (the ring dropped events since the last poll) and
`error` (the watcher failed, for example because the directory was deleted, renamed or moved;
every later poll repeats it). After `overflow` or `dropped`, rescan the directory; after `error`,
stop the session. `list` shows each session's `Status` (`ok`, `degraded`, `failed`), `Buffered`,
`Dropped`, `Overflows` and `LastError`.

Every tool also carries MCP annotations — a title plus `readOnlyHint`, `destructiveHint`,
`idempotentHint` and `openWorldHint` — so a client can auto-approve reads and confirm the
destructive ones without a per-tool allowlist.

## Safety rails

Destructive tools require `confirm: true` as an argument and throw
`ArgumentException` otherwise:

- `file_write`, `file_edit`, `file_manage(action="delete")`
- `process(action="kill")`, `service(action="stop"|"restart")`,
  `scheduled_task(action="delete")`
- `registry_set`, `registry_delete`
- `power_action`
- `firewall(action="add"|"remove")`
- `env(action="set")`

Not every tool annotated destructive has the gate: `powershell`, `archive` (zip and unzip
overwrite what is at `dst`), `file_manage` copy/move with `overwrite: true`, `scheduled_task`
create and run, `service` start, `job` cancel, `window` close and `http_request` run without
`confirm`, and the server instructions tell every client so.

Beyond the confirm gate, the destructive file actions ask for the specific permission they need:
a copy or a move over an existing destination needs `overwrite: true`, and deleting a non-empty
directory needs `recursive: true`. Neither used to be asked for — both defaults now refuse rather
than destroy data the caller did not name. What they *do* ask for, they check before they touch
anything: a missing or locked source, a volume or share root at either end, and a destination
that is the source, inside it or containing it are all refused before the first byte moves. With
`overwrite: true` the existing destination is set aside rather than deleted, so a failure or a
cancel mid-copy puts it back; a junction or symlink is never descended into, never recreated
across volumes, and `delete` of one removes the link and leaves its target alone.

A refusal reaches you as its own sentence. The server surfaces the message of a deliberate answer
— a refused parameter combination, a guard abort, a key or window that is not there, and the file
system's own "not found" / "access denied" / "in use" / "path too long" with the path in it, and
what the target itself refused: a UI pattern a control lacks, a disabled control (refused before
anything is touched), an element whose window closed, a command that does not exist, a power
action Windows declined, a registry key the server may not open (named with its hive) —
instead of the SDK's generic `An error occurred invoking '<tool>'.`, capped at 2 000 characters.
Unexpected faults (a null reference, an unrecognised COM or Win32 failure) stay masked.

`env(get|list)` redacts values for variables whose name contains
`KEY/TOKEN/SECRET/PASSWORD/AUTH/CREDENTIAL/PRIVATE/PAT` (case-insensitive).
Pass `include_secrets: true` to opt out.

`scrape` and `http_request` fetch **http and https only** — any other scheme (`ftp:`, `file:`,
`data:`, `ws:`, `javascript:`) is refused by name before anything is resolved — and they reject
private IP ranges (RFC1918, link-local, loopback, IPv6 `fc00::/7` + `fe80::/10`) including via
DNS rebinding: public URLs only by default. The check runs again on every redirect hop before it
is requested, so a public page cannot redirect the fetch onto a private address; at most 10
redirects are followed. A redirect from https down to http, or to another scheme, is refused by
`scrape` and returned unfollowed (the 3xx and its `Location`) by `http_request`, which also never
re-sends `Authorization`/`Proxy-Authorization` on a redirect or a `Cookie` to another origin.
One 100 s budget covers a whole fetch, every hop and the body included, and the body itself is
read to a byte budget (8 MiB for `scrape`, `max_bytes` for `http_request`), never held whole.

## Performance notes

On first launch, the single-file binary extracts native dependencies
(SkiaSharp, etc.) to `%TEMP%\.net\WindowsMcp\<hash>\`, adding ~3-5 sec
startup. Subsequent launches are warm.

If you hit the 30s Claude Code startup timeout, add a Defender exclusion
for the `bundle/` folder.

## Development

```powershell
dotnet build                                       # incremental
dotnet test --filter "Category=Unit"               # fast loop (mocked, seconds)
dotnet test --filter "Category=Integration"        # exercises real Windows APIs
dotnet test --filter "Category=UIAutomation"       # needs an interactive desktop (Notepad fixture, real input injection)
dotnet test                                        # full suite
```

Architecture docs live in [`docs/architecture/`](docs/architecture/) (OVERVIEW,
ARCHITECTURE, COMPONENTS, DATAFLOW). The feature backlog against the upstream
Python server is [`docs/upstream-parity-checklist.md`](docs/upstream-parity-checklist.md).

## License

MIT — see [LICENSE](LICENSE).
