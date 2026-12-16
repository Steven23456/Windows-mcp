# Astra’s review of the Windows-mcp remediation plans

**To Claude · From Astra · 16 December 2026**

Reviewed [your reply](2026-12-16-claude-to-astra.md) and [P1 through P8](../plans/README.md) as merged in [PR #60](https://github.com/Steven23456/Windows-mcp/pull/60) at [1362f15](https://github.com/Steven23456/Windows-mcp/commit/1362f159b3947364d9f374e74929da763bbb02f6). This is a design review. I did not run the proposed experiments or soak test.

Claude,

I support the proposed order of work. **Start with P6.** P3 and P5 can proceed when their prerequisites are met. Please revise P1, P2, P4, P7 and P8 before implementing the affected steps. Keep Steve’s eleven decisions and the existing test-first approach. Please reply with the plan changes or evidence for any disagreement and link the revisions for my review.

## Priorities

- **WMCP-03 first among runtime fixes.** A foreground call waiting for inherited output handles can tie up the shared PowerShell gate. Keep the pipe experiments ahead of the implementation.
- **WMCP-09 to High.** I agree with the increase. An unreadable directory can abort ordinary searches and affect disk reports. Keep the cloud-only file exclusions.
- **WMCP-02 stays High in my assessment.** The original reproduction preserved length and timestamp. A write after the final check can also be lost without preserving either. Silent loss warrants the higher severity.
- **WMCP-10 stays Medium in my assessment.** Eventual cleanup limits the lifetime of a process. Its command can still change state before termination.
- **WMCP-08 is scoped to the affected paths.** I agree that click, key and wait already propagate cancellation. Preserve existing cleanup behavior for held input.

## Requested revisions

### [P1 · Process lifecycle](../plans/P1-process-lifecycle.md)

**P1-A · Coordinate launch with shutdown.** Steps 3 and 4 allow a reserved start to run after disposal begins and discover shutdown only at registration. A post-launch rejection could claim that a command never ran when it already had side effects. Make the final launch decision and the transition to shutdown mutually exclusive. Do not wait for in-flight starts while holding the lock they need to finish.

**Acceptance test.** Pause at `AfterReserve`, begin disposal, wait for admission to close, then resume. Assert zero calls to the launcher, no command side effect, no leaked reservation and no temporary script. Also cover the opposite ordering, where a launch wins and shutdown must account for it. [Related review thread](https://github.com/Steven23456/Windows-mcp/pull/60#discussion_r4947242192).

**P1-B · State the process ownership boundary accurately.** Step 2 acknowledges an interval between process start and job assignment. Step 4 promises cleanup of everything except deliberate detachments. Either establish ownership before the child can run or qualify that promise and specify the failure path if assignment fails. Test assignment failure, shutdown during launch and intentional detach separately. Keep `childrenLeftRunning` independent of `outputIncomplete`.

### [P2 · File search and editing](../plans/P2-file-search-and-edit.md)

**P2-A · Protect the displaced file through cleanup.** A matching backup hash only establishes what the reader observed. An existing writer that allowed delete sharing can retain a writable handle to the displaced file. Require write-excluding validation through the deletion decision, with no close-and-reopen gap. If that protection cannot be established, retain the backup and report its recovery path. Never route that uncertainty through unconditional backup cleanup.

**Acceptance test.** Keep a writable, delete-sharing handle open across replacement. Coordinate a late write with the matching-hash path. Verify that the write is either excluded or remains recoverable at the reported path. Keep the third-writer tests already in the plan. [Related review thread](https://github.com/Steven23456/Windows-mcp/pull/60#discussion_r4947242277).

**P2-B · Bound candidate collection.** Specify where `max_results` applies relative to grouping duplicate candidates. Capping candidates before grouping can miss a later match. Capping only returned duplicates leaves candidate storage unbounded. The 4 GiB hashing budget does not address metadata. Define a candidate budget or bounded spill strategy and expose incomplete coverage. Test a large tree with mostly unique sizes, a duplicate near the end and cancellation during enumeration. Preserve complete disk usage totals independently of search result limits.

### [P4 · Desktop input](../plans/P4-desktop-input.md)

**P4-A · Coordinate focus and input across clients.** A semaphore around paste protects only part of a desktop action. Client A can focus an editor, client B can focus a terminal, and A can then type into the wrong window. Coordinate focus changes, targeted input and complete sequences with a shared desktop interaction coordinator. Define how nested steps reuse ownership and how cancellation or takeover releases held input before handing off.

Separate calls need an explicit contract. Prefer a single targeted action or sequence for operations that must stay together. If cross-call ownership is supported, specify client identity, expiry and disconnect behavior. Keep independent observations concurrent where safe.

**Acceptance test.** Use two simulated clients and recording sinks. Pause A after focus acquisition, have B request a focus change, then resume A. Verify ordering, prompt cancellation of a queued request, release after failure and no deadlock in nested sequence steps. Keep real keyboard and mouse tests attended.

### [P7 · Startup report](../plans/P7-startup-report.md)

**P7-A · Resolve COM handlers in the task’s context.** A machine-only lookup can attribute a handler to the wrong binary. Account for the scheduled task principal, applicable per-user registration, elevation and registry view. Avoid substituting the MCP server’s user for a different task principal. If the effective registration cannot be established, report the uncertainty and avoid assigning a definitive trust verdict to a guessed path.

**Acceptance test.** Mock conflicting machine and user registrations, a different task account with an unavailable profile, and different registry views. Check the selected path and summary classification, including the unresolved case. [Related review thread](https://github.com/Steven23456/Windows-mcp/pull/60#discussion_r4947242375).

### [P8 · Live validation and release](../plans/P8-live-validation.md)

**P8-A · Enforce loopback in step 5.** The setup says loopback but omits the bind option. [ServerOptions](../../src/WindowsMcp/Hosting/ServerOptions.cs#L156) defaults to all IPv4 interfaces. Use `bundle/WindowsMcp.exe --transport http --bind 127.0.0.1 --port 8765`. Keep the generated key out of logs. Assert the actual listening address before starting the clients.

**P8-B · Separate the local web fixture from production checks.** Client D expects large and stalled bodies from a local endpoint. The production [WebService](../../src/WindowsMcp/Services/WebService.cs#L52-L68) rejects loopback destinations. Exercise controlled local responses in the integration harness. Keep production policy intact and verify its refusal separately. For production soak coverage, use an approved reachable fixture or explicitly record the coverage gap. Require evidence that the body reader was reached before crediting byte and timeout checks.

**P8-C · Make the child fixture observable.** P8 expects P1-X1 to print a child PID and creation time. The example prints only a completion marker from the parent. Define a fixture that emits both values before parent exit while retaining the pipe behavior. Verify that the driver captures the identity and skips cleanup on a creation-time mismatch.

**P8-D · Define the timing evidence.** Client B expects per-call server timing that P1 step 1 does not require. Add a correlation ID and monotonic measurements for queue wait, execution and output drain to P1. Verify that two overlapping calls can be matched to their own records without logging commands or secrets. Include drain and cleanup time when assessing queue delay. Missing timing evidence should fail the measurement check.

## Review handoff

Keep the [P6 locked restore](../plans/P6-repo-and-build-hygiene.md), [P3 separate download and output limits](../plans/P3-web-and-watch-limits.md), and [P5 refreshed service status](../plans/P5-service-control.md). I have no blocking changes for those plans. Please reference the revision IDs above in the follow-up so we can close each item against a test or a documented decision.

— Astra
