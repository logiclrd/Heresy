using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// Session-scoped ownership of shared objects edited or created from a
/// Synth. Register immediately before the first owned mutation. Checkpoints
/// taken before registration resolve to that object's immutable baseline.
/// Retain registration across graph unlinking, removal and Redo branching.
/// The enclosing EditorHistorySession must guard the document revision and
/// verify its current checkpoint before mutation/replay.
/// </summary>
public sealed class FmSynthCompoundHistory
{
    private readonly DocumentWorkspace _workspace;
    private readonly SongDocument _document;
    private readonly FmSynthDefinition _synth;
    private readonly Dictionary<NodeEnvelopeDefinition, NodeEnvelopeHistoryState> _envelopes =
        new(ReferenceEqualityComparer.Instance);
    internal readonly record struct ScriptDraft(string Buffer, int Caret, int Start, int End);
    internal sealed record ScriptState(ScriptDraft Draft, string Applied, TimeSpan? Release)
    {
        internal bool SameContent(ScriptState other)
            => Draft.Buffer == other.Draft.Buffer && Applied == other.Applied && Release == other.Release;
    }
    private readonly Dictionary<ScriptEnvelopeDefinition, ScriptState> _scriptBaselines =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ScriptEnvelopeDefinition, ScriptDraft> _scriptDrafts =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FilterDefinition, FilterDefinitionHistoryState> _filters =
        new(ReferenceEqualityComparer.Instance);

    // Identity, not ObjectId, distinguishes abandoned Redo branches from a
    // newly created object which legitimately reuses the allocator slot.
    private sealed class Creation(SynthSharedObjectCreation edit)
    {
        public SynthSharedObjectCreation Edit { get; } = edit;
        public bool Present { get; set; }
    }
    private readonly Dictionary<SongObject, Creation> _creations = new(ReferenceEqualityComparer.Instance);

    /// <summary>Called inside an owned discrete mutation, never before
    /// the pre-edit checkpoint. Candidate construction does not allocate.</summary>
    public void CreateAndAssign(SongObject candidate, int nodeId)
    {
        VerifyTargets();
        var edit = _document.PrepareSynthSharedObjectCreation(_synth, candidate);
        var oldGraph = _synth.Graph;
        FmSynthNode old = oldGraph.Nodes.Single(node => node.Id == nodeId);
        FmSynthNode replacement = (old, candidate) switch
        {
            (FmEnvelopeNode, NodeEnvelopeDefinition envelope) => new FmEnvelopeNode(nodeId, envelope.Id),
            (FmFilterNode filter, FilterDefinition definition) => new FmFilterNode(nodeId,
                filter.AudioInputNodeId, new FilterInstance(definition), tailSeconds: filter.TailSeconds),
            _ => throw new InvalidOperationException("The new object does not match the Synth node."),
        };
        var graph = new FmSynthGraph(oldGraph.Nodes.Select(node => node.Id == nodeId ? replacement : node),
            oldGraph.OutputNodeId);
        var routes = _synth.ConnectionRoutingHints.Where(route => FmSynthDocumentEditor.ConnectionExists(
            graph, route.SourceNodeId, route.TargetNodeId, route.TargetInputIndex)).ToArray();
        var creation = new Creation(edit);
        _creations.Add(candidate, creation);
        try
        {
            if (candidate is NodeEnvelopeDefinition envelope)
                _envelopes.Add(envelope, NodeEnvelopeHistoryState.Capture(envelope));
            else if (candidate is FilterDefinition filter)
                _filters.Add(filter, FilterDefinitionHistoryState.Capture(filter));
            edit.Transition(true, _document.DocumentRevision, oldGraph, graph, routes);
            creation.Present = true;
        }
        catch
        {
            // Normal validation failures leave the document untouched.
            // Do not retain a rejected registration or invalidate Redo.
            if (!_document.TryGet(candidate.Id, out var live) || !ReferenceEquals(live, candidate))
            {
                _creations.Remove(candidate);
                if (candidate is NodeEnvelopeDefinition env) _envelopes.Remove(env);
                if (candidate is FilterDefinition def) _filters.Remove(def);
            }
            else creation.Present = true;
            throw;
        }
    }

    public FmSynthCompoundHistory(DocumentWorkspace workspace, FmSynthDefinition synth)
    {
        _workspace = workspace;
        _document = workspace.Document;
        _synth = synth;
        VerifyAttached(synth);
    }

    public void Track(NodeEnvelopeDefinition envelope)
    {
        VerifyAttached(envelope);
        if (!_envelopes.ContainsKey(envelope))
            _envelopes.Add(envelope, NodeEnvelopeHistoryState.Capture(envelope));
    }

    internal void Track(ScriptEnvelopeDefinition envelope, ScriptDraft draft)
    {
        VerifyAttached(envelope);
        if (_scriptBaselines.ContainsKey(envelope)) return;
        _scriptBaselines.Add(envelope, new(draft, envelope.Source, envelope.ReleaseDuration));
        _scriptDrafts.Add(envelope, draft);
    }

    internal bool TryGetScriptDraft(ScriptEnvelopeDefinition envelope, out ScriptDraft draft)
        => _scriptDrafts.TryGetValue(envelope, out draft);

    internal void SetScriptDraft(ScriptEnvelopeDefinition envelope, ScriptDraft draft)
    {
        VerifyAttached(envelope);
        if (!_scriptDrafts.ContainsKey(envelope))
            throw new InvalidOperationException("Script Envelope has not been registered with Synth history.");
        _scriptDrafts[envelope] = draft;
    }

    public void Track(FilterDefinition filter)
    {
        VerifyAttached(filter);
        if (!_filters.ContainsKey(filter))
            _filters.Add(filter, FilterDefinitionHistoryState.Capture(filter));
    }

    private void VerifyAttached(SongObject obj)
    {
        if (!ReferenceEquals(_workspace.Document, _document)
            || !_document.TryGet(obj.Id, out SongObject? current)
            || !ReferenceEquals(current, obj))
            throw new InvalidOperationException(
                "The Synth or its owned shared object no longer belongs to the active song.");
    }

    private void VerifyTargets()
    {
        VerifyAttached(_synth);
        foreach (var envelope in _envelopes.Keys)
            if (!_creations.ContainsKey(envelope)) VerifyAttached(envelope);
        foreach (var script in _scriptBaselines.Keys) VerifyAttached(script);
        foreach (var filter in _filters.Keys)
            if (!_creations.ContainsKey(filter)) VerifyAttached(filter);
        foreach (var pair in _creations)
        {
            _document.TryGet(pair.Key.Id, out var live);
            if (pair.Value.Present)
                VerifyAttached(pair.Key);
            else if (ReferenceEquals(live, pair.Key)
                || (live is not null && (!_creations.TryGetValue(live, out var other) || !other.Present)))
                throw new InvalidOperationException("A historical creation ID is occupied outside this history.");
            if (_document.Tombstones.ContainsKey(pair.Key.Id))
                throw new InvalidOperationException("A historical creation ID was tombstoned.");
        }
    }

    public State Capture()
    {
        VerifyTargets();
        var present = _creations.Where(pair => pair.Value.Present).Select(pair => pair.Key)
            .ToHashSet<SongObject>(ReferenceEqualityComparer.Instance);
        bool Included(SongObject obj) => !_creations.ContainsKey(obj) || present.Contains(obj);
        return new(this, FmSynthHistoryState.Capture(_workspace, _synth),
            _envelopes.Keys.Where(Included).ToDictionary(e => e, NodeEnvelopeHistoryState.Capture),
            _filters.Keys.Where(Included).ToDictionary(f => f, FilterDefinitionHistoryState.Capture),
            _scriptDrafts.ToDictionary(pair => pair.Key,
                pair => new ScriptState(pair.Value, pair.Key.Source, pair.Key.ReleaseDuration)),
            present, _document.NextUnallocatedObjectId);
    }

    public sealed class State
    {
        private readonly FmSynthCompoundHistory _owner;
        internal FmSynthHistoryState Graph { get; }
        private readonly IReadOnlyDictionary<NodeEnvelopeDefinition, NodeEnvelopeHistoryState> _envelopes;
        private readonly IReadOnlyDictionary<FilterDefinition, FilterDefinitionHistoryState> _filters;

        private readonly IReadOnlyDictionary<ScriptEnvelopeDefinition, ScriptState> _scripts;
        private readonly HashSet<SongObject> _present;
        internal ObjectId NextId { get; }
        internal bool Contains(SongObject obj) => _present.Contains(obj);
        internal bool Includes(SongObject obj) => !_owner._creations.ContainsKey(obj) || Contains(obj);

        internal State(FmSynthCompoundHistory owner, FmSynthHistoryState graph,
            IReadOnlyDictionary<NodeEnvelopeDefinition, NodeEnvelopeHistoryState> envelopes,
            IReadOnlyDictionary<FilterDefinition, FilterDefinitionHistoryState> filters,
            IReadOnlyDictionary<ScriptEnvelopeDefinition, ScriptState> scripts,
            HashSet<SongObject> present, ObjectId nextId)
        {
            _owner = owner;
            Graph = graph;
            _envelopes = envelopes;
            _filters = filters;
            _scripts = scripts;
            _present = present;
            NextId = nextId;
        }

        internal NodeEnvelopeHistoryState Envelope(NodeEnvelopeDefinition envelope)
            => _envelopes.TryGetValue(envelope, out var state) ? state : _owner._envelopes[envelope];

        internal FilterDefinitionHistoryState Filter(FilterDefinition filter)
            => _filters.TryGetValue(filter, out var state) ? state : _owner._filters[filter];

        internal ScriptState Script(ScriptEnvelopeDefinition envelope)
            => _scripts.TryGetValue(envelope, out var state) ? state : _owner._scriptBaselines[envelope];

        public bool SameContent(State other)
            => ReferenceEquals(_owner, other._owner)
                && NextId == other.NextId
                && _present.SetEquals(other._present)
                && Graph.SameContent(other.Graph)
                && _owner._envelopes.Keys.Where(Includes).All(e => Envelope(e).SameContent(other.Envelope(e)))
                && _owner._filters.Keys.Where(Includes).All(f => Filter(f).SameContent(other.Filter(f)))
                && _owner._scriptBaselines.Keys.All(e => Script(e).SameContent(other.Script(e)));

        public void Restore()
        {
            _owner.Restore(this);
            foreach (var envelope in _owner._scriptBaselines.Keys)
                _owner._scriptDrafts[envelope] = Script(envelope).Draft;
        }
    }

    /// <summary>
    /// Each completed operation on existing objects is either graph/layout
    /// authoring, or authoring one hosted shared object (including a batched
    /// gesture). Replay adjacent checkpoints accordingly. A shared-only
    /// replay never replaces graph/Filter uses; exact generation restoration
    /// naturally reactivates their dormant connections/overrides. A single
    /// creation membership change uses the atomic lifecycle transaction;
    /// other mixed mutations still refuse before touching the document.
    /// </summary>
    private void Restore(State desired)
    {
        VerifyTargets();
        State current = Capture();
        var membership = _creations.Keys.Where(obj => current.Contains(obj) != desired.Contains(obj)).ToArray();
        var envelopes = _envelopes.Keys.Where(e => current.Includes(e) && desired.Includes(e)
            && !desired.Envelope(e).SameContent(current.Envelope(e))).ToArray();
        var filters = _filters.Keys.Where(f => current.Includes(f) && desired.Includes(f)
            && !desired.Filter(f).SameContent(current.Filter(f))).ToArray();

        var scripts = _scriptBaselines.Keys.Where(e => !desired.Script(e).SameContent(current.Script(e))).ToArray();

        if (membership.Length != 0)
        {
            if (membership.Length != 1 || envelopes.Length + filters.Length + scripts.Length != 0
                || !desired.Graph.SamePositionAndBatchPreferences(current.Graph))
                throw new InvalidOperationException("A creation step cannot also change other authored objects or layout.");
            var obj = membership[0];
            bool attach = desired.Contains(obj);
            uint before = obj.Id.Value, after = unchecked(before + 1);
            if (current.NextId.Value != (attach ? before : after)
                || desired.NextId.Value != (attach ? after : before))
                throw new InvalidOperationException("The historical creation allocator state is inconsistent.");
            // The disappearing/appearing object must be at its historical
            // creation contents. Later edits have their own checkpoints.
            State attachedState = attach ? desired : current;
            bool same = obj switch
            {
                NodeEnvelopeDefinition env => attachedState.Envelope(env).SameContent(NodeEnvelopeHistoryState.Capture(env)),
                FilterDefinition def => attachedState.Filter(def).SameContent(FilterDefinitionHistoryState.Capture(def)),
                _ => false,
            };
            if (!same)
                throw new InvalidOperationException("The historical created object changed outside this history.");
            current.Graph.VerifyDependencies();
            desired.Graph.VerifyDependencies(attaching: attach ? obj as FilterDefinition : null);
            var creation = _creations[obj];
            creation.Edit.Transition(attach, _document.DocumentRevision, _synth.Graph,
                desired.Graph.MaterializeGraph(), desired.Graph.Routes);
            creation.Present = attach;
            return;
        }

        if (desired.NextId != current.NextId)
            throw new InvalidOperationException("The allocator changed outside this history.");

        if (envelopes.Length + filters.Length + scripts.Length == 0)
        {
            desired.Graph.Restore(_workspace, _synth);
            return;
        }
        if (envelopes.Length + filters.Length + scripts.Length != 1
            || !desired.Graph.SameGraphAndLayout(current.Graph))
            throw new InvalidOperationException(
                "A shared-object history step must edit one existing object without changing the Synth graph.");

        // Validate all graph dependency identities and non-owned content
        // before touching the shared object. Both snapshots were captured
        // from valid historical states in the same revision-guarded session.
        if (scripts.Length == 1)
        {
            desired.Graph.VerifyDependencies();
            var envelope = scripts[0];
            var state = desired.Script(envelope);
            if (envelope.Source != state.Applied || envelope.ReleaseDuration != state.Release)
                EnvelopeDocumentEditor.UpdateScriptEnvelope(_workspace, envelope, state.Applied, state.Release);
        }
        else if (envelopes.Length == 1)
        {
            desired.Graph.VerifyDependencies();
            var envelope = envelopes[0];
            desired.Envelope(envelope).Restore(_workspace, envelope);
        }
        else
        {
            var filter = filters[0];
            var state = desired.Filter(filter);
            desired.Graph.VerifyDependencies(filter, state);
            state.Restore(_workspace, filter);
        }
    }
}
