using System;
using System.Numerics;

using Heresy.Core.Samples;
using Heresy.Core.Objects;
using Heresy.Render.Configuration;
using Heresy.Render.Sounds;
using Heresy.Render.Spatial;
using Heresy.Render.Timing;

namespace Heresy.Render.Samples;

/// <summary>
/// Executable renderer for a SampleDefinition and its decoded PCM.
/// </summary>
public sealed class SampleSound : ISound, ISourceFrameSeekableSound, IPlaybackSeekableSound
{
	private readonly SamplePcmData? _pcmIdentity;
	public ObjectId SourceId { get; }
	private readonly ISampleData _data;
	private readonly long _regionStart, _regionLength;
	private readonly SampleLoop _loop;
	private readonly Vector3[] _sourceChannelPositions;

	public SampleSound(
		SampleDefinition definition,
		ISampleData data,
		NewNotePolicy? newNotePolicy = null)
	{
		ArgumentNullException.ThrowIfNull(definition);
		SourceId = definition.Id;
		_pcmIdentity = definition.PcmData;
		_data = data ?? throw new ArgumentNullException(nameof(data));

		if (_data.SampleRate <= 0)
			throw new ArgumentException("Sample data has an invalid sample rate.", nameof(data));
		if (_data.ChannelCount <= 0)
			throw new ArgumentException("Sample data has an invalid channel count.", nameof(data));
		if (_data.FrameCount < 0)
			throw new ArgumentException("Sample data has an invalid frame count.", nameof(data));

		ValidateLoop(definition.Loop, _data.FrameCount);
		var region = definition.Region.Resolve(_data.FrameCount);
		_regionStart = region.StartFrame;
		_regionLength = region.EndFrameExclusive - region.StartFrame;
		_loop = definition.Region.EffectiveLoop(definition.Loop, _data.FrameCount);
		_sourceChannelPositions = ResolveSourceChannelPositions(
			definition,
			_data.ChannelCount);

		NewNotePolicy = newNotePolicy ?? Heresy.Render.Sounds.NewNotePolicy.Cut;
	}

	/// <summary>
	/// Current configuration used for notes started after this value changes.
	/// Already-playing voices retain the value captured at note start.
	/// </summary>
	public NewNotePolicy NewNotePolicy { get; set; }

	/// <summary>Two separately compiled frozen-song Synth revisions
	/// may resolve distinct SampleSound wrappers over the SAME immutable
	/// decoded PCM. This comparison admits no changed PCM, loop layout,
	/// channel placement or sample rate into the O(1) playhead migration.
	/// Direct test renderers which deliberately reuse one Sound instance
	/// remain equivalent without requiring persisted PCM metadata.</summary>
	internal bool CanSharePreparedOnsetTimelineWith(SampleSound next)
	{
		if (ReferenceEquals(this, next))
			return true;
		return next is not null
			&& _pcmIdentity is not null
			&& _data is IImmutableSamplePcmIdentity oldData
			&& next._data is IImmutableSamplePcmIdentity nextData
			&& ReferenceEquals(_pcmIdentity, next._pcmIdentity)
			&& ReferenceEquals(oldData.ImmutablePcm, _pcmIdentity)
			&& ReferenceEquals(nextData.ImmutablePcm, _pcmIdentity)
			&& HasSamePlaybackTimeline(next);
	}

	/// <summary>Explicit editor-only PCM replacement can change audio values
	/// but never the playback coordinate system. Identical geometry means the
	/// existing unwrapped pitch/seek state also preserves the PingPong leg.</summary>
	internal bool HasSamePlaybackTimeline(SampleSound next)
	{
		if (SourceId != next.SourceId
			|| _regionStart != next._regionStart || _regionLength != next._regionLength
			|| _loop != next._loop
			|| _data.SampleRate != next._data.SampleRate
			|| _data.ChannelCount != next._data.ChannelCount
			|| _data.FrameCount != next._data.FrameCount
			|| _sourceChannelPositions.Length != next._sourceChannelPositions.Length)
			return false;
		for (int i = 0; i < _sourceChannelPositions.Length; i++)
			if (_sourceChannelPositions[i] != next._sourceChannelPositions[i])
				return false;
		return true;
	}

	/// <summary>Adopt new geometry only for the same immutable PCM. The
	/// caller owns the voice and swaps its renderer on this event boundary.
	/// Return false for incompatible or already exhausted invocations.</summary>
	internal bool TryReanchorForRegionEdit(SampleSound next, RenderContext context,
		SampleSoundState state, long frame, out bool restarted)
	{
		restarted = false;
		if (SourceId != next.SourceId
			|| (!ReferenceEquals(_data, next._data)
				&& (_data is not IImmutableSamplePcmIdentity a
					|| next._data is not IImmutableSamplePcmIdentity b
					|| !ReferenceEquals(a.ImmutablePcm, b.ImmutablePcm)))
			|| _data.SampleRate != next._data.SampleRate
			|| _data.ChannelCount != next._data.ChannelCount
			|| _data.FrameCount != next._data.FrameCount
			|| _sourceChannelPositions.Length != next._sourceChannelPositions.Length)
			return false;
		for (int i = 0; i < _sourceChannelPositions.Length; i++)
			if (_sourceChannelPositions[i] != next._sourceChannelPositions[i]) return false;
		if (state.HasNoteOffTime || state.NaturalEndFrameExclusive is long observed && observed <= frame
			|| GetEndFrameExclusive(context, state) is long end && end <= frame)
			return false;
		if (_regionStart == next._regionStart && _regionLength == next._regionLength && _loop == next._loop)
			return true;

		double pitch = state.GetPlaybackPitchPosition(frame);
		double step = GetSourceFramesPerOutputFrame(context, state);
		double unwrapped = state.SeekAnchor is { } anchor
			? anchor.Target + (pitch - anchor.PitchPosition) * step
			: state.SourceFrameOffset + state.PlaybackOffset.TotalSeconds * _data.SampleRate
				+ (pitch - state.PlaybackOriginPitchPosition) * step;
		if (!IsSourcePositionActive(unwrapped)) return false;

		// PingPong reflects at the last actual sample, not the exclusive
		// boundary. The fractional interpolation on the first return leg
		// already has the reflected value even before the exclusive end.
		double actual = MapPosition(unwrapped);
		bool backward = false;
		if (_loop.Mode == SampleLoopMode.Forward && _loop.EndFrameExclusive - _loop.StartFrame == 1
			&& unwrapped >= _loop.StartFrame) actual = _loop.StartFrame;
		if (_loop.Mode == SampleLoopMode.PingPong && unwrapped >= _loop.StartFrame)
		{
			double distance = _loop.EndFrameExclusive - _loop.StartFrame - 1;
			if (distance == 0) actual = _loop.StartFrame;
			else
			{
				double phase = PositiveModulo(unwrapped - _loop.StartFrame, 2 * distance);
				backward = phase >= distance;
				actual = _loop.StartFrame + (backward ? 2 * distance - phase : phase);
			}
		}
		double target = _regionStart + actual - next._regionStart;
		if (target < 0 || target >= next._regionLength
			|| (next._loop.Mode != SampleLoopMode.None && target >= next._loop.EndFrameExclusive))
		{
			// No post-loop escape in Heresy's model. Restart the source
			// without resetting pitch trajectory, note age or downstream DSP.
			target = 0;
			restarted = true;
		}
		else if (next._loop.Mode == SampleLoopMode.PingPong && target >= next._loop.StartFrame)
		{
			double distance = next._loop.EndFrameExclusive - next._loop.StartFrame - 1;
			// A forward loop's fractional wrap interval may not exist in
			// a PingPong loop. Use the nearest reachable turn in that case.
			double offset = Math.Min(target - next._loop.StartFrame, distance);
			target = next._loop.StartFrame + (backward ? 2 * distance - offset : offset);
		}
		// Pre-loop, Forward and None naturally advance in the forward direction.
		state.PlaybackOffset = TimeSpan.Zero;
		state.SourceFrameOffset = 0;
		state.SeekAnchor = new SampleSoundState.PlayheadAnchor(target, frame, pitch);
		return true;
	}

	/// <summary>Original PCM channels before graph-domain mono averaging.</summary>
	public int SourceChannelCount => _data.ChannelCount;

	public SourceFrameSeekCost SeekCost
		=> SourceFrameSeekCost.Direct;

	public NoteConfigurationSnapshot SnapshotNoteConfiguration()
		=> new(NewNotePolicy);

	public SoundState CreateState()
		=> new SampleSoundState();

	public void SetSourceFrameOffset(
		SoundState state,
		long sourceFrameOffset)
	{
		ArgumentNullException.ThrowIfNull(state);
		if (state is not SampleSoundState sampleState)
		{
			throw new ArgumentException(
				$"State must be {nameof(SampleSoundState)}.",
				nameof(state));
		}

		sampleState.SourceFrameOffset = sourceFrameOffset;
	}

	public void SeekTime(RenderContext context, SoundState state, long invocationFrame,
		TimeSpan time, bool relative)
	{
		if (!relative && time < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(time));
		SampleSoundState sample = ValidateState(context, state);
		if (relative && time == TimeSpan.Zero) return;
		double rate = _data.SampleRate * sample.PitchMultiplier
			* sample.PlaybackSpeedMultiplier * sample.GetEffectivePitchMultiplier(invocationFrame);
		double frames = time == TimeSpan.Zero ? 0 : time.TotalSeconds * rate;
		SeekCore(context, sample, invocationFrame, frames, relative);
	}

	public void SeekFrame(RenderContext context, SoundState state, long invocationFrame,
		long frame, bool relative)
	{
		if (!relative && frame < 0)
			throw new ArgumentOutOfRangeException(nameof(frame));
		SampleSoundState sample = ValidateState(context, state);
		if (relative && frame == 0) return;
		SeekCore(context, sample, invocationFrame, frame, relative);
	}

	private void SeekCore(RenderContext context, SampleSoundState state,
		long invocationFrame, double targetOrDelta, bool relative)
	{
		if (invocationFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(invocationFrame));
		double pitch = state.GetPlaybackPitchPosition(invocationFrame);
		double step = GetSourceFramesPerOutputFrame(context, state);
		double current = state.SeekAnchor is { } anchor
			? anchor.Target + (pitch - anchor.PitchPosition) * step
			: state.SourceFrameOffset + state.PlaybackOffset.TotalSeconds * _data.SampleRate
				+ (pitch - state.PlaybackOriginPitchPosition) * step;
		double target = relative ? current + targetOrDelta : targetOrDelta;
		// Keep the coordinate finite and nonnegative, including a delta
		// which exceeds the representable native-frame range.
		if (double.IsNaN(target)) return;
		target = Math.Clamp(target, 0.0, (double)long.MaxValue);
		state.PlaybackOffset = TimeSpan.Zero;
		state.SourceFrameOffset = 0;
		state.SeekAnchor = new SampleSoundState.PlayheadAnchor(target, invocationFrame, pitch);
		state.ClearNaturalEndObservation();
	}

	public long? GetEndFrameExclusive(RenderContext context, SoundState state)
	{
		SampleSoundState sampleState = ValidateState(context, state);

		long? noteOffEnd = sampleState.NoteOffTime.HasValue
			&& sampleState.NoteOffDisposition == NoteOffDisposition.Definite
			? FrameTime.Ceiling(
				sampleState.NoteOffTime.Value,
				context.Configuration.SampleRate)
			: null;

		if (_loop.Mode != SampleLoopMode.None)
			return noteOffEnd;

		double sourceOffsetFrames =
			sampleState.SourceFrameOffset
			+ sampleState.PlaybackOffset.TotalSeconds * _data.SampleRate;
		var anchor = sampleState.SeekAnchor;
		double remainingSourceFrames = _regionLength - (anchor?.Target ?? sourceOffsetFrames);

		if (!(remainingSourceFrames > 0.0))
		{
			long end = anchor?.Frame ?? sampleState.PlaybackOriginFrame;
			return noteOffEnd.HasValue ? Math.Min(end, noteOffEnd.Value) : end;
		}

		// A live rate target can change at any subsequent PCM boundary.
		// Don't project using the unbent authored trajectory. Render marks
		// exact EOF, including when reached at the end of a block.
		if (sampleState.HasExternalPreviewPitch)
		{
			if (sampleState.NaturalEndFrameExclusive is long observed)
				return noteOffEnd.HasValue ? Math.Min(observed, noteOffEnd.Value) : observed;
			return noteOffEnd;
		}
		if (!sampleState.PitchTrajectory.CanProjectEndEfficiently)
			return noteOffEnd;

		double baseStep = GetSourceFramesPerOutputFrame(context, sampleState);
		double requiredPitchPosition = (anchor?.PitchPosition ?? sampleState.PlaybackOriginPitchPosition)
			+ remainingSourceFrames / baseStep;
		long naturalEnd = double.IsFinite(requiredPitchPosition)
			? sampleState.PitchTrajectory.FindFrameAtOrAfterPosition(requiredPitchPosition)
			: long.MaxValue;
		naturalEnd = Math.Max(anchor?.Frame ?? sampleState.PlaybackOriginFrame, naturalEnd);

		return noteOffEnd.HasValue
			? Math.Min(naturalEnd, noteOffEnd.Value)
			: naturalEnd;
	}

	public void Render(
		RenderContext context,
		SoundState state,
		long startFrame,
		int frameCount,
		Span<float> destination)
	{
		SampleSoundState sampleState = ValidateState(context, state);

		if (startFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(startFrame));
		if (frameCount < 0)
			throw new ArgumentOutOfRangeException(nameof(frameCount));

		int outputChannelCount = context.Configuration.OutputChannelCount;
		int requiredSamples = checked(frameCount * outputChannelCount);
		if (destination.Length != requiredSamples)
		{
			throw new ArgumentException(
				"Destination length must exactly match frame count and output channel count.",
				nameof(destination));
		}

		if (frameCount == 0)
			return;

		if (_regionLength == 0)
		{
			if (_loop.Mode == SampleLoopMode.None)
				sampleState.MarkNaturalEndReached(
					sampleState.PlaybackOriginFrame);
			return;
		}

		long? endFrame = GetEndFrameExclusive(context, sampleState);
		if (endFrame.HasValue && startFrame >= endFrame.Value)
			return;

		int activeFrames = endFrame.HasValue
			? (int)Math.Min(frameCount, endFrame.Value - startFrame)
			: frameCount;

		double step = GetSourceFramesPerOutputFrame(context, sampleState);
		double sourceOffsetFrames =
			sampleState.SourceFrameOffset
			+ sampleState.PlaybackOffset.TotalSeconds * _data.SampleRate;

		var seekAnchor = sampleState.SeekAnchor;
		double sourceAnchor = seekAnchor?.Target ?? sourceOffsetFrames;
		double pitchAnchor = seekAnchor?.PitchPosition ?? sampleState.PlaybackOriginPitchPosition;

		int gainCount = checked(_data.ChannelCount * outputChannelCount);
		Span<float> gains = gainCount <= 128
			? stackalloc float[gainCount]
			: new float[gainCount];
		BuildSpatialGains(context.Configuration, sampleState.Position, gains);

		double pitchPosition =
			sampleState.GetPlaybackPitchPosition(startFrame);
		int advancedFrames = 0;

		for (int outputFrame = 0; outputFrame < activeFrames; outputFrame++)
		{
			long invocationFrame = startFrame + outputFrame;
			double sourcePosition =
				sourceAnchor + (pitchPosition - pitchAnchor) * step;

			if (!IsSourcePositionActive(sourcePosition))
			{
				if (_loop.Mode == SampleLoopMode.None
					&& sourcePosition >= _regionLength)
				{
					sampleState.MarkNaturalEndReached(invocationFrame);
					break;
				}

				pitchPosition +=
					sampleState.GetEffectivePitchMultiplier(invocationFrame);
				advancedFrames++;
				continue;
			}

			int destinationBase = outputFrame * outputChannelCount;

			for (int sourceChannel = 0; sourceChannel < _data.ChannelCount; sourceChannel++)
			{
				float sourceValue = ReadInterpolated(sourcePosition, sourceChannel);
				int gainBase = sourceChannel * outputChannelCount;

				for (int outputChannel = 0; outputChannel < outputChannelCount; outputChannel++)
				{
					destination[destinationBase + outputChannel] +=
						sourceValue * gains[gainBase + outputChannel];
				}
			}

			pitchPosition +=
				sampleState.GetEffectivePitchMultiplier(invocationFrame);
			advancedFrames++;
		}

		if (sampleState.HasExternalPreviewPitch)
		{
			long nextFrame = checked(startFrame + advancedFrames);
			sampleState.CommitPreviewPitchPosition(nextFrame, pitchPosition);
			if (_loop.Mode == SampleLoopMode.None
				&& sourceAnchor + (pitchPosition - pitchAnchor) * step >= _regionLength)
				sampleState.MarkNaturalEndReached(nextFrame);
		}
	}


	private SampleSoundState ValidateState(RenderContext context, SoundState state)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(state);

		if (state is not SampleSoundState sampleState)
		{
			throw new ArgumentException(
				$"State must be {nameof(SampleSoundState)}.",
				nameof(state));
		}

		return sampleState;
	}

	private double GetSourceFramesPerOutputFrame(
		RenderContext context,
		SampleSoundState state)
		=> (double)_data.SampleRate
			/ context.Configuration.SampleRate
			* state.PitchMultiplier
			* state.PlaybackSpeedMultiplier;

	private void BuildSpatialGains(
		RenderConfiguration configuration,
		Vector3 invocationPosition,
		Span<float> gains)
	{
		int outputChannelCount = configuration.OutputChannelCount;

		for (int sourceChannel = 0; sourceChannel < _data.ChannelCount; sourceChannel++)
		{
			Vector3 sourcePosition =
				invocationPosition + _sourceChannelPositions[sourceChannel];

			for (int outputChannel = 0; outputChannel < outputChannelCount; outputChannel++)
			{
				gains[sourceChannel * outputChannelCount + outputChannel] =
					(float)Spatializer.CalculateGain(
						sourcePosition,
						configuration.OutputChannels[outputChannel]);
			}
		}
	}

	private bool IsSourcePositionActive(double sourcePosition)
	{
		if (!(sourcePosition >= 0.0))
			return false;

		if (_loop.Mode != SampleLoopMode.None)
			return _regionLength != 0;

		return sourcePosition < _regionLength;
	}

	private float ReadInterpolated(double sourcePosition, int channel)
	{
		double mapped = MapPosition(sourcePosition);
		long frame0 = (long)Math.Floor(mapped);
		double fraction = mapped - frame0;

		float sample0 = ReadFrame(frame0, channel);
		if (fraction == 0.0)
			return sample0;

		float sample1 = ReadFrame(frame0 + 1, channel);
		return sample0 + (sample1 - sample0) * (float)fraction;
	}

	private double MapPosition(double sourcePosition)
	{
		SampleLoop loop = _loop;

		if (loop.Mode == SampleLoopMode.None || sourcePosition < loop.EndFrameExclusive)
			return sourcePosition;

		long loopLength = loop.EndFrameExclusive - loop.StartFrame;

		if (loop.Mode == SampleLoopMode.Forward)
		{
			if (loopLength == 1)
				return loop.StartFrame;

			return loop.StartFrame + PositiveModulo(
				sourcePosition - loop.StartFrame,
				loopLength);
		}

		if (loopLength == 1)
			return loop.StartFrame;

		double endpointDistance = loopLength - 1.0;
		double period = endpointDistance * 2.0;
		double phase = PositiveModulo(
			sourcePosition - loop.StartFrame,
			period);

		return phase <= endpointDistance
			? loop.StartFrame + phase
			: loop.StartFrame + (period - phase);
	}

	private float ReadFrame(long frame, int channel)
	{
		SampleLoop loop = _loop;

		if (loop.Mode == SampleLoopMode.None)
		{
			if (frame < 0)
				return 0.0f;
			if (frame >= _regionLength)
				return _regionLength == 0
					? 0.0f
					: _data.GetSample(_regionStart + _regionLength - 1, channel);
			return _data.GetSample(_regionStart + frame, channel);
		}

		if (frame < loop.EndFrameExclusive)
			return _data.GetSample(_regionStart + frame, channel);

		double mapped = MapPosition(frame);
		long mappedFrame = (long)Math.Round(mapped);

		if (mappedFrame < 0 || mappedFrame >= _regionLength)
			return 0.0f;

		return _data.GetSample(_regionStart + mappedFrame, channel);
	}

	private static double PositiveModulo(double value, double modulus)
	{
		double result = value % modulus;
		return result < 0.0 ? result + modulus : result;
	}

	private static void ValidateLoop(SampleLoop loop, long frameCount)
	{
		if (loop.Mode == SampleLoopMode.None)
			return;

		if (loop.StartFrame >= frameCount)
			throw new ArgumentException("Sample loop starts beyond the decoded sample data.");
		if (loop.EndFrameExclusive > frameCount)
			throw new ArgumentException("Sample loop ends beyond the decoded sample data.");
	}

	private static Vector3[] ResolveSourceChannelPositions(
		SampleDefinition definition,
		int channelCount)
	{
		if (definition.SourceChannelPositions.Count != 0
			&& definition.SourceChannelPositions.Count != channelCount)
		{
			throw new ArgumentException(
				"Source channel position count must match decoded sample channel count.",
				nameof(definition));
		}

		Vector3[] result = new Vector3[channelCount];

		if (definition.SourceChannelPositions.Count != 0)
		{
			for (int i = 0; i < channelCount; i++)
				result[i] = definition.SourceChannelPositions[i];
			return result;
		}

		if (channelCount == 2)
		{
			result[0] = new Vector3(-1.0f, 0.0f, 0.0f);
			result[1] = new Vector3(+1.0f, 0.0f, 0.0f);
		}

		return result;
	}
}
