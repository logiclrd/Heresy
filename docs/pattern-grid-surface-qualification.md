# UI4b native qualification — owner runbook

Use the published production-cutover head of draft PR #159. Record exact
`git rev-parse HEAD`, Release version, OS/windowing/font/DPI/theme, effective
viewport and audio configuration; distinguish VM/remote access. No native
result is inferred from the headless tests. See the UI4b Step Specification
and [UI4a runbook and reference evidence](pattern-editor-realization-cost.md)
for the historical matched trial definitions and safety protocol. No song
or private trace should be committed.

## T4 — Linux comparative performance

First build, then prepare the private disposable fixtures:

```sh
git rev-parse HEAD
git submodule update --init --recursive
dotnet build Heresy/Heresy.csproj -c Release
exe=$(dotnet msbuild Heresy/Heresy.csproj -p:Configuration=Release -getProperty:TargetPath)
exe=${exe%.dll}
dir=$(mktemp -d "$HOME/ui4b.XXXXXXXX")
sha256sum /path/to/Heresy_Q1_RowMutation.hm.json
# expected fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4
cp /path/to/Heresy_Q1_RowMutation.hm.json "$dir/original.hm.json"
python3 tools/ui1_fixture_variants.py "$dir/original.hm.json" "$dir/variants"
python3 tools/ui4_fixture.py "$dir/dense-8.hm.json" --repeats 1 --width 8 --density dense
python3 tools/ui4_fixture.py "$dir/dense-4.hm.json" --repeats 1 --width 4 --density dense
```

Match UI4a: Ubuntu 26.04 KDE X11, client 1920×1128, actual grid viewport
1920×904 DIP if attainable; SDL3 native push, elastic 60 ms, 48 kHz stereo,
default speaker processing. No editor pause/GC overrides. Do not save changes.

Run **T4a** original A standalone (128×8) and **T4b** no-effects A standalone
(`variants/dense-no-effects.hm.json`); three fresh launches each if safe.
**T4c** only after A is verified: `variants/scaled-occurrences.hm.json`,
open first A order in root A/B/A/B/A (400×8); stop on any unsafe behavior.
**T4d** generated dense-8 root order, full viewport and half viewport
width (same height/DPI/visible fixture, new process per trial); then
dense-4 full viewport. **Do not** jump directly to 1024/4096 native tiers.
Those require separate owner agreement after measured safe results.

Use UI4a's monitored loop, with a fresh label per trial (`t4a-1`, etc.):

```sh
label=t4a-1
HERESY_UI1_CSV="$dir/$label.csv" "$exe" >"$dir/$label.stdout" 2>&1 &
pid=$!
echo "Heresy PID: $pid"
( for ((i=0;i<170;i++)); do
    [[ -r /proc/$pid/status ]] || exit
    printf '%s ' "$(date +%s.%N)"
    awk '/^Vm(RSS|HWM):/{printf "%s%s KiB ",$1,$2}' /proc/$pid/status
    awk '/^MemAvailable:/{printf "%s%s KiB\n",$1,$2}' /proc/meminfo
    sleep 1
  done
  if kill -0 "$pid" 2>/dev/null; then
    kill -TERM "$pid" 2>/dev/null || true
    sleep 5
    kill -KILL "$pid" 2>/dev/null || true
  fi
) >"$dir/$label.rss.txt" &
monitor=$!
# Load the correct fixture and perform the actions below; close normally.
wait "$pid"; wait "$monitor"
tail -5 "$dir/$label.csv"
python3 tools/ui4_analyze.py "$dir/$label.csv" >"$dir/$label.summary.json"
```

For each reference: load module, leave Pattern editor closed, wait for all
compilation/progress idle and two seconds quiet baseline. Open target,
wait 3 s after usable focus/render; back out, wait 3 s; reopen exact target,
wait 3 s, back out, wait 3 s; close normally. Note module-loaded, first
opened, post-close and reopened RSS/HWM sample times separately. Preserve
the CSV footer and actual dimensions. Late compositor presentation is not
measured by the first collection milestone. Do not conflate first-process
JIT or module load with warm editor opening.

**T4e** in separately labelled small safe trials: repeat opening, move cursor
up/down 20 times at rest, use key repeat briefly, wheel 10 rows each
direction, drag each scrollbar thumb to the far extent and back, resize
to expose half a row/channel, rapidly alternate scroll directions, then
cursor navigation again. With Follow off, scroll away from cursor and
verify focus is retained; navigate one row to reveal it. Exercise
prefix/ghost and same-instance reuse if reachable (report if not). Repeat
one matched original A smoke with `env -u HERESY_UI1_CSV "$exe"`.
Separate measurement of open from warmed gestures to avoid filling the
fixed journal. Never deliberately saturate memory or reproduce a hang.
Stop if input/close blocks, elapsed time becomes multi-second, RSS increase
approaches 1 GiB above module baseline, or memory pressure grows; note
censored tier/reason and preserve flushed prefix, do not escalate.

Return CSV/RSS/stdout privately (or summary JSON plus raw records if
needed), fixture names, exact revision, viewport measurements and actual
trial count. Verify bounded `EditorSurface` resources and `EditorDraw`
visible cells/headers at fixed viewport as logical extent grows; the
half-width fixture should reduce visible work. Compare original UI4a
Projection→Loaded times, allocation/GC phases, RSS/HWM and warm cursor
scopes; include DrawCollection and FirstCollection rather than shifting
cost into first draw. Tab/shape counts are painter-generation cumulative;
`EditorPrimitives` contains collection-local actual submission sites
(not compositor object counts). An incomplete/dropped journal is not a
complete measurement. No timing or memory thresholds asserted by CI.

## T5 — Linux native correctness

Use disposable copies of original/derived and small generated fixtures.
Run each case independently; report pass/failure and observations.

- **T5a geometry/theme:** compare baseline and current at same font/scale;
  inspect ordinary pitch/octave and lifecycle labels, microtonal suffix,
  [mix], flattened/seek warnings, type badges, inherited Source tint,
  range overlays, row/selection/cursor/playback highlights, ghost columns,
  segment/Script headers. At partial rows and channels, verify no blank
  band, clipped primitive or incorrect hit boundary. Resize both axes,
  scroll without any other action, inspect final row/channel, change
  scale/font if practical, restore initial setting.
- **T5b keyboard/focus:** navigate all field stops, Alt-arrow/Home/End,
  Page Up/Down, Skip, focus return from toolbar and status with Ctrl+Tab
  variants, note/octave/source/volume edits, pending first volume digit
  on navigation vs manual scroll, hold 4/8 audition and release, clipboard
  multi-row selection across invisible coordinates. Check offscreen
  cursor stays logically focused and reveals on navigation.
- **T5c effect/Source:** expanded and collapsed single and multi-effect
  stacks; hover over actual tabs, stationary pointer during cursor moves,
  expanded overhang/reorder and edge scrolling, click-versus-drag and
  capture loss. Invoke actual native menus on empty/populated stacks,
  command picker before/after exact clicked effect, edit native details,
  copy/paste/delete, dismiss with Escape, change/scroll target and cancel.
  Source by Alt+Down and repeated click; anchor near clipped viewport
  edge; choose, clear, dismiss and verify focus return; inspect tooltips.
  Keep preexisting #160 effects/selection UX distinct from regressions.
- **T5d edits/history:** edit an occurrence mirrored elsewhere while
  hidden; scroll to see latest values/annotations; Insert/Delete channel
  and whole row, undo/redo, repeated occurrence identity and selection.
  Record cursor placement separately from known #161 issues.
- **T5e transport/recording:** brief F5/F6/F7, Follow off/on and repeated
  F8/stop/start with manual scroll and resize/preparation indicator.
  Confirm exact occurrence highlighting, script progress/status, StartRow
  prefix initially hidden and reveal only actual visited occurrence on
  recording, no authored StartRow changes. Scroll away while recording,
  return to latest row/notes. Replace editor while playback ongoing and
  stop to verify no stale updates. Audio should be continuous; this is not
  hardware endpoint latency calibration or sustained overload UI5.
- **T5f accessible focus:** using native assistive/automation facilities
  if available, confirm meaningful Pattern grid name, current logical
  occurrence/row/channel/field/value, keyboard access including an
  offscreen logical cursor, focus return from menus, actual text input
  and native editable controls. Report unavailable tooling/limitations
  explicitly rather than marking absent coverage passed.

## T6 — Windows and macOS

Build same revision natively. Use a small generated fixture and, if safe,
the representative small reference. Repeat T5a/b/c (including actual
focus, platform modifier variants and held preview release), ghost/alias
and brief F7/Follow/F8, and T5f. Test normally used DPI/font/theme and a
second scale if practical. Note VM/remote desktop, keyboard and audio/MIDI
routing, effective viewport, and any popup/scroll/automation differences.
No large-tier stress required. Native parity on all three platforms
remains mandatory unless explicitly agreed otherwise.

## T7 — handoff

Keep PR #159 draft. Report automated head/CI, T4/T5/T6 results separately,
known limitations, comparable data and measured residuals. UI4b is not
complete until native qualification and any explicit acceptance exceptions
are resolved; UI5 and #160/#161 remain independent.

## T4a–d receipts — 2026-12-31 (production cutover)

Owner built the exact cutover revision
`48d7c19af1a4ea9b261a6a44cbe5842b8b9df832` in Release, all fourteen
projects succeeded in 100.3 s. Verified original Q1 SHA-256 and all
variant/generator hashes match the intended fixture manifests. Owner
reports "It really is very fast now". The twelve supplied schema-5 CSVs
contain 32,775 records in total, each contiguous with final reserved =
flushed, zero drops and balanced synchronous editor phases. All twelve
stdout files were empty; absence of stderr/diagnostic warnings is not
proof of audio continuity. All first collections and Loaded milestones are
present; most processes do **not** have an observed final HostDetached
and the A/no-effect/400-row trials contain one opening each, not warm
reopens. These are flushed prefixes, not proof of normal shutdown.
Trace and RSS files remain private. Source revision and initial
1920×904 DIP scroll viewport confirmed by journal; other machine/audio
settings assumed comparable pending owner confirmation.

### First-process opening, matched UI4a definitions

Times in milliseconds; each UI4b entry for T4a–c is a median of three
separate first-process instances with observed min–max in parentheses.
UI4a comparisons are its one first-process observation per condition,
not a ratio between matched repeated distributions. P→Load begins at
Projection scope entry and ends at Loaded, not a physical presentation
timestamp. Principal UI MiB is the disjoint Projection + HostConstruct +
install Host + initial Measure/Arrange + LoadedFocus allocation delta,
as in UI4a. DrawCollection is explicitly accounted for separately;
the first draw occurs before Loaded.

| Reference | UI4a P→Load | UI4b P→Load | UI4a Realize | UI4b Realize | UI4a principal MiB | UI4b principal MiB | UI4b first collect ms / MiB |
|---|---:|---:|---:|---:|---:|---:|---:|
| T4a original A (128×8) | 1523.405 | 299.26 (292.32–303.11) | 365.272 | 8.29 (8.16–8.44) | 201.778 | 6.44 (6.42–6.44) | 35.14 / 1.24 |
| T4b no effects A (128×8) | 1447.130 | 306.18 (281.20–326.93) | 318.390 | 8.81 (8.22–10.95) | 163.472 | 6.34 (6.33–6.34) | 21.36 / 0.81 |
| T4c A/B/A/B/A (400×8) | 3745.350 | 272.32 (262.84–279.37) | 990.295 | 9.42 (9.12–9.54) | 627.665 | 12.81 | 37.88 / 1.02 |

P→I / P→FirstLayout / P→FirstCollection medians respectively: original
137.90 / 248.21 / 296.94; no-effects 144.57 / 260.40 / 303.64; expanded
165.70 / 217.39 / 256.60. Initial Measure+Arrange medians 98.89, 104.48,
49.38 ms vs 663.659, 651.098, 1730.701 ms in UI4a. Measured opening
improvement is about 5.1×, 4.7×, 13.8×; disjoint principal allocations
31×, 26×, 49× lower (first drawing adds 0.81–1.24 MiB, not hundreds of
MiB). Realize allocations 0.02, 0.01, 0.04 MiB vs 95.723, 77.480,
297.513 MiB respectively. Projection ~0.87, 0.72, 1.46 ms; existing
warnings/seek/ranges/tints collectively ~12.61, 11.51, 19.59 ms.
Context→Loaded process GC deltas 1/0/0, 1/0/0, 3/2/1 in every
corresponding run, versus UI4a 32/22/4, 25/15/3, 89/63/5. This is
process-wide, not an attribution of individual collections to a thread.

First-Loaded managed estimates 26.7–26.8, 22.1–22.3, 25.7–25.8 MiB vs
UI4a 174.75, 141.33, 526.38 MiB. External peak HWM ranges
251.99–304.44, 243.44–271.88, 258.14–299.64 MiB vs historical 500.60,
394.88, 858.13 MiB; different trial durations/actions and sampled HWM
make these coarse, not isolated retained grid bytes. Only T4a-1 and
T4d-1/T4d-3 demonstrated observed host detachment followed by further
state; no forced GC or inferred post-close reclamation.

### Actual native paint work

Initial collection (same across all three repeats of each condition):

| Condition | Logical cells | Extent (DIP) | Cell sites | Column / row / banner sites | Retained cell / effect descriptors | Fill / rounded / text line submissions |
|---|---:|---|---:|---:|---:|---:|
| T4a | 1024 | 2518×3612 | 224 | 8 / 32 / 0 | 224 / 161 | 1160 / 210 / 1162 |
| T4b | 1024 | 2518×3612 | 224 | 8 / 32 / 0 | 224 / 0 | 1160 / 49 / 839 |
| T4c | 3200 | 2518×11378 | 217 | 8 / 31 / 1 | 217 / 156 | 1120 / 205 / 1117 |
| T4d dense 8 | 1024 | 2518×3642 | 217 | 8 / 31 / 1 | 217 / 186 | 1122 / 372 / 1175 |
| T4d dense 4 | 512 | 1286×3642 | 124 | 5 / 31 / 1 | 124 / 124 | 667 / 248 / 773 |

The Sequence banner consumes some view height, hence 217 rather than 224
visible cells for T4c; there is no 3.125× increase from unseen extent.
Column-header sites include the row-number corner where applicable.
Across T4a–c scroll/other activity, maximum retained cell descriptors
264/238/256; maximum retained effect descriptors 238/0/238, historical
cache UTF-16 units 495/459/693 (not all glyph/layout memory), indexed
bands 2/2/11. Native anchor observations 0 except max 1 in T4c-3.
A single logically required generation of normal-banner shapes is
separately retained. No real off-view cell controls are present.
Submission counts are instrumentation at actual call sites, not exact
Avalonia compositor object counts.

Excluding first collection, per-trial median DrawCollection time ranged
1.06–1.17 ms (original), 0.66–1.66 ms (no effects), 0.87–2.91 ms
(expanded), with respectively 49–135, 60–272, 68–445 samples. Largest
individual warm collection 10.69/17.49/14.36 ms. Median UI allocation
per warm collection ranged 155,872–167,592; 78,712–103,676;
154,944–170,128 bytes. Even a stationary render collects visible Avalonia
drawing work; this is not an allocation-free rendering claim. The shape
and descriptor counters frequently remain unchanged between successive
collections, but scrolling/new content can create descriptors; cumulative
total is not retained inventory. Existing cursor handler timing is
separate: T4b-3 Down samples n=20 median 0.144 ms; T4c-3 combined
Up/Down n=17 median 0.113 ms, max 25.762 ms, with no calibrated input
or display latency claim. Further phase/gesture comparison in T4e.

T4d-1 and -2 both initially opened the 128×8 dense root at full
1920×904 DIP (Loaded 239.59/225.38 ms). T4d-1 later opened dense 128×4
(23.58 ms, different fixture in already-running process). T4d-3 opened
128×4 cold (222.77 ms), then its topology changed to six channels, then
opened 128×8 while warm (44.07 ms). These later openings are not matched
same-fixture warm-reopen trials. **No trace records a 960-DIP width**;
owner confirms T4d-2 was intended to be half-width and will repeat.
Dense four-channel extent differs from UI4a's reported 1920-DIP minimum
because the new surface extent is the actual 1286-DIP content; ScrollViewer
viewport is still 1920. No native tiers beyond 400 rows attempted.

### Outstanding

T4a–c first-process comparisons and T4d full-width logical width control
provide strong evidence of removed realization cost and bounded visible
work. T4d half-width, matched quiet warm reopens (one per condition
sufficient as a follow-up), explicit diagnostics-disabled smoke and
T4e gesture/retirement coverage still pending. No calibrated physical
latency, audio-underrun or absolute memory claim. T5/T6 physical
qualification pending.

Owner reported intermittent Ctrl+Q routing failure outside Source,
Alt+D/Alt+L on Octave, and Source keyboard arrow selection immediately
closing the list. Previous native grid had the same octave tracker-key
suppression and Source selection-change commit; Ctrl+Q and Alt+D can
be swallowed by unqualified physical-key suppression on Octave. Alt+L has
no direct matching suppressed piano key on US-QWERTY, but on Dvorak
logical L is physical P, which the tracker does suppress. The routed
regression checks both physical identities; actual native keyboard
layout remains to be confirmed.
Owner authorized correcting Source selection to provisional navigation,
Enter acceptance, Escape cancellation and immediate mouse click
acceptance. Physical recheck required, including Ctrl+Q from all field
stops and if intermittent issue recurs opt-in `HERESY_KEYBOARD_TRACE=1`.

The follow-up restricts octave suppression to actual tracker input
(no Ctrl/Alt/Meta) and preserves the physical note/digit behavior.
The Source flyout focuses its preselected realized list item on opening,
treats list selection as provisional, accepts Enter or an actual left
click on an item (including an already highlighted item), and cancels on
Escape/light dismiss. Explicit commit still validates the current popup
and logical target identity. Headless coverage uses actual routed ListBox
navigation from the selected item established by popup focus, and raw
headless pointer clicks; raw simulated keyboard ingress at the separate
headless popup root did not reliably deliver events, so physical keyboard
navigation must be retested. Preceding cutover CI run 52875791531 passed
Release build/tests, Linux ARM64 and three other native jobs, with
macOS ARM64 cancelled (overall run marked failure, no failing executed
job observed). Follow-up CI remains required.

## T4a–d follow-up receipts — 2026-12-31

The owner confirmed that the three reported interaction fixes work
natively after pulling `1a0e19e2877c6fc098d78dcedd921a5089993e9e`.
The earlier intermittent Ctrl+Q was plausibly on the Octave focus stop;
no remaining failure reported. This is a physical recheck of those
specific findings, not the full T5/T6 acceptance. CI run
[53028200800](https://github.com/logiclrd/Heresy/actions/runs/53028200800)
on that implementation revision passed all six jobs, including full
Release build/test and macOS ARM64.

Four additional schema-5 journals (13,538 total contiguous records,
all reserved = flushed, zero drops, fully balanced editor phases) and
four RSS monitor logs were supplied privately. The half-width trial was
performed on the original cutover
`48d7c19af1a4ea9b261a6a44cbe5842b8b9df832` (the upload failed on the
preceding turn and was resubmitted), the three warm-opening trials on
`1a0e19e2877c6fc098d78dcedd921a5089993e9e`. No renderer changes were
made between those revisions. These close the missing T4a–d measurements.

### Same-process warm reopen

Each of the three journals at 1920×904 DIP contains one cold-process
opening and **two** subsequent new editor instances of the same
reference, with FirstLayout, FirstCollection, Loaded, history end,
detach and host detach observed for all nine openings. No exact
same-instance reuse event is present; this is reconstruction in a warm
process, not reuse of one editor object. No raw traces committed.

| Reference | UI4a warm P→Loaded (ms, n=1) | UI4b first (ms) | UI4b warm 1 / 2 (ms) | Warm principal UI allocation 1 / 2 (MiB) | Warm first draw 1 / 2 (ms) |
|---|---:|---:|---:|---:|---:|
| T4a original A | 881.028 | 275.882 | 24.391 / 24.906 | 5.589 / 5.579 | 1.449 / 1.387 |
| T4b no effects | 873.010 | 271.203 | 34.966 / 18.052 | 5.509 / 5.496 | 1.230 / 1.079 |
| T4c A/B/A/B/A | 3240.761 | 285.658 | 43.676 / 69.319 | 12.106 / 12.094 | 1.925 / 2.487 |

Ratios of the one historical warm P→Loaded value to the median of the
two present warm observations: 35.7×/32.9×/57.4×. Tiny n, not a
distribution or physical latency measurement. First drawing adds
0.921/0.736/0.900–0.901 MiB respectively in the warm observations;
historical principal warm allocations were 195.273/157.175/603.411 MiB.
Warm Realize itself is 0.052–0.094/0.048–0.079/0.185–0.193 ms with
0.0128/0.0128/0.0288–0.0289 MiB allocated. Initial Measure+Arrange warm
10.652/15.875, 23.657/10.124, 15.928/11.855 ms; the expanded trial
still has logical analysis and GC/scheduling variation. Context→Loaded
GC deltas on the two reopens respectively: 0/0/0 and 1/0/0 for A;
1/0/0 and 0/0/0 for no effects; 1/0/0 and 2/1/0 for expanded.
All three openings per reference produce the identical first collection
site/primitive counts previously recorded. During warm scroll activity
maximum retained cell count across these nine instances is 264;
maximum effect count 171; scroll offsets differ by trial. No virtual
descriptor accumulation with logical height is observed.

External sampled HWM 262.55/253.30/281.39 MiB for the respective whole
process runs; HostDetached WS after first, second and third openings
252.46/257.60/262.38, 240.75/248.25/253.16, 257.19/266.28/281.16 MiB.
Managed estimates vary with collections and ongoing allocations.
Observation is finite and process-wide; neither immediate RSS return
nor indefinite absence of leaks is proven. Do not force GC.

### T4d true half-width

The half-width journal reports exclusively 960×904 DIP. The 128×8
dense root opened cold (P→Loaded 269.511 ms), then 128×4 opened within
the already-warm process (55.564 ms); these timing samples are not a
controlled cold-vs-warm width comparison. Full extent remained
2518×3642 and 1286×3642 DIP respectively. Native initial work:

| Fixture / viewport | Cell sites | Column / row / segment sites | Retained cell / effect | Fill / rounded / line submissions |
|---|---:|---:|---:|---:|
| 128×8, 1920×904 (earlier trials) | 217 | 8 / 31 / 1 | 217 / 186 | 1122 / 372 / 1175 |
| 128×8, 960×904 | 93 | 4 / 31 / 1 | 93 / 93 | 474 / 186 / 588 |
| 128×4, 960×904 | 93 | 4 / 31 / 1 | 93 / 93 | 474 / 186 / 588 |

The width cut reduces visited cells 57.1%, visible effect/rounded
submissions 50%, and text-line submissions 50.0%. At identical
half-width, 512 vs 1024 logical cells produces *identical* initial
collection work, including shaped-layout creation count 42. For both
half-width instances the maximum retained cells/effects across the
observed scroll activity is 99/99, despite total logical cell count
differing twofold; full vertical scrollbar range 2738 DIP was reached
in both. Horizontal offsets observed 0–18/0 DIP only (not far extent
coverage). First collect allocation for dense 8 is 0.494 MiB versus
~0.85 MiB in earlier full-width cold opens. Warm draw collection median
0.481 ms/68,472 allocated UI bytes (238 samples, max 2.263 ms) versus
1.079–1.137 ms/142,656–164,416 bytes in earlier dense-8 initial editor
runs at full width (75–127 samples). Density and viewport match; actual
gestures, process/JIT state and schedule differ, so these are useful
observations, not a controlled latency ratio. The dense-4 half-width
warm median is 0.413 ms/80,136 bytes (152 samples, max 1.466 ms).
External sampled HWM 300.08 MiB for the two-fixture process; second
detach was not captured. No extrapolation beyond tested tiers.

**T4a–d passed.** Continue T4e gesture/retirement and
diagnostics-disabled smoke (prior traces include considerable scrolling
but not explicit evidence of every specified gesture, particularly
resize, drag to far horizontal extent, prefix/ghost and focus/reveal);
T5 Linux and T6 Windows/macOS native acceptance remain outstanding.

## Final native qualification and acceptance — 2027-01-02

The owner completed the remaining testing and explicitly accepted closure
with the outstanding framework-dependent accessibility/keyboard exceptions
below. The earlier outstanding lists above are historical snapshots, not
current blockers. Tests were performed on successive implementation
revisions; there is no claim of a full repeat of every native gesture
on the last code commit.

### T4e and T5 (Linux/KDE)

The owner supplied the private T4e schema-5 CSV and sampled RSS log.
This was a finite warm gesture/retirement exercise (approximately 151 s,
23.9k records, zero reported trace drops). Warm DrawCollection median
was approximately 0.76 ms (maximum approximately 10.83 ms), with
approximately 83 KiB median allocated UI bytes per collection; sampled
process HWM approximately 318 MiB. These figures characterize this
particular run only. They do not establish end-to-end latency,
zero allocation, indefinitely bounded process working set or audio
underrun immunity. The trace includes changed viewport geometry and
visible work; it is not a per-gesture physical timing oracle.
The explicit evidence for quiet same-instance reuse and a separate
diagnostics-disabled T4e smoke is not independently recorded; the
owner accepts overall completion and deterministic lifetime coverage
remains in the test suite.

T5a–e completed with pass: visual and field parity, overlays and
highlights, headers and endpoints, both-axis resizing and scrolling,
keyboard field stops/page/channel navigation, Skip, focus return,
editing (including pending volume digit), held preview, offscreen
cursor/reveal, single/multiple expanded effects and transient menus,
native details, clipboard/undo/redo, Escape/Source picker, tooltips,
simultaneous visible aliases (including channel/row mutations),
F5/F6/F7 occurrence targeting and Follow. The owner also verified the
earlier modifier/Source fixes; intermittent Ctrl+Q was no longer
reproduced.

T5f was exercised through KDE Accessibility Inspector and a direct
AT-SPI D-Bus monitor. The grid is one focusable surface, with a
current accessible name, not a per-cell visual or automation tree.
Name change messages arrive immediately on each changed cursor
selection; the inspector imports those into its tree rather than
listing them in the Events view. Application.Name is now Heresy.
Orca does **not** speak the cursor-change notifications in the
currently shipped Avalonia version. This is an accepted **non-pass**
for speech, not a claim that publishing Name changes demonstrates
speech. Linux requests Assertive live announcements; the framework's
AT-SPI announcement support (Avalonia
[#22863](https://github.com/AvaloniaUI/Avalonia/pull/22863)) is upstream
and not in the version used here. Requalify with Orca after using a
release that includes it. The final Linux automation window peer
supplies a plain hyphen to the accessible name while preserving the
visual em dash; the owner physically confirmed this works.

### T6 (macOS and Windows)

macOS T6-a–f complete. Visual/ordinary keyboard and mouse focus
operations, Skip, cursor reveal and VoiceOver contextual speech
were exercised. Reveal calculations exclude actual overlay scrollbar
space without changing draw/scroll extent. The owner added a
debug-only launchable macOS app bundle to make accessibility
inspection possible. VoiceOver sometimes initially says “updated
items” and subsequently enumerates them after a delay; focus entry
can duplicate the full contextual description. Follow-up contextual
speech tests passed apart from this verbosity.

Two accepted **non-passes** for macOS keyboard input:
- Option+D/L on Dvorak may be translated to the QWERTY physical
  key rather than the intended logical key. The corresponding
  QWERTY key triggers the command; the owner verified its cause and
  the fix in Avalonia ControlCatalog.Desktop using upstream PR
  [#23418](https://github.com/AvaloniaUI/Avalonia/pull/23418).
- Control+Tab/Control+Shift+Tab cannot leave the grid: the Tab
  KeyDown never reaches the root tunnel or the MainWindow handler.
  Ordinary Tab into the grid and mouse focus transfer work.
  Known upstream issue
  [#23186](https://github.com/AvaloniaUI/Avalonia/issues/23186)
  was already tracked by PR #115; retain the existing policy of
  waiting for an upstream fix rather than inventing a KeyUp shortcut.

T6 Windows completed. Narrator initially repeated the framework's
zero-row/zero-column DataGrid description after every movement.
The Windows-only Custom role/localized control type now says
“pattern grid”; the owner verified the changed readout and the
spoken word “sharp”. Visual ASCII # and the original note split
geometry are restored on all platforms; speech is independently
formatted, using the word “sharp” rather than assuming a Unicode
music symbol will be pronounced. Contextual announcements distinguish
focus entry, field, effect, channel and row changes, and bounded
effect-stack summaries. The stable full context remains available
as HelpText; no per-cell automation peer tree or audio-path change
was introduced. Windows and macOS native tests are complete, with
the macOS exceptions above explicitly accepted.

### Final automated qualification and handoff

Final code revision
`d375fed0cd313fc3c0e548010d22f54e10dbdc46` passed all six jobs in
[CI run 53271744057](https://github.com/logiclrd/Heresy/actions/runs/53271744057):
Debug and Release builds, six NUnit assemblies (6,997 tests:
6,974 passed, 23 skipped, zero failures; UI 2,529 passed, five
skipped), Linux ARM64 and Windows/macOS x64/ARM64 native build/smoke
jobs. These automated platform jobs are not substitutes for the
native manual accessibility checks. The skips are reported, not
counted as passes. The subsequent qualification-record update is
documentation-only.

**UI4b qualification is complete with owner-accepted exceptions.**
Keep PR #159 draft for Arc Direction. Do not merge, close the arc,
or commence UI5 as part of this handoff. Requalify the three
framework-dependent non-passes when a suitable Avalonia release
lands. UI5 integrated performance/overload work remains necessary;
#160/#161 and suspended Q1 work remain independent. No raw private
trace, recording, or fixture is committed.
