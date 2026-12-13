using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class UnpackedSamplePlacementPlanTests
{
	[Test]
	public void PendingAssetsGetIndependentDeterministicNamesWithoutWritesOrPublication()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		var document = new SongDocument();
		var first = Pending(document, "bell.wav", 1);
		var second = Pending(document, "bell.wav", 2);
		uint revision = document.DocumentRevision;
		var firstEncoding = first.PendingAsset;
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative);
		Assert.That(plan.Placements.Select(p => p.StoredPath), Is.EqualTo(new[]
		{
			"song.hm.json.pcm/bell.wav", "song.hm.json.pcm/bell-2.wav",
		}));
		Assert.That(plan.Placements.Select(p => p.Kind), Is.All.EqualTo(SamplePlacementKind.WritePending));
		Assert.That(plan.Placements[0].PendingEncoding, Is.SameAs(firstEncoding));
		Assert.That(plan.Placements[0].TargetAsset.Sha256, Is.EqualTo(firstEncoding!.Sha256));
		Assert.That(first.Asset, Is.Null);
		Assert.That(second.Asset, Is.Null);
		Assert.That(first.PendingAsset, Is.SameAs(firstEncoding));
		Assert.That(document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.Empty);
	}

	[Test]
	public void TwoSongsPlanSeparateDirectories()
	{
		using var tree = new TemporaryTree();
		var document = new SongDocument();
		Pending(document, "bell.wav", 1);
		var a = UnpackedSamplePlacementPlan.Create(tree.Layout("one.hm.json"), document, JsonAssetPathMode.Relative);
		var b = UnpackedSamplePlacementPlan.Create(tree.Layout("two.hm.json"), document, JsonAssetPathMode.Relative);
		Assert.That(a.Placements[0].StoredPath, Is.EqualTo("one.hm.json.pcm/bell.wav"));
		Assert.That(b.Placements[0].StoredPath, Is.EqualTo("two.hm.json.pcm/bell.wav"));
		Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.Empty);
	}

	[Test]
	public void ExistingFileAndDirectoryCollisionsAreReservedWithoutOverwrite()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		string existing = tree.Write(Path.Combine(layout.OwnedDirectory, "bell.wav"), 7);
		Directory.CreateDirectory(Path.Combine(layout.OwnedDirectory, "bell-2.wav"));
		var document = new SongDocument();
		Pending(document, "bell.wav", 1);
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative);
		Assert.That(plan.Placements[0].StoredPath, Is.EqualTo("song.hm.json.pcm/bell-3.wav"));
		Assert.That(File.ReadAllBytes(existing), Is.EqualTo(new byte[] { 7 }));
		Assert.That(Directory.GetFileSystemEntries(layout.OwnedDirectory), Has.Length.EqualTo(2));
	}

	[Test]
	public void CollisionWithNumberedLeafAdvancesSuffixWithoutChangingAvailableName()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		tree.Write(Path.Combine(layout.OwnedDirectory, "tone-2.wav"), 1);
		tree.Write(Path.Combine(layout.OwnedDirectory, "tone-3.wav"), 2);
		var document = new SongDocument();
		Pending(document, "tone-2.wav", 3);
		Pending(document, "other-7.wav", 4);
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative);
		Assert.That(plan.Placements.Select(p => p.StoredPath), Is.EqualTo(new[]
		{
			"song.hm.json.pcm/tone-4.wav", "song.hm.json.pcm/other-7.wav",
		}));
	}

	[Test]
	public void KnownLegacySourcesCopyWithHierarchyAndSharedReferenceButNeverMutateSource()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		string oldPath = tree.Write(Path.Combine(layout.LegacyDirectory, "bells", "tone.wav"), 9);
		var document = new SongDocument();
		var first = Persisted(document, oldPath);
		var second = Persisted(document, oldPath);
		var original = first.Asset;
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative, layout);
		Assert.That(plan.Placements.Select(p => p.Kind), Is.All.EqualTo(SamplePlacementKind.CopyPersisted));
		Assert.That(plan.Placements.Select(p => p.StoredPath), Is.All.EqualTo("song.hm.json.pcm/bells/tone.wav"));
		Assert.That(plan.Placements[0].TargetAsset, Is.SameAs(plan.Placements[1].TargetAsset));
		Assert.That(first.Asset, Is.SameAs(original));
		Assert.That(second.Asset!.FullPath, Is.EqualTo(oldPath));
		Assert.That(File.ReadAllBytes(oldPath), Is.EqualTo(new byte[] { 9 }));
		Assert.That(Directory.Exists(layout.OwnedDirectory), Is.False);
	}

	[Test]
	public void UnknownSourceProvenanceDoesNotInferLegacyOwnership()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		string path = tree.Write(Path.Combine(layout.LegacyDirectory, "tone.wav"), 1);
		var document = new SongDocument();
		Persisted(document, path);
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative);
		Assert.That(plan.Placements[0].Kind, Is.EqualTo(SamplePlacementKind.Preserve));
		Assert.That(plan.Placements[0].StoredPath, Is.EqualTo("pcm/tone.wav"));
	}

	[Test]
	public void SaveAsCopiesKnownOwnedAssetsButPreservesExternalReferences()
	{
		using var tree = new TemporaryTree();
		var old = tree.Layout("old.hm.json");
		var target = tree.Layout("new.hm.json");
		var document = new SongDocument();
		string owned = tree.Write(Path.Combine(old.OwnedDirectory, "nested", "tone.wav"), 1);
		string external = tree.Write(Path.Combine(tree.Root, "assets", "other.wav"), 2);
		Persisted(document, owned);
		Persisted(document, external);
		var plan = UnpackedSamplePlacementPlan.Create(target, document, JsonAssetPathMode.Relative, old);
		Assert.That(plan.Placements[0].Kind, Is.EqualTo(SamplePlacementKind.CopyPersisted));
		Assert.That(plan.Placements[0].StoredPath, Is.EqualTo("new.hm.json.pcm/nested/tone.wav"));
		Assert.That(plan.Placements[1].Kind, Is.EqualTo(SamplePlacementKind.Preserve));
		Assert.That(plan.Placements[1].TargetAsset.FullPath, Is.EqualTo(external));
		Assert.That(File.Exists(owned), Is.True);
		Assert.That(Directory.Exists(target.OwnedDirectory), Is.False);
	}

	[Test]
	public void ExistingOwnedReferenceKeepsLocationAndHashIsDetachedUntilCommit()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		string path = tree.Write(Path.Combine(layout.OwnedDirectory, "tone.wav"), 1);
		var document = new SongDocument();
		var sample = new SampleDefinition(document.AllocateObjectId(), "Tone", new ExternalAssetReference(path));
		document.Add(sample);
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative, layout);
		Assert.That(plan.Placements[0].Kind, Is.EqualTo(SamplePlacementKind.Preserve));
		Assert.That(plan.Placements[0].TargetAsset.FullPath, Is.EqualTo(path));
		Assert.That(plan.Placements[0].TargetAsset.Sha256, Is.EqualTo(ExternalAssetIntegrity.ComputeSha256(path)));
		Assert.That(sample.Asset!.Sha256, Is.Null);
	}

	[TestCase(JsonAssetPathMode.Relative)]
	[TestCase(JsonAssetPathMode.Absolute)]
	public void SameOwnedRootThroughDifferentManifestDirectoryAliasesIsPreserved(JsonAssetPathMode mode)
	{
		if (!OperatingSystem.IsLinux())
			Assert.Ignore("Requires unprivileged directory symlink creation.");
		using var tree = new TemporaryTree();
		string real = Path.Combine(tree.Root, "real");
		string alias = Path.Combine(tree.Root, "alias");
		Directory.CreateDirectory(real);
		Directory.CreateSymbolicLink(alias, real);
		var source = new UnpackedSampleStorageLayout(Path.Combine(real, "song.hm.json"));
		var target = new UnpackedSampleStorageLayout(Path.Combine(alias, "song.hm.json"));
		string original = tree.Write(Path.Combine(source.OwnedDirectory, "nested", "tone.wav"), 1);
		var document = new SongDocument();
		var sample = Persisted(document, original);
		Assert.That(UnpackedSamplePlacementPlan.GetExternalCopyCandidates(target, document, source), Is.Empty);
		var plan = UnpackedSamplePlacementPlan.Create(target, document, mode, source);
		var placement = plan.Placements.Single();
		string rebased = Path.Combine(target.OwnedDirectory, "nested", "tone.wav");
		Assert.That(placement.Kind, Is.EqualTo(SamplePlacementKind.Preserve));
		Assert.That(placement.TargetAsset.FullPath, Is.EqualTo(rebased));
		Assert.That(placement.StoredPath, Is.EqualTo(mode == JsonAssetPathMode.Relative
			? "song.hm.json.pcm/nested/tone.wav" : rebased));
		Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
		Assert.That(Directory.GetFiles(source.OwnedDirectory, "*", SearchOption.AllDirectories),
			Is.EqualTo(new[] { original }));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ExistingIntendedDestinationReusedOnlyForSamePhysicalFile(bool hardLink)
	{
		if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
			Assert.Ignore("Fixture uses native hard-link support.");
		using var tree = new TemporaryTree();
		var source = tree.Layout("original.hm.json");
		var target = tree.Layout("target.hm.json");
		string original = tree.Write(Path.Combine(source.OwnedDirectory, "tone.wav"), 7);
		string intended = Path.Combine(target.OwnedDirectory, "tone.wav");
		Directory.CreateDirectory(target.OwnedDirectory);
		if (hardLink)
		{
			var probe = NativeStorageFile.Inspect(original);
			Assert.That(probe.Status, Is.EqualTo(NativeStorageStatus.Success));
			Assert.That(NativeStorageFile.TryCreateHardLink(original, intended, probe.Information!.Value.Identity).Status,
				Is.EqualTo(NativeStorageStatus.Success));
		}
		else
			File.Copy(original, intended);
		var document = new SongDocument();
		Persisted(document, original);
		var placement = UnpackedSamplePlacementPlan.Create(target, document, JsonAssetPathMode.Relative, source).Placements.Single();
		Assert.That(placement.Kind, Is.EqualTo(hardLink ? SamplePlacementKind.Preserve : SamplePlacementKind.CopyPersisted));
		Assert.That(placement.TargetAsset.FullPath, Is.EqualTo(hardLink ? intended : Path.Combine(target.OwnedDirectory, "tone-2.wav")));
		Assert.That(Directory.GetFiles(target.OwnedDirectory), Is.EqualTo(new[] { intended }));
	}

	[Test]
	public void RelativeExternalPathOutsideNewDirectoryIsRefusedButAbsoluteIsPreserved()
	{
		using var tree = new TemporaryTree();
		string path = tree.Write(Path.Combine(tree.Root, "library", "tone.wav"), 1);
		var target = new UnpackedSampleStorageLayout(Path.Combine(tree.Root, "songs", "song.hm.json"));
		var document = new SongDocument();
		Persisted(document, path);
		Assert.Throws<InvalidOperationException>(() =>
			UnpackedSamplePlacementPlan.Create(target, document, JsonAssetPathMode.Relative));
		var plan = UnpackedSamplePlacementPlan.Create(target, document, JsonAssetPathMode.Absolute);
		Assert.That(plan.Placements[0].Kind, Is.EqualTo(SamplePlacementKind.Preserve));
		Assert.That(plan.Placements[0].StoredPath, Is.EqualTo(path));
		Assert.That(Directory.Exists(target.ManifestDirectory), Is.False);
	}

	[Test]
	public void ArchiveExtractionMapsPcmPrefixAndPreservesOtherHierarchy()
	{
		using var tree = new TemporaryTree();
		string archivePath = Path.Combine(tree.Root, "source.hm");
		using (ZipArchive zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
		{
			using (Stream stream = zip.CreateEntry("pcm/bells/tone.wav").Open()) stream.WriteByte(1);
			using (Stream stream = zip.CreateEntry("custom/drums.wav").Open()) stream.WriteByte(2);
		}
		var layout = tree.Layout("song.hm.json");
		var document = new SongDocument();
		Persisted(document, HeresyModulePath.MakeSyntheticPath(archivePath, "pcm/bells/tone.wav"));
		Persisted(document, HeresyModulePath.MakeSyntheticPath(archivePath, "custom/drums.wav"));
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative);
		Assert.That(plan.Placements.Select(p => p.Kind), Is.All.EqualTo(SamplePlacementKind.CopyPersisted));
		Assert.That(plan.Placements.Select(p => p.StoredPath), Is.EqualTo(new[]
		{
			"song.hm.json.pcm/bells/tone.wav", "song.hm.json.pcm/custom/drums.wav",
		}));
		Assert.That(Directory.Exists(layout.OwnedDirectory), Is.False);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void StrictPersistedVerificationRefusesChangedOrMissingSource(bool missing)
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		string path = tree.Write(Path.Combine(layout.LegacyDirectory, "tone.wav"), 1);
		var document = new SongDocument();
		var sample = Persisted(document, path);
		var old = sample.Asset;
		Pending(document, "other.wav", 2);
		if (missing) File.Delete(path);
		else File.WriteAllBytes(path, [3]);
		Assert.That(() => UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative, layout),
			Throws.Exception);
		Assert.That(sample.Asset, Is.SameAs(old));
		Assert.That(Directory.Exists(layout.OwnedDirectory), Is.False);
	}

	[Test]
	public void DestinationManifestCannotAlsoBeAnAsset()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		tree.Write(layout.ManifestPath, 1);
		var document = new SongDocument();
		Persisted(document, layout.ManifestPath);
		Assert.Throws<InvalidOperationException>(() =>
			UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative));
		Assert.That(File.ReadAllBytes(layout.ManifestPath), Is.EqualTo(new byte[] { 1 }));
	}

	[Test]
	public void FileAncestorInPlannedHierarchyIsNotTreatedAsAvailable()
	{
		using var tree = new TemporaryTree();
		var layout = tree.Layout("song.hm.json");
		tree.Write(Path.Combine(layout.OwnedDirectory, "bells"), 1);
		string path = tree.Write(Path.Combine(layout.LegacyDirectory, "bells", "tone.wav"), 2);
		var document = new SongDocument();
		Persisted(document, path);
		Assert.Throws<IOException>(() =>
			UnpackedSamplePlacementPlan.Create(layout, document, JsonAssetPathMode.Relative, layout));
		Assert.That(File.Exists(path), Is.True);
	}

	private static SampleDefinition Pending(SongDocument document, string name, byte value)
	{
		// Placement operates on already-owned payloads, independent of codec
		// validity. Construct the PCM and encoding explicitly for this fixture.
		var sample = new SampleDefinition(document.AllocateObjectId(), name,
			new ExternalAssetReference(Path.Combine(Path.GetTempPath(), name)));
		sample.SetImportedData(new SamplePcmData(8000, 1, [0f]), new PendingSampleAsset(name, [value]));
		document.Add(sample);
		return sample;
	}

	private static SampleDefinition Persisted(SongDocument document, string path)
	{
		var sample = new SampleDefinition(document.AllocateObjectId(), Path.GetFileName(path),
			ExternalAssetIntegrity.CreateReference(path));
		document.Add(sample);
		return sample;
	}

	private sealed class TemporaryTree : IDisposable
	{
		public TemporaryTree()
		{
			Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
				"heresy-placement-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
		}

		public string Root { get; }
		public UnpackedSampleStorageLayout Layout(string name) => new(Path.Combine(Root, name));
		public string Write(string path, byte value)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllBytes(path, [value]);
			return path;
		}
		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
