using System;
using System.Threading;

namespace Heresy.Render.Realtime;

public enum AudioPresentationAvailability { Unavailable, Pending, Available }

/// <summary>Position in the attached source's own PCM, not a physical
/// speaker/device-loopback measurement. The fractional source frame is
/// rational so the eventual musical midpoint comparison need not round.</summary>
public readonly record struct AudioPresentationPosition(
	AudioPresentationAvailability Availability, long SourceFrame = 0,
	long FractionNumerator = 0, long FractionDenominator = 1);

/// <summary>Opt-in to the output producer's bounded presentation ledger.
/// The logical source is rendered once per output frame after attachment,
/// including when mixed with fading predecessors or independent lanes.</summary>
public interface IAudioPresentationClockSource : IAudioOutputSource
{
	bool TracksPresentation => true;
}

/// <summary>Resolve an ingress Stopwatch timestamp in the exact currently
/// attached source. Pending needs later queue observations; unavailable
/// denotes missing, invalidated, or discontinuous evidence.</summary>
public interface IAudioPresentationClockSession
{
	AudioPresentationPosition LookupPresentation(IAudioOutputSource source, long timestamp);
	AudioPresentationPosition LookupLatestPresentation(IAudioOutputSource source);
}

/// <summary>
/// Single PCM producer writes observations of successful output submission
/// and subsequent queue consumption. Readers neither query the device nor
/// use dispatch time. Bounded seqlock history; no per-observation allocation.
/// The estimate interpolates between observed source-frame frontiers, not
/// between generated row positions and not beyond an observed frontier.
/// </summary>
internal sealed class OutputPresentationClock
{
	private readonly record struct Sample(long Timestamp, long Consumed,
		long Queued, long Continuity, bool Valid, bool Continuous);
	private readonly Sample[] _samples;
	private readonly long _maximumObservationGap;
	private IAudioOutputSource? _source;
	private long _origin;
	private long _version;
	private int _first, _count;
	private bool _ambiguous;

	internal OutputPresentationClock(long frequency, int capacity = 4096)
	{
		if (frequency <= 0 || capacity < 2)
			throw new ArgumentOutOfRangeException(nameof(frequency));
		_samples = new Sample[capacity];
		_maximumObservationGap = Math.Max(1, frequency / 4);
	}

	internal bool HasAttachment => _source is not null; // producer only
	private int Index(int offset) => (_first + offset) % _samples.Length;

	internal void Attach(IAudioOutputSource? source, long submitted)
	{
		Interlocked.Increment(ref _version);
		_source = source is IAudioPresentationClockSource { TracksPresentation: true }
			? source : null;
		_origin = submitted;
		_first = _count = 0;
		_ambiguous = false;
		Interlocked.Increment(ref _version);
	}

	internal void Observe(long timestamp, long submitted, long queued,
		long continuity, bool running)
	{
		if (_source is null)
			return;
		Interlocked.Increment(ref _version);
		try
		{
			long consumed = submitted - queued;
			bool valid = running && queued > 0 && queued <= submitted;
			bool continuous = false;
			if (_count != 0)
			{
				Sample previous = _samples[Index(_count - 1)];
				if (timestamp <= previous.Timestamp)
				{
					// Never revise an already observable timestamp. A
					// contradictory observation breaks the next interval.
					_ambiguous |= timestamp != previous.Timestamp
						|| consumed != previous.Consumed || valid != previous.Valid
						|| continuity != previous.Continuity;
					return;
				}
				continuous = !_ambiguous && valid && previous.Valid
					&& continuity == previous.Continuity
					&& timestamp - previous.Timestamp <= _maximumObservationGap
					&& consumed >= previous.Consumed
					// If the previous queue could have entirely drained
					// before refill, continuous consumption is not proven.
					&& consumed - previous.Consumed < previous.Queued;
			}
			_ambiguous = false;
			Sample sample = new(timestamp, consumed, queued, continuity, valid, continuous);
			if (_count == _samples.Length)
			{
				_samples[_first] = sample;
				_first = (_first + 1) % _samples.Length;
			}
			else
				_samples[Index(_count++)] = sample;
		}
		finally { Interlocked.Increment(ref _version); }
	}

	internal AudioPresentationPosition Lookup(IAudioOutputSource source, long timestamp)
		=> LookupOrLatest(source, timestamp);

	/// <summary>Latest actual, valid consumption observation. A display
	/// can follow this frontier without asking about a future timestamp or
	/// extrapolating presentation time beyond the native queue evidence.</summary>
	internal AudioPresentationPosition LookupLatest(IAudioOutputSource source)
		=> LookupOrLatest(source, null);

	private AudioPresentationPosition LookupOrLatest(IAudioOutputSource source, long? timestamp)
	{
		for (int attempt = 0; attempt < 8; attempt++)
		{
			long version = Volatile.Read(ref _version);
			if ((version & 1) != 0) continue;
			var result = LookupSnapshot(source, timestamp);
			Thread.MemoryBarrier();
			if (Volatile.Read(ref _version) == version)
				return result;
		}
		return new(AudioPresentationAvailability.Pending);
	}

	private AudioPresentationPosition LookupSnapshot(IAudioOutputSource source, long? ingress)
	{
		if (!ReferenceEquals(source, _source))
			return default;
		int first = _first, count = _count;
		long origin = _origin;
		if (count == 0) return new(AudioPresentationAvailability.Pending);
		Sample At(int i) => _samples[(first + i) % _samples.Length];
		long timestamp = ingress ?? At(count - 1).Timestamp;
		if (timestamp < At(0).Timestamp) return default;
		if (timestamp > At(count - 1).Timestamp)
			return new(AudioPresentationAvailability.Pending);
		// Find the first observed frontier at/after ingress.
		int lo = 0, hi = count - 1;
		while (lo < hi)
		{
			int mid = lo + (hi - lo) / 2;
			if (At(mid).Timestamp < timestamp) lo = mid + 1;
			else hi = mid;
		}
		Sample right = At(lo);
		if (!right.Valid) return default;
		if (timestamp == right.Timestamp)
			return right.Consumed >= origin
				? new(AudioPresentationAvailability.Available, right.Consumed - origin)
				: default;
		if (lo == 0 || !right.Continuous) return default;
		Sample left = At(lo - 1);
		long span = right.Timestamp - left.Timestamp;
		long elapsed = timestamp - left.Timestamp;
		long frames = right.Consumed - left.Consumed;
		// Guard a racing read before the outer sequence check. No
		// speculative division or out-of-range result may throw.
		if (span <= 0 || elapsed < 0 || elapsed >= span || frames < 0)
			return default;
		Int128 offset = (Int128)frames * elapsed;
		Int128 whole = (Int128)left.Consumed - origin + offset / span;
		if (whole < 0 || whole > long.MaxValue) return default;
		return new(AudioPresentationAvailability.Available, (long)whole,
			(long)(offset % span), span);
	}
}
