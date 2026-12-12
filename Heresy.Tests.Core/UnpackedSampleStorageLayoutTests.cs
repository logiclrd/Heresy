using System;
using System.IO;

using Heresy.Core.Assets;
using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class UnpackedSampleStorageLayoutTests
{
	private static string Root => Path.Combine(Path.GetTempPath(), "heresy-layout-tests");
	private static string Manifest => Path.Combine(Root, "synthtests.hm.json");

	[TestCase("synthtests.hm.json")]
	[TestCase("My Song.HM.JSON")]
	[TestCase("song.with.dots.hm.json")]
	public void OwnedDirectoryAppendsSuffixToCompleteManifestName(string name)
	{
		string manifest = Path.Combine(Root, name);
		var layout = new UnpackedSampleStorageLayout(manifest);
		Assert.That(layout.ManifestPath, Is.EqualTo(manifest));
		Assert.That(layout.ManifestDirectory, Is.EqualTo(Root));
		Assert.That(layout.OwnedDirectory, Is.EqualTo(manifest + ".pcm"));
		Assert.That(layout.LegacyDirectory, Is.EqualTo(Path.Combine(Root, "pcm")));
	}

	[Test]
	public void RelativeManifestIsNormalizedWithoutCreatingDirectories()
	{
		string relative = Path.Combine("heresy-layout-" + Guid.NewGuid().ToString("N"),
			"nested", "..", "song.hm.json");
		var layout = new UnpackedSampleStorageLayout(relative);
		Assert.That(layout.ManifestPath, Is.EqualTo(Path.GetFullPath(relative)));
		Assert.That(layout.OwnedDirectory, Is.EqualTo(Path.GetFullPath(relative) + ".pcm"));
		Assert.That(Directory.Exists(layout.ManifestDirectory), Is.False);
		Assert.That(Directory.Exists(layout.OwnedDirectory), Is.False);
	}

	[TestCase("song.hm")]
	[TestCase("song.json")]
	[TestCase("song.hm.json.pcm")]
	public void OnlyUnpackedManifestPathsDefineALayout(string name)
		=> Assert.Throws<ArgumentException>(() => new UnpackedSampleStorageLayout(Path.Combine(Root, name)));

	[Test]
	public void SongsInTheSameDirectoryHaveIndependentOwnedRoots()
	{
		var first = new UnpackedSampleStorageLayout(Manifest);
		var second = new UnpackedSampleStorageLayout(Path.Combine(Root, "other.hm.json"));
		Assert.That(first.OwnedDirectory, Is.Not.EqualTo(second.OwnedDirectory));
		string firstAsset = Path.Combine(first.OwnedDirectory, "bell.wav");
		string secondAsset = Path.Combine(second.OwnedDirectory, "bell.wav");
		Assert.That(first.Classify(firstAsset), Is.EqualTo(
			new SampleStorageLocation(SampleStorageLocationKind.OwnedDirectory, "bell.wav")));
		Assert.That(second.Classify(secondAsset), Is.EqualTo(
			new SampleStorageLocation(SampleStorageLocationKind.OwnedDirectory, "bell.wav")));
		Assert.That(first.Classify(secondAsset).Kind, Is.EqualTo(SampleStorageLocationKind.External));
		Assert.That(second.Classify(firstAsset).Kind, Is.EqualTo(SampleStorageLocationKind.External));
	}

	[Test]
	public void ClassifiesNestedOwnedAndLegacyPathsWithoutRequiringFilesToExist()
	{
		var layout = new UnpackedSampleStorageLayout(Manifest);
		string relative = Path.Combine("bells", "large.wav");
		Assert.That(layout.Classify(Path.Combine(layout.OwnedDirectory, relative)),
			Is.EqualTo(new SampleStorageLocation(SampleStorageLocationKind.OwnedDirectory, relative)));
		Assert.That(layout.Classify(Path.Combine(layout.LegacyDirectory, relative)),
			Is.EqualTo(new SampleStorageLocation(SampleStorageLocationKind.LegacyDirectory, relative)));
	}

	[Test]
	public void DirectoryItselfAndSiblingPrefixesAreNotOwnedFiles()
	{
		var layout = new UnpackedSampleStorageLayout(Manifest);
		foreach (string path in new[]
		{
			layout.ManifestPath,
			layout.OwnedDirectory,
			layout.OwnedDirectory + Path.DirectorySeparatorChar,
			layout.LegacyDirectory,
			Path.Combine(layout.OwnedDirectory + "-backup", "tone.wav"),
			Path.Combine(layout.LegacyDirectory + "2", "tone.wav"),
			Path.Combine(layout.OwnedDirectory, "..", "outside.wav"),
			Path.Combine(layout.LegacyDirectory, "..", "outside.wav"),
		})
			Assert.That(layout.Classify(path).Kind, Is.EqualTo(SampleStorageLocationKind.External), path);
	}

	[Test]
	public void DotComponentsAreNormalizedBeforeClassification()
	{
		var layout = new UnpackedSampleStorageLayout(Manifest);
		string path = Path.Combine(layout.OwnedDirectory, "nested", "..", "tone.wav");
		Assert.That(layout.Classify(path), Is.EqualTo(
			new SampleStorageLocation(SampleStorageLocationKind.OwnedDirectory, "tone.wav")));
	}

	[Test]
	public void CaseComparisonIsConservativeOnUnixAndConventionalOnWindows()
	{
		var layout = new UnpackedSampleStorageLayout(Manifest);
		string differentCase = Path.Combine(Root, "SYNTHTESTS.HM.JSON.PCM", "bell.wav");
		Assert.That(layout.Classify(differentCase).Kind, Is.EqualTo(
			OperatingSystem.IsWindows() ? SampleStorageLocationKind.OwnedDirectory
				: SampleStorageLocationKind.External));
	}

	[Test]
	public void RelativeAssetPathIsRejectedRatherThanResolvedAgainstWorkingDirectory()
	{
		var layout = new UnpackedSampleStorageLayout(Manifest);
		Assert.Throws<ArgumentException>(() => layout.Classify(Path.Combine("pcm", "bell.wav")));
	}

	[Test]
	public void SyntheticAndAmbiguousArchivePathsAreNotOwnedFilesystemFiles()
	{
		string root = Path.Combine(Path.GetTempPath(), "heresy-layout-" + Guid.NewGuid().ToString("N"));
		var layout = new UnpackedSampleStorageLayout(Path.Combine(root, "song.hm.json"));
		Directory.CreateDirectory(layout.OwnedDirectory);
		try
		{
			string archive = Path.Combine(layout.OwnedDirectory, "packed.hm");
			string synthetic = HeresyModulePath.MakeSyntheticPath(archive, "pcm/tone.wav");
			Assert.That(layout.Classify(synthetic).Kind, Is.EqualTo(SampleStorageLocationKind.ArchiveOrAmbiguous));
			File.WriteAllBytes(archive, [1, 2, 3]);
			Assert.That(layout.Classify(synthetic).Kind, Is.EqualTo(SampleStorageLocationKind.ArchiveOrAmbiguous));
			Assert.That(layout.Classify(archive).Kind, Is.EqualTo(SampleStorageLocationKind.OwnedDirectory));
			File.Delete(archive);
			Directory.CreateDirectory(Path.Combine(archive, "pcm"));
			Assert.That(layout.Classify(synthetic), Is.EqualTo(new SampleStorageLocation(
				SampleStorageLocationKind.OwnedDirectory, Path.Combine("packed.hm", "pcm", "tone.wav"))));
			File.WriteAllBytes(synthetic, [4, 5, 6]);
			Assert.That(layout.Classify(synthetic).Kind, Is.EqualTo(SampleStorageLocationKind.OwnedDirectory));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}
}
