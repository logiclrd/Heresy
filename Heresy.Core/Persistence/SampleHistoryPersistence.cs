using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;

namespace Heresy.Core.Persistence;

/// <summary>Persistence warnings describe committed operations, not a
/// failure to restore the requested authored state.</summary>
public sealed record SamplePlacementWarning(ObjectId SampleId, string? OriginalPath, string Diagnostic);

/// <summary>Authoring-thread boundary for a full-song save of historical
/// placement transitions. The caller owns publication of the detached
/// document and history cursor after this returns successfully.</summary>
public static class SampleHistoryPersistence
{
	/// <summary>Establish one explicit location and the full resulting
	/// song. A verified no-op neither saves nor mints an authored edit.
	/// The caller owns the workspace baseline and history boundary.</summary>
	public static bool Move(string manifestPath, SongDocument document, SampleDefinition sample,
		string destination, JsonAssetPathMode mode, out IReadOnlyList<SamplePlacementWarning> warnings,
		IScriptObjectReferenceAnalyzer? analyzer = null)
	{
		var layout = new UnpackedSampleStorageLayout(manifestPath);
		var intent = SampleRelocationIntent.Create(layout, document, sample, mode, destination);
		var placement = SampleStoragePlacement.FromPath(layout.ManifestPath, destination);
		var result = UnpackedSongSave.Execute(layout.ManifestPath, document, mode, analyzer,
			layout.ManifestPath, relocation: intent);
		if (!result.Committed)
		{
			warnings = Array.Empty<SamplePlacementWarning>();
			return false;
		}
		sample.RecordAuthoredPlacement(placement);
		warnings = Warnings(result);
		document.MarkChanged(affectsAudio: false);
		return true;
	}

	public static IReadOnlyList<SamplePlacementWarning> Commit(string manifestPath,
		SongDocument current, SongDocument restored, SongHistorySnapshot target,
		IReadOnlyList<ObjectId> transitions, JsonAssetPathMode mode,
		IScriptObjectReferenceAnalyzer? analyzer = null)
		=> Warnings(CommitCore(manifestPath, current, restored, target, transitions, mode, analyzer));

	internal static UnpackedSaveResult CommitCore(string manifestPath,
		SongDocument current, SongDocument restored, SongHistorySnapshot target,
		IReadOnlyList<ObjectId> transitions, JsonAssetPathMode mode,
		IScriptObjectReferenceAnalyzer? analyzer = null,
		Action? beforeManifestCommitForTesting = null,
		Func<string, string, NativeFileIdentity, NativeHardLinkResult>? createHardLinkForTesting = null,
		Func<NativeDeletionReservation, NativeDeletionResult>? deleteForTesting = null)
	{
		ArgumentNullException.ThrowIfNull(current);
		ArgumentNullException.ThrowIfNull(restored);
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(transitions);
		if (ReferenceEquals(current, restored) || transitions.Count == 0
			|| !SongDocumentStorage.IsJsonPath(manifestPath))
			throw new InvalidOperationException("Placement replay requires a detached target and current unpacked manifest.");

		var layout = new UnpackedSampleStorageLayout(manifestPath);
		var expected = current.Objects.Values.OfType<SampleDefinition>()
			.Where(sample => restored.Objects.TryGetValue(sample.Id, out SongObject? obj)
				&& obj is SampleDefinition next && sample.AuthoredPlacement != next.AuthoredPlacement)
			.Select(sample => sample.Id).ToHashSet();
		if (expected.Count != transitions.Count || !expected.SetEquals(transitions))
			throw new InvalidOperationException("Placement replay must include every changed Sample in the target document.");
		var intents = new List<SampleRelocationIntent>();
		var automatic = new List<ObjectId>();
		var seen = new HashSet<ObjectId>();
		foreach (ObjectId id in transitions.OrderBy(id => id.Value))
		{
			if (!seen.Add(id) || current.Objects[id] is not SampleDefinition source
				|| restored.Objects[id] is not SampleDefinition destination)
				throw new InvalidOperationException("Invalid historical Sample placement transition.");
			var payload = target.GetSamplePayload(id);
			if (source.AuthoredPlacement == payload.AuthoredPlacement
				|| destination.AuthoredPlacement != payload.AuthoredPlacement
				|| !ReferenceEquals(destination.RetainedEncoding, payload.Encoding)
				|| !ReferenceEquals(destination.PcmData, payload.Pcm))
				throw new InvalidOperationException("Historical target payload or placement does not match the transition.");

			// The observed location is the actual historical result. The
			// marker identifies the boundary, not a permanent constraint on
			// subsequent incidental allocations or encoding replacements.
			if (payload.ObservedPlacement is SampleStoragePlacement location)
				intents.Add(SampleRelocationIntent.CreateHistorical(layout, restored, destination,
					mode, location.Resolve(layout.ManifestPath), current, source));
			else
			{
				if (destination.PendingAsset is null)
					throw new InvalidOperationException("Automatic historical placement requires pending bytes.");
				automatic.Add(id);
			}
		}

		// Allocate automatic historical names through the normal planner
		// with all exact destinations reserved. Promote the resulting
		// names to explicit transaction intents so retirement still uses
		// the corresponding live source, not the detached pending payload.
		if (automatic.Count != 0)
		{
			var provisional = UnpackedSamplePlacementPlan.CreateBatch(layout, restored, mode, layout,
				StorageDirectoryAnchor.Resolve(layout.ManifestDirectory), intents);
			var byId = provisional.Placements.ToDictionary(p => p.SampleId);
			foreach (ObjectId id in automatic)
				intents.Add(SampleRelocationIntent.CreateHistorical(layout, restored,
					(SampleDefinition)restored.Objects[id], mode, byId[id].TargetAsset.FullPath,
					current, (SampleDefinition)current.Objects[id]));
		}

		return UnpackedSongSave.ExecuteBatch(layout.ManifestPath, restored, mode, analyzer,
			layout.ManifestPath, intents, beforeManifestCommitForTesting,
			createHardLinkForTesting: createHardLinkForTesting, deleteForTesting: deleteForTesting);
	}

	internal static IReadOnlyList<SamplePlacementWarning> Warnings(UnpackedSaveResult result)
	{
		if (!result.Committed)
			throw new InvalidOperationException("Expected a committed placement transaction.");
		return Array.AsReadOnly((result.Relocations ?? Array.Empty<SampleRelocationOutcome>())
			.Where(outcome => outcome.Retirement.Kind is SampleRetirementOutcomeKind.RetainedWarning
				or SampleRetirementOutcomeKind.DeferredWarning)
			.Select(outcome => new SamplePlacementWarning(outcome.SampleId, outcome.Retirement.OriginalPath,
				outcome.Retirement.Diagnostic ?? outcome.Retirement.Kind.ToString())).ToArray());
	}
}
