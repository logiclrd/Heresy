using System;
using System.IO;

namespace Heresy.Core.Persistence;

/// <summary>
/// Resolves aliases only in an explicitly selected existing base directory.
/// Descendants of the resolved directory are not implicitly canonicalized.
/// This is a planning-time spelling, not a reserved directory handle.
/// </summary>
internal static class StorageDirectoryAnchor
{
	public static string ResolveProspective(string directory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(directory);
		string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
		string current = fullPath;
		while (!Directory.Exists(current))
		{
			string? parent = Path.GetDirectoryName(current);
			if (parent is null)
				throw new IOException($"Cannot find an existing base for '{directory}'.");
			current = parent;
		}
		string resolved = Resolve(current);
		string relative = Path.GetRelativePath(current, fullPath);
		string result = relative == "." ? resolved : Path.Combine(resolved, relative);
		StoragePathInspection inspection = StoragePathInspector.Inspect(result);
		if (inspection.Status is not (StoragePathStatus.Missing or StoragePathStatus.ExistingDirectory))
			throw new IOException($"Cannot establish prospective directory '{result}': {inspection.Status} at '{inspection.Component}'.");
		return result;
	}

	public static string Resolve(string directory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(directory);
		if (!Path.IsPathFullyQualified(directory))
			throw new ArgumentException("The directory must be fully qualified.", nameof(directory));

		string current = Path.TrimEndingDirectorySeparator(directory);
		for (int hop = 0; hop < 40; hop++)
		{
			StoragePathInspection inspection = StoragePathInspector.Inspect(current);
			if (inspection.Status == StoragePathStatus.ExistingDirectory)
				return current;
			if (inspection.Status != StoragePathStatus.LinkOrReparsePoint
				|| inspection.Component is not string component)
			{
				throw new IOException(
					$"Cannot establish storage directory '{current}': {inspection.Status} at '{inspection.Component}'. {inspection.Diagnostic}");
			}

			// Resolve the first observed alias, then inspect the entire
			// resulting path again, including any target-side ancestors.
			FileSystemInfo target = new DirectoryInfo(component).ResolveLinkTarget(returnFinalTarget: false)
				?? throw new IOException($"Cannot resolve directory alias '{component}'.");
			string relative = Path.GetRelativePath(component, current);
			current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
				relative == "." ? target.FullName : Path.Combine(target.FullName, relative)));
		}

		throw new IOException($"Too many directory aliases while resolving '{directory}'.");
	}
}
