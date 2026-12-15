using System;
using System.IO;

namespace Heresy.Core.Persistence;

internal enum NativeStorageStatus
{
	Success,
	Unsupported,
	Missing,
	UnsafePath,
	NotRegularFile,
	Collision,
	CrossDevice,
	AccessDenied,
	SharingViolation,
	Failed,
	VerificationFailed,
}

internal enum NativeStoragePlatform
{
	Linux,
	Windows,
	MacOS,
}

/// <summary>Identity of a file object, not a pathname or byte hash.</summary>
internal readonly record struct NativeFileIdentity(
	NativeStoragePlatform Platform, ulong Volume, ulong FileIdLow, ulong FileIdHigh);

/// <summary>Link count is an observation, not part of identity or proof of ownership.</summary>
internal readonly record struct NativeFileInformation(NativeFileIdentity Identity, uint LinkCount);

internal readonly record struct NativeFileProbe(
	NativeStorageStatus Status, NativeFileInformation? Information = null,
	int NativeError = 0, string? Diagnostic = null);

/// <summary>CreatedEntry means the native link call succeeded, even when
/// subsequent verification failed. It is not authority to unlink by path.</summary>
internal readonly record struct NativeHardLinkResult(
	NativeStorageStatus Status, bool CreatedEntry = false,
	int NativeError = 0, string? Diagnostic = null);

/// <summary>
/// Authoring-side PAL. Callers supply canonical ordinary filesystem paths.
/// Path checks and identity observations do not reserve either directory
/// entry. Only an explicit deletion capability can retire a file name.
/// </summary>
internal static class NativeStorageFile
{
	public static NativeFileProbe Inspect(string path) => Inspect(path, out _);

	internal static NativeFileProbe Inspect(string path, out StoragePathInspection inspection)
	{
		inspection = StoragePathInspector.Inspect(path);
		if (inspection.Status != StoragePathStatus.ExistingFileEntry)
			return new(inspection.Status switch
			{
				StoragePathStatus.Missing => NativeStorageStatus.Missing,
				StoragePathStatus.ExistingDirectory => NativeStorageStatus.NotRegularFile,
				StoragePathStatus.Inaccessible => NativeStorageStatus.Failed,
				_ => NativeStorageStatus.UnsafePath,
			}, Diagnostic: $"{inspection.Status} at '{inspection.Component}'. {inspection.Diagnostic}");

		try
		{
			if (OperatingSystem.IsWindows()) return WindowsStorageFile.Inspect(path);
			if (OperatingSystem.IsLinux()) return LinuxStorageFile.Inspect(path);
			return new(NativeStorageStatus.Unsupported, Diagnostic: "Native file identity is unavailable on this platform.");
		}
		catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
		{
			return new(NativeStorageStatus.Unsupported, Diagnostic: ex.Message);
		}
	}

	/// <summary>Read-only identity of an ordinary directory, used to
	/// distinguish actual directory entries from alternate path spellings.</summary>
	internal static NativeFileProbe InspectDirectory(string path)
	{
		if (StoragePathInspector.Inspect(path).Status != StoragePathStatus.ExistingDirectory)
			return new(NativeStorageStatus.UnsafePath);
		try
		{
			if (OperatingSystem.IsLinux()) return LinuxStorageFile.InspectDirectory(path);
			if (OperatingSystem.IsWindows()) return WindowsStorageFile.InspectDirectory(path);
			return new(NativeStorageStatus.Unsupported);
		}
		catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
		{
			return new(NativeStorageStatus.Unsupported, Diagnostic: ex.Message);
		}
	}

	/// <summary>Both paths already passed strict file inspection and name
	/// the same file object. Prove that they designate different directory
	/// entries, rather than case aliases, short names or alternate mounts.
	/// An unproven distinction is not authority to retire either name.</summary>
	internal static bool AreDistinctHardLinkNames(string first, string second)
	{
		string firstParent = Path.GetDirectoryName(first)!;
		string secondParent = Path.GetDirectoryName(second)!;
		var firstDirectory = InspectDirectory(firstParent);
		var secondDirectory = InspectDirectory(secondParent);
		if (firstDirectory.Status != NativeStorageStatus.Success
			|| secondDirectory.Status != NativeStorageStatus.Success)
			return false;
		if (firstDirectory.Information!.Value.Identity != secondDirectory.Information!.Value.Identity)
			return true;

		string firstLeaf = Path.GetFileName(first);
		string secondLeaf = Path.GetFileName(second);
		if (string.Equals(firstLeaf, secondLeaf, StringComparison.Ordinal))
			return false;
		// In one physical directory, both exact leaf spellings must
		// occur in its enumeration. A case/8.3 alias is not a second entry.
		bool foundFirst = false, foundSecond = false;
		foreach (string entry in Directory.EnumerateFileSystemEntries(firstParent))
		{
			string leaf = Path.GetFileName(entry);
			foundFirst |= string.Equals(leaf, firstLeaf, StringComparison.Ordinal);
			foundSecond |= string.Equals(leaf, secondLeaf, StringComparison.Ordinal);
			if (foundFirst && foundSecond) return true;
		}
		return false;
	}

	/// <summary>
	/// Observe the regular file reached by normal OS pathname resolution.
	/// Accepts relative paths and follows aliases. Unlike Inspect, this
	/// does not validate the directory entries for destructive operations.
	/// A failed probe is unknown, not evidence that two paths differ.
	/// </summary>
	public static NativeFileProbe InspectFollowingAliases(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		try
		{
			if (OperatingSystem.IsWindows()) return WindowsStorageFile.InspectFollowingAliases(path);
			if (OperatingSystem.IsLinux()) return LinuxStorageFile.InspectFollowingAliases(path);
			if (OperatingSystem.IsMacOS()) return MacOSStorageIdentity.Inspect(path);
			return new(NativeStorageStatus.Unsupported, Diagnostic: "Native file identity is unavailable on this platform.");
		}
		catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
		{
			return new(NativeStorageStatus.Unsupported, Diagnostic: ex.Message);
		}
	}

	/// <summary>
	/// Acquire an unarmed capability for the expected file. On Windows
	/// this reserves DELETE access; on Linux it only pins the identity.
	/// Neither acquisition nor Dispose requests deletion.
	/// </summary>
	public static NativeDeletionReservationResult TryReserveDeletion(string path, NativeFileIdentity expected)
	{
		NativeFileProbe current = Inspect(path);
		if (current.Status != NativeStorageStatus.Success)
			return new(current.Status, NativeError: current.NativeError, Diagnostic: current.Diagnostic);
		if (current.Information!.Value.Identity != expected)
			return new(NativeStorageStatus.VerificationFailed, Diagnostic: "Source identity changed before reservation.");
		try
		{
			if (OperatingSystem.IsWindows()) return WindowsStorageFile.ReserveDeletion(path, expected);
			if (OperatingSystem.IsLinux()) return LinuxStorageFile.ReserveDeletion(path, expected);
			return new(NativeStorageStatus.Unsupported);
		}
		catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
		{
			return new(NativeStorageStatus.Unsupported, Diagnostic: ex.Message);
		}
	}

	/// <summary>
	/// Create a second name for the observed source. The kernel link
	/// operation must refuse an occupied destination. Verify both names
	/// afterwards; the caller must still verify exact encoded bytes and
	/// establish deletion authority independently.
	/// </summary>
	public static NativeHardLinkResult TryCreateHardLink(string source, string destination,
		NativeFileIdentity expectedSource)
	{
		NativeFileProbe before = Inspect(source);
		if (before.Status != NativeStorageStatus.Success)
			return new(before.Status, NativeError: before.NativeError, Diagnostic: before.Diagnostic);
		if (before.Information!.Value.Identity != expectedSource)
			return new(NativeStorageStatus.VerificationFailed, Diagnostic: "Source identity changed before link creation.");

		StoragePathInspection target = StoragePathInspector.Inspect(destination);
		if (target.Status != StoragePathStatus.Missing
			|| !string.Equals(target.Component, destination, StringComparison.Ordinal))
			return new(target.Status switch
			{
				StoragePathStatus.ExistingFileEntry or StoragePathStatus.ExistingDirectory
					=> NativeStorageStatus.Collision,
				StoragePathStatus.Missing => NativeStorageStatus.Missing,
				StoragePathStatus.Inaccessible => NativeStorageStatus.Failed,
				_ => NativeStorageStatus.UnsafePath,
			}, Diagnostic: $"{target.Status} at '{target.Component}'. {target.Diagnostic}");

		NativeHardLinkResult result;
		try
		{
			result = OperatingSystem.IsWindows()
				? WindowsStorageFile.CreateHardLink(source, destination)
				: OperatingSystem.IsLinux()
					? LinuxStorageFile.CreateHardLink(source, destination)
					: new(NativeStorageStatus.Unsupported);
		}
		catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
		{
			return new(NativeStorageStatus.Unsupported, Diagnostic: ex.Message);
		}

		if (result.Status != NativeStorageStatus.Success)
			return result;

		NativeFileProbe after = Inspect(source);
		NativeFileProbe linked = Inspect(destination);
		if (after.Status != NativeStorageStatus.Success
			|| linked.Status != NativeStorageStatus.Success
			|| after.Information!.Value.Identity != expectedSource
			|| linked.Information!.Value.Identity != expectedSource)
			return new(NativeStorageStatus.VerificationFailed, CreatedEntry: true,
				Diagnostic: "Link creation succeeded but both names could not be verified against the original identity.");

		return result;
	}
}
