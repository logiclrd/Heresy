using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// Ogg page boundaries are unrelated to Vorbis packet boundaries.
	// Retain complete original packets, including the preceding overlap
	// packet, and construct a fresh single logical bitstream.
	private sealed record VorbisPacket(byte[] Data, long? Granule);
	private sealed record VorbisLayout(uint Serial, List<VorbisPacket> Packets);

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

	private static VorbisLayout? ReadVorbisLayout(ReadOnlySpan<byte> bytes)
	{
		if (!bytes.StartsWith("OggS"u8)) return null;
		var packets = new List<VorbisPacket>();
		using var pending = new MemoryStream();
		bool continued = false, eos = false;
		uint serial = 0, sequence = 0;
		for (int pos = 0; pos < bytes.Length;)
		{
			var page = bytes[pos..];
			if (eos || page.Length < 27 || !page.StartsWith("OggS"u8) || page[4] != 0)
				return null;
			byte flags = page[5];
			int laceCount = page[26];
			if ((flags & ~7) != 0 || ((flags & 1) != 0) != continued
				|| ((flags & 2) != 0) != (pos == 0)
				|| laceCount == 0 || page.Length < 27 + laceCount)
				return null;
			uint pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
			if (pos == 0) serial = pageSerial;
			if (pageSerial != serial || BinaryPrimitives.ReadUInt32LittleEndian(page[18..]) != sequence++)
				return null;
			var laces = page.Slice(27, laceCount);
			int length = 27 + laceCount;
			foreach (byte lace in laces) length += lace;
			if (length > page.Length) return null;
			page = page[..length];
			if (OggPageCrc(page) != BinaryPrimitives.ReadUInt32LittleEndian(page[22..]))
				return null;

			int first = packets.Count, body = 27 + laceCount;
			foreach (byte lace in laces)
			{
				pending.Write(page.Slice(body, lace));
				body += lace;
				continued = lace == 255;
				if (!continued)
				{
					packets.Add(new(pending.ToArray(), null));
					pending.SetLength(0);
				}
			}
			long granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
			if (packets.Count == first)
			{
				// A page with no completed audio packet has no granule;
				// unfinished header packets may carry zero instead.
				if (granule != -1 && !(packets.Count < 3 && granule == 0)) return null;
			}
			else
			{
				if (granule < 0 || (packets.Count <= 3 && granule != 0)) return null;
				packets[^1] = packets[^1] with { Granule = granule };
			}
			// The identification packet occupies the whole BOS page.
			if (pos == 0 && (packets.Count != 1 || continued)) return null;
			// Setup must finish its page; audio begins on a fresh page.
			if (first < 3 && packets.Count >= 3 && (packets.Count != 3 || continued)) return null;
			eos = (flags & 4) != 0;
			if (eos && (continued || packets.Count == first)) return null;
			pos += length;
		}
		return eos && packets.Count >= 5 ? new(serial, packets) : null;
	}

	private static bool IsVorbisHeader(ReadOnlySpan<byte> packet, byte kind) =>
		packet.Length >= 7 && packet[0] == kind && packet[1..].StartsWith("vorbis"u8);

	private static TrimPlan? TryPlanVorbisTrim(ReadOnlySpan<byte> bytes, SamplePcmData pcm, long start, long end)
	{
		try
		{
			var source = ReadVorbisLayout(bytes);
			if (source is null) return null;
			var packets = source.Packets;
			ReadOnlySpan<byte> id = packets[0].Data;
			if (!IsVorbisHeader(id, 1) || id.Length != 30
				|| BinaryPrimitives.ReadUInt32LittleEndian(id[7..]) != 0
				|| id[11] != pcm.ChannelCount
				|| BinaryPrimitives.ReadUInt32LittleEndian(id[12..]) != pcm.SampleRate
				|| id[29] != 1 || !IsVorbisHeader(packets[1].Data, 3)
				|| !IsVorbisHeader(packets[2].Data, 5))
				return null;
			int smallExp = id[28] & 15, largeExp = id[28] >> 4;
			if (smallExp < 6 || largeExp > 13 || smallExp > largeExp) return null;
			int small = 1 << smallExp, large = 1 << largeExp;
			bool[] modes = ReadVorbisModes(packets[2].Data.AsSpan(7), pcm.ChannelCount);
			int modeBits = VorbisILog(modes.Length - 1);
			int count = packets.Count - 3;
			var blocks = new int[count];
			var previous = new int[count];
			var next = new int[count];
			for (int i = 0; i < count; i++)
			{
				var bits = new VorbisBits(packets[i + 3].Data);
				if (bits.Read(1) != 0) return null;
				int mode = bits.Read(modeBits);
				if (mode >= modes.Length) return null;
				blocks[i] = modes[mode] ? large : small;
				previous[i] = modes[mode] && bits.Read(1) != 0 ? large : small;
				next[i] = modes[mode] && bits.Read(1) != 0 ? large : small;
			}
			for (int i = 1; i < count; i++)
			{
				if ((blocks[i] == large && large != small && previous[i] != blocks[i - 1])
					|| (blocks[i - 1] == large && large != small && next[i - 1] != blocks[i]))
					return null;
			}

			// Container granules count packet centers; NVorbis emits the
			// region from the beginning of the left overlap to the beginning
			// of the right overlap. At mixed-window transitions these are
			// not the same boundaries. The first packet establishes context
			// and has no exposed samples in either model.
			var nominal = new long[count];
			var exposed = new long[count];
			long? positionOffset = null;
			for (int i = 0; i < count; i++)
			{
				if (i != 0)
				{
					nominal[i] = nominal[i - 1] + (blocks[i - 1] + blocks[i]) / 4;
					exposed[i] = exposed[i - 1] + blocks[i] / 2 + (previous[i] - next[i]) / 4;
				}
				if (packets[i + 3].Granule is long gp)
				{
					if (i == count - 1)
					{
						if (gp <= nominal[i - 1] || gp > nominal[i]) return null;
						// NVorbis anchors its position at the first completed
						// audio page and clips its final packet at EOS.
						long expected = Math.Min(exposed[i], gp - (positionOffset ?? 0));
						if (expected != pcm.FrameCount || expected <= exposed[i - 1]) return null;
					}
					else
					{
						// Nonzero/negative-origin streams need separate
						// native initial clipping qualification.
						if (gp != nominal[i]) return null;
						positionOffset ??= gp - exposed[i];
					}
				}
			}

			int first = 0;
			while (first + 1 < count - 1 && exposed[first + 1] <= start) first++;
			long physicalStart = exposed[first];
			int last = first + 1;
			while (last < count - 1 && Math.Min(exposed[last], nominal[last] - nominal[first] + physicalStart) < end)
				last++;
			const string format = "Ogg Vorbis (compressed packets)";
			if (first == 0 && last == count - 1)
				return new(new(format, bytes.Length, bytes.Length, true, start, pcm.FrameCount - end, false), ".ogg", null);

			// A new zero-origin stream starts on a warm-up-only page.
			// Keep any end clipping intrinsic to its EOS granule. Where
			// the two overlap coordinate systems differ, retain additional
			// packets as necessary; no Heresy-only decode window is needed.
			long endGranule = Math.Min(nominal[last] - nominal[first], pcm.FrameCount - physicalStart);
			long physicalEnd = Math.Min(exposed[last], physicalStart + endGranule);
			if (physicalEnd < end || endGranule <= nominal[last - 1] - nominal[first])
				return null;
			// If a retained source suffix cannot represent its complete
			// exposed endpoint, do not quietly discard it.
			if (last == count - 1 && physicalEnd != pcm.FrameCount) return null;

			var writer = new VorbisPageWriter(source.Serial);
			writer.Add(packets[0].Data, 0);
			writer.Flush();
			// Optional comments can describe obsolete lengths/loop points.
			// Preserve the identification and setup packets exactly.
			writer.Add([3, 118, 111, 114, 98, 105, 115, 6, 0, 0, 0,
				72, 101, 114, 101, 115, 121, 0, 0, 0, 0, 1], 0);
			writer.Add(packets[2].Data, 0);
			writer.Flush();
			for (int i = first; i <= last; i++)
			{
				writer.Add(packets[i + 3].Data, i == last ? endGranule : nominal[i] - nominal[first]);
				// Force zero initial position; thereafter retain the
				// source grouping where possible rather than one page per packet.
				if (i != last && (i == first || packets[i + 3].Granule.HasValue))
					writer.Flush();
			}
			byte[] candidate = writer.Finish();
			SamplePcmData decoded = Decode(candidate, "trim.ogg");
			if (!pcm.HasSameAudioRange(decoded, physicalStart, physicalEnd)) return null;
			return new(new(format, candidate.Length, bytes.Length, true,
				start - physicalStart, physicalEnd - end), ".ogg", null,
				Compressed: new(candidate, decoded));
		}
		catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException
			or NotSupportedException or InvalidOperationException or OverflowException)
		{
			// Imported PCM remains authoritative; an unqualified stream
			// falls back before the irreversible confirmation.
			return null;
		}
	}

	private sealed class VorbisPageWriter(uint serial)
	{
		private readonly MemoryStream _output = new();
		private readonly byte[] _laces = new byte[255];
		private readonly byte[] _body = new byte[255 * 255];
		private uint _sequence;
		private int _laceCount, _bodyLength;
		private bool _continuation, _packetContinues;
		private long _granule = -1;

		internal void Add(ReadOnlySpan<byte> packet, long granule)
		{
			// Even exact multiples of 255 require a terminal zero lace.
			while (true)
			{
				if (_laceCount == 255) Flush();
				int length = Math.Min(255, packet.Length);
				_laces[_laceCount++] = (byte)length;
				packet[..length].CopyTo(_body.AsSpan(_bodyLength));
				_bodyLength += length;
				packet = packet[length..];
				_packetContinues = length == 255;
				if (!_packetContinues)
				{
					_granule = granule;
					break;
				}
			}
		}

		internal void Flush(bool eos = false)
		{
			if (_laceCount == 0) return;
			Span<byte> header = stackalloc byte[27 + 255];
			header = header[..(27 + _laceCount)];
			header.Clear();
			"OggS"u8.CopyTo(header);
			header[5] = (byte)((_continuation ? 1 : 0) | (_sequence == 0 ? 2 : 0) | (eos ? 4 : 0));
			BinaryPrimitives.WriteInt64LittleEndian(header[6..], _granule);
			BinaryPrimitives.WriteUInt32LittleEndian(header[14..], serial);
			BinaryPrimitives.WriteUInt32LittleEndian(header[18..], _sequence++);
			header[26] = (byte)_laceCount;
			_laces.AsSpan(0, _laceCount).CopyTo(header[27..]);
			byte[] page = new byte[header.Length + _bodyLength];
			header.CopyTo(page);
			_body.AsSpan(0, _bodyLength).CopyTo(page.AsSpan(header.Length));
			BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), OggPageCrc(page));
			_output.Write(page);
			_continuation = _packetContinues;
			_laceCount = _bodyLength = 0;
			_granule = -1;
		}

		internal byte[] Finish()
		{
			Flush(eos: true);
			byte[] result = _output.ToArray();
			_output.Dispose();
			return result;
		}
	}
}
