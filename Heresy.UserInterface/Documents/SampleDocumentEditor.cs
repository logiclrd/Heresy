using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

namespace Heresy.UserInterface.Documents;

public enum SampleImportMode
{
	Copy,
	Link,
}

public sealed record SongSampleImportSource(
	string Path,
	SongDocument Document,
	IReadOnlyList<SampleDefinition> Samples);

/// <summary>
/// Framework-independent sample authoring operations used by the Avalonia UI.
/// Both import modes decode and retain immutable encoded bytes. Copy is
/// the default; Link explicitly retains a local external dependency.
/// </summary>
public static class SampleDocumentEditor
{
	public static SampleDefinition Import(
		DocumentWorkspace workspace,
		string assetPath,
		string? name = null,
		SongTreeFolder? destinationFolder = null,
		SampleImportMode mode = SampleImportMode.Copy)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
		if (mode is not (SampleImportMode.Copy or SampleImportMode.Link))
			throw new ArgumentOutOfRangeException(nameof(mode));
		SongDocument document = workspace.Document;
		string? manifestPath = workspace.FilePath;
		uint revision = document.DocumentRevision;

		string fullAssetPath = Path.GetFullPath(assetPath);
		if (!File.Exists(fullAssetPath))
			throw new FileNotFoundException("The sample asset does not exist.", fullAssetPath);

		string sampleName = string.IsNullOrWhiteSpace(name)
			? Path.GetFileNameWithoutExtension(fullAssetPath)
			: name.Trim();
		if (string.IsNullOrWhiteSpace(sampleName))
			sampleName = Path.GetFileName(fullAssetPath);

		SongTreeFolder folder = document.ResolveObjectDestination(
			SongTreeSection.Samples, destinationFolder);
		if (mode == SampleImportMode.Link
			&& (SongDocumentStorage.IsPackagePath(fullAssetPath)
				|| SongDocumentStorage.IsJsonPath(fullAssetPath)))
			throw new InvalidOperationException("Add As Link requires a local audio file, not a Heresy song.");

		// Decode before publishing or advancing the ID cursor. The existing
		// object-import transaction validates placement and rolls back on
		// failure, and emits one authoring/audio revision on success.
		ObjectId id = document.NextUnallocatedObjectId;
		if (id.IsNone)
			throw new InvalidOperationException("Object IDs are exhausted.");
		SampleDefinition sample = mode == SampleImportMode.Link
			? SampleDefinition.CreateLinked(id, sampleName, fullAssetPath)
			: SampleDefinition.CreateImported(id, sampleName,
				Path.GetFileName(fullAssetPath), File.ReadAllBytes(fullAssetPath));
		// Keep the same implicit source-channel positions for both modes;
		// the playback layer supplies the established channel defaults.
		document.CommitImportedObjects([sample], id, current =>
			ReferenceEquals(workspace.Document, current)
			&& current.DocumentRevision == revision
			&& workspace.FilePath == manifestPath,
			[new SongImportTreePlacement(folder)]);
		return sample;
	}

	public static SongSampleImportSource LoadImportSource(
		string songPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(songPath);
		string fullPath = Path.GetFullPath(songPath);
		SongDocument document =
			SongDocumentStorage.Load(fullPath);
		SampleDefinition[] samples =
			document.Objects
				.OrderBy(pair => pair.Key.Value)
				.Select(pair => pair.Value)
				.OfType<SampleDefinition>()
				.ToArray();
		return new SongSampleImportSource(
			fullPath,
			document,
			samples);
	}

	public static IReadOnlyList<SampleDefinition> ImportFromSong(
		DocumentWorkspace workspace,
		SongSampleImportSource source,
		IEnumerable<ObjectId> sampleIds,
		SongTreeFolder? destinationFolder = null)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(sampleIds);

		workspace.Document.ResolveObjectDestination(
			SongTreeSection.Samples, destinationFolder);
		HashSet<ObjectId> selected = new(sampleIds);
		List<SampleDefinition> imported = [];
		foreach (SampleDefinition sample in source.Samples)
		{
			if (!selected.Contains(sample.Id))
				continue;

			(byte[] Encoded, string FileName) encoding =
				ReadEncodedRepresentation(sample);
			ObjectId id = workspace.Document.AllocateObjectId();
			SampleDefinition copy =
				SampleDefinition.CreateImportedCopy(
					id,
					sample,
					encoding.FileName,
					encoding.Encoded);
			workspace.Document.Add(copy, affectsAudio: true,
				destinationFolder: destinationFolder);
			imported.Add(copy);
		}

		return imported;
	}

	private static (byte[] Encoded, string FileName) ReadEncodedRepresentation(
		SampleDefinition sample)
	{
		if (sample.PendingAsset is PendingSampleAsset pending)
		{
			return (
				pending.Bytes.ToArray(),
				pending.FileName);
		}

		ExternalAssetReference asset =
			sample.Asset
				?? throw new InvalidOperationException(
					$"Sample '{sample.Name}' ({sample.Id}) has no encoded representation to import.");
		// Cross-song imports always copy the already hydrated snapshot;
		// never attach the importing song to the source song's link.
		if (asset.IsLinked)
		{
			PendingSampleAsset linkedEncoding = SampleHistoryPayload.Capture(sample).Encoding;
			return (linkedEncoding.Bytes.ToArray(), linkedEncoding.FileName);
		}
		using Stream source =
			ExternalAssetIntegrity.OpenRead(asset);
		using MemoryStream destination = new();
		source.CopyTo(destination);
		string fileName = Path.GetFileName(asset.FullPath);
		if (string.IsNullOrWhiteSpace(fileName))
			fileName = $"sample-{sample.Id.Value}.bin";
		return (
			destination.ToArray(),
			fileName);
	}

	public static ExternalAssetCheck CheckAsset(
		DocumentWorkspace workspace,
		SampleDefinition sample)
	{
		ValidateSample(workspace, sample);
		if (sample.Asset is ExternalAssetReference asset)
			return ExternalAssetIntegrity.Check(asset);

		PendingSampleAsset pending =
			sample.PendingAsset
				?? throw new InvalidOperationException(
					"The sample has no persisted or pending encoded representation.");
		return new ExternalAssetCheck(
			ExternalAssetStatus.Pending,
			"(pending song asset)",
			pending.Sha256,
			pending.Sha256);
	}

	public static void UpdateMetadata(
		DocumentWorkspace workspace,
		SampleDefinition sample,
		SampleLoop loop)
	{
		ValidateSample(workspace, sample);
		ValidateLoop(sample, loop);
		if (sample.Loop == loop)
			return;

		sample.Loop = loop;
		workspace.Document.MarkChanged(affectsAudio: true);
	}

	public static void UpdateRegion(DocumentWorkspace workspace, SampleDefinition sample, SampleRegion region)
	{
		ValidateSample(workspace, sample);
		if (sample.Region == region) return;
		long count = sample.PcmData?.FrameCount ?? 0;
		var resolved = region.Resolve(count);
		if (region != default && (region.StartFrame != resolved.StartFrame
			|| (region.EndFrameExclusive.HasValue && region.EndFrameExclusive != resolved.EndFrameExclusive)
			|| resolved.EndFrameExclusive <= resolved.StartFrame))
			throw new ArgumentException("Sample region must contain at least one frame within the decoded PCM.");
		sample.Region = region;
		workspace.Document.MarkChanged(affectsAudio: true);
	}

	internal static SampleReplacementResult Trim(DocumentWorkspace workspace, SampleDefinition sample,
		string? savePath = null, JsonAssetPathMode? mode = null, IReadOnlySet<ObjectId>? approvedExternalCopies = null)
	{
		ValidateSample(workspace, sample);
		return workspace.ReplaceSampleAsset(sample, detached => detached.TrimToRegion(), savePath, mode, approvedExternalCopies);
	}

	internal static SampleReplacementResult ConvertSample(DocumentWorkspace workspace, SampleDefinition sample,
		SampleConversionCandidate candidate, string? savePath = null,
		JsonAssetPathMode? mode = null, IReadOnlySet<ObjectId>? approvedExternalCopies = null)
	{
		ValidateSample(workspace, sample);
		return workspace.ReplaceSampleAsset(sample, detached => detached.ApplyConversion(candidate), savePath, mode, approvedExternalCopies);
	}

	internal static void ValidateLoop(SampleDefinition sample, SampleLoop loop)
	{
		ArgumentNullException.ThrowIfNull(loop);
		if (loop.Mode != SampleLoopMode.None
			&& sample.PcmData is SamplePcmData pcm)
		{
			if (pcm.FrameCount == 0
				|| loop.StartFrame >= pcm.FrameCount
				|| loop.EndFrameExclusive > pcm.FrameCount)
			{
				throw new ArgumentException(
					"An active sample loop must lie entirely within the decoded sample PCM.",
					nameof(loop));
			}
		}

	}

	public static void RefreshHash(
		DocumentWorkspace workspace,
		SampleDefinition sample)
	{
		ValidateSample(workspace, sample);
		if (sample.Asset is not ExternalAssetReference asset)
			return;

		byte[] encoded;
		using (Stream source =
			ExternalAssetIntegrity.OpenRead(asset))
		using (MemoryStream destination = new())
		{
			source.CopyTo(destination);
			encoded = destination.ToArray();
		}
		ExternalAssetReference refreshed =
			asset with
			{
				Sha256 =
					Convert.ToHexString(
						System.Security.Cryptography.SHA256.HashData(encoded))
						.ToLowerInvariant(),
			};
		sample.ReloadPersistedEncoding(
			refreshed,
			encoded);
		workspace.Document.MarkChanged(affectsAudio: true);
	}

	public static void Relink(
		DocumentWorkspace workspace,
		SampleDefinition sample,
		string assetPath)
	{
		ValidateSample(workspace, sample);
		ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);

		string fullAssetPath = Path.GetFullPath(assetPath);
		if (!File.Exists(fullAssetPath))
			throw new FileNotFoundException("The sample asset does not exist.", fullAssetPath);

		byte[] encoded = File.ReadAllBytes(fullAssetPath);
		if (sample.Asset?.IsLinked == true)
			sample.RelinkExternalEncoding(fullAssetPath, encoded);
		else
			sample.ReplaceImportedEncoding(Path.GetFileName(fullAssetPath), encoded);
		workspace.Document.MarkChanged(affectsAudio: true);
	}

	private static void ValidateSample(
		DocumentWorkspace workspace,
		SampleDefinition sample)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentNullException.ThrowIfNull(sample);

		if (!workspace.Document.TryGet(sample.Id, out SongObject? existing)
			|| !ReferenceEquals(existing, sample))
		{
			throw new InvalidOperationException(
				"The sample is not part of the active song document.");
		}
	}
}
