using System;
using System.Linq;

using Avalonia.Platform.Storage;

using Heresy.Core.Persistence;
using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SongSaveFilePickerTests
{
	[TestCase(null, null, "song.hm", "hm", SongSaveFilePicker.PackageName)]
	[TestCase("song.hm", null, "song.hm", "hm", SongSaveFilePicker.PackageName)]
	[TestCase("song.hm.json", JsonAssetPathMode.Relative, "song.hm.json", "hm.json", SongSaveFilePicker.RelativeName)]
	[TestCase("song.hm.json", JsonAssetPathMode.Absolute, "song.hm.json", "hm.json", SongSaveFilePicker.AbsoluteName)]
	[TestCase("mix.v2.HM.JSON", JsonAssetPathMode.Absolute, "mix.v2.hm.json", "hm.json", SongSaveFilePicker.AbsoluteName)]
	[TestCase("song.hm.json", null, "song.hm.json", "hm.json", SongSaveFilePicker.RelativeName)]
	public void OptionsPreselectCurrentFormatAndMode(string? path, JsonAssetPathMode? mode,
		string fileName, string extension, string filterName)
	{
		var options = SongSaveFilePicker.CreateOptions(path, mode);
		Assert.That(options.SuggestedFileName, Is.EqualTo(fileName));
		Assert.That(options.DefaultExtension, Is.EqualTo(extension));
		Assert.That(options.SuggestedFileType!.Name, Is.EqualTo(filterName));
		Assert.That(options.FileTypeChoices![0], Is.SameAs(options.SuggestedFileType));
		Assert.That(options.FileTypeChoices!.Select(type => type.Name), Is.EquivalentTo(new[]
		{
			SongSaveFilePicker.PackageName, SongSaveFilePicker.RelativeName, SongSaveFilePicker.AbsoluteName,
		}));
		Assert.That(options.FileTypeChoices!.Single(type => type.Name == SongSaveFilePicker.PackageName).Patterns,
			Is.EqualTo(new[] { "*.hm" }));
		Assert.That(options.FileTypeChoices!.Where(type => type.Name != SongSaveFilePicker.PackageName)
			.All(type => type.Patterns!.SequenceEqual(new[] { "*.hm.json" })), Is.True);
		Assert.That(options.ShowOverwritePrompt, Is.True);
	}

	[TestCase(SongSaveFilePicker.RelativeName, JsonAssetPathMode.Relative)]
	[TestCase(SongSaveFilePicker.AbsoluteName, JsonAssetPathMode.Absolute)]
	public void ReturnedNameDistinguishesIdenticalGlobs(string name, JsonAssetPathMode expected)
	{
		// Some providers reconstruct the selected filter instead of returning
		// the same object supplied in options.
		var returned = new FilePickerFileType(name) { Patterns = new[] { "*.hm.json" } };
		Assert.That(SongSaveFilePicker.GetSelectedJsonMode("song.hm.json", returned), Is.EqualTo(expected));
	}

	[Test]
	public void UnreportedOrUnknownFilterDoesNotGuessJsonMode()
	{
		Assert.That(SongSaveFilePicker.GetSelectedJsonMode("song.hm.json", null), Is.Null);
		var unknown = new FilePickerFileType("Unknown JSON") { Patterns = new[] { "*.hm.json" } };
		Assert.That(SongSaveFilePicker.GetSelectedJsonMode("song.hm.json", unknown), Is.Null);
		Assert.That(SongSaveFilePicker.GetSelectedJsonMode("song.hm", null), Is.Null);
	}

	[TestCase("song.hm", SongSaveFilePicker.RelativeName)]
	[TestCase("song.hm", SongSaveFilePicker.AbsoluteName)]
	[TestCase("song.hm.json", SongSaveFilePicker.PackageName)]
	[TestCase("song.txt", SongSaveFilePicker.AbsoluteName)]
	public void InconsistentDestinationAndFilterAreRejected(string path, string filter)
	{
		Assert.Throws<InvalidOperationException>(() =>
			SongSaveFilePicker.GetSelectedJsonMode(path, new FilePickerFileType(filter)));
	}
}
