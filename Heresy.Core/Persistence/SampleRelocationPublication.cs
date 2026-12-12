using System;
using System.Collections.Generic;
using System.IO;

using Heresy.Core.Objects;

namespace Heresy.Core.Persistence;

/// <summary>
/// Lifetime of the explicit relocation's publication capability. Preparation
/// is non-mutating; only the new destination may be published before manifest
/// commitment. The reservation stays unarmed in this slice; source retirement
/// requires separate transaction-aware ownership revalidation.
/// </summary>
internal sealed class SampleRelocationPublication : IDisposable
{
	private readonly SampleRelocationIntent _intent;
	private readonly NativeDeletionReservation? _reservation;

	private SampleRelocationPublication(SampleRelocationIntent intent, NativeDeletionReservation? reservation)
	{
		_intent = intent;
		_reservation = reservation;
	}

	public bool CreatedLink { get; private set; }

	public static SampleRelocationPublication Prepare(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleRelocationIntent intent, IEnumerable<string>? additionalKnownManifests)
	{
		var assessment = SampleRetirementEligibility.Assess(layout, document, intent.Sample, additionalKnownManifests);
		if (assessment.Status != SampleRetirementStatus.Eligible)
			return new(intent, null);

		var result = NativeStorageFile.TryReserveDeletion(assessment.PhysicalPath!, assessment.Identity!.Value);
		if (result.Status != NativeStorageStatus.Success || result.Reservation is null)
			throw new IOException($"Cannot reserve original Sample '{assessment.PhysicalPath}' for relocation: "
				+ $"{result.Status}. {result.Diagnostic}");
		return new(intent, result.Reservation);
	}

	/// <summary>
	/// If the eligible original still contains the retained bytes, try the
	/// no-replace link operation. A genuinely uncreated destination may fall
	/// back to staging retained bytes. Never retry an ambiguous publication.
	/// </summary>
	public bool TryPublishHardLink(
		Func<string, string, NativeFileIdentity, NativeHardLinkResult>? createHardLinkForTesting)
	{
		if (_reservation is null)
			return false;

		string source = _reservation.Path;
		var probe = NativeStorageFile.Inspect(source);
		if (probe.Status != NativeStorageStatus.Success
			|| probe.Information!.Value.Identity != _reservation.Identity)
			throw new IOException($"Reserved original Sample '{source}' changed identity before publication.");

		if (probe.Information.Value.LinkCount != 1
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

	public void VerifyPublished()
	{
		string destination = _intent.PhysicalDestination;
		if (StoragePathInspector.Inspect(destination).Status != StoragePathStatus.ExistingFileEntry)
			throw new IOException($"Relocated Sample '{destination}' is not an ordinary file entry.");

		var probe = NativeStorageFile.Inspect(destination);
		if (probe.Status != NativeStorageStatus.Success && probe.Status != NativeStorageStatus.Unsupported)
			throw new IOException($"Cannot verify relocated Sample '{destination}': {probe.Status}.");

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
		if (!SampleRelocationIntent.MatchesEncoding(destination, _intent.Encoding))
			throw new IOException($"Relocated Sample '{destination}' changed before manifest commitment.");
	}

	public void Dispose() => _reservation?.Dispose();
}
