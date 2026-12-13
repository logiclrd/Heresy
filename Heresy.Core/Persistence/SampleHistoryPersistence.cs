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
public sealed class PreparedSampleMove
{
	internal PreparedSampleMove(SampleRelocationIntent intent) => Intent = intent;
	internal SampleRelocationIntent Intent { get; }
	public string Destination => Intent.TargetAsset.FullPath;
	public bool IsNoOp => Intent.IsNoOp;
	public bool RequiresReuseConfirmation => Intent.ReusesExisting && !Intent.IsNoOp;
	public bool RequiresOverwriteConfirmation => Intent.OverwritesExisting;
	public bool RequiresDestinationConfirmation => RequiresReuseConfirmation || RequiresOverwriteConfirmation;
}

public static class SampleHistoryPersistence
{
	/// <summary>Nonmutating preview of a chosen destination. The capability
	/// captures exact target identity; destructive replacement is opt-in.</summary>
	public static PreparedSampleMove PrepareMove(string manifestPath, SongDocument document,
		SampleDefinition sample, string destination, JsonAssetPathMode mode, bool allowOverwrite = false)
		=> new(SampleRelocationIntent.PrepareInteractive(new(manifestPath), document, sample, mode, destination, allowOverwrite));

	public static bool CommitMove(string manifestPath, SongDocument document, PreparedSampleMove prepared,
		JsonAssetPathMode mode, bool reuseConfirmed, out IReadOnlyList<SamplePlacementWarning> warnings,
		IScriptObjectReferenceAnalyzer? analyzer = null)
	{
		ArgumentNullException.ThrowIfNull(prepared);
		if (prepared.RequiresDestinationConfirmation && !reuseConfirmed)
			throw new InvalidOperationException("Existing destination reuse or replacement has not been confirmed.");
		return CommitMoveCore(new(manifestPath), document, prepared.Intent, mode, out warnings, analyzer);
	}

	/// <summary>Establish one explicit location and the full resulting
	/// song. A verified no-op neither saves nor mints an authored edit.
	/// The caller owns the workspace baseline and history boundary.</summary>
	public static bool Move(string manifestPath, SongDocument document, SampleDefinition sample,
		string destination, JsonAssetPathMode mode, out IReadOnlyList<SamplePlacementWarning> warnings,
		IScriptObjectReferenceAnalyzer? analyzer = null)
	{
		var layout = new UnpackedSampleStorageLayout(manifestPath);
		var intent = SampleRelocationIntent.Create(layout, document, sample, mode, destination);
		return CommitMoveCore(layout, document, intent, mode, out warnings, analyzer);
	}

	private static bool CommitMoveCore(UnpackedSampleStorageLayout layout, SongDocument document,
		SampleRelocationIntent intent, JsonAssetPathMode mode, out IReadOnlyList<SamplePlacementWarning> warnings,
		IScriptObjectReferenceAnalyzer? analyzer)
	{
		var placement = SampleStoragePlacement.FromPath(layout.ManifestPath, intent.TargetAsset.FullPath);
		var result = UnpackedSongSave.Execute(layout.ManifestPath, document, mode, analyzer,
			layout.ManifestPath, relocation: intent);
		if (!result.Committed)
		{
			warnings = Array.Empty<SamplePlacementWarning>();
			return false;
		}
		intent.Sample.RecordAuthoredPlacement(placement);
		warnings = Warnings(result);
		document.MarkChanged(affectsAudio: false);
		return true;
	}

	/// <summary>Replay one local editor checkpoint without replacing the
	/// live document or any of its objects. The detached full-song save
	/// is authoritative; only after commitment publish the selected
	/// Sample state and the ordinary Save housekeeping to live objects.</summary>
	public static IReadOnlyList<SamplePlacementWarning> RestoreLocal(string manifestPath,
		SongDocument document, SampleDefinition sample, SampleHistoryPayload payload,
		string name, SampleLoop loop, IReadOnlyList<string> placementNames,
		JsonAssetPathMode mode, IScriptObjectReferenceAnalyzer? analyzer = null)
	{
		ArgumentNullException.ThrowIfNull(placementNames);
		if (!document.Objects.TryGetValue(sample.Id, out SongObject? obj) || !ReferenceEquals(obj, sample)
			|| sample.Id != payload.Id || sample.AuthoredPlacement == payload.AuthoredPlacement)
			throw new InvalidOperationException("Local placement replay requires a current Sample and a changed placement marker.");
		var livePlacements = TreePlacements(document.Root, sample.Id).ToArray();
		if (livePlacements.Length != placementNames.Count)
			throw new InvalidOperationException("Sample tree placements changed outside this session.");
		bool sameAudio = sample.PcmData is SamplePcmData pcm && pcm.HasSameAudio(payload.Pcm)
			&& sample.RetainedEncoding?.Sha256 == payload.Encoding.Sha256;
		bool affectsAudio = !sameAudio || sample.Loop != loop;

		var detached = SongHistorySnapshot.Capture(document, analyzer, manifestPath).Materialize(document, manifestPath, mode);
		var target = (SampleDefinition)detached.Objects[sample.Id];
		payload.RestoreInto(target, manifestPath, mode);
		target.Name = name;
		target.Loop = loop;
		var targetPlacements = TreePlacements(detached.Root, sample.Id).ToArray();
		for (int index = 0; index < targetPlacements.Length; index++)
			targetPlacements[index].Name = placementNames[index];

		// Capture the resulting authored state, retaining the *historical*
		// location hint supplied by the local checkpoint rather than the
		// pending placeholder created by detached materialization.
		var snapshot = SongHistorySnapshot.Capture(detached, analyzer, manifestPath);
		var result = CommitLocalCore(manifestPath, document, detached, snapshot, payload, mode, analyzer);
		var warnings = Warnings(result);

		// No more filesystem work. Preserve every live instance and the
		// actual current PCM instance for placement-only history traversal.
		sample.SetLoadedPcm(sameAudio ? sample.PcmData! : target.PcmData!,
			target.Asset!, target.RetainedEncoding!);
		sample.AuthoredPlacement = target.AuthoredPlacement;
		sample.LinkedSourceEditId = target.LinkedSourceEditId;
		sample.Name = name;
		sample.Loop = loop;
		for (int index = 0; index < livePlacements.Length; index++)
			livePlacements[index].Name = placementNames[index];
		foreach (SampleDefinition other in document.Objects.Values.OfType<SampleDefinition>())
			if (other.Id != sample.Id)
				other.MarkAssetPersisted(((SampleDefinition)detached.Objects[other.Id]).Asset!);
		document.PruneTombstones(detached.Tombstones.Keys.ToHashSet());
		document.RequiresManifestRepair = false;
		document.MarkChanged(affectsAudio);
		return warnings;
	}

	private static IEnumerable<SongTreeObject> TreePlacements(SongTreeFolder folder, ObjectId id)
	{
		foreach (SongTreeNode child in folder.Children)
		{
			if (child is SongTreeObject placement && placement.ObjectId == id)
				yield return placement;
			else if (child is SongTreeFolder nested)
				foreach (SongTreeObject item in TreePlacements(nested, id))
					yield return item;
		}
	}

	private static UnpackedSaveResult CommitLocalCore(string manifestPath, SongDocument current,
		SongDocument restored, SongHistorySnapshot snapshot, SampleHistoryPayload payload,
		JsonAssetPathMode mode, IScriptObjectReferenceAnalyzer? analyzer)
		=> CommitCore(manifestPath, current, restored, snapshot, [payload.Id], mode, analyzer,
			localPayload: payload);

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
		Func<NativeDeletionReservation, NativeDeletionResult>? deleteForTesting = null,
		SampleHistoryPayload? localPayload = null)
	{
		ArgumentNullException.ThrowIfNull(current);
		ArgumentNullException.ThrowIfNull(restored);
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(transitions);
		if (ReferenceEquals(current, restored) || transitions.Count == 0
			|| !File.Exists(manifestPath))
			throw new InvalidOperationException("Placement replay requires a detached target and existing current song.");

		bool packed = SongDocumentStorage.IsPackagePath(manifestPath);
		if (!packed && !SongDocumentStorage.IsJsonPath(manifestPath))
			throw new InvalidOperationException("Unsupported placement replay storage form.");
		var expected = current.Objects.Values.OfType<SampleDefinition>()
			.Where(sample => restored.Objects.TryGetValue(sample.Id, out SongObject? obj)
				&& obj is SampleDefinition next && sample.AuthoredPlacement != next.AuthoredPlacement)
			.Select(sample => sample.Id).ToHashSet();
		// Common-ID changes are mandatory. Membership edges are supplied
		// by the history owner, which distinguishes coalesced creation+Move
		// from ordinary deletion of an already moved Sample.
		if (!expected.IsSubsetOf(transitions))
			throw new InvalidOperationException("Placement replay must include every changed Sample in the target document.");
		var inventory = new HashSet<ObjectId>();
		foreach (ObjectId id in transitions)
		{
			current.Objects.TryGetValue(id, out SongObject? oldObject);
			restored.Objects.TryGetValue(id, out SongObject? newObject);
			var oldSample = oldObject as SampleDefinition;
			var newSample = newObject as SampleDefinition;
			if (!inventory.Add(id) || (oldSample is null && newSample is null)
				|| oldSample?.AuthoredPlacement == newSample?.AuthoredPlacement)
				throw new InvalidOperationException("Invalid historical placement edge.");
			if (newSample is not null)
			{
				var payload = localPayload is not null && localPayload.Id == id ? localPayload : target.GetSamplePayload(id);
				if (newSample.AuthoredPlacement != payload.AuthoredPlacement
					|| !ReferenceEquals(newSample.RetainedEncoding, payload.Encoding)
					|| !ReferenceEquals(newSample.PcmData, payload.Pcm))
					throw new InvalidOperationException("Historical target payload or placement does not match the transition.");
			}
		}

		// Defend the persistence boundary even for direct Core callers
		// that materialized a snapshot without workspace context.
		foreach (SampleDefinition sample in restored.Objects.Values.OfType<SampleDefinition>())
			SampleHistoryPayload.ConstrainToStorage(sample, manifestPath, mode);

		// Packed storage cannot materialize a filesystem placement. Restore
		// the authored result and commit the ordinary package representation.
		// No historical unpacked pathname is read, written or retired.
		if (packed)
		{
			beforeManifestCommitForTesting?.Invoke();
			SongDocumentStorage.Save(manifestPath, restored, mode, analyzer, manifestPath);
			return new(Committed: true);
		}

		var layout = new UnpackedSampleStorageLayout(manifestPath);
		var intents = new List<SampleRelocationIntent>();
		var automatic = new List<ObjectId>();
		foreach (ObjectId id in transitions.OrderBy(id => id.Value))
		{
			// Removal is an ordinary deletion in the target graph, but
			// this edge still owes a Save. There is no Move destination,
			// hence no explicit retirement authority for the removed asset.
			if (!restored.Objects.TryGetValue(id, out SongObject? obj) || obj is not SampleDefinition destination)
				continue;
			var payload = localPayload is not null && localPayload.Id == id ? localPayload : target.GetSamplePayload(id);
			// Redo of coalesced creation+Move has no live original.
			// The detached pending Sample supplies copy-only provenance.
			SongDocument sourceDocument = current.Objects.ContainsKey(id) ? current : restored;
			var source = (SampleDefinition)sourceDocument.Objects[id];

			// The observed location is the actual historical result. The
			// marker identifies the boundary, not a permanent constraint on
			// subsequent incidental allocations or encoding replacements.
			// Undoing a Move away from a link reinstates the reference,
			// never writes the historical source or retires the moved copy.
			// The ordinary planner must verify the linked source first.
			if (destination.Asset?.IsLinked == true || payload.ObservedAsset?.IsLinked == true)
				continue; // Incompatible historical links are ordinary pending copies; no retirement.
			if (payload.ObservedPlacement is SampleStoragePlacement location)
				intents.Add(SampleRelocationIntent.CreateHistorical(layout, restored, destination,
					mode, location.Resolve(layout.ManifestPath), sourceDocument, source));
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
			{
				SongDocument sourceDocument = current.Objects.ContainsKey(id) ? current : restored;
				intents.Add(SampleRelocationIntent.CreateHistorical(layout, restored,
					(SampleDefinition)restored.Objects[id], mode, byId[id].TargetAsset.FullPath,
					sourceDocument, (SampleDefinition)sourceDocument.Objects[id]));
			}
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
