using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Heresy.UserInterface.Dialogs;

using AwesomeAssertions;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleDocumentEditorTests
{
	[Test]
	public void ImportIntoUnsavedDocumentOwnsPendingEncodingAndDecodedPcm()
	{
		using TempProject project = new();
		string assetPath = project.WriteWave("samples", "Kick.wav", sample: 8192);
		DocumentWorkspace workspace = new();

		SampleDefinition sample =
			SampleDocumentEditor.Import(workspace, assetPath);

		sample.Asset.Should().BeNull();
		sample.PendingAsset.Should().NotBeNull();
		sample.PendingAsset!.FileName.Should().Be("Kick.wav");
		sample.PcmData.Should().NotBeNull();
		sample.PcmData!.SampleRate.Should().Be(8000);
		sample.PcmData.GetSample(0, 0).Should().BeApproximately(0.25f, 1e-6f);
		File.Delete(assetPath);
		sample.PcmData.GetSample(0, 0).Should().BeApproximately(0.25f, 1e-6f);
		workspace.Document.GetSectionRoot(SongTreeSection.Samples)
			.Children.Should().ContainSingle()
			.Which.As<SongTreeObject>().ObjectId.Should().Be(sample.Id);
	}


	[Test]
	public void LoadSongSamplesEnumeratesHydratedSamplesInObjectIdOrder()
	{
		using TempProject project = new();
		string firstPath = project.WriteWave("first.wav", sample: 4096);
		string secondPath = project.WriteWave("second.wav", sample: 8192);
		string sourcePath = project.GetPath("source.hm");
		DocumentWorkspace sourceWorkspace = new();
		SampleDefinition first =
			SampleDocumentEditor.Import(sourceWorkspace, firstPath, "First");
		SampleDefinition second =
			SampleDocumentEditor.Import(sourceWorkspace, secondPath, "Second");
		sourceWorkspace.SaveAs(sourcePath);

		SongSampleImportSource source =
			SampleDocumentEditor.LoadImportSource(sourcePath);

		source.Samples.Select(sample => sample.Id)
			.Should().Equal(first.Id, second.Id);
		source.Samples.Select(sample => sample.Name)
			.Should().Equal("First", "Second");
		source.Samples.Should().OnlyContain(sample => sample.PcmData != null);
		source.Samples.Should().OnlyContain(sample => sample.PendingAsset == null);
	}

	[Test]
	public void ImportFromSongCopiesLoopPcmAndEncodedPayloadWithoutSourceDependency()
	{
		using TempProject project = new();
		string wavePath = project.WriteWave("source", "tone.wav", sample: 8192);
		string sourcePath = project.GetPath("source.hm");
		DocumentWorkspace sourceWorkspace = new();
		SampleDefinition original =
			SampleDocumentEditor.Import(sourceWorkspace, wavePath, "Imported Tone");
		original.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 1);
		original.SourceChannelPositions.Add(new Vector3(0.25f, -0.5f, 0.75f));
		sourceWorkspace.SaveAs(sourcePath);

		SongSampleImportSource source =
			SampleDocumentEditor.LoadImportSource(sourcePath);
		DocumentWorkspace targetWorkspace = new();

		SampleDefinition imported =
			SampleDocumentEditor.ImportFromSong(
				targetWorkspace,
				source,
				new[] { original.Id })
				.Should().ContainSingle().Which;

		imported.Should().NotBeSameAs(source.Samples.Single());
		imported.Name.Should().Be("Imported Tone");
		imported.Loop.Should().Be(new SampleLoop(SampleLoopMode.Forward, 0, 1));
		imported.SourceChannelPositions.Should()
			.Equal(new Vector3(0.25f, -0.5f, 0.75f));
		imported.PcmData.Should().BeSameAs(source.Samples.Single().PcmData);
		imported.PcmData!.SampleRate.Should().Be(8000);
		imported.PendingAsset.Should().NotBeNull();
		imported.Asset.Should().BeNull();
		imported.PendingAsset!.FileName.Should().Be("tone.wav");

		File.Delete(sourcePath);
		imported.PcmData!.GetSample(0, 0)
			.Should().BeApproximately(0.25f, 1e-6f);

		string targetPath = project.GetPath("target.hm");
		targetWorkspace.SaveAs(targetPath);
		SongDocument reloaded = SongDocumentStorage.Load(targetPath);
		SampleDefinition persisted =
			reloaded.Objects.Values.OfType<SampleDefinition>().Single();
		persisted.PcmData!.GetSample(0, 0)
			.Should().BeApproximately(0.25f, 1e-6f);
		persisted.PcmData.SampleRate.Should().Be(8000);
	}

	[Test]
	public void ImportFromSongImportsOnlySelectedSamples()
	{
		using TempProject project = new();
		string firstPath = project.WriteWave("first.wav", sample: 4096);
		string secondPath = project.WriteWave("second.wav", sample: 8192);
		string sourcePath = project.GetPath("source.hm.json");
		DocumentWorkspace sourceWorkspace = new();
		SampleDefinition first =
			SampleDocumentEditor.Import(sourceWorkspace, firstPath, "First");
		SampleDefinition second =
			SampleDocumentEditor.Import(sourceWorkspace, secondPath, "Second");
		sourceWorkspace.SaveAs(sourcePath);

		SongSampleImportSource source =
			SampleDocumentEditor.LoadImportSource(sourcePath);
		DocumentWorkspace targetWorkspace = new();

		var imported =
			SampleDocumentEditor.ImportFromSong(
				targetWorkspace,
				source,
				new[] { second.Id });

		imported.Should().ContainSingle();
		imported[0].Name.Should().Be("Second");
		targetWorkspace.Document.Objects.Values
			.OfType<SampleDefinition>()
			.Should().ContainSingle()
			.Which.Name.Should().Be("Second");
		first.Name.Should().Be("First");
	}


	[Test]
	public void AssetCheckReportsPendingUntilSongOwnsPersistedCopy()
	{
		using TempProject project = new();
		string assetPath = project.WriteWave("tone.wav", sample: 0);
		DocumentWorkspace workspace = new();
		SampleDefinition sample =
			SampleDocumentEditor.Import(workspace, assetPath);

		ExternalAssetCheck check =
			SampleDocumentEditor.CheckAsset(workspace, sample);

		check.Status.Should().Be(ExternalAssetStatus.Pending);
		check.FullPath.Should().Be("(pending song asset)");
		check.ExpectedSha256.Should().Be(sample.PendingAsset!.Sha256);
		check.ActualSha256.Should().Be(sample.PendingAsset.Sha256);
	}

	[Test]
	public void RelinkImportsReplacementWithoutKeepingSourceDependency()
	{
		using TempProject project = new();
		string first = project.WriteWave("first.wav", sample: 0);
		string second = project.WriteWave("second.wav", sample: 16384);
		DocumentWorkspace workspace = new();
		SampleDefinition sample = SampleDocumentEditor.Import(workspace, first);
		uint audioRevision = workspace.Document.AudioRevision;

		SampleDocumentEditor.Relink(workspace, sample, second);

		sample.Asset.Should().BeNull();
		sample.PendingAsset.Should().NotBeNull();
		sample.PendingAsset!.FileName.Should().Be("second.wav");
		sample.PcmData!.GetSample(0, 0).Should().BeApproximately(0.5f, 1e-6f);
		File.Delete(second);
		sample.PcmData.GetSample(0, 0).Should().BeApproximately(0.5f, 1e-6f);
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);
	}

	[AvaloniaTest]
	public void StorageActionsReflectImportAndExternalFileChanges()
	{
		using TempProject project = new();
		DocumentWorkspace workspace = new();
		SampleDefinition sample = SampleDocumentEditor.Import(workspace, project.WriteWave("tone.wav", sample: 0));
		var initial = new SampleEditorDialog(workspace, sample, initialImport: true);
		initial._relinkButton.IsEnabled.Should().BeFalse();
		initial._refreshHashButton.IsEnabled.Should().BeFalse();
		var reopened = new SampleEditorDialog(workspace, sample);
		reopened._relinkButton.IsEnabled.Should().BeTrue();
		reopened._refreshHashButton.IsEnabled.Should().BeFalse();
		workspace.SaveAs(project.GetPath("song.hm.json"));
		var persisted = new SampleEditorDialog(workspace, sample);
		Button accept = persisted._refreshHashButton;
		accept.Content.Should().Be("Check & _Accept Updated File");
		accept.IsEnabled.Should().BeFalse();
		string path = sample.Asset!.FullPath;
		project.WriteWaveAt(path, sample: -16384);
		persisted.RefreshDiagnostics();
		accept.IsEnabled.Should().BeTrue();
		accept.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		accept.IsEnabled.Should().BeFalse();
		sample.PcmData!.GetSample(0, 0).Should().BeApproximately(-0.5f, 1e-6f);
	}

	[Test]
	public void AcceptCurrentPersistedFileReloadsPcmAndHash()
	{
		using TempProject project = new();
		string imported = project.WriteWave("imports", "tone.wav", sample: 0);
		string jsonPath = project.GetPath("song", "track.hm.json");
		DocumentWorkspace workspace = new();
		SampleDefinition sample = SampleDocumentEditor.Import(workspace, imported);
		workspace.SaveAs(jsonPath);
		string persisted = sample.Asset!.FullPath;
		project.WriteWaveAt(persisted, sample: -16384);
		uint audioRevision = workspace.Document.AudioRevision;

		SampleDocumentEditor.RefreshHash(workspace, sample);

		sample.PcmData!.GetSample(0, 0).Should().BeApproximately(-0.5f, 1e-6f);
		sample.Asset!.Sha256.Should().Be(ExternalAssetIntegrity.ComputeSha256(persisted));
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);
	}


	[Test]
	public void MetadataRejectsActiveLoopOutsideDecodedPcm()
	{
		using TempProject project = new();
		string path =
			project.WriteWave(
				"tone.wav",
				sample: 0);
		DocumentWorkspace workspace = new();
		SampleDefinition sample =
			SampleDocumentEditor.Import(
				workspace,
				path);

		Action action =
			() => SampleDocumentEditor.UpdateMetadata(
				workspace,
				sample,
				new SampleLoop(
					SampleLoopMode.Forward,
					0,
					2));

		action.Should().Throw<ArgumentException>()
			.WithMessage("*decoded sample*");
	}

	[Test]
	public void UnchangedLoopMetadataDoesNotAdvanceAudioRevision()
	{
		using TempProject project = new();
		DocumentWorkspace workspace = new();
		SampleDefinition sample = SampleDocumentEditor.Import(
			workspace, project.WriteWave("unchanged.wav", sample: 0));
		uint revision = workspace.Document.AudioRevision;
		SampleDocumentEditor.UpdateMetadata(workspace, sample, sample.Loop);
		workspace.Document.AudioRevision.Should().Be(revision);
	}

	[Test]
	public void LinkedRelinkOfIdenticalBytesIsAnOrdinaryUndoableEdit()
	{
		using TempProject project = new();
		string first = project.WriteWave("first.wav", sample: 8192);
		string second = project.WriteWave("second.wav", sample: 8192);
		string manifest = project.GetPath("song.hm.json");
		DocumentWorkspace workspace = new();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", first);
		workspace.Document.Add(sample);
		workspace.RecordSongCheckpoint();
		workspace.SaveAs(manifest, JsonAssetPathMode.Absolute);
		Assert.That(workspace.IsModified, Is.False);
		SampleDocumentEditor.Relink(workspace, sample, second);
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(second));
		Assert.That(sample.Asset.IsLinked, Is.True);
		Assert.That(workspace.RecordSongCheckpoint(), Is.True);
		Assert.That(workspace.IsModified, Is.True);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.FullPath, Is.EqualTo(first));
		Assert.That(restored.Asset.IsLinked, Is.True);
		Assert.That(workspace.IsModified, Is.False);
		Assert.That(workspace.TryRedoSong(), Is.True);
		restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.FullPath, Is.EqualTo(second));
		Assert.That(workspace.IsModified, Is.True);
		workspace.Save();
		Assert.That(workspace.IsModified, Is.False);
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath, Is.EqualTo(second));
		Assert.That(File.ReadAllBytes(first), Is.EqualTo(File.ReadAllBytes(second)));
	}

	[Test]
	public void LinkedRefreshChangesOnlySelectedSampleAndPreservesSource()
	{
		using TempProject project = new();
		string path = project.WriteWave("tone.wav", sample: 8192);
		DocumentWorkspace workspace = new();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", path);
		workspace.Document.Add(sample);
		var duplicate = SampleDefinition.CreateLinkedDuplicate(workspace.Document.AllocateObjectId(), sample);
		workspace.Document.Add(duplicate);
		var oldPcm = duplicate.PcmData;
		var oldHash = duplicate.Asset!.Sha256;
		project.WriteWaveAt(path, sample: -16384);
		byte[] updated = File.ReadAllBytes(path);
		SampleDocumentEditor.RefreshHash(workspace, sample);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(path));
		Assert.That(sample.Asset.Sha256, Is.Not.EqualTo(oldHash));
		Assert.That(sample.PcmData!.GetSample(0, 0), Is.EqualTo(-0.5f).Within(1e-6f));
		Assert.That(duplicate.PcmData, Is.SameAs(oldPcm));
		Assert.That(duplicate.Asset!.Sha256, Is.EqualTo(oldHash));
		Assert.That(SampleDocumentEditor.CheckAsset(workspace, duplicate).Status, Is.EqualTo(ExternalAssetStatus.HashMismatch));
		Assert.That(File.ReadAllBytes(path), Is.EqualTo(updated));
	}

	[Test]
	public void SameSongDuplicationSharesLinkButCrossSongImportOwnsCopy()
	{
		using TempProject project = new();
		string path = project.WriteWave("tone.wav", sample: 8192);
		string manifest = project.GetPath("song.hm.json");
		DocumentWorkspace workspace = new();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", path);
		workspace.Document.Add(sample);
		var draft = SongObjectDuplication.Prepare(workspace.Document, sample.Id);
		var duplicate = (SampleDefinition)draft.Candidate;
		Assert.That(duplicate.Asset, Is.EqualTo(sample.Asset));
		Assert.That(duplicate.PcmData, Is.SameAs(sample.PcmData));
		Assert.That(duplicate.PendingAsset, Is.Null);
		SongObjectDuplication.Commit(draft);
		workspace.SaveAs(manifest, JsonAssetPathMode.Absolute);
		var importSource = SampleDocumentEditor.LoadImportSource(manifest);
		var target = new DocumentWorkspace();
		File.Delete(path);
		var imported = SampleDocumentEditor.ImportFromSong(target, importSource, [sample.Id]).Single();
		Assert.That(imported.Asset, Is.Null);
		Assert.That(imported.PendingAsset, Is.Not.Null);
		Assert.That(imported.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f).Within(1e-6f));
		Assert.That(File.Exists(path), Is.False);
	}

	[TestCase("unsaved")]
	[TestCase("relative")]
	[TestCase("packed")]
	public void RelinkOutsideSubtreePreservesExternalReference(string kind)
	{
		using TempProject project = new();
		string first = project.WriteWave("song", "tone.wav", sample: 8192);
		string second = project.WriteWave("replacement.wav", sample: 16384);
		DocumentWorkspace workspace = new();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", first);
		workspace.Document.Add(sample);
		if (kind != "unsaved")
			workspace.SaveAs(project.GetPath("song", kind == "packed" ? "song.hm" : "song.hm.json"), JsonAssetPathMode.Relative);
		SampleDocumentEditor.Relink(workspace, sample, second);
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(second));
		Assert.That(sample.Asset.IsLinked, Is.True);
		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(workspace.IsModified, Is.True);
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task HistoricalLinkWithDifferentAudioSurvivesSaveAs(bool packed)
	{
		using TempProject project = new();
		string first = project.WriteWave("first.wav", sample: 8192);
		string second = project.WriteWave("second.wav", sample: -16384);
		var workspace = new DocumentWorkspace();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", first);
		workspace.Document.Add(sample);
		workspace.RecordSongCheckpoint();
		workspace.SaveAs(project.GetPath("original.hm.json"), JsonAssetPathMode.Absolute);
		SampleDocumentEditor.Relink(workspace, sample, second);
		workspace.RecordSongCheckpoint();
		string target = project.GetPath("target", packed ? "song.hm" : "song.hm.json");
		int prompts = 0;
		Assert.That(await workspace.SaveAsWithExternalCopyConfirmationAsync(target,
			JsonAssetPathMode.Relative, count =>
			{
				prompts++;
				return Task.FromResult(true);
			}), Is.True);
		Assert.That(prompts, Is.Zero);
		File.Delete(first);
		File.Delete(second);
		byte[] saved = File.ReadAllBytes(target);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(first));
		Assert.That(restored.PendingAsset, Is.Null);
		Assert.That(restored.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f).Within(1e-6f));
		Assert.That(workspace.IsModified, Is.True);
		Assert.That(File.ReadAllBytes(target), Is.EqualTo(saved));
		Assert.Throws<FileNotFoundException>(() => workspace.Save());
		Assert.That(workspace.TryRedoSong(), Is.True);
		restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(second));
		Assert.That(restored.PcmData!.GetSample(0, 0), Is.EqualTo(-0.5f).Within(1e-6f));
		Assert.Throws<FileNotFoundException>(() => workspace.Save());
		Assert.That(File.ReadAllBytes(target), Is.EqualTo(saved));
		Assert.That(File.Exists(first), Is.False);
		Assert.That(File.Exists(second), Is.False);
	}

	[TestCase(true)]
	[TestCase(false)]
	public void DeletedHistoricalLinkRestoresReferenceInCurrentStorage(bool packed)
	{
		using TempProject project = new();
		string source = project.WriteWave("tone.wav", sample: 8192);
		var workspace = new DocumentWorkspace();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", source);
		workspace.Document.Add(sample);
		workspace.RecordSongCheckpoint();
		workspace.SaveAs(project.GetPath("original.hm.json"), JsonAssetPathMode.Absolute);
		workspace.Document.Remove(sample.Id);
		workspace.RecordSongCheckpoint();
		string target = project.GetPath("target", packed ? "song.hm" : "song.hm.json");
		workspace.SaveAs(target, JsonAssetPathMode.Relative);
		File.Delete(source);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(source));
		Assert.That(restored.PendingAsset, Is.Null);
		Assert.That(restored.PcmData, Is.SameAs(sample.PcmData));
		Assert.Throws<FileNotFoundException>(() => workspace.Save());
		Assert.That(File.Exists(source), Is.False);
	}

	[Test]
	public void RepresentableHistoricalLinkRemainsLinkedAfterRelativeSaveAs()
	{
		using TempProject project = new();
		string first = project.WriteWave("song", "first.wav", sample: 8192);
		string second = project.WriteWave("song", "second.wav", sample: -16384);
		var workspace = new DocumentWorkspace();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", first);
		workspace.Document.Add(sample);
		workspace.RecordSongCheckpoint();
		workspace.SaveAs(project.GetPath("original.hm.json"), JsonAssetPathMode.Absolute);
		SampleDocumentEditor.Relink(workspace, sample, second);
		workspace.RecordSongCheckpoint();
		workspace.SaveAs(project.GetPath("song", "song.hm.json"), JsonAssetPathMode.Relative);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(first));
		workspace.Save();
		Assert.That(restored.Asset.IsLinked, Is.True);
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task MoveHistoryRestoresLinkAcrossFormatsWithoutRetiringCopy(bool packed)
	{
		using TempProject project = new();
		string source = project.WriteWave("tone.wav", sample: 8192);
		string original = project.GetPath("original.hm.json");
		var workspace = new DocumentWorkspace();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", source);
		workspace.Document.Add(sample);
		workspace.RecordSongCheckpoint();
		workspace.SaveAs(original, JsonAssetPathMode.Absolute);
		string moved = project.GetPath("original.hm.json.pcm", "moved.wav");
		Assert.That(workspace.MoveSample(sample, moved), Is.True);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		workspace.RecordSongCheckpoint();
		string target = project.GetPath("target", packed ? "song.hm" : "song.hm.json");
		Assert.That(await workspace.SaveAsWithExternalCopyConfirmationAsync(target,
			JsonAssetPathMode.Relative, _ => Task.FromResult(true)), Is.True);
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(moved));
		byte[] oldManifest = File.ReadAllBytes(original);
		byte[] sourceBytes = File.ReadAllBytes(source);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(source));
		Assert.That(workspace.IsModified, Is.False);
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBytes));
		Assert.That(File.Exists(moved), Is.True);
		Assert.That(workspace.TryRedoSong(), Is.True);
		restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(moved));
		Assert.That(workspace.IsModified, Is.False);
		Assert.That(File.ReadAllBytes(original), Is.EqualTo(oldManifest));
	}

	[TestCase("unsaved")]
	[TestCase("relative")]
	[TestCase("packed")]
	[TestCase("absolute")]
	[TestCase("missing")]
	public void LinkImportIsAvailableInEveryWorkspace(string kind)
	{
		using TempProject project = new();
		var workspace = new DocumentWorkspace();
		string manifest = project.GetPath(kind == "packed" ? "song.hm" : "song.hm.json");
		if (kind != "unsaved")
			workspace.SaveAs(manifest, kind == "relative" ? JsonAssetPathMode.Relative : JsonAssetPathMode.Absolute);
		if (kind == "missing")
			File.Delete(manifest);
		string path = project.WriteWave("tone.wav", sample: 8192);
		var sample = SampleDocumentEditor.Import(workspace, path, mode: SampleImportMode.Link);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(path));
		Assert.That(sample.PendingAsset, Is.Null);
		workspace.SaveAs(manifest, kind == "relative" ? JsonAssetPathMode.Relative : JsonAssetPathMode.Absolute);
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset, Is.EqualTo(sample.Asset));
	}

	[TestCase(SampleImportMode.Copy)]
	[TestCase(SampleImportMode.Link)]
	public void FailedAudioDecodeDoesNotConsumeIdentityOrPublishObject(SampleImportMode mode)
	{
		using TempProject project = new();
		var workspace = new DocumentWorkspace();
		workspace.SaveAs(project.GetPath("song.hm.json"), JsonAssetPathMode.Absolute);
		string invalid = project.GetPath("bad.wav");
		File.WriteAllBytes(invalid, [1, 2, 3]);
		var document = workspace.Document;
		var next = document.NextUnallocatedObjectId;
		uint revision = document.DocumentRevision;
		uint audioRevision = document.AudioRevision;
		string before = SongDocumentJson.SerializeAuthoringSnapshot(document);
		Assert.Throws<NotSupportedException>(() => SampleDocumentEditor.Import(workspace, invalid, mode: mode));
		Assert.That(document.NextUnallocatedObjectId, Is.EqualTo(next));
		Assert.That(document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(document.AudioRevision, Is.EqualTo(audioRevision));
		Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(document), Is.EqualTo(before));
		Assert.That(workspace.IsModified, Is.False);
	}

	[Test]
	public void CopyAndLinkImportHaveDistinctPersistenceAndOneHistoryBoundary()
	{
		using TempProject project = new();
		var workspace = new DocumentWorkspace();
		string manifest = project.GetPath("song.hm.json");
		string path = project.WriteWave("tone.wav", sample: 8192);
		byte[] source = File.ReadAllBytes(path);
		workspace.SaveAs(manifest, JsonAssetPathMode.Absolute);
		byte[] before = File.ReadAllBytes(manifest);
		var root = workspace.Document.GetSectionRoot(SongTreeSection.Samples);
		var folder = SongTreeEditor.CreateFolder(workspace.Document, root, "Imported");
		workspace.RecordSongCheckpoint();
		var next = workspace.Document.NextUnallocatedObjectId;
		uint revision = workspace.Document.DocumentRevision;
		var link = SampleDocumentEditor.Import(workspace, path, destinationFolder: folder, mode: SampleImportMode.Link);
		Assert.That(link.Id, Is.EqualTo(next));
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision + 1));
		Assert.That(link.Asset!.IsLinked, Is.True);
		Assert.That(link.Asset.FullPath, Is.EqualTo(path));
		Assert.That(link.PendingAsset, Is.Null);
		Assert.That(link.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f).Within(1e-6f));
		var copy = SampleDocumentEditor.Import(workspace, path, destinationFolder: folder);
		Assert.That(copy.Asset, Is.Null);
		Assert.That(copy.PendingAsset, Is.Not.Null);
		Assert.That(copy.SourceChannelPositions, Is.EqualTo(link.SourceChannelPositions));
		Assert.That(folder.Children.OfType<SongTreeObject>().Select(node => node.ObjectId), Is.EqualTo(new[] { link.Id, copy.Id }));
		Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(before));
		Assert.That(Directory.Exists(manifest + ".pcm"), Is.False);
		Assert.That(workspace.RecordSongCheckpoint(), Is.True);
		Assert.That(workspace.TryUndoSong(), Is.True);
		Assert.That(workspace.Document.Objects.ContainsKey(link.Id), Is.False);
		Assert.That(workspace.Document.Objects.ContainsKey(copy.Id), Is.False);
		Assert.That(workspace.TryRedoSong(), Is.True);
		var restoredLink = (SampleDefinition)workspace.Document.Objects[link.Id];
		var restoredCopy = (SampleDefinition)workspace.Document.Objects[copy.Id];
		Assert.That(restoredLink.Asset!.IsLinked, Is.True);
		Assert.That(restoredCopy.PendingAsset, Is.Not.Null);
		workspace.Save();
		Assert.That(restoredLink.Asset.FullPath, Is.EqualTo(path));
		Assert.That(restoredCopy.Asset!.FullPath, Is.Not.EqualTo(path));
		Assert.That(File.ReadAllBytes(restoredCopy.Asset.FullPath), Is.EqualTo(source));
		Assert.That(File.ReadAllBytes(path), Is.EqualTo(source));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PickerContextRejectsChangedWorkspace(bool replace)
	{
		using TempProject project = new();
		var workspace = new DocumentWorkspace();
		workspace.SaveAs(project.GetPath("song.hm.json"), JsonAssetPathMode.Absolute);
		var context = SampleImportContext.Capture(workspace);
		context.RequireCurrent(workspace);
		if (replace)
			workspace.New();
		else
			workspace.SaveAs(project.GetPath("other.hm.json"), JsonAssetPathMode.Relative);
		Assert.Throws<InvalidOperationException>(() => context.RequireCurrent(workspace));
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task ImportedOwnedCopyKeepsExactFileWhenOnlyPathModeChanges(bool reopen)
	{
		using TempProject project = new();
		string manifest = project.GetPath("song.hm.json");
		string source = project.WriteWave("library", "tone.wav", sample: 8192);
		var workspace = new DocumentWorkspace();
		workspace.SaveAs(manifest, JsonAssetPathMode.Absolute);
		var sample = SampleDocumentEditor.Import(workspace, source, mode: SampleImportMode.Copy);
		workspace.RecordSongCheckpoint();
		workspace.Save();
		string owned = Path.Combine(manifest + ".pcm", "tone.wav");
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(owned));
		Assert.That(sample.PendingAsset, Is.Null);
		byte[] bytes = File.ReadAllBytes(owned);
		File.SetLastWriteTimeUtc(owned, DateTime.UtcNow.AddDays(-2));
		DateTime timestamp = File.GetLastWriteTimeUtc(owned);
		if (reopen)
			workspace.Open(manifest);
		int prompts = 0;
		foreach (var mode in new[] { JsonAssetPathMode.Relative, JsonAssetPathMode.Absolute, JsonAssetPathMode.Relative })
		{
			Assert.That(await workspace.SaveAsWithExternalCopyConfirmationAsync(manifest, mode, _ =>
			{
				prompts++;
				return Task.FromResult(true);
			}), Is.True);
			var current = (SampleDefinition)workspace.Document.Objects[sample.Id];
			Assert.That(current.Asset!.FullPath, Is.EqualTo(owned));
			Assert.That(current.PendingAsset, Is.Null);
			Assert.That(Directory.GetFiles(manifest + ".pcm"), Is.EqualTo(new[] { owned }));
			Assert.That(File.GetLastWriteTimeUtc(owned), Is.EqualTo(timestamp));
			Assert.That(File.ReadAllBytes(owned), Is.EqualTo(bytes));
			Assert.That(SongDocumentStorage.DetectJsonPathMode(manifest), Is.EqualTo(mode));
			workspace.Save();
		}
		Assert.That(prompts, Is.Zero);
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
	}

	private sealed class TempProject : IDisposable
	{
		private readonly string _root =
			System.IO.Path.Combine(
				System.IO.Path.GetTempPath(),
				$"heresy-sample-ui-{Guid.NewGuid():N}");

		public TempProject() => Directory.CreateDirectory(_root);

		public string GetPath(params string[] parts)
		{
			string path = _root;
			foreach (string part in parts)
				path = System.IO.Path.Combine(path, part);
			return path;
		}

		public string WriteWave(
			string fileName,
			short sample)
		{
			string path = GetPath(fileName);
			WriteWaveAt(path, sample);
			return path;
		}

		public string WriteWave(
			string directory,
			string fileName,
			short sample)
		{
			string path = GetPath(directory, fileName);
			WriteWaveAt(path, sample);
			return path;
		}

		public void WriteWaveAt(
			string path,
			short sample)
		{
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
			using FileStream file = File.Create(path);
			using BinaryWriter writer = new(file);
			writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(38);
			writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
			writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(8000);
			writer.Write(16000);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
			writer.Write(2);
			writer.Write(sample);
		}

		public void Dispose()
		{
			if (Directory.Exists(_root))
				Directory.Delete(_root, recursive: true);
		}
	}
}
