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
		Func<NativeDeletionReservation, NativeDeletionResult>? deleteForTesting = null,
		Action? afterDestinationTruncateForTesting = null,
		IReadOnlySet<ObjectId>? approvedExternalCopies = null,
		SampleReplacementRetirement? replacement = null)
	{
		return ExecuteBatch(path, document, mode, analyzer, sourceManifestPath,
			relocation is null ? Array.Empty<SampleRelocationIntent>() : new[] { relocation },
			beforeManifestCommitForTesting, additionalKnownManifests, createHardLinkForTesting,
			beforeRetirementForTesting, deleteForTesting, afterDestinationTruncateForTesting, approvedExternalCopies, replacement);
	}

	internal static UnpackedSaveResult ExecuteBatch(string path, SongDocument document, JsonAssetPathMode mode,
		IScriptObjectReferenceAnalyzer? analyzer, string? sourceManifestPath,
		IReadOnlyList<SampleRelocationIntent> relocations,
		Action? beforeManifestCommitForTesting = null,
		IEnumerable<string>? additionalKnownManifests = null,
		Func<string, string, NativeFileIdentity, NativeHardLinkResult>? createHardLinkForTesting = null,
		Action? beforeRetirementForTesting = null,
		Func<NativeDeletionReservation, NativeDeletionResult>? deleteForTesting = null,
		Action? afterDestinationTruncateForTesting = null,
		IReadOnlySet<ObjectId>? approvedExternalCopies = null,
		SampleReplacementRetirement? replacement = null)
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
		if (relocations.Count != 0)
		{
			if (oldHash is null || source is null
				|| !string.Equals(source.ManifestPath, layout.ManifestPath, StringComparison.Ordinal))
				throw new InvalidOperationException("Relocation requires an existing current unpacked manifest.");
		}
		if (relocations.Count == 1 && relocations[0].IsNoOp)
		{
			relocations[0].ValidateCurrent(layout, document, mode);
			return new(Committed: false);
		}
		LinkedSampleDestinationProtection.RequireDistinct(manifest, document);
		var plan = UnpackedSamplePlacementPlan.CreateBatch(layout, document, mode, source, physicalDirectory, relocations, approvedExternalCopies);
		// Log only materialization decisions, not every preserved Sample.
		// This distinguishes a pending payload from an owned-source copy
		// when diagnosing unexpected collision suffixes on Save As.
		if (sourceManifestPath is not null)
			foreach (SamplePlacement placement in plan.Placements)
				if (placement.Kind is SamplePlacementKind.WritePending or SamplePlacementKind.CopyPersisted)
					Console.Error.WriteLine($"Sample save: {placement.SampleId} {placement.Kind}, source='{placement.SourceAsset?.FullPath ?? placement.PendingEncoding?.FileName}', target='{placement.TargetAsset.FullPath}', from='{sourceManifestPath}', to='{layout.ManifestPath}'.");
		var explicitById = relocations.ToDictionary(intent => intent.Sample.Id);
		var placements = plan.Placements.ToDictionary(p => p.SampleId);
		HashSet<ObjectId> retained = SongDocumentJson.GetRetainedTombstoneIds(document, analyzer);
		string json = SongDocumentJson.Serialize(document,
			sample => placements[sample.Id].StoredPath, analyzer,
			pruneUnreferencedTombstones: false,
			assetHashSelector: sample => placements[sample.Id].TargetAsset.Sha256,
			retainedTombstones: retained, pathModePreference: mode,
			assetLinkSelector: sample => placements[sample.Id].TargetAsset.IsLinked);

		// All planning, source verification and serialization precede writes.
		// An eligible original is reserved before any output is created.
		using var publications = new PublicationGroup(layout, document, relocations, additionalKnownManifests);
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
				explicitById.TryGetValue(placement.SampleId, out SampleRelocationIntent? intent);
				string destination = intent is not null ? intent.PhysicalDestination : Physical(placement.TargetAsset.FullPath);
				if (intent?.ReusesExisting == true)
					continue;
				intent?.ValidateDestinationMapping();
				EnsureDirectory(Path.GetDirectoryName(destination)!);
				if (intent is not null)
				{
					var publication = publications[intent.Sample.Id];
					if (!intent.OverwritesExisting && publication.TryPublishHardLink(createHardLinkForTesting))
						continue;
					if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
					{
						publication.WriteAcquired(layout, document, afterDestinationTruncateForTesting);
						continue;
					}
					if (intent.OverwritesExisting)
						throw new PlatformNotSupportedException("Authorized replacement requires native destination acquisition.");
				}
				staged.Add(StagedStorageFile.Create(destination, stream =>
				{
					if (placement.RelocationEncoding is PendingSampleAsset encoding)
						stream.Write(encoding.Bytes.Span);
					else if (placement.PendingEncoding is PendingSampleAsset pending)
						stream.Write(pending.Bytes.Span);
					else
					{
						using Stream input = SampleAssetPersistence.WithSaveContext(
							(SampleDefinition)document.Objects[placement.SampleId],
							() => ExternalAssetIntegrity.OpenRead(placement.SourceAsset!, FileShare.Read | FileShare.Delete));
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
			foreach (SamplePlacement placement in plan.Placements
				.Where(p => p.Kind != SamplePlacementKind.WriteRelocated).DistinctBy(p => p.TargetAsset))
			{
				ExternalAssetReference asset = placement.TargetAsset;
				SampleAssetPersistence.WithSaveContext((SampleDefinition)document.Objects[placement.SampleId], () =>
				{
					if (!string.Equals(ExternalAssetIntegrity.ComputeSha256(asset, FileShare.Read | FileShare.Delete),
						asset.Sha256, StringComparison.OrdinalIgnoreCase))
						throw new IOException($"Asset '{asset.FullPath}' changed during save.");
				});
			}
			foreach (SampleRelocationIntent intent in relocations)
			{
				intent.ValidateModel(layout, document, mode);
				publications[intent.Sample.Id].VerifyPublished();
			}
			foreach (SampleRelocationIntent intent in relocations)
				publications[intent.Sample.Id].RevalidateBeforeCommit(layout, document, plan.Placements);

			replacement?.RevalidateBeforeCommit(plan.Placements);
			if (!string.Equals(StorageDirectoryAnchor.Resolve(layout.ManifestDirectory), physicalDirectory,
				StringComparison.Ordinal))
				throw new IOException("Manifest directory changed during save.");
			LinkedSampleDestinationProtection.RequireDistinct(manifest, document);
			committedHash = manifestStage.Sha256;
			if (oldHash is null) manifestStage.PublishNew();
			else manifestStage.PublishReplacement(oldHash);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			string cleanup = string.Join(" ", relocations.Select(intent => publications[intent.Sample.Id].AbortDestination())
				.Where(message => message is not null));
			string entries = string.Join(", ", staged.SelectMany(f => new[] { f.StagingPath, f.DestinationPath })
				.Concat(relocations.Where(intent => publications[intent.Sample.Id].CreatedLink)
					.Select(intent => intent.PhysicalDestination)));
			throw new IOException($"Unpacked save failed before manifest commitment. New/staged entries may remain: {entries}. {cleanup} {ex.Message}", ex);
		}

		// Publish the committed model before any best-effort retirement.
		// The workspace establishes its saved baseline even if retirement
		// returns a warning; cleanup cannot roll back a committed save.
		foreach (SamplePlacement placement in plan.Placements)
			((SampleDefinition)document.Objects[placement.SampleId]).MarkAssetPersisted(placement.TargetAsset);
		document.PruneTombstones(retained);
		document.RequiresManifestRepair = false;
		var outcomes = relocations.Select(intent => new SampleRelocationOutcome(intent.Sample.Id,
			publications[intent.Sample.Id].RetireAfterCommit(layout, document, manifest, committedHash,
				beforeRetirementForTesting, deleteForTesting))).ToArray();
		var replacementOutcome = replacement?.RetireAfterCommit(document, manifest, committedHash);
		return new(Committed: true, Retirement: replacementOutcome ?? (outcomes.Length == 1 ? outcomes[0].Retirement : null),
			Relocations: Array.AsReadOnly(outcomes));
	}

	// Own all capabilities together, including partial acquisition failure.
	private sealed class PublicationGroup : IDisposable
	{
		private readonly Dictionary<ObjectId, SampleRelocationPublication> _items = new();

		public PublicationGroup(UnpackedSampleStorageLayout layout, SongDocument document,
			IReadOnlyList<SampleRelocationIntent> intents, IEnumerable<string>? additionalKnownManifests)
		{
			string[]? known = additionalKnownManifests?.ToArray();
			try
			{
				foreach (SampleRelocationIntent intent in intents)
					_items.Add(intent.Sample.Id, SampleRelocationPublication.Prepare(layout, document, intent, known));
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		public SampleRelocationPublication this[ObjectId id] => _items[id];

		public void Dispose()
		{
			foreach (SampleRelocationPublication publication in _items.Values)
				publication.Dispose();
		}
	}

	internal static void EnsureDirectory(string directory)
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
