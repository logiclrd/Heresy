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
		accept.Content.Should().Be("Check & Accept Updated File");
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

	[Test]
	public void RelativeRelinkOutsideSubtreeRefusesWithoutChangingReference()
	{
		using TempProject project = new();
		string first = project.WriteWave("song", "tone.wav", sample: 8192);
		string second = project.WriteWave("replacement.wav", sample: 16384);
		DocumentWorkspace workspace = new();
		var sample = SampleDefinition.CreateLinked(workspace.Document.AllocateObjectId(), "Tone", first);
		workspace.Document.Add(sample);
		workspace.SaveAs(project.GetPath("song", "song.hm.json"), JsonAssetPathMode.Relative);
		var asset = sample.Asset;
		var pcm = sample.PcmData;
		Assert.Throws<InvalidOperationException>(() => SampleDocumentEditor.Relink(workspace, sample, second));
		Assert.That(sample.Asset, Is.SameAs(asset));
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(workspace.IsModified, Is.False);
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task HistoricalLinkWithDifferentAudioBecomesOwnedAfterIncompatibleSaveAs(bool packed)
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
				Assert.That(count, Is.EqualTo(1));
				return Task.FromResult(true);
			}), Is.True);
		Assert.That(prompts, Is.EqualTo(packed ? 0 : 1));
		File.Delete(first);
		File.Delete(second);
		byte[] saved = File.ReadAllBytes(target);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset, Is.Null);
		Assert.That(restored.PendingAsset, Is.Not.Null);
		Assert.That(restored.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f).Within(1e-6f));
		Assert.That(workspace.IsModified, Is.True);
		Assert.That(File.ReadAllBytes(target), Is.EqualTo(saved));
		workspace.Save();
		Assert.That(restored.Asset!.IsLinked, Is.False);
		Assert.That(workspace.TryRedoSong(), Is.True);
		restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset?.IsLinked ?? false, Is.False);
		Assert.That(restored.PcmData!.GetSample(0, 0), Is.EqualTo(-0.5f).Within(1e-6f));
		workspace.Save();
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(target).Objects[sample.Id]).Asset!.IsLinked, Is.False);
		Assert.That(File.Exists(first), Is.False);
		Assert.That(File.Exists(second), Is.False);
	}

	[TestCase(true)]
	[TestCase(false)]
	public void DeletedHistoricalLinkRestoresOwnedBytesInCurrentStorage(bool packed)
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
		Assert.That(restored.Asset, Is.Null);
		Assert.That(restored.PendingAsset, Is.Not.Null);
		Assert.That(restored.PcmData, Is.SameAs(sample.PcmData));
		workspace.Save();
		Assert.That(restored.Asset!.IsLinked, Is.False);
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
	public async Task MoveHistoryFromIncompatibleLinkDoesNotNeedOriginalOrRetireCopy(bool packed)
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
		workspace.RecordSongCheckpoint();
		string target = project.GetPath("target", packed ? "song.hm" : "song.hm.json");
		Assert.That(await workspace.SaveAsWithExternalCopyConfirmationAsync(target,
			JsonAssetPathMode.Relative, _ => Task.FromResult(true)), Is.True);
		string materialized = sample.Asset!.FullPath;
		byte[] oldManifest = File.ReadAllBytes(original);
		File.Delete(source);
		Assert.That(workspace.TryUndoSong(), Is.True);
		var restored = (SampleDefinition)workspace.Document.Objects[sample.Id];
		Assert.That(restored.Asset!.IsLinked, Is.False);
		Assert.That(workspace.IsModified, Is.False);
		Assert.That(File.Exists(source), Is.False);
		Assert.That(File.Exists(moved), Is.True);
		if (!packed)
			Assert.That(File.Exists(materialized), Is.True);
		Assert.That(File.ReadAllBytes(original), Is.EqualTo(oldManifest));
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
