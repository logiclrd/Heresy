using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;

namespace Heresy.Core.Persistence;

/// <summary>Known references which require preservation of the old name.
/// Null SongPath means the current song. Names may be unavailable in saved manifests.</summary>
public sealed record SampleRetainedReference(ObjectId SampleId, string? SampleName, string? SongPath);

public sealed record SampleReplacementResult(bool Committed, string? RetainedOriginalPath = null,
    string? Diagnostic = null, IReadOnlyList<SampleRetainedReference>? References = null,
    bool Uncertain = false, bool Linked = false, bool SongSaved = false);

/// <summary>Physical optimization of a single Sample. The preparation callback
/// receives a detached definition; the live graph remains unchanged until the
/// replacement encoding is ready and, for persisted assets, the full song is committed.
/// A pending owned payload requires no filesystem transaction. Callers own history barriers.</summary>
public static class SampleAssetReplacement
{
    /// <summary>Only an owned, pending payload without a persisted reference can
    /// be replaced entirely in memory.</summary>
    public static bool RequiresSongSave(SampleDefinition sample)
        => sample.Asset is not null || sample.PendingAsset is null;

    public static SampleReplacementResult Commit(string? path, SongDocument document,
        SampleDefinition sample, Func<SampleDefinition, bool> prepare,
        JsonAssetPathMode mode, string? sourceManifestPath,
        IScriptObjectReferenceAnalyzer? analyzer = null,
        IReadOnlySet<ObjectId>? approvedExternalCopies = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        if (!document.Objects.TryGetValue(sample.Id, out var obj) || !ReferenceEquals(obj, sample))
            throw new InvalidOperationException("Sample is not part of the active song.");
        string? fullPath = RequiresSongSave(sample)
            ? Path.GetFullPath(path ?? throw new InvalidOperationException("Save the song before optimizing a persisted Sample."))
            : null;
        // Replacement is not authority to overwrite the original linked file
        // merely because the detached graph no longer references it.
        if (fullPath is not null)
            LinkedSampleDestinationProtection.RequireDistinct(fullPath, document);
        var detached = SongHistorySnapshot.Capture(document, analyzer, sourceManifestPath).Materialize(document);
        var target = (SampleDefinition)detached.Objects[sample.Id];
        if (!prepare(target)) return new(false);
        if (target.PendingAsset is null || target.PcmData is null || target.Asset is not null)
            throw new InvalidOperationException("A physical replacement must prepare a new owned payload.");

        if (fullPath is null)
        {
            // The current payload exists only in memory. Publish the prepared
            // pending encoding, without saving any other edits or retiring files.
            PublishReplacement(sample, target);
            document.MarkChanged(affectsAudio: true);
            return new(true);
        }

        var original = sample.Asset;
        string? retained = original is not null && (original.IsLinked
            || !HeresyModulePath.TrySplit(original.FullPath, out _, out _)) ? original.FullPath : null;
        SampleRetirementOutcome? retirement = null;
        IReadOnlyList<SampleRetainedReference>? references = null;
        if (SongDocumentStorage.IsJsonPath(fullPath))
        {
            // Only the current unpacked workspace can authorize automatic
            // retirement. Save As, packed and explicitly linked sources cannot.
            using var publication = sourceManifestPath is not null
                && string.Equals(fullPath, Path.GetFullPath(sourceManifestPath), StringComparison.Ordinal)
                && original is { IsLinked: false }
                && !HeresyModulePath.TrySplit(original.FullPath, out _, out _)
                && File.Exists(fullPath)
                ? SampleReplacementRetirement.Prepare(new(fullPath), document, sample) : null;
            var result = UnpackedSongSave.Execute(fullPath, detached, mode, analyzer,
                sourceManifestPath, approvedExternalCopies: approvedExternalCopies, replacement: publication);
            retirement = result.Retirement;
            references = publication?.References;
        }
        else
            SongDocumentStorage.Save(fullPath, detached, mode, analyzer, sourceManifestPath, approvedExternalCopies);

        // Same live object identities, as with local Move-history replay.
        PublishReplacement(sample, target);
        foreach (SampleDefinition other in document.Objects.Values.OfType<SampleDefinition>())
            if (other.Id != sample.Id)
                other.MarkAssetPersisted(((SampleDefinition)detached.Objects[other.Id]).Asset!);
        document.PruneTombstones(detached.Tombstones.Keys.ToHashSet());
        document.RequiresManifestRepair = false;
        document.MarkChanged(affectsAudio: true);
        if (retirement?.Kind == SampleRetirementOutcomeKind.Removed) retained = null;
        return new(true, retained, retirement?.Diagnostic,
            references, retirement?.Eligibility == SampleRetirementStatus.Uncertain
                || retirement?.Kind is SampleRetirementOutcomeKind.DeferredWarning or SampleRetirementOutcomeKind.RetainedWarning,
            original?.IsLinked == true, SongSaved: true);
    }

    private static void PublishReplacement(SampleDefinition sample, SampleDefinition target)
    {
        if (target.Asset is { } asset)
            sample.SetLoadedPcm(target.PcmData!, asset, target.RetainedEncoding!);
        else
            sample.SetImportedData(target.PcmData!, target.PendingAsset!);
        sample.Region = target.Region;
        sample.Loop = target.Loop;
        sample.AuthoredPlacement = target.AuthoredPlacement;
        sample.LinkedSourceEditId = target.LinkedSourceEditId;
    }
}

/// <summary>Native retirement capability for changed encodings. Uses the same
/// reference/identity assessment as Move but never links or overwrites the
/// old encoding. No deletion until the new manifest is committed.</summary>
internal sealed class SampleReplacementRetirement : IDisposable
{
    private readonly UnpackedSampleStorageLayout _layout;
    private readonly SongDocument _source;
    private readonly SampleDefinition _sample;
    private readonly string _path;
    private readonly PendingSampleAsset _encoding;
    private readonly SampleRetirementAssessment _initial;
    private SampleRetirementAssessment _assessment;
    private readonly NativeDeletionReservation? _reservation;
    private readonly List<SampleRetainedReference> _references = new();

    private SampleReplacementRetirement(UnpackedSampleStorageLayout layout, SongDocument source,
        SampleDefinition sample, string path, PendingSampleAsset encoding,
        SampleRetirementAssessment initial, NativeDeletionReservation? reservation,
        IEnumerable<SampleRetainedReference> references)
    {
        _layout = layout; _source = source; _sample = sample; _path = path;
        _encoding = encoding; _initial = initial; _assessment = initial; _reservation = reservation;
        _references.AddRange(references);
    }

    internal IReadOnlyList<SampleRetainedReference> References
        => _references.Distinct().ToArray();

    internal static SampleReplacementRetirement Prepare(UnpackedSampleStorageLayout layout,
        SongDocument document, SampleDefinition sample)
    {
        string path = sample.Asset!.FullPath;
        var encoding = SampleHistoryPayload.Capture(sample).Encoding;
        var references = new List<SampleRetainedReference>();
        var assessment = SampleRetirementEligibility.AssessReplacement(layout, document, sample, path, references);
        NativeDeletionReservation? reservation = null;
        if (assessment.Status == SampleRetirementStatus.Eligible)
        {
            var result = NativeStorageFile.TryReserveDeletion(assessment.PhysicalPath!, assessment.Identity!.Value);
            if (result.Status == NativeStorageStatus.Success && result.Reservation is not null)
                reservation = result.Reservation;
            else
                assessment = new(SampleRetirementStatus.Uncertain, Diagnostic: $"Cannot reserve original: {result.Status}. {result.Diagnostic}");
        }
        return new(layout, document, sample, path, encoding, assessment, reservation, references);
    }

    private bool VerifyOldBytes()
        => _reservation is not null && SampleRelocationIntent.MatchesEncoding(_reservation.Path, _encoding);

    internal void RevalidateBeforeCommit(IReadOnlyList<SamplePlacement> placements)
    {
        if (_reservation is null || _assessment.Status != SampleRetirementStatus.Eligible) return;
        try
        {
            _assessment = SampleRetirementEligibility.AssessReplacement(_layout, _source, _sample, _path,
                _references, _reservation, _initial.InitialLinkCount, planned: placements);
            if (_assessment.Status == SampleRetirementStatus.Eligible && !VerifyOldBytes())
                _assessment = new(SampleRetirementStatus.Uncertain, Diagnostic: "Original encoded bytes changed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            _assessment = new(SampleRetirementStatus.Uncertain, Diagnostic: ex.Message);
        }
    }

    internal SampleRetirementOutcome RetireAfterCommit(SongDocument committed, string manifest, string committedHash)
    {
        SampleRetirementOutcome Retained(string? diagnostic = null) => new(SampleRetirementOutcomeKind.RetainedWarning,
            _path, _assessment.Status, diagnostic ?? _assessment.Diagnostic);
        if (_reservation is null || _assessment.Status != SampleRetirementStatus.Eligible)
            return new(SampleRetirementOutcomeKind.CopyOnly, _path, _assessment.Status, _assessment.Diagnostic);
        try
        {
            var target = (SampleDefinition)committed.Objects[_sample.Id];
            if (!string.Equals(StorageDirectoryAnchor.Resolve(_layout.ManifestDirectory),
                    Path.GetDirectoryName(manifest), StringComparison.Ordinal)
                || StoragePathInspector.Inspect(manifest).Status != StoragePathStatus.ExistingFileEntry
                || !string.Equals(ExternalAssetIntegrity.ComputeSha256(manifest), committedHash, StringComparison.OrdinalIgnoreCase)
                || target.Asset is null || target.Asset.FullPath == _path
                || !SampleRelocationIntent.MatchesEncoding(target.Asset.FullPath, target.RetainedEncoding!))
                return Retained("Committed manifest or replacement changed before retirement.");
            _assessment = SampleRetirementEligibility.AssessReplacement(_layout, committed, target, _path,
                _references, _reservation, _initial.InitialLinkCount, committed: true);
            if (_assessment.Status != SampleRetirementStatus.Eligible || !VerifyOldBytes())
                return Retained("Original changed or is no longer eligible for retirement. " + _assessment.Diagnostic);
            var deletion = _reservation.Delete();
            return deletion.Status == NativeStorageStatus.Success && deletion.Disposition == NativeDeletionDisposition.Removed
                ? new(SampleRetirementOutcomeKind.Removed, _path, SampleRetirementStatus.Eligible)
                : Retained($"Native retirement: {deletion.Status}, {deletion.Disposition}. {deletion.Diagnostic}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return Retained(ex.Message);
        }
    }

    public void Dispose() => _reservation?.Dispose();
}
