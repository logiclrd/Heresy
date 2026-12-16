using Heresy.Core.Sequencing;
using Heresy.Render.Samples;

namespace Heresy.Render.Realtime;

/// <summary>Explicit Sample Test input. Prepared off the producer, independent
/// of the song's frozen resolver; not an authored NoteSchedule operation.</summary>
public sealed record StartSamplePreviewCommand(SampleSound Sound, double PitchMultiplier) : NoteCommand;

/// <summary>Target an existing direct Sample Test voice at an ordered PCM
/// boundary, never recall a retired note or update a shared renderer.</summary>
public sealed record UpdateSamplePreviewCommand(SampleSound Sound) : NoteCommand;
