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
