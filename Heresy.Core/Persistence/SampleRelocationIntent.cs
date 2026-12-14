using System;
using System.IO;
using System.Collections.Generic;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;

namespace Heresy.Core.Persistence;

/// <summary>
/// Detached, explicit Sample placement. The retained encoding, not the
/// current contents of the original file, is the authority. Neither creation
/// nor revalidation writes files, reserves deletion, or edits the document.
/// </summary>
internal sealed class SampleRelocationIntent
{
	private readonly SongDocument _document;
	private readonly string _manifestPath;
	private readonly string _physicalDirectory;
	private readonly JsonAssetPathMode _mode;
	private readonly SamplePcmData? _pcm;
	private readonly uint _revision;
	private readonly uint _sourceRevision;
	private readonly ExternalAssetReference? _modelAsset;
	private readonly PendingSampleAsset? _sourcePending;

	private SampleRelocationIntent(UnpackedSampleStorageLayout layout, SongDocument document,
		SampleDefinition sample, JsonAssetPathMode mode, string physicalDirectory,
		string physicalDestination, ExternalAssetReference destination, string storedPath,
		PendingSampleAsset encoding, bool noOp, bool historical, NativeFileIdentity? existingIdentity,
		SongDocument sourceDocument, SampleDefinition sourceSample, bool allowExisting, bool allowOverwrite, bool overwriteExisting,
		bool preserveSource, bool destinationThroughOwnedAlias, bool pathOnly, bool restoreMissing,
		IReadOnlyList<SampleManifestInspectionFailure> overwriteFailures)
	{
		DestinationThroughOwnedAlias = destinationThroughOwnedAlias;
		IsPathOnly = pathOnly;
		RestoresMissingFile = restoreMissing;
		OverwriteManifestFailures = overwriteFailures;
		PreserveSource = preserveSource;
		AllowOverwrite = allowOverwrite;
		OverwritesExisting = overwriteExisting;
		AllowExisting = allowExisting;
		_document = document;
		_manifestPath = layout.ManifestPath;
		_physicalDirectory = physicalDirectory;
		_mode = mode;
		_pcm = sample.PcmData;
		_revision = document.DocumentRevision;
		Sample = sample;
		SourceDocument = sourceDocument;
		SourceSample = sourceSample;
		_sourceRevision = sourceDocument.DocumentRevision;
		_sourcePending = sourceSample.PendingAsset;
		SourceAsset = sourceSample.Asset;
		_modelAsset = sample.Asset;
		PendingEncoding = sample.PendingAsset;
		Encoding = encoding;
		TargetAsset = destination;
		StoredPath = storedPath;
		PhysicalDestination = physicalDestination;
		IsNoOp = noOp;
		IsHistorical = historical;
		ExistingIdentity = existingIdentity;
	}

	public SampleDefinition Sample { get; }
	public SongDocument SourceDocument { get; }
	public SampleDefinition SourceSample { get; }
	public ExternalAssetReference? SourceAsset { get; }
	public PendingSampleAsset? PendingEncoding { get; }
	public PendingSampleAsset Encoding { get; }
	public ExternalAssetReference TargetAsset { get; }
	public string StoredPath { get; }
	public string PhysicalDestination { get; }
	public bool DestinationThroughOwnedAlias { get; }
	public bool IsNoOp { get; }
	public bool IsPathOnly { get; }
	public bool RestoresMissingFile { get; }
	internal IReadOnlyList<SampleManifestInspectionFailure> OverwriteManifestFailures { get; }
	internal IReadOnlyCollection<string>? AuthorizedRetirementManifests { get; set; }
	internal IReadOnlyCollection<string>? AuthorizedOverwriteManifests { get; set; }
	public bool IsHistorical { get; }
	public bool PreserveSource { get; }
	private bool AllowExisting { get; }
	internal bool IsInteractive => AllowExisting && !IsHistorical;
	private bool AllowOverwrite { get; }
	public bool OverwritesExisting { get; }
	public NativeFileIdentity? ExistingIdentity { get; }
	public bool ReusesExisting => ExistingIdentity.HasValue && !OverwritesExisting;

	// Historical replay authorizes exact-byte reuse only, never
	// destruction of an unrelated file. Interactive replacement requires
	// separate opt-in and destination confirmation.
	internal static SampleRelocationIntent CreateHistorical(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleDefinition sample, JsonAssetPathMode mode, string destination)
		=> CreateCore(layout, document, sample, mode, destination, historical: true, document, sample, allowExisting: true, allowOverwrite: false);

	internal static SampleRelocationIntent CreateHistorical(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleDefinition sample, JsonAssetPathMode mode, string destination,
		SongDocument sourceDocument, SampleDefinition sourceSample)
		=> CreateCore(layout, document, sample, mode, destination, historical: true, sourceDocument, sourceSample, allowExisting: true, allowOverwrite: false);

	public static SampleRelocationIntent Create(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleDefinition sample, JsonAssetPathMode mode, string destination)
		=> CreateCore(layout, document, sample, mode, destination, historical: false, document, sample, allowExisting: false, allowOverwrite: false);

	internal static SampleRelocationIntent PrepareInteractive(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleDefinition sample, JsonAssetPathMode mode, string destination,
		bool allowOverwrite = false, bool preserveSource = false)
		=> CreateCore(layout, document, sample, mode, destination, historical: false, document, sample,
			allowExisting: true, allowOverwrite: allowOverwrite, preserveSource: preserveSource);

	private static SampleRelocationIntent CreateCore(UnpackedSampleStorageLayout layout,
		SongDocument document, SampleDefinition sample, JsonAssetPathMode mode, string destination, bool historical,
		SongDocument sourceDocument, SampleDefinition sourceSample, bool allowExisting, bool allowOverwrite,
		bool preserveSource = false)
	{
		ArgumentNullException.ThrowIfNull(layout);
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(sample);
		ArgumentException.ThrowIfNullOrWhiteSpace(destination);
		if (!document.Objects.TryGetValue(sample.Id, out SongObject? current)
			|| !ReferenceEquals(current, sample))
			throw new ArgumentException("Sample must belong to the current document.", nameof(sample));

		if (sourceSample.Id != sample.Id || !sourceDocument.Objects.TryGetValue(sourceSample.Id, out SongObject? original)
			|| !ReferenceEquals(original, sourceSample))
			throw new ArgumentException("Relocation source must be the corresponding current Sample.", nameof(sourceSample));

		if (mode is not (JsonAssetPathMode.Relative or JsonAssetPathMode.Absolute))
			throw new ArgumentOutOfRangeException(nameof(mode));

		PendingSampleAsset encoding = sample.PendingAsset ?? sample.RetainedEncoding
			?? throw new InvalidOperationException($"Sample '{sample.Name}' has no retained encoding.");
		if (sample.PcmData is null || !ReferenceEquals(sample.RetainedEncoding, encoding))
			throw new InvalidOperationException($"Sample '{sample.Name}' has no matching decoded payload.");

		// Do not normalize away traversal supplied as the chosen destination.
		// Explicitly selected directory aliases may be anchored below, but
		// the final file entry itself must remain ordinary.
		if (!Path.IsPathFullyQualified(destination)
			|| !string.Equals(destination, Path.GetFullPath(destination), StringComparison.Ordinal)
			|| Path.EndsInDirectorySeparator(destination)
			|| StoragePathInspector.Inspect(destination).Status == StoragePathStatus.InvalidPath
			|| SongDocumentStorage.IsJsonPath(destination) || SongDocumentStorage.IsPackagePath(destination)
			|| layout.Classify(destination).Kind == SampleStorageLocationKind.ArchiveOrAmbiguous)
			throw new IOException($"Invalid explicit Sample destination '{destination}'.");

		if (!string.Equals(Path.GetExtension(encoding.FileName), Path.GetExtension(destination),
			StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("Sample relocation must preserve the encoded file extension.");

		bool linked = sample.Asset?.IsLinked == true;
		if (SongDocumentStorage.IsPackagePath(layout.ManifestPath) && !linked)
			throw new InvalidOperationException("Only explicit linked Samples can move in a packed song.");
		string storedPath = linked ? SongDocumentJson.ResolveLinkedPath(destination)
			: UnpackedSamplePlacementPlan.StoredPath(layout, sample, destination, mode);
		string physicalDirectory = StorageDirectoryAnchor.Resolve(layout.ManifestDirectory);
		string prefix = Path.EndsInDirectorySeparator(layout.ManifestDirectory)
			? layout.ManifestDirectory : layout.ManifestDirectory + Path.DirectorySeparatorChar;
		bool beneathExactBase = destination.StartsWith(prefix, StringComparison.Ordinal);
		// Relative serialization must reconstruct the same logical path,
		// including on a case-sensitive Windows directory. Do not infer
		// that differently spelled directory prefixes are interchangeable.
		if (!linked && mode == JsonAssetPathMode.Relative && !beneathExactBase)
			throw new InvalidOperationException("The relative destination must use the selected manifest directory spelling.");
		string physical = ResolveDestination(layout, physicalDirectory, destination,
			out bool destinationThroughOwnedAlias);
		StoragePathInspection inspection = StoragePathInspector.Inspect(physical);

		bool samePath = sample.PendingAsset is null && sample.Asset is not null
			&& string.Equals(sample.Asset.FullPath, destination, StringComparison.Ordinal);
		bool noOp = false;
		bool overwriteExisting = false;
		bool pathOnly = false;
		bool restoreMissing = false;
		IReadOnlyList<SampleManifestInspectionFailure> overwriteFailures = Array.Empty<SampleManifestInspectionFailure>();
		NativeFileIdentity? existingIdentity = null;
		if (samePath && !historical)
		{
			// Recover only the authoritative encoding at an absent name.
			// Never treat changed or inaccessible contents as an empty slot.
			if (!string.IsNullOrWhiteSpace(sample.Asset!.Sha256)
				&& !string.Equals(sample.Asset.Sha256, encoding.Sha256, StringComparison.OrdinalIgnoreCase))
				throw new IOException($"The retained encoding does not match the current Sample reference '{destination}'.");
			if (inspection.Status == StoragePathStatus.Missing)
				restoreMissing = true;
			else if (inspection.Status == StoragePathStatus.ExistingFileEntry
				&& InspectDestination(physical, linked).Status == NativeStorageStatus.Success
				&& MatchesEncoding(physical, encoding))
				noOp = true;
			else
				throw new IOException($"The current Sample location '{destination}' cannot be verified. Choose a distinct destination.");
		}
		else if (allowExisting && inspection.Status == StoragePathStatus.ExistingFileEntry)
		{
			var probe = InspectDestination(physical, linked);
			if (probe.Status != NativeStorageStatus.Success)
				throw new IOException($"Destination '{destination}' is not a verifiable ordinary file.");
			bool matches = MatchesEncoding(physical, encoding);
			if (!matches && !allowOverwrite)
				throw new IOException($"Destination '{destination}' cannot be reused: expected exact encoded bytes in an ordinary file.");
			overwriteExisting = !matches;
			existingIdentity = probe.Information!.Value.Identity;
			if (sourceSample.PendingAsset is null && sourceSample.Asset is not null)
			{
				string originalPath = sourceSample.Asset.FullPath;
				string physicalOriginal = originalPath.StartsWith(prefix, StringComparison.Ordinal)
					? Path.Combine(physicalDirectory, originalPath[prefix.Length..]) : originalPath;
				var originalProbe = NativeStorageFile.InspectFollowingAliases(physicalOriginal);
				// Physical identity proves that no filesystem mutation is needed.
				// A different logical name is nevertheless an authored placement.
				if (originalProbe.Status == NativeStorageStatus.Success
					&& originalProbe.Information!.Value.Identity == existingIdentity)
				{
					if (!matches)
						throw new IOException("The current Sample file has changed. Choose a distinct destination.");
					pathOnly = !string.Equals(originalPath, destination, StringComparison.Ordinal);
				}
			}
			if (overwriteExisting)
			{
				if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
					throw new PlatformNotSupportedException("Authorized replacement requires native destination acquisition.");
				if (probe.Information!.Value.LinkCount != 1)
					throw new IOException($"Destination '{destination}' has multiple physical names.");
				overwriteFailures = SampleOverwriteProtection.InspectReferences(layout, document, physical, existingIdentity.Value);
			}
		}
		else if (inspection.Status != StoragePathStatus.Missing)
		{
			// Exact-byte reuse, case aliases and other existing names are
			// deliberately not implicit permission to reuse a destination.
			throw new IOException($"Explicit destination '{destination}' is unavailable: {inspection.Status} at '{inspection.Component}'.");
		}

		return new(layout, document, sample, mode, physicalDirectory, physical,
			new ExternalAssetReference(destination, encoding.Sha256) { IsLinked = linked }, storedPath, encoding, noOp, historical, existingIdentity, sourceDocument, sourceSample, allowExisting, allowOverwrite, overwriteExisting, preserveSource, destinationThroughOwnedAlias, pathOnly, restoreMissing, overwriteFailures);
	}

	// Resolve only the parent selected by the user, not a final file
	// symlink. Keep the logical path in the manifest, even in relative mode.
	private static string ResolveDestination(UnpackedSampleStorageLayout layout,
		string physicalDirectory, string destination, out bool throughOwnedAlias)
	{
		string prefix = Path.EndsInDirectorySeparator(layout.ManifestDirectory)
			? layout.ManifestDirectory : layout.ManifestDirectory + Path.DirectorySeparatorChar;
		string anchored = destination.StartsWith(prefix, StringComparison.Ordinal)
			? Path.Combine(physicalDirectory, destination[prefix.Length..]) : destination;
		string parent = Path.GetDirectoryName(anchored)!;
		var parentInspection = StoragePathInspector.Inspect(parent);
		string resolved = parentInspection.Status == StoragePathStatus.LinkOrReparsePoint
			? StorageDirectoryAnchor.ResolveProspective(parent) : parent;
		// The manifest-directory alias itself is already resolved. Any
		// further alias under the owned root defeats retirement ownership.
		var location = layout.Classify(destination).Kind;
		throughOwnedAlias = location == SampleStorageLocationKind.OwnedDirectory
			&& parentInspection.Status == StoragePathStatus.LinkOrReparsePoint;
		string physical = Path.Combine(resolved, Path.GetFileName(anchored));
		if (OperatingSystem.IsWindows())
			Console.WriteLine($"Sample Move mapping: logical='{destination}', ownedRoot='{layout.OwnedDirectory}', anchored='{anchored}', location={location}, parentStatus={parentInspection.Status}, component='{parentInspection.Component}', physical='{physical}', sharedAlias={throughOwnedAlias}.");
		return physical;
	}

	internal void ValidateDestinationMapping()
	{
		var layout = new UnpackedSampleStorageLayout(_manifestPath, allowPackage: TargetAsset.IsLinked);
		string directory = StorageDirectoryAnchor.Resolve(layout.ManifestDirectory);
		string physical = ResolveDestination(layout, directory, TargetAsset.FullPath, out bool throughOwnedAlias);
		if (!string.Equals(directory, _physicalDirectory, StringComparison.Ordinal)
			|| !string.Equals(physical, PhysicalDestination, StringComparison.Ordinal)
			|| throughOwnedAlias != DestinationThroughOwnedAlias)
			throw new IOException("The Sample relocation destination directory changed during Move.");
	}

	public void ValidateCurrent(UnpackedSampleStorageLayout layout, SongDocument document, JsonAssetPathMode mode)
	{
		ValidateModel(layout, document, mode);
		if (IsInteractive && !IsNoOp)
			SampleManifestInspection.Read(Path.Combine(_physicalDirectory, Path.GetFileName(layout.ManifestPath)),
				strict: true, new List<SampleManifestInspectionFailure>());

		var refreshed = CreateCore(layout, document, Sample, mode, TargetAsset.FullPath, IsHistorical, SourceDocument, SourceSample, AllowExisting, AllowOverwrite, PreserveSource);
		var unresolved = SampleManifestInspection.Unapproved(refreshed.OverwriteManifestFailures, AuthorizedOverwriteManifests);
		if (unresolved.Length != 0)
			throw new IOException($"Destination overwrite requires confirmation:{Environment.NewLine}{SampleManifestInspection.Describe(unresolved)}");
		if (refreshed.IsNoOp != IsNoOp || refreshed.IsPathOnly != IsPathOnly || refreshed.RestoresMissingFile != RestoresMissingFile || refreshed.ExistingIdentity != ExistingIdentity || refreshed.OverwritesExisting != OverwritesExisting
			|| !string.Equals(refreshed._physicalDirectory, _physicalDirectory, StringComparison.Ordinal)
			|| !string.Equals(refreshed.PhysicalDestination, PhysicalDestination, StringComparison.Ordinal)
			|| refreshed.DestinationThroughOwnedAlias != DestinationThroughOwnedAlias)
			throw new IOException("The Sample relocation destination changed during planning.");
	}

	internal void ValidateModel(UnpackedSampleStorageLayout layout, SongDocument document, JsonAssetPathMode mode)
	{
		if (!ReferenceEquals(document, _document) || _revision != document.DocumentRevision
			|| !string.Equals(layout.ManifestPath, _manifestPath, StringComparison.Ordinal) || mode != _mode
			|| !document.Objects.TryGetValue(Sample.Id, out SongObject? current)
			|| !ReferenceEquals(current, Sample) || !ReferenceEquals(Sample.Asset, _modelAsset)
			|| SourceDocument.DocumentRevision != _sourceRevision
			|| !SourceDocument.Objects.TryGetValue(SourceSample.Id, out SongObject? source)
			|| !ReferenceEquals(source, SourceSample) || !ReferenceEquals(SourceSample.Asset, SourceAsset)
			|| !ReferenceEquals(SourceSample.PendingAsset, _sourcePending)
			|| !ReferenceEquals(Sample.PendingAsset, PendingEncoding)
			|| !ReferenceEquals(Sample.RetainedEncoding, Encoding) || !ReferenceEquals(Sample.PcmData, _pcm))
			throw new InvalidOperationException("The Sample relocation intent is no longer current.");
	}

	// The caller has already required an ordinary destination entry.
	// macOS supports observation/reuse, not native overwrite acquisition.
	internal static NativeFileProbe InspectDestination(string path, bool linked)
		=> linked && OperatingSystem.IsMacOS() ? NativeStorageFile.InspectFollowingAliases(path)
			: NativeStorageFile.Inspect(path);

	internal static bool MatchesEncoding(string path, PendingSampleAsset encoding)
	{
		using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		ReadOnlySpan<byte> expected = encoding.Bytes.Span;
		if (input.Length != expected.Length)
			return false;
		Span<byte> buffer = stackalloc byte[8192];
		while (!expected.IsEmpty)
		{
			int count = input.Read(buffer[..Math.Min(buffer.Length, expected.Length)]);
			if (count == 0 || !buffer[..count].SequenceEqual(expected[..count]))
				return false;
			expected = expected[count..];
		}
		return input.ReadByte() == -1;
	}
}
