using System;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SongObjectArrangementDuplicationTests
{
    [Test]
    public void DataSequenceClonesRepeatedPatternEntriesAndIndependentOwnedData()
    {
        SongDocument song = new();
        InstrumentDefinition instrument = new(song.AllocateObjectId(), "Sound");
        FilterDefinition filter = new(song.AllocateObjectId(), "Filter");
        DataPatternDefinition pattern = new(song.AllocateObjectId(), "Data");
        ScriptPatternDefinition script = new(song.AllocateObjectId(), "Script")
        {
            Source = $"_O({instrument.Id.Value});",
        };
        song.Add(instrument);
        song.Add(filter);
        song.Add(pattern);
        song.Add(script);
        PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
        cell.SourceId = instrument.Id;
        cell.Note = new StartPatternNote(eventFilterDefinitionId: filter.Id);
        cell.Volume = 0.5;
        cell.Effects.Add(new TrackerVolumeSlidePatternEffect(0x12));
        DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Sequence");
        sequence.Entries.AddRange([new(pattern.Id), new(script.Id), new(pattern.Id, 2)]);
        song.Add(sequence);

        SongObjectDuplicateDraft shallow = SongObjectDuplication.Prepare(song, sequence.Id);
        Assert.That(((DataSequenceDefinition)shallow.Candidate).Entries,
            Is.EqualTo(sequence.Entries));
        uint revision = song.DocumentRevision;
        ObjectId next = song.NextUnallocatedObjectId;
        SongObjectDeepDuplicateDraft draft = SongObjectDeepDuplication.Prepare(song, sequence.Id);
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(next));
        Assert.That(draft.IdMap.Keys, Is.EquivalentTo(new[] { sequence.Id, pattern.Id, script.Id }));
        DataSequenceDefinition copy = (DataSequenceDefinition)draft.RootCandidate;
        Assert.That(copy.Entries, Is.EqualTo(new SequenceEntry[]
        {
            new(draft.IdMap[pattern.Id]), new(draft.IdMap[script.Id]), new(draft.IdMap[pattern.Id], 2),
        }));
        DataPatternDefinition newPattern = (DataPatternDefinition)draft.Candidates
            .Single(item => item.Id == draft.IdMap[pattern.Id]);
        PatternCell newCell = newPattern.Grid[0, 0]!;
        Assert.That(newCell, Is.Not.SameAs(cell));
        Assert.That(newCell.Note, Is.Not.SameAs(cell.Note));
        Assert.That(newCell.Effects[0], Is.Not.SameAs(cell.Effects[0]));
        Assert.That(newCell.SourceId, Is.EqualTo(instrument.Id));
        Assert.That(((StartPatternNote)newCell.Note!).EventFilterDefinitionId, Is.EqualTo(filter.Id));
        ScriptPatternDefinition newScript = (ScriptPatternDefinition)draft.Candidates
            .Single(item => item.Id == draft.IdMap[script.Id]);
        Assert.That(newScript.Source, Is.EqualTo(script.Source));
        SongObjectDeepDuplication.Commit(draft);
        newCell.Volume = 0.25;
        newScript.Source = "var changed = true;";
        Assert.That(cell.Volume, Is.EqualTo(0.5));
        Assert.That(script.Source, Is.EqualTo($"_O({instrument.Id.Value});"));
        Assert.That(sequence.Entries.Select(entry => entry.PatternId),
            Is.EqualTo(new[] { pattern.Id, script.Id, pattern.Id }));
    }

    [Test]
    public void ScriptSequenceCyclesAndSharedPatternsUseOneMapWithoutExpandingTerminalPatterns()
    {
        SongDocument song = new();
        ScriptSequenceDefinition a = new(song.AllocateObjectId(), "A");
        ScriptSequenceDefinition b = new(song.AllocateObjectId(), "B");
        DataSequenceDefinition c = new(song.AllocateObjectId(), "C");
        ScriptPatternDefinition shared = new(song.AllocateObjectId(), "Shared");
        DataPatternDefinition terminal = new(song.AllocateObjectId(), "Terminal");
        DataPatternDefinition external = new(song.AllocateObjectId(), "External");
        InstrumentDefinition instrument = new(song.AllocateObjectId(), "Instrument");
        FilterDefinition filter = new(song.AllocateObjectId(), "Filter");
        NodeEnvelopeDefinition envelope = new(song.AllocateObjectId(), "Envelope");
        a.Source = $"_O({a.Id.Value}); _O({b.Id.Value}); _O({c.Id.Value});"
            + $" _O({shared.Id.Value}); _O({filter.Id.Value}); // _O(999)";
        b.Source = $"_O({a.Id.Value}); _O({shared.Id.Value});";
        c.Entries.AddRange([new(shared.Id), new(terminal.Id), new(shared.Id, 1)]);
        shared.Source = $"_O({a.Id.Value}); _O({external.Id.Value});"
            + $" _O({instrument.Id.Value}); _O({envelope.Id.Value});"
            + $" var text = \"_O({a.Id.Value})\";";
        terminal.Grid.GetOrCreateCell(0, 0).SourceId = external.Id;
        foreach (SongObject obj in new SongObject[] { a, b, c, shared, terminal, external, instrument, filter, envelope })
            song.Add(obj);

        SongObjectDeepDuplicateDraft draft = SongObjectDeepDuplication.Prepare(song, a.Id);
        Assert.That(draft.IdMap.Keys, Is.EquivalentTo(new[] { a.Id, b.Id, c.Id, shared.Id, terminal.Id }));
        T Copy<T>(SongObject original) where T : SongObject
            => (T)draft.Candidates.Single(item => item.Id == draft.IdMap[original.Id]);
        Assert.That(Copy<ScriptSequenceDefinition>(a).Source,
            Is.EqualTo($"_O({draft.IdMap[a.Id].Value}); _O({draft.IdMap[b.Id].Value}); _O({draft.IdMap[c.Id].Value});"
                + $" _O({draft.IdMap[shared.Id].Value}); _O({filter.Id.Value}); // _O(999)"));
        Assert.That(Copy<ScriptSequenceDefinition>(b).Source,
            Is.EqualTo($"_O({draft.IdMap[a.Id].Value}); _O({draft.IdMap[shared.Id].Value});"));
        Assert.That(Copy<DataSequenceDefinition>(c).Entries.Select(entry => entry.PatternId),
            Is.EqualTo(new[] { draft.IdMap[shared.Id], draft.IdMap[terminal.Id], draft.IdMap[shared.Id] }));
        Assert.That(Copy<ScriptPatternDefinition>(shared).Source,
            Is.EqualTo($"_O({draft.IdMap[a.Id].Value}); _O({external.Id.Value});"
                + $" _O({instrument.Id.Value}); _O({envelope.Id.Value});"
                + $" var text = \"_O({a.Id.Value})\";"));
        Assert.That(Copy<DataPatternDefinition>(terminal).Grid[0, 0]!.SourceId, Is.EqualTo(external.Id));
        SongImportBatchEdit receipt = SongObjectDeepDuplication.Commit(draft);
        Assert.That(song.Objects.Count, Is.EqualTo(14));
        receipt.Undo();
        Assert.That(song.Objects.Count, Is.EqualTo(9));
        receipt.Redo();
        Assert.That(song.Objects.Count, Is.EqualTo(14));
    }

    [TestCase(0u)]
    [TestCase(1u)]
    [TestCase(999u)]
    public void InvalidDataSequenceEntryRefusesWithoutAllocatingIds(uint id)
    {
        SongDocument song = new();
        DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Sequence");
        song.Add(sequence);
        sequence.Entries.Add(new SequenceEntry(new ObjectId(id)));
        AssertAtomicRefusal(song, sequence.Id);
    }

    [TestCase("_O(999);")]
    [TestCase("int id = 2; _O(id);")]
    [TestCase("var x = _O(")]
    public void TerminalScriptPatternStillRequiresSafeReferenceAnalysis(string source)
    {
        SongDocument song = new();
        DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Sequence");
        ScriptPatternDefinition pattern = new(song.AllocateObjectId(), "Pattern") { Source = source };
        sequence.Entries.Add(new SequenceEntry(pattern.Id));
        song.Add(sequence);
        song.Add(pattern);
        AssertAtomicRefusal(song, sequence.Id);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NeitherPatternTypeSupportsDeepRootButBothSupportShallow(bool scripted)
    {
        SongDocument song = new();
        PatternDefinition pattern = scripted
            ? new ScriptPatternDefinition(song.AllocateObjectId(), "Pattern")
            : new DataPatternDefinition(song.AllocateObjectId(), "Pattern");
        song.Add(pattern);
        Assert.That(SongObjectDuplicateTreePlacement.HasDeepOption(pattern), Is.False);
        Assert.That(() => SongObjectDeepDuplication.Prepare(song, pattern.Id),
            Throws.TypeOf<NotSupportedException>());
        Assert.That(SongObjectDuplication.Prepare(song, pattern.Id).Candidate.GetType(),
            Is.EqualTo(pattern.GetType()));
    }

    private static void AssertAtomicRefusal(SongDocument song, ObjectId root)
    {
        uint revision = song.DocumentRevision;
        ObjectId next = song.NextUnallocatedObjectId;
        int count = song.Objects.Count;
        Assert.That(() => SongObjectDeepDuplication.Prepare(song, root),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(song.DocumentRevision, Is.EqualTo(revision));
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(next));
        Assert.That(song.Objects.Count, Is.EqualTo(count));
    }
}
