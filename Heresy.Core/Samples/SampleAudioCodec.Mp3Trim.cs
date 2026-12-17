using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// MPEG Layer III compressed-domain Trim. Audio frames are never
	// re-encoded. A silent reservoir carrier may precede copied warm-up
	// frames; native Xing/LAME gapless fields remove the codec-only context
	// from decoded PCM. The ordinary Sample region handles the remaining
	// sub-frame boundaries. Independently qualify EVERY exposed PCM bit
	// before the plan is offered to the user.
	internal sealed record Mp3Trim(byte[] Encoding, SamplePcmData Pcm);

	private readonly record struct Mp3Header(int Version, int Rate, int Channels,
		int Length, int SideBytes, bool Crc)
	{
		internal int Samples => Version == 3 ? 1152 : 576;
		internal int DataOffset => 4 + (Crc ? 2 : 0) + SideBytes;
		internal int Slots => Length - DataOffset;
		internal int ReservoirLimit => Version == 3 ? 511 : 255;
	}

	private readonly record struct Mp3Frame(int Offset, Mp3Header Header, int Back)
	{
		internal int End => Offset + Header.Length;
		internal int Data => Offset + Header.DataOffset;
	}

	private sealed record Mp3Layout(List<Mp3Frame> Frames, Mp3Header Header,
		int Delay, int Padding, bool HasId3, bool HasLame)
	{
		internal long RawCount => (long)Frames.Count * Header.Samples;
		internal long PcmCount => RawCount - Delay - Padding;
	}

	private static readonly int[] Mpeg1Layer3Rates =
		[0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
	private static readonly int[] Mpeg2Layer3Rates =
		[0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

	private static bool TryReadMp3Header(ReadOnlySpan<byte> bytes, out Mp3Header header)
	{
		header = default;
		if (bytes.Length < 4 || bytes[0] != 255 || (bytes[1] & 224) != 224) return false;
		int version = (bytes[1] >> 3) & 3;
		if (version == 1 || (bytes[1] & 6) != 2) return false; // Layer III only
		int bitrateIndex = bytes[2] >> 4;
		int rateIndex = (bytes[2] >> 2) & 3;
		int mode = bytes[3] >> 6;
		if (bitrateIndex is 0 or 15 || rateIndex == 3 || (bytes[3] & 3) == 2
			|| (mode != 1 && (bytes[3] & 48) != 0)) return false;
		int rate = rateIndex switch { 0 => 44100, 1 => 48000, _ => 32000 };
		rate /= version == 3 ? 1 : version == 2 ? 2 : 4;
		int channels = mode == 3 ? 1 : 2;
		bool crc = (bytes[1] & 1) == 0;
		int side = version == 3 ? (channels == 1 ? 17 : 32) : (channels == 1 ? 9 : 17);
		int length = Mp3FrameLength(version, rate, bitrateIndex) + ((bytes[2] >> 1) & 1);
		header = new(version, rate, channels, length, side, crc);
		return length >= header.DataOffset && length <= bytes.Length;
	}

	private static int Mp3FrameLength(int version, int rate, int bitrateIndex) =>
		(version == 3 ? 144000 * Mpeg1Layer3Rates[bitrateIndex]
			: 72000 * Mpeg2Layer3Rates[bitrateIndex]) / rate;

	private static bool TryReadMp3Frame(ReadOnlySpan<byte> bytes, int offset, out Mp3Frame frame)
	{
		frame = default;
		if (!TryReadMp3Header(bytes[offset..], out var h)) return false;
		int side = offset + 4 + (h.Crc ? 2 : 0);
		var data = bytes.Slice(side, h.SideBytes);
		int back = h.Version == 3 ? (data[0] << 1) | (data[1] >> 7) : data[0];
		if (h.Crc)
		{
			ushort crc = Mp3ProtectionCrc(bytes.Slice(offset + 2, 2), 0xFFFF);
			crc = Mp3ProtectionCrc(data, crc);
			if (crc != BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 4)..])) return false;
		}
		frame = new(offset, h, back);
		return true;
	}

	private static ushort Mp3ProtectionCrc(ReadOnlySpan<byte> bytes, ushort crc)
	{
		foreach (byte value in bytes)
		{
			crc ^= (ushort)(value << 8);
			for (int i = 0; i < 8; i++)
				crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x8005 : 0));
		}
		return crc;
	}

	// Xing flags are ordered frame count, byte count, TOC, quality, then
	// optionally a LAME-format extension. NLayer recognizes LAME delay
	// and padding (not the Lavf/Lavc extension); match the PCM it exposes.
	private static bool TryReadMp3Xing(ReadOnlySpan<byte> frame, Mp3Header h,
		out int count, out int delay, out int padding, out bool hasLame)
	{
		count = delay = padding = 0;
		hasLame = false;
		if (h.Crc || frame.Length - h.DataOffset < 8) return false;
		var data = frame[h.DataOffset..];
		if (!data[..4].SequenceEqual("Xing"u8) && !data[..4].SequenceEqual("Info"u8)) return false;
		uint flags = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
		if ((flags & ~15U) != 0 || (flags & 1) == 0) return false;
		int size = 8 + 4 + ((flags & 2) != 0 ? 4 : 0)
			+ ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
		if (size > data.Length) return false;
		uint frames = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
		if (frames == 0 || frames > int.MaxValue) return false;
		count = (int)frames;
		var lame = data[size..];
		if (lame.Length >= 24 && lame[..4].SequenceEqual("LAME"u8) && (lame[9] & 240) <= 16)
		{
			hasLame = true;
			delay = (lame[21] << 4) | (lame[22] >> 4);
			padding = ((lame[22] & 15) << 8) | lame[23];
		}
		return true;
	}

	private static bool IsMp3Tag(ReadOnlySpan<byte> frame, Mp3Header h)
	{
		// Check both the standard side-data offset and NLayer's CRC-less
		// offset; do not accidentally treat a metadata frame as audio.
		int offset = 4 + h.SideBytes;
		return IsMp3XingAt(frame, offset) || IsMp3XingAt(frame, h.DataOffset)
			|| (frame.Length >= 40 && frame.Slice(36, 4).SequenceEqual("VBRI"u8));
	}

	private static bool IsMp3XingAt(ReadOnlySpan<byte> frame, int offset) =>
		frame.Length - offset >= 4 && (frame.Slice(offset, 4).SequenceEqual("Xing"u8)
			|| frame.Slice(offset, 4).SequenceEqual("Info"u8));

	private static Mp3Layout? ReadMp3Layout(ReadOnlySpan<byte> bytes)
	{
		int position = 0, end = bytes.Length;
		bool id3 = bytes.StartsWith("ID3"u8);
		if (id3)
		{
			if (end < 10 || bytes[3] is < 2 or > 4 || bytes[4] == 255
				|| ((bytes[6] | bytes[7] | bytes[8] | bytes[9]) & 128) != 0) return null;
			int size = (bytes[6] << 21) | (bytes[7] << 14) | (bytes[8] << 7) | bytes[9];
			position = 10 + size + (bytes[3] == 4 && (bytes[5] & 16) != 0 ? 10 : 0);
			if (position > end) return null;
		}
		if (end - position >= 128 && bytes.Slice(end - 128, 3).SequenceEqual("TAG"u8))
			end -= 128;
		if (position >= end || !TryReadMp3Frame(bytes[..end], position, out var first)) return null;
		var format = first.Header;
		int count = 0, delay = 0, padding = 0;
		bool lame = false;
		if (IsMp3Tag(bytes.Slice(position, format.Length), format))
		{
			if (!TryReadMp3Xing(bytes.Slice(position, format.Length), format,
				out count, out delay, out padding, out lame)) return null;
			position = first.End;
		}

		var frames = new List<Mp3Frame>();
		long slots = 0;
		while (position < end)
		{
			if (!TryReadMp3Frame(bytes[..end], position, out var frame)) return null;
			var h = frame.Header;
			if (h.Version != format.Version || h.Rate != format.Rate || h.Channels != format.Channels
				|| h.Slots <= 0 || frame.Back > slots) return null;
			frames.Add(frame);
			slots += h.Slots;
			position = frame.End;
		}
		if (frames.Count == 0 || (count != 0 && count != frames.Count)) return null;
		var layout = new Mp3Layout(frames, format, delay, padding, id3, lame);
		return layout.PcmCount > 0 ? layout : null;
	}

	// NLayer 3.0.0 only applies encoder delay if it fits in its first
	// decoded frame. Native gapless delay is a 12-bit sample count and
	// can legally span multiple MPEG frames. For structurally qualified
	// untagged Xing/LAME streams, explicitly decode the raw audio and
	// apply the full delay/padding. Ordinary imports retain existing
	// behavior; ID3-based gapless metadata is not overridden.
	private static SamplePcmData? TryDecodeMultiFrameMp3Delay(ReadOnlySpan<byte> bytes)
	{
		if (!TryReadMp3Header(bytes, out var h)
			|| !TryReadMp3Xing(bytes[..h.Length], h, out _, out int delay, out _, out bool lame)
			|| !lame || delay <= h.Samples) return null;
		var layout = ReadMp3Layout(bytes);
		if (layout is null || layout.HasId3) return null;
		var raw = DecodeMp3Core(bytes.Slice(layout.Frames[0].Offset,
			layout.Frames[^1].End - layout.Frames[0].Offset));
		if (raw.FrameCount != layout.RawCount || raw.SampleRate != h.Rate || raw.ChannelCount != h.Channels)
			return null;
		return raw.Slice(layout.Delay, layout.RawCount - layout.Padding);
	}

	private static TrimPlan? TryPlanMp3Trim(ReadOnlySpan<byte> bytes, SamplePcmData pcm, long start, long end)
	{
		var source = ReadMp3Layout(bytes);
		if (source is null || source.PcmCount != pcm.FrameCount
			|| source.Header.Rate != pcm.SampleRate || source.Header.Channels != pcm.ChannelCount)
			return null;
		// A pre-existing multi-frame delay accompanied by ID3 can be
		// interpreted differently by the decoder; don't guess.
		if (source.HasId3 && source.Delay > source.Header.Samples) return null;
		int block = source.Header.Samples;
		long rawStart = start + source.Delay, rawEnd = end + source.Delay;
		int firstWanted = (int)(rawStart / block);
		int lastWanted = (int)((rawEnd + block - 1) / block);

		// Hybrid overlap plus synthesis filterbank history require two
		// granules of actual preceding audio: one MPEG-1 or two LSF frames.
		// Gather any older reservoir bytes needed by the copied frames.
		int warmup = source.Header.Version == 3 ? 1 : 2;
		int first = Math.Max(0, firstWanted - warmup);
		long physicalStart = Math.Max(0, (long)firstWanted * block - source.Delay);
		int borrowed = 0;
		if (physicalStart > 0 && first > 0)
		{
			long available = 0;
			for (int i = first; i < source.Frames.Count && available < source.Header.ReservoirLimit; i++)
			{
				borrowed = Math.Max(borrowed, (int)Math.Max(0, source.Frames[i].Back - available));
				available += source.Frames[i].Header.Slots;
			}
		}
		// A carrier replaces one complete coded frame's worth of overhead.
		// If we cannot remove even one whole encoded frame, preserve the
		// existing prefix and its exposed PCM instead of hiding more audio.
		if (physicalStart == 0 || first <= (borrowed > 0 ? 1 : 0))
		{
			first = borrowed = 0;
			physicalStart = 0;
		}

		// Retain one native postroll frame when available: players that
		// compensate the synthesis delay can then emit the full logical
		// tail. This extra frame is codec padding, not an authored region.
		int last = Math.Min(source.Frames.Count, lastWanted + 1);
		long physicalEnd = Math.Min(pcm.FrameCount, (long)lastWanted * block - source.Delay);
		if (last == source.Frames.Count)
			physicalEnd = pcm.FrameCount; // no encoded suffix to remove
		bool remove = first != 0 || last != source.Frames.Count;
		string format = $"MPEG-{(source.Header.Version == 3 ? "1" : source.Header.Version == 2 ? "2" : "2.5")} Layer III (compressed frames)";
		if (!remove)
			return new(new(format, bytes.Length, bytes.Length, true, start, pcm.FrameCount - end, false), ".mp3", null);

		int seedCount = borrowed > 0 ? 1 : 0;
		int outputDelay = checked((int)(source.Delay + physicalStart - (long)first * block + seedCount * block));
		int outputPadding = checked((int)((long)last * block - (source.Delay + physicalEnd)));
		if (outputDelay is < 0 or > 4095 || outputPadding is < 0 or > 4095) return null;
		int audioSize = source.Frames[last - 1].End - source.Frames[first].Offset;
		// Some demuxers use the mode and low header flags as part of
		// the initial synchronization mask. Match the first copied frame
		// so they do not skip the valid reservoir carrier as junk.
		byte modeAndFlags = bytes[source.Frames[first].Offset + 3];
		var tag = CreateMp3SyntheticFrame(source.Header, 52, modeAndFlags);
		var seed = seedCount != 0 ? CreateMp3SyntheticFrame(source.Header, borrowed, modeAndFlags) : Array.Empty<byte>();
		if (seedCount != 0)
		{
			// The silent carrier has zero side information. Fill only
			// its final slots with the exact previous main-data bytes.
			// All copied headers, side info, CRCs and slots remain intact.
			int left = borrowed, position = seed.Length;
			for (int i = first - 1; i >= 0 && left > 0; i--)
			{
				var frame = source.Frames[i];
				int take = Math.Min(left, frame.Header.Slots);
				position -= take;
				bytes.Slice(frame.End - take, take).CopyTo(seed.AsSpan(position));
				left -= take;
			}
			if (left != 0) return null;
		}
		// A gapless-aware decoder may compensate its 529-PCM-frame
		// synthesis delay at both ends. If the original stream ends with
		// insufficient padding, append one valid silent postroll frame.
		// This preserves the declared audible length in those players
		// too, without changing any original compressed audio frame.
		const int synthesisDelay = 529;
		byte[] postroll = Array.Empty<byte>();
		if (outputPadding < synthesisDelay)
		{
			postroll = CreateMp3SyntheticFrame(source.Header, 1, bytes[source.Frames[last - 1].Offset + 3]);
			outputPadding += block;
		}
		int size = checked(tag.Length + seed.Length + audioSize + postroll.Length);
		byte[] candidate = new byte[size];
		tag.CopyTo(candidate, 0);
		seed.CopyTo(candidate, tag.Length);
		bytes.Slice(source.Frames[first].Offset, audioSize).CopyTo(candidate.AsSpan(tag.Length + seed.Length));
		postroll.CopyTo(candidate, tag.Length + seed.Length + audioSize);
		WriteMp3Xing(candidate.AsSpan(0, tag.Length), candidate.AsSpan(tag.Length),
			source.Header, last - first + seedCount + (postroll.Length == 0 ? 0 : 1), outputDelay, outputPadding);

		try
		{
			// Unlike FLAC, a structurally valid MP3 candidate is not proof
			// of decoder state convergence. Qualify it before confirmation;
			// if not exact, offer the pre-existing lossless PCM fallback.
			SamplePcmData decoded = Decode(candidate, "trim.mp3");
			if (!pcm.HasSameAudioRange(decoded, physicalStart, physicalEnd)) return null;
			return new(new(format, candidate.Length, bytes.Length, true,
				start - physicalStart, physicalEnd - end), ".mp3", null, Mp3: new(candidate, decoded));
		}
		catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or NotSupportedException or InvalidOperationException)
		{
			return null;
		}
	}

	private static byte[] CreateMp3SyntheticFrame(Mp3Header model, int slots, byte modeAndFlags)
	{
		int dataOffset = 4 + model.SideBytes; // no protection CRC
		int bitrateIndex = 1;
		while (Mp3FrameLength(model.Version, model.Rate, bitrateIndex) < dataOffset + slots)
			bitrateIndex++;
		byte[] frame = new byte[Mp3FrameLength(model.Version, model.Rate, bitrateIndex)];
		int rate = model.Rate * (model.Version == 3 ? 1 : model.Version == 2 ? 2 : 4);
		int rateIndex = rate == 44100 ? 0 : rate == 48000 ? 1 : 2;
		frame[0] = 255;
		frame[1] = (byte)(224 | (model.Version << 3) | 3); // sync, Layer III, no CRC
		frame[2] = (byte)((bitrateIndex << 4) | (rateIndex << 2));
		frame[3] = (byte)(modeAndFlags & 0xCF); // same mode and flags, no stereo extension
		return frame;
	}

	private static void WriteMp3Xing(Span<byte> tag, ReadOnlySpan<byte> audio,
		Mp3Header model, int frames, int delay, int padding)
	{
		int offset = 4 + model.SideBytes;
		"Xing"u8.CopyTo(tag[offset..]);
		BinaryPrimitives.WriteUInt32BigEndian(tag[(offset + 4)..], 3);
		BinaryPrimitives.WriteUInt32BigEndian(tag[(offset + 8)..], (uint)frames);
		BinaryPrimitives.WriteUInt32BigEndian(tag[(offset + 12)..], (uint)(tag.Length + audio.Length));
		int lame = offset + 16;
		// LAME tag dialect marker, not a claim that the source audio was
		// encoded by LAME. Preserve no stale ReplayGain/seek/encoder fields.
		"LAMEHeres"u8.CopyTo(tag[lame..]);
		tag[lame + 21] = (byte)(delay >> 4);
		tag[lame + 22] = (byte)((delay << 4) | (padding >> 8));
		tag[lame + 23] = (byte)padding;
		BinaryPrimitives.WriteUInt32BigEndian(tag[(lame + 28)..], (uint)(tag.Length + audio.Length));
		BinaryPrimitives.WriteUInt16BigEndian(tag[(lame + 32)..], Mp3TagCrc(audio));
		BinaryPrimitives.WriteUInt16BigEndian(tag[(lame + 34)..], Mp3TagCrc(tag[..(lame + 34)]));
	}

	private static ushort Mp3TagCrc(ReadOnlySpan<byte> bytes)
	{
		ushort crc = 0;
		foreach (byte value in bytes)
		{
			crc ^= value;
			for (int i = 0; i < 8; i++)
				crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0));
		}
		return crc;
	}
}
