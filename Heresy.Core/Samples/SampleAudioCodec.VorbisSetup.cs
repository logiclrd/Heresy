using System;
using System.IO;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// Read just the setup geometry needed to interpret audio packet mode
	// numbers. No codebook reconstruction, spectral decoding or encoding.
	// Vorbis stores fields least-significant bit first, without alignment.
	private ref struct VorbisBits
	{
		private readonly ReadOnlySpan<byte> _bytes;
		private long _position;
		internal VorbisBits(ReadOnlySpan<byte> bytes) { _bytes = bytes; _position = 0; }
		internal int Read(int count)
		{
			if (count < 0 || count > 24 || _position + count > (long)_bytes.Length * 8)
				throw new InvalidDataException("Truncated Vorbis bit field.");
			int value = 0;
			for (int i = 0; i < count; i++, _position++)
				value |= ((_bytes[(int)(_position >> 3)] >> (int)(_position & 7)) & 1) << i;
			return value;
		}

		internal void Skip(long count)
		{
			if (count < 0 || count > (long)_bytes.Length * 8 - _position)
				throw new InvalidDataException("Truncated Vorbis setup field.");
			_position += count;
		}

		internal bool HasOnlyBytePadding()
		{
			long remaining = (long)_bytes.Length * 8 - _position;
			return remaining < 8 && Read((int)remaining) == 0;
		}
	}

	private static int VorbisILog(int value)
	{
		int bits = 0;
		while (value > 0) { bits++; value >>= 1; }
		return bits;
	}

	private static void RequireVorbis(bool condition)
	{
		if (!condition) throw new InvalidDataException("Unsupported Vorbis setup geometry.");
	}

	// Largest integer v for which v^dimensions <= entries, without
	// floating roundoff (lookup type 1) or overflowing a product.
	private static int VorbisLookupValues(int entries, int dimensions)
	{
		int low = 1, high = entries;
		while (low < high)
		{
			int mid = low + (high - low + 1) / 2;
			long product = 1;
			if (mid != 1)
				for (int i = 0; i < dimensions && product <= entries; i++)
					product *= mid;
			if (product <= entries) low = mid;
			else high = mid - 1;
		}
		return low;
	}

	private static bool[] ReadVorbisModes(ReadOnlySpan<byte> setup, int channels)
	{
		var bits = new VorbisBits(setup);
		int bookCount = bits.Read(8) + 1;
		for (int book = 0; book < bookCount; book++)
		{
			RequireVorbis(bits.Read(24) == 0x564342);
			int dimensions = bits.Read(16), entries = bits.Read(24);
			RequireVorbis(dimensions > 0 && entries > 0);
			if (bits.Read(1) != 0)
			{
				int length = bits.Read(5) + 1, done = 0;
				while (done < entries)
				{
					RequireVorbis(length++ <= 32);
					int n = bits.Read(VorbisILog(entries - done));
					RequireVorbis(n <= entries - done);
					done += n;
				}
			}
			else if (bits.Read(1) != 0)
			{
				for (int i = 0; i < entries; i++)
					if (bits.Read(1) != 0) bits.Skip(5);
			}
			else bits.Skip(5L * entries);

			int lookup = bits.Read(4);
			RequireVorbis(lookup <= 2);
			if (lookup != 0)
			{
				bits.Skip(64);
				int valueBits = bits.Read(4) + 1;
				bits.Skip(1);
				long values = lookup == 1 ? VorbisLookupValues(entries, dimensions) : (long)entries * dimensions;
				bits.Skip(values * valueBits);
			}
		}
		int times = bits.Read(6) + 1;
		for (int i = 0; i < times; i++) RequireVorbis(bits.Read(16) == 0);

		int floors = bits.Read(6) + 1;
		var classes = new int[31];
		var classDimensions = new int[16];
		for (int i = 0; i < floors; i++)
		{
			int type = bits.Read(16);
			if (type == 0)
			{
				bits.Skip(8 + 16 + 16 + 6 + 8);
				int books = bits.Read(4) + 1;
				bits.Skip(8 * books);
			}
			else
			{
				RequireVorbis(type == 1);
				int partitions = bits.Read(5), maximum = -1;
				for (int j = 0; j < partitions; j++)
				{
					classes[j] = bits.Read(4);
					maximum = Math.Max(maximum, classes[j]);
				}
				for (int j = 0; j <= maximum; j++)
				{
					classDimensions[j] = bits.Read(3) + 1;
					int subclasses = bits.Read(2);
					if (subclasses != 0) bits.Skip(8);
					bits.Skip(8 * (1 << subclasses));
				}
				bits.Skip(2);
				int rangeBits = bits.Read(4);
				for (int j = 0; j < partitions; j++)
					bits.Skip(classDimensions[classes[j]] * rangeBits);
			}
		}
		int residues = bits.Read(6) + 1;
		var cascades = new int[64];
		for (int i = 0; i < residues; i++)
		{
			RequireVorbis(bits.Read(16) <= 2);
			bits.Skip(72);
			int classifications = bits.Read(6) + 1;
			bits.Skip(8);
			for (int j = 0; j < classifications; j++)
			{
				int low = bits.Read(3);
				cascades[j] = low | (bits.Read(1) != 0 ? bits.Read(5) << 3 : 0);
			}
			for (int j = 0; j < classifications; j++)
				for (int k = 0; k < 8; k++)
					if ((cascades[j] & (1 << k)) != 0) bits.Skip(8);
		}
		int mappings = bits.Read(6) + 1;
		for (int i = 0; i < mappings; i++)
		{
			RequireVorbis(bits.Read(16) == 0);
			int submaps = bits.Read(1) != 0 ? bits.Read(4) + 1 : 1;
			if (bits.Read(1) != 0)
			{
				int coupling = bits.Read(8) + 1, channelBits = VorbisILog(channels - 1);
				for (int j = 0; j < coupling; j++)
				{
					int magnitude = bits.Read(channelBits), angle = bits.Read(channelBits);
					RequireVorbis(magnitude != angle && magnitude < channels && angle < channels);
				}
			}
			RequireVorbis(bits.Read(2) == 0);
			if (submaps > 1)
				for (int j = 0; j < channels; j++) RequireVorbis(bits.Read(4) < submaps);
			for (int j = 0; j < submaps; j++)
			{
				bits.Skip(8); // unused time configuration
				RequireVorbis(bits.Read(8) < floors && bits.Read(8) < residues);
			}
		}
		var modes = new bool[bits.Read(6) + 1];
		for (int i = 0; i < modes.Length; i++)
		{
			modes[i] = bits.Read(1) != 0;
			RequireVorbis(bits.Read(16) == 0 && bits.Read(16) == 0 && bits.Read(8) < mappings);
		}
		RequireVorbis(bits.Read(1) == 1 && bits.HasOnlyBytePadding());
		return modes;
	}
}
