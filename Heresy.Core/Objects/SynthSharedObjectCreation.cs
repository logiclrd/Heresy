using System.Collections.Generic;

using Heresy.Core.FmSynthesis;

namespace Heresy.Core.Objects;

/// <summary>
/// Exact membership/placement of one object created by a Synth assignment.
/// This is a reusable transition descriptor, not a separate history cursor.
/// The enclosing guarded Synth history supplies the adjacent graph state,
/// preserving all other authored state and retaining this object's identity
/// across Undo and Redo. The descriptor can be discarded on branching.
/// </summary>
public sealed class SynthSharedObjectCreation
{
    internal SynthSharedObjectCreation(SongDocument document, FmSynthDefinition synth,
        SongObject obj, SongTreeFolder folder, int index)
    {
        Document = document;
        Synth = synth;
        Object = obj;
        Folder = folder;
        Index = index;
        TreeNode = new SongTreeObject(obj.Name, obj.Id);
    }

    internal SongDocument Document { get; }
    internal FmSynthDefinition Synth { get; }
    public SongObject Object { get; }
    internal SongTreeFolder Folder { get; }
    internal int Index { get; }
    internal SongTreeObject TreeNode { get; }

    public void Transition(bool present, uint expectedRevision,
        FmSynthGraph expectedGraph, FmSynthGraph replacement,
        IReadOnlyList<FmSynthConnectionRoutingHint> routes)
        => Document.ReplaySynthSharedObjectCreation(this, present, expectedRevision,
            expectedGraph, replacement, routes);
}
