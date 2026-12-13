using System;
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Heresy.Core.Persistence;

internal static class WindowsStorageFile
{
	private const uint FileReadAttributes = 0x80;
	private const uint DeleteAccess = 0x00010000;
	private const int FileDispositionInfoClass = 4;
	private const int FileDispositionInfoExClass = 21;
	private const uint FileDispositionDelete = 1;
	private const uint FileDispositionPosixSemantics = 2;
	private const uint ShareAll = 0x7;
	private const uint OpenExisting = 3;
	private const uint OpenReparsePoint = 0x00200000;
	private const uint BackupSemantics = 0x02000000;
	private const uint FileTypeDisk = 1;
	private const uint FileAttributeDirectory = 0x10;
	private const uint FileAttributeReparsePoint = 0x400;
	private const int FileStandardInfoClass = 1;
	private const int FileAttributeTagInfoClass = 9;
	private const int FileIdInfoClass = 18;

	[StructLayout(LayoutKind.Sequential)]
	private struct FileIdInfo
	{
		public ulong VolumeSerial;
		public ulong IdLow;
		public ulong IdHigh;
	}

	[StructLayout(LayoutKind.Explicit, Size = 24)]
	private struct FileStandardInfo
	{
		[FieldOffset(16)] public uint LinkCount;
		[FieldOffset(20)] public byte DeletePending;
		[FieldOffset(21)] public byte Directory;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct FileAttributeTagInfo
	{
		public uint Attributes;
		public uint ReparseTag;
	}

	public static NativeFileProbe Inspect(string path)
		=> InspectPath(path, OpenReparsePoint);

	public static NativeFileProbe InspectFollowingAliases(string path)
		=> InspectPath(path, 0);

	internal static NativeFileProbe InspectDirectory(string path)
		=> InspectPath(path, OpenReparsePoint | BackupSemantics, directory: true);

	private static NativeFileProbe InspectPath(string path, uint flags, bool directory = false)
	{
		using SafeFileHandle handle = CreateFileNative(path, FileReadAttributes,
			ShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
		if (handle.IsInvalid)
			return ProbeError("CreateFileW");
		return InspectHandle(handle, directory);
	}

	// Reusable by the later scoped DELETE-access reservation, so identity
	// can be read from that exact open handle instead of reopening a path.
	internal static NativeFileProbe InspectHandle(SafeFileHandle handle, bool directory = false)
	{
		if (GetFileType(handle) != FileTypeDisk)
			return new(NativeStorageStatus.NotRegularFile);
		if (!GetTagInfo(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tag, 8))
			return ProbeError("FileAttributeTagInfo");
		if ((tag.Attributes & FileAttributeReparsePoint) != 0
			|| ((tag.Attributes & FileAttributeDirectory) != 0) != directory)
			return new(NativeStorageStatus.NotRegularFile);
		if (!GetStandardInfo(handle, FileStandardInfoClass, out FileStandardInfo standard, 24))
			return ProbeError("FileStandardInfo");
		if ((standard.Directory != 0) != directory || standard.DeletePending != 0)
			return new(NativeStorageStatus.UnsafePath);
		if (!GetIdInfo(handle, FileIdInfoClass, out FileIdInfo identity, 24))
			return ProbeError("FileIdInfo");
		if ((identity.IdLow == 0 && identity.IdHigh == 0) || standard.LinkCount == 0)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "Windows returned an unusable file identity or link count.");

		return new(NativeStorageStatus.Success, new NativeFileInformation(
			new NativeFileIdentity(NativeStoragePlatform.Windows,
				identity.VolumeSerial, identity.IdLow, identity.IdHigh), standard.LinkCount));
	}

	// Hold data and DELETE access in a single capability. Do not allow
	// other data writers or renames while the transaction owns the file.
	// Attribute-only identity probes remain possible with this share mode.
	internal static SafeFileHandle OpenDestination(string path, bool create)
	{
		const uint genericReadWrite = 0xc0000000, shareRead = 1, createNew = 1;
		SafeFileHandle handle = CreateFileNative(path, genericReadWrite | DeleteAccess,
			shareRead, IntPtr.Zero, create ? createNew : OpenExisting, OpenReparsePoint, IntPtr.Zero);
		if (!handle.IsInvalid)
			return handle;
		int error = Marshal.GetLastPInvokeError();
		handle.Dispose();
		throw new IOException($"Cannot acquire destination '{path}': Win32 {error}.");
	}

	internal static NativeDeletionResult DeleteDestination(SafeFileHandle handle)
	{
		uint flags = FileDispositionDelete | FileDispositionPosixSemantics;
		if (SetDispositionEx(handle, FileDispositionInfoExClass, ref flags, sizeof(uint)))
			return new(NativeStorageStatus.Success, NativeDeletionDisposition.Removed);
		int error = Marshal.GetLastPInvokeError();
		if (error is not (1 or 50 or 87 or 120))
			return new(MapError(error), NativeError: error, Diagnostic: $"FileDispositionInfoEx failed (Win32 {error}).");
		byte delete = 1;
		if (SetDisposition(handle, FileDispositionInfoClass, ref delete, sizeof(byte)))
			return new(NativeStorageStatus.Success, NativeDeletionDisposition.AcceptedMayBeDeferred);
		error = Marshal.GetLastPInvokeError();
		return new(MapError(error), NativeError: error, Diagnostic: $"FileDispositionInfo failed (Win32 {error}).");
	}

	public static NativeDeletionReservationResult ReserveDeletion(string path, NativeFileIdentity expected)
	{
		// Do not use DELETE_ON_CLOSE. Grant compatible readers/writers
		// their ordinary share modes; the held DELETE access prevents a
		// subsequently opened data handle from denying delete sharing.
		SafeFileHandle handle = CreateFileNative(path, FileReadAttributes | DeleteAccess,
			ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
		bool transferred = false;
		try
		{
			if (handle.IsInvalid)
			{
				NativeFileProbe failure = ProbeError("CreateFileW (DELETE access)");
				return new(failure.Status, NativeError: failure.NativeError, Diagnostic: failure.Diagnostic);
			}
			NativeFileProbe actual = InspectHandle(handle);
			if (actual.Status != NativeStorageStatus.Success)
				return new(actual.Status, NativeError: actual.NativeError, Diagnostic: actual.Diagnostic);
			if (actual.Information!.Value.Identity != expected)
				return new(NativeStorageStatus.VerificationFailed, Diagnostic: "Opened DELETE handle does not match expected identity.");

			var reservation = new WindowsDeletionReservation(path, expected, handle);
			transferred = true;
			return new(NativeStorageStatus.Success, reservation);
		}
		finally
		{
			if (!transferred)
				handle.Dispose();
		}
	}

	private sealed class WindowsDeletionReservation(
		string path, NativeFileIdentity identity, SafeFileHandle handle)
		: NativeDeletionReservation(path, identity, NativeDeletionGuarantee.WindowsDeleteAccess)
	{
		protected override NativeFileProbe InspectHeld() => InspectHandle(handle);

		protected override NativeDeletionResult DeleteCore()
		{
			uint flags = FileDispositionDelete | FileDispositionPosixSemantics;
			if (SetDispositionEx(handle, FileDispositionInfoExClass, ref flags, sizeof(uint)))
				return new(NativeStorageStatus.Success, NativeDeletionDisposition.Removed);

			int error = Marshal.GetLastPInvokeError();
			// Fall back only for an unsupported class/flag, never to
			// bypass actual access, sharing, readonly or mapping errors.
			if (error is not (1 or 50 or 87 or 120))
				return new(MapError(error), NativeError: error, Diagnostic: $"FileDispositionInfoEx failed (Win32 {error}).");

			// FILE_DISPOSITION_INFO contains a one-byte BOOLEAN.
			byte delete = 1;
			if (SetDisposition(handle, FileDispositionInfoClass, ref delete, sizeof(byte)))
				return new(NativeStorageStatus.Success, NativeDeletionDisposition.AcceptedMayBeDeferred,
					Diagnostic: "Legacy Windows disposition accepted; namespace removal may await other open handles.");

			error = Marshal.GetLastPInvokeError();
			return new(MapError(error), NativeError: error, Diagnostic: $"FileDispositionInfo failed (Win32 {error}).");
		}

		protected override void Release() => handle.Dispose();
	}

	public static NativeHardLinkResult CreateHardLink(string source, string destination)
	{
		// Win32 takes the destination first, unlike POSIX link().
		if (CreateHardLinkNative(destination, source, IntPtr.Zero))
			return new(NativeStorageStatus.Success, CreatedEntry: true);
		int error = Marshal.GetLastPInvokeError();
		return new(MapError(error), NativeError: error, Diagnostic: $"CreateHardLinkW failed (Win32 {error}).");
	}

	private static NativeFileProbe ProbeError(string operation)
	{
		int error = Marshal.GetLastPInvokeError();
		return new(MapError(error), NativeError: error, Diagnostic: $"{operation} failed (Win32 {error}).");
	}

	private static NativeStorageStatus MapError(int error) => error switch
	{
		2 or 3 => NativeStorageStatus.Missing,
		5 or 19 => NativeStorageStatus.AccessDenied,
		17 => NativeStorageStatus.CrossDevice,
		32 or 33 => NativeStorageStatus.SharingViolation,
		80 or 183 => NativeStorageStatus.Collision,
		1 or 50 or 87 or 120 => NativeStorageStatus.Unsupported,
		_ => NativeStorageStatus.Failed,
	};

	[DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode,
		ExactSpelling = true, SetLastError = true)]
	private static extern SafeFileHandle CreateFileNative(string name, uint access,
		uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

	[DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
	private static extern uint GetFileType(SafeFileHandle handle);

	[DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetTagInfo(SafeFileHandle handle, int informationClass,
		out FileAttributeTagInfo info, uint size);

	[DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetStandardInfo(SafeFileHandle handle, int informationClass,
		out FileStandardInfo info, uint size);

	[DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetIdInfo(SafeFileHandle handle, int informationClass,
		out FileIdInfo info, uint size);

	[DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetDispositionEx(SafeFileHandle handle, int informationClass,
		ref uint flags, uint size);

	[DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetDisposition(SafeFileHandle handle, int informationClass,
		ref byte delete, uint size);

	[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
		ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CreateHardLinkNative(string destination, string source, IntPtr security);
}
