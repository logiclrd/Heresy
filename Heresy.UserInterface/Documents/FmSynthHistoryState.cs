using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>Lossless local graph/layout checkpoint, bound to the original
/// live Synth and song. Immutable nodes may be shared; configured Filter
/// uses are copied both on capture and on replay. Shared definitions are
/// guarded dependencies, not owned by this payload. The editor session must
/// additionally guard the document revision and its own shared edits.</summary>
public sealed class FmSynthHistoryState
{
    private readonly SongDocument _document;
    private readonly FmSynthDefinition _target;
    private readonly int _output;
    private readonly FmSynthNode[] _nodes;
    private readonly FmSynthNodePosition[] _positions;
    private readonly FmSynthConnectionRoutingHint[] _routes;
    private readonly int[] _batchNodes;
    private readonly Dictionary<FilterDefinition, FilterDependency> _filters =
        new(ReferenceEqualityComparer.Instance);

    private sealed record FilterDependency(
        SongObject? DocumentObject, FilterDefinitionHistoryState State);

    private FmSynthHistoryState(DocumentWorkspace workspace, FmSynthDefinition synth)
    {
        _document = workspace.Document;
        _target = synth;
        VerifyTarget(workspace, synth);
        _output = synth.Graph.OutputNodeId;
        _nodes = synth.Graph.Nodes.Select(CopyNode).ToArray();
        _positions = synth.NodePositions.ToArray();
        // Routing hints themselves contain only immutable values.
        _routes = synth.ConnectionRoutingHints.ToArray();
        _batchNodes = synth.FilterBatchChangesNodeIds.OrderBy(id => id).ToArray();
        foreach (FmFilterNode node in _nodes.OfType<FmFilterNode>())
        {
            if (node.Configuration is not FilterInstance use
                || _filters.ContainsKey(use.Definition))
                continue;
            _document.TryGet(use.DefinitionId, out SongObject? stored);
            _filters.Add(use.Definition, new FilterDependency(stored,
                FilterDefinitionHistoryState.Capture(use.Definition)));
        }
    }

    public static FmSynthHistoryState Capture(DocumentWorkspace workspace,
        FmSynthDefinition synth) => new(workspace, synth);

    private void VerifyTarget(DocumentWorkspace workspace, FmSynthDefinition synth)
    {
        if (!ReferenceEquals(workspace.Document, _document)
            || !ReferenceEquals(synth, _target)
            || !_document.TryGet(synth.Id, out SongObject? stored)
            || !ReferenceEquals(stored, synth))
            throw new InvalidOperationException(
                "The historical Synth no longer belongs to the active song.");
    }

    internal void VerifyDependencies(FilterDefinition? ownedFilter = null,
        FilterDefinitionHistoryState? historicalState = null, FilterDefinition? attaching = null)
    {
        foreach ((FilterDefinition definition, FilterDependency saved) in _filters)
        {
            _document.TryGet(definition.Id, out SongObject? current);
            // For a compound shared-only replay, validate the intended
            // historical definition against this graph's captured dependency,
            // not against its currently live (about to be restored) stages.
            FilterDefinitionHistoryState actual = ReferenceEquals(definition, ownedFilter)
                ? historicalState ?? throw new ArgumentNullException(nameof(historicalState))
                : FilterDefinitionHistoryState.Capture(definition);
            bool identityMatches = ReferenceEquals(definition, attaching)
                ? current is null && ReferenceEquals(saved.DocumentObject, definition)
                : ReferenceEquals(current, saved.DocumentObject);
            if (!identityMatches || !saved.State.SameContent(actual))
                throw new InvalidOperationException(
                    "A shared Filter definition changed outside this Synth history.");
        }
    }

    // Definition state is guarded separately from graph/layout content.
    // A shared-only history step must not reconstruct an unchanged graph.
    internal bool SameGraphAndLayout(FmSynthHistoryState other)
        => ReferenceEquals(_document, other._document)
            && ReferenceEquals(_target, other._target)
            && SameGraph(other)
            && _positions.SequenceEqual(other._positions)
            && _routes.Length == other._routes.Length
            && _routes.Zip(other._routes).All(pair => SameRoute(pair.First, pair.Second))
            && _batchNodes.SequenceEqual(other._batchNodes);

    public bool SameContent(FmSynthHistoryState other)
        => SameGraphAndLayout(other)
            && _filters.Count == other._filters.Count
            && _filters.All(pair => other._filters.TryGetValue(pair.Key, out FilterDependency? dependency)
                && ReferenceEquals(pair.Value.DocumentObject, dependency.DocumentObject)
                && pair.Value.State.SameContent(dependency.State));

    internal bool SamePositionAndBatchPreferences(FmSynthHistoryState other)
        => _positions.SequenceEqual(other._positions) && _batchNodes.SequenceEqual(other._batchNodes);

    internal FmSynthGraph MaterializeGraph() => new(_nodes.Select(CopyNode), _output);
    internal IReadOnlyList<FmSynthConnectionRoutingHint> Routes => _routes;

    private bool SameGraph(FmSynthHistoryState other)
        => _output == other._output && _nodes.Length == other._nodes.Length
            && _nodes.Zip(other._nodes).All(pair => SameNode(pair.First, pair.Second));

    /// <summary>Restore the live Synth in place. Do not prune stale routing
    /// hints or normalize historical unassigned/missing object references.
    /// Validate before publishing; layout-only replay leaves the graph and
    /// audio revision unchanged. Equal authored states are a no-op.</summary>
    public bool Restore(DocumentWorkspace workspace, FmSynthDefinition synth)
    {
        VerifyTarget(workspace, synth);
        VerifyDependencies();
        FmSynthHistoryState current = Capture(workspace, synth);
        if (SameContent(current))
            return false;

        bool audio = !SameGraph(current);
        FmSynthGraph? replacement = audio
            ? new FmSynthGraph(_nodes.Select(CopyNode), _output) : null;
        if (replacement is not null)
            FmSoundSourceReferences.Validate(_document, synth.Id, replacement);

        // Reserve storage before publishing any changes to the live object.
        synth.NodePositions.EnsureCapacity(_positions.Length);
        synth.ConnectionRoutingHints.EnsureCapacity(_routes.Length);
        synth.FilterBatchChangesNodeIds.EnsureCapacity(_batchNodes.Length);
        if (replacement is not null)
            synth.Graph = replacement;
        synth.NodePositions.Clear();
        synth.NodePositions.AddRange(_positions);
        synth.ConnectionRoutingHints.Clear();
        synth.ConnectionRoutingHints.AddRange(_routes);
        synth.FilterBatchChangesNodeIds.Clear();
        synth.FilterBatchChangesNodeIds.UnionWith(_batchNodes);
        _document.MarkChanged(affectsAudio: audio);
        return true;
    }

    private static FmSynthNode CopyNode(FmSynthNode node) => node switch
    {
        FmFilterNode filter => new FmFilterNode(filter.Id, filter.AudioInputNodeId,
            filter.Configuration, filter.Connections, filter.TailSeconds),
        FmConstantNode or FmNoiseNode or FmOscillatorNode or FmSoundSourceNode
            or FmEnvelopeNode or FmOperatorNode or FmMultiNode => node,
        _ => throw new NotSupportedException(
            $"Synth history does not support node type {node.GetType().Name}."),
    };

    private static bool SameRoute(FmSynthConnectionRoutingHint a,
        FmSynthConnectionRoutingHint b)
        => a.SourceNodeId == b.SourceNodeId && a.TargetNodeId == b.TargetNodeId
            && a.TargetInputIndex == b.TargetInputIndex
            && a.RoutePoints.SequenceEqual(b.RoutePoints);

    private static bool SameUse(FilterInstance? a, FilterInstance? b)
        => a is null ? b is null : b is not null
            && ReferenceEquals(a.Definition, b.Definition)
            && a.HasSameHistoryOverrides(b);

    private static bool SameNode(FmSynthNode a, FmSynthNode b)
    {
        if (a.Id != b.Id)
            return false;
        if (ReferenceEquals(a, b))
            return true;
        return (a, b) switch
        {
            (FmConstantNode x, FmConstantNode y) => x.Value == y.Value,
            (FmNoiseNode x, FmNoiseNode y) =>
                (x.Minimum, x.Maximum) == (y.Minimum, y.Maximum),
            (FmOscillatorNode x, FmOscillatorNode y) =>
                (x.Waveform, x.FrequencyHz, x.Minimum, x.Maximum,
                    x.MultiplierNodeId, x.ExponentialMultiplier, x.Constant, x.Curvature)
                == (y.Waveform, y.FrequencyHz, y.Minimum, y.Maximum,
                    y.MultiplierNodeId, y.ExponentialMultiplier, y.Constant, y.Curvature),
            (FmSoundSourceNode x, FmSoundSourceNode y) =>
                (x.SourceId, x.FrequencyHz, x.MultiplierNodeId,
                    x.ExponentialMultiplier, x.Constant)
                == (y.SourceId, y.FrequencyHz, y.MultiplierNodeId,
                    y.ExponentialMultiplier, y.Constant),
            (FmEnvelopeNode x, FmEnvelopeNode y) => x.EnvelopeId == y.EnvelopeId,
            (FmOperatorNode x, FmOperatorNode y) => x.Operation == y.Operation
                && x.InputNodeIds.SequenceEqual(y.InputNodeIds),
            (FmMultiNode x, FmMultiNode y) =>
                (x.InputNodeId, x.Distribution, x.Detune, x.VoiceCount,
                    x.HarmonicComponents, x.ChordComponents, x.RandomizePhase,
                    x.GainCompensation, x.CycleLength)
                == (y.InputNodeId, y.Distribution, y.Detune, y.VoiceCount,
                    y.HarmonicComponents, y.ChordComponents, y.RandomizePhase,
                    y.GainCompensation, y.CycleLength),
            (FmFilterNode x, FmFilterNode y) =>
                x.AudioInputNodeId == y.AudioInputNodeId && x.TailSeconds == y.TailSeconds
                && x.Connections.SequenceEqual(y.Connections)
                && SameUse(x.Configuration, y.Configuration),
            _ => false,
        };
    }
}
