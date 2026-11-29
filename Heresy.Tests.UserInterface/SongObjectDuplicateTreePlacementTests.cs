using System;
using System.IO;
using System.Linq;
using System.Text;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SongObjectDuplicateTreePlacementTests
{
    [Test]
    public void DeepMenuEligibilityMatchesRuntimeSubtypeNotJustSection()
    {
        SongDocument song = new();
        SongObject[] objects =
        [
            new DataSequenceDefinition(new ObjectId(1), "Data sequence"),
            new ScriptSequenceDefinition(new ObjectId(2), "Script sequence"),
            new DataPatternDefinition(new ObjectId(3), "Data pattern"),
            new ScriptPatternDefinition(new ObjectId(4), "Script pattern"),
            new InstrumentDefinition(new ObjectId(5), "Instrument"),
            new ScriptInstrumentDefinition(new ObjectId(6), "Script instrument"),
            new NodeEnvelopeDefinition(new ObjectId(7), "Node envelope"),
            new ScriptEnvelopeDefinition(new ObjectId(8), "Script envelope"),
            new FilterDefinition(new ObjectId(9), "Filter"),
            SampleDefinition.CreateImported(new ObjectId(10), "Sample",
                "sample.wav", Wave()),
            new FmSynthDefinition(new ObjectId(11), "Synth",
                new FmSynthGraph([new FmConstantNode(0, 1.0)], 0)),
        ];
        foreach (SongObject source in objects)
            song.Add(source);

        bool[] shouldOfferDeep =
        [
            true, true, false, false, true, true,
            false, true, false, false, true,
        ];
        for (int index = 0; index < objects.Length; index++)
            Assert.That(SongObjectDuplicateTreePlacement.HasDeepOption(objects[index]),
                Is.EqualTo(shouldOfferDeep[index]),
                $"Wrong deep menu eligibility for {objects[index].GetType().Name}");
    }

    [Test]
    public void ShallowDuplicateUsesExactClickedOccurrenceInNestedFolder()
    {
        SongDocument song = new();
        DataSequenceDefinition source =
            new(song.AllocateObjectId(), "Sequence");
        song.Add(source);
        SongTreeFolder root = song.GetSectionRoot(SongTreeSection.Sequences);
        SongTreeObject first = root.Children.OfType<SongTreeObject>().Single();
        SongTreeFolder folder = SongTreeEditor.CreateFolder(song, root, "Nested");
        SongTreeEditor.MoveInto(song, first, folder);
        SongTreeFolder secondFolder = SongTreeEditor.CreateFolder(song, root, "Other");
        SongTreeObject second = new(source.Name, source.Id);
        secondFolder.Children.Add(second);
        song.MarkChanged(affectsAudio: false);
        ObjectId expectedId = song.NextUnallocatedObjectId;
        uint before = song.DocumentRevision;

        SongObjectDuplicateDraft prepared =
            SongObjectDuplication.Prepare(song, source.Id);
        Assert.That(song.DocumentRevision, Is.EqualTo(before));
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(expectedId));
        SongImportBatchEdit receipt =
            SongObjectDuplication.Commit(prepared, second);
        SongTreeObject placed =
            SongObjectDuplicateTreePlacement.FindCommittedRoot(
                song, expectedId, second);

        Assert.That(secondFolder.Children,
            Is.EqualTo(new SongTreeNode[] { second, placed }));
        Assert.That(placed.Name, Is.EqualTo("Sequence 2"));
        Assert.That(folder.Children, Is.EqualTo(new SongTreeNode[] { first }));
        Assert.That(root.Children.OfType<SongTreeObject>(), Is.Empty);

        receipt.Undo();
        Assert.That(secondFolder.Children, Is.EqualTo(new SongTreeNode[] { second }));
        Assert.That(song.Objects.ContainsKey(expectedId), Is.False);
        receipt.Redo();
        Assert.That(secondFolder.Children, Is.EqualTo(new SongTreeNode[] { second, placed }));
        Assert.That(song.Objects[expectedId], Is.SameAs(prepared.Candidate));
    }

    [Test]
    public void DeepClonesGoToExistingSiblingFoldersAndStayStableAcrossRedo()
    {
        SongDocument song = new();
        SampleDefinition sample = SampleDefinition.CreateImported(
            song.AllocateObjectId(), "Sound", "s.wav", Wave());
        song.Add(sample);
        ScriptPatternDefinition pattern = new(song.AllocateObjectId(), "Script")
        {
            Source = $"_O({sample.Id.Value})",
        };
        song.Add(pattern);
        ScriptSequenceDefinition sequence = new(song.AllocateObjectId(), "Root")
        {
            Source = $"_O({pattern.Id.Value})",
        };
        song.Add(sequence);

        SongTreeFolder patternsRoot = song.GetSectionRoot(SongTreeSection.Patterns);
        SongTreeFolder samplesRoot = song.GetSectionRoot(SongTreeSection.Samples);
        SongTreeFolder sequencesRoot = song.GetSectionRoot(SongTreeSection.Sequences);
        SongTreeFolder patternFolder = SongTreeEditor.CreateFolder(song, patternsRoot, "Patterns folder");
        SongTreeFolder sampleFolder = SongTreeEditor.CreateFolder(song, samplesRoot, "Samples folder");
        SongTreeFolder sequenceFolder = SongTreeEditor.CreateFolder(song, sequencesRoot, "Sequences folder");
        SongTreeObject oldPattern = patternsRoot.Children.OfType<SongTreeObject>().Single();
        SongTreeObject oldSample = samplesRoot.Children.OfType<SongTreeObject>().Single();
        SongTreeObject oldSequence = sequencesRoot.Children.OfType<SongTreeObject>().Single();
        SongTreeEditor.MoveInto(song, oldPattern, patternFolder);
        SongTreeEditor.MoveInto(song, oldSample, sampleFolder);
        SongTreeEditor.MoveInto(song, oldSequence, sequenceFolder);
        SongObjectDeepDuplicateDraft draft =
            SongObjectDeepDuplication.Prepare(song, sequence.Id);
        SongImportBatchEdit edit = SongObjectDeepDuplication.Commit(draft, oldSequence);

        SongTreeObject newSequence = SongObjectDuplicateTreePlacement.FindCommittedRoot(
            song, draft.IdMap[sequence.Id], oldSequence);
        SongTreeObject newPattern = SongObjectDuplicateTreePlacement.FindCommittedRoot(
            song, draft.IdMap[pattern.Id], oldPattern);
        Assert.That(draft.IdMap.ContainsKey(sample.Id), Is.False);
        Assert.That(draft.Candidates, Has.Count.EqualTo(2));
        Assert.That(sequenceFolder.Children,
            Is.EqualTo(new SongTreeNode[] { oldSequence, newSequence }));
        Assert.That(patternFolder.Children,
            Is.EqualTo(new SongTreeNode[] { oldPattern, newPattern }));
        Assert.That(sampleFolder.Children,
            Is.EqualTo(new SongTreeNode[] { oldSample }));
        Assert.That(((ScriptSequenceDefinition)draft.RootCandidate).Source,
            Is.EqualTo($"_O({draft.IdMap[pattern.Id].Value})"));
        Assert.That(((ScriptPatternDefinition)draft.Candidates
            .Single(item => item.Id == draft.IdMap[pattern.Id])).Source,
            Is.EqualTo($"_O({sample.Id.Value})"));

        edit.Undo();
        Assert.That(sequenceFolder.Children, Is.EqualTo(new SongTreeNode[] { oldSequence }));
        Assert.That(patternFolder.Children, Is.EqualTo(new SongTreeNode[] { oldPattern }));
        Assert.That(sampleFolder.Children, Is.EqualTo(new SongTreeNode[] { oldSample }));
        edit.Redo();
        Assert.That(sequenceFolder.Children,
            Is.EqualTo(new SongTreeNode[] { oldSequence, newSequence }));
        Assert.That(patternFolder.Children,
            Is.EqualTo(new SongTreeNode[] { oldPattern, newPattern }));
        Assert.That(sampleFolder.Children,
            Is.EqualTo(new SongTreeNode[] { oldSample }));
    }

    [Test]
    public void UnplacedDeepDependencyFallsBackToItsSectionRoot()
    {
        SongDocument song = new();
        FilterDefinition referenced = new(song.AllocateObjectId(), "Filter");
        song.Add(referenced);
        ScriptEnvelopeDefinition root =
            new(song.AllocateObjectId(), "Envelope")
            {
                Source = $"_O({referenced.Id.Value})",
            };
        song.Add(root);
        SongTreeFolder filterRoot = song.GetSectionRoot(SongTreeSection.Filters);
        SongTreeObject existing = filterRoot.Children.OfType<SongTreeObject>().Single();
        filterRoot.Children.Remove(existing); // No organizational placement.
        song.MarkChanged(affectsAudio: false);
        SongTreeObject clicked = song.GetSectionRoot(SongTreeSection.Envelopes)
            .Children.OfType<SongTreeObject>().Single();

        SongObjectDeepDuplicateDraft draft =
            SongObjectDeepDuplication.Prepare(song, root.Id);
        SongObjectDeepDuplication.Commit(draft, clicked);
        Assert.That(filterRoot.Children.OfType<SongTreeObject>()
            .Single().ObjectId, Is.EqualTo(draft.IdMap[referenced.Id]));
    }

    [Test]
    public void StaleOrForeignTreePlacementRefusesWithoutPartialPublication()
    {
        SongDocument song = new();
        DataPatternDefinition pattern =
            new(song.AllocateObjectId(), "Pattern");
        song.Add(pattern);
        SongTreeObject original = song.GetSectionRoot(SongTreeSection.Patterns)
            .Children.OfType<SongTreeObject>().Single();
        SongObjectDuplicateDraft draft =
            SongObjectDuplication.Prepare(song, pattern.Id);
        SongTreeFolder unowned = new("Detached");
        SongTreeObject invalid = new("Fake", pattern.Id);
        unowned.Children.Add(invalid);
        ObjectId cursor = song.NextUnallocatedObjectId;
        uint before = song.DocumentRevision;
        Assert.That(() => SongObjectDuplication.Commit(draft, invalid),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(cursor));
        Assert.That(song.DocumentRevision, Is.EqualTo(before));
        Assert.That(song.Objects.Count, Is.EqualTo(1));

        Assert.That(() => song.CommitImportedObjects(
            [draft.Candidate], cursor, _ => true,
            [new SongImportTreePlacement(
                song.GetSectionRoot(SongTreeSection.Sequences), null)]),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(cursor));
        Assert.That(song.Objects.Count, Is.EqualTo(1));
        Assert.That(original.ObjectId, Is.EqualTo(pattern.Id));
    }

    [TestCase(".hm")]
    [TestCase(".hm.json")]
    public void ScriptDeepDuplicateWithSiblingPlacementPersistsBothFormats(string suffix)
    {
        using TempDir temp = new();
        SongDocument song = new();
        ScriptSequenceDefinition script = new(song.AllocateObjectId(), "Script")
        {
            Source = "_O(1);",
        };
        song.Add(script);
        SongTreeObject original = song.GetSectionRoot(SongTreeSection.Sequences)
            .Children.OfType<SongTreeObject>().Single();
        SongObjectDeepDuplicateDraft draft =
            SongObjectDeepDuplication.Prepare(song, script.Id);
        SongObjectDeepDuplication.Commit(draft, original);
        string path = Path.Combine(temp.Path, "duplication" + suffix);
        SongDocumentStorage.Save(path, song);
        SongDocument reopened = SongDocumentStorage.Load(path);
        ScriptSequenceDefinition cloned =
            (ScriptSequenceDefinition)reopened.Objects[draft.RootCandidate.Id];
        Assert.That(cloned.Source,
            Is.EqualTo($"_O({cloned.Id.Value});"));
        SongTreeObject[] nodes = reopened
            .GetSectionRoot(SongTreeSection.Sequences)
            .Children.OfType<SongTreeObject>().ToArray();
        Assert.That(nodes.Select(item => item.ObjectId),
            Is.EqualTo(new[] { script.Id, cloned.Id }));
    }

    [TestCase(".hm", false)]
    [TestCase(".hm.json", false)]
    [TestCase(".hm", true)]
    [TestCase(".hm.json", true)]
    public void ArrangementDeepDuplicatePreservesSharedSourcesAndPlacementAcrossSave(
        string suffix, bool scriptedRoot)
    {
        using TempDir temp = new();
        SongDocument song = new();
        SampleDefinition sound = SampleDefinition.CreateImported(
            song.AllocateObjectId(), "Sound", "sound.wav", Wave());
        FilterDefinition filter = new(song.AllocateObjectId(), "Filter");
        DataPatternDefinition data = new(song.AllocateObjectId(), "Data");
        ScriptPatternDefinition script = new(song.AllocateObjectId(), "Script")
        {
            Source = $"Note(0, 0, _O({sound.Id.Value}));"
                + $" Note(1, 0, _O({data.Id.Value}));",
        };
        PatternCell originalCell = data.Grid.GetOrCreateCell(0, 0);
        originalCell.SourceId = sound.Id;
        originalCell.Note = new StartPatternNote(
            sourceId: sound.Id, eventFilterDefinitionId: filter.Id);
        originalCell.Volume = 0.5;
        originalCell.Effects.Add(new TrackerVolumeSlidePatternEffect(0x12));
        SequenceDefinition root;
        if (scriptedRoot)
        {
            root = new ScriptSequenceDefinition(song.AllocateObjectId(), "Arrangement")
            {
                Source = $"if (sequenceIndex == 0) return Play(_O({data.Id.Value}));"
                    + $" if (sequenceIndex == 1) return Play(_O({script.Id.Value}));"
                    + $" if (sequenceIndex == 2) return Play(_O({data.Id.Value}), 2);"
                    + " return default;",
            };
        }
        else
        {
            DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Arrangement");
            sequence.Entries.AddRange([new(data.Id), new(script.Id), new(data.Id, 2)]);
            root = sequence;
        }
        foreach (SongObject obj in new SongObject[] { sound, filter, data, script, root })
            song.Add(obj);

        SongTreeFolder sequences = song.GetSectionRoot(SongTreeSection.Sequences);
        SongTreeObject original = sequences.Children.OfType<SongTreeObject>().Single();
        SongTreeFolder selectedFolder = SongTreeEditor.CreateFolder(song, sequences, "Selected");
        SongTreeObject selected = new(root.Name, root.Id);
        selectedFolder.Children.Add(selected);
        song.MarkChanged(affectsAudio: false);
        SongTreeFolder patterns = song.GetSectionRoot(SongTreeSection.Patterns);
        SongTreeFolder patternFolder = SongTreeEditor.CreateFolder(song, patterns, "Parts");
        foreach (SongTreeObject node in patterns.Children.OfType<SongTreeObject>().ToArray())
            SongTreeEditor.MoveInto(song, node, patternFolder);

        SongObjectDeepDuplicateDraft draft = SongObjectDeepDuplication.Prepare(song, root.Id);
        Assert.That(draft.IdMap.Keys, Is.EquivalentTo(new[] { root.Id, data.Id, script.Id }));
        SongObjectDeepDuplication.Commit(draft, selected);
        ObjectId copiedRoot = draft.IdMap[root.Id];
        ObjectId copiedData = draft.IdMap[data.Id];
        ObjectId copiedScript = draft.IdMap[script.Id];
        Assert.That(SongObjectDuplicateTreePlacement.FindCommittedRoot(song, copiedRoot, selected)
            .ObjectId, Is.EqualTo(copiedRoot));
        Assert.That(sequences.Children.OfType<SongTreeObject>().Single(), Is.SameAs(original));
        ((DataPatternDefinition)song.Objects[copiedData]).Grid[0, 0]!.Volume = 0.25;
        ((ScriptPatternDefinition)song.Objects[copiedScript]).Source += "\n// independent edit";
        song.MarkChanged(affectsAudio: true);

        string path = Path.Combine(temp.Path, "arrangement" + suffix);
        SongDocumentStorage.Save(path, song);
        SongDocument reopened = SongDocumentStorage.Load(path);
        Assert.That(reopened.Objects.Count, Is.EqualTo(8));
        Assert.That(reopened.Objects.Keys, Is.EquivalentTo(song.Objects.Keys));
        Assert.That(reopened.Objects.Values.OfType<SampleDefinition>().Single().Id,
            Is.EqualTo(sound.Id));
        Assert.That(reopened.Objects.Values.OfType<FilterDefinition>().Single().Id,
            Is.EqualTo(filter.Id));
        PatternCell oldCell = ((DataPatternDefinition)reopened.Objects[data.Id]).Grid[0, 0]!;
        PatternCell newCell = ((DataPatternDefinition)reopened.Objects[copiedData]).Grid[0, 0]!;
        Assert.That(oldCell.Volume, Is.EqualTo(0.5));
        Assert.That(newCell.Volume, Is.EqualTo(0.25));
        foreach (PatternCell cell in new[] { oldCell, newCell })
        {
            Assert.That(cell.SourceId, Is.EqualTo(sound.Id));
            Assert.That(((StartPatternNote)cell.Note!).SourceId, Is.EqualTo(sound.Id));
            Assert.That(((StartPatternNote)cell.Note!).EventFilterDefinitionId, Is.EqualTo(filter.Id));
            Assert.That(cell.Effects, Is.EqualTo(originalCell.Effects));
        }
        Assert.That(((ScriptPatternDefinition)reopened.Objects[script.Id]).Source,
            Is.EqualTo(script.Source));
        Assert.That(((ScriptPatternDefinition)reopened.Objects[copiedScript]).Source,
            Is.EqualTo($"Note(0, 0, _O({sound.Id.Value}));"
                + $" Note(1, 0, _O({copiedData.Value}));\n// independent edit"));
        if (scriptedRoot)
        {
            Assert.That(((ScriptSequenceDefinition)reopened.Objects[root.Id]).Source,
                Is.EqualTo(((ScriptSequenceDefinition)root).Source));
            Assert.That(((ScriptSequenceDefinition)reopened.Objects[copiedRoot]).Source,
                Is.EqualTo($"if (sequenceIndex == 0) return Play(_O({copiedData.Value}));"
                    + $" if (sequenceIndex == 1) return Play(_O({copiedScript.Value}));"
                    + $" if (sequenceIndex == 2) return Play(_O({copiedData.Value}), 2);"
                    + " return default;"));
        }
        else
        {
            Assert.That(((DataSequenceDefinition)reopened.Objects[root.Id]).Entries,
                Is.EqualTo(((DataSequenceDefinition)root).Entries));
            Assert.That(((DataSequenceDefinition)reopened.Objects[copiedRoot]).Entries,
                Is.EqualTo(new SequenceEntry[]
                {
                    new(copiedData), new(copiedScript), new(copiedData, 2),
                }));
        }

        SongTreeFolder reopenedSequences = reopened.GetSectionRoot(SongTreeSection.Sequences);
        Assert.That(reopenedSequences.Children.OfType<SongTreeObject>().Single().ObjectId,
            Is.EqualTo(root.Id));
        Assert.That(reopenedSequences.Children.OfType<SongTreeFolder>()
            .Single(folder => folder.Name == "Selected").Children.OfType<SongTreeObject>()
            .Select(node => node.ObjectId), Is.EqualTo(new[] { root.Id, copiedRoot }));
        SongTreeFolder reopenedParts = reopened.GetSectionRoot(SongTreeSection.Patterns)
            .Children.OfType<SongTreeFolder>().Single(folder => folder.Name == "Parts");
        Assert.That(reopenedParts.Children.OfType<SongTreeObject>().Select(node => node.ObjectId),
            Is.EqualTo(new[] { data.Id, copiedData, script.Id, copiedScript }));
        Assert.That(reopened.GetSectionRoot(SongTreeSection.Samples)
            .Children.OfType<SongTreeObject>().Single().ObjectId, Is.EqualTo(sound.Id));
    }

    [Test]
    public void ComputedScriptLookupRefusesDeepWithoutMutatingSongButShallowCopiesText()
    {
        SongDocument song = new();
        ScriptPatternDefinition original = new(
            song.AllocateObjectId(), "Dynamic script")
        {
            Source = "int id = 2; var source = _O(id);",
        };
        song.Add(original);
        ScriptSequenceDefinition root = new(song.AllocateObjectId(), "Root")
        {
            Source = $"_O({original.Id.Value});",
        };
        song.Add(root);
        uint revision = song.DocumentRevision;
        ObjectId nextId = song.NextUnallocatedObjectId;
        Assert.That(() => SongObjectDeepDuplication.Prepare(song, root.Id),
            Throws.TypeOf<InvalidOperationException>()
                .With.Message.Contains("computed"));
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(nextId));
        Assert.That(song.Objects, Has.Count.EqualTo(2));

        SongTreeObject occurrence =
            song.GetSectionRoot(SongTreeSection.Patterns)
                .Children.OfType<SongTreeObject>().Single();
        SongObjectDuplicateDraft shallow =
            SongObjectDuplication.Prepare(song, original.Id);
        SongObjectDuplication.Commit(shallow, occurrence);
        ScriptPatternDefinition copy =
            (ScriptPatternDefinition)song.Objects[shallow.Candidate.Id];
        Assert.That(copy.Source, Is.EqualTo(original.Source));
        Assert.That(song.Objects, Has.Count.EqualTo(3));
    }

    private static byte[] Wave()
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(40);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(4);
            writer.Write((short)4096);
            writer.Write((short)-8192);
        }
        return stream.ToArray();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "heresy-dup-placement-"
            + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
