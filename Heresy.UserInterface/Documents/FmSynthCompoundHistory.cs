using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// Session-scoped ownership of pre-existing shared objects edited from a
/// Synth. Register immediately before the first owned mutation. Checkpoints
/// taken before registration resolve to that object's immutable baseline.
/// Retain registration across graph unlinking, removal and Redo branching.
/// The enclosing EditorHistorySession must guard the document revision and
/// verify its current checkpoint before mutation/replay.
/// </summary>
internal sealed class FmSynthCompoundHistory
{
    private readonly DocumentWorkspace _workspace;
    private readonly SongDocument _document;
    private readonly FmSynthDefinition _synth;
    private readonly Dictionary<NodeEnvelopeDefinition, NodeEnvelopeHistoryState> _envelopes =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FilterDefinition, FilterDefinitionHistoryState> _filters =
        new(ReferenceEqualityComparer.Instance);

    internal FmSynthCompoundHistory(DocumentWorkspace workspace, FmSynthDefinition synth)
    {
        _workspace = workspace;
        _document = workspace.Document;
        _synth = synth;
        VerifyAttached(synth);
    }

    internal void Track(NodeEnvelopeDefinition envelope)
    {
        VerifyAttached(envelope);
        if (!_envelopes.ContainsKey(envelope))
            _envelopes.Add(envelope, NodeEnvelopeHistoryState.Capture(envelope));
    }

    internal void Track(FilterDefinition filter)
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
        foreach (var envelope in _envelopes.Keys) VerifyAttached(envelope);
        foreach (var filter in _filters.Keys) VerifyAttached(filter);
    }

    internal State Capture()
    {
        VerifyTargets();
        return new(this, FmSynthHistoryState.Capture(_workspace, _synth),
            _envelopes.Keys.ToDictionary(e => e, NodeEnvelopeHistoryState.Capture),
            _filters.Keys.ToDictionary(f => f, FilterDefinitionHistoryState.Capture));
    }

    internal sealed class State
    {
        private readonly FmSynthCompoundHistory _owner;
        internal FmSynthHistoryState Graph { get; }
        private readonly IReadOnlyDictionary<NodeEnvelopeDefinition, NodeEnvelopeHistoryState> _envelopes;
        private readonly IReadOnlyDictionary<FilterDefinition, FilterDefinitionHistoryState> _filters;

        internal State(FmSynthCompoundHistory owner, FmSynthHistoryState graph,
            IReadOnlyDictionary<NodeEnvelopeDefinition, NodeEnvelopeHistoryState> envelopes,
            IReadOnlyDictionary<FilterDefinition, FilterDefinitionHistoryState> filters)
        {
            _owner = owner;
            Graph = graph;
            _envelopes = envelopes;
            _filters = filters;
        }

        internal NodeEnvelopeHistoryState Envelope(NodeEnvelopeDefinition envelope)
            => _envelopes.TryGetValue(envelope, out var state) ? state : _owner._envelopes[envelope];

        internal FilterDefinitionHistoryState Filter(FilterDefinition filter)
            => _filters.TryGetValue(filter, out var state) ? state : _owner._filters[filter];

        internal bool SameContent(State other)
            => ReferenceEquals(_owner, other._owner)
                && Graph.SameContent(other.Graph)
                && _owner._envelopes.Keys.All(e => Envelope(e).SameContent(other.Envelope(e)))
                && _owner._filters.Keys.All(f => Filter(f).SameContent(other.Filter(f)));

        internal void Restore() => _owner.Restore(this);
    }

    /// <summary>
    /// Each completed operation on existing objects is either graph/layout
    /// authoring, or authoring one hosted shared object (including a batched
    /// gesture). Replay adjacent checkpoints accordingly. A shared-only
    /// replay never replaces graph/Filter uses; exact generation restoration
    /// naturally reactivates their dormant connections/overrides. A mixed
    /// mutation is not yet supported: object creation+assignment requires a
    /// separate lifecycle transaction, not a partial restore.
    /// </summary>
    private void Restore(State desired)
    {
        VerifyTargets();
        State current = Capture();
        var envelopes = _envelopes.Keys.Where(e =>
            !desired.Envelope(e).SameContent(current.Envelope(e))).ToArray();
        var filters = _filters.Keys.Where(f =>
            !desired.Filter(f).SameContent(current.Filter(f))).ToArray();

        if (envelopes.Length + filters.Length == 0)
        {
            desired.Graph.Restore(_workspace, _synth);
            return;
        }
        if (envelopes.Length + filters.Length != 1
            || !desired.Graph.SameGraphAndLayout(current.Graph))
            throw new InvalidOperationException(
                "A shared-object history step must edit one existing object without changing the Synth graph.");

        // Validate all graph dependency identities and non-owned content
        // before touching the shared object. Both snapshots were captured
        // from valid historical states in the same revision-guarded session.
        if (envelopes.Length == 1)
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
