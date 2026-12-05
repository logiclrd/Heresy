using System;

namespace Heresy.Render.Sounds;

/// <summary>
/// Executable sound definition. Mutable invocation state lives in SoundState;
/// configuration which must remain fixed for an already-started note is
/// captured by SnapshotNoteConfiguration.
/// </summary>
public interface ISound
{
	NoteConfigurationSnapshot SnapshotNoteConfiguration();

	SoundState CreateState();

	/// <summary>Whether this bound, selected sound has any active sustain
	/// loop in its reachable sound subtree. Pure query, no PCM allocation.</summary>
	bool HasSustainRelease(SoundState state) => false;

	/// <summary>
	/// Binds one requested note to an executable sound/state/configuration.
	/// Ordinary sounds use the default implementation. Recursive sounds such as
	/// instruments may override this to select and bind a child sound before the
	/// PlaybackVoice is created. Returning null represents a silent note.
	/// </summary>
	SoundInvocation? CreateInvocation(
		double pitchMultiplier,
		double playbackSpeedMultiplier)
	{
		SoundState state = CreateState();
		state.PitchMultiplier = pitchMultiplier;
		state.PlaybackSpeedMultiplier = playbackSpeedMultiplier;

		NoteConfigurationSnapshot configuration =
			SnapshotNoteConfiguration()
			?? throw new InvalidOperationException(
				$"{GetType().Name}.{nameof(SnapshotNoteConfiguration)} returned null.");

		return new SoundInvocation(this, state, configuration);
	}

	/// <summary>
	/// Returns the first output frame which is outside the sound, relative to
	/// invocation frame zero. Null means the sound has no deterministic finite
	/// end under the supplied state.
	/// </summary>
	long? GetEndFrameExclusive(RenderContext context, SoundState state);

	/// <summary>
	/// Accumulates interleaved float PCM into destination. startFrame is
	/// invocation-relative and destination must contain exactly
	/// frameCount * output-channel-count samples.
	/// </summary>
	void Render(
		RenderContext context,
		SoundState state,
		long startFrame,
		int frameCount,
		Span<float> destination);
}

/// <summary>
/// A recursively generated sound whose finite end is discovered only as
/// its private timeline renders. Parent end-of-input must not forcibly cut
/// it merely because its end frame is not known yet.
/// </summary>
public interface IStreamingFiniteSound : ISound { }

/// <summary>A PCM producer with no intrinsic Note Off transition. Its
/// consumer may still apply its own release envelope or amplitude fade.</summary>
public interface INoteOffPassiveSound : ISound { }

/// <summary>Private recursive sound receiving a parent's reconstructed
/// lifecycle at an exact source boundary. Not an authored script API.</summary>
public interface IInheritedLifecycleSound : ISound
{
	/// <summary>At a control boundary only, project a stopped child's
	/// known audio end (including descendants), in invocation coordinates.
	/// Unknown DSP tails must remain unknown.</summary>
	long? GetKnownStoppedEndFrameExclusive();
	void InheritRelease(long invocationFrame, long elapsedReleaseFrames, bool includeTargetEvents);
	void InheritFade(long invocationFrame, long elapsedFadeFrames, bool newNoteDisplacement, bool includeTargetEvents);
}
