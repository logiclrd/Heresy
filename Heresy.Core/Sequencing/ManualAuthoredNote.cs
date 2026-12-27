using System;
using System.Threading;
using Heresy.Core.Objects;
using Heresy.Core.Sequences;

namespace Heresy.Core.Sequencing;

/// <summary>Runtime-only authored gesture identity. The score and its
/// revision contain none of this metadata. A generator carries the identity
/// through delays; the renderer associates it with the actual articulation.
/// Controls are applied by the PCM owner in FIFO order, including controls
/// received before a delayed onset. Independent previews never use this tag.</summary>
public sealed class ManualAuthoredNote(ObjectId pattern, int row, int channel,
	ObjectId fallbackSource, bool enableBend, long? recordingGeneration = null)
{
	private static long _nextId;
	public long Id { get; } = Interlocked.Increment(ref _nextId);
	public ObjectId Pattern { get; private set; } = pattern;
	public int Row { get; private set; } = row;
	public long? RecordingGeneration { get; } = recordingGeneration;
	private long _rootInvocation, _patternCursor, _visitOrdinal;

	/// <summary>Associate a moving performance with its resolved or
	/// corrected visit. Only the producer writes this metadata; retain
	/// lightweight identity rather than a pinned row revision.</summary>
	public void AssociateRecordingVisit(RootRowVisit visit)
	{
		if (!RecordingGeneration.HasValue || !visit.IsDataPattern)
			throw new InvalidOperationException("Only a moving authored articulation can acquire a recording visit.");
		Pattern = visit.PatternId;
		Row = visit.Row;
		_rootInvocation = visit.RootInvocationId;
		_patternCursor = visit.PatternCursorId;
		_visitOrdinal = visit.Ordinal;
	}

	public bool MatchesRecordingVisit(RootRowVisit visit)
		=> RecordingGeneration.HasValue && !Pattern.IsNone && Row >= 0
			&& _rootInvocation == visit.RootInvocationId && _patternCursor == visit.PatternCursorId
			&& _visitOrdinal == visit.Ordinal;
	public int Channel { get; } = channel;
	public ObjectId FallbackSource { get; } = fallbackSource;
	public bool EnableBend { get; } = enableBend;

	// Producer-owned, not a UI-thread latch. A release or bend may precede
	// a delayed start; the eventual playback uses the resulting state.
	public bool HasStarted { get; set; }
	public NoteDisplacementAction? Release { get; private set; }
	public double PitchRatio { get; private set; } = 1;

	public void ApplyControl(NoteDisplacementAction? action, double? pitchRatio)
	{
		if (action is not null and not (NoteDisplacementAction.Off or NoteDisplacementAction.Cut))
			throw new ArgumentOutOfRangeException(nameof(action));
		if (pitchRatio.HasValue && (!(pitchRatio > 0) || !double.IsFinite(pitchRatio.Value)))
			throw new ArgumentOutOfRangeException(nameof(pitchRatio));
		if (action.HasValue && Release != NoteDisplacementAction.Cut) Release = action;
		if (pitchRatio.HasValue) PitchRatio = pitchRatio.Value;
	}

	public bool SameCell(ManualAuthoredNote other)
		=> !Pattern.IsNone && Row >= 0
			&& Pattern == other.Pattern && Row == other.Row && Channel == other.Channel;
}

/// <summary>Control of a particular authored Pause articulation, not a
/// physical-channel action. Transport routes it to the sole musical root.</summary>
public sealed record ManualAuthoredNoteControlCommand(ManualAuthoredNote Note,
	NoteDisplacementAction? Action = null, double? PitchRatio = null) : NoteCommand;
