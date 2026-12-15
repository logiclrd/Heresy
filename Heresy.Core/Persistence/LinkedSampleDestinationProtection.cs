using System;
using System.IO;
using System.Linq;
using System.Text;

using Heresy.Core.Objects;
using Heresy.Core.Samples;

namespace Heresy.Core.Persistence;

/// <summary>Do not replace a song file that is itself an explicit linked
/// Sample source, including aliases of that source. Read-only checks;
/// this does not acquire a reservation or grant deletion authority.</summary>
internal static class LinkedSampleDestinationProtection
{
	internal static void RequireDistinct(string destination, SongDocument document)
	{
		var links = document.Objects.Values.OfType<SampleDefinition>()
			.Where(sample => sample.Asset?.IsLinked == true).ToArray();
		if (links.Length == 0)
			return;

		string target = ResolveParent(destination);
		StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
			? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		bool SamePath(string left, string right)
			=> string.Equals(left, right, comparison)
				|| (OperatingSystem.IsMacOS() && string.Equals(
					left.Normalize(NormalizationForm.FormC), right.Normalize(NormalizationForm.FormC), comparison));

		// Check the actual destination entry even when File.Exists would
		// return false (e.g. dangling symlink). Do not replace aliases.
		var targetInspection = StoragePathInspector.Inspect(target);
		if (targetInspection.Status is not (StoragePathStatus.Missing or StoragePathStatus.ExistingFileEntry))
			throw new IOException($"Cannot safely replace song destination '{destination}': {targetInspection.Status}.");
		var targetProbe = NativeStorageFile.InspectFollowingAliases(target);
		foreach (SampleDefinition sample in links)
		{
			SampleAssetPersistence.WithSaveContext(sample, () =>
			{
				string source = sample.Asset!.FullPath;
				string resolved = ResolveSource(source);
				if (SamePath(source, destination) || SamePath(resolved, target))
					throw new IOException($"Song destination '{destination}' is the linked Sample source '{source}'.");
				if (targetInspection.Status == StoragePathStatus.Missing)
					return;

				var sourceProbe = NativeStorageFile.InspectFollowingAliases(source);
				// Absence cannot alias an existing inode. The integrity
				// preflight will report the missing linked source itself.
				if (sourceProbe.Status == NativeStorageStatus.Missing)
					return;
				if (targetProbe.Status == NativeStorageStatus.Success && sourceProbe.Status == NativeStorageStatus.Success)
				{
					if (targetProbe.Information!.Value.Identity == sourceProbe.Information!.Value.Identity)
						throw new IOException($"Song destination '{destination}' aliases linked Sample source '{source}'.");
				}
				else if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
					throw new IOException($"Cannot exclude a physical alias between song destination '{destination}' and linked Sample source '{source}'.");
				// Platforms without native identity support still use resolved
				// path comparison. Replacing a separate hard-link name does not
				// truncate the underlying file, but alias coverage is limited.
			});
		}
	}

	private static string ResolveParent(string path)
	{
		string fullPath = Path.GetFullPath(path);
		return Path.Combine(StorageDirectoryAnchor.ResolveProspective(Path.GetDirectoryName(fullPath)!),
			Path.GetFileName(fullPath));
	}

	private static string ResolveSource(string path)
	{
		string current = ResolveParent(path);
		for (int hop = 0; hop < 40; hop++)
		{
			var inspection = StoragePathInspector.Inspect(current);
			if (inspection.Status is StoragePathStatus.ExistingFileEntry or StoragePathStatus.Missing)
				return current;
			if (inspection.Status != StoragePathStatus.LinkOrReparsePoint
				|| inspection.Component != current)
				throw new IOException($"Cannot resolve linked Sample source '{path}': {inspection.Status}.");
			var next = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: false)
				?? throw new IOException($"Cannot resolve linked Sample alias '{current}'.");
			current = ResolveParent(next.FullName);
		}
		throw new IOException($"Too many aliases resolving linked Sample source '{path}'.");
	}
}
