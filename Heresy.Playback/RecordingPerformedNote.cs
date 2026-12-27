using System;
using System.Threading;

using Heresy.Core.Sequencing;
using Heresy.Core.Objects;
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
	private Action<RecordingPerformedNote, bool>? _supplant;
	private Action<RecordingPerformedNote, RootRowVisit>? _move;
	private Action<RecordingPerformedNote>? _pitch;
	private double _latestRatio = 1;
	private int _pitchQueued, _status;
	internal RecordingPerformedNote(RecordingTargetDecision decision, int channel,
		StartNoteCommand start, bool selectSource,
		Action<RecordingPerformedNote, NoteDisplacementAction> release,
		Action<RecordingPerformedNote, bool> supplant, Action<RecordingPerformedNote, RootRowVisit> move,
		bool enableBend = false, Action<RecordingPerformedNote>? pitch = null)
	{
		Decision = decision;
		Channel = channel;
		Start = start;
		SelectSource = selectSource;
		Authorship = new ManualAuthoredNote(ObjectId.None, -1, channel,
			start.SourceId, enableBend, decision.Handle.Generation);
		_release = release;
		_supplant = supplant;
		_move = move;
		EnableBend = enableBend;
		_pitch = enableBend ? pitch : null;
	}

	public RecordingTargetDecision Decision { get; }
	public int Channel { get; }
	public RecordingPerformedNoteStatus Status => (RecordingPerformedNoteStatus)Volatile.Read(ref _status);
	internal StartNoteCommand Start { get; }
	internal ManualAuthoredNote Authorship { get; }
	internal bool SelectSource { get; }
	internal bool EnableBend { get; }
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
	public void CutSupplanted() => Interlocked.Exchange(ref _supplant, null)?.Invoke(this, true);

	/// <summary>Explicit device/editor ownership retirement may cut its
	/// released tail even after a compatible head has been parked.</summary>
	public void CutOwnedArticulation()
	{
		Interlocked.Exchange(ref _release, null);
		Interlocked.Exchange(ref _pitch, null);
		Interlocked.Exchange(ref _supplant, null)?.Invoke(this, false);
	}

	/// <summary>Correction changes authored ownership, never onset time.
	/// A shifted gesture is ineligible for any subsequent shift.</summary>
	public void MoveAuthoredVisit(RootRowVisit predecessor)
		=> Interlocked.Exchange(ref _move, null)?.Invoke(this, predecessor);

	/// <summary>Keep at most one pending bend action per owned direct
	/// articulation. The factor is relative to its already bent onset.</summary>
	public void SetPitchRatio(double ratio)
	{
		var pitch = Volatile.Read(ref _pitch);
		if (pitch is null || !(ratio >= 1.0 / 256 && ratio <= 256)) return;
		Volatile.Write(ref _latestRatio, ratio);
		if (Interlocked.Exchange(ref _pitchQueued, 1) == 0) pitch(this);
	}

	internal double ConsumePitchRatio()
	{
		Volatile.Write(ref _pitchQueued, 0);
		return Volatile.Read(ref _latestRatio);
	}

	internal void SetStatus(RecordingPerformedNoteStatus status)
	{
		if (status is RecordingPerformedNoteStatus.Rejected or RecordingPerformedNoteStatus.Retired)
		{
			Interlocked.Exchange(ref _release, null);
			Interlocked.Exchange(ref _supplant, null);
			Interlocked.Exchange(ref _move, null);
			Interlocked.Exchange(ref _pitch, null);
		}
		Volatile.Write(ref _status, (int)status);
	}
}
