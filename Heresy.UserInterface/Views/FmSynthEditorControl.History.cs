using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Input;

using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

public sealed partial class FmSynthEditorControl
{
    private readonly SongDocument _historyDocument;
    private EditorHistorySession<HistoryEntry>? _history;
    private uint _historyRevision;
    private bool _historyEnded, _historyReplaying, _historyRestartNotice;
    private int? _historyField;
    private HistoryFocus _historyFocus = new(null, null);
    private readonly List<Control> _historyControls = [];
    private readonly Dictionary<TextBox, HistoryText> _historyTexts = [];

    private sealed record HistoryFocus(int? Node, int? Field);
    private sealed record HistoryEntry(FmSynthHistoryState State, HistoryFocus Focus);
    private sealed record HistoryText(Func<string> Baseline, Func<bool> Commit);
    private sealed class HistoryComparer : IEqualityComparer<HistoryEntry>
    {
        public bool Equals(HistoryEntry? a, HistoryEntry? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
        public int GetHashCode(HistoryEntry entry) => 0;
    }

    public event EventHandler? HistoryStateChanged;
    public bool CanUndo => !_historyEnded && (_canvas.HasPendingAuthoredGesture || HasPendingHistoryText
        || _activeFilterInstanceEditor?.HasPendingHistoryDraft == true || _history?.CanUndo == true);
    public bool CanRedo => !_historyEnded && !HasPendingHistoryText
        && _activeFilterInstanceEditor?.HasPendingHistoryDraft != true && _history?.CanRedo == true;

    private bool HasCurrentInspectorNode => _selectedNodeId is int node
        && _synth.Graph.Nodes.Any(n => n.Id == node);

    private bool HasPendingHistoryText => !_historyReplaying && HasCurrentInspectorNode
        && _historyTexts.Any(pair => pair.Key.IsVisible && pair.Key.Text != pair.Value.Baseline());

    private void NotifyHistory() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

    private void VerifyHistoryTarget()
    {
        if (_historyEnded || !ReferenceEquals(_workspace.Document, _historyDocument)
            || !_historyDocument.TryGet(_synth.Id, out SongObject? current)
            || !ReferenceEquals(current, _synth))
            throw new InvalidOperationException("The Synth editor's target is no longer current.");
    }

    private HistoryEntry CaptureHistory()
    {
        VerifyHistoryTarget();
        return new(FmSynthHistoryState.Capture(_workspace, _synth), _historyFocus);
    }

    private void RestoreHistory(HistoryEntry entry)
    {
        VerifyHistoryTarget();
        entry.State.Restore(_workspace, _synth);
        _historyFocus = entry.Focus;
    }

    private EditorHistorySession<HistoryEntry> NewHistory()
        => new(CaptureHistory, RestoreHistory, DispatcherEditorHistoryScheduler.Schedule,
            error => _message.Text = error.Message, new HistoryComparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (_workspace.Document, _workspace.Document.DocumentRevision)));

    private void EditGraph(Action mutation, int? node, Func<int?>? afterNode = null)
        => EditGraphResult(() => { mutation(); return true; }, node,
            afterNode is null ? null : _ => afterNode());

    private T EditGraphResult<T>(Func<T> mutation, int? node, Func<T, int?>? afterNode = null)
    {
        VerifyHistoryTarget();
        if (_historyReplaying)
            throw new InvalidOperationException("Cannot edit the Synth during history projection.");

        // Until shared-object ownership is integrated, preserve ordinary
        // authoring after foreign changes without silently acknowledging
        // them as history. Stale replay refuses; only a successful new
        // graph edit starts a fresh cursor, with an explicit diagnostic.
        bool stale = _history is not null && _historyRevision != _historyDocument.DocumentRevision;
        _historyFocus = new(node, _historyField);
        EditorHistorySession<HistoryEntry> session = stale || _history is null
            ? NewHistory() : _history;
        bool fresh = !ReferenceEquals(session, _history);
        T result = default!;
        try
        {
            bool changed = session.Edit(EditorEditBoundary.Discrete, () =>
            {
                uint revision = _historyDocument.DocumentRevision;
                result = mutation();
                _historyFocus = new(afterNode is null ? node : afterNode(result), _historyField);
                return revision != _historyDocument.DocumentRevision;
            });
            if (changed)
            {
                if (fresh)
                {
                    _history?.Dispose();
                    _history = session;
                    _historyRestartNotice = stale;
                }
                _historyRevision = _historyDocument.DocumentRevision;
            }
            else if (fresh)
                session.Dispose();
            return result;
        }
        catch
        {
            if (fresh) session.Dispose();
            throw;
        }
        finally { NotifyHistory(); }
    }

    private void RegisterHistoryControl(Control control) => _historyControls.Add(control);

    private bool IsCurrentHistoryControl(Control control)
        => !_historyEnded && !_historyReplaying && _historyControls.Contains(control);

    private void RunHistoryField(Control control, Action action)
    {
        if (!IsCurrentHistoryControl(control)) return;
        int? previous = _historyField;
        _historyField = _historyControls.IndexOf(control);
        try { action(); }
        finally { _historyField = previous; NotifyHistory(); }
    }

    private void RegisterHistoryText(TextBox box, Func<string> baseline, Func<bool> commit)
    {
        RegisterHistoryControl(box);
        _historyTexts.Add(box, new(baseline, commit));
        box.TextChanged += (_, _) =>
        {
            if (IsCurrentHistoryControl(box)) NotifyHistory();
        };
    }

    private bool TryCommitHistoryFields()
    {
        if (_historyEnded || _historyReplaying || _historyField.HasValue || !HasCurrentInspectorNode)
            return true;
        foreach (var pair in _historyTexts.ToArray())
        {
            if (!IsCurrentHistoryControl(pair.Key) || !pair.Key.IsVisible
                || pair.Key.Text == pair.Value.Baseline()) continue;
            string? previous = pair.Key.Text;
            if (!pair.Value.Commit())
            {
                HistoryTextBoxCaret.MoveToEndIfChanged(pair.Key, previous);
                NotifyHistory();
                return false;
            }
        }
        NotifyHistory();
        return true;
    }

    public void ReplayHistory(bool redo)
    {
        if (_historyEnded || _historyReplaying) return;
        try
        {
            // Undo of an incomplete authored pointer gesture cancels only
            // its preview, even with older checkpoints present. A second
            // Undo can replay immediately, without waiting for mouse-up.
            // Camera panning remains presentation-only, and Redo retains
            // its existing cancel-then-replay behavior.
            bool cancelOnly = !redo && _canvas.HasPendingAuthoredGesture;
            _canvas.CancelPointerGesture();
            if (cancelOnly) return;
            VerifyHistoryTarget();
            if (_history is not null && _historyRevision != _historyDocument.DocumentRevision)
                throw new InvalidOperationException(
                    "The song changed outside this Synth history. Reopen the editor or make a new edit to start fresh.");
            if (redo && (HasPendingHistoryText || _activeFilterInstanceEditor?.HasPendingHistoryDraft == true))
                return;

            TextBox? focused = _historyControls.OfType<TextBox>().FirstOrDefault(box => box.IsFocused);
            string? previousText = focused?.Text;
            int previousIndex = focused is null ? -1 : _historyControls.IndexOf(focused);
            int? previousNode = _selectedNodeId;
            if (!TryCommitPendingFilterChanges()) return;
            if (_history is null) return;

            _historyReplaying = true;
            try
            {
                bool replayed = redo ? _history.TryRedo() : _history.TryUndo();
                if (!replayed) return;
                _historyRevision = _historyDocument.DocumentRevision;
                _selectedConnection = null;
                _selectedNodeId = _historyFocus.Node is int node
                    && _synth.Graph.Nodes.Any(n => n.Id == node)
                    ? node : _synth.Graph.OutputNodeId;
                _canvas.Refresh();
                ApplyGraphSelection();
                RebuildInspector();
                Control target = _historyFocus.Field is int field
                    && field >= 0 && field < _historyControls.Count
                    && _historyControls[field].IsVisible && _historyControls[field].IsEnabled
                    ? _historyControls[field] : _canvas;
                target.Focus();
                if (target is TextBox restored)
                {
                    string? old = previousNode == _selectedNodeId && previousIndex == _historyFocus.Field
                        ? previousText : null;
                    HistoryTextBoxCaret.MoveToEndIfChanged(restored, old);
                }
                _message.Text = string.Empty;
                _changed(redo ? "Redid Synth edit" : "Undid Synth edit");
            }
            finally { _historyReplaying = false; }
        }
        catch (Exception error) { _message.Text = error.Message; }
        finally { NotifyHistory(); }
    }

    private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        bool undo = e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control;
        bool redo = (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control)
            || (e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift));
        if (!undo && !redo) return;
        e.Handled = true;
        ReplayHistory(redo);
    }

    internal void EndHistorySession()
    {
        if (_historyEnded) return;
        _historyEnded = true;
        _canvas.CancelPointerGesture();
        _history?.Dispose();
        _history = null;
    }
}
