using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Scripting.Compilation;

namespace Heresy.UserInterface.Documents;

/// <summary>A coherent progress snapshot, readable without dispatching
/// callbacks from the compilation worker. Not part of document history.</summary>
public sealed record DocumentCompilationState(long Generation, bool Running,
	ScriptWarmupProgress? Progress, string? Error)
{
	public long? CompletedAt { get; init; }
}

/// <summary>One speculative worker per window. Start and Cancel are called
/// on the document-owning thread. The snapshot is captured there; the worker
/// never touches authoring objects. Replacement jobs wait for the previous
/// cancelled worker, not vice versa, and explicit playback never waits here.</summary>
public sealed class DocumentCompilationWarmup
{
	private readonly object _gate = new();
	private readonly Action<SongDocumentSnapshot, CancellationToken,
		Action<ScriptWarmupProgress>> _prepare;
	private CancellationTokenSource? _current;
	private Task _tail = Task.CompletedTask;
	private HashSet<object> _observedHolders = new(ReferenceEqualityComparer.Instance);
	private DocumentCompilationState _state = new(0, false, null, null);

	public DocumentCompilationWarmup()
		: this((snapshot, token, progress) =>
			ScriptCompilationWarmup.Prepare(snapshot, token, progress)) { }

	public DocumentCompilationWarmup(Action<SongDocumentSnapshot,
		CancellationToken, Action<ScriptWarmupProgress>> prepare)
		=> _prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));

	public DocumentCompilationState State
	{
		get { lock (_gate) return _state; }
	}

	/// <summary>For tests and lifecycle observation; never awaited by
	/// playback or the UI's close path.</summary>
	public Task Completion
	{
		get { lock (_gate) return _tail; }
	}

	public void Start(SongDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);
		_observedHolders = CaptureHolders(document);
		StartCore(document);
	}

	/// <summary>Only a newly introduced compilation version triggers
	/// speculative work, not note edits, renames or non-code settings.</summary>
	public void ObserveEdits(SongDocument document)
	{
		var current = CaptureHolders(document);
		bool introduced = current.Any(holder => !_observedHolders.Contains(holder));
		_observedHolders = current;
		if (introduced)
			StartCore(document);
	}

	private static HashSet<object> CaptureHolders(SongDocument document)
	{
		HashSet<object> result = new(ReferenceEqualityComparer.Instance);
		foreach (SongObject source in document.Objects.Values)
		{
			switch (source)
			{
				case ScriptPatternDefinition pattern:
					result.Add(pattern.CompilationCache); break;
				case ScriptSequenceDefinition sequence:
					result.Add(sequence.CompilationCache); break;
				case ScriptInstrumentDefinition instrument:
					result.Add(instrument.SelectorCompilationCache);
					result.Add(instrument.PitchCompilationCache);
					result.Add(instrument.NnaCompilationCache); break;
				case ScriptEnvelopeDefinition envelope:
					result.Add(envelope.CompilationCache); break;
			}
		}
		return result;
	}

	private void StartCore(SongDocument document)
	{
		Invalidate();
		// Do not clone empty/non-script songs, or entirely warm documents.
		if (!document.Objects.Values.Any(NeedsPreparation))
			return;

		SongDocumentSnapshot snapshot;
		try
		{
			snapshot = SongDocumentSnapshot.Create(document);
		}
		catch (Exception error)
		{
			lock (_gate) _state = _state with { Error = error.Message };
			return;
		}

		lock (_gate)
		{
			var source = new CancellationTokenSource();
			_current = source;
			long generation = _state.Generation;
			_state = new(generation, true, null, null);
			Task previous = _tail;
			_tail = Task.Run(async () =>
			{
				string? error = null;
				try
				{
					await previous.ConfigureAwait(false);
					source.Token.ThrowIfCancellationRequested();
					_prepare(snapshot, source.Token, progress =>
					{
						lock (_gate)
							if (ReferenceEquals(_current, source))
								_state = _state with { Progress = progress };
					});
				}
				catch (OperationCanceledException) when (source.IsCancellationRequested) { }
				catch (Exception ex) { error = ex.Message; }
				finally
				{
					lock (_gate)
					{
						if (ReferenceEquals(_current, source))
						{
							_current = null;
							_state = _state with
							{
								Running = false, Error = error,
								CompletedAt = error is null && _state.Progress is { Total: > 0 } p
									&& p.Completed == p.Total ? Stopwatch.GetTimestamp() : null,
							};
						}
						source.Dispose();
					}
				}
			});
		}
	}

	/// <summary>Detach the old generation immediately. Its current compiler
	/// invocation may complete, but it cannot publish stale progress.</summary>
	public void Cancel()
	{
		lock (_gate)
		{
			if (_current is null)
				return;
			InvalidateCore();
		}
	}

	private void Invalidate()
	{
		lock (_gate)
			InvalidateCore();
	}

	private void InvalidateCore()
	{
		if (_current is { } source)
		{
			_current = null;
			source.Cancel();
		}
		_state = new(_state.Generation + 1, false, null, null);
	}

	private static bool NeedsPreparation(SongObject source)
		=> source switch
		{
			ScriptPatternDefinition pattern => !pattern.CompilationCache.IsPrepared(false),
			ScriptSequenceDefinition sequence => !sequence.CompilationCache.IsPrepared(false),
			ScriptInstrumentDefinition instrument =>
				!instrument.SelectorCompilationCache.IsPrepared
				|| !instrument.PitchCompilationCache.IsPrepared
				|| !instrument.NnaCompilationCache.IsPrepared,
			ScriptEnvelopeDefinition envelope => !envelope.CompilationCache.IsPrepared,
			_ => false,
		};
}
