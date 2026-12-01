using System;

using Heresy.Render.Sounds;

namespace Heresy.Render.Samples;

public sealed class SampleSoundState : SoundState
{
	private long _sourceFrameOffset;

	// Latest unwrapped source target, relative note frame, and integrated
	// pitch position at the resolved seek deadline. No replay history.
	internal readonly record struct PlayheadAnchor(double Target, long Frame, double PitchPosition);
	internal PlayheadAnchor? SeekAnchor { get; set; }

	// A retrigger resets the source, not the note's pitch trajectory. Capture
	// its integrated position once at that boundary, rather than repeatedly
	// integrating an earlier (potentially nonconstant) curve while rendering.
	internal double PlaybackOriginPitchPosition { get; private set; }

	internal override void RestartPlaybackAt(long frame)
	{
		base.RestartPlaybackAt(frame);
		PlaybackOriginPitchPosition = PitchTrajectory.GetPosition(frame);
		SeekAnchor = null;
	}

	protected override void OnPlaybackOffsetChanged() => SeekAnchor = null;

	public long SourceFrameOffset
	{
		get => _sourceFrameOffset;
		internal set
		{
			if (value < 0)
				throw new ArgumentOutOfRangeException(nameof(value));
			_sourceFrameOffset = value;
			SeekAnchor = null;
		}
	}
}
