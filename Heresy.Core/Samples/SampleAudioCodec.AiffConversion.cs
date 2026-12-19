using System;
using System.Buffers.Binary;
using System.Numerics;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// AIFF-C common chunk adds a four-byte compression ID and an even-sized
	// Pascal compression name. Use the standard big-endian float subtype;
	// integer PCM needs no AIFF-C extension.
	private static ReadOnlySpan<byte> AifcFloatName => "32-bit floating point"u8;
	private static int AiffCommonChunkSize(bool floatingPoint) =>
		floatingPoint ? 22 + ((1 + AifcFloatName.Length + 1) & ~1) : 18;

	private static int AiffConversionHeaderSize(bool floatingPoint) =>
		12 + (floatingPoint ? 12 : 0) + 8 + AiffCommonChunkSize(floatingPoint) + 8 + 8;

	private static void WriteConversionAiffHeader(Span<byte> header, SamplePcmData pcm,
		int bits, bool floatingPoint, int dataSize)
	{
		header.Clear();
		"FORM"u8.CopyTo(header);
		BinaryPrimitives.WriteUInt32BigEndian(header[4..], checked((uint)(header.Length + (long)dataSize + (dataSize & 1) - 8)));
		(floatingPoint ? "AIFC"u8 : "AIFF"u8).CopyTo(header[8..]);
		int position = 12;
		if (floatingPoint)
		{
			int versionStart = WriteChunkHeader(header, position, "FVER"u8, 4, bigEndian: true);
			BinaryPrimitives.WriteUInt32BigEndian(header[versionStart..], 0xA2805140U);
			position = versionStart + 4;
		}

		int commonSize = AiffCommonChunkSize(floatingPoint);
		int common = WriteChunkHeader(header, position, "COMM"u8, commonSize, bigEndian: true);
		BinaryPrimitives.WriteUInt16BigEndian(header[common..], checked((ushort)pcm.ChannelCount));
		BinaryPrimitives.WriteUInt32BigEndian(header[(common + 2)..], checked((uint)pcm.FrameCount));
		BinaryPrimitives.WriteUInt16BigEndian(header[(common + 6)..], checked((ushort)bits));
		WriteAiffSampleRate(header[(common + 8)..], pcm.SampleRate);
		if (floatingPoint)
		{
			"fl32"u8.CopyTo(header[(common + 18)..]);
			header[common + 22] = checked((byte)AifcFloatName.Length);
			AifcFloatName.CopyTo(header[(common + 23)..]);
		}
		position = common + commonSize;
		WriteChunkHeader(header, position, "SSND"u8, checked(dataSize + 8), bigEndian: true);
		// SSND's leading offset and block size fields remain zero. The PCM
		// writer emits a zero pad byte for odd sound data, outside ckSize.
	}

	private static void WriteAiffSampleRate(Span<byte> destination, int sampleRate)
	{
		// The source rate is a positive integer. Encode its 80-bit extended
		// representation directly, without floating-point normalization or
		// rounding: a biased exponent and explicit leading significand bit.
		int exponent = BitOperations.Log2(checked((uint)sampleRate));
		BinaryPrimitives.WriteUInt16BigEndian(destination, checked((ushort)(0x3FFF + exponent)));
		BinaryPrimitives.WriteUInt64BigEndian(destination[2..], (ulong)sampleRate << (63 - exponent));
	}
}
