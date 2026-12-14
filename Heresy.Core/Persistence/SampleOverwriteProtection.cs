using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;

namespace Heresy.Core.Persistence;

/// <summary>Destructive destination replacement must not change any
/// existing song reference, including one removed from the live graph
/// but still present in the last committed manifest. No reference is
/// excluded: the moving Sample's own original must remain valid too.
/// Discovery is bounded to sibling manifests and explicitly known paths.</summary>
internal static class SampleOverwriteProtection
{
	public static void RequireUnreferenced(UnpackedSampleStorageLayout layout, SongDocument document,
		string physicalDestination, NativeFileIdentity identity, IEnumerable<string>? knownManifests = null,
		IReadOnlyCollection<string>? authorized = null)
	{
		var failures = InspectReferences(layout, document, physicalDestination, identity, knownManifests);
		var unresolved = SampleManifestInspection.Unapproved(failures, authorized);
		if (unresolved.Length != 0)
			throw new IOException($"Cannot overwrite '{physicalDestination}' without confirmation:{Environment.NewLine}{SampleManifestInspection.Describe(unresolved)}");
	}

	internal static IReadOnlyList<SampleManifestInspectionFailure> InspectReferences(UnpackedSampleStorageLayout layout,
		SongDocument document, string physicalDestination, NativeFileIdentity identity, IEnumerable<string>? knownManifests = null)
	{
		string physicalDirectory = StorageDirectoryAnchor.Resolve(layout.ManifestDirectory);
		string prefix = Path.EndsInDirectorySeparator(layout.ManifestDirectory)
			? layout.ManifestDirectory : layout.ManifestDirectory + Path.DirectorySeparatorChar;
		string Physical(string path) => path.StartsWith(prefix, StringComparison.Ordinal)
			? Path.Combine(physicalDirectory, path[prefix.Length..]) : path;

		void Check(string reference, string description)
		{
			string path = Physical(reference);
			if (string.Equals(path, physicalDestination, StringComparison.Ordinal))
				throw new IOException($"Cannot overwrite '{physicalDestination}': {description}.");
			var probe = NativeStorageFile.Inspect(path);
			if (probe.Status == NativeStorageStatus.Success)
			{
				if (probe.Information!.Value.Identity == identity)
					throw new IOException($"Cannot overwrite '{physicalDestination}': {description} aliases it.");
			}
			else if (probe.Status != NativeStorageStatus.Missing)
				throw new IOException($"Cannot exclude a reference to '{physicalDestination}' from '{reference}': {probe.Status}.");
			// Missing references cannot identify the acquired existing inode.
		}

		foreach (var sample in document.Objects.Values.OfType<SampleDefinition>())
			if (sample.Asset is ExternalAssetReference asset)
			{
				// A synthetic entry in the current package is not a real
				// filesystem name. The package itself is checked below.
				if (!asset.IsLinked && SongDocumentStorage.IsPackagePath(layout.ManifestPath)
					&& !File.Exists(asset.FullPath)
					&& HeresyModulePath.TrySplit(asset.FullPath, out string archive, out _)
					&& string.Equals(archive, layout.ManifestPath, StringComparison.Ordinal))
					continue;
				Check(asset.FullPath, $"Sample '{sample.Name}' ({sample.Id}) in the current song references it");
			}

		var manifests = new HashSet<string>(StringComparer.Ordinal) { Physical(layout.ManifestPath) };
		foreach (string directory in new[] { physicalDirectory, Path.GetDirectoryName(physicalDestination)! }.Distinct())
			foreach (string file in Directory.EnumerateFileSystemEntries(directory))
				if (SongDocumentStorage.IsJsonPath(file) || SongDocumentStorage.IsPackagePath(file))
					manifests.Add(file);
		var strictManifests = new HashSet<string>(StringComparer.Ordinal) { Physical(layout.ManifestPath) };
		if (knownManifests is not null)
			foreach (string file in knownManifests)
			{
				string known = Physical(Path.GetFullPath(file));
				manifests.Add(known);
				strictManifests.Add(known);
			}
		var failures = new List<SampleManifestInspectionFailure>();

		foreach (string manifest in manifests)
		{
			foreach (var reference in SampleManifestInspection.Read(manifest, strictManifests.Contains(manifest), failures, identity))
				Check(reference.Path, $"Saved Sample {reference.Id} in '{manifest}' references it");
		}
		return failures.AsReadOnly();
	}
}
