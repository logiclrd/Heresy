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
public sealed class SampleMp3ConversionTests
{
	private static SampleConversionOption Option(int v) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Container == SampleConversionContainer.Mp3 && o.Quality == v);

	// Independent broadband, time-varying channels. Unlike periodic
	// tones alone, this signal cannot disguise a 529-frame offset.
	private static SampleDefinition Import(int rate, int channels, int frames)
	{
		var random = new Random(183217);
		float[] values = new float[frames * channels];
		float[] filter = new float[channels];
		for (int frame = 0; frame < frames; frame++)
			for (int channel = 0; channel < channels; channel++)
			{
				filter[channel] = 0.65f * filter[channel] + 0.35f * (2 * random.NextSingle() - 1);
				values[frame * channels + channel] = 0.65f * filter[channel];
			}
		return SampleDefinition.CreateImported((ObjectId)1U, "Noise", "noise.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(rate, channels, values)));
	}

	[Test]
	public void SettingsOnlyOfferMpegRatesAndOneOrTwoChannels()
	{
		var options = SampleAudioCodec.ConversionOptions.Where(o => o.Container == SampleConversionContainer.Mp3).ToArray();
		Assert.That(options.Select(o => o.Quality), Is.EqualTo(Enumerable.Range(0, 10).Reverse().Select(v => (int?)v)));
		Assert.That(options.Select(o => o.IsLossy), Is.All.True);
		var stereo = new SamplePcmData(44100, 2, [0f, 0f]);
		Assert.That(options.Select(o => o.InitialBitrate(stereo)!.Value.Kind), Is.All.EqualTo(SampleConversionBitrateKind.Estimated));
		Assert.That(options.Select(o => o.InitialBitrate(stereo)!.Value.BitsPerSecond), Is.Ordered);
		Assert.That(Option(4).InitialBitrate(new SamplePcmData(22050, 1, [0f])), Is.Null);
		Assert.That(Option(4).SupportsSource(new SamplePcmData(96000, 2, [0f, 0f])), Is.False);
		Assert.That(Option(4).SupportsSource(new SamplePcmData(44000, 1, [0f])), Is.False);
		Assert.That(Option(4).SupportsSource(new SamplePcmData(44100, 3, [0f, 0f, 0f])), Is.False);
	}

	[TestCase(0)]
	[TestCase(1)]
	[TestCase(2)]
	[TestCase(3)]
	[TestCase(4)]
	[TestCase(5)]
	[TestCase(6)]
	[TestCase(7)]
	[TestCase(8)]
	[TestCase(9)]
	public void EveryQualityHasNativeLameTagAndExactTimeline(int v)
	{
		var sample = Import(44100, 2, 16017);
		var source = SampleHistoryPayload.Capture(sample);
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(v));
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(source.Pcm.FrameCount));
		Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(2));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(44100));
		Assert.That(candidate.IsBitExact, Is.False);
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
		var bytes = candidate.Materialize("result.mp3").Bytes.Span;
		var (tagLength, count, delay, padding, samplesPerFrame) = ReadTag(bytes, 44100, 2);
		Assert.That(delay, Is.EqualTo(576));
		Assert.That(padding, Is.GreaterThanOrEqualTo(529));
		Assert.That(count * samplesPerFrame - delay - padding, Is.EqualTo(16017));
		Assert.That(candidate.ActualBitrate, Is.EqualTo(bytes.Length * 8.0 * 44100 / 16017));
		// Decode the raw MPEG audio separately without any metadata.
		// The ordinary import path must expose precisely the corrected
		// slice, not merely another slice of the same frame count.
		var raw = SampleAudioCodec.Decode(bytes[tagLength..], "raw.mp3");
		Assert.That(raw.FrameCount, Is.EqualTo(count * samplesPerFrame));
		Assert.That(raw.Slice(delay + 529, raw.FrameCount - padding + 529).HasSameAudio(candidate.Pcm), Is.True);
		Assert.That(SampleAudioCodec.Decode(bytes, "result.mp3").HasSameAudio(candidate.Pcm), Is.True);
	}

	private static (int TagLength, int Count, int Delay, int Padding, int SamplesPerFrame)
		ReadTag(ReadOnlySpan<byte> bytes, int rate, int channels)
	{
		Assert.That(bytes[0], Is.EqualTo(255));
		int version = (bytes[1] >> 3) & 3;
		int[] bitrates = version == 3
			? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
			: [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
		int length = (version == 3 ? 144000 : 72000) * bitrates[bytes[2] >> 4] / rate + ((bytes[2] >> 1) & 1);
		int xing = 4 + (version == 3 ? (channels == 1 ? 17 : 32) : (channels == 1 ? 9 : 17));
		Assert.That(bytes.Slice(xing, 4).ToArray(), Is.EqualTo("Xing"u8.ToArray()));
		uint flags = BinaryPrimitives.ReadUInt32BigEndian(bytes[(xing + 4)..]);
		int count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes[(xing + 8)..]));
		int lame = xing + 12 + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
		Assert.That(bytes.Slice(lame, 4).ToArray(), Is.EqualTo("LAME"u8.ToArray()));
		int delay = (bytes[lame + 21] << 4) | (bytes[lame + 22] >> 4);
		int padding = ((bytes[lame + 22] & 15) << 8) | bytes[lame + 23];
		return (length, count, delay, padding, version == 3 ? 1152 : 576);
	}

	[TestCase(8000, 1, 1)]
	[TestCase(11025, 2, 17)]
	[TestCase(12000, 1, 4001)]
	[TestCase(16000, 2, 17)]
	[TestCase(22050, 1, 8193)]
	[TestCase(24000, 2, 4001)]
	[TestCase(32000, 1, 8193)]
	[TestCase(44100, 2, 1)]
	[TestCase(48000, 1, 16017)]
	public void ShortOddAndNativeMpegRatesKeepExactLength(int rate, int channels, int frames)
	{
		var source = SampleHistoryPayload.Capture(Import(rate, channels, frames));
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(2));
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(frames));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(rate));
		Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(channels));
		var (_, count, delay, padding, samplesPerFrame) = ReadTag(candidate.Materialize("result.mp3").Bytes.Span, rate, channels);
		Assert.That(count * samplesPerFrame - delay - padding, Is.EqualTo(frames));
	}

	[TestCase(44100, 2)]
	[TestCase(22050, 1)]
	[TestCase(8000, 2)]
	public void NativeConversionPreservesZeroLagAndChannelIdentity(int rate, int channels)
	{
		const int frames = 32017;
		var source = SampleHistoryPayload.Capture(Import(rate, channels, frames));
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(0));
		for (int channel = 0; channel < channels; channel++)
		{
			double Correlation(int lag, int decodedChannel)
			{
				double dot = 0, aEnergy = 0, bEnergy = 0;
				for (int frame = 2048; frame < frames - 2048; frame++)
				{
					double a = source.Pcm.GetSample(frame, channel);
					double b = candidate.Pcm.GetSample(frame + lag, decodedChannel);
					dot += a * b;
					aEnergy += a * a;
					bEnergy += b * b;
				}
				return dot / Math.Sqrt(aEnergy * bEnergy);
			}
			double zero = Correlation(0, channel);
			Assert.That(zero, Is.GreaterThan(0.8), "the decoded waveform must agree at its original frame coordinates");
			foreach (int lag in new[] { -529, -2, -1, 1, 2, 529 })
				Assert.That(zero, Is.GreaterThan(Correlation(lag, channel)), $"lag {lag} must not align better than zero");
			if (channels == 2) Assert.That(zero, Is.GreaterThan(Correlation(0, 1 - channel)));
		}
	}

	[Test]
	public void ConvertedMp3CanBeTrimmedWithoutReencodingAndWithoutChangingExposedBits()
	{
		var sample = Import(44100, 2, 100003);
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(2));
		Assert.That(sample.ApplyConversion(candidate), Is.True);
		var original = candidate.Pcm;
		sample.Region = new(24019, 72011);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.CanRemoveFrames, Is.True);
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith(".mp3"));
		Assert.That(sample.PcmData!.HasSameAudio(original.Slice(24019 - preview.LeadingResidualFrames,
			72011 + preview.TrailingResidualFrames)), Is.True);
		Assert.That(SampleAudioCodec.Decode(sample.PendingAsset.Bytes.Span, "trim.mp3").HasSameAudio(sample.PcmData!), Is.True);
	}

	private sealed class CallbackProgress(Action<SampleConversionProgress> callback) : IProgress<SampleConversionProgress>
	{
		public void Report(SampleConversionProgress value) => callback(value);
	}

	[TestCase(SampleConversionPhase.Encoding)]
	[TestCase(SampleConversionPhase.Decoding)]
	public void CancellationDuringEitherPhaseLeavesTheOriginalImmutable(SampleConversionPhase phase)
	{
		var sample = Import(44100, 2, 65537);
		var source = SampleHistoryPayload.Capture(sample);
		using var cancel = new CancellationTokenSource();
		var progress = new CallbackProgress(p =>
		{
			if (p.Phase == phase && p.Percent is > 0 and < 100) cancel.Cancel();
		});
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Option(2), cancel.Token, progress),
			Throws.TypeOf<OperationCanceledException>());
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
		Assert.That(sample.PendingAsset, Is.SameAs(source.Encoding));
	}

	[Test]
	public void NonFiniteInputIsRejected()
	{
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(44100, 1, [0f, float.NaN, 0f])));
		Assert.That(() => SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(2)),
			Throws.TypeOf<InvalidDataException>());
	}

	[Test]
	public void LargeEncodedMp3UsesPrivateSpoolAndDisposesIt()
	{
		const int frames = 3200000, channels = 2;
		var random = new Random(1212);
		float[] data = new float[frames * channels];
		for (int i = 0; i < data.Length; i++) data[i] = random.NextSingle() * 1.5f - 0.75f;
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Noise", "noise.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(44100, channels, data)));
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(0));
		Assert.That(candidate.ByteCount, Is.GreaterThan(SampleConversionCandidate.MemoryThresholdBytes));
		Assert.That(candidate.IsFileBacked, Is.True);
		string path = candidate.TemporaryPathForTesting!;
		Assert.That(candidate.Materialize("large.mp3").Bytes.Length, Is.EqualTo(candidate.ByteCount));
		candidate.Dispose();
		Assert.That(File.Exists(path), Is.False);
	}
}
