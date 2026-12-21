using System;
using System.Numerics;

namespace Heresy.Render.Sounds;

/// <summary>Note Off intent. Indefinite releases sustain loops but never
/// cuts an unsustained descendant solely because an Off arrived.</summary>
public enum NoteOffDisposition { Definite, Indefinite }

/// <summary>
/// Mutable state for one invocation of a stateless sound renderer.
/// </summary>
public abstract class SoundState
{
	private readonly PitchTrajectory _pitchTrajectory = new();
	/// <summary>Deterministic voice noise seed. Production PlaybackVoice
	/// assigns a unique reproducible seed per note; direct render callers
	/// can choose a seed to obtain independent concurrent voices.</summary>
	public ulong NoiseSeed { get; private set; } = 0x4845524553590001UL;

	public virtual void SetNoiseSeed(ulong seed) => NoiseSeed = seed;
	private double _pitchMultiplier = 1.0;
	private double _playbackSpeedMultiplier = 1.0;
	private TimeSpan _playbackOffset;
	private Vector3 _position;
	private TimeSpan? _noteOffTime;
	private long _playbackOriginFrame;
	private long? _naturalEndFrameExclusive;

	public double PitchMultiplier
	{
		get => _pitchMultiplier;
		set => _pitchMultiplier = ValidatePositiveFinite(value, nameof(value));
	}

	public PitchTrajectory PitchTrajectory => _pitchTrajectory;

	// Direct, explicitly controlled previews only. The authored trajectory
	// remains independently seekable; this scalar must never rescale its
	// historical integral or a child's original bound Sample pitch.
	internal bool HasExternalPreviewPitch { get; private set; }
	internal double ExternalPreviewPitchFactor { get; private set; } = 1.0;

	internal void SetExternalPreviewPitch(double factor)
	{
		HasExternalPreviewPitch = true;
		ExternalPreviewPitchFactor = factor;
	}

	internal double GetEffectivePitchMultiplier(long frame)
		=> PitchTrajectory.GetMultiplier(frame) * ExternalPreviewPitchFactor;

	public double PlaybackSpeedMultiplier
	{
		get => _playbackSpeedMultiplier;
		set => _playbackSpeedMultiplier = ValidatePositiveFinite(value, nameof(value));
	}

	public TimeSpan PlaybackOffset
	{
		get => _playbackOffset;
		set
		{
			if (value < TimeSpan.Zero)
				throw new ArgumentOutOfRangeException(nameof(value));
			_playbackOffset = value;
			OnPlaybackOffsetChanged();
		}
	}

	// A legacy offset assignment supersedes a sound-specific seek anchor.
	protected virtual void OnPlaybackOffsetChanged() { }

	protected internal void ClearNaturalEndObservation()
		=> _naturalEndFrameExclusive = null;

	public Vector3 Position
	{
		get => _position;
		set
		{
			if (!float.IsFinite(value.X)
				|| !float.IsFinite(value.Y)
				|| !float.IsFinite(value.Z))
			{
				throw new ArgumentOutOfRangeException(nameof(value));
			}
			_position = value;
		}
	}

	public long PlaybackOriginFrame => _playbackOriginFrame;

	public long? NaturalEndFrameExclusive => _naturalEndFrameExclusive;

	internal virtual void RestartPlaybackAt(long frame)
	{
		if (frame < 0)
			throw new ArgumentOutOfRangeException(nameof(frame));

		_playbackOriginFrame = frame;
		_naturalEndFrameExclusive = null;
	}

	internal void MarkNaturalEndReached(long frameExclusive)
	{
		if (frameExclusive < 0)
			throw new ArgumentOutOfRangeException(nameof(frameExclusive));

		if (!_naturalEndFrameExclusive.HasValue
			|| frameExclusive < _naturalEndFrameExclusive.Value)
		{
			_naturalEndFrameExclusive = frameExclusive;
		}
	}

	// Test the nullable presence flag without materializing the entire
	// 16-byte TimeSpan? through the NoteOffTime getter on hot render paths.
	// This remains derived from the existing field: no duplicated state.
	internal bool HasNoteOffTime => _noteOffTime.HasValue;

	/// <summary>Already consumed release frames at NoteOffTime, independent of source age.</summary>
	internal long ElapsedReleaseFrames { get; set; }

	public NoteOffDisposition NoteOffDisposition { get; set; } =
		NoteOffDisposition.Definite;

	public TimeSpan? NoteOffTime
	{
		get => _noteOffTime;
		set
		{
			if (value < TimeSpan.Zero)
				throw new ArgumentOutOfRangeException(nameof(value));
			_noteOffTime = value;
			if (!value.HasValue) ElapsedReleaseFrames = 0;
		}
	}

	private static double ValidatePositiveFinite(double value, string paramName)
	{
		if (!(value > 0.0) || double.IsNaN(value) || double.IsInfinity(value))
			throw new ArgumentOutOfRangeException(paramName);
		return value;
	}
}
