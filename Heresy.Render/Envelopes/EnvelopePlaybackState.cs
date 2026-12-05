using System;
using System.Collections.Generic;

namespace Heresy.Render.Envelopes;

/// <summary>
/// Mutable per-voice envelope timeline. Enable/disable and note-off mutations
/// are chronological, while value queries may revisit historical frames. This
/// is required by pitch-trajectory integration of already-closed segments.
/// </summary>
public sealed class EnvelopePlaybackState
{
	private readonly record struct TimelineSegment(
		long AbsoluteStartFrame,
		long ActiveStartFrame,
		bool Enabled,
		long? NoteOffActiveFrame = null);

	private readonly IEnvelopeCurve _curve;
	private readonly int _sampleRate;
	private readonly long _startFrame;
	private readonly List<TimelineSegment> _segments = [];
	private long _latestAbsoluteFrame;
	private long _activeFrame;

	public EnvelopePlaybackState(
		IEnvelopeCurve curve,
		long startFrame,
		int sampleRate)
	{
		_curve = curve ?? throw new ArgumentNullException(nameof(curve));
		if (startFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(startFrame));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));

		_startFrame = startFrame;
		_latestAbsoluteFrame = startFrame;
		_sampleRate = sampleRate;
		_segments.Add(new TimelineSegment(startFrame, 0, true));
	}

	public bool Enabled => _segments[^1].Enabled;
	public bool HasSustainLoop => Enabled && _curve.HasSustainLoop;
	public bool IsZeroAfterCompletion => Enabled && _curve.IsZeroAfterCompletion;
	public long ActiveFrame => _activeFrame;
	public long? NoteOffActiveFrame => _segments[^1].NoteOffActiveFrame;

	public double GetValue(long absoluteFrame)
	{
		TimelineSegment segment = FindSegment(absoluteFrame);
		long activeFrame = GetActiveFrame(segment, absoluteFrame);
		Observe(absoluteFrame, activeFrame);
		long? noteOffActiveFrame = segment.NoteOffActiveFrame;

		double value = _curve.GetValue(
			activeFrame,
			_sampleRate,
			noteOffActiveFrame);
		if (double.IsNaN(value) || double.IsInfinity(value))
			throw new InvalidOperationException("Envelope returned a non-finite value.");
		return value;
	}

	public long? GetEndFrameExclusiveAfterNoteOff(
		long absoluteFrame)
	{
		if (absoluteFrame < _startFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		TimelineSegment segment = FindSegment(absoluteFrame);
		if (segment.NoteOffActiveFrame is not long noteOff)
			return null;

		long activeFrame =
			GetActiveFrame(segment, absoluteFrame);
		Observe(
			absoluteFrame,
			activeFrame);

		if (!segment.Enabled)
			return null;

		long? activeEnd =
			_curve.GetEndActiveFrameExclusiveAfterNoteOff(
				noteOff,
				_sampleRate);
		if (!activeEnd.HasValue)
			return null;

		long remaining =
			Math.Max(
				0,
				activeEnd.Value - activeFrame);
		return checked(
			absoluteFrame
				+ remaining);
	}

	/// <summary>Unclamped release completion on the current active-clock
	/// segment, including elapsed reconstruction beyond that boundary.
	/// Unlike ordinary retirement queries this is a pure projection and
	/// may precede the observation frame.</summary>
	internal long? ProjectReleaseCompletionFrame(long absoluteFrame)
	{
		TimelineSegment segment = FindSegment(absoluteFrame);
		if (segment.NoteOffActiveFrame is not long off)
			return null;
		long? heldEnd = _curve.GetEndActiveFrameExclusiveWithoutNoteOff(_sampleRate);
		// A non-sustaining curve which completed while held has no
		// release traversal left. Begin the secondary ramp at Off itself,
		// not one extra terminal-node sample later.
		long? end = heldEnd.HasValue && off >= heldEnd.Value
			? off : _curve.GetEndActiveFrameExclusiveAfterNoteOff(off, _sampleRate);
		if (!end.HasValue)
			return null;
		long active = GetActiveFrame(segment, absoluteFrame);
		if (!segment.Enabled && active < end.Value)
			return null;
		long origin = segment.Enabled ? absoluteFrame : segment.AbsoluteStartFrame;
		return checked(origin + (end.Value - active));
	}

	/// <summary>First absolute frame beyond the curve's natural or released
	/// endpoint, or null when sustaining, paused or unbounded. Read-only
	/// observation does not emit a lifecycle action.</summary>
	public long? GetCompletionFrameExclusive(long absoluteFrame)
	{
		if (absoluteFrame < _startFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		TimelineSegment segment = FindSegment(absoluteFrame);
		if (segment.NoteOffActiveFrame.HasValue)
			return GetEndFrameExclusiveAfterNoteOff(absoluteFrame);
		if (!segment.Enabled)
			return null;
		long? activeEnd = _curve.GetEndActiveFrameExclusiveWithoutNoteOff(_sampleRate);
		if (!activeEnd.HasValue)
			return null;
		long activeFrame = GetActiveFrame(absoluteFrame);
		Observe(absoluteFrame, activeFrame);
		return checked(absoluteFrame + Math.Max(0, activeEnd.Value - activeFrame));
	}

	public void SetEnabled(long absoluteFrame, bool enabled)
	{
		EnsureChronologicalMutation(absoluteFrame);
		long activeFrame = GetActiveFrame(absoluteFrame);
		Observe(absoluteFrame, activeFrame);

		if (Enabled == enabled)
			return;

		_segments.Add(
			new TimelineSegment(
				absoluteFrame,
				activeFrame,
				enabled,
				NoteOffActiveFrame));
	}

	public void NoteOff(long absoluteFrame)
		=> NoteOff(absoluteFrame, elapsedReleaseFrames: 0);

	/// <summary>
	/// Begin release from the held position at this boundary, consuming
	/// an already elapsed number of active release frames immediately.
	/// This is a reconstruction operation: the elapsed release may be
	/// older than this particular envelope's held age. No absolute frame
	/// or release origin is backdated, and historical queries preceding
	/// the boundary retain their original values. Subsequent pause/resume
	/// follows the existing active-clock rules. Like ordinary Note Off,
	/// this is a one-shot transition.
	/// </summary>
	public void NoteOff(long absoluteFrame, long elapsedReleaseFrames)
	{
		if (elapsedReleaseFrames < 0)
			throw new ArgumentOutOfRangeException(nameof(elapsedReleaseFrames));
		EnsureChronologicalMutation(absoluteFrame);
		long activeFrame = GetActiveFrame(absoluteFrame);
		if (NoteOffActiveFrame.HasValue)
		{
			Observe(absoluteFrame, activeFrame);
			return;
		}

		long releasedFrame = checked(activeFrame + elapsedReleaseFrames);
		_segments.Add(new TimelineSegment(absoluteFrame, releasedFrame, Enabled, activeFrame));
		Observe(absoluteFrame, releasedFrame);
	}

	/// <summary>Rearticulate at active frame zero, preserving the explicit
	/// pause state and every earlier held/released segment. Pitch integration
	/// can still query the old articulation after this boundary.</summary>
	internal void Restart(long absoluteFrame)
	{
		EnsureChronologicalMutation(absoluteFrame);
		_segments.Add(new TimelineSegment(absoluteFrame, 0, Enabled));
		Observe(absoluteFrame, 0);
	}

	private long GetActiveFrame(long absoluteFrame)
		=> GetActiveFrame(FindSegment(absoluteFrame), absoluteFrame);

	private TimelineSegment FindSegment(long absoluteFrame)
	{
		if (absoluteFrame < _startFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		int low = 0;
		int high = _segments.Count - 1;
		while (low < high)
		{
			int middle = low + (high - low + 1) / 2;
			if (_segments[middle].AbsoluteStartFrame <= absoluteFrame)
				low = middle;
			else
				high = middle - 1;
		}

		return _segments[low];
	}

	private static long GetActiveFrame(TimelineSegment segment, long absoluteFrame)
		=> segment.Enabled
			? checked(
				segment.ActiveStartFrame
					+ absoluteFrame
					- segment.AbsoluteStartFrame)
			: segment.ActiveStartFrame;

	private void Observe(long absoluteFrame, long activeFrame)
	{
		if (absoluteFrame < _latestAbsoluteFrame)
			return;

		_latestAbsoluteFrame = absoluteFrame;
		_activeFrame = activeFrame;
	}

	private void EnsureChronologicalMutation(long absoluteFrame)
	{
		if (absoluteFrame < _latestAbsoluteFrame)
		{
			throw new InvalidOperationException(
				"Envelope timeline mutations must be chronological.");
		}
	}
}
