using System;

using Avalonia.Platform.Storage;

using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MacImportFilterTests
{
	private static NativeSampleImportOptions Options()
		=> SampleImportPicker.CreateNativeOptions(SampleImportPicker.CreateOptions(
			SampleImportPicker.AudioFileType,
			new FilePickerFileType("Heresy song") { Patterns = ["*.hm", "*.hm.json"] }));

	[Test]
	public void InitialFormatAndModeAreIndependentAndDefaultToCombinedAndCopy()
	{
		var options = Options();
		Assert.That(options.Filters.Count, Is.EqualTo(4));
		Assert.That(MacImportFilter.InitialIndex(options), Is.EqualTo(2));
		Assert.That(MacImportFilter.ModeAtIndex(0), Is.EqualTo(SampleImportMode.Copy));
		Assert.That(MacImportFilter.ModeAtIndex(1), Is.EqualTo(SampleImportMode.Link));
		Assert.That(MacImportFilter.ModeAtIndex(-1), Is.Null);
		Assert.That(MacImportFilter.ModeAtIndex(2), Is.Null);
		Assert.That(MacImportFilter.InitialIndex(options with { SuggestedTypeIndex = 0 }), Is.Zero);
	}

	[TestCase("sample.wav", true, false, true)]
	[TestCase("sample.FLAC", true, false, true)]
	[TestCase("sample.aifc", true, false, true)]
	[TestCase("sample.AIFC", true, false, true)]
	[TestCase("song.hm", false, true, true)]
	[TestCase("song.HM.JSON", false, true, true)]
	[TestCase("song.json", false, false, false)]
	[TestCase("song.hm.json.bak", false, false, false)]
	[TestCase("extensionless", false, false, false)]
	[TestCase("a song é.hm.json", false, true, true)]
	public void FormatMatchesFullSuffixAndAllIncludesExtensionless(string filename, bool audio, bool song, bool combined)
	{
		var filters = Options().Filters;
		Assert.That(MacImportFilter.Matches(filters[0], filename), Is.EqualTo(audio));
		Assert.That(MacImportFilter.Matches(filters[1], filename), Is.EqualTo(song));
		Assert.That(MacImportFilter.Matches(filters[2], filename), Is.EqualTo(combined));
		Assert.That(MacImportFilter.Matches(filters[3], filename), Is.True);
	}
}
