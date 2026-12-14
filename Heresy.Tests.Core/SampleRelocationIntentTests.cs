using System;
using System.IO;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleRelocationIntentTests
{
	[Test]
	public void ExplicitPendingDestinationIsReservedBeforeAutomaticAllocation()
	{
		using var tree = new TemporaryTree();
		var first = tree.Pending("tone.wav", 1);
		var moving = tree.Pending("tone.wav", 2);
		string destination = Path.Combine(tree.Layout.OwnedDirectory, "tone.wav");
		var pcm = moving.PcmData;
		var encoding = moving.PendingAsset;
		uint revision = tree.Document.DocumentRevision;
		var intent = tree.Intent(moving, destination);
		var plan = tree.Plan(intent);
		Assert.That(plan.Placements[0].StoredPath, Is.EqualTo("song.hm.json.pcm/tone-2.wav"));
		Assert.That(plan.Placements[1].Kind, Is.EqualTo(SamplePlacementKind.WriteRelocated));
		Assert.That(plan.Placements[1].TargetAsset.FullPath, Is.EqualTo(destination));
		Assert.That(plan.Placements[1].RelocationEncoding, Is.SameAs(encoding));
		Assert.That(moving.PendingAsset, Is.SameAs(encoding));
		Assert.That(moving.RetainedEncoding, Is.SameAs(encoding));
		Assert.That(moving.PcmData, Is.SameAs(pcm));
		Assert.That(moving.Asset, Is.Null);
		Assert.That(first.Asset, Is.Null);
		Assert.That(tree.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.Empty);
	}

	[TestCase("matching")]
	[TestCase("changed")]
	[TestCase("missing")]
	public void ExplicitPersistedMoveUsesRetainedEncodingWithoutReadingOriginalAsAuthority(string state)
	{
		using var tree = new TemporaryTree();
		var moving = tree.Persisted("tone.wav", 1);
		var asset = moving.Asset!;
		var encoding = moving.RetainedEncoding;
		if (state == "changed") File.WriteAllBytes(asset.FullPath, [9]);
		if (state == "missing") File.Delete(asset.FullPath);
		string destination = Path.Combine(tree.Layout.OwnedDirectory, "nested", "new.wav");
		var intent = tree.Intent(moving, destination);
		var placement = tree.Plan(intent).Placements.Single();
		Assert.That(placement.SourceAsset, Is.SameAs(asset));
		Assert.That(placement.PendingEncoding, Is.Null);
		Assert.That(placement.RelocationEncoding, Is.SameAs(encoding));
		Assert.That(placement.RelocationEncoding!.Bytes.ToArray(), Is.EqualTo(new byte[] { 1 }));
		Assert.That(placement.TargetAsset.Sha256, Is.EqualTo(encoding!.Sha256));
		Assert.That(placement.StoredPath, Is.EqualTo("song.hm.json.pcm/nested/new.wav"));
		Assert.That(moving.Asset, Is.SameAs(asset));
		Assert.That(moving.PendingAsset, Is.Null);
		Assert.That(File.Exists(destination), Is.False);
		Assert.That(Directory.Exists(Path.GetDirectoryName(destination)), Is.False);
		Assert.That(File.Exists(asset.FullPath), Is.EqualTo(state != "missing"));
		if (state != "missing")
			Assert.That(File.ReadAllBytes(asset.FullPath), Is.EqualTo(new byte[] { state == "changed" ? (byte)9 : (byte)1 }));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void OtherPersistedSourcesStillRequireStrictVerification(bool missing)
	{
		using var tree = new TemporaryTree();
		var moving = tree.Persisted("tone.wav", 1);
		var other = tree.Persisted("other.wav", 2);
		if (missing) File.Delete(other.Asset!.FullPath);
		else File.WriteAllBytes(other.Asset!.FullPath, [3]);
		var intent = tree.Intent(moving, Path.Combine(tree.Root, "new.wav"));
		Assert.That(() => tree.Plan(intent), Throws.Exception);
		Assert.That(File.Exists(intent.TargetAsset.FullPath), Is.False);
	}

	[TestCase("same bytes")]
	[TestCase("different bytes")]
	[TestCase("directory")]
	public void ExistingDistinctDestinationIsNeverImplicitlyReused(string kind)
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		string destination = Path.Combine(tree.Root, "new.wav");
		if (kind == "directory") Directory.CreateDirectory(destination);
		else File.WriteAllBytes(destination, [kind == "same bytes" ? (byte)1 : (byte)2]);
		Assert.Throws<IOException>(() => tree.Intent(moving, destination));
		Assert.That(moving.Asset, Is.Null);
		if (kind != "directory")
			Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { kind == "same bytes" ? (byte)1 : (byte)2 }));
	}

	[Test]
	public void ExactCurrentVerifiedPathIsNoOp()
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Native regular-file verification is implemented on Windows and Linux.");
		using var tree = new TemporaryTree();
		var moving = tree.Persisted("tone.wav", 1);
		var intent = tree.Intent(moving, moving.Asset!.FullPath);
		Assert.That(intent.IsNoOp, Is.True);
		Assert.Throws<InvalidOperationException>(() => tree.Plan(intent));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SamePathMissingIsRecoveryButChangedBytesCannotBeOverwritten(bool missing)
	{
		using var tree = new TemporaryTree();
		var moving = tree.Persisted("tone.wav", 1);
		string path = moving.Asset!.FullPath;
		if (missing) File.Delete(path);
		else File.WriteAllBytes(path, [2]);
		if (missing)
		{
			var intent = tree.Intent(moving, path);
			Assert.That(intent.RestoresMissingFile, Is.True);
			Assert.That(intent.IsNoOp, Is.False);
			Assert.Throws<InvalidOperationException>(() => tree.Plan(intent));
		}
		else Assert.Throws<IOException>(() => tree.Intent(moving, path));
		Assert.That(File.Exists(path), Is.EqualTo(!missing));
		if (!missing) Assert.That(File.ReadAllBytes(path), Is.EqualTo(new byte[] { 2 }));
	}

	[Test]
	public void RelativeModeCannotEscapeManifestDirectory()
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		string destination = Path.Combine(Path.GetDirectoryName(tree.Root)!, Guid.NewGuid().ToString("N") + ".wav");
		Assert.Throws<InvalidOperationException>(() => tree.Intent(moving, destination));
		var absolute = tree.Intent(moving, destination, JsonAssetPathMode.Absolute);
		Assert.That(absolute.StoredPath, Is.EqualTo(destination));
		Assert.That(absolute.PhysicalDestination, Is.EqualTo(destination));
		Assert.That(File.Exists(destination), Is.False);
	}

	[TestCase("new.flac")]
	[TestCase("new.hm")]
	[TestCase("new.hm.json")]
	[TestCase("folder/../new.wav")]
	[TestCase("packed.hm/new.wav")]
	public void UnsafeOrMismatchedExplicitPathsAreRejected(string relative)
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		string destination = Path.Combine(tree.Root, relative.Replace('/', Path.DirectorySeparatorChar));
		Assert.That(() => tree.Intent(moving, destination), Throws.Exception);
		Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.Empty);
	}

	[Test]
	public void NewCollisionAfterIntentCreationIsRejectedOnPlanning()
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		string destination = Path.Combine(tree.Root, "new.wav");
		var intent = tree.Intent(moving, destination);
		File.WriteAllBytes(destination, [7]);
		Assert.Throws<IOException>(() => tree.Plan(intent));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 7 }));
	}

	[Test]
	public void ReplacedPayloadInvalidatesIntent()
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		var intent = tree.Intent(moving, Path.Combine(tree.Root, "new.wav"));
		moving.SetImportedData(new SamplePcmData(8000, 1, [0f]), new PendingSampleAsset("tone.wav", [2]));
		Assert.Throws<InvalidOperationException>(() => tree.Plan(intent));
	}

	[Test]
	public void UnhydratedSampleCannotInventAnAuthoritativeEncoding()
	{
		using var tree = new TemporaryTree();
		string path = Path.Combine(tree.Root, "tone.wav");
		File.WriteAllBytes(path, [1]);
		var sample = new SampleDefinition(tree.Document.AllocateObjectId(), "Tone", ExternalAssetIntegrity.CreateReference(path));
		tree.Document.Add(sample);
		Assert.Throws<InvalidOperationException>(() => tree.Intent(sample, Path.Combine(tree.Root, "new.wav")));
	}

	[Test]
	public void ExplicitDirectoryAliasIsResolvedAndRetargetingInvalidatesIntent()
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		string target = Path.Combine(tree.Root, "real");
		string alias = Path.Combine(tree.Root, "alias");
		Directory.CreateDirectory(target);
		try
		{
			Directory.CreateSymbolicLink(alias, target);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
		{
			Assert.Ignore("Directory symbolic links are unavailable: " + ex.Message);
		}
		var intent = tree.Intent(moving, Path.Combine(alias, "new.wav"));
		Assert.That(intent.PhysicalDestination, Is.EqualTo(Path.Combine(target, "new.wav")));
		Assert.That(intent.TargetAsset.FullPath, Is.EqualTo(Path.Combine(alias, "new.wav")));
		Assert.That(intent.DestinationThroughOwnedAlias, Is.False);
		Assert.That(Directory.GetFileSystemEntries(target), Is.Empty);
		string other = Path.Combine(tree.Root, "other");
		Directory.CreateDirectory(other);
		Directory.Delete(alias);
		Directory.CreateSymbolicLink(alias, other);
		Assert.Throws<IOException>(() => intent.ValidateCurrent(tree.Layout, tree.Document, JsonAssetPathMode.Relative));
	}

	[Test]
	public void DistinctHardLinkNameIsNotAnImplicitNoOp()
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Native hard links are implemented on Windows and Linux.");
		using var tree = new TemporaryTree();
		var moving = tree.Persisted("tone.wav", 1);
		string source = moving.Asset!.FullPath;
		string destination = Path.Combine(tree.Root, "new.wav");
		var probe = NativeStorageFile.Inspect(source);
		Assert.That(probe.Status, Is.EqualTo(NativeStorageStatus.Success));
		var link = NativeStorageFile.TryCreateHardLink(source, destination, probe.Information!.Value.Identity);
		Assert.That(link.Status, Is.EqualTo(NativeStorageStatus.Success));
		Assert.Throws<IOException>(() => tree.Intent(moving, destination));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 1 }));
		Assert.That(File.Exists(source), Is.True);
	}

	[Test]
	public void ExplicitIntentCannotBeUsedForSaveAsOrAnotherDocument()
	{
		using var tree = new TemporaryTree();
		var moving = tree.Pending("tone.wav", 1);
		var intent = tree.Intent(moving, Path.Combine(tree.Root, "new.wav"));
		var other = new UnpackedSampleStorageLayout(Path.Combine(tree.Root, "other.hm.json"));
		Assert.Throws<InvalidOperationException>(() =>
			UnpackedSamplePlacementPlan.Create(other, tree.Document, JsonAssetPathMode.Relative,
				tree.Layout, tree.Root, intent));
		Assert.Throws<InvalidOperationException>(() =>
			UnpackedSamplePlacementPlan.Create(tree.Layout, new SongDocument(), JsonAssetPathMode.Relative,
				tree.Layout, tree.Root, intent));
		Assert.Throws<InvalidOperationException>(() =>
			UnpackedSamplePlacementPlan.Create(tree.Layout, tree.Document, JsonAssetPathMode.Relative,
				null, tree.Root, intent));
	}

	private sealed class TemporaryTree : IDisposable
	{
		public TemporaryTree()
		{
			Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
				"heresy-relocation-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
			Layout = new(Path.Combine(Root, "song.hm.json"));
		}

		public string Root { get; }
		public UnpackedSampleStorageLayout Layout { get; }
		public SongDocument Document { get; } = new();

		public SampleDefinition Pending(string name, byte value)
		{
			var sample = new SampleDefinition(Document.AllocateObjectId(), name,
				new ExternalAssetReference(Path.Combine(Root, name)));
			sample.SetImportedData(new SamplePcmData(8000, 1, [0f]), new PendingSampleAsset(name, [value]));
			Document.Add(sample);
			return sample;
		}

		public SampleDefinition Persisted(string name, byte value)
		{
			var sample = Pending(name, value);
			string path = Path.Combine(Layout.OwnedDirectory, name);
			Directory.CreateDirectory(Layout.OwnedDirectory);
			File.WriteAllBytes(path, [value]);
			sample.MarkAssetPersisted(ExternalAssetIntegrity.CreateReference(path));
			return sample;
		}

		public SampleRelocationIntent Intent(SampleDefinition sample, string path,
			JsonAssetPathMode mode = JsonAssetPathMode.Relative)
			=> SampleRelocationIntent.Create(Layout, Document, sample, mode, path);

		public UnpackedSamplePlacementPlan Plan(SampleRelocationIntent intent)
			=> UnpackedSamplePlacementPlan.Create(Layout, Document, JsonAssetPathMode.Relative,
				Layout, Root, intent);

		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
