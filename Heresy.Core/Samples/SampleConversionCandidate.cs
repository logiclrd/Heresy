using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Heresy.Core.Samples;

public enum SampleConversionEncoding
{
	WavePcm8, WavePcm16, WavePcm24, WavePcm32, WaveFloat32,
	FlacPcm8, FlacPcm16, FlacPcm24,
	AiffPcm8, AiffPcm16, AiffPcm24, AiffPcm32, AifcFloat32,
	VorbisQ0, VorbisQ1, VorbisQ2, VorbisQ3, VorbisQ4, VorbisQ5,
	VorbisQ6, VorbisQ7, VorbisQ8, VorbisQ9, VorbisQ10,
	Mp3V0, Mp3V1, Mp3V2, Mp3V3, Mp3V4, Mp3V5, Mp3V6, Mp3V7, Mp3V8, Mp3V9,
	Mp3Cbr,
}

public enum SampleConversionContainer { Wave, Flac, Aiff, Aifc, OggVorbis, Mp3 }

public enum SampleConversionPhase { Encoding, Decoding }

public enum SampleConversionBitrateMode { Vbr, Cbr }

public enum SampleConversionBitrateKind { Nominal, Estimated, Actual }

/// <summary>Bitrate in bits per second, with its provenance. Nominal rates
/// describe audio payload; measured rates include all container overhead.</summary>
public readonly record struct SampleConversionBitrate(double BitsPerSecond, SampleConversionBitrateKind Kind);

/// <summary>Local progress within one conversion phase. Null means the
/// codec cannot provide a determinate fraction for this phase.</summary>
public readonly record struct SampleConversionProgress(SampleConversionPhase Phase, int? Percent);

/// <summary>One concrete encoding setting. Nominal bitrate refers to audio
/// payload; actual candidate bitrate includes the container overhead.</summary>
public sealed record SampleConversionOption(SampleConversionEncoding Encoding, string Format,
	int BitsPerSample, bool IsFloat, int EncodingProgressPercent = 60,
	SampleConversionContainer Container = SampleConversionContainer.Wave, int? Quality = null,
	int? TargetBitrateKbps = null)
{
	// Approximate codec-specific work ratio; tune as additional encoders
	// are measured. It is a visual estimate, not an ETA.
	public (int Start, int End) ProgressRange(SampleConversionPhase phase)
	{
		int split = Math.Clamp(EncodingProgressPercent, 1, 99);
		return phase == SampleConversionPhase.Encoding ? (0, split) : (split, 100);
	}

	public int OverallProgress(SampleConversionProgress progress)
	{
		var (start, end) = ProgressRange(progress.Phase);
		return start + (end - start) * Math.Clamp(progress.Percent ?? 0, 0, 100) / 100;
	}

	// A concrete quality or target determines mode, not the current dialog view.
	// PCM and FLAC participate in both views without claiming constant bitrate.
	public SampleConversionBitrateMode? BitrateMode => TargetBitrateKbps.HasValue
		? SampleConversionBitrateMode.Cbr : Quality.HasValue ? SampleConversionBitrateMode.Vbr : null;

	public bool IsVisibleIn(SampleConversionBitrateMode mode) => BitrateMode is null || BitrateMode == mode;

	public bool IsLossy => Container is SampleConversionContainer.OggVorbis or SampleConversionContainer.Mp3;

	public string FileExtension => Container switch
	{
		SampleConversionContainer.Wave => ".wav",
		SampleConversionContainer.Flac => ".flac",
		SampleConversionContainer.Aiff => ".aiff",
		SampleConversionContainer.Aifc => ".aifc",
		SampleConversionContainer.OggVorbis => ".ogg",
		SampleConversionContainer.Mp3 => ".mp3",
		_ => throw new NotSupportedException("Unknown conversion container."),
	};

	public bool SupportsSource(SamplePcmData source) => Container switch
	{
		SampleConversionContainer.Flac => source.ChannelCount <= 8 && source.SampleRate <= 655350,
		SampleConversionContainer.Aiff or SampleConversionContainer.Aifc => source.ChannelCount <= short.MaxValue,
		SampleConversionContainer.OggVorbis => source.ChannelCount <= byte.MaxValue,
		SampleConversionContainer.Mp3 => TargetBitrateKbps is int target
			? SampleAudioCodec.SupportsMp3Cbr(source.SampleRate, source.ChannelCount, target)
			: SampleAudioCodec.SupportsMp3Geometry(source.SampleRate, source.ChannelCount),
		_ => true,
	};

	public SampleConversionBitrate? InitialBitrate(SamplePcmData source)
	{
		if (TargetBitrateKbps is int target)
			return new SampleConversionBitrate(target * 1000.0, SampleConversionBitrateKind.Nominal);
		long rawBitrate = checked((long)source.SampleRate * source.ChannelCount * BitsPerSample);
		return Container switch
		{
			SampleConversionContainer.Wave or SampleConversionContainer.Aiff or SampleConversionContainer.Aifc
				=> new SampleConversionBitrate(rawBitrate, SampleConversionBitrateKind.Nominal),
			// Per-depth median compressed/raw ratios from 5,436 audio
			// samples encoded with the reference FLAC encoder at level 5.
			// See docs/sample-conversion-design.md for the calibration.
			SampleConversionContainer.Flac => BitsPerSample switch
			{
				8 => new SampleConversionBitrate(rawBitrate * 0.1966, SampleConversionBitrateKind.Estimated),
				16 => new SampleConversionBitrate(rawBitrate * 0.2239, SampleConversionBitrateKind.Estimated),
				24 => new SampleConversionBitrate(rawBitrate * 0.4351, SampleConversionBitrateKind.Estimated),
				_ => null,
			},
			SampleConversionContainer.OggVorbis => Quality is int quality ? VorbisConversionBitrate.Estimate(source, quality) : null,
			SampleConversionContainer.Mp3 => Quality is int v ? Mp3ConversionBitrate.Estimate(source, v) : null,
			_ => null,
		};
	}
}

/// <summary>A prepared immutable, independently decoded conversion of the
/// full asset. Encoded data is privately owned by this disposable candidate
/// until the irreversible transaction materializes a new pending payload.</summary>
public sealed class SampleConversionCandidate : IDisposable
{
	public const int MemoryThresholdBytes = 2 * 1024 * 1024;
	private Stream? _encoding;
	internal SampleHistoryPayload Source { get; }
	public SampleConversionOption Option { get; }
	public SamplePcmData Pcm { get; }
	public long ByteCount { get; }
	public bool IsBitExact { get; }
	public bool IsIdenticalEncoding { get; }
	public bool IsFileBacked { get; }
	public double ActualBitrate => ByteCount * 8.0 * Pcm.SampleRate / Pcm.FrameCount;

	internal SampleConversionCandidate(SampleHistoryPayload source, SampleConversionOption option,
		SamplePcmData pcm, Stream encoding, bool isBitExact, bool isIdentical)
	{
		Source = source;
		Option = option;
		Pcm = pcm;
		_encoding = encoding;
		ByteCount = encoding.Length;
		IsBitExact = isBitExact;
		IsIdenticalEncoding = isIdentical;
		IsFileBacked = encoding is FileStream;
	}

	internal string? TemporaryPathForTesting => (_encoding as FileStream)?.Name;

	internal PendingSampleAsset Materialize(string name)
	{
		var stream = _encoding ?? throw new ObjectDisposedException(nameof(SampleConversionCandidate));
		byte[] bytes = new byte[checked((int)ByteCount)];
		stream.Position = 0;
		stream.ReadExactly(bytes);
		return PendingSampleAsset.TakeOwnership(name, bytes);
	}

	internal void VerifySource(SampleDefinition sample)
	{
		ObjectDisposedException.ThrowIf(_encoding is null, this);
		if (sample.Id != Source.Id || !ReferenceEquals(sample.PcmData, Source.Pcm)
			|| !ReferenceEquals(sample.RetainedEncoding ?? sample.PendingAsset, Source.Encoding))
			throw new InvalidOperationException("The Sample audio changed while preparing conversion. Try again.");
	}

	public void Dispose()
	{
		_encoding?.Dispose();
		_encoding = null;
	}
}
