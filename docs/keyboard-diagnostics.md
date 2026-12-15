# Keyboard diagnostic workflow

Opt in at process launch:

```sh
HERESY_KEYBOARD_TRACE=1 dotnet run --project Heresy -c Release
```

The trace is observational only. It logs KeyDown/KeyUp at TopLevel tunnel
and bubble stages even for already handled events, and entry into
MainWindow.OnKeyDown plus recognized file commands. It includes logical
and physical key, modifiers, handled status, source/focus/root types.
It does not log TextInput or document text, but key identifiers can
reveal typed input; use an empty test document and disable after testing.
No private Avalonia API or native key hook is used at this stage.

On macOS, with an empty song and main window active:

1. Click a song-tree row (or empty tree), then press O without a modifier,
   Control+O, Command+O, Control+N, Command+N. Cancel any opened picker.
2. Repeat in a focused Pattern editor; compare F5/F8 or another known
   working tracker shortcut. Use an empty test song.
3. Repeat Control+S and Command+S in a focused Script editor with a
   test document; observe whether the source or document save is invoked.
4. In an ordinary modal editor, compare Ctrl/Command and Escape routing.
5. Press Command+Q last, using an unsaved test song only if prepared to
   dismiss its save prompt. Record whether a key event is logged.

Interpretation: a routed event already handled at the root tunnel can
have been consumed by an earlier KeyBinding; handled bubble indicates
some earlier routing handler consumed it. Root class handler order
matters; compare MainWindow.OnKeyDown and file-command trace. No routed
event is evidence only of absence at this observation layer, not proof
of OS interception. If needed add a separate raw/native diagnostic
after examining actual results.

Do not remap modifiers or alter editor precedence in the diagnostic
slice. Windows/Linux behavior must remain unchanged.

## K1 result and K2 application modifier policy

Owner's VMware macOS guest uses Dvorak: logical O / physical S is
correct. Both physical Ctrl and remapped Caps Lock initially delivered
Meta; macOS Modifier Keys had Control remapped to Command as well.
After restoring Control, Ctrl+O opens the file picker. No lost-event
or routing defect established. Command+Q may be the native app menu.

K2: File menu New/Open/Save/Exit uses logical N/O/S/Q with Command on
macOS and Control elsewhere. Displayed gestures and command dispatch
share ApplicationShortcutKeys. Script source Save precedence follows
the same primary modifier (including direct editor shortcut handling);
tracker-specific Control bindings, CUA aliases, and other editing
shortcuts are unchanged in this slice. Test actual menu labels, both
modifiers, source save vs document save, native Quit and modal focus.
Audit remaining application/edit gestures separately before expanding
policy; no global Control-to-Meta event translation.

## K3 final policy (owner decision)

All Heresy-authored Control-letter and Control-digit shortcuts use Command on macOS and
Control elsewhere, including additional Alt/Shift modifiers. This
includes object/song history, Pattern clipboard, playback follow and
chord type selection, and Instrument tone-grid Select All. Preserve
logical-key and physical-key distinctions: playback follow and chord
selection already use physical letter positions; chord tone toggles use
physical top-row digits. No global event rewrite.
Non-alphanumeric gestures remain literal, including Ctrl+Tab, Ctrl+Arrow,
Ctrl+Home/End, Ctrl+Page Up/Down, Ctrl+Delete, Ctrl+Enter,
Ctrl+Alt+Escape/keypad operators/punctuation, and Control-modified envelope
pointer drags. Digit keys include numeric keypad digits if a future
shortcut uses them; keypad arithmetic operators are not digits. IBM CUA aliases (Ctrl+Insert,
Shift+Insert, Shift+Delete) remain literal for external PC keyboards;
standard Apple keyboards have no Insert key. Avalonia-owned text
operations are not replaced. Pattern clipboard and grid select-all no
longer accept an arbitrary Control-or-Meta modifier: alphanumeric shortcuts
require the platform primary modifier; Delete requires literal Control.
Update runtime hints; native menu plus-separator cosmetics accepted
pending [Avalonia #23224](https://github.com/AvaloniaUI/Avalonia/pull/23224).

### K3 manual acceptance (macOS)

- A1–A13: Command+Z / Shift+Command+Z, with Command+Y as additional
  Redo alias. Song tree object creation, Pattern note, Data Sequence row,
  Data Instrument tone, Script Pattern/Sequence source, Script Instrument
  expression, Script Envelope source, node Envelope, Synth graph,
  Synth-hosted Envelope, Filter, Sample modal loop boundary, and exhausted
  local history (no song-level fallthrough). Also exercise invalid/pending
  numeric drafts and text caret ownership where applicable. Verify hints.
- A14: nested Instrument Filter configuration dialog (both Data and Script
  Instrument hosts): Command+Z undoes a focused draft and local edits;
  Shift+Command+Z and Command+Y redo. Parent remains unchanged until accept.
- B1–B8: Command+A/C/X/V in ordinary TextBox, Script source, Script
  expression; CUA aliases in Script source and expression if the keyboard
  supports Insert/Delete; Pattern block copy/cut/merge and Shift+Command+V
  overwrite; Command+A Instrument tone rows (exclude insertion draft).
  Verify actual clipboard data, not merely handled events.
- C1: Command+F at physical F toggles playback follow once per press;
  Control+F does not. Keypad Decimal/Scroll Lock unchanged where available.
- C2: Command+Option+physical Z/X/C/V/B/N/M chooses chord types;
  Control+Option+letters do not. Command+Option+physical 1–9 toggles
  chord tones (Control+Option+digits do not); verify actual enabled tones.
  The remaining chord operations use literal Control+Option: Escape exits,
  Minus rotates first tone to end, Shift+Equal rotates last to beginning,
  Equal enables all, keypad Multiply/Divide add/remove a tone. Verify
  exact modifier distinction and enter a chord to verify its tones.
- C3: Ctrl+Tab and Ctrl+Shift+Tab retain Pattern focus traversal. Do not
  attempt Command+Tab as a Heresy gesture (OS application switching).
- C4: Ctrl+Arrow and Ctrl+Home/End retain Instrument grid navigation,
  selection and focus semantics; verify Shift variants where applicable.
- C5: Ctrl+Delete clears marked Pattern block; Command+Delete does not
  invoke this operation. Ctrl+Enter in native effect editor still applies.
- C6: Pattern Ctrl+Up/Down changes the current Source selection;
  Ctrl+Home/End moves to the tracker corners; Ctrl+Page Up/Down moves to
  the first/last row of the current Pattern (repeat at boundaries).
- C7: Control-modified Envelope node drags bypass value clamping; test
  pressing/releasing Control during a captured drag. Ctrl+Enter remains
  suppressed in ordinary focus-scoped Apply fields/dropdowns.

On macOS, Ctrl+Arrow may conflict with system Mission Control/Spaces,
Ctrl+click with contextual click, and Ctrl+Option with VoiceOver when
active. Test native delivery before changing any of these bindings.
The punctuation/operator family remains literal pending owner review.

Repeat K2 and representative Windows/Linux history, clipboard, chord,
and navigation tests. Portable tests cover both platform modifier
policies; physical device, native control, and AvaloniaEdit behavior
still requires owner qualification. No claims about raw keyboard input
beyond observed routing evidence.
