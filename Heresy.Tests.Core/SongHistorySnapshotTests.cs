using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SongHistorySnapshotTests
{
    [Test]
    public void MaterializationIsIndependentAndRestoresTreeIdsDeletedObjectsAndSampleOwnership()
    {
        SongDocument song = new();
        SampleDefinition sample = SampleDefinition.CreateImported(song.AllocateObjectId(),
            "Sample", "audio.wav", Wave(8192));
        DataPatternDefinition pattern = new(song.AllocateObjectId(), "Pattern") { RowCount = 16 };
        DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Sequence");
        ScriptPatternDefinition removed = new(song.AllocateObjectId(), "Removed");
        song.Add(sample);
        SongTreeFolder folder = new("Parts");
        song.GetSectionRoot(SongTreeSection.Patterns).Children.Add(folder);
        song.Add(pattern, destinationFolder: folder);
        folder.Children.Add(new SongTreeObject("Another placement", pattern.Id));
        song.Add(sequence);
        song.Add(removed);
        song.Remove(removed.Id);
        song.RootSequenceId = sequence.Id;
        sequence.Entries.AddRange([new(pattern.Id), new(pattern.Id, 2)]);
        PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
        cell.SourceId = sample.Id;
        cell.Note = new StartPatternNote();
        cell.Volume = 0.5;
        ObjectId next = song.NextUnallocatedObjectId;
        uint revision = song.DocumentRevision;
        SongHistorySnapshot snapshot = SongHistorySnapshot.Capture(song);
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(next));

        var payload = SampleHistoryPayload.Capture(sample);
        sample.ReplaceImportedEncoding("changed.wav", Wave(-8192));
        cell.Volume = 0.25;
        folder.Name = "Changed";
        song.Remove(pattern.Id);
        song.RootSequenceId = ObjectId.None;
        song.AllocateObjectId();
        SongDocument first = snapshot.Materialize();
        SongDocument second = snapshot.Materialize();
        Assert.That(first.RootSequenceId, Is.EqualTo(sequence.Id));
        Assert.That(first.NextUnallocatedObjectId, Is.EqualTo(next));
        Assert.That(first.Tombstones[removed.Id].LastKnownName, Is.EqualTo("Removed"));
        Assert.That(first.Tombstones.ContainsKey(pattern.Id), Is.False);
        Assert.That(((DataSequenceDefinition)first.Objects[sequence.Id]).Entries,
            Is.EqualTo(new SequenceEntry[] { new(pattern.Id), new(pattern.Id, 2) }));
        SongTreeFolder restoredFolder = first.GetSectionRoot(SongTreeSection.Patterns)
            .Children.OfType<SongTreeFolder>().Single();
        Assert.That(restoredFolder.Name, Is.EqualTo("Parts"));
        Assert.That(restoredFolder.Children.OfType<SongTreeObject>().Select(node => node.ObjectId),
            Is.EqualTo(new[] { pattern.Id, pattern.Id }));
        SampleDefinition restoredSample = (SampleDefinition)first.Objects[sample.Id];
        Assert.That(restoredSample.PcmData, Is.SameAs(payload.Pcm));
        Assert.That(restoredSample.PendingAsset, Is.SameAs(payload.Encoding));
        Assert.That(restoredSample.Asset, Is.Null);
        PatternCell firstCell = ((DataPatternDefinition)first.Objects[pattern.Id]).Grid[0, 0]!;
        Assert.That(firstCell.Volume, Is.EqualTo(0.5));
        firstCell.Volume = 0.9;
        restoredFolder.Children.Clear();
        Assert.That(((DataPatternDefinition)second.Objects[pattern.Id]).Grid[0, 0]!.Volume,
            Is.EqualTo(0.5));
        Assert.That(second.GetSectionRoot(SongTreeSection.Patterns)
            .Children.OfType<SongTreeFolder>().Single().Children.Count, Is.EqualTo(2));
        Assert.That(((DataPatternDefinition)snapshot.Materialize().Objects[pattern.Id])
            .Grid[0, 0]!.Volume, Is.EqualTo(0.5));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CompleteFilterUsesRebindAndPreserveDormantOverridesAndStaleWires(bool deleteDefinition)
    {
        SongDocument song = new();
        FilterDefinition filter = new(song.AllocateObjectId(), "Filter");
        song.Add(filter);
        FilterInstance use = new(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        FmFilterNode configured = new(1, 0, use,
            [new FmFilterParameterConnection(1, FilterKind.OnePole, 0, "CutoffHz", 2)]);
        FmSynthDefinition synth = new(song.AllocateObjectId(), "Synth",
            new FmSynthGraph([new FmConstantNode(0, 1), configured, new FmConstantNode(2, 0.5)], 1));
        synth.NodePositions.Add(new FmSynthNodePosition(2, -45, 123));
        synth.ConnectionRoutingHints.Add(new FmSynthConnectionRoutingHint(0, 1, 0,
            [new FmSynthRoutePoint(15, 21)]));
        synth.FilterBatchChangesNodeIds.Add(1);
        song.Add(synth);
        InstrumentDefinition instrument = new(song.AllocateObjectId(), "Instrument");
        instrument.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = synth.Id,
            FilterConfiguration = use.Clone(),
        });
        song.Add(instrument);
        ScriptInstrumentDefinition script = new(song.AllocateObjectId(), "Script")
        {
            Source = "var value = 42;",
            PitchExpression = "2.0",
        };
        script.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = synth.Id,
            FilterConfiguration = use.Clone(),
        });
        song.Add(script);
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        if (deleteDefinition)
            song.Remove(filter.Id);
        SongHistorySnapshot snapshot = SongHistorySnapshot.Capture(song);
        filter.ChangeStageKind(1, FilterKind.OnePole);
        filter.RenameStage(1, "Changed");
        SongDocument first = snapshot.Materialize();
        SongDocument second = snapshot.Materialize();
        FmSynthDefinition restored = (FmSynthDefinition)first.Objects[synth.Id];
        FmFilterNode restoredNode = restored.Graph.Nodes.OfType<FmFilterNode>().Single();
        FilterInstance nodeUse = restoredNode.Configuration!;
        FilterInstance toneUse = ((InstrumentDefinition)first.Objects[instrument.Id])
            .ToneSpecifications[0].FilterConfiguration!;
        FilterInstance scriptUse = ((ScriptInstrumentDefinition)first.Objects[script.Id])
            .ToneSpecifications[0].FilterConfiguration!;
        Assert.That(((ScriptInstrumentDefinition)first.Objects[script.Id]).PitchExpression, Is.EqualTo("2.0"));
        Assert.That(nodeUse.Definition, Is.Not.SameAs(filter));
        Assert.That(toneUse.Definition, Is.SameAs(nodeUse.Definition));
        Assert.That(scriptUse.Definition, Is.SameAs(nodeUse.Definition));
        Assert.That(toneUse, Is.Not.SameAs(nodeUse));
        Assert.That(first.Objects.ContainsKey(filter.Id), Is.EqualTo(!deleteDefinition));
        if (deleteDefinition)
            Assert.That(first.Tombstones.ContainsKey(filter.Id), Is.True);
        else
            Assert.That(nodeUse.Definition, Is.SameAs(first.Objects[filter.Id]));
        foreach (FilterInstance instance in new[] { nodeUse, toneUse, scriptUse })
        {
            Assert.That(instance.Definition.GetStage(1).Kind, Is.EqualTo(FilterKind.FirLowPass));
            Assert.That(instance.GetStageGenerationForPersistence(1), Is.EqualTo(1L));
            Assert.That(instance.GetOverrides(1), Is.Empty);
            Assert.That(instance.Revision, Is.EqualTo(use.Revision));
            IDictionary dormant = (IDictionary)typeof(FilterInstance)
                .GetField("_overrides", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(instance)!;
            Assert.That(dormant.Count, Is.EqualTo(1));
        }
        Assert.That(restoredNode.Connections, Is.EqualTo(configured.Connections));
        Assert.That(restoredNode.StaleConnections.Count, Is.EqualTo(1));
        Assert.That(restored.NodePositions, Is.EqualTo(synth.NodePositions));
        Assert.That(restored.ConnectionRoutingHints.Single().RoutePoints,
            Is.EqualTo(synth.ConnectionRoutingHints.Single().RoutePoints));
        Assert.That(restored.FilterBatchChangesNodeIds, Is.EquivalentTo(new[] { 1 }));

        // Mutating the materialized shared definition may reactivate the
        // dormant override only if the matching historical identity is
        // restored; another materialization must remain unaffected.
        FilterDefinition restoredDefinition = nodeUse.Definition;
        restoredDefinition.ChangeStageKind(1, FilterKind.OnePole);
        var originalIdentity = new FilterDefinition(filter.Id, "Original");
        restoredDefinition.RestoreStageIdentity(originalIdentity.NextStageIdForPersistence,
            originalIdentity.StageGenerationsForPersistence);
        Assert.That(nodeUse.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
        Assert.That(toneUse.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
        FilterInstance secondUse = ((FmSynthDefinition)second.Objects[synth.Id])
            .Graph.Nodes.OfType<FmFilterNode>().Single().Configuration!;
        Assert.That(secondUse.Definition.GetStage(1).Kind, Is.EqualTo(FilterKind.FirLowPass));
        Assert.That(secondUse.GetOverrides(1), Is.Empty);
        Assert.That(secondUse.Definition, Is.Not.SameAs(restoredDefinition));
    }

    private static byte[] Wave(short sample)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(38);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(2);
            writer.Write(sample);
        }
        return stream.ToArray();
    }
}
