using System;
using System.Buffers.Binary;
using System.IO;

using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleFlacTrimTests
{
	// Independent FFmpeg 16-bit stereo encoder, block size 256, LPC/Rice,
	// stereo side/right and a final short block (242 frames). Padding metadata
	// removed; Vorbis comment retained to exercise metadata removal.
	private const string FixedFixture = "ZkxhQwAAACIBAAEAAADtAAEFCsRC8AAAA/IBqdeNMXe+eecdZzsYzJCQhAAALAwAAABMYXZmNjEuNy4xMDMBAAAAFAAAAGVuY29kZXI9TGF2ZjYxLjcuMTAz//iJmADyRgAAAEWARWAz7mK6aphk2D4XgCLBIhIKBYFhEgiREkKFiymLXa9P+2mn2jIy5NZZckxMRi1WL1IypMRlRJQosEwTBYKEFBEhEUEJgTFCwmRMmrsyP720cabIaNeTLhGLEyVJKIqJSLLFkmKUSSRQRhQTCwlChISJEiSJJLFIwAAAKEBQQHgcxYA1BUnT/DsAYKIkKCwsLEkSKIpESRILFFJItKXJkcjnGhze95o25+jXK4TRIoSCwiQSCQLAoFCgWCYIsRQWUEZFEtEwTSy1SsmI0sjWjTZDIdjIczTfNpp1ZUkWFgmBQgkIRBEEQghQFBQFgshQlksTLK5WThcv//iJmAH1RgNJAWLAj+A2/mK4KrNEh/5ehA4kFojFGCqAlBikYyJnCgUDDIYGEIgBkJFIsWSRRIhYsihQsRQihISQoksUlq01He2gxAxI80OGQ6GvSMrCMUiwsKEiQLEQoQoSEUKJEiwTKIAoZQCJDDCYQoSIEQuXTBLBCCxigwEgsRglHRgbABY0EVQMZ5ix2pv5N3+RoAzTldJrIyaMvvTXI1fkZa1LSYLQWIkIhISCIiCQiFAUEoKFFRcTEau3fNrNc6dshhDEZMmUjE0qli8jCMTSYTSSWCYokgoJCIgkQiQLCQkQkiJiTCZNaabI/973ujua5xGJiMXETFkkQLcD//iJmAL8RvnUfR/+q/9krmLHWpIkV37LhjihSQpAshCwUQigiRQgKASTJDyUKEZTodAIjFkyYvV1ZeRiGU0yeBilSIWU5JJITAKAQKAESQhIRCQWEkKFJIRhNLJ0FLiUdbpoRJEphAYRKEEkQ2BFC5EImQpEliJhJFgsUJISIiRChKC0bzTfRO9Vv2ceYtW6TSS+vp4AJQjIuIjClCyJYLESIkFiEhEREIRISKESSUIxNMv0Mh82j9BrcGIemjS+Vi1lRRUihRIWFkURUFIiQkgoRFCLBYUQoLRKLJarya3OPjaGhoNNzjJsnl5LUWCMLEiEigkhFgoSEhJEkJQUhUCYIEyF//hpmAPxUkYIT4QFge+g7X5i7lpDY8C//oI3J1kMIy7E5JkwhiasQwuhbBDCYsqkUkUlIsXCYWlBMiiJRQjFEsSkmLViqVNXawkENyJQghtPChQIIShChQCISGEwkoQiEwsAggFJCgTChSSHIRJlAoYWESIXpIJ71CNGESUQcQ+vDt3mL1uhykAv/aAClyyaWtSZdqjCDE6MmkhhQwQxGSipRUJQUkkLFkkokoolCYLKioqLWiZROlqlpZcTEMJkYjl3kmq14mVExMssSiQmJFFEWFoJiSRJIULiiZCalk0lNa1aXJWWTSRlAHue";
	// Same independently encoded subframes, reordered; the short block is
	// now internal, with variable-block sample-number headers and new CRCs.
	// Independently decoded with FFmpeg against the reordered original PCM.
	private const string VariableFixture = "ZkxhQ4AAACIA8gEAAADuAAEGCsRC8AAAA/IAAAAAAAAAAAAAAAAAAAAA//mJmADkRgAAAEWARWAz7mK6aphk2D4XgCLBIhIKBYFhEgiREkKFiymLXa9P+2mn2jIy5NZZckxMRi1WL1IypMRlRJQosEwTBYKEFBEhEUEJgTFCwmRMmrsyP720cabIaNeTLhGLEyVJKIqJSLLFkmKUSSRQRhQTCwlChISJEiSJJLFIwAAAKEBQQHgcxYA1BUnT/DsAYKIkKCwsLEkSKIpESRILFFJItKXJkcjnGhze95o25+jXK4TRIoSCwiQSCQLAoFCgWCYIsRQWUEZFEtEwTSy1SsmI0sjWjTZDIdjIczTfNpp1ZUkWFgmBQgkIRBEEQghQFBQFgshQlksTLK5WTpsu//lpmMSA8WVGCE+EBYHvoO1+Yu5aQ2PAv/6CNydZDCMuxOSZMIYmrEMLoWwQwmLKpFJFJSLFwmFpQTIoiUUIxRLEpJi1YqlTV2sJBDciUIIbTwoUCCEoQoUAiEhhMJKEIhMLAIIBSQoEwoUkhyESZQKGFhEiF6SCe9QjRhElEHEPrw7d5i9bocpAL/2gApcsmlrUmXaowgxOjJpIYUMEMRkoqUVCUFJJCxZJKJKKJQmCyoqKi1omUTpapaWXExDCZGI5d5JqteJlRMTLLEokJiRRRFhaCYkkSSFC4omQmpZNJTWtWlyVlk0kZQDBhP/5iZjHsiNGA0kBYsCP4Db+Yrgqs0SH/l6EDiQWiMUYKoCUGKRjImcKBQMMhgYQiAGQkUixZJFEiFiyKFCxFCKEhJCiSxSWrTUd7aDEDEjzQ4ZDoa9IysIxSLCwoSJAsRChChIRQokSLBMogChlAIkMMJhChIgRC5dMEsEILGKDASCxGCUdGBsAFjQRVAxnmLHam/k3f5GgDNOV0msjJoy+9NcjV+RlrUtJgtBYiQiEhIIiIJCIUBQSgoUVFxMRq7d82s1zp2yGEMRkyZSMTSqWLyMIxNJhNJJYJiiSCgkIiCRCJAsJCRCSImJMJk1ppsj/3ve6O5rnEYmIxcRMWSRAx9b/+YmYy7LfRvnUfR/+q/9krmLHWpIkV37LhjihSQpAshCwUQigiRQgKASTJDyUKEZTodAIjFkyYvV1ZeRiGU0yeBilSIWU5JJITAKAQKAESQhIRCQWEkKFJIRhNLJ0FLiUdbpoRJEphAYRKEEkQ2BFC5EImQpEliJhJFgsUJISIiRChKC0bzTfRO9Vv2ceYtW6TSS+vp4AJQjIuIjClCyJYLESIkFiEhEREIRISKESSUIxNMv0Mh82j9BrcGIemjS+Vi1lRRUihRIWFkURUFIiQkgoRFCLBYUQoLRKLJarya3OPjaGhoNNzjJsnl5LUWCMLEiEigkhFgoSEhJEkJQUhUCYIHmk";

	[TestCase(false)]
	[TestCase(true)]
	public void RetainedCompressedSubframesAndDecodedPcmAreExact(bool variable)
	{
		byte[] source = Convert.FromBase64String(variable ? VariableFixture : FixedFixture);
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.flac", source);
		var original = sample.PcmData!;
		Assert.That(original.FrameCount, Is.EqualTo(1010));
		long physicalStart = 256, physicalEnd = variable ? 754 : 768;
		long start = 270, end = 710;
		sample.Region = new(start, end);
		sample.Loop = new(SampleLoopMode.PingPong, 260, 740);
		var effective = sample.Region.EffectiveLoop(sample.Loop, original.FrameCount);
		var preview = sample.DescribeTrimOutput();
		Assert.That(preview.CanRemoveFrames, Is.True);
		Assert.That(preview.Format, Does.Contain("FLAC"));
		Assert.That(preview.PreservesSourceRepresentation, Is.True);
		Assert.That(preview.LeadingResidualFrames, Is.EqualTo(start - physicalStart));
		Assert.That(preview.TrailingResidualFrames, Is.EqualTo(physicalEnd - end));
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PendingAsset!.FileName, Is.EqualTo("tone-trim.flac"));
		Assert.That(sample.Region, Is.EqualTo(new SampleRegion(start - physicalStart, end - physicalStart)));
		Assert.That(sample.Loop, Is.EqualTo(new SampleLoop(SampleLoopMode.PingPong, 4, 484)));
		Assert.That(sample.Region.EffectiveLoop(sample.Loop, sample.PcmData!.FrameCount), Is.EqualTo(effective));
		Assert.That(sample.PcmData.FrameCount, Is.EqualTo(physicalEnd - physicalStart));
		var actual = SampleAudioCodec.Decode(sample.PendingAsset.Bytes.Span, "trim.flac");
		for (long f = 0; f < actual.FrameCount; f++)
			for (int c = 0; c < actual.ChannelCount; c++)
				Assert.That(BitConverter.SingleToInt32Bits(actual.GetSample(f, c)),
					Is.EqualTo(BitConverter.SingleToInt32Bits(original.GetSample(f + physicalStart, c))));

		var bytes = sample.PendingAsset.Bytes.Span;
		Assert.That(bytes.Length, Is.EqualTo(preview.ByteCount));
		Assert.That(bytes[4], Is.EqualTo(128)); // STREAMINFO only
		Assert.That(BinaryPrimitives.ReadUInt64BigEndian(bytes[18..]) & 0xFFFFFFFFFUL,
			Is.EqualTo((ulong)(physicalEnd - physicalStart)));
		Assert.That(bytes.Slice(26, 16).ToArray(), Is.EqualTo(new byte[16]));
		// Independently established packet offsets from fixture construction
		// and ffprobe. Compare subframes including original zero padding,
		// excluding only header and frame CRCs.
		if (!variable)
		{
			Assert.That(bytes[46], Is.EqualTo(0)); // frame #0
			Assert.That(bytes[42 + 258 + 4], Is.EqualTo(1)); // frame #1
			Assert.That(bytes.Slice(48, 258 - 8).ToArray(), Is.EqualTo(source.AsSpan(351 + 6, 258 - 8).ToArray()));
			Assert.That(bytes.Slice(42 + 258 + 6, 261 - 8).ToArray(), Is.EqualTo(source.AsSpan(609 + 6, 261 - 8).ToArray()));
		}
		else
		{
			// Source sample numbers 256 and 498 -> 0 and 242. First
			// header shrinks by one byte; subsequent number stays two.
			Assert.That(bytes[46], Is.EqualTo(0));
			Assert.That(bytes[42 + 237 + 4], Is.EqualTo(0xC3));
			Assert.That(bytes[42 + 237 + 5], Is.EqualTo(0xB2));
			Assert.That(bytes.Slice(49, 238 - 10).ToArray(), Is.EqualTo(source.AsSpan(303 + 8, 238 - 10).ToArray()));
			Assert.That(bytes.Slice(42 + 237 + 7, 259 - 9).ToArray(), Is.EqualTo(source.AsSpan(541 + 7, 259 - 9).ToArray()));
		}
		var sameAsset = sample.PendingAsset;
		var samePcm = sample.PcmData;
		Assert.That(sample.DescribeTrimOutput().CanRemoveFrames, Is.False);
		Assert.That(sample.TrimToRegion(), Is.False);
		Assert.That(sample.PendingAsset, Is.SameAs(sameAsset));
		Assert.That(sample.PcmData, Is.SameAs(samePcm));
	}

	[TestCase(256, 768, 512, 0, 0)]
	[TestCase(512, 1000, 498, 0, 10)]
	[TestCase(770, 1000, 242, 2, 10)]
	[TestCase(0, 512, 512, 0, 0)]
	public void FixedBlocksCanBeRetainedAtEitherEndOrExactlyAligned(long start, long end,
		long physicalCount, long head, long tail)
	{
		var sample = SampleDefinition.CreateImported((ObjectId)1U, "Tone", "tone.flac",
			Convert.FromBase64String(FixedFixture));
		var old = sample.PcmData!;
		sample.Region = new(start, end);
		Assert.That(sample.TrimToRegion(), Is.True);
		Assert.That(sample.PcmData!.FrameCount, Is.EqualTo(physicalCount));
		Assert.That(sample.Region.Resolve(physicalCount), Is.EqualTo((head, physicalCount - tail)));
		Assert.That(sample.PcmData.HasSameAudio(old.Slice(start - head, end + tail)), Is.True);
		if (head == 0 && tail == 0) Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PendingAndSavedTrimPreserveResidualRegionAcrossReopen(bool pending)
	{
		string directory = Path.Combine(Path.GetTempPath(), "heresy-flac-trim-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var doc = new SongDocument();
			var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), "Tone", "tone.flac",
				Convert.FromBase64String(FixedFixture));
			doc.Add(sample);
			var original = sample.PcmData!;
			string path = Path.Combine(directory, "song.hm");
			if (!pending) SongDocumentStorage.Save(path, doc);
			sample.Region = new(270, 710);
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
			Assert.That(loaded.Region, Is.EqualTo(new SampleRegion(14, 454)));
			Assert.That(loaded.PcmData!.HasSameAudio(original.Slice(256, 768)), Is.True);
			Assert.That(Path.GetExtension(loaded.RetainedEncoding!.FileName), Is.EqualTo(".flac"));
			var before = File.ReadAllBytes(path);
			uint revision = reloaded.DocumentRevision;
			var unchanged = SampleAssetReplacement.Commit(null, reloaded, loaded,
				candidate => candidate.TrimToRegion(), JsonAssetPathMode.Relative, path);
			Assert.That(unchanged.Committed, Is.False);
			Assert.That(reloaded.DocumentRevision, Is.EqualTo(revision));
			Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	[Test]
	public void CorruptCrcCannotQualifyForCompressedCopy()
	{
		byte[] source = Convert.FromBase64String(FixedFixture);
		var pcm = SampleAudioCodec.Decode(source, "tone.flac");
		source[^1] ^= 1;
		var plan = SampleAudioCodec.PlanTrim(new PendingSampleAsset("tone.flac", source), pcm, 270, 710);
		Assert.That(plan.Output.PreservesSourceRepresentation, Is.False);
		Assert.That(plan.Extension, Is.EqualTo(".wav"));
		Assert.That(plan.Output.LeadingResidualFrames, Is.Zero);
		Assert.That(plan.Output.TrailingResidualFrames, Is.Zero);
	}
}
