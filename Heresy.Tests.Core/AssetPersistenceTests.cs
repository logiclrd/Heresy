using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class AssetPersistenceTests
{

	[Test]
	public void UnpackedPendingSaveUsesPerSongDirectoryAndReloadsExactAudio()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(project.Path("source", "tone.wav"), 8000, [8192]);
		byte[] bytes = File.ReadAllBytes(original);
		var document = new SongDocument();
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", "tone.wav", bytes);
		document.Add(sample);
		var pcm = sample.PcmData;
		var encoding = sample.PendingAsset;
		string path = project.Path("new", "nested", "song.hm.json");
		SongDocumentStorage.Save(path, document);
		string asset = Path.Combine(path + ".pcm", "tone.wav");
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(asset));
		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(sample.RetainedEncoding, Is.SameAs(encoding));
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(File.ReadAllBytes(asset), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(original), Is.EqualTo(bytes));
		var loaded = (SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id];
		Assert.That(loaded.PcmData!.HasSameAudio(pcm), Is.True);
		Assert.That(loaded.Asset!.Sha256, Is.EqualTo(encoding!.Sha256));
		SongDocumentStorage.Save(path, document, sourceManifestPath: path);
		Assert.That(Directory.GetFiles(path + ".pcm"), Is.EqualTo(new[] { asset }));
	}

	[Test]
	public void UnpackedLegacyMigrationAndSaveAsPreserveOldManifestsAndFiles()
	{
		using TempProject project = new();
		string old = WritePcm16MonoWave(project.Path("songs", "pcm", "bells", "tone.wav"), 8000, [8192]);
		string first = project.Path("songs", "first.hm.json");
		var document = DocumentWithSample(old, out ObjectId id);
		SongDocumentStorage.Save(first, document);
		document = SongDocumentStorage.Load(first);
		SongDocumentStorage.Save(first, document, sourceManifestPath: first);
		string migrated = Path.Combine(first + ".pcm", "bells", "tone.wav");
		Assert.That(File.ReadAllBytes(migrated), Is.EqualTo(File.ReadAllBytes(old)));
		string second = project.Path("new", "second.hm.json");
		SongDocumentStorage.Save(second, document, sourceManifestPath: first);
		string copied = Path.Combine(second + ".pcm", "bells", "tone.wav");
		Assert.That(File.ReadAllBytes(copied), Is.EqualTo(File.ReadAllBytes(migrated)));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(first).Objects[id]).Asset!.FullPath,
			Is.EqualTo(migrated));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(second).Objects[id]).Asset!.FullPath,
			Is.EqualTo(copied));
		Assert.That(File.Exists(old), Is.True);
	}

	[Test]
	public void UnpackedFailureBeforeManifestCommitKeepsPriorManifestAndPendingState()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(project.Path("source", "tone.wav"), 8000, [8192]);
		var document = new SongDocument();
		string path = project.Path("song.hm.json");
		SongDocumentStorage.Save(path, document);
		byte[] priorManifest = File.ReadAllBytes(path);
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", "tone.wav",
			File.ReadAllBytes(original));
		document.Add(sample);
		var pending = sample.PendingAsset;
		uint revision = document.DocumentRevision;
		Assert.Throws<IOException>(() => UnpackedSongSave.Execute(path, document, JsonAssetPathMode.Relative,
			null, path, beforeManifestCommitForTesting: () =>
			{
				Assert.That(File.ReadAllBytes(path), Is.EqualTo(priorManifest));
				Assert.That(File.Exists(Path.Combine(path + ".pcm", "tone.wav")), Is.True);
				Assert.That(sample.Asset, Is.Null);
				Assert.That(sample.PendingAsset, Is.SameAs(pending));
				throw new IOException("injected commit failure");
			}));
		Assert.That(File.ReadAllBytes(path), Is.EqualTo(priorManifest));
		Assert.That(SongDocumentStorage.Load(path).Objects.ContainsKey(sample.Id), Is.False);
		Assert.That(sample.Asset, Is.Null);
		Assert.That(sample.PendingAsset, Is.SameAs(pending));
		Assert.That(document.DocumentRevision, Is.EqualTo(revision));
	}

	[Test]
	public void UnpackedPreflightFailureDoesNotCreatePendingDestinations()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(project.Path("outside", "tone.wav"), 8000, [8192]);
		var document = DocumentWithSample(original, out ObjectId id);
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", "tone.wav",
			File.ReadAllBytes(original));
		document.Add(sample);
		string path = project.Path("missing", "song.hm.json");
		Assert.Throws<InvalidOperationException>(() => SongDocumentStorage.Save(path, document));
		Assert.That(Directory.Exists(Path.GetDirectoryName(path)), Is.False);
		Assert.That(sample.Asset, Is.Null);
		Assert.That(sample.PendingAsset, Is.Not.Null);
		Assert.That(((SampleDefinition)document.Objects[id]).Asset!.FullPath, Is.EqualTo(original));
	}

	[Test]
	public void UnpackedCommitRefusesManifestChangedAfterStaging()
	{
		using TempProject project = new();
		string path = project.Path("song.hm.json");
		var document = new SongDocument();
		SongDocumentStorage.Save(path, document);
		string other = "externally replaced manifest";
		Assert.Throws<IOException>(() => UnpackedSongSave.Execute(path, document, JsonAssetPathMode.Relative,
			null, path, beforeManifestCommitForTesting: () => File.WriteAllText(path, other)));
		Assert.That(File.ReadAllText(path), Is.EqualTo(other));
	}

	[Test]
	public async Task MissingJsonSampleCanBeLocatedAndBecomesSongOwnedPendingAsset()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(
			project.Path("songs", "pcm", "tone.wav"), 8000, [12000]);
		string jsonPath = project.Path("songs", "track.hm.json");
		SongDocument source = DocumentWithSample(original, out ObjectId id);
		SongDocumentStorage.Save(jsonPath, source);
		string relocated = project.Path("recovery", "renamed.wav");
		Directory.CreateDirectory(Path.GetDirectoryName(relocated)!);
		File.Move(original, relocated);
		int requests = 0;

		SongDocument loaded = await SongDocumentStorage.LoadWithRecoveryAsync(
			jsonPath,
			request =>
			{
				requests++;
				Assert.That(request.SampleId, Is.EqualTo(id));
				Assert.That(request.OriginalFullPath, Is.EqualTo(Path.GetFullPath(original)));
				Assert.That(request.ExpectedSha256, Is.Not.Empty);
				return Task.FromResult<string?>(relocated);
			});

		SampleDefinition sample = (SampleDefinition)loaded.Objects[id];
		Assert.That(requests, Is.EqualTo(1));
		Assert.That(sample.PcmData!.GetSample(0, 0), Is.EqualTo(12000 / 32768.0f).Within(1e-6));
		Assert.That(sample.Asset, Is.Null);
		Assert.That(sample.PendingAsset, Is.Not.Null);
		File.Delete(relocated);
		string packagePath = project.Path("songs", "restored.hm");
		SongDocumentStorage.Save(packagePath, loaded);
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(packagePath).Objects[id]).PcmData,
			Is.Not.Null, "Recovered encoding must survive disappearance of the replacement file.");
	}

	[Test]
	public async Task RecoveryRejectsDifferentContentAndRetriesWithoutChangingManifestIdentity()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(
			project.Path("songs", "pcm", "tone.wav"), 8000, [8192]);
		string jsonPath = project.Path("songs", "track.hm.json");
		SongDocument source = DocumentWithSample(original, out ObjectId id);
		SongDocumentStorage.Save(jsonPath, source);
		string correct = project.Path("elsewhere", "correct.wav");
		string wrong = WritePcm16MonoWave(
			project.Path("elsewhere", "wrong.wav"), 8000, [-8192]);
		File.Move(original, correct);
		int prompts = 0;

		SongDocument loaded = await SongDocumentStorage.LoadWithRecoveryAsync(
			jsonPath,
			request =>
			{
				prompts++;
				if (prompts == 2)
					Assert.That(request.FailureMessage, Does.Contain("SHA-256"));
				return Task.FromResult<string?>(prompts == 1 ? wrong : correct);
			});

		Assert.That(prompts, Is.EqualTo(2));
		Assert.That(((SampleDefinition)loaded.Objects[id]).PcmData!.GetSample(0, 0),
			Is.GreaterThan(0));
	}

	[Test]
	public void CancelingSampleRecoveryAbortsTheEntireLoad()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(
			project.Path("songs", "pcm", "tone.wav"), 8000, [0]);
		string jsonPath = project.Path("songs", "track.hm.json");
		SongDocumentStorage.Save(jsonPath, DocumentWithSample(original, out _));
		File.Delete(original);

		Assert.ThrowsAsync<OperationCanceledException>(async () =>
			await SongDocumentStorage.LoadWithRecoveryAsync(
				jsonPath,
				_ => Task.FromResult<string?>(null)));
	}

	[Test]
	public async Task PackageMissingEntryCanRecoverWithoutWeakeningDefaultValidation()
	{
		using TempProject project = new();
		string sourcePath = WritePcm16MonoWave(
			project.Path("samples", "tone.wav"), 8000, [7000]);
		string package = project.Path("song", "song.hm");
		SongDocumentStorage.Save(package, DocumentWithSample(sourcePath, out ObjectId id));
		string manifest;
		using (ZipArchive originalZip = ZipFile.OpenRead(package))
			manifest = ReadEntry(originalZip, "song.hm.json");
		File.Delete(package);
		using (FileStream file = File.Create(package))
		using (ZipArchive archive = new(file, ZipArchiveMode.Create))
			WriteEntry(archive, "song.hm.json", manifest);

		Assert.That(() => SongDocumentStorage.Load(package),
			Throws.TypeOf<InvalidDataException>()
				.With.Message.Contains("missing archive entry"));

		SongDocument recovered = await SongDocumentStorage.LoadWithRecoveryAsync(
			package,
			request =>
			{
				Assert.That(request.SampleId, Is.EqualTo(id));
				Assert.That(request.OriginalFullPath, Does.Contain("song.hm"));
				return Task.FromResult<string?>(sourcePath);
			});
		Assert.That(((SampleDefinition)recovered.Objects[id]).PendingAsset, Is.Not.Null);
	}


	[Test]
	public async Task RecoveryCanResolveMultipleDistinctMissingAssetsBeforePublishing()
	{
		using TempProject project = new();
		string first = WritePcm16MonoWave(
			project.Path("song", "pcm", "first.wav"), 8000, [1000]);
		string second = WritePcm16MonoWave(
			project.Path("song", "pcm", "second.wav"), 8000, [2000]);
		SongDocument source = DocumentWithSample(first, out ObjectId firstId);
		ObjectId secondId = source.AllocateObjectId();
		source.Add(new SampleDefinition(secondId, "Second",
			ExternalAssetIntegrity.CreateReference(second)));
		string path = project.Path("song", "track.hm.json");
		SongDocumentStorage.Save(path, source);
		string relocatedFirst = project.Path("relocated", "first.wav");
		string relocatedSecond = project.Path("relocated", "second.wav");
		Directory.CreateDirectory(Path.GetDirectoryName(relocatedFirst)!);
		File.Move(first, relocatedFirst);
		File.Move(second, relocatedSecond);
		int attempts = 0;

		SongDocument loaded = await SongDocumentStorage.LoadWithRecoveryAsync(
			path,
			request =>
			{
				attempts++;
				return Task.FromResult<string?>(
					request.SampleId == firstId ? relocatedFirst : relocatedSecond);
			});

		Assert.That(attempts, Is.EqualTo(2));
		Assert.That(((SampleDefinition)loaded.Objects[firstId]).PendingAsset, Is.Not.Null);
		Assert.That(((SampleDefinition)loaded.Objects[secondId]).PendingAsset, Is.Not.Null);
	}

	[Test]
	public void InvalidArchiveManifestCannotBeBypassedByRecoveryCallback()
	{
		using TempProject project = new();
		string package = project.Path("song.hm");
		using (FileStream file = File.Create(package))
		using (ZipArchive archive = new(file, ZipArchiveMode.Create))
			WriteEntry(archive, "song.hm.json", MinimalManifest("../outside.wav"));
		int attempted = 0;

		Assert.ThrowsAsync<InvalidDataException>(async () =>
			await SongDocumentStorage.LoadWithRecoveryAsync(
				package,
				_ =>
				{
					attempted++;
					return Task.FromResult<string?>("irrelevant.wav");
				}));
		Assert.That(attempted, Is.Zero);
	}

	[Test]
	public void PackageLoadHydratesDecodedPcmAndRetainsOriginalEncoding()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("source", "tone.wav"),
				sampleRate: 8000,
				samples: [-32768, 16384]);
		string packagePath = project.Path("song", "test.hm");
		Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
		SongDocument document = DocumentWithSample(assetPath, out ObjectId sampleId);
		SongDocumentStorage.Save(packagePath, document);

		SongDocument loaded = SongDocumentStorage.Load(packagePath);
		SampleDefinition sample = (SampleDefinition)loaded.Objects[sampleId];
		File.Delete(packagePath);

		Assert.That(sample.PcmData, Is.Not.Null);
		Assert.That(sample.PcmData!.SampleRate, Is.EqualTo(8000));
		Assert.That(sample.PcmData.ChannelCount, Is.EqualTo(1));
		Assert.That(sample.PcmData.FrameCount, Is.EqualTo(2));
		Assert.That(sample.PcmData.GetSample(0, 0), Is.EqualTo(-1.0f).Within(1e-6));
		Assert.That(sample.PcmData.GetSample(1, 0), Is.EqualTo(0.5f).Within(1e-6));
		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(sample.Asset, Is.Not.Null);
		Assert.That(sample.RetainedEncoding, Is.Not.Null);
		Assert.That(sample.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(File.ReadAllBytes(assetPath)));
	}

	[Test]
	public void ImportedEncodedPayloadSurvivesSourceDeletionUntilPackageSave()
	{
		using TempProject project = new();
		string sourcePath =
			WritePcm16MonoWave(
				project.Path("imports", "tone.wav"),
				sampleRate: 8000,
				samples: [8192]);
		byte[] originalBytes = File.ReadAllBytes(sourcePath);
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		SampleDefinition sample =
			SampleDefinition.CreateImported(
				id,
				"Tone",
				Path.GetFileName(sourcePath),
				originalBytes);
		document.Add(sample);
		File.Delete(sourcePath);
		string packagePath = project.Path("song", "test.hm");
		Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);

		SongDocumentStorage.Save(packagePath, document);

		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(sample.Asset, Is.Not.Null);
		Assert.That(
			sample.Asset!.FullPath,
			Is.EqualTo(
				HeresyModulePath.MakeSyntheticPath(
					packagePath,
					"test.hm.json.pcm/tone.wav")));
		using ZipArchive zip = ZipFile.OpenRead(packagePath);
		JsonObject manifest =
			JsonNode.Parse(
				ReadEntry(zip, "test.hm.json"))!
				.AsObject();
		Assert.That(
			manifest["objects"]![id.Value.ToString()]!["asset"]!["sha256"]!
				.GetValue<string>(),
			Is.EqualTo(sample.Asset.Sha256));
		Assert.That(manifest["objects"]![id.Value.ToString()]!
			.AsObject().ContainsKey("referenceFrequencyHz"), Is.False,
			"Packages must not emit dead sample tuning metadata.");
		using Stream stream = zip.GetEntry("test.hm.json.pcm/tone.wav")!.Open();
		using MemoryStream copy = new();
		stream.CopyTo(copy);
		Assert.That(copy.ToArray(), Is.EqualTo(originalBytes));
	}

	[Test]
	public void SaveRejectsChangedPersistedEncodingRatherThanSilentlyUsingIt()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("assets", "tone.wav"),
				sampleRate: 8000,
				samples: [0]);
		string jsonPath = project.Path("song", "test.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
		SongDocument document = DocumentWithSample(assetPath, out _);
		SongDocumentStorage.Save(
			jsonPath,
			document,
			JsonAssetPathMode.Absolute);
		SongDocument loaded = SongDocumentStorage.Load(jsonPath);
		File.WriteAllBytes(assetPath, [1, 2, 3, 4]);

		Assert.That(
			() => SongDocumentStorage.Save(
				jsonPath,
				loaded,
				JsonAssetPathMode.Absolute),
			Throws.TypeOf<InvalidOperationException>()
				.With.Message.Contains("changed"));
	}

	[Test]
	public void BareJsonSaveStoresRelativePathWhileDocumentKeepsFullPath()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("songs", "assets", "kick.wav"),
				sampleRate: 8000,
				samples: [0]);
		string jsonPath = project.Path("songs", "track.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);

		SongDocument document = DocumentWithSample(assetPath, out ObjectId sampleId);

		SongDocumentStorage.Save(jsonPath, document);

		SampleDefinition sample = (SampleDefinition)document.Objects[sampleId];
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.GetFullPath(assetPath)));

		JsonObject json = JsonNode.Parse(File.ReadAllText(jsonPath))!.AsObject();
		Assert.That(
			json["objects"]![sampleId.Value.ToString()]!["asset"]!["path"]!.GetValue<string>(),
			Is.EqualTo("assets/kick.wav"));
	}

	[Test]
	public void BareJsonLoadResolvesAssetToAbsolutePath()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("songs", "assets", "kick.wav"),
				sampleRate: 8000,
				samples: [0]);
		string jsonPath = project.Path("songs", "track.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);

		SongDocument source = DocumentWithSample(assetPath, out ObjectId sampleId);
		SongDocumentStorage.Save(jsonPath, source);

		SongDocument loaded = SongDocumentStorage.Load(jsonPath);

		SampleDefinition sample = (SampleDefinition)loaded.Objects[sampleId];
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.GetFullPath(assetPath)));
	}

	[Test]
	public void BareJsonRelativeSaveRejectsAssetOutsideJsonSubtree()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("library", "snare.wav"),
				sampleRate: 8000,
				samples: [4096]);
		string jsonPath = project.Path("songs", "track.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
		SongDocument document = DocumentWithSample(assetPath, out _);

		TestDelegate save = () =>
			SongDocumentStorage.Save(
				jsonPath,
				document,
				JsonAssetPathMode.Relative);

		Assert.That(save, Throws.TypeOf<InvalidOperationException>()
			.With.Message.Contains("Sample")
			.And.Message.Contains(Path.GetFullPath(assetPath))
			.And.Message.Contains("absolute"));
		Assert.That(File.Exists(jsonPath), Is.False);
	}

	[Test]
	public void BareJsonAbsoluteSaveAlwaysStoresOsConventionalFullPath()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("songs", "assets", "kick.wav"),
				sampleRate: 8000,
				samples: [0]);
		string jsonPath = project.Path("songs", "track.hm.json");
		SongDocument document = DocumentWithSample(assetPath, out ObjectId sampleId);

		SongDocumentStorage.Save(
			jsonPath,
			document,
			JsonAssetPathMode.Absolute);

		JsonObject json = JsonNode.Parse(File.ReadAllText(jsonPath))!.AsObject();
		Assert.That(
			json["objects"]![sampleId.Value.ToString()]!["asset"]!["path"]!.GetValue<string>(),
			Is.EqualTo(Path.GetFullPath(assetPath)));
	}

	[Test]
	public void AbsoluteBareJsonSaveAtDifferentLocationDoesNotRetargetExternalAsset()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("library", "snare.wav"),
				sampleRate: 8000,
				samples: [4096]);
		string first = project.Path("one", "track.hm.json");
		string second = project.Path("two", "track.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(first)!);
		Directory.CreateDirectory(Path.GetDirectoryName(second)!);
		SongDocument document = DocumentWithSample(assetPath, out ObjectId sampleId);

		SongDocumentStorage.Save(first, document, JsonAssetPathMode.Absolute);
		SongDocumentStorage.Save(second, document, JsonAssetPathMode.Absolute);

		SampleDefinition sample = (SampleDefinition)document.Objects[sampleId];
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.GetFullPath(assetPath)));
		JsonObject json = JsonNode.Parse(File.ReadAllText(second))!.AsObject();
		Assert.That(
			json["objects"]![sampleId.Value.ToString()]!["asset"]!["path"]!.GetValue<string>(),
			Is.EqualTo(Path.GetFullPath(assetPath)));
	}

	[Test]
	public void BareJsonLoadResolvesAbsoluteAssetPath()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("library", "snare.wav"),
				sampleRate: 8000,
				samples: [4096]);
		string jsonPath = project.Path("songs", "track.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
		SongDocument source = DocumentWithSample(assetPath, out ObjectId sampleId);
		SongDocumentStorage.Save(jsonPath, source, JsonAssetPathMode.Absolute);

		SongDocument loaded = SongDocumentStorage.Load(jsonPath);

		Assert.That(
			((SampleDefinition)loaded.Objects[sampleId]).Asset!.FullPath,
			Is.EqualTo(Path.GetFullPath(assetPath)));
	}

	[Test]
	public void BareJsonLoadFailsWhenAssetCannotBeResolved()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("songs", "assets", "kick.wav"),
				sampleRate: 8000,
				samples: [0]);
		string jsonPath = project.Path("songs", "track.hm.json");
		SongDocument source = DocumentWithSample(assetPath, out _);
		SongDocumentStorage.Save(jsonPath, source);
		File.Delete(assetPath);

		Assert.That(
			() => SongDocumentStorage.Load(jsonPath),
			Throws.TypeOf<FileNotFoundException>()
				.With.Message.Contains("kick.wav"));
	}

	[Test]
	public void BareJsonLoadRejectsForeignAbsolutePathConvention()
	{
		using TempProject project = new();
		string jsonPath = project.Path("track.hm.json");
		string foreignPath = OperatingSystem.IsWindows()
			? "/home/bob/samples/hihat.wav"
			: @"C:\samples\hihat.wav";
		File.WriteAllText(jsonPath, MinimalManifest(foreignPath));

		Assert.That(
			() => SongDocumentStorage.Load(jsonPath),
			Throws.TypeOf<InvalidDataException>()
				.With.Message.Contains("host"));
	}

	[Test]
	public void BareJsonLoadRejectsRelativePathThatEscapesContainer()
	{
		using TempProject project = new();
		string outside = project.Write("outside.wav", "outside");
		string jsonPath = project.Path("songs", "track.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
		File.WriteAllText(jsonPath, MinimalManifest("../outside.wav"));

		Assert.That(
			() => SongDocumentStorage.Load(jsonPath),
			Throws.TypeOf<InvalidDataException>());
	}

	[Test]
	public void PackageSaveBundlesExternalAssetAndRetargetsDocumentToSyntheticPath()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("elsewhere", "hihat.wav"),
				sampleRate: 8000,
				samples: [8192]);
		string packagePath = project.Path("songs", "test.hm");
		Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
		SongDocument document = DocumentWithSample(assetPath, out ObjectId sampleId);

		SongDocumentStorage.Save(packagePath, document);

		using ZipArchive zip = ZipFile.OpenRead(packagePath);
		Assert.That(zip.GetEntry("test.hm.json"), Is.Not.Null);
		Assert.That(zip.GetEntry("test.hm.json.pcm/hihat.wav"), Is.Not.Null);

		string manifest = ReadEntry(zip, "test.hm.json");
		JsonObject json = JsonNode.Parse(manifest)!.AsObject();
		Assert.That(
			json["objects"]![sampleId.Value.ToString()]!["asset"]!["path"]!.GetValue<string>(),
			Is.EqualTo("test.hm.json.pcm/hihat.wav"));

		SampleDefinition sample = (SampleDefinition)document.Objects[sampleId];
		Assert.That(
			sample.Asset!.FullPath,
			Is.EqualTo(HeresyModulePath.MakeSyntheticPath(packagePath, "test.hm.json.pcm/hihat.wav")));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PackingKnownUnpackedSourceUsesPcmHierarchyAndPreservesOriginal(bool legacy)
	{
		using TempProject project = new();
		string manifest = project.Path("songs", "song.hm.json");
		string root = legacy ? project.Path("songs", "pcm") : manifest + ".pcm";
		string asset = WritePcm16MonoWave(Path.Combine(root, "bells", "tone.wav"), 8000, [8192]);
		byte[] encoded = File.ReadAllBytes(asset);
		var document = DocumentWithSample(asset, out ObjectId id);
		SongDocumentStorage.Save(manifest, document);
		document = SongDocumentStorage.Load(manifest);
		byte[] saved = File.ReadAllBytes(manifest);
		string package = project.Path("elsewhere", "packed.hm");
		SongDocumentStorage.Save(package, document, sourceManifestPath: manifest);
		using (ZipArchive zip = ZipFile.OpenRead(package))
		{
			var entry = zip.GetEntry("packed.hm.json.pcm/bells/tone.wav");
			Assert.That(entry, Is.Not.Null);
			using Stream input = entry!.Open();
			using MemoryStream output = new();
			input.CopyTo(output);
			Assert.That(output.ToArray(), Is.EqualTo(encoded));
			Assert.That(zip.Entries.Count, Is.EqualTo(2));
		}
		Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(saved));
		Assert.That(File.ReadAllBytes(asset), Is.EqualTo(encoded));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[id]).Asset!.FullPath,
			Is.EqualTo(asset));
		var loaded = SongDocumentStorage.Load(package);
		string unpacked = project.Path("roundtrip", "again.hm.json");
		SongDocumentStorage.Save(unpacked, loaded);
		Assert.That(File.ReadAllBytes(Path.Combine(unpacked + ".pcm", "bells", "tone.wav")),
			Is.EqualTo(encoded));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(unpacked).Objects[id]).PcmData!
			.GetSample(0, 0), Is.EqualTo(0.25f).Within(1e-6));
	}

	[Test]
	public void PackingKnownSourcePreservesExternalHierarchyAndDistinctCollisionPayloads()
	{
		using TempProject project = new();
		string manifest = project.Path("songs", "song.hm.json");
		string owned = WritePcm16MonoWave(Path.Combine(manifest + ".pcm", "tone.wav"), 8000, [8192]);
		string external = WritePcm16MonoWave(project.Path("songs", "assets", "tone.wav"), 8000, [-8192]);
		string legacy = WritePcm16MonoWave(project.Path("songs", "pcm", "tone.wav"), 8000, [4096]);
		var document = DocumentWithSample(owned, out ObjectId first);
		ObjectId second = document.AllocateObjectId();
		ObjectId third = document.AllocateObjectId();
		ObjectId shared = document.AllocateObjectId();
		document.Add(new SampleDefinition(second, "External", ExternalAssetIntegrity.CreateReference(external)));
		document.Add(new SampleDefinition(third, "Legacy", ExternalAssetIntegrity.CreateReference(legacy)));
		document.Add(new SampleDefinition(shared, "Shared", ExternalAssetIntegrity.CreateReference(owned)));
		string package = project.Path("songs", "packed.hm");
		SongDocumentStorage.Save(package, document, sourceManifestPath: manifest);
		using (ZipArchive zip = ZipFile.OpenRead(package))
		{
			Assert.That(zip.Entries.Select(entry => entry.FullName), Is.EquivalentTo(new[]
			{
				"packed.hm.json", "packed.hm.json.pcm/tone.wav", "assets/tone.wav", "packed.hm.json.pcm/tone-2.wav",
			}));
		}
		var restored = SongDocumentStorage.Load(package);
		SampleDefinition Get(ObjectId id) => (SampleDefinition)restored.Objects[id];
		Assert.That(Get(first).Asset, Is.EqualTo(Get(shared).Asset));
		Assert.That(Get(first).PcmData!.GetSample(0, 0), Is.EqualTo(0.25f));
		Assert.That(Get(second).PcmData!.GetSample(0, 0), Is.EqualTo(-0.25f));
		Assert.That(Get(third).PcmData!.GetSample(0, 0), Is.EqualTo(0.125f));
		Assert.That(File.Exists(owned) && File.Exists(external) && File.Exists(legacy), Is.True);
	}

	[Test]
	public void UnpackedTombstonePruningOccursOnlyAfterManifestCommit()
	{
		using TempProject project = new();
		var document = new SongDocument();
		string path = project.Path("song.hm.json");
		var id = document.AllocateObjectId();
		document.Add(new Heresy.Core.Patterns.DataPatternDefinition(id, "Removed"));
		SongDocumentStorage.Save(path, document);
		byte[] prior = File.ReadAllBytes(path);
		Assert.That(document.Remove(id), Is.True);
		Assert.That(document.Tombstones.ContainsKey(id), Is.True);
		Assert.Throws<IOException>(() => UnpackedSongSave.Execute(path, document, JsonAssetPathMode.Relative,
			null, path, beforeManifestCommitForTesting: () => throw new IOException("injected")));
		Assert.That(document.Tombstones.ContainsKey(id), Is.True);
		Assert.That(File.ReadAllBytes(path), Is.EqualTo(prior));
		SongDocumentStorage.Save(path, document, sourceManifestPath: path);
		Assert.That(document.Tombstones.ContainsKey(id), Is.False);
		Assert.That(SongDocumentStorage.Load(path).Tombstones.ContainsKey(id), Is.False);
	}

	[Test]
	public void PackingCaseDistinctArchiveSourcesDoesNotMergeDifferentEncodings()
	{
		using TempProject project = new();
		string wave1 = WritePcm16MonoWave(project.Path("first.wav"), 8000, [8192]);
		string wave2 = WritePcm16MonoWave(project.Path("second.wav"), 8000, [-8192]);
		string source = project.Path("source.hm");
		using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
		{
			using (Stream stream = zip.CreateEntry("pcm/Tone.wav").Open())
				stream.Write(File.ReadAllBytes(wave1));
			using (Stream stream = zip.CreateEntry("pcm/tone.wav").Open())
				stream.Write(File.ReadAllBytes(wave2));
		}
		var document = DocumentWithSample(HeresyModulePath.MakeSyntheticPath(source, "pcm/Tone.wav"),
			out ObjectId first);
		ObjectId second = document.AllocateObjectId();
		document.Add(new SampleDefinition(second, "Second", ExternalAssetIntegrity.CreateReference(
			HeresyModulePath.MakeSyntheticPath(source, "pcm/tone.wav"))));
		string target = project.Path("target.hm");
		SongDocumentStorage.Save(target, document);
		var loaded = SongDocumentStorage.Load(target);
		Assert.That(((SampleDefinition)loaded.Objects[first]).PcmData!.GetSample(0, 0), Is.EqualTo(0.25f));
		Assert.That(((SampleDefinition)loaded.Objects[second]).PcmData!.GetSample(0, 0), Is.EqualTo(-0.25f));
	}

	[Test]
	public void UnpackedSaveThroughExplicitDirectoryAliasKeepsLogicalAssetPaths()
	{
		using TempProject project = new();
		string real = project.Path("real");
		Directory.CreateDirectory(real);
		string alias = project.Path("alias");
		try { Directory.CreateSymbolicLink(alias, real); }
		catch (Exception ex) when (OperatingSystem.IsWindows()
			&& (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) == 1314)))
		{
			Assert.Ignore("This Windows test process is not permitted to create symbolic links.");
		}
		try
		{
			string wave = WritePcm16MonoWave(project.Path("source.wav"), 8000, [8192]);
			var document = new SongDocument();
			var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", "tone.wav",
				File.ReadAllBytes(wave));
			document.Add(sample);
			string path = Path.Combine(alias, "new", "song.hm.json");
			string physicalPath = Path.Combine(real, "new", "song.hm.json");
			SongDocumentStorage.Save(path, document);
			Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.Combine(path + ".pcm", "tone.wav")));
			Assert.That(File.ReadAllBytes(Path.Combine(physicalPath + ".pcm", "tone.wav")),
				Is.EqualTo(File.ReadAllBytes(wave)));
			SongDocumentStorage.Save(path, document, sourceManifestPath: path);
			Assert.That(Directory.GetFiles(physicalPath + ".pcm"), Has.Length.EqualTo(1));
			Assert.That(((SampleDefinition)SongDocumentStorage.Load(path).Objects[sample.Id]).Asset!.FullPath,
				Is.EqualTo(sample.Asset.FullPath));
		}
		finally { Directory.Delete(alias); }
	}

	[Test]
	public void PackedAndUnpackedOwnedPathsAreIdenticalForSameManifestName()
	{
		using TempProject project = new();
		string original = WritePcm16MonoWave(project.Path("imports", "tone.wav"), 8000, [8192]);
		byte[] bytes = File.ReadAllBytes(original);
		var document = new SongDocument();
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", "tone.wav", bytes);
		document.Add(sample);
		string package = project.Path("song.hm");
		SongDocumentStorage.Save(package, document);
		string extracted = project.Path("extracted");
		ZipFile.ExtractToDirectory(package, extracted);
		string manifest = Path.Combine(extracted, "song.hm.json");
		string asset = Path.Combine(manifest + ".pcm", "tone.wav");
		Assert.That(File.ReadAllBytes(asset), Is.EqualTo(bytes));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.FullPath,
			Is.EqualTo(asset));
	}

	[Test]
	public void ExternallyRenamedPackageRebasesFromActualManifestOnNextSave()
	{
		using TempProject project = new();
		string original = project.Path("original.hm");
		string wave = WritePcm16MonoWave(project.Path("imports", "tone.wav"), 8000, [8192]);
		var document = new SongDocument();
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", "tone.wav",
			File.ReadAllBytes(wave));
		document.Add(sample);
		SongDocumentStorage.Save(original, document);
		string renamed = project.Path("renamed.hm");
		File.Move(original, renamed);
		byte[] before = File.ReadAllBytes(renamed);
		document = SongDocumentStorage.Load(renamed);
		sample = (SampleDefinition)document.Objects[sample.Id];
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(
			HeresyModulePath.MakeSyntheticPath(renamed, "original.hm.json.pcm/tone.wav")));
		Assert.That(File.ReadAllBytes(renamed), Is.EqualTo(before));
		var pcm = sample.PcmData;
		SongDocumentStorage.Save(renamed, document);
		using (ZipArchive zip = ZipFile.OpenRead(renamed))
			Assert.That(zip.Entries.Select(e => e.FullName), Is.EquivalentTo(new[]
			{
				"renamed.hm.json", "renamed.hm.json.pcm/tone.wav",
			}));
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(renamed).Objects[sample.Id]).PcmData!
			.HasSameAudio(pcm), Is.True);
	}

	[Test]
	public void LegacyPackedManifestLoadsUnchangedAndMigratesOnSave()
	{
		using TempProject project = new();
		string wave = WritePcm16MonoWave(project.Path("tone.wav"), 8000, [8192]);
		string package = project.Path("legacy.hm");
		using (ZipArchive zip = ZipFile.Open(package, ZipArchiveMode.Create))
		{
			WriteEntry(zip, "legacy.hm.json", MinimalManifest("pcm/bells/tone.wav"));
			using Stream stream = zip.CreateEntry("pcm/bells/tone.wav").Open();
			stream.Write(File.ReadAllBytes(wave));
		}
		byte[] prior = File.ReadAllBytes(package);
		var document = SongDocumentStorage.Load(package);
		Assert.That(File.ReadAllBytes(package), Is.EqualTo(prior));
		SongDocumentStorage.Save(package, document);
		using ZipArchive saved = ZipFile.OpenRead(package);
		Assert.That(saved.GetEntry("legacy.hm.json.pcm/bells/tone.wav"), Is.Not.Null);
		Assert.That(saved.GetEntry("pcm/bells/tone.wav"), Is.Null);
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task RenamedUnpackedPcmRootResolvesVerifiedPersistedIdentity(bool interactive)
	{
		using TempProject project = new();
		string old = project.Path("original.hm.json");
		string asset = WritePcm16MonoWave(Path.Combine(old + ".pcm", "bells", "tone.wav"), 8000, [8192]);
		var document = DocumentWithSample(asset, out ObjectId id);
		SongDocumentStorage.Save(old, document);
		byte[] saved = File.ReadAllBytes(old);
		byte[] encoded = File.ReadAllBytes(asset);
		string renamed = project.Path("renamed.hm.json");
		File.Move(old, renamed);
		Directory.Move(old + ".pcm", renamed + ".pcm");
		string expected = Path.Combine(renamed + ".pcm", "bells", "tone.wav");

		var loaded = interactive
			? await SongDocumentStorage.LoadWithRecoveryAsync(renamed, _ =>
			{
				Assert.Fail("Verified rename must not request interactive recovery.");
				return Task.FromResult<string?>(null);
			})
			: SongDocumentStorage.Load(renamed);

		var sample = (SampleDefinition)loaded.Objects[id];
		Assert.That(loaded.RequiresManifestRepair, Is.True);
		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(expected));
		Assert.That(sample.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(encoded));
		Assert.That(sample.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f));
		Assert.That(File.ReadAllBytes(renamed), Is.EqualTo(saved));
		Assert.That(Directory.Exists(old + ".pcm"), Is.False);
		uint revision = loaded.AudioRevision;
		var pcm = sample.PcmData;
		SongDocumentStorage.Save(renamed, loaded, sourceManifestPath: renamed);
		Assert.That(loaded.RequiresManifestRepair, Is.False);
		Assert.That(loaded.AudioRevision, Is.EqualTo(revision));
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(sample.Asset.FullPath, Is.EqualTo(expected));
		Assert.That(Directory.GetFiles(renamed + ".pcm", "*", SearchOption.AllDirectories),
			Is.EqualTo(new[] { expected }));
		var reopened = SongDocumentStorage.Load(renamed);
		Assert.That(reopened.RequiresManifestRepair, Is.False);
		Assert.That(((SampleDefinition)reopened.Objects[id]).Asset!.FullPath, Is.EqualTo(expected));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ExistingOriginalTakesPrecedenceEvenIfExpectedPathMatchesHash(bool changeOriginal)
	{
		using TempProject project = new();
		string original = project.Path("original.hm.json");
		string asset = WritePcm16MonoWave(Path.Combine(original + ".pcm", "tone.wav"), 8000, [8192]);
		var document = DocumentWithSample(asset, out ObjectId id);
		SongDocumentStorage.Save(original, document);
		string renamed = project.Path("renamed.hm.json");
		File.Move(original, renamed);
		string expected = Path.Combine(renamed + ".pcm", "tone.wav");
		Directory.CreateDirectory(renamed + ".pcm");
		File.Copy(asset, expected);
		if (changeOriginal)
		{
			File.WriteAllBytes(asset, [1, 2, 3]);
			Assert.That(() => SongDocumentStorage.Load(renamed),
				Throws.TypeOf<InvalidDataException>().With.Message.Contains("changed"));
		}
		else
		{
			var loaded = SongDocumentStorage.Load(renamed);
			Assert.That(loaded.RequiresManifestRepair, Is.False);
			Assert.That(((SampleDefinition)loaded.Objects[id]).Asset!.FullPath, Is.EqualTo(asset));
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public void WrongHashOrUnhashedCandidateRequiresInteractiveRecovery(bool unhashed)
	{
		using TempProject project = new();
		string old = project.Path("original.hm.json");
		string asset = WritePcm16MonoWave(Path.Combine(old + ".pcm", "tone.wav"), 8000, [8192]);
		var document = DocumentWithSample(asset, out ObjectId id);
		SongDocumentStorage.Save(old, document);
		string renamed = project.Path("renamed.hm.json");
		File.Move(old, renamed);
		Directory.Move(old + ".pcm", renamed + ".pcm");
		string expected = Path.Combine(renamed + ".pcm", "tone.wav");
		if (unhashed)
		{
			JsonObject manifest = JsonNode.Parse(File.ReadAllText(renamed))!.AsObject();
			manifest["objects"]![id.Value.ToString()]!["asset"]!["sha256"] = null;
			File.WriteAllText(renamed, manifest.ToJsonString());
		}
		else
			WritePcm16MonoWave(expected, 8000, [-8192]);

		Assert.That(() => SongDocumentStorage.Load(renamed),
			Throws.TypeOf<InvalidDataException>().With.Message.Contains(expected));
		int prompts = 0;
		Assert.ThrowsAsync<OperationCanceledException>(async () =>
			await SongDocumentStorage.LoadWithRecoveryAsync(renamed, request =>
			{
				prompts++;
				Assert.That(request.OriginalFullPath, Is.EqualTo(asset));
				Assert.That(request.FailureMessage, Does.Contain(expected));
				Assert.That(request.FailureMessage, Does.Contain(unhashed ? "confirmation" : "SHA-256"));
				return Task.FromResult<string?>(null);
			}));
		Assert.That(prompts, Is.EqualTo(1));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NoRenameGuessForExternalOrAbsoluteReferences(bool absolute)
	{
		using TempProject project = new();
		string old = project.Path("original.hm.json");
		string root = absolute ? old + ".pcm" : project.Path("external");
		string asset = WritePcm16MonoWave(Path.Combine(root, "tone.wav"), 8000, [8192]);
		var document = DocumentWithSample(asset, out _);
		SongDocumentStorage.Save(old, document,
			absolute ? JsonAssetPathMode.Absolute : JsonAssetPathMode.Relative);
		string renamed = project.Path("renamed.hm.json");
		File.Move(old, renamed);
		Directory.Move(root, renamed + ".pcm");
		Assert.That(() => SongDocumentStorage.Load(renamed), Throws.TypeOf<FileNotFoundException>());
	}

	[Test]
	public void RenamedLegacyRootCanResolveThroughCurrentManifestName()
	{
		using TempProject project = new();
		string manifest = project.Path("song.hm.json");
		string original = WritePcm16MonoWave(project.Path("pcm", "tone.wav"), 8000, [8192]);
		var document = DocumentWithSample(original, out ObjectId id);
		SongDocumentStorage.Save(manifest, document);
		Directory.Move(project.Path("pcm"), manifest + ".pcm");
		var loaded = SongDocumentStorage.Load(manifest);
		Assert.That(loaded.RequiresManifestRepair, Is.True);
		Assert.That(((SampleDefinition)loaded.Objects[id]).Asset!.FullPath,
			Is.EqualTo(Path.Combine(manifest + ".pcm", "tone.wav")));
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task ArchiveMissingRootUsesActualManifestNameAndVerifiedHash(bool interactive)
	{
		using TempProject project = new();
		string original = project.Path("original.hm");
		string asset = WritePcm16MonoWave(project.Path("imports", "tone.wav"), 8000, [8192]);
		var document = new SongDocument();
		ObjectId id = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(id, "Tone", "tone.wav", File.ReadAllBytes(asset)));
		SongDocumentStorage.Save(original, document);
		string manifest;
		using (ZipArchive zip = ZipFile.OpenRead(original))
		{
			Assert.That(zip.GetEntry("original.hm.json.pcm/tone.wav"), Is.Not.Null);
			manifest = ReadEntry(zip, "original.hm.json");
		}
		string renamed = project.Path("outer.hm");
		using (ZipArchive zip = ZipFile.Open(renamed, ZipArchiveMode.Create))
		{
			// The inner manifest and PCM directory were renamed, but
			// its serialized reference was not. Outer name differs too.
			WriteEntry(zip, "inner.hm.json", manifest);
			using Stream stream = zip.CreateEntry("inner.hm.json.pcm/tone.wav").Open();
			stream.Write(File.ReadAllBytes(asset));
		}
		byte[] before = File.ReadAllBytes(renamed);
		var loaded = interactive
			? await SongDocumentStorage.LoadWithRecoveryAsync(renamed, _ =>
			{
				Assert.Fail("Verified archive rename must not request recovery.");
				return Task.FromResult<string?>(null);
			})
			: SongDocumentStorage.Load(renamed);
		var sample = (SampleDefinition)loaded.Objects[id];
		Assert.That(loaded.RequiresManifestRepair, Is.True);
		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(
			HeresyModulePath.MakeSyntheticPath(renamed, "inner.hm.json.pcm/tone.wav")));
		Assert.That(File.ReadAllBytes(renamed), Is.EqualTo(before));
		SongDocumentStorage.Save(renamed, loaded);
		Assert.That(loaded.RequiresManifestRepair, Is.False);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(
			HeresyModulePath.MakeSyntheticPath(renamed, "outer.hm.json.pcm/tone.wav")));
		Assert.That(SongDocumentStorage.Load(renamed).RequiresManifestRepair, Is.False);
	}

	[Test]
	public async Task RecoveringDuplicateSampleAdvancesExistingNumericSuffix()
	{
		using TempProject project = new();
		string wave = WritePcm16MonoWave(project.Path("imports", "1to8.wav"), 8000, [8192]);
		byte[] bytes = File.ReadAllBytes(wave);
		var document = new SongDocument();
		ObjectId first = document.AllocateObjectId();
		ObjectId second = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(first, "First", "1to8.wav", bytes));
		document.Add(SampleDefinition.CreateImported(second, "Second", "1to8.wav", bytes));
		string path = project.Path("original.hm.json");
		SongDocumentStorage.Save(path, document);

		string renamed = project.Path("renamed.hm.json");
		File.Move(path, renamed);
		Directory.Move(path + ".pcm", renamed + ".pcm");
		string damaged = Path.Combine(renamed + ".pcm", "1to8.wav");
		string replacement = Path.Combine(renamed + ".pcm", "1to8-2.wav");
		WritePcm16MonoWave(damaged, 8000, [-8192]);
		byte[] damagedBytes = File.ReadAllBytes(damaged);

		int prompts = 0;
		var loaded = await SongDocumentStorage.LoadWithRecoveryAsync(renamed, request =>
		{
			prompts++;
			Assert.That(request.SampleId, Is.EqualTo(first));
			return Task.FromResult<string?>(replacement);
		});
		Assert.That(prompts, Is.EqualTo(1));
		Assert.That(((SampleDefinition)loaded.Objects[first]).PendingAsset, Is.Not.Null);
		Assert.That(((SampleDefinition)loaded.Objects[second]).Asset!.FullPath, Is.EqualTo(replacement));
		SongDocumentStorage.Save(renamed, loaded, sourceManifestPath: renamed);

		string expected = Path.Combine(renamed + ".pcm", "1to8-3.wav");
		Assert.That(((SampleDefinition)loaded.Objects[first]).Asset!.FullPath, Is.EqualTo(expected));
		Assert.That(((SampleDefinition)loaded.Objects[second]).Asset!.FullPath, Is.EqualTo(replacement));
		Assert.That(File.ReadAllBytes(expected), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(replacement), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(damaged), Is.EqualTo(damagedBytes));
		Assert.That(File.Exists(Path.Combine(renamed + ".pcm", "1to8-2-2.wav")), Is.False);
		Assert.That(SongDocumentStorage.Load(renamed).RequiresManifestRepair, Is.False);
	}

	[Test]
	public void PackedDuplicateAdvancesExistingNumericSuffix()
	{
		using TempProject project = new();
		string wave = WritePcm16MonoWave(project.Path("imports", "tone.wav"), 8000, [8192]);
		byte[] bytes = File.ReadAllBytes(wave);
		var document = new SongDocument();
		foreach (string name in new[] { "tone-2.wav", "tone-2.wav", "tone-3.wav" })
			document.Add(SampleDefinition.CreateImported(document.AllocateObjectId(), name, name, bytes));
		string path = project.Path("song.hm");
		SongDocumentStorage.Save(path, document);
		using ZipArchive zip = ZipFile.OpenRead(path);
		Assert.That(zip.Entries.Select(e => e.FullName), Is.EquivalentTo(new[]
		{
			"song.hm.json", "song.hm.json.pcm/tone-2.wav",
			"song.hm.json.pcm/tone-3.wav", "song.hm.json.pcm/tone-4.wav",
		}));
	}

	[Test]
	public void PackageSavePreservesFilesystemSubdirectoryBelowPackageContainer()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("song", "samples", "drums", "hihat.wav"),
				sampleRate: 8000,
				samples: [8192]);
		string packagePath = project.Path("song", "test.hm");
		SongDocument document = DocumentWithSample(assetPath, out _);

		SongDocumentStorage.Save(packagePath, document);

		using ZipArchive zip = ZipFile.OpenRead(packagePath);
		Assert.That(zip.GetEntry("samples/drums/hihat.wav"), Is.Not.Null);
	}

	[Test]
	public void PackageLoadUsesSyntheticAbsoluteAssetPathAndIntegrityCanReadIt()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("source", "tone.wav"),
				sampleRate: 8000,
				samples: [16384]);
		string packagePath = project.Path("song", "test.hm");
		Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
		SongDocument document = DocumentWithSample(assetPath, out ObjectId sampleId);
		SongDocumentStorage.Save(packagePath, document);

		SongDocument loaded = SongDocumentStorage.Load(packagePath);
		SampleDefinition sample = (SampleDefinition)loaded.Objects[sampleId];

		Assert.That(
			sample.Asset!.FullPath,
			Is.EqualTo(HeresyModulePath.MakeSyntheticPath(packagePath, "test.hm.json.pcm/tone.wav")));
		ExternalAssetCheck check = ExternalAssetIntegrity.Check(sample.Asset);
		Assert.That(check.Status, Is.EqualTo(ExternalAssetStatus.Match));
	}

	[Test]
	public void SavingPackageBackedDocumentAsBareJsonExtractsAssetHierarchy()
	{
		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("source", "tone.wav"),
				sampleRate: 8000,
				samples: [16384]);
		string packagePath = project.Path("package", "test.hm");
		Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
		SongDocument original = DocumentWithSample(assetPath, out ObjectId sampleId);
		SongDocumentStorage.Save(packagePath, original);

		byte[] originalEncoded = File.ReadAllBytes(assetPath);
		SongDocument loaded = SongDocumentStorage.Load(packagePath);
		string jsonPath = project.Path("export", "copy.hm.json");
		Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);

		SongDocumentStorage.Save(jsonPath, loaded);

		string extracted = jsonPath + ".pcm" + Path.DirectorySeparatorChar + "tone.wav";
		Assert.That(File.ReadAllBytes(extracted), Is.EqualTo(originalEncoded));
		SampleDefinition sample = (SampleDefinition)loaded.Objects[sampleId];
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(Path.GetFullPath(extracted)));

		JsonObject json = JsonNode.Parse(File.ReadAllText(jsonPath))!.AsObject();
		Assert.That(
			json["objects"]![sampleId.Value.ToString()]!["asset"]!["path"]!.GetValue<string>(),
			Is.EqualTo(Path.GetFileName(jsonPath) + ".pcm/tone.wav"));
	}

	[Test]
	public void LoadedPackageCanBundleNewExternalSampleWhenSavedAgain()
	{
		using TempProject project = new();
		string originalAsset =
			WritePcm16MonoWave(
				project.Path("source", "original.wav"),
				sampleRate: 8000,
				samples: [0]);
		string packagePath = project.Path("song", "test.hm");
		Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
		SongDocument original = DocumentWithSample(originalAsset, out _);
		SongDocumentStorage.Save(packagePath, original);

		SongDocument loaded = SongDocumentStorage.Load(packagePath);
		string newAsset =
			WritePcm16MonoWave(
				project.Path("imports", "clap.wav"),
				sampleRate: 8000,
				samples: [24576]);
		ObjectId newId = loaded.AllocateObjectId();
		loaded.Add(
			SampleDefinition.CreateImported(
				newId,
				"Clap",
				Path.GetFileName(newAsset),
				File.ReadAllBytes(newAsset)));

		SongDocumentStorage.Save(packagePath, loaded);

		using ZipArchive zip = ZipFile.OpenRead(packagePath);
		Assert.That(zip.GetEntry("test.hm.json.pcm/original.wav"), Is.Not.Null);
		Assert.That(zip.GetEntry("test.hm.json.pcm/clap.wav"), Is.Not.Null);
		SampleDefinition added = (SampleDefinition)loaded.Objects[newId];
		Assert.That(
			added.Asset!.FullPath,
			Is.EqualTo(HeresyModulePath.MakeSyntheticPath(packagePath, "test.hm.json.pcm/clap.wav")));
	}

	[Test]
	public void PackageJsonMayNotEscapeArchiveOrUseBackslashes()
	{
		using TempProject project = new();
		string packagePath = project.Path("bad.hm");
		using (FileStream stream = File.Create(packagePath))
		using (ZipArchive zip = new(stream, ZipArchiveMode.Create))
		{
			WriteEntry(
				zip,
				"bad.hm.json",
				MinimalManifest("../outside.wav"));
			WriteEntry(zip, "outside.wav", "bad");
		}

		Assert.That(
			() => SongDocumentStorage.Load(packagePath),
			Throws.TypeOf<InvalidDataException>());

		File.Delete(packagePath);
		using (FileStream stream = File.Create(packagePath))
		using (ZipArchive zip = new(stream, ZipArchiveMode.Create))
		{
			WriteEntry(
				zip,
				"bad.hm.json",
				MinimalManifest("pcm\\hihat.wav"));
			WriteEntry(zip, "pcm/hihat.wav", "bad");
		}

		Assert.That(
			() => SongDocumentStorage.Load(packagePath),
			Throws.TypeOf<InvalidDataException>());
	}

	[Test]
	public void PackageJsonMayOnlyReferenceEntriesActuallyPresent()
	{
		using TempProject project = new();
		string packagePath = project.Path("bad.hm");
		using (FileStream stream = File.Create(packagePath))
		using (ZipArchive zip = new(stream, ZipArchiveMode.Create))
		{
			WriteEntry(
				zip,
				"bad.hm.json",
				MinimalManifest("pcm/missing.wav"));
		}

		Assert.That(
			() => SongDocumentStorage.Load(packagePath),
			Throws.TypeOf<InvalidDataException>());
	}

	[Test]
	public void SyntheticPathParserRecognizesWindowsAndUnixShapes()
	{
		Assert.That(
			HeresyModulePath.TrySplit(
				@"C:\Users\Bob\My Documents\test.hm\pcm\hihat.wav",
				out string windowsArchive,
				out string windowsEntry),
			Is.True);
		Assert.That(windowsArchive, Is.EqualTo(@"C:\Users\Bob\My Documents\test.hm"));
		Assert.That(windowsEntry, Is.EqualTo("pcm/hihat.wav"));

		Assert.That(
			HeresyModulePath.TrySplit(
				"/home/bob/Documents/test.hm/pcm/hihat.wav",
				out string unixArchive,
				out string unixEntry),
			Is.True);
		Assert.That(unixArchive, Is.EqualTo("/home/bob/Documents/test.hm"));
		Assert.That(unixEntry, Is.EqualTo("pcm/hihat.wav"));
	}

	[Test]
	public void LinuxBackslashInFilenameIsSanitizedWhenBundled()
	{
		if (OperatingSystem.IsWindows())
			Assert.Ignore("Windows does not permit backslashes inside a filename.");

		using TempProject project = new();
		string assetPath =
			WritePcm16MonoWave(
				project.Path("song", "samples", @"odd\name.wav"),
				sampleRate: 8000,
				samples: [0]);
		string packagePath = project.Path("song", "test.hm");
		SongDocument document = DocumentWithSample(assetPath, out _);

		SongDocumentStorage.Save(packagePath, document);

		using ZipArchive zip = ZipFile.OpenRead(packagePath);
		Assert.That(zip.GetEntry("samples/odd_name.wav"), Is.Not.Null);
		Assert.That(zip.Entries.Any(entry => entry.FullName.Contains('\\')), Is.False);
	}

	private static string WritePcm16MonoWave(
		string path,
		int sampleRate,
		short[] samples)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		using FileStream file = File.Create(path);
		using BinaryWriter writer = new(file);
		int dataBytes = checked(samples.Length * 2);
		writer.Write(Encoding.ASCII.GetBytes("RIFF"));
		writer.Write(36 + dataBytes);
		writer.Write(Encoding.ASCII.GetBytes("WAVE"));
		writer.Write(Encoding.ASCII.GetBytes("fmt "));
		writer.Write(16);
		writer.Write((ushort)1);
		writer.Write((ushort)1);
		writer.Write(sampleRate);
		writer.Write(sampleRate * 2);
		writer.Write((ushort)2);
		writer.Write((ushort)16);
		writer.Write(Encoding.ASCII.GetBytes("data"));
		writer.Write(dataBytes);
		foreach (short sample in samples)
			writer.Write(sample);
		return path;
	}

	private static SongDocument DocumentWithSample(
		string assetPath,
		out ObjectId id)
	{
		SongDocument document = new();
		id = document.AllocateObjectId();
		document.Add(
			new SampleDefinition(
				id,
				"Sample",
				new ExternalAssetReference(
					Path.GetFullPath(assetPath),
					ExternalAssetIntegrity.ComputeSha256(assetPath))));
		return document;
	}

	private static string MinimalManifest(string assetPath)
	{
		JsonArray sections =
		[
			new JsonObject
			{
				["type"] = "folder",
				["name"] = "Sequences",
				["children"] = new JsonArray(),
			},
			new JsonObject
			{
				["type"] = "folder",
				["name"] = "Patterns",
				["children"] = new JsonArray(),
			},
			new JsonObject
			{
				["type"] = "folder",
				["name"] = "Instruments",
				["children"] = new JsonArray(),
			},
			new JsonObject
			{
				["type"] = "folder",
				["name"] = "Samples",
				["children"] = new JsonArray
				{
					new JsonObject
					{
						["type"] = "object",
						["name"] = "Sample",
						["objectId"] = 1,
					},
				},
			},
		];

		JsonObject root =
			new()
			{
				["format"] = "Heresy",
				["version"] = 1,
				["nextObjectId"] = 2,
				["rootSequenceId"] = 0,
				["objects"] = new JsonObject
				{
					["1"] = new JsonObject
					{
						["name"] = "Sample",
						["type"] = "sample",
						["asset"] = new JsonObject
						{
							["path"] = assetPath,
							["sha256"] = null,
						},
						// Legacy version-one modules may carry obsolete metadata.
						// Loading ignores it without changing PCM tuning.
						["referenceFrequencyHz"] = 261.6255653005986,
						["loop"] = new JsonObject
						{
							["mode"] = "none",
							["startFrame"] = 0,
							["endFrameExclusive"] = 0,
						},
						["sourceChannelPositions"] = new JsonArray(),
					},
				},
				["tombstones"] = new JsonObject(),
				["tree"] = new JsonObject
				{
					["type"] = "folder",
					["name"] = "Song",
					["children"] = sections,
				},
			};

		return root.ToJsonString();
	}

	private static void WriteEntry(ZipArchive zip, string name, string content)
	{
		ZipArchiveEntry entry = zip.CreateEntry(name);
		using StreamWriter writer = new(entry.Open());
		writer.Write(content);
	}

	private static string ReadEntry(ZipArchive zip, string name)
	{
		using StreamReader reader = new(zip.GetEntry(name)!.Open());
		return reader.ReadToEnd();
	}

	private sealed class TempProject : IDisposable
	{
		private readonly string _root =
			System.IO.Path.Combine(
				System.IO.Path.GetTempPath(),
				$"heresy-storage-{Guid.NewGuid():N}");

		public TempProject() => Directory.CreateDirectory(_root);

		public string Path(params string[] parts)
		{
			string result = _root;
			foreach (string part in parts)
				result = System.IO.Path.Combine(result, part);
			return result;
		}

		public string Write(params string[] partsAndContent)
		{
			string content = partsAndContent[^1];
			string[] parts = partsAndContent[..^1];
			string path = Path(parts);
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
			File.WriteAllText(path, content);
			return path;
		}

		public void Dispose()
		{
			if (Directory.Exists(_root))
				Directory.Delete(_root, recursive: true);
		}
	}
}
