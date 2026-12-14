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
public sealed class LinkedSampleStorageTests
{
	private sealed class Tree : IDisposable
	{
		public string Root { get; } = Path.Combine(Path.GetTempPath(), $"heresy-linked-{Guid.NewGuid():N}");
		public Tree() => Directory.CreateDirectory(Root);
		public string PathOf(string relative) => Path.Combine(Root, relative);
		public void Dispose() => Directory.Delete(Root, recursive: true);
	}

	private static byte[] WriteWave(string path)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		using (var writer = new BinaryWriter(File.Create(path)))
		{
			short[] samples = [0, 1000, -1000, 0];
			writer.Write(Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(36 + samples.Length * 2);
			writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(44100);
			writer.Write(88200);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write(Encoding.ASCII.GetBytes("data"));
			writer.Write(samples.Length * 2);
			foreach (short value in samples)
				writer.Write(value);
		}
		return File.ReadAllBytes(path);
	}

	private static SampleDefinition AddLink(SongDocument document, string path)
	{
		var sample = SampleDefinition.CreateLinked(document.AllocateObjectId(), "Tone", path);
		document.Add(sample);
		return sample;
	}

	private static JsonNode ManifestAsset(string manifest, ObjectId id)
		=> JsonNode.Parse(File.ReadAllText(manifest))!["objects"]![id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["asset"]!;

	[TestCase(false)]
	[TestCase(true)]
	public void AbsoluteSaveAsPreservesExplicitLinkEvenInsideSourceOwnedRoot(bool inside)
	{
		using var tree = new Tree();
		string original = tree.PathOf("song.hm.json");
		string target = tree.PathOf("other.hm.json");
		string source = inside ? Path.Combine(original + ".pcm", "tone.wav") : tree.PathOf("library/tone.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		Assert.That(sample.PendingAsset, Is.Null);
		Assert.That(sample.PcmData, Is.Not.Null);
		Assert.That(sample.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(bytes));
		Assert.That(sample.Asset!.IsLinked, Is.True);
		var pcm = sample.PcmData;
		SongDocumentStorage.Save(original, document, JsonAssetPathMode.Absolute);
		Assert.That(ManifestAsset(original, sample.Id)["linked"]!.GetValue<bool>(), Is.True);
		SongDocumentStorage.Save(target, document, JsonAssetPathMode.Absolute, sourceManifestPath: original);
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(source));
		Assert.That(sample.Asset.IsLinked, Is.True);
		Assert.That(Directory.Exists(target + ".pcm"), Is.False);
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		var loaded = (SampleDefinition)SongDocumentStorage.Load(target).Objects[sample.Id];
		Assert.That(loaded.Asset, Is.EqualTo(sample.Asset));
		Assert.That(loaded.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(bytes));
		Assert.That(SampleRetirementEligibility.Assess(new(original), document, sample).Status,
			Is.EqualTo(SampleRetirementStatus.NotOwned));
	}

	[Test]
	public void RelativeConversionPreservesOutOfTreeLinksWithoutConsent()
	{
		using var tree = new Tree();
		string original = tree.PathOf("song.hm.json");
		string target = tree.PathOf("new/track.hm.json");
		string source = Path.Combine(original + ".pcm", "tone.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		var second = AddLink(document, source);
		SongDocumentStorage.Save(original, document, JsonAssetPathMode.Absolute);
		Assert.That(SongDocumentStorage.GetExternalCopyCandidates(target, document, original), Is.Empty);
		SongDocumentStorage.Save(target, document, JsonAssetPathMode.Relative, sourceManifestPath: original);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(source));
		Assert.That(second.Asset, Is.EqualTo(sample.Asset));
		Assert.That(ManifestAsset(target, sample.Id)["linked"]!.GetValue<bool>(), Is.True);
		Assert.That(ManifestAsset(target, sample.Id)["path"]!.GetValue<string>(), Is.EqualTo(source));
		Assert.That(SongDocumentJson.DetectPathMode(target), Is.EqualTo(JsonAssetPathMode.Relative));
		Assert.That(Directory.Exists(target + ".pcm"), Is.False);
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(target).Objects[sample.Id]).Asset, Is.EqualTo(sample.Asset));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ModeInferenceIgnoresLinksButNotOrdinaryAbsolutePaths(bool ordinaryAbsolute)
	{
		using var tree = new Tree();
		string manifest = tree.PathOf("song.hm.json");
		string source = tree.PathOf("tone.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		AddLink(document, source);
		var copy = SampleDefinition.CreateImported(document.AllocateObjectId(), "Copy", "tone.wav", bytes);
		document.Add(copy);
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Relative);
		var root = JsonNode.Parse(File.ReadAllText(manifest))!;
		var asset = root["objects"]![copy.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["asset"]!;
		if (ordinaryAbsolute)
			asset["path"] = copy.Asset!.FullPath;
		root.AsObject().Remove("assetPathMode");
		File.WriteAllText(manifest, root.ToJsonString());
		Assert.That(SongDocumentJson.DetectPathMode(manifest), Is.EqualTo(
			ordinaryAbsolute ? JsonAssetPathMode.Absolute : JsonAssetPathMode.Relative));
		root["assetPathMode"] = "relative";
		File.WriteAllText(manifest, root.ToJsonString());
		Assert.That(SongDocumentJson.DetectPathMode(manifest), Is.EqualTo(
			ordinaryAbsolute ? JsonAssetPathMode.Absolute : JsonAssetPathMode.Relative));
	}

	[Test]
	public void RelativeCopyInventoryStillIncludesOrdinaryExternalReferences()
	{
		using var tree = new Tree();
		string source = tree.PathOf("tone.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var linked = AddLink(document, source);
		var ordinary = new SampleDefinition(document.AllocateObjectId(), "Ordinary",
			ExternalAssetIntegrity.CreateReference(source));
		document.Add(ordinary);
		string manifest = tree.PathOf("original.hm.json");
		string target = tree.PathOf("target/track.hm.json");
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Absolute);
		Assert.That(SongDocumentStorage.GetExternalCopyCandidates(target, document, manifest),
			Is.EqualTo(new[] { ordinary.Id }));
		SongDocumentStorage.Save(target, document, JsonAssetPathMode.Relative, sourceManifestPath: manifest,
			approvedExternalCopies: new System.Collections.Generic.HashSet<ObjectId> { ordinary.Id });
		Assert.That(linked.Asset!.FullPath, Is.EqualTo(source));
		Assert.That(linked.Asset.IsLinked, Is.True);
		Assert.That(ordinary.Asset!.IsLinked, Is.False);
		Assert.That(File.ReadAllBytes(ordinary.Asset.FullPath), Is.EqualTo(bytes));
	}

	[Test]
	public void RepresentableRelativeLinkRemainsExternal()
	{
		using var tree = new Tree();
		string manifest = tree.PathOf("song.hm.json");
		string source = Path.Combine(manifest + ".pcm", "tone.wav");
		WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Absolute);
		Assert.That(SongDocumentStorage.GetExternalCopyCandidates(manifest, document, manifest), Is.Empty);
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Relative, sourceManifestPath: manifest);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(ManifestAsset(manifest, sample.Id)["path"]!.GetValue<string>(), Is.EqualTo(source));
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset!.IsLinked, Is.True);
	}

	[Test]
	public void PackageRoundTripEmbedsOwnedCopyButPreservesLink()
	{
		using var tree = new Tree();
		string manifest = tree.PathOf("song.hm.json");
		string package = tree.PathOf("song.hm");
		string target = tree.PathOf("target/track.hm.json");
		string source = tree.PathOf("library/tone.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		var copy = SampleDefinition.CreateImported(document.AllocateObjectId(), "Copy", "tone.wav", bytes);
		document.Add(copy);
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Absolute);
		SongDocumentStorage.Save(package, document, sourceManifestPath: manifest);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(source));
		using (var archive = ZipFile.OpenRead(package))
		{
			Assert.That(archive.Entries.Count, Is.EqualTo(2));
			using var reader = new StreamReader(archive.Entries.Single(e => e.FullName.EndsWith(".hm.json", StringComparison.Ordinal)).Open());
			var assets = JsonNode.Parse(reader.ReadToEnd())!["objects"]!;
			var linked = assets[sample.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["asset"]!;
			Assert.That(linked["path"]!.GetValue<string>(), Is.EqualTo(source));
			Assert.That(linked["linked"]!.GetValue<bool>(), Is.True);
		}
		var loaded = SongDocumentStorage.Load(package);
		var linkedSample = (SampleDefinition)loaded.Objects[sample.Id];
		var ownedSample = (SampleDefinition)loaded.Objects[copy.Id];
		Assert.That(linkedSample.Asset, Is.EqualTo(sample.Asset));
		Assert.That(ownedSample.Asset!.IsLinked, Is.False);
		Assert.That(ownedSample.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(bytes));
		SongDocumentStorage.Save(target, loaded, JsonAssetPathMode.Relative, sourceManifestPath: package);
		Assert.That(linkedSample.Asset, Is.EqualTo(sample.Asset));
		Assert.That(ownedSample.Asset!.FullPath, Is.EqualTo(Path.Combine(target + ".pcm", "tone.wav")));
		Assert.That(SongDocumentJson.DetectPathMode(target), Is.EqualTo(JsonAssetPathMode.Relative));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void LinkedPathMustBeAbsoluteInBothManifestKinds(bool packed)
	{
		using var tree = new Tree();
		string source = tree.PathOf("tone.wav");
		WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		string manifest = tree.PathOf("song.hm.json");
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Relative);
		var root = JsonNode.Parse(File.ReadAllText(manifest))!;
		root["objects"]![sample.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["asset"]!["path"] = "tone.wav";
		string json = root.ToJsonString();
		string path = manifest;
		if (packed)
		{
			path = tree.PathOf("song.hm");
			using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
			using var writer = new StreamWriter(archive.CreateEntry("song.hm.json").Open());
			writer.Write(json);
		}
		else
			File.WriteAllText(path, json);
		Assert.Throws<InvalidDataException>(() => SongDocumentStorage.Load(path));
	}

	[Test]
	public void ChangedOrMissingLinkDoesNotCauseSaveOrHistoryToRewriteSource()
	{
		using var tree = new Tree();
		string manifest = tree.PathOf("song.hm.json");
		string source = tree.PathOf("tone.wav");
		WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Absolute);
		byte[] originalManifest = File.ReadAllBytes(manifest);
		var snapshot = SongHistorySnapshot.Capture(document, manifestPath: manifest);
		File.WriteAllBytes(source, [1, 2, 3]);
		Assert.Throws<InvalidOperationException>(() => SongDocumentStorage.Save(manifest, document,
			JsonAssetPathMode.Absolute, sourceManifestPath: manifest));
		Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(originalManifest));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		File.Delete(source);
		var restored = (SampleDefinition)snapshot.Materialize().Objects[sample.Id];
		Assert.That(restored.Asset, Is.EqualTo(sample.Asset));
		Assert.That(restored.PcmData, Is.SameAs(sample.PcmData));
		Assert.That(restored.RetainedEncoding, Is.SameAs(sample.RetainedEncoding));
		Assert.That(restored.PendingAsset, Is.Null);
		Assert.That(File.Exists(source), Is.False);
		Assert.That(ExternalAssetIntegrity.Check(restored.Asset!).Status, Is.EqualTo(ExternalAssetStatus.Missing));
	}

	[TestCase(JsonAssetPathMode.Absolute, false, false)]
	[TestCase(JsonAssetPathMode.Relative, false, false)]
	[TestCase(JsonAssetPathMode.Relative, true, false)]
	[TestCase(JsonAssetPathMode.Relative, true, true)]
	public async Task RecoveryAlwaysRetainsLink(JsonAssetPathMode mode,
		bool outside, bool packed)
	{
		using var tree = new Tree();
		string manifest = tree.PathOf("song/song.hm.json");
		string source = tree.PathOf("song/tone.wav");
		if (packed)
			manifest = tree.PathOf("song/song.hm");
		string replacement = tree.PathOf(outside ? "replacement.wav" : "song/replacement.wav");
		byte[] bytes = WriteWave(source);
		File.WriteAllBytes(replacement, bytes);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		SongDocumentStorage.Save(manifest, document, mode);
		File.Delete(source);
		int requests = 0;
		var recovered = await SongDocumentStorage.LoadWithRecoveryAsync(manifest, request =>
		{
			requests++;
			Assert.That(request.IsLinked, Is.True);
			Assert.That(request.OriginalFullPath, Is.EqualTo(source));
			return Task.FromResult<string?>(replacement);
		});
		Assert.That(requests, Is.EqualTo(1));
		var restored = (SampleDefinition)recovered.Objects[sample.Id];
		Assert.That(restored.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(bytes));
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(restored.Asset.FullPath, Is.EqualTo(replacement));
		Assert.That(restored.PendingAsset, Is.Null);
		Assert.That(recovered.RequiresManifestRepair, Is.True);
		SongDocumentStorage.Save(manifest, recovered, mode, sourceManifestPath: manifest);
		Assert.That(restored.Asset!.IsLinked, Is.True);
		Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).Asset, Is.EqualTo(restored.Asset));
		Assert.That(File.ReadAllBytes(replacement), Is.EqualTo(bytes));
		Assert.That(File.Exists(source), Is.False);
	}

	[TestCase("song.hm")]
	[TestCase("song.hm.json")]
	public void SongDestinationCannotReplaceExplicitLinkedFile(string name)
	{
		using var tree = new Tree();
		string source = tree.PathOf(name);
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		var asset = sample.Asset;
		Assert.Throws<IOException>(() => SongDocumentStorage.Save(source, document, JsonAssetPathMode.Absolute));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(sample.Asset, Is.SameAs(asset));
	}

	[TestCase("song.hm")]
	[TestCase("song.hm.json")]
	public void SongDestinationCannotReplaceHardLinkAliasOfExplicitSource(string name)
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Native identity backend not implemented.");
		using var tree = new Tree();
		string source = tree.PathOf("tone.wav");
		byte[] bytes = WriteWave(source);
		string destination = tree.PathOf(name);
		var probe = NativeStorageFile.Inspect(source);
		Assert.That(probe.Status, Is.EqualTo(NativeStorageStatus.Success));
		Assert.That(NativeStorageFile.TryCreateHardLink(source, destination, probe.Information!.Value.Identity).Status,
			Is.EqualTo(NativeStorageStatus.Success));
		var document = new SongDocument();
		var sample = AddLink(document, source);
		var asset = sample.Asset;
		Assert.Throws<IOException>(() => SongDocumentStorage.Save(destination, document, JsonAssetPathMode.Absolute));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
		Assert.That(sample.Asset, Is.SameAs(asset));
	}

	[TestCase("song.hm")]
	[TestCase("song.hm.json")]
	public void SongDestinationCannotReplaceLinkedSourceThroughParentAlias(string name)
	{
		if (!OperatingSystem.IsLinux())
			Assert.Ignore("Requires unprivileged directory symlink creation.");
		using var tree = new Tree();
		string source = tree.PathOf("real/" + name);
		byte[] bytes = WriteWave(source);
		string alias = tree.PathOf("alias");
		Directory.CreateSymbolicLink(alias, tree.PathOf("real"));
		string destination = Path.Combine(alias, name);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		Assert.Throws<IOException>(() => SongDocumentStorage.Save(destination, document, JsonAssetPathMode.Absolute));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(sample.Asset!.IsLinked, Is.True);
	}

	[TestCase("absolute")]
	[TestCase("relative")]
	[TestCase("packed")]
	public void LinkedMoveCopiesAndHistoryTraversesAbsoluteReferences(string kind)
	{
		using var tree = new Tree();
		string manifest = tree.PathOf(kind == "packed" ? "song/song.hm" : "song/song.hm.json");
		string source = tree.PathOf("library/tone.wav");
		string destination = tree.PathOf("other/moved.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		var owned = SampleDefinition.CreateImported(document.AllocateObjectId(), "Owned", "owned.wav", bytes);
		document.Add(owned);
		var mode = kind == "relative" ? JsonAssetPathMode.Relative : JsonAssetPathMode.Absolute;
		SongDocumentStorage.Save(manifest, document, mode);
		var before = SongHistorySnapshot.Capture(document, manifestPath: manifest);
		var pcm = sample.PcmData;
		uint audioRevision = document.AudioRevision;
		Assert.That(SampleHistoryPersistence.Move(manifest, document, sample, destination, mode, out _), Is.True);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(destination));
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(document.AudioRevision, Is.EqualTo(audioRevision));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
		var loaded = SongDocumentStorage.Load(manifest);
		Assert.That(((SampleDefinition)loaded.Objects[sample.Id]).Asset, Is.EqualTo(sample.Asset));
		Assert.That(((SampleDefinition)loaded.Objects[owned.Id]).Asset!.IsLinked, Is.False);
		if (kind != "packed")
			Assert.That(SongDocumentStorage.DetectJsonPathMode(manifest), Is.EqualTo(mode));
		else
		{
			using var archive = ZipFile.OpenRead(manifest);
			Assert.That(archive.Entries.Count, Is.EqualTo(2));
		}
		var after = SongHistorySnapshot.Capture(document, manifestPath: manifest);
		var restored = before.Materialize(document);
		SampleHistoryPersistence.Commit(manifest, document, restored, before, [sample.Id], mode);
		Assert.That(((SampleDefinition)restored.Objects[sample.Id]).Asset!.FullPath, Is.EqualTo(source));
		var redone = after.Materialize(restored);
		SampleHistoryPersistence.Commit(manifest, restored, redone, after, [sample.Id], mode);
		var linked = (SampleDefinition)redone.Objects[sample.Id];
		Assert.That(linked.Asset!.IsLinked, Is.True);
		Assert.That(linked.Asset.FullPath, Is.EqualTo(destination));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
	}

	[TestCase("relative")]
	[TestCase("packed")]
	public void LinkedMoveUsesRetainedBytesWhenOriginalChangedAndNeverRewritesOriginal(string kind)
	{
		using var tree = new Tree();
		string manifest = tree.PathOf(kind == "packed" ? "song/song.hm" : "song/song.hm.json");
		string source = tree.PathOf("library/tone.wav");
		string destination = tree.PathOf("other/moved.wav");
		byte[] bytes = WriteWave(source);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		SongDocumentStorage.Save(manifest, document, JsonAssetPathMode.Relative);
		File.WriteAllBytes(source, [1, 2, 3]);
		Assert.That(SampleHistoryPersistence.Move(manifest, document, sample, destination,
			JsonAssetPathMode.Relative, out _), Is.True);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void PackedLinkedMoveFailureDoesNotPublishLiveStateOrReplacePackage()
	{
		using var tree = new Tree();
		string manifest = tree.PathOf("song.hm");
		string source = tree.PathOf("library/tone.wav");
		string otherSource = tree.PathOf("library/other.wav");
		string destination = tree.PathOf("moved.wav");
		byte[] bytes = WriteWave(source);
		WriteWave(otherSource);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		var other = AddLink(document, otherSource);
		SongDocumentStorage.Save(manifest, document);
		byte[] saved = File.ReadAllBytes(manifest);
		var original = sample.Asset;
		uint revision = document.DocumentRevision;
		File.WriteAllBytes(otherSource, [1, 2, 3]);
		var failure = Assert.Throws<InvalidOperationException>(() => SampleHistoryPersistence.Move(manifest, document, sample, destination,
			JsonAssetPathMode.Relative, out _))!;
		Assert.That(SampleHistoryPersistence.DescribeMoveFailure(failure, sample.Id), Is.EqualTo(
			$"There is a problem with another sample.\n\nSample: {other.Name} (Object ID {other.Id})\nProblem: {failure.Message}"));
		Assert.That(SampleHistoryPersistence.DescribeMoveFailure(failure, other.Id), Is.EqualTo(failure.Message));
		Assert.That(sample.Asset, Is.SameAs(original));
		Assert.That(sample.AuthoredPlacement, Is.Null);
		Assert.That(document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(saved));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes)); // verified publication is retained on later failure
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PackedLinkedMoveDestinationAuthorizationProtectsSharedReferences(bool referenced)
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Native overwrite acquisition unavailable.");
		using var tree = new Tree();
		string manifest = tree.PathOf("song.hm");
		string source = tree.PathOf("library/tone.wav");
		string destination = tree.PathOf("other.wav");
		byte[] bytes = WriteWave(source);
		WriteWave(destination);
		// Keep destination decodable but with a distinct exact encoding.
		byte[] previous = File.ReadAllBytes(destination);
		previous[^1] = 1;
		File.WriteAllBytes(destination, previous);
		var document = new SongDocument();
		var sample = AddLink(document, source);
		document.Add(SampleDefinition.CreateImported(document.AllocateObjectId(), "Owned", "owned.wav", bytes));
		if (referenced)
			AddLink(document, destination);
		SongDocumentStorage.Save(manifest, document);
		byte[] saved = File.ReadAllBytes(manifest);
		if (referenced)
		{
			Assert.Throws<IOException>(() => SampleHistoryPersistence.PrepareMove(manifest, document, sample, destination,
				JsonAssetPathMode.Relative, allowOverwrite: true));
			Assert.That(File.ReadAllBytes(destination), Is.EqualTo(previous));
			Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(saved));
			return;
		}
		var prepared = SampleHistoryPersistence.PrepareMove(manifest, document, sample, destination,
			JsonAssetPathMode.Relative, allowOverwrite: true);
		Assert.That(prepared.RequiresOverwriteConfirmation, Is.True);
		Assert.Throws<InvalidOperationException>(() => SampleHistoryPersistence.CommitMove(manifest, document, prepared,
			JsonAssetPathMode.Relative, reuseConfirmed: false, out _));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(previous));
		Assert.That(SampleHistoryPersistence.CommitMove(manifest, document, prepared,
			JsonAssetPathMode.Relative, reuseConfirmed: true, out _), Is.True);
		Assert.That(sample.Asset!.IsLinked, Is.True);
		Assert.That(sample.Asset.FullPath, Is.EqualTo(destination));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes));
	}
}
