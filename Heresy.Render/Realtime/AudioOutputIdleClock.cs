using System;
using System.Threading;

namespace Heresy.Render.Realtime;

/// <summary>Consumer output-frame clock, independent of producer lookahead
/// and wall time. Single delivery-path writer; control worker reads the flag.</summary>
public sealed class AudioOutputIdleClock
{
	private readonly long _idleFrames;
	private long _requestedFrames;
	private long _lastSourceFrame;
	private int _pauseDue;

	public AudioOutputIdleClock(int sampleRate)
	{
		if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
		_idleFrames = 10L * sampleRate;
	}

	public bool IsPauseDue => Volatile.Read(ref _pauseDue) != 0;

	// Diagnostic snapshots for the single delivery-path writer only. These
	// are deliberately not used for the control worker's pause decision.
	public long RequestedFrames => _requestedFrames;
	public long LastSourceFrame => _lastSourceFrame;

	/// <summary>A new attachment resets the consumer-frame idle baseline,
	/// even when no native frames have been dequeued since the last switch.</summary>
	public void ObserveAttachment()
	{
		_lastSourceFrame = _requestedFrames;
		Volatile.Write(ref _pauseDue, 0);
	}

	/// <summary>Native consumption may straddle the last committed active
	/// frame. Advance the same consumer clock in order: active prefix first,
	/// then idle suffix. An active but silent arrangement refreshes activity.
	/// Return true only on the idle threshold's rising edge.</summary>
	public bool ObserveConsumption(int frames, int activePrefix)
	{
		if (frames < 0 || (uint)activePrefix > (uint)frames)
			throw new ArgumentOutOfRangeException(nameof(activePrefix));
		if (activePrefix != 0) ObserveRequest(activePrefix, true);
		return ObserveRequest(frames - activePrefix, false);
	}

	/// <summary>Return true only when crossing the idle threshold. An attached
	/// source refreshes the last-seen frame even if its output is silent.
	/// Count requested frames including underrun padding; no allocation/wait.</summary>
	public bool ObserveRequest(int frameCount, bool hasAttachedSource)
	{
		if (frameCount <= 0) return false;
		_requestedFrames += frameCount;
		if (hasAttachedSource) _lastSourceFrame = _requestedFrames;
		bool due = !hasAttachedSource
			&& _requestedFrames - _lastSourceFrame >= _idleFrames;
		int previous = Volatile.Read(ref _pauseDue);
		Volatile.Write(ref _pauseDue, due ? 1 : 0);
		return due && previous == 0;
	}
}
