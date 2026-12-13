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
        SampleStoragePlacement? observedPlacement, Guid? linkedSourceEditId)
    {
        Id = id;
        Pcm = pcm;
        Encoding = encoding;
        AuthoredPlacement = authoredPlacement;
        ObservedAsset = observedAsset;
        ObservedPlacement = observedPlacement;
        LinkedSourceEditId = linkedSourceEditId;
    }

    public ObjectId Id { get; }
    public SamplePcmData Pcm { get; }
    public PendingSampleAsset Encoding { get; }

    /// <summary>History identity of the last explicit Move, independent
    /// of the incidental path and encoding currently materialized.</summary>
    public SamplePlacementEdit? AuthoredPlacement { get; }

    /// <summary>Historical persisted reference, if any. Only explicit
    /// links may be restored without a compatible live reference.</summary>
    public ExternalAssetReference? ObservedAsset { get; }

    /// <summary>Workspace-relative owned location or absolute external
    /// location, when capture knows the unpacked workspace context.</summary>
    public SampleStoragePlacement? ObservedPlacement { get; }

    internal Guid? LinkedSourceEditId { get; }

    public bool HasSameLinkedSourceEdit(SampleHistoryPayload other)
        => LinkedSourceEditId == other.LinkedSourceEditId;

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
        SampleStoragePlacement? location = ObserveLocation(observed, manifestPath);
        return new SampleHistoryPayload(sample.Id, pcm, encoding,
            sample.AuthoredPlacement, observed, location, sample.LinkedSourceEditId);
    }

    private static SampleStoragePlacement? ObserveLocation(ExternalAssetReference? asset, string? manifestPath)
    {
        if (asset is null || manifestPath is null || !SongDocumentStorage.IsJsonPath(manifestPath))
            return null;
        // Synthetic archive paths or noncanonical legacy spellings may not
        // admit a normalized unpacked location. Keep the raw historical
        // reference without turning a metadata capture into a load failure.
        // An explicit link is never a workspace-relative owned location.
        if (asset.IsLinked)
            return null;
        try { return SampleStoragePlacement.FromPath(manifestPath, asset.FullPath); }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (System.IO.PathTooLongException) { return null; }
    }

    private bool HasCompatibleCurrentAsset(SampleDefinition current)
        => current.Id == Id && current.AuthoredPlacement == AuthoredPlacement
            && current.LinkedSourceEditId == LinkedSourceEditId
            && current.PendingAsset is null && current.Asset is not null
            && current.RetainedEncoding is PendingSampleAsset retained
            && string.Equals(retained.Sha256, Encoding.Sha256, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(current.Asset.Sha256)
                || string.Equals(current.Asset.Sha256, Encoding.Sha256, StringComparison.OrdinalIgnoreCase))
            && current.PcmData is SamplePcmData pcm && Pcm.HasSameAudio(pcm);

    internal SampleHistoryPayload WithObservedLocationFrom(SampleDefinition current, string? manifestPath)
    {
        if (!HasCompatibleCurrentAsset(current))
            return this;
        // A packed representation has no unpacked pathname to observe.
        // Preserve the prior logical hint while refreshing the actual
        // archive reference; never treat an archive entry as a local path.
        var location = manifestPath is not null && SongDocumentStorage.IsPackagePath(manifestPath)
            ? ObservedPlacement : ObserveLocation(current.Asset, manifestPath);
        if (ObservedAsset == current.Asset && ObservedPlacement == location)
            return this;
        return new(Id, Pcm, Encoding, AuthoredPlacement, current.Asset, location, LinkedSourceEditId);
    }

    /// <summary>Only carry the current live reference, never a historical
    /// one. Ordinary replay remains I/O-free; strict Save will still check
    /// the reference against authoritative retained bytes. A different
    /// placement marker or encoding leaves the restored payload pending.</summary>
    internal void ReconcileCurrentAsset(SampleDefinition target, SampleDefinition current)
    {
        if (target.Id != Id || !HasCompatibleCurrentAsset(current))
            return;
        target.SetLoadedPcm(Pcm, current.Asset!, Encoding);
    }

    /// <summary>
    /// Restore the exact historical audio into a detached Sample definition
    /// of the same identity. Treat it as song-owned pending bytes: an older
    /// external path/archive entry may no longer contain this encoding.
    /// This never overwrites the filesystem or the checkpoint's buffers.
    /// </summary>
    public void RestoreInto(SampleDefinition target, string? manifestPath = null,
        JsonAssetPathMode? mode = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Id != Id)
            throw new ArgumentException(
                "Cannot restore a Sample payload into a different object identity.",
                nameof(target));
        // Linked checkpoints retain the declared external dependency.
        // No file is read or recreated by ordinary history replay; the next
        // save must verify the actual file against the retained encoding.
        if (ObservedAsset is { IsLinked: true } linked)
            target.SetLoadedPcm(Pcm, linked, Encoding);
        else
            target.SetImportedData(Pcm, Encoding);
        target.AuthoredPlacement = AuthoredPlacement;
        target.LinkedSourceEditId = LinkedSourceEditId;
        ConstrainToStorage(target, manifestPath, mode);
    }

    /// <summary>Historical audio is always restorable without I/O. A
    /// historical link that cannot be expressed in the current storage
    /// form becomes pending owned bytes, not a revived external dependency.
    /// Null context preserves the original detached/history API.</summary>
    internal static void ConstrainToStorage(SampleDefinition target, string? manifestPath,
        JsonAssetPathMode? mode)
    {
        if (manifestPath is null || target.Asset is not { IsLinked: true } linked)
            return;
        if (SongDocumentStorage.IsJsonPath(manifestPath)
            && SongDocumentJson.CanRepresentExternalAssetPath(manifestPath, linked.FullPath,
                mode ?? JsonAssetPathMode.Relative))
            return;
        target.SetImportedData(target.PcmData!, target.RetainedEncoding!);
    }
}
