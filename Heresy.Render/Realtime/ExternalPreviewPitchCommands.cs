using System;
using System.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Render.Realtime;

/// <summary>One caller-created identity per articulation, independent of the
/// numeric virtual channel. A token can start at most one voice, even across
/// sessions. Neither the transport nor renderer retains retired tokens.</summary>
public sealed class PreviewPitchControl
{
	private int _claimed;
	internal bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;
}

/// <summary>Absolute prospective pitch factor, independent of the note pitch
/// and all authored modulation. Send as a single live Virtual-target command,
/// or supply it atomically in a direct preview start. Valid factors span
/// -8 to +8 octaves inclusive; no MIDI-specific units or serialized state.</summary>
public sealed record SetExternalPreviewPitchCommand : NoteCommand
{
	public const double MinimumFactor = 1.0 / 256.0;
	public const double MaximumFactor = 256.0;

	public SetExternalPreviewPitchCommand(PreviewPitchControl control, double factor)
	{
		Control = control ?? throw new ArgumentNullException(nameof(control));
		if (!(factor >= MinimumFactor && factor <= MaximumFactor))
			throw new ArgumentOutOfRangeException(nameof(factor));
		Factor = factor;
	}

	public PreviewPitchControl Control { get; }
	public double Factor { get; }
}

/// <summary>Direct resolver-backed Sample or FM Synth preview start. Unlike
/// a scheduled StartNote, this live-only command cannot start an Instrument,
/// mixdown or recursively staged Pattern/Sequence. Keep the same control
/// token for subsequent retunes, and allocate a fresh one for every restart.</summary>
public sealed record StartDirectPreviewCommand : NoteCommand
{
	public StartDirectPreviewCommand(ObjectId sourceId, double pitchMultiplier,
		SetExternalPreviewPitchCommand initialPitch, double playbackSpeedMultiplier = 1.0,
		double initialVolume = 1.0)
	{
		ArgumentNullException.ThrowIfNull(initialPitch);
		if (!(pitchMultiplier > 0) || !double.IsFinite(pitchMultiplier))
			throw new ArgumentOutOfRangeException(nameof(pitchMultiplier));
		if (!(playbackSpeedMultiplier > 0) || !double.IsFinite(playbackSpeedMultiplier))
			throw new ArgumentOutOfRangeException(nameof(playbackSpeedMultiplier));
		if (!(initialVolume >= 0 && initialVolume <= 1))
			throw new ArgumentOutOfRangeException(nameof(initialVolume));
		Start = new StartNoteCommand(sourceId, pitchMultiplier, playbackSpeedMultiplier, Volume: initialVolume);
		InitialPitch = initialPitch;
	}

	public StartNoteCommand Start { get; }
	public SetExternalPreviewPitchCommand InitialPitch { get; }
}
