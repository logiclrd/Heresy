using System;
using System.IO;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class DocumentWorkspaceHistoryTests
{
    [Test]
    public void CompletedSessionsCoalesceAndUndoRedoReplaceDocumentsWithoutChangingPath()
    {
        using TempDir temp = new();
        DocumentWorkspace workspace = new();
        ObjectId id = workspace.Document.AllocateObjectId();
        DataPatternDefinition pattern = new(id, "Verse");
        workspace.Document.Add(pattern);
        Assert.That(workspace.RecordSongCheckpoint(), Is.True);
        string path = Path.Combine(temp.Path, "song.hm");
        workspace.SaveAs(path);
        Assert.That(workspace.IsModified, Is.False);

        pattern.Name = "Chorus";
        workspace.Document.MarkChanged(false);
        pattern.RowCount = 32;
        workspace.Document.MarkChanged(true);
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.RecordSongCheckpoint(), Is.True);
        Assert.That(workspace.RecordSongCheckpoint(), Is.False);
        SongDocument previous = workspace.Document;
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.Document, Is.Not.SameAs(previous));
        Assert.That(workspace.Document.Objects[id].Name, Is.EqualTo("Verse"));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.FilePath, Is.EqualTo(path));
        Assert.That(workspace.CanRedoSong, Is.True);
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.Document.Objects[id].Name, Is.EqualTo("Chorus"));
        Assert.That(((DataPatternDefinition)workspace.Document.Objects[id]).RowCount, Is.EqualTo(32));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.Document.Objects, Is.Empty);
        Assert.That(workspace.TryUndoSong(), Is.False);
    }

    [Test]
    public void SaveAtUndonePositionPreservesRedoAndNoOpDoesNotBranch()
    {
        using TempDir temp = new();
        DocumentWorkspace workspace = new();
        ObjectId id = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new DataPatternDefinition(id, "A"));
        workspace.RecordSongCheckpoint();
        Rename("B");
        workspace.RecordSongCheckpoint();
        workspace.TryUndoSong();
        string path = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(path);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
        workspace.Document.MarkChanged(false);
        Assert.That(workspace.RecordSongCheckpoint(), Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
        workspace.TryRedoSong();
        Assert.That(workspace.IsModified, Is.True);
        workspace.TryUndoSong();
        Assert.That(workspace.IsModified, Is.False);
        Rename("C");
        workspace.RecordSongCheckpoint();
        Assert.That(workspace.CanRedoSong, Is.False);
        Rename("A");
        Assert.That(workspace.IsModified, Is.False);

        void Rename(string name)
        {
            workspace.Document.Objects[id].Name = name;
            workspace.Document.MarkChanged(false);
        }
    }

    [Test]
    public void FailedOpenAndSavePreserveHistoryAndBaselineSuccessfulOpenAndNewReset()
    {
        using TempDir temp = new();
        DocumentWorkspace workspace = new();
        ObjectId id = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new DataPatternDefinition(id, "A"));
        workspace.RecordSongCheckpoint();
        string path = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(path);
        workspace.Document.Objects[id].Name = "B";
        workspace.Document.MarkChanged(false);
        workspace.RecordSongCheckpoint();
        SongDocument original = workspace.Document;
        Assert.That(() => workspace.Open(Path.Combine(temp.Path, "missing.hm")),
            Throws.InstanceOf<IOException>());
        Assert.That(() => workspace.SaveAs(Path.Combine(temp.Path, "invalid.ext")),
            Throws.TypeOf<NotSupportedException>());
        Assert.That(workspace.Document, Is.SameAs(original));
        Assert.That(workspace.FilePath, Is.EqualTo(path));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.CanUndoSong, Is.True);
        workspace.TryUndoSong();
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
        workspace.Open(path);
        Assert.That(workspace.CanUndoSong, Is.False);
        Assert.That(workspace.CanRedoSong, Is.False);
        Assert.That(workspace.IsModified, Is.False);
        workspace.Document.Add(new DataSequenceDefinition(workspace.Document.AllocateObjectId(), "Order"));
        workspace.RecordSongCheckpoint();
        workspace.New();
        Assert.That(workspace.FilePath, Is.Null);
        Assert.That(workspace.CanUndoSong, Is.False);
        Assert.That(workspace.IsModified, Is.False);
    }

    [Test]
    public async Task RecoveredOpenRemainsDirtyAcrossHistoryUntilSave()
    {
        using TempDir temp = new();
        SongDocument song = new();
        ObjectId id = song.AllocateObjectId();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(id, "Sample", "tone.wav", Wave());
        song.Add(sample);
        string path = Path.Combine(temp.Path, "song.hm.json");
        SongDocumentStorage.Save(path, song);
        string replacement = Path.Combine(temp.Path, "replacement.wav");
        File.Move(sample.Asset!.FullPath, replacement);
        DocumentWorkspace workspace = new();
        await workspace.OpenWithRecoveryAsync(path, _ => Task.FromResult<string?>(replacement));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.CanUndoSong, Is.False);
        workspace.Document.Objects[id].Name = "Edited";
        workspace.Document.MarkChanged(false);
        workspace.RecordSongCheckpoint();
        workspace.TryUndoSong();
        Assert.That(workspace.IsModified, Is.True);
        workspace.Save();
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
        workspace.TryRedoSong();
        Assert.That(workspace.IsModified, Is.True);
        workspace.TryUndoSong();
        Assert.That(workspace.IsModified, Is.False);
    }

    [Test]
    public void UnpackedSaveAsFailurePreservesWorkspacePathBaselineAndHistory()
    {
        using TempDir temp = new();
        DocumentWorkspace workspace = new();
        ObjectId id = workspace.Document.AllocateObjectId();
        workspace.Document.Add(Heresy.Core.Samples.SampleDefinition.CreateImported(id, "Tone", "tone.wav", Wave()));
        workspace.RecordSongCheckpoint();
        string original = Path.Combine(temp.Path, "original.hm.json");
        workspace.SaveAs(original);
        workspace.Document.Objects[id].Name = "Edited";
        workspace.Document.MarkChanged(false);
        workspace.RecordSongCheckpoint();
        SongDocument document = workspace.Document;
        var asset = ((Heresy.Core.Samples.SampleDefinition)document.Objects[id]).Asset;
        byte[] manifest = File.ReadAllBytes(original);
        string target = Path.Combine(temp.Path, "other.hm.json");
        File.WriteAllText(target + ".pcm", "occupied parent");
        Assert.Throws<IOException>(() => workspace.SaveAs(target));
        Assert.That(workspace.FilePath, Is.EqualTo(original));
        Assert.That(workspace.Document, Is.SameAs(document));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.CanUndoSong, Is.True);
        Assert.That(workspace.CanRedoSong, Is.False);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)document.Objects[id]).Asset, Is.SameAs(asset));
        Assert.That(File.ReadAllBytes(original), Is.EqualTo(manifest));
        Assert.That(File.ReadAllText(target + ".pcm"), Is.EqualTo("occupied parent"));
        Assert.That(File.Exists(target), Is.False);
    }

    [Test]
    public void WorkspacePackingUsesOriginalManifestContext()
    {
        using TempDir temp = new();
        DocumentWorkspace workspace = new();
        ObjectId id = workspace.Document.AllocateObjectId();
        workspace.Document.Add(Heresy.Core.Samples.SampleDefinition.CreateImported(id, "Tone", "tone.wav", Wave()));
        string original = Path.Combine(temp.Path, "original.hm.json");
        workspace.RecordSongCheckpoint();
        workspace.SaveAs(original);
        string package = Path.Combine(temp.Path, "packed.hm");
        workspace.SaveAs(package);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanUndoSong, Is.True);
        Assert.That(workspace.FilePath, Is.EqualTo(package));
        using var zip = System.IO.Compression.ZipFile.OpenRead(package);
        Assert.That(zip.GetEntry("packed.hm.json.pcm/tone.wav"), Is.Not.Null);
        Assert.That(zip.GetEntry("original.hm.json.pcm/tone.wav"), Is.Null);
        Assert.That(SongDocumentStorage.Load(original).Objects.ContainsKey(id), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task VerifiedRenameRequiresSaveIndependentlyOfAuthoredHistory(bool interactive)
    {
        using TempDir temp = new();
        var song = new SongDocument();
        ObjectId id = song.AllocateObjectId();
        song.Add(Heresy.Core.Samples.SampleDefinition.CreateImported(id, "Tone", "tone.wav", Wave()));
        string original = Path.Combine(temp.Path, "original.hm.json");
        SongDocumentStorage.Save(original, song);
        string renamed = Path.Combine(temp.Path, "renamed.hm.json");
        File.Move(original, renamed);
        Directory.Move(original + ".pcm", renamed + ".pcm");
        var workspace = new DocumentWorkspace();
        if (interactive)
            await workspace.OpenWithRecoveryAsync(renamed, _ =>
            {
                Assert.Fail("Verified rename must not prompt.");
                return Task.FromResult<string?>(null);
            });
        else
            workspace.Open(renamed);

        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.CanUndoSong, Is.False);
        var sample = (Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[id];
        Assert.That(sample.PendingAsset, Is.Null);
        byte[] saved = File.ReadAllBytes(renamed);
        string occupied = Path.Combine(temp.Path, "occupied.hm.json");
        File.WriteAllText(occupied + ".pcm", "occupied");
        Assert.Throws<IOException>(() => workspace.SaveAs(occupied));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(File.ReadAllBytes(renamed), Is.EqualTo(saved));
        workspace.Save();
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.Combine(renamed + ".pcm", "tone.wav")));
        Assert.That(Directory.GetFiles(renamed + ".pcm"), Has.Length.EqualTo(1));
        Assert.That(workspace.CanUndoSong, Is.False);

        // Reintroduce the original serialized paths and verify that normal
        // authored undo cannot discharge the independent repair obligation.
        File.WriteAllBytes(renamed, saved);
        workspace.Open(renamed);
        workspace.Document.Objects[id].Name = "Edited";
        workspace.Document.MarkChanged(false);
        workspace.RecordSongCheckpoint();
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.CanRedoSong, Is.True);
        workspace.Save();
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
    }

    [TestCase(".hm.json")]
    [TestCase(".hm")]
    public void OrdinaryHistoryAfterSaveAsPreservesCurrentAssetAndRedo(string extension)
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string first = Path.Combine(temp.Path, "first.hm.json");
        workspace.SaveAs(first);
        sample.Name = "Edited";
        workspace.Document.MarkChanged(false);
        workspace.RecordSongCheckpoint();
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.CanRedoSong, Is.True);
        string second = Path.Combine(temp.Path, "second" + extension);
        workspace.SaveAs(second);
        var asset = ((Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id]).Asset;
        Assert.That(asset, Is.Not.Null);
        byte[] manifest = File.ReadAllBytes(second);
        Assert.That(workspace.RecordSongCheckpoint(), Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
        Assert.That(workspace.TryRedoSong(), Is.True);
        var restored = (Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id];
        Assert.That(restored.Asset, Is.SameAs(asset));
        Assert.That(restored.PendingAsset, Is.Null);
        Assert.That(restored.Name, Is.EqualTo("Edited"));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(File.ReadAllBytes(second), Is.EqualTo(manifest));
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id]).Asset, Is.SameAs(asset));
        Assert.That(File.ReadAllBytes(second), Is.EqualTo(manifest));
    }

    [Test]
    public void SaveDuringUnrecordedEditDoesNotSilentlyReplaceCheckpoint()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        sample.Name = "Edited";
        workspace.Document.MarkChanged(false);
        string path = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(path);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.RecordSongCheckpoint(), Is.True);
        Assert.That(workspace.TryUndoSong(), Is.True);
        var restored = (Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id];
        Assert.That(restored.Name, Is.EqualTo("Tone"));
        Assert.That(restored.Asset, Is.SameAs(sample.Asset));
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
    }

    [Test]
    public void SongMoveBoundaryCommitsUndoAndRedoWithUnrelatedMetadata()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        string original = sample.Asset!.FullPath;
        string destination = Path.Combine(manifest + ".pcm", "moved.wav");
        var pcm = sample.PcmData;
        sample.Name = "Edited";
        workspace.Document.MarkChanged(false);
        uint audio = workspace.Document.AudioRevision;
        Assert.That(workspace.MoveSample(sample, destination), Is.True);
        Assert.That(sample.PcmData, Is.SameAs(pcm));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.RecordSongCheckpoint(), Is.True);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Name,
            Is.EqualTo("Edited"));

        Assert.That(workspace.TryUndoSong(), Is.True);
        var undone = (Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id];
        Assert.That(undone.Name, Is.EqualTo("Tone"));
        Assert.That(undone.Asset!.FullPath, Is.EqualTo(original));
        Assert.That(undone.PcmData, Is.SameAs(pcm));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.True);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath,
            Is.EqualTo(original));

        Assert.That(workspace.TryRedoSong(), Is.True);
        var redone = (Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id];
        Assert.That(redone.Name, Is.EqualTo("Edited"));
        Assert.That(redone.Asset!.FullPath, Is.EqualTo(destination));
        Assert.That(redone.PcmData, Is.SameAs(pcm));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Name,
            Is.EqualTo("Edited"));
    }

    [Test]
    public void FailedSongMoveBoundaryReplayPreservesLiveDocumentManifestAndCursor()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        string original = sample.Asset!.FullPath;
        string destination = Path.Combine(manifest + ".pcm", "moved.wav");
        Assert.That(workspace.MoveSample(sample, destination), Is.True);
        workspace.RecordSongCheckpoint();
        var live = workspace.Document;
        byte[] saved = File.ReadAllBytes(manifest);
        File.WriteAllBytes(original, [9]);
        Assert.Throws<IOException>(() => workspace.TryUndoSong());
        Assert.That(workspace.Document, Is.SameAs(live));
        Assert.That(sample.Asset!.FullPath, Is.EqualTo(destination));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanUndoSong, Is.True);
        Assert.That(workspace.CanRedoSong, Is.False);
        Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(saved));
        Assert.That(File.ReadAllBytes(original), Is.EqualTo(new byte[] { 9 }));
        File.Delete(original);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.CanRedoSong, Is.True);
    }

    [Test]
    public void MultipleMovesInOneSongCheckpointReplayTogether()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var first = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "First", "first.wav", Wave());
        var second = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Second", "second.wav", Wave());
        workspace.Document.Add(first);
        workspace.Document.Add(second);
        workspace.RecordSongCheckpoint();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        string a = first.Asset!.FullPath;
        string b = second.Asset!.FullPath;
        string c = Path.Combine(manifest + ".pcm", "new-first.wav");
        string d = Path.Combine(manifest + ".pcm", "new-second.wav");
        Assert.That(workspace.MoveSample(first, c), Is.True);
        Assert.That(workspace.MoveSample(second, d), Is.True);
        workspace.RecordSongCheckpoint();
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        var loaded = SongDocumentStorage.Load(manifest);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)loaded.Objects[first.Id]).Asset!.FullPath, Is.EqualTo(a));
        Assert.That(((Heresy.Core.Samples.SampleDefinition)loaded.Objects[second.Id]).Asset!.FullPath, Is.EqualTo(b));
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        loaded = SongDocumentStorage.Load(manifest);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)loaded.Objects[first.Id]).Asset!.FullPath, Is.EqualTo(c));
        Assert.That(((Heresy.Core.Samples.SampleDefinition)loaded.Objects[second.Id]).Asset!.FullPath, Is.EqualTo(d));
    }

    [Test]
    public void MoveHistoryOwnedLocationsRebaseAfterSaveAsWithoutChangingOldSong()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string first = Path.Combine(temp.Path, "first.hm.json");
        workspace.SaveAs(first);
        string moved = Path.Combine(first + ".pcm", "moved.wav");
        Assert.That(workspace.MoveSample(sample, moved), Is.True);
        workspace.RecordSongCheckpoint();
        byte[] firstManifest = File.ReadAllBytes(first);
        string second = Path.Combine(temp.Path, "new", "second.hm.json");
        workspace.SaveAs(second);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id]).Asset!.FullPath,
            Is.EqualTo(Path.Combine(second + ".pcm", "tone.wav")));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)workspace.Document.Objects[sample.Id]).Asset!.FullPath,
            Is.EqualTo(Path.Combine(second + ".pcm", "moved.wav")));
        Assert.That(File.Exists(moved), Is.True);
        Assert.That(File.ReadAllBytes(first), Is.EqualTo(firstManifest));
        Assert.That(workspace.IsModified, Is.False);
    }

    [Test]
    public void WindowsUndoRetirementWarningStillCommitsAndAdvancesCursor()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows DELETE-access sharing semantics.");
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        string original = sample.Asset!.FullPath;
        string moved = Path.Combine(manifest + ".pcm", "moved.wav");
        Assert.That(workspace.MoveSample(sample, moved), Is.True);
        workspace.RecordSongCheckpoint();
        using (var held = File.OpenRead(moved))
        {
            Assert.That(workspace.TryUndoSong(), Is.True);
            Assert.That(workspace.LastPlacementWarnings, Has.Count.EqualTo(1));
            Assert.That(workspace.LastPlacementWarnings[0].OriginalPath, Is.EqualTo(moved));
            Assert.That(workspace.IsModified, Is.False);
            Assert.That(workspace.CanRedoSong, Is.True);
            Assert.That(File.Exists(moved), Is.True);
            Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath,
                Is.EqualTo(original));
        }
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.False);
        Assert.That(workspace.LastPlacementWarnings, Is.Empty);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath,
            Is.EqualTo(moved));
    }

    [Test]
    public void CoalescedCreationAndMoveUndoRemovesSavedMembershipAndRedoReusesDestination()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        string moved = Path.Combine(manifest + ".pcm", "moved.wav");
        Assert.That(workspace.MoveSample(sample, moved), Is.True);
        Assert.That(workspace.RecordSongCheckpoint(), Is.True);
        byte[] encoding = File.ReadAllBytes(moved);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.Document.Objects, Is.Empty);
        Assert.That(SongDocumentStorage.Load(manifest).Objects, Is.Empty);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(File.ReadAllBytes(moved), Is.EqualTo(encoding));
        Assert.That(workspace.CanRedoSong, Is.True);
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath,
            Is.EqualTo(moved));
        Assert.That(File.ReadAllBytes(moved), Is.EqualTo(encoding));
    }

    [Test]
    public void OrdinaryDeletionOfPreviouslyMovedSampleDoesNotCreateSaveBoundary()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        string moved = Path.Combine(manifest + ".pcm", "moved.wav");
        Assert.That(workspace.MoveSample(sample, moved), Is.True);
        workspace.RecordSongCheckpoint();
        byte[] saved = File.ReadAllBytes(manifest);
        workspace.Document.Remove(sample.Id);
        Assert.That(workspace.RecordSongCheckpoint(), Is.True);
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(saved));
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.True);
        Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(saved));
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(SongDocumentStorage.Load(manifest).Objects, Is.Empty);
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(((Heresy.Core.Samples.SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath,
            Is.EqualTo(moved));
    }

    [Test]
    public void PackedSaveAsAllowsMoveHistoryTraversalWithoutTouchingUnpackedFiles()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        sample.Name = "Moved";
        workspace.Document.MarkChanged(false);
        string moved = Path.Combine(manifest + ".pcm", "moved.wav");
        Assert.That(workspace.MoveSample(sample, moved), Is.True);
        workspace.RecordSongCheckpoint();
        byte[] manifestBytes = File.ReadAllBytes(manifest);
        byte[] audioBytes = File.ReadAllBytes(moved);
        string packed = Path.Combine(temp.Path, "packed.hm");
        workspace.SaveAs(packed);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(SongDocumentStorage.Load(packed).Objects[sample.Id].Name, Is.EqualTo("Tone"));
        Assert.That(workspace.TryRedoSong(), Is.True);
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(SongDocumentStorage.Load(packed).Objects[sample.Id].Name, Is.EqualTo("Moved"));
        Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(manifestBytes));
        Assert.That(File.ReadAllBytes(moved), Is.EqualTo(audioBytes));
        Assert.That(workspace.LastPlacementWarnings, Is.Empty);
    }

    [Test]
    public void MissingPackedSongRefusesMoveBoundaryReplayWithoutAdvancingCursor()
    {
        using TempDir temp = new();
        var workspace = new DocumentWorkspace();
        var sample = Heresy.Core.Samples.SampleDefinition.CreateImported(
            workspace.Document.AllocateObjectId(), "Tone", "tone.wav", Wave());
        workspace.Document.Add(sample);
        workspace.RecordSongCheckpoint();
        string manifest = Path.Combine(temp.Path, "song.hm.json");
        workspace.SaveAs(manifest);
        Assert.That(workspace.MoveSample(sample, Path.Combine(manifest + ".pcm", "moved.wav")), Is.True);
        workspace.RecordSongCheckpoint();
        string packed = Path.Combine(temp.Path, "packed.hm");
        workspace.SaveAs(packed);
        var live = workspace.Document;
        string backup = packed + ".bak";
        File.Move(packed, backup);
        Assert.Throws<InvalidOperationException>(() => workspace.TryUndoSong());
        Assert.That(workspace.Document, Is.SameAs(live));
        Assert.That(workspace.IsModified, Is.False);
        Assert.That(workspace.CanRedoSong, Is.False);
        Assert.That(File.Exists(packed), Is.False);
        File.Move(backup, packed);
        Assert.That(workspace.TryUndoSong(), Is.True);
        Assert.That(workspace.CanRedoSong, Is.True);
    }

    private static byte[] Wave()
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
            writer.Write((short)0);
        }
        return stream.ToArray();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "heresy-workspace-history-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
