using System;
using System.IO;
using System.Security.Cryptography;

using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class StagedStorageFileTests
{
	[Test]
	public void StageAndPublishExactBytesWithoutReplacingAnyExistingFile()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		byte[] bytes = [0, 255, 3, 4, 17];
		string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
		var staged = StagedStorageFile.Create(destination, stream => stream.Write(bytes), hash);
		Assert.That(staged.DestinationPath, Is.EqualTo(destination));
		Assert.That(Path.GetDirectoryName(staged.StagingPath), Is.EqualTo(tree.Root));
		Assert.That(staged.Sha256, Is.EqualTo(hash));
		Assert.That(File.Exists(destination), Is.False);
		Assert.That(File.ReadAllBytes(staged.StagingPath), Is.EqualTo(bytes));

		staged.PublishNew();

		Assert.That(File.Exists(staged.StagingPath), Is.False);
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
		Assert.Throws<InvalidOperationException>(staged.PublishNew);
	}

	[Test]
	public void ExistingDestinationPreventsWriterFromRunning()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		File.WriteAllText(destination, "existing");
		bool wrote = false;
		Assert.Throws<IOException>(() => StagedStorageFile.Create(destination, _ => wrote = true));
		Assert.That(wrote, Is.False);
		Assert.That(File.ReadAllText(destination), Is.EqualTo("existing"));
		Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.EqualTo(new[] { destination }));
	}

	[Test]
	public void CollisionAfterStagingLeavesBothEntriesUnchanged()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		var staged = StagedStorageFile.Create(destination, stream => stream.WriteByte(42));
		File.WriteAllText(destination, "competitor");
		Assert.Throws<IOException>(staged.PublishNew);
		Assert.That(File.ReadAllText(destination), Is.EqualTo("competitor"));
		Assert.That(File.ReadAllBytes(staged.StagingPath), Is.EqualTo(new byte[] { 42 }));

		File.Delete(destination);
		staged.PublishNew();
		Assert.That(File.ReadAllBytes(destination), Is.EqualTo(new byte[] { 42 }));
	}

	[Test]
	public void MissingParentAndDirectoryCollisionDoNotCreateFiles()
	{
		using var tree = new TemporaryTree();
		string absent = Path.Combine(tree.Root, "absent");
		Assert.Throws<IOException>(() => StagedStorageFile.Create(Path.Combine(absent, "tone.wav"),
			_ => Assert.Fail("Writer must not run.")));
		string directory = Path.Combine(tree.Root, "directory.wav");
		Directory.CreateDirectory(directory);
		Assert.Throws<IOException>(() => StagedStorageFile.Create(directory,
			_ => Assert.Fail("Writer must not run.")));
		Assert.That(Directory.GetFileSystemEntries(tree.Root), Is.EqualTo(new[] { directory }));
	}

	[Test]
	public void PartialWriterFailureRetainsDiagnosticStageWithoutPublishing()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		var failure = Assert.Throws<IOException>(() => StagedStorageFile.Create(destination, stream =>
		{
			stream.WriteByte(17);
			throw new InvalidOperationException("injected failure");
		}));
		string[] files = Directory.GetFiles(tree.Root);
		Assert.That(files, Has.Length.EqualTo(1));
		Assert.That(failure!.Message, Does.Contain(files[0]));
		Assert.That(failure.InnerException, Is.TypeOf<InvalidOperationException>());
		Assert.That(File.ReadAllBytes(files[0]), Is.EqualTo(new byte[] { 17 }));
		Assert.That(File.Exists(destination), Is.False);
	}

	[Test]
	public void IncorrectExpectedHashRefusesPublication()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		var failure = Assert.Throws<IOException>(() => StagedStorageFile.Create(destination,
			stream => stream.WriteByte(42), new string('0', 64)));
		Assert.That(failure!.InnerException, Is.TypeOf<InvalidDataException>());
		Assert.That(File.Exists(destination), Is.False);
		string[] files = Directory.GetFiles(tree.Root);
		Assert.That(files, Has.Length.EqualTo(1));
		Assert.That(File.ReadAllBytes(files[0]), Is.EqualTo(new byte[] { 42 }));
	}

	[Test]
	public void ChangedStageIsNotPublished()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		var staged = StagedStorageFile.Create(destination, stream => stream.WriteByte(42));
		File.WriteAllBytes(staged.StagingPath, [43]);
		Assert.Throws<InvalidDataException>(staged.PublishNew);
		Assert.That(File.Exists(destination), Is.False);
		Assert.That(File.ReadAllBytes(staged.StagingPath), Is.EqualTo(new byte[] { 43 }));
	}

	[Test]
	public void AnchorResolvesExistingDirectoryButDoesNotCreateMissingDirectory()
	{
		using var tree = new TemporaryTree();
		Assert.That(StorageDirectoryAnchor.Resolve(tree.Root), Is.EqualTo(tree.Root));
		string missing = Path.Combine(tree.Root, "missing");
		Assert.Throws<IOException>(() => StorageDirectoryAnchor.Resolve(missing));
		Assert.That(Directory.Exists(missing), Is.False);
	}

	[Test]
	public void ExplicitAnchorMayResolveAliasButDescendantAliasesAreNotFollowed()
	{
		using var tree = new TemporaryTree();
		string actual = Path.Combine(tree.Root, "actual");
		string nested = Path.Combine(actual, "nested");
		Directory.CreateDirectory(nested);
		string alias = Path.Combine(tree.Root, "alias");
		string descendantAlias = Path.Combine(nested, "redirect");
		CreateDirectoryLink(alias, actual);
		try
		{
			Assert.That(StorageDirectoryAnchor.Resolve(Path.Combine(alias, "nested")), Is.EqualTo(nested));
			CreateDirectoryLink(descendantAlias, actual);
			try
			{
				string destination = Path.Combine(descendantAlias, "tone.wav");
				Assert.Throws<IOException>(() => StagedStorageFile.Create(destination,
					_ => Assert.Fail("Writer must not run.")));
				Assert.That(File.Exists(Path.Combine(actual, "tone.wav")), Is.False);
			}
			finally { Directory.Delete(descendantAlias); }
		}
		finally { Directory.Delete(alias); }
	}

	[Test]
	public void DestinationSymlinkCreatedAfterStagingIsNotFollowed()
	{
		using var tree = new TemporaryTree();
		string destination = Path.Combine(tree.Root, "tone.wav");
		string sentinel = Path.Combine(tree.Root, "sentinel.wav");
		File.WriteAllText(sentinel, "unchanged");
		var staged = StagedStorageFile.Create(destination, stream => stream.WriteByte(42));
		try { File.CreateSymbolicLink(destination, sentinel); }
		catch (Exception ex) when (CannotCreateWindowsLink(ex))
		{
			Assert.Ignore("This Windows test process is not permitted to create symbolic links.");
		}
		try
		{
			Assert.Throws<IOException>(staged.PublishNew);
			Assert.That(File.ReadAllText(sentinel), Is.EqualTo("unchanged"));
			Assert.That(File.ReadAllBytes(staged.StagingPath), Is.EqualTo(new byte[] { 42 }));
		}
		finally { File.Delete(destination); }
	}

	private static bool CannotCreateWindowsLink(Exception ex)
		=> OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException
			|| (ex is IOException && (ex.HResult & 0xffff) == 1314));

	private static void CreateDirectoryLink(string link, string target)
	{
		try { Directory.CreateSymbolicLink(link, target); }
		catch (Exception ex) when (CannotCreateWindowsLink(ex))
		{
			Assert.Ignore("This Windows test process is not permitted to create symbolic links.");
		}
	}

	private sealed class TemporaryTree : IDisposable
	{
		public TemporaryTree()
		{
			Root = Path.Combine(StorageDirectoryAnchor.Resolve(Path.GetFullPath(Path.GetTempPath())),
				"heresy-stage-test-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
		}

		public string Root { get; }
		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
