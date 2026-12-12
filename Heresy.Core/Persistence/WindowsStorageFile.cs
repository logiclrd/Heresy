using System;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Heresy.Core.Persistence;

internal static class WindowsStorageFile
{
	private const uint FileReadAttributes = 0x80;
	private const uint ShareAll = 0x7;
	private const uint OpenExisting = 3;
	private const uint OpenReparsePoint = 0x00200000;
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
	{
		using SafeFileHandle handle = CreateFileNative(path, FileReadAttributes,
			ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
		if (handle.IsInvalid)
			return ProbeError("CreateFileW");
		return InspectHandle(handle);
	}

	// Reusable by the later scoped DELETE-access reservation, so identity
	// can be read from that exact open handle instead of reopening a path.
	internal static NativeFileProbe InspectHandle(SafeFileHandle handle)
	{
		if (GetFileType(handle) != FileTypeDisk)
			return new(NativeStorageStatus.NotRegularFile);
		if (!GetTagInfo(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tag, 8))
			return ProbeError("FileAttributeTagInfo");
		if ((tag.Attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
			return new(NativeStorageStatus.NotRegularFile);
		if (!GetStandardInfo(handle, FileStandardInfoClass, out FileStandardInfo standard, 24))
			return ProbeError("FileStandardInfo");
		if (standard.Directory != 0 || standard.DeletePending != 0)
			return new(NativeStorageStatus.UnsafePath);
		if (!GetIdInfo(handle, FileIdInfoClass, out FileIdInfo identity, 24))
			return ProbeError("FileIdInfo");
		if ((identity.IdLow == 0 && identity.IdHigh == 0) || standard.LinkCount == 0)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "Windows returned an unusable file identity or link count.");

		return new(NativeStorageStatus.Success, new NativeFileInformation(
			new NativeFileIdentity(NativeStoragePlatform.Windows,
				identity.VolumeSerial, identity.IdLow, identity.IdHigh), standard.LinkCount));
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

	[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
		ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CreateHardLinkNative(string destination, string source, IntPtr security);
}
