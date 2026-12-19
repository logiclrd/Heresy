using System;
using System.IO;
using System.Threading;

using NAudio.SoundFile;
using NativeWaveFormat = NAudio.Wave.WaveFormat;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	private static Stream EncodeConversionFlac(SamplePcmData pcm, SampleConversionOption option,
		CancellationToken cancellationToken, IProgress<SampleConversionProgress>? progress)
	{
		// Use the same libsndfile/libFLAC backend as offline export. Its
		// available FLAC integer subtypes are 8, 16 and 24 bits.
		var subtype = option.BitsPerSample switch
		{
			8 => SoundFileSubtype.PcmS8,
			16 => SoundFileSubtype.Pcm16,
			24 => SoundFileSubtype.Pcm24,
			_ => throw new NotSupportedException("Unsupported FLAC precision."),
		};
		using var spool = new ConversionSpoolStream();
		progress?.Report(new(SampleConversionPhase.Encoding, 0));
		cancellationToken.ThrowIfCancellationRequested();
		var format = NativeWaveFormat.CreateIeeeFloatWaveFormat(pcm.SampleRate, pcm.ChannelCount);
		using (var writer = new SoundFileWriter(spool, format, SoundFileMajorFormat.Flac,
			new SoundFileWriterOptions { Subtype = subtype, Clipping = true }))
		{
			const int blockFrames = 4096;
			float[] block = new float[blockFrames * pcm.ChannelCount];
			double scale = 1L << (option.BitsPerSample - 1);
			int reported = 0;
			for (long frame = 0; frame < pcm.FrameCount;)
			{
				cancellationToken.ThrowIfCancellationRequested();
				int count = (int)Math.Min(blockFrames, pcm.FrameCount - frame);
				int index = 0;
				for (int i = 0; i < count; i++)
					for (int channel = 0; channel < pcm.ChannelCount; channel++)
						// Every signed 8/16/24-bit grid point fits exactly
						// in float32, including the asymmetric endpoints.
						block[index++] = (float)(QuantizeInteger(pcm.GetSample(frame + i, channel), option.BitsPerSample) / scale);
				writer.WriteSamples(block.AsSpan(0, index));
				frame += count;
				// Reserve the final tick for the native encoder's close and
				// STREAMINFO/MD5 backpatching.
				int percent = (int)(frame * 99 / pcm.FrameCount);
				if (percent != reported)
				{
					progress?.Report(new(SampleConversionPhase.Encoding, percent));
					reported = percent;
				}
			}
		}
		cancellationToken.ThrowIfCancellationRequested();
		return spool.Detach();
	}

	private static void VerifyFlacQuantization(SamplePcmData original, SamplePcmData decoded, int bits,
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
					throw new InvalidDataException("FLAC did not preserve the quantized PCM.");
			}
		}
	}
}
