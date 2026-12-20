using System;
using System.IO;
using System.Linq;
using System.Threading;

using NAudio.SoundFile;
using NativeWaveFormat = NAudio.Wave.WaveFormat;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	private static int Mp3VersionForSampleRate(int rate) => rate switch
	{
		32000 or 44100 or 48000 => 3,
		16000 or 22050 or 24000 => 2,
		8000 or 11025 or 12000 => 0,
		_ => -1,
	};

	internal static bool SupportsMp3Geometry(int rate, int channels) =>
		channels is 1 or 2 && Mp3VersionForSampleRate(rate) >= 0;

	// LAME's indexed bitrate tables also serve the native packet parser.
	// The libsndfile MPEG-2.5 writer caps its range at 64 kb/s.
	internal static bool SupportsMp3Cbr(int rate, int channels, int targetKbps)
	{
		if (!SupportsMp3Geometry(rate, channels)) return false;
		int version = Mp3VersionForSampleRate(rate);
		if (version == 0 && targetKbps > 64) return false;
		int index = (version == 3 ? Mpeg1Layer3Rates : Mpeg2Layer3Rates).IndexOf(targetKbps);
		if (index <= 0) return false;
		// LAME InitVbrTag suppresses Info/Xing when the UNPADDED frame
		// cannot hold its full 120-byte Xing fields and 36-byte extension.
		// Conversion requires the standard qualified gapless window.
		// This rule was checked against every native geometry/target (W4f).
		return Mp3FrameLength(version, rate, index) >= 4 + Mp3SideInfoBytes(version, channels) + 156;
	}

	private static SampleConversionOption[] CreateMp3CbrOptions() =>
		Mpeg1Layer3Rates.ToArray().Concat(Mpeg2Layer3Rates.ToArray()).Where(kbps => kbps > 0)
			.Distinct().OrderBy(kbps => kbps)
			.Select(kbps => new SampleConversionOption(SampleConversionEncoding.Mp3Cbr,
				$"MP3 — CBR {kbps} kb/s", 0, false, 75, SampleConversionContainer.Mp3,
				TargetBitrateKbps: kbps)).ToArray();

	private static SoundFileWriterOptions Mp3WriterOptions(SamplePcmData pcm, SampleConversionOption option)
	{
		var options = new SoundFileWriterOptions { Subtype = SoundFileSubtype.Mp3, Clipping = true };
		if (option.TargetBitrateKbps is int target)
		{
			int version = Mp3VersionForSampleRate(pcm.SampleRate);
			int min = version == 3 ? 32 : 8;
			int max = version == 3 ? 320 : version == 2 ? 160 : 64;
			// libsndfile 1.2.2 truncates max - compression * (max-min)
			// to an integer. Aim INSIDE the integer's bin, not at its
			// floating-point boundary. The maximum maps exactly to zero.
			options.CompressionLevel = target == max ? 0 : (max - target - 0.25) / (max - min);
			options.BitrateMode = SoundFileBitrateMode.Constant;
		}
		else
			options.VbrQuality = 1.0 - option.Quality!.Value / 10.0;
		return options;
	}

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
			Mp3WriterOptions(pcm, option)))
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
