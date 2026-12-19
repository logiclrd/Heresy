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
public sealed class SampleAiffConversionTests
{
	private static SampleConversionOption Option(SampleConversionEncoding encoding) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Encoding == encoding);

	private static SampleDefinition Import(int channels, float[] values, int rate = 44100) =>
		SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(rate, channels, values)));

	[TestCase(8, 1, SampleConversionEncoding.AiffPcm8, SampleConversionEncoding.WavePcm8)]
	[TestCase(8, 3, SampleConversionEncoding.AiffPcm8, SampleConversionEncoding.WavePcm8)]
	[TestCase(16, 2, SampleConversionEncoding.AiffPcm16, SampleConversionEncoding.WavePcm16)]
	[TestCase(24, 1, SampleConversionEncoding.AiffPcm24, SampleConversionEncoding.WavePcm24)]
	[TestCase(24, 3, SampleConversionEncoding.AiffPcm24, SampleConversionEncoding.WavePcm24)]
	[TestCase(32, 2, SampleConversionEncoding.AiffPcm32, SampleConversionEncoding.WavePcm32)]
	public void IntegerAiffMatchesWaveQuantizationWithSignedBigEndianPayload(int bits, int channels,
		SampleConversionEncoding aiff, SampleConversionEncoding wave)
	{
		const int frames = 11;
		float tiny = MathF.ScaleB(1f, -bits);
		float[] boundaries = [-2f, -1f, -0.5f, -3 * tiny, -tiny, tiny, 3 * tiny, 0.5f, 1f, 2f, 0.1234567f];
		float[] samples = new float[frames * channels];
		for (int i = 0; i < samples.Length; i++)
			samples[i] = i < boundaries.Length ? boundaries[i] : MathF.Sin(i * 0.32f);

		var sample = Import(channels, samples);
		var source = SampleHistoryPayload.Capture(sample);
		var option = Option(aiff);
		using var expected = SampleAudioCodec.PrepareConversion(source, Option(wave));
		using var candidate = SampleAudioCodec.PrepareConversion(source, option);
		Assert.That(option.FileExtension, Is.EqualTo(".aiff"));
		Assert.That(option.InitialBitrate(source.Pcm)!.Value.Kind, Is.EqualTo(SampleConversionBitrateKind.Nominal));
		Assert.That(option.InitialBitrate(source.Pcm)!.Value.BitsPerSecond, Is.EqualTo(44100 * channels * bits));
		Assert.That(candidate.Pcm.HasSameAudio(expected.Pcm), Is.True);
		Assert.That(candidate.IsBitExact, Is.False);
		Assert.That(candidate.IsFileBacked, Is.False);

		var bytes = candidate.Materialize("test.aiff").Bytes.Span;
		int sampleBytes = bits / 8, dataSize = samples.Length * sampleBytes;
		int pad = dataSize & 1;
		Assert.That(bytes.Length, Is.EqualTo(54 + dataSize + pad));
		Assert.That(candidate.ByteCount, Is.EqualTo(bytes.Length));
		Assert.That(bytes[..4].SequenceEqual("FORM"u8), Is.True);
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]), Is.EqualTo((uint)(bytes.Length - 8)));
		Assert.That(bytes[8..16].SequenceEqual("AIFFCOMM"u8), Is.True);
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]), Is.EqualTo(18U));
		Assert.That(BinaryPrimitives.ReadUInt16BigEndian(bytes[20..]), Is.EqualTo(channels));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[22..]), Is.EqualTo((uint)frames));
		Assert.That(BinaryPrimitives.ReadUInt16BigEndian(bytes[26..]), Is.EqualTo(bits));
		// The independent, known IEEE extended representation of 44100.
		Assert.That(bytes[28..38].ToArray(), Is.EqualTo(Convert.FromHexString("400EAC44000000000000")));
		Assert.That(bytes[38..42].SequenceEqual("SSND"u8), Is.True);
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[42..]), Is.EqualTo((uint)(8 + dataSize)));
		Assert.That(BinaryPrimitives.ReadUInt64BigEndian(bytes[46..]), Is.Zero);
		if (pad != 0) Assert.That(bytes[^1], Is.Zero);

		// WAVE's native little-endian payload is an independently placed
		// reference; AIFF is its byte reversal (or signed 8-bit rebias).
		var waveBytes = expected.Materialize("reference.wav").Bytes.Span[68..];
		var aiffBytes = bytes[54..];
		for (int i = 0; i < samples.Length; i++)
			for (int k = 0; k < sampleBytes; k++)
			{
				byte value = waveBytes[i * sampleBytes + sampleBytes - 1 - k];
				if (bits == 8) value ^= 128;
				Assert.That(aiffBytes[i * sampleBytes + k], Is.EqualTo(value));
			}
		Assert.That(SampleAudioCodec.Decode(bytes, "test.aiff").HasSameAudio(expected.Pcm), Is.True);
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
	}

	[Test]
	public void FloatAifcHasCanonicalChunksAndPreservesEveryFloatBit()
	{
		int[] bits = [unchecked((int)0x80000000), 0, 0x7F800000, unchecked((int)0xFF800000),
			unchecked((int)0xFFC12345), 0x00000001, 0x3DFCD6DE, unchecked((int)0xC0100000)];
		var sample = Import(2, bits.Select(BitConverter.Int32BitsToSingle).ToArray(), 48000);
		var source = SampleHistoryPayload.Capture(sample);
		var option = Option(SampleConversionEncoding.AifcFloat32);
		using var candidate = SampleAudioCodec.PrepareConversion(source, option);
		Assert.That(candidate.IsBitExact, Is.True);
		Assert.That(candidate.IsIdenticalEncoding, Is.False);
		Assert.That(option.FileExtension, Is.EqualTo(".aifc"));
		Assert.That(option.InitialBitrate(source.Pcm)!.Value.Kind, Is.EqualTo(SampleConversionBitrateKind.Nominal));
		Assert.That(candidate.Pcm.HasSameAudio(source.Pcm), Is.True);
		var bytes = candidate.Materialize("test.aifc").Bytes.Span;
		Assert.That(bytes.Length, Is.EqualTo(92 + bits.Length * 4));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]), Is.EqualTo((uint)(bytes.Length - 8)));
		Assert.That(bytes[8..16].SequenceEqual("AIFCFVER"u8), Is.True);
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]), Is.EqualTo(4U));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]), Is.EqualTo(0xA2805140U));
		Assert.That(bytes[24..28].SequenceEqual("COMM"u8), Is.True);
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[28..]), Is.EqualTo(44U));
		Assert.That(BinaryPrimitives.ReadUInt16BigEndian(bytes[32..]), Is.EqualTo(2));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[34..]), Is.EqualTo(4U));
		Assert.That(BinaryPrimitives.ReadUInt16BigEndian(bytes[38..]), Is.EqualTo(32));
		Assert.That(bytes[40..50].ToArray(), Is.EqualTo(Convert.FromHexString("400EBB80000000000000")));
		Assert.That(bytes[50..54].SequenceEqual("fl32"u8), Is.True);
		Assert.That(bytes[54], Is.EqualTo(21));
		Assert.That(bytes[55..76].SequenceEqual("32-bit floating point"u8), Is.True);
		Assert.That(bytes[76..80].SequenceEqual("SSND"u8), Is.True);
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[80..]), Is.EqualTo((uint)(8 + bits.Length * 4)));
		Assert.That(BinaryPrimitives.ReadUInt64BigEndian(bytes[84..]), Is.Zero);
		for (int i = 0; i < bits.Length; i++)
			Assert.That(BinaryPrimitives.ReadInt32BigEndian(bytes[(92 + i * 4)..]), Is.EqualTo(bits[i]));
		Assert.That(SampleAudioCodec.Decode(bytes, "test.aifc").HasSameAudio(source.Pcm), Is.True);
	}

	[TestCase(1)]
	[TestCase(8000)]
	[TestCase(12345)]
	[TestCase(192000)]
	[TestCase(384000)]
	public void PositiveIntegralRateRoundTripsWithoutExtendedFloatRounding(int rate)
	{
		var sample = Import(1, [0.25f, -0.5f], rate);
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Option(SampleConversionEncoding.AiffPcm16));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(rate));
		Assert.That(candidate.IsBitExact, Is.True);
	}

	[TestCase(SampleConversionEncoding.AiffPcm8, ".aiff", 1)]
	[TestCase(SampleConversionEncoding.AiffPcm16, ".aiff", 2)]
	[TestCase(SampleConversionEncoding.AiffPcm24, ".aiff", 3)]
	[TestCase(SampleConversionEncoding.AiffPcm32, ".aiff", 4)]
	[TestCase(SampleConversionEncoding.AifcFloat32, ".aifc", 4)]
	public void RepeatedEncodingIsNoOpAndTrimPreservesContainer(SampleConversionEncoding encoding, string extension, int width)
	{
		var sample = Import(1, [-0.9876f, -0.5f, 0.1234567f, 0.5f, 0.9f]);
		var option = Option(encoding);
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), option);
		Assert.That(sample.ApplyConversion(candidate), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-converted" + extension));
		using var same = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), option);
		Assert.That(same.IsIdenticalEncoding, Is.True);
		Assert.That(sample.ApplyConversion(same), Is.False);

		sample.Region = new(1, 4);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.CanRemoveFrames, Is.True);
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.LeadingResidualFrames, Is.Zero);
		Assert.That(preview.TrailingResidualFrames, Is.Zero);
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith(extension));
		Assert.That(candidate.Pcm.HasSameAudioRange(sample.PcmData!, 1, 4), Is.True);
		var bytes = sample.PendingAsset.Bytes.Span;
		int headerSize = option.IsFloat ? 92 : 54;
		int payload = 3 * width;
		Assert.That(bytes.Length, Is.EqualTo(headerSize + payload + (payload & 1)));
		Assert.That(bytes.Length, Is.EqualTo(preview.ByteCount));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes[(headerSize - 12)..]), Is.EqualTo((uint)(payload + 8)));
		if ((payload & 1) != 0) Assert.That(bytes[^1], Is.Zero);
	}

	private sealed class CancelProgress(CancellationTokenSource cancellation, SampleConversionPhase phase) : IProgress<SampleConversionProgress>
	{
		public void Report(SampleConversionProgress value)
		{
			if (value.Phase == phase && value.Percent is > 0 and < 100) cancellation.Cancel();
		}
	}

	[TestCase(SampleConversionEncoding.AiffPcm24, SampleConversionPhase.Encoding)]
	[TestCase(SampleConversionEncoding.AiffPcm24, SampleConversionPhase.Decoding)]
	[TestCase(SampleConversionEncoding.AifcFloat32, SampleConversionPhase.Encoding)]
	[TestCase(SampleConversionEncoding.AifcFloat32, SampleConversionPhase.Decoding)]
	public void CancellationDuringEitherPhasePreventsPublication(SampleConversionEncoding encoding, SampleConversionPhase phase)
	{
		var sample = Import(1, new float[100000]);
		var source = SampleHistoryPayload.Capture(sample);
		using var cancellation = new CancellationTokenSource();
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Option(encoding),
			cancellation.Token, new CancelProgress(cancellation, phase)), Throws.TypeOf<OperationCanceledException>());
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
	}

	[Test]
	public void IntegerAiffRejectsNonFiniteInput()
	{
		var source = SampleHistoryPayload.Capture(Import(1, [float.NaN]));
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.AiffPcm16)),
			Throws.TypeOf<InvalidDataException>());
	}
}
