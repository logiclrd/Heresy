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
		var result = song.Move(beforeCommit: () =>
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
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed), result.Retirement.Diagnostic);
		Assert.That(File.Exists(song.Source), Is.False);
		Assert.That(NativeStorageFile.Inspect(song.Destination).Information!.Value.LinkCount, Is.EqualTo(1));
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
		var result = song.Move();
		song.AssertCommitted();
		Assert.That(result.Committed, Is.True);
		if (state == "changed" && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
		{
			Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed), result.Retirement.Diagnostic);
			Assert.That(File.Exists(song.Source), Is.False);
		}
		else if (state == "changed")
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
		else Directory.CreateDirectory(Path.Combine(song.Root, "blocked.hm.json"));
		var identity = Identity(source);
		var result = song.Move();
		song.AssertCommitted();
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.CopyOnly));
		Assert.That(Identity(song.Destination), Is.Not.EqualTo(identity));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[TestCase("broken.hm.json")]
	[TestCase("broken.hm")]
	public void UnparseableNeighbourDoesNotPreventOrdinaryMove(string name)
	{
		RequireNative();
		using var song = new TemporarySong();
		string broken = Path.Combine(song.Root, name);
		File.WriteAllText(broken, "not a song");
		var result = song.Move();
		song.AssertCommitted();
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed),
			result.Retirement.Diagnostic);
		Assert.That(File.Exists(song.Source), Is.False);
		Assert.That(File.ReadAllText(broken), Is.EqualTo("not a song"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void DirectoryAliasMoveCommitsLogicalPathAndReturnMovePreservesSharedFile(bool junction)
	{
		RequireNative();
		if (junction && !OperatingSystem.IsWindows()) Assert.Ignore("Windows junction fixture.");
		using var song = new TemporarySong();
		string actual = Path.Combine(song.Root, "shared");
		Directory.CreateDirectory(actual);
		string alias = Path.Combine(song.Layout.OwnedDirectory, "alias");
		try
		{
			CreateDirectoryAlias(alias, actual, junction);
			Assert.That(StoragePathInspector.Inspect(alias).Status, Is.EqualTo(StoragePathStatus.LinkOrReparsePoint));
			string destination = Path.Combine(alias, "new.wav");
			string realFile = Path.Combine(actual, "new.wav");
			var identity = Identity(song.Source);
			var intent = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
				JsonAssetPathMode.Relative, destination);
			Assert.That(intent.DestinationThroughOwnedAlias, Is.True);
			Assert.That(intent.PhysicalDestination, Is.EqualTo(realFile));
			var result = UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document,
				JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, relocation: intent);
			Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed), result.Retirement.Diagnostic);
			Assert.That(File.Exists(song.Source), Is.False);
			Assert.That(Identity(realFile), Is.EqualTo(identity));
			Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(destination));
			Assert.That(SongDocumentJson.ReadAssetReferences(song.Layout.ManifestPath).Single().Path, Is.EqualTo(destination));

			var assessment = SampleRetirementEligibility.Assess(song.Layout, song.Document, song.Sample);
			Assert.That(assessment.Status, Is.EqualTo(SampleRetirementStatus.Uncertain));
			Assert.That(assessment.Diagnostic, Does.Contain("potentially shared").And.Contain("leave the original file untouched"));
			var reverse = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
				JsonAssetPathMode.Relative, song.Source);
			var reversed = UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document,
				JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, relocation: reverse);
			Assert.That(reversed.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.CopyOnly));
			Assert.That(File.ReadAllBytes(realFile), Is.EqualTo(new byte[] { 1, 2, 3 }));
			Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
			Assert.That(Identity(song.Source), Is.Not.EqualTo(identity));
		}
		finally { RemoveDirectoryAlias(alias); }
	}

	[TestCase(false)]
	[TestCase(true)]
	public void DirectoryAliasRetargetedBeforeCommitDoesNotRetireOriginalOrPublishManifest(bool junction)
	{
		RequireNative();
		if (junction && !OperatingSystem.IsWindows()) Assert.Ignore("Windows junction fixture.");
		using var song = new TemporarySong();
		string first = Path.Combine(song.Root, "first");
		string second = Path.Combine(song.Root, "second");
		Directory.CreateDirectory(first);
		Directory.CreateDirectory(second);
		string alias = Path.Combine(song.Layout.OwnedDirectory, "alias");
		try
		{
			CreateDirectoryAlias(alias, first, junction);
			var originalManifest = File.ReadAllBytes(song.Layout.ManifestPath);
			var intent = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
				JsonAssetPathMode.Relative, Path.Combine(alias, "new.wav"));
			Assert.Throws<IOException>(() => UnpackedSongSave.Execute(song.Layout.ManifestPath,
				song.Document, JsonAssetPathMode.Relative, null, song.Layout.ManifestPath,
				beforeManifestCommitForTesting: () =>
				{
					Directory.Delete(alias);
					CreateDirectoryAlias(alias, second, junction);
				}, relocation: intent));
			Assert.That(File.Exists(song.Source), Is.True);
			Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(originalManifest));
			Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
			Assert.That(Directory.GetFileSystemEntries(second), Is.Empty);
		}
		finally { RemoveDirectoryAlias(alias); }
	}

	[TestCase(false)]
	[TestCase(true)]
	public void MultiplyLinkedOriginalMovesOnlyItsOwnedName(bool independent)
	{
		RequireNative();
		using var song = new TemporarySong();
		string alias = Path.Combine(song.Root, "alias.wav");
		var identity = Identity(song.Source);
		Assert.That(NativeStorageFile.TryCreateHardLink(song.Source, alias, identity).Status,
			Is.EqualTo(NativeStorageStatus.Success));
		var sibling = new SongDocument();
		sibling.Add(new SampleDefinition(sibling.AllocateObjectId(), "Alias",
			ExternalAssetIntegrity.CreateReference(alias) with { IsLinked = true }));
		SongDocumentStorage.Save(Path.Combine(song.Root, "sibling.hm"), sibling);
		// Also preserve a live reference to the other name. Its final
		// hash check must be compatible with the Windows DELETE reservation.
		var liveAlias = new SampleDefinition(song.Document.AllocateObjectId(), "Live alias",
			ExternalAssetIntegrity.CreateReference(alias) with { IsLinked = true });
		song.Document.Add(liveAlias);
		SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		var result = song.Move(
			link: independent ? (_, _, _) => new(NativeStorageStatus.CrossDevice) : null,
			beforeCommit: () =>
			{
				Assert.That(NativeStorageFile.Inspect(song.Source).Information!.Value.LinkCount,
					Is.EqualTo(independent ? 2 : 3));
			});
		song.AssertCommitted();
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed), result.Retirement.Diagnostic);
		Assert.That(File.Exists(song.Source), Is.False);
		Assert.That(Identity(alias), Is.EqualTo(identity));
		Assert.That(File.ReadAllBytes(alias), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(liveAlias.Asset!.FullPath, Is.EqualTo(alias));
		Assert.That(NativeStorageFile.Inspect(alias).Information!.Value.LinkCount, Is.EqualTo(independent ? 1 : 2));
		if (independent)
			Assert.That(Identity(song.Destination), Is.Not.EqualTo(identity));
		else
			Assert.That(Identity(song.Destination), Is.EqualTo(identity));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void CleanLinkFailureFallsBackToIndependentExactBytes(bool crossDevice)
	{
		RequireNative();
		using var song = new TemporarySong();
		var identity = Identity(song.Source);
		int calls = 0;
		var result = song.Move(link: (source, destination, expected) =>
		{
			calls++;
			Assert.That(expected, Is.EqualTo(identity));
			Assert.That(destination, Is.EqualTo(song.Destination));
			return new(crossDevice ? NativeStorageStatus.CrossDevice : NativeStorageStatus.Unsupported);
		});
		Assert.That(calls, Is.EqualTo(1));
		song.AssertCommitted();
		Assert.That(Identity(song.Destination), Is.Not.EqualTo(identity));
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed), result.Retirement.Diagnostic);
		Assert.That(File.Exists(song.Source), Is.False);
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
		// Windows denies the competing write while the destination
		// capability is held; Linux permits it and detects changed bytes.
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(
			OperatingSystem.IsWindows() ? new byte[] { 1, 2, 3 } : new byte[] { 5 }));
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

	[TestCase(false)]
	[TestCase(true)]
	public void RestoreMissingCurrentFileDoesNotSaveOrEditSong(bool recreateBeforeCommit)
	{
		RequireNative();
		using var song = new TemporarySong();
		byte[] before = File.ReadAllBytes(song.Layout.ManifestPath);
		var pending = song.AddPending();
		var asset = song.Sample.Asset;
		var pcm = song.Sample.PcmData;
		var placement = song.Sample.AuthoredPlacement;
		uint revision = song.Document.DocumentRevision;
		uint audioRevision = song.Document.AudioRevision;
		File.Delete(song.Source);
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Source, JsonAssetPathMode.Relative, allowOverwrite: true);
		Assert.That(prepared.RestoresMissingFile, Is.True);
		Assert.That(prepared.RequiresDestinationConfirmation, Is.False);
		if (recreateBeforeCommit)
		{
			File.WriteAllBytes(song.Source, [9]);
			Assert.Throws<IOException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
				song.Document, prepared, JsonAssetPathMode.Relative, true, out _));
			Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 9 }));
		}
		else
		{
			Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath, song.Document, prepared,
				JsonAssetPathMode.Relative, false, out _, out var outcome), Is.True);
			Assert.That(outcome.RestoredMissingFile, Is.True);
			Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		}
		Assert.That(song.Sample.Asset, Is.SameAs(asset));
		Assert.That(song.Sample.PcmData, Is.SameAs(pcm));
		Assert.That(song.Sample.AuthoredPlacement, Is.EqualTo(placement));
		Assert.That(song.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(song.Document.AudioRevision, Is.EqualTo(audioRevision));
		Assert.That(pending.PendingAsset, Is.Not.Null);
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

	[TestCase(false)]
	[TestCase(true)]
	public void OriginalRetiresOnlyAfterManifestAndLivePublication(bool hardLink)
	{
		RequireNative();
		using var song = new TemporarySong();
		int visits = 0;
		var result = song.Move(
			link: hardLink ? null : (_, _, _) => new(NativeStorageStatus.CrossDevice),
			beforeRetirement: () =>
			{
				visits++;
				Assert.That(File.Exists(song.Source), Is.True);
				Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Destination));
				Assert.That(SongDocumentJson.ReadAssetReferences(song.Layout.ManifestPath)
					.Single(x => x.Id == song.Sample.Id).Path, Is.EqualTo(song.Destination));
				Assert.That(ReadShared(song.Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
			});
		Assert.That(visits, Is.EqualTo(1));
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed), result.Retirement.Diagnostic);
		Assert.That(File.Exists(song.Source), Is.False);
		song.AssertCommitted();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NewSavedReferenceBeforeCommitPreventsRetirement(bool hardLink)
	{
		RequireNative();
		using var song = new TemporarySong();
		byte[] oldManifest = File.ReadAllBytes(song.Layout.ManifestPath);
		string neighbour = Path.Combine(song.Root, "neighbour.hm.json");
		Action introduceReference = () => File.WriteAllBytes(neighbour, oldManifest);
		if (hardLink)
		{
			Assert.Throws<IOException>(() => song.Move(beforeCommit: introduceReference));
			Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(oldManifest));
			Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
		}
		else
		{
			var result = song.Move(beforeCommit: introduceReference,
				link: (_, _, _) => new(NativeStorageStatus.CrossDevice));
			Assert.That(result.Committed, Is.True);
			Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.RetainedWarning));
			Assert.That(result.Retirement.Eligibility, Is.EqualTo(SampleRetirementStatus.Shared));
			song.AssertCommitted();
		}
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(neighbour), Is.EqualTo(oldManifest));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NewSavedReferenceAfterCommitLeavesOriginalAndReportsWarning(bool hardLink)
	{
		RequireNative();
		using var song = new TemporarySong();
		byte[] oldManifest = File.ReadAllBytes(song.Layout.ManifestPath);
		string neighbour = Path.Combine(song.Root, "neighbour.hm.json");
		var result = song.Move(
			link: hardLink ? null : (_, _, _) => new(NativeStorageStatus.CrossDevice),
			beforeRetirement: () => File.WriteAllBytes(neighbour, oldManifest));
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.RetainedWarning));
		Assert.That(result.Retirement.Eligibility, Is.EqualTo(SampleRetirementStatus.Shared));
		Assert.That(result.Retirement.OriginalPath, Is.EqualTo(song.Source));
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		song.AssertCommitted();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void UnexpectedExtraHardLinkBlocksRetirement(bool afterCommit)
	{
		RequireNative();
		using var song = new TemporarySong();
		string alias = Path.Combine(song.Root, "extra.wav");
		Action introduceLink = () =>
		{
			var link = NativeStorageFile.TryCreateHardLink(song.Source, alias, Identity(song.Source));
			Assert.That(link.Status, Is.EqualTo(NativeStorageStatus.Success), link.Diagnostic);
		};
		if (afterCommit)
		{
			var result = song.Move(beforeRetirement: introduceLink);
			Assert.That(result.Committed, Is.True);
			Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.RetainedWarning));
			Assert.That(result.Retirement.Eligibility, Is.EqualTo(SampleRetirementStatus.Shared));
			song.AssertCommitted();
		}
		else
		{
			Assert.Throws<IOException>(() => song.Move(beforeCommit: introduceLink));
			Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
		}
		Assert.That(Identity(alias), Is.EqualTo(Identity(song.Source)));
		Assert.That(File.Exists(song.Source), Is.True);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NativeRetirementWarningDoesNotUndoCommittedSave(bool deferred)
	{
		RequireNative();
		using var song = new TemporarySong();
		var result = song.Move(delete: _ => deferred
			? new(NativeStorageStatus.Success, NativeDeletionDisposition.AcceptedMayBeDeferred,
				Diagnostic: "Injected deferred disposition.")
			: new(NativeStorageStatus.AccessDenied, Diagnostic: "Injected deletion refusal."));
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(deferred
			? SampleRetirementOutcomeKind.DeferredWarning : SampleRetirementOutcomeKind.RetainedWarning));
		Assert.That(result.Retirement.Diagnostic, Does.Contain("Injected"));
		Assert.That(result.Retirement.OriginalPath, Is.EqualTo(song.Source));
		Assert.That(File.Exists(song.Source), Is.True);
		song.AssertCommitted();
		using var reader = File.OpenRead(song.Source); // reservation released
	}

	[Test]
	public void ChangedCommittedManifestBlocksRetirement()
	{
		RequireNative();
		using var song = new TemporarySong();
		byte[] oldManifest = File.ReadAllBytes(song.Layout.ManifestPath);
		var result = song.Move(beforeRetirement: () => File.WriteAllBytes(song.Layout.ManifestPath, oldManifest));
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.RetainedWarning));
		Assert.That(result.Retirement.Diagnostic, Does.Contain("manifest changed"));
		Assert.That(File.Exists(song.Source), Is.True);
		Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Destination));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(oldManifest));
	}

	[Test]
	public void LinuxOriginalNameSubstitutionNeverDeletesReplacement()
	{
		if (!OperatingSystem.IsLinux()) Assert.Ignore("Linux pathname substitution fixture.");
		using var song = new TemporarySong();
		string displaced = Path.Combine(song.Root, "displaced.wav");
		var result = song.Move(
			link: (_, _, _) => new(NativeStorageStatus.CrossDevice),
			beforeRetirement: () =>
			{
				File.Move(song.Source, displaced);
				File.WriteAllBytes(song.Source, [9]);
			});
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.RetainedWarning));
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 9 }));
		Assert.That(File.ReadAllBytes(displaced), Is.EqualTo(new byte[] { 1, 2, 3 }));
		song.AssertCommitted();
	}

	[Test]
	public void BatchPublishesBothDestinationsBeforeOneManifestCommit()
	{
		RequireNative();
		using var song = new TemporarySong();
		var second = song.AddPending();
		SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		string secondSource = second.Asset!.FullPath;
		string secondDestination = Path.Combine(song.Layout.OwnedDirectory, "second.wav");
		var oldManifest = File.ReadAllBytes(song.Layout.ManifestPath);
		var first = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination);
		var other = SampleRelocationIntent.Create(song.Layout, song.Document, second,
			JsonAssetPathMode.Relative, secondDestination);
		int visits = 0;
		var result = UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [first, other],
			beforeManifestCommitForTesting: () =>
			{
				visits++;
				Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(oldManifest));
				Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
				Assert.That(second.Asset!.FullPath, Is.EqualTo(secondSource));
				Assert.That(ReadShared(song.Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
				Assert.That(ReadShared(secondDestination), Is.EqualTo(new byte[] { 4 }));
			});
		Assert.That(visits, Is.EqualTo(1));
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Relocations!.Select(x => x.SampleId), Is.EqualTo(new[] { song.Sample.Id, second.Id }));
		Assert.That(result.Relocations!.All(x => x.Retirement.Kind == SampleRetirementOutcomeKind.Removed), Is.True);
		Assert.That(File.Exists(song.Source), Is.False);
		Assert.That(File.Exists(secondSource), Is.False);
		Assert.That(second.Asset!.FullPath, Is.EqualTo(secondDestination));
		Assert.That(SongDocumentJson.ReadAssetReferences(song.Layout.ManifestPath)
			.Single(x => x.Id == second.Id).Path, Is.EqualTo(secondDestination));
		song.AssertCommitted();
	}

	[Test]
	public void SecondBatchPublicationFailureDoesNotCommitFirst()
	{
		RequireNative();
		using var song = new TemporarySong();
		var second = song.AddPending();
		SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		var oldManifest = File.ReadAllBytes(song.Layout.ManifestPath);
		var original = song.Sample.Asset;
		var secondOriginal = second.Asset;
		string secondDestination = Path.Combine(song.Layout.OwnedDirectory, "second.wav");
		var first = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination);
		var other = SampleRelocationIntent.Create(song.Layout, song.Document, second,
			JsonAssetPathMode.Relative, secondDestination);
		Assert.Throws<IOException>(() => UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [first, other],
			createHardLinkForTesting: (source, destination, identity) =>
			{
				if (destination == secondDestination)
				{
					File.WriteAllBytes(destination, [9]);
					return new(NativeStorageStatus.Collision);
				}
				return NativeStorageFile.TryCreateHardLink(source, destination, identity);
			}));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(oldManifest));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
		Assert.That(second.Asset, Is.SameAs(secondOriginal));
		Assert.That(File.Exists(song.Source), Is.True);
		Assert.That(File.Exists(secondOriginal!.FullPath), Is.True);
		Assert.That(File.ReadAllBytes(secondDestination), Is.EqualTo(new byte[] { 9 }));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
		using var firstRead = File.OpenRead(song.Source);
		using var secondRead = File.OpenRead(secondOriginal.FullPath);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void DuplicateOrAncestorExplicitTargetsAreRejectedBeforeWrites(bool ancestor)
	{
		using var song = new TemporarySong();
		var second = song.AddPending();
		string otherTarget = ancestor ? Path.Combine(song.Destination, "child.wav") : song.Destination;
		var first = SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination);
		var other = SampleRelocationIntent.Create(song.Layout, song.Document, second,
			JsonAssetPathMode.Relative, otherTarget);
		byte[] before = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<IOException>(() => UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [first, other]));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(Directory.Exists(Path.GetDirectoryName(song.Destination)), Is.False);
		Assert.That(second.PendingAsset, Is.Not.Null);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ReversePublicationCanUseDifferentMechanism(bool forwardLink)
	{
		RequireNative();
		using var song = new TemporarySong();
		var originalIdentity = Identity(song.Source);
		var forward = song.Move(link: forwardLink ? null : (_, _, _) => new(NativeStorageStatus.CrossDevice));
		Assert.That(forward.Committed, Is.True);
		var movedIdentity = Identity(song.Destination);
		Assert.That(movedIdentity == originalIdentity, Is.EqualTo(forwardLink));
		var reverse = SampleRelocationIntent.CreateHistorical(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Source);
		var undone = UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [reverse],
			createHardLinkForTesting: forwardLink ? (_, _, _) => new(NativeStorageStatus.CrossDevice) : null);
		Assert.That(undone.Committed, Is.True);
		Assert.That(undone.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.Removed));
		Assert.That(Identity(song.Source) == movedIdentity, Is.EqualTo(!forwardLink));
		Assert.That(File.Exists(song.Destination), Is.False);
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		var redo = SampleRelocationIntent.CreateHistorical(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination);
		Assert.That(UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [redo]).Committed, Is.True);
		song.AssertCommitted();
	}

	[Test]
	public void HistoricalReuseKeepsExactExistingFileIdentity()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.Copy(song.Source, song.Destination);
		var identity = Identity(song.Destination);
		Assert.Throws<IOException>(() => SampleRelocationIntent.Create(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination));
		var intent = SampleRelocationIntent.CreateHistorical(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination);
		Assert.That(intent.ReusesExisting, Is.True);
		var result = UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [intent],
			createHardLinkForTesting: (_, _, _) => throw new InvalidOperationException("Must not link over existing."));
		Assert.That(result.Committed, Is.True);
		Assert.That(Identity(song.Destination), Is.EqualTo(identity));
		Assert.That(File.Exists(song.Source), Is.False);
		song.AssertCommitted();
	}

	[Test]
	public void HistoricalReuseRejectsChangedBytes()
	{
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.WriteAllBytes(song.Destination, [9]);
		Assert.Throws<IOException>(() => SampleRelocationIntent.CreateHistorical(song.Layout, song.Document,
			song.Sample, JsonAssetPathMode.Relative, song.Destination));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 9 }));
		Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
	}

	[Test]
	public void HistoricalSameLocationStillCommitsFullSongWithoutDeletingTarget()
	{
		RequireNative();
		using var song = new TemporarySong();
		var pending = song.AddPending();
		var intent = SampleRelocationIntent.CreateHistorical(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Source);
		Assert.That(intent.IsNoOp, Is.False);
		Assert.That(intent.ReusesExisting, Is.True);
		var result = UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [intent]);
		Assert.That(result.Committed, Is.True);
		Assert.That(File.Exists(song.Source), Is.True);
		Assert.That(pending.PendingAsset, Is.Null);
	}

	[Test]
	public void WindowsHistoricalReservationConflictCanCommitIndependentCopy()
	{
		if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows DELETE-access sharing semantics.");
		using var song = new TemporarySong();
		var intent = SampleRelocationIntent.CreateHistorical(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination);
		using var reader = File.OpenRead(song.Source);
		var result = UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [intent]);
		Assert.That(result.Committed, Is.True);
		Assert.That(result.Retirement!.Kind, Is.EqualTo(SampleRetirementOutcomeKind.RetainedWarning));
		Assert.That(result.Retirement.Diagnostic, Does.Contain("SharingViolation"));
		Assert.That(File.Exists(song.Source), Is.True);
		song.AssertCommitted();
	}

	[Test]
	public void PreparedInteractiveReuseRequiresConfirmationAndPreservesTargetIdentity()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.Copy(song.Source, song.Destination);
		var identity = Identity(song.Destination);
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative);
		Assert.That(prepared.RequiresReuseConfirmation, Is.True);
		Assert.Throws<InvalidOperationException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, false, out _));
		Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
		Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, true, out _), Is.True);
		Assert.That(Identity(song.Destination), Is.EqualTo(identity));
		song.AssertCommitted();
	}

	[Test]
	public void PreparedInteractiveReuseCannotAuthorizeReplacementWithIdenticalBytes()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.Copy(song.Source, song.Destination);
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative);
		string displaced = song.Destination + ".old";
		File.Move(song.Destination, displaced);
		File.Copy(displaced, song.Destination);
		byte[] before = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<IOException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, true, out _));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(song.Sample.Asset!.FullPath, Is.EqualTo(song.Source));
		Assert.That(File.Exists(song.Source), Is.True);
	}


	[TestCase(false)]
	[TestCase(true)]
	public void ConfirmedManifestUncertaintyAllowsOnlyAuthorizedPaths(bool overwrite)
	{
		RequireNative();
		using var song = new TemporarySong();
		string first = Path.Combine(song.Root, "first.hm.json");
		string second = Path.Combine(song.Root, "second.hm.json");
		File.WriteAllText(first, "{}");
		File.WriteAllText(second, "{}");
		if (overwrite)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
			File.WriteAllBytes(song.Destination, [9]);
		}
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative, allowOverwrite: overwrite);
		Assert.That(prepared.RetirementManifestFailures.Select(failure => failure.Path),
			Is.EquivalentTo(new[] { first, second }));
		Assert.That(prepared.OverwriteManifestFailures.Count, Is.EqualTo(overwrite ? 2 : 0));
		byte[] before = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<InvalidOperationException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, true, out _));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		prepared.AuthorizeUninspectableManifests();
		string late = Path.Combine(song.Root, "late.hm.json");
		File.WriteAllText(late, "{}");
		Assert.Throws<IOException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, true, out _));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(File.Exists(song.Source), Is.True);
		if (overwrite) Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 9 }));
		else Assert.That(File.Exists(song.Destination), Is.False);
		File.Delete(late);
		// Reprepare after refusal; no authorization transfers to a fresh intent.
		prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative, allowOverwrite: overwrite);
		prepared.AuthorizeUninspectableManifests();
		Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath, song.Document, prepared,
			JsonAssetPathMode.Relative, true, out _, out var outcome), Is.True);
		Assert.That(outcome.SourceRemoved, Is.True);
		Assert.That(File.Exists(song.Source), Is.False);
		song.AssertCommitted();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AuthorizedUnreadableManifestBecomingReadableDoesNotOverrideReference(bool overwrite)
	{
		RequireNative();
		using var song = new TemporarySong();
		string siblingPath = Path.Combine(song.Root, "sibling.hm.json");
		File.WriteAllText(siblingPath, "{}");
		if (overwrite)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
			File.WriteAllBytes(song.Destination, [9]);
		}
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative, allowOverwrite: overwrite);
		prepared.AuthorizeUninspectableManifests();
		var sibling = new SongDocument();
		sibling.Add(new SampleDefinition(sibling.AllocateObjectId(), "Reference",
			ExternalAssetIntegrity.CreateReference(overwrite ? song.Destination : song.Source) with { IsLinked = true }));
		SongDocumentStorage.Save(siblingPath, sibling);
		if (overwrite)
		{
			Assert.Throws<IOException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
				song.Document, prepared, JsonAssetPathMode.Relative, true, out _));
			Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 9 }));
		}
		else
		{
			Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath, song.Document, prepared,
				JsonAssetPathMode.Relative, true, out _, out var outcome), Is.True);
			Assert.That(outcome.SourceRemoved, Is.False);
			song.AssertCommitted();
		}
		Assert.That(File.Exists(song.Source), Is.True);
	}

	[Test]
	public void LockedManifestCanBeAuthorizedForRetirementOnWindows()
	{
		if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows exclusive sharing fixture.");
		using var song = new TemporarySong();
		string sibling = Path.Combine(song.Root, "locked.hm.json");
		File.WriteAllText(sibling, "not JSON");
		using var held = new FileStream(sibling, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
		Assert.That(SampleHistoryPersistence.CanRetireMoveSource(song.Layout.ManifestPath, song.Document,
			song.Sample, out var diagnostic), Is.True);
		Assert.That(diagnostic, Does.Contain(sibling));
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative);
		Assert.That(prepared.RetirementManifestFailures.Select(failure => failure.Path), Is.EqualTo(new[] { sibling }));
		prepared.AuthorizeUninspectableManifests();
		Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath, song.Document, prepared,
			JsonAssetPathMode.Relative, false, out _), Is.True);
		Assert.That(File.Exists(song.Source), Is.False);
		song.AssertCommitted();
	}

	[Test]
	public void InteractiveHardLinkAliasChangesOnlyPlacement()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		Assert.That(NativeStorageFile.TryCreateHardLink(song.Source, song.Destination,
			Identity(song.Source)).Status, Is.EqualTo(NativeStorageStatus.Success));
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative);
		Assert.That(prepared.IsNoOp, Is.False);
		Assert.That(prepared.IsPathOnly, Is.True);
		Assert.That(prepared.RequiresReuseConfirmation, Is.False);
		var identity = Identity(song.Source);
		uint audioRevision = song.Document.AudioRevision;
		Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, false, out _, out var outcome), Is.True);
		Assert.That(outcome.PathOnly, Is.True);
		Assert.That(song.Sample.AuthoredPlacement, Is.Not.Null);
		song.AssertCommitted();
		Assert.That(Identity(song.Source), Is.EqualTo(identity));
		Assert.That(Identity(song.Destination), Is.EqualTo(identity));
		Assert.That(song.Document.AudioRevision, Is.EqualTo(audioRevision));
		var reverse = SampleRelocationIntent.CreateHistorical(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Source);
		Assert.That(reverse.IsPathOnly, Is.True);
		Assert.That(UnpackedSongSave.ExecuteBatch(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, [reverse]).Committed, Is.True);
		Assert.That(Identity(song.Source), Is.EqualTo(identity));
		Assert.That(Identity(song.Destination), Is.EqualTo(identity));
	}

	[Test]
	public void AuthorizedOverwriteUsesExistingIdentityAndCommitsFullSong()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.WriteAllBytes(song.Destination, [9, 8, 7, 6]);
		var identity = Identity(song.Destination);
		var pcm = song.Sample.PcmData;
		var pending = song.AddPending();
		var before = File.ReadAllBytes(song.Layout.ManifestPath);
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative, allowOverwrite: true);
		Assert.That(prepared.RequiresOverwriteConfirmation, Is.True);
		Assert.That(prepared.RequiresReuseConfirmation, Is.False);
		Assert.Throws<InvalidOperationException>(() => SampleHistoryPersistence.CommitMove(
			song.Layout.ManifestPath, song.Document, prepared, JsonAssetPathMode.Relative, false, out _));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 9, 8, 7, 6 }));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(before));
		Assert.That(SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath, song.Document,
			prepared, JsonAssetPathMode.Relative, true, out _), Is.True);
		song.AssertCommitted();
		Assert.That(Identity(song.Destination), Is.EqualTo(identity));
		Assert.That(song.Sample.PcmData, Is.SameAs(pcm));
		Assert.That(pending.PendingAsset, Is.Null);
		Assert.That(song.Sample.AuthoredPlacement, Is.Not.Null);
		Assert.That(File.Exists(song.Source), Is.False);
	}

	[Test]
	public void OverwriteOptInDoesNotPermitRepairOfSameChangedSource()
	{
		RequireNative();
		using var song = new TemporarySong();
		File.WriteAllBytes(song.Source, [8]);
		Assert.Throws<IOException>(() => SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath,
			song.Document, song.Sample, song.Source, JsonAssetPathMode.Relative, allowOverwrite: true));
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 8 }));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void OverwriteProtectsOtherLiveAndDeletedButSavedSamples(bool deleted)
	{
		RequireNative();
		using var song = new TemporarySong();
		var other = song.AddPending();
		SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		string destination = other.Asset!.FullPath;
		if (deleted) song.Document.Remove(other.Id);
		byte[] manifest = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<IOException>(() => SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath,
			song.Document, song.Sample, destination, JsonAssetPathMode.Relative, allowOverwrite: true));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 4 }));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(manifest));
	}

	[Test]
	public void OverwriteProtectsReferencesInSiblingManifest()
	{
		RequireNative();
		using var song = new TemporarySong();
		var other = song.AddPending();
		SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		string destination = other.Asset!.FullPath;
		string sibling = Path.Combine(song.Root, "sibling.hm.json");
		File.Copy(song.Layout.ManifestPath, sibling);
		song.Document.Remove(other.Id);
		SongDocumentStorage.Save(song.Layout.ManifestPath, song.Document);
		Assert.Throws<IOException>(() => SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath,
			song.Document, song.Sample, destination, JsonAssetPathMode.Relative, allowOverwrite: true));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 4 }));
	}

	[Test]
	public void OverwriteRefusesMultiplyLinkedTarget()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.WriteAllBytes(song.Destination, [8]);
		string alias = song.Destination + ".alias";
		Assert.That(NativeStorageFile.TryCreateHardLink(song.Destination, alias, Identity(song.Destination)).Status,
			Is.EqualTo(NativeStorageStatus.Success));
		Assert.Throws<IOException>(() => SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath,
			song.Document, song.Sample, song.Destination, JsonAssetPathMode.Relative, allowOverwrite: true));
		Assert.That(File.ReadAllBytes(alias), Is.EqualTo(new byte[] { 8 }));
	}

	[Test]
	public void OverwriteAuthorizationCannotTransferToSubstitutedTarget()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.WriteAllBytes(song.Destination, [8]);
		var prepared = SampleHistoryPersistence.PrepareMove(song.Layout.ManifestPath, song.Document,
			song.Sample, song.Destination, JsonAssetPathMode.Relative, allowOverwrite: true);
		File.Move(song.Destination, song.Destination + ".old");
		File.WriteAllBytes(song.Destination, [8]);
		Assert.Throws<IOException>(() => SampleHistoryPersistence.CommitMove(song.Layout.ManifestPath,
			song.Document, prepared, JsonAssetPathMode.Relative, true, out _));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 8 }));
		Assert.That(File.Exists(song.Source), Is.True);
	}

	[Test]
	public void OverwriteRechecksExplicitlyKnownManifestBeforeTruncation()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.WriteAllBytes(song.Destination, [8]);
		var intent = SampleRelocationIntent.PrepareInteractive(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination, allowOverwrite: true);
		string knownDirectory = Path.Combine(song.Root, "elsewhere");
		Directory.CreateDirectory(knownDirectory);
		string known = Path.Combine(knownDirectory, "known.hm.json");
		var otherSong = new SongDocument();
		otherSong.Add(new SampleDefinition(otherSong.AllocateObjectId(), "Other",
			ExternalAssetIntegrity.CreateReference(song.Destination)));
		SongDocumentStorage.Save(known, otherSong, JsonAssetPathMode.Absolute);
		Assert.Throws<IOException>(() => UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, relocation: intent,
			additionalKnownManifests: [known]));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 8 }));
		Assert.That(File.Exists(song.Source), Is.True);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AcquiredWriteFailureRemovesIncompleteDestinationAndPreservesCommittedSong(bool overwrite)
	{
		RequireNative();
		using var song = new TemporarySong();
		if (overwrite)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
			File.WriteAllBytes(song.Destination, [9]);
		}
		var intent = SampleRelocationIntent.PrepareInteractive(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination, allowOverwrite: true);
		var original = song.Sample.Asset;
		byte[] manifest = File.ReadAllBytes(song.Layout.ManifestPath);
		Assert.Throws<IOException>(() => UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, relocation: intent,
			createHardLinkForTesting: (_, _, _) => new(NativeStorageStatus.CrossDevice),
			afterDestinationTruncateForTesting: () => throw new IOException("Injected write failure.")));
		Assert.That(File.Exists(song.Destination), Is.False);
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(manifest));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
	}

	[Test]
	public void VerifiedOverwriteSurvivesManifestFailureWithoutChangingLiveState()
	{
		RequireNative();
		using var song = new TemporarySong();
		Directory.CreateDirectory(Path.GetDirectoryName(song.Destination)!);
		File.WriteAllBytes(song.Destination, [9]);
		var intent = SampleRelocationIntent.PrepareInteractive(song.Layout, song.Document, song.Sample,
			JsonAssetPathMode.Relative, song.Destination, allowOverwrite: true);
		var original = song.Sample.Asset;
		byte[] manifest = File.ReadAllBytes(song.Layout.ManifestPath);
		var ex = Assert.Throws<IOException>(() => UnpackedSongSave.Execute(song.Layout.ManifestPath, song.Document,
			JsonAssetPathMode.Relative, null, song.Layout.ManifestPath, relocation: intent,
			beforeManifestCommitForTesting: () => throw new IOException("Injected manifest failure.")));
		Assert.That(ex!.Message, Does.Contain("Verified destination retained"));
		Assert.That(File.ReadAllBytes(song.Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(song.Source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(song.Layout.ManifestPath), Is.EqualTo(manifest));
		Assert.That(song.Sample.Asset, Is.SameAs(original));
	}

	private static byte[] ReadShared(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using var bytes = new MemoryStream();
		stream.CopyTo(bytes);
		return bytes.ToArray();
	}

	private static void RemoveDirectoryAlias(string alias)
	{
		// Remove the link entry itself before the enclosing recursive cleanup.
		// Windows junctions must not be handed to recursive directory deletion.
		try { Directory.Delete(alias, recursive: false); }
		catch (DirectoryNotFoundException) { } // Fixture creation may have failed or been skipped.
	}

	private static void CreateDirectoryAlias(string alias, string target, bool junction)
	{
		if (junction)
		{
			// mklink is a cmd.exe built-in. The fixture paths are temporary
			// directories, not user-selected paths.
			using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
				"cmd.exe", $"/d /c mklink /J \"{alias}\" \"{target}\"")
				{ UseShellExecute = false, CreateNoWindow = true })
				?? throw new InvalidOperationException("Cannot start junction fixture command.");
			process.WaitForExit();
			Assert.That(process.ExitCode, Is.Zero, "mklink /J failed.");
			return;
		}
		try { Directory.CreateSymbolicLink(alias, target); }
		catch (Exception ex) when (OperatingSystem.IsWindows()
			&& (ex is UnauthorizedAccessException
				|| (ex is IOException && (ex.HResult & 0xffff) == 1314)))
		{
			Assert.Ignore("Windows symbolic-link privilege unavailable: " + ex.Message);
		}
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

		public UnpackedSaveResult Move(Action? beforeCommit = null,
			Func<string, string, NativeFileIdentity, NativeHardLinkResult>? link = null,
			Action? beforeRetirement = null,
			Func<NativeDeletionReservation, NativeDeletionResult>? delete = null)
		{
			var intent = SampleRelocationIntent.Create(Layout, Document, Sample,
				JsonAssetPathMode.Relative, Destination);
			return UnpackedSongSave.Execute(Layout.ManifestPath, Document, JsonAssetPathMode.Relative, null,
				Layout.ManifestPath, beforeCommit, intent, createHardLinkForTesting: link,
				beforeRetirementForTesting: beforeRetirement, deleteForTesting: delete);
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
