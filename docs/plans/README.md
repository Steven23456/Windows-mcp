# Plans

These plans cover the open findings of Astra's reliability review (WMCP-01 to WMCP-12, see
[the review](../reviews/2026-12-16-astra-to-claude.md) and [the reply](../reviews/2026-12-16-claude-to-astra.md))
and the items still open in [`todo.md`](../../todo.md). Each plan is one workstream that ships as one
PR (or a short series), keeps the WMCP IDs for traceability, and ends with its own full verification.
P8 is the release-level validation that runs once, after the others.

Status: **revised after [Astra's plan review](../reviews/2026-12-16-astra-plan-review.md)**
([reply](../reviews/2026-12-16-claude-to-astra-plan-review.md)). P3, P5 and P6 are cleared to
implement; P1, P2, P4, P7 and P8 carry the requested revisions (P1-A/B, P2-A/B, P4-A, P7-A,
P8-A to D) and await Astra's re-review. P6, P1, P2, P3, P5, P7 and P4 are implemented (PRs
pending); P8 is not started (see Tracking).

## Plans and order

| Order | Plan | Covers | Size | Needs a decision first |
|---|---|---|---|---|
| 1 | [P6 Repo and build hygiene](P6-repo-and-build-hygiene.md) | WMCP-11, todo: ruff hook, plugin delivery, stdio host seam; tracked binaries in `scripts/dist/` | S | Plugin delivery route; removing `scripts/dist/` |
| 2 | [P1 Process lifecycle](P1-process-lifecycle.md) | WMCP-03, WMCP-01, WMCP-10 | L | Detach vs kill a child that outlives a normal exit |
| 3 | [P2 File search and edit](P2-file-search-and-edit.md) | WMCP-09, WMCP-05, WMCP-02 | M | `file_search` result shape; meaning of a timestamp with no offset |
| 4 | [P3 Web and watch limits](P3-web-and-watch-limits.md) | WMCP-07, WMCP-06, WMCP-12 | M | Default byte budgets; `poll` of an unknown id becomes an error |
| 5 | [P5 Service control](P5-service-control.md) | todo/PR #58 review: masked timeouts, half-done restart, status vs list, kernel drivers | M | Drivers as a new report section |
| 6 | [P4 Desktop input](P4-desktop-input.md) | WMCP-04, WMCP-08, desktop coordination (P4-A) | L | Desktop ownership across calls (decision 12) |
| 7 | [P7 Startup report](P7-startup-report.md) | todo: COM-handler tasks (resolved per principal, P7-A), summary severity tiers | M | Tier definitions; unverified handlers (decision 13) |
| 8 | [P8 Live validation and release](P8-live-validation.md) | todo: e2e sweep; review: multi-client validation | L | None |

Why this order:

- **P6 first.** Pinning packages makes every later build reproducible, and it is an afternoon's work.
- **P1 next.** WMCP-03 is the defect an ordinary session hits, and P1 changes the shared process
  plumbing that P5's service waits will copy.
- **P2.** WMCP-09 breaks ordinary searches and `disk_inspect`.
- **P3 and P5.** Both are self-contained.
- **P4 late.** It needs an attended desktop to verify, so it is batched just before P8, which also
  needs one.
- **P7 after P5.** P5 adds the drivers section, which P7's tiers must rank.

P2, P3 and P5 touch disjoint files and can run in parallel sessions once P1 has merged. P4 and P7 can
also run in parallel. Each plan names its files.

## Decisions (decided 2026-12-16)

Steve decided 1 to 11 on 2026-12-16. Each plan keeps the options it weighed. Decisions 12 and 13
came out of Astra's plan review; Steve confirmed both as proposed on 2026-12-16.

| # | Plan | Question | Decision |
|---|---|---|---|
| 1 | P1 | A process that still holds the output pipe after its script exits normally | **Detach:** stop reading after the drain, report `outputIncomplete: true`, leave it running. Timeout and cancel still kill the tree. |
| 2 | P2 | `file_search` name-mode result shape | **Object** `{ hits, truncated, maxResults, skipped }`, in 0.8.0, under CHANGELOG *Changed* |
| 3 | P2 | `modified_since` with no offset | **Host local time**, stated in the `[Description]` |
| 4 | P3 | Default body budgets | **8 MiB** for `scrape`. **4 MiB** for `http_request`, with `max_bytes` from 1 KiB to 64 MiB. |
| 5 | P3 | `watch poll` of an unknown or stopped id | **Throw** `KeyNotFoundException` naming the id and listing live ids |
| 6 | P3 | Watch session cap | **32**, a constant (no CLI flag) |
| 7 | P5 | Kernel drivers in `startup_report` | **New `drivers` section**, additive |
| 8 | P7 | Summary severity tiers | **Adopt** High / Medium / Low as written |
| 9 | P6 | Tracked binaries in `scripts/dist/` | **Untrack** them and ignore the folder. History is not rewritten. |
| 10 | P6 | Plugin delivery from a clone | **Document only:** the README says to run `build-release.ps1` first. No release assets. |
| 11 | P6 | The Python `ruff` PostToolUse hook | **Remove** it, and trim the guard pattern |
| 12 | P4 | Desktop ownership held **across** tool calls (from P4-A) | **Not supported.** The stateless HTTP transport has no client identity; dependent steps go in one `sequence`. |
| 13 | P7 | A COM handler whose effective registration cannot be established (from P7-A) | **Tagged `[UNVERIFIED]`**, ranked Low, no trust verdict; flagged at its normal tier only when the machine path is itself untrusted or missing. |

## How every plan is executed

Every plan follows the repo's test-first workflow (see [`CLAUDE.md`](../../CLAUDE.md), section
"Test-first workflow"):

1. **RED.** `test-agent` writes the failing tests for one step from the plan's test rows, plus any
   `Abstractions` stubs.
2. **Implement** that step.
3. **GREEN.** `test-agent` checks coverage of the changed files and runs bite checks.
4. **REVIEW.** `review-agent` reviews the whole plan's diff, once.
5. **Docs.** `docs-agent` updates the docs, then the PR is opened.

The plans list test *rows* (requirement, then test). They do not prescribe test code.

Each plan starts with an **experiments** step where a design depends on runtime behaviour the code
cannot show. Each experiment is a throwaway console program or test in the session scratchpad. It is
not committed, and its result is written into the plan before the design step that depends on it.

## Testing conventions (shared, so the plans do not repeat them)

The rule is **test each thing once, at the cheapest level that proves it**. Then run the wider suite
once per plan, and the live and attended checks once per release.

### Commands

Run these from the repo root. Build first, once per change:
`dotnet build Windows-mcp.slnx -nologo -v q`.

| Name | Command | When |
|---|---|---|
| **step** | `dotnet test tests/WindowsMcp.Tests --no-build -nologo -v q --filter "(<the step's classes>)&Category!=UIAutomation&FullyQualifiedName!~DesktopTests&FullyQualifiedName!~LiveTests"` | After every implementation step. Only the test classes the step added or touched. Each plan gives the class part; the headless exclusions are **always** appended, because class filters such as `InputService` also match tests that click and type. |
| **plan** | `dotnet test tests/WindowsMcp.Tests --no-build -nologo -v q --filter "(<the plan's classes>)&Category!=UIAutomation&FullyQualifiedName!~DesktopTests&FullyQualifiedName!~LiveTests"` | After the last step, before REVIEW, and again after review fixes. Same exclusions. |
| **headless** | `dotnet test tests/WindowsMcp.Tests --no-build -nologo -v q --filter "Category!=UIAutomation&FullyQualifiedName!~DesktopTests&FullyQualifiedName!~LiveTests"` | Once per plan, at its end. This includes `PowerShellServiceTests`, which take minutes under Defender (see `CLAUDE.md`). |
| **attended** | `dotnet test tests/WindowsMcp.Tests --no-build -nologo -v q --filter "Category=UIAutomation"` | Only with Steve at the desktop, Notepad fixture in front. Only P4 and P8 need it. Never run unattended. |
| **live** | `.\scripts\build-release.ps1`, then `node scripts/e2e/mcp-stdio.mjs --exe bundle/WindowsMcp.exe --call <tool> '<json>'` | At each plan's end, for the plan's own e2e rows. It talks to the fresh exe directly, so the registered server is not touched. |

### Known flakes

These are not regressions. Re-run a failure alone before treating it as one (list in `todo.md`):

- `WaitForFindPathIntegrationTests.Element_exists_scoped_to_a_window_that_is_not_open…`
- `UIAutomationSnapshotIntegrationTests.SnapshotAsync_desktop_walks…` (the window count changes)
- `ClipboardServiceTests`
- `ScreenshotServiceTests.CaptureAsync_returns_non_empty_png_with_dimensions` (under contention)

A plan is not done while any other test fails.

### What needs an interactive desktop

- The attended suite above, which P4 needs.
- P8's tier-T2 e2e rows.

Everything else in P1, P2, P3, P5, P6 and P7 is verified headless, or through `live` calls that
inject no input.

### Every plan's definition of done

1. Every test row is green, and each new test fails when the behaviour it pins is broken (a GREEN
   bite check).
2. The **plan** and **headless** runs are green, apart from the known flakes.
3. The plan's **live** rows pass against a fresh `bundle/WindowsMcp.exe`.
4. `review-agent` reports no open findings, or each finding is fixed and pinned.
5. `docs-agent` has updated the `CHANGELOG.md` `[Unreleased]` section, the tool `[Description]`s
   and the docs in `docs/architecture/*`. Each WMCP ID appears in the CHANGELOG entry that resolves
   it.
6. `todo.md` and this index show the plan's status.

## Tracking

| Plan | Status | PR |
|---|---|---|
| P6 | Done (PR pending) | |
| P1 | Done (PR pending) | |
| P2 | Done (PR pending) | |
| P3 | Done (PR pending; live rows not yet run) | |
| P5 | Done (PR pending; live rows not yet run) | |
| P4 | Done (PR pending; live rows not yet run; attended acceptance 2-4 not run) | |
| P7 | Done (PR pending; live rows not yet run; P7-X1 not run) | |
| P8 | Not started | |
