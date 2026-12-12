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
	NativeFileIdentity? Identity = null, string? Diagnostic = null);

internal static class SampleRetirementEligibility
{
	public static SampleRetirementAssessment Assess(
		UnpackedSampleStorageLayout layout, SongDocument document, SampleDefinition sample,
		IEnumerable<string>? additionalKnownManifests = null)
	{
		ArgumentNullException.ThrowIfNull(layout);
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(sample);
		if (!document.Objects.TryGetValue(sample.Id, out SongObject? current)
			|| !ReferenceEquals(current, sample))
			throw new ArgumentException("Sample must belong to the current document.", nameof(sample));
		if (sample.PendingAsset is not null || sample.Asset is null)
			return new(SampleRetirementStatus.NotPersisted);

		string source = sample.Asset.FullPath;
		// Exact root spelling is deliberately stricter than Windows lexical
		// placement classification: case-sensitive directories are possible.
		string ownedPrefix = layout.OwnedDirectory + Path.DirectorySeparatorChar;
		if (layout.Classify(source).Kind != SampleStorageLocationKind.OwnedDirectory
			|| !source.StartsWith(ownedPrefix, StringComparison.Ordinal)
			|| SongDocumentStorage.IsJsonPath(source) || SongDocumentStorage.IsPackagePath(source))
			return new(SampleRetirementStatus.NotOwned);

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
			NativeFileProbe sourceProbe = NativeStorageFile.Inspect(physical);
			if (sourceProbe.Status != NativeStorageStatus.Success)
				return new(SampleRetirementStatus.Uncertain, Diagnostic: $"Source inspection: {sourceProbe.Status}. {sourceProbe.Diagnostic}");
			NativeFileInformation info = sourceProbe.Information!.Value;
			if (info.LinkCount != 1)
				return new(SampleRetirementStatus.Shared, Diagnostic: "Source has more than one physical name.");

			SampleRetirementAssessment? CheckReference(string reference, string description)
			{
				// An exact spelling is sufficient evidence of sharing even
				// when a filesystem probe is unavailable.
				if (string.Equals(reference, source, StringComparison.Ordinal)
					|| string.Equals(Physical(reference), physical, StringComparison.Ordinal))
					return new(SampleRetirementStatus.Shared, Diagnostic: description);
				NativeFileProbe probe = NativeStorageFile.Inspect(Physical(reference));
				if (probe.Status != NativeStorageStatus.Success)
					return new(SampleRetirementStatus.Uncertain,
						Diagnostic: $"Cannot exclude alias or unresolved reference '{reference}' ({probe.Status}): {description}");
				return probe.Information!.Value.Identity == info.Identity
					? new(SampleRetirementStatus.Shared, Diagnostic: description) : null;
			}

			foreach (SampleDefinition other in document.Objects.Values.OfType<SampleDefinition>())
			{
				if (other.Id == sample.Id || other.Asset is null)
					continue;
				if (CheckReference(other.Asset.FullPath, $"Live Sample {other.Id} references the source.") is { } blocked)
					return blocked;
			}

			string manifest = Physical(layout.ManifestPath);
			// The current saved manifest can contain Samples deleted from
			// the live document. Keep their old references protected too.
			// Direct sibling manifests are a bounded local discovery scope;
			// other known manifests can be supplied explicitly.
			var manifests = new HashSet<string>(StringComparer.Ordinal) { manifest };
			foreach (string path in Directory.EnumerateFileSystemEntries(physicalDirectory))
				if (SongDocumentStorage.IsJsonPath(path))
					manifests.Add(path);
			if (additionalKnownManifests is not null)
				foreach (string path in additionalKnownManifests)
					manifests.Add(Physical(Path.GetFullPath(path)));

			foreach (string path in manifests)
			{
				// No alias traversal for manifests. A manifest we cannot
				// safely inspect is not proof that the source is unused.
				NativeFileProbe manifestProbe = NativeStorageFile.Inspect(path);
				if (manifestProbe.Status != NativeStorageStatus.Success)
					return new(SampleRetirementStatus.Uncertain,
						Diagnostic: $"Cannot inspect manifest '{path}': {manifestProbe.Status}.");
				bool ownManifest = string.Equals(path, manifest, StringComparison.Ordinal);
				foreach (var reference in SongDocumentJson.ReadAssetReferences(path))
				{
					if (ownManifest && reference.Id == sample.Id)
						continue; // this is the one reference replaced at commit
					if (CheckReference(reference.Path, $"Saved Sample {reference.Id} in '{path}' references the source.") is { } blocked)
						return blocked;
				}
			}

			return new(SampleRetirementStatus.Eligible, physical, info.Identity);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
			or JsonException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException or OverflowException)
		{
			return new(SampleRetirementStatus.Uncertain, Diagnostic: ex.Message);
		}
	}
}
