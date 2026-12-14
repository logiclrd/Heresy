using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;

namespace Heresy.Core.Persistence;

internal enum SamplePlacementKind
{
	Preserve,
	WritePending,
	CopyPersisted,
	WriteRelocated,
}

/// <summary>
/// A detached decision about one Sample. SourceAsset and PendingEncoding
/// describe the original state; TargetAsset is not published to the model.
/// Shared copy decisions may name the same target and must be staged once.
/// </summary>
internal sealed record SamplePlacement(
	ObjectId SampleId, SamplePlacementKind Kind,
	ExternalAssetReference? SourceAsset, PendingSampleAsset? PendingEncoding,
	ExternalAssetReference TargetAsset, string StoredPath,
	PendingSampleAsset? RelocationEncoding = null);

/// <summary>
/// Plans an unpacked save without writing files or changing Sample state.
/// The optional physical manifest directory is the explicitly resolved base;
/// logical paths retain the user's manifest spelling for serialization.
/// Source layout, if supplied, identifies the current workspace manifest,
/// not an inferred owner based on the asset filename. All persisted sources
/// are verified; the executor must still verify copied bytes at staging time.
/// </summary>
internal sealed class UnpackedSamplePlacementPlan
{
	private UnpackedSamplePlacementPlan(
		UnpackedSampleStorageLayout layout, SamplePlacement[] placements)
	{
		Layout = layout;
		Placements = Array.AsReadOnly(placements);
	}

	public UnpackedSampleStorageLayout Layout { get; }
	public IReadOnlyList<SamplePlacement> Placements { get; }

	public static UnpackedSamplePlacementPlan Create(
		UnpackedSampleStorageLayout target, SongDocument document,
		JsonAssetPathMode pathMode, UnpackedSampleStorageLayout? source = null,
		string? physicalManifestDirectory = null, SampleRelocationIntent? relocation = null)
		=> CreateBatch(target, document, pathMode, source, physicalManifestDirectory,
			relocation is null ? Array.Empty<SampleRelocationIntent>() : new[] { relocation });

	internal static UnpackedSamplePlacementPlan CreateBatch(
		UnpackedSampleStorageLayout target, SongDocument document, JsonAssetPathMode pathMode,
		UnpackedSampleStorageLayout? source, string? physicalManifestDirectory,
		IReadOnlyList<SampleRelocationIntent> relocations,
		IReadOnlySet<ObjectId>? approvedExternalCopies = null)
	{
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(document);
		if (pathMode is not (JsonAssetPathMode.Relative or JsonAssetPathMode.Absolute))
			throw new ArgumentOutOfRangeException(nameof(pathMode));

		var samples = document.Objects.Values.OfType<SampleDefinition>()
			.OrderBy(sample => sample.Id.Value).ToArray();
		// Do not coalesce distinct existing path spellings: even on Windows
		// a case-sensitive directory can contain different entries. For new
		// names, conservative collision checks are preferable to aliasing.
		StringComparer names = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
			? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		var reserved = new HashSet<string>(names) { target.ManifestPath };
		var sharedCopies = new Dictionary<(string Path, string Hash), ExternalAssetReference>();
		var decisions = new List<SamplePlacement>(samples.Length);
		var archiveLayouts = new ArchiveSampleLayouts();
		var deferred = new List<(SampleDefinition Sample, ExternalAssetReference? Asset,
			PendingSampleAsset? Pending, string Hash, string Relative)>();

		var explicitById = new Dictionary<ObjectId, SampleRelocationIntent>();
		var physicalExplicit = new HashSet<string>(names);
		foreach (SampleRelocationIntent relocation in relocations)
		{
			relocation.ValidateCurrent(target, document, pathMode);
			if (relocation.IsNoOp || relocation.RestoresMissingFile)
				throw new InvalidOperationException("A no-op or missing-file recovery must not initiate a save.");
			if (source is null || !string.Equals(source.ManifestPath, target.ManifestPath, StringComparison.Ordinal))
				throw new InvalidOperationException("Explicit relocation requires the current unpacked manifest.");
			string destination = relocation.TargetAsset.FullPath;
			if (!explicitById.TryAdd(relocation.Sample.Id, relocation)
				|| reserved.Any(path => names.Equals(path, destination)
					|| IsChild(path, destination, names) || IsChild(destination, path, names)))
				throw new IOException($"Conflicting explicit Sample destination '{destination}'.");
			// Do not use another moving Sample's current name as a target.
			// A permutation of occupied names is not a no-overwrite batch.
			if (relocations.Any(other => other.Sample.Id != relocation.Sample.Id
				&& other.SourceAsset is not null && names.Equals(other.SourceAsset.FullPath, destination)))
				throw new IOException($"Explicit destination '{destination}' is another moving Sample's original name.");
			string physical = relocation.PhysicalDestination;
			if (physicalExplicit.Any(path => names.Equals(path, physical)
				|| IsChild(path, physical, names) || IsChild(physical, path, names)))
				throw new IOException($"Conflicting physical Sample destination '{physical}'.");
			physicalExplicit.Add(physical);
			reserved.Add(destination);
			// Reserve any in-tree physical spelling against implicit
			// allocation as well as the original logical spelling.
			if (physicalManifestDirectory is not null
				&& IsChild(physicalManifestDirectory, physical, names))
				reserved.Add(Path.Combine(target.ManifestDirectory,
					Path.GetRelativePath(physicalManifestDirectory, physical)));
			decisions.Add(new(relocation.Sample.Id, SamplePlacementKind.WriteRelocated,
				relocation.SourceAsset, relocation.PendingEncoding, relocation.TargetAsset,
				relocation.StoredPath, relocation.Encoding));
		}

		// Resolve and verify all existing references first. Reserve preserved
		// paths before assigning any new destination, regardless of ID order.
		foreach (SampleDefinition sample in samples)
		{
			if (explicitById.ContainsKey(sample.Id))
				continue;
			if (sample.PendingAsset is PendingSampleAsset pending)
			{
				deferred.Add((sample, sample.Asset, pending, pending.Sha256, pending.FileName));
				continue;
			}

			ExternalAssetReference asset = sample.Asset
				?? throw new InvalidOperationException($"Sample '{sample.Name}' has no encoded asset.");
			string hash = SampleAssetPersistence.WithSaveContext(sample, () =>
			{
				string actualHash = ExternalAssetIntegrity.ComputeSha256(asset);
				if ((!string.IsNullOrWhiteSpace(asset.Sha256)
						&& !string.Equals(asset.Sha256, actualHash, StringComparison.OrdinalIgnoreCase))
					|| (sample.RetainedEncoding is PendingSampleAsset retained
						&& !string.Equals(retained.Sha256, actualHash, StringComparison.OrdinalIgnoreCase)))
				{
					throw new InvalidOperationException(
						$"Sample '{sample.Name}' asset '{asset.FullPath}' changed since it was loaded or saved.");
				}
				return actualHash;
			});

			// The selected manifest directory may have a different logical
			// spelling of the same physical base (e.g. a directory alias
			// returned by a native picker). Rebase an established owned
			// source rather than copying it onto itself. Explicit links
			// retain their original path spelling.
			string fullPath = asset.IsLinked ? asset.FullPath
				: RebaseSameOwnedLocation(target, source, asset.FullPath, physicalManifestDirectory);
			string? copyRelative = asset.IsLinked ? null : CopyRelativePath(target, source, fullPath, archiveLayouts);
			if (copyRelative is not null)
			{
				deferred.Add((sample, asset, null, hash, copyRelative));
				continue;
			}

			fullPath = Path.GetFullPath(fullPath);
			if (names.Equals(fullPath, target.ManifestPath))
				throw new InvalidOperationException($"Sample '{sample.Name}' references the destination manifest.");
			foreach (SampleRelocationIntent relocation in relocations)
				if (names.Equals(fullPath, relocation.TargetAsset.FullPath)
					|| IsChild(fullPath, relocation.TargetAsset.FullPath, names)
					|| IsChild(relocation.TargetAsset.FullPath, fullPath, names))
					throw new IOException($"Explicit destination '{relocation.TargetAsset.FullPath}' conflicts with Sample '{sample.Name}'.");
			if (!asset.IsLinked && pathMode == JsonAssetPathMode.Relative
				&& RequiresExternalCopy(target, fullPath)
				&& approvedExternalCopies?.Contains(sample.Id) == true)
			{
				// This is ordinary copy-only placement, never explicit Move.
				deferred.Add((sample, asset, null, hash, Path.GetFileName(fullPath)));
				continue;
			}
			reserved.Add(fullPath);
			decisions.Add(new(sample.Id, SamplePlacementKind.Preserve, asset, null,
				new ExternalAssetReference(fullPath, hash) { IsLinked = asset.IsLinked },
				asset.IsLinked ? SongDocumentJson.ResolveLinkedPath(fullPath)
					: StoredPath(target, sample, fullPath, pathMode)));
		}

		foreach (var item in deferred)
		{
			ExternalAssetReference destination;
			if (item.Pending is null && sharedCopies.TryGetValue(
				(item.Asset!.FullPath, item.Hash), out ExternalAssetReference? shared))
			{
				destination = shared;
			}
			else
			{
				string path = AllocateDestination(target, item.Relative, reserved, names, physicalManifestDirectory);
				destination = new ExternalAssetReference(path, item.Hash);
				if (item.Pending is null)
					sharedCopies.Add((item.Asset!.FullPath, item.Hash), destination);
			}

			decisions.Add(new(item.Sample.Id,
				item.Pending is null ? SamplePlacementKind.CopyPersisted : SamplePlacementKind.WritePending,
				item.Asset, item.Pending, destination, StoredPath(target, item.Sample, destination.FullPath, pathMode)));
		}

		return new(target, decisions.OrderBy(item => item.SampleId.Value).ToArray());
	}

	// Identify only copies that would otherwise be refused, not ordinary
	// pending, archive extraction or known owned/legacy Save As copies.
	internal static IReadOnlyList<ObjectId> GetExternalCopyCandidates(
		UnpackedSampleStorageLayout target, SongDocument document,
		UnpackedSampleStorageLayout? source)
	{
		var archiveLayouts = new ArchiveSampleLayouts();
		return document.Objects.Values.OfType<SampleDefinition>()
			.Where(sample => sample.PendingAsset is null && sample.Asset is { IsLinked: false })
			.Where(sample =>
			{
				string path = RebaseSameOwnedLocation(target, source, sample.Asset!.FullPath, null);
				return CopyRelativePath(target, source, path, archiveLayouts) is null
					&& RequiresExternalCopy(target, path);
			})
			.Select(sample => sample.Id).OrderBy(id => id.Value).ToArray();
	}

	// Only reuse an already existing ordinary destination at the intended
	// owned relative name when native identity establishes that it is
	// the actual source file. No new hard link, byte-based deduplication,
	// descendant destination aliases or retirement authority is implied.
	private static string RebaseSameOwnedLocation(UnpackedSampleStorageLayout target,
		UnpackedSampleStorageLayout? source, string path, string? physicalTargetDirectory)
	{
		if (source is null || target.Classify(path).Kind == SampleStorageLocationKind.OwnedDirectory
			|| source.Classify(path) is not { Kind: SampleStorageLocationKind.OwnedDirectory, RelativePath: string relative })
			return path;
		string targetDirectory = physicalTargetDirectory
			?? StorageDirectoryAnchor.ResolveProspective(target.ManifestDirectory);
		string targetRoot = Path.Combine(targetDirectory, Path.GetFileName(target.OwnedDirectory));
		string physical = Path.Combine(targetRoot, relative);
		if (StoragePathInspector.Inspect(physical).Status != StoragePathStatus.ExistingFileEntry)
			return path;
		var original = NativeStorageFile.InspectFollowingAliases(path);
		var candidate = NativeStorageFile.InspectFollowingAliases(physical);
		if (original.Status != NativeStorageStatus.Success || candidate.Status != NativeStorageStatus.Success
			|| original.Information!.Value.Identity != candidate.Information!.Value.Identity)
			return path;
		return Path.Combine(target.OwnedDirectory, relative);
	}

	private static bool RequiresExternalCopy(UnpackedSampleStorageLayout target, string path)
		=> !SongDocumentJson.TryGetPortableRelativePath(target.ManifestDirectory, path, out string relative)
			|| relative == ".";

	private static string? CopyRelativePath(
		UnpackedSampleStorageLayout target, UnpackedSampleStorageLayout? source, string assetPath,
		ArchiveSampleLayouts archiveLayouts)
	{
		// Follow the existing reader's real-file precedence, including normal
		// directories whose names happen to end in .hm.
		if (!File.Exists(assetPath)
			&& HeresyModulePath.TrySplit(assetPath, out string archivePath, out string entry))
		{
			HeresyModulePath.ValidateEntryPath(entry);
			if (archiveLayouts.TryGetPcmRelativePath(archivePath, entry, out string relative))
				entry = relative;
			return entry.Replace('/', Path.DirectorySeparatorChar);
		}

		if (target.Classify(assetPath).Kind == SampleStorageLocationKind.OwnedDirectory)
			return null;

		// Unknown source provenance: retain existing filesystem references.
		// A known legacy directory is copy-only, never a deletion authority.
		SampleStorageLocation? location = source?.Classify(assetPath);
		return location is { Kind: SampleStorageLocationKind.OwnedDirectory
			or SampleStorageLocationKind.LegacyDirectory } ? location.Value.RelativePath : null;
	}

	private static string AllocateDestination(
		UnpackedSampleStorageLayout target, string relative,
		HashSet<string> reserved, StringComparer names, string? physicalManifestDirectory)
	{
		if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
			throw new InvalidDataException($"Invalid asset placement '{relative}'.");
		string[] parts = relative.Split(
			[Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
			StringSplitOptions.None);
		if (parts.Any(part => part.Length == 0 || part == "." || part == ".."))
			throw new InvalidDataException($"Invalid asset placement '{relative}'.");

		string preferred = Path.Combine(target.OwnedDirectory, relative);
		if (target.Classify(preferred).Kind != SampleStorageLocationKind.OwnedDirectory)
			throw new InvalidDataException($"Asset placement '{relative}' is not an ordinary owned path.");

		string directory = Path.GetDirectoryName(preferred)!;
		foreach (string name in AssetCollisionNames.Candidates(Path.GetFileName(preferred)))
		{
			string candidate = Path.Combine(directory, name);

			// A planned file cannot also be an ancestor directory. A file
			// at the preferred name (or directory there) is a leaf collision.
			if (reserved.Any(path => IsChild(path, candidate, names)))
				throw new IOException($"Asset destination '{candidate}' has a reserved file ancestor.");
			if (reserved.Contains(candidate) || reserved.Any(path => IsChild(candidate, path, names)))
				continue;

			StoragePathInspection inspection = StoragePathInspector.Inspect(physicalManifestDirectory is null ? candidate
				: Path.Combine(physicalManifestDirectory, Path.GetRelativePath(target.ManifestDirectory, candidate)));
			if (inspection.Status == StoragePathStatus.Missing)
			{
				reserved.Add(candidate);
				return candidate;
			}
			if (inspection.Status is StoragePathStatus.ExistingFileEntry or StoragePathStatus.ExistingDirectory)
				continue;

			throw new IOException(
				$"Cannot place asset '{candidate}': {inspection.Status} at '{inspection.Component}'. {inspection.Diagnostic}");
		}

		throw new IOException($"Could not allocate a unique asset name for '{preferred}'.");
	}

	private static bool IsChild(string directory, string path, StringComparer names)
	{
		string prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
		return path.Length > prefix.Length && names.Equals(prefix, path[..prefix.Length]);
	}

	internal static string StoredPath(UnpackedSampleStorageLayout target, SampleDefinition sample,
		string path, JsonAssetPathMode mode)
	{
		if (mode == JsonAssetPathMode.Absolute && SongDocumentJson.LooksAbsoluteStoredPath(path))
			return path;
		if (mode == JsonAssetPathMode.Relative
			&& SongDocumentJson.TryGetPortableRelativePath(target.ManifestDirectory, path, out string relative)
			&& relative != ".")
			return relative;

		throw new InvalidOperationException(
			$"Sample '{sample.Name}' uses asset '{path}', which cannot be represented in the selected .hm.json path mode. "
			+ "Choose absolute paths or place the asset beneath the JSON directory.");
	}
}
