using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;

using Avalonia.Controls;
using Avalonia.Input;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
    private readonly SongDocument _historyDocument;
    private EditorHistorySession<PatternHistoryEntry>? _history;
    private bool _historyEnded;
    private bool _historyReplaying;
    private bool _historyRedo;
    private bool _historyEditing;
    private bool _historyChangedChannel;
    private bool _historyInterrupting;
    private uint _historyRevision;
    private HistoryLocation? _historyLocation;
    private HistoryLocation? _nextHistoryLocation;
    private int? _historyChannel;
    private PatternHistoryState.ReplayChanges? _historyChanges;

    private enum LayoutHistoryField { Rows, Channels, Minor, Major }
    private sealed record HistoryLocation(PatternEditorRow? Row, int Channel, PatternCellField Field,
        int? EffectIndex = null, ExpandedEffectField EffectField = default,
        LayoutHistoryField? Layout = null);
    private sealed record PatternHistoryEntry(PatternHistoryState State,
        HistoryLocation? Incoming, HistoryLocation? Outgoing);

    private sealed class PatternHistoryComparer : IEqualityComparer<PatternHistoryEntry>
    {
        public bool Equals(PatternHistoryEntry? a, PatternHistoryEntry? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
        public int GetHashCode(PatternHistoryEntry state) => 0;
    }

    public bool CanUndo => !_historyEnded && (_history?.CanUndo == true || _volumeInput.PendingTensDigit.HasValue);
    public bool CanRedo => !_historyEnded && !_volumeInput.PendingTensDigit.HasValue && _history?.CanRedo == true;
    public event EventHandler? HistoryStateChanged;
    private void NotifyPatternHistory() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

    private HistoryLocation HistoryLocationAt(int row, int channel, PatternCellField field)
        => new((uint)row < (uint)_context.Rows.Count ? _context.GetRow(row) : null, channel, field);
    private HistoryLocation CurrentHistoryLocation()
        => HistoryLocationAt(_cursor.Row, _cursor.Channel, _cursor.Field) with
        {
            EffectIndex = _cursor.IsExpanded ? _cursor.ExpandedEffectIndex : null,
            EffectField = _cursor.ExpandedField,
        };

    // A focus or pointer interaction outside the grid is a semantic
    // boundary even when it does not change a persisted preference.
    private void InterruptPatternHistory()
    {
        if (_historyEnded || _historyReplaying || _historyEditing || _historyInterrupting
            || !ReferenceEquals(_historyDocument, _workspace.Document)) return;
        _historyInterrupting = true;
        try
        {
            CommitPendingVolumeOnFocusLoss();
            FlushPatternHistory();
        }
        finally { _historyInterrupting = false; }
    }

    private void OnHistoryChannelChanging()
    {
        if (_historyEditing)
        {
            _historyChangedChannel = true;
            return;
        }
        // This is a cursor-level boundary, not a user focus-loss event.
        // Navigation already handles the provisional Volume digit;
        // a programmatic move must not turn that preview into an edit.
        FlushPatternHistory();
    }

    private TextBox LayoutHistoryBox(LayoutHistoryField field) => field switch
    {
        LayoutHistoryField.Rows => _rowCount,
        LayoutHistoryField.Channels => _channelCount,
        LayoutHistoryField.Minor => _minorHighlight,
        LayoutHistoryField.Major => _majorHighlight,
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private void RestoreExpandedHistoryFocus(HistoryLocation focus)
    {
        if (focus.EffectIndex is not int index || _context.Rows.Count == 0
            || focus.Field is not (PatternCellField.EffectCommand or PatternCellField.EffectParameter))
            return;
        var row = _context.GetRow(_cursor.Row);
        PatternCell? cell = row.Pattern.Grid[row.PatternRow, _cursor.Channel];
        if (cell is null || cell.Effects.Count == 0) return;
        index = Math.Min(index, cell.Effects.Count - 1);
        var field = PatternEffectCodec.IsTrackerStyle(cell.Effects[index])
            ? focus.EffectField == ExpandedEffectField.Parameter
                ? ExpandedEffectField.Parameter : ExpandedEffectField.Command
            : ExpandedEffectField.Native;
        _cursor.SetPosition(_cursor.Row, _cursor.Channel,
            field == ExpandedEffectField.Parameter ? PatternCellField.EffectParameter : PatternCellField.EffectCommand);
        _cursor.SetExpandedSelection(cell, index, field);
        ExpandVisualEffects(_cursor.Row, _cursor.Channel);
        RefreshCursorVisuals();
    }

    private PatternHistoryEntry CapturePatternHistory()
        => new(PatternHistoryState.Capture(_workspace, _context), _historyLocation, _historyLocation);

    private EditorHistorySession<PatternHistoryEntry> NewPatternHistory()
        => new(CapturePatternHistory, entry =>
        {
            entry.State.Restore(_workspace, _context, out var changes);
            _historyChanges = changes;
            _historyLocation = _historyRedo ? entry.Incoming : entry.Outgoing;
        }, (delay, callback) => DispatcherEditorHistoryScheduler.Schedule(delay, () =>
        {
            callback();
            NotifyPatternHistory();
        }), error => _message.Text = error.Message, new PatternHistoryComparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (_workspace.Document, _workspace.Document.DocumentRevision)),
            mergeMetadata: (old, current) => current with
            {
                Incoming = old.Incoming,
                Outgoing = _historyReplaying ? old.Outgoing : _nextHistoryLocation ?? current.Outgoing,
            });

    private T EditCurrentPattern<T>(PatternEditorContext context, PatternEffectCursor cursor,
        Func<PatternEditorRow, T> operation)
        => EditPattern(() => PatternEditorContextCursor.EditCurrent(context, cursor, operation));

    private void EditPatternAction(Action mutation, EditorEditBoundary boundary = EditorEditBoundary.Inactivity,
        HistoryLocation? location = null)
        => EditPattern(() => { mutation(); return true; }, boundary, location);

    private T EditPattern<T>(Func<T> mutation, EditorEditBoundary boundary = EditorEditBoundary.Inactivity,
        HistoryLocation? location = null)
    {
        using var diagnosticEdit = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.HistoryEdit);
        if (_historyEnded || _historyReplaying || !ReferenceEquals(_historyDocument, _workspace.Document))
            throw new InvalidOperationException("The Pattern editing session is no longer current.");
        var target = location ?? CurrentHistoryLocation();
        bool stale = _history is not null && _historyRevision != _historyDocument.DocumentRevision;
        bool fresh = stale || _history is null;
        if (!fresh && (_historyChannel != target.Channel || boundary == EditorEditBoundary.Discrete))
            _history!.Flush();
        if (fresh) _historyLocation = target;
        _nextHistoryLocation = target;
        var session = fresh ? NewPatternHistory() : _history!;
        T result = default!;
        try
        {
            bool changed = session.Edit(boundary, () =>
            {
                uint before = _historyDocument.DocumentRevision;
                _historyChangedChannel = false;
                _historyEditing = true;
                try { result = mutation(); }
                finally { _historyEditing = false; }
                bool actual = before != _historyDocument.DocumentRevision;
                if (actual)
                {
                    // Stack operations may move the selected effect within
                    // the same cell. Keep the actual post-edit stop for Redo.
                    var after = CurrentHistoryLocation();
                    _historyLocation = target.Layout is null
                        && target.Field is PatternCellField.EffectCommand or PatternCellField.EffectParameter
                        && Equals(target.Row, after.Row) && target.Channel == after.Channel
                        ? target with { Field = after.Field, EffectIndex = after.EffectIndex, EffectField = after.EffectField }
                        : target;
                }
                return actual;
            });
            if (changed)
            {
                if (!_applyingRecordingGesture)
                {
                    RetirePendingDrainForIndependentEdit();
                    _correction?.Invalidate();
                    if (_recordingHandle.HasValue)
                    {
                        _recordingRevisionDirty = true;
                        _ = PublishMovingRevisionAsync();
                    }
                }
                if (fresh)
                {
                    _history?.Dispose();
                    _history = session;
                    if (stale) _message.Text = "The song changed outside this Pattern history; started a new local history.";
                }
                _historyRevision = _historyDocument.DocumentRevision;
                _historyChannel = target.Channel;
                // Entry can clamp the channel while crossing a narrower
                // Sequence segment. Do not merge across channels.
                if (_historyChangedChannel || _cursor.Channel != target.Channel) session.Flush();
            }
            else if (fresh) session.Dispose();
            else if (_historyChangedChannel) session.Flush();
            return result;
        }
        catch
        {
            if (fresh) session.Dispose();
            throw;
        }
        finally
        {
            _nextHistoryLocation = null;
            NotifyPatternHistory();
        }
    }

    private void FlushPatternHistory()
    {
        if (_historyEnded || _historyReplaying || _history is null) return;
        try { _history.Flush(); }
        catch (Exception error) { _message.Text = error.Message; }
        finally { NotifyPatternHistory(); }
    }

    public void ReplayHistory(bool redo)
    {
        using var diagnosticReplay = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.HistoryReplay);
        if (_historyEnded || _historyReplaying) return;
        try
        {
            if (!ReferenceEquals(_historyDocument, _workspace.Document)
                || (_history is not null && _historyRevision != _historyDocument.DocumentRevision))
                throw new InvalidOperationException("The song changed outside this Pattern history. Reopen the editor or make a new edit.");
            if (redo && _volumeInput.PendingTensDigit.HasValue) return;
            CommitPendingVolumeOnFocusLoss();
            if (_editingTitlePattern is not null) CloseTitleEdit(commit: true);
            if (_history is null) return;
            _historyRedo = redo;
            _historyReplaying = true;
            try
            {
                _historyChanges = null;
                // Undo/Redo changes the score, not the presented transport
                // cursor. Preserve the live logical cell through any rebuild.
                HistoryLocation? movingFocus = _recordingHandle.HasValue
                    ? CurrentHistoryLocation() with { Field = PatternCellField.Note, EffectIndex = null, Layout = null } : null;
                Vector previousOffset = _scroll.Offset;
                var previousPattern = GetCurrentPattern();
                string?[] previousLayoutText = [_rowCount.Text, _channelCount.Text,
                    _minorHighlight.Text, _majorHighlight.Text];
                if (!(redo ? _history.TryRedo() : _history.TryUndo())) return;
                RetirePendingDrainForIndependentEdit();
                _correction?.Invalidate();
                if (_recordingHandle.HasValue)
                {
                    _presentedRecordingVisit = null;
                    _recordingRevisionDirty = true;
                    _ = PublishMovingRevisionAsync();
                }
                _historyRevision = _historyDocument.DocumentRevision;
                _logicalTargetGeneration++;
                var focus = movingFocus ?? _historyLocation ?? CurrentHistoryLocation();
                var changes = _historyChanges!;
                int row = changes.RequiresGridRebuild ? _context.Refresh(focus.Row)
                    : focus.Row is { } logical
                        ? _context.Rows.ToList().FindIndex(candidate =>
                            ReferenceEquals(candidate.Pattern, logical.Pattern)
                            && candidate.PatternRow == logical.PatternRow
                            && candidate.SequenceEntryIndex == logical.SequenceEntryIndex)
                        : _cursor.Row;
                if (row < 0) row = _context.InitialDisplayRow;
                int channel = _context.Rows.Count == 0 ? 0
                    : Math.Min(focus.Channel, _context.GetRow(row).Pattern.ChannelCount - 1);
                _cursor.SetPosition(row, channel, focus.Field);
                _selection.Clear();
                _sourceFlyout?.Hide();
                // The normal focus-driven scroll competes with the range
                // policy, especially when Undo focuses its first cell.
                bool autoScroll = _scroll.BringIntoViewOnFocusChange;
                _scroll.BringIntoViewOnFocusChange = false;
                try
                {
                    var addresses = new HashSet<(int Row, int Channel)>();
                    var changedByPattern = changes.Cells.ToLookup(cell => (cell.Pattern, cell.Row));
                    for (int display = 0; display < _context.Rows.Count; display++)
                    {
                        var mapped = _context.GetRow(display);
                        foreach (var cell in changedByPattern[(mapped.Pattern, mapped.PatternRow)])
                            if (cell.Channel < mapped.Pattern.ChannelCount)
                                addresses.Add((display, cell.Channel));
                    }
                    if (changes.RequiresGridRebuild)
                        RefreshGrid();
                    else
                    {
                        _volumeInput.Reset();
                        _volumePreviewAddress = null;
                        CollapseVisualEffects(collapseCursor: true);
                        foreach (var address in addresses)
                            RefreshCell(address.Row, address.Channel);
                        if (addresses.Count != 0)
                        {
                            // Recompute inherited Source/flow/flattening
                            // decorations once for the entire batch.
                            RefreshFlattenedIndications(addresses);
                            RefreshFlattenedRanges();
                        }
                        UpdateCurrentPatternControls();
                        RefreshCursorVisuals();
                    }
                    RestoreExpandedHistoryFocus(focus);
                    FocusCursorCell();
                    TopLevel.GetTopLevel(this)?.UpdateLayout();
                    if (focus.Layout is LayoutHistoryField layout)
                    {
                        TextBox box = LayoutHistoryBox(layout);
                        box.Focus();
                        HistoryTextBoxCaret.MoveToEndIfChanged(box,
                            ReferenceEquals(previousPattern, GetCurrentPattern())
                                ? previousLayoutText[(int)layout] : null);
                    }
                    if (movingFocus is null) ScrollHistoryRegion(addresses, previousOffset);
                    else ScrollCursorIntoView();
                }
                finally { _scroll.BringIntoViewOnFocusChange = autoScroll; }
                _historyChannel = channel;
                _changed(redo ? "Redid Pattern edit" : "Undid Pattern edit");
            }
            finally { _historyReplaying = false; }
        }
        catch (Exception error) { _message.Text = error.Message; }
        finally { NotifyPatternHistory(); }
    }

    private void ScrollHistoryRegion(HashSet<(int Row, int Channel)> addresses, Vector previous)
    {
        var grid = _patternGrid;
        if (!IsDrawingSurfaceInstalled && grid is null) return;
        Rect? region = null;
        // Layout-only/name-only replay falls back to the logical cell.
        if (addresses.Count == 0 && _context.Rows.Count != 0)
            addresses.Add((_cursor.Row, _cursor.Channel));
        foreach (var address in addresses)
        {
            Rect bounds;
            if (IsDrawingSurfaceInstalled)
            {
                if (!_drawingSurface!.Geometry.TryGetCellBounds(address.Row, address.Channel, out bounds))
                    continue;
            }
            else
            {
                if (!_cellBorders.TryGetValue(address, out Border? border)
                    || border.TranslatePoint(default, grid!) is not Point topLeft)
                    continue;
                bounds = new(topLeft, border.Bounds.Size);
            }
            region = region is Rect existing ? existing.Union(bounds) : bounds;
        }
        if (region is not Rect area) return;
        _scroll.Offset = new Vector(
            PatternHistoryViewport.Offset(area.Left, area.Right, previous.X,
                _scroll.Viewport.Width, _scroll.Extent.Width, preferEnd: false),
            PatternHistoryViewport.Offset(area.Top, area.Bottom, previous.Y,
                _scroll.Viewport.Height, _scroll.Extent.Height, preferEnd: true));
    }

    private void OnPatternHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        bool undo = ApplicationShortcutKeys.IsUndo(e);
        bool redo = ApplicationShortcutKeys.IsRedo(e);
        if (!undo && !redo) return;
        e.Handled = true;
        ReplayHistory(redo);
    }

    internal void EndHistorySession()
    {
        if (_historyEnded) return;
        using var diagnosticClose = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.HistoryClose);
        FlushPatternHistory();
        _historyEnded = true;
        RetireDrawingSurface();
        RetireEffectMenus();
        CancelInitialPlaybackFollow();
        _invalidateOrdinaryPresentation = null;
        _isCurrentF7Presentation = null;
        _history?.Dispose();
        _history = null;
        NotifyPatternHistory();
        Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.HistoryEnded);
    }
}
