using System;

namespace Heresy.Core.Persistence;

internal enum NativeDeletionGuarantee
{
	/// <summary>Held DELETE-access handle; incompatible sharing cannot be introduced.</summary>
	WindowsDeleteAccess,
	/// <summary>Held file identity only. Permission and pathname races remain possible.</summary>
	PosixIdentityOnly,
}

internal enum NativeDeletionDisposition
{
	None,
	Removed,
	AcceptedMayBeDeferred,
}

internal readonly record struct NativeDeletionReservationResult(
	NativeStorageStatus Status, NativeDeletionReservation? Reservation = null,
	int NativeError = 0, string? Diagnostic = null);

internal readonly record struct NativeDeletionResult(
	NativeStorageStatus Status, NativeDeletionDisposition Disposition = NativeDeletionDisposition.None,
	int NativeError = 0, string? Diagnostic = null);

/// <summary>
/// Single-use, authoring-thread capability for retiring one observed name.
/// Acquiring or disposing an unarmed reservation never deletes anything.
/// Delete is explicit and consumes the reservation, even on failure.
/// Ownership, reference checks, encoded-byte verification and the manifest
/// commit boundary are the caller's responsibility. This is not a lock
/// against arbitrary external renames or writes.
/// </summary>
internal abstract class NativeDeletionReservation : IDisposable
{
	private bool _disposed;

	protected NativeDeletionReservation(string path, NativeFileIdentity identity,
		NativeDeletionGuarantee guarantee)
	{
		Path = path;
		Identity = identity;
		Guarantee = guarantee;
	}

	public string Path { get; }
	public NativeFileIdentity Identity { get; }
	public NativeDeletionGuarantee Guarantee { get; }

	public NativeDeletionResult Delete()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		try
		{
			NativeFileProbe held = InspectHeld();
			if (held.Status != NativeStorageStatus.Success)
				return new(held.Status, NativeError: held.NativeError, Diagnostic: held.Diagnostic);
			if (held.Information!.Value.Identity != Identity)
				return new(NativeStorageStatus.VerificationFailed, Diagnostic: "Reserved file identity changed.");

			// Recheck the name immediately before retiring it. This is
			// not atomic with POSIX unlink; Windows instead acts on the
			// original open handle, not a freshly opened pathname.
			NativeFileProbe current = NativeStorageFile.Inspect(Path);
			if (current.Status != NativeStorageStatus.Success)
				return new(current.Status, NativeError: current.NativeError, Diagnostic: current.Diagnostic);
			if (current.Information!.Value.Identity != Identity)
				return new(NativeStorageStatus.VerificationFailed, Diagnostic: "Reserved pathname now names a different file.");

			return DeleteCore();
		}
		catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
		{
			return new(NativeStorageStatus.Unsupported, Diagnostic: ex.Message);
		}
		finally
		{
			// On Windows a successful disposition takes effect on handle
			// closure (legacy disposition may wait for other handles).
			Dispose();
		}
	}

	protected abstract NativeFileProbe InspectHeld();
	protected abstract NativeDeletionResult DeleteCore();
	protected abstract void Release();

	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		Release();
	}
}
