using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleConversionTests
{
	private static SampleConversionOption Option(SampleConversionEncoding encoding) =>
		SampleAudioCodec.ConversionOptions.Single(o => o.Encoding == encoding && (encoding != SampleConversionEncoding.Mp3Cbr || o.TargetBitrateKbps == 128));

	private static SampleDefinition Add(SongDocument doc, int channels, float[] samples)
	{
		var pcm = new SamplePcmData(44100, channels, samples);
		var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(pcm));
		doc.Add(sample);
		return sample;
	}

	private sealed class ProgressRecorder : IProgress<SampleConversionProgress>
	{
		public readonly List<SampleConversionProgress> Updates = [];
		public void Report(SampleConversionProgress value) => Updates.Add(value);
	}

	[TestCase(SampleConversionEncoding.WavePcm16, 60)]
	[TestCase(SampleConversionEncoding.WaveFloat32, 50)]
	[TestCase(SampleConversionEncoding.FlacPcm16, 70)]
	[TestCase(SampleConversionEncoding.AiffPcm16, 60)]
	[TestCase(SampleConversionEncoding.AifcFloat32, 50)]
	[TestCase(SampleConversionEncoding.VorbisQ4, 75)]
	[TestCase(SampleConversionEncoding.Mp3V4, 75)]
	[TestCase(SampleConversionEncoding.Mp3Cbr, 75)]
	public void EncodeAndDecodeReportSeparateWeightedMonotonicProgress(SampleConversionEncoding encoding, int split)
	{
		var sample = Add(new SongDocument(), 1, new float[65536]);
		var option = Option(encoding);
		var progress = new ProgressRecorder();
		using var candidate = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(sample), option, progress: progress);
		Assert.That(progress.Updates[0], Is.EqualTo(new SampleConversionProgress(SampleConversionPhase.Encoding, 0)));
		Assert.That(progress.Updates, Does.Contain(new SampleConversionProgress(SampleConversionPhase.Encoding, 100)));
		Assert.That(progress.Updates, Does.Contain(new SampleConversionProgress(SampleConversionPhase.Decoding, 0)));
		Assert.That(progress.Updates.Any(p => p.Phase == SampleConversionPhase.Decoding && p.Percent is > 0 and < 100), Is.True);
		Assert.That(progress.Updates[^1], Is.EqualTo(new SampleConversionProgress(SampleConversionPhase.Decoding, 100)));
		var overall = progress.Updates.Select(option.OverallProgress).ToArray();
		Assert.That(overall, Is.Ordered);
		Assert.That(overall[0], Is.Zero);
		Assert.That(option.OverallProgress(new(SampleConversionPhase.Encoding, 100)), Is.EqualTo(split));
		Assert.That(option.OverallProgress(new(SampleConversionPhase.Decoding, 0)), Is.EqualTo(split));
		Assert.That(overall[^1], Is.EqualTo(100));
	}

	[TestCase(SampleConversionEncoding.WavePcm8, 8)]
	[TestCase(SampleConversionEncoding.WavePcm16, 16)]
	[TestCase(SampleConversionEncoding.WavePcm24, 24)]
	[TestCase(SampleConversionEncoding.WavePcm32, 32)]
	public void IntegerConversionUsesNativeScaleSaturationAndPadding(SampleConversionEncoding encoding, int bits)
	{
		var doc = new SongDocument();
		float tiny = MathF.ScaleB(1f, -bits);
		var sample = Add(doc, 1, [-2f, -1f, -0.5f, -tiny, tiny, 0.5f, 1f, 2f, 0.1234567f]);
		var source = SampleHistoryPayload.Capture(sample);
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(encoding));
		Assert.That(candidate.Pcm.FrameCount, Is.EqualTo(source.Pcm.FrameCount));
		Assert.That(candidate.Pcm.SampleRate, Is.EqualTo(44100));
		Assert.That(candidate.Pcm.ChannelCount, Is.EqualTo(1));
		Assert.That(candidate.IsBitExact, Is.False);
		Assert.That(candidate.Pcm.GetSample(0, 0), Is.EqualTo(-1f));
		Assert.That(candidate.Pcm.GetSample(1, 0), Is.EqualTo(-1f));
		Assert.That(candidate.Pcm.GetSample(2, 0), Is.EqualTo(-0.5f));
		Assert.That(candidate.Pcm.GetSample(3, 0), Is.Zero);
		Assert.That(candidate.Pcm.GetSample(4, 0), Is.Zero);
		Assert.That(candidate.Pcm.GetSample(5, 0), Is.EqualTo(0.5f));
		float maximum = (float)(1.0 - Math.ScaleB(1.0, 1 - bits));
		Assert.That(candidate.Pcm.GetSample(6, 0), Is.EqualTo(maximum));
		Assert.That(candidate.Pcm.GetSample(7, 0), Is.EqualTo(maximum));
		int payloadSize = 9 * (bits / 8);
		Assert.That(candidate.ByteCount, Is.EqualTo(68 + payloadSize + (payloadSize & 1)));
		var output = candidate.Materialize("result.wav");
		Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(output.Bytes.Span[64..]), Is.EqualTo((uint)payloadSize));
		if ((payloadSize & 1) != 0) Assert.That(output.Bytes.Span[^1], Is.Zero);
		Assert.That(SampleAudioCodec.Decode(output.Bytes.Span, "result.wav").HasSameAudio(candidate.Pcm), Is.True);
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
	}

	[Test]
	public void FloatConversionAndNoOpAreExactIncludingSignedZeroAndNaN()
	{
		var doc = new SongDocument();
		var sample = Add(doc, 2, [-0f, float.PositiveInfinity, BitConverter.Int32BitsToSingle(unchecked((int)0xFFC12345)), 0.1234567f]);
		var source = SampleHistoryPayload.Capture(sample);
		using var candidate = SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.WaveFloat32));
		Assert.That(candidate.IsBitExact, Is.True);
		Assert.That(candidate.IsIdenticalEncoding, Is.True);
		Assert.That(candidate.Pcm.HasSameAudio(source.Pcm), Is.True);
		Assert.That(sample.ApplyConversion(candidate), Is.False);
		Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.WavePcm16)),
			Throws.TypeOf<InvalidDataException>());
	}

	[Test]
	public void IntegerCandidateMayActuallyBeBitExactAndNeverCascadesFromPriorCandidate()
	{
		var doc = new SongDocument();
		var sample = Add(doc, 2, [0.1234567f, -0.25f, 0.75f, -0.999f]);
		var source = SampleHistoryPayload.Capture(sample);
		using var low = SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.WavePcm8));
		using var high = SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.WaveFloat32));
		Assert.That(low.IsBitExact, Is.False);
		Assert.That(high.IsBitExact, Is.True);
		Assert.That(high.Pcm.HasSameAudio(source.Pcm), Is.True);
		var aligned = Add(doc, 1, [-1f, 0f, 0.5f]);
		using var integer = SampleAudioCodec.PrepareConversion(SampleHistoryPayload.Capture(aligned),
			Option(SampleConversionEncoding.WavePcm8));
		Assert.That(integer.IsBitExact, Is.True);
	}

	[TestCase(SampleConversionEncoding.WaveFloat32, ".wav")]
	[TestCase(SampleConversionEncoding.AiffPcm32, ".aiff")]
	[TestCase(SampleConversionEncoding.AifcFloat32, ".aifc")]
	public void LargeCandidateUsesDisposablePrivateStorageAndCancellationLeavesNoCandidate(SampleConversionEncoding encoding, string extension)
	{
		var doc = new SongDocument();
		var sample = Add(doc, 1, new float[SampleConversionCandidate.MemoryThresholdBytes / sizeof(float)]);
		var source = SampleHistoryPayload.Capture(sample);
		var option = Option(encoding);
		using var candidate = SampleAudioCodec.PrepareConversion(source, option);
		Assert.That(candidate.IsFileBacked, Is.True);
		string path = candidate.TemporaryPathForTesting!;
		Assert.That(candidate.Materialize("large" + extension).Bytes.Length, Is.EqualTo(candidate.ByteCount));
		candidate.Dispose();
		Assert.That(File.Exists(path), Is.False);
		Assert.That(() => candidate.Materialize("large" + extension), Throws.TypeOf<ObjectDisposedException>());
		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		Assert.That(() => SampleAudioCodec.PrepareConversion(source, option, cancelled.Token),
			Throws.TypeOf<OperationCanceledException>());
	}

	[TestCase(false, SampleConversionEncoding.WavePcm16, ".wav")]
	[TestCase(true, SampleConversionEncoding.WavePcm16, ".wav")]
	[TestCase(false, SampleConversionEncoding.FlacPcm16, ".flac")]
	[TestCase(true, SampleConversionEncoding.FlacPcm16, ".flac")]
	[TestCase(false, SampleConversionEncoding.AiffPcm24, ".aiff")]
	[TestCase(true, SampleConversionEncoding.AiffPcm24, ".aiff")]
	[TestCase(false, SampleConversionEncoding.AifcFloat32, ".aifc")]
	[TestCase(true, SampleConversionEncoding.AifcFloat32, ".aifc")]
	[TestCase(false, SampleConversionEncoding.VorbisQ4, ".ogg")]
	[TestCase(true, SampleConversionEncoding.VorbisQ4, ".ogg")]
	[TestCase(false, SampleConversionEncoding.Mp3V4, ".mp3")]
	[TestCase(true, SampleConversionEncoding.Mp3V4, ".mp3")]
	[TestCase(false, SampleConversionEncoding.Mp3Cbr, ".mp3")]
	[TestCase(true, SampleConversionEncoding.Mp3Cbr, ".mp3")]
	public void PreparedCandidateCommitsFullAssetAndRetainsCoordinates(bool persisted, SampleConversionEncoding encoding, string extension)
	{
		string directory = Path.Combine(Path.GetTempPath(), "heresy-convert-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var doc = new SongDocument();
			var sample = Add(doc, 2, [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f]);
			sample.Region = new(1, 3);
			sample.Loop = new(SampleLoopMode.PingPong, 1, 4);
			var region = sample.Region;
			var loop = sample.Loop;
			string manifest = Path.Combine(directory, "song.hm");
			if (persisted) SongDocumentStorage.Save(manifest, doc);
			var source = SampleHistoryPayload.Capture(sample);
			using var candidate = SampleAudioCodec.PrepareConversion(source, Option(encoding));
			var preview = sample.CreateConversionPreview(candidate);
			Assert.That(preview.PcmData, Is.SameAs(candidate.Pcm));
			Assert.That(preview.Region, Is.EqualTo(region));
			Assert.That(preview.Loop, Is.EqualTo(loop));
			Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
			var result = SampleAssetReplacement.Commit(persisted ? manifest : null, doc, sample,
				target => target.ApplyConversion(candidate), JsonAssetPathMode.Relative, persisted ? manifest : null);
			Assert.That(result.Committed, Is.True);
			Assert.That(result.SongSaved, Is.EqualTo(persisted));
			Assert.That(sample.Region, Is.EqualTo(region));
			Assert.That(sample.Loop, Is.EqualTo(loop));
			Assert.That(sample.PcmData, Is.SameAs(candidate.Pcm));
			Assert.That(sample.PcmData!.FrameCount, Is.EqualTo(4));
			if (persisted)
			{
				var reopened = (SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id];
				Assert.That(reopened.PcmData!.HasSameAudio(candidate.Pcm), Is.True);
				Assert.That(reopened.Region, Is.EqualTo(region));
				Assert.That(reopened.Loop, Is.EqualTo(loop));
			}
			else Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-converted" + extension));
			Assert.That(() => sample.ApplyConversion(candidate), Throws.TypeOf<InvalidOperationException>());
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[TestCase(false)]
	[TestCase(true)]
	public void LinkedCbrConversionRetainsOriginalAndDoesNotPublishOnSaveFailure(bool fail)
	{
		string directory = Path.Combine(Path.GetTempPath(), "heresy-convert-link-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var doc = new SongDocument();
			string original = Path.Combine(directory, "linked.wav");
			File.WriteAllBytes(original, SampleAudioCodec.EncodeFloatWave(new SamplePcmData(44100, 2,
				Enumerable.Range(0, 2006).Select(i => MathF.Sin(i * 0.113f) * 0.8f).ToArray())));
			byte[] originalBytes = File.ReadAllBytes(original);
			var sample = SampleDefinition.CreateLinked(doc.AllocateObjectId(), "Linked tone", original);
			doc.Add(sample);
			var other = Add(doc, 1, [0.1f, 0.2f, 0.3f, 0.4f]);
			sample.Region = new(17, 991);
			sample.Loop = new(SampleLoopMode.PingPong, 21, 977);
			var region = sample.Region;
			var loop = sample.Loop;
			string manifest = Path.Combine(directory, "song.hm.json");
			SongDocumentStorage.Save(manifest, doc, JsonAssetPathMode.Absolute);
			byte[] oldManifest = File.ReadAllBytes(manifest);
			var asset = sample.Asset;
			var source = SampleHistoryPayload.Capture(sample);
			using var candidate = SampleAudioCodec.PrepareConversion(source, Option(SampleConversionEncoding.Mp3Cbr));
			if (fail)
			{
				File.Delete(other.Asset!.FullPath);
				Assert.Catch<IOException>(() => SampleAssetReplacement.Commit(manifest, doc, sample,
					target => target.ApplyConversion(candidate), JsonAssetPathMode.Absolute, manifest));
				Assert.That(sample.Asset, Is.EqualTo(asset));
				Assert.That(sample.PcmData, Is.SameAs(source.Pcm));
				Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(oldManifest));
			}
			else
			{
				var result = SampleAssetReplacement.Commit(manifest, doc, sample,
					target => target.ApplyConversion(candidate), JsonAssetPathMode.Absolute, manifest);
				Assert.That(result.Committed && result.SongSaved && result.Linked, Is.True);
				Assert.That(result.RetainedOriginalPath, Is.EqualTo(original));
				Assert.That(sample.Asset!.IsLinked, Is.False);
				Assert.That(Path.GetExtension(sample.Asset.FullPath), Is.EqualTo(".mp3"));
				var reopened = (SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id];
				Assert.That(reopened.PcmData!.HasSameAudio(candidate.Pcm), Is.True);
				Assert.That(reopened.Region, Is.EqualTo(region));
				Assert.That(reopened.Loop, Is.EqualTo(loop));
			}
			Assert.That(sample.Region, Is.EqualTo(region));
			Assert.That(sample.Loop, Is.EqualTo(loop));
			Assert.That(File.ReadAllBytes(original), Is.EqualTo(originalBytes));
		}
		finally { Directory.Delete(directory, recursive: true); }
	}
}
