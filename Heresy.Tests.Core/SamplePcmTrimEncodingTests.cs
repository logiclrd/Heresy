using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;

using Heresy.Core.Objects;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SamplePcmTrimEncodingTests
{
	[TestCase(1, 8, 1, false)]
	[TestCase(1, 16, 2, false)]
	[TestCase(1, 24, 1, false)]
	[TestCase(1, 24, 3, true)]
	[TestCase(1, 32, 2, false)]
	[TestCase(1, 32, 2, true)]
	[TestCase(3, 32, 2, false)]
	[TestCase(3, 32, 5, true)]
	[TestCase(3, 64, 2, false)]
	[TestCase(3, 64, 2, true)]
	public void WaveTrimCopiesNativeFramesWithoutQuantization(
		int tag, int bits, int channels, bool extensible)
	{
		int blockAlign = channels * (bits / 8);
		byte[] fmt = CreateWaveFormat(tag, bits, channels, extensible);
		byte[] original = FrameBytes(blockAlign, 7);
		byte[] wave = Container("RIFF", "WAVE", false,
			("JUNK", new byte[] { 1, 2, 3 }), ("fmt ", fmt),
			("data", original), ("JUNK", new byte[] { 5 }));
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Test", "sound.wav", wave);
		var pcm = sample.PcmData!;
		sample.Region = new SampleRegion(2, 5); // 3 frames, odd padding for 8/24-bit mono
		var before = sample.PendingAsset;
		var preview = sample.DescribeTrimOutput();

		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.Format, Does.Contain($"{bits}-bit"));
		Assert.That(preview.SourceByteCount, Is.EqualTo(wave.Length));
		Assert.That(sample.PendingAsset, Is.SameAs(before));
		Assert.That(sample.PcmData, Is.SameAs(pcm));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("sound-trim.wav"));
		byte[] output = sample.PendingAsset!.Bytes.ToArray();
		Assert.That(output.Length, Is.EqualTo(preview.ByteCount));
		Assert.That(Chunk(output, "fmt ", false), Is.EqualTo(fmt));
		Assert.That(Chunk(output, "data", false), Is.EqualTo(original.AsSpan(2 * blockAlign, 3 * blockAlign).ToArray()));
		Assert.That(Chunk(output, "JUNK", false), Is.Null);
		if (tag == 3)
			Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(Chunk(output, "fact", false)!), Is.EqualTo(3U));
		else
			Assert.That(Chunk(output, "fact", false), Is.Null);
		if ((3 * blockAlign & 1) != 0)
			Assert.That(output[^1], Is.Zero);
		Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4)), Is.EqualTo((uint)(output.Length - 8)));
		AssertExactPcm(pcm, SampleAudioCodec.Decode(output, "sound.wav"), 2, 5);
		AssertExactPcm(pcm, sample.PcmData!, 2, 5);
	}

	[TestCase(false, "NONE", 8, 1)]
	[TestCase(false, "NONE", 16, 2)]
	[TestCase(false, "NONE", 24, 1)]
	[TestCase(false, "NONE", 32, 2)]
	[TestCase(true, "NONE", 16, 2)]
	[TestCase(true, "twos", 24, 1)]
	[TestCase(true, "sowt", 24, 2)]
	[TestCase(true, "fl32", 32, 2)]
	[TestCase(true, "fl64", 64, 2)]
	public void AiffTrimCopiesNativeFramesAndRebuildsCommonAndSoundHeaders(
		bool aifc, string compression, int bits, int channels)
	{
		int blockAlign = channels * (bits / 8);
		byte[] original = FrameBytes(blockAlign, 7);
		byte[] common = new byte[aifc ? 24 : 18];
		BinaryPrimitives.WriteUInt16BigEndian(common, (ushort)channels);
		BinaryPrimitives.WriteUInt32BigEndian(common.AsSpan(2), 7);
		BinaryPrimitives.WriteUInt16BigEndian(common.AsSpan(6), (ushort)bits);
		// IEEE 80-bit extended sample rate: 8000 exactly.
		Convert.FromHexString("400BFA00000000000000").CopyTo(common, 8);
		if (aifc) Encoding.ASCII.GetBytes(compression).CopyTo(common, 18);
		byte[] sound = new byte[8 + original.Length];
		original.CopyTo(sound, 8);
		byte[] version = Convert.FromHexString("A2805140");
		byte[] source = aifc
			? Container("FORM", "AIFC", true, ("FVER", version), ("COMM", common), ("SSND", sound))
			: Container("FORM", "AIFF", true, ("COMM", common), ("SSND", sound));
		string extension = aifc ? ".aifc" : ".aiff";
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone" + extension, source);
		var pcm = sample.PcmData!;
		Assert.That(pcm.FrameCount, Is.EqualTo(7));
		sample.Region = new SampleRegion(2, 5);

		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.Format, Does.Contain(aifc ? "AIFF-C" : "AIFF"));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-trim" + extension));
		byte[] output = sample.PendingAsset!.Bytes.ToArray();
		Assert.That(output.Length, Is.EqualTo(preview.ByteCount));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(output.AsSpan(4)), Is.EqualTo((uint)(output.Length - 8)));
		Assert.That(Encoding.ASCII.GetString(output, 8, 4), Is.EqualTo(aifc ? "AIFC" : "AIFF"));
		BinaryPrimitives.WriteUInt32BigEndian(common.AsSpan(2), 3);
		Assert.That(Chunk(output, "COMM", true), Is.EqualTo(common));
		byte[] retainedSound = Chunk(output, "SSND", true)!;
		Assert.That(retainedSound.AsSpan(0, 8).ToArray(), Is.EqualTo(new byte[8]));
		Assert.That(retainedSound.AsSpan(8).ToArray(), Is.EqualTo(original.AsSpan(2 * blockAlign, 3 * blockAlign).ToArray()));
		if (aifc) Assert.That(Chunk(output, "FVER", true), Is.EqualTo(version));
		AssertExactPcm(pcm, SampleAudioCodec.Decode(output, "tone" + extension), 2, 5);
	}

	[Test]
	public void AmbiguousWaveLayoutUsesCanonicalFloatFallbackAndReportsActualSize()
	{
		byte[] fmt = CreateWaveFormat(1, 16, 2, false);
		byte[] data = FrameBytes(4, 7);
		// Decode uses the first complete fmt/data pair. The direct path
		// must not silently choose a different data chunk.
		byte[] wave = Container("RIFF", "WAVE", false,
			("fmt ", fmt), ("data", data), ("data", FrameBytes(4, 3)));
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Test", "ambiguous.wav", wave);
		var pcm = sample.PcmData!;
		sample.Region = new SampleRegion(2, 5);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.PreservesSourceRepresentation, Is.False);
		Assert.That(preview.Format, Is.EqualTo("32-bit floating-point WAVE"));
		Assert.That(preview.ByteCount, Is.EqualTo(80 + 3 * 2 * 4));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.Bytes.Length, Is.EqualTo(preview.ByteCount));
		AssertExactPcm(pcm, SampleAudioCodec.Decode(sample.PendingAsset!.Bytes.Span, "trim.wav"), 2, 5);
	}

	[Test]
	public void InconsistentRetainedEncodingCannotPublishWrongDirectTrim()
	{
		byte[] fmt = CreateWaveFormat(1, 16, 1, false);
		var original = SampleDefinition.CreateImported((ObjectId)1U, "Source", "a.wav",
			Container("RIFF", "WAVE", false, ("fmt ", fmt), ("data", new byte[8])));
		// Deliberately construct an inconsistent creation-time payload:
		// the canonical PCM is all zero, but the encoded frames differ.
		var sample = SampleDefinition.CreateImportedCopy((ObjectId)2U, original, "bad.wav",
			Container("RIFF", "WAVE", false, ("fmt ", fmt), ("data", FrameBytes(2, 4))));
		var old = sample.PendingAsset;
		sample.Region = new SampleRegion(1, 3);
		Assert.Throws<InvalidOperationException>(() => sample.TrimToRegion());
		Assert.That(sample.PendingAsset, Is.SameAs(old));
		Assert.That(sample.PcmData, Is.SameAs(original.PcmData));
		Assert.That(sample.Region, Is.EqualTo(new SampleRegion(1, 3)));
	}

	private static void AssertExactPcm(SamplePcmData source, SamplePcmData trimmed, int start, int end)
	{
		Assert.That(trimmed.SampleRate, Is.EqualTo(source.SampleRate));
		Assert.That(trimmed.ChannelCount, Is.EqualTo(source.ChannelCount));
		Assert.That(trimmed.FrameCount, Is.EqualTo(end - start));
		for (int frame = 0; frame < end - start; frame++)
			for (int channel = 0; channel < source.ChannelCount; channel++)
				Assert.That(BitConverter.SingleToInt32Bits(trimmed.GetSample(frame, channel)),
					Is.EqualTo(BitConverter.SingleToInt32Bits(source.GetSample(start + frame, channel))),
					$"Frame {frame}, channel {channel}");
	}

	private static byte[] FrameBytes(int blockAlign, int frames)
		=> Enumerable.Range(0, blockAlign * frames).Select(i => unchecked((byte)(i * 97 + 19))).ToArray();

	private static byte[] CreateWaveFormat(int tag, int bits, int channels, bool extensible)
	{
		byte[] fmt = new byte[extensible ? 40 : 16];
		int blockAlign = channels * (bits / 8);
		BinaryPrimitives.WriteUInt16LittleEndian(fmt, extensible ? (ushort)0xFFFE : (ushort)tag);
		BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), (ushort)channels);
		BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), 44117);
		BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8), (uint)(44117 * blockAlign));
		BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12), (ushort)blockAlign);
		BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14), (ushort)bits);
		if (extensible)
		{
			BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(16), 22);
			BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(18), (ushort)(bits == 24 && tag == 1 ? 20 : bits));
			BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(20), (uint)((1 << channels) - 1));
			new Guid(tag == 1 ? "00000001-0000-0010-8000-00aa00389b71"
				: "00000003-0000-0010-8000-00aa00389b71").TryWriteBytes(fmt.AsSpan(24));
		}
		return fmt;
	}

	private static byte[] Container(string signature, string form, bool bigEndian, params (string Id, byte[] Data)[] chunks)
	{
		using var stream = new MemoryStream();
		stream.Write(Encoding.ASCII.GetBytes(signature));
		stream.Write(new byte[4]);
		stream.Write(Encoding.ASCII.GetBytes(form));
		foreach (var chunk in chunks)
		{
			stream.Write(Encoding.ASCII.GetBytes(chunk.Id));
			byte[] size = new byte[4];
			WriteSize(size, (uint)chunk.Data.Length, bigEndian);
			stream.Write(size);
			stream.Write(chunk.Data);
			if ((chunk.Data.Length & 1) != 0) stream.WriteByte(0);
		}
		byte[] result = stream.ToArray();
		WriteSize(result.AsSpan(4), (uint)(result.Length - 8), bigEndian);
		return result;
	}

	private static void WriteSize(Span<byte> output, uint length, bool bigEndian)
	{
		if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(output, length);
		else BinaryPrimitives.WriteUInt32LittleEndian(output, length);
	}

	private static byte[]? Chunk(byte[] container, string id, bool bigEndian)
	{
		for (int offset = 12; offset < container.Length;)
		{
			string chunkId = Encoding.ASCII.GetString(container, offset, 4);
			int length = checked((int)(bigEndian
				? BinaryPrimitives.ReadUInt32BigEndian(container.AsSpan(offset + 4))
				: BinaryPrimitives.ReadUInt32LittleEndian(container.AsSpan(offset + 4))));
			if (id == chunkId) return container.AsSpan(offset + 8, length).ToArray();
			offset += 8 + length + (length & 1);
		}
		return null;
	}
}
