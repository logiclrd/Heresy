using System;
using System.IO;
using System.Linq;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleAssetReplacementTests
{
    private static SampleDefinition Add(SongDocument doc, string name)
    {
        var pcm = new SamplePcmData(8000, 1, new float[] {1,2,3,4,5,6});
        var sample = SampleDefinition.CreateImported(doc.AllocateObjectId(), name, name + ".wav", SampleAudioCodec.EncodeFloatWave(pcm));
        doc.Add(sample);
        return sample;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReplaceCommitsBeforeRetirementAndRetainsSharedOriginal(bool shared)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Assert.Ignore("Native deletion identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-replace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var doc = new SongDocument();
            var sample = Add(doc, "tone");
            string manifest = Path.Combine(directory, "song.hm.json");
            SongDocumentStorage.Save(manifest, doc);
            string original = sample.Asset!.FullPath;
            byte[] old = File.ReadAllBytes(original);
            if (shared)
            {
                var other = new SampleDefinition(doc.AllocateObjectId(), "other", sample.Asset);
                other.ReloadPersistedEncoding(sample.Asset, old);
                doc.Add(other);
                SongDocumentStorage.Save(manifest, doc);
            }
            sample.Region = new SampleRegion(1, 4);
            var result = SampleAssetReplacement.Commit(manifest, doc, sample, candidate => candidate.TrimToRegion(),
                JsonAssetPathMode.Relative, manifest);
            Assert.That(result.Committed, Is.True);
            Assert.That(result.SongSaved, Is.True);
            Assert.That(sample.Asset!.FullPath, Is.Not.EqualTo(original));
            Assert.That(sample.PendingAsset, Is.Null);
            Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
            Assert.That(SongDocumentStorage.Load(manifest).Objects[sample.Id], Is.TypeOf<SampleDefinition>());
            Assert.That(((SampleDefinition)SongDocumentStorage.Load(manifest).Objects[sample.Id]).PcmData!.HasSameAudio(sample.PcmData), Is.True);
            Assert.That(File.Exists(original), Is.EqualTo(shared));
            if (shared)
            {
                Assert.That(result.RetainedOriginalPath, Is.EqualTo(original));
                Assert.That(result.References!.Any(r => r.SampleName == "other" && r.SongPath is null), Is.True);
                Assert.That(File.ReadAllBytes(original), Is.EqualTo(old));
            }
            else Assert.That(result.RetainedOriginalPath, Is.Null);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Test]
    public void RepeatedPersistedTrimUsesStableStemAcrossReload()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Assert.Ignore("Native deletion identity required.");
        string directory = Path.Combine(Path.GetTempPath(), "heresy-repeated-trim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var document = new SongDocument();
            var sample = Add(document, "tone");
            var id = sample.Id;
            string manifest = Path.Combine(directory, "song.hm.json");
            SongDocumentStorage.Save(manifest, document);
            for (int i = 0; i < 3; i++)
            {
                string original = sample.Asset!.FullPath;
                sample.Region = new SampleRegion(1, null);
                var result = SampleAssetReplacement.Commit(manifest, document, sample,
                    target => target.TrimToRegion(), JsonAssetPathMode.Relative, manifest);
                Assert.That(result.Committed, Is.True);
                Assert.That(sample.Asset!.FullPath, Is.Not.EqualTo(original));
                Assert.That(Path.GetFileName(sample.Asset.FullPath), Does.Match(@"^tone-trim(?:-[0-9]+)?\.wav$"));
                Assert.That(File.Exists(original), Is.False);
                document = SongDocumentStorage.Load(manifest);
                sample = (SampleDefinition)document.Objects[id];
                Assert.That(sample.PcmData!.FrameCount, Is.EqualTo(5 - i));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Test]
    public void PendingReplacementStagesWithoutSavingAndPreservesStateOnFailure()
    {
        var doc = new SongDocument();
        var sample = Add(doc, "tone");
        sample.Region = new SampleRegion(1, 4);
        var before = SampleHistoryPayload.Capture(sample);
        uint revision = doc.DocumentRevision;
        Assert.That(SampleAssetReplacement.RequiresSongSave(sample), Is.False);
        Assert.Throws<InvalidOperationException>(() => SampleAssetReplacement.Commit(null, doc, sample, candidate =>
        {
            candidate.TrimToRegion();
            throw new InvalidOperationException("Preparation failed.");
        }, JsonAssetPathMode.Relative, null));
        Assert.That(doc.DocumentRevision, Is.EqualTo(revision));
        Assert.That(sample.PcmData, Is.SameAs(before.Pcm));
        Assert.That(sample.PendingAsset, Is.SameAs(before.Encoding));
        Assert.That(sample.Region, Is.EqualTo(new SampleRegion(1, 4)));

        var result = SampleAssetReplacement.Commit(null, doc, sample,
            candidate => candidate.TrimToRegion(), JsonAssetPathMode.Relative, null);
        Assert.That(result.Committed, Is.True);
        Assert.That(result.SongSaved, Is.False);
        Assert.That(result.RetainedOriginalPath, Is.Null);
        Assert.That(sample.Asset, Is.Null);
        Assert.That(sample.PendingAsset, Is.Not.Null);
        Assert.That(sample.Region, Is.EqualTo(default(SampleRegion)));
        Assert.That(sample.PcmData!.HasSameAudio(before.Pcm.Slice(1, 4)), Is.True);
        Assert.That(doc.DocumentRevision, Is.EqualTo(revision + 1));
        Assert.That(SampleAssetReplacement.Commit(null, doc, sample,
            candidate => candidate.TrimToRegion(), JsonAssetPathMode.Relative, null).Committed, Is.False);
        Assert.That(doc.DocumentRevision, Is.EqualTo(revision + 1));
    }

    [Test]
    public void FailedReplacementDoesNotPublishOrRetireOriginal()
    {
        string directory = Path.Combine(Path.GetTempPath(), "heresy-replace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var doc = new SongDocument();
            var sample = Add(doc, "tone");
            var other = Add(doc, "other");
            string manifest = Path.Combine(directory, "song.hm.json");
            SongDocumentStorage.Save(manifest, doc);
            byte[] oldManifest = File.ReadAllBytes(manifest);
            string original = sample.Asset!.FullPath;
            byte[] originalBytes = File.ReadAllBytes(original);
            var pcm = sample.PcmData;
            sample.Region = new SampleRegion(1,4);
            File.Delete(other.Asset!.FullPath);
            Assert.Catch<IOException>(() => SampleAssetReplacement.Commit(manifest, doc, sample, candidate => candidate.TrimToRegion(),
                JsonAssetPathMode.Relative, manifest));
            Assert.That(sample.PcmData, Is.SameAs(pcm));
            Assert.That(sample.Region, Is.EqualTo(new SampleRegion(1,4)));
            Assert.That(sample.Asset!.FullPath, Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(originalBytes));
            Assert.That(File.ReadAllBytes(manifest), Is.EqualTo(oldManifest));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
