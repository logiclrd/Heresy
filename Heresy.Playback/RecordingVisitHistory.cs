using System;
using System.Threading;

using Heresy.Core.Sequences;
using Heresy.Render.Realtime;

namespace Heresy.Playback;

public enum RecordingTargetAvailability
{
	Unavailable,
	Pending,
	Editable,
	NonEditable,
}

/// <summary>A frame/time selection, not admission of a physical input
/// timestamp. The output transport separately determines which source
/// presentation time (and attachment epoch) an input belongs to.</summary>
public readonly record struct RecordingTarget(
	RecordingTargetAvailability Availability, long Generation,
	RootRowVisit? Visit, bool Forward, bool TerminalFallback);

/// <summary>
/// Bounded producer-owned history of actual recording-root scheduler
/// visits. A single producer publishes through an even/odd sequence lock;
/// readers copy values, do not lock or wait on the producer. Old generations
/// and overwritten timestamps are unavailable, never guessed. Storage is
/// allocated with the prepared source, not at the first audio boundary.
/// </summary>
public sealed class RecordingVisitHistory
{
	private struct Entry
	{
		public RootRowVisit Visit;
		public TimeSpan? End;
		public TimeSpan? ProjectedEnd;
		// The last actually rendered point in this visit (not a
		// prediction of its future end). End cannot precede this point.
		public TimeSpan RenderedThrough;
	}

	private readonly Entry[] _entries;
	private long _version;
	private long _generation;
	private int _first;
	private int _count;
	private bool _valid;
	private RecordingHeadTermination? _terminal;

	internal RecordingVisitHistory(int capacity = 1024)
	{
		if (capacity < 2)
			throw new ArgumentOutOfRangeException(nameof(capacity));
		_entries = new Entry[capacity];
	}

	private void BeginWrite() => Interlocked.Increment(ref _version);
	private void EndWrite() => Interlocked.Increment(ref _version);
	private int Index(int offset) => (_first + offset) % _entries.Length;

	internal void Commit(long generation, RootRowVisit visit)
	{
		BeginWrite();
		try
		{
			if (!_valid || _generation != generation)
			{
				Array.Clear(_entries);
				_first = _count = 0;
				_generation = generation;
				_valid = true;
				_terminal = null;
			}
			if (_terminal.HasValue)
				throw new InvalidOperationException("A terminated recording generation cannot commit another visit.");
			if (_count > 0 && (_entries[Index(_count - 1)].Visit.Ordinal >= visit.Ordinal
				|| _entries[Index(_count - 1)].End is not TimeSpan previousEnd
				|| previousEnd > visit.StartTime))
				throw new InvalidOperationException("Recording visits must be committed in actual traversal order.");
			if (_count == _entries.Length)
			{
				_entries[_first] = new Entry { Visit = visit };
				_first = (_first + 1) % _entries.Length;
			}
			else
			{
				_entries[Index(_count)] = new Entry { Visit = visit };
				_count++;
			}
		}
		finally { EndWrite(); }
	}

	/// <summary>Publish the immutable initial timing reference for an
	/// actual visit. It determines quantization, never row traversal.</summary>
	internal void ProjectTiming(long generation, RootRowVisit visit, TimeSpan projectedEnd)
	{
		if (!_valid || _generation != generation || _count == 0)
			return;
		ref Entry entry = ref _entries[Index(_count - 1)];
		if (entry.Visit.Ordinal != visit.Ordinal || entry.End.HasValue
			|| entry.ProjectedEnd.HasValue || projectedEnd < visit.StartTime)
			throw new InvalidOperationException("Invalid or duplicate recording timing projection.");
		BeginWrite();
		try { entry.ProjectedEnd = projectedEnd; }
		finally { EndWrite(); }
	}

	/// <summary>Publish a conservative bound from a completed PCM
	/// segment. Its final frame starts strictly before the next scheduled
	/// event, including a fractional-frame row boundary. Future Tempo
	/// changes cannot move the actual end before already rendered time.</summary>
	internal void PublishRenderedThrough(long generation, TimeSpan time)
	{
		if (!_valid || _generation != generation || _count == 0 || _terminal.HasValue)
			return;
		ref Entry entry = ref _entries[Index(_count - 1)];
		if (entry.End.HasValue || time <= entry.Visit.StartTime || time <= entry.RenderedThrough)
			return;
		BeginWrite();
		try { entry.RenderedThrough = time; }
		finally { EndWrite(); }
	}

	internal void End(long generation, RootRowVisit visit, TimeSpan time)
	{
		BeginWrite();
		try
		{
			if (!_valid || _generation != generation || _count == 0)
				return;
			ref Entry entry = ref _entries[Index(_count - 1)];
			if (entry.Visit.Ordinal != visit.Ordinal || entry.End.HasValue || time < visit.StartTime)
				throw new InvalidOperationException("Recording end does not belong to its committed visit.");
			entry.End = time;
		}
		finally { EndWrite(); }
	}

	internal void Finish(RecordingHeadTermination terminal)
	{
		BeginWrite();
		try
		{
			if (_valid && _generation == terminal.Generation)
				_terminal = terminal;
		}
		finally { EndWrite(); }
	}

	internal void Invalidate()
	{
		BeginWrite();
		try
		{
			Array.Clear(_entries);
			_valid = false;
			_first = _count = 0;
			_terminal = null;
		}
		finally { EndWrite(); }
	}

	/// <summary>Exact source-frame lookup against the scheduler's original
	/// time boundaries. No per-row rounding: compare rational presentation
	/// time to the actual TimeSpan ticks using wide integer arithmetic.</summary>
	public RecordingTarget LookupFrame(long generation, long frame, int sampleRate)
	{
		if (frame < 0 || sampleRate <= 0)
			throw new ArgumentOutOfRangeException(frame < 0 ? nameof(frame) : nameof(sampleRate));
		return Lookup(generation, (Int128)frame * TimeSpan.TicksPerSecond, sampleRate);
	}

	/// <summary>Resolve the rational source frame returned by the
	/// committed output ledger, without quantizing its fractional frame.</summary>
	public RecordingTarget LookupPresentation(long generation, AudioPresentationPosition position, int sampleRate)
	{
		if (position.Availability != AudioPresentationAvailability.Available)
			return new(position.Availability == AudioPresentationAvailability.Pending
				? RecordingTargetAvailability.Pending : RecordingTargetAvailability.Unavailable,
				generation, null, false, false);
		if (sampleRate <= 0 || position.SourceFrame < 0 || position.FractionDenominator <= 0
			|| position.FractionNumerator < 0 || position.FractionNumerator >= position.FractionDenominator)
			throw new ArgumentOutOfRangeException(nameof(position));
		Int128 fraction = (Int128)position.SourceFrame * position.FractionDenominator + position.FractionNumerator;
		return Lookup(generation, fraction * TimeSpan.TicksPerSecond,
			(Int128)sampleRate * position.FractionDenominator);
	}

	public RecordingTarget LookupTime(long generation, TimeSpan time)
		=> Lookup(generation, time.Ticks, 1);

	private RecordingTarget Lookup(long generation, Int128 timeNumerator, Int128 denominator)
	{
		// A racing producer never waits for the reader. A finite retry
		// budget makes an unstable publication explicitly pending.
		for (int attempt = 0; attempt < 8; attempt++)
		{
			long before = Volatile.Read(ref _version);
			if ((before & 1) != 0)
				continue;
			RecordingTarget result = LookupSnapshot(generation, timeNumerator, denominator);
			Thread.MemoryBarrier();
			if (Volatile.Read(ref _version) == before)
				return result;
		}
		return new(RecordingTargetAvailability.Pending, generation, null, false, false);
	}

	private RecordingTarget LookupSnapshot(long generation, Int128 time, Int128 scale)
	{
		RecordingTarget unavailable = new(RecordingTargetAvailability.Unavailable,
			generation, null, false, false);
		RecordingTarget pending = unavailable with { Availability = RecordingTargetAvailability.Pending };
		if (!_valid || _generation != generation || _count == 0)
			return unavailable;
		RecordingHeadTermination? terminal = _terminal;
		if (terminal is { } finished && time >= (Int128)finished.Time.Ticks * scale)
			return unavailable;

		// Read a pair of independently bounded indices. A concurrent reset
		// or overwrite may make the pair semantically stale, but cannot
		// index outside the array; the sequence check discards that result.
		int first = _first;
		int count = _count;
		if (count == 0)
			return unavailable;
		for (int i = count - 1; i >= 0; i--)
		{
			Entry current = _entries[(first + i) % _entries.Length];
			Int128 start = (Int128)current.Visit.StartTime.Ticks * scale;
			if (time < start)
				continue;
			if (current.End is not TimeSpan end)
			{
				// An immutable initial timing reference resolves the
				// backward half without waiting for the real end. Still
				// require evidence this timestamp belongs to the actual
				// visit; projections do not advance traversal.
				if (time <= (Int128)current.RenderedThrough.Ticks * scale
					&& (!current.Visit.IsDataPattern
						|| current.ProjectedEnd is TimeSpan projected
						&& time * 2 < start + (Int128)projected.Ticks * scale))
					return Target(generation, current.Visit, forward: false);
				return pending;
			}
			Int128 endTime = (Int128)end.Ticks * scale;
			if (time >= endTime)
				return terminal.HasValue ? unavailable : pending;
			if (!current.Visit.IsDataPattern)
				return Target(generation, current.Visit, forward: false);

			// Later tempo changes can change elapsed row length, not
			// the reference locked at acquisition. If a zero/short visit
			// ended before any PCM segment, its actual end is all that
			// could be established.
			Int128 quantizationEnd = (Int128)(current.ProjectedEnd ?? end).Ticks * scale;
			bool forward = time * 2 >= start + quantizationEnd;
			if (!forward)
				return Target(generation, current.Visit, forward: false);
			if (i + 1 < count)
			{
				Entry next = _entries[(first + i + 1) % _entries.Length];
				// Actual order successor only. A gap is not a license
				// to guess an authored row or silently skip a script.
				if ((Int128)next.Visit.StartTime.Ticks * scale != endTime)
					return pending;
				return Target(generation, next.Visit, forward: true);
			}
			if (terminal is { } last
				&& (last.Time == end || last.Reason == RecordingHeadEndReason.ResumablePause)
				&& last.Origin?.Ordinal == current.Visit.Ordinal)
				return Target(generation, current.Visit, forward: false) with { TerminalFallback = true };
			return pending;
		}
		return unavailable;
	}

	/// <summary>Correction may only cross an actual contiguous natural
	/// acquisition. A missing, evicted, racing or noneditable predecessor
	/// is a barrier, as are catch-up, flow and deliberate navigation.
	/// The lookup never infers a visit from authored row coordinates.</summary>
	public RootRowVisit? GetNaturalPredecessor(long generation, RootRowVisit destination)
	{
		if (destination.IsCatchUp || destination.IsNavigationDestination
			|| destination.IsAuthoredFlowDestination || !destination.IsDataPattern)
			return null;
		for (int attempt = 0; attempt < 8; attempt++)
		{
			long before = Volatile.Read(ref _version);
			if ((before & 1) != 0) continue;
			RootRowVisit? result = null;
			int first = _first, count = _count;
			if (_valid && _generation == generation)
			{
				for (int i = count - 1; i > 0; i--)
				{
					var current = _entries[(first + i) % _entries.Length];
					if (current.Visit.Ordinal != destination.Ordinal
						|| current.Visit.PatternCursorId != destination.PatternCursorId
						|| current.Visit.RootInvocationId != destination.RootInvocationId)
						continue;
					var prior = _entries[(first + i - 1) % _entries.Length];
					if (prior.End == current.Visit.StartTime
						&& IsNaturalCorrectionEdge(prior.Visit, current.Visit))
						result = prior.Visit;
					break;
				}
			}
			Thread.MemoryBarrier();
			if (Volatile.Read(ref _version) == before) return result;
		}
		return null;
	}

	private static bool IsNaturalCorrectionEdge(RootRowVisit prior, RootRowVisit current)
	{
		if (!prior.IsDataPattern || prior.RootInvocationId != current.RootInvocationId
			|| current.IsCatchUp || current.IsNavigationDestination || current.IsAuthoredFlowDestination
			|| prior.SequenceId != current.SequenceId)
			return false;
		if (prior.SequenceEntryIndex == current.SequenceEntryIndex)
			return prior.PatternId == current.PatternId && prior.PatternCursorId == current.PatternCursorId
				&& prior.Row + 1 == current.Row;
		return prior.SequenceId.HasValue && prior.SequenceEntryIndex is int order
			&& current.SequenceEntryIndex == order + 1 && prior.Row + 1 == prior.RowCount
			&& current.Row == (current.StartRow ?? 0);
	}

	/// <summary>Coherent latest producer visit and terminal reason. This is
	/// a status observation, not an audio presentation-time lookup.</summary>
	public RecordingHeadSnapshot GetSnapshot(long generation)
	{
		for (int attempt = 0; attempt < 8; attempt++)
		{
			long before = Volatile.Read(ref _version);
			if ((before & 1) != 0) continue;
			RecordingHeadSnapshot result = default;
			if (_valid && _generation == generation)
			{
				int count = _count;
				Entry latest = count > 0 ? _entries[(_first + count - 1) % _entries.Length] : default;
				var terminal = _terminal;
				result = new(terminal.HasValue ? RecordingHeadAvailability.Terminal
					: count > 0 ? RecordingHeadAvailability.Active : RecordingHeadAvailability.Pending,
					count > 0 ? latest.Visit : null, latest.End, terminal);
			}
			Thread.MemoryBarrier();
			if (Volatile.Read(ref _version) == before) return result;
		}
		return new(RecordingHeadAvailability.Pending);
	}

	public RecordingPresentationVisit LookupPosition(long generation, AudioPresentationPosition position, int sampleRate)
	{
		if (position.Availability != AudioPresentationAvailability.Available)
			return new(position.Availability == AudioPresentationAvailability.Pending
				? RecordingHeadAvailability.Pending : RecordingHeadAvailability.Unavailable);
		if (sampleRate <= 0 || position.SourceFrame < 0 || position.FractionDenominator <= 0
			|| position.FractionNumerator < 0 || position.FractionNumerator >= position.FractionDenominator)
			throw new ArgumentOutOfRangeException(nameof(position));
		Int128 time = ((Int128)position.SourceFrame * position.FractionDenominator
			+ position.FractionNumerator) * TimeSpan.TicksPerSecond;
		Int128 scale = (Int128)sampleRate * position.FractionDenominator;
		for (int attempt = 0; attempt < 8; attempt++)
		{
			long before = Volatile.Read(ref _version);
			if ((before & 1) != 0) continue;
			RecordingPresentationVisit result = default;
			if (_valid && _generation == generation)
			{
				int first = _first, count = _count;
				if (_terminal is { } terminal && time >= (Int128)terminal.Time.Ticks * scale)
					result = new(RecordingHeadAvailability.Terminal);
				else for (int i = count - 1; i >= 0; i--)
				{
					Entry entry = _entries[(first + i) % _entries.Length];
					if (time < (Int128)entry.Visit.StartTime.Ticks * scale) continue;
					result = entry.End is TimeSpan end && time >= (Int128)end.Ticks * scale
						? new(RecordingHeadAvailability.Pending)
						: new(RecordingHeadAvailability.Active, entry.Visit, entry.End, position, sampleRate);
					break;
				}
			}
			Thread.MemoryBarrier();
			if (Volatile.Read(ref _version) == before) return result;
		}
		return new(RecordingHeadAvailability.Pending);
	}

	private static RecordingTarget Target(long generation, RootRowVisit visit, bool forward)
		=> new(visit.IsDataPattern ? RecordingTargetAvailability.Editable
			: RecordingTargetAvailability.NonEditable, generation, visit, forward, false);
}
