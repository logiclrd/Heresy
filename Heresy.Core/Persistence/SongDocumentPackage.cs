using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;

namespace Heresy.Core.Persistence;

public static class SongDocumentPackage
{
	public static void Save(
		string path,
		SongDocument document,
		IScriptObjectReferenceAnalyzer? scriptReferenceAnalyzer = null,
		string? sourceManifestPath = null)
		=> SaveCore(path, document, scriptReferenceAnalyzer, sourceManifestPath);

	internal static void SaveCore(string path, SongDocument document,
		IScriptObjectReferenceAnalyzer? scriptReferenceAnalyzer, string? sourceManifestPath,
		Action? beforePublish = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(document);

		string packagePath = Path.GetFullPath(path);
		LinkedSampleDestinationProtection.RequireDistinct(packagePath, document);
		var linkedSources = Samples(document).Where(sample => sample.Asset?.IsLinked == true)
			.Select(sample => sample.Asset!.FullPath).ToHashSet(StringComparer.Ordinal);
		SampleAssetPersistence.VerifyPersistedAssetsForSave(document);
		string packageDirectory = Path.GetDirectoryName(packagePath)
			?? throw new ArgumentException("The package path must identify a file.", nameof(path));
		Directory.CreateDirectory(packageDirectory);

		string manifestName = Path.GetFileName(packagePath) + ".json";
		UnpackedSampleStorageLayout? sourceLayout =
			sourceManifestPath is not null && SongDocumentStorage.IsJsonPath(sourceManifestPath)
				? new(sourceManifestPath) : null;
		Dictionary<ObjectId, string> entries = AssignEntries(
			packagePath,
			document,
			manifestName, sourceLayout);

		string temporaryPath = packagePath + ".tmp-" + Guid.NewGuid().ToString("N");
		try
		{
			using (FileStream file = File.Create(temporaryPath))
			using (ZipArchive archive = new(file, ZipArchiveMode.Create))
			{
				ZipArchiveEntry manifest = archive.CreateEntry(
					manifestName,
					CompressionLevel.Optimal);
				using (StreamWriter writer =
					new(manifest.Open(), new UTF8Encoding(false)))
				{
					writer.Write(
						SongDocumentJson.Serialize(
							document,
							sample => sample.Asset is { IsLinked: true } linked
								? SongDocumentJson.ResolveLinkedPath(linked.FullPath) : entries[sample.Id],
							scriptReferenceAnalyzer));
				}

				Dictionary<string, string> writtenSources =
					new(StringComparer.Ordinal);
				foreach (SampleDefinition sample in Samples(document))
				{
					if (sample.Asset?.IsLinked == true)
						continue;
					string entryName = entries[sample.Id];

					if (sample.PendingAsset is PendingSampleAsset pending)
					{
						ZipArchiveEntry pendingEntry = archive.CreateEntry(
							entryName,
							CompressionLevel.Optimal);
						using Stream pendingDestination = pendingEntry.Open();
						pendingDestination.Write(pending.Bytes.Span);
						continue;
					}

					ExternalAssetReference asset =
						sample.Asset
							?? throw new InvalidOperationException(
								$"Sample '{sample.Name}' ({sample.Id}) has no encoded data to save.");
					if (writtenSources.TryGetValue(asset.FullPath, out string? existingEntry)
						&& string.Equals(existingEntry, entryName, StringComparison.Ordinal))
					{
						continue;
					}

					ZipArchiveEntry entry = archive.CreateEntry(
						entryName,
						CompressionLevel.Optimal);
					using Stream destination = entry.Open();
					if (linkedSources.Contains(asset.FullPath))
					{
						// Verify the actual bytes about to be embedded.
						byte[] bytes = SampleAssetPersistence.WithSaveContext(sample, () =>
						{
							byte[] read = File.ReadAllBytes(asset.FullPath);
							if (!string.Equals(SampleAssetPersistence.Hash(read), asset.Sha256, StringComparison.OrdinalIgnoreCase))
								throw new IOException($"Linked Sample asset '{asset.FullPath}' changed during package save.");
							return read;
						});
						destination.Write(bytes);
					}
					else
					{
						using Stream source = SampleAssetPersistence.WithSaveContext(sample, () => ExternalAssetIntegrity.OpenRead(asset));
						source.CopyTo(destination);
					}
					writtenSources[asset.FullPath] = entryName;
				}
			}

			// Links are not archive entries. Verify their actual bytes again
			// before publishing the manifest, as the unpacked writer does.
			foreach (SampleDefinition sample in Samples(document))
				if (sample.Asset is { IsLinked: true } linked)
					SampleAssetPersistence.WithSaveContext(sample, () =>
					{
						if (!string.Equals(ExternalAssetIntegrity.ComputeSha256(linked), linked.Sha256, StringComparison.OrdinalIgnoreCase))
							throw new IOException($"Linked Sample asset '{linked.FullPath}' changed during package save.");
					});
			LinkedSampleDestinationProtection.RequireDistinct(packagePath, document);
			beforePublish?.Invoke();
			File.Move(temporaryPath, packagePath, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
				File.Delete(temporaryPath);
		}

		foreach (SampleDefinition sample in Samples(document))
		{
			if (sample.Asset?.IsLinked == true)
				continue;
			string hash =
				sample.PendingAsset?.Sha256
					?? sample.Asset?.Sha256
					?? throw new InvalidOperationException(
						$"Sample '{sample.Name}' ({sample.Id}) has no encoded-data signature.");
			sample.MarkAssetPersisted(
				new ExternalAssetReference(
					HeresyModulePath.MakeSyntheticPath(
						packagePath,
						entries[sample.Id]),
					hash));
		}
		document.RequiresManifestRepair = false;
	}

	public static SongDocument Load(string path)
		=> ReadDocument(path, allowMissingEntries: false, out _);

	public static async Task<SongDocument> LoadWithRecoveryAsync(
		string path,
		Func<SampleAssetRecoveryRequest, Task<string?>> locateAsync)
	{
		ArgumentNullException.ThrowIfNull(locateAsync);
		SongDocument document = ReadDocument(path, allowMissingEntries: true, out var candidates);
		await SampleAssetPersistence.HydratePersistedSamplesWithRecoveryAsync(
			document, locateAsync, candidates);
		return document;
	}

	private static SongDocument ReadDocument(string path, bool allowMissingEntries,
		out Dictionary<ObjectId, string> candidates)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		string packagePath = Path.GetFullPath(path);

		using ZipArchive archive = ZipFile.OpenRead(packagePath);
		ZipArchiveEntry[] manifests = ManifestSampleLayout.FindManifests(archive);
		if (manifests.Length != 1)
		{
			throw new InvalidDataException(
				"A .hm file must contain exactly one root-level .hm.json manifest.");
		}

		string json;
		using (StreamReader reader = new(manifests[0].Open(), Encoding.UTF8))
			json = reader.ReadToEnd();

		var paths = new Dictionary<ObjectId, string>();
		candidates = paths;
		SongDocument document =
			SongDocumentJson.DeserializeWithAssetPaths(
				json,
				(id, storedPath) =>
				{
					try
					{
						HeresyModulePath.ValidateEntryPath(storedPath);
					}
					catch (ArgumentException ex)
					{
						throw new InvalidDataException(
							$"Invalid asset path '{storedPath}' in .hm manifest.",
							ex);
					}

					if (archive.GetEntry(storedPath) is null)
					{
						if (ManifestSampleLayout.TryGetRenamedEntry(manifests[0].FullName,
							storedPath, out string renamedEntry) && archive.GetEntry(renamedEntry) is not null)
							paths.Add(id, HeresyModulePath.MakeSyntheticPath(packagePath, renamedEntry));
						else if (!allowMissingEntries)
							throw new InvalidDataException(
								$"The .hm manifest references missing archive entry '{storedPath}'.");
					}

					return HeresyModulePath.MakeSyntheticPath(packagePath, storedPath);
				}, linkedPathResolver: SongDocumentJson.ResolveLinkedPath);
		if (!allowMissingEntries)
			SampleAssetPersistence.HydratePersistedSamples(document, paths);
		return document;
	}

	private static Dictionary<ObjectId, string> AssignEntries(
		string packagePath,
		SongDocument document,
		string manifestName, UnpackedSampleStorageLayout? sourceLayout)
	{
		HashSet<string> used = new(StringComparer.OrdinalIgnoreCase) { manifestName };
		Dictionary<string, string> bySource = new(StringComparer.Ordinal);
		Dictionary<ObjectId, string> result = [];
		var archiveLayouts = new ArchiveSampleLayouts();

		foreach (SampleDefinition sample in Samples(document))
		{
			if (sample.Asset?.IsLinked == true)
				continue;
			if (sample.PendingAsset is PendingSampleAsset pending)
			{
				string pendingPreferred =
					ManifestSampleLayout.OwnedEntry(manifestName, pending.FileName.Replace('\\', '_'));
				string pendingEntryName = MakeUnique(pendingPreferred, used);
				used.Add(pendingEntryName);
				result.Add(sample.Id, pendingEntryName);
				continue;
			}

			ExternalAssetReference asset =
				sample.Asset
					?? throw new InvalidOperationException(
						$"Sample '{sample.Name}' ({sample.Id}) has no encoded data to save.");
			if (bySource.TryGetValue(asset.FullPath, out string? shared))
			{
				result[sample.Id] = shared;
				continue;
			}

			string preferred = PreferredEntryPath(packagePath, manifestName, asset.FullPath, sourceLayout, archiveLayouts);
			string entry = MakeUnique(preferred, used);
			used.Add(entry);
			bySource.Add(asset.FullPath, entry);
			result.Add(sample.Id, entry);
		}

		return result;
	}

	private static string PreferredEntryPath(string packagePath, string manifestName, string sourcePath,
		UnpackedSampleStorageLayout? sourceLayout, ArchiveSampleLayouts archiveLayouts)
	{
		if (!File.Exists(sourcePath)
			&& HeresyModulePath.TrySplit(sourcePath, out string sourceArchive, out string sourceEntry)
			&& File.Exists(sourceArchive))
		{
			return archiveLayouts.TryGetPcmRelativePath(sourceArchive, sourceEntry, out string relativeEntry)
				? ManifestSampleLayout.OwnedEntry(manifestName, relativeEntry) : sourceEntry;
		}

		// The source song, not the destination package directory, defines
		// its owned PCM subtree. Apply the same logical root to both media.
		SampleStorageLocation? location = sourceLayout?.Classify(sourcePath);
		if (location is { Kind: SampleStorageLocationKind.OwnedDirectory
			or SampleStorageLocationKind.LegacyDirectory, RelativePath: string relativePcm })
			return ManifestSampleLayout.OwnedEntry(manifestName, ToArchiveEntry(relativePcm));

		string fullSource = Path.GetFullPath(sourcePath);
		string packageDirectory = Path.GetDirectoryName(packagePath)!;
		string relative = Path.GetRelativePath(packageDirectory, fullSource);
		if (IsStrictDescendant(relative))
			return ToArchiveEntry(relative);

		string fileName = Path.GetFileName(fullSource).Replace('\\', '_');
		return ManifestSampleLayout.OwnedEntry(manifestName, fileName);
	}

	private static bool IsStrictDescendant(string relative)
	{
		if (Path.IsPathRooted(relative)
			|| relative == "."
			|| relative == ".."
			|| relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
			|| (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
				&& relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)))
		{
			return false;
		}

		return relative.Contains(Path.DirectorySeparatorChar)
			|| (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
				&& relative.Contains(Path.AltDirectorySeparatorChar));
	}

	private static string ToArchiveEntry(string relative)
	{
		string result;
		if (OperatingSystem.IsWindows())
			result = relative.Replace('\\', '/');
		else
			result = relative.Replace('\\', '_');

		if (Path.DirectorySeparatorChar != '/')
			result = result.Replace(Path.DirectorySeparatorChar, '/');
		if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
			&& Path.AltDirectorySeparatorChar != '/')
		{
			result = result.Replace(Path.AltDirectorySeparatorChar, '/');
		}

		HeresyModulePath.ValidateEntryPath(result);
		return result;
	}

	private static string MakeUnique(string preferred, HashSet<string> used)
	{
		HeresyModulePath.ValidateEntryPath(preferred);
		int slash = preferred.LastIndexOf('/');
		string directory = slash >= 0 ? preferred[..(slash + 1)] : string.Empty;
		string file = slash >= 0 ? preferred[(slash + 1)..] : preferred;
		foreach (string name in AssetCollisionNames.Candidates(file))
		{
			string candidate = directory + name;
			if (!used.Contains(candidate))
				return candidate;
		}
		throw new IOException($"Could not allocate a unique archive entry for '{preferred}'.");
	}

	private static IEnumerable<SampleDefinition> Samples(SongDocument document)
		=> document.Objects
			.OrderBy(pair => pair.Key.Value)
			.Select(pair => pair.Value)
			.OfType<SampleDefinition>();

}
