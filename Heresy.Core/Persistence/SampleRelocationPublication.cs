using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;

using Heresy.Core.Assets;

using Heresy.Core.Objects;

namespace Heresy.Core.Persistence;

/// <summary>
/// Lifetime of the explicit relocation's publication capability. Preparation
/// is non-mutating; only the new destination may be published before manifest
/// commitment. Retirement requires a fresh reference and identity check
/// on both sides of the manifest commitment boundary.
/// </summary>
internal sealed class SampleRelocationPublication : IDisposable
{
	private readonly SampleRelocationIntent _intent;
	private readonly NativeDeletionReservation? _reservation;
	private readonly SampleRetirementAssessment _initialAssessment;
	private readonly string[]? _knownManifests;
	private SampleRetirementAssessment? _blocked;
	private NativeFileIdentity? _publishedIdentity;
	private AcquiredSampleDestination? _destination;

	private SampleRelocationPublication(SampleRelocationIntent intent, NativeDeletionReservation? reservation,
		SampleRetirementAssessment initialAssessment, string[]? knownManifests)
	{
		_intent = intent;
		_reservation = reservation;
		_initialAssessment = initialAssessment;
		_knownManifests = knownManifests;
	}

	public bool CreatedLink { get; private set; }

	public static SampleRelocationPublication Prepare(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleRelocationIntent intent, IEnumerable<string>? additionalKnownManifests)
	{
		string[]? known = additionalKnownManifests?.Select(Path.GetFullPath).ToArray();
		// A copy-only action must not gain retirement authority even if
		// a reference disappears while the destination picker is open.
		if (intent.PreserveSource || intent.IsPathOnly)
			return new(intent, null, new(SampleRetirementStatus.NotOwned,
				Diagnostic: "The selected Move action preserves the source."), known);
		// Historical reuse of the current exact name is a successful save
		// boundary, not authority to delete that name.
		if (intent.SourceAsset is not null
			&& string.Equals(intent.SourceAsset.FullPath, intent.TargetAsset.FullPath, StringComparison.Ordinal))
			return new(intent, null, new(SampleRetirementStatus.NotOwned,
				Diagnostic: "Historical destination is already the current name."), known);
		var assessment = SampleRetirementEligibility.Assess(layout, intent.SourceDocument, intent.SourceSample, known, intent.AuthorizedRetirementManifests);
		if (assessment.Status != SampleRetirementStatus.Eligible)
		{
			if (intent.IsInteractive && assessment.ManifestFailures is { Count: > 0 })
				throw new IOException($"Source retirement requires confirmation:{Environment.NewLine}{assessment.Diagnostic}");
			return new(intent, null, assessment, known);
		}

		var result = NativeStorageFile.TryReserveDeletion(assessment.PhysicalPath!, assessment.Identity!.Value);
		if (result.Status != NativeStorageStatus.Success || result.Reservation is null)
		{
			if (intent.IsHistorical)
				return new(intent, null, assessment, known)
				{
					_blocked = new(SampleRetirementStatus.Uncertain, Diagnostic:
						$"Cannot reserve original for retirement: {result.Status}. {result.Diagnostic}")
				};
			throw new IOException($"Cannot reserve original Sample '{assessment.PhysicalPath}' for relocation: "
				+ $"{result.Status}. {result.Diagnostic}");
		}
		return new(intent, result.Reservation, assessment, known);
	}

	/// <summary>
	/// If the eligible original still contains the retained bytes, try the
	/// no-replace link operation. A genuinely uncreated destination may fall
	/// back to staging retained bytes. Never retry an ambiguous publication.
	/// </summary>
	public bool TryPublishHardLink(
		Func<string, string, NativeFileIdentity, NativeHardLinkResult>? createHardLinkForTesting)
	{
		_intent.ValidateDestinationMapping();
		if (_reservation is null)
			return false;

		string source = _reservation.Path;
		var probe = NativeStorageFile.Inspect(source);
		if (probe.Status != NativeStorageStatus.Success
			|| probe.Information!.Value.Identity != _reservation.Identity)
			throw new IOException($"Reserved original Sample '{source}' changed identity before publication.");

		if (probe.Information.Value.LinkCount != _initialAssessment.InitialLinkCount
			|| !SampleRelocationIntent.MatchesEncoding(source, _intent.Encoding))
			return false;

		var result = createHardLinkForTesting is null
			? NativeStorageFile.TryCreateHardLink(source, _intent.PhysicalDestination, _reservation.Identity)
			: createHardLinkForTesting(source, _intent.PhysicalDestination, _reservation.Identity);
		CreatedLink = result.CreatedEntry;
		if (result.Status == NativeStorageStatus.Success && result.CreatedEntry)
			return true;

		if (!result.CreatedEntry && result.Status is (NativeStorageStatus.Unsupported
			or NativeStorageStatus.CrossDevice or NativeStorageStatus.AccessDenied
			or NativeStorageStatus.SharingViolation or NativeStorageStatus.Failed)
			&& StoragePathInspector.Inspect(_intent.PhysicalDestination) is
				{ Status: StoragePathStatus.Missing } missing
			&& string.Equals(missing.Component, _intent.PhysicalDestination, StringComparison.Ordinal))
			return false;

		throw new IOException($"Cannot publish explicit Sample hard link '{_intent.PhysicalDestination}': "
			+ $"{result.Status}. {result.Diagnostic}");
	}

	/// <summary>Independent publication acquires the final name, not a
	/// temporary path. An existing target is never truncated until its
	/// acquired identity and the protected reference graph are checked.</summary>
	public void WriteAcquired(UnpackedSampleStorageLayout layout, SongDocument document,
		Action? afterTruncateForTesting)
	{
		_intent.ValidateDestinationMapping();
		_destination = AcquiredSampleDestination.Acquire(_intent.PhysicalDestination,
			create: !_intent.OverwritesExisting, expectedExisting: _intent.OverwritesExisting ? _intent.ExistingIdentity : null);
		if (_intent.OverwritesExisting)
			SampleOverwriteProtection.RequireUnreferenced(layout, document, _destination.Path,
				_destination.Identity, _knownManifests, _intent.AuthorizedOverwriteManifests);
		_destination.WriteEncoding(_intent.Encoding.Bytes.Span, afterTruncateForTesting);
		_publishedIdentity = _destination.Identity;
	}

	public string? AbortDestination()
	{
		if (_destination is null)
			return null;
		var destination = _destination;
		_destination = null;
		var state = destination.State;
		var result = destination.Abort();
		if (state == SampleDestinationState.Verified)
			return $"Verified destination retained at '{destination.Path}'.";
		if (state == SampleDestinationState.Incomplete && result.Disposition != NativeDeletionDisposition.Removed)
			return $"Incomplete destination cleanup '{destination.Path}': {result.Status}. {result.Diagnostic}";
		return null;
	}

	public void VerifyPublished()
	{
		_intent.ValidateDestinationMapping();
		string destination = _intent.PhysicalDestination;
		if (StoragePathInspector.Inspect(destination).Status != StoragePathStatus.ExistingFileEntry)
			throw new IOException($"Relocated Sample '{destination}' is not an ordinary file entry.");

		var probe = SampleRelocationIntent.InspectDestination(destination, _intent.TargetAsset.IsLinked);
		if (probe.Status != NativeStorageStatus.Success && probe.Status != NativeStorageStatus.Unsupported)
			throw new IOException($"Cannot verify relocated Sample '{destination}': {probe.Status}.");

		if (probe.Status == NativeStorageStatus.Success)
		{
			NativeFileIdentity identity = probe.Information!.Value.Identity;
			if (_intent.ExistingIdentity is NativeFileIdentity existing && identity != existing)
				throw new IOException("Historical destination identity changed since planning.");
			if (_publishedIdentity is NativeFileIdentity previous && identity != previous)
				throw new IOException("Relocation destination identity changed after verification.");
			if (!CreatedLink && _reservation is not null && identity == _reservation.Identity)
				throw new IOException("Independent relocation destination unexpectedly aliases the original.");
			_publishedIdentity = identity;
		}
		else if (_publishedIdentity is not null || _intent.ExistingIdentity is not null)
			throw new IOException("Cannot reverify relocation destination identity.");

		if (CreatedLink)
		{
			var source = NativeStorageFile.Inspect(_reservation!.Path);
			if (probe.Status != NativeStorageStatus.Success || source.Status != NativeStorageStatus.Success
				|| probe.Information!.Value.Identity != _reservation.Identity
				|| source.Information!.Value.Identity != _reservation.Identity)
				throw new IOException("Relocation hard-link identity changed before manifest commitment.");
		}

		// The Windows DELETE reservation is on the same file object when
		// linked; the reader must share DELETE. Exact bytes, not merely
		// equal length or successful hard-link creation, are required.
		if (_destination is not null)
			_destination.VerifyName();
		if (!(_destination?.MatchesEncoding(_intent.Encoding.Bytes.Span)
			?? SampleRelocationIntent.MatchesEncoding(destination, _intent.Encoding)))
			throw new IOException($"Relocated Sample '{destination}' changed before manifest commitment.");
	}

	/// <summary>Called after destination verification and before commit.
	/// A new sharing conflict cannot justify publishing a mutable hard-link
	/// alias. Independent publication can still commit without retirement.</summary>
	public void RevalidateBeforeCommit(UnpackedSampleStorageLayout layout, SongDocument document,
		IReadOnlyList<SamplePlacement> placements)
	{
		if (_reservation is null)
			return;
		var assessment = SampleRetirementEligibility.Reassess(layout, document, _intent,
			_reservation, _initialAssessment.InitialLinkCount, CreatedLink, committed: false, _knownManifests, placements);
		if (assessment.Status == SampleRetirementStatus.Eligible)
			return;
		if (_intent.IsInteractive && assessment.ManifestFailures is { Count: > 0 })
			throw new IOException($"Source retirement requires new confirmation:{Environment.NewLine}{assessment.Diagnostic}");
		_blocked = assessment;
		if (CreatedLink)
			throw new IOException($"Cannot commit relocation hard link: {assessment.Status}. {assessment.Diagnostic}");
	}

	/// <summary>Called only after successful manifest replacement and live
	/// publication. A failed cleanup cannot uncommit the save. The caller
	/// receives a distinct result and must never retry deletion by path.</summary>
	public SampleRetirementOutcome RetireAfterCommit(UnpackedSampleStorageLayout layout, SongDocument document,
		string physicalManifest, string committedHash, Action? beforeRetirementForTesting,
		Func<NativeDeletionReservation, NativeDeletionResult>? deleteForTesting)
	{
		string? original = _intent.SourceAsset?.FullPath;
		if (_blocked is SampleRetirementAssessment blocked)
			return new(SampleRetirementOutcomeKind.RetainedWarning, original, blocked.Status, blocked.Diagnostic);
		if (_reservation is null)
			return new(SampleRetirementOutcomeKind.CopyOnly, original,
				_initialAssessment.Status, _initialAssessment.Diagnostic);

		try
		{
			beforeRetirementForTesting?.Invoke();
			// The target must still be the committed payload, and the
			// manifest must still be the one we published. Reassess the
			// live and saved references without excluding any other Sample.
			if (!string.Equals(StorageDirectoryAnchor.Resolve(layout.ManifestDirectory),
				Path.GetDirectoryName(physicalManifest), StringComparison.Ordinal)
				|| StoragePathInspector.Inspect(physicalManifest).Status != StoragePathStatus.ExistingFileEntry
				|| !string.Equals(ExternalAssetIntegrity.ComputeSha256(physicalManifest),
					committedHash, StringComparison.OrdinalIgnoreCase))
				return new(SampleRetirementOutcomeKind.RetainedWarning, original,
					SampleRetirementStatus.Uncertain, "Committed manifest changed before retirement.");
			VerifyPublished();
			var assessment = SampleRetirementEligibility.Reassess(layout, document, _intent,
				_reservation, _initialAssessment.InitialLinkCount, CreatedLink, committed: true, _knownManifests);
			if (assessment.Status != SampleRetirementStatus.Eligible)
				return new(SampleRetirementOutcomeKind.RetainedWarning, original, assessment.Status, assessment.Diagnostic);

			var deletion = deleteForTesting is null ? _reservation.Delete() : deleteForTesting(_reservation);
			if (deletion.Status == NativeStorageStatus.Success && deletion.Disposition == NativeDeletionDisposition.Removed)
				return new(SampleRetirementOutcomeKind.Removed, original, SampleRetirementStatus.Eligible);
			if (deletion.Status == NativeStorageStatus.Success && deletion.Disposition == NativeDeletionDisposition.AcceptedMayBeDeferred)
				return new(SampleRetirementOutcomeKind.DeferredWarning, original, SampleRetirementStatus.Eligible, deletion.Diagnostic);
			return new(SampleRetirementOutcomeKind.RetainedWarning, original, SampleRetirementStatus.Eligible,
				$"Native retirement: {deletion.Status}. {deletion.Diagnostic}");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
			or ArgumentException or InvalidOperationException or NotSupportedException)
		{
			return new(SampleRetirementOutcomeKind.RetainedWarning, original, SampleRetirementStatus.Uncertain, ex.Message);
		}
	}

	public void Dispose()
	{
		_destination?.Dispose();
		_reservation?.Dispose();
	}
}
