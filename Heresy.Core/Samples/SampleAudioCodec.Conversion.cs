using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	// Additional encoders can offer options through the same full-asset
	// candidate contract; selection always starts from the original PCM.
	public static IReadOnlyList<SampleConversionOption> ConversionOptions { get; } =
		Array.AsReadOnly<SampleConversionOption>([
			new(SampleConversionEncoding.WavePcm8, "WAVE — 8-bit unsigned PCM", 8, false),
			new(SampleConversionEncoding.WavePcm16, "WAVE — 16-bit integer PCM", 16, false),
			new(SampleConversionEncoding.WavePcm24, "WAVE — 24-bit integer PCM", 24, false),
			new(SampleConversionEncoding.WavePcm32, "WAVE — 32-bit integer PCM", 32, false),
			new(SampleConversionEncoding.WaveFloat32, "WAVE — 32-bit float PCM", 32, true, 50),
			new(SampleConversionEncoding.FlacPcm8, "FLAC — 8-bit integer PCM", 8, false, 70, SampleConversionContainer.Flac),
			new(SampleConversionEncoding.FlacPcm16, "FLAC — 16-bit integer PCM", 16, false, 70, SampleConversionContainer.Flac),
			new(SampleConversionEncoding.FlacPcm24, "FLAC — 24-bit integer PCM", 24, false, 70, SampleConversionContainer.Flac),
			new(SampleConversionEncoding.AiffPcm8, "AIFF — 8-bit signed PCM", 8, false, 60, SampleConversionContainer.Aiff),
			new(SampleConversionEncoding.AiffPcm16, "AIFF — 16-bit integer PCM", 16, false, 60, SampleConversionContainer.Aiff),
			new(SampleConversionEncoding.AiffPcm24, "AIFF — 24-bit integer PCM", 24, false, 60, SampleConversionContainer.Aiff),
			new(SampleConversionEncoding.AiffPcm32, "AIFF — 32-bit integer PCM", 32, false, 60, SampleConversionContainer.Aiff),
			new(SampleConversionEncoding.AifcFloat32, "AIFF-C — 32-bit float PCM", 32, true, 50, SampleConversionContainer.Aifc),
			new(SampleConversionEncoding.VorbisQ0, "Ogg Vorbis — VBR quality 0", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 0),
			new(SampleConversionEncoding.VorbisQ1, "Ogg Vorbis — VBR quality 1", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 1),
			new(SampleConversionEncoding.VorbisQ2, "Ogg Vorbis — VBR quality 2", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 2),
			new(SampleConversionEncoding.VorbisQ3, "Ogg Vorbis — VBR quality 3", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 3),
			new(SampleConversionEncoding.VorbisQ4, "Ogg Vorbis — VBR quality 4", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 4),
			new(SampleConversionEncoding.VorbisQ5, "Ogg Vorbis — VBR quality 5", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 5),
			new(SampleConversionEncoding.VorbisQ6, "Ogg Vorbis — VBR quality 6", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 6),
			new(SampleConversionEncoding.VorbisQ7, "Ogg Vorbis — VBR quality 7", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 7),
			new(SampleConversionEncoding.VorbisQ8, "Ogg Vorbis — VBR quality 8", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 8),
			new(SampleConversionEncoding.VorbisQ9, "Ogg Vorbis — VBR quality 9", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 9),
			new(SampleConversionEncoding.VorbisQ10, "Ogg Vorbis — VBR quality 10", 0, false, 75, SampleConversionContainer.OggVorbis, Quality: 10),
			new(SampleConversionEncoding.Mp3V9, "MP3 — VBR V9", 0, false, 75, SampleConversionContainer.Mp3, Quality: 9),
			new(SampleConversionEncoding.Mp3V8, "MP3 — VBR V8", 0, false, 75, SampleConversionContainer.Mp3, Quality: 8),
			new(SampleConversionEncoding.Mp3V7, "MP3 — VBR V7", 0, false, 75, SampleConversionContainer.Mp3, Quality: 7),
			new(SampleConversionEncoding.Mp3V6, "MP3 — VBR V6", 0, false, 75, SampleConversionContainer.Mp3, Quality: 6),
			new(SampleConversionEncoding.Mp3V5, "MP3 — VBR V5", 0, false, 75, SampleConversionContainer.Mp3, Quality: 5),
			new(SampleConversionEncoding.Mp3V4, "MP3 — VBR V4", 0, false, 75, SampleConversionContainer.Mp3, Quality: 4),
			new(SampleConversionEncoding.Mp3V3, "MP3 — VBR V3", 0, false, 75, SampleConversionContainer.Mp3, Quality: 3),
			new(SampleConversionEncoding.Mp3V2, "MP3 — VBR V2", 0, false, 75, SampleConversionContainer.Mp3, Quality: 2),
			new(SampleConversionEncoding.Mp3V1, "MP3 — VBR V1", 0, false, 75, SampleConversionContainer.Mp3, Quality: 1),
			new(SampleConversionEncoding.Mp3V0, "MP3 — VBR V0", 0, false, 75, SampleConversionContainer.Mp3, Quality: 0),
			.. CreateMp3CbrOptions(),
		]);

	/// <summary>Prepare, encode and independently decode the entire original
	/// asset. Report local encode/decode progress independently of the UI's
	/// estimated phase weights. Never called on the PCM worker.</summary>
	public static SampleConversionCandidate PrepareConversion(SampleHistoryPayload source,
		SampleConversionOption option, CancellationToken cancellationToken = default,
		IProgress<SampleConversionProgress>? progress = null)
	{
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(option);
		if (!System.Linq.Enumerable.Contains(ConversionOptions, option))
			throw new ArgumentException("Unknown conversion encoding.", nameof(option));
		var pcm = source.Pcm;
		if (pcm.FrameCount == 0) throw new ArgumentException("Cannot convert an empty Sample.");
		cancellationToken.ThrowIfCancellationRequested();
		if (!option.SupportsSource(pcm))
			throw new NotSupportedException("The selected encoding does not support this Sample's rate or channel count.");
		Stream? encoding = null;
		try
		{
			encoding = option.Container switch
			{
				SampleConversionContainer.Wave or SampleConversionContainer.Aiff or SampleConversionContainer.Aifc
					=> EncodeConversionPcm(pcm, option, cancellationToken, progress),
				SampleConversionContainer.Flac => EncodeConversionFlac(pcm, option, cancellationToken, progress),
				SampleConversionContainer.OggVorbis => EncodeConversionVorbis(pcm, option, cancellationToken, progress),
				SampleConversionContainer.Mp3 => EncodeConversionMp3(pcm, option, cancellationToken, progress),
				_ => throw new NotSupportedException("Unknown conversion container."),
			};
			cancellationToken.ThrowIfCancellationRequested();
			progress?.Report(new(SampleConversionPhase.Encoding, 100));
			progress?.Report(new(SampleConversionPhase.Decoding, 0));
			int decodingReported = 0;
			void ReportDecode(int percent)
			{
				cancellationToken.ThrowIfCancellationRequested();
				int local = percent * 90 / 100;
				if (local != decodingReported)
				{
					progress?.Report(new(SampleConversionPhase.Decoding, local));
					decodingReported = local;
				}
			}
			var (decoded, identical) = VerifyConversionEncoding(encoding, checked((int)encoding.Length), source, option, ReportDecode);
			cancellationToken.ThrowIfCancellationRequested();
			if (decoded.FrameCount != pcm.FrameCount || decoded.SampleRate != pcm.SampleRate
				|| decoded.ChannelCount != pcm.ChannelCount)
				throw new InvalidDataException("The decoded candidate changed the Sample timeline or format.");
			if (option.IsLossy)
				VerifyFiniteDecodedPcm(decoded, cancellationToken);
			else if (!option.IsFloat)
				VerifyIntegerQuantization(pcm, decoded, option.BitsPerSample, cancellationToken);
			bool exact = pcm.HasSameAudio(decoded);
			if (!option.IsLossy && option.IsFloat && !exact)
				throw new InvalidDataException("Floating-point PCM encoding did not preserve every source PCM bit.");
			var candidate = new SampleConversionCandidate(source, option, decoded, encoding, exact, identical && exact);
			progress?.Report(new(SampleConversionPhase.Decoding, 100));
			cancellationToken.ThrowIfCancellationRequested();
			encoding = null; // ownership transfers only on success
			return candidate;
		}
		finally { encoding?.Dispose(); }
	}

	private static Stream EncodeConversionPcm(SamplePcmData pcm, SampleConversionOption option,
		CancellationToken cancellationToken, IProgress<SampleConversionProgress>? progress)
	{
		int align = checked(pcm.ChannelCount * (option.BitsPerSample / 8));
		int dataSize = checked((int)(pcm.FrameCount * align));
		bool bigEndian = option.Container != SampleConversionContainer.Wave;
		int headerSize = bigEndian ? AiffConversionHeaderSize(option.IsFloat) : option.IsFloat ? 80 : 68;
		int length = checked(headerSize + dataSize + (dataSize & 1));
		Stream? encoding = null;
		try
		{
			encoding = CreateConversionStorage(length);
			Span<byte> header = stackalloc byte[headerSize];
			if (bigEndian)
				WriteConversionAiffHeader(header, pcm, option.BitsPerSample, option.IsFloat, dataSize);
			else
				WriteConversionWaveHeader(header, pcm, option.BitsPerSample, option.IsFloat, dataSize);
			encoding.Write(header);
			byte[] buffer = new byte[32768];
			int sampleBytes = option.BitsPerSample / 8;
			int used = 0, reported = -1;
			progress?.Report(new(SampleConversionPhase.Encoding, 0));
			for (long frame = 0; frame < pcm.FrameCount; frame++)
			{
				for (int channel = 0; channel < pcm.ChannelCount; channel++)
				{
					if (used + sampleBytes > buffer.Length)
					{
						cancellationToken.ThrowIfCancellationRequested();
						encoding.Write(buffer.AsSpan(0, used));
						used = 0;
						int percent = (int)(frame * 100 / pcm.FrameCount);
						if (percent != reported) { progress?.Report(new(SampleConversionPhase.Encoding, percent)); reported = percent; }
					}
					float value = pcm.GetSample(frame, channel);
					if (option.IsFloat)
					{
						int bits = BitConverter.SingleToInt32Bits(value);
						if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(used, 4), bits);
						else BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(used, 4), bits);
					}
					else
						WriteQuantizedInteger(buffer.AsSpan(used, sampleBytes), value, option.BitsPerSample, bigEndian);
					used += sampleBytes;
				}
			}
			cancellationToken.ThrowIfCancellationRequested();
			encoding.Write(buffer.AsSpan(0, used));
			if ((dataSize & 1) != 0) encoding.WriteByte(0);
			if (encoding.Length != length) throw new InvalidDataException("Conversion size mismatch.");
			Stream result = encoding;
			encoding = null;
			return result;
		}
		finally { encoding?.Dispose(); }
	}

	private static Stream CreateConversionStorage(int size)
	{
		if (size <= SampleConversionCandidate.MemoryThresholdBytes)
			return new MemoryStream(size);
		return CreateTemporaryConversionFile();
	}

	private static FileStream CreateTemporaryConversionFile()
	{
		// CreateNew + private Unix permissions, held exclusively and
		// deleted by the OS when the handle closes (including cancellation).
		string path = Path.Combine(Path.GetTempPath(), $"heresy-conversion-{Guid.NewGuid():N}.tmp");
		var options = new FileStreamOptions
		{
			Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
			Share = FileShare.None, Options = FileOptions.DeleteOnClose,
		};
		if (!OperatingSystem.IsWindows())
			options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
		return new FileStream(path, options);
	}

	private static (SamplePcmData Pcm, bool Identical) VerifyConversionEncoding(Stream storage,
		int length, SampleHistoryPayload source, SampleConversionOption option, Action<int> decodeProgress)
	{
		// The current import decoder accepts a contiguous span. A spooled
		// candidate temporarily materializes for this qualification, but
		// does not retain a second encoded buffer between selection and OK.
		SamplePcmData DecodeCandidate(ReadOnlySpan<byte> bytes)
		{
			if (option.Container == SampleConversionContainer.Flac)
			{
				var properties = Codec.Flac.FlacCodec.ReadAudioProperties(bytes);
				if (properties.BitsPerSample != option.BitsPerSample || properties.TotalSamples != source.Pcm.FrameCount
					|| properties.Channels != source.Pcm.ChannelCount || properties.SampleRate != source.Pcm.SampleRate)
					throw new InvalidDataException("FLAC STREAMINFO does not match the requested encoding.");
			}
			if (option.Container == SampleConversionContainer.Mp3)
				return DecodeMp3Conversion(bytes, source.Pcm, option.TargetBitrateKbps, decodeProgress);
			return Decode(bytes, "conversion" + option.FileExtension, decodeProgress);
		}
		if (storage is MemoryStream memory)
		{
			ReadOnlySpan<byte> bytes = memory.GetBuffer().AsSpan(0, length);
			return (DecodeCandidate(bytes), bytes.SequenceEqual(source.Encoding.Bytes.Span));
		}
		byte[] temporary = new byte[length];
		storage.Position = 0;
		storage.ReadExactly(temporary);
		return (DecodeCandidate(temporary), temporary.AsSpan().SequenceEqual(source.Encoding.Bytes.Span));
	}

	private static void VerifyFiniteDecodedPcm(SamplePcmData pcm, CancellationToken cancellationToken)
	{
		for (long frame = 0; frame < pcm.FrameCount; frame++)
		{
			if ((frame & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
			for (int channel = 0; channel < pcm.ChannelCount; channel++)
				if (!float.IsFinite(pcm.GetSample(frame, channel)))
					throw new InvalidDataException("The lossy decoder produced non-finite PCM.");
		}
	}

	private static long QuantizeInteger(float value, int bits)
	{
		if (!float.IsFinite(value))
			throw new InvalidDataException("Non-finite PCM cannot be represented as integer PCM.");
		// No normalization, gain adjustment or dither: saturating
		// round-to-nearest-even on the decoder's signed PCM scale.
		long scale = 1L << (bits - 1);
		return (long)Math.Clamp(Math.Round((double)value * scale, MidpointRounding.ToEven),
			-scale, scale - 1);
	}

	private static void WriteQuantizedInteger(Span<byte> destination, float value, int bits, bool bigEndian)
	{
		long quantized = QuantizeInteger(value, bits);
		if (bits == 8 && !bigEndian)
		{
			// WAVE alone uses offset binary for 8-bit PCM.
			destination[0] = (byte)(quantized + 128);
			return;
		}
		for (int i = 0; i < destination.Length; i++)
			destination[bigEndian ? destination.Length - 1 - i : i] = unchecked((byte)(quantized >> (8 * i)));
	}

	private static void VerifyIntegerQuantization(SamplePcmData original, SamplePcmData decoded, int bits,
		CancellationToken cancellationToken)
	{
		double scale = 1L << (bits - 1);
		for (long frame = 0; frame < original.FrameCount; frame++)
		{
			if ((frame & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
			for (int channel = 0; channel < original.ChannelCount; channel++)
			{
				float expected = (float)(QuantizeInteger(original.GetSample(frame, channel), bits) / scale);
				if (BitConverter.SingleToInt32Bits(expected) != BitConverter.SingleToInt32Bits(decoded.GetSample(frame, channel)))
					throw new InvalidDataException("The encoded candidate did not preserve the intended quantized PCM.");
			}
		}
	}

	private static void WriteConversionWaveHeader(Span<byte> header, SamplePcmData pcm,
		int bits, bool floatingPoint, int dataSize)
	{
		header.Clear();
		int blockAlign = checked(pcm.ChannelCount * (bits / 8));
		if (blockAlign > ushort.MaxValue || pcm.ChannelCount > ushort.MaxValue)
			throw new NotSupportedException("Too many channels for WAVE block alignment.");
		uint rate = checked((uint)((long)pcm.SampleRate * blockAlign));
		"RIFF"u8.CopyTo(header);
		BinaryPrimitives.WriteUInt32LittleEndian(header[4..], checked((uint)(header.Length + (long)dataSize + (dataSize & 1) - 8)));
		"WAVEfmt "u8.CopyTo(header[8..]);
		BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 40);
		BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 0xFFFE);
		BinaryPrimitives.WriteUInt16LittleEndian(header[22..], (ushort)pcm.ChannelCount);
		BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)pcm.SampleRate);
		BinaryPrimitives.WriteUInt32LittleEndian(header[28..], rate);
		BinaryPrimitives.WriteUInt16LittleEndian(header[32..], (ushort)blockAlign);
		BinaryPrimitives.WriteUInt16LittleEndian(header[34..], (ushort)bits);
		BinaryPrimitives.WriteUInt16LittleEndian(header[36..], 22);
		BinaryPrimitives.WriteUInt16LittleEndian(header[38..], (ushort)bits);
		// Unspecified channel mask preserves native channel order.
		new Guid(floatingPoint ? "00000003-0000-0010-8000-00aa00389b71"
			: "00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(header[44..60]);
		int data = 60;
		if (floatingPoint)
		{
			"fact"u8.CopyTo(header[60..]);
			BinaryPrimitives.WriteUInt32LittleEndian(header[64..], 4);
			BinaryPrimitives.WriteUInt32LittleEndian(header[68..], checked((uint)pcm.FrameCount));
			data = 72;
		}
		"data"u8.CopyTo(header[data..]);
		BinaryPrimitives.WriteUInt32LittleEndian(header[(data + 4)..], (uint)dataSize);
	}
}
