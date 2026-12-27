using System;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;

namespace Heresy.Playback;

/// <summary>Opaque ownership: a producer generation is unique only within
/// its installed manual context. Root invocation may change during P wrap.</summary>
public readonly record struct RecordingHeadHandle(long ContextId, long Generation, long InitialRootInvocationId);

public enum RecordingHeadAvailability { Unavailable, Pending, Active, Terminal }

/// <summary>Latest committed producer state, NOT displayed/presented row.</summary>
public readonly record struct RecordingHeadSnapshot(RecordingHeadAvailability Availability,
	RootRowVisit? LatestVisit = null, TimeSpan? EndTime = null,
	RecordingHeadTermination? Termination = null);

/// <summary>Containing root visit for presentation, rather than nearest
/// editable target. EndTime may still be unknown for the acquired visit.</summary>
public readonly record struct RecordingPresentationVisit(RecordingHeadAvailability Availability,
	RootRowVisit? Visit = null, TimeSpan? EndTime = null,
	AudioPresentationPosition Position = default, int SampleRate = 0);

/// <summary>Authoring-thread commands; asynchronous results acknowledge
/// real producer acquisition. Observation does not create a session.
/// Timestamps are Stopwatch counter ticks captured at physical ingress.
/// Pending lookups may be retried with the original timestamp and handle.</summary>
public interface IRecordingHeadTransport
{
	Task<RecordingHeadHandle?> StartRecordingAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		RecordingTraversal traversal = RecordingTraversal.PatternRepeat, bool backingAudible = true);
	Task<RecordingPause?> PauseRecordingAsync(RecordingHeadHandle handle);
	Task<RecordingPause?> PauseOrdinaryAsync(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null) => Task.FromResult<RecordingPause?>(null);
	/// <summary>Close admission and continue the already installed musical head.</summary>
	Task<bool> DisarmRecordingAsync(RecordingHeadHandle handle, RecordingTraversal traversal,
		ObjectId? arrangement = null, bool standaloneCurrentPattern = false, int? occurrence = null) => Task.FromResult(false);
	/// <summary>Retire this exact active or paused generation (editor exit).
	/// Panic and ordinary transport replacement additionally retire all audio.</summary>
	Task InvalidateRecordingAsync(RecordingHeadHandle handle);
	Task<bool> SetRecordingBackingAudibleAsync(RecordingHeadHandle handle, bool audible);
	Task<bool> SetRecordingTraversalAsync(RecordingHeadHandle handle, RecordingTraversal traversal);
	/// <summary>Acknowledges acceptance by the producer, not presentation
	/// of the destination. Observe its actual visit for commitment.</summary>
	Task<bool> RequestRecordingJumpAsync(RecordingHeadHandle handle, ObjectId patternId, int row,
		int? sequenceEntryIndex = null);
	Task<RecordingRevisionPublication> PublishRecordingRevisionAsync(RecordingHeadHandle handle, SongDocument document);
	RecordingHeadSnapshot GetRecordingHeadSnapshot(RecordingHeadHandle handle);
	RecordingPresentationVisit LookupRecordingPosition(RecordingHeadHandle handle, long timestamp);
	RecordingPresentationVisit GetLatestRecordingPosition(RecordingHeadHandle handle);
	RootRowVisit? GetNaturalRecordingPredecessor(RecordingHeadHandle handle, RootRowVisit destination);
	RecordingTarget LookupRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp);
	RecordingTargetDecision AdmitRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp);
	/// <summary>Queue a performed authored note on the exact existing
	/// manual root. No preparation or audio-device open is performed.
	/// The supplied decision must belong to the admitted physical ingress.</summary>
	RecordingPerformedNote? StartPerformedRecordingNote(RecordingTargetDecision decision,
		int channel, StartNoteCommand start, bool selectSource = true, bool enableBend = false);
	/// <summary>Execute an explicit tracker Cut/Off on the real root
	/// immediately; reserve only its exact quantized authored visit.
	/// This is distinct from a MIDI press's owned articulation release.</summary>
	bool PerformRecordingLifecycle(RecordingTargetDecision decision, int channel, NoteDisplacementAction action);
}
