using System;
using System.Linq;

using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthHistoryStateTests
{
    [Test]
    public void CompleteGraphLayoutAndDormantUsesRoundTripWithoutAliasing()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "History");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var originalStage = filter.GetStage(1);
        int nextStage = filter.NextStageIdForPersistence;
        var generations = filter.StageGenerationsForPersistence;
        var use = new FilterInstance(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        var wire = new FmFilterParameterConnection(1, FilterKind.OnePole,
            generations[1], "CutoffHz", 0);
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        FmSynthGraph MakeGraph() => new(new FmSynthNode[]
        {
            new FmConstantNode(0, 0.25),
            new FmNoiseNode(2, -0.75, 0.5),
            new FmOscillatorNode(3, FmOscillatorWaveform.Square, 220,
                -0.6, 0.8, 0, true, true, -2.5),
            new FmMultiNode(4, 3, FmMultiDistribution.Chord, 42, 6,
                "1 3/2 2", "0 3 7", false, true, 123.5),
            new FmSoundSourceNode(7, (ObjectId)999U, 330, 0, true, true),
            new FmEnvelopeNode(8, (ObjectId)998U),
            new FmFilterNode(9, 4, use, [wire], 0.125),
            new FmOperatorNode(10, FmOperatorKind.Add, [9, 8, 9]),
            new FmFilterNode(11, configuration: use),
        }, 10);
        synth.Graph = MakeGraph();
        synth.NodePositions.Clear();
        synth.NodePositions.AddRange([new(3, -23, 50), new(11, 120, -60)]);
        // Preserve even routing metadata that is no longer an active wire.
        synth.ConnectionRoutingHints.Add(new(0, 9, 3, [new(-12, 34), new(56, -78)]));
        synth.FilterBatchChangesNodeIds.Add(9);
        var before = FmSynthHistoryState.Capture(work, synth);
        synth.Graph = MakeGraph();
        Assert.That(before.SameContent(FmSynthHistoryState.Capture(work, synth)), Is.True,
            "independently built equivalent nodes are a no-op");
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, 5)], 0);
        synth.NodePositions.Clear();
        synth.ConnectionRoutingHints.Clear();
        synth.FilterBatchChangesNodeIds.Clear();
        var after = FmSynthHistoryState.Capture(work, synth);
        uint documentRevision = work.Document.DocumentRevision;
        uint audioRevision = work.Document.AudioRevision;

        Assert.That(before.Restore(work, synth), Is.True);
        Assert.That(work.Document.Objects[synth.Id], Is.SameAs(synth));
        Assert.That(before.SameContent(FmSynthHistoryState.Capture(work, synth)), Is.True);
        Assert.That(synth.Graph.Nodes.Select(n => n.Id), Is.EqualTo(new[] {0, 2, 3, 4, 7, 8, 9, 10, 11}));
        Assert.That(synth.Graph.OutputNodeId, Is.EqualTo(10));
        Assert.That(synth.NodePositions, Is.EqualTo(new FmSynthNodePosition[] {new(3, -23, 50), new(11, 120, -60)}));
        Assert.That(synth.ConnectionRoutingHints.Single().RoutePoints,
            Is.EqualTo(new FmSynthRoutePoint[] {new(-12, 34), new(56, -78)}));
        Assert.That(synth.FilterBatchChangesNodeIds, Is.EquivalentTo(new[] {9}));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(documentRevision + 1));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audioRevision + 1));

        var restored = synth.Graph.Nodes.OfType<FmFilterNode>().ToArray();
        var firstUse = restored[0].Configuration!;
        Assert.That(firstUse.Definition, Is.SameAs(filter));
        Assert.That(restored[1].Configuration!.Definition, Is.SameAs(filter));
        Assert.That(firstUse, Is.Not.SameAs(restored[1].Configuration));
        Assert.That(firstUse.HasSameHistoryOverrides(use), Is.True);
        Assert.That(firstUse.GetOverrides(1), Is.Empty);
        Assert.That(restored[0].StaleConnections, Is.EqualTo(new[] {wire}));
        Assert.That(firstUse.Revision, Is.EqualTo(use.Revision));

        Assert.That(after.Restore(work, synth), Is.True);
        Assert.That(before.Restore(work, synth), Is.True);
        var again = synth.Graph.Nodes.OfType<FmFilterNode>().First().Configuration!;
        Assert.That(again, Is.Not.SameAs(firstUse));
        Assert.That(again.HasSameHistoryOverrides(use), Is.True);
        // A later legitimate definition-generation replay reactivates both
        // the dormant override and the stale modulation port.
        filter.RestoreHistoricalStages([originalStage], nextStage, generations);
        Assert.That(again.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
        Assert.That(synth.Graph.Nodes.OfType<FmFilterNode>().First().StaleConnections, Is.Empty);
    }

    [Test]
    public void LayoutOnlyReplayKeepsGraphAndAudioRevisionAndNoOpKeepsBothRevisions()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Layout");
        var before = FmSynthHistoryState.Capture(work, synth);
        FmSynthDocumentEditor.MoveNode(work, synth, 0, -100, 80);
        var graph = synth.Graph;
        uint doc = work.Document.DocumentRevision;
        uint audio = work.Document.AudioRevision;
        Assert.That(before.Restore(work, synth), Is.True);
        Assert.That(synth.Graph, Is.SameAs(graph));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc + 1));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        Assert.That(before.Restore(work, synth), Is.False);
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc + 1));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
    }

    [Test]
    public void DormantOverrideDifferencesAreMeaningfulAndCapturedUsesArePrivate()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Dormant");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var use = new FilterInstance(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        synth.Graph = new FmSynthGraph([new FmFilterNode(0, configuration: use)], 0);
        var live = ((FmFilterNode)synth.Graph.Nodes.Single()).Configuration!;
        var originalStage = filter.GetStage(1);
        int nextStage = filter.NextStageIdForPersistence;
        var generations = filter.StageGenerationsForPersistence;
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        var before = FmSynthHistoryState.Capture(work, synth);
        synth.Graph = new FmSynthGraph([new FmFilterNode(0,
            configuration: new FilterInstance(filter))], 0);
        var empty = FmSynthHistoryState.Capture(work, synth);
        Assert.That(before.SameContent(empty), Is.False);
        Assert.That(before.Restore(work, synth), Is.True);
        var restored = ((FmFilterNode)synth.Graph.Nodes.Single()).Configuration!;
        Assert.That(restored.HasSameHistoryOverrides(live), Is.True);
        filter.RestoreHistoricalStages([originalStage], nextStage, generations);
        // Changing an old live instance after capture must not mutate history.
        live.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(4200));
        Assert.That(restored.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        Assert.That(empty.Restore(work, synth), Is.True);
        Assert.That(before.Restore(work, synth), Is.True);
        filter.RestoreHistoricalStages([originalStage], nextStage, generations);
        Assert.That(((FmFilterNode)synth.Graph.Nodes.Single()).Configuration!
            .GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
    }

    [Test]
    public void SharedDefinitionChangeOrWrongTargetRefusesWithoutPartialRestore()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Guarded");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        synth.Graph = new FmSynthGraph([new FmFilterNode(0,
            configuration: new FilterInstance(filter))], 0);
        var before = FmSynthHistoryState.Capture(work, synth);
        var other = FmSynthDocumentEditor.CreateFmSynth(work, "Other");
        Assert.Throws<InvalidOperationException>(() => before.Restore(work, other));
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, 2)], 0);
        FmSynthDocumentEditor.MoveNode(work, synth, 0, 300, 400);
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        var graph = synth.Graph;
        var positions = synth.NodePositions.ToArray();
        uint doc = work.Document.DocumentRevision;
        uint audio = work.Document.AudioRevision;
        Assert.Throws<InvalidOperationException>(() => before.Restore(work, synth));
        Assert.That(synth.Graph, Is.SameAs(graph));
        Assert.That(synth.NodePositions, Is.EqualTo(positions));
        Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.FirLowPass));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
    }

    [Test]
    public void DetachedDefinitionRemainsDetachedAndSharedBetweenRestoredUses()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Detached");
        var filter = FilterDocumentEditor.CreateFilter(work, "Deleted");
        var use = new FilterInstance(filter);
        synth.Graph = new FmSynthGraph([new FmFilterNode(0, configuration: use),
            new FmFilterNode(1, configuration: use)], 0);
        work.Document.Remove(filter.Id);
        var before = FmSynthHistoryState.Capture(work, synth);
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, 1)], 0);
        Assert.That(before.Restore(work, synth), Is.True);
        Assert.That(work.Document.TryGet(filter.Id, out _), Is.False);
        var uses = synth.Graph.Nodes.OfType<FmFilterNode>().Select(n => n.Configuration!).ToArray();
        Assert.That(uses[0].Definition, Is.SameAs(filter));
        Assert.That(uses[1].Definition, Is.SameAs(filter));
        Assert.That(uses[0], Is.Not.SameAs(uses[1]));
    }
}
