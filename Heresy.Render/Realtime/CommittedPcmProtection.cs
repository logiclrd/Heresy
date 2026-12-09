using System;
using System.Threading;

namespace Heresy.Render.Realtime;

/// <summary>
/// Producer-owned protection frontier for a committed native queue. Only
/// HasAudioToProtect is read by other threads. An attached render graph,
/// including fade-only graphs, remains eligible even when it renders zeros.
/// Once detached, protect only the native source frames already committed
/// (including the final composite block), not continuously queued idle silence.
/// This is not a hardware playback position or a replacement for idle accounting.
/// </summary>
public sealed class CommittedPcmProtection
{
	// -1: attached or final block not yet submitted. Positive: number of
	// remaining queue-head frames to protect. Zero: only idle PCM remains.
	private int _protectedFrames = -1;
	private bool _endingAfterSubmission;

	public bool HasAudioToProtect => Volatile.Read(ref _protectedFrames) != 0;

	/// <summary>Called after observing the native queue at a source switch.</summary>
	public void ChangeAttachment(bool attached, int queuedFrames)
	{
		_endingAfterSubmission = false;
		if (attached)
			Volatile.Write(ref _protectedFrames, -1);
		else if (_protectedFrames < 0)
			Volatile.Write(ref _protectedFrames, queuedFrames);
		// Repeated detach must not include subsequently submitted idle PCM.
	}

	/// <summary>Called from the composite's last Render before submission.</summary>
	public void EndAfterNextSubmission() => _endingAfterSubmission = true;

	/// <summary>Called only after successful native submission. At the fade
	/// boundary conservatively include the entire final mixed block.</summary>
	public void Submitted(int queuedFrames)
	{
		if (!_endingAfterSubmission) return;
		_endingAfterSubmission = false;
		Volatile.Write(ref _protectedFrames, queuedFrames);
	}

	/// <summary>Count only actual source frames removed by SDL. New idle
	/// submissions never extend the detached protection frontier.</summary>
	public void Consume(int frames)
	{
		if (_protectedFrames > 0)
			Volatile.Write(ref _protectedFrames, Math.Max(0, _protectedFrames - frames));
	}
}
