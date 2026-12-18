using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;

using Heresy.Core.Assets;
using Heresy.Core.Objects;

namespace Heresy.Core.Samples;

public sealed class SampleDefinition : SongObject
{
	public SampleDefinition(ObjectId id, string name, ExternalAssetReference asset)
		: base(id, name, isSoundSource: true)
	{
		Asset = asset ?? throw new ArgumentNullException(nameof(asset));
	}

	private SampleDefinition(ObjectId id, string name)
		: base(id, name, isSoundSource: true)
	{
	}

	public static SampleDefinition CreateImported(
		ObjectId id,
		string name,
		string encodedFileName,
		ReadOnlySpan<byte> encodedBytes)
	{
		PendingSampleAsset pending =
			new(encodedFileName, encodedBytes);
		return new SampleDefinition(id, name)
		{
			PcmData =
				SampleAudioCodec.Decode(
					pending.Bytes.Span,
					pending.FileName),
			PendingAsset = pending,
			RetainedEncoding = pending,
		};
	}

	/// <summary>Read a local audio file once, retaining its exact encoding
	/// and decoded PCM. No filesystem link or owned copy is created.
	/// Workspace eligibility and publication belong to the import caller.</summary>
	public static SampleDefinition CreateLinked(ObjectId id, string name, string filePath)
	{
		string fullPath = Path.GetFullPath(filePath);
		PendingSampleAsset encoding = new(fullPath, File.ReadAllBytes(fullPath));
		var asset = new ExternalAssetReference(fullPath, encoding.Sha256) { IsLinked = true };
		var sample = new SampleDefinition(id, name, asset);
		sample.SetLoadedPcm(SampleAudioCodec.Decode(encoding.Bytes.Span, fullPath), asset, encoding);
		return sample;
	}

	public static SampleDefinition CreateImportedCopy(
		ObjectId id,
		SampleDefinition source,
		string encodedFileName,
		ReadOnlySpan<byte> encodedBytes)
	{
		ArgumentNullException.ThrowIfNull(source);
		SamplePcmData pcm =
			source.PcmData
				?? throw new InvalidOperationException(
					$"Sample '{source.Name}' ({source.Id}) has no decoded PCM to copy.");

		PendingSampleAsset pending =
			new(encodedFileName, encodedBytes);
		SampleDefinition copy =
			new(id, source.Name)
			{
				PcmData = pcm,
				PendingAsset = pending,
				RetainedEncoding = pending,
				Loop = source.Loop,
				Region = source.Region,
			};
		copy.SourceChannelPositions.AddRange(source.SourceChannelPositions);
		copy.CopySourceColourFrom(source);
		return copy;
	}

	/// <summary>A same-song duplicate of a deliberate link shares its source
	/// and immutable payload, not its mutable authoring metadata.</summary>
	public static SampleDefinition CreateLinkedDuplicate(ObjectId id, SampleDefinition source)
	{
		ArgumentNullException.ThrowIfNull(source);
		if (source.Asset is not { IsLinked: true } asset || source.PendingAsset is not null
			|| source.PcmData is not SamplePcmData pcm || source.RetainedEncoding is not PendingSampleAsset encoding)
			throw new InvalidOperationException("A linked duplicate requires a hydrated linked source.");
		var copy = new SampleDefinition(id, source.Name, asset) { Loop = source.Loop, Region = source.Region };
		copy.SetLoadedPcm(pcm, asset, encoding);
		copy.SourceChannelPositions.AddRange(source.SourceChannelPositions);
		copy.CopySourceColourFrom(source);
		return copy;
	}

	public override SongObjectKind Kind => SongObjectKind.Sample;

	/// <summary>
	/// Identity of the encoded representation already persisted by the current
	/// song. Playback never reads this path.
	/// </summary>
	public ExternalAssetReference? Asset { get; set; }

	/// <summary>
	/// Last explicitly authored storage placement in this history lineage.
	/// Ordinary Save, Save As and encoding changes do not create a Move
	/// boundary. This is not evidence of current materialization or ownership.
	/// A new Open starts a new lineage; no manifest schema field is needed.
	/// </summary>
	public SamplePlacementEdit? AuthoredPlacement { get; internal set; }

	/// <summary>History-only identity of an explicit change of linked source.
	/// Unlike Move, Relink is an ordinary unsaved edit. Incidental Save As
	/// materialization does not mint a new identity.</summary>
	internal Guid? LinkedSourceEditId { get; set; }

	public void RelinkExternalEncoding(string filePath, ReadOnlySpan<byte> encodedBytes)
	{
		if (Asset is not { IsLinked: true } previous)
			throw new InvalidOperationException("Only a linked Sample can replace its linked source.");
		string fullPath = Path.GetFullPath(filePath);
		var encoding = new PendingSampleAsset(fullPath, encodedBytes);
		var asset = new ExternalAssetReference(fullPath, encoding.Sha256) { IsLinked = true };
		var pcm = SampleAudioCodec.Decode(encoding.Bytes.Span, fullPath);
		SetLoadedPcm(pcm, asset, encoding);
		if (!string.Equals(previous.FullPath, fullPath, StringComparison.Ordinal))
			LinkedSourceEditId = Guid.NewGuid();
	}

	/// <summary>Record a completed explicit Move, never an ordinary
	/// persistence relocation or verified no-op. The authoring coordinator
	/// owns the non-audio document revision and transaction boundary.</summary>
	internal void RecordAuthoredPlacement(SampleStoragePlacement destination)
		=> AuthoredPlacement = new SamplePlacementEdit(destination);

	/// <summary>
	/// Immutable decoded PCM owned by the live song and used by realtime
	/// playback without filesystem or codec work.
	/// </summary>
	public SamplePcmData? PcmData { get; internal set; }

	/// <summary>
	/// Encoded bytes retained only for a newly imported sample until the current
	/// song successfully writes its own persisted copy.
	/// </summary>
	public PendingSampleAsset? PendingAsset { get; internal set; }

	/// <summary>The immutable encoding paired with the currently decoded PCM.
	/// Retained after Save so history can share both buffers without relying
	/// on an old file or archive entry that may subsequently be overwritten.
	/// This is not a pending save request.</summary>
	internal PendingSampleAsset? RetainedEncoding { get; private set; }

	public void ReloadPersistedEncoding(
		ExternalAssetReference asset,
		ReadOnlySpan<byte> encodedBytes)
	{
		ArgumentNullException.ThrowIfNull(asset);
		PendingSampleAsset encoding = new(asset.FullPath, encodedBytes);
		SetLoadedPcm(
			SampleAudioCodec.Decode(
				encoding.Bytes.Span,
				asset.FullPath),
			asset,
			encoding);
	}

	public void ReplaceImportedEncoding(
		string encodedFileName,
		ReadOnlySpan<byte> encodedBytes)
	{
		PendingSampleAsset pending =
			new(encodedFileName, encodedBytes);
		SetImportedData(
			SampleAudioCodec.Decode(
				pending.Bytes.Span,
				pending.FileName),
			pending);
	}

	/// <summary>Describe the same encoding decision used by physical Trim,
	/// without preparing a replacement buffer or altering the Sample.</summary>
	public SampleTrimOutput DescribeTrimOutput()
	{
		SamplePcmData pcm = PcmData
			?? throw new InvalidOperationException("No decoded PCM is available.");
		var (start, end) = Region.Resolve(pcm.FrameCount);
		return SampleAudioCodec.PlanTrim(RetainedEncoding ?? PendingAsset, pcm, start, end).Output;
	}

	/// <summary>Prepare physical Trim as a complete pending replacement;
	/// never mutate the original immutable buffers or write/retire files.
	/// The authoring transaction owns persistence and the history boundary.</summary>
	public bool TrimToRegion()
	{
		SamplePcmData pcm = PcmData
			?? throw new InvalidOperationException("No decoded PCM is available.");
		var (start, end) = Region.Resolve(pcm.FrameCount);
		if (start >= end)
			throw new InvalidOperationException("Cannot trim an empty Sample region.");
		if (start == 0 && end == pcm.FrameCount) return false;

		PendingSampleAsset? source = RetainedEncoding ?? PendingAsset;
		var plan = SampleAudioCodec.PlanTrim(source, pcm, start, end);
		if (!plan.Output.CanRemoveFrames) return false;
		long physicalStart = start - plan.Output.LeadingResidualFrames;
		long physicalEnd = end + plan.Output.TrailingResidualFrames;
		SamplePcmData retained = plan.Compressed?.Pcm ?? pcm.Slice(physicalStart, physicalEnd);
		// Keep authored endpoints wherever their PCM still exists. The region
		// continues to clip effective playback exactly as it did before Trim.
		long loopStart = Math.Clamp(Loop.StartFrame, physicalStart, physicalEnd) - physicalStart;
		long loopEnd = Math.Clamp(Loop.EndFrameExclusive, physicalStart, physicalEnd) - physicalStart;
		SampleLoop loop = new(loopStart == loopEnd ? SampleLoopMode.None : Loop.Mode,
			loopStart, loopEnd);
		string originalName = RetainedEncoding?.FileName ?? PendingAsset?.FileName
			?? Path.GetFileName(Asset?.FullPath) ?? $"sample-{Id.Value}";
		string name = Path.GetFileNameWithoutExtension(originalName);
		// Treat the suffix as an operation marker rather than part of a
		// growing history. Collision suffixes added by ordinary placement
		// do not become a new stem when a saved Sample is reopened.
		name = Regex.Replace(name, @"(?:-trim(?:-[0-9]+)?)+$", string.Empty,
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
		if (string.IsNullOrWhiteSpace(name)) name = $"sample-{Id.Value}";
		var encoding = new PendingSampleAsset(name + "-trim" + plan.Extension,
			SampleAudioCodec.EncodeTrim(plan, source, retained));
		bool wasLinked = Asset?.IsLinked == true;

		SetImportedData(retained, encoding);
		Region = new SampleRegion(start - physicalStart, end == physicalEnd ? null : end - physicalStart);
		Loop = loop;
		// A former link is an authored dependency change, not a Move.
		if (wasLinked) LinkedSourceEditId = Guid.NewGuid();
		return true;
	}

	/// <summary>Build an audition-only definition with the independently
	/// decoded candidate and original playback geometry, without publishing
	/// any asset or changing the live Sample.</summary>
	public SampleDefinition CreateConversionPreview(SampleConversionCandidate candidate)
	{
		candidate.VerifySource(this);
		var preview = new SampleDefinition(Id, Name)
		{
			PcmData = candidate.Pcm, Region = Region, Loop = Loop,
		};
		preview.SourceChannelPositions.AddRange(SourceChannelPositions);
		preview.CopySourceColourFrom(this);
		return preview;
	}

	/// <summary>Prepare a complete conversion on the detached Sample. No
	/// resampling or rebasing: all authored coordinates remain unchanged.</summary>
	public bool ApplyConversion(SampleConversionCandidate candidate)
	{
		ArgumentNullException.ThrowIfNull(candidate);
		candidate.VerifySource(this);
		if (candidate.IsIdenticalEncoding) return false;
		string stem = Path.GetFileNameWithoutExtension(candidate.Source.Encoding.FileName);
		stem = Regex.Replace(stem, @"(?:-converted(?:-[0-9]+)?)+$", string.Empty,
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
		if (string.IsNullOrWhiteSpace(stem)) stem = $"sample-{Id.Value}";
		var encoding = candidate.Materialize(stem + "-converted" + candidate.Option.FileExtension);
		bool wasLinked = Asset?.IsLinked == true;
		SetImportedData(candidate.Pcm, encoding);
		if (wasLinked) LinkedSourceEditId = Guid.NewGuid();
		return true;
	}

	internal void SetLoadedPcm(
		SamplePcmData pcmData,
		ExternalAssetReference asset,
		PendingSampleAsset encoding)
	{
		ArgumentNullException.ThrowIfNull(pcmData);
		ArgumentNullException.ThrowIfNull(asset);
		ArgumentNullException.ThrowIfNull(encoding);
		PcmData = pcmData;
		Asset = asset;
		RetainedEncoding = encoding;
		PendingAsset = null;
	}

	internal void SetImportedData(
		SamplePcmData pcmData,
		PendingSampleAsset pendingAsset)
	{
		ArgumentNullException.ThrowIfNull(pcmData);
		ArgumentNullException.ThrowIfNull(pendingAsset);
		PcmData = pcmData;
		PendingAsset = pendingAsset;
		RetainedEncoding = pendingAsset;
		Asset = null;
	}

	internal void MarkAssetPersisted(
		ExternalAssetReference asset)
	{
		Asset =
			asset
				?? throw new ArgumentNullException(nameof(asset));
		// Saving relocates the asset, but does not change the underlying
		// immutable payload shared by authoring checkpoints.
		RetainedEncoding ??= PendingAsset;
		PendingAsset = null;
	}

	public SampleRegion Region { get; set; }

	public SampleLoop Loop { get; set; } = new(SampleLoopMode.None, 0, 0);

	/// <summary>
	/// Local spatial position for each source channel in the asset. Importers
	/// may default mono to (0,0,0) and stereo to (-1,0,0)/(+1,0,0).
	/// </summary>
	public List<Vector3> SourceChannelPositions { get; } = [];
}
