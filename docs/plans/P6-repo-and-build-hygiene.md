# P6 · Repo and build hygiene

Covers **WMCP-11** (floating package versions) and the open `todo.md` items that are about the repo
rather than the server:

- **H-1:** the Python-era `ruff` hook.
- **H-2:** plugin delivery from a fresh clone.
- **H-3:** the untested stdio host wiring.

It also covers one new finding:

- **H-4:** binaries tracked in `scripts/dist/`.

Conventions: [index](README.md). This plan goes first because it is small and makes every later
build reproducible.

## Files

- **Build:**
  - `src/WindowsMcp/WindowsMcp.csproj`
  - `tests/WindowsMcp.Tests/WindowsMcp.Tests.csproj`
  - `Directory.Build.props`
  - **new** `packages.lock.json` per project
- **Repo:**
  - `.claude/settings.json`
  - `scripts/dist/` (removal)
  - `.gitignore`
  - `.mcp.json`
  - `.claude-plugin/plugin.json`
  - `README.md`
- **Host:**
  - `src/WindowsMcp/Program.cs`
  - `src/WindowsMcp/Hosting/WindowsMcpHost.cs`
  - **new** `tests/WindowsMcp.Tests/Hosting/StdioHostTests.cs`
- **Tracker:** `todo.md`.

## Decisions (decided 2026-12-16)

Steve chose: untrack `scripts/dist/` (1), **document only** for plugin delivery (2, option c), and
remove the ruff hook (step 2). The options are kept below for the record.

1. **H-4, removing `scripts/dist/`.** `WindowsMcp.exe`, `aspnetcorev2_inprocess.dll` and
   `libSkiaSharp.dll` are tracked there. This contradicts the 2026-09-04 "no binaries in the repo"
   decision.
   - **Recommended:** `git rm --cached` them, add `scripts/dist/` to `.gitignore`, and keep the
     local files.
   - Steve confirms before the commit, since it deletes tracked files from history going forward.
     History itself is not rewritten.
2. **H-2, plugin delivery.** A fresh clone has no `bundle/WindowsMcp.exe`, so the plugin entry in
   `.mcp.json` cannot start. The options:
   - **(a) Release asset (recommended).** `scripts/build-release.ps1` also produces a zip.
     `gh release create vX.Y.Z bundle/WindowsMcp.exe` publishes the exe as a GitHub release asset.
     The README's install section says to download the asset into `bundle/` before installing the
     plugin. `.mcp.json` is unchanged.
   - **(b) Build on first run.** Point `.mcp.json` at a small `scripts/start.ps1` that runs
     `build-release.ps1` if `bundle/WindowsMcp.exe` is missing, then execs it. A clone needs the
     .NET 10 SDK, and the first `/mcp` connect takes about 3 minutes, which exceeds the 30 s
     connect timeout.
   - **(c) Document only.** Leave the plugin manifest as is and state that a clone must run
     `build-release.ps1` first. This is the status quo, written down.

   I recommend (a). (b) fails the 30 s timeout, and (c) leaves a broken default.

## Step 1 · Pin every package (WMCP-11)

**Change.**

1. Take the versions restore resolves today from `obj/project.assets.json` for each floating
   reference:
   - `H.InputSimulator`, `Microsoft.Windows.CsWin32`, `System.Drawing.Common`,
     `System.Management`, `System.ServiceProcess.ServiceController`, `TextCopy`;
   - `Moq` in the test project.
   Pin each to that exact version. Pinning to what already builds means the step changes no
   behaviour.
2. In `Directory.Build.props`, set `RestorePackagesWithLockFile=true` and commit the generated
   `packages.lock.json` files.
3. Document in `CLAUDE.md`'s Build section that `dotnet restore --locked-mode` is the
   reproducibility check, and that a package update is a deliberate PR that updates the pin and
   the lock file. That is how #54 already worked.
4. **Not adopted:** central package management. There are three projects, and only two have
   packages, so it adds a file without removing any duplication.

**Tests.** No new test code. The proof is the build itself.

**Step check:**
1. Delete the `bin` and `obj` folders under `src\*` and `tests\*`. Nothing else: `CLAUDE.md`
   allows `Remove-Item -Recurse` only on bin/obj, and `git clean -x` would also remove untracked
   work.
2. `dotnet restore --locked-mode`, which must succeed.
3. Run the **build**.
4. Run the **plan** filter `FullyQualifiedName~ServerInfo|FullyQualifiedName~ToolInventory|FullyQualifiedName~Toolsets`
   as a smoke test that the server assembles.

## Step 2 · Drop the ruff hook (H-1)

**Today.** `.claude/settings.json` has a `PostToolUse` hook that runs `python -m ruff` on every
Edit and Write. There is no Python in the repo, so each edit spawns a Python process that does
nothing.

**Change.**
- Delete that hook entry.
- A `PostToolUse` hook in the user's global settings already runs `dotnet format whitespace` on
  edited `.cs` files (per the global `CLAUDE.md`), so no replacement is needed in the project.
- The `PreToolUse` sensitive-file guard stays. Its `pypi_key` pattern is harmless, but trim it to
  `token|\.env` in the same edit.
- This is a settings change made because the plan says so and Steve approved the plan, not because
  a tool or review asked. Steve confirms the exact diff in the PR.

**Step check:** edit a `.cs` file in a session and confirm no `python` process is spawned:
`Get-CimInstance Win32_Process -Filter "Name='python.exe'"` is empty right after the edit.

## Step 3 · Stop tracking `scripts/dist/` (H-4)

**Change.**
- `git rm -r --cached scripts/dist` and add `scripts/dist/` to `.gitignore`.
- `grep -r "scripts/dist"` over the repo finds any reference, such as an e2e script or README
  line. Point each at `bundle/` instead.

**Step check:**
- `git ls-files scripts/dist` is empty.
- `git check-ignore scripts/dist/WindowsMcp.exe` matches.
- The e2e harness still runs: `node scripts/e2e/mcp-stdio.mjs --exe bundle/WindowsMcp.exe --list`.

## Step 4 · Plugin delivery (H-2): document the build step

Decided: option (c). Nothing is published and `.mcp.json` is unchanged.

- The README's "Register with Claude Code" section gets a "From a clone" subsection:
  1. Install the .NET 10 SDK.
  2. Run `.\scripts\build-release.ps1`, which creates `bundle/WindowsMcp.exe`.
  3. Then install the plugin, or register the exe directly.
- It states plainly that the plugin entry shows as disconnected until the exe is built.
- The `CLAUDE.md` overview's pointer to `todo.md` for plugin delivery becomes a pointer to that
  README subsection. Steve approves the `CLAUDE.md` change in the PR, as for any `CLAUDE.md` edit.

**Step check:**
1. In a fresh clone in a temp folder, follow the README subsection word for word.
2. `node scripts/e2e/mcp-stdio.mjs --exe bundle/WindowsMcp.exe --list` returns 71 tools.

## Step 5 · Test the stdio host wiring (H-3)

**Today.** `Program.RunStdioAsync` calls `AddWindowsMcp(options)` with no test. A regression to
`ServerOptions.Stdio` defaults would keep the suite green while `--screenshot-scale`, `--toolset`
and similar silently stopped working under stdio. The todo item records this.

**Change.** Extract `WindowsMcpHost.BuildStdioHost(ServerOptions, Action<IServiceCollection>? configure = null)`,
mirroring `BuildHttpApp`. `Program` calls it.

| Test row | Level | Name |
|---|---|---|
| `BuildStdioHost` with `--screenshot-scale 0.5` resolves `ScreenshotOptions.Scale == 0.5` | Unit (host built, not run) | `StdioHostTests.Options_reach_the_services` |
| `BuildStdioHost` with `--toolset ui --exclude-tools launch` exposes the same tool list as the HTTP host built with the same options | Unit | `StdioHostTests.Tool_filter_matches_the_http_host` |
| The real exe over stdio with `--toolset files` lists only the file tools (harness `--list`) | Integration (spawns `bundle/WindowsMcp.exe`, skipped when absent) | `StdioHostTests.Real_exe_honours_the_toolset` |

**Step test:** `FullyQualifiedName~StdioHost|FullyQualifiedName~HttpTransport`

## Step 6 · `todo.md` points at the plans

**Change.**
- `todo.md` gets a short "Plans" section linking `docs/plans/README.md`.
- The items this plan closes are removed, and their resolution is recorded in `CHANGELOG.md`.
- The items the other plans own (the e2e sweep and the two `startup_report` candidates) become
  one-line pointers to P8 and P7.

## Compatibility

No runtime behaviour changes. Pinned versions equal what restore resolves today.

## Plan verification (once, at the end)

1. Clean restore in locked mode, then the **build** (step 1).
2. **headless**, once.
3. **live:** `node scripts/e2e/mcp-stdio.mjs --exe bundle/WindowsMcp.exe --list` (71 tools) and
   `--call system_info '{"category":"os"}'` against a fresh `build-release.ps1` output.
4. `review-agent`. Most of this diff is config, so the review focuses on the host seam and that the
   pins equal the resolved versions. Then `docs-agent`, then the PR. Version 0.7.4.
