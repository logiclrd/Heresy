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
slice. Windows/Linux behavior must remain unchanged in the diagnostic slice.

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

Heresy-authored Control-modified commands and pointer gestures normally use
Command on macOS and Control elsewhere, preserving additional Alt/Shift
modifiers and logical/physical key identity. This includes letters, digits,
punctuation, keypad operators, arrows, Home/End, Page Up/Down, Delete,
Enter, and the Envelope value-clamp bypass during a node drag.
The two deliberate literal exceptions are Ctrl+Tab/Ctrl+Shift+Tab focus
traversal (Command+Tab is system application switching) and IBM CUA aliases
(Ctrl+Insert, Shift+Insert, Shift+Delete). Standard Apple keyboards lack
Insert; physical CUA tests may require an external PC keyboard.
Avalonia/AvaloniaEdit-owned text operations retain their native conventions.
No global event rewrite; exact command modifiers reject the other primary
and unexpected modifiers. All chord commands use the physical keys and
the same primary+Alt family. Top-row 0 exits chord mode on every platform,
replacing Ctrl+Alt+Escape entirely; Alt+0 alone still sets Skip to zero.
Do not use Command+Option+Escape (Force Quit), Ctrl+Alt+Backspace (X server
termination where enabled), or Backquote as substitute exit bindings.
Future MIDI Ctrl+Space/Ctrl+Shift+Space proposals require separate
macOS design before implementation (Spotlight/input source conflicts).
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
  With Command+Option held, Minus rotates first tone to end, Shift+Equal
  rotates last to beginning, Equal enables all, keypad Multiply/Divide
  add/remove a tone, and physical 0 exits chord mode. Verify each action,
  including that Alt+0 alone changes Skip rather than exits. Verify single
  note entry after exit and chord entry after reselecting a type. The old
  Escape chord is removed; do not physically invoke system Force Quit or
  other OS-reserved sequences to test rejection (covered in pure tests).
- C3: Ctrl+Tab and Ctrl+Shift+Tab retain Pattern focus traversal. Do not
  attempt Command+Tab as a Heresy gesture (OS application switching).
- C4: Command+Arrow and Command+Home/End retain Instrument grid navigation,
  selection and focus semantics; verify Command+Shift+Home/End extends a
  cell-focused row range. Test focus-only navigation from within a text
  field and open popup ownership, including caret bypass. Literal Control
  must not invoke Heresy's adapted navigation where delivered.
- C5: Command+Delete clears marked Pattern block; Command+Enter applies or
  inserts in native effect editor, including multiline focus and validation.
  Literal Control must not invoke these Heresy commands.
- C6: Pattern Command+Up/Down changes the current Source selection;
  Command+Home/End moves to tracker corners; Command+Page Up/Down moves
  to first/last row of current Pattern (repeat at boundaries).
- C7: Command-modified Envelope node drags bypass value clamping. Test
  holding Command from the initial pointer press and pressing/releasing
  it during a captured drag with a stationary pointer; release restores
  clamp, final mouse release commits once. Literal Control is not the
  bypass on Mac (Control-click may be native secondary click).
  Command+Enter remains suppressed in ordinary focus-scoped Apply
  fields/dropdowns, not a general Apply shortcut.

Use the routed trace if platform delivery or focused-control precedence
is unclear. On compact Apple keyboards Home/End/Page Up/Down and keypad
operators may require Fn combinations or external keys; distinguish
unavailable physical input from a failed test. Verify both sides of the
primary modifier where available.

Repeat K2 and representative Windows/Linux history, clipboard, chord,
and navigation tests, including Ctrl+Alt+0 replacing Ctrl+Alt+Escape
on those platforms. Portable tests cover both platform modifier
policies; physical device, native control, and AvaloniaEdit behavior
still requires owner qualification. No claims about raw keyboard input
beyond observed routing evidence.
