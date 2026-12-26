using System;
using System.Threading;

using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.Render.Playback;

namespace Heresy.Playback;

public enum RecordingPerformedNoteStatus { Pending, Started, Released, Rejected, Retired }

/// <summary>Opaque exact press ownership. The UI can release before the
/// producer has admitted the onset; its release is queued behind that
/// onset. Voice/scope state is never exposed to the authoring thread.</summary>
public sealed class RecordingPerformedNote
{
	private Action<RecordingPerformedNote, NoteDisplacementAction>? _release;
	private Action<RecordingPerformedNote>? _supplant;
	private Action<RecordingPerformedNote, RootRowVisit>? _move;
	private int _status;
	internal RecordingPerformedNote(RecordingTargetDecision decision, int channel,
		StartNoteCommand start, bool selectSource,
		Action<RecordingPerformedNote, NoteDisplacementAction> release,
		Action<RecordingPerformedNote> supplant, Action<RecordingPerformedNote, RootRowVisit> move)
	{
		Decision = decision;
		Channel = channel;
		Start = start;
		SelectSource = selectSource;
		_release = release;
		_supplant = supplant;
		_move = move;
	}

	public RecordingTargetDecision Decision { get; }
	public int Channel { get; }
	public RecordingPerformedNoteStatus Status => (RecordingPerformedNoteStatus)Volatile.Read(ref _status);
	internal StartNoteCommand Start { get; }
	internal bool SelectSource { get; }
	internal PlaybackSession.RootArticulation? Articulation { get; set; }

	/// <summary>One physical press has one release. Duplicate releases
	/// cannot affect the next press, even at the same channel/pitch.</summary>
	public void Release(bool cut = false)
	{
		var release = Interlocked.Exchange(ref _release, null);
		if (release is null) return;
		if (cut) Interlocked.Exchange(ref _supplant, null);
		release(this, cut ? NoteDisplacementAction.Cut : NoteDisplacementAction.Off);
	}

	/// <summary>One separate escalation for confirmed same-visit
	/// supplantation. Off may already have been processed; the producer
	/// still addresses that exact articulation, never the current channel.
	/// This does not change the ordinary physical-release policy.</summary>
	public void CutSupplanted() => Interlocked.Exchange(ref _supplant, null)?.Invoke(this);

	/// <summary>Correction changes authored ownership, never onset time.
	/// A shifted gesture is ineligible for any subsequent shift.</summary>
	public void MoveAuthoredVisit(RootRowVisit predecessor)
		=> Interlocked.Exchange(ref _move, null)?.Invoke(this, predecessor);

	internal void SetStatus(RecordingPerformedNoteStatus status)
	{
		if (status is RecordingPerformedNoteStatus.Rejected or RecordingPerformedNoteStatus.Retired)
		{
			Interlocked.Exchange(ref _release, null);
			Interlocked.Exchange(ref _supplant, null);
			Interlocked.Exchange(ref _move, null);
		}
		Volatile.Write(ref _status, (int)status);
	}
}
