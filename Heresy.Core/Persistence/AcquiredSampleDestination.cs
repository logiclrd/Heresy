using System;
using System.IO;

using Microsoft.Win32.SafeHandles;

namespace Heresy.Core.Persistence;

internal enum SampleDestinationState
{
	UntouchedExisting,
	Incomplete,
	Verified,
}

/// <summary>
/// Authoring-thread capability for writing an explicitly selected file.
/// Exclusive create acquires a new name; opening an existing name does
/// not truncate it. All data I/O uses the acquired handle. The caller
/// must establish overwrite authority and protect song references before
/// invoking WriteEncoding; this class does not grant that authority.
/// </summary>
internal sealed class AcquiredSampleDestination : IDisposable
{
	private readonly SafeFileHandle _handle;
	private bool _disposed;

	private AcquiredSampleDestination(string path, SafeFileHandle handle,
		NativeFileIdentity identity, bool created)
	{
		Path = path;
		_handle = handle;
		Identity = identity;
		State = created ? SampleDestinationState.Incomplete : SampleDestinationState.UntouchedExisting;
	}

	public string Path { get; }
	public NativeFileIdentity Identity { get; }
	public SampleDestinationState State { get; private set; }

	public static AcquiredSampleDestination Acquire(string path, bool create,
		NativeFileIdentity? expectedExisting = null)
	{
		if (create == expectedExisting.HasValue)
			throw new ArgumentException("Creation and authorized existing identity are mutually exclusive.");
		var inspection = StoragePathInspector.Inspect(path);
		if (create
			? inspection.Status != StoragePathStatus.Missing || inspection.Component != path
			: inspection.Status != StoragePathStatus.ExistingFileEntry)
			throw new IOException($"Cannot acquire destination '{path}': {inspection.Status} at '{inspection.Component}'.");
		SafeFileHandle handle = OperatingSystem.IsWindows()
			? WindowsStorageFile.OpenDestination(path, create)
			: OperatingSystem.IsLinux()
				? LinuxStorageFile.OpenDestination(path, create)
				: throw new PlatformNotSupportedException("Native destination acquisition is unavailable.");
		try
		{
			var probe = InspectHandle(handle);
			if (probe.Status != NativeStorageStatus.Success
				|| (expectedExisting.HasValue && probe.Information!.Value.Identity != expectedExisting.Value))
				throw new IOException($"Acquired destination '{path}' has unexpected identity or type; any created entry is retained.");
			var result = new AcquiredSampleDestination(path, handle, probe.Information!.Value.Identity, create);
			result.VerifyName();
			return result;
		}
		catch
		{
			// No verified identity, no authority to unlink a pathname.
			handle.Dispose();
			throw;
		}
	}

	private static NativeFileProbe InspectHandle(SafeFileHandle handle)
		=> OperatingSystem.IsWindows() ? WindowsStorageFile.InspectHandle(handle)
			: LinuxStorageFile.InspectHandle(handle);

	public void VerifyName()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		var held = InspectHandle(_handle);
		var named = NativeStorageFile.Inspect(Path);
		if (held.Status != NativeStorageStatus.Success || named.Status != NativeStorageStatus.Success
			|| held.Information!.Value.Identity != Identity || named.Information!.Value.Identity != Identity)
			throw new IOException($"Acquired destination '{Path}' no longer has its expected name and identity.");
	}

	private void VerifySingleLink()
	{
		VerifyName();
		var held = InspectHandle(_handle);
		if (held.Status != NativeStorageStatus.Success || held.Information!.Value.LinkCount != 1)
			throw new IOException($"Destination '{Path}' has an unexpected number of physical names.");
	}

	public bool MatchesEncoding(ReadOnlySpan<byte> expected)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (RandomAccess.GetLength(_handle) != expected.Length)
			return false;
		Span<byte> buffer = stackalloc byte[8192];
		long offset = 0;
		while (!expected.IsEmpty)
		{
			int count = RandomAccess.Read(_handle, buffer[..Math.Min(buffer.Length, expected.Length)], offset);
			if (count == 0 || !buffer[..count].SequenceEqual(expected[..count]))
				return false;
			expected = expected[count..];
			offset += count;
		}
		return RandomAccess.GetLength(_handle) == offset;
	}

	public void WriteEncoding(ReadOnlySpan<byte> encoding, Action? afterTruncateForTesting = null)
	{
		VerifySingleLink();
		if (State == SampleDestinationState.Verified)
			throw new InvalidOperationException("Verified destination cannot be rewritten.");
		// Arm cleanup before the first destructive syscall, even if it throws.
		State = SampleDestinationState.Incomplete;
		RandomAccess.SetLength(_handle, 0);
		afterTruncateForTesting?.Invoke();
		RandomAccess.Write(_handle, encoding, 0);
		RandomAccess.FlushToDisk(_handle);
		if (!MatchesEncoding(encoding))
			throw new IOException($"Destination '{Path}' did not verify against retained encoding.");
		VerifySingleLink();
		State = SampleDestinationState.Verified;
	}

	/// <summary>Consume incomplete cleanup authority without ever reopening
	/// the file for writing. Linux retains renamed/uncertain entries rather
	/// than chasing an externally changed path; its check/unlink is not atomic.</summary>
	public NativeDeletionResult Abort()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		try
		{
			if (State != SampleDestinationState.Incomplete)
				return new(NativeStorageStatus.Success);
			VerifySingleLink();
			return OperatingSystem.IsWindows()
				? WindowsStorageFile.DeleteDestination(_handle)
				: LinuxStorageFile.DeleteDestination(Path);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return new(NativeStorageStatus.VerificationFailed, Diagnostic: ex.Message);
		}
		finally
		{
			_disposed = true;
			_handle.Dispose();
		}
	}

	public void Dispose()
	{
		if (!_disposed)
			Abort();
	}
}
