using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Samples;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleFlacConversionTests
{
	private static SampleConversionOption Option(SampleConversionEncoding encoding) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Encoding == encoding);

	private static SampleDefinition Import(int channels, float[] values, int rate = 44100) =>
		SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(rate, channels, values)));

	[TestCase(SampleConversionEncoding.FlacPcm8, 8, 0.1966)]
	[TestCase(SampleConversionEncoding.FlacPcm16, 16, 0.2239)]
	[TestCase(SampleConversionEncoding.FlacPcm24, 24, 0.4351)]
	public void InitialFlacEstimateScalesWithSourceRateChannelsAndPrecision(SampleConversionEncoding encoding, int bits,
		double medianRatio)
	{
		var option = Option(encoding);
		foreach (var (rate, channels) in new[] { (48000, 2), (22050, 1), (44100, 6) })
		{
			var pcm = new SamplePcmData(rate, channels, new float[channels]);
			var bitrate = option.InitialBitrate(pcm)!.Value;
			Assert.That(bitrate.Kind, Is.EqualTo(SampleConversionBitrateKind.Estimated));
			Assert.That(bitrate.BitsPerSecond, Is.EqualTo(rate * channels * bits * medianRatio).Within(0.001));
		}
		var wave = Option(SampleConversionEncoding.WavePcm16).InitialBitrate(new SamplePcmData(48000, 2, new float[2]))!.Value;
		Assert.That(wave.Kind, Is.EqualTo(SampleConversionBitrateKind.Nominal));
		Assert.That(wave.BitsPerSecond, Is.EqualTo(1536000));
	}

	[TestCase(8, 1, SampleConversionEncoding.FlacPcm8, SampleConversionEncoding.WavePcm8)]
	[TestCase(16, 2, SampleConversionEncoding.FlacPcm16, SampleConversionEncoding.WavePcm16)]
	[TestCase(24, 2, SampleConversionEncoding.FlacPcm24, SampleConversionEncoding.WavePcm24)]
	[TestCase(24, 6, SampleConversionEncoding.FlacPcm24, SampleConversionEncoding.WavePcm24)]
	public void FlacPreservesPreciselyTheSameQuantizedAudioAsWave(int bits, int channels,
		SampleConversionEncoding flac, SampleConversionEncoding wave)
	{
		// Include asymmetric saturation, positive/negative halfway values
		// and different waves per channel across multiple FLAC frames.
		const int frames = 8221;
		float[] values = new float[frames * channels];
		float halfStep = MathF.ScaleB(1f, -bits);
		float[] boundaries = [-2, -1, -0.5f, -3 * halfStep, -halfStep, halfStep, 3 * halfStep, 0.5f, 1, 2];
		for (int i = 0; i < values.Length; i++)
			values[i] = i < boundaries.Length ? boundaries[i] : MathF.Sin(i * 0.01f + (i % channels));
		var sample = Import(channels, values, 48000);
		var source = SampleHistoryPayload.Capture(sample);
		using var expected = SampleAudioCodec.PrepareConversion(source, Option(wave));
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(flac));
		Assert.That(candidate.Pcm.HasSameAudio(expected.Pcm), Is.True);
		Assert.That(candidate.IsBitExact, Is.False);
		Assert.That(candidate.IsFileBacked, Is.False);
		Assert.That(candidate.Option.InitialBitrate(source.Pcm)!.Value.Kind, Is.EqualTo(SampleConversionBitrateKind.Estimated));
		var bytes = candidate.Materialize("test.flac").Bytes.Span;
		Assert.That(bytes[..4].SequenceEqual("fLaC"u8), Is.True);
		ulong info = BinaryPrimitives.ReadUInt64BigEndian(bytes[18..]);
		Assert.That((int)((info >> 36) & 31) + 1, Is.EqualTo(bits));
		Assert.That((int)((info >> 41) & 7) + 1, Is.EqualTo(channels));
		Assert.That((int)(info >> 44), Is.EqualTo(48000));
		Assert.That(info & 0xFFFFFFFFFUL, Is.EqualTo((ulong)frames));
		Assert.That(SampleAudioCodec.Decode(bytes, "test.flac").HasSameAudio(candidate.Pcm), Is.True);
		Assert.That(candidate.ActualBitrate, Is.EqualTo(bytes.Length * 8.0 * 48000 / frames));
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
	}

	[TestCase(SampleConversionEncoding.FlacPcm8)]
	[TestCase(SampleConversionEncoding.FlacPcm16)]
	[TestCase(SampleConversionEncoding.FlacPcm24)]
	public void ExactlyRepresentableSourceIsExactAndRepeatedEncodingIsNoOp(SampleConversionEncoding encoding)
	{
		var sample = Import(1, [-1f, -0.5f, 0f, 0.5f, 127f / 128f]);
		var option = Option(encoding);
		using var first = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), option);
		Assert.That(first.IsBitExact, Is.True);
		Assert.That(first.IsIdenticalEncoding, Is.False);
		Assert.That(sample.ApplyConversion(first), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-converted.flac"));
		using var same = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), option);
		Assert.That(same.IsIdenticalEncoding, Is.True);
		Assert.That(sample.ApplyConversion(same), Is.False);
	}

	[Test]
	public void UnknownSizeSpoolsOnlyWhenActualCompressedOutputCrossesThreshold()
	{
		const int frames = 780000;
		float[] values = new float[frames];
		var option = Option(SampleConversionEncoding.FlacPcm24);
		var silence = Import(1, values);
		using (var small = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(silence), option))
		{
			Assert.That(small.ByteCount, Is.LessThan(SampleConversionCandidate.MemoryThresholdBytes));
			Assert.That(small.IsFileBacked, Is.False);
		}

		Random random = new(901);
		for (int i = 0; i < values.Length; i++)
			values[i] = random.Next(-8388608, 8388608) / 8388608f;
		var noise = Import(1, values);
		using var large = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(noise), option);
		Assert.That(large.ByteCount, Is.GreaterThan(SampleConversionCandidate.MemoryThresholdBytes));
		Assert.That(large.IsFileBacked, Is.True);
		Assert.That(large.IsBitExact, Is.True);
		string path = large.TemporaryPathForTesting!;
		Assert.That(large.Materialize("noise.flac").Bytes.Length, Is.EqualTo(large.ByteCount));
		large.Dispose();
		Assert.That(File.Exists(path), Is.False);
	}

	private sealed class CancelProgress(CancellationTokenSource cancellation, SampleConversionPhase phase) : IProgress<SampleConversionProgress>
	{
		public void Report(SampleConversionProgress value)
		{
			if (value.Phase == phase && value.Percent is > 0 and < 100) cancellation.Cancel();
		}
	}

	[TestCase(SampleConversionPhase.Encoding)]
	[TestCase(SampleConversionPhase.Decoding)]
	public void CancellationDuringEitherPhasePreventsPublication(SampleConversionPhase phase)
	{
		var sample = Import(1, new float[100000]);
		var source = SampleHistoryPayload.Capture(sample);
		using var cancellation = new CancellationTokenSource();
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.FlacPcm16),
			cancellation.Token, new CancelProgress(cancellation, phase)), Throws.TypeOf<OperationCanceledException>());
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
	}

	[Test]
	public void InvalidPrecisionInputsAndUnsupportedChannelCountDoNotProduceCandidates()
	{
		var option = Option(SampleConversionEncoding.FlacPcm24);
		var nonfinite = Import(1, [float.NaN]);
		Assert.That(() => SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(nonfinite), option),
			Throws.TypeOf<InvalidDataException>());
		var many = Import(9, new float[9]);
		Assert.That(option.SupportsSource(many.PcmData!), Is.False);
		Assert.That(() => SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(many), option),
			Throws.TypeOf<NotSupportedException>());
	}

	[Test]
	public void ConvertedFlacIsEligibleForCompressedDomainTrim()
	{
		var values = new float[20001];
		for (int i = 0; i < values.Length; i++) values[i] = MathF.Sin(i * 0.02f);
		var sample = Import(1, values);
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(SampleConversionEncoding.FlacPcm16));
		Assert.That(sample.ApplyConversion(candidate), Is.True);
		sample.Region = new(5000, 12000);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.Format, Does.Contain("FLAC"));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith(".flac"));
		var trimmed = sample.PcmData!;
		Assert.That(candidate.Pcm.HasSameAudioRange(trimmed, 5000 - preview.LeadingResidualFrames,
			12000 + preview.TrailingResidualFrames), Is.True);
	}
}
