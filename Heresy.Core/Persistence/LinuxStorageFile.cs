using System;
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Heresy.Core.Persistence;

internal static class LinuxStorageFile
{
	private const int AtFdcwd = -100;
	private const int AtSymlinkNofollow = 0x100;
	private const int AtNoAutomount = 0x800;
	private const int AtEmptyPath = 0x1000;
	private const int OPath = 1 << 21;
	private const int OCloexec = 1 << 19;
	private const uint StatxType = 0x0001;
	private const uint StatxNlink = 0x0004;
	private const uint StatxIno = 0x0100;
	private const uint RequiredMask = StatxType | StatxNlink | StatxIno;
	private const int SIfmt = 0xf000;
	private const int SIfreg = 0x8000;
	private const int SIfdir = 0x4000;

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
		=> InspectAt(AtFdcwd, path, AtSymlinkNofollow | AtNoAutomount);

	public static NativeFileProbe InspectFollowingAliases(string path)
		=> InspectAt(AtFdcwd, path, AtNoAutomount);

	internal static NativeFileProbe InspectDirectory(string path)
		=> InspectAt(AtFdcwd, path, AtSymlinkNofollow | AtNoAutomount, SIfdir);

	private static NativeFileProbe InspectAt(int directory, string path, int flags, int expectedType = SIfreg)
	{
		if (StatxNative(directory, path, flags, RequiredMask, out Statx info) != 0)
		{
			int error = Marshal.GetLastPInvokeError();
			return new(MapError(error), NativeError: error, Diagnostic: $"statx failed (errno {error}).");
		}
		if ((info.Mask & RequiredMask) != RequiredMask)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "statx did not supply type, inode and link count.");
		if ((info.Mode & SIfmt) != expectedType)
			return new(NativeStorageStatus.NotRegularFile);
		if (info.Inode == 0 || info.LinkCount == 0)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "statx returned an unusable identity or link count.");

		ulong volume = ((ulong)info.DeviceMajor << 32) | info.DeviceMinor;
		return new(NativeStorageStatus.Success, new NativeFileInformation(
			new NativeFileIdentity(NativeStoragePlatform.Linux, volume, info.Inode, 0), info.LinkCount));
	}

	// O_CREAT|O_EXCL acquires the final directory entry atomically.
	// Existing acquisition never truncates. NONBLOCK avoids blocking
	// on a FIFO substituted between path inspection and open.
	internal static SafeFileHandle OpenDestination(string path, bool create)
	{
		int noFollow = RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => 1 << 17,
			Architecture.Arm64 => 1 << 15,
			_ => throw new PlatformNotSupportedException("Linux destination flags are unavailable."),
		};
		const int readWrite = 2, nonBlock = 0x800, createExclusive = 0x40 | 0x80;
		int fd = OpenWithMode(path, readWrite | nonBlock | OCloexec | noFollow
			| (create ? createExclusive : 0), 0x1b6); // 0666, subject to umask
		if (fd < 0)
			throw new IOException($"Cannot acquire destination '{path}': errno {Marshal.GetLastPInvokeError()}.");
		return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
	}

	internal static NativeFileProbe InspectHandle(SafeFileHandle handle)
		=> InspectAt(handle.DangerousGetHandle().ToInt32(), string.Empty, AtEmptyPath | AtSymlinkNofollow);

	internal static NativeDeletionResult DeleteDestination(string path)
	{
		if (UnlinkNative(path) == 0)
			return new(NativeStorageStatus.Success, NativeDeletionDisposition.Removed);
		int error = Marshal.GetLastPInvokeError();
		return new(MapError(error), NativeError: error, Diagnostic: $"unlink failed (errno {error}).");
	}

	[DllImport("libc", EntryPoint = "open", SetLastError = true)]
	private static extern int OpenWithMode([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);

	public static NativeDeletionReservationResult ReserveDeletion(string path, NativeFileIdentity expected)
	{
		// O_NOFOLLOW differs between x86-64 and arm64 Linux UAPI.
		// Do not guess flag values for other architectures.
		int noFollow = RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => 1 << 17,
			Architecture.Arm64 => 1 << 15,
			_ => 0,
		};
		if (noFollow == 0)
			return new(NativeStorageStatus.Unsupported, Diagnostic: "Linux O_PATH flags are not defined for this architecture.");

		int fd = OpenNative(path, OPath | OCloexec | noFollow);
		if (fd < 0)
		{
			int error = Marshal.GetLastPInvokeError();
			return new(MapError(error), NativeError: error, Diagnostic: $"open(O_PATH) failed (errno {error}).");
		}
		var handle = new PathHandle(fd);
		bool transferred = false;
		try
		{
			NativeFileProbe actual = InspectAt(fd, string.Empty, AtEmptyPath | AtSymlinkNofollow);
			if (actual.Status != NativeStorageStatus.Success)
				return new(actual.Status, NativeError: actual.NativeError, Diagnostic: actual.Diagnostic);
			if (actual.Information!.Value.Identity != expected)
				return new(NativeStorageStatus.VerificationFailed, Diagnostic: "Opened descriptor does not match expected identity.");

			var reservation = new LinuxDeletionReservation(path, expected, handle);
			transferred = true;
			return new(NativeStorageStatus.Success, reservation);
		}
		finally
		{
			if (!transferred)
				handle.Dispose();
		}
	}

	// Descriptor 0 is valid on Linux, so use minus-one-invalid semantics.
	private sealed class PathHandle : SafeHandleMinusOneIsInvalid
	{
		public PathHandle(int fd) : base(ownsHandle: true) => SetHandle(new IntPtr(fd));
		public int Descriptor => handle.ToInt32();
		protected override bool ReleaseHandle() => CloseNative(Descriptor) == 0;
	}

	private sealed class LinuxDeletionReservation(
		string path, NativeFileIdentity identity, PathHandle handle)
		: NativeDeletionReservation(path, identity, NativeDeletionGuarantee.PosixIdentityOnly)
	{
		protected override NativeFileProbe InspectHeld()
			=> InspectAt(handle.Descriptor, string.Empty, AtEmptyPath | AtSymlinkNofollow);

		protected override NativeDeletionResult DeleteCore()
		{
			// Holding the descriptor pins the inode, not its directory
			// entry. Linux has no atomic identity-conditioned unlink.
			// Caller must accept the check-to-unlink race explicitly.
			if (UnlinkNative(Path) == 0)
				return new(NativeStorageStatus.Success, NativeDeletionDisposition.Removed);
			int error = Marshal.GetLastPInvokeError();
			return new(MapError(error), NativeError: error, Diagnostic: $"unlink failed (errno {error}).");
		}

		protected override void Release() => handle.Dispose();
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

	[DllImport("libc", EntryPoint = "open", SetLastError = true)]
	private static extern int OpenNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

	[DllImport("libc", EntryPoint = "close", SetLastError = true)]
	private static extern int CloseNative(int fd);

	[DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
	private static extern int UnlinkNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

	[DllImport("libc", EntryPoint = "link", SetLastError = true)]
	private static extern int LinkNative(
		[MarshalAs(UnmanagedType.LPUTF8Str)] string source,
		[MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
}
