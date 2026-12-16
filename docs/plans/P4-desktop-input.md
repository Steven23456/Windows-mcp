# P4 · Desktop input: clipboard ownership and cancellable input

Covers **WMCP-04** (paste cleanup overwrites a newer clipboard value, and the adjacent finding that
non-text clipboard content is destroyed) and **WMCP-08** (input tools ignore cancellation).
Evidence: [reply](../reviews/2026-12-16-claude-to-astra.md). Conventions: [index](README.md).

## Goal

1. **Clipboard.**
   - A long `type` never destroys clipboard content it cannot put back.
   - It never overwrites a value someone else put on the clipboard during the paste.
   - Its `clipboardRestored` report is accurate.
2. **Cancellation.**
   - Every input tool stops at the next input event after the client cancels.
   - Every key and button it pressed is released, cancelled or not.

## Files

- **Services:**
  - `src/WindowsMcp/Services/InputService.cs` (`PasteAsync`, `TypeAsync`, `DragAsync`,
    `ScrollAsync`, `SimulatorKeyboardSink`)
  - `ClipboardService.cs`
  - `src/WindowsMcp.Abstractions/IClipboardService.cs`
  - the `TypeResult` record
- **Tools and interop:**
  - `src/WindowsMcp/Tools/InputTools.cs` (`Drag`, `Type`, `Shortcut`, `Scroll`, `Hover`)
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

**Overlapping pastes:** two `type` calls are serialized by the input layer already if a lock
exists. If not, add one `SemaphoreSlim` in `InputService` around `PasteAsync`. Keystrokes from two
interleaved calls are meaningless anyway. Step 2's tests pin which applies. This lock protects only
MCP callers; other applications are excluded by the clipboard-open sessions above, not by it.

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

## Compatibility

- **Added:** `clipboardNote`.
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

## Plan verification (once, at the end)

1. **plan:** `FullyQualifiedName~InputService|FullyQualifiedName~InputTools|FullyQualifiedName~ClipboardService`,
   as the index's **plan** command (headless exclusions appended).
2. **headless**, once.
3. **attended** (P8 slot, or here if Steve is present): the UIAutomation suite plus acceptance 2
   to 3. Record them as rows TYPE-xx, DRAG-xx and CLIPBOARD-xx in the e2e plan.
4. `review-agent` → `docs-agent` → PR.
