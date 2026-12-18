using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// Shared physical-page framing; packet-level and codec-specific
	// qualification are separate from locating a sequential logical link.
	private readonly record struct OggPageInfo(int Length, int LaceCount,
		byte Flags, uint Serial, uint Sequence, long Granule)
	{
		internal bool IsContinuation => (Flags & 1) != 0;
		internal bool IsBos => (Flags & 2) != 0;
		internal bool IsEos => (Flags & 4) != 0;
	}

	private static bool TryReadOggPage(ReadOnlySpan<byte> bytes, out OggPageInfo page)
	{
		page = default;
		if (bytes.Length < 27 || !bytes.StartsWith("OggS"u8) || bytes[4] != 0
			|| (bytes[5] & ~7) != 0) return false;
		int laceCount = bytes[26], length = 27 + laceCount;
		if (length > bytes.Length) return false;
		foreach (byte lace in bytes.Slice(27, laceCount)) length += lace;
		if (length > bytes.Length) return false;
		page = new(length, laceCount, bytes[5],
			BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]),
			BinaryPrimitives.ReadUInt32LittleEndian(bytes[18..]),
			BinaryPrimitives.ReadInt64LittleEndian(bytes[6..]));
		return true;
	}

	private static readonly uint[] OggCrcTable = CreateOggCrcTable();

	private static uint[] CreateOggCrcTable()
	{
		var table = new uint[256];
		for (int i = 0; i < table.Length; i++)
		{
			uint crc = (uint)i << 24;
			for (int bit = 0; bit < 8; bit++)
				crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04c11db7U : 0);
			table[i] = crc;
		}
		return table;
	}

	private static uint OggPageCrc(ReadOnlySpan<byte> page)
	{
		uint crc = 0;
		for (int i = 0; i < page.Length; i++)
		{
			byte value = i is >= 22 and < 26 ? (byte)0 : page[i];
			crc = (crc << 8) ^ OggCrcTable[(byte)((crc >> 24) ^ value)];
		}
		return crc;
	}

	private static bool HasValidOggPageCrc(ReadOnlySpan<byte> page) =>
		OggPageCrc(page) == BinaryPrimitives.ReadUInt32LittleEndian(page[22..]);

	// Ogg chaining is sequential EOS -> BOS, not concurrent streams.
	// Preserve the pre-existing ordinary decoder path for single-stream,
	// multiplexed or otherwise unqualified containers. Once we recognize
	// a sequential chain, never quietly return only a prefix of it.
	private static List<Range>? ReadOggChain(ReadOnlySpan<byte> bytes)
	{
		List<Range>? links = null;
		int linkStart = 0;
		uint serial = 0, sequence = 0;
		bool continued = false;
		for (int pos = 0; pos < bytes.Length;)
		{
			if (!TryReadOggPage(bytes[pos..], out var page))
				return IncompleteOggChain(links);
			if (pos == linkStart)
			{
				if (!page.IsBos || page.IsContinuation) return IncompleteOggChain(links);
				serial = page.Serial;
				sequence = 0;
				continued = false;
			}
			if (page.Serial != serial || page.Sequence != sequence++
				|| page.IsBos != (pos == linkStart) || page.IsContinuation != continued)
				return IncompleteOggChain(links);
			if (page.LaceCount != 0)
				continued = bytes[pos + 26 + page.LaceCount] == 255;
			int end = pos + page.Length;
			if (page.IsEos)
			{
				if (continued) return IncompleteOggChain(links);
				if (end == bytes.Length)
				{
					if (links is null) return null;
					links.Add(linkStart..end);
					// Only multi-link files require the additional CRC
					// pass here; the ordinary decoder validates its pages.
					for (int offset = 0; offset < bytes.Length;)
					{
						if (!TryReadOggPage(bytes[offset..], out var part)
							|| !HasValidOggPageCrc(bytes.Slice(offset, part.Length)))
							throw new InvalidDataException("A chained Ogg stream has an invalid page checksum.");
						offset += part.Length;
					}
					return links;
				}
				// An actual BOS header following EOS identifies another
				// sequential link, including a truncated subsequent link.
				var following = bytes[end..];
				if (following.Length < 6 || !following.StartsWith("OggS"u8)
					|| (following[5] & 2) == 0)
					return IncompleteOggChain(links);
				links ??= new List<Range>();
				links.Add(linkStart..end);
				linkStart = end;
			}
			pos = end;
		}
		return IncompleteOggChain(links);
	}

	private static List<Range>? IncompleteOggChain(List<Range>? links)
	{
		if (links is not null)
			throw new InvalidDataException("The chained Ogg file contains an incomplete or invalid subsequent logical stream.");
		return null;
	}
}
