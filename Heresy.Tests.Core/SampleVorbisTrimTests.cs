using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleVorbisTrimTests
{
	private static byte[] Fixture(string name) =>
		File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", name));

	// Independent container walk: compare reconstructed packets, not
	// contiguous file byte ranges (page headers and lacing have changed).
	private static List<byte[]> Packets(byte[] bytes)
	{
		var result = new List<byte[]>();
		using var packet = new MemoryStream();
		uint serial = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(14));
		uint sequence = 0;
		bool continuation = false;
		for (int pos = 0; pos < bytes.Length;)
		{
			Assert.That(bytes.AsSpan(pos, 4).ToArray(), Is.EqualTo("OggS"u8.ToArray()));
			Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 14)), Is.EqualTo(serial));
			Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 18)), Is.EqualTo(sequence++));
			int flags = bytes[pos + 5], laces = bytes[pos + 26], body = pos + 27 + laces;
			Assert.That((flags & 1) != 0, Is.EqualTo(continuation));
			Assert.That((flags & 2) != 0, Is.EqualTo(pos == 0));
			for (int i = 0; i < laces; i++)
			{
				int n = bytes[pos + 27 + i];
				packet.Write(bytes.AsSpan(body, n));
				body += n;
				continuation = n == 255;
				if (!continuation)
				{
					result.Add(packet.ToArray());
					packet.SetLength(0);
				}
			}
			Assert.That((flags & 4) != 0, Is.EqualTo(body == bytes.Length));
			uint crc = 0;
			for (int i = pos; i < body; i++)
			{
				crc ^= (uint)(i >= pos + 22 && i < pos + 26 ? 0 : bytes[i]) << 24;
				for (int j = 0; j < 8; j++)
					crc = (crc << 1) ^ ((crc & 0x80000000U) != 0 ? 0x04c11db7U : 0);
			}
			Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 22)), Is.EqualTo(crc));
			pos = body;
		}
		Assert.That(continuation, Is.False);
		return result;
	}

	private static void AssertBits(SamplePcmData original, SamplePcmData actual, long start, long end)
	{
		Assert.That(actual.SampleRate, Is.EqualTo(original.SampleRate));
		Assert.That(actual.ChannelCount, Is.EqualTo(original.ChannelCount));
		Assert.That(actual.FrameCount, Is.EqualTo(end - start));
		for (long f = 0; f < actual.FrameCount; f++)
			for (int ch = 0; ch < actual.ChannelCount; ch++)
				Assert.That(BitConverter.SingleToInt32Bits(actual.GetSample(f, ch)),
					Is.EqualTo(BitConverter.SingleToInt32Bits(original.GetSample(start + f, ch))),
					$"Frame {f}, channel {ch}");
	}

	// Independently inspected packet geometry from generated fixtures, with
	// variable blocks, a partial EOS packet and nonaligned boundaries.
	[TestCase("vorbis-stereo.ogg", 101430, 18274, 74033, 17856, 74304, 31, 108)]
	[TestCase("vorbis-mono.ogg", 30870, 5574, 22524, 5504, 22656, 12, 51)]
	public void InteriorTrimPreservesEveryRetainedPacketAndPcmBit(string name, long count,
		long start, long end, long physicalStart, long physicalEnd, int firstPacket, int lastPacket)
	{
		byte[] bytes = Fixture(name);
		var document = new SongDocument();
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Tone", name, bytes);
		document.Add(sample);
		var original = sample.PcmData!;
		Assert.That(original.FrameCount, Is.EqualTo(count));
		sample.Region = new(start, end);
		sample.Loop = new(SampleLoopMode.PingPong, start + 2, end - 3);
		var effective = sample.Region.EffectiveLoop(sample.Loop, count);
		var plan = sample.DescribeTrimOutput();
		Assert.That(plan.Format, Does.Contain("Vorbis"));
		Assert.That(plan.CanRemoveFrames, Is.True);
		Assert.That(plan.LeadingResidualFrames, Is.EqualTo(start - physicalStart));
		Assert.That(plan.TrailingResidualFrames, Is.EqualTo(physicalEnd - end));
		Assert.That(sample.TrimToRegion(), Is.True);
		var encoding = sample.PendingAsset!;
		Assert.That(encoding.FileName, Does.EndWith("-trim.ogg"));
		Assert.That(encoding.Bytes.Length, Is.EqualTo(plan.ByteCount));
		Assert.That(encoding.Bytes.Length, Is.LessThan(bytes.Length));
		var before = Packets(bytes);
		var after = Packets(encoding.Bytes.ToArray());
		Assert.That(after[0], Is.EqualTo(before[0]));
		Assert.That(after[2], Is.EqualTo(before[2]));
		Assert.That(after.Skip(3).ToArray(),
			Is.EqualTo(before.Skip(3 + firstPacket).Take(lastPacket - firstPacket + 1).ToArray()));
		AssertBits(original, sample.PcmData!, physicalStart, physicalEnd);
		Assert.That(sample.Region.EffectiveLoop(sample.Loop, sample.PcmData!.FrameCount), Is.EqualTo(effective));
		Assert.That(sample.DescribeTrimOutput().CanRemoveFrames, Is.False);
		Assert.That(sample.TrimToRegion(), Is.False);

		string directory = Path.Combine(Path.GetTempPath(), "heresy-vorbis-trim-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			string manifest = Path.Combine(directory, "song.hm");
			SongDocumentStorage.Save(manifest, document);
			var loaded = (SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id];
			AssertBits(original, loaded.PcmData!, physicalStart, physicalEnd);
			Assert.That(loaded.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(encoding.Bytes.ToArray()));
			Assert.That(loaded.Region, Is.EqualTo(sample.Region));
			Assert.That(loaded.Loop, Is.EqualTo(sample.Loop));
			// Narrow again after save/reload. Newly removable packets
			// should produce another qualified Ogg and a stable name.
			long secondStart = loaded.PcmData!.FrameCount / 3;
			long secondEnd = loaded.PcmData.FrameCount * 2 / 3;
			loaded.Region = new(secondStart, secondEnd);
			var second = loaded.DescribeTrimOutput();
			Assert.That(second.Format, Does.Contain("Vorbis"));
			Assert.That(loaded.TrimToRegion(), Is.True);
			AssertBits(original, loaded.PcmData!, physicalStart + secondStart - second.LeadingResidualFrames,
				physicalStart + secondEnd + second.TrailingResidualFrames);
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[TestCase(18274, 101430)]
	[TestCase(0, 74033)]
	[TestCase(15119, 74033)] // warm-up ends at a long-to-short transition
	[TestCase(783, 17000)] // warm-up ends at a short-to-long transition
	public void EndpointAndMixedWindowTrimsAreExact(long start, long end)
	{
		byte[] source = Fixture("vorbis-stereo.ogg");
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "sample.ogg", source);
		var original = sample.PcmData!;
		sample.Region = new(start, end);
		var plan = sample.DescribeTrimOutput();
		Assert.That(plan.Format, Does.Contain("Vorbis"));
		Assert.That(sample.TrimToRegion(), Is.True);
		AssertBits(original, sample.PcmData!, start - plan.LeadingResidualFrames, end + plan.TrailingResidualFrames);
	}

	[Test]
	public void UnqualifiedContainersAndMismatchedCanonicalPcmUseExactFloatFallback()
	{
		byte[] source = Fixture("vorbis-stereo.ogg");
		var pcm = SampleAudioCodec.Decode(source, "sample.ogg");
		var damaged = (byte[])source.Clone();
		damaged[22] ^= 1; // wrong BOS CRC
		foreach (byte[] bytes in new[] { damaged, source[..^1], source.Concat(source).ToArray() })
		{
			var plan = SampleAudioCodec.PlanTrim(new PendingSampleAsset("sample.ogg", bytes),
				pcm, 18274, 74033);
			Assert.That(plan.Extension, Is.EqualTo(".wav"));
			Assert.That(plan.Output.PreservesSourceRepresentation, Is.False);
		}
		// Geometry alone is not proof of PCM equivalence.
		var zero = new SamplePcmData(pcm.SampleRate, pcm.ChannelCount,
			new float[checked((int)(pcm.FrameCount * pcm.ChannelCount))]);
		var mismatch = SampleAudioCodec.PlanTrim(new PendingSampleAsset("sample.ogg", source),
			zero, 18274, 74033);
		Assert.That(mismatch.Extension, Is.EqualTo(".wav"));
	}

	[Test]
	public void ChainedVorbisImportsEveryLinkAndTrimsExactlyAcrossTheBoundary()
	{
		byte[] firstBytes = Fixture("vorbis-stereo.ogg");
		byte[] secondBytes = Fixture("vorbis-stereo-second.ogg");
		var first = SampleAudioCodec.Decode(firstBytes, "first.ogg");
		var second = SampleAudioCodec.Decode(secondBytes, "second.ogg");
		Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(firstBytes.AsSpan(14)),
			Is.Not.EqualTo(BinaryPrimitives.ReadUInt32LittleEndian(secondBytes.AsSpan(14))));

		byte[] chained = firstBytes.Concat(secondBytes).ToArray();
		var document = new SongDocument();
		var sample = SampleDefinition.CreateImported(document.AllocateObjectId(), "Chained", "chain.ogg", chained);
		document.Add(sample);
		var original = sample.PcmData!;
		Assert.That(original.FrameCount, Is.EqualTo(first.FrameCount + second.FrameCount));
		AssertBits(original, first, 0, first.FrameCount);
		AssertBits(original, second, first.FrameCount, original.FrameCount);

		string directory = Path.Combine(Path.GetTempPath(), "heresy-vorbis-chain-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			string manifest = Path.Combine(directory, "song.hm");
			SongDocumentStorage.Save(manifest, document);
			var loaded = (SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id];
			Assert.That(loaded.PcmData!.HasSameAudio(original), Is.True);
			Assert.That(loaded.RetainedEncoding!.Bytes.ToArray(), Is.EqualTo(chained));
			long start = first.FrameCount - 501, end = first.FrameCount + 703;
			loaded.Region = new(start, end);
			var preview = loaded.DescribeTrimOutput();
			Assert.That(preview.PreservesSourceRepresentation, Is.False);
			Assert.That(preview.ByteCount, Is.EqualTo(80 + (end - start) * sizeof(float) * original.ChannelCount));
			Assert.That(loaded.TrimToRegion(), Is.True);
			var encoding = loaded.PendingAsset!;
			Assert.That(encoding.FileName, Does.EndWith("-trim.wav"));
			Assert.That(loaded.Region, Is.EqualTo(default(SampleRegion)));
			AssertBits(original, loaded.PcmData!, start, end);
			AssertBits(original, SampleAudioCodec.Decode(encoding.Bytes.Span, encoding.FileName), start, end);
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[Test]
	public void SequentialLinksWithReusedSerialStillDecodeIndependently()
	{
		byte[] source = Fixture("vorbis-stereo.ogg");
		var single = SampleAudioCodec.Decode(source, "single.ogg");
		var repeated = SampleAudioCodec.Decode(source.Concat(source).Concat(source).ToArray(), "chain.ogg");
		Assert.That(repeated.FrameCount, Is.EqualTo(3 * single.FrameCount));
		for (int link = 0; link < 3; link++)
			AssertBits(repeated, single, link * single.FrameCount, (link + 1) * single.FrameCount);
	}

	[Test]
	public void ChainedVorbisWithIncompatibleFormatIsRejectedRatherThanTruncatedOrResampled()
	{
		byte[] stereo = Fixture("vorbis-stereo.ogg");
		byte[] mono = Fixture("vorbis-mono.ogg");
		byte[] chained = stereo.Concat(mono).ToArray();
		Assert.That(() => SampleAudioCodec.Decode(chained, "chain.ogg"),
			Throws.TypeOf<NotSupportedException>().With.Message.Contains("sample rate and channel count"));
	}

	[Test]
	public void ChainedVorbisWithInvalidSubsequentLinkIsRejectedRatherThanTruncated()
	{
		byte[] first = Fixture("vorbis-stereo.ogg");
		byte[] second = Fixture("vorbis-stereo-second.ogg");
		byte[] truncated = first.Concat(second[..^1]).ToArray();
		Assert.That(() => SampleAudioCodec.Decode(truncated, "chain.ogg"), Throws.TypeOf<InvalidDataException>());
		second[22] ^= 1;
		byte[] badCrc = first.Concat(second).ToArray();
		Assert.That(() => SampleAudioCodec.Decode(badCrc, "chain.ogg"), Throws.TypeOf<InvalidDataException>());
	}
}
