using System;
using System.Buffers.Binary;
using System.IO;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleMp3TrimTests
{
	private static byte[] Fixture(string name) =>
		File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", name));

	// Source packet byte offsets independently obtained from the fixtures.
	// All three have a real nonzero bit reservoir at the copied boundary.
	// All three tags declare encoder delay 576. The actual raw decoder
	// origin is 1105 and the effective padding is the tag padding - 529.
	[TestCase("mpeg1-stereo-vbr.mp3", 1152, 1105, 218, 49, 2075, 3895)]
	[TestCase("mpeg2-mono-cbr.mp3", 576, 1105, 133, 50, 1122, 3003)]
	[TestCase("mpeg25-mono-cbr.mp3", 576, 1105, 90, 26, 1461, 3969)]
	public void InteriorTrimPreservesCopiedFramesAndEveryExposedPcmBit(string name,
		int block, int sourceDelay, int sourcePadding, int frameCount, int byteStart, int byteEnd)
	{
		byte[] source = Fixture(name);
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", name, source);
		var original = sample.PcmData!;
		Assert.That(original.FrameCount, Is.EqualTo((long)block * frameCount - sourceDelay - sourcePadding));

		long physicalStart = 8L * block - sourceDelay, physicalEnd = 17L * block - sourceDelay;
		long start = physicalStart + 137, end = physicalEnd - 211;
		sample.Region = new(start, end);
		sample.Loop = new(SampleLoopMode.PingPong, physicalStart + 20, physicalEnd - 10);
		var effective = sample.Region.EffectiveLoop(sample.Loop, original.FrameCount);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.CanRemoveFrames, Is.True);
		Assert.That(preview.Format, Does.Contain("Layer III"));
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.LeadingResidualFrames, Is.EqualTo(137));
		Assert.That(preview.TrailingResidualFrames, Is.EqualTo(211));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith("-trim.mp3"));
		Assert.That(sample.Region, Is.EqualTo(new SampleRegion(137, 9L * block - 211)));
		Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.PingPong, 20, 9L * block - 10)));
		Assert.That(sample.Region.EffectiveLoop(sample.Loop, sample.PcmData!.FrameCount), Is.EqualTo(effective));

		byte[] encoded = sample.PendingAsset.Bytes.ToArray();
		Assert.That(encoded.Length, Is.EqualTo(preview.ByteCount));
		Assert.That(encoded.Length, Is.LessThan(source.Length));
		// The copied warm-up, playback, and postroll frames preserve all
		// bytes, not merely the spectral coefficients or decoded waveform.
		int copiedLength = byteEnd - byteStart;
		Assert.That(encoded.AsSpan(encoded.Length - copiedLength).ToArray(),
			Is.EqualTo(source.AsSpan(byteStart, copiedLength).ToArray()));
		// Preserve the first copied frame's sync-relevant flags in the
		// synthetic header and carrier (not its stereo extension).
		int tagLength = block == 1152 || name.StartsWith("mpeg25", StringComparison.Ordinal) ? 104 : 78;
		Assert.That(encoded[3], Is.EqualTo(source[byteStart + 3] & 0xCF));
		Assert.That(encoded[tagLength + 3], Is.EqualTo(source[byteStart + 3] & 0xCF));
		int xing = block == 1152 ? 36 : 13;
		Assert.That(encoded.AsSpan(xing, 4).ToArray(), Is.EqualTo("Xing"u8.ToArray()));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(xing + 12)), Is.EqualTo(encoded.Length));
		int delay = (encoded[xing + 37] << 4) | (encoded[xing + 38] >> 4);
		int padding = ((encoded[xing + 38] & 15) << 8) | encoded[xing + 39];
		Assert.That(delay, Is.EqualTo(block * (block == 1152 ? 2 : 3) - 529));
		Assert.That(padding, Is.EqualTo(block + 529));
		Assert.That(BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(xing + 8)),
			Is.EqualTo((delay + 9 * block + padding) / block));

		// Decode a second time as a freshly imported MP3. Compare every
		// float bit independently, including editable residual PCM.
		var actual = SampleAudioCodec.Decode(encoded, "trim.mp3");
		Assert.That(actual.FrameCount, Is.EqualTo(9L * block));
		Assert.That(actual.ChannelCount, Is.EqualTo(original.ChannelCount));
		Assert.That(actual.SampleRate, Is.EqualTo(original.SampleRate));
		for (long f = 0; f < actual.FrameCount; f++)
			for (int c = 0; c < actual.ChannelCount; c++)
				Assert.That(BitConverter.SingleToInt32Bits(actual.GetSample(f, c)),
					Is.EqualTo(BitConverter.SingleToInt32Bits(original.GetSample(f + physicalStart, c))));

		var sameAsset = sample.PendingAsset!;
		var samePcm = sample.PcmData;
		Assert.That(sample.DescribeTrimOutput().CanRemoveFrames, Is.False);
		Assert.That(sample.TrimToRegion(), Is.False);
		Assert.That(sample.PendingAsset, Is.SameAs(sameAsset));
		Assert.That(sample.PcmData, Is.SameAs(samePcm));

		// A later narrower region removes further frames and still uses
		// the ordinary region rather than perpetually accumulating preroll.
		sample.Region = new(2L * block + 137, 6L * block + 211);
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Is.EqualTo(sameAsset.FileName));
		Assert.That(sample.PcmData!.HasSameAudio(actual.Slice(2L * block, 7L * block)), Is.True);
		Assert.That(sample.Region, Is.EqualTo(new SampleRegion(137, 4L * block + 211)));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void TrimPersistsAndReopensWithExactResidualRegion(bool pending)
	{
		var doc = new SongDocument();
		var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), "Tone", "tone.mp3",
			Fixture("mpeg1-stereo-vbr.mp3"));
		doc.Add(sample);
		var original = sample.PcmData!;
		string directory = Path.Combine(Path.GetTempPath(), "heresy-mp3-trim-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			string path = Path.Combine(directory, "song.hm");
			if (!pending) SongDocumentStorage.Save(path, doc);
			sample.Region = new(8L * 1152 - 1105 + 137, 17L * 1152 - 1105 - 211);
			var result = SampleAssetReplacement.Commit(pending ? null : path, doc, sample,
				candidate => candidate.TrimToRegion(), JsonAssetPathMode.Relative, pending ? null : path);
			Assert.That(result.Committed, Is.True);
			Assert.That(result.SongSaved, Is.EqualTo(!pending));
			if (pending)
			{
				Assert.That(File.Exists(path), Is.False);
				SongDocumentStorage.Save(path, doc);
			}
			var reloaded = SongDocumentStorage.Load(path);
			var loaded = (SampleDefinition)reloaded.Objects[sample.Id];
			Assert.That(loaded.Region, Is.EqualTo(new SampleRegion(137, 9L * 1152 - 211)));
			Assert.That(loaded.PcmData!.HasSameAudio(original.Slice(8L * 1152 - 1105, 17L * 1152 - 1105)), Is.True);
			Assert.That(loaded.RetainedEncoding!.FileName, Does.EndWith(".mp3"));
			var manifest = File.ReadAllBytes(path);
			uint revision = reloaded.DocumentRevision;
			var unchanged = SampleAssetReplacement.Commit(null, reloaded, loaded,
				candidate => candidate.TrimToRegion(), JsonAssetPathMode.Relative, path);
			Assert.That(unchanged.Committed, Is.False);
			Assert.That(reloaded.DocumentRevision, Is.EqualTo(revision));
			Assert.That(File.ReadAllBytes(path), Is.EqualTo(manifest));
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[TestCase(0, 17, 0, 17)]
	[TestCase(8, 49, 8, 49)]
	public void AlignedLeadingOrTrailingTrimKeepsTheWholeRemainingRegion(int start, int end,
		int retainedStart, int retainedEnd)
	{
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.mp3",
			Fixture("mpeg1-stereo-vbr.mp3"));
		var original = sample.PcmData!;
		long Coordinate(int block) => Math.Clamp(block * 1152L - 1105, 0, original.FrameCount);
		sample.Region = new(Coordinate(start), Coordinate(end));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Does.EndWith(".mp3"));
		Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
		Assert.That(sample.PcmData!.HasSameAudio(original.Slice(Coordinate(retainedStart), Coordinate(retainedEnd))), Is.True);
		var bytes = sample.PendingAsset!.Bytes.Span;
		int padding = ((bytes[36 + 38] & 15) << 8) | bytes[36 + 39];
		Assert.That(padding, Is.GreaterThanOrEqualTo(529));
	}

	[Test]
	public void StructurallyValidButDifferentRetainedAudioCannotQualify()
	{
		byte[] source = Fixture("mpeg1-stereo-vbr.mp3");
		var pcm = SampleAudioCodec.Decode(source, "tone.mp3");
		// Change main-data slots of a retained VBR packet without
		// changing its header, side information or physical boundaries.
		source.AsSpan(2907 + 36, 80).Fill(0);
		var plan = SampleAudioCodec.PlanTrim(new PendingSampleAsset("tone.mp3", source),
			pcm, 8 * 1152 - 1105 + 137, 17 * 1152 - 1105 - 211);
		Assert.That(plan.Output.PreservesSourceRepresentation, Is.False);
		Assert.That(plan.Extension, Is.EqualTo(".wav"));
	}

	[Test]
	public void UnqualifiedTruncatedFrameUsesExactFloatFallback()
	{
		byte[] source = Fixture("mpeg1-stereo-vbr.mp3");
		var pcm = SampleAudioCodec.Decode(source, "tone.mp3");
		var plan = SampleAudioCodec.PlanTrim(new PendingSampleAsset("tone.mp3", source.AsSpan(0, source.Length - 1)),
			pcm, 9000, 18000);
		Assert.That(plan.Output.PreservesSourceRepresentation, Is.False);
		Assert.That(plan.Extension, Is.EqualTo(".wav"));
		Assert.That(plan.Output.LeadingResidualFrames, Is.Zero);
		Assert.That(plan.Output.TrailingResidualFrames, Is.Zero);
	}
}
