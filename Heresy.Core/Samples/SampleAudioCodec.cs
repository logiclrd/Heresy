using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;

using Codec.Flac;
using NLayer;
using FileFormat.Aiff;

using NVorbis;

namespace Heresy.Core.Samples;

/// <summary>
/// Load/import-time decoder for encoded sample assets. Realtime playback must
/// never invoke this layer.
/// </summary>
public static partial class SampleAudioCodec
{
	public static SamplePcmData Decode(ReadOnlySpan<byte> encoded, string sourceName)
		=> Decode(encoded, sourceName, null);

	private static SamplePcmData Decode(ReadOnlySpan<byte> encoded, string sourceName,
		Action<int>? decodeProgress)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

		if (encoded.Length >= 12
			&& encoded[..4].SequenceEqual("RIFF"u8)
			&& encoded.Slice(8, 4).SequenceEqual("WAVE"u8))
		{
			return DecodeWave(encoded, decodeProgress);
		}

		if (encoded.Length >= 4
			&& encoded[..4].SequenceEqual("fLaC"u8))
		{
			return DecodeFlac(encoded, decodeProgress);
		}

		if (encoded.Length >= 4
			&& encoded[..4].SequenceEqual("OggS"u8))
		{
			return DecodeVorbis(encoded, decodeProgress);
		}

		if (encoded.Length >= 12
			&& encoded[..4].SequenceEqual("FORM"u8)
			&& (encoded.Slice(8, 4).SequenceEqual("AIFF"u8)
				|| encoded.Slice(8, 4).SequenceEqual("AIFC"u8)))
		{
			return DecodeAiff(encoded, decodeProgress);
		}

		if (LooksLikeMp3(encoded, sourceName))
			return DecodeMp3(encoded, decodeProgress);

		throw new NotSupportedException(
			$"Sample '{sourceName}' is not in a supported encoded audio format. Supported formats are WAVE, FLAC, MP3, OGG Vorbis and AIFF.");
	}

	/// <summary>Lossless encoding of the canonical decoded float PCM, without
	/// normalization, clipping, integer quantization, or resampling.
	/// WAVE_FORMAT_EXTENSIBLE with an unspecified channel mask preserves
	/// arbitrary channel order; the fact chunk records native frame count.</summary>
	public static byte[] EncodeFloatWave(SamplePcmData pcm)
	{
		ArgumentNullException.ThrowIfNull(pcm);
		int blockAlign = checked(pcm.ChannelCount * sizeof(float));
		if (blockAlign > ushort.MaxValue)
			throw new NotSupportedException("Too many channels for WAVE block alignment.");
		int dataSize = checked((int)(pcm.FrameCount * blockAlign));
		byte[] result = new byte[checked(80 + dataSize)];
		WriteConversionWaveHeader(result.AsSpan(0, 80), pcm, 32, floatingPoint: true, dataSize);
		int offset = 80;
		for (long frame = 0; frame < pcm.FrameCount; frame++)
			for (int channel = 0; channel < pcm.ChannelCount; channel++, offset += 4)
				BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offset, 4),
					BitConverter.SingleToInt32Bits(pcm.GetSample(frame, channel)));
		return result;
	}

	private static SamplePcmData DecodeFlac(
		ReadOnlySpan<byte> encoded, Action<int>? progress = null)
	{
		FlacCodec.AudioProperties properties =
			FlacCodec.ReadAudioProperties(encoded);
		using MemoryStream input =
			new(encoded.ToArray(), writable: false);
		using MemoryStream output = progress is not null && properties.TotalSamples > 0
			? new FlacDecodeProgressStream(checked(properties.TotalSamples * properties.Channels * ((properties.BitsPerSample + 7) / 8)), progress)
			: new MemoryStream();
		FlacCodec.Decompress(input, output);
		progress?.Invoke(75);
		return DecodeIntegerPcm(
			output.GetBuffer().AsSpan(0, checked((int)output.Length)),
			properties.SampleRate,
			properties.Channels,
			properties.BitsPerSample,
			littleEndian: true,
			eightBitUnsigned: true, progress is null ? null : percent => progress(75 + percent * 25 / 100));
	}

	// The managed decoder writes one complete PCM frame block at a time.
	// This supplies real decode progress and cancellation without changing
	// the existing codec or introducing a second decoding implementation.
	private sealed class FlacDecodeProgressStream(long expectedBytes, Action<int> report) : MemoryStream
	{
		private void Report() => report((int)Math.Min(75, Length * 75 / expectedBytes));
		public override void Write(byte[] buffer, int offset, int count)
		{
			base.Write(buffer, offset, count);
			Report();
		}
		public override void Write(ReadOnlySpan<byte> buffer)
		{
			base.Write(buffer);
			Report();
		}
	}

	internal static SamplePcmData DecodeMp3Conversion(ReadOnlySpan<byte> encoded, SamplePcmData source,
		int? targetKbps, Action<int>? progress = null) => DecodeMp3(encoded, progress, source, targetKbps);

	private static SamplePcmData DecodeMp3(ReadOnlySpan<byte> encoded, Action<int>? progress = null,
		SamplePcmData? conversionSource = null, int? targetKbps = null)
	{
		// NLayer 3.0.x applies only the tag's encoder delay (and only if
		// it fits in the first decoded MPEG frame). For qualified gapless
		// streams, bypass its tag processing and select the standard
		// decoder window ourselves, including the 529-frame synth delay.
		var layout = ReadMp3Layout(encoded, progress);
		if (conversionSource is not null && (layout is not { HasGapless: true }
			|| layout.PcmCount != conversionSource.FrameCount
			|| layout.Header.Rate != conversionSource.SampleRate
			|| layout.Header.Channels != conversionSource.ChannelCount))
			throw new InvalidDataException("MP3 encoder did not supply a qualified gapless timeline.");
		if (targetKbps is int target && layout is not null)
		{
			// ReadMp3Layout already traversed the contiguous native audio
			// frames, checked geometry and excluded the first metadata frame.
			// Never treat its possibly different bitrate as an audio target.
			for (int i = 0; i < layout.Frames.Count; i++)
			{
				if ((i & 255) == 0) progress?.Invoke(0);
				var frame = layout.Frames[i];
				if (frame.Header.BitrateKbps != target
					|| IsMp3Tag(encoded.Slice(frame.Offset, frame.Header.Length), frame.Header))
					throw new InvalidDataException($"MP3 encoder did not supply the requested constant {target} kb/s audio-frame bitrate.");
			}
		}
		if (layout is { HasGapless: true })
			return DecodeMp3Core(encoded.Slice(layout.Frames[0].Offset,
				layout.Frames[^1].End - layout.Frames[0].Offset), progress, layout);

		// Preserve ordinary permissive decoding for untagged/unsupported
		// streams. Without a qualified tag we cannot infer the original
		// encoder delay, padding, or the intended source timeline.
		return DecodeMp3Core(encoded, progress);
	}

	private static SamplePcmData DecodeMp3Core(ReadOnlySpan<byte> encoded, Action<int>? progress = null,
		Mp3Layout? layout = null)
	{
		// One continuous decoder preserves bit reservoir and synthesis
		// history across every frame, including the discarded priming PCM.
		using MemoryStream input = new(encoded.ToArray(), writable: false);
		using MpegFile reader = new(input);
		int channels = reader.Channels;
		int sampleRate = reader.SampleRate;
		if (channels is < 1 or > 2 || sampleRate <= 0
			|| (layout is not null && (channels != layout.Header.Channels || sampleRate != layout.Header.Rate)))
			throw new InvalidDataException("The MP3 file declares an invalid sample rate or channel count.");

		float[] block = new float[8192];
		ArrayBufferWriter<float> pcm = new();
		long start = (long)(layout?.Delay ?? 0) * channels;
		long end = layout is null ? long.MaxValue : (layout.RawCount - layout.Padding) * channels;
		long expected = layout is not null ? layout.RawCount * channels
			: progress is not null ? reader.Length / sizeof(float) : 0;
		long position = 0;
		while (true)
		{
			int read = reader.ReadSamples(block, 0, block.Length);
			if (read <= 0) break;
			long from = Math.Max(start, position), to = Math.Min(end, position + read);
			if (to > from)
			{
				int count = (int)(to - from);
				block.AsSpan((int)(from - position), count).CopyTo(pcm.GetSpan(count));
				pcm.Advance(count);
			}
			position += read;
			progress?.Invoke(expected > 0 ? (int)Math.Min(100, position * 100 / expected) : 0);
		}
		if (pcm.WrittenCount == 0 || pcm.WrittenCount % channels != 0
			|| (layout is not null && (position != expected || pcm.WrittenCount != layout.PcmCount * channels)))
			throw new InvalidDataException("The MP3 decoder did not produce the expected complete PCM sample frames.");
		progress?.Invoke(100);
		return new SamplePcmData(sampleRate, channels, pcm.WrittenSpan);
	}

	private static SamplePcmData DecodeVorbis(ReadOnlySpan<byte> encoded, Action<int>? progress = null)
	{
		var links = ReadOggChain(encoded);
		ArrayBufferWriter<float> samples = new();
		float[] buffer = new float[8192];
		int sampleRate = 0, channels = 0;
		if (links is null)
			DecodeVorbisLink(encoded, buffer, samples, ref sampleRate, ref channels, progress);
		else
		{
			// Decode every link with fresh overlap and granule state, just
			// as if it had been imported independently. The native PCM
			// model has one sample rate and one channel count.
			foreach (Range link in links)
				DecodeVorbisLink(encoded[link], buffer, samples, ref sampleRate, ref channels);
		}
		return new SamplePcmData(sampleRate, channels, samples.WrittenSpan);
	}

	private static void DecodeVorbisLink(ReadOnlySpan<byte> encoded, float[] buffer,
		ArrayBufferWriter<float> samples, ref int sampleRate, ref int channels, Action<int>? progress = null)
	{
		using MemoryStream input = new(encoded.ToArray(), writable: false);
		using VorbisReader reader = new(input, false);
		if (reader.SampleRate <= 0 || reader.Channels <= 0)
			throw new InvalidDataException("The Vorbis stream declares an invalid sample rate or channel count.");
		if (channels == 0)
		{
			sampleRate = reader.SampleRate;
			channels = reader.Channels;
		}
		else if (sampleRate != reader.SampleRate || channels != reader.Channels)
			throw new NotSupportedException(
				$"A chained Vorbis file changes from {sampleRate} Hz, {channels} channels to "
				+ $"{reader.SampleRate} Hz, {reader.Channels} channels. "
				+ "Each logical stream must have the same sample rate and channel count to import as one Sample.");

		int blockLength = buffer.Length - buffer.Length % channels;
		long totalFrames = progress is null ? 0 : reader.TotalSamples;
		while (true)
		{
			int read = reader.ReadSamples(buffer, 0, blockLength);
			if (read <= 0) break;
			buffer.AsSpan(0, read).CopyTo(samples.GetSpan(read));
			samples.Advance(read);
			if (progress is not null)
				progress(totalFrames > 0 ? (int)Math.Min(100, samples.WrittenCount / channels * 100L / totalFrames) : 0);
		}
	}

	private static SamplePcmData DecodeAiff(
		ReadOnlySpan<byte> encoded, Action<int>? progress = null)
	{
		AiffReader.ParsedAiff parsed =
			new AiffReader().Read(encoded);

		if (parsed.NumChannels <= 0)
			throw new InvalidDataException(
				"The AIFF file declares no audio channels.");
		if (parsed.SampleRate <= 0)
			throw new InvalidDataException(
				"The AIFF file declares an invalid sample rate.");

		string compression =
			parsed.CompressionId;
		if (!parsed.IsAifc
			|| compression is "NONE" or "twos")
		{
			return DecodeIntegerPcm(
				parsed.SoundData,
				parsed.SampleRate,
				parsed.NumChannels,
				parsed.BitsPerSample,
				littleEndian: false,
				eightBitUnsigned: false, progress: progress);
		}

		if (compression == "sowt")
		{
			return DecodeIntegerPcm(
				parsed.SoundData,
				parsed.SampleRate,
				parsed.NumChannels,
				parsed.BitsPerSample,
				littleEndian: true,
				eightBitUnsigned: false, progress: progress);
		}

		if (compression is "fl32" or "FL32")
		{
			return DecodeFloatingPcm(
				parsed.SoundData,
				parsed.SampleRate,
				parsed.NumChannels,
				bitsPerSample: 32,
				littleEndian: false, progress: progress);
		}

		if (compression is "fl64" or "FL64")
		{
			return DecodeFloatingPcm(
				parsed.SoundData,
				parsed.SampleRate,
				parsed.NumChannels,
				bitsPerSample: 64,
				littleEndian: false, progress: progress);
		}

		throw new NotSupportedException(
			$"AIFC compression '{compression}' is not supported as a Heresy sample.");
	}

	private static bool LooksLikeMp3(
		ReadOnlySpan<byte> encoded,
		string sourceName)
	{
		if (encoded.Length >= 3
			&& encoded[..3].SequenceEqual("ID3"u8))
		{
			return true;
		}

		if (encoded.Length >= 2
			&& encoded[0] == 0xFF
			&& (encoded[1] & 0xE0) == 0xE0)
		{
			return true;
		}

		return string.Equals(
			Path.GetExtension(sourceName),
			".mp3",
			StringComparison.OrdinalIgnoreCase);
	}

	private static SamplePcmData DecodeIntegerPcm(
		ReadOnlySpan<byte> bytes,
		int sampleRate,
		int channels,
		int bitsPerSample,
		bool littleEndian,
		bool eightBitUnsigned,
		Action<int>? progress = null)
	{
		if (sampleRate <= 0)
			throw new InvalidDataException(
				"The sample rate must be positive.");
		if (channels <= 0)
			throw new InvalidDataException(
				"The channel count must be positive.");
		if (bitsPerSample is < 4 or > 32)
		{
			throw new NotSupportedException(
				$"{bitsPerSample}-bit integer PCM is not supported.");
		}

		int bytesPerSample =
			(bitsPerSample + 7) / 8;
		int blockAlign =
			checked(channels * bytesPerSample);
		if (bytes.Length % blockAlign != 0)
		{
			throw new InvalidDataException(
				"The decoded PCM is not an integral number of sample frames.");
		}

		int sampleCount =
			bytes.Length / bytesPerSample;
		float[] samples =
			new float[sampleCount];
		double scale =
			Math.Pow(
				2.0,
				bitsPerSample - 1);

		for (int index = 0; index < sampleCount; index++)
		{
			if ((index & 4095) == 0) progress?.Invoke((int)((long)index * 100 / sampleCount));
			ReadOnlySpan<byte> value =
				bytes.Slice(
					index * bytesPerSample,
					bytesPerSample);
			long integer =
				ReadSignedInteger(
					value,
					littleEndian,
					bitsPerSample,
					eightBitUnsigned);
			samples[index] =
				(float)(integer / scale);
		}
		progress?.Invoke(100);

		return new SamplePcmData(
			sampleRate,
			channels,
			samples);
	}

	private static long ReadSignedInteger(
		ReadOnlySpan<byte> value,
		bool littleEndian,
		int bitsPerSample,
		bool eightBitUnsigned)
	{
		if (bitsPerSample == 8)
		{
			return eightBitUnsigned
				? value[0] - 128
				: unchecked((sbyte)value[0]);
		}

		ulong raw = 0;
		if (littleEndian)
		{
			for (int index = value.Length - 1; index >= 0; index--)
				raw = (raw << 8) | value[index];
		}
		else
		{
			for (int index = 0; index < value.Length; index++)
				raw = (raw << 8) | value[index];
		}

		int storageBits =
			value.Length * 8;
		ulong signBit =
			1UL << (storageBits - 1);
		if ((raw & signBit) != 0)
			raw |= ulong.MaxValue << storageBits;

		return unchecked((long)raw);
	}

	private static SamplePcmData DecodeFloatingPcm(
		ReadOnlySpan<byte> bytes,
		int sampleRate,
		int channels,
		int bitsPerSample,
		bool littleEndian, Action<int>? progress = null)
	{
		int bytesPerSample =
			bitsPerSample / 8;
		int blockAlign =
			checked(channels * bytesPerSample);
		if (bytes.Length % blockAlign != 0)
		{
			throw new InvalidDataException(
				"The decoded floating-point PCM is not an integral number of sample frames.");
		}

		int sampleCount =
			bytes.Length / bytesPerSample;
		float[] samples =
			new float[sampleCount];

		for (int index = 0; index < sampleCount; index++)
		{
			if ((index & 4095) == 0) progress?.Invoke((int)((long)index * 100 / sampleCount));
			ReadOnlySpan<byte> value =
				bytes.Slice(
					index * bytesPerSample,
					bytesPerSample);
			samples[index] =
				bitsPerSample switch
				{
					32 => BitConverter.Int32BitsToSingle(
						littleEndian
							? BinaryPrimitives.ReadInt32LittleEndian(value)
							: BinaryPrimitives.ReadInt32BigEndian(value)),
					64 => (float)BitConverter.Int64BitsToDouble(
						littleEndian
							? BinaryPrimitives.ReadInt64LittleEndian(value)
							: BinaryPrimitives.ReadInt64BigEndian(value)),
					_ => throw new NotSupportedException(
						$"{bitsPerSample}-bit floating-point PCM is not supported."),
				};
		}

		progress?.Invoke(100);
		return new SamplePcmData(
			sampleRate,
			channels,
			samples);
	}

	private static SamplePcmData DecodeWave(
		ReadOnlySpan<byte> bytes, Action<int>? progress = null)
	{
		WaveFormat? format = null;
		ReadOnlySpan<byte> data = default;
		bool haveData = false;
		int offset = 12;

		while (offset < bytes.Length)
		{
			if (bytes.Length - offset < 8)
				throw new InvalidDataException(
					"The WAVE file ends inside a chunk header.");

			ReadOnlySpan<byte> chunkHeader = bytes.Slice(offset, 8);
			offset += 8;
			string id = Encoding.ASCII.GetString(chunkHeader[..4]);
			uint chunkSize =
				BinaryPrimitives.ReadUInt32LittleEndian(
					chunkHeader.Slice(4, 4));
			if (chunkSize > int.MaxValue
				|| bytes.Length - offset < chunkSize)
			{
				throw new InvalidDataException(
					"The WAVE file contains an invalid or truncated chunk.");
			}

			ReadOnlySpan<byte> chunk =
				bytes.Slice(offset, checked((int)chunkSize));
			if (id == "fmt ")
				format = ParseFormat(chunk);
			else if (id == "data")
			{
				data = chunk;
				haveData = true;
			}

			offset = checked(offset + (int)chunkSize);
			if ((chunkSize & 1U) != 0)
			{
				if (offset >= bytes.Length)
					throw new InvalidDataException(
						"The WAVE file is missing chunk padding.");
				offset++;
			}

			if (format.HasValue && haveData)
				break;
		}

		if (!format.HasValue)
			throw new InvalidDataException(
				"The WAVE file does not contain a fmt chunk.");
		if (!haveData)
			throw new InvalidDataException(
				"The WAVE file does not contain a data chunk.");

		return DecodeSamples(format.Value, data, progress);
	}

	private static WaveFormat ParseFormat(
		ReadOnlySpan<byte> bytes)
	{
		if (bytes.Length < 16)
			throw new InvalidDataException(
				"The WAVE fmt chunk is too short.");

		ushort formatTag =
			BinaryPrimitives.ReadUInt16LittleEndian(bytes[..2]);
		ushort channels =
			BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(2, 2));
		uint sampleRate =
			BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
		ushort blockAlign =
			BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(12, 2));
		ushort bitsPerSample =
			BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(14, 2));

		if (formatTag == 0xFFFE)
		{
			if (bytes.Length < 40)
				throw new InvalidDataException(
					"The extensible WAVE fmt chunk is too short.");

			uint subFormat =
				BinaryPrimitives.ReadUInt32LittleEndian(
					bytes.Slice(24, 4));
			formatTag =
				subFormat switch
				{
					1U => 1,
					3U => 3,
					_ => throw new NotSupportedException(
						$"WAVE extensible subformat {subFormat} is not supported."),
				};
		}

		if (channels == 0)
			throw new InvalidDataException(
				"The WAVE file declares zero channels.");
		if (sampleRate == 0 || sampleRate > int.MaxValue)
			throw new InvalidDataException(
				"The WAVE file declares an invalid sample rate.");

		int bytesPerSample = (bitsPerSample + 7) / 8;
		if (bytesPerSample == 0
			|| blockAlign != checked(channels * bytesPerSample))
		{
			throw new InvalidDataException(
				"The WAVE block alignment does not match its channel/sample format.");
		}

		if (formatTag == 1
			&& bitsPerSample is not (8 or 16 or 24 or 32))
		{
			throw new NotSupportedException(
				$"{bitsPerSample}-bit PCM WAVE samples are not supported.");
		}
		if (formatTag == 3
			&& bitsPerSample is not (32 or 64))
		{
			throw new NotSupportedException(
				$"{bitsPerSample}-bit floating-point WAVE samples are not supported.");
		}
		if (formatTag is not (1 or 3))
			throw new NotSupportedException(
				$"WAVE format tag {formatTag} is not supported.");

		return new WaveFormat(
			formatTag,
			channels,
			checked((int)sampleRate),
			blockAlign,
			bitsPerSample);
	}

	private static SamplePcmData DecodeSamples(
		WaveFormat format,
		ReadOnlySpan<byte> bytes, Action<int>? progress = null)
	{
		if (bytes.Length % format.BlockAlign != 0)
			throw new InvalidDataException(
				"The WAVE data chunk is not an integral number of sample frames.");

		int frameCount = bytes.Length / format.BlockAlign;
		int sampleCount = checked(frameCount * format.Channels);
		float[] samples = new float[sampleCount];
		int bytesPerSample = format.BlockAlign / format.Channels;

		for (int index = 0; index < sampleCount; index++)
		{
			if (progress is not null && (index & 0x3FFF) == 0)
				progress((int)((long)index * 100 / sampleCount));
			ReadOnlySpan<byte> value =
				bytes.Slice(index * bytesPerSample, bytesPerSample);
			samples[index] =
				format.FormatTag == 1
					? DecodeInteger(value, format.BitsPerSample)
					: DecodeFloat(value, format.BitsPerSample);
		}

		progress?.Invoke(100);
		return new SamplePcmData(
			format.SampleRate,
			format.Channels,
			samples);
	}

	private static float DecodeInteger(
		ReadOnlySpan<byte> value,
		ushort bitsPerSample)
		=> bitsPerSample switch
		{
			8 => (value[0] - 128) / 128.0f,
			16 => BinaryPrimitives.ReadInt16LittleEndian(value) / 32768.0f,
			24 => DecodeInt24(value) / 8388608.0f,
			32 => (float)(
				BinaryPrimitives.ReadInt32LittleEndian(value)
					/ 2147483648.0),
			_ => throw new NotSupportedException(),
		};

	private static int DecodeInt24(
		ReadOnlySpan<byte> value)
	{
		int result =
			value[0]
				| (value[1] << 8)
				| (value[2] << 16);
		if ((result & 0x00800000) != 0)
			result |= unchecked((int)0xFF000000);
		return result;
	}

	private static float DecodeFloat(
		ReadOnlySpan<byte> value,
		ushort bitsPerSample)
		=> bitsPerSample switch
		{
			32 => BitConverter.Int32BitsToSingle(
				BinaryPrimitives.ReadInt32LittleEndian(value)),
			64 => (float)BitConverter.Int64BitsToDouble(
				BinaryPrimitives.ReadInt64LittleEndian(value)),
			_ => throw new NotSupportedException(),
		};

	private readonly record struct WaveFormat(
		ushort FormatTag,
		ushort Channels,
		int SampleRate,
		ushort BlockAlign,
		ushort BitsPerSample);
}
