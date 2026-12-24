using System.Collections.Generic;

using Heresy.Core.Sequencing;
using Heresy.Render.Samples;

namespace Heresy.Render.Realtime;

/// <summary>Explicit Sample Test input. Prepared off the producer, independent
/// of the song's frozen resolver; not an authored NoteSchedule operation.</summary>
public sealed record StartSamplePreviewCommand(SampleSound Sound, double PitchMultiplier) : NoteCommand
{
	/// <summary>Optional, atomic onset control. Ordinary Test starts remain
	/// on the existing seekable trajectory path.</summary>
	public SetExternalPreviewPitchCommand? InitialPitch { get; init; }
	public double InitialVolume { get; init; } = 1;
}

/// <summary>Target an existing direct Sample Test voice at an ordered PCM
/// boundary, never recall a retired note or update a shared renderer.</summary>
public sealed record UpdateSamplePreviewCommand(SampleSound Sound) : NoteCommand;

/// <summary>Replace the PCM in an explicit set of existing direct Test voices
/// at one render boundary. This is not a general virtual-channel broadcast:
/// no unlisted voice, absent channel or retired note is touched.</summary>
public sealed record ReplaceSamplePreviewPcmCommand(SampleSound Sound, IReadOnlyList<uint> VoiceIds) : NoteCommand;
