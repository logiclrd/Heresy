using System;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;

namespace Heresy.Core.Samples;

/// <summary>
/// Immutable audio/encoding ownership for one Sample in an authoring
/// checkpoint. Capturing and restoring share the exact decoded and encoded
/// buffers; no file or codec work is performed. Sample metadata belongs to
/// the enclosing song/editor checkpoint, not this payload.
/// </summary>
public sealed class SampleHistoryPayload
{
    private SampleHistoryPayload(ObjectId id, SamplePcmData pcm, PendingSampleAsset encoding,
        SamplePlacementEdit? authoredPlacement, ExternalAssetReference? observedAsset,
        SampleStoragePlacement? observedPlacement)
    {
        Id = id;
        Pcm = pcm;
        Encoding = encoding;
        AuthoredPlacement = authoredPlacement;
        ObservedAsset = observedAsset;
        ObservedPlacement = observedPlacement;
    }

    public ObjectId Id { get; }
    public SamplePcmData Pcm { get; }
    public PendingSampleAsset Encoding { get; }

    /// <summary>History identity of the last explicit Move, independent
    /// of the incidental path and encoding currently materialized.</summary>
    public SamplePlacementEdit? AuthoredPlacement { get; }

    /// <summary>Historical persisted reference, if any. Not verified or
    /// installed during materialization.</summary>
    public ExternalAssetReference? ObservedAsset { get; }

    /// <summary>Workspace-relative owned location or absolute external
    /// location, when capture knows the unpacked workspace context.</summary>
    public SampleStoragePlacement? ObservedPlacement { get; }

    public bool CrossesPlacementBoundary(SampleHistoryPayload other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Id != other.Id)
            throw new ArgumentException("Placement comparison requires the same Sample identity.", nameof(other));
        return AuthoredPlacement != other.AuthoredPlacement;
    }

    public static SampleHistoryPayload Capture(SampleDefinition sample, string? manifestPath = null)
    {
        ArgumentNullException.ThrowIfNull(sample);
        SamplePcmData pcm = sample.PcmData
            ?? throw new InvalidOperationException(
                $"Sample '{sample.Name}' ({sample.Id}) has no decoded PCM.");
        PendingSampleAsset encoding = sample.RetainedEncoding ?? sample.PendingAsset
            ?? throw new InvalidOperationException(
                $"Sample '{sample.Name}' ({sample.Id}) has no retained encoding for history.");
        ExternalAssetReference? observed = sample.PendingAsset is null ? sample.Asset : null;
        SampleStoragePlacement? location = observed is not null && manifestPath is not null
            && SongDocumentStorage.IsJsonPath(manifestPath)
            ? SampleStoragePlacement.FromPath(manifestPath, observed.FullPath) : null;
        return new SampleHistoryPayload(sample.Id, pcm, encoding,
            sample.AuthoredPlacement, observed, location);
    }

    /// <summary>
    /// Restore the exact historical audio into a detached Sample definition
    /// of the same identity. Treat it as song-owned pending bytes: an older
    /// external path/archive entry may no longer contain this encoding.
    /// This never overwrites the filesystem or the checkpoint's buffers.
    /// </summary>
    public void RestoreInto(SampleDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Id != Id)
            throw new ArgumentException(
                "Cannot restore a Sample payload into a different object identity.",
                nameof(target));
        target.SetImportedData(Pcm, Encoding);
        target.AuthoredPlacement = AuthoredPlacement;
    }
}
