using System;
using System.IO;

using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class StoragePathInspectionTests
{
	[Test]
	public void ExistingFilesAndDirectoriesAreDistinguishedWithoutModification()
	{
		using var tree = new TemporaryTree();
		string file = Path.Combine(tree.Root, "tone.wav");
		File.WriteAllBytes(file, [1, 2, 3]);

		Assert.That(StoragePathInspector.Inspect(tree.Root), Is.EqualTo(
			new StoragePathInspection(StoragePathStatus.ExistingDirectory, tree.Root)));
		Assert.That(StoragePathInspector.Inspect(file), Is.EqualTo(
			new StoragePathInspection(StoragePathStatus.ExistingFileEntry, file)));
		Assert.That(File.ReadAllBytes(file), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void MissingAncestorIsReportedWithoutCreatingIt()
	{
		using var tree = new TemporaryTree();
		string missing = Path.Combine(tree.Root, "new");
		string file = Path.Combine(missing, "nested", "tone.wav");
		Assert.That(StoragePathInspector.Inspect(file), Is.EqualTo(
			new StoragePathInspection(StoragePathStatus.Missing, missing)));
		Assert.That(Directory.Exists(missing), Is.False);
		Assert.That(StoragePathInspector.Inspect(Path.Combine(tree.Root, "missing.wav")).Status,
			Is.EqualTo(StoragePathStatus.Missing));
	}

	[Test]
	public void FileInAncestorPositionIsNotAMissingDestination()
	{
		using var tree = new TemporaryTree();
		string file = Path.Combine(tree.Root, "occupied");
		File.WriteAllText(file, "unchanged");
		Assert.That(StoragePathInspector.Inspect(Path.Combine(file, "tone.wav")), Is.EqualTo(
			new StoragePathInspection(StoragePathStatus.NonDirectoryAncestor, file)));
		Assert.That(File.ReadAllText(file), Is.EqualTo("unchanged"));
	}

	[Test]
	public void RelativeAndUnnormalizedPathsAreRejected()
	{
		using var tree = new TemporaryTree();
		foreach (string path in new[]
		{
			Path.Combine("pcm", "tone.wav"),
			Path.Combine(tree.Root, ".", "tone.wav"),
			Path.Combine(tree.Root, "absent", "..", "tone.wav"),
		})
			Assert.That(StoragePathInspector.Inspect(path).Status,
				Is.EqualTo(StoragePathStatus.InvalidPath), path);
	}

	[TestCase("CON.wav")]
	[TestCase("COM1.wav")]
	[TestCase("LPT².wav")]
	[TestCase("tone.wav:stream")]
	[TestCase("tone.wav.")]
	[TestCase("tone.wav ")]
	public void WindowsAliasesAreRejectedEvenBelowMissingAncestors(string name)
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Win32 filename alias policy.");
		using var tree = new TemporaryTree();
		string path = Path.Combine(tree.Root, "absent", name);
		Assert.That(StoragePathInspector.Inspect(path).Status, Is.EqualTo(StoragePathStatus.InvalidPath));
	}

	[Test]
	public void WindowsDeviceNamespaceIsNotAnOrdinaryStoragePath()
	{
		if (!OperatingSystem.IsWindows())
			Assert.Ignore("Win32 device namespace policy.");
		Assert.That(StoragePathInspector.Inspect(@"\\?\C:\tone.wav").Status,
			Is.EqualTo(StoragePathStatus.InvalidPath));
		Assert.That(StoragePathInspector.Inspect(@"\\.\C:\tone.wav").Status,
			Is.EqualTo(StoragePathStatus.InvalidPath));
	}

	[Test]
	public void DirectoryLinkIsRejectedBeforeInspectingDescendants()
	{
		using var tree = new TemporaryTree();
		string outside = Path.Combine(tree.Root, "outside");
		Directory.CreateDirectory(outside);
		string sentinel = Path.Combine(outside, "tone.wav");
		File.WriteAllText(sentinel, "untouched");
		string link = Path.Combine(tree.Root, "linked");
		CreateLink(link, outside, directory: true);
		try
		{
			Assert.That(StoragePathInspector.Inspect(link), Is.EqualTo(
				new StoragePathInspection(StoragePathStatus.LinkOrReparsePoint, link)));
			Assert.That(StoragePathInspector.Inspect(Path.Combine(link, "tone.wav")), Is.EqualTo(
				new StoragePathInspection(StoragePathStatus.LinkOrReparsePoint, link)));
			Assert.That(StoragePathInspector.Inspect(Path.Combine(link, "missing.wav")), Is.EqualTo(
				new StoragePathInspection(StoragePathStatus.LinkOrReparsePoint, link)));
			Assert.That(File.ReadAllText(sentinel), Is.EqualTo("untouched"));
		}
		finally { Directory.Delete(link); }
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FileLinkIncludingDanglingLinkIsNotAnOrdinaryFileOrFreeDestination(bool dangling)
	{
		using var tree = new TemporaryTree();
		string target = Path.Combine(tree.Root, "target.wav");
		if (!dangling) File.WriteAllText(target, "untouched");
		string link = Path.Combine(tree.Root, "linked.wav");
		CreateLink(link, target, directory: false);
		try
		{
			Assert.That(StoragePathInspector.Inspect(link), Is.EqualTo(
				new StoragePathInspection(StoragePathStatus.LinkOrReparsePoint, link)));
			if (!dangling) Assert.That(File.ReadAllText(target), Is.EqualTo("untouched"));
		}
		finally { File.Delete(link); }
	}

	private static void CreateLink(string path, string target, bool directory)
	{
		try
		{
			if (directory) Directory.CreateSymbolicLink(path, target);
			else File.CreateSymbolicLink(path, target);
		}
		catch (Exception ex) when (OperatingSystem.IsWindows()
			&& (ex is UnauthorizedAccessException
				|| (ex is IOException && (ex.HResult & 0xffff) == 1314)))
		{
			Assert.Ignore("This Windows test process is not permitted to create symbolic links.");
		}
	}

	private sealed class TemporaryTree : IDisposable
	{
		public TemporaryTree()
		{
			// Resolve platform-provided temporary-directory aliases for the
			// fixture only (e.g. /var -> /private/var on macOS). The inspector
			// itself deliberately refuses to follow them.
			string temp = Path.GetFullPath(Path.GetTempPath());
			string root = Path.GetPathRoot(temp)!;
			string current = root;
			foreach (string part in temp[root.Length..].Split(
				[Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
				StringSplitOptions.RemoveEmptyEntries))
			{
				current = Path.Combine(current, part);
				var info = new DirectoryInfo(current);
				if (info.LinkTarget is not null)
					current = info.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
			}
			Root = Path.Combine(current, "heresy-storage-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
		}

		public string Root { get; }
		public void Dispose() => Directory.Delete(Root, recursive: true);
	}
}
