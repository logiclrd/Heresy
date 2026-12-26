using System;
using System.Threading;

using Heresy.Core.Sequencing;
using Heresy.Render.Playback;

namespace Heresy.Playback;

public enum RecordingPerformedNoteStatus { Pending, Started, Released, Rejected, Retired }

/// <summary>Opaque exact press ownership. The UI can release before the
/// producer has admitted the onset; its release is queued behind that
/// onset. Voice/scope state is never exposed to the authoring thread.</summary>
public sealed class RecordingPerformedNote
{
	private Action<RecordingPerformedNote, NoteDisplacementAction>? _release;
	private int _status;
	internal RecordingPerformedNote(RecordingTargetDecision decision, int channel,
		StartNoteCommand start, bool selectSource,
		Action<RecordingPerformedNote, NoteDisplacementAction> release)
	{
		Decision = decision;
		Channel = channel;
		Start = start;
		SelectSource = selectSource;
		_release = release;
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
		=> Interlocked.Exchange(ref _release, null)?.Invoke(this,
			cut ? NoteDisplacementAction.Cut : NoteDisplacementAction.Off);

	internal void SetStatus(RecordingPerformedNoteStatus status)
	{
		if (status is RecordingPerformedNoteStatus.Rejected or RecordingPerformedNoteStatus.Retired)
			Interlocked.Exchange(ref _release, null);
		Volatile.Write(ref _status, (int)status);
	}
}
