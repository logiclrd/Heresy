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
