namespace Heresy.Core.Samples;

internal static class Mp3ConversionBitrate
{
	// Rough stereo music VBR reference figures (LAME usage and
	// Hydrogenaudio guidance, not an encoder bitrate promise). Do not
	// extrapolate to mono or lower-rate modes without calibration.
	private static readonly int[] EstimateKbps = [245, 225, 190, 175, 165, 130, 120, 100, 85, 70];

	internal static SampleConversionBitrate? Estimate(SamplePcmData pcm, int v)
		=> pcm.ChannelCount == 2 && (pcm.SampleRate is 44100 or 48000) && v >= 0 && v < EstimateKbps.Length
			? new SampleConversionBitrate(EstimateKbps[v] * 1000.0, SampleConversionBitrateKind.Estimated)
			: null;
}
