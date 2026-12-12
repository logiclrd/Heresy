using System;
using System.IO;

using Heresy.Core.Assets;

namespace Heresy.Core.Persistence;

internal enum SampleStorageLocationKind
{
	External,
	OwnedDirectory,
	LegacyDirectory,
	ArchiveOrAmbiguous,
}

internal readonly record struct SampleStorageLocation(
	SampleStorageLocationKind Kind,
	string? RelativePath = null);

/// <summary>
/// The lexical layout of one unpacked song. A path classification is not
/// proof of physical file identity, exclusive ownership or safe deletion.
/// Those require separate filesystem and reference checks.
/// </summary>
internal sealed class UnpackedSampleStorageLayout
{
	public UnpackedSampleStorageLayout(string manifestPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
		ManifestPath = Path.GetFullPath(manifestPath);
		if (!SongDocumentStorage.IsJsonPath(ManifestPath))
			throw new ArgumentException(
				"The manifest must have the .hm.json extension.", nameof(manifestPath));

		ManifestDirectory = Path.GetDirectoryName(ManifestPath)
			?? throw new ArgumentException("The manifest path must identify a file.", nameof(manifestPath));
		OwnedDirectory = Path.Combine(ManifestDirectory, ManifestSampleLayout.OwnedRootName(Path.GetFileName(ManifestPath)));
		LegacyDirectory = Path.Combine(ManifestDirectory, ManifestSampleLayout.LegacyRootName);
	}

	public string ManifestPath { get; }
	public string ManifestDirectory { get; }
	public string OwnedDirectory { get; }
	public string LegacyDirectory { get; }

	public SampleStorageLocation Classify(string assetPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
		if (!Path.IsPathFullyQualified(assetPath))
			throw new ArgumentException("Asset paths must be fully qualified.", nameof(assetPath));

		string fullPath = Path.GetFullPath(assetPath);

		// Match the existing asset reader's real-file precedence. A directory
		// named *.hm can contain normal files. If the apparent archive parent
		// cannot be established as a directory, do not infer filesystem
		// ownership from a synthetic or ambiguous path.
		if (HeresyModulePath.TrySplit(fullPath, out string archivePath, out _)
			&& !File.Exists(fullPath)
			&& !Directory.Exists(archivePath))
		{
			return new(SampleStorageLocationKind.ArchiveOrAmbiguous);
		}

		if (TryGetStrictDescendant(OwnedDirectory, fullPath, out string ownedRelative))
			return new(SampleStorageLocationKind.OwnedDirectory, ownedRelative);
		if (TryGetStrictDescendant(LegacyDirectory, fullPath, out string legacyRelative))
			return new(SampleStorageLocationKind.LegacyDirectory, legacyRelative);

		return new(SampleStorageLocationKind.External);
	}

	private static bool TryGetStrictDescendant(
		string directory, string fullPath, out string relative)
	{
		string prefix = Path.TrimEndingDirectorySeparator(directory)
			+ Path.DirectorySeparatorChar;
		// Windows commonly compares paths without case; Unix filesystems vary.
		// Conservatively require matching spelling on Unix rather than assume
		// case-insensitivity. Physical identity must be established separately
		// on every platform (including case-sensitive Windows directories).
		StringComparison comparison = OperatingSystem.IsWindows()
			? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (fullPath.Length > prefix.Length
			&& fullPath.StartsWith(prefix, comparison)
			&& !Path.EndsInDirectorySeparator(fullPath))
		{
			relative = fullPath[prefix.Length..];
			return true;
		}

		relative = string.Empty;
		return false;
	}
}
