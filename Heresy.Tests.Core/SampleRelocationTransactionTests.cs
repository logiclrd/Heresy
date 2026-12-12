using System;
using System.IO;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SampleRelocationTransactionTests
{
	[Test]
	public void EligibleMatchingOriginalIsLinkedBeforeManifestCommit()
	{
		RequireNative();
		using var song = new TemporarySong();
		var original = song.Sample.Asset!;
		var pcm = song.Sample.PcmData;
		var retained = song.Sample.RetainedEncoding;
		var revision = song.Document.AudioRevision;
		var identity = Identity(song.Source);
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		int visits = 0;
		song.Move(beforeCommit: () =>
		{
			visits++;
			Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
			Assert.That(song.Sample.Asset, Is.SameAs(original));
			Assert.That(Identity(song.Destination), Is.EqualTo(identity));
			Assert.That(NativeStorageFile.Inspect(song.Source).Information!.Value.LinkCount, Is.EqualTo(2));
			Assert.That(ReadShared(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
			Assert.That(ReadShared(song.Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
		});
		Assert.That(visits, Is.EqualTo(1));
		Assert.That(Identity(song.Destination), Is.EqualTo(identity));
		// S3b2b intentionally leaves the unarmed original reservation intact
		// until transaction-aware retirement is implemented in S3b2c.
		Assert.That(File.Exists(song.Source), Is.True);
		Assert.That(song.Sample.PcmData, Is.SameAs(pcm));
		Assert.That(song.Sample.RetainedEncoding, Is.SameAs(retained));
		Assert.That(song.Document.AudioRevision, Is.EqualTo(revision));
		song.AssertCommitted();
	}

	[TestCase("changed")]
	[TestCase("missing")]
	public void ChangedOrMissingOriginalUsesAuthoritativeRetainedBytes(string state)
	{
		using var song = new TemporarySong();
		if (state == "missing") File.Delete(song.Source);
		else File.WriteAllBytes(song.Source, [9, 8]);
		song.Move();
		song.AssertCommitted();
		if (state == "changed")
			Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 9, 8 }));
		else Assert.That(File.Exists(song.Source), Is.False);
	}

	[TestCase("external")]
	[TestCase("legacy")]
	[TestCase("shared")]
	[TestCase("uncertain")]
	public void IneligibleOriginalGetsIndependentBytes(string kind)
	{
		RequireNative();
		using var song = new TemporarySong();
		string source = song.Source;
		if (kind is "external" or "legacy")
		{
			source = Path.Combine(song.Root, kind == "legacy" ? "pcm" : "library", "tone.wav");
			Directory.CreateDirectory(Path.GetDirectoryName(source)!);
			File.Copy(song.Source, source);
			song.Sample.Asset = ExternalAssetIntegrity.CreateReference(source);
			SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		}
		else if (kind == "shared")
		{
			song.Document.Add(new SampleDefinition(song.Document.AllocateObjectId(), "Shared",
				ExternalAssetIntegrity.CreateReference(source)));
			SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		}
		else File.WriteAllText(Path.Combine(song.Root, "broken.hm.json"), "not JSON");
		var identity = Identity(source);
		song.Move();
		song.AssertCommitted();
		Assert.That(Identity(song.Destination), Is.Not.EqualTo(identity));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void CleanLinkFailureFallsBackToIndependentExactBytes(bool crossDevice)
	{
		RequireNative();
		using var song = new TemporarySong();
		var identity = Identity(song.Source);
		int calls = 0;
		song.Move(link: (source, destination, expected) =>
		{
			calls++;
			Assert.That(expected, Is.EqualTo(identity));
			Assert.That(destination, Is.EqualTo(song.Destination));
			return new(crossDevice ? NativeStorageStatus.CrossDevice : NativeStorageStatus.Unsupported);
		});
		Assert.That(calls, Is.EqualTo(1));
		song.AssertCommitted();
		Assert.That(Identity(song.Destination), Is.Not.EqualTo(identity));
		Assert.That(Identity(song.Source), Is.EqualTo(identity));
	}

	[Test]
	public void LinkVerificationFailureIsNotRetriedAsAnIndependentWrite()
	{
		RequireNative();
		using var song = new TemporarySong();
		var original = song.Sample.Asset;
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<IOException>(() => song.Move(link: (source, destination, identity) =>
		{
			var actual = NativeStorageFile.TryCreateHardLink(source, destination, identity);
			Assert.That(actual.Status, Is.EqualTo(NativeStorageStatus.Success));
			return new(NativeStorageStatus.VerificationFailed, CreatedEntry: true);
		}));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(Identity(song.Destination), Is.EqualTo(Identity(song.Source)));
	}

	[Test]
	public void LateCollisionCannotOverwriteAnUnrelatedDestination()
	{
		RequireNative();
		using var song = new TemporarySong();
		var original = song.Sample.Asset;
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<IOException>(() => song.Move(link: (source, destination, identity) =>
		{
			File.WriteAllBytes(destination, [7]);
			return new(NativeStorageStatus.Collision);
		}));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 7 }));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PrecommitFailureLeavesOriginalManifestAndLiveReferences(bool link)
	{
		RequireNative();
		using var song = new TemporarySong();
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		var original = song.Sample.Asset;
		var pending = song.AddPending();
		var pendingEncoding = pending.PendingAsset;
		Assert.Throws<IOException>(() => song.Move(
			beforeCommit: () =>
			{
				Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
				Assert.That(song.Sample.Asset, Is.SameAs(original));
				Assert.That(pending.Asset, Is.Null);
				throw new IOException("Injected precommit failure.");
			},
			link: link ? null : (_, _, _) => new(NativeStorageStatus.CrossDevice)));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
		Assert.That(pending.Asset, Is.Null);
		Assert.That(pending.PendingAsset, Is.SameAs(pendingEncoding));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
		// No held DELETE access may leak after an aborted operation.
		using var reader = File.OpenRead(song.Source);
	}

	[Test]
	public void FinalVerificationDetectsDestinationCorruption()
	{
		using var song = new TemporarySong();
		var original = song.Sample.Asset;
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		File.Delete(song.Source); // independent retained-byte publication
		Assert.Throws<IOException>(() => song.Move(beforeCommit: () =>
			File.WriteAllBytes(song.Destination, [5])));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 5 }));
	}

	[Test]
	public void ConcurrentManifestChangeIsNotOverwritten()
	{
		using var song = new TemporarySong();
		var original = song.Sample.Asset;
		string changed = "externally changed";
		Assert.Throws<IOException>(() => song.Move(beforeCommit: () =>
			File.WriteAllText(song.Layout.ManifestPath, changed)));
		Assert.That(File.ReadAllText(song.Layout.ManifestPath), Is.EqualTo(changed));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
		Assert.That(File.Exists(song.Source), Is.True);
	}

	[Test]
	public void PendingRelocationAndOtherPendingEditsCommitTogether()
	{
		using var song = new TemporarySong();
		var moving = song.AddPending();
		var other = song.AddPending();
		var pcm = moving.PcmData;
		var encoding = moving.RetainedEncoding;
		var audioRevision = song.Document.AudioRevision;
		var intent = SampleRelocationIntent.Create(song.Layout, song.Document, moving,
			JsonAssetPathMode.Relative, song.Destination);
		UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document, JsonAssetPathMode.Relative,
			null, song.Layout.ManifestPath, relocation: intent);
		Assert.That(moving.Asset!.FullPath, Is.EqualTo(song.Destination));
		Assert.That(moving.PendingAsset, Is.Null);
		Assert.That(moving.PcmData, Is.SameAs(pcm));
		Assert.That(moving.RetainedEncoding, Is.SameAs(encoding));
		Assert.That(other.PendingAsset, Is.Null);
		Assert.That(File.ReadAllBytes(other.Asset!.FullPath), Is.EqualTo(new byte[] { 4 }));
		var saved = SongDocumentJson.ReadAssetReferences(song.Layout.ManifestPath);
		Assert.That(saved.Single(x => x.Id == moving.Id).Path, Is.EqualTo(song.Destination));
		Assert.That(saved.Single(x => x.Id == other.Id).Path, Is.EqualTo(other.Asset.FullPath));
		Assert.That(song.Document.AudioRevision, Is.EqualTo(audioRevision));
	}

	[Test]
	public void WindowsExistingNoDeleteShareHandleBlocksEligibleMoveBeforeAnyWrites()
	{
		if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows DELETE-access sharing semantics.");
		using var song = new TemporarySong();
		var original = song.Sample.Asset;
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		using (var reader = new FileStream(song.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
		{
			var failure = Assert.Throws<IOException>(() => song.Move());
			Assert.That(failure!.Message, Does.Contain("SharingViolation"));
			Assert.That(Directory.Exists(Path.GetDirectoryName(song.Destination)), Is.False);
			Assert.That(song.Sample.Asset, Is.SameAs(original));
			Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		}
		song.Move();
		song.AssertCommitted();
	}

	[Test]
	public void VerifiedNoOpDoesNotPersistOtherPendingEdits()
	{
		RequireNative();
		using var song = new TemporarySong();
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		var pending = song.AddPending();
		var intent = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Source);
		UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document, JsonAssetPathMode.Relative,
			null, song.Layout.ManifestPath, relocation: intent);
		Assert.That(pending.PendingAsset, Is.Not.Null);
		Assert.That(pending.Asset, Is.Null);
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
	}

	[Test]
	public void MissingManifestCannotBeImplicitlyCreatedByMove()
	{
		using var song = new TemporarySong();
		File.Delete(song.Layout.ManifestPath);
		Assert.Throws<InvalidOperationException>(() => song.Move());
		Assert.That(File.Exists(song.Layout.ManifestPath), Is.False);
		Assert.That(File.Exists(song.Destination), Is.False);
	}

	private static byte[] ReadShared(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		using var bytes = new MemoryStream();
		stream.CopyTo(bytes);
		return bytes.ToArray();
	}

	private static void RequireNative()
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Native identity and hard links are implemented on Windows and Linux.");
	}

	private static NativeFileIdentity Identity(string path)
	{
		var probe = NativeStorageFile.Inspect(path);
		Assert.That(probe.Status, Is.EqualTo(NativeStorageStatus.Success), probe.Diagnostic);
		return probe.Information!.Value.Identity;
	}

	private sealed class TemporarySong : IDisposable
	{
		public TemporarySong()
		{
			Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
				"heresy-move-transaction-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
			Layout = new(Path.Combine(Root, "song.hm.json"));
			Sample = Add("tone.wav", [1, 2, 3]);
			SongDocumentStorage.Save(Layout.ManifestPath, Document);
			Source = Sample.Asset!.FullPath;
			Destination = Path.Combine(Layout.OwnedDirectory, "nested", "new.wav");
		}

		public string Root { get; }
		public UnpackedSampleStorageLayout Layout { get; }
		public SongDocument Document { get; } = new();
		public SampleDefinition Sample { get; }
		public string Source { get; }
		public string Destination { get; }

		private SampleDefinition Add(string name, byte[] bytes)
		{
			var sample = new SampleDefinition(Document.AllocateObjectId(), name,
				new ExternalAssetReference(Path.Combine(Root, name)));
			sample.SetImportedData(new SamplePcmData(8000, 1, [0f]), new PendingSampleAsset(name, bytes));
			Document.Add(sample);
			return sample;
		}

		public SampleDefinition AddPending() => Add("other.wav", [4]);

		public void Move(Action? beforeCommit = null,
			Func<string, string, NativeFileIdentity, NativeHardLinkResult>? link = null)
		{
			var intent = SampleRelocationIntent.Create(Layout, Document, Sample,
				JsonAssetPathMode.Relative, Destination);
			UnpackedSongSave.Execute(Layout.ManifestPath, Document, JsonAssetPathMode.Relative, null,
				Layout.ManifestPath, beforeCommit, intent, createHardLinkForTesting: link);
		}

		public void AssertCommitted()
		{
			Assert.That(Sample.Asset!.FullPath, Is.EqualTo(Destination));
			Assert.That(Sample.Asset.Sha256, Is.EqualTo(Sample.RetainedEncoding!.Sha256));
			Assert.That(Sample.PendingAsset, Is.Null);
			Assert.That(File.ReadAllBytes(Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
			Assert.That(SongDocumentJson.ReadAssetReferences(Layout.ManifestPath)
				.Single(x => x.Id == Sample.Id).Path, Is.EqualTo(Destination));
		}

		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
