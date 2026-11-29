using System;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>Detached authored state of a shared Envelope. Both the standalone
/// and a future Synth-owned compound snapshot can use the same payload.</summary>
internal sealed class NodeEnvelopeHistoryState
{
    private readonly EnvelopeNode[] _nodes;
    private readonly ObjectId _id;
    private readonly int _start, _end;
    private readonly EnvelopeSustainLoopMode _mode;
    private readonly double _min, _max;

    private NodeEnvelopeHistoryState(NodeEnvelopeDefinition envelope)
    {
        _id = envelope.Id;
        _nodes = envelope.Nodes.ToArray();
        _start = envelope.SustainStartIndex;
        _end = envelope.SustainEndIndex;
        _mode = envelope.SustainLoopMode;
        _min = envelope.Vmin;
        _max = envelope.Vmax;
    }

    internal static NodeEnvelopeHistoryState Capture(NodeEnvelopeDefinition envelope) => new(envelope);

    internal bool SameContent(NodeEnvelopeHistoryState other)
        => _id == other._id && _start == other._start && _end == other._end
            && _mode == other._mode && _min == other._min && _max == other._max
            && _nodes.SequenceEqual(other._nodes);

    internal void Restore(DocumentWorkspace workspace, NodeEnvelopeDefinition envelope)
    {
        if (envelope.Id != _id)
            throw new InvalidOperationException("Cannot restore an Envelope into a different object.");
        EnvelopeDocumentEditor.UpdateNodeEnvelope(workspace, envelope, _nodes,
            _start, _end, _mode, _min, _max);
    }
}
