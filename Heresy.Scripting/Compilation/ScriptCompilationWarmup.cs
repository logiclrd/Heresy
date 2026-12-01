using System;
using System.Collections.Generic;
using System.Threading;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;

namespace Heresy.Scripting.Compilation;

/// <summary>A fixed set of initially unprepared ordinary compilation slots.
/// Counts successful and deterministic failed slots alike; preparation of
/// another consumer may satisfy a planned slot before this worker reaches it.</summary>
public readonly record struct ScriptWarmupProgress(int Completed, int Total);

/// <summary>
/// Compile only reusable script code from a detached song snapshot.
/// No playback plan, sample I/O, invocation, instrument selection,
/// envelope evaluation, device or persistent document edit is performed.
/// The caller captures the snapshot on its document-owning thread and
/// gives the worker exclusive access to that snapshot's definitions.
/// </summary>
public static class ScriptCompilationWarmup
{
	/// <summary>
	/// Run synchronously on a preparation worker, never the UI or PCM thread.
	/// Cancellation is cooperative between slots, not inside Roslyn or
	/// an existing holder lock. The progress callback runs on this worker.
	/// Ordinary Pattern/Sequence slots only; editor instrumentation remains
	/// demand-driven. A deterministic error counts as completed; unexpected
	/// errors propagate to the caller, with earlier slots still reusable.
	/// </summary>
	public static void Prepare(SongDocumentSnapshot snapshot,
		CancellationToken cancellation = default,
		Action<ScriptWarmupProgress>? progress = null)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		cancellation.ThrowIfCancellationRequested();
		var compiler = new RoslynIncrementalScriptSourceCompiler();
		List<Action> jobs = [];
		foreach (SongObject source in snapshot.Document.Objects.Values)
		{
			cancellation.ThrowIfCancellationRequested();
			switch (source)
			{
				case ScriptPatternDefinition pattern:
					if (!pattern.CompilationCache.IsPrepared(false))
						jobs.Add(() => ScriptCachePreparation.PreparePattern(pattern, false, compiler));
					break;
				case ScriptSequenceDefinition sequence:
					if (!sequence.CompilationCache.IsPrepared(false))
						jobs.Add(() => ScriptCachePreparation.PrepareSequence(sequence, false, compiler));
					break;
				case ScriptInstrumentDefinition instrument:
					if (!instrument.SelectorCompilationCache.IsPrepared)
						jobs.Add(() => ScriptCachePreparation.PrepareInstrumentSelector(instrument));
					if (!instrument.PitchCompilationCache.IsPrepared)
						jobs.Add(() => ScriptCachePreparation.PrepareInstrumentPitch(instrument));
					if (!instrument.NnaCompilationCache.IsPrepared)
						jobs.Add(() => ScriptCachePreparation.PrepareInstrumentNna(instrument));
					break;
				case ScriptEnvelopeDefinition envelope:
					if (!envelope.CompilationCache.IsPrepared)
						jobs.Add(() => ScriptCachePreparation.PrepareEnvelope(envelope));
					break;
			}
		}

		cancellation.ThrowIfCancellationRequested();
		progress?.Invoke(new(0, jobs.Count));
		int completed = 0;
		foreach (Action job in jobs)
		{
			cancellation.ThrowIfCancellationRequested();
			job();
			progress?.Invoke(new(++completed, jobs.Count));
		}
		cancellation.ThrowIfCancellationRequested();
	}
}
