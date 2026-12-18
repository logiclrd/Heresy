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
		int align = checked(pcm.ChannelCount * (option.BitsPerSample / 8));
		int dataSize = checked((int)(pcm.FrameCount * align));
		int headerSize = option.IsFloat ? 80 : 68;
		int length = checked(headerSize + dataSize + (dataSize & 1));
		Stream? encoding = null;
		try
		{
			encoding = CreateConversionStorage(length);
			Span<byte> header = stackalloc byte[80];
			WriteConversionWaveHeader(header[..headerSize], pcm, option.BitsPerSample, option.IsFloat, dataSize);
			encoding.Write(header[..headerSize]);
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
						BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(used, 4),
							BitConverter.SingleToInt32Bits(value));
					else
						WriteQuantizedInteger(buffer.AsSpan(used, sampleBytes), value, option.BitsPerSample);
					used += sampleBytes;
				}
			}
			cancellationToken.ThrowIfCancellationRequested();
			encoding.Write(buffer.AsSpan(0, used));
			if ((dataSize & 1) != 0) encoding.WriteByte(0);
			if (encoding.Length != length) throw new InvalidDataException("Conversion size mismatch.");
			progress?.Report(new(SampleConversionPhase.Encoding, 100));
			progress?.Report(new(SampleConversionPhase.Decoding, 0));
			int decodingReported = 0;
			void ReportDecode(int percent)
			{
				cancellationToken.ThrowIfCancellationRequested();
				// Leave the last tenth for the immutable PCM copy, hash and
				// equivalence checks after the sample conversion loop.
				int local = percent * 90 / 100;
				if (local != decodingReported)
				{
					progress?.Report(new(SampleConversionPhase.Decoding, local));
					decodingReported = local;
				}
			}
			var (decoded, identical) = VerifyConversionEncoding(encoding, length, source, ReportDecode);
			cancellationToken.ThrowIfCancellationRequested();
			if (decoded.FrameCount != pcm.FrameCount || decoded.SampleRate != pcm.SampleRate
				|| decoded.ChannelCount != pcm.ChannelCount)
				throw new InvalidDataException("The decoded candidate changed the Sample timeline or format.");
			bool exact = pcm.HasSameAudio(decoded);
			if (option.IsFloat && !exact)
				throw new InvalidDataException("Floating-point PCM encoding did not preserve every source PCM bit.");
			var candidate = new SampleConversionCandidate(source, option, decoded, encoding, exact, identical && exact);
			progress?.Report(new(SampleConversionPhase.Decoding, 100));
			encoding = null; // ownership transfers only on success
			return candidate;
		}
		finally { encoding?.Dispose(); }
	}

	private static Stream CreateConversionStorage(int size)
	{
		if (size <= SampleConversionCandidate.MemoryThresholdBytes)
			return new MemoryStream(size);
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
		int length, SampleHistoryPayload source, Action<int> decodeProgress)
	{
		// The current import decoder accepts a contiguous span. A spooled
		// candidate temporarily materializes for this qualification, but
		// does not retain a second encoded buffer between selection and OK.
		if (storage is MemoryStream memory)
		{
			ReadOnlySpan<byte> bytes = memory.GetBuffer().AsSpan(0, length);
			return (Decode(bytes, "conversion.wav", decodeProgress), bytes.SequenceEqual(source.Encoding.Bytes.Span));
		}
		byte[] temporary = new byte[length];
		storage.Position = 0;
		storage.ReadExactly(temporary);
		return (Decode(temporary, "conversion.wav", decodeProgress), temporary.AsSpan().SequenceEqual(source.Encoding.Bytes.Span));
	}

	private static void WriteQuantizedInteger(Span<byte> destination, float value, int bits)
	{
		if (!float.IsFinite(value))
			throw new InvalidDataException("Non-finite PCM cannot be represented as integer PCM.");
		// No normalization, gain adjustment or dither: saturating
		// round-to-nearest-even on the decoder's signed PCM scale.
		long scale = 1L << (bits - 1);
		long quantized = (long)Math.Clamp(Math.Round((double)value * scale, MidpointRounding.ToEven),
			-scale, scale - 1);
		if (bits == 8)
		{
			destination[0] = (byte)(quantized + 128);
			return;
		}
		for (int i = 0; i < destination.Length; i++)
			destination[i] = unchecked((byte)(quantized >> (8 * i)));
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
