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
- **Observation:** a real E-5 observation was taken three times, 2 s apart, as `sequence` with one
  `wait` step (0.05 s, which injects nothing) and `observe:"foreground"`. That returns exactly the text an
  action tool appends.
- **RuntimeId stability:** a separate read-only UIA walk ran twice per window, 2 s apart, in two forms.
  - **Keyed by structure:** each element keyed by path, control type, AutomationId and name (up to 600
    elements), comparing each key's RuntimeId between the walks.
  - **By RuntimeId set:** the set of RuntimeIds from each walk (up to 2 000 elements), compared directly.
    This form does not depend on names, so a label change cannot hide a surviving element.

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

The table measures `snapshot`, not `observe`. An E-5 observation differs in two ways: it walks the target's
popups (owned windows) too, and it appends a popup-text section of at most 50 lines of at most about 280
characters each.

- **Measured observation:** on this desktop (Chrome foreground, YouTube, no popup open) it was 12 851–13 002
  characters, about 3 250 tokens, with an empty popup section. That is in line with the `scope:foreground`
  snapshot above.
- **These are samples, not bounds.** Across the windows measured, a snapshot ranged from about 1 000 to
  4 400 tokens. Nothing measured here bounds a window outside that set.
  - The element cap limits how many nodes are walked, not how much text they produce. Values are clipped to
    80 characters, but element names are not, so an app with long names (a mail list, a document outline)
    costs more per element than the 80-character average here.
  - An open popup adds its own elements plus up to roughly 14 000 characters of popup text in the worst
    case. No popup was open in these samples.
  - `use_dom` adds page text and was not measured.

### What a diff would remove

- **Repeat with nothing touched:** 8 of the 10 snapshots were byte-identical with ids masked.
  - Claude changed 2 of 136 lines.
  - Task Manager changed 27 of 65 lines (live CPU and memory figures).
  - A diff of an unchanged scope would therefore be close to empty.
- **After a real action (inferred):** the change ranges from a handful of lines (a toggled check box, a
  typed field) to the whole window (navigation, a new dialog). A dialog or page change is the common case
  in the driving loop, and there the diff is as large as the snapshot.

### RuntimeId stability

| App (framework) | Structural keys in both walks | Same RuntimeId per key | RuntimeIds, walk 1 / walk 2 | RuntimeIds in both |
|---|---:|---:|---:|---:|
| Chrome (Chromium) | 289 of 289 | 100 % | 558 / 558 | 100 % |
| Edge (Chromium) | 310 of 310 | 100 % | 299 / 299 | 100 % |
| Claude (Electron) | 441 of 441 | 100 % | 551 / 551 | 100 % |
| File Explorer | 197 of 197 | 100 % | 198 / 198 | 100 % |
| RDCMan (WinForms) | 42 of 42 | 100 % | 43 / 43 | 100 % |
| Task Manager (WinUI) | 40 of 49 | 100 % | 49 / 49 | 78 % |
| ChatGPT | 11 of 344 | 100 % | 320 / 320 | 100 % |

(The two forms ran at different times, so the walk sizes differ slightly.)

- **Idle, RuntimeIds held.** By the direct set comparison, every RuntimeId survived two seconds of idle in
  six of the seven apps.
  - Task Manager kept 78 %: its live process rows were recreated.
  - ChatGPT matched only 11 structural keys in the first form, but all 320 RuntimeIds in the second. Its
    elements survived; their names or positions changed, which broke the name-based keys. An earlier draft
    of this note read that as a tree rebuild, and the direct comparison shows it was not.
- **The structural keys are themselves a finding.** In ChatGPT, almost no element kept the same path, type,
  AutomationId and name for two seconds. That is the identity a person or an agent would use to say "the
  same control", so a RuntimeId-keyed id there would be stable while the thing it labels keeps changing.
- **Idle stability says nothing about re-rendering.** Chromium and XAML virtualisation recreate elements
  after scrolling or a re-render, and a recreated element gets a new RuntimeId, as Task Manager's rows show.
  That was not exercised here (no input).

## Decision: close E-11 unbuilt

1. **The observation is already small on typical apps.**
   - A measured observation was about 3 250 tokens, and window snapshots on seven common apps ranged from
     about 1 000 to 4 400 tokens. These are samples, not a bound: long element names, open popups and
     `use_dom` page text can make one larger.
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
   - RuntimeIds are stable only while an element lives. Lists recreate their rows (Task Manager lost 22 % of
     its RuntimeIds in two idle seconds), and in apps like the ChatGPT client a surviving element's name and
     position change under its RuntimeId. Either way an id can outlive what the agent saw, and `click el_7`
     could act on a control that is no longer the one it read. That is worse than the token saving is
     good.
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
  It needs no diff format. It covers the idle case measured above, but not the post-action case.
  - **Caveat:** identical text does not mean the same elements. Each `el_N` holds a cached UIA element, and
    a control recreated with the same name, type and bounds (Task Manager's rows, a re-rendered list)
    prints the same line while the old id points at a dead or different element. So keeping the old ids
    valid would extend the snapshot-lifetime contract ("ids are valid until the next snapshot"). It would
    need at least a RuntimeId match per kept id, and a review of that contract, before it is safe. Without
    that, the short-circuit could only say "nothing changed" and still issue fresh ids, which saves less.

Revisit E-11 itself only if real transcripts show observations dominating context, for example long runs on
data-grid-heavy apps where a small edit re-sends hundreds of rows. The trigger would be a measurement after
real actions, which this note could not take.
