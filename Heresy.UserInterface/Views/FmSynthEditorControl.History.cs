using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Input;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

public sealed partial class FmSynthEditorControl
{
    private readonly SongDocument _historyDocument;
    private EditorHistorySession<HistoryEntry>? _history;
    private FmSynthCompoundHistory? _historyCompound;
    private NodeEnvelopeEditorControl? _embeddedHistoryEnvelope;
    private ScriptEnvelopeEditorControl? _embeddedHistoryScript;
    private ScriptEnvelopeDefinition? _embeddedScriptDefinition;
    private uint _historyRevision;
    private bool _historyEnded, _historyReplaying, _historyRestartNotice, _historyRedo;
    private int? _historyField;
    private HistoryFocus _historyFocus = new(null, null);
    private readonly List<Control> _historyControls = [];
    private readonly Dictionary<TextBox, HistoryText> _historyTexts = [];

    private sealed record EnvelopeFocus(ObjectId Id, NodeEnvelopeEditorControl.HistoryField Field, int Node, bool Modeless = false);
    private sealed record SharedFilterFocus(ObjectId Id, int? Stage, string? Field);
    private sealed record ConfiguredFilterFocus(ObjectId Id, int? Stage, string? Field);
    private sealed record ScriptFocus(ObjectId Id, bool Release);
    private sealed record HistoryFocus(int? Node, int? Field, EnvelopeFocus? Envelope = null,
        SharedFilterFocus? SharedFilter = null, ConfiguredFilterFocus? ConfiguredFilter = null,
        ScriptFocus? Script = null);
    private sealed record HostedFilter(Window Window, FilterEditorControl Editor);
    private readonly Dictionary<ObjectId, HostedFilter> _sharedFilterEditors = [];
    private readonly Dictionary<ObjectId, int> _lastSeenFilterNodes = [];
    private sealed record HistoryEntry(FmSynthCompoundHistory.State State, HistoryFocus Incoming, HistoryFocus Outgoing);
    private sealed record HistoryText(Func<string> Baseline, Func<bool> Commit);
    private sealed class HistoryComparer : IEqualityComparer<HistoryEntry>
    {
        public bool Equals(HistoryEntry? a, HistoryEntry? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
        public int GetHashCode(HistoryEntry entry) => 0;
    }

    public event EventHandler? HistoryStateChanged;
    public bool CanUndo => !_historyEnded && (_canvas.HasPendingAuthoredGesture || HasPendingHistoryText
        || HostedHistoryEnvelopes().Any(editor => editor.HasPendingHistoryInput || editor.HasPendingHistoryDrag)
        || _sharedFilterEditors.Values.Any(host => host.Editor.HasPendingHostedDraft)
        || _activeFilterInstanceEditor?.HasPendingHistoryDraft == true
        || _embeddedHistoryScript?.HasHostedReleaseDraft == true || _history?.CanUndo == true);
    public bool CanRedo => !_historyEnded && !HasPendingHistoryText
        && !HostedHistoryEnvelopes().Any(editor => editor.HasPendingHistoryInput)
        && !_sharedFilterEditors.Values.Any(host => host.Editor.HasPendingHostedDraft)
        && _activeFilterInstanceEditor?.HasPendingHistoryDraft != true
        && _embeddedHistoryScript?.HasHostedReleaseDraft != true && _history?.CanRedo == true;

    private static NodeEnvelopeEditorControl? VolumeHistoryEditor(Window window)
        => (window.Content as DockPanel)?.Children.OfType<ScrollViewer>()
            .Select(scroll => scroll.Content).OfType<NodeEnvelopeEditorControl>().SingleOrDefault();

    private IEnumerable<NodeEnvelopeEditorControl> HostedHistoryEnvelopes()
    {
        if (_embeddedHistoryEnvelope is { } embedded) yield return embedded;
        foreach (Window window in _sharedVolumeEditors.Values)
            if (VolumeHistoryEditor(window) is { } editor) yield return editor;
    }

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

    private HistoryEntry CaptureHistory(FmSynthCompoundHistory compound)
    {
        VerifyHistoryTarget();
        if (_embeddedHistoryScript is { } editor && _embeddedScriptDefinition is { } script
            && compound.TryGetScriptDraft(script, out var draft))
        {
            var live = editor.CaptureHostedDraft();
            if (draft.Buffer == live.Buffer)
                compound.SetScriptDraft(script, live);
        }
        return new(compound.Capture(), _historyFocus, _historyFocus);
    }

    private void RestoreHistory(HistoryEntry entry)
    {
        VerifyHistoryTarget();
        entry.State.Restore();
        _historyFocus = _historyRedo ? entry.Incoming : entry.Outgoing;
    }

    private EditorHistorySession<HistoryEntry> NewHistory(FmSynthCompoundHistory compound)
        => new(() => CaptureHistory(compound), RestoreHistory, DispatcherEditorHistoryScheduler.Schedule,
            error => _message.Text = error.Message, new HistoryComparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (_workspace.Document, _workspace.Document.DocumentRevision)),
            mergeMetadata: (old, current) => current with
            {
                Incoming = old.Incoming,
                Outgoing = _historyReplaying ? old.Outgoing : current.Outgoing,
            });

    private void EditGraph(Action mutation, int? node, Func<int?>? afterNode = null)
        => EditGraphResult(() => { mutation(); return true; }, node,
            afterNode is null ? null : _ => afterNode());

    private T EditGraphResult<T>(Func<T> mutation, int? node, Func<T, int?>? afterNode = null)
        => EditOwned(mutation, new HistoryFocus(node, _historyField),
            result => new HistoryFocus(afterNode is null ? node : afterNode(result), _historyField));

    private T EditOwned<T>(Func<T> mutation, HistoryFocus before, Func<T, HistoryFocus> after,
        EditorEditBoundary boundary = EditorEditBoundary.Discrete,
        Action<FmSynthCompoundHistory>? track = null, Func<T, bool>? changedWithoutRevision = null)
    {
        VerifyHistoryTarget();
        if (_historyReplaying)
            throw new InvalidOperationException("Cannot edit the Synth during history projection.");

        // Until shared-object ownership is integrated, preserve ordinary
        // authoring after foreign changes without silently acknowledging
        // them as history. Stale replay refuses; only a successful new
        // graph edit starts a fresh cursor, with an explicit diagnostic.
        bool stale = _history is not null && _historyRevision != _historyDocument.DocumentRevision;
        bool fresh = stale || _history is null;
        // Close the preceding gesture before changing its focus metadata.
        bool sameScriptBatch = boundary == EditorEditBoundary.Inactivity
            && before.Script is not null && before.Script == _historyFocus.Script
            && before.Node == _historyFocus.Node;
        if (!fresh && !sameScriptBatch && (boundary != EditorEditBoundary.Gesture
            || before.Envelope?.Id != _historyFocus.Envelope?.Id
            || before.Envelope?.Modeless != _historyFocus.Envelope?.Modeless
            || before.Node != _historyFocus.Node))
            _history!.Flush();
        FmSynthCompoundHistory compound = fresh
            ? new(_workspace, _synth) : _historyCompound!;
        track?.Invoke(compound);
        _historyFocus = before;
        EditorHistorySession<HistoryEntry> session = fresh
            ? NewHistory(compound) : _history!;
        T result = default!;
        try
        {
            bool changed = session.Edit(boundary, () =>
            {
                uint revision = _historyDocument.DocumentRevision;
                result = mutation();
                _historyFocus = after(result);
                return revision != _historyDocument.DocumentRevision || changedWithoutRevision?.Invoke(result) == true;
            });
            if (changed)
            {
                if (fresh)
                {
                    _history?.Dispose();
                    _history = session;
                    _historyCompound = compound;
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

    private SongObject CreateAndAssignSharedObject(int nodeId, string name, bool filter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        VerifyHistoryTarget();
        ObjectId id = _historyDocument.NextUnallocatedObjectId;
        SongObject candidate = filter ? new FilterDefinition(id, name.Trim())
            : new NodeEnvelopeDefinition(id, name.Trim());
        FmSynthCompoundHistory? owner = null;
        var focus = new HistoryFocus(nodeId, _historyField);
        return EditOwned(() =>
        {
            owner!.CreateAndAssign(candidate, nodeId);
            return candidate;
        }, focus, _ => focus, track: compound => owner = compound);
    }

    private void CloseRemovedHostedEditors()
    {
        foreach (var pair in _sharedFilterEditors.ToArray())
            if (!_historyDocument.Objects.ContainsKey(pair.Key))
            {
                pair.Value.Window.Close();
                _lastSeenFilterNodes.Remove(pair.Key);
            }
        foreach (var pair in _sharedVolumeEditors.ToArray())
            if (!_historyDocument.Objects.ContainsKey(pair.Key))
                pair.Value.Close();
    }

    private void BindEmbeddedEnvelopeHistory(NodeEnvelopeEditorControl editor,
        NodeEnvelopeDefinition envelope, int nodeId)
    {
        _embeddedHistoryEnvelope = editor;
        BindHostedEnvelopeHistory(editor, envelope, nodeId, modeless: false,
            () => ReferenceEquals(_embeddedHistoryEnvelope, editor)
                && _synth.Graph.Nodes.Any(node => node is FmEnvelopeNode env
                    && env.Id == nodeId && env.EnvelopeId == envelope.Id));
    }

    private void BindHostedEnvelopeHistory(NodeEnvelopeEditorControl editor,
        NodeEnvelopeDefinition envelope, int? nodeId, bool modeless, Func<bool> isCurrent)
    {
        editor.HistoryEdit = (control, selected, boundary, mutation) =>
        {
            if (!isCurrent() || _historyReplaying || _historyEnded)
                throw new InvalidOperationException("The hosted Envelope editor is no longer current.");
            var field = editor.GetHistoryField(control);
            HistoryFocus Focus(int index) => new(nodeId, null, new(envelope.Id, field, index, modeless));
            EditOwned(() => { mutation(); return true; }, Focus(editor.HistorySelectedNode),
                _ => Focus(selected), boundary, compound => compound.Track(envelope));
        };
        editor.HistoryFlush = () =>
        {
            if (_historyEnded || _historyReplaying || !isCurrent())
                return;
            _history?.Flush();
            NotifyHistory();
        };
        editor.HistoryStateChanged += (_, _) =>
        {
            if (isCurrent()) NotifyHistory();
        };
    }

    private void BindEmbeddedScriptHistory(ScriptEnvelopeEditorControl editor,
        ScriptEnvelopeDefinition envelope, int nodeId)
    {
        _embeddedHistoryScript = editor;
        _embeddedScriptDefinition = envelope;
        bool Current() => !_historyEnded && !_historyReplaying
            && ReferenceEquals(_embeddedHistoryScript, editor)
            && _synth.Graph.Nodes.Any(node => node is FmEnvelopeNode env
                && env.Id == nodeId && env.EnvelopeId == envelope.Id);
        FmSynthCompoundHistory.ScriptDraft? restored = null;
        if (_historyCompound?.TryGetScriptDraft(envelope, out var draft) == true)
            restored = draft;
        editor.BindHostedHistory((boundary, mutation, release) =>
        {
            if (!Current())
                throw new InvalidOperationException("The hosted Script Envelope is no longer current.");
            var focus = new HistoryFocus(nodeId, null, Script: new(envelope.Id, release));
            FmSynthCompoundHistory? owner = null;
            EditOwned(() =>
            {
                bool changed = mutation();
                owner!.SetScriptDraft(envelope, editor.CaptureHostedDraft());
                return changed;
            }, focus, _ => focus, boundary, compound =>
            {
                owner = compound;
                compound.Track(envelope, editor.CaptureHostedDraft());
            }, changedWithoutRevision: changed => changed);
        }, () =>
        {
            if (!Current()) return;
            _history?.Flush();
            NotifyHistory();
        }, Current, restored);
        editor.HistoryStateChanged += (_, _) =>
        {
            if (Current()) NotifyHistory();
        };
    }

    private int? LastSeenFilterNode(ObjectId id, int? historicalNode)
    {
        bool Matches(int candidate) => _synth.Graph.Nodes.Any(node =>
            node.Id == candidate && node is FmFilterNode filter
                && filter.Configuration?.DefinitionId == id);
        if (_lastSeenFilterNodes.TryGetValue(id, out int lastSeen) && Matches(lastSeen))
            return lastSeen;
        if (historicalNode is int historical && Matches(historical))
            return historical;
        return _synth.Graph.Nodes.OfType<FmFilterNode>()
            .Where(filter => filter.Configuration?.DefinitionId == id)
            .Select(filter => (int?)filter.Id).FirstOrDefault();
    }

    private void BindSharedFilterHistory(HostedFilter host, FilterDefinition filter, int nodeId)
    {
        var editor = host.Editor;
        editor.HostedHistoryEdit = (stage, field, mutation, selectedAfter) =>
        {
            if (_historyEnded || _historyReplaying
                || !_sharedFilterEditors.TryGetValue(filter.Id, out var active)
                || !ReferenceEquals(active, host))
                throw new InvalidOperationException("The hosted Filter editor is no longer current.");
            HistoryFocus Focus(int? selected) => new(nodeId, null,
                SharedFilter: new(filter.Id, selected, field));
            return EditOwned(mutation, Focus(stage), _ => Focus(selectedAfter()),
                track: compound => compound.Track(filter));
        };
        editor.HostedHistoryReplay = redo => ReplayHistoryCore(redo, host.Window);
        editor.HostedCanUndo = () => CanUndo;
        editor.HostedCanRedo = () => CanRedo;
        editor.HistoryStateChanged += (_, _) =>
        {
            if (_sharedFilterEditors.TryGetValue(filter.Id, out var current)
                && ReferenceEquals(current, host)) NotifyHistory();
        };
    }

    private bool TryLeaveHostedFilters()
    {
        foreach (var host in _sharedFilterEditors.Values.ToArray())
            if (!host.Editor.CanLeaveWithCommittedStage())
            {
                host.Window.Activate();
                _message.Text = "Apply or reload the unsaved shared Filter stage before leaving or saving.";
                return false;
            }
        return true;
    }

    private HistoryFocus ConfiguredUseFocus(int nodeId, ObjectId definitionId, string? field)
        => new(nodeId, null, ConfiguredFilter: new(definitionId,
            _activeFilterInstanceEditor?.HistoryStageId, field));

    private bool IsCurrentConfiguredUse(int nodeId, ObjectId definitionId)
        => !_historyEnded && !_historyReplaying
            && _activeFilterInspectorNodeId == nodeId
            && _activeFilterInstanceEditor is not null
            && _synth.Graph.Nodes.Any(node => node.Id == nodeId
                && node is FmFilterNode filter && filter.Configuration?.DefinitionId == definitionId);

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

    public void ReplayHistory(bool redo) => ReplayHistoryCore(redo, null);

    private void ReplayHistoryCore(bool redo, Window? origin)
    {
        if (_historyEnded || _historyReplaying) return;
        try
        {
            // Undo of an incomplete authored pointer gesture cancels only
            // its preview, even with older checkpoints present. A second
            // Undo can replay immediately, without waiting for mouse-up.
            // Camera panning remains presentation-only, and Redo retains
            // its existing cancel-then-replay behavior.
            var hosted = HostedHistoryEnvelopes().ToArray();
            bool cancelOnly = !redo && (_canvas.HasPendingAuthoredGesture
                || hosted.Any(editor => editor.HasPendingHistoryDrag));
            _canvas.CancelPointerGesture();
            foreach (var editor in hosted) editor.CancelHistoryDrag();
            if (cancelOnly) return;
            VerifyHistoryTarget();
            if (_history is not null && _historyRevision != _historyDocument.DocumentRevision)
                throw new InvalidOperationException(
                    "The song changed outside this Synth history. Reopen the editor or make a new edit to start fresh.");
            if (_embeddedHistoryScript is { } activeScript)
            {
                activeScript.CancelHostedClipboard();
                if (!activeScript.FlushEnvelopeHistory()) return;
                if (activeScript.HasHostedReleaseDraft)
                {
                    if (!redo) activeScript.RollBackHostedRelease();
                    return;
                }
            }
            var filters = _sharedFilterEditors.Values.ToArray();
            if (redo && (HasPendingHistoryText || hosted.Any(editor => editor.HasPendingHistoryInput)
                || filters.Any(host => host.Editor.HasPendingHostedDraft)
                || _activeFilterInstanceEditor?.HasPendingHistoryDraft == true))
                return;
            // Definition drafts are explicitly applied, never committed by
            // history navigation. Roll back one pending draft before moving
            // the cursor; prioritize the invoking definition window.
            if (!redo)
            {
                var pendingFilter = filters.OrderBy(host => ReferenceEquals(host.Window, origin) ? 0 : 1)
                    .FirstOrDefault(host => host.Editor.HasPendingHostedDraft);
                if (pendingFilter is not null)
                {
                    pendingFilter.Window.Activate();
                    pendingFilter.Editor.UndoHostedDraft();
                    return;
                }
            }

            if (!redo && _activeFilterInstanceEditor is { HasPendingHistoryDraft: true } instance)
            {
                if (TopLevel.GetTopLevel(this) is Window mainWindow && instance.BatchChanges)
                    mainWindow.Activate();
                if (!instance.PrepareSynthHistoryUndo())
                {
                    if (TopLevel.GetTopLevel(this) is Window draftWindow) draftWindow.Activate();
                    return;
                }
            }

            TextBox? focused = _historyControls.OfType<TextBox>().FirstOrDefault(box => box.IsFocused);
            string? previousText = focused?.Text;
            int previousIndex = focused is null ? -1 : _historyControls.IndexOf(focused);
            int? previousNode = _selectedNodeId;
            var previousEnvelopeText = _embeddedHistoryEnvelope?.FocusedHistoryText();
            int? previousUseStage = _activeFilterInstanceEditor?.HistoryStageId;
            string? previousUseField = _activeFilterInstanceEditor?.HistoryField;
            string? previousUseText = (_activeFilterInstanceEditor?.ResolveHistoryField(previousUseField) as TextBox)?.Text;
            var previousFilterFocus = _sharedFilterEditors.ToDictionary(pair => pair.Key,
                pair => pair.Value.Editor.CaptureHostedFocus());
            var previousVolumeTexts = _sharedVolumeEditors
                .ToDictionary(pair => pair.Key, pair => VolumeHistoryEditor(pair.Value)?.FocusedHistoryText());
            NodeEnvelopeEditorControl? invoking = origin is null
                ? _embeddedHistoryEnvelope : VolumeHistoryEditor(origin);
            // Other drafts first; the invoking Envelope's valid draft is
            // the newest operation for Undo. Invalid rollback consumes it.
            foreach (var child in hosted.OrderBy(child => ReferenceEquals(child, invoking) ? 1 : 0))
            {
                if (ReferenceEquals(child, invoking) && origin is not null
                    && !TryCommitPendingFilterChangesCore(allowScriptDraft: true)) return;
                if (!child.PrepareHistoryReplay())
                {
                    if (TopLevel.GetTopLevel(child) is Window draftWindow) draftWindow.Activate();
                    return;
                }
            }
            if ((origin is null || invoking is null) && !TryCommitPendingFilterChangesCore(allowScriptDraft: true)) return;
            if (_history is null) return;

            _historyRedo = redo;
            _historyReplaying = true;
            try
            {
                bool replayed = redo ? _history.TryRedo() : _history.TryUndo();
                if (!replayed) return;
                _historyRevision = _historyDocument.DocumentRevision;
                CloseRemovedHostedEditors();
                bool modelessTarget = _historyFocus.Envelope?.Modeless == true
                    || _historyFocus.SharedFilter is not null;
                if (_historyFocus.SharedFilter is { } shared)
                {
                    RefreshSharedFilterDefinition(shared.Id);
                    if (!_sharedFilterEditors.ContainsKey(shared.Id)
                        && LastSeenFilterNode(shared.Id, _historyFocus.Node) is int lastSeen)
                    {
                        _selectedNodeId = lastSeen;
                        _selectedConnection = null;
                        ApplyGraphSelection();
                        RebuildInspector();
                    }
                }
                if (!modelessTarget)
                {
                    _selectedConnection = null;
                    _selectedNodeId = _historyFocus.Node is int node
                        && _synth.Graph.Nodes.Any(n => n.Id == node)
                        ? node : _synth.Graph.OutputNodeId;
                    _canvas.Refresh();
                    ApplyGraphSelection();
                    RebuildInspector();
                }
                // Hosted fields are nested inside a newly created UserControl
                // and scroll content. Complete layout/template attachment
                // before requesting focus; otherwise a synchronous replay
                // can try to focus an unmounted descendant.
                TopLevel.GetTopLevel(this)?.UpdateLayout();
                Control target = _historyFocus.Field is int field
                    && field >= 0 && field < _historyControls.Count
                    && _historyControls[field].IsVisible && _historyControls[field].IsEnabled
                    ? _historyControls[field] : _canvas;
                if (_historyFocus.SharedFilter is { } filterFocus
                    && _sharedFilterEditors.TryGetValue(filterFocus.Id, out var filterHost))
                {
                    filterHost.Window.Activate();
                    filterHost.Window.UpdateLayout();
                    previousFilterFocus.TryGetValue(filterFocus.Id, out var previous);
                    filterHost.Editor.ProjectHostedHistory(filterFocus.Stage, filterFocus.Field, previous, redo);
                }
                else if (_historyFocus.ConfiguredFilter is { } configured
                    && _activeFilterInstanceEditor is { } restoredUse
                    && _selectedNodeId is int configuredNode
                    && _synth.Graph.Nodes.Any(n => n.Id == configuredNode && n is FmFilterNode filter
                        && filter.Configuration?.DefinitionId == configured.Id))
                {
                    if (TopLevel.GetTopLevel(this) is Window mainWindow) mainWindow.Activate();
                    restoredUse.ProjectHistory(configured.Stage, configured.Field,
                        previousNode == configuredNode ? previousUseStage : null,
                        previousUseField, previousUseText,
                        redo ? "Redid Filter override edit." : "Undid Filter override edit.");
                }
                else if (_historyFocus.Envelope is { Modeless: true } volumeFocus
                    && _sharedVolumeEditors.TryGetValue(volumeFocus.Id, out Window? volumeWindow)
                    && VolumeHistoryEditor(volumeWindow) is { } volumeEditor)
                {
                    volumeWindow.Activate();
                    volumeWindow.UpdateLayout();
                    string? old = previousVolumeTexts.TryGetValue(volumeFocus.Id, out var previous)
                        && previous is { } prior && prior.Field == volumeFocus.Field ? prior.Text : null;
                    volumeEditor.FocusHistoryField(volumeFocus.Field, volumeFocus.Node, old);
                }
                else if (_historyFocus.Script is { } scriptFocus
                    && _embeddedHistoryScript is { } restoredScript
                    && _embeddedScriptDefinition?.Id == scriptFocus.Id)
                {
                    if (TopLevel.GetTopLevel(this) is Window mainWindow) mainWindow.Activate();
                    restoredScript.FocusHostedHistory(scriptFocus.Release);
                }
                else if (_historyFocus.Envelope is { } envelopeFocus
                    && _embeddedHistoryEnvelope is { } restoredEnvelope
                    && restoredEnvelope.HistoryObjectId == envelopeFocus.Id)
                {
                    string? old = previousNode == _selectedNodeId
                        && previousEnvelopeText is { } prior && prior.Field == envelopeFocus.Field
                        ? prior.Text : null;
                    if (TopLevel.GetTopLevel(this) is Window mainWindow) mainWindow.Activate();
                    restoredEnvelope.FocusHistoryField(envelopeFocus.Field, envelopeFocus.Node, old);
                }
                else
                {
                    if (TopLevel.GetTopLevel(this) is Window mainWindow) mainWindow.Activate();
                    target.Focus();
                    if (target is TextBox restored)
                    {
                        string? old = previousNode == _selectedNodeId && previousIndex == _historyFocus.Field
                            ? previousText : null;
                        HistoryTextBoxCaret.MoveToEndIfChanged(restored, old);
                    }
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
        ReplayHistoryCore(redo, sender is Window window && !ReferenceEquals(window, TopLevel.GetTopLevel(this))
            ? window : null);
    }

    internal void EndHistorySession()
    {
        if (_historyEnded) return;
        _historyEnded = true;
        _embeddedHistoryScript?.EndHistorySession();
        _canvas.CancelPointerGesture();
        foreach (var child in HostedHistoryEnvelopes().ToArray()) child.CancelHistoryDrag();
        _history?.Dispose();
        _history = null;
        _historyCompound = null;
    }
}
