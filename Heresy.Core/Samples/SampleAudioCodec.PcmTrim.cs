using System;
using System.Buffers.Binary;
using System.IO;

namespace Heresy.Core.Samples;

/// <summary>Format and exact encoded size of the proposed Trim output.</summary>
public sealed record SampleTrimOutput(string Format, long ByteCount,
	long? SourceByteCount, bool PreservesSourceRepresentation,
	long LeadingResidualFrames = 0, long TrailingResidualFrames = 0, bool CanRemoveFrames = true);

public static partial class SampleAudioCodec
{
	// The direct path is deliberately restricted to unambiguous, complete
	// PCM chunks. Never interpret compressed packets as independently
	// addressable frames. Decode's more permissive input acceptance does not
	// imply that the container is safe to reconstruct.
	internal enum TrimContainer { Wave, Aiff, Aifc }

	internal readonly record struct TrimChunk(int Offset, int Length)
	{
		internal int StoredLength => checked(8 + Length + (Length & 1));
	}

	internal sealed record DirectTrim(
		TrimContainer Container, TrimChunk FormatChunk, TrimChunk? VersionChunk,
		int SourceOffset, int ByteCount, int FrameCount, bool WriteFact);

	internal sealed record QualifiedCompressedTrim(byte[] Encoding, SamplePcmData Pcm);

	internal sealed record TrimPlan(SampleTrimOutput Output, string Extension, DirectTrim? Direct, FlacTrim? Flac = null, QualifiedCompressedTrim? Compressed = null);

	internal static TrimPlan PlanTrim(PendingSampleAsset? source, SamplePcmData pcm, long start, long end)
	{
		if (start < 0 || end <= start || end > pcm.FrameCount)
			throw new ArgumentOutOfRangeException(nameof(start), "Invalid PCM slice.");

		if (source is not null)
		{
			var flac = TryPlanFlacTrim(source.Bytes.Span, pcm, start, end);
			if (flac is not null) return flac;
			var mp3 = TryPlanMp3Trim(source.Bytes.Span, pcm, start, end);
			if (mp3 is not null) return mp3;
			var vorbis = TryPlanVorbisTrim(source.Bytes.Span, pcm, start, end);
			if (vorbis is not null) return vorbis;
			var direct = TryPlanDirectTrim(source.Bytes.Span, pcm, start, end);
			if (direct is not null)
				return direct;
		}
		long size = checked(80 + (end - start) * pcm.ChannelCount * sizeof(float));
		return new(new("32-bit floating-point WAVE", size, source?.Bytes.Length, false), ".wav", null);
	}

	private static TrimPlan? TryPlanDirectTrim(ReadOnlySpan<byte> bytes, SamplePcmData pcm, long start, long end)
	{
		try
		{
			TrimContainer kind;
			if (bytes.Length < 12) return null;
			if (bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
				kind = TrimContainer.Wave;
			else if (bytes[..4].SequenceEqual("FORM"u8) && bytes.Slice(8, 4).SequenceEqual("AIFF"u8))
				kind = TrimContainer.Aiff;
			else if (bytes[..4].SequenceEqual("FORM"u8) && bytes.Slice(8, 4).SequenceEqual("AIFC"u8))
				kind = TrimContainer.Aifc;
			else return null;

			bool bigEndian = kind != TrimContainer.Wave;
			if (ReadChunkLength(bytes[4..], bigEndian) != bytes.Length - 8L)
				return null;

			TrimChunk? format = null, data = null, version = null;
			for (int position = 12; position < bytes.Length;)
			{
				if (bytes.Length - position < 8) return null;
				var id = bytes.Slice(position, 4);
				uint size = ReadChunkLength(bytes[(position + 4)..], bigEndian);
				int payload = position + 8;
				if (size > bytes.Length - payload) return null;
				var chunk = new TrimChunk(payload, checked((int)size));
				if (id.SequenceEqual(bigEndian ? "COMM"u8 : "fmt "u8))
				{
					if (format is not null) return null;
					format = chunk;
				}
				else if (id.SequenceEqual(bigEndian ? "SSND"u8 : "data"u8))
				{
					if (data is not null) return null;
					data = chunk;
				}
				else if (kind == TrimContainer.Aifc && id.SequenceEqual("FVER"u8))
				{
					if (version is not null) return null;
					version = chunk;
				}
				else if (kind == TrimContainer.Wave && id.SequenceEqual("LIST"u8)
					&& chunk.Length >= 4 && bytes.Slice(payload, 4).SequenceEqual("wavl"u8))
					return null; // segmented WAVE data is not a single PCM range

				position = checked(payload + chunk.Length + (chunk.Length & 1));
				if (position > bytes.Length) return null;
			}
			if (format is not TrimChunk fmt || data is not TrimChunk samples) return null;
			var formatBytes = bytes.Slice(fmt.Offset, fmt.Length);

			int blockAlign, sourceOffset, sourceSize;
			bool fact = false;
			string description, extension;
			if (kind == TrimContainer.Wave)
			{
				WaveFormat wave = ParseFormat(formatBytes);
				ushort originalTag = BinaryPrimitives.ReadUInt16LittleEndian(formatBytes);
				if (originalTag == 0xFFFE)
				{
					// Copy the full extensible descriptor including valid
					// bits and channel mask, but only known PCM subformats.
					if (fmt.Length != 40 || BinaryPrimitives.ReadUInt16LittleEndian(formatBytes[16..]) != 22)
						return null;
					ushort validBits = BinaryPrimitives.ReadUInt16LittleEndian(formatBytes[18..]);
					if (validBits == 0 || validBits > wave.BitsPerSample
						|| new Guid(formatBytes[24..40]) != new Guid(wave.FormatTag == 1
							? "00000001-0000-0010-8000-00aa00389b71"
							: "00000003-0000-0010-8000-00aa00389b71"))
						return null;
				}
				else if (fmt.Length != 16 &&
					(fmt.Length != 18 || BinaryPrimitives.ReadUInt16LittleEndian(formatBytes[16..]) != 0))
					return null;

				if (wave.Channels != pcm.ChannelCount || wave.SampleRate != pcm.SampleRate
					|| BinaryPrimitives.ReadUInt32LittleEndian(formatBytes[8..]) != (long)wave.SampleRate * wave.BlockAlign)
					return null;
				blockAlign = wave.BlockAlign;
				sourceOffset = samples.Offset;
				sourceSize = samples.Length;
				fact = wave.FormatTag == 3;
				description = $"{wave.BitsPerSample}-bit {(fact ? "floating-point" : "integer PCM")} WAVE";
				extension = ".wav";
			}
			else
			{
				if (fmt.Length < 18 || samples.Length < 8) return null;
				int channels = BinaryPrimitives.ReadUInt16BigEndian(formatBytes);
				int bits = BinaryPrimitives.ReadUInt16BigEndian(formatBytes[6..]);
				if (channels != pcm.ChannelCount
					|| BinaryPrimitives.ReadUInt32BigEndian(formatBytes[2..]) != pcm.FrameCount)
					return null;
				string compression;
				if (kind == TrimContainer.Aifc)
				{
					if (fmt.Length < 24 || formatBytes[22] > fmt.Length - 23
						|| version is not TrimChunk v || v.Length != 4
						|| BinaryPrimitives.ReadUInt32BigEndian(bytes[v.Offset..]) != 0xA2805140U)
						return null;
					var code = formatBytes.Slice(18, 4);
					if (code.SequenceEqual("NONE"u8) || code.SequenceEqual("twos"u8))
						compression = "big-endian integer PCM";
					else if (code.SequenceEqual("sowt"u8))
						compression = "little-endian integer PCM";
					else if ((code.SequenceEqual("fl32"u8) || code.SequenceEqual("FL32"u8)) && bits == 32
						|| (code.SequenceEqual("fl64"u8) || code.SequenceEqual("FL64"u8)) && bits == 64)
						compression = "floating-point";
					else return null;
				}
				else
				{
					if (fmt.Length != 18) return null;
					compression = "big-endian integer PCM";
				}
				if (compression != "floating-point" && (bits is < 4 or > 32))
					return null;
				blockAlign = checked(channels * ((bits + 7) / 8));
				// Block-aligned/offset SSND layouts require their own qualification.
				// Do not guess which bytes a decoder regarded as sound data.
				if (BinaryPrimitives.ReadUInt32BigEndian(bytes[samples.Offset..]) != 0
					|| BinaryPrimitives.ReadUInt32BigEndian(bytes[(samples.Offset + 4)..]) != 0)
					return null;
				sourceOffset = samples.Offset + 8;
				sourceSize = samples.Length - 8;
				description = $"{bits}-bit {compression} {(kind == TrimContainer.Aiff ? "AIFF" : "AIFF-C")}";
				extension = kind == TrimContainer.Aiff ? ".aiff" : ".aifc";
			}

			if (blockAlign <= 0 || sourceSize != checked(pcm.FrameCount * blockAlign))
				return null;
			int frameCount = checked((int)(end - start));
			int byteCount = checked(frameCount * blockAlign);
			int sliceOffset = checked(sourceOffset + (int)(start * blockAlign));
			int dataChunkLength = checked(byteCount + (bigEndian ? 8 : 0));
			long outputSize = checked(12L + fmt.StoredLength + (version?.StoredLength ?? 0)
				+ (fact ? 12 : 0) + 8L + dataChunkLength + (dataChunkLength & 1));

			return new(new(description, outputSize, bytes.Length, true), extension,
				new(kind, fmt, version, sliceOffset, byteCount, frameCount, fact));
		}
		catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or OverflowException)
		{
			// The source was already decoded at import time. A layout not
			// eligible for direct slicing still has canonical PCM available.
			return null;
		}
	}

	private static uint ReadChunkLength(ReadOnlySpan<byte> bytes, bool bigEndian)
		=> bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
			: BinaryPrimitives.ReadUInt32LittleEndian(bytes);

	private static void WriteChunkLength(Span<byte> bytes, uint value, bool bigEndian)
	{
		if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
		else BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
	}

	private static int WriteTrimChunkHeader(Span<byte> result, int position,
		ReadOnlySpan<byte> id, int size, bool bigEndian)
	{
		id.CopyTo(result[position..]);
		WriteChunkLength(result[(position + 4)..], checked((uint)size), bigEndian);
		return checked(position + 8);
	}

	private static int CopyTrimChunk(ReadOnlySpan<byte> source, TrimChunk chunk,
		Span<byte> result, int position, ReadOnlySpan<byte> id, bool bigEndian)
	{
		int payload = WriteTrimChunkHeader(result, position, id, chunk.Length, bigEndian);
		source.Slice(chunk.Offset, chunk.Length).CopyTo(result[payload..]);
		return checked(position + chunk.StoredLength);
	}

	internal static byte[] EncodeTrim(TrimPlan plan, PendingSampleAsset? source, SamplePcmData retained)
	{
		if (plan.Compressed is QualifiedCompressedTrim compressed)
		{
			if (!ReferenceEquals(compressed.Pcm, retained))
				throw new InvalidOperationException("The compressed Trim plan no longer matches the verified PCM.");
			return compressed.Encoding;
		}
		if (plan.Flac is FlacTrim flac)
		{
			if (source is null || !plan.Output.CanRemoveFrames || flac.End - flac.Start != retained.FrameCount)
				throw new InvalidOperationException("The FLAC Trim plan no longer matches the retained PCM.");
			byte[] candidate = EncodeFlacTrim(plan, flac, source);
			if (!retained.HasSameAudio(Decode(candidate, "trim.flac")))
				throw new InvalidOperationException("The FLAC Trim encoding did not reproduce the retained PCM exactly.");
			return candidate;
		}
		if (plan.Direct is not DirectTrim direct)
			return EncodeFloatWave(retained);

		if (source is null || direct.FrameCount != retained.FrameCount)
			throw new InvalidOperationException("The direct Trim plan no longer matches the retained PCM.");
		ReadOnlySpan<byte> original = source.Bytes.Span;
		byte[] output = new byte[checked((int)plan.Output.ByteCount)];
		Span<byte> bytes = output;
		bool bigEndian = direct.Container != TrimContainer.Wave;
		(bigEndian ? "FORM"u8 : "RIFF"u8).CopyTo(bytes);
		WriteChunkLength(bytes[4..], checked((uint)(output.Length - 8)), bigEndian);
		(direct.Container switch
		{
			TrimContainer.Wave => "WAVE"u8,
			TrimContainer.Aiff => "AIFF"u8,
			_ => "AIFC"u8,
		}).CopyTo(bytes[8..]);

		int position = 12;
		if (direct.VersionChunk is TrimChunk version)
			position = CopyTrimChunk(original, version, bytes, position, "FVER"u8, bigEndian: true);
		int formatStart = position + 8;
		position = CopyTrimChunk(original, direct.FormatChunk, bytes, position,
			bigEndian ? "COMM"u8 : "fmt "u8, bigEndian);
		if (bigEndian)
			BinaryPrimitives.WriteUInt32BigEndian(bytes[(formatStart + 2)..], (uint)direct.FrameCount);
		if (direct.WriteFact)
		{
			int factStart = WriteTrimChunkHeader(bytes, position, "fact"u8, 4, bigEndian: false);
			BinaryPrimitives.WriteUInt32LittleEndian(bytes[factStart..], (uint)direct.FrameCount);
			position = factStart + 4;
		}

		int dataLength = checked(direct.ByteCount + (bigEndian ? 8 : 0));
		int dataStart = WriteTrimChunkHeader(bytes, position, bigEndian ? "SSND"u8 : "data"u8,
			dataLength, bigEndian);
		// AIFF SSND offset and block size remain zero; zero-filled array
		// also supplies the required even-byte chunk padding.
		original.Slice(direct.SourceOffset, direct.ByteCount)
			.CopyTo(bytes[(dataStart + (bigEndian ? 8 : 0))..]);

		// The original integer or float64 bits never traverse float32 on
		// their way to disk; independently decode the candidate and prove
		// its canonical playback equivalence before publishing anything.
		if (!retained.HasSameAudio(Decode(output, "trim" + plan.Extension)))
			throw new InvalidOperationException("The format-preserving Trim encoding did not reproduce the retained PCM exactly.");
		return output;
	}
}
