using System;
using System.IO;
using System.Runtime.InteropServices;

using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class NativeStorageFileTests
{
	[Test]
	public void ReadOnlyIdentityFollowsRelativeAndNoncanonicalPaths()
	{
		RequireFollowingPlatform();
		using var tree = new TemporaryTree();
		string source = tree.Write("source-é.wav");
		string other = tree.Write("other.wav");
		string directory = Path.Combine(tree.Root, "subdir");
		Directory.CreateDirectory(directory);
		var identity = RequireFollowingIdentity(source);
		Assert.That(RequireFollowingIdentity(Path.Combine(directory, "..", "source-é.wav")), Is.EqualTo(identity));
		Assert.That(RequireFollowingIdentity(Path.GetRelativePath(Directory.GetCurrentDirectory(), source)), Is.EqualTo(identity));
		Assert.That(RequireFollowingIdentity(other), Is.Not.EqualTo(identity));
		Assert.That(NativeStorageFile.InspectFollowingAliases(Path.Combine(tree.Root, "missing.wav")).Status,
			Is.EqualTo(NativeStorageStatus.Missing));
		Assert.That(NativeStorageFile.InspectFollowingAliases(directory).Status, Is.Not.EqualTo(NativeStorageStatus.Success));
	}

	[Test]
	public void ReadOnlyIdentityFollowsSymbolicLinksWithoutRelaxingStrictInspection()
	{
		RequireFollowingPlatform();
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string link = Path.Combine(tree.Root, "alias.wav");
		try { File.CreateSymbolicLink(link, source); }
		catch (Exception ex) when (OperatingSystem.IsWindows()
			&& (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) == 1314)))
		{
			Assert.Ignore("Windows symbolic link privilege unavailable.");
		}
		try
		{
			Assert.That(RequireFollowingIdentity(link), Is.EqualTo(RequireFollowingIdentity(source)));
			Assert.That(NativeStorageFile.Inspect(link).Status, Is.EqualTo(NativeStorageStatus.UnsafePath));
			File.Delete(source);
			Assert.That(NativeStorageFile.InspectFollowingAliases(link).Status, Is.EqualTo(NativeStorageStatus.Missing));
		}
		finally { File.Delete(link); }
	}

	[Test]
	public void ReadOnlyIdentityRecognizesHardLinks()
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Fixture uses the existing Windows/Linux hard-link backend.");
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string target = Path.Combine(tree.Root, "alias.wav");
		var identity = RequireFollowingIdentity(source);
		Assert.That(NativeStorageFile.TryCreateHardLink(source, target, identity).Status, Is.EqualTo(NativeStorageStatus.Success));
		Assert.That(RequireFollowingIdentity(target), Is.EqualTo(identity));
	}

	private static void RequireFollowingPlatform()
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
			Assert.Ignore("Read-only identity backend unavailable.");
	}

	private static NativeFileIdentity RequireFollowingIdentity(string path)
	{
		var probe = NativeStorageFile.InspectFollowingAliases(path);
		Assert.That(probe.Status, Is.EqualTo(NativeStorageStatus.Success), probe.ToString());
		return probe.Information!.Value.Identity;
	}

	[Test]
	public void EqualBytesDoNotEstablishEqualPhysicalIdentity()
	{
		using var tree = new TemporaryTree();
		string first = tree.Write("first.wav");
		string second = tree.Write("second.wav");
		NativeFileInformation a = RequireIdentity(first);
		NativeFileInformation b = RequireIdentity(second);
		Assert.That(a.Identity, Is.Not.EqualTo(b.Identity));
		Assert.That(a.LinkCount, Is.EqualTo(1u));
		Assert.That(b.LinkCount, Is.EqualTo(1u));
		Assert.That(RequireIdentity(first), Is.EqualTo(a));
	}

	[Test]
	public void HardLinkPreservesIdentityBytesAndBothNames()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source-é.wav");
		string destination = Path.Combine(tree.Root, "destination-音.wav");
		NativeFileInformation before = RequireIdentity(source);
		NativeHardLinkResult result = NativeStorageFile.TryCreateHardLink(source, destination, before.Identity);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Success), result.ToString());
		Assert.That(result.CreatedEntry, Is.True);
		NativeFileInformation a = RequireIdentity(source);
		NativeFileInformation b = RequireIdentity(destination);
		Assert.That(a.Identity, Is.EqualTo(before.Identity));
		Assert.That(b.Identity, Is.EqualTo(before.Identity));
		Assert.That(a.LinkCount, Is.EqualTo(2u));
		Assert.That(b.LinkCount, Is.EqualTo(2u));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
		File.Delete(destination); // fixture cleanup only, not PAL deletion
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
	}

	[Test]
	public void OccupiedDestinationAndSamePathAreNeverReplaced()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string destination = tree.Write("occupied.wav");
		File.WriteAllBytes(destination, [9]);
		var before = RequireIdentity(source);
		var occupied = RequireIdentity(destination);
		foreach (string path in new[] { destination, source })
		{
			var result = NativeStorageFile.TryCreateHardLink(source, path, before.Identity);
			Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Collision));
			Assert.That(result.CreatedEntry, Is.False);
		}
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
		Assert.That(RequireIdentity(destination), Is.EqualTo(occupied));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 9 }));
	}

	[Test]
	public void ReplacedSourceCannotBeLinkedUsingPriorIdentity()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		// Retain the old inode via a different name, preventing reuse.
		File.Move(source, Path.Combine(tree.Root, "retired.wav"));
		tree.Write("source.wav");
		string target = Path.Combine(tree.Root, "new.wav");
		var result = NativeStorageFile.TryCreateHardLink(source, target, before.Identity);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.VerificationFailed));
		Assert.That(result.CreatedEntry, Is.False);
		Assert.That(File.Exists(target), Is.False);
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void DirectoryMissingAndNoncanonicalPathsAreNotFileIdentities()
	{
		using var tree = new TemporaryTree();
		Assert.That(NativeStorageFile.Inspect(tree.Root).Status, Is.EqualTo(NativeStorageStatus.NotRegularFile));
		Assert.That(NativeStorageFile.Inspect(Path.Combine(tree.Root, "missing")).Status,
			Is.EqualTo(NativeStorageStatus.Missing));
		Assert.That(NativeStorageFile.Inspect(Path.Combine(tree.Root, ".", "file.wav")).Status,
			Is.EqualTo(NativeStorageStatus.UnsafePath));
	}

	[Test]
	public void MissingDestinationParentIsNotCreated()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		string missing = Path.Combine(tree.Root, "missing");
		var result = NativeStorageFile.TryCreateHardLink(source, Path.Combine(missing, "tone.wav"), before.Identity);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Missing));
		Assert.That(result.CreatedEntry, Is.False);
		Assert.That(Directory.Exists(missing), Is.False);
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
	}

	[Test]
	public void SymbolicLinkIsNotAnOrdinarySourceOrDestination()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string link = Path.Combine(tree.Root, "alias.wav");
		try { File.CreateSymbolicLink(link, source); }
		catch (Exception ex) when (OperatingSystem.IsWindows()
			&& (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) == 1314)))
		{
			Assert.Ignore("Windows symbolic link privilege unavailable.");
		}
		try
		{
			Assert.That(NativeStorageFile.Inspect(link).Status, Is.EqualTo(NativeStorageStatus.UnsafePath));
			var before = RequireIdentity(source);
			var result = NativeStorageFile.TryCreateHardLink(source, link, before.Identity);
			Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.UnsafePath));
			Assert.That(result.CreatedEntry, Is.False);
			Assert.That(RequireIdentity(source), Is.EqualTo(before));
		}
		finally { File.Delete(link); }
	}

	[Test]
	public void LinuxFifoIsRejectedWithoutOpeningItsDataStream()
	{
		if (!OperatingSystem.IsLinux())
			Assert.Ignore("Linux FIFO fixture.");
		using var tree = new TemporaryTree();
		string fifo = Path.Combine(tree.Root, "pipe");
		Assert.That(Mkfifo(fifo, 384u), Is.Zero, "mkfifo (0600)");
		try
		{
			Assert.That(NativeStorageFile.Inspect(fifo).Status, Is.EqualTo(NativeStorageStatus.NotRegularFile));
		}
		finally { File.Delete(fifo); }
	}

	[Test]
	public void DisposingUnarmedDeletionReservationLeavesSourceAndOtherNameIntact()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string destination = Path.Combine(tree.Root, "destination.wav");
		var before = RequireIdentity(source);
		using (var reservation = RequireReservation(source, before.Identity))
		{
			Assert.That(reservation.Guarantee, Is.EqualTo(OperatingSystem.IsWindows()
				? NativeDeletionGuarantee.WindowsDeleteAccess : NativeDeletionGuarantee.PosixIdentityOnly));
			var result = NativeStorageFile.TryCreateHardLink(source, destination, before.Identity);
			Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Success), result.ToString());
			Assert.That(File.Exists(source), Is.True);
		}
		Assert.That(RequireIdentity(source).Identity, Is.EqualTo(before.Identity));
		Assert.That(RequireIdentity(destination).Identity, Is.EqualTo(before.Identity));
		Assert.That(RequireIdentity(source).LinkCount, Is.EqualTo(2u));
	}

	[Test]
	public void ExplicitRetirementRemovesOnlyReservedNameAndPreservesLinkedBytes()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string destination = Path.Combine(tree.Root, "destination.wav");
		var before = RequireIdentity(source);
		using var reservation = RequireReservation(source, before.Identity);
		var linked = NativeStorageFile.TryCreateHardLink(source, destination, before.Identity);
		Assert.That(linked.Status, Is.EqualTo(NativeStorageStatus.Success), linked.ToString());
		var result = reservation.Delete();
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Success), result.ToString());
		Assert.That(result.Disposition, Is.Not.EqualTo(NativeDeletionDisposition.None));
		Assert.That(File.Exists(source), Is.False);
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
		Assert.That(RequireIdentity(destination), Is.EqualTo(before));
		Assert.Throws<ObjectDisposedException>(() => reservation.Delete());
	}

	[Test]
	public void DisposedReservationCannotBeArmedLater()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		using var reservation = RequireReservation(source, before.Identity);
		reservation.Dispose();
		reservation.Dispose();
		Assert.Throws<ObjectDisposedException>(() => reservation.Delete());
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
	}

	[Test]
	public void ReservationRefusesWrongIdentityBeforeAcquisition()
	{
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string other = tree.Write("other.wav");
		var before = RequireIdentity(source);
		var result = NativeStorageFile.TryReserveDeletion(source, RequireIdentity(other).Identity);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.VerificationFailed));
		Assert.That(result.Reservation, Is.Null);
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
	}

	[Test]
	public void LinuxReservationRejectsPathSubstitutionAtRetirement()
	{
		if (!OperatingSystem.IsLinux())
			Assert.Ignore("Linux pathname retirement fixture.");
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		using var reservation = RequireReservation(source, before.Identity);
		string moved = Path.Combine(tree.Root, "original.wav");
		File.Move(source, moved);
		tree.Write("source.wav");
		File.WriteAllBytes(source, [9]);
		var replacement = RequireIdentity(source);
		var result = reservation.Delete();
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.VerificationFailed));
		Assert.That(result.Disposition, Is.EqualTo(NativeDeletionDisposition.None));
		Assert.That(RequireIdentity(source), Is.EqualTo(replacement));
		Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 9 }));
		Assert.That(RequireIdentity(moved), Is.EqualTo(before));
	}

	[Test]
	public void WindowsExistingReaderWithoutDeleteSharingPreventsReservation()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Windows sharing fixture.");
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		using (var reader = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
		{
			var result = NativeStorageFile.TryReserveDeletion(source, before.Identity);
			Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.SharingViolation), result.ToString());
			Assert.That(result.Reservation, Is.Null);
			Assert.That(reader.ReadByte(), Is.EqualTo(1));
		}
		using (var reservation = RequireReservation(source, before.Identity))
			Assert.That(File.Exists(source), Is.True);
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
	}

	[Test]
	public void WindowsReservationBlocksNewIncompatibleReaderButAllowsCompatibleReader()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Windows sharing fixture.");
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		using (var reservation = RequireReservation(source, before.Identity))
		{
			Assert.Throws<IOException>(() =>
			{
				using var blocked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
			});
			using var compatible = new FileStream(source, FileMode.Open, FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete);
			Assert.That(compatible.ReadByte(), Is.EqualTo(1));
		}
		using var ordinary = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
		Assert.That(ordinary.ReadByte(), Is.EqualTo(1));
	}

	[Test]
	public void WindowsRetirementWithCompatibleReaderPreservesOtherLinkAndOpenData()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Windows disposition fixture.");
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		string destination = Path.Combine(tree.Root, "destination.wav");
		var before = RequireIdentity(source);
		using (var reader = new FileStream(source, FileMode.Open, FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete))
		{
			using var reservation = RequireReservation(source, before.Identity);
			var linked = NativeStorageFile.TryCreateHardLink(source, destination, before.Identity);
			Assert.That(linked.Status, Is.EqualTo(NativeStorageStatus.Success), linked.ToString());
			var result = reservation.Delete();
			Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Success), result.ToString());
			if (result.Disposition == NativeDeletionDisposition.Removed)
				Assert.That(File.Exists(source), Is.False);
			else
				Assert.That(result.Disposition, Is.EqualTo(NativeDeletionDisposition.AcceptedMayBeDeferred));
			Assert.That(reader.ReadByte(), Is.EqualTo(1));
		}
		Assert.That(File.Exists(source), Is.False);
		Assert.That(RequireIdentity(destination), Is.EqualTo(before));
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void WindowsReadOnlySourceIsNotSilentlyForcedDeleted()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Windows read-only disposition fixture.");
		using var tree = new TemporaryTree();
		string source = tree.Write("source.wav");
		var before = RequireIdentity(source);
		File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);
		try
		{
			var acquired = NativeStorageFile.TryReserveDeletion(source, before.Identity);
			if (acquired.Status == NativeStorageStatus.Success)
			{
				using var reservation = acquired.Reservation!;
				var result = reservation.Delete();
				Assert.That(result.Status, Is.Not.EqualTo(NativeStorageStatus.Success), result.ToString());
				Assert.That(result.Disposition, Is.EqualTo(NativeDeletionDisposition.None));
			}
			else
				Assert.That(acquired.Reservation, Is.Null);
			Assert.That(File.Exists(source), Is.True);
			Assert.That(File.GetAttributes(source).HasFlag(FileAttributes.ReadOnly), Is.True);
			Assert.That(RequireIdentity(source), Is.EqualTo(before));
		}
		finally
		{
			if (File.Exists(source))
				File.SetAttributes(source, File.GetAttributes(source) & ~FileAttributes.ReadOnly);
		}
	}

	[Test]
	public void WindowsCaseAliasIsTheSameIdentityOnCaseInsensitiveVolume()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Windows case alias fixture.");
		using var tree = new TemporaryTree();
		string source = tree.Write("Tone.wav");
		string alias = Path.Combine(tree.Root, "tone.wav");
		if (!File.Exists(alias))
			Assert.Ignore("Test directory has case-sensitive lookup.");
		var before = RequireIdentity(source);
		Assert.That(RequireIdentity(alias).Identity, Is.EqualTo(before.Identity));
		var result = NativeStorageFile.TryCreateHardLink(source, alias, before.Identity);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Collision));
		Assert.That(result.CreatedEntry, Is.False);
		Assert.That(RequireIdentity(source), Is.EqualTo(before));
	}

	private static NativeDeletionReservation RequireReservation(string path, NativeFileIdentity identity)
	{
		var result = NativeStorageFile.TryReserveDeletion(path, identity);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Success), result.ToString());
		Assert.That(result.Reservation, Is.Not.Null);
		return result.Reservation!;
	}

	private static NativeFileInformation RequireIdentity(string path)
	{
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
			Assert.Ignore("Native identity not implemented for this platform.");
		var result = NativeStorageFile.Inspect(path);
		Assert.That(result.Status, Is.EqualTo(NativeStorageStatus.Success), result.ToString());
		Assert.That(result.Information, Is.Not.Null);
		return result.Information!.Value;
	}

	[DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
	private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

	private sealed class TemporaryTree : IDisposable
	{
		public TemporaryTree()
		{
			Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
				"heresy-native-storage-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
		}
		public string Root { get; }
		public string Write(string name)
		{
			string path = Path.Combine(Root, name);
			File.WriteAllBytes(path, [1, 2, 3]);
			return path;
		}
		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
