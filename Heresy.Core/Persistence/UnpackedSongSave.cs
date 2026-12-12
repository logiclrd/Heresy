using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;

namespace Heresy.Core.Persistence;

/// <summary>
/// Single-authoring-thread unpacked save. New files are prepared before the
/// manifest is replaced; live asset identities are published only afterwards.
/// Only an explicit, revalidated relocation may retire an original after
/// commitment. Failed operations may leave new files or staging entries;
/// no unverified pathname is deleted.
/// </summary>
internal static class UnpackedSongSave
{
	public static UnpackedSaveResult Execute(string path, SongDocument document, JsonAssetPathMode mode,
		IScriptObjectReferenceAnalyzer? analyzer, string? sourceManifestPath,
		Action? beforeManifestCommitForTesting = null,
		SampleRelocationIntent? relocation = null,
		IEnumerable<string>? additionalKnownManifests = null,
		Func<string, string, NativeFileIdentity, NativeHardLinkResult>? createHardLinkForTesting = null,
		Action? beforeRetirementForTesting = null,
		Func<NativeDeletionReservation, NativeDeletionResult>? deleteForTesting = null)
	{
		ArgumentNullException.ThrowIfNull(document);
		var layout = new UnpackedSampleStorageLayout(path);
		string physicalDirectory = StorageDirectoryAnchor.ResolveProspective(layout.ManifestDirectory);
		string Physical(string logical) => Path.Combine(physicalDirectory,
			Path.GetRelativePath(layout.ManifestDirectory, logical));
		string manifest = Physical(layout.ManifestPath);

		StoragePathInspection existing = StoragePathInspector.Inspect(manifest);
		string? oldHash = existing.Status switch
		{
			StoragePathStatus.Missing => null,
			StoragePathStatus.ExistingFileEntry => ExternalAssetIntegrity.ComputeSha256(manifest),
			_ => throw new IOException($"Cannot save manifest '{manifest}': {existing.Status} at '{existing.Component}'."),
		};

		UnpackedSampleStorageLayout? source =
			sourceManifestPath is not null && SongDocumentStorage.IsJsonPath(sourceManifestPath)
				? new(sourceManifestPath) : null;
		if (relocation is not null)
		{
			if (oldHash is null || source is null
				|| !string.Equals(source.ManifestPath, layout.ManifestPath, StringComparison.Ordinal))
				throw new InvalidOperationException("Relocation requires an existing current unpacked manifest.");
			relocation.ValidateCurrent(layout, document, mode);
			if (relocation.IsNoOp)
				return new(Committed: false);
		}
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, mode, source, physicalDirectory, relocation);
		var placements = plan.Placements.ToDictionary(p => p.SampleId);
		HashSet<ObjectId> retained = SongDocumentJson.GetRetainedTombstoneIds(document, analyzer);
		string json = SongDocumentJson.Serialize(document,
			sample => placements[sample.Id].StoredPath, analyzer,
			pruneUnreferencedTombstones: false,
			assetHashSelector: sample => placements[sample.Id].TargetAsset.Sha256,
			retainedTombstones: retained);

		// All planning, source verification and serialization precede writes.
		// An eligible original is reserved before any output is created.
		using var publication = relocation is null ? null :
			SampleRelocationPublication.Prepare(layout, document, relocation, additionalKnownManifests);
		EnsureDirectory(physicalDirectory);
		var staged = new List<StagedStorageFile>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		string committedHash;
		try
		{
			foreach (SamplePlacement placement in plan.Placements)
			{
				if (placement.Kind == SamplePlacementKind.Preserve
					|| !seen.Add(placement.TargetAsset.FullPath))
					continue;
				bool relocating = placement.Kind == SamplePlacementKind.WriteRelocated;
				string destination = relocating ? relocation!.PhysicalDestination : Physical(placement.TargetAsset.FullPath);
				EnsureDirectory(Path.GetDirectoryName(destination)!);
				if (relocating && publication!.TryPublishHardLink(createHardLinkForTesting))
					continue;
				staged.Add(StagedStorageFile.Create(destination, stream =>
				{
					if (placement.RelocationEncoding is PendingSampleAsset encoding)
						stream.Write(encoding.Bytes.Span);
					else if (placement.PendingEncoding is PendingSampleAsset pending)
						stream.Write(pending.Bytes.Span);
					else
					{
						using Stream input = ExternalAssetIntegrity.OpenRead(placement.SourceAsset!.FullPath);
						input.CopyTo(stream);
					}
				}, placement.TargetAsset.Sha256));
			}

			var manifestStage = StagedStorageFile.Create(manifest,
				stream => stream.Write(Encoding.UTF8.GetBytes(json)), replaceExpectedSha256: oldHash);
			staged.Add(manifestStage);

			foreach (StagedStorageFile file in staged.Take(staged.Count - 1))
				file.PublishNew();

			// Recheck the final asset graph, including preserved paths, before
			// publishing a manifest that refers to it.
			beforeManifestCommitForTesting?.Invoke();
			foreach (ExternalAssetReference asset in plan.Placements
				.Where(p => p.Kind != SamplePlacementKind.WriteRelocated).Select(p => p.TargetAsset).Distinct())
				if (!string.Equals(ExternalAssetIntegrity.ComputeSha256(asset.FullPath),
					asset.Sha256, StringComparison.OrdinalIgnoreCase))
					throw new IOException($"Asset '{asset.FullPath}' changed during save.");
			if (relocation is not null)
			{
				relocation.ValidateModel(layout, document, mode);
				publication!.VerifyPublished();
				publication.RevalidateBeforeCommit(layout, document);
			}

			if (!string.Equals(StorageDirectoryAnchor.Resolve(layout.ManifestDirectory), physicalDirectory,
				StringComparison.Ordinal))
				throw new IOException("Manifest directory changed during save.");
			committedHash = manifestStage.Sha256;
			if (oldHash is null) manifestStage.PublishNew();
			else manifestStage.PublishReplacement(oldHash);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			string entries = string.Join(", ", staged.SelectMany(f => new[] { f.StagingPath, f.DestinationPath })
				.Concat(publication?.CreatedLink == true ? new[] { relocation!.PhysicalDestination } : Array.Empty<string>()));
			throw new IOException($"Unpacked save failed before manifest commitment. New/staged entries may remain: {entries}. {ex.Message}", ex);
		}

		// Publish the committed model before any best-effort retirement.
		// The workspace establishes its saved baseline even if retirement
		// returns a warning; cleanup cannot roll back a committed save.
		foreach (SamplePlacement placement in plan.Placements)
			((SampleDefinition)document.Objects[placement.SampleId]).MarkAssetPersisted(placement.TargetAsset);
		document.PruneTombstones(retained);
		document.RequiresManifestRepair = false;
		return new(Committed: true, Retirement: publication?.RetireAfterCommit(layout, document,
			manifest, committedHash, beforeRetirementForTesting, deleteForTesting));
	}

	private static void EnsureDirectory(string directory)
	{
		for (int attempt = 0; attempt < 1024; attempt++)
		{
			StoragePathInspection inspection = StoragePathInspector.Inspect(directory);
			if (inspection.Status == StoragePathStatus.ExistingDirectory)
				return;
			if (inspection.Status != StoragePathStatus.Missing)
				throw new IOException($"Cannot create directory '{directory}': {inspection.Status} at '{inspection.Component}'.");
			Directory.CreateDirectory(inspection.Component!);
			// Inspect again before creating the next component.
		}
		throw new IOException($"Directory creation did not converge for '{directory}'.");
	}
}
