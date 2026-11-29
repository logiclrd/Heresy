using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;
using Heresy.Core.Sequences;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SongContentIdentityTests
{
    [Test]
    public void UnusedAllocationRevisionAndPrunableTombstonesAreNotAuthoredSteps()
    {
        SongDocument song = new();
        SongContentIdentity initial = SongContentIdentity.Capture(song);
        SongHistorySnapshot before = SongHistorySnapshot.Capture(song);
        ObjectId unused = song.AllocateObjectId();
        song.Add(new DataPatternDefinition(unused, "Temporary"));
        song.Remove(unused);
        song.MarkChanged(affectsAudio: false);
        ObjectId next = song.NextUnallocatedObjectId;
        SongHistorySnapshot after = SongHistorySnapshot.Capture(song);
        Assert.That(after.SavedContent, Is.EqualTo(initial));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, after), Is.True);
        Assert.That(song.Tombstones.ContainsKey(unused), Is.True);
        Assert.That(song.NextUnallocatedObjectId, Is.EqualTo(next));
        Assert.That(after.Materialize().NextUnallocatedObjectId, Is.EqualTo(next));
        Assert.That(after.Materialize().Tombstones.ContainsKey(unused), Is.True);
    }

    [Test]
    public void AuthoredChangesAndReturningToIdenticalContentDriveSavedBaseline()
    {
        SongDocument song = new();
        DataPatternDefinition pattern = new(song.AllocateObjectId(), "Verse");
        DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Order");
        song.Add(pattern);
        song.Add(sequence);
        sequence.Entries.Add(new SequenceEntry(pattern.Id, 2));
        song.RootSequenceId = sequence.Id;
        SongHistorySnapshot initial = SongHistorySnapshot.Capture(song);
        SongSavedBaseline baseline = new(initial.SavedContent);
        Assert.That(baseline.IsModified(SongContentIdentity.Capture(song)), Is.False);

        pattern.Name = "Chorus";
        song.MarkChanged(affectsAudio: false);
        Assert.That(baseline.IsModified(SongContentIdentity.Capture(song)), Is.True);
        pattern.Name = "Verse";
        song.MarkChanged(affectsAudio: false);
        Assert.That(baseline.IsModified(SongContentIdentity.Capture(song)), Is.False);

        pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote();
        SongHistorySnapshot edited = SongHistorySnapshot.Capture(song);
        Assert.That(baseline.IsModified(edited.SavedContent), Is.True);
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(initial, edited), Is.False);
        Assert.That(baseline.IsModified(SongContentIdentity.Capture(initial.Materialize())), Is.False);

        // Save at a later history position does not change the older states.
        SongSavedBaseline later = new(edited.SavedContent);
        Assert.That(later.IsModified(initial.SavedContent), Is.True);
        Assert.That(later.IsModified(SongContentIdentity.Capture(edited.Materialize())), Is.False);
        song.GetSectionRoot(SongTreeSection.Patterns).Children.Add(new SongTreeFolder("Empty folder"));
        Assert.That(later.IsModified(SongContentIdentity.Capture(song)), Is.True);
    }

    [Test]
    public void TombstoneIdentityUsesTheSameReliableOrOpaquePolicyAsSaveWithoutMutating()
    {
        using TempDir temp = new();
        SongDocument song = new();
        ObjectId referenced = song.AllocateObjectId();
        ObjectId unused = song.AllocateObjectId();
        song.Add(new DataPatternDefinition(referenced, "Referenced"));
        song.Add(new DataPatternDefinition(unused, "Unused"));
        song.Remove(referenced);
        song.Remove(unused);
        song.Add(new ScriptPatternDefinition(song.AllocateObjectId(), "Script") { Source = "_O(1);" });
        TestAnalyzer exact = new(referenced, true);
        TestAnalyzer opaque = new(referenced, false);
        SongContentIdentity exactBefore = SongContentIdentity.Capture(song, exact);
        SongContentIdentity opaqueBefore = SongContentIdentity.Capture(song, opaque);
        Assert.That(song.Tombstones.Count, Is.EqualTo(2));
        Assert.That(exactBefore, Is.Not.EqualTo(opaqueBefore));
        Assert.That(SongContentIdentity.Capture(song), Is.EqualTo(opaqueBefore));

        string path = Path.Combine(temp.Path, "song.hm.json");
        SongDocumentStorage.Save(path, song, scriptReferenceAnalyzer: exact);
        Assert.That(song.Tombstones.Keys, Is.EquivalentTo(new[] { referenced }));
        Assert.That(SongContentIdentity.Capture(song, exact), Is.EqualTo(exactBefore));
        Assert.That(SongContentIdentity.Capture(SongDocumentStorage.Load(path), exact), Is.EqualTo(exactBefore));
        song.PruneTombstones(new System.Collections.Generic.HashSet<ObjectId>());
        Assert.That(SongContentIdentity.Capture(song, exact), Is.Not.EqualTo(exactBefore));
    }

    [TestCase(".hm")]
    [TestCase(".hm.json")]
    public void SaveRelocationAndHistoryMaterializationPreserveEncodedContentIdentity(string extension)
    {
        using TempDir temp = new();
        SongDocument song = new();
        SampleDefinition sample = SampleDefinition.CreateImported(
            song.AllocateObjectId(), "Sample", "tone.wav", Wave(8192));
        song.Add(sample);
        SongHistorySnapshot before = SongHistorySnapshot.Capture(song);
        string path = Path.Combine(temp.Path, "first" + extension);
        SongDocumentStorage.Save(path, song);
        Assert.That(sample.PendingAsset, Is.Null);
        Assert.That(SongContentIdentity.Capture(song), Is.EqualTo(before.SavedContent));
        SongDocument opened = SongDocumentStorage.Load(path);
        Assert.That(SongContentIdentity.Capture(opened), Is.EqualTo(before.SavedContent));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, SongHistorySnapshot.Capture(opened)), Is.True);
        SongDocument restored = before.Materialize();
        Assert.That(((SampleDefinition)restored.Objects[sample.Id]).PendingAsset, Is.Not.Null);
        Assert.That(SongContentIdentity.Capture(restored), Is.EqualTo(before.SavedContent));
        string relocated = Path.Combine(temp.Path, "relocated", "other.hm");
        Directory.CreateDirectory(Path.GetDirectoryName(relocated)!);
        SongDocumentStorage.Save(relocated, restored);
        Assert.That(SongContentIdentity.Capture(restored), Is.EqualTo(before.SavedContent));
        Assert.That(SongContentIdentity.Capture(SongDocumentStorage.Load(relocated)), Is.EqualTo(before.SavedContent));

        SampleDefinition restoredSample = (SampleDefinition)restored.Objects[sample.Id];
        restoredSample.ReplaceImportedEncoding("new-name.wav", Wave(8192));
        Assert.That(SongContentIdentity.Capture(restored), Is.EqualTo(before.SavedContent));
        restoredSample.ReplaceImportedEncoding("new-name.wav", Wave(-8192));
        Assert.That(SongContentIdentity.Capture(restored), Is.Not.EqualTo(before.SavedContent));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, SongHistorySnapshot.Capture(restored)), Is.False);
    }

    [Test]
    public async Task RecoveredIdenticalEncodingNeedsSaveUntilAnewBaselineIsEstablished()
    {
        using TempDir temp = new();
        SongDocument song = new();
        SampleDefinition sample = SampleDefinition.CreateImported(
            song.AllocateObjectId(), "Sample", "tone.wav", Wave(8192));
        song.Add(sample);
        string path = Path.Combine(temp.Path, "song.hm.json");
        SongDocumentStorage.Save(path, song);
        SongContentIdentity saved = SongContentIdentity.Capture(song);
        string replacement = Path.Combine(temp.Path, "recovered.wav");
        File.Move(sample.Asset!.FullPath, replacement);
        SongDocument recovered = await SongDocumentStorage.LoadWithRecoveryAsync(
            path, _ => Task.FromResult<string?>(replacement));
        SongHistorySnapshot snapshot = SongHistorySnapshot.Capture(recovered);
        Assert.That(snapshot.SavedContent, Is.EqualTo(saved));
        SongSavedBaseline baseline = new(saved, RequiresRecoverySave: true);
        Assert.That(baseline.IsModified(snapshot.SavedContent), Is.True);
        Assert.That(baseline.IsModified(SongContentIdentity.Capture(snapshot.Materialize())), Is.True);
        File.Delete(replacement);
        SongDocumentStorage.Save(path, recovered);
        SongSavedBaseline successfulSave = new(SongContentIdentity.Capture(recovered));
        Assert.That(successfulSave.IsModified(snapshot.SavedContent), Is.False);
        Assert.That(SongContentIdentity.Capture(SongDocumentStorage.Load(path)), Is.EqualTo(saved));
    }

    [Test]
    public void DormantOverrideDifferencesAreHistoryOnlyAndRevisionDifferencesAreNotSteps()
    {
        SongDocument song = new();
        FilterDefinition filter = new(song.AllocateObjectId(), "Filter");
        song.Add(filter);
        FilterInstance configured = new(filter);
        configured.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        FmSynthDefinition synth = new(song.AllocateObjectId(), "Synth",
            new FmSynthGraph([new FmConstantNode(0, 1), new FmFilterNode(1, 0, configured)], 1));
        song.Add(synth);
        filter.ChangeStageKind(1, FilterKind.FirLowPass);
        SongHistorySnapshot withDormant = SongHistorySnapshot.Capture(song);
        SongHistorySnapshot repeat = SongHistorySnapshot.Capture(withDormant.Materialize());
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(withDormant, repeat), Is.True);
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, 1), new FmFilterNode(1, 0, new FilterInstance(filter))], 1);
        SongHistorySnapshot withoutDormant = SongHistorySnapshot.Capture(song);
        Assert.That(withoutDormant.SavedContent, Is.EqualTo(withDormant.SavedContent));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(withDormant, withoutDormant), Is.False);

        filter.ChangeStageKind(1, FilterKind.OnePole);
        FilterInstance first = new(filter);
        first.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        FilterInstance second = new(filter);
        second.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(1200));
        second.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        Assert.That(first.Revision, Is.Not.EqualTo(second.Revision));
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, 1), new FmFilterNode(1, 0, first)], 1);
        SongHistorySnapshot one = SongHistorySnapshot.Capture(song);
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, 1), new FmFilterNode(1, 0, second)], 1);
        SongHistorySnapshot two = SongHistorySnapshot.Capture(song);
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(one, two), Is.True);
    }

    [Test]
    public void ReferenceAnalysisIncludesSynthFilterAndAllScriptedObjectFields()
    {
        SongDocument song = new();
        FilterDefinition filter = new(song.AllocateObjectId(), "Filter");
        song.Add(filter);
        FmSynthDefinition synth = new(song.AllocateObjectId(), "Synth",
            new FmSynthGraph([new FmConstantNode(0, 1), new FmFilterNode(1, 0, new FilterInstance(filter))], 1));
        song.Add(synth);
        song.Remove(filter.Id);
        ScriptInstrumentDefinition instrument = new(song.AllocateObjectId(), "Instrument")
        {
            Source = "source", PitchExpression = "pitch", NnaExpression = "nna",
        };
        song.Add(instrument);
        ScriptEnvelopeDefinition envelope = new(song.AllocateObjectId(), "Envelope") { Source = "envelope" };
        song.Add(envelope);
        SongReferenceAnalysis analysis = SongReferenceAnalyzer.Analyze(song, new FieldAnalyzer());
        Assert.That(analysis.References, Does.Contain(new SongReference(filter.Id, synth.Id, SongReferenceKind.FmSynthFilter)));
        Assert.That(analysis.References.Where(r => r.SourceObjectId == instrument.Id && r.Kind == SongReferenceKind.ScriptObject)
            .Select(r => r.TargetId.Value), Is.EquivalentTo(new uint[] { 10, 11, 12 }));
        Assert.That(analysis.References, Does.Contain(new SongReference(new ObjectId(13), envelope.Id, SongReferenceKind.ScriptObject)));
        Assert.That(analysis.HasOpaqueScriptReferences, Is.False);
    }

    private sealed class TestAnalyzer(ObjectId target, bool reliable) : IScriptObjectReferenceAnalyzer
    {
        public ScriptObjectReferenceSet AnalyzeObjectReferences(string source) => new([target], reliable);
    }

    private sealed class FieldAnalyzer : IScriptObjectReferenceAnalyzer
    {
        public ScriptObjectReferenceSet AnalyzeObjectReferences(string source) =>
            new([new ObjectId(source switch { "source" => 10u, "pitch" => 11u, "nna" => 12u, _ => 13u })], true);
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

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "heresy-content-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
