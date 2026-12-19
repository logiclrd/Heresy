using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

using NAudio.SoundFile;
using NativeWaveFormat = NAudio.Wave.WaveFormat;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	private static Stream EncodeConversionVorbis(SamplePcmData pcm, SampleConversionOption option,
		CancellationToken cancellationToken, IProgress<SampleConversionProgress>? progress)
	{
		using var native = new ConversionSpoolStream();
		progress?.Report(new(SampleConversionPhase.Encoding, 0));
		cancellationToken.ThrowIfCancellationRequested();
		var format = NativeWaveFormat.CreateIeeeFloatWaveFormat(pcm.SampleRate, pcm.ChannelCount);
		using (var writer = new SoundFileWriter(native, format, SoundFileMajorFormat.OggVorbis,
			new SoundFileWriterOptions { VbrQuality = option.Quality!.Value / 10.0, Clipping = true }))
		{
			const int blockFrames = 4096;
			float[] block = new float[blockFrames * pcm.ChannelCount];
			int reported = 0;
			for (long frame = 0; frame < pcm.FrameCount;)
			{
				cancellationToken.ThrowIfCancellationRequested();
				int count = (int)Math.Min(blockFrames, pcm.FrameCount - frame);
				int index = 0;
				for (int i = 0; i < count; i++)
					for (int channel = 0; channel < pcm.ChannelCount; channel++)
					{
						float value = pcm.GetSample(frame + i, channel);
						if (!float.IsFinite(value))
							throw new InvalidDataException("Non-finite PCM cannot be encoded as Vorbis.");
						block[index++] = value;
					}
				writer.WriteSamples(block.AsSpan(0, index));
				frame += count;
				int percent = (int)(frame * 95 / pcm.FrameCount);
				if (percent != reported)
				{
					progress?.Report(new(SampleConversionPhase.Encoding, percent));
					reported = percent;
				}
			}
		}
		cancellationToken.ThrowIfCancellationRequested();
		using var encoded = native.Detach();
		return NormalizeVorbisConversionPages(encoded, pcm, cancellationToken, progress);
	}

	// Native libvorbis places the first overlap-context packet and later
	// audio packets together on a page. With mixed block sizes NVorbis can
	// anchor its initial position using a different overlap coordinate from
	// the page granule. As in compressed-domain Trim, put that first context
	// packet on a zero-granule page of its own. Preserve every packet byte,
	// all later granules and EOS, and recalculate only page sequence/CRCs.
	// Streaming one physical page at a time keeps both outputs spoolable.
	private static Stream NormalizeVorbisConversionPages(Stream source, SamplePcmData pcm,
		CancellationToken cancellationToken, IProgress<SampleConversionProgress>? progress)
	{
		const int maximumPage = 27 + 255 + 255 * 255;
		byte[] pageBuffer = new byte[maximumPage];
		byte[] outputBuffer = new byte[maximumPage];
		using var output = new ConversionSpoolStream();
		source.Position = 0;
		uint serial = 0, inputSequence = 0, outputSequence = 0;
		long packets = 0, lastGranule = 0;
		bool continued = false, eos = false;
		int reported = 95;
		while (source.Position < source.Length)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Span<byte> page = pageBuffer;
			source.ReadExactly(page[..27]);
			int laceCount = page[26];
			source.ReadExactly(page.Slice(27, laceCount));
			var laces = page.Slice(27, laceCount);
			int bodyLength = 0;
			foreach (byte lace in laces) bodyLength += lace;
			var body = page.Slice(27 + laceCount, bodyLength);
			source.ReadExactly(body);
			page = page[..(27 + laceCount + bodyLength)];
			if (eos || laceCount == 0 || !TryReadOggPage(page, out var info)
				|| !HasValidOggPageCrc(page) || info.IsBos != (inputSequence == 0)
				|| info.Sequence != inputSequence || info.IsContinuation != continued)
				throw new InvalidDataException("Vorbis encoder produced invalid Ogg page framing.");
			if (inputSequence++ == 0)
			{
				serial = info.Serial;
				if (laceCount != 1 || bodyLength != 30 || !IsVorbisHeader(body, 1)
					|| BinaryPrimitives.ReadUInt32LittleEndian(body[7..]) != 0
					|| body[11] != pcm.ChannelCount
					|| BinaryPrimitives.ReadUInt32LittleEndian(body[12..]) != pcm.SampleRate
					|| info.Granule != 0)
					throw new InvalidDataException("Vorbis identification does not match the requested Sample format.");
			}
			if (info.Serial != serial)
				throw new InvalidDataException("Vorbis encoder produced multiple logical streams.");

			long before = packets;
			int splitLaces = 0, splitBytes = 0, completedBytes = 0;
			for (int i = 0; i < laces.Length; i++)
			{
				completedBytes += laces[i];
				if (laces[i] < 255 && ++packets == 4)
				{
					splitLaces = i + 1;
					splitBytes = completedBytes;
				}
			}
			continued = laces[^1] == 255;
			if (before < 3 && packets >= 3 && (packets != 3 || continued))
				throw new InvalidDataException("Vorbis setup did not finish on a header-only page.");
			if (packets != before)
			{
				if (info.Granule < lastGranule || (packets <= 3 && info.Granule != 0))
					throw new InvalidDataException("Vorbis encoder produced invalid granule positions.");
				lastGranule = info.Granule;
			}
			else if (info.Granule != -1 && !(packets < 3 && info.Granule == 0))
				throw new InvalidDataException("Vorbis page with no completed packet has an invalid granule.");

			if (splitLaces != 0)
			{
				if (splitLaces == laceCount && info.Granule != 0)
					throw new InvalidDataException("Vorbis first audio packet has a nonzero origin.");
				if (splitLaces < laceCount)
				{
					WriteVorbisConversionPage(output, outputBuffer, (byte)(info.Flags & ~4),
						0, serial, outputSequence++, laces[..splitLaces], body[..splitBytes]);
					WriteVorbisConversionPage(output, outputBuffer, (byte)(info.Flags & ~3),
						packets == 4 ? -1 : info.Granule, serial, outputSequence++, laces[splitLaces..], body[splitBytes..]);
				}
				else
					WriteVorbisConversionPage(output, outputBuffer, info.Flags, info.Granule,
						serial, outputSequence++, laces, body);
			}
			else
				WriteVorbisConversionPage(output, outputBuffer, info.Flags, info.Granule,
					serial, outputSequence++, laces, body);
			eos = info.IsEos;
			if (eos && (continued || info.Granule != pcm.FrameCount || packets < 5))
				throw new InvalidDataException("Vorbis EOS granule does not preserve the source frame count.");
			int percent = 95 + (int)(source.Position * 4 / source.Length);
			if (percent != reported)
			{
				progress?.Report(new(SampleConversionPhase.Encoding, percent));
				reported = percent;
			}
		}
		if (!eos) throw new InvalidDataException("Vorbis encoder produced no complete EOS page.");
		cancellationToken.ThrowIfCancellationRequested();
		return output.Detach();
	}

	private static void WriteVorbisConversionPage(Stream output, Span<byte> buffer, byte flags,
		long granule, uint serial, uint sequence, ReadOnlySpan<byte> laces, ReadOnlySpan<byte> body)
	{
		Span<byte> page = buffer[..(27 + laces.Length + body.Length)];
		page[..27].Clear();
		"OggS"u8.CopyTo(page);
		page[5] = flags;
		BinaryPrimitives.WriteInt64LittleEndian(page[6..], granule);
		BinaryPrimitives.WriteUInt32LittleEndian(page[14..], serial);
		BinaryPrimitives.WriteUInt32LittleEndian(page[18..], sequence);
		page[26] = (byte)laces.Length;
		laces.CopyTo(page[27..]);
		body.CopyTo(page[(27 + laces.Length)..]);
		BinaryPrimitives.WriteUInt32LittleEndian(page[22..], OggPageCrc(page));
		output.Write(page);
	}
}
