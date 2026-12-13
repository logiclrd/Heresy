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
	public void AdditionalHardLinkDoesNotPreventRetirementOfOriginalName()
	{
		using var tree = new TemporarySong();
		string alias = Path.Combine(tree.Root, "alias.wav");
		var identity = NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity;
		var linked = NativeStorageFile.TryCreateHardLink(tree.Source, alias, identity);
		Assert.That(linked.Status, Is.EqualTo(NativeStorageStatus.Success), linked.ToString());
		var assessment = tree.Assess();
		Assert.That(assessment.Status, Is.EqualTo(SampleRetirementStatus.Eligible), assessment.Diagnostic);
		Assert.That(assessment.InitialLinkCount, Is.EqualTo(2));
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

	[TestCase("broken.hm.json")]
	[TestCase("broken.hm")]
	public void UnparseableNeighbourIsIgnoredForRetirementButNotOverwrite(string name)
	{
		using var tree = new TemporarySong();
		string broken = Path.Combine(tree.Root, name);
		File.WriteAllText(broken, "not a song");
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Eligible));
		string destination = Path.Combine(tree.Root, "unreferenced.wav");
		File.WriteAllBytes(destination, [9]);
		var identity = NativeStorageFile.Inspect(destination).Information!.Value.Identity;
		void CheckOverwrite() => SampleOverwriteProtection.RequireUnreferenced(
			tree.Layout, tree.Document, destination, identity);
		if (SongDocumentStorage.IsJsonPath(broken))
			Assert.Catch<System.Text.Json.JsonException>(CheckOverwrite);
		else
			Assert.Catch<InvalidDataException>(CheckOverwrite);
		Assert.That(File.ReadAllText(broken), Is.EqualTo("not a song"));
	}

	[Test]
	public void UnparseableCurrentManifestStillDeniesRetirement()
	{
		using var tree = new TemporarySong();
		File.WriteAllText(tree.Layout.ManifestPath, "not JSON");
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Uncertain));
	}

	[Test]
	public void UninspectableOrUnsupportedNeighbourStillDeniesRetirement()
	{
		using var tree = new TemporarySong();
		string path = Path.Combine(tree.Root, "blocked.hm.json");
		Directory.CreateDirectory(path);
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Uncertain));
		Directory.Delete(path);
		File.WriteAllText(path, "{}");
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Uncertain));
	}

	[TestCase("tone.wav", false, true)]
	[TestCase("tone.wav", true, true)]
	[TestCase("TONE.WAV", false, true)]
	[TestCase("other.wav", false, false)]
	[TestCase("other.wav", true, false)]
	[TestCase("tone.mp3", false, false)]
	public void MissingReferenceBlocksRetirementOnlyForMatchingLeafName(
		string fileName, bool savedOnly, bool blocked)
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
		Assert.That(assessment.Status, Is.EqualTo(blocked
			? SampleRetirementStatus.Uncertain : SampleRetirementStatus.Eligible), assessment.Diagnostic);
		Assert.That(File.Exists(tree.Source), Is.True);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ExistingDifferentLeafHardLinkIsAllowedButSymbolicLinkIsUncertain(bool useSymbolicLink)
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
			? SampleRetirementStatus.Uncertain : SampleRetirementStatus.Eligible), assessment.Diagnostic);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void OtherSavedHardLinkInSameOrDifferentDirectoryDoesNotProtectOriginalName(bool sameDirectory)
	{
		using var tree = new TemporarySong();
		string alias = sameDirectory ? Path.Combine(tree.Layout.OwnedDirectory, "alias.wav")
			: Path.Combine(tree.Root, Path.GetFileName(tree.Source));
		var identity = NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity;
		Assert.That(NativeStorageFile.TryCreateHardLink(tree.Source, alias, identity).Status,
			Is.EqualTo(NativeStorageStatus.Success));
		var sibling = new SongDocument();
		sibling.Add(new SampleDefinition(sibling.AllocateObjectId(), "Alias",
			ExternalAssetIntegrity.CreateReference(alias) with { IsLinked = true }));
		SongDocumentStorage.Save(Path.Combine(tree.Root, "sibling.hm"), sibling);
		var assessment = tree.Assess();
		Assert.That(assessment.Status, Is.EqualTo(SampleRetirementStatus.Eligible), assessment.Diagnostic);
	}

	[Test]
	public void WindowsCaseAliasOfOriginalStillProtectsOriginalNameWithMultipleLinks()
	{
		if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows case alias fixture.");
		using var tree = new TemporarySong();
		string caseAlias = Path.Combine(tree.Layout.OwnedDirectory, "TONE.WAV");
		if (!File.Exists(caseAlias)) Assert.Ignore("Case-sensitive directory.");
		string other = Path.Combine(tree.Root, "alias.wav");
		var identity = NativeStorageFile.Inspect(tree.Source).Information!.Value.Identity;
		Assert.That(NativeStorageFile.TryCreateHardLink(tree.Source, other, identity).Status,
			Is.EqualTo(NativeStorageStatus.Success));
		tree.AddReference(caseAlias);
		Assert.That(tree.Assess().Status, Is.EqualTo(SampleRetirementStatus.Shared));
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
