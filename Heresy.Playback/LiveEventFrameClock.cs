using System;
using System.Diagnostics;

namespace Heresy.Playback;

/// <summary>
/// Producer-owned, allocation-free mapping of input timestamps to PCM
/// deadlines. The first observation closes a finite cohort: input captured
/// at or before that observation preserves its relative timing; later input
/// uses a new origin instead of retaining the original preparation delay.
/// </summary>
public sealed class LiveEventFrameClock
{
	private bool _anchored;
	private long _inputOrigin;
	private long _frameOrigin;
	private long _cohortEnd;
	private long _lastInput;
	private long _lastFrame;

	public void Reset() => _anchored = false;

	public long Schedule(long inputTimestamp, long observedTimestamp,
		long currentFrame, int sampleRate)
	{
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (!_anchored || inputTimestamp > _cohortEnd)
		{
			// A newly arriving cohort is not delayed by an old cold
			// start. Never overtake an earlier FIFO event; give distinct
			// timestamps at the same boundary at least one frame.
			long frame = _anchored && inputTimestamp > _lastInput
				&& currentFrame <= _lastFrame ? checked(_lastFrame + 1) : currentFrame;
			_anchored = true;
			_inputOrigin = inputTimestamp;
			_frameOrigin = frame;
			_cohortEnd = Math.Max(inputTimestamp, observedTimestamp);
			_lastInput = inputTimestamp;
			_lastFrame = frame;
			return frame;
		}

		// Convert the absolute offset, not successively rounded deltas.
		// Int128 avoids overflow for Stopwatch's platform-dependent ticks.
		Int128 ticks = Int128.Max(0, (Int128)inputTimestamp - _inputOrigin);
		Int128 numerator = ticks * sampleRate;
		long offset = checked((long)((numerator + Stopwatch.Frequency - 1)
			/ Stopwatch.Frequency));
		long due = checked(_frameOrigin + offset);
		long earliest = Math.Max(currentFrame, _lastFrame);
		if (inputTimestamp > _lastInput && earliest == _lastFrame)
			earliest = checked(earliest + 1);
		if (due < earliest)
		{
			// A late worker delivery cannot be rendered retroactively.
			// Shift the remaining cohort rather than collapsing it.
			_frameOrigin = checked(_frameOrigin + earliest - due);
			due = earliest;
		}
		_lastInput = Math.Max(_lastInput, inputTimestamp);
		_lastFrame = due;
		return due;
	}
}
