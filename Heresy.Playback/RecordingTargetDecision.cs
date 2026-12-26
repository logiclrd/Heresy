using System;
using System.Threading;

namespace Heresy.Playback;

/// <summary>
/// One admitted gesture's exact timing decision. Created on the input
/// thread; the editor and the single PCM owner may each attempt the same
/// calculation. No mutex, waiting for an editor task, or allocation on
/// the producer. Each of the two flows is a single writer to its own slot.
/// Only a conclusive result is published, and the first publication wins.
/// Admission remains independently fenced even after publication.
/// </summary>
public sealed class RecordingTargetDecision
{
	private sealed class Slot
	{
		public RecordingTarget Target;
	}

	private readonly Func<RecordingTarget>? _lookup;
	private readonly Func<bool>? _admitted;
	private readonly Slot _editor = new(), _producer = new();
	private Slot? _published;
	private int _abandoned;

	internal RecordingTargetDecision(RecordingHeadHandle handle, long timestamp,
		Func<RecordingTarget>? lookup = null, Func<bool>? admitted = null)
	{
		Handle = handle;
		IngressTimestamp = timestamp;
		_lookup = lookup;
		_admitted = admitted;
	}

	public RecordingHeadHandle Handle { get; }
	public long IngressTimestamp { get; }

	private RecordingTarget Unavailable => new(RecordingTargetAvailability.Unavailable,
		Handle.Generation, null, false, false);
	private RecordingTarget Pending => Unavailable with { Availability = RecordingTargetAvailability.Pending };

	private bool IsAdmitted => Volatile.Read(ref _abandoned) == 0 && _admitted?.Invoke() == true;

	/// <summary>Observe without attempting a timing lookup.</summary>
	public RecordingTarget Result
	{
		get
		{
			if (!IsAdmitted) return Unavailable;
			var published = Volatile.Read(ref _published);
			return IsAdmitted ? published?.Target ?? Pending : Unavailable;
		}
	}

	/// <summary>Attempt on the single authoring dispatcher, including before
	/// asynchronous preparation. Pending may be retried with this same object.</summary>
	public RecordingTarget ResolveFromEditor() => Resolve(_editor);

	// Only the real PCM owner calls this member; sharing the calculation
	// does not grant another thread permission to inspect mutable state.
	internal RecordingTarget ResolveFromProducer() => Resolve(_producer);

	internal void Abandon() => Volatile.Write(ref _abandoned, 1);

	private RecordingTarget Resolve(Slot ownSlot)
	{
		if (!IsAdmitted) return Unavailable;
		if (Volatile.Read(ref _published) is { } existing)
			return IsAdmitted ? existing.Target : Unavailable;

		RecordingTarget candidate = _lookup!.Invoke();
		if (!IsAdmitted) return Unavailable;
		if (candidate.Availability != RecordingTargetAvailability.Pending)
		{
			ownSlot.Target = candidate;
			Interlocked.CompareExchange(ref _published, ownSlot, null);
		}
		// Another flow may have won even while our lookup returned Pending.
		return Result;
	}
}
