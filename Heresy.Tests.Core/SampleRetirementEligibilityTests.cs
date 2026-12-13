using System;
using System.IO;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleRetirementEligibilityTests
{
	[Test]
	public void SoleOwnedSourceIsEligibleWithoutChangingFilesOrDocument()
	{
		using var tree = new TemporarySong();
		var before = File.ReadAllBytes(tree.Layout.ManifestPath);
		var asset = tree.Sample.Asset;
		uint revision = tree.Document.DocumentRevision;
		var assessment = tree.Assess();
		Assert.That(assessment.Status, Is.EqualTo(SampleRetirementStatus.Eligible), assessment.Diagnostic);
		Assert.That(assessment.PhysicalPath, Is.EqualTo(tree.Source));
		Assert.That(assessment.Identity, Is.EqualTo(NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity));
		Assert.That(File.ReadAllBytes(tree.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(tree.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(tree.Sample.Asset, Is.SameAs(asset));
		Assert.That(tree.Document.DocumentRevision, Is.EqualTo(revision));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SharedLiveOrSavedReferencePreventsRetirement(bool savedOnly)
	{
		using var tree = new TemporarySong();
		var second = tree.AddReference(tree.Source);
		if (savedOnly)
		{
			SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
			tree.Document.Remove(second.Id);
		}
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Shared));
		Assert.That(File.Exists(tree.Source), Is.True);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NeighbourOrExplicitKnownManifestPreventsRetirement(bool elsewhere)
	{
		using var tree = new TemporarySong();
		string directory = elsewhere ? Path.Combine(tree.Root, "elsewhere") : tree.Root;
		string manifest = Path.Combine(directory, "neighbour.hm.json");
		var other = new SongDocument();
		other.Add(new SampleDefinition(other.AllocateObjectId(), "Shared",
			ExternalAssetIntegrity.CreateReference(tree.Source)));
		SongDocumentStorage.Save(manifest, other, JsonAssetPathMode.Absolute);
		Assert.That(tree.Assess(elsewhere ? new[] { manifest } : null).Status,
			Is.EqualTo(SampleRetirementStatus.Shared));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PackedNeighbourOrKnownPackageLinkPreventsRetirement(bool elsewhere)
	{
		using var tree = new TemporarySong();
		string directory = elsewhere ? Path.Combine(tree.Root, "elsewhere") : tree.Root;
		string package = Path.Combine(directory, "neighbour.hm");
		var other = new SongDocument();
		other.Add(new SampleDefinition(other.AllocateObjectId(), "Shared",
			ExternalAssetIntegrity.CreateReference(tree.Source) with { IsLinked = true }));
		SongDocumentStorage.Save(package, other);
		Assert.That(tree.Assess(elsewhere ? new[] { package } : null).Status,
			Is.EqualTo(SampleRetirementStatus.Shared));
		var identity = NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity;
		// Remove the current song's own reference to isolate packed discovery.
		tree.Document.Remove(tree.Sample.Id);
		SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
		Assert.Throws<IOException>(() => SampleOverwriteProtection.RequireUnreferenced(
			tree.Layout, tree.Document, tree.Source, identity, elsewhere ? new[] { package } : null));
		Assert.That(File.ReadAllBytes(tree.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void DistinctOwnedFileWithEqualBytesDoesNotBlockRetirement()
	{
		using var tree = new TemporarySong();
		string other = Path.Combine(tree.Layout.OwnedDirectory, "other.wav");
		File.Copy(tree.Source, other);
		tree.AddReference(other);
		SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Eligible));
	}

	[Test]
	public void AdditionalHardLinkMakesOwnershipUncertainEvenWithoutKnownReference()
	{
		using var tree = new TemporarySong();
		string alias = Path.Combine(tree.Root, "alias.wav");
		var identity = NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity;
		var linked = NativeStorageFile.TryCreateHardLink(tree.Source, alias, identity);
		Assert.That(linked.Status, Is.EqualTo(NativeStorageStatus.Success), linked.ToString());
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Shared));
	}

	[TestCase("pcm")]
	[TestCase("external")]
	public void LegacyAndExternalSourcesAreCopyOnly(string directory)
	{
		using var tree = new TemporarySong();
		string outside = Path.Combine(tree.Root, directory, "tone.wav");
		Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
		File.Copy(tree.Source, outside);
		tree.Sample.Asset = ExternalAssetIntegrity.CreateReference(outside);
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.NotOwned));
	}

	[Test]
	public void MissingSourceIsNotEligible()
	{
		using var tree = new TemporarySong();
		File.Delete(tree.Source);
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Uncertain));
	}

	[Test]
	public void UnreadableOrMalformedNeighbourManifestDeniesRetirement()
	{
		using var tree = new TemporarySong();
		File.WriteAllText(Path.Combine(tree.Root, "broken.hm.json"), "not JSON");
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Uncertain));
	}

	[TestCase("tone.wav", false, SampleRetirementStatus.Uncertain)]
	[TestCase("tone.wav", true, SampleRetirementStatus.Uncertain)]
	[TestCase("TONE.WAV", false, SampleRetirementStatus.Uncertain)]
	[TestCase("other.wav", false, SampleRetirementStatus.Eligible)]
	[TestCase("other.wav", true, SampleRetirementStatus.Eligible)]
	[TestCase("tone.mp3", false, SampleRetirementStatus.Eligible)]
	public void MissingReferenceBlocksRetirementOnlyForMatchingLeafName(
		string fileName, bool savedOnly, SampleRetirementStatus expected)
	{
		using var tree = new TemporarySong();
		string missing = Path.Combine(tree.Root, fileName);
		File.WriteAllBytes(missing, [4]);
		var reference = tree.AddReference(missing);
		SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
		File.Delete(missing);
		if (savedOnly)
			tree.Document.Remove(reference.Id);
		var assessment = tree.Assess();
		Assert.That(assessment.Status, Is.EqualTo(expected), assessment.Diagnostic);
		Assert.That(File.Exists(tree.Source), Is.True);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ExistingDifferentLeafAliasStillPreventsRetirement(bool useSymbolicLink)
	{
		using var tree = new TemporarySong();
		if (useSymbolicLink && !OperatingSystem.IsLinux())
			Assert.Ignore("Symlink creation is not always authorized on Windows.");
		string alias = Path.Combine(tree.Root, "different.wav");
		if (useSymbolicLink)
			File.CreateSymbolicLink(alias, tree.Source);
		else
		{
			var identity = NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity;
			Assert.That(NativeStorageFile.TryCreateHardLink(tree.Source, alias, identity).Status,
				Is.EqualTo(NativeStorageStatus.Success));
		}
		tree.AddReference(alias);
		var assessment = tree.Assess();
		Assert.That(assessment.Status, Is.EqualTo(useSymbolicLink
			? SampleRetirementStatus.Uncertain : SampleRetirementStatus.Shared), assessment.Diagnostic);
	}

	private sealed class TemporarySong : IDisposable
	{
		public TemporarySong()
		{
			if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
				Assert.Ignore("Native identity backend not implemented.");
			Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
				"heresy-retirement-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
			Layout = new(Path.Combine(Root, "song.hm.json"));
			Directory.CreateDirectory(Layout.OwnedDirectory);
			Source = Path.Combine(Layout.OwnedDirectory, "tone.wav");
			File.WriteAllBytes(Source, [1, 2, 3]);
			Sample = AddReference(Source);
			SongDocumentStorage.Save(Layout.ManifestPath, Document);
		}

		public string Root { get; }
		public UnpackedSampleStorageLayout Layout { get; }
		public string Source { get; }
		public SongDocument Document { get; } = new();
		public SampleDefinition Sample { get; }
		public SampleDefinition AddReference(string path)
		{
			var sample = new SampleDefinition(Document.AllocateObjectId(), "Tone",
				ExternalAssetIntegrity.CreateReference(path));
			Document.Add(sample);
			return sample;
		}
		public SampleRetirementAssessment Assess(string[]? known = null)
			=> SampleRetirementEligibility.Assess(Layout, Document, Sample, known);
		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
