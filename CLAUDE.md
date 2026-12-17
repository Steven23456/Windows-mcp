# CLAUDE.md

Guidance for Claude Code when working in this repository.

## Overview

Windows-mcp is a **C# / .NET 10** Model Context Protocol (MCP) server for Windows desktop
automation and system inspection. It exposes 71 tools over MCP — **stdio** by default, or
**Streamable HTTP/HTTPS** with `--transport http` for clients on other machines (README: "Run
over HTTP/HTTPS") — covering UI automation, input, screen/OCR, windows, files, disk,
processes/shell, services, scheduled tasks, registry, network, web, system, and a
HiJackThis-style startup report.

## Architecture (4 layers)

```
MCP protocol  →  Tool classes  →  Service abstractions  →  Service implementations
(stdio/HTTP)     Tools/*.cs        WindowsMcp.Abstractions   Services/*.cs
```

- **`src/WindowsMcp/`** — the server exe. `Program.cs` parses `Hosting/ServerOptions` and starts
  the MCP server over stdio (default) or HTTP. `Hosting/WindowsMcpHost.cs` registers every
  service as a singleton and holds the MCP wiring both transports share (`AddWindowsMcp`) plus
  the two host factories, `BuildStdioHost` (generic host, no args) and the Kestrel `BuildHttpApp`; `Hosting/CertificateLocator.cs` resolves
  `--cert-thumbprint`; `Hosting/ToolCatalog.cs` (every tool's wire name) and `Hosting/Toolsets.cs`
  (E-10's named sets) back the S-1 tool filter, which `AddWindowsMcp` applies by trimming
  `McpServerOptions.ToolCollection` in a `PostConfigure`; `Hosting/EnvironmentRepair.cs` runs first in `Main` and repairs a
  host-stripped environment (`PATHEXT`, `ProgramData`, a missing `Path` — or, since C-6, one
  set without a `System32` entry, which gets the registry's machine then user `Path` appended by
  the pure `Hosting/PathMerge.cs`, never reordered or trimmed) before anything spawns a child. `Tools/*.cs` are the tool surface; `Services/*.cs` are the implementations.
- **`src/WindowsMcp.Abstractions/`** — `IXxxService` interfaces (one per file) and DTO records
  under `Models/`. Tools and services depend on these interfaces (testability).
- **`tests/WindowsMcp.Tests/`** — xUnit + Moq + FluentAssertions.
- Tools are **source-generated/discovered** via `.WithToolsFromAssembly()` — you do **not**
  register tool classes manually, only the services they inject.
- Detailed, current design docs live in `docs/architecture/` (ARCHITECTURE / OVERVIEW /
  COMPONENTS / DATAFLOW). The feature backlog against the upstream Python server is
  `docs/upstream-parity-checklist.md`; design notes for items taken from it go in `docs/design/`.

## Build / run / test

```powershell
dotnet build                      # debug build (first build ~3 min cold; incremental ~30s)
dotnet test                       # full suite
dotnet test --filter "Category!=UIAutomation"   # headless-safe subset

# Reproducibility check (WMCP-11): every package is pinned and each project has a committed
# packages.lock.json. A package update is a deliberate PR that moves the pin AND the lock file.
# Directory.Build.props gives the src projects one lock shape (win-x64 + the single-file analyzer)
# for a plain build and the release publish alike; build-release.ps1 restores in locked mode too.
dotnet restore Windows-mcp.slnx --locked-mode

# Publish the single-file exe (end users need no .NET runtime) — ONE file, bundle/WindowsMcp.exe:
.\scripts\build-release.ps1
# = dotnet publish src/WindowsMcp -c Release -o bundle -r win-x64 --self-contained `
#     -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
#     -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:RestoreLockedMode=true
#   then deletes the stray libSkiaSharp.pdb. bundle/ is gitignored — never commit binaries.

# Serve over HTTP instead of stdio (remote clients; README "Run over HTTP/HTTPS"):
$env:WINDOWSMCP_API_KEY = "<16+ chars>"
bundle/WindowsMcp.exe --transport http --port 8765 [--bind <ip>] [--cert-thumbprint <sha1>]
bundle/WindowsMcp.exe --help

# Shrink every capture process-wide (both transports; 0.1-1.0, multiplies each call's own scale):
bundle/WindowsMcp.exe --screenshot-scale 0.5      # or $env:WINDOWSMCP_SCREENSHOT_SCALE = "0.5"

# Bound every UI walk process-wide (snapshot and get_state; a call's own max_elements wins):
bundle/WindowsMcp.exe --max-tree-elements 200     # or $env:WINDOWSMCP_MAX_TREE_ELEMENTS = "200"

# The post-capture glow and per-stage timings (both transports; on|off):
bundle/WindowsMcp.exe --flash off --profile-snapshot on   # or $env:WINDOWSMCP_FLASH / WINDOWSMCP_PROFILE_SNAPSHOT

# Which backend reads the screen when a screenshot call says auto (both transports):
bundle/WindowsMcp.exe --screenshot-backend wgc    # auto (default: wgc, else gdi) | gdi | wgc; or $env:WINDOWSMCP_SCREENSHOT_BACKEND

# Serve a subset of the tools (both transports; the command line owns all three as a unit):
bundle/WindowsMcp.exe --toolset ui --exclude-tools launch   # or $env:WINDOWSMCP_TOOLSET / WINDOWSMCP_TOOLS / WINDOWSMCP_EXCLUDE_TOOLS
```

- **`[Trait("Category","UIAutomation")]` tests need an interactive desktop** with the target
  app (Notepad fixture) in the **foreground**; they fail under headless/background runs and on
  Win11's modern Notepad (documented in `NotepadFixture.cs`). Exclude them when running headless.
  `ClipboardServiceTests` is similarly environment-flaky (TextCopy `OpenClipboard` access-denied
  when another app holds the clipboard) — a lone clipboard failure under `Category!=UIAutomation`
  is environmental, not a regression.
- Other tests are unit (`Category=Unit`, mocked) or read-only integration (`Category=Integration`).
  Anything that **injects input** (a click, typed text, a pointer move) is `UIAutomation` too, even
  without the Notepad fixture: it lands on whatever window has focus, so it must never run
  unattended.
- **`PowerShellServiceTests` are real-process integration tests** — each `RunAsync` spawns a full
  `powershell.exe` cold-start, which under Defender scanning on a loaded box is ~15–75 s *each*, so
  the serialized-calls test can take many minutes. That slowness is environmental (excluding system
  PowerShell from Defender would be a bad security trade), not a regression. The service's backstop
  starts **after** the serialization gate is acquired so it bounds execution, not queue-wait time
  (a queued caller must not burn its runaway-script budget waiting) — do not move it back.

### Testing a change against the LIVE MCP server (Claude Code)

The server Claude Code talks to is whatever its MCP registration points at — **never** the build
output by itself. Before trusting any live result, verify which image is running:

```powershell
Get-CimInstance Win32_Process -Filter "Name='WindowsMcp.exe'" | Select ProcessId, ExecutablePath, CreationDate
```

**Redeploy a rebuilt exe:**
1. `.\scripts\build-release.ps1` → `bundle/WindowsMcp.exe`. Keep `IncludeNativeLibrariesForSelfExtract`:
   without it `libSkiaSharp.dll` is left loose beside the exe and the exe alone is not portable.
2. Make sure the registration points at that exe: `claude mcp add --transport stdio Windows-mcp
   -- <repo>\bundle\WindowsMcp.exe`, or the `command` in the relevant `.mcp.json` (README
   "Register with Claude Code"). For a remote host, copy the exe over and restart it there
   (README "Run over HTTP/HTTPS").
3. Reconnect (`/mcp`) or start a new session — a running `WindowsMcp.exe` keeps serving the old
   image until its process exits. Instances from earlier sessions can accumulate; if the
   `ExecutablePath`/`CreationDate` above is not the build you just made, kill them and reconnect.
4. Bump `<Version>` in `Directory.Build.props` **and** `.claude-plugin/plugin.json` together
   (`ServerInfoTests` fails when they drift) and record the change in `CHANGELOG.md`.

The repo-root `.mcp.json` is the **plugin** manifest: it launches
`${CLAUDE_PLUGIN_ROOT}/bundle/WindowsMcp.exe`, which only resolves when the repo is installed as
a Claude Code plugin **and** a locally built `bundle/WindowsMcp.exe` exists. `bundle/` is
gitignored by decision (2026-09-04): **no binaries in the repo**, so a fresh clone has no bundle
and the plugin entry shows as disconnected — expected, not a bug. Register `bundle/WindowsMcp.exe`
directly (README "Register with Claude Code"). Plugin delivery from a clone is documented, not
automated (decision 10): README "From a clone" says to run `build-release.ps1` before installing.

## Test-first workflow (`test-agent`, `review-agent`)

Tests come **before** the implementation, and an adversarial review comes **after** it.
`.claude/agents/test-agent.md` is an Opus subagent that owns `tests/WindowsMcp.Tests`;
`.claude/agents/review-agent.md` is an Opus subagent that reads the finished diff cold and hunts
for the inputs the tests never named. Use both for every feature, fix, parity item, and refactor,
not just the large ones:

1. **RED — before writing any production code**, delegate to `test-agent` with the requirements
   (the user's ask, the `docs/design/<ID>-*.md` note, the parity-checklist item's "Tests." /
   "Done when." lines, the tool `[Description]` that must become true). It returns a
   requirement → test matrix, the failing tests, and the minimal `Abstractions` stubs
   (interface members, DTO records, `NotImplementedException` bodies) that keep the tree
   compiling. Read the matrix: it is the acceptance contract for the implementation.
2. **Implement** against those tests. Replace the stubs; do not edit the tests to fit the code.
   If a test is wrong, say why and send it back to `test-agent` rather than weakening it.
3. **GREEN — after the implementation**, delegate to `test-agent` again. It measures coverage of
   the changed files, closes every open row in the matrix, checks the tests bite (a deliberate
   one-line break must turn something red), and flags mocked-only paths that need an
   `Integration` sibling.
4. **REVIEW — after GREEN, before the PR**, delegate the diff (`git diff main...HEAD` plus the
   working tree) to `review-agent`. It enumerates, per changed behaviour, the inputs the
   specification never mentioned — existing state at the target, containment and aliasing in
   every direction, cancellation in every loop, refusals that must run before any mutation,
   partial failure, changed defaults, error types the client never sees — and reports concrete
   input → wrong outcome findings with their sibling cases. Every finding goes back to
   `test-agent` as a RED row, then through steps 2–3 again; **fix the family, not the reported
   case**. "Nothing found, every family examined" is a valid outcome and the normal one.
5. Then `docs-agent` for the doc surfaces, then commit and the PR.

The agents never write feature logic, never edit this file, and never commit. Skipping RED or
REVIEW is the exception, not the default, and needs a stated reason (a pure doc change, a rename
with no behaviour, a one-line typo). The review step exists because PR #25 went through three
external review rounds after a green suite: the tests proved the design note, not the code's
failure modes, and each fix was scoped to the reported symptom.

## Conventions (enforced)

`Directory.Build.props` sets `Nullable=enable`, `ImplicitUsings=enable`,
**`TreatWarningsAsErrors=true`**, `LangVersion=latest`, and `NoWarn=CA1416`. So:
- Warnings fail the build. Suppress an unavoidable obsolete/analyzer warning **narrowly** with
  `#pragma warning disable <ID>` + a comment naming the reason (see `AuthenticodeInspector.cs`
  for the `SYSLIB0057` precedent), or add to `NoWarn` only for a genuinely global case.
- DTOs are `record`s; services are `sealed`; tool methods are `async Task<string>` returning
  JSON (and/or text) — or `async Task<CallToolResult>` when the result carries non-text content,
  as `screenshot` does (a text metadata block plus an image block; three blocks with
  `annotate:true`, the element list in between) — and carry a
  `[McpServerTool(Title = …, ReadOnly = …, Destructive = …, Idempotent = …, OpenWorld = …),
  Description(...)]` attribute. All five annotation arguments are named explicitly, even at the
  SDK default (`ToolInventoryTests` fails otherwise); the classification table is
  `docs/design/C-7-tool-annotations.md`.

## Adding a tool

1. **Tests first:** hand the tool's requirements to `test-agent` (see "Test-first workflow"). It
   writes the failing `Tools/<X>ToolsTests.cs` / `Services/<X>ServiceTests.cs` and stubs the
   `IXxxService` members and DTO records the tests need.
2. Add a `sealed [McpServerToolType]` class in `Tools/`, constructor-inject the service
   interfaces, add `[McpServerTool(Title = "…", ReadOnly = …, Destructive = …, Idempotent = …,
   OpenWorld = …), Description("…")]` methods (all five arguments are required — see
   `docs/design/C-7-tool-annotations.md`).
3. Put the new tool in at least one set in `Hosting/Toolsets.cs`, and in the copy of the table in
   `tests/WindowsMcp.Tests/Hosting/ToolsetsTests.cs` (`DesignSets`) and
   `docs/design/S-1-E-10-tool-filtering.md` "Sets" — `ToolsetsTests` fails otherwise.
4. Put real logic behind an `IXxxService` in `Abstractions` + impl in `Services/` (keeps the
   tool thin and the logic unit-testable with Moq).
5. Register any **new** service singleton in `Hosting/WindowsMcpHost.AddWindowsMcp` (tools
   auto-register; both transports pick it up from there). A process-level option from
   `ServerOptions` crosses into the tool layer as a registered public options record (see
   `ScreenshotOptions`, `UiTreeOptions`, `TransportOptions`), never read from the environment
   inside a service.
6. `test-agent` again for the coverage close-out, `review-agent` on the diff, then `docs-agent`
   for `docs/architecture/*` counts and `CHANGELOG.md` under `## [Unreleased]`.

## Key technical notes (still true in C#)

- **MCP stdio:** stdout is JSON-RPC, logs go to **stderr only** (in HTTP mode too — one logging
  config, `WindowsMcpHost.ConfigureStderrLogging`). `Program.RunStdioAsync` forces
  `Console.OutputEncoding/InputEncoding = UTF8` **before** host startup — without it, Windows'
  cp1252 default buffers responses and they never flush. Do not remove that. HTTP mode sets them
  best-effort only (the setters throw with no attached console, e.g. Task Scheduler).
- **HTTP transport** (`--transport http`, opt-in): `ServerOptions.Parse` is the *only* reader of
  the command line (no `IConfiguration` binding; the web builder is created with **no args**);
  Kestrel endpoints are explicit `Listen()` calls so `ASPNETCORE_URLS` cannot add a listener;
  the transport is stateless; the bearer gate is an `app.Use` **before** `MapMcp` so it covers
  every path. Binding off-loopback without an API key is a startup **refusal**, not a warning —
  keep it that way. `HttpTransportTests` drives the real host in-process on an ephemeral port.
- **Caller-facing errors:** a *deliberate* refusal or lookup miss must throw one of
  `ArgumentException`, `InvalidOperationException`, `KeyNotFoundException`, `IOException` (incl.
  `FileNotFound`/`DirectoryNotFound`/`PathTooLong`), `UnauthorizedAccessException` or
  `TimeoutException` — `ToolErrors.IsCallerFacing`, checked by the call-tool filter in
  `WindowsMcpHost.AddWindowsMcp`, which returns `ToolErrors.MessageFor(ex)` (the message, capped
  at 2 000 characters). Anything else keeps the SDK's `"An error occurred invoking '<tool>'."`
  masking, so a refusal thrown as a bare `Exception` is invisible to the caller. Put the path,
  the name and the alternatives *in the message*; it is the answer.
- **COM vtable gaps:** when declaring COM interfaces, use `_VtblGap1_N()` to skip unused slots,
  or declare only the leading methods you call (an `InterfaceIsIUnknown` interface binds declared
  methods from vtable slot 3). Never stub later methods with guessed signatures — silent stack
  corruption. See `ShortcutResolver.cs` (IShellLink/IPersistFile), `VirtualDesktopService.cs`
  (IVirtualDesktopManager), `WgcCaptureBackend.cs` (IGraphicsCaptureItemInterop,
  IDirect3DDxgiInterfaceAccess) and `Win32AppActivator.cs` (IApplicationActivationManager) — the
  only COM interface declarations in `src/`.
- **Native interop** for the startup report: `AuthenticodeInspector` (WinVerifyTrust, catalog-
  aware), `LspEnumerator` (`WSCEnumProtocols`), `ShortcutResolver` (IShellLink). Catalog-aware
  trust matters — most Windows components are catalog-signed, not embedded-signed.
- **WinRT async in PowerShell** (PowerShellService): never call `GetResults()` directly; resolve
  via `AsTask().Wait(-1)`.
- **Process lifecycle (P1):** every `powershell` call and background job is an `OwnedProcess` in
  its own `ProcessJob` (Win32 job object, `KILL_ON_JOB_CLOSE | BREAKAWAY_OK`; the job-object APIs
  are in `NativeMethods.txt`). `OwnedProcess.Terminate(reason)` is the only kill path (timeout,
  backstop, caller cancel, `job cancel`, shutdown), and its state machine decides once against the
  script's own exit. A normal exit detaches what is left running **before** the 2 s `OutputPump`
  drain and never kills it (decision 1). Never read a child's stream without the drain bound, and
  never cancel a pump's read: after the drain gives up it discards to end of stream, so a leftover
  child cannot block on a full pipe. A failed job create/assign runs the call in tree-kill mode
  (`ProcessOwnership:"treeKill"`); it never fails the call.

## Windows Defender / cold-start

If `/mcp` times out at 30s on a fresh machine, add a Defender exclusion for the repo / exe path
(heavy first-touch scanning of the self-contained exe). Re-apply after an AV reset.
