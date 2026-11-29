using System;
using System.IO;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleHistoryPayloadTests
{
    [Test]
    public void RepeatedCaptureAndRestoreShareImmutableBuffersWithoutChangingMetadata()
    {
        ObjectId id = new(1);
        byte[] wave = Wave(8192);
        SampleDefinition source = SampleDefinition.CreateImported(id, "Source", "a.wav", wave);
        SampleHistoryPayload first = SampleHistoryPayload.Capture(source);
        SampleHistoryPayload second = SampleHistoryPayload.Capture(source);
        Assert.That(first.Pcm, Is.SameAs(second.Pcm));
        Assert.That(first.Encoding, Is.SameAs(second.Encoding));
        Assert.That(first.Encoding, Is.SameAs(source.PendingAsset));

        source.ReplaceImportedEncoding("b.wav", Wave(-8192));
        SampleHistoryPayload changed = SampleHistoryPayload.Capture(source);
        Assert.That(changed.Pcm, Is.Not.SameAs(first.Pcm));
        Assert.That(changed.Encoding, Is.Not.SameAs(first.Encoding));

        SampleDefinition restored = SampleDefinition.CreateImported(id, "Historical name", "c.wav", Wave(0));
        first.RestoreInto(restored);
        Assert.That(restored.Name, Is.EqualTo("Historical name"));
        Assert.That(restored.Asset, Is.Null);
        Assert.That(restored.PcmData, Is.SameAs(first.Pcm));
        Assert.That(restored.PendingAsset, Is.SameAs(first.Encoding));
        Assert.That(restored.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f));
        Assert.That(source.PcmData!.GetSample(0, 0), Is.EqualTo(-0.25f));
        Assert.That(first.Encoding.Bytes.ToArray(), Is.EqualTo(wave));

        restored.ReplaceImportedEncoding("d.wav", Wave(16384));
        first.RestoreInto(restored);
        Assert.That(restored.PcmData, Is.SameAs(first.Pcm));
        Assert.That(restored.PendingAsset, Is.SameAs(first.Encoding));
    }

    [TestCase(".hm")]
    [TestCase(".hm.json")]
    public void SaveAndHydrationRetainHistoricalEncodingEvenAfterOriginalFilesDisappear(string extension)
    {
        using TempDir temp = new();
        string originalDirectory = Path.Combine(temp.Path, "original");
        Directory.CreateDirectory(originalDirectory);
        string original = Path.Combine(originalDirectory, "song" + extension);

        SongDocument song = new();
        ObjectId id = song.AllocateObjectId();
        byte[] firstWave = Wave(8192);
        SampleDefinition source = SampleDefinition.CreateImported(id, "Sample", "a.wav", firstWave);
        song.Add(source);
        SampleHistoryPayload beforeSave = SampleHistoryPayload.Capture(source);
        SongDocumentStorage.Save(original, song);
        Assert.That(source.PendingAsset, Is.Null);
        Assert.That(SampleHistoryPayload.Capture(source).Encoding, Is.SameAs(beforeSave.Encoding));
        Assert.That(SampleHistoryPayload.Capture(source).Pcm, Is.SameAs(beforeSave.Pcm));

        SongDocument reopened = SongDocumentStorage.Load(original);
        SampleDefinition loaded = (SampleDefinition)reopened.Objects[id];
        Assert.That(loaded.PendingAsset, Is.Null);
        SampleHistoryPayload old = SampleHistoryPayload.Capture(loaded);
        Assert.That(old.Encoding.Bytes.ToArray(), Is.EqualTo(firstWave));
        Assert.That(old.Encoding.Sha256, Is.EqualTo(loaded.Asset!.Sha256));
        Assert.That(SampleHistoryPayload.Capture(loaded).Encoding, Is.SameAs(old.Encoding));

        loaded.ReplaceImportedEncoding("b.wav", Wave(-8192));
        SongDocumentStorage.Save(original, reopened);
        SampleHistoryPayload newer = SampleHistoryPayload.Capture(loaded);
        Assert.That(newer.Encoding.Sha256, Is.Not.EqualTo(old.Encoding.Sha256));
        Directory.Delete(originalDirectory, recursive: true);

        // The old checkpoint must not need the old archive, manifest, or
        // external sample path to restore or subsequently save a new song.
        old.RestoreInto(loaded);
        Assert.That(loaded.PcmData, Is.SameAs(old.Pcm));
        Assert.That(loaded.PendingAsset, Is.SameAs(old.Encoding));
        string restoredPath = Path.Combine(temp.Path, "restored" + extension);
        SongDocumentStorage.Save(restoredPath, reopened);
        SongDocument final = SongDocumentStorage.Load(restoredPath);
        SampleDefinition restored = (SampleDefinition)final.Objects[id];
        Assert.That(restored.PcmData!.GetSample(0, 0), Is.EqualTo(0.25f));
        Assert.That(restored.Asset!.Sha256, Is.EqualTo(old.Encoding.Sha256));
        Assert.That(SampleHistoryPayload.Capture(restored).Encoding.Bytes.ToArray(), Is.EqualTo(firstWave));
    }

    [Test]
    public void ExplicitReloadRetainsTheActualEncodingAndRejectsWrongIdentityRestore()
    {
        using TempDir temp = new();
        ObjectId id = new(1);
        ExternalAssetReference asset = new(Path.Combine(temp.Path, "missing.wav"));
        SampleDefinition source = new(id, "Source", asset);
        Assert.That(() => SampleHistoryPayload.Capture(source), Throws.TypeOf<InvalidOperationException>());
        source.ReloadPersistedEncoding(asset, Wave(4096));
        SampleHistoryPayload old = SampleHistoryPayload.Capture(source);
        source.ReloadPersistedEncoding(asset, Wave(16384));
        Assert.That(old.Pcm.GetSample(0, 0), Is.EqualTo(0.125f));
        Assert.That(old.Encoding.Bytes.ToArray(), Is.EqualTo(Wave(4096)));

        SampleDefinition wrong = new(new ObjectId(2), "Wrong", asset);
        Assert.That(() => old.RestoreInto(wrong), Throws.TypeOf<ArgumentException>());
        Assert.That(wrong.PcmData, Is.Null);
        Assert.That(wrong.Asset, Is.SameAs(asset));
    }

    private static byte[] Wave(short sample)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(38);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(2);
            writer.Write(sample);
        }
        return stream.ToArray();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "heresy-history-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
