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
public sealed class SampleVorbisConversionTests
{
	private static SampleConversionOption Option(int quality) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Container == SampleConversionContainer.OggVorbis && o.Quality == quality);

	private static SampleDefinition Import(int rate, int channels, int frames)
	{
		float[] values = new float[channels * frames];
		for (int i = 0; i < frames; i++)
			for (int c = 0; c < channels; c++)
				values[i * channels + c] = (float)(0.35 * Math.Sin(2 * Math.PI * (330 + 180 * c) * i / rate)
					+ ((i % 7001) == 100 ? 0.4 : 0));
		return SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(rate, channels, values)));
	}

	[Test]
	public void AllQualitySettingsAdvertisedAndEstimatesTrackReferenceModes()
	{
		var options = SampleAudioCodec.ConversionOptions.Where(o => o.Container == SampleConversionContainer.OggVorbis).ToArray();
		Assert.That(options.Select(o => o.Quality), Is.EqualTo(Enumerable.Range(0, 11).Select(q => (int?)q)));
		var stereo = new SamplePcmData(44100, 2, [0f, 0f]);
		Assert.That(options.Select(o => o.InitialBitrate(stereo)!.Value.BitsPerSecond),
			Is.EqualTo(new double[] { 64000, 80000, 96000, 112000, 128000, 160000, 192000, 224000, 256000, 320000, 500000 }));
		Assert.That(options.Select(o => o.InitialBitrate(stereo)!.Value.Kind), Is.All.EqualTo(SampleConversionBitrateKind.Estimated));
		Assert.That(options.Select(o => o.IsLossy), Is.All.True);
		Assert.That(Option(5).InitialBitrate(new SamplePcmData(48000, 1, [0f]))!.Value.BitsPerSecond, Is.EqualTo(96000));
		Assert.That(Option(5).InitialBitrate(new SamplePcmData(96000, 1, [0f])), Is.Null);
		Assert.That(Option(5).SupportsSource(new SamplePcmData(44100, 256, new float[256])), Is.False);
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
	[TestCase(10)]
	public void EveryQualityUsesActualRequestedCodecAndFullOriginalTimeline(int quality)
	{
		var sample = Import(44100, 2, 16017);
		var source = SampleHistoryPayload.Capture(sample);
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(quality));
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(source.Pcm.FrameCount));
		Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(2));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(44100));
		Assert.That(candidate.IsBitExact, Is.False);
		Assert.That(candidate.IsIdenticalEncoding, Is.False);
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
		var bytes = candidate.Materialize("result.ogg").Bytes.Span;
		Assert.That(bytes[..4].ToArray(), Is.EqualTo("OggS"u8.ToArray()));
		// BOS page contains the 30-byte identification header after its
		// one lace. Verify the native quality-dependent nominal bitrate.
		int nominal = BinaryPrimitives.ReadInt32LittleEndian(bytes[48..]);
		Assert.That(nominal, Is.EqualTo(Option(quality).InitialBitrate(source.Pcm)!.Value.BitsPerSecond).Within(1000));
		Assert.That(SampleAudioCodec.Decode(bytes, "result.ogg").HasSameAudio(candidate.Pcm), Is.True);
		Assert.That(candidate.ActualBitrate, Is.EqualTo(bytes.Length * 8.0 * 44100 / 16017));
		AssertZeroOriginAndEos(bytes, 16017);
	}

	private static void AssertZeroOriginAndEos(ReadOnlySpan<byte> bytes, long frames)
	{
		int packets = 0;
		uint sequence = 0;
		for (int pos = 0; pos < bytes.Length;)
		{
			int count = bytes[pos + 26], length = 27 + count, before = packets;
			var laces = bytes.Slice(pos + 27, count);
			foreach (byte lace in laces)
			{
				length += lace;
				if (lace < 255) packets++;
			}
			var page = bytes.Slice(pos, length);
			long granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
			Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(page[18..]), Is.EqualTo(sequence++));
			if (before < 4 && packets >= 4)
			{
				Assert.That(packets, Is.EqualTo(4));
				Assert.That(granule, Is.Zero, "warm-up only, exact zero origin");
			}
			if (pos + length == bytes.Length)
			{
				Assert.That(page[5] & 4, Is.EqualTo(4));
				Assert.That(granule, Is.EqualTo(frames));
			}
			pos += length;
		}
	}

	[TestCase(8000, 1, 1)]
	[TestCase(44100, 2, 4)]
	[TestCase(48000, 1, 17)]
	[TestCase(22050, 3, 4001)]
	[TestCase(44100, 6, 8193)]
	[TestCase(96000, 2, 19001)]
	public void ShortOddAndMultichannelAssetsRetainNativeFormatAndLength(int rate, int channels, int frames)
	{
		var sample = Import(rate, channels, frames);
		var source = SampleHistoryPayload.Capture(sample);
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(5));
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(frames));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(rate));
		Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(channels));
		AssertZeroOriginAndEos(candidate.Materialize("result.ogg").Bytes.Span, frames);
	}

	[Test]
	public void MixedWindowSignalPreservesAlignmentAndChannelOrder()
	{
		const int rate = 44100, frames = 44107, channels = 3;
		var sample = Import(rate, channels, frames);
		var source = SampleHistoryPayload.Capture(sample);
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(8));
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(frames));
		// Distinct smooth tones plus transients exercise short/long block
		// transitions. Check zero-lag agreement and channel identity
		// numerically rather than demanding lossless PCM.
		for (int c = 0; c < channels; c++)
		{
			double dot = 0, energy = 0, decodedEnergy = 0;
			for (long frame = 0; frame < frames; frame++)
			{
				double a = source.Pcm.GetSample(frame, c), b = candidate.Pcm.GetSample(frame, c);
				dot += a * b;
				energy += a * a;
				decodedEnergy += b * b;
			}
			Assert.That(dot / Math.Sqrt(energy * decodedEnergy), Is.GreaterThan(0.95));
		}
	}

	private sealed class CallbackProgress(Action<SampleConversionProgress> callback) : IProgress<SampleConversionProgress>
	{
		public void Report(SampleConversionProgress value) => callback(value);
	}

	[TestCase(SampleConversionPhase.Encoding)]
	[TestCase(SampleConversionPhase.Decoding)]
	public void CancellationDuringEitherPhasePreventsPublication(SampleConversionPhase phase)
	{
		var sample = Import(44100, 2, 65537);
		var source = SampleHistoryPayload.Capture(sample);
		using var cancellation = new CancellationTokenSource();
		var progress = new CallbackProgress(p =>
		{
			if (p.Phase == phase && p.Percent is > 0 and < 100) cancellation.Cancel();
		});
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Option(4), cancellation.Token, progress),
			Throws.TypeOf<OperationCanceledException>());
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
		Assert.That(sample.PendingAsset, Is.SameAs(source.Encoding));
	}

	[Test]
	public void LargeEncodedVorbisCandidateSpoolsAndDeletesPrivateFile()
	{
		const int frames = 3000000, channels = 2;
		float[] values = new float[frames * channels];
		Random random = new(7654321);
		for (int i = 0; i < values.Length; i++) values[i] = random.NextSingle() * 1.5f - 0.75f;
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Noise", "noise.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(44100, channels, values)));
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(10));
		Assert.That(candidate.ByteCount, Is.GreaterThan(SampleConversionCandidate.MemoryThresholdBytes));
		Assert.That(candidate.IsFileBacked, Is.True);
		string path = candidate.TemporaryPathForTesting!;
		Assert.That(candidate.Materialize("large.ogg").Bytes.Length, Is.EqualTo(candidate.ByteCount));
		candidate.Dispose();
		Assert.That(File.Exists(path), Is.False);
	}

	[Test]
	public void NonFiniteInputIsRejectedRatherThanPublished()
	{
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(44100, 1, [0f, float.NaN, 0f])));
		Assert.That(() => SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(4)),
			Throws.TypeOf<InvalidDataException>());
	}
}
