using System;
using System.IO;
using System.Threading;

using NAudio.SoundFile;
using NativeWaveFormat = NAudio.Wave.WaveFormat;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	private static Stream EncodeConversionMp3(SamplePcmData pcm, SampleConversionOption option,
		CancellationToken cancellationToken, IProgress<SampleConversionProgress>? progress)
	{
		// The shipped libsndfile/LAME stack already supports MP3 export.
		// It uses VBR by default for standalone MPEG files, and preserves
		// the requested native MPEG sample rate. libsndfile quality is
		// high=1, whereas the LAME -V setting is high=0.
		using var spool = new ConversionSpoolStream();
		progress?.Report(new(SampleConversionPhase.Encoding, 0));
		cancellationToken.ThrowIfCancellationRequested();
		var format = NativeWaveFormat.CreateIeeeFloatWaveFormat(pcm.SampleRate, pcm.ChannelCount);
		using (var writer = new SoundFileWriter(spool, format, SoundFileMajorFormat.Mp3,
			new SoundFileWriterOptions { Subtype = SoundFileSubtype.Mp3, VbrQuality = 1.0 - option.Quality!.Value / 10.0, Clipping = true }))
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
							throw new InvalidDataException("Non-finite PCM cannot be encoded as MP3.");
						block[index++] = value;
					}
				writer.WriteSamples(block.AsSpan(0, index));
				frame += count;
				int percent = (int)(frame * 99 / pcm.FrameCount);
				if (percent != reported)
				{
					progress?.Report(new(SampleConversionPhase.Encoding, percent));
					reported = percent;
				}
			}
		}
		// Closing the seekable stream backpatches the native Xing/LAME
		// metadata. Preserve it unmodified; normal import independently
		// validates its frame count, format and corrected gapless window.
		cancellationToken.ThrowIfCancellationRequested();
		return spool.Detach();
	}
}
