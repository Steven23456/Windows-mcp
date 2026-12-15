# E-11 — Stable element ids and a snapshot diff: measurement and decision

Status: **decided 2026-12-15: closed, not built.**
Checklist: [E-11](../upstream-parity-checklist.md) (P3 · L, conditional). "Done when: decided from the E-5
measurement, with a design note either way."

## The question

E-11 would key element ids to the UIA RuntimeId, so a control keeps its id while it lives, and add
`snapshot(changes_only:true)`, which returns what appeared, disappeared and changed since the last snapshot
of the same scope. That rewrites the id contract every element-taking tool relies on. The checklist made it
conditional: measure what an agent actually pays for a snapshot after E-5 (`observe`, scoped to one window).
If that is small, close E-11 unbuilt.

## How it was measured

- **Build:** `main` at `abe105d` (after S-1/E-10), Debug, driven over stdio by a script that called only
  `snapshot`, with `--flash off --control-indicator off`. No input tool was called and nothing was clicked
  or typed.
- **Desktop:** the author's real desktop on 2026-12-15, Windows 11, 3 monitors. Seven windows were open:
  Chrome (YouTube), Edge (UniFi dashboard), the Claude and ChatGPT desktop apps, File Explorer, Task Manager,
  and RDCMan (WinForms).
- **Size:** the text an agent receives, in characters. Tokens are estimated at 4 characters per token.
- **Repeat:** each snapshot was taken twice, 1 s apart, with nothing touched. Lines were compared with the
  `el_N` ids masked, which shows how much a diff would remove when nothing changed.
- **RuntimeId stability:** a separate read-only UIA walk (up to 600 elements per window) ran twice, 2 s
  apart. Each element was keyed by its path, control type, AutomationId and name, and its RuntimeId was
  compared between the walks.

What this did **not** measure: the delta after a real action. Producing one needs injected input on a live
desktop, which the project never does unattended. The post-action reasoning below is an inference, not a
measurement.

## Results

### What a snapshot costs

| Snapshot | Chars | ~Tokens | Interactive elements listed | Walk capped | Time |
|---|---:|---:|---:|---|---:|
| `scope:desktop`, default cap 500 | 14 086 | 3 500 | 160 | yes | 284 ms |
| `scope:desktop`, `max_elements:2000` | 62 759 | 15 700 | 761 | yes | 522 ms |
| `scope:foreground` (Chrome, YouTube) | 14 301 | 3 600 | 160 | yes | 150 ms |
| `scope:window` Chrome | 9 578 | 2 400 | 109 | no | 95 ms |
| `scope:window` Edge / Chromium page | 16 668 | 4 200 | 195 | yes | 164 ms |
| `scope:window` File Explorer | 17 556 | 4 400 | 207 | no | 157 ms |
| `scope:window` Claude (Electron) | 12 271 | 3 100 | 122 | yes | 99 ms |
| `scope:window` ChatGPT | 12 311 | 3 100 | 162 | no | 111 ms |
| `scope:window` Task Manager (WinUI) | 5 815 | 1 500 | 52 | no | 59 ms |
| `scope:window` RDCMan (WinForms) | 3 889 | 1 000 | 34 | no | 60 ms |

- **An element line averages about 80 characters**, about 20 tokens.
- **The fixed header is about 1 000–1 100 characters** (about 270 tokens) in every snapshot, scoped or not:
  the cursor, the active window, and the full window list. It is 5–11 % of a typical window snapshot and
  28 % of a small one (RDCMan).
- **The default cap does its job.** Without it, the whole desktop is four to five times larger (about
  15 700 tokens at 2 000 walked elements).

An E-5 observation is a `scope:foreground` (or `window`) snapshot plus a popup section. So on these apps it
costs **about 1 000–4 400 tokens per action**, and about 3 600 tokens in the worst case, a busy Chromium
page that hits the cap.

### What a diff would remove

- **Repeat with nothing touched:** 8 of the 10 snapshots were byte-identical with ids masked.
  - Claude changed 2 of 136 lines.
  - Task Manager changed 27 of 65 lines (live CPU and memory figures).
  - A diff of an unchanged scope would therefore be close to empty.
- **After a real action (inferred):** the change ranges from a handful of lines (a toggled check box, a
  typed field) to the whole window (navigation, a new dialog). A dialog or page change is the common case
  in the driving loop, and there the diff is as large as the snapshot.

### RuntimeId stability

| App (framework) | Walked | Keys in both walks | Same RuntimeId |
|---|---:|---:|---:|
| Chrome (Chromium) | 289 | 289 | 100 % |
| Edge (Chromium) | 310 | 310 | 100 % |
| Claude (Electron) | 441 | 441 | 100 % |
| File Explorer | 197 | 197 | 100 % |
| RDCMan (WinForms) | 42 | 42 | 100 % |
| Task Manager (WinUI) | 49 | 40 | 100 % |
| ChatGPT | 344 / 186 | 11 | 100 % |

- **RuntimeIds held wherever an element survived**, in every framework present here.
- **ChatGPT rebuilt most of its tree between the two walks** with nothing touched: only 11 elements were in
  both walks. For an app like that, "stable" ids would mostly be new ids, and a diff would mostly be
  remove-all, add-all.
- **Idle stability says nothing about re-rendering.** Chromium and XAML virtualisation recreate elements
  after scrolling or a re-render, and a recreated element gets a new RuntimeId. That was not exercised here
  (no input).

## Decision: close E-11 unbuilt

1. **The observation is already small.**
   - About 1 000–4 400 tokens per action on real apps.
   - Bounded by the default cap, so about 3 600 tokens on the busiest page.
   - Far below an uncapped full-desktop walk (about 15 700 tokens at 2 000 elements).
   - E-5's `observe` scoped to the foreground window is what made it small, which is the outcome the
     checklist named for closing this item.
2. **A diff pays off least when it matters most.**
   - It shrinks the observation when little changed. When little changed, the agent usually needs nothing
     new.
   - After the actions that drive a task (a dialog opens, a page loads), most of the window changed, and the
     diff is about the size of the snapshot.
3. **The cost and risk are high.**
   - Every element-taking tool's id contract changes, and so do the element cache, D-11's eviction and
     every `el_N` test.
   - RuntimeIds are stable only while an element lives, and apps like the ChatGPT client rebuild their tree
     constantly. A wrong reuse would let `click el_7` hit a different control than the agent saw. That is
     worse than the token saving is good.
4. **Cheaper levers already exist:**
   - `scope:"window"` and `foreground`;
   - `max_elements` and the server-wide `--max-tree-elements`;
   - `find_element` with E-4's filters and `within`, instead of a full re-read;
   - `wait_for` and `assert_element` to check one fact.

## If this is revisited

These are not scheduled. Each is far smaller than E-11.

- **Drop the window list from scoped snapshots.** About 270 tokens of every `scope:window` or `foreground`
  snapshot (and every observation) is the full window list, which the agent rarely needs at that point.
  `window action:list` serves it on demand. This is the cheapest saving found here, but it changes the
  most-called tool's output.
- **An "unchanged" short-circuit.** When an observation is identical to the previous snapshot of the same
  scope (ids masked), return one line saying so, and keep the previous ids valid instead of re-issuing them.
  That needs no RuntimeId, no diff format and no id-contract change. It covers the idle case measured above,
  but not the post-action case.

Revisit E-11 itself only if real transcripts show observations dominating context, for example long runs on
data-grid-heavy apps where a small edit re-sends hundreds of rows. The trigger would be a measurement after
real actions, which this note could not take.
