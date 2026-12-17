using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;

using Heresy.Core.Objects;
using Heresy.Core.Samples;

namespace Heresy.Core.Persistence;

internal enum SampleRetirementStatus
{
	Eligible,
	NotPersisted,
	NotOwned,
	Uncertain,
	Shared,
}

/// <summary>
/// Non-mutating observation only. Even Eligible does not authorize immediate
/// deletion: acquire a reservation, verify authoritative bytes and recheck
/// references before the commit boundary. No global discovery of manually
/// authored references in arbitrary directories is possible.
/// </summary>
internal readonly record struct SampleRetirementAssessment(
	SampleRetirementStatus Status, string? PhysicalPath = null,
	NativeFileIdentity? Identity = null, string? Diagnostic = null, uint InitialLinkCount = 0,
	IReadOnlyList<SampleManifestInspectionFailure>? ManifestFailures = null);

internal static class SampleRetirementEligibility
{
	public static SampleRetirementAssessment Assess(
		UnpackedSampleStorageLayout layout, SongDocument document, SampleDefinition sample,
		IEnumerable<string>? additionalKnownManifests = null, IReadOnlyCollection<string>? authorized = null)
	{
		ArgumentNullException.ThrowIfNull(layout);
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(sample);
		if (!document.Objects.TryGetValue(sample.Id, out SongObject? current)
			|| !ReferenceEquals(current, sample))
			throw new ArgumentException("Sample must belong to the current document.", nameof(sample));
		if (sample.PendingAsset is not null || sample.Asset is null)
			return new(SampleRetirementStatus.NotPersisted, Diagnostic: "The Sample has no persisted source file yet.");

		if (sample.Asset.IsLinked)
			return new(SampleRetirementStatus.NotOwned, Diagnostic: "Explicit linked Sample source.");
		return AssessCore(layout, document, sample, sample.Asset.FullPath, additionalKnownManifests,
			reservation: null, publishedDestination: null, linked: false, committed: false, authorized: authorized);
	}

	/// <summary>
	/// Recheck only the originally reserved name. The transaction's own
	/// verified hard link is the sole allowed additional physical name.
	/// After commitment the moving Sample must reference the exact intended
	/// destination, both live and in the current saved manifest.
	/// </summary>
	public static SampleRetirementAssessment Reassess(
		UnpackedSampleStorageLayout layout, SongDocument document, SampleRelocationIntent intent,
		NativeDeletionReservation reservation, uint initialLinkCount, bool linked, bool committed,
		IEnumerable<string>? additionalKnownManifests, IReadOnlyList<SamplePlacement>? planned = null)
	{
		SongDocument referenceDocument = committed ? document : intent.SourceDocument;
		SampleDefinition expectedSample = committed ? intent.Sample : intent.SourceSample;
		if (!referenceDocument.Objects.TryGetValue(intent.Sample.Id, out SongObject? current)
			|| !ReferenceEquals(current, expectedSample) || intent.SourceAsset is null
			|| expectedSample.PendingAsset is not null
			|| !ReferenceEquals(expectedSample.Asset, committed ? intent.TargetAsset : intent.SourceAsset))
			return new(SampleRetirementStatus.Uncertain, Diagnostic: "Moving Sample state no longer matches the transaction.");
		if (intent.SourceAsset.IsLinked)
			return new(SampleRetirementStatus.NotOwned, Diagnostic: "Explicit linked Sample source.");
		return AssessCore(layout, referenceDocument, expectedSample, intent.SourceAsset.FullPath,
			additionalKnownManifests, reservation, intent.PhysicalDestination, linked, committed, planned, initialLinkCount,
			intent.TargetAsset.FullPath, intent.AuthorizedRetirementManifests);
	}

	// Physical replacement uses the same source/alias/reference policy as
	// Move, but the committed target has different bytes and a new name.
	internal static SampleRetirementAssessment AssessReplacement(
		UnpackedSampleStorageLayout layout, SongDocument document, SampleDefinition sample,
		string originalPath, List<SampleRetainedReference> references,
		NativeDeletionReservation? reservation = null, uint initialLinkCount = 0,
		bool committed = false, IReadOnlyList<SamplePlacement>? planned = null)
		=> AssessCore(layout, document, sample, originalPath, null, reservation,
			publishedDestination: null, linked: false, committed: committed,
			planned: planned, initialLinkCount: initialLinkCount,
			logicalDestination: committed ? sample.Asset!.FullPath : null, references: references);

	private static SampleRetirementAssessment AssessCore(
		UnpackedSampleStorageLayout layout, SongDocument document, SampleDefinition sample,
		string source, IEnumerable<string>? additionalKnownManifests,
		NativeDeletionReservation? reservation, string? publishedDestination, bool linked, bool committed,
		IReadOnlyList<SamplePlacement>? planned = null, uint initialLinkCount = 0, string? logicalDestination = null,
		IReadOnlyCollection<string>? authorized = null, List<SampleRetainedReference>? references = null)
	{
		// Exact root spelling is deliberately stricter than Windows lexical
		// placement classification: case-sensitive directories are possible.
		string ownedPrefix = layout.OwnedDirectory + Path.DirectorySeparatorChar;
		if (layout.Classify(source).Kind != SampleStorageLocationKind.OwnedDirectory
			|| !source.StartsWith(ownedPrefix, StringComparison.Ordinal)
			|| SongDocumentStorage.IsJsonPath(source) || SongDocumentStorage.IsPackagePath(source))
			return new(SampleRetirementStatus.NotOwned,
				Diagnostic: $"The source '{source}' is not an ordinary asset in the song's owned directory '{layout.OwnedDirectory}'.");

		string? manifestBeingInspected = null;
		try
		{
			string physicalDirectory = StorageDirectoryAnchor.Resolve(layout.ManifestDirectory);
			string prefix = Path.EndsInDirectorySeparator(layout.ManifestDirectory)
				? layout.ManifestDirectory : layout.ManifestDirectory + Path.DirectorySeparatorChar;
			string Physical(string path)
				=> path.StartsWith(prefix, StringComparison.Ordinal)
					? Path.Combine(physicalDirectory, path[prefix.Length..])
					: path;

			string physical = Physical(source);
			NativeFileProbe sourceProbe = NativeStorageFile.Inspect(physical, out var inspection);
			if (sourceProbe.Status != NativeStorageStatus.Success)
			{
				if (inspection.Status == StoragePathStatus.LinkOrReparsePoint)
				{
					string diagnostic = string.Equals(inspection.Component, physical, StringComparison.Ordinal)
						? "The Sample file itself is a symbolic link or other special filesystem entry. It is treated as potentially shared and not owned by the song, and a Move will perform a copy and leave the original file untouched."
						: "The path is inside the song's PCM directory, but subsequently passes through a symbolic link, junction or other special filesystem entry. As such, it is treated as potentially shared and not owned by the song, and a Move will perform a copy and leave the original file untouched.";
					return new(SampleRetirementStatus.Uncertain, Diagnostic: diagnostic);
				}
				return new(SampleRetirementStatus.Uncertain, Diagnostic: $"Source inspection: {sourceProbe.Status}. {sourceProbe.Diagnostic}");
			}
			NativeFileInformation info = sourceProbe.Information!.Value;
			if (reservation is not null && (!string.Equals(physical, reservation.Path, StringComparison.Ordinal)
				|| info.Identity != reservation.Identity))
				return new(SampleRetirementStatus.Uncertain, Diagnostic: "Original name or identity changed since reservation.");
			ulong expectedCount = (ulong)initialLinkCount + (linked ? 1u : 0u);
			if (reservation is not null && info.LinkCount != expectedCount)
				return new(SampleRetirementStatus.Shared, Diagnostic: $"The original has {info.LinkCount} physical names; expected {expectedCount}.");
			if (linked)
			{
				NativeFileProbe targetProbe = NativeStorageFile.Inspect(publishedDestination!);
				if (targetProbe.Status != NativeStorageStatus.Success
					|| targetProbe.Information!.Value.Identity != info.Identity)
					return new(SampleRetirementStatus.Uncertain, Diagnostic: "Transaction hard link no longer names the original.");
			}

			SampleRetirementAssessment? CheckReference(string reference, string description)
			{
				// An exact spelling is sufficient evidence of sharing even
				// when a filesystem probe is unavailable.
				if (string.Equals(reference, source, StringComparison.Ordinal)
					|| string.Equals(Physical(reference), physical, StringComparison.Ordinal))
					return new(SampleRetirementStatus.Shared, Diagnostic: description);
				NativeFileProbe probe = NativeStorageFile.Inspect(Physical(reference));
				// A missing reference is only a plausible candidate for
				// recovery to this source if its full leaf name matches.
				// Compare conservatively across case-insensitive volumes.
				// Existing references still require physical identity checks
				// regardless of spelling; all other unknown statuses block.
				if (probe.Status == NativeStorageStatus.Missing
					&& !string.Equals(Path.GetFileName(reference), Path.GetFileName(source),
						StringComparison.OrdinalIgnoreCase))
					return null;
				if (probe.Status != NativeStorageStatus.Success)
					return new(SampleRetirementStatus.Uncertain,
						Diagnostic: $"Cannot exclude alias or unresolved reference '{reference}' ({probe.Status}): {description}");
				if (probe.Information!.Value.Identity != info.Identity)
					return null;
				// Retiring a directory entry cannot invalidate another
				// genuine hard link. Protect alternate spellings of the
				// very same entry and all unresolved aliases.
				return info.LinkCount > 1 && NativeStorageFile.AreDistinctHardLinkNames(physical, Physical(reference))
					? null : new(SampleRetirementStatus.Shared, Diagnostic: description);
			}

			foreach (SampleDefinition other in document.Objects.Values.OfType<SampleDefinition>())
			{
				if (other.Id == sample.Id || other.Asset is null)
					continue;
				if (CheckReference(other.Asset.FullPath, $"Live Sample {other.Id} references the source.") is { } blocked)
				{
					if (references is null || blocked.Status != SampleRetirementStatus.Shared) return blocked;
					references.Add(new(other.Id, other.Name, null));
				}
			}

			// The detached target graph may restore a reference absent from
			// the live source graph. Check every other planned destination
			// after publication, before the old manifest is replaced.
			if (planned is not null)
				foreach (SamplePlacement placement in planned)
				{
					if (placement.SampleId == sample.Id)
						continue;
					if (CheckReference(placement.TargetAsset.FullPath,
						$"Planned Sample {placement.SampleId} references the source.") is { } blocked)
					{
						if (references is null || blocked.Status != SampleRetirementStatus.Shared) return blocked;
						references.Add(new(placement.SampleId, document.Objects.TryGetValue(placement.SampleId, out var obj) ? obj.Name : null, null));
					}
				}

			string manifest = Physical(layout.ManifestPath);
			// The current saved manifest can contain Samples deleted from
			// the live document. Keep their old references protected too.
			// Direct sibling manifests are a bounded local discovery scope;
			// other known manifests can be supplied explicitly.
			var manifests = new HashSet<string>(StringComparer.Ordinal) { manifest };
			foreach (string path in Directory.EnumerateFileSystemEntries(physicalDirectory))
				if (SongDocumentStorage.IsJsonPath(path) || SongDocumentStorage.IsPackagePath(path))
					manifests.Add(path);
			var strictManifests = new HashSet<string>(StringComparer.Ordinal) { manifest };
			if (additionalKnownManifests is not null)
				foreach (string path in additionalKnownManifests)
				{
					string known = Physical(Path.GetFullPath(path));
					manifests.Add(known);
					strictManifests.Add(known);
				}
			var failures = new List<SampleManifestInspectionFailure>();

			bool foundCommittedReference = false;
			foreach (string path in manifests)
			{
				manifestBeingInspected = path;
				// No alias traversal for manifests. A manifest we cannot
				// safely inspect is not proof that the source is unused.
				bool ownManifest = string.Equals(path, manifest, StringComparison.Ordinal);
				foreach (var reference in SampleManifestInspection.Read(path, strictManifests.Contains(path), failures))
				{
					if (ownManifest && reference.Id == sample.Id)
					{
						if (committed)
						{
							if (foundCommittedReference || !string.Equals(Physical(reference.Path),
								Physical(logicalDestination!), StringComparison.Ordinal))
								return new(SampleRetirementStatus.Uncertain, Diagnostic: "Committed manifest does not name the intended destination.");
							foundCommittedReference = true;
						}
						continue; // only this one reference is replaced by the transaction
					}
					if (CheckReference(reference.Path, $"Saved Sample {reference.Id} in '{path}' references the source.") is { } blocked)
					{
						if (references is null || blocked.Status != SampleRetirementStatus.Shared) return blocked;
						string? name = ownManifest && document.Objects.TryGetValue(reference.Id, out var obj) ? obj.Name : null;
						references.Add(new(reference.Id, name, ownManifest ? null : path));
					}
				}
			}

			if (committed && !foundCommittedReference)
				return new(SampleRetirementStatus.Uncertain, Diagnostic: "Committed moving Sample reference is missing.");
			var unresolved = SampleManifestInspection.Unapproved(failures, authorized);
			if (unresolved.Length != 0)
				return new(SampleRetirementStatus.Uncertain, physical, info.Identity,
					SampleManifestInspection.Describe(unresolved), info.LinkCount, Array.AsReadOnly(unresolved));
			if (references is { Count: > 0 }) return new(SampleRetirementStatus.Shared, physical, info.Identity, "Other Sample references retain the original.", info.LinkCount);
			return new(SampleRetirementStatus.Eligible, physical, info.Identity, InitialLinkCount: info.LinkCount);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
			or JsonException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException or OverflowException)
		{
			return new(SampleRetirementStatus.Uncertain, Diagnostic: manifestBeingInspected is null
				? ex.Message : $"Cannot inspect manifest '{manifestBeingInspected}': {ex.Message}");
		}
	}
}
