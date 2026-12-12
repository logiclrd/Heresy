using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

using Heresy.Core.Assets;

namespace Heresy.Core.Persistence;

/// <summary>
/// Manifest-relative logical Sample storage conventions, independent of
/// physical filesystem paths or the outer ZIP filename. Classifying a
/// logical root never confers permission to delete an existing file.
/// </summary>
internal static class ManifestSampleLayout
{
	public const string LegacyRootName = "pcm";

	public static string OwnedRootName(string manifestName)
	{
		HeresyModulePath.ValidateEntryPath(manifestName);
		if (manifestName.Contains('/') || !SongDocumentStorage.IsJsonPath(manifestName))
			throw new ArgumentException("Expected a root-level .hm.json manifest name.", nameof(manifestName));
		return manifestName + ".pcm";
	}

	public static string OwnedEntry(string manifestName, string relativePath)
	{
		HeresyModulePath.ValidateEntryPath(relativePath);
		return OwnedRootName(manifestName) + "/" + relativePath;
	}

	public static bool TryGetPcmRelativePath(string? manifestName, string entry,
		out string relative)
	{
		HeresyModulePath.ValidateEntryPath(entry);
		int slash = entry.IndexOf('/');
		if (slash > 0)
		{
			string root = entry[..slash];
			if (string.Equals(root, LegacyRootName, StringComparison.Ordinal)
				|| (manifestName is not null && string.Equals(root, OwnedRootName(manifestName),
					StringComparison.Ordinal)))
			{
				relative = entry[(slash + 1)..];
				return true;
			}
		}
		relative = string.Empty;
		return false;
	}

	/// <summary>
	/// A narrowly scoped candidate for a missing relative PCM entry. A
	/// recognizable old root is a naming hint, not evidence of ownership.
	/// The caller must verify absence of the exact reference and content.
	/// </summary>
	public static bool TryGetRenamedEntry(string manifestName, string storedPath, out string candidate)
	{
		candidate = string.Empty;
		if (!SongDocumentStorage.IsJsonPath(manifestName)
			|| SongDocumentJson.LooksAbsoluteStoredPath(storedPath))
			return false;
		HeresyModulePath.ValidateEntryPath(storedPath);
		int slash = storedPath.IndexOf('/');
		if (slash <= 0)
			return false;
		string root = storedPath[..slash];
		if (root != LegacyRootName
			&& !root.EndsWith(".hm.json.pcm", StringComparison.OrdinalIgnoreCase))
			return false;
		string expected = OwnedEntry(manifestName, storedPath[(slash + 1)..]);
		if (string.Equals(expected, storedPath, StringComparison.Ordinal))
			return false;
		candidate = expected;
		return true;
	}

	public static ZipArchiveEntry[] FindManifests(ZipArchive archive)
		=> archive.Entries.Where(entry => !entry.FullName.Contains('/')
			&& SongDocumentStorage.IsJsonPath(entry.FullName)).ToArray();
}

/// <summary>
/// Save-scoped source layout discovery. The root-level manifest in each
/// source archive is authoritative even if its container has been renamed.
/// Standalone asset-only ZIP fixtures have no known named PCM root.
/// </summary>
internal sealed class ArchiveSampleLayouts
{
	private readonly Dictionary<string, string?> _manifests = new(StringComparer.Ordinal);

	public string? ManifestName(string archivePath)
	{
		if (_manifests.TryGetValue(archivePath, out string? cached))
			return cached;
		using ZipArchive archive = ZipFile.OpenRead(archivePath);
		ZipArchiveEntry[] manifests = ManifestSampleLayout.FindManifests(archive);
		if (manifests.Length > 1)
			throw new InvalidDataException($"Archive '{archivePath}' has multiple root-level song manifests.");
		string? name = manifests.SingleOrDefault()?.FullName;
		_manifests.Add(archivePath, name);
		return name;
	}

	public bool TryGetPcmRelativePath(string archivePath, string entry, out string relative)
		=> ManifestSampleLayout.TryGetPcmRelativePath(ManifestName(archivePath), entry, out relative);
}
