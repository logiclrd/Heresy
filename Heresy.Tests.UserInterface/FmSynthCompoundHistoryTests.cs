using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthCompoundHistoryTests
{
    private sealed class Comparer : IEqualityComparer<FmSynthCompoundHistory.State>
    {
        public bool Equals(FmSynthCompoundHistory.State? a, FmSynthCompoundHistory.State? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.SameContent(b));
        public int GetHashCode(FmSynthCompoundHistory.State state) => 0;
    }

    private static EditorHistorySession<FmSynthCompoundHistory.State> Session(
        DocumentWorkspace work, FmSynthCompoundHistory compound)
        => new(compound.Capture, state => state.Restore(),
            (_, _) => throw new InvalidOperationException("No idle timer expected."),
            error => throw error, new Comparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (work.Document, work.Document.DocumentRevision)));

    private static void Edit(EditorHistorySession<FmSynthCompoundHistory.State> session,
        Action action, EditorEditBoundary boundary = EditorEditBoundary.Discrete)
        => session.Edit(boundary, () => { action(); return true; });

    [TestCase(false)]
    [TestCase(true)]
    public void CreationSharesCursorWithLaterEditsAndBranchReusesId(bool filter)
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        int node = filter ? FmSynthDocumentEditor.AddFilterNode(work, synth, 300, 80)
            : FmSynthDocumentEditor.AddEnvelopeNode(work, synth, ObjectId.None, 300, 80);
        var compound = new FmSynthCompoundHistory(work, synth);
        using var history = Session(work, compound);
        Edit(history, () => FmSynthDocumentEditor.MoveNode(work, synth, node, 400, 80));
        ObjectId id = work.Document.NextUnallocatedObjectId;
        SongObject first = filter ? new FilterDefinition(id, "First") : new NodeEnvelopeDefinition(id, "First");
        Edit(history, () => compound.CreateAndAssign(first, node));
        Assert.That(work.Document.Objects[id], Is.SameAs(first));
        if (first is FilterDefinition def)
        {
            compound.Track(def);
            Edit(history, () => FilterDocumentEditor.AddStage(work, def));
            Assert.That(def.Stages.Count, Is.EqualTo(2));
        }
        else if (first is NodeEnvelopeDefinition env)
        {
            compound.Track(env);
            Edit(history, () => EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work, env, -12, 12));
            Assert.That(env.Vmin, Is.EqualTo(-12));
        }
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(work.Document.Objects.ContainsKey(id), Is.False);
        Assert.That(work.Document.Tombstones.ContainsKey(id), Is.False);
        Assert.That(work.Document.NextUnallocatedObjectId, Is.EqualTo(id));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(synth.NodePositions.Single(p => p.NodeId == node).X, Is.EqualTo(300));
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(work.Document.Objects[id], Is.SameAs(first));
        Assert.That(history.TryRedo(), Is.True);
        if (first is FilterDefinition restoredFilter)
            Assert.That(restoredFilter.Stages.Count, Is.EqualTo(2));
        else Assert.That(((NodeEnvelopeDefinition)first).Vmin, Is.EqualTo(-12));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(history.TryUndo(), Is.True);
        SongObject second = filter ? new FilterDefinition(id, "Second") : new NodeEnvelopeDefinition(id, "Second");
        Edit(history, () => compound.CreateAndAssign(second, node));
        Assert.That(work.Document.Objects[id], Is.SameAs(second));
        Assert.That(history.CanRedo, Is.False);
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(work.Document.Objects.ContainsKey(id), Is.False);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(work.Document.Objects[id], Is.SameAs(second));
        Assert.That(history.CanRedo, Is.False);
    }

    [Test]
    public void RejectedCreationPreservesExistingRedoBranch()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        int node = FmSynthDocumentEditor.AddEnvelopeNode(work, synth, ObjectId.None, 300, 80);
        var compound = new FmSynthCompoundHistory(work, synth);
        using var history = Session(work, compound);
        var first = new NodeEnvelopeDefinition(work.Document.NextUnallocatedObjectId, "First");
        Edit(history, () => compound.CreateAndAssign(first, node));
        Assert.That(history.TryUndo(), Is.True);
        var wrong = new FilterDefinition(first.Id, "Wrong kind");
        uint revision = work.Document.DocumentRevision;
        Assert.Throws<InvalidOperationException>(() => Edit(history, () => compound.CreateAndAssign(wrong, node)));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
        Assert.That(history.CanRedo, Is.True);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(work.Document.Objects[first.Id], Is.SameAs(first));
    }

    [Test]
    public void FirstOwnedEnvelopeEditPreservesEarlierGraphHistoryAndSurvivesUnlink()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
        var unrelated = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Unrelated");
        int node = FmSynthDocumentEditor.AddEnvelopeNode(work, synth, envelope.Id, 300, 80);
        var other = FmSynthDocumentEditor.CreateFmSynth(work, "Other Synth");
        FmSynthDocumentEditor.AddEnvelopeNode(work, other, envelope.Id, 300, 80);
        var originalRange = (envelope.Vmin, envelope.Vmax);
        var originalGraph = other.Graph;
        var compound = new FmSynthCompoundHistory(work, synth);
        using var history = Session(work, compound);

        Edit(history, () => FmSynthDocumentEditor.MoveNode(work, synth, node, 400, 150));
        var beforeRegistration = compound.Capture();
        compound.Track(envelope);
        Assert.That(beforeRegistration.SameContent(compound.Capture()), Is.True,
            "first registration alone must not change history content");
        uint audio = work.Document.AudioRevision;
        Edit(history, () => EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work,
            envelope, -2, 2));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        Edit(history, () => FmSynthDocumentEditor.RemoveNode(work, synth, node));
        Assert.That(synth.Graph.Nodes.Any(n => n.Id == node), Is.False);
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(synth.Graph.Nodes.Any(n => n.Id == node), Is.True);
        var graph = synth.Graph;
        audio = work.Document.AudioRevision;
        Assert.That(history.TryUndo(), Is.True);
        Assert.That((envelope.Vmin, envelope.Vmax), Is.EqualTo(originalRange));
        Assert.That(synth.Graph, Is.SameAs(graph));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(synth.NodePositions.Single(p => p.NodeId == node).X, Is.EqualTo(300));
        Assert.That(history.CanUndo, Is.False);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That((envelope.Vmin, envelope.Vmax), Is.EqualTo((-2.0, 2.0)));
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(synth.Graph.Nodes.Any(n => n.Id == node), Is.False);
        Assert.That(work.Document.Objects[envelope.Id], Is.SameAs(envelope));
        Assert.That(work.Document.Objects[unrelated.Id], Is.SameAs(unrelated));
        Assert.That(other.Graph, Is.SameAs(originalGraph));
    }

    [Test]
    public void SharedFilterReplayReactivatesDormantWiresAndOverridesInAllUses()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var use = new FilterInstance(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        var originalStage = filter.GetStage(1);
        var originalGenerations = filter.StageGenerationsForPersistence;
        int next = filter.NextStageIdForPersistence;
        var wire = new FmFilterParameterConnection(1, FilterKind.OnePole,
            originalGenerations[1], "CutoffHz", 0);
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, .25),
            new FmFilterNode(1, configuration: use, connections: [wire])], 1);
        var other = FmSynthDocumentEditor.CreateFmSynth(work, "Other");
        other.Graph = new FmSynthGraph([new FmFilterNode(0, configuration: use)], 0);
        var otherUse = ((FmFilterNode)other.Graph.Nodes.Single()).Configuration!;
        var compound = new FmSynthCompoundHistory(work, synth);
        using var history = Session(work, compound);
        compound.Track(filter);
        var graph = synth.Graph;
        var node = (FmFilterNode)graph.Nodes.Single(n => n.Id == 1);
        List<ObjectId> notifications = [];
        work.SharedAudioObjectCommitted += (_, args) => notifications.Add(args.ObjectId);

        Edit(history, () => FilterDocumentEditor.ApplyStage(work, filter, 1, originalStage,
            "changed", FilterKind.FirLowPass,
            new FilterStageDefinition(1, "changed", FilterKind.FirLowPass).DefaultParameters));
        Assert.That(node.StaleConnections, Is.EqualTo(new[] { wire }));
        Assert.That(otherUse.GetOverrides(1), Is.Empty);
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.OnePole));
        Assert.That(filter.NextStageIdForPersistence, Is.EqualTo(next));
        Assert.That(filter.StageGenerationsForPersistence, Is.EqualTo(originalGenerations));
        Assert.That(node.StaleConnections, Is.Empty);
        Assert.That(otherUse.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
        Assert.That(node.Configuration!.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
        Assert.That(synth.Graph, Is.SameAs(graph));
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(node.StaleConnections, Is.EqualTo(new[] { wire }));
        Assert.That(otherUse.GetOverrides(1), Is.Empty);
        Assert.That(work.Document.Objects[filter.Id], Is.SameAs(filter));
        Assert.That(notifications, Is.EqualTo(new[] {filter.Id, filter.Id, filter.Id}));
    }

    [Test]
    public void GestureCoalescesAndLateRegistrationDoesNotConsumeRedo()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
        var filter = FilterDocumentEditor.CreateFilter(work, "Later");
        var original = (envelope.Vmin, envelope.Vmax);
        var compound = new FmSynthCompoundHistory(work, synth);
        using var history = Session(work, compound);
        compound.Track(envelope);
        Edit(history, () => EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work,
            envelope, -2, 2), EditorEditBoundary.Gesture);
        Edit(history, () => EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work,
            envelope, -3, 3), EditorEditBoundary.Gesture);
        Assert.That(history.HasPendingEdit, Is.True);
        Assert.That(history.TryUndo(), Is.True);
        Assert.That((envelope.Vmin, envelope.Vmax), Is.EqualTo(original));
        Assert.That(history.CanUndo, Is.False);
        compound.Track(filter);
        Assert.That(history.Edit(EditorEditBoundary.Discrete, () => false), Is.False);
        Assert.That(history.CanRedo, Is.True);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That((envelope.Vmin, envelope.Vmax), Is.EqualTo((-3.0, 3.0)));
        Assert.That(history.TryUndo(), Is.True);
        Edit(history, () => EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work,
            envelope, -4, 4));
        Assert.That(history.CanRedo, Is.False);
    }

    [Test]
    public void ExternalRevisionOrMissingOwnedObjectRefusesWithoutPartialReplay()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
        var compound = new FmSynthCompoundHistory(work, synth);
        using var history = Session(work, compound);
        compound.Track(envelope);
        Edit(history, () => EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work,
            envelope, -2, 2));
        work.Document.Remove(envelope.Id);
        uint revision = work.Document.DocumentRevision;
        Assert.Throws<InvalidOperationException>(() => history.TryUndo());
        Assert.Throws<InvalidOperationException>(() => compound.Capture());
        Assert.That(history.CanUndo, Is.True);
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
        Assert.That((envelope.Vmin, envelope.Vmax), Is.EqualTo((-2.0, 2.0)));
    }

    [Test]
    public void MixedGraphAndSharedReplayRefusesBeforeChangingEither()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
        var compound = new FmSynthCompoundHistory(work, synth);
        compound.Track(envelope);
        var before = compound.Capture();
        EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work, envelope, -2, 2);
        FmSynthDocumentEditor.MoveNode(work, synth, 0, 400, 250);
        uint revision = work.Document.DocumentRevision;
        Assert.Throws<InvalidOperationException>(() => before.Restore());
        Assert.That(synth.NodePositions.Single().X, Is.EqualTo(400));
        Assert.That((envelope.Vmin, envelope.Vmax), Is.EqualTo((-2.0, 2.0)));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
    }
}
