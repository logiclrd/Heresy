using System;

using Heresy.Core.Samples;

namespace Heresy.UserInterface.SampleEditing;

public enum SampleLoopBoundary
{
	Start,
	End,
}

public static class SampleLoopWaveformEditing
{
	public static SampleLoop MoveBoundary(
		SampleLoop loop,
		SampleLoopBoundary boundary,
		long requestedFrame,
		long frameCount)
	{
		ArgumentNullException.ThrowIfNull(loop);
		if (frameCount <= 0)
		{
			throw new InvalidOperationException(
				"An active sample loop requires decoded PCM frames.");
		}
		if (loop.Mode == SampleLoopMode.None)
		{
			throw new InvalidOperationException(
				"An inactive sample loop has no editable waveform handles.");
		}

		long normalizedStart =
			Math.Clamp(
				loop.StartFrame,
				0,
				frameCount - 1);
		long normalizedEnd =
			Math.Clamp(
				loop.EndFrameExclusive,
				normalizedStart + 1,
				frameCount);

		return boundary switch
		{
			SampleLoopBoundary.Start =>
				new SampleLoop(
					loop.Mode,
					Math.Clamp(
						requestedFrame,
						0,
						normalizedEnd - 1),
					normalizedEnd),
			SampleLoopBoundary.End =>
				new SampleLoop(
					loop.Mode,
					normalizedStart,
					Math.Clamp(
						requestedFrame,
						normalizedStart + 1,
						frameCount)),
			_ =>
				throw new ArgumentOutOfRangeException(
					nameof(boundary)),
		};
	}

	/// <summary>Drag from the original interval for the entire gesture. The
	/// opposite endpoint remains fixed, and the moving endpoint changes
	/// role when it crosses that anchor. At equality retain one PCM frame.</summary>
	public static SampleLoop DragBoundary(SampleLoop original,
		SampleLoopBoundary boundary, long requestedFrame, long frameCount,
		out SampleLoopBoundary movingBoundary)
	{
		ArgumentNullException.ThrowIfNull(original);
		if (frameCount <= 0 || original.Mode == SampleLoopMode.None)
			throw new InvalidOperationException("An active sample loop requires decoded PCM frames.");
		long start = Math.Clamp(original.StartFrame, 0, frameCount - 1);
		long end = Math.Clamp(original.EndFrameExclusive, start + 1, frameCount);
		long anchor = boundary switch
		{
			SampleLoopBoundary.Start => end,
			SampleLoopBoundary.End => start,
			_ => throw new ArgumentOutOfRangeException(nameof(boundary)),
		};
		long moving = Math.Clamp(requestedFrame, 0, frameCount);
		movingBoundary = moving < anchor ? SampleLoopBoundary.Start
			: moving > anchor ? SampleLoopBoundary.End : boundary;
		// Prefer the original side at exact equality. At an asset edge,
		// only the inward-facing one-frame interval is representable.
		if (moving == anchor)
		{
			if (anchor == 0) movingBoundary = SampleLoopBoundary.End;
			else if (anchor == frameCount) movingBoundary = SampleLoopBoundary.Start;
			moving = movingBoundary == SampleLoopBoundary.Start ? anchor - 1 : anchor + 1;
		}
		return new SampleLoop(original.Mode, Math.Min(anchor, moving), Math.Max(anchor, moving));
	}

	/// <summary>Select a fresh loop interval from two arbitrary waveform
	/// positions. Reversed drags are symmetric and even a tiny nonzero drag
	/// selects at least one decoded PCM frame.</summary>
	public static SampleLoop SelectRange(
		SampleLoop loop, long anchorFrame, long pointerFrame, long frameCount)
	{
		ArgumentNullException.ThrowIfNull(loop);
		if (frameCount <= 0)
			throw new InvalidOperationException(
				"An active sample loop requires decoded PCM frames.");
		long start = Math.Clamp(Math.Min(anchorFrame, pointerFrame),
			0, frameCount - 1);
		long end = Math.Clamp(Math.Max(anchorFrame, pointerFrame),
			start + 1, frameCount);
		return new SampleLoop(
			loop.Mode == SampleLoopMode.None ? SampleLoopMode.Forward : loop.Mode,
			start, end);
	}

	public static bool TryHitBoundary(
		SampleLoop loop,
		long frameCount,
		double width,
		double x,
		double tolerance,
		out SampleLoopBoundary boundary)
	{
		ArgumentNullException.ThrowIfNull(loop);
		if (frameCount < 0)
			throw new ArgumentOutOfRangeException(nameof(frameCount));
		if (!(width > 0.0)
			|| !double.IsFinite(width))
		{
			throw new ArgumentOutOfRangeException(nameof(width));
		}
		if (tolerance < 0.0
			|| !double.IsFinite(tolerance))
		{
			throw new ArgumentOutOfRangeException(nameof(tolerance));
		}

		boundary = default;
		if (loop.Mode == SampleLoopMode.None
			|| frameCount == 0)
		{
			return false;
		}

		long start =
			Math.Clamp(
				loop.StartFrame,
				0,
				frameCount - 1);
		long end =
			Math.Clamp(
				loop.EndFrameExclusive,
				start + 1,
				frameCount);

		double startX =
			FrameToX(
				start,
				width,
				frameCount);
		double endX =
			FrameToX(
				end,
				width,
				frameCount);
		double startDistance =
			Math.Abs(x - startX);
		double endDistance =
			Math.Abs(x - endX);

		if (startDistance > tolerance
			&& endDistance > tolerance)
		{
			return false;
		}

		boundary =
			startDistance <= endDistance
				? SampleLoopBoundary.Start
				: SampleLoopBoundary.End;
		return true;
	}

	public static double FrameToX(
		long frame,
		double width,
		long frameCount)
	{
		if (!(width >= 0.0)
			|| !double.IsFinite(width))
		{
			throw new ArgumentOutOfRangeException(nameof(width));
		}

		long clamped =
			Math.Clamp(
				frame,
				0,
				frameCount);
		return SampleWaveformEnvelope.FrameToFraction(
				clamped,
				frameCount)
			* width;
	}

	public static long XToFrame(
		double x,
		double width,
		long frameCount)
	{
		if (!(width > 0.0)
			|| !double.IsFinite(width))
		{
			throw new ArgumentOutOfRangeException(nameof(width));
		}
		if (frameCount < 0)
			throw new ArgumentOutOfRangeException(nameof(frameCount));
		if (!double.IsFinite(x))
			throw new ArgumentOutOfRangeException(nameof(x));

		double fraction =
			Math.Clamp(
				x / width,
				0.0,
				1.0);
		return SampleWaveformEnvelope.FractionToFrame(
			fraction,
			frameCount);
	}
}
