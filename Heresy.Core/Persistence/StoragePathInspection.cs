using System;
using System.IO;
using System.Security;

namespace Heresy.Core.Persistence;

internal enum StoragePathStatus
{
	InvalidPath,
	Missing,
	ExistingFileEntry,
	ExistingDirectory,
	LinkOrReparsePoint,
	NonDirectoryAncestor,
	Inaccessible,
}

internal readonly record struct StoragePathInspection(
	StoragePathStatus Status, string? Component = null, string? Diagnostic = null);

/// <summary>
/// Non-mutating inspection of a normalized absolute filesystem path, from its
/// volume root through every component. Refuses observable links and reparse
/// points rather than traversing them. This is a planning check, not a handle,
/// proof of regular-file identity, or atomic permission to mutate a path.
/// </summary>
internal static class StoragePathInspector
{
	public static StoragePathInspection Inspect(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		try
		{
			if (!Path.IsPathFullyQualified(path)
				|| (OperatingSystem.IsWindows() && IsWindowsDevicePath(path)))
				return new(StoragePathStatus.InvalidPath, path);

			string root = Path.GetPathRoot(path)!;
			string[] parts = path[root.Length..].Split(
				[Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
				StringSplitOptions.RemoveEmptyEntries);

			// Validate every component even when an ancestor does not exist.
			// In particular, do not let normalization disguise an alias.
			foreach (string part in parts)
				if (part == "." || part == ".."
					|| part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
					|| (OperatingSystem.IsWindows() && IsWindowsAlias(part)))
					return new(StoragePathStatus.InvalidPath, part);

			string fullPath = Path.GetFullPath(path);
			if (!string.Equals(path, fullPath, StringComparison.Ordinal))
				return new(StoragePathStatus.InvalidPath, path);

			string current = root;
			StoragePathInspection result = InspectEntry(current, parts.Length > 0);
			if (result.Status != StoragePathStatus.ExistingDirectory)
				return result;

			for (int i = 0; i < parts.Length; i++)
			{
				current = Path.Combine(current, parts[i]);
				result = InspectEntry(current, i < parts.Length - 1);
				if (result.Status != StoragePathStatus.ExistingDirectory)
					return result;
			}

			return result;
		}
		catch (Exception ex) when (ex is ArgumentException or NotSupportedException
			or PathTooLongException)
		{
			return new(StoragePathStatus.InvalidPath, path, ex.Message);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
			or SecurityException)
		{
			return new(StoragePathStatus.Inaccessible, path, ex.Message);
		}
	}

	private static StoragePathInspection InspectEntry(string path, bool mustBeDirectory)
	{
		FileAttributes attributes;
		try
		{
			attributes = File.GetAttributes(path);
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			// File.Exists would also report false for inaccessible entries.
			// Keep a missing entry distinct from other inspection failures.
			return new(StoragePathStatus.Missing, path);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
			or SecurityException)
		{
			return new(StoragePathStatus.Inaccessible, path, ex.Message);
		}

		if ((attributes & FileAttributes.ReparsePoint) != 0)
			return new(StoragePathStatus.LinkOrReparsePoint, path);
		if ((attributes & FileAttributes.Directory) != 0)
			return new(StoragePathStatus.ExistingDirectory, path);

		return new(mustBeDirectory ? StoragePathStatus.NonDirectoryAncestor
			: StoragePathStatus.ExistingFileEntry, path);
	}

	private static bool IsWindowsDevicePath(string path)
		=> path.StartsWith(@"\\?\", StringComparison.Ordinal)
			|| path.StartsWith(@"\\.\", StringComparison.Ordinal);

	private static bool IsWindowsAlias(string part)
	{
		if (part.EndsWith(' ') || part.EndsWith('.') || part.Contains(':'))
			return true;

		string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
		if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
			return true;
		return stem.Length == 4
			&& (stem.StartsWith("COM", StringComparison.Ordinal)
				|| stem.StartsWith("LPT", StringComparison.Ordinal))
			&& (stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
	}
}
