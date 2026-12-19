namespace Heresy.Core.Samples;

/// <summary>Rounded reference libvorbis nominal VBR rates, not guaranteed
/// output bitrates. The encoder selects discrete rate-band mode tables.
/// Measured using vorbis_encode_init_vbr for qualities 0 through 1.
/// Outside the calibrated bands, the encoder does not supply nominal rates.
/// </summary>
internal static class VorbisConversionBitrate
{
	internal static SampleConversionBitrate? Estimate(SamplePcmData source, int quality)
	{
		int rate = source.SampleRate, channels = source.ChannelCount;
		if (rate is < 8000 or > 50000 || quality is < 0 or > 10) return null;

		// Stereo uses a coupled mode; mono rates are the basis for discrete
		// multichannel estimates except the dedicated high-rate 5.1 mode.
		System.ReadOnlySpan<int> kbps = channels == 2 ? rate switch
		{
			< 9000 => [18, 23, 27, 32, 36, 41, 46, 50, 55, 59, 64],
			< 15000 => [26, 32, 38, 45, 51, 57, 63, 69, 76, 82, 88],
			< 19000 => [35, 45, 56, 67, 77, 88, 105, 122, 138, 155, 172],
			< 26000 => [37, 45, 56, 67, 77, 88, 105, 122, 138, 155, 172],
			< 40000 => [56, 70, 90, 112, 120, 150, 180, 200, 230, 300, 380],
			_ => [64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 500],
		} : channels == 6 && rate >= 40000
			? [120, 168, 228, 276, 324, 450, 576, 720, 840, 1080, 1440]
			: rate switch
			{
				< 9000 => [14, 17, 20, 22, 25, 28, 31, 34, 36, 39, 42],
				< 15000 => [20, 23, 26, 29, 32, 35, 38, 41, 44, 47, 50],
				< 19000 => [24, 32, 40, 48, 56, 64, 71, 78, 86, 93, 100],
				< 26000 => [24, 30, 35, 40, 45, 50, 58, 66, 74, 82, 90],
				< 40000 => [42, 52, 64, 72, 78, 86, 92, 110, 120, 140, 190],
				_ => [48, 60, 70, 80, 86, 96, 110, 120, 140, 160, 240],
			};
		int multiplier = channels == 2 || (channels == 6 && rate >= 40000) ? 1 : channels;
		return new SampleConversionBitrate(kbps[quality] * 1000.0 * multiplier,
			SampleConversionBitrateKind.Estimated);
	}
}
