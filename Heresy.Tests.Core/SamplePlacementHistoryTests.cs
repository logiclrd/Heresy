using System;
using System.IO;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SamplePlacementHistoryTests
{
    [Test]
    public void OwnedSuffixRebasesWithoutChangingPlacementIdentity()
    {
        using var tree = new TemporarySong();
        string second = Path.Combine(tree.Root, "nested", "other.hm.json");
        string oldLocation = Path.Combine(tree.Layout.OwnedDirectory, "drums", "tone.wav");
        string newLocation = Path.Combine(second + ".pcm", "drums", "tone.wav");
        var oldPlacement = SampleStoragePlacement.FromPath(tree.Layout.ManifestPath, oldLocation);
        var newPlacement = SampleStoragePlacement.FromPath(second, newLocation);
        Assert.That(oldPlacement.IsOwnedRelative, Is.True);
        Assert.That(oldPlacement.Path, Is.EqualTo(Path.Combine("drums", "tone.wav")));
        Assert.That(oldPlacement.Resolve(second), Is.EqualTo(newLocation));
        Assert.That(newPlacement, Is.EqualTo(oldPlacement));
        Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.Empty);
    }

    [TestCase("external")]
    [TestCase("pcm")]
    [TestCase("song.hm.json.pcm-other")]
    public void NonOwnedLocationsRetainAbsoluteSpelling(string directory)
    {
        using var tree = new TemporarySong();
        string asset = Path.Combine(tree.Root, directory, "tone.wav");
        var location = SampleStoragePlacement.FromPath(tree.Layout.ManifestPath, asset);
        Assert.That(location.IsOwnedRelative, Is.False);
        Assert.That(location.Path, Is.EqualTo(asset));
        Assert.That(location.Resolve(Path.Combine(tree.Root, "other", "new.hm.json")), Is.EqualTo(asset));
    }

    [Test]
    public void OrdinarySaveAndSaveAsRefreshObservedLocationWithoutAuthoredTransition()
    {
        using var tree = new TemporarySong();
        var before = tree.Snapshot();
        Assert.That(before.GetSamplePayload(tree.Sample.Id).ObservedAsset, Is.Null);
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var saved = tree.Snapshot();
        var payload = saved.GetSamplePayload(tree.Sample.Id);
        Assert.That(payload.ObservedAsset, Is.SameAs(tree.Sample.Asset));
        Assert.That(payload.ObservedPlacement!.IsOwnedRelative, Is.True);
        Assert.That(payload.AuthoredPlacement, Is.Null);
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, saved), Is.True);
        Assert.That(before.PlacementTransitionsTo(saved), Is.Empty);

        string next = Path.Combine(tree.Root, "new.hm.json");
        SongDocumentStorage.Save(next, tree.Document, sourceManifestPath: tree.Layout.ManifestPath);
        var after = SongHistorySnapshot.Capture(tree.Document, manifestPath: next);
        Assert.That(after.GetSamplePayload(tree.Sample.Id).ObservedAsset, Is.Not.EqualTo(payload.ObservedAsset));
        Assert.That(after.GetSamplePayload(tree.Sample.Id).ObservedPlacement, Is.EqualTo(payload.ObservedPlacement));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(saved, after), Is.True);
        Assert.That(saved.PlacementTransitionsTo(after), Is.Empty);
    }

    [Test]
    public void AuthoredPlacementIsHistoryIdentityButNotEncodedContentIdentity()
    {
        using var tree = new TemporarySong();
        var before = tree.Snapshot();
        tree.Sample.RecordAuthoredPlacement(tree.Location("new.wav"));
        var after = tree.Snapshot();
        Assert.That(after.SavedContent, Is.EqualTo(before.SavedContent));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, after), Is.False);
        Assert.That(before.PlacementTransitionsTo(after), Is.EqualTo(new[] { tree.Sample.Id }));
        Assert.That(after.PlacementTransitionsTo(before), Is.EqualTo(new[] { tree.Sample.Id }));
        Assert.That(after.GetSamplePayload(tree.Sample.Id).Pcm, Is.SameAs(before.GetSamplePayload(tree.Sample.Id).Pcm));
        Assert.That(after.GetSamplePayload(tree.Sample.Id).Encoding, Is.SameAs(before.GetSamplePayload(tree.Sample.Id).Encoding));
    }

    [Test]
    public void MaterializationRestoresAuthoredPlacementButNeverTrustsHistoricalAsset()
    {
        using var tree = new TemporarySong();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        tree.Sample.RecordAuthoredPlacement(tree.Location("tone.wav"));
        var captured = tree.Snapshot();
        var oldPayload = captured.GetSamplePayload(tree.Sample.Id);
        File.Delete(tree.Sample.Asset!.FullPath);
        var restored = (SampleDefinition)captured.Materialize().Objects[tree.Sample.Id];
        Assert.That(restored.Asset, Is.Null);
        Assert.That(restored.PendingAsset, Is.SameAs(oldPayload.Encoding));
        Assert.That(restored.PcmData, Is.SameAs(oldPayload.Pcm));
        Assert.That(restored.AuthoredPlacement, Is.EqualTo(oldPayload.AuthoredPlacement));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(captured,
            SongHistorySnapshot.Capture(captured.Materialize())), Is.True);
        Assert.That(File.Exists(oldPayload.ObservedAsset!.FullPath), Is.False);
    }

    [Test]
    public void OrdinaryEncodingEditAndMetadataEditDoNotCreateMoveBoundary()
    {
        using var tree = new TemporarySong();
        tree.Sample.RecordAuthoredPlacement(tree.Location("new.wav"));
        var before = tree.Snapshot();
        tree.Sample.SetImportedData(new SamplePcmData(8000, 1, [1f]), new PendingSampleAsset("other.wav", [2]));
        tree.Sample.Name = "Renamed";
        var after = tree.Snapshot();
        Assert.That(before.PlacementTransitionsTo(after), Is.Empty);
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, after), Is.False);
        Assert.That(after.GetSamplePayload(tree.Sample.Id).AuthoredPlacement,
            Is.EqualTo(before.GetSamplePayload(tree.Sample.Id).AuthoredPlacement));
    }

    [Test]
    public void CreationAndDeletionAreNotPlacementTransitions()
    {
        using var tree = new TemporarySong();
        tree.Sample.RecordAuthoredPlacement(tree.Location("new.wav"));
        var before = tree.Snapshot();
        tree.Document.Remove(tree.Sample.Id);
        var after = tree.Snapshot();
        Assert.That(before.PlacementTransitionsTo(after), Is.Empty);
        Assert.That(after.PlacementTransitionsTo(before), Is.Empty);
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, after), Is.False);
    }

    [Test]
    public void TransitionInventoryIsOrderedAndExcludesUnchangedSamples()
    {
        using var tree = new TemporarySong();
        var second = tree.Add();
        var third = tree.Add();
        var before = tree.Snapshot();
        third.RecordAuthoredPlacement(tree.Location("three.wav"));
        tree.Sample.RecordAuthoredPlacement(tree.Location("one.wav"));
        var after = tree.Snapshot();
        Assert.That(before.PlacementTransitionsTo(after), Is.EqualTo(new[] { tree.Sample.Id, third.Id }));
        Assert.That(after.GetSamplePayload(second.Id).AuthoredPlacement, Is.Null);
    }

    [Test]
    public void CaptureWithoutUnpackedContextDoesNotInferOwnedLocation()
    {
        using var tree = new TemporarySong();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var payload = SampleHistoryPayload.Capture(tree.Sample);
        Assert.That(payload.ObservedAsset, Is.SameAs(tree.Sample.Asset));
        Assert.That(payload.ObservedPlacement, Is.Null);
    }

    [Test]
    public void PayloadBoundaryComparisonRefusesDifferentObjectIdentities()
    {
        using var tree = new TemporarySong();
        var other = tree.Add();
        Assert.Throws<ArgumentException>(() =>
            SampleHistoryPayload.Capture(tree.Sample).CrossesPlacementBoundary(SampleHistoryPayload.Capture(other)));
    }

    [Test]
    public void LaterMoveToPreviouslyChosenLocationIsStillADistinctBoundary()
    {
        using var tree = new TemporarySong();
        var location = tree.Location("new.wav");
        tree.Sample.RecordAuthoredPlacement(location);
        var first = tree.Snapshot();
        // A normal replacement can alter the incidental persisted filename.
        tree.Sample.SetImportedData(new SamplePcmData(8000, 1, [0f]), new PendingSampleAsset("different.wav", [1]));
        var ordinary = tree.Snapshot();
        Assert.That(first.PlacementTransitionsTo(ordinary), Is.Empty);
        tree.Sample.RecordAuthoredPlacement(location);
        var second = tree.Snapshot();
        Assert.That(first.GetSamplePayload(tree.Sample.Id).AuthoredPlacement!.Destination,
            Is.EqualTo(second.GetSamplePayload(tree.Sample.Id).AuthoredPlacement!.Destination));
        Assert.That(ordinary.PlacementTransitionsTo(second), Is.EqualTo(new[] { tree.Sample.Id }));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(first, second), Is.False);
    }

    [Test]
    public void SavedBaselineIncludesExplicitPlacementButNotIncidentalPaths()
    {
        using var tree = new TemporarySong();
        var original = tree.Snapshot();
        var baseline = new SongSavedBaseline(original.SavedContent, Placement: original.SavedPlacement);
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var saved = tree.Snapshot();
        Assert.That(baseline.IsModified(saved.SavedContent, saved.SavedPlacement), Is.False);

        tree.Sample.RecordAuthoredPlacement(tree.Location("new.wav"));
        var moved = tree.Snapshot();
        Assert.That(moved.SavedContent, Is.EqualTo(saved.SavedContent));
        Assert.That(baseline.IsModified(moved.SavedContent, moved.SavedPlacement), Is.True);
        var movedBaseline = new SongSavedBaseline(moved.SavedContent, Placement: moved.SavedPlacement);
        Assert.That(movedBaseline.IsModified(moved.SavedContent, moved.SavedPlacement), Is.False);
        Assert.That(movedBaseline.IsModified(saved.SavedContent, saved.SavedPlacement), Is.True);
        Assert.That(SongPlacementIdentity.Capture(moved.Materialize()), Is.EqualTo(moved.SavedPlacement));
        var recovery = movedBaseline with { RequiresRecoverySave = true };
        Assert.That(recovery.IsModified(moved.SavedContent, moved.SavedPlacement), Is.True);
    }

    [Test]
    public void RefreshObservedLocationPreservesUnrelatedHistoricalEditsAndBuffers()
    {
        using var tree = new TemporarySong();
        var before = tree.Snapshot();
        var original = before.GetSamplePayload(tree.Sample.Id);
        tree.Sample.Name = "Unrecorded name";
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var refreshed = before.WithObservedLocationsFrom(tree.Document, tree.Layout.ManifestPath);
        var payload = refreshed.GetSamplePayload(tree.Sample.Id);
        Assert.That(payload.ObservedAsset, Is.SameAs(tree.Sample.Asset));
        Assert.That(payload.ObservedPlacement, Is.EqualTo(tree.Location("tone.wav")));
        Assert.That(payload.Pcm, Is.SameAs(original.Pcm));
        Assert.That(payload.Encoding, Is.SameAs(original.Encoding));
        Assert.That(original.ObservedAsset, Is.Null);
        Assert.That(refreshed.SavedContent, Is.EqualTo(before.SavedContent));
        Assert.That(refreshed.SavedPlacement, Is.EqualTo(before.SavedPlacement));
        Assert.That(refreshed.Materialize().Objects[tree.Sample.Id].Name, Is.EqualTo("Tone"));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, refreshed), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IncompatibleCurrentStateCannotReplaceHistoricalLocation(bool placementChanged)
    {
        using var tree = new TemporarySong();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var before = tree.Snapshot();
        if (placementChanged)
            tree.Sample.RecordAuthoredPlacement(tree.Location("new.wav"));
        else
        {
            tree.Sample.SetImportedData(new SamplePcmData(8000, 1, [1f]), new PendingSampleAsset("new.wav", [2]));
            SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        }
        Assert.That(before.WithObservedLocationsFrom(tree.Document, tree.Layout.ManifestPath), Is.SameAs(before));
        var restored = (SampleDefinition)before.Materialize(tree.Document).Objects[tree.Sample.Id];
        Assert.That(restored.Asset, Is.Null);
        Assert.That(restored.PendingAsset, Is.SameAs(before.GetSamplePayload(tree.Sample.Id).Encoding));
    }

    [Test]
    public void CompatibleCurrentReferenceIsCarriedWithoutDiskAccessAfterSaveAs()
    {
        using var tree = new TemporarySong();
        var before = tree.Snapshot();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        string next = Path.Combine(tree.Root, "next.hm.json");
        SongDocumentStorage.Save(next, tree.Document, sourceManifestPath: tree.Layout.ManifestPath);
        var currentAsset = tree.Sample.Asset!;
        File.Delete(currentAsset.FullPath);
        var restored = (SampleDefinition)before.Materialize(tree.Document).Objects[tree.Sample.Id];
        Assert.That(restored.Asset, Is.SameAs(currentAsset));
        Assert.That(restored.PendingAsset, Is.Null);
        Assert.That(restored.PcmData, Is.SameAs(before.GetSamplePayload(tree.Sample.Id).Pcm));
        Assert.That(File.Exists(currentAsset.FullPath), Is.False);
        // Carrying the current reference is not acceptance of stale bytes.
        Assert.That(() => SongDocumentStorage.Save(next, before.Materialize(tree.Document)), Throws.Exception);
    }

    [Test]
    public void DetachedHistoricalEncodingUsesLiveOriginalOnlyForRetirement()
    {
        using var tree = new TemporarySong();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var before = tree.Snapshot();
        string original = tree.Sample.Asset!.FullPath;
        tree.Sample.SetImportedData(new SamplePcmData(8000, 1, [1f]), new PendingSampleAsset("replacement.wav", [2]));
        string destination = tree.Location("moved.wav").Resolve(tree.Layout.ManifestPath);
        Assert.That(SampleHistoryPersistence.Move(tree.Layout.ManifestPath, tree.Document, tree.Sample,
            destination, JsonAssetPathMode.Relative, out _), Is.True);
        var current = tree.Snapshot();
        var restored = before.Materialize(tree.Document);
        var target = (SampleDefinition)restored.Objects[tree.Sample.Id];
        Assert.That(target.Asset, Is.Null);
        var result = SampleHistoryPersistence.CommitCore(tree.Layout.ManifestPath, tree.Document,
            restored, before, current.PlacementTransitionsTo(before), JsonAssetPathMode.Relative);
        Assert.That(result.Committed, Is.True);
        Assert.That(target.Asset!.FullPath, Is.EqualTo(original));
        Assert.That(target.PcmData, Is.SameAs(before.GetSamplePayload(tree.Sample.Id).Pcm));
        Assert.That(File.ReadAllBytes(original), Is.EqualTo(new byte[] { 1 }));
        Assert.That(tree.Sample.Asset!.FullPath, Is.EqualTo(destination));
        Assert.That(tree.Sample.PcmData!.GetSample(0, 0), Is.EqualTo(1f));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            Assert.That(File.Exists(destination), Is.False);
    }

    [Test]
    public void AutomaticHistoricalDestinationUsesOrdinaryCollisionAllocation()
    {
        using var tree = new TemporarySong();
        var before = tree.Snapshot();
        // Establish a manifest without materializing this pending Sample.
        SongDocumentStorage.Save(tree.Layout.ManifestPath, new SongDocument());
        string moved = tree.Location("moved.wav").Resolve(tree.Layout.ManifestPath);
        Assert.That(SampleHistoryPersistence.Move(tree.Layout.ManifestPath, tree.Document, tree.Sample,
            moved, JsonAssetPathMode.Relative, out _), Is.True);
        var current = tree.Snapshot();
        string occupied = tree.Location("tone.wav").Resolve(tree.Layout.ManifestPath);
        File.WriteAllBytes(occupied, [9]);
        var restored = before.Materialize(tree.Document);
        var result = SampleHistoryPersistence.CommitCore(tree.Layout.ManifestPath, tree.Document, restored,
            before, current.PlacementTransitionsTo(before), JsonAssetPathMode.Relative);
        Assert.That(result.Committed, Is.True);
        Assert.That(((SampleDefinition)restored.Objects[tree.Sample.Id]).Asset!.FullPath,
            Is.EqualTo(tree.Location("tone-2.wav").Resolve(tree.Layout.ManifestPath)));
        Assert.That(File.ReadAllBytes(occupied), Is.EqualTo(new byte[] { 9 }));
    }

    [Test]
    public void DetachedReplayReevaluatesRetirementWarningAfterCommit()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Ignore("Native retirement backend required.");
        using var tree = new TemporarySong();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var before = tree.Snapshot();
        string destination = tree.Location("moved.wav").Resolve(tree.Layout.ManifestPath);
        Assert.That(SampleHistoryPersistence.Move(tree.Layout.ManifestPath, tree.Document, tree.Sample,
            destination, JsonAssetPathMode.Relative, out _), Is.True);
        var current = tree.Snapshot();
        var restored = before.Materialize(tree.Document);
        var result = SampleHistoryPersistence.CommitCore(tree.Layout.ManifestPath, tree.Document,
            restored, before, current.PlacementTransitionsTo(before), JsonAssetPathMode.Relative,
            createHardLinkForTesting: (_, _, _) => new(NativeStorageStatus.CrossDevice),
            deleteForTesting: _ => new(NativeStorageStatus.AccessDenied, Diagnostic: "Injected refusal."));
        Assert.That(result.Committed, Is.True);
        var warnings = SampleHistoryPersistence.Warnings(result);
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0].OriginalPath, Is.EqualTo(destination));
        Assert.That(warnings[0].Diagnostic, Does.Contain("Injected refusal"));
        Assert.That(File.Exists(destination), Is.True);
        Assert.That(((SampleDefinition)restored.Objects[tree.Sample.Id]).Asset!.FullPath,
            Is.EqualTo(before.GetSamplePayload(tree.Sample.Id).ObservedAsset!.FullPath));
    }

    [Test]
    public void CoalescedCreationMoveIsDirectedEdgeButOrdinaryDeletionIsNot()
    {
        using var tree = new TemporarySong();
        var empty = SongHistorySnapshot.Capture(new SongDocument());
        var pending = tree.Snapshot();
        Assert.That(empty.PlacementEditsTo(pending), Is.Empty);
        tree.Sample.RecordAuthoredPlacement(tree.Location("new.wav"));
        var moved = tree.Snapshot();
        Assert.That(empty.PlacementEditsTo(moved), Is.EqualTo(new[] { tree.Sample.Id }));
        Assert.That(moved.PlacementEditsTo(empty), Is.Empty);
        Assert.That(pending.PlacementEditsTo(moved), Is.EqualTo(new[] { tree.Sample.Id }));
        Assert.That(moved.PlacementEditsTo(pending), Is.EqualTo(new[] { tree.Sample.Id }));
    }

    [Test]
    public void PackedMetadataRefreshDoesNotDiscardPreviousUnpackedHint()
    {
        using var tree = new TemporarySong();
        SongDocumentStorage.Save(tree.Layout.ManifestPath, tree.Document);
        var before = tree.Snapshot();
        string package = Path.Combine(tree.Root, "song.hm");
        SongDocumentStorage.Save(package, tree.Document, sourceManifestPath: tree.Layout.ManifestPath);
        var packed = before.WithObservedLocationsFrom(tree.Document, package);
        Assert.That(packed.GetSamplePayload(tree.Sample.Id).ObservedPlacement,
            Is.EqualTo(before.GetSamplePayload(tree.Sample.Id).ObservedPlacement));
        Assert.That(packed.GetSamplePayload(tree.Sample.Id).ObservedAsset, Is.SameAs(tree.Sample.Asset));
        Assert.That(SongHistorySnapshot.HistoryComparer.Equals(before, packed), Is.True);
    }

    private sealed class TemporarySong : IDisposable
    {
        public TemporarySong()
        {
            Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
                "heresy-placement-history-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Layout = new(Path.Combine(Root, "song.hm.json"));
            Sample = Add();
        }

        public string Root { get; }
        public UnpackedSampleStorageLayout Layout { get; }
        public SongDocument Document { get; } = new();
        public SampleDefinition Sample { get; }

        public SampleDefinition Add()
        {
            var sample = new SampleDefinition(Document.AllocateObjectId(), "Tone",
                new ExternalAssetReference(Path.Combine(Root, "tone.wav")));
            sample.SetImportedData(new SamplePcmData(8000, 1, [0f]), new PendingSampleAsset("tone.wav", [1]));
            Document.Add(sample);
            return sample;
        }

        public SongHistorySnapshot Snapshot() => SongHistorySnapshot.Capture(Document, manifestPath: Layout.ManifestPath);
        public SampleStoragePlacement Location(string name)
            => SampleStoragePlacement.FromPath(Layout.ManifestPath, Path.Combine(Layout.OwnedDirectory, name));
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
