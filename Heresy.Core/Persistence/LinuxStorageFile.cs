using System.Runtime.InteropServices;

namespace Heresy.Core.Persistence;

internal static class LinuxStorageFile
{
	private const int AtFdcwd = -100;
	private const int AtSymlinkNofollow = 0x100;
	private const int AtNoAutomount = 0x800;
	private const uint StatxType = 0x0001;
	private const uint StatxNlink = 0x0004;
	private const uint StatxIno = 0x0100;
	private const uint RequiredMask = StatxType | StatxNlink | StatxIno;
	private const int SIfmt = 0xf000;
	private const int SIfreg = 0x8000;

	// Linux UAPI statx, fixed 256-byte layout, including x64 and ARM64.
	// Do not marshal libc's architecture-dependent struct stat.
	// https://github.com/torvalds/linux/blob/master/include/uapi/linux/stat.h
	[StructLayout(LayoutKind.Explicit, Size = 256)]
	private struct Statx
	{
		[FieldOffset(0)] public uint Mask;
		[FieldOffset(16)] public uint LinkCount;
		[FieldOffset(28)] public ushort Mode;
		[FieldOffset(32)] public ulong Inode;
		[FieldOffset(136)] public uint DeviceMajor;
		[FieldOffset(140)] public uint DeviceMinor;
	}

	public static NativeFileProbe Inspect(string path)
	{
		if (StatxNative(AtFdcwd, path, AtSymlinkNofollow | AtNoAutomount,
			RequiredMask, out Statx info) != 0)
		{
			int error = Marshal.GetLastPInvokeError();
			return new(MapError(error), NativeError: error, Diagnostic: $"statx failed (errno {error}).");
		}
		if ((info.Mask & RequiredMask) != RequiredMask)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "statx did not supply type, inode and link count.");
		if ((info.Mode & SIfmt) != SIfreg)
			return new(NativeStorageStatus.NotRegularFile);
		if (info.Inode == 0 || info.LinkCount == 0)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "statx returned an unusable identity or link count.");

		ulong volume = ((ulong)info.DeviceMajor << 32) | info.DeviceMinor;
		return new(NativeStorageStatus.Success, new NativeFileInformation(
			new NativeFileIdentity(NativeStoragePlatform.Linux, volume, info.Inode, 0), info.LinkCount));
	}

	public static NativeHardLinkResult CreateHardLink(string source, string destination)
	{
		if (LinkNative(source, destination) == 0)
			return new(NativeStorageStatus.Success, CreatedEntry: true);
		int error = Marshal.GetLastPInvokeError();
		return new(MapError(error), NativeError: error, Diagnostic: $"link failed (errno {error}).");
	}

	private static NativeStorageStatus MapError(int error) => error switch
	{
		2 => NativeStorageStatus.Missing, // ENOENT
		1 or 13 or 30 => NativeStorageStatus.AccessDenied, // EPERM/EACCES/EROFS
		17 => NativeStorageStatus.Collision, // EEXIST
		18 => NativeStorageStatus.CrossDevice, // EXDEV
		20 or 40 => NativeStorageStatus.UnsafePath, // ENOTDIR/ELOOP
		38 or 95 => NativeStorageStatus.Unsupported, // ENOSYS/EOPNOTSUPP
		_ => NativeStorageStatus.Failed,
	};

	[DllImport("libc", EntryPoint = "statx", SetLastError = true)]
	private static extern int StatxNative(int directory,
		[MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out Statx info);

	[DllImport("libc", EntryPoint = "link", SetLastError = true)]
	private static extern int LinkNative(
		[MarshalAs(UnmanagedType.LPUTF8Str)] string source,
		[MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
}
