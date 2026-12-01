using System;
using System.Collections.Generic;
using System.Diagnostics;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;

namespace Heresy.Playback;

public enum PlaybackPreparationPhase
{
	CompilingScripts,
	CompilingExpressions,
	PreparingAudio,
}

/// <summary>Immutable progress snapshot of actual demand preparation.
/// Completed/Total refer only to initially unprepared reusable slots,
/// including deterministic compiler diagnostics. Other preparation is
/// indeterminate. No producer or callback publishes these records.</summary>
public sealed record PlaybackPreparationState(
	long Generation, SongDocumentSnapshot Snapshot, PlaybackPreparationPhase Phase,
	int Completed, int Total)
{
	public long? CompletedAt { get; init; }
}

public sealed record PlaybackPreparationStatus(SongDocument Document, PlaybackPreparationState State);

/// <summary>Polling must not initialize the lazy audio backend.</summary>
public interface IPlaybackPreparationTransport
{
	PlaybackPreparationStatus? CurrentPreparation { get; }
	PlaybackPreparationStatus? CompletedPreparation => null;
}

public interface IPlaybackPreparationSource
{
	PlaybackPreparationState? CurrentPreparation { get; }
	PlaybackPreparationState? CompletedPreparation => null;
}

/// <summary>One source preparation worker owns this reporter. Track the
/// exact holders needing preparation without changing the resolver's order.
/// A holder satisfied concurrently still completes its planned slot once.
/// The caller disposes the scope on all exits, including exceptions.</summary>
internal sealed class PlaybackPreparationReporter : IDisposable
{
	private readonly HashSet<object> _pending = new(ReferenceEqualityComparer.Instance);
	private readonly SongDocumentSnapshot _snapshot;
	private readonly long _generation;
	private readonly int _total;
	private readonly Action<PlaybackPreparationState?> _publish;
	private readonly Action<PlaybackPreparationState> _complete;
	private bool _compiledExpressions;

	public PlaybackPreparationReporter(SongDocumentSnapshot snapshot, long generation,
		bool includeSequencing, ObjectId? instrumentedSequence, ObjectId? instrumentedPattern,
		Action<PlaybackPreparationState?> publish,
		Action<PlaybackPreparationState> complete)
	{
		_snapshot = snapshot;
		_generation = generation;
		_publish = publish;
		_complete = complete;
		foreach (SongObject source in snapshot.Document.Objects.Values)
		{
			switch (source)
			{
				case ScriptPatternDefinition pattern when includeSequencing:
					if (!pattern.CompilationCache.IsPrepared(pattern.Id == instrumentedPattern))
						_pending.Add(pattern.CompilationCache);
					break;
				case ScriptSequenceDefinition sequence when includeSequencing:
					if (!sequence.CompilationCache.IsPrepared(sequence.Id == instrumentedSequence))
						_pending.Add(sequence.CompilationCache);
					break;
				case ScriptInstrumentDefinition instrument:
					if (!instrument.SelectorCompilationCache.IsPrepared)
						_pending.Add(instrument.SelectorCompilationCache);
					if (!instrument.PitchCompilationCache.IsPrepared)
						_pending.Add(instrument.PitchCompilationCache);
					if (!instrument.NnaCompilationCache.IsPrepared)
						_pending.Add(instrument.NnaCompilationCache);
					break;
				case ScriptEnvelopeDefinition envelope:
					if (!envelope.CompilationCache.IsPrepared)
						_pending.Add(envelope.CompilationCache);
					break;
			}
		}
		_total = _pending.Count;
		PublishCurrent();
	}

	public void SlotPrepared(object holder)
	{
		if (_pending.Remove(holder))
			PublishCurrent();
	}

	public void ExpressionPreparation(bool compiling)
	{
		if (compiling)
		{
			_compiledExpressions = true;
			Publish(PlaybackPreparationPhase.CompilingExpressions);
		}
		else PublishCurrent();
	}

	private void PublishCurrent() => Publish(_pending.Count > 0
		? PlaybackPreparationPhase.CompilingScripts
		: PlaybackPreparationPhase.PreparingAudio);

	private void Publish(PlaybackPreparationPhase phase)
		=> _publish(new(_generation, _snapshot, phase, _total - _pending.Count, _total));

	// Called only on successful source construction. A failed/cancelled
	// request cannot manufacture a completed progress record.
	public void Complete()
	{
		if (_pending.Count == 0 && (_total > 0 || _compiledExpressions))
			_complete(new(_generation, _snapshot, PlaybackPreparationPhase.CompilingScripts,
				_total, _total) { CompletedAt = Stopwatch.GetTimestamp() });
	}

	public void Dispose() => _publish(null);
}
