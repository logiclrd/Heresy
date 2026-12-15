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
