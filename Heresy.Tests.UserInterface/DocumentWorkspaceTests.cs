using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using AwesomeAssertions;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.ViewModels;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class DocumentWorkspaceTests
{
	[Test]
	public void NewWorkspaceStartsWithCleanUntitledDocument()
	{
		DocumentWorkspace workspace = new();

		workspace.FilePath.Should().BeNull();
		workspace.DisplayName.Should().Be("Untitled");
		workspace.IsModified.Should().BeFalse();
		workspace.Document.DocumentRevision.Should().Be(0);
	}

	[Test]
	public void AuthoredContentRatherThanRevisionMakesWorkspaceModifiedUntilSave()
	{
		DocumentWorkspace workspace = new();
		workspace.Document.MarkChanged(affectsAudio: false);
		workspace.IsModified.Should().BeFalse();
		workspace.Document.Add(new DataPatternDefinition(
			workspace.Document.AllocateObjectId(), "Changed"));

		workspace.IsModified.Should().BeTrue();

		string path = Path.Combine(
			Path.GetTempPath(),
			$"heresy-ui-{Guid.NewGuid():N}.hm.json");
		try
		{
			workspace.SaveAs(path);

			workspace.IsModified.Should().BeFalse();
			workspace.FilePath.Should().Be(Path.GetFullPath(path));
			File.Exists(path).Should().BeTrue();
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Test]
	public void OpenUsesSongDocumentJsonAndStartsAtCleanSaveBaseline()
	{
		string path = Path.Combine(
			Path.GetTempPath(),
			$"heresy-ui-{Guid.NewGuid():N}.hm.json");
		try
		{
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(new DataPatternDefinition(id, "Verse"));
			SongDocumentJson.Save(path, source);

			DocumentWorkspace workspace = new();
			workspace.Open(path);

			workspace.IsModified.Should().BeFalse();
			workspace.FilePath.Should().Be(Path.GetFullPath(path));
			workspace.Document.Objects[id].Name.Should().Be("Verse");
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Test]
	public void TreeProjectionUsesLiveObjectNameRatherThanStoredTreeLabel()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Live Name"));
		SongTreeObject node = new("Old Tree Label", id);
		document.Root.Children.Add(node);

		SongTreeItemViewModel item =
			SongTreeItemViewModel.Create(document, node);

		item.DisplayName.Should().Be("Live Name");
		item.IsMissingReference.Should().BeFalse();
		item.ObjectId.Should().Be(id);
	}

	[Test]
	public void TreeProjectionUsesTombstoneNameForDeletedObject()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Kick Pattern"));
		SongTreeObject node = new("Kick Pattern", id);
		document.Root.Children.Add(node);
		document.Remove(id);

		SongTreeItemViewModel item =
			SongTreeItemViewModel.Create(document, node);

		item.DisplayName.Should().Be("Kick Pattern");
		item.IsMissingReference.Should().BeTrue();
		item.Kind.Should().Be(SongObjectKind.Pattern);
	}

	[Test]
	public void TreeProjectionFallsBackToRawIdWhenNoObjectOrTombstoneExists()
	{
		SongDocument document = new();
		SongTreeObject node = new("Unknown", new ObjectId(3456));

		SongTreeItemViewModel item =
			SongTreeItemViewModel.Create(document, node);

		item.DisplayName.Should().Be("<3456>");
		item.IsMissingReference.Should().BeTrue();
		item.Kind.Should().Be(SongObjectKind.Unknown);
	}
	[Test]
	public void SaveUsesSemanticScriptReferencesForTombstonePruning()
	{
		string path = Path.Combine(
			Path.GetTempPath(),
			$"heresy-ui-script-refs-{Guid.NewGuid():N}.hm.json");

		try
		{
			DocumentWorkspace workspace = new();

			ObjectId commentOnlyId =
				workspace.Document.AllocateObjectId();
			workspace.Document.Add(
				new DataPatternDefinition(
					commentOnlyId,
					"Comment Only"));
			workspace.Document.Remove(commentOnlyId);

			ObjectId referencedId =
				workspace.Document.AllocateObjectId();
			workspace.Document.Add(
				new DataPatternDefinition(
					referencedId,
					"Referenced"));
			workspace.Document.Remove(referencedId);

			ObjectId scriptId =
				workspace.Document.AllocateObjectId();
			workspace.Document.Add(
				new ScriptPatternDefinition(
					scriptId,
					"Script")
				{
					Source =
						$"// _O({commentOnlyId.Value})\n"
						+ $"_O({referencedId.Value});",
				});

			workspace.SaveAs(path);

			workspace.Document.Tombstones
				.Should().ContainKey(referencedId);
			workspace.Document.Tombstones
				.Should().NotContainKey(commentOnlyId);
		}
		finally
		{
			if (File.Exists(path))
				File.Delete(path);
		}
	}
	[Test]
	public void AbsoluteJsonSaveModeIsRememberedForSubsequentSave()
	{
		string root = Path.Combine(
			Path.GetTempPath(),
			$"heresy-ui-mode-{Guid.NewGuid():N}");
		string assetPath = Path.Combine(root, "outside", "tone.wav");
		string jsonPath = Path.Combine(root, "song", "track.hm.json");
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(assetPath)!);
			Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
			File.WriteAllText(assetPath, "tone");

			DocumentWorkspace workspace = new();
			ObjectId id = workspace.Document.AllocateObjectId();
			workspace.Document.Add(
				new SampleDefinition(
					id,
					"Tone",
					ExternalAssetIntegrity.CreateReference(assetPath)));

			workspace.SaveAs(jsonPath, JsonAssetPathMode.Absolute);
			workspace.JsonPathMode.Should().Be(JsonAssetPathMode.Absolute);
			workspace.Document.MarkChanged(affectsAudio: false);
			workspace.Save();

			string json = File.ReadAllText(jsonPath);
			json.Should().Contain(Path.GetFullPath(assetPath).Replace("\\", "\\\\"));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	[Test]
	public void OpenInfersAbsoluteJsonSaveMode()
	{
		string root = Path.Combine(
			Path.GetTempPath(),
			$"heresy-ui-open-mode-{Guid.NewGuid():N}");
		string assetPath = Path.Combine(root, "outside", "tone.wav");
		string jsonPath = Path.Combine(root, "song", "track.hm.json");
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(assetPath)!);
			Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
			WritePcm16MonoWave(assetPath);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(
				new SampleDefinition(
					id,
					"Tone",
					ExternalAssetIntegrity.CreateReference(assetPath)));
			SongDocumentStorage.Save(jsonPath, source, JsonAssetPathMode.Absolute);

			DocumentWorkspace workspace = new();
			workspace.Open(jsonPath);

			workspace.JsonPathMode.Should().Be(JsonAssetPathMode.Absolute);
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}


	[TestCase(false)]
	[TestCase(true)]
	public void JsonPathModeRoundTripWithInternalAsset(bool sameManifest)
	{
		string root = Path.Combine(Path.GetTempPath(), $"heresy-ui-convert-{Guid.NewGuid():N}");
		string original = Path.Combine(root, "track.hm.json");
		string target = sameManifest ? original : Path.Combine(root, "new.hm.json");
		string assetPath = Path.Combine(root, "track.hm.json.pcm", "tone.wav");
		try
		{
			WritePcm16MonoWave(assetPath);
			byte[] bytes = File.ReadAllBytes(assetPath);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(new SampleDefinition(id, "Tone",
				ExternalAssetIntegrity.CreateReference(assetPath)));
			SongDocumentStorage.Save(original, source);
			Assert.That(ReadManifestPathMode(original), Is.EqualTo("relative"));
			DocumentWorkspace workspace = new();
			workspace.Open(original);

			workspace.SaveAs(original, JsonAssetPathMode.Absolute);
			Assert.That(ReadManifestPathMode(original), Is.EqualTo("absolute"));
			Assert.That(SongDocumentStorage.DetectJsonPathMode(original), Is.EqualTo(JsonAssetPathMode.Absolute));
			workspace.Open(original);
			workspace.Save();
			Assert.That(ReadManifestPathMode(original), Is.EqualTo("absolute"));
			Assert.That(SongDocumentStorage.DetectJsonPathMode(original), Is.EqualTo(JsonAssetPathMode.Absolute));

			workspace.SaveAs(target, JsonAssetPathMode.Relative);
			Assert.That(ReadManifestPathMode(target), Is.EqualTo("relative"));
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Relative));
			Assert.That(workspace.IsModified, Is.False);
			Assert.That(SongDocumentStorage.DetectJsonPathMode(target), Is.EqualTo(JsonAssetPathMode.Relative));
			workspace.Open(target);
			workspace.Save();
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Relative));
			Assert.That(SongDocumentStorage.DetectJsonPathMode(target), Is.EqualTo(JsonAssetPathMode.Relative));
			Assert.That(ReadManifestPathMode(target), Is.EqualTo("relative"));
			var sample = (SampleDefinition)workspace.Document.Objects[id];
			Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.Combine(target + ".pcm", "tone.wav")));
			Assert.That(File.ReadAllBytes(sample.Asset!.FullPath), Is.EqualTo(bytes));
			Assert.That(File.ReadAllBytes(assetPath), Is.EqualTo(bytes));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RelativeConversionRefusesExternalAssetWithoutPublishingAnything(bool sameManifest)
	{
		string root = Path.Combine(Path.GetTempPath(), $"heresy-ui-refuse-{Guid.NewGuid():N}");
		string original = Path.Combine(root, "song", "track.hm.json");
		string target = sameManifest ? original : Path.Combine(root, "song", "new.hm.json");
		string assetPath = Path.Combine(root, "library", "tone.wav");
		try
		{
			WritePcm16MonoWave(assetPath);
			byte[] bytes = File.ReadAllBytes(assetPath);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(new SampleDefinition(id, "External Tone",
				ExternalAssetIntegrity.CreateReference(assetPath)));
			SongDocumentStorage.Save(original, source, JsonAssetPathMode.Absolute);
			DocumentWorkspace workspace = new();
			workspace.Open(original);
			SongDocument document = workspace.Document;
			var sample = (SampleDefinition)document.Objects[id];
			var beforeAsset = sample.Asset;
			workspace.Document.Add(new DataPatternDefinition(document.AllocateObjectId(), "Unsaved"));
			workspace.RecordSongCheckpoint();
			byte[] originalBytes = File.ReadAllBytes(original);
			if (!sameManifest)
				File.WriteAllText(target, "existing destination");
			byte[] targetBytes = File.ReadAllBytes(target);

			var error = Assert.Throws<InvalidOperationException>(() =>
				workspace.SaveAs(target, JsonAssetPathMode.Relative));
			Assert.That(error!.Message, Does.Contain("External Tone"));
			Assert.That(workspace.Document, Is.SameAs(document));
			Assert.That(sample.Asset, Is.SameAs(beforeAsset));
			Assert.That(workspace.FilePath, Is.EqualTo(original));
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Absolute));
			Assert.That(workspace.IsModified, Is.True);
			Assert.That(workspace.CanUndoSong, Is.True);
			Assert.That(File.ReadAllBytes(original), Is.EqualTo(originalBytes));
			Assert.That(File.ReadAllBytes(target), Is.EqualTo(targetBytes));
			Assert.That(File.ReadAllBytes(assetPath), Is.EqualTo(bytes));
			Assert.That(Directory.Exists(target + ".pcm"), Is.False);
			workspace.Save();
			Assert.That(workspace.IsModified, Is.False);
			Assert.That(SongDocumentStorage.DetectJsonPathMode(original), Is.EqualTo(JsonAssetPathMode.Absolute));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SampleFreeJsonRemembersAbsolutePreferenceUntilExplicitConversion(bool hasOtherObject)
	{
		string path = Path.Combine(Path.GetTempPath(), $"heresy-ui-empty-mode-{Guid.NewGuid():N}.hm.json");
		try
		{
			DocumentWorkspace workspace = new();
			if (hasOtherObject)
				workspace.Document.Add(new DataPatternDefinition(workspace.Document.AllocateObjectId(), "Pattern"));
			workspace.SaveAs(path, JsonAssetPathMode.Absolute);
			Assert.That(ReadManifestPathMode(path), Is.EqualTo("absolute"));
			workspace.Open(path);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Absolute));
			workspace.Save();
			Assert.That(ReadManifestPathMode(path), Is.EqualTo("absolute"));
			workspace.Open(path);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Absolute));
			workspace.SaveAs(path, JsonAssetPathMode.Relative);
			Assert.That(ReadManifestPathMode(path), Is.EqualTo("relative"));
			workspace.Open(path);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Relative));
			Assert.That(workspace.IsModified, Is.False);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public async Task ExternalCopyRequiresConsentAndPreservesOriginals(bool sameManifest, bool consent)
	{
		string root = Path.Combine(Path.GetTempPath(), $"heresy-ui-copy-{Guid.NewGuid():N}");
		string original = Path.Combine(root, "song", "track.hm.json");
		string target = sameManifest ? original : Path.Combine(root, "new", "new.hm.json");
		string assetPath = Path.Combine(root, "library", "tone.wav");
		try
		{
			WritePcm16MonoWave(assetPath);
			byte[] bytes = File.ReadAllBytes(assetPath);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			ObjectId sharedId = source.AllocateObjectId();
			source.Add(new SampleDefinition(id, "Tone", ExternalAssetIntegrity.CreateReference(assetPath)));
			source.Add(new SampleDefinition(sharedId, "Shared", ExternalAssetIntegrity.CreateReference(assetPath)));
			SongDocumentStorage.Save(original, source, JsonAssetPathMode.Absolute);
			DocumentWorkspace workspace = new();
			workspace.Open(original);
			var sample = (SampleDefinition)workspace.Document.Objects[id];
			var beforeAsset = sample.Asset;
			var pcm = sample.PcmData;
			workspace.Document.Add(new DataPatternDefinition(workspace.Document.AllocateObjectId(), "Unsaved"));
			workspace.RecordSongCheckpoint();
			byte[] oldManifest = File.ReadAllBytes(original);
			string owned = target + ".pcm";
			Directory.CreateDirectory(owned);
			string collision = Path.Combine(owned, "tone.wav");
			File.WriteAllText(collision, "occupied");
			int prompts = 0;
			bool saved = await workspace.SaveAsWithExternalCopyConfirmationAsync(target,
				JsonAssetPathMode.Relative, count =>
				{
					prompts++;
					Assert.That(count, Is.EqualTo(2));
					Assert.That(sample.Asset, Is.SameAs(beforeAsset));
					Assert.That(File.ReadAllBytes(original), Is.EqualTo(oldManifest));
					Assert.That(Directory.GetFiles(owned), Has.Length.EqualTo(1));
					return Task.FromResult(consent);
				});
			Assert.That(prompts, Is.EqualTo(1));
			Assert.That(saved, Is.EqualTo(consent));
			Assert.That(File.ReadAllBytes(assetPath), Is.EqualTo(bytes));
			Assert.That(File.ReadAllText(collision), Is.EqualTo("occupied"));
			Assert.That(workspace.CanUndoSong, Is.True);
			Assert.That(sample.PcmData, Is.SameAs(pcm));
			if (consent)
			{
				string copied = Path.Combine(owned, "tone-2.wav");
				Assert.That(sample.Asset!.FullPath, Is.EqualTo(copied));
				Assert.That(((SampleDefinition)workspace.Document.Objects[sharedId]).Asset!.FullPath, Is.EqualTo(copied));
				Assert.That(File.ReadAllBytes(copied), Is.EqualTo(bytes));
				Assert.That(Directory.GetFiles(owned), Has.Length.EqualTo(2));
				Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Relative));
				Assert.That(workspace.IsModified, Is.False);
				workspace.Open(target);
				workspace.Save();
				Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Relative));
			}
			else
			{
				Assert.That(sample.Asset, Is.SameAs(beforeAsset));
				Assert.That(workspace.FilePath, Is.EqualTo(original));
				Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Absolute));
				Assert.That(workspace.IsModified, Is.True);
				Assert.That(File.ReadAllBytes(original), Is.EqualTo(oldManifest));
				Assert.That(File.Exists(target), Is.EqualTo(sameManifest));
				Assert.That(Directory.GetFiles(owned), Has.Length.EqualTo(1));
			}
			if (!sameManifest)
				Assert.That(File.ReadAllBytes(original), Is.EqualTo(oldManifest));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task ActualAbsolutePathsOverrideExplicitRelativePreference(bool recoveryOpen)
	{
		string root = Path.Combine(Path.GetTempPath(), $"heresy-ui-mode-conflict-{Guid.NewGuid():N}");
		string original = Path.Combine(root, "song", "track.hm.json");
		string assetPath = Path.Combine(root, "library", "tone.wav");
		try
		{
			WritePcm16MonoWave(assetPath);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(new SampleDefinition(id, "Tone", ExternalAssetIntegrity.CreateReference(assetPath)));
			SongDocumentStorage.Save(original, source, JsonAssetPathMode.Absolute);
			var json = JsonNode.Parse(File.ReadAllText(original))!.AsObject();
			Assert.That(json["assetPathMode"]!.GetValue<string>(), Is.EqualTo("absolute"));
			json["assetPathMode"] = "relative";
			File.WriteAllText(original, json.ToJsonString());
			DocumentWorkspace workspace = new();
			if (recoveryOpen)
				await workspace.OpenWithRecoveryAsync(original, _ => throw new InvalidOperationException("Unexpected recovery"));
			else
				workspace.Open(original);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Absolute));
			Assert.That(workspace.IsModified, Is.False);
			workspace.Save();
			Assert.That(SongDocumentStorage.DetectJsonPathMode(original), Is.EqualTo(JsonAssetPathMode.Absolute));
			Assert.That(ReadManifestPathMode(original), Is.EqualTo("absolute"));
			Assert.That(((SampleDefinition)workspace.Document.Objects[id]).Asset!.FullPath, Is.EqualTo(assetPath));
			var saved = JsonNode.Parse(File.ReadAllText(original))!.AsObject();
			Assert.That(saved["objects"]![id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["asset"]!["path"]!.GetValue<string>(),
				Is.EqualTo(assetPath));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	// This opposite-direction edit proves that explicit metadata is read,
	// rather than merely rewriting a value inferred solely from Sample paths.
	[Test]
	public void ExplicitAbsolutePreferenceWithRelativeAssetPathsIsHonored()
	{
		string root = Path.Combine(Path.GetTempPath(), $"heresy-ui-explicit-mode-{Guid.NewGuid():N}");
		string manifest = Path.Combine(root, "track.hm.json");
		string assetPath = Path.Combine(root, "tone.wav");
		try
		{
			WritePcm16MonoWave(assetPath);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(new SampleDefinition(id, "Tone", ExternalAssetIntegrity.CreateReference(assetPath)));
			SongDocumentStorage.Save(manifest, source, JsonAssetPathMode.Relative);
			var json = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
			Assert.That(json["assetPathMode"]!.GetValue<string>(), Is.EqualTo("relative"));
			json["assetPathMode"] = "absolute";
			File.WriteAllText(manifest, json.ToJsonString());
			DocumentWorkspace workspace = new();
			workspace.Open(manifest);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Absolute));
			workspace.Save();
			Assert.That(ReadManifestPathMode(manifest), Is.EqualTo("absolute"));
			var saved = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
			Assert.That(saved["objects"]![id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["asset"]!["path"]!.GetValue<string>(),
				Is.EqualTo(assetPath));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	[TestCase(false, JsonAssetPathMode.Relative)]
	[TestCase(true, JsonAssetPathMode.Relative)]
	[TestCase(true, JsonAssetPathMode.Absolute)]
	public void LegacyManifestWithoutModeUsesPathInference(bool hasSample, JsonAssetPathMode mode)
	{
		string root = Path.Combine(Path.GetTempPath(), $"heresy-ui-legacy-mode-{Guid.NewGuid():N}");
		string manifest = Path.Combine(root, "track.hm.json");
		try
		{
			SongDocument source = new();
			if (hasSample)
			{
				string assetPath = Path.Combine(root, "tone.wav");
				WritePcm16MonoWave(assetPath);
				source.Add(new SampleDefinition(source.AllocateObjectId(), "Tone", ExternalAssetIntegrity.CreateReference(assetPath)));
			}
			SongDocumentStorage.Save(manifest, source, mode);
			var json = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
			Assert.That(json.Remove("assetPathMode"), Is.True);
			File.WriteAllText(manifest, json.ToJsonString());
			DocumentWorkspace workspace = new();
			workspace.Open(manifest);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(mode));
			workspace.Save();
			Assert.That(ReadManifestPathMode(manifest),
				Is.EqualTo(mode == JsonAssetPathMode.Absolute ? "absolute" : "relative"));
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	private static string ReadManifestPathMode(string path)
		=> JsonNode.Parse(File.ReadAllText(path))!["assetPathMode"]!.GetValue<string>();

	[Test]
	public async Task RelativeSaveAsWithoutExternalReferencesDoesNotPrompt()
	{
		string path = Path.Combine(Path.GetTempPath(), $"heresy-ui-no-copy-{Guid.NewGuid():N}.hm.json");
		try
		{
			DocumentWorkspace workspace = new();
			Assert.That(await workspace.SaveAsWithExternalCopyConfirmationAsync(path,
				JsonAssetPathMode.Relative, _ => throw new InvalidOperationException("Unexpected confirmation")), Is.True);
			Assert.That(workspace.JsonPathMode, Is.EqualTo(JsonAssetPathMode.Relative));
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Test]
	public async Task RecoveredOpenIsDirtyAndCancelPreservesCurrentWorkspace()
	{
		string root = Path.Combine(Path.GetTempPath(),
			$"heresy-ui-recovery-{Guid.NewGuid():N}");
		string original = Path.Combine(root, "song", "pcm", "tone.wav");
		string replacement = Path.Combine(root, "elsewhere", "tone.wav");
		string song = Path.Combine(root, "song", "track.hm.json");
		try
		{
			WritePcm16MonoWave(original);
			SongDocument source = new();
			ObjectId id = source.AllocateObjectId();
			source.Add(new SampleDefinition(id, "Tone",
				ExternalAssetIntegrity.CreateReference(original)));
			SongDocumentStorage.Save(song, source);
			Directory.CreateDirectory(Path.GetDirectoryName(replacement)!);
			File.Move(original, replacement);

			DocumentWorkspace workspace = new();
			workspace.Document.Add(new DataPatternDefinition(
				workspace.Document.AllocateObjectId(), "Unsaved"));
			SongDocument before = workspace.Document;
			Assert.ThrowsAsync<OperationCanceledException>(async () =>
				await workspace.OpenWithRecoveryAsync(song,
					_ => Task.FromResult<string?>(null)));
			workspace.Document.Should().BeSameAs(before);
			workspace.FilePath.Should().BeNull();
			workspace.IsModified.Should().BeTrue();

			await workspace.OpenWithRecoveryAsync(song,
				_ => Task.FromResult<string?>(replacement));
			workspace.Document.Should().NotBeSameAs(before);
			workspace.FilePath.Should().Be(Path.GetFullPath(song));
			workspace.JsonPathMode.Should().Be(JsonAssetPathMode.Relative);
			workspace.IsModified.Should().BeTrue(
				"recovered bytes have not yet been persisted back to the song");
			((SampleDefinition)workspace.Document.Objects[id]).PendingAsset
				.Should().NotBeNull();
			File.Delete(replacement);
			workspace.Save();
			workspace.IsModified.Should().BeFalse();
			((SampleDefinition)SongDocumentStorage.Load(song).Objects[id]).PcmData
				.Should().NotBeNull();
		}
		finally
		{
			if (Directory.Exists(root))
				Directory.Delete(root, recursive: true);
		}
	}

	private static void WritePcm16MonoWave(string path)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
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
		writer.Write((short)0);
	}

}
