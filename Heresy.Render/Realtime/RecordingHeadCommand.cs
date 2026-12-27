using System;
using System.Threading;
using System.Collections.Generic;
using Heresy.Core.Sequencing;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Render.Realtime;

public enum RecordingHeadCommandKind { Start, Pause, Audibility, PublishRevision, Invalidate, Traversal, Jump, PublishAutomaticRevision, RetargetOrdinaryRoot, OrdinaryEntries, OrdinaryAuthoredControl, ArmRecording, DisarmRecording, PauseOrdinary }
public enum RecordingHeadCommandStatus { Unavailable, Accepted, Stale, Rejected }

public readonly record struct RecordingHeadCommandResult(
	RecordingHeadCommandStatus Status, long Generation = 0, long RootInvocationId = 0,
	RecordingPause? Pause = null, RecordingRevisionPublication? Revision = null,
	Exception? Error = null, RootRowVisit? Visit = null, long SourceFrame = 0);

/// <summary>One control-owned command, transferred to the exact committed
/// PCM source by the serialized controller. The producer publishes a
/// result by value and never completes a Task or dispatches a callback.
/// Caller cancellation is observed before acquisition, not by registering
/// a callback on the producer. Only the current owner completes it.</summary>
public sealed class RecordingHeadCommand(RecordingHeadCommandKind kind,
	CancellationToken cancellation)
{
	public RecordingHeadCommandKind Kind { get; } = kind;
	public CancellationToken Cancellation { get; } = cancellation;
	public long Generation { get; init; }
	public ObjectId PatternId { get; init; }
	public ObjectId ArrangementId { get; init; }
	public int? SequenceEntryIndex { get; init; }
	public int Row { get; init; }
	public ManualCatalog? Revision { get; init; }
	public RecordingTraversal Traversal { get; init; }
	public bool Audible { get; init; }
	public bool StandaloneCurrentPattern { get; init; }
	public long Publication { get; init; }
	public int ChannelCount { get; init; }
	public IReadOnlyList<DataPatternDefinition.OrdinaryNoteEntry>? OrdinaryEntries { get; init; }
	public IReadOnlyList<NoteCommand>? AuthoredControl { get; init; }
	public ChannelTarget ControlTarget { get; init; }
	public bool IsOrdinaryCommand => Kind is RecordingHeadCommandKind.PublishAutomaticRevision
		or RecordingHeadCommandKind.RetargetOrdinaryRoot or RecordingHeadCommandKind.OrdinaryEntries
		or RecordingHeadCommandKind.OrdinaryAuthoredControl or RecordingHeadCommandKind.ArmRecording or RecordingHeadCommandKind.PauseOrdinary;

	private RecordingHeadCommandResult _result;
	private int _completed;
	public void Complete(RecordingHeadCommandResult result)
	{
		_result = result;
		Volatile.Write(ref _completed, 1);
	}
	public bool TryRead(out RecordingHeadCommandResult result)
	{
		if (Volatile.Read(ref _completed) == 0)
		{
			result = default;
			return false;
		}
		result = _result;
		return true;
	}
}

/// <summary>Thread-safe recording input to the installed manual editor
/// context. Commands execute on the real PCM owner, not controller/UI.</summary>
public interface IRecordingHeadAudioOutputSource : IAudioPresentationClockSource
{
	void EnqueueRecordingCommand(RecordingHeadCommand command);
}
