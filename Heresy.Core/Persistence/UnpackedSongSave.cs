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
/// No source assets are removed. Failed operations may leave new files or
/// staging entries; native identity-aware cleanup is a later responsibility.
/// </summary>
internal static class UnpackedSongSave
{
	public static void Execute(string path, SongDocument document, JsonAssetPathMode mode,
		IScriptObjectReferenceAnalyzer? analyzer, string? sourceManifestPath,
		Action? beforeManifestCommitForTesting = null)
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
		var plan = UnpackedSamplePlacementPlan.Create(layout, document, mode, source, physicalDirectory);
		var placements = plan.Placements.ToDictionary(p => p.SampleId);
		HashSet<ObjectId> retained = SongDocumentJson.GetRetainedTombstoneIds(document, analyzer);
		string json = SongDocumentJson.Serialize(document,
			sample => placements[sample.Id].StoredPath, analyzer,
			pruneUnreferencedTombstones: false,
			assetHashSelector: sample => placements[sample.Id].TargetAsset.Sha256,
			retainedTombstones: retained);

		// All planning, source verification and serialization precede writes.
		EnsureDirectory(physicalDirectory);
		var staged = new List<StagedStorageFile>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		try
		{
			foreach (SamplePlacement placement in plan.Placements)
			{
				if (placement.Kind == SamplePlacementKind.Preserve
					|| !seen.Add(placement.TargetAsset.FullPath))
					continue;
				string destination = Physical(placement.TargetAsset.FullPath);
				EnsureDirectory(Path.GetDirectoryName(destination)!);
				staged.Add(StagedStorageFile.Create(destination, stream =>
				{
					if (placement.PendingEncoding is PendingSampleAsset pending)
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
			foreach (ExternalAssetReference asset in plan.Placements.Select(p => p.TargetAsset).Distinct())
				if (!string.Equals(ExternalAssetIntegrity.ComputeSha256(asset.FullPath),
					asset.Sha256, StringComparison.OrdinalIgnoreCase))
					throw new IOException($"Asset '{asset.FullPath}' changed during save.");

			if (!string.Equals(StorageDirectoryAnchor.Resolve(layout.ManifestDirectory), physicalDirectory,
				StringComparison.Ordinal))
				throw new IOException("Manifest directory changed during save.");
			beforeManifestCommitForTesting?.Invoke();
			if (oldHash is null) manifestStage.PublishNew();
			else manifestStage.PublishReplacement(oldHash);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			string entries = string.Join(", ", staged.SelectMany(f => new[] { f.StagingPath, f.DestinationPath }));
			throw new IOException($"Unpacked save failed before manifest commitment. New/staged entries may remain: {entries}. {ex.Message}", ex);
		}

		// No file or codec work after the manifest commit. The workspace
		// establishes its saved baseline after this method returns.
		foreach (SamplePlacement placement in plan.Placements)
			((SampleDefinition)document.Objects[placement.SampleId]).MarkAssetPersisted(placement.TargetAsset);
		document.PruneTombstones(retained);
		document.RequiresManifestRepair = false;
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
