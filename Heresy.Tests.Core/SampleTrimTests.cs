using System;
using System.Numerics;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleTrimTests
{
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(5)]
    public void FloatWaveRoundTripsAllCanonicalBits(int channels)
    {
        float[] samples = new float[channels * 5];
        int[] bits = [0, int.MinValue, 0x3F800001, 0x40000000, 1, unchecked((int)0xBF876543), 0x7FC12345];
        for (int i = 0; i < samples.Length; i++) samples[i] = BitConverter.Int32BitsToSingle(bits[i % bits.Length]);
        var pcm = new SamplePcmData(44117, channels, samples);
        byte[] encoded = SampleAudioCodec.EncodeFloatWave(pcm);
        Assert.That(encoded.Length, Is.EqualTo(80 + samples.Length * 4));
        Assert.That(SampleAudioCodec.Decode(encoded, "roundtrip.wav").HasSameAudio(pcm), Is.True);
        var cropped = pcm.Slice(1, 4);
        Assert.That(cropped.HasSameAudio(new SamplePcmData(44117, channels, samples.AsSpan(channels, channels * 3))), Is.True);
    }

    [TestCase(SampleLoopMode.Forward, 1, 4, SampleLoopMode.Forward, 0, 2)]
    [TestCase(SampleLoopMode.PingPong, 3, 5, SampleLoopMode.PingPong, 1, 3)]
    [TestCase(SampleLoopMode.Forward, 0, 2, SampleLoopMode.None, 0, 0)]
    [TestCase(SampleLoopMode.PingPong, 6, 8, SampleLoopMode.None, 4, 4)]
    [TestCase(SampleLoopMode.PingPong, 5, 7, SampleLoopMode.PingPong, 3, 4)]
    [TestCase(SampleLoopMode.None, 1, 7, SampleLoopMode.None, 0, 4)]
    public void TrimRebasesAuthoredLoopAndRetainsAllSelectedPcm(
        SampleLoopMode mode, long loopStart, long loopEnd,
        SampleLoopMode expectedMode, long expectedStart, long expectedEnd)
    {
        var pcm = new SamplePcmData(8000, 2, new float[] {0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15});
        var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav", SampleAudioCodec.EncodeFloatWave(pcm));
        sample.Region = new SampleRegion(2,6);
        sample.Loop = new SampleLoop(mode,loopStart,loopEnd);
        sample.SourceChannelPositions.Add(Vector3.UnitX);
        var original = SampleHistoryPayload.Capture(sample);
        var effective = sample.Region.EffectiveLoop(sample.Loop, pcm.FrameCount);
        Assert.That(sample.TrimToRegion(), Is.True);
        Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
        Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(expectedMode,expectedStart,expectedEnd)));
        Assert.That(sample.Region.EffectiveLoop(sample.Loop,4), Is.EqualTo(effective));
        Assert.That(sample.PcmData!.HasSameAudio(pcm.Slice(2,6)), Is.True);
        Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-trim.wav"));
        Assert.That(SampleAudioCodec.Decode(sample.PendingAsset.Bytes.Span, sample.PendingAsset.FileName).HasSameAudio(sample.PcmData), Is.True);
        Assert.That(sample.SourceChannelPositions, Is.EqualTo(new[] { Vector3.UnitX }));
        Assert.That(original.Pcm.HasSameAudio(pcm), Is.True);
        Assert.That(sample.TrimToRegion(), Is.False);
    }

    [TestCase("tone.wav")]
    [TestCase("tone-trim.wav")]
    [TestCase("tone-trim-2.wav")]
    [TestCase("tone-trim-trim-trim.wav")]
    [TestCase("tone-trim-2-trim-3.wav")]
    public void RepeatedTrimKeepsStableSuggestedStem(string originalName)
    {
        var pcm = new SamplePcmData(8000, 1, new float[] { 1, 2, 3, 4, 5 });
        var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", originalName, SampleAudioCodec.EncodeFloatWave(pcm));
        sample.Region = new SampleRegion(1, 4);
        Assert.That(sample.TrimToRegion(), Is.True);
        Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-trim.wav"));
        sample.Region = new SampleRegion(0, 2);
        Assert.That(sample.TrimToRegion(), Is.True);
        Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-trim.wav"));
    }

    [Test]
    public void EmptyRegionFailsWithoutChangingPayloadAndOpenEndTrims()
    {
        var pcm = new SamplePcmData(8000, 1, new float[] {1,2,3});
        var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.wav", SampleAudioCodec.EncodeFloatWave(pcm));
        var original = SampleHistoryPayload.Capture(sample);
        sample.Region = new SampleRegion(3, null);
        Assert.Throws<InvalidOperationException>(() => sample.TrimToRegion());
        Assert.That(sample.PcmData, Is.SameAs(original.Pcm));
        Assert.That(sample.PendingAsset, Is.SameAs(original.Encoding));
        sample.Region = new SampleRegion(2, null);
        Assert.That(sample.TrimToRegion(), Is.True);
        Assert.That(sample.PcmData!.FrameCount, Is.EqualTo(1));
        Assert.That(sample.PcmData.GetSample(0,0), Is.EqualTo(3));
    }
}
