using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Heresy.Core.Samples;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Scripting.Analysis;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// Owns the single active authoring document and the persistence baseline used
/// by the UI's saved/modified state. The semantic document remains in Core.
/// </summary>
/// <summary>An audio-affecting edit of a shared song object, committed by
/// the authoring layer. Unlike a general document revision, this identifies
/// exactly which dependency can need a live Synth re-publication.</summary>
public sealed class SharedAudioObjectCommittedEventArgs(
	SongDocument document, ObjectId objectId, uint audioRevision) : EventArgs
{
	public SongDocument Document { get; } = document;
	public ObjectId ObjectId { get; } = objectId;
	public uint AudioRevision { get; } = audioRevision;
}

public sealed class DocumentWorkspace
{
	private SongSavedBaseline _savedBaseline;
	private readonly CheckpointHistory<SongHistoryEntry> _songHistory;
	private SongContentIdentity? _cachedContent;
	private SongPlacementIdentity _cachedPlacement = SongPlacementIdentity.Empty;
	private uint _cachedRevision;

	public DocumentWorkspace()
	{
		Document = new SongDocument();
		SongHistorySnapshot initial = CaptureCheckpoint(Document);
		_songHistory = new(new SongHistoryEntry(initial, null), new SongHistoryEntryComparer());
		_savedBaseline = new(initial.SavedContent, Placement: initial.SavedPlacement);
		CacheContent(initial.SavedContent, initial.SavedPlacement);
	}

	public SongDocument Document { get; private set; }

	/// <summary>Fired only after a successful audio-affecting edit to a shared
	/// Envelope or Filter. The caller owns mutation and revision increment;
	/// this notification never modifies the song or opens an audio session.</summary>
	public event EventHandler<SharedAudioObjectCommittedEventArgs>? SharedAudioObjectCommitted;

	/// <summary>Successful explicit or implicit Save has published its
	/// persisted baseline and refreshed cached content. This is not an
	/// authored history boundary or an audio notification.</summary>
	public event EventHandler? SavedBaselineEstablished;

	internal void NotifySharedAudioObjectCommitted(ObjectId objectId)
	{
		if (objectId.IsNone)
			throw new ArgumentOutOfRangeException(nameof(objectId));
		SharedAudioObjectCommitted?.Invoke(this,
			new SharedAudioObjectCommittedEventArgs(
				Document, objectId, Document.AudioRevision));
	}

	public string? FilePath { get; private set; }

	public JsonAssetPathMode? JsonPathMode { get; private set; }

	public string DisplayName
		=> FilePath is null
			? "Untitled"
			: Path.GetFileName(FilePath);

	public bool IsModified
	{
		get
		{
			SongContentIdentity content = CurrentContent();
			return _savedBaseline.IsModified(content, _cachedPlacement);
		}
	}

	public bool CanUndoSong => _songHistory.CanUndo;
	public bool CanRedoSong => _songHistory.CanRedo;

	public IReadOnlyList<SamplePlacementWarning> LastPlacementWarnings { get; private set; }
		= Array.Empty<SamplePlacementWarning>();

	/// <summary>Domain entry point; the Sample editor owns its local
	/// checkpoint and the usual song-session boundary.</summary>
	internal bool CanMoveSamples => FilePath is not null && SongDocumentStorage.IsJsonPath(FilePath)
		&& File.Exists(FilePath);

	internal bool CanMoveSample(SampleDefinition sample) => CanMoveSamples
		|| (sample.Asset?.IsLinked == true && FilePath is not null
			&& SongDocumentStorage.IsPackagePath(FilePath) && File.Exists(FilePath));

	internal bool CanRetireMoveSource(SampleDefinition sample)
		=> CanRetireMoveSource(sample, out _);

	internal bool CanRetireMoveSource(SampleDefinition sample, out string diagnostic)
	{
		if (!CanMoveSample(sample))
		{
			diagnostic = "Move requires a current saved song and an eligible Sample.";
			return false;
		}
		return SampleHistoryPersistence.CanRetireMoveSource(FilePath!, Document, sample, out diagnostic);
	}

	internal PreparedSampleMove PrepareSampleMove(SampleDefinition sample, string destination, bool allowOverwrite = false,
		bool preserveSource = false)
	{
		if (!CanMoveSample(sample))
			throw new InvalidOperationException("Move requires a current saved song and an eligible Sample.");
		return SampleHistoryPersistence.PrepareMove(FilePath!, Document, sample, destination,
			JsonPathMode ?? JsonAssetPathMode.Relative, allowOverwrite, preserveSource);
	}

	internal bool MoveSample(PreparedSampleMove prepared, bool reuseConfirmed)
		=> MoveSample(prepared, reuseConfirmed, out _);

	internal bool MoveSample(PreparedSampleMove prepared, bool reuseConfirmed, out SampleMoveOutcome outcome)
	{
		if (!CanMoveSamples && !(prepared.IsLinked && FilePath is not null
			&& SongDocumentStorage.IsPackagePath(FilePath) && File.Exists(FilePath)))
			throw new InvalidOperationException("Move requires a current saved song and an eligible Sample.");
		if (!SampleHistoryPersistence.CommitMove(FilePath!, Document, prepared,
			JsonPathMode ?? JsonAssetPathMode.Relative, reuseConfirmed, out var warnings, out outcome,
			RoslynScriptObjectReferenceAnalyzer.Instance))
			return false;
		LastPlacementWarnings = warnings;
		if (!outcome.RestoredMissingFile)
			EstablishSavedBaseline();
		return true;
	}

	internal bool MoveSample(SampleDefinition sample, string destination)
		=> MoveSample(sample, destination, out _);

	internal bool MoveSample(SampleDefinition sample, string destination, out SampleMoveOutcome outcome)
	{
		if (!CanMoveSample(sample))
			throw new InvalidOperationException("Move requires a current saved song and an eligible Sample.");
		if (!SampleHistoryPersistence.Move(FilePath!, Document, sample, destination,
			JsonPathMode ?? JsonAssetPathMode.Relative, out var warnings, out outcome,
			RoslynScriptObjectReferenceAnalyzer.Instance))
			return false;
		LastPlacementWarnings = warnings;
		if (!outcome.RestoredMissingFile)
			EstablishSavedBaseline();
		return true;
	}

	internal SampleReplacementResult ReplaceSampleAsset(SampleDefinition sample,
		Func<SampleDefinition, bool> prepare, string? savePath = null,
		JsonAssetPathMode? mode = null, IReadOnlySet<ObjectId>? approvedExternalCopies = null)
	{
		string path = FilePath ?? savePath
			?? throw new InvalidOperationException("Save the song before optimizing a Sample.");
		var result = SampleAssetReplacement.Commit(path, Document, sample, prepare,
			JsonPathMode ?? mode ?? JsonAssetPathMode.Relative, FilePath,
			RoslynScriptObjectReferenceAnalyzer.Instance, approvedExternalCopies);
		if (!result.Committed) return result;
		FilePath = Path.GetFullPath(path);
		JsonPathMode = SongDocumentStorage.IsJsonPath(path) ? JsonPathMode ?? mode ?? JsonAssetPathMode.Relative : null;
		// A committed physical replacement is a hard boundary, not a normal
		// saved baseline advance. No historical payload may be resurrected.
		SongHistorySnapshot baseline = CaptureCheckpoint(Document, FilePath);
		_songHistory.Reset(new SongHistoryEntry(baseline, null));
		LastPlacementWarnings = Array.Empty<SamplePlacementWarning>();
		_savedBaseline = new(baseline.SavedContent, Placement: baseline.SavedPlacement);
		CacheContent(baseline.SavedContent, baseline.SavedPlacement);
		SavedBaselineEstablished?.Invoke(this, EventArgs.Empty);
		return result;
	}

	internal void RestoreSamplePlacement(SampleDefinition sample, SampleHistoryPayload payload,
		string name, SampleLoop loop, IReadOnlyList<string> placementNames, SampleRegion? region = null)
	{
		if (FilePath is null)
			throw new InvalidOperationException("Placement history replay requires a saved workspace.");
		LastPlacementWarnings = SampleHistoryPersistence.RestoreLocal(FilePath, Document, sample, payload,
			name, loop, placementNames, JsonPathMode ?? JsonAssetPathMode.Relative,
			RoslynScriptObjectReferenceAnalyzer.Instance, region);
		EstablishSavedBaseline();
	}

	/// <summary>Call only at a completed authored operation or editor
	/// session boundary, not on each Changed notification.</summary>
	public bool RecordSongCheckpoint(SongTreeNode? selection = null)
	{
		SongHistorySnapshot snapshot = CaptureCheckpoint(Document, FilePath);
		bool recorded = _songHistory.Record(new SongHistoryEntry(snapshot,
			SongTreeHistorySelection.Capture(Document, selection),
			_songHistory.Current.Snapshot.PlacementEditsTo(snapshot)));
		if (!recorded)
			RefreshCurrentHistoryLocations();
		CacheContent(snapshot.SavedContent, snapshot.SavedPlacement);
		return recorded;
	}

	/// <summary>Only the main song view may invoke these operations. The
	/// caller completes any pending session before replay and rebinds all
	/// views and audio consumers after a successful document replacement.</summary>
	public bool TryUndoSong() => ReplaySong(redo: false);
	public bool TryRedoSong() => ReplaySong(redo: true);

	private bool ReplaySong(bool redo)
	{
		bool restored = redo
			? _songHistory.TryRedo(entry => RestoreCheckpoint(entry, entry.PlacementEdits))
			: _songHistory.TryUndo(entry => RestoreCheckpoint(entry, _songHistory.Current.PlacementEdits));
		if (restored)
			RefreshCurrentHistoryLocations();
		return restored;
	}

	private static SongHistorySnapshot CaptureCheckpoint(SongDocument document, string? path = null)
		=> SongHistorySnapshot.Capture(document, RoslynScriptObjectReferenceAnalyzer.Instance, path);

	private void RefreshCurrentHistoryLocations()
	{
		SongHistoryEntry entry = _songHistory.Current;
		SongHistorySnapshot refreshed = entry.Snapshot.WithObservedLocationsFrom(Document, FilePath);
		if (!ReferenceEquals(refreshed, entry.Snapshot))
			_songHistory.RefreshCurrentMetadata(entry with { Snapshot = refreshed });
	}

	private SongContentIdentity CurrentContent()
	{
		if (_cachedContent is null || _cachedRevision != Document.DocumentRevision)
			CacheContent(SongContentIdentity.Capture(Document,
				RoslynScriptObjectReferenceAnalyzer.Instance), SongPlacementIdentity.Capture(Document));
		return _cachedContent!;
	}

	private void CacheContent(SongContentIdentity content, SongPlacementIdentity placement)
	{
		_cachedContent = content;
		_cachedPlacement = placement;
		_cachedRevision = Document.DocumentRevision;
	}

	public SongTreeNode? ResolveSongCheckpointSelection()
		=> _songHistory.Current.Selection?.Resolve(Document);

	private sealed record SongHistoryEntry(
		SongHistorySnapshot Snapshot, SongTreeHistorySelection? Selection,
		IReadOnlyList<ObjectId>? PlacementEdits = null);

	private sealed class SongHistoryEntryComparer : IEqualityComparer<SongHistoryEntry>
	{
		public bool Equals(SongHistoryEntry? left, SongHistoryEntry? right)
			=> ReferenceEquals(left, right) || (left is not null && right is not null
				&& SongHistorySnapshot.HistoryComparer.Equals(left.Snapshot, right.Snapshot));
		public int GetHashCode(SongHistoryEntry entry)
			=> SongHistorySnapshot.HistoryComparer.GetHashCode(entry.Snapshot);
	}

	private void RestoreCheckpoint(SongHistoryEntry entry, IReadOnlyList<ObjectId>? placementEdits)
	{
		// Stage the complete detached replacement before changing the live
		// workspace. Do not publish events from inside the history callback.
		SongDocument restored = entry.Snapshot.Materialize(Document);
		var transitions = placementEdits ?? Array.Empty<ObjectId>();
		if (transitions.Count != 0)
		{
			if (FilePath is null)
				throw new InvalidOperationException("Placement history replay requires a saved workspace.");
			var warnings = SampleHistoryPersistence.Commit(FilePath, Document, restored,
				entry.Snapshot, transitions, JsonPathMode ?? JsonAssetPathMode.Relative,
				RoslynScriptObjectReferenceAnalyzer.Instance);
			_savedBaseline = new(entry.Snapshot.SavedContent, Placement: entry.Snapshot.SavedPlacement);
			LastPlacementWarnings = warnings;
		}
		else
			LastPlacementWarnings = Array.Empty<SamplePlacementWarning>();
		Document = restored;
		CacheContent(entry.Snapshot.SavedContent, entry.Snapshot.SavedPlacement);
	}

	private void ReplaceDocument(SongDocument document, string? path,
		JsonAssetPathMode? mode, bool recovered = false)
	{
		SongHistorySnapshot initial = CaptureCheckpoint(document, path);
		_songHistory.Reset(new SongHistoryEntry(initial, null));
		LastPlacementWarnings = Array.Empty<SamplePlacementWarning>();
		Document = document;
		FilePath = path;
		JsonPathMode = mode;
		_savedBaseline = new(initial.SavedContent, recovered || document.RequiresManifestRepair, initial.SavedPlacement);
		CacheContent(initial.SavedContent, initial.SavedPlacement);
	}

	public void New() => ReplaceDocument(new SongDocument(), null, null);

	public void Open(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);

		string fullPath = Path.GetFullPath(path);
		SongDocument document = SongDocumentStorage.Load(fullPath);

		// Decode/load and resolve the persisted path mode *before*
		// changing the active workspace. A failed load leaves the old
		// document, dirty state, path and save preference intact.
		JsonAssetPathMode? mode = SongDocumentStorage.IsJsonPath(fullPath)
			? SongDocumentStorage.DetectJsonPathMode(fullPath)
			: null;
		ReplaceDocument(document, fullPath, mode);
	}


	/// <summary>
	/// Stages all sample decoding/recovery before publishing the new document.
	/// Recovered encoded bytes are pending song-owned assets; mark the open
	/// document dirty because the original manifest still names missing files.
	/// Verified automatic path repair also requires Save, without new pending bytes.
	/// </summary>
	public async Task OpenWithRecoveryAsync(
		string path,
		Func<SampleAssetRecoveryRequest, Task<string?>> locateAsync)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(locateAsync);

		string fullPath = Path.GetFullPath(path);
		SongDocument document =
			await SongDocumentStorage.LoadWithRecoveryAsync(fullPath, locateAsync);
		JsonAssetPathMode? mode = SongDocumentStorage.IsJsonPath(fullPath)
			? SongDocumentStorage.DetectJsonPathMode(fullPath)
			: null;

		bool recovered = document.Objects.Values
			.OfType<SampleDefinition>()
			.Any(sample => sample.PendingAsset is not null);
		if (recovered)
			document.MarkChanged(affectsAudio: false);
		ReplaceDocument(document, fullPath, mode, recovered);
	}

	public void Save()
	{
		if (FilePath is null)
			throw new InvalidOperationException(
				"The document does not yet have a file path. Use SaveAs first.");

		SongDocumentStorage.Save(
			FilePath,
			Document,
			JsonPathMode ?? JsonAssetPathMode.Relative,
			RoslynScriptObjectReferenceAnalyzer.Instance, FilePath);
		EstablishSavedBaseline();
	}

	private void EstablishSavedBaseline()
	{
		// Save may relocate assets or prune tombstones without incrementing
		// revision. Recompute explicitly; neither Save nor Save As resets
		// or advances the song history.
		SongContentIdentity content = SongContentIdentity.Capture(Document,
			RoslynScriptObjectReferenceAnalyzer.Instance);
		SongPlacementIdentity placement = SongPlacementIdentity.Capture(Document);
		_savedBaseline = new(content, Placement: placement);
		CacheContent(content, placement);
		RefreshCurrentHistoryLocations();
		SavedBaselineEstablished?.Invoke(this, EventArgs.Empty);
	}

	/// <summary>Ask only about extra copies needed for a relative Save As.
	/// No save is attempted before consent; recheck the workspace afterwards.</summary>
	internal async Task<bool> SaveAsWithExternalCopyConfirmationAsync(
		string path, JsonAssetPathMode mode, Func<int, Task<bool>> confirmAsync)
	{
		ArgumentNullException.ThrowIfNull(confirmAsync);
		string fullPath = Path.GetFullPath(path);
		if (mode != JsonAssetPathMode.Relative || !SongDocumentStorage.IsJsonPath(fullPath))
		{
			SaveAs(fullPath, mode);
			return true;
		}
		SongDocument document = Document;
		string? source = FilePath;
		JsonAssetPathMode? originalMode = JsonPathMode;
		var candidates = SongDocumentStorage.GetExternalCopyCandidates(fullPath, document, source);
		if (candidates.Count == 0)
		{
			SaveAs(fullPath, mode);
			return true;
		}
		uint revision = document.DocumentRevision;
		string snapshot = SongDocumentJson.SerializeAuthoringSnapshot(document);
		if (!await confirmAsync(candidates.Count))
			return false;
		if (!ReferenceEquals(Document, document) || FilePath != source || JsonPathMode != originalMode
			|| document.DocumentRevision != revision
			|| SongDocumentJson.SerializeAuthoringSnapshot(document) != snapshot
			|| !candidates.SequenceEqual(SongDocumentStorage.GetExternalCopyCandidates(fullPath, document, source)))
			throw new InvalidOperationException("The song or Sample references changed while confirming Save As. Please try again.");
		SaveAsCore(fullPath, mode, candidates.ToHashSet());
		return true;
	}

	public void SaveAs(
		string path,
		JsonAssetPathMode jsonPathMode = JsonAssetPathMode.Relative)
		=> SaveAsCore(path, jsonPathMode, null);

	private void SaveAsCore(string path, JsonAssetPathMode jsonPathMode,
		IReadOnlySet<ObjectId>? approvedExternalCopies)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);

		string fullPath = Path.GetFullPath(path);
		SongDocumentStorage.Save(
			fullPath,
			Document,
			jsonPathMode,
			RoslynScriptObjectReferenceAnalyzer.Instance, FilePath, approvedExternalCopies);

		FilePath = fullPath;
		JsonPathMode = SongDocumentStorage.IsJsonPath(fullPath)
			? jsonPathMode
			: null;
		EstablishSavedBaseline();
	}
}
