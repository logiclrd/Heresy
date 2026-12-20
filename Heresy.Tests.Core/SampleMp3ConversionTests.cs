using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Samples;
using NLayer;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleMp3ConversionTests
{
	private static SampleConversionOption Cbr(int target) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Container == SampleConversionContainer.Mp3 && o.TargetBitrateKbps == target);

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
		var options = SampleAudioCodec.ConversionOptions.Where(o => o.Container == SampleConversionContainer.Mp3
				&& o.BitrateMode == SampleConversionBitrateMode.Vbr).ToArray();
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
		ReadTag(ReadOnlySpan<byte> bytes, int rate, int channels, bool cbr = false)
	{
		Assert.That(bytes[0], Is.EqualTo(255));
		int version = (bytes[1] >> 3) & 3;
		int[] bitrates = version == 3
			? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
			: [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
		int length = (version == 3 ? 144000 : 72000) * bitrates[bytes[2] >> 4] / rate + ((bytes[2] >> 1) & 1);
		int xing = 4 + (version == 3 ? (channels == 1 ? 17 : 32) : (channels == 1 ? 9 : 17));
		if (cbr)
			Assert.That(System.Text.Encoding.ASCII.GetString(bytes.Slice(xing, 4)), Is.AnyOf("Info", "Xing"));
		else
			Assert.That(bytes.Slice(xing, 4).ToArray(), Is.EqualTo("Xing"u8.ToArray()));
		uint flags = BinaryPrimitives.ReadUInt32BigEndian(bytes[(xing + 4)..]);
		int count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes[(xing + 8)..]));
		int lame = xing + 12 + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
		Assert.That(bytes.Slice(lame, 4).ToArray(), Is.EqualTo("LAME"u8.ToArray()));
		int delay = (bytes[lame + 21] << 4) | (bytes[lame + 22] >> 4);
		int padding = ((bytes[lame + 22] & 15) << 8) | bytes[lame + 23];
		return (length, count, delay, padding, version == 3 ? 1152 : 576);
	}

	// Independent empirical capability oracle: the first qualified target
	// at each geometry from the 216-combination native preflight.
	private static int MinimumCbr(int rate, int channels) => rate switch
	{
		8000 => 24, 11025 or 12000 => 32, 16000 => 40, 22050 => 56, 24000 => 64,
		32000 => channels == 1 ? 40 : 48, 44100 => channels == 1 ? 56 : 64,
		48000 => 64, _ => throw new ArgumentOutOfRangeException(nameof(rate)),
	};

	private static int[] LegalCbr(int rate) => rate >= 32000
		? [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
		: rate >= 16000 ? [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160]
		: [8, 16, 24, 32, 40, 48, 56, 64];

	private static readonly int[] NativeRates = [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000];

	private static IEnumerable<TestCaseData> CbrCases()
	{
		foreach (int rate in NativeRates)
			foreach (int channels in new[] { 1, 2 })
				foreach (int kbps in LegalCbr(rate).Where(kbps => kbps >= MinimumCbr(rate, channels)))
					yield return new TestCaseData(rate, channels, kbps);
	}

	[Test]
	public void CbrInventoryMatchesNativePreflightAndModeIsIndependentOfGeometry()
	{
		var catalog = SampleAudioCodec.ConversionOptions;
		var cbr = catalog.Where(o => o.BitrateMode == SampleConversionBitrateMode.Cbr).ToArray();
		Assert.That(cbr, Is.All.Matches<SampleConversionOption>(o => o.Container == SampleConversionContainer.Mp3 && o.Quality is null));
		Assert.That(cbr.Select(o => o.TargetBitrateKbps), Is.Unique);
		foreach (var option in catalog)
		{
			Assert.That(option.IsVisibleIn(SampleConversionBitrateMode.Vbr), Is.EqualTo(option.TargetBitrateKbps is null));
			Assert.That(option.IsVisibleIn(SampleConversionBitrateMode.Cbr), Is.EqualTo(option.Quality is null));
		}
		int combinations = 0, eligible = 0;
		foreach (int rate in NativeRates)
			foreach (int channels in new[] { 1, 2 })
			{
				var pcm = new SamplePcmData(rate, channels, new float[channels]);
				var expected = LegalCbr(rate).Where(kbps => kbps >= MinimumCbr(rate, channels)).ToArray();
				var actual = cbr.Where(o => o.SupportsSource(pcm)).ToArray();
				Assert.That(actual.Select(o => o.TargetBitrateKbps!.Value), Is.EqualTo(expected), $"{rate}/{channels}");
				foreach (var option in actual)
				{
					Assert.That(option.InitialBitrate(pcm), Is.EqualTo(new SampleConversionBitrate(
						option.TargetBitrateKbps!.Value * 1000, SampleConversionBitrateKind.Nominal)));
					Assert.That(option.Format, Is.EqualTo($"MP3 — CBR {option.TargetBitrateKbps} kb/s"));
				}
				combinations += LegalCbr(rate).Length;
				eligible += actual.Length;
			}
		Assert.That(combinations, Is.EqualTo(216));
		Assert.That(eligible, Is.EqualTo(148));
		foreach (var pcm in new[] { new SamplePcmData(96000, 2, new float[2]),
			new SamplePcmData(44100, 3, new float[3]), new SamplePcmData(44000, 1, new float[1]) })
			Assert.That(catalog.Where(o => o.Container == SampleConversionContainer.Mp3 && o.SupportsSource(pcm)), Is.Empty);

		var source = SampleHistoryPayload.Capture(Import(44100, 2, 10003));
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Cbr(48)), Throws.TypeOf<NotSupportedException>());
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Cbr(128) with { TargetBitrateKbps = 127 }),
			Throws.TypeOf<ArgumentException>());
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Cbr(128) with { Quality = 2 }),
			Throws.TypeOf<ArgumentException>());
	}

	// Independently check the actual frame headers, not the requested
	// encoder mode or the production layout parser. The tag is excluded.
	private static int[] CbrPacketOffsets(ReadOnlySpan<byte> bytes, int start, int rate, int channels, int kbps)
	{
		int[] indexed = rate >= 32000 ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
			: [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
		var offsets = new List<int>();
		int expectedVersion = rate >= 32000 ? 3 : rate >= 16000 ? 2 : 0;
		for (int position = start; position < bytes.Length;)
		{
			Assert.That(bytes.Length - position, Is.GreaterThanOrEqualTo(4));
			Assert.That(bytes[position], Is.EqualTo(255));
			Assert.That(bytes[position + 1] & 0xe6, Is.EqualTo(0xe2), "MPEG sync and Layer III");
			Assert.That((bytes[position + 1] >> 3) & 3, Is.EqualTo(expectedVersion));
			int rateIndex = (bytes[position + 2] >> 2) & 3;
			Assert.That(rateIndex, Is.LessThan(3));
			int nativeRate = new[] { 44100, 48000, 32000 }[rateIndex] / (expectedVersion == 3 ? 1 : expectedVersion == 2 ? 2 : 4);
			Assert.That(nativeRate, Is.EqualTo(rate));
			Assert.That(bytes[position + 3] >> 6 == 3 ? 1 : 2, Is.EqualTo(channels));
			int index = bytes[position + 2] >> 4;
			Assert.That(index, Is.InRange(1, 14));
			Assert.That(indexed[index], Is.EqualTo(kbps));
			offsets.Add(position);
			position += (expectedVersion == 3 ? 144000 : 72000) * kbps / rate + ((bytes[position + 2] >> 1) & 1);
			Assert.That(position, Is.LessThanOrEqualTo(bytes.Length));
		}
		offsets.Add(bytes.Length);
		return offsets.ToArray();
	}

	[TestCaseSource(nameof(CbrCases))]
	public void EveryQualifiedCbrGeometryAndTargetHasIndependentFramesAndNativeTimeline(int rate, int channels, int kbps)
	{
		foreach (int frames in new[] { 10003, 73, 1 })
		{
			var source = SampleHistoryPayload.Capture(Import(rate, channels, frames));
			using var candidate = SampleAudioCodec.PrepareConversion(source, Cbr(kbps));
			var bytes = candidate.Materialize("cbr.mp3").Bytes.Span;
			var (tagLength, count, delay, padding, block) = ReadTag(bytes, rate, channels, cbr: true);
			Assert.That(CbrPacketOffsets(bytes, tagLength, rate, channels, kbps).Length, Is.EqualTo(count + 1));
			Assert.That(padding, Is.GreaterThanOrEqualTo(529));
			Assert.That(count * block - delay - padding, Is.EqualTo(frames));
			Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(frames));
			Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(rate));
			Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(channels));
			Assert.That(candidate.ActualBitrate, Is.EqualTo(bytes.Length * 8.0 * rate / frames));
			if (frames <= 73) Assert.That(candidate.ActualBitrate, Is.GreaterThan(kbps * 1000.0));
			using var stream = new MemoryStream(bytes[tagLength..].ToArray(), writable: false);
			using var decoder = new MpegFile(stream);
			Assert.That(decoder.SampleRate, Is.EqualTo(rate));
			Assert.That(decoder.Channels, Is.EqualTo(channels));
			var decoded = new List<float>();
			float[] buffer = new float[8192];
			int read;
			while ((read = decoder.ReadSamples(buffer, 0, buffer.Length)) > 0) decoded.AddRange(buffer.Take(read));
			Assert.That(decoded.Count, Is.EqualTo(count * block * channels));
			var raw = new SamplePcmData(rate, channels, decoded.ToArray());
			Assert.That(raw.Slice(delay + 529, count * block - padding + 529).HasSameAudio(candidate.Pcm), Is.True);
			Assert.That(SampleAudioCodec.Decode(bytes, "fresh.mp3").HasSameAudio(candidate.Pcm), Is.True);
		}
	}

	[Test]
	public void CbrQualificationRejectsWrongTargetVariableBitrateAndBrokenNativeStream()
	{
		var source = SampleHistoryPayload.Capture(Import(44100, 2, 100003));
		using var candidate = SampleAudioCodec.PrepareConversion(source, Cbr(128));
		byte[] bytes = candidate.Materialize("cbr.mp3").Bytes.ToArray();
		Assert.That(() => SampleAudioCodec.DecodeMp3Conversion(bytes, source.Pcm, 96),
			Throws.TypeOf<InvalidDataException>().With.Message.Contains("constant"));
		Assert.That(() => SampleAudioCodec.DecodeMp3Conversion(bytes.AsSpan(0, bytes.Length - 1), source.Pcm, 128),
			Throws.TypeOf<InvalidDataException>());
		var tag = ReadTag(bytes, 44100, 2, cbr: true);
		Assert.That(() => SampleAudioCodec.DecodeMp3Conversion(bytes.AsSpan(tag.TagLength), source.Pcm, 128),
			Throws.TypeOf<InvalidDataException>());
		using var variable = SampleAudioCodec.PrepareConversion(source, Option(0));
		Assert.That(() => SampleAudioCodec.DecodeMp3Conversion(variable.Materialize("vbr.mp3").Bytes.Span, source.Pcm, 128),
			Throws.TypeOf<InvalidDataException>());
	}

	[TestCase(44100, 2, 128)]
	[TestCase(22050, 1, 96)]
	[TestCase(8000, 2, 64)]
	public void ConvertedCbrRetainsExactCompressedTrimAndCoordinates(int rate, int channels, int kbps)
	{
		var sample = Import(rate, channels, 100003);
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Cbr(kbps));
		Assert.That(sample.ApplyConversion(candidate), Is.True);
		var original = candidate.Pcm;
		byte[] bytes = sample.PendingAsset!.Bytes.ToArray();
		var (tagLength, count, delay, padding, block) = ReadTag(bytes, rate, channels, cbr: true);
		int[] offsets = CbrPacketOffsets(bytes, tagLength, rate, channels, kbps);
		sample.Region = new(24019, 72011);
		sample.Loop = new(SampleLoopMode.PingPong, 25000, 70000);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.CanRemoveFrames, Is.True);
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith(".mp3"));
		long physicalStart = 24019 - preview.LeadingResidualFrames, physicalEnd = 72011 + preview.TrailingResidualFrames;
		Assert.That(sample.PcmData!.HasSameAudio(original.Slice(physicalStart, physicalEnd)), Is.True);
		Assert.That(SampleAudioCodec.Decode(sample.PendingAsset.Bytes.Span, "trim.mp3").HasSameAudio(sample.PcmData), Is.True);
		Assert.That(sample.Region, Is.EqualTo(new SampleRegion(24019 - physicalStart, 72011 - physicalStart)));
		Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.PingPong, 25000 - physicalStart, 70000 - physicalStart)));
		int first = (int)((physicalStart + delay + 529) / block) - (rate >= 32000 ? 1 : 2);
		int last = Math.Min(count, (int)((physicalEnd + delay + 529 + block - 1) / block) + 1);
		int copiedBytes = offsets[last] - offsets[first];
		Assert.That(sample.PendingAsset.Bytes.Span[^copiedBytes..].ToArray(),
			Is.EqualTo(bytes.AsSpan(offsets[first], copiedBytes).ToArray()));
	}

	// Independent packet traversal for the MPEG-1 stereo fixtures. This
	// does not call Heresy's layout parser or NLayer's frame scanner.
	private static int[] StereoMpeg1PacketOffsets(ReadOnlySpan<byte> bytes, int start, int rate)
	{
		int[] bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
		var offsets = new List<int>();
		for (int position = start; position < bytes.Length;)
		{
			Assert.That(bytes[position], Is.EqualTo(255));
			Assert.That(bytes[position + 1], Is.EqualTo(251), "MPEG-1 Layer III without CRC");
			Assert.That(bytes[position + 3] >> 6, Is.LessThan(3));
			offsets.Add(position);
			position += 144000 * bitrates[bytes[position + 2] >> 4] / rate + ((bytes[position + 2] >> 1) & 1);
			Assert.That(position, Is.LessThanOrEqualTo(bytes.Length));
		}
		offsets.Add(bytes.Length);
		return offsets.ToArray();
	}

	[TestCase(137)]
	[TestCase(2304)]
	[TestCase(8192)]
	public void RawDecoderDoesNotLoseFrameAfterExactReservoirWrap(int readSize)
	{
		// Captured unmodified native output of the exact CI regression
		// input. Keep the encoded bytes fixed so platform encoder changes
		// cannot accidentally stop this exercising the reservoir boundary.
		byte[] bytes = File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory,
			"Fixtures", "mpeg1-reservoir-wrap-vbr.mp3"));
		var (tagLength, count, delay, padding, block) = ReadTag(bytes, 44100, 2);
		Assert.That((tagLength, count, delay, padding, block), Is.EqualTo((417, 88, 576, 797, 1152)));
		int[] offsets = StereoMpeg1PacketOffsets(bytes, tagLength, 44100);
		Assert.That(offsets.Length, Is.EqualTo(count + 1));
		// First 29 audio packets fill the 8192-byte ring exactly twice.
		// The next frame borrows 441 bytes. NLayer 3.0.0 interpreted
		// its wrapped write index as an empty reservoir and dropped it.
		Assert.That(offsets[29] - tagLength - 29 * 36, Is.EqualTo(16384));
		Assert.That((bytes[offsets[29] + 4] << 1) | (bytes[offsets[29] + 5] >> 7), Is.EqualTo(441));

		using var input = new MemoryStream(bytes[tagLength..], writable: false);
		using var reader = new MpegFile(input);
		Assert.That(reader.Channels, Is.EqualTo(2));
		Assert.That(reader.SampleRate, Is.EqualTo(44100));
		Assert.That(reader.Length, Is.EqualTo(count * block * 2L * sizeof(float)));
		float[] buffer = new float[readSize];
		var raw = new List<float>();
		int read;
		while ((read = reader.ReadSamples(buffer, 0, buffer.Length)) != 0)
			raw.AddRange(buffer.Take(read));
		Assert.That(raw.Count, Is.EqualTo(count * block * 2), "every MPEG frame must actually be decoded, not just counted");
		Assert.That(reader.ReadSamples(buffer, 0, buffer.Length), Is.Zero);
		var rawPcm = new SamplePcmData(44100, 2, raw.ToArray());
		var imported = SampleAudioCodec.Decode(bytes, "wrap.mp3");
		Assert.That(imported.FrameCount, Is.EqualTo(100003));
		Assert.That(rawPcm.Slice(delay + 529, count * block - padding + 529).HasSameAudio(imported), Is.True);

		// Check waveform alignment independently of the raw decoder and
		// tag arithmetic, including both ends and around the lost frame.
		var source = Import(44100, 2, 100003).PcmData!;
		foreach (int start in new[] { 529, 29 * block - delay - 529 - 2048, 100003 - 4096 - 529 })
			for (int channel = 0; channel < 2; channel++)
			{
				double Correlation(int lag, int decodedChannel)
				{
					double dot = 0, aEnergy = 0, bEnergy = 0;
					for (int frame = start; frame < start + 4096; frame++)
					{
						double a = source.GetSample(frame, channel);
						double b = imported.GetSample(frame + lag, decodedChannel);
						dot += a * b;
						aEnergy += a * a;
						bEnergy += b * b;
					}
					return dot / Math.Sqrt(aEnergy * bEnergy);
				}
				double zero = Correlation(0, channel);
				Assert.That(zero, Is.GreaterThan(0.8));
				foreach (int lag in new[] { -529, -1, 1, 529 })
					Assert.That(zero, Is.GreaterThan(Correlation(lag, channel)));
				Assert.That(zero, Is.GreaterThan(Correlation(0, 1 - channel)));
			}
	}

	[TestCase(48000, 2, 1152 * 121, 0)]
	[TestCase(32000, 1, 1152 * 120 + 1, 9)]
	[TestCase(22050, 2, 576 * 233 - 1, 2)]
	[TestCase(11025, 1, 576 * 233 + 1, 5)]
	[TestCase(48000, 2, 1152 * 121, 0, 64)]
	[TestCase(32000, 1, 1152 * 120 + 1, 0, 320)]
	[TestCase(22050, 2, 576 * 233 - 1, 0, 56)]
	[TestCase(11025, 1, 576 * 233 + 1, 0, 64)]
	public void LongNativeConversionsKeepCompleteRawWindow(int rate, int channels, int frames, int quality, int target = 0)
	{
		var source = SampleHistoryPayload.Capture(Import(rate, channels, frames));
		using var candidate = SampleAudioCodec.PrepareConversion(source, target == 0 ? Option(quality) : Cbr(target));
		var bytes = candidate.Materialize("long.mp3").Bytes.Span;
		var (tagLength, count, delay, padding, block) = ReadTag(bytes, rate, channels, cbr: target != 0);
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(frames));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(rate));
		Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(channels));
		Assert.That(count * block - delay - padding, Is.EqualTo(frames));
		if (target != 0)
			Assert.That(CbrPacketOffsets(bytes, tagLength, rate, channels, target).Length, Is.EqualTo(count + 1));
		var raw = SampleAudioCodec.Decode(bytes[tagLength..], "raw.mp3");
		Assert.That(raw.FrameCount, Is.EqualTo(count * block));
		Assert.That(raw.Slice(delay + 529, count * block - padding + 529).HasSameAudio(candidate.Pcm), Is.True);
		Assert.That(SampleAudioCodec.Decode(bytes, "long.mp3").HasSameAudio(candidate.Pcm), Is.True);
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

	[TestCase(44100, 2, false)]
	[TestCase(22050, 1, false)]
	[TestCase(8000, 2, false)]
	[TestCase(44100, 2, true)]
	[TestCase(22050, 1, true)]
	[TestCase(8000, 2, true)]
	public void NativeConversionPreservesZeroLagAndChannelIdentity(int rate, int channels, bool cbr)
	{
		const int frames = 32017;
		var source = SampleHistoryPayload.Capture(Import(rate, channels, frames));
		using var candidate = SampleAudioCodec.PrepareConversion(source, cbr ? Cbr(LegalCbr(rate)[^1]) : Option(0));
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
		byte[] encoded = sample.PendingAsset!.Bytes.ToArray();
		var (tagLength, count, delay, padding, block) = ReadTag(encoded, 44100, 2);
		Assert.That(count * block - delay - padding, Is.EqualTo(100003));
		int[] offsets = StereoMpeg1PacketOffsets(encoded, tagLength, 44100);
		sample.Region = new(24019, 72011);
		sample.Loop = new(SampleLoopMode.PingPong, 25000, 70000);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.CanRemoveFrames, Is.True);
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith(".mp3"));
		Assert.That(sample.PcmData!.HasSameAudio(original.Slice(24019 - preview.LeadingResidualFrames,
			72011 + preview.TrailingResidualFrames)), Is.True);
		Assert.That(SampleAudioCodec.Decode(sample.PendingAsset.Bytes.Span, "trim.mp3").HasSameAudio(sample.PcmData!), Is.True);
		long physicalStart = 24019 - preview.LeadingResidualFrames;
		long physicalEnd = 72011 + preview.TrailingResidualFrames;
		Assert.That(sample.Region, Is.EqualTo(new SampleRegion(24019 - physicalStart, 72011 - physicalStart)));
		Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.PingPong, 25000 - physicalStart, 70000 - physicalStart)));
		// Independently identify the contiguous original audio packets,
		// including warm-up and postroll; synthetic tag/carrier precede them.
		int first = (int)((physicalStart + delay + 529) / block) - 1;
		int last = Math.Min(count, (int)((physicalEnd + delay + 529 + block - 1) / block) + 1);
		int copiedBytes = offsets[last] - offsets[first];
		Assert.That(sample.PendingAsset.Bytes.Span[^copiedBytes..].ToArray(),
			Is.EqualTo(encoded.AsSpan(offsets[first], copiedBytes).ToArray()));
	}

	private sealed class CallbackProgress(Action<SampleConversionProgress> callback) : IProgress<SampleConversionProgress>
	{
		public void Report(SampleConversionProgress value) => callback(value);
	}

	[TestCase(SampleConversionPhase.Encoding, false)]
	[TestCase(SampleConversionPhase.Decoding, false)]
	[TestCase(SampleConversionPhase.Encoding, true)]
	[TestCase(SampleConversionPhase.Decoding, true)]
	public void CancellationDuringEitherPhaseLeavesTheOriginalImmutable(SampleConversionPhase phase, bool cbr)
	{
		var sample = Import(44100, 2, 65537);
		var source = SampleHistoryPayload.Capture(sample);
		using var cancel = new CancellationTokenSource();
		var progress = new CallbackProgress(p =>
		{
			if (p.Phase == phase && p.Percent is > 0 and < 100) cancel.Cancel();
		});
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, cbr ? Cbr(128) : Option(2), cancel.Token, progress),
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

	[TestCase(false)]
	[TestCase(true)]
	public void LargeEncodedMp3UsesPrivateSpoolAndDisposesIt(bool cbr)
	{
		const int frames = 3200000, channels = 2;
		var random = new Random(1212);
		float[] data = new float[frames * channels];
		for (int i = 0; i < data.Length; i++) data[i] = random.NextSingle() * 1.5f - 0.75f;
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Noise", "noise.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(44100, channels, data)));
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), cbr ? Cbr(320) : Option(0));
		Assert.That(candidate.ByteCount, Is.GreaterThan(SampleConversionCandidate.MemoryThresholdBytes));
		Assert.That(candidate.IsFileBacked, Is.True);
		string path = candidate.TemporaryPathForTesting!;
		Assert.That(candidate.Materialize("large.mp3").Bytes.Length, Is.EqualTo(candidate.ByteCount));
		candidate.Dispose();
		Assert.That(File.Exists(path), Is.False);
		if (cbr)
		{
			var before = Directory.GetFiles(Path.GetTempPath(), "heresy-conversion-*.tmp");
			using var cancel = new CancellationTokenSource();
			string[]? during = null;
			var progress = new CallbackProgress(p =>
			{
				if (p.Phase != SampleConversionPhase.Encoding || p.Percent < 90 || during is not null) return;
				during = Directory.GetFiles(Path.GetTempPath(), "heresy-conversion-*.tmp").Except(before).ToArray();
				cancel.Cancel();
			});
			Assert.That(() => SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), Cbr(320),
				cancel.Token, progress), Throws.TypeOf<OperationCanceledException>());
			Assert.That(during, Has.Length.EqualTo(1), "cancellation occurred after spool promotion");
			Assert.That(File.Exists(during![0]), Is.False);
		}
	}
}
