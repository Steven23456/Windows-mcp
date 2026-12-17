# P4 · Desktop input: clipboard ownership and cancellable input

Covers **WMCP-04** (paste cleanup overwrites a newer clipboard value, and the adjacent finding that
non-text clipboard content is destroyed) and **WMCP-08** (input tools ignore cancellation).
Evidence: [reply](../reviews/2026-12-16-claude-to-astra.md). Conventions: [index](README.md).

Revision from [Astra's plan review](../reviews/2026-12-16-astra-plan-review.md): **P4-A** (step 3,
one desktop interaction coordinator, replacing the paste-only lock).

## Goal

1. **Clipboard.**
   - A long `type` never destroys clipboard content it cannot put back.
   - It never overwrites a value someone else put on the clipboard during the paste.
   - Its `clipboardRestored` report is accurate.
2. **Cancellation.**
   - Every input tool stops at the next input event after the client cancels.
   - Every key and button it pressed is released, cancelled or not.
3. **One actor at a time.** A tool call that changes focus or injects input runs whole, without
   another call's focus change or input landing in the middle of it. A `sequence` runs whole.
   Read-only observations stay concurrent.

## Files

- **Services:**
  - `src/WindowsMcp/Services/InputService.cs` (`PasteAsync`, `TypeAsync`, `DragAsync`,
    `ScrollAsync`, `SimulatorKeyboardSink`)
  - `ClipboardService.cs`
  - `src/WindowsMcp.Abstractions/IClipboardService.cs`
  - the `TypeResult` record
- **new** `src/WindowsMcp/Services/DesktopCoordinator.cs` and
  `src/WindowsMcp.Abstractions/IDesktopCoordinator.cs` (step 3), registered in
  `Hosting/WindowsMcpHost.AddWindowsMcp`
- **Tools and interop:**
  - `src/WindowsMcp/Tools/SequenceSteps.cs` (allowlist gains `focus` and `switch_to_window`)
  - `src/WindowsMcp/Tools/InputTools.cs` (`Drag`, `Type`, `Shortcut`, `Scroll`, `Hover`, and in
    step 3 every acting tool listed there), `WindowTools.cs`, `UIAutomationTools.cs`
    (`InteractElement`), `FileTools.cs` (`FileDialog`), `SequenceTools.cs`
  - `NativeMethods.txt`: `GetClipboardSequenceNumber`, `CountClipboardFormats`,
    `EnumClipboardFormats`, `IsClipboardFormatAvailable`
- **Tests:**
  - `tests/WindowsMcp.Tests/Services/InputServiceTypeTests.cs`, `InputService*Tests.cs`
  - `Tools/InputTools*Tests.cs`

## Step 1 · Clipboard ownership (WMCP-04)

**Change.** `IClipboardService` gains three members, which the existing `ClipboardService`
implements:

- `uint SequenceNumber()`, from `GetClipboardSequenceNumber`;
- `bool HoldsOnlyText()`: true when the clipboard is empty, or when every format present is one of
  `CF_TEXT`, `CF_UNICODETEXT`, `CF_OEMTEXT` or `CF_LOCALE`, which Windows synthesizes alongside
  text. It is read while the clipboard is open, through `EnumClipboardFormats`;
- `bool IsEmpty()`.

**Atomicity.** Separate calls are not enough: another application can copy between any two of
them (between the format check and the save, between setting our text and reading the sequence
number, between the sequence check and the restore). While this process holds the clipboard open
(`OpenClipboard`), no other application can write to it. So the work is done in **two
clipboard-open sessions**, and the clipboard is released in between so the target application can
read it for Ctrl+V. The three members above are building blocks used inside those sessions; the
service exposes the two sessions as `BorrowForPaste(text)` and `ReturnAfterPaste(lease)`,
implemented on Win32 directly (`OpenClipboard`, `EnumClipboardFormats`, `GetClipboardData`,
`EmptyClipboard`, `SetClipboardData`, `CloseClipboard`), since TextCopy offers no such session.

`PasteAsync` becomes:

1. **Borrow, in one open session:**
   - **If it does not hold only text:** close and do not borrow. Type the text key by key, the
     existing fallback, and report `clipboardRestored: null` with `clipboardNote: "clipboard held
     non-text content; typed instead of pasting"`.
   - Save `previous` text, or remember that the clipboard was empty.
   - `EmptyClipboard`, set our text, read `ours = GetClipboardSequenceNumber()`, then close.
     Nobody can write between the set and the read.
2. **Send Ctrl+V, then settle.** Pasting reads the clipboard but does not change its sequence
   number.
3. **Return, in one open session, in a `finally` with `CancellationToken.None`,** so cancellation
   still cleans up:
   - **`GetClipboardSequenceNumber() != ours`:** someone else wrote to the clipboard. Do **not**
     restore. Report `clipboardRestored:false`, `clipboardNote: "the clipboard changed during the
     paste; left as is"`.
   - **Else, if the clipboard was empty before:** `EmptyClipboard`. Report `clipboardRestored:true`.
   - **Else:** restore `previous`. Report `true`, or `false` with the error on failure.
   - The compare and the restore happen under the same open, so nothing can land between them.
   - If `OpenClipboard` fails (another application holds it), retry briefly (as TextCopy does
     today), then report `clipboardRestored:false` with the reason. Never restore outside an
     open session.

`clipboardRestored` stops meaning both "was empty" and "failed", which today both read `false`.
`TypeResult` gains `ClipboardNote`, which is optional.

**Overlapping pastes:** two `type` calls are serialized by step 3's desktop coordinator, which
every `type` call holds for its whole duration. There is no separate paste lock (the earlier
paste-only `SemaphoreSlim` is dropped: it protected the paste but not the focus the keystrokes
land in). The coordinator protects only MCP callers; other applications are excluded by the
clipboard-open sessions above, not by it.

| Test row | Level | Name |
|---|---|---|
| Astra's repro: the fake shortcut handler sets the clipboard to `copied during paste`. After the call the clipboard holds `copied during paste`, `clipboardRestored:false`, and the note names the change. | Unit (in-memory clipboard with a sequence counter, recording sink) | `InputServiceTypeTests.Paste_does_not_overwrite_a_value_copied_during_it` |
| Clipboard holds an image: the text is typed key by key, the image is untouched (the fake shows no write), and the note is present | Unit | `..._Non_text_clipboard_is_not_borrowed` |
| Clipboard was empty: after the paste it is empty again, `clipboardRestored:true` | Unit | `..._Empty_clipboard_is_left_empty` |
| Cancellation during the settle delay still restores (`finally` with `None`) | Unit | `..._Cancelled_paste_still_restores` |
| Restore throws: `clipboardRestored:false` with the error note, as today | Unit | existing `..._reports_a_clipboard_it_could_not_put_back` |
| Another application copies **between borrowing and returning** (the fake writes after the borrow session closes, before the return session opens): no restore, `clipboardRestored:false` | Unit (fake clipboard modelling open sessions: a write attempted while the server holds it open fails, as on Windows) | `..._External_copy_between_sessions_is_kept` |
| Another application tries to copy **inside** each session (the fake attempts a write while the borrow session and then the return session are open): the write is refused by the fake as `OpenClipboard` would be, our set/sequence pair and our compare/restore pair are never split, and the result is consistent | Unit (same fake) | `..._Writes_cannot_split_a_clipboard_session` |
| Two concurrent long `type` calls do not interleave their paste and restore. The second sees the first's restore completed. | Unit | `..._Overlapping_pastes_serialize` |
| The real clipboard: `HoldsOnlyText()` is true after `SetText`, false after setting a bitmap, and `SequenceNumber` increments on each set | Category=UIAutomation (touches the real clipboard; attended) | `ClipboardServiceTests.Formats_and_sequence_on_the_real_clipboard` |

**Step test:** `FullyQualifiedName~InputServiceType|FullyQualifiedName~ClipboardService`, run as
the index's **step** command, which appends the headless exclusions. The last row is
`UIAutomation`, so it is excluded here and runs only in the attended pass.

## Step 2 · Cancellation through every input tool (WMCP-08)

**Change.**

- **The tools:** `Drag`, `Type`, `Shortcut`, `Scroll` and `Hover` take a `CancellationToken ct`
  parameter, which the SDK binds. They pass it to `Observation.AroundAsync` and to the service
  call, in place of `CancellationToken.None`.
- **`SimulatorKeyboardSink.Text`:**
  - takes a `CancellationToken`;
  - types one character at a time;
  - checks the token before each character;
  - waits between characters with an **interruptible** wait, `ct.WaitHandle.WaitOne(PaceMs)`, in
    place of `Thread.Sleep(PaceMs)`. `pace_ms` has no upper bound (only negatives are refused), so
    a plain sleep would ignore cancellation for a whole pace, five seconds at `pace_ms:5000`. After
    the wait returns, the token is checked again before the next character.
  - The sink stays synchronous. It runs on the thread `TypeAsync` already uses.
- **`HoverAsync`:** its dwell becomes `Task.Delay(duration, ct)`.
- **`ScrollAsync`:** checks the token between wheel notches.
- **The legacy `DragAsync` overload (`InputService.cs:104-129`):** no tool calls it. Delete it if
  nothing else references it, else give it the same `try/finally` button release.
- **Releases:** every press-hold path (modifiers in `Type`/`Shortcut`, Shift in horizontal scroll,
  the drag button) releases in `finally` with `CancellationToken.None`. Most already do. This step
  adds the missing ones and pins all of them.

| Test row | Level | Name |
|---|---|---|
| `type` of 500 characters key by key, cancelled after the 50th recorded character: at most one more character is recorded, and the call throws `OperationCanceledException` | Unit (recording sink, token cancelled by the sink on char 50) | `InputServiceTypeTests.Cancel_mid_text_stops_within_one_character` |
| With `pace_ms:5000`, cancelling 100 ms into a pace wait ends the call within 200 ms, and no further character is typed | Unit (`SimulatorKeyboardSink` with a recording `SendInput` seam) | `SimulatorKeyboardSinkTests.Cancel_during_a_long_pace_is_prompt` |
| `type` with a held modifier (`shift+…` sequence) cancelled mid-way: the modifier's key-up is recorded | Unit | `..._Cancel_releases_held_modifiers` |
| `drag` with steps, cancelled at step 3 of 10: the button-up is recorded, and no further moves | Unit (recording mouse sink) | `InputServiceDragTests.Cancel_mid_drag_releases_the_button` |
| `scroll` of 20 notches cancelled at 5: at most one more notch, and Shift released for horizontal | Unit | `InputServiceScrollTests.Cancel_mid_scroll_stops_and_releases_shift` |
| `hover` with a 5 s dwell cancelled at 100 ms returns within 200 ms | Unit | `InputServiceHoverTests.Cancel_ends_the_dwell` |
| Each tool passes its token to the service (tool-level, mocked service records the token it got, and it is not `None`) | Unit | `InputToolsTests.Every_input_tool_passes_its_cancellation_token` (theory over the five tools) |
| A cancelled `shortcut` releases every key it pressed | Unit | `InputServiceShortcutTests.Cancel_releases_every_key` |

**Step test:** `FullyQualifiedName~InputService|FullyQualifiedName~InputTools`, as the index's
**step** command with the headless exclusions appended. Those classes contain tests that really
click and type; the exclusions keep them out of unattended runs.

## Step 3 · One desktop interaction coordinator (P4-A)

**Why.** A lock around paste protects one part of one action. The real hazard is two callers
sharing one foreground: client A focuses an editor, client B focuses a terminal, and A's
keystrokes then land in the terminal. Over HTTP several clients can call at once, and P1-X4 tells
whether stdio can too. Interleaved input from two callers is never meaningful, so acting calls are
serialized as wholes.

**Change.** Add `IDesktopCoordinator` (singleton) with one member:
`ValueTask<DesktopLease> AcquireAsync(string action, CancellationToken ct)`.

- **Who acquires it.** Every tool call that changes focus or the foreground, or injects input,
  holds a lease for its **whole** duration, including its own focus step and settle: `click`,
  `drag`, `hover`, `type`, `key`, `shortcut`, `scroll`, `multi_select`, `multi_edit`, `focus`,
  `switch_to_window`, `launch`, `start_process` (a GUI program can take the foreground),
  `power_action` (`lock` and `logoff` end the session's desktop; its refusal paths still apply
  first), `window` (the actions that change window state or the foreground),
  `interact_element`, `file_dialog` (it types the path), `clipboard` writes, and `sequence` (for
  the whole batch).
- **Who does not.** Read-only observations stay concurrent: `snapshot`, `get_state`,
  `find_element`, `get_element`, `get_text`, `get_table`, `assert_element`, `wait_for`,
  `screenshot`, `ocr`, `multi_monitor`, `wait`, `clipboard` reads. A capture taken while another
  call is typing may show a half-typed state; that is the observation's normal timing, not a
  coordination failure.
- **Ordering.** Strict FIFO: an explicit queue of `TaskCompletionSource` waiters under a lock, not
  `SemaphoreSlim`, which does not guarantee the order it releases waiters in.
- **Nesting.** Ownership is carried in an `AsyncLocal<DesktopLease?>`. A call already holding the
  lease gets a nested no-op lease, so `sequence` steps, which run through the same tool methods,
  never wait on their own batch, and a tool that calls another internally (for example
  `type`'s focus step) cannot deadlock.
- **Waiting.** A queued acquisition honours the caller's token, so cancelling a queued call ends
  it promptly with nothing performed. The wait is bounded at 30 s (a constant); past it the call
  throws a caller-facing `TimeoutException`: "the desktop is busy with another call (`<action>`,
  running for N s); nothing was performed".
- **Release.** The lease is disposed in `finally`, **after** the tool's own input release (step
  2's `finally` blocks), so a cancelled or failing holder lets go of every key and button before
  the next caller acts. A failure inside a held call always releases the lease.
- **Takeover.** The user's takeover hotkey keeps its current meaning: a step in progress finishes
  and the batch stops. Stopping releases the lease through the same `finally`. The coordinator does
  not add a takeover of its own.
- **`sequence` gains `focus` and `switch_to_window` steps.** Today its allowed steps are click,
  type, key, shortcut, scroll, drag, interact_element, wait, wait_for and assert_element
  (`SequenceTools.cs:46-47`), so "put dependent steps in one sequence" could not include the focus
  change those steps depend on. Both tools are added to the allowlist in `SequenceSteps` and run
  through the real `WindowTools` methods, like the existing steps, under the batch's lease. The
  `sequence` `[Description]` lists them.
  - **A failed activation stops the batch.** `WindowTools.Focus` and `SwitchToWindow` can return
    `Success:false` without throwing, and `SequenceTools.StopReason` today stops only on a failed
    `wait_for` or `assert_element`. `StopReason` is extended so a `focus` or `switch_to_window`
    step that reports `Success:false` (or throws) stops the batch with reason `"activation failed"`
    and the window it named. No later step runs, so no input reaches whatever window kept the
    foreground. Serialization alone does not prevent that; this rule does.
- **Across calls: not supported, by decision.** Nothing holds the desktop between two tool calls.
  The HTTP transport is stateless and has no client identity to own a lease, expire it, or release
  it on disconnect. Operations that must stay together go in **one** `sequence` (or one targeted
  call such as `type` with its own target). The `sequence` and `focus` `[Description]`s say so,
  and so does the server instructions text: "a focus change made by one call does not protect a
  later call; put dependent steps in one sequence".

| Test row | Level | Name |
|---|---|---|
| **Two clients, focus then type.** Client A runs `sequence[focus editor, type "abc"]`; a seam holds A after the focus step. Client B calls `focus terminal`, which queues. A is released: the recording sinks show A's focus, A's three characters, **then** B's focus | Unit (fake window and input services, recording sinks, sequence seam) | `DesktopCoordinatorTests.Queued_focus_waits_for_the_whole_sequence` |
| A queued call cancelled while waiting returns within 100 ms, performs nothing, and does not disturb the holder | Unit | `..._Cancelled_waiter_leaves_promptly_and_performs_nothing` |
| The holder fails mid-call (the fake throws on its second key): the lease is released, the next queued call runs, and step 2's key releases are recorded **before** the next call's first input | Unit | `..._Failure_releases_input_then_the_lease` |
| A `sequence` of five input steps runs to completion with no deadlock, acquiring the lease once | Unit (internal acquire counter) | `..._Sequence_steps_reuse_the_batch_lease` |
| `sequence` accepts `focus` and `switch_to_window` steps with those tools' own arguments, validates them before the first step like the others, and still refuses a tool outside the allowlist | Unit | `SequenceToolsTests.Focus_and_switch_steps_are_allowed` |
| **Failed activation stops input.** `sequence[focus X, type "abc"]` with a fake window service whose focus returns `Success:false`: the batch stops at step 1 with `"activation failed"`, and the recording input sink is empty. The same for `switch_to_window`, and for a focus that throws | Unit (fake window and input services) | `SequenceToolsTests.Failed_activation_stops_the_batch_before_input` |
| An observation (`snapshot` with a fake tree) returns while another call holds the lease | Unit | `..._Observations_are_not_blocked` |
| A queued call past the wait bound (bound lowered through an internal constant) throws the caller-facing busy message naming the holder's action, and performs nothing | Unit | `..._Wait_bound_gives_a_busy_error` |
| A takeover during a held `sequence` stops it and releases the lease; the queued call then runs | Unit (takeover flag seam) | `..._Takeover_releases_the_lease` |
| Every acting tool listed above acquires the lease, and no observation tool does (reflection over the tool classes against the two lists in this step) | Unit | `DesktopCoordinatorTests.Acting_tools_acquire_and_observations_do_not` |

Real keyboard and mouse stay attended: the two-client race is reproduced live only in P8's attended
step, with Notepad and a terminal as the two targets.

**Step test:** `FullyQualifiedName~DesktopCoordinator|FullyQualifiedName~InputTools|FullyQualifiedName~SequenceTools`,
as the index's **step** command (headless exclusions appended).

## Compatibility

- **Added:** `clipboardNote`.
- **Added:** `focus` and `switch_to_window` as `sequence` steps.
- **Changed:** acting desktop calls from different callers run one at a time; a queued call waits
  up to 30 s and then fails with a "desktop is busy" message. Observations are unaffected.
- **Changed:**
  - `clipboardRestored` is `null` when the clipboard was not borrowed. Today it is `false` for an
    empty clipboard.
  - A long `type` over an image or file clipboard types key by key, which is slower.
- No tool parameter changes. The `CancellationToken` is not a wire parameter.

## Acceptance criteria

1. Every row is green.
2. **Attended:** the steps below, with Notepad open as the scratch target.
   1. Copy an image in Paint, then `type` 300 characters into Notepad. Paste in Paint: the image is
      still there.
   2. Copy text `A`, then `type` 300 characters. The clipboard holds `A` again.
   3. During a `type`, press Ctrl+C on other selected text. That text stays on the clipboard.
3. **Attended:** start a `drag` with `duration_ms:5000` and cancel it from the client. The mouse
   button is up: a click elsewhere behaves normally, with no stuck drag.
4. **Attended (two clients over HTTP):** client A runs `sequence[focus Notepad, type 200
   characters]` while client B calls `focus` on a terminal window. All 200 characters land in
   Notepad, none in the terminal, and the terminal is focused afterwards.

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~InputService|FullyQualifiedName~InputTools|FullyQualifiedName~ClipboardService|FullyQualifiedName~DesktopCoordinator|FullyQualifiedName~SequenceTools`,
   as the index's **plan** command (headless exclusions appended).
2. **headless**, once.
3. **attended** (P8 slot, or here if Steve is present): the UIAutomation suite plus acceptance 2
   to 4. Record them as rows TYPE-xx, DRAG-xx and CLIPBOARD-xx in the e2e plan.
4. `review-agent` → `docs-agent` → PR.

## As built (0.12.0)

Where the code differs from the steps above, the code is what shipped. The version is **0.12.0**
(`Directory.Build.props` and `.claude-plugin/plugin.json`), for the `clipboardRestored` meaning
change, the new parameter bounds and the desktop lease. Still 71 tools; one new service,
`IDesktopCoordinator` / `DesktopCoordinator` (42 registered singletons), and the new
`[DesktopAction]` attribute (`src/WindowsMcp/Tools/DesktopActionAttribute.cs`).

**Not run: the attended acceptance steps 2 to 4** (Paint and Notepad, the cancelled 5 s drag, two
HTTP clients). They need Steve at the machine; they are rows TYPE-09 to TYPE-12, DRAG-09 and
SEQUENCE-07 in `docs/testing/e2e-test-plan.md`, all NOT RUN. The plan's **live** rows have not run
either.

**Step 1 (WMCP-04).**

- **Interop.** `ClipboardService` reaches Win32 through the internal `IClipboardNative` seam
  (`Win32ClipboardNative`, private `DllImport`s), not `NativeMethods.txt` as the Files list
  planned. `GetTextAsync` / `SetTextAsync` (the `clipboard` tool) still use TextCopy.
- **Unchanged means two things** (review F1): Windows synthesizes `CF_LOCALE`, `CF_TEXT` and
  `CF_OEMTEXT` at our `CloseClipboard`, each moving the sequence number, so `ReturnAfterPaste`
  treats the clipboard as ours only when the number moved by at most `SynthesizedAtClose` (3)
  **and** it still holds exactly the text we set (`ClipboardLease.Ours`). Otherwise it is left as
  is with `clipboardNote:"the clipboard changed during the paste; left as is"`.
- **Clipboard-history exclusion** (review F6): the text we set and the text we restore carry
  `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory` = 0 and
  `CanUploadToCloudClipboard` = 0, each a zeroed DWORD. These marker formats count as "text" for
  the borrow rule. A failed `RegisterClipboardFormat` is retried on the next use, not cached
  (review N6).
- **Protected content is never borrowed** (review N2): a clipboard carrying exclusion markers that
  are not exactly ours (all three, each a 4-byte zero) is typed key by key with
  `clipboardNote:"clipboard holds protected content; typed instead of pasting"`.
- **More declines than the plan:** text that cannot be read (`clipboard text could not be read;
  typed instead of pasting`, review F8) and a clipboard another application holds open through
  every retry (`the clipboard could not be borrowed (…); typed instead of pasting`). Clipboard text
  is read up to its first NUL (review N3), which is what is put back.
- **The keyed fallback** (review F5) runs `TypePlanner.KeySteps`, so `\n` is Enter and `\t` is Tab
  as in keys mode, `pace_ms` apart.
- **Cancellation around the paste** (review F2): a cancel that arrived during the borrow returns
  the clipboard and sends no Ctrl+V; once Ctrl+V is out, the 150 ms settle runs on
  `CancellationToken.None` (the target may read the clipboard at any moment of it) and the return
  always runs. The settle now runs on every paste, through the `SettleDelay` seam the tests
  replace.

**Step 2 (WMCP-08).**

- Six more tools take the request's `CancellationToken`: `multi_select`, `multi_edit`,
  `interact_element`, `file_dialog`, `window` and `clipboard`, besides the five the plan named.
- **Bounds instead of an unbounded pace** (review F4): `type` `pace_ms` 0–1000, `hover`
  `duration_ms` 0–10000, `scroll` `amount` -100 to 100 (`int.MinValue` refused). The interruptible
  pace wait was built as planned.
- **Drag** (review F3, N1, R1): a drag that did not reach its destination moves the pointer back
  to the origin and releases there, with no keyboard input, **only if** the top-level window under
  the origin is still the one recorded at button-down (`IMouseSink.RootWindowAt` =
  `GetAncestor(WindowFromPoint(p), GA_ROOT)`; `WindowFromPoint` added to `NativeMethods.txt`). A
  different window, or a check that fails, means no move back: it sends `esc` (which ends an OLE
  drag loop whatever has the focus) and releases where the pointer is. `esc` is also sent, best
  effort, when the move back throws. A cancel after the pointer reached the destination releases there. A middle
  button is refused at the tool. The legacy `DragAsync(from, to, button)` was kept for the
  interface, with the same `finally` release. The pointer goes through the new internal
  `IMouseSink` (`SimulatorMouseSink`).

**Step 3 (P4-A).**

- **Who acquires it** is the `[DesktopAction]` attribute, pinned by reflection in
  `DesktopCoordinatorTests.Acting_tools_acquire_and_observations_do_not`. `window` takes it for
  `minimize`, `maximize`, `restore`, `close`, `move`, `resize` and `set_bounds`; `clipboard` for
  `set` only.
- **Refusals before the lease** (review F7): every argument refusal that needs no lookup runs
  before the tool waits for the desktop (`Observation.Validate` and the tools' `internal static`
  `Check*` validators; `PowerService.CheckAction`; `UIAutomationService.CheckInteract`), so a bad
  call comes back at once while another call holds the desktop. Side effects callers can see: a
  null `action` on `interact_element` or `power_action` is now an `ArgumentException` (it was a
  masked fault); `start_process` with a null or blank `command` is refused by name; `scroll`
  checks the direction before `shift_wheel`, and its message now lists the four directions.
- **`sequence`** (review N4): every step's argument **values** are checked at parse, through the
  step tool's own validators, before step 0 runs; the error names `steps_json[i]` and the tool.
  The allowlist grew from 10 to 12 (`focus`, `switch_to_window`; `long` arguments bind via
  `TryGetInt64` for `hwnd`). A failed activation stops the batch with `stoppedBy:"focus"` or
  `"switch_to_window"` (error `… activation failed; '<title>' did not become the foreground window
  …`), not a `stoppedBy:"activation failed"` as the plan wrote; one that throws is
  `stoppedBy:"error"` with the error prefixed `activation failed for <hwnd N | 'title'>: `. A
  sequence constructed without the window services refuses an activation step at parse.
- **Server instructions:** the decision-12 sentence ("A focus change made by one call does not
  protect a later call; put dependent steps in one sequence.") was added and other lines were
  shortened so the text stays under 2 000 characters.

**Compatibility, corrected.** The plan's "No tool parameter changes" is not true as built: the
three bounds above are new refusals, and the messages listed under Step 3 changed.

**Known limits.**

- **`esc` as the last resort still goes to the focused window**, which is not necessarily the drag
  source; it is sent when the drag does not go back (another window under the origin, a failed
  check) or the move back fails, and the button then comes up where the pointer stopped.
- **A cancel between button-down and the first move is a click at the origin** (R1).
- **`launch`, `start_process` and a program that raises a UAC prompt can hold the lease** for as
  long as they take; a queued call waits up to 30 s and then gets the busy error.
- **A long keyed fallback is slow:** a clipboard that is not borrowed types the whole text key by
  key, `pace_ms` apart.
- **Delayed-render clipboards** are treated like non-text ones: not borrowed, the text is typed.
- **The +3 threshold assumes we set only `CF_UNICODETEXT`.** Setting any of the three synthesized
  formats ourselves would change `SynthesizedAtClose`.
- The lease covers MCP callers only; another application's input is not excluded, and nothing
  holds the desktop between two calls.

**Privacy.** The exclusion markers keep the paste text, and the user's text when it is restored,
out of Windows clipboard history, the cloud clipboard and clipboard monitors that honour them. The
`clipboard` tool's `set` does not add them.

**Tests.** Every row above exists under its planned name (`InputServiceTypeTests`,
`SimulatorKeyboardSinkTests`, `InputServiceDragTests`, `InputServiceScrollTests`,
`InputServiceHoverTests`, `InputServiceShortcutTests`, `InputToolsTests`,
`DesktopCoordinatorTests`, `SequenceToolsTests`, `ClipboardServiceTests`), plus
`ClipboardStationTests` (Integration: the real Win32 borrow and return in a child process on a
private window station, never the user's clipboard), `PreLeaseValidatorTests`,
`SimulatorMouseSinkTests` and additions to `SequenceStepsTests`, `PowerServiceTests` and the
`InputTools*Tests`. The real-clipboard rows of `ClipboardServiceTests`
(`Formats_and_sequence_on_the_real_clipboard`, `SetTextAsync_then_GetTextAsync_roundtrips`) are
`Category=UIAutomation`, so they run only in the attended pass.
