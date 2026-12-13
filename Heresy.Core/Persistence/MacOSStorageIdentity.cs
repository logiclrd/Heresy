using System;
using System.Runtime.InteropServices;

namespace Heresy.Core.Persistence;

/// <summary>
/// Read-only file identity, adapted from QBX's Darwin inode provider.
/// The 64-bit Darwin stat ABI includes four timespecs (including birth
/// time). Reserve the entire 144-byte structure, but read only the
/// identity/type/link-count fields that precede the timestamps.
/// See https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/stat.h
/// </summary>
internal static class MacOSStorageIdentity
{
	[StructLayout(LayoutKind.Explicit, Size = 144)]
	private struct Stat
	{
		[FieldOffset(0)] public uint Device;
		[FieldOffset(4)] public ushort Mode;
		[FieldOffset(6)] public ushort LinkCount;
		[FieldOffset(8)] public ulong Inode;
	}

	internal static NativeFileProbe Inspect(string path)
	{
		Stat info;
		// Intel's unsuffixed symbol is the legacy inode ABI.
		// Apple Silicon has only the modern ABI.
		int result;
		switch (RuntimeInformation.ProcessArchitecture)
		{
			case Architecture.X64: result = StatInode64(path, out info); break;
			case Architecture.Arm64: result = StatNative(path, out info); break;
			default: return new(NativeStorageStatus.Unsupported, Diagnostic: "Unknown Darwin stat ABI.");
		}
		if (result != 0)
		{
			int error = Marshal.GetLastPInvokeError();
			return new(error switch
			{
				2 or 20 => NativeStorageStatus.Missing,
				1 or 13 => NativeStorageStatus.AccessDenied,
				_ => NativeStorageStatus.Failed,
			}, NativeError: error, Diagnostic: $"Darwin stat failed (errno {error}).");
		}
		if ((info.Mode & 0xf000) != 0x8000)
			return new(NativeStorageStatus.NotRegularFile);
		if (info.Inode == 0 || info.LinkCount == 0)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "Darwin stat returned an unusable identity.");
		return new(NativeStorageStatus.Success, new NativeFileInformation(
			new NativeFileIdentity(NativeStoragePlatform.MacOS, info.Device, info.Inode, 0), info.LinkCount));
	}

	[DllImport("libSystem.B.dylib", EntryPoint = "stat$INODE64", SetLastError = true)]
	private static extern int StatInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out Stat info);

	[DllImport("libSystem.B.dylib", EntryPoint = "stat", SetLastError = true)]
	private static extern int StatNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out Stat info);
}
