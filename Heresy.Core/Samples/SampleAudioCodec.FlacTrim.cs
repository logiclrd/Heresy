using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// RFC 9639: parse frame/subframe structure rather than searching for
	// sync words (which can occur within an encoded subframe). No sample
	// values are reconstructed here. Retained subframes are copied verbatim.
	internal sealed record FlacFrame(int Offset, int NumberEnd, int HeaderCrc,
		int End, long Start, int BlockSize, bool Variable)
	{
		internal int Length => End - Offset;
	}

	internal sealed record FlacTrim(List<FlacFrame> Frames, long Start, long End);

	private static TrimPlan? TryPlanFlacTrim(ReadOnlySpan<byte> bytes, SamplePcmData pcm, long start, long end)
	{
		if (bytes.Length < 42 || !bytes[..4].SequenceEqual("fLaC"u8)) return null;
		try
		{
			RequireFlac((bytes[4] & 127) == 0 && ReadFlacUInt24(bytes[5..]) == 34);
			var info = bytes.Slice(8, 34);
			int minBlock = BinaryPrimitives.ReadUInt16BigEndian(info);
			int maxBlock = BinaryPrimitives.ReadUInt16BigEndian(info[2..]);
			ulong properties = BinaryPrimitives.ReadUInt64BigEndian(info[10..]);
			int rate = (int)(properties >> 44);
			int channels = (int)((properties >> 41) & 7) + 1;
			int bits = (int)((properties >> 36) & 31) + 1;
			long declaredCount = (long)(properties & 0xFFFFFFFFFUL);
			RequireFlac(minBlock >= 16 && maxBlock >= minBlock && bits >= 4
				&& rate == pcm.SampleRate && channels == pcm.ChannelCount
				&& (declaredCount == 0 || declaredCount == pcm.FrameCount));

			// Skip source metadata; seek tables and tags may contain obsolete
			// offsets or positions. The new asset needs only STREAMINFO.
			int position = 42;
			bool last = (bytes[4] & 128) != 0;
			while (!last)
			{
				RequireFlac(bytes.Length - position >= 4);
				int type = bytes[position] & 127;
				last = (bytes[position] & 128) != 0;
				int size = ReadFlacUInt24(bytes[(position + 1)..]);
				RequireFlac(type is > 0 and < 127 && size <= bytes.Length - position - 4);
				position += 4 + size;
			}

			var retained = new List<FlacFrame>();
			long samples = 0, index = 0;
			int fixedBlock = 0;
			bool? variable = null;
			while (position < bytes.Length)
			{
				var frame = ReadFlacFrame(bytes, position, samples, index, rate, channels, bits);
				RequireFlac(variable is null || variable == frame.Variable);
				variable = frame.Variable;
				if (index == 0) fixedBlock = frame.BlockSize;
				RequireFlac(frame.BlockSize <= maxBlock
					&& (frame.End == bytes.Length || frame.BlockSize >= minBlock)
					&& (frame.Variable || (frame.End == bytes.Length
						? frame.BlockSize <= fixedBlock : frame.BlockSize == fixedBlock)));
				long next = samples + frame.BlockSize;
				RequireFlac(next <= pcm.FrameCount);
				if (samples < end && next > start) retained.Add(frame);
				position = frame.End;
				samples = next;
				index++;
			}
			RequireFlac(samples == pcm.FrameCount && retained.Count > 0);
			long first = retained[0].Start;
			long lastEnd = retained[^1].Start + retained[^1].BlockSize;
			bool canRemove = first != 0 || lastEnd != samples;
			long sizeOut = 42;
			for (int i = 0; i < retained.Count; i++)
			{
				var frame = retained[i];
				long number = frame.Variable ? frame.Start - first : i;
				sizeOut += frame.Length - (frame.NumberEnd - frame.Offset - 4) + FlacNumberLength(number);
			}
			if (!canRemove) sizeOut = bytes.Length;
			RequireFlac(sizeOut <= int.MaxValue);
			return new(new($"{bits}-bit FLAC (compressed frames)", sizeOut, bytes.Length, true,
				start - first, lastEnd - end, canRemove), ".flac", null, new(retained, first, lastEnd));
		}
		catch (InvalidDataException)
		{
			return null; // A permissively decoded but unqualified layout uses exact float WAVE.
		}
	}

	private static void RequireFlac(bool condition)
	{
		if (!condition) throw new InvalidDataException("Invalid or unsupported FLAC frame layout.");
	}

	private static int ReadFlacUInt24(ReadOnlySpan<byte> bytes) =>
		(bytes[0] << 16) | (bytes[1] << 8) | bytes[2];

	private static void WriteFlacUInt24(Span<byte> bytes, int value)
	{
		bytes[0] = (byte)(value >> 16);
		bytes[1] = (byte)(value >> 8);
		bytes[2] = (byte)value;
	}

	private static FlacFrame ReadFlacFrame(ReadOnlySpan<byte> bytes, int offset,
		long start, long index, int rate, int channels, int bits)
	{
		RequireFlac(bytes.Length - offset >= 6 && bytes[offset] == 255
			&& (bytes[offset + 1] & 254) == 248 && (bytes[offset + 3] & 1) == 0);
		bool variable = (bytes[offset + 1] & 1) != 0;
		int blockCode = bytes[offset + 2] >> 4;
		int rateCode = bytes[offset + 2] & 15;
		int assignment = bytes[offset + 3] >> 4;
		int depthCode = (bytes[offset + 3] >> 1) & 7;
		int position = offset + 4;
		long number = ReadFlacNumber(bytes, ref position);
		RequireFlac(number == (variable ? start : index) && (variable || number <= int.MaxValue));
		int numberEnd = position;
		int block = blockCode switch
		{
			1 => 192,
			>= 2 and <= 5 => 576 << (blockCode - 2),
			6 => ReadFlacHeaderByte(bytes, ref position) + 1,
			7 => ReadFlacHeaderWord(bytes, ref position) + 1,
			>= 8 => 256 << (blockCode - 8),
			_ => 0,
		};
		int frameRate = rateCode switch
		{
			0 => rate,
			1 => 88200, 2 => 176400, 3 => 192000, 4 => 8000,
			5 => 16000, 6 => 22050, 7 => 24000, 8 => 32000,
			9 => 44100, 10 => 48000, 11 => 96000,
			12 => 1000 * ReadFlacHeaderByte(bytes, ref position),
			13 => ReadFlacHeaderWord(bytes, ref position),
			14 => 10 * ReadFlacHeaderWord(bytes, ref position),
			_ => -1,
		};
		int frameBits = depthCode switch
		{
			0 => bits, 1 => 8, 2 => 12, 4 => 16, 5 => 20, 6 => 24, 7 => 32, _ => -1,
		};
		RequireFlac(block is > 0 and <= 65535 && frameRate == rate && frameBits == bits
			&& assignment <= 10 && (assignment <= 7 ? assignment + 1 : 2) == channels);
		int headerCrc = position;
		RequireFlac(FlacCrc8(bytes.Slice(offset, position - offset)) == ReadFlacHeaderByte(bytes, ref position));

		var reader = new FlacBitReader(bytes, position);
		for (int channel = 0; channel < channels; channel++)
		{
			bool side = assignment == 9 ? channel == 0 : (assignment is 8 or 10) && channel == 1;
			SkipFlacSubframe(ref reader, block, bits + (side ? 1 : 0));
		}
		int padding = (int)((8 - (reader.Position & 7)) & 7);
		RequireFlac(reader.Read(padding) == 0);
		position = checked((int)(reader.Position / 8));
		RequireFlac(bytes.Length - position >= 2
			&& FlacCrc16(bytes.Slice(offset, position - offset)) == BinaryPrimitives.ReadUInt16BigEndian(bytes[position..]));
		return new(offset, numberEnd, headerCrc, position + 2, start, block, variable);
	}

	private static int ReadFlacHeaderByte(ReadOnlySpan<byte> bytes, ref int position)
	{
		RequireFlac(position < bytes.Length);
		return bytes[position++];
	}

	private static int ReadFlacHeaderWord(ReadOnlySpan<byte> bytes, ref int position) =>
		(ReadFlacHeaderByte(bytes, ref position) << 8) | ReadFlacHeaderByte(bytes, ref position);

	// FLAC's UTF-8-like integer encoding extends to seven bytes (36 bits).
	private static int FlacNumberLength(long number) => number switch
	{
		< 0x80 => 1, < 0x800 => 2, < 0x10000 => 3, < 0x200000 => 4,
		< 0x4000000 => 5, < 0x80000000L => 6, _ => 7,
	};

	private static long ReadFlacNumber(ReadOnlySpan<byte> bytes, ref int position)
	{
		int first = ReadFlacHeaderByte(bytes, ref position);
		if (first < 128) return first;
		int length = 0;
		for (int mask = 128; (first & mask) != 0 && mask != 0; mask >>= 1) length++;
		RequireFlac(length is >= 2 and <= 7);
		long value = first & (127 >> length);
		for (int i = 1; i < length; i++)
		{
			int next = ReadFlacHeaderByte(bytes, ref position);
			RequireFlac((next & 192) == 128);
			value = (value << 6) | (uint)(next & 63);
		}
		RequireFlac(FlacNumberLength(value) == length);
		return value;
	}

	private static int WriteFlacNumber(Span<byte> bytes, long number)
	{
		int length = FlacNumberLength(number);
		for (int i = length - 1; i >= 1; i--)
		{
			bytes[i] = (byte)(128 | (number & 63));
			number >>= 6;
		}
		bytes[0] = (byte)((length == 1 ? 0 : (255 << (8 - length)) & 255) | (int)number);
		return length;
	}

	private static void SkipFlacSubframe(ref FlacBitReader reader, int block, int bits)
	{
		RequireFlac(reader.Read(1) == 0);
		int type = reader.Read(6);
		if (reader.Read(1) != 0)
		{
			long wasted = reader.SkipUnary() + 1;
			RequireFlac(wasted < bits);
			bits -= (int)wasted;
		}
		if (type == 0) { reader.Skip(bits); return; }
		if (type == 1) { reader.Skip((long)block * bits); return; }
		bool lpc = type >= 32;
		RequireFlac(lpc || type is >= 8 and <= 12);
		int order = lpc ? type - 31 : type - 8;
		RequireFlac(order < block);
		reader.Skip(order * bits);
		if (lpc)
		{
			int precision = reader.Read(4) + 1;
			RequireFlac(precision != 16);
			reader.Skip(5 + order * precision);
		}
		int method = reader.Read(2);
		RequireFlac(method <= 1);
		int riceBits = 4 + method;
		int partitions = 1 << reader.Read(4);
		int perPartition = block / partitions;
		RequireFlac(block % partitions == 0 && perPartition > order);
		for (int partition = 0; partition < partitions; partition++)
		{
			int count = perPartition - (partition == 0 ? order : 0);
			int parameter = reader.Read(riceBits);
			if (parameter == (1 << riceBits) - 1)
				reader.Skip((long)count * reader.Read(5));
			else
				for (int i = 0; i < count; i++)
				{
					reader.SkipUnary();
					reader.Skip(parameter);
				}
		}
	}

	private ref struct FlacBitReader(ReadOnlySpan<byte> bytes, int offset)
	{
		private readonly ReadOnlySpan<byte> _bytes = bytes;
		public long Position { get; private set; } = (long)offset * 8;

		public void Skip(long count)
		{
			RequireFlac(count >= 0 && count <= (long)_bytes.Length * 8 - Position);
			Position += count;
		}

		public int Read(int count)
		{
			int result = 0;
			for (int i = 0; i < count; i++)
			{
				RequireFlac(Position < (long)_bytes.Length * 8);
				result = (result << 1) | ((_bytes[(int)(Position >> 3)] >> (7 - (int)(Position & 7))) & 1);
				Position++;
			}
			return result;
		}

		public long SkipUnary()
		{
			long start = Position;
			while ((Position & 7) != 0)
				if (Read(1) != 0) return Position - start - 1;
			while (Position < (long)_bytes.Length * 8 && _bytes[(int)(Position >> 3)] == 0)
				Position += 8;
			while (Read(1) == 0) { }
			return Position - start - 1;
		}
	}

	private static byte FlacCrc8(ReadOnlySpan<byte> bytes)
	{
		int crc = 0;
		foreach (byte b in bytes)
		{
			crc ^= b;
			for (int i = 0; i < 8; i++) crc = ((crc << 1) ^ ((crc & 128) != 0 ? 7 : 0)) & 255;
		}
		return (byte)crc;
	}

	private static readonly ushort[] FlacCrc16Table = MakeFlacCrc16Table();

	private static ushort[] MakeFlacCrc16Table()
	{
		var table = new ushort[256];
		for (int b = 0; b < table.Length; b++)
		{
			int crc = b << 8;
			for (int i = 0; i < 8; i++) crc = ((crc << 1) ^ ((crc & 32768) != 0 ? 0x8005 : 0)) & 65535;
			table[b] = (ushort)crc;
		}
		return table;
	}

	private static ushort FlacCrc16(ReadOnlySpan<byte> bytes)
	{
		ushort crc = 0;
		foreach (byte b in bytes) crc = (ushort)((crc << 8) ^ FlacCrc16Table[(crc >> 8) ^ b]);
		return crc;
	}

	private static byte[] EncodeFlacTrim(TrimPlan plan, FlacTrim flac, PendingSampleAsset source)
	{
		var original = source.Bytes.Span;
		byte[] result = new byte[checked((int)plan.Output.ByteCount)];
		Span<byte> output = result;
		original[..42].CopyTo(output);
		output[4] = 128; // STREAMINFO is now the only metadata block.
		// Keep valid original block-size bounds, including the fixed block
		// size when the physical last frame is shorter. Recompute frame sizes.
		int minSize = int.MaxValue, maxSize = 0, position = 42;
		for (int i = 0; i < flac.Frames.Count; i++)
		{
			var frame = flac.Frames[i];
			int frameStart = position;
			original.Slice(frame.Offset, 4).CopyTo(output[position..]);
			position += 4;
			position += WriteFlacNumber(output[position..], frame.Variable ? frame.Start - flac.Start : i);
			int extras = frame.HeaderCrc - frame.NumberEnd;
			original.Slice(frame.NumberEnd, extras).CopyTo(output[position..]);
			position += extras;
			output[position] = FlacCrc8(output.Slice(frameStart, position - frameStart));
			position++;
			int payload = frame.End - 2 - (frame.HeaderCrc + 1);
			original.Slice(frame.HeaderCrc + 1, payload).CopyTo(output[position..]);
			position += payload;
			BinaryPrimitives.WriteUInt16BigEndian(output[position..], FlacCrc16(output.Slice(frameStart, position - frameStart)));
			position += 2;
			int size = position - frameStart;
			minSize = Math.Min(minSize, size);
			maxSize = Math.Max(maxSize, size);
		}
		if (position != result.Length) throw new InvalidOperationException("FLAC Trim size did not match its plan.");
		WriteFlacUInt24(output[12..], minSize <= 0xFFFFFF ? minSize : 0);
		WriteFlacUInt24(output[15..], maxSize <= 0xFFFFFF ? maxSize : 0);
		ulong properties = BinaryPrimitives.ReadUInt64BigEndian(output[18..]);
		BinaryPrimitives.WriteUInt64BigEndian(output[18..],
			(properties & ~0xFFFFFFFFFUL) | (ulong)(flac.End - flac.Start));
		output.Slice(26, 16).Clear(); // Original whole-stream MD5 is no longer applicable.
		return result;
	}
}
