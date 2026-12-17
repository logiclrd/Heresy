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
		Assert.That(options.FileTypeChoices!.Single(type => type.Name == filterName), Is.SameAs(options.SuggestedFileType));
		Assert.That(options.FileTypeChoices!.Select(type => type.Name), Is.EqualTo(new[]
		{
			SongSaveFilePicker.PackageName, SongSaveFilePicker.RelativeName, SongSaveFilePicker.AbsoluteName,
		}));
		Assert.That(options.FileTypeChoices!.Single(type => type.Name == SongSaveFilePicker.PackageName).Patterns,
			Is.EqualTo(new[] { "*.hm" }));
		Assert.That(options.FileTypeChoices!.Where(type => type.Name != SongSaveFilePicker.PackageName)
			.All(type => type.Patterns!.SequenceEqual(new[] { "*.hm.json" })), Is.True);
		Assert.That(options.ShowOverwritePrompt, Is.True);
	}

	[TestCase(null, null, "song", SongSaveFilePicker.PackageName)]
	[TestCase("empty.hm", null, "empty", SongSaveFilePicker.PackageName)]
	[TestCase("mix.v2.hm", null, "mix.v2", SongSaveFilePicker.PackageName)]
	[TestCase("song.hm.json", JsonAssetPathMode.Relative, "song.hm", SongSaveFilePicker.RelativeName)]
	[TestCase("song.hm.json", JsonAssetPathMode.Absolute, "song.hm", SongSaveFilePicker.AbsoluteName)]
	[TestCase("mix.v2.HM.JSON", JsonAssetPathMode.Absolute, "mix.v2.hm", SongSaveFilePicker.AbsoluteName)]
	public void MacOptionsLeaveFinalExtensionToAppKitAndSelectByFilterIdentity(
		string? path, JsonAssetPathMode? mode, string name, string filter)
	{
		var options = SongSaveFilePicker.CreateMacOptions(path, mode);
		Assert.That(options.SuggestedFileName, Is.EqualTo(name));
		Assert.That(options.DefaultExtension, Is.Null);
		Assert.That(options.SuggestedFileType!.Name, Is.EqualTo(filter));
		Assert.That(options.FileTypeChoices!.Single(type => type.Name == filter), Is.SameAs(options.SuggestedFileType));
		Assert.That(options.ShowOverwritePrompt, Is.True);
	}

	[TestCase(null, null, "song", SongSaveFilePicker.PackageName)]
	[TestCase("empty.hm", null, "empty", SongSaveFilePicker.PackageName)]
	[TestCase("mix.v2.hm", null, "mix.v2", SongSaveFilePicker.PackageName)]
	[TestCase("song.hm.json", JsonAssetPathMode.Relative, "song", SongSaveFilePicker.RelativeName)]
	[TestCase("song.hm.json", JsonAssetPathMode.Absolute, "song", SongSaveFilePicker.AbsoluteName)]
	[TestCase("mix.v2.HM.JSON", JsonAssetPathMode.Absolute, "mix.v2", SongSaveFilePicker.AbsoluteName)]
	[TestCase("mix.json.hm.json", JsonAssetPathMode.Relative, "mix.json", SongSaveFilePicker.RelativeName)]
	public void CustomMacOptionsKeepTheBaseNameAndFormatSeparate(
		string? path, JsonAssetPathMode? mode, string name, string filter)
	{
		var options = SongSaveFilePicker.CreateMacNativeOptions(path, mode);
		Assert.That(options.SuggestedFileName, Is.EqualTo(name));
		Assert.That(options.DefaultExtension, Is.Null);
		Assert.That(options.SuggestedFileType!.Name, Is.EqualTo(filter));
		Assert.That(options.FileTypeChoices!.Single(type => type.Name == filter), Is.SameAs(options.SuggestedFileType));
		Assert.That(options.ShowOverwritePrompt, Is.True);
	}

	[TestCase(JsonAssetPathMode.Relative, 1)]
	[TestCase(JsonAssetPathMode.Absolute, 2)]
	public void JsonFiltersHaveIdenticalGlobsDistinctMimeTypesAndStableOrder(JsonAssetPathMode mode, int index)
	{
		var options = SongSaveFilePicker.CreateOptions("song.hm.json", mode);
		var filters = options.FileTypeChoices!;
		Assert.That(filters.Select(type => type.Name), Is.EqualTo(new[]
		{
			SongSaveFilePicker.PackageName, SongSaveFilePicker.RelativeName, SongSaveFilePicker.AbsoluteName,
		}));
		Assert.That(options.SuggestedFileType, Is.SameAs(filters[index]));
		Assert.That(filters[1].Patterns, Is.EqualTo(new[] { "*.hm.json" }));
		Assert.That(filters[2].Patterns, Is.EqualTo(new[] { "*.hm.json" }));
		Assert.That(filters[1].MimeTypes, Is.EqualTo(new[] { "application/heresy+json;assetPathMode=relative" }));
		Assert.That(filters[2].MimeTypes, Is.EqualTo(new[] { "application/heresy+json;assetPathMode=absolute" }));
	}

	[TestCase("song.hm.json", 2, "song.hm.json")]
	[TestCase("song.hm.json", 3, "song.hm.json")]
	[TestCase("song.hm.json", 1, "song.hm")]
	[TestCase("song.hm", 2, "song.hm.json")]
	[TestCase("song.hm", 3, "song.hm.json")]
	[TestCase("mix.v2.hm.json", 1, "mix.v2.hm")]
	[TestCase("mix.v2.hm", 3, "mix.v2.hm.json")]
	[TestCase("song.hm.hm.json", 2, "song.hm.hm.json")]
	[TestCase("empty", 2, "empty.hm.json")]
	[TestCase("mix.v2", 1, "mix.v2.hm")]
	[TestCase("mix.v2.hm.json", 3, "mix.v2.hm.json")]
	[TestCase("mix.v2", 3, "mix.v2.hm.json")]
	// A bare .json suffix can be a legitimate dotted basename, not
	// evidence that a native picker shortened our compound suffix.
	[TestCase("trimtest.json", 3, "trimtest.json.hm.json")]
	[TestCase("trimtest.json.hm.json", 1, "trimtest.json.hm")]
	[TestCase("trimtest.hm.json", 3, "trimtest.hm.json")]
	[TestCase("", 1, "")]
	public void TypeChangeReplacesCompleteSuffixWithoutDamagingBasename(string name, int index, string expected)
	{
		Assert.That(SongSaveFilePicker.FileNameForTypeChange(name, index), Is.EqualTo(expected));
	}

	[TestCase("some.v4", 2, "some.v4.hm.json")]
	[TestCase("some.v4", 1, "some.v4.hm")]
	[TestCase("some.v4.hm", 3, "some.v4.hm.json")]
	[TestCase("some.v4.hm.json", 1, "some.v4.hm")]
	[TestCase("some.v4.hm.json", 2, null)]
	[TestCase("some.v4.HM.JSON", 3, null)]
	[TestCase("some.v4.HM", 1, null)]
	public void SaveNameCorrectionRequiresConfirmationOnlyForChangedNames(
		string name, int index, string? correction)
	{
		Assert.That(SongSaveFilePicker.RequiredFileNameCorrection(name, index), Is.EqualTo(correction));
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
