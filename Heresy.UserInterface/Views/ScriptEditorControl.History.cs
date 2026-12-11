using System;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit.Editing;

using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

public sealed partial class ScriptEditorControl
{
    private SongDocument _scriptHistoryDocument = null!;
    private EditorHistorySession<ScriptEditorHistoryState>? _scriptHistory;
    private string _historyBuffer = string.Empty;
    private ScriptEditorHistoryState.TextSelection _beforeTextSelection;
    private bool _historyEnded;
    private bool _historyProjecting;
    private bool _historyFaulted;
    private bool _dispatchingNativeClipboard;
    private EditorEditBoundary _textUpdateBoundary;
    private uint _scriptHistoryRevision;
    private Button? _historyRootButton;
    internal Button? HistoryRootButtonForTesting => _historyRootButton;
    internal readonly TextBlock _rootStatus = new();

    private void RefreshScriptRootStatus()
    {
        if (_sequence is null || _historyRootButton is null) return;
        bool isRoot = _workspace.Document.RootSequenceId == _sequence.Id;
        _rootStatus.Text = isRoot ? "● Song root" : "○ Not song root";
        _historyRootButton.IsEnabled = !isRoot;
    }

    public bool CanUndo => !_historyEnded && (HasLayoutDraft || (!_historyFaulted && _scriptHistory?.CanUndo == true));
    public bool CanRedo => !_historyEnded && !HasLayoutDraft && !_historyFaulted && _scriptHistory?.CanRedo == true;
    public event EventHandler? HistoryStateChanged;
    private void NotifyScriptHistory()
    {
        RefreshScriptRootStatus();
        HistoryStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void InitializeScriptHistory()
    {
        _scriptHistoryDocument = _workspace.Document;
        _historyBuffer = _source.Text ?? string.Empty;
        _scriptHistoryRevision = _scriptHistoryDocument.DocumentRevision;
        // Native text edits remain AvaloniaEdit operations (including grouped
        // clipboard/selection replacements); its Undo stack is not a second
        // history tier. The application owns all Undo/Redo commands.
        _source.Document.UndoStack.SizeLimit = 0;
        _source.Document.UpdateStarted += OnScriptTextUpdateStarted;
        _source.Document.UpdateFinished += OnScriptTextUpdateFinished;
        BindClipboardHistory(AvaloniaEdit.ApplicationCommands.Cut, cut: true);
        BindClipboardHistory(AvaloniaEdit.ApplicationCommands.Paste, cut: false);
        _source.TextArea.LostFocus += (_, _) => FlushScriptHistory();
        AddHandler(InputElement.PointerPressedEvent, OnScriptHistoryPointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.KeyDownEvent, OnScriptHistoryKeyDown,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        if (_rowCount is not null)
            _rowCount.PropertyChanged += OnLayoutDraftChanged;
        if (_channelCount is not null)
            _channelCount.PropertyChanged += OnLayoutDraftChanged;
        _reference.SelectionChanged += (_, _) => FlushScriptHistory();
        _followPlayback.IsCheckedChanged += (_, _) => FlushScriptHistory();
    }

    private string LiveAppliedSource => _pattern?.Source ?? _sequence!.Source;

    private void VerifyScriptTarget()
    {
        if (!ReferenceEquals(_scriptHistoryDocument, _workspace.Document)
            || !_scriptHistoryDocument.TryGet(ScriptObject.Id, out SongObject? live)
            || !ReferenceEquals(live, ScriptObject))
            throw new InvalidOperationException("The Script editing session is no longer current.");
        if (!string.Equals(LiveAppliedSource, _appliedSource, StringComparison.Ordinal))
            throw new InvalidOperationException("Script source changed elsewhere. Reopen this editor to reload.");
    }

    private ScriptEditorHistoryState.TextSelection ReadScriptSelection(int length)
    {
        int caret = Math.Clamp(_source.CaretOffset, 0, length);
        int start = Math.Clamp(_source.SelectionStart, 0, length);
        return new(caret, start, Math.Clamp(_source.SelectionLength, 0, length - start));
    }

    private ScriptEditorHistoryState CaptureScriptHistory()
    {
        // During a native update the mirror still holds the previous
        // canonical buffer. Capture its pre-update selection even if the
        // actual TextArea has already been changed by AvaloniaEdit.
        var selection = _source.Text == _historyBuffer
            ? ReadScriptSelection(_historyBuffer.Length)
            : _beforeTextSelection;
        return ScriptEditorHistoryState.Capture(_workspace, ScriptObject, _historyBuffer, selection);
    }

    private EditorHistorySession<ScriptEditorHistoryState> NewScriptHistory()
        => new(CaptureScriptHistory, RestoreScriptHistory,
            (delay, callback) => DispatcherEditorHistoryScheduler.Schedule(delay, () =>
            {
                callback();
                NotifyScriptHistory();
            }), error => _message.Text = error.Message,
            ScriptEditorHistoryState.Comparer,
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (_workspace.Document, _workspace.Document.DocumentRevision)));

    // Decorate the actual native command, not just its keyboard gesture.
    // The reentrancy guard makes our binding decline the nested dispatch
    // so AvaloniaEdit's original binding handles it with its usual
    // clipboard, selection, read-only and normalization behavior.
    private void BindClipboardHistory(AvaloniaEdit.RoutedCommand command, bool cut)
    {
        var area = _source.TextArea;
        area.CommandBindings.Insert(0, new AvaloniaEdit.RoutedCommandBinding(command,
            (_, e) =>
            {
                FlushScriptHistory();
                _dispatchingNativeClipboard = true;
                try
                {
                    // Cut can remove several native segments. Give it
                    // one outer group, even in that case. Native Paste
                    // already opens its own group before its async read.
                    if (cut) _source.Document.BeginUpdate();
                    try { command.Execute(e.Parameter, area); }
                    finally { if (cut) _source.Document.EndUpdate(); }
                }
                finally { _dispatchingNativeClipboard = false; }
                e.Handled = true;
            },
            (_, e) =>
            {
                if (_dispatchingNativeClipboard || _historyEnded)
                {
                    e.CanExecute = false;
                    return;
                }
                _dispatchingNativeClipboard = true;
                try { e.CanExecute = command.CanExecute(e.Parameter, area); }
                finally { _dispatchingNativeClipboard = false; }
            }));
    }

    private void OnScriptTextUpdateStarted(object? sender, EventArgs e)
    {
        if (_historyEnded || _historyProjecting) return;
        _beforeTextSelection = ReadScriptSelection(_historyBuffer.Length);
        // Keep the boundary on the outer native document update itself:
        // Paste may finish asynchronously after command dispatch returns.
        _textUpdateBoundary = _dispatchingNativeClipboard
            ? EditorEditBoundary.Discrete : EditorEditBoundary.Inactivity;
    }

    private void OnScriptTextUpdateFinished(object? sender, EventArgs e)
    {
        if (_historyEnded || _historyProjecting) return;
        string next = _source.Text ?? string.Empty;
        if (next == _historyBuffer) return;
        EditorHistorySession<ScriptEditorHistoryState>? replacement = null;
        try
        {
            VerifyScriptTarget();
            bool stale = _historyFaulted || (_scriptHistory is not null
                && _scriptHistoryRevision != _scriptHistoryDocument.DocumentRevision);
            var session = _scriptHistory;
            if (session is null || stale)
                replacement = session = NewScriptHistory();
            session.Edit(_textUpdateBoundary, () =>
            {
                // Mutate the detached mirror inside the history transaction.
                // AvaloniaEdit has already completed its own native update.
                _historyBuffer = next;
                return true;
            });
            if (replacement is not null)
            {
                _scriptHistory?.Dispose();
                _scriptHistory = replacement;
                replacement = null;
            }
            _historyFaulted = false;
            _scriptHistoryRevision = _scriptHistoryDocument.DocumentRevision;
            if (stale)
                _message.Text = "The song changed outside this Script history; started a new local history.";
        }
        catch (Exception error)
        {
            // Do not throw out of native document notifications or discard
            // the author's draft. Refuse replay/publication until safely
            // recovered by a new owned edit or reopening the editor.
            replacement?.Dispose();
            _historyBuffer = next;
            _historyFaulted = true;
            _message.Text = error.Message;
        }
        NotifyScriptHistory();
    }

    internal bool FlushScriptHistory()
    {
        if (_historyEnded || _historyProjecting) return true;
        try
        {
            if (_historyFaulted)
                return false;
            _scriptHistory?.Flush();
            return true;
        }
        catch (Exception error)
        {
            _message.Text = error.Message;
            return false;
        }
        finally { NotifyScriptHistory(); }
    }

    private void EditScriptAuthored(Action mutation)
    {
        if (_historyEnded || _historyFaulted)
            throw new InvalidOperationException("Reopen this editor before changing the song.");
        VerifyScriptTarget();
        _scriptHistory ??= NewScriptHistory();
        _scriptHistory.Edit(EditorEditBoundary.Discrete, () =>
        {
            uint before = _scriptHistoryDocument.DocumentRevision;
            mutation();
            return before != _scriptHistoryDocument.DocumentRevision;
        });
        _scriptHistoryRevision = _scriptHistoryDocument.DocumentRevision;
        NotifyScriptHistory();
    }

    private void OnScriptHistoryPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ScriptSourceShortcutRouting.IsWithin(e.Source as Visual, _source))
            FlushScriptHistory();
    }

    private void OnScriptHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        bool undo = e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control;
        bool redo = (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control)
            || (e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift));
        if (undo || redo)
        {
            e.Handled = true;
            ReplayHistory(redo);
        }
        else if (!ScriptSourceShortcutRouting.IsWithin(e.Source as Visual, _source))
            FlushScriptHistory();
    }

    private void OnLayoutDraftChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty && !_historyProjecting)
            NotifyScriptHistory();
    }

    private static string LayoutText(int value) => value.ToString(CultureInfo.CurrentCulture);

    private bool HasLayoutDraft => _pattern is not null
        && (_rowCount!.Text != LayoutText(_pattern.RowCount)
            || _channelCount!.Text != LayoutText(_pattern.ChannelCount));

    private bool RollBackLayoutDraft()
    {
        if (_pattern is null || !HasLayoutDraft) return false;
        var rows = _rowCount!;
        var channels = _channelCount!;
        bool rowsDirty = rows.Text != LayoutText(_pattern.RowCount);
        bool channelsDirty = channels.Text != LayoutText(_pattern.ChannelCount);
        // Ordinary explicit-Apply layout inputs use the existing draft
        // rollback convention, not the code editor's selection policy.
        TextBox target = channelsDirty && channels.IsFocused ? channels : rowsDirty ? rows : channels;
        string? before = target.Text;
        if (ReferenceEquals(target, rows))
            rows.Text = LayoutText(_pattern.RowCount);
        else
            channels.Text = LayoutText(_pattern.ChannelCount);
        target.Focus();
        HistoryTextBoxCaret.MoveToEndIfChanged(target, before);
        _message.Text = "Unapplied layout input restored.";
        return true;
    }

    public void ReplayHistory(bool redo)
    {
        try
        {
            if (_historyEnded) return;
            if (!FlushScriptHistory()) return;
            if (HasLayoutDraft)
            {
                if (!redo) RollBackLayoutDraft();
                return;
            }
            if (_scriptHistory is null) return;
            VerifyScriptTarget();
            _historyProjecting = true;
            bool changed = redo ? _scriptHistory.TryRedo() : _scriptHistory.TryUndo();
            if (changed)
            {
                _scriptHistoryRevision = _scriptHistoryDocument.DocumentRevision;
                _message.Text = redo ? "Script edit redone." : "Script edit undone.";
            }
        }
        catch (Exception error) { _message.Text = error.Message; }
        finally
        {
            _historyProjecting = false;
            NotifyScriptHistory();
        }
    }

    private void RestoreScriptHistory(ScriptEditorHistoryState state)
    {
        bool sourceChanged = state.Buffer != _historyBuffer || state.AppliedSource != _appliedSource;
        bool rowsChanged = _pattern is not null && state.Layout!.Value.Rows != _pattern.RowCount;
        bool channelsChanged = _pattern is not null && state.Layout!.Value.Channels != _pattern.ChannelCount;
        bool rootChanged = state.RootSequenceId is ObjectId root && root != _scriptHistoryDocument.RootSequenceId;
        bool authored = state.RestoreAuthored(_workspace, ScriptObject);
        _appliedSource = state.AppliedSource;
        _historyBuffer = state.Buffer;
        if (_source.Text != state.Buffer)
            _source.Text = state.Buffer;
        // Restore ordinary selection direction as well as its range. The
        // caret may be at the beginning of a backwards selection.
        var selection = state.Selection;
        int end = selection.Start + selection.Length;
        _source.TextArea.Selection = selection.Caret == selection.Start
            ? Selection.Create(_source.TextArea, end, selection.Start)
            : Selection.Create(_source.TextArea, selection.Start, end);
        _source.CaretOffset = selection.Caret;
        _saveSource.IsEnabled = HasUnsavedScriptSource;

        string? previousRows = _rowCount?.Text, previousChannels = _channelCount?.Text;
        if (_pattern is not null)
        {
            _rowCount!.Text = LayoutText(_pattern.RowCount);
            _channelCount!.Text = LayoutText(_pattern.ChannelCount);
        }
        // A trace is a snapshot of an earlier draft/layout; do not leave it
        // on screen while replay projects a different editor checkpoint.
        ReturnFromGenerationTrace(focusSource: false);
        RefreshScriptRootStatus();
        TopLevel.GetTopLevel(this)?.UpdateLayout();
        if (rowsChanged || channelsChanged)
        {
            TextBox target = rowsChanged ? _rowCount! : _channelCount!;
            target.Focus();
            HistoryTextBoxCaret.MoveToEndIfChanged(target, rowsChanged ? previousRows : previousChannels);
        }
        else if (rootChanged && _historyRootButton is { IsEnabled: true })
            _historyRootButton.Focus();
        else
        {
            _source.TextArea.Focus();
            var location = _source.Document.GetLocation(selection.Caret);
            _source.ScrollTo(location.Line, location.Column);
        }
        // Applied-only changes can change the validity of existing F6
        // markers even without a TextChanged notification.
        if (sourceChanged && _editorTraceSource is not null
            && (_editorTraceSource != state.Buffer || _editorTraceSource != state.AppliedSource))
            SetPlaybackPosition(null);
        if (authored)
            _changed("Restored script edit for " + ScriptObject.Name);
    }

    internal void EndHistorySession()
    {
        if (_historyEnded) return;
        _historyEnded = true;
        _source.Document.UpdateStarted -= OnScriptTextUpdateStarted;
        _source.Document.UpdateFinished -= OnScriptTextUpdateFinished;
        _scriptHistory?.Dispose();
        _scriptHistory = null;
    }
}
