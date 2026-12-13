using System.Linq;
using System.Threading.Tasks;

using Avalonia.Platform.Storage;

using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleImportPickerTests
{
	[Test]
	public void CombinedSupportedFilterIsThirdAndSuggestedAndDerivedFromBothTypes()
	{
		var audio = new FilePickerFileType("Audio sample")
		{
			Patterns = new[] { "*.wav", "*.flac", "*.mp3", "*.ogg", "*.aif", "*.aiff" },
		};
		var song = new FilePickerFileType("Heresy song")
		{
			Patterns = new[] { "*.hm", "*.hm.json" },
		};

		var options = SampleImportPicker.CreateOptions(audio, song);
		Assert.That(options.AllowMultiple, Is.True);
		var filters = options.FileTypeFilter!;
		Assert.That(filters.Count, Is.EqualTo(4));
		Assert.That(filters[0], Is.SameAs(audio));
		Assert.That(filters[1], Is.SameAs(song));
		Assert.That(filters[2].Name, Is.EqualTo("All supported"));
		Assert.That(filters[2].Patterns, Is.EqualTo(audio.Patterns!.Concat(song.Patterns!)));
		Assert.That(filters[3], Is.SameAs(FilePickerFileTypes.All));
		Assert.That(options.SuggestedFileType, Is.SameAs(filters[2]));
	}

	[TestCase("song.hm")]
	[TestCase("song.hm.json")]
	public async Task SongOnlySelectionDoesNotPrompt(string path)
	{
		int prompts = 0;
		var result = await SampleImportPicker.ChooseModeAsync([path], () =>
		{
			prompts++;
			return Task.FromResult<SampleImportMode?>(SampleImportMode.Link);
		});
		Assert.That(result, Is.EqualTo(SampleImportMode.Copy));
		Assert.That(prompts, Is.Zero);
	}

	[Test]
	public async Task EmptyPickerSelectionNeverPrompts()
	{
		int prompts = 0;
		var result = await SampleImportPicker.ChooseModeAsync([], () =>
		{
			prompts++;
			return Task.FromResult<SampleImportMode?>(SampleImportMode.Link);
		});
		Assert.That(result, Is.Null);
		Assert.That(prompts, Is.Zero);
	}

	[TestCase(SampleImportMode.Copy)]
	[TestCase(SampleImportMode.Link)]
	[TestCase(null)]
	public async Task MixedSelectionUsesOneExplicitChoiceIncludingCancel(SampleImportMode? choice)
	{
		int prompts = 0;
		var result = await SampleImportPicker.ChooseModeAsync(["tone.wav", "song.hm", "bell.flac"], () =>
		{
			prompts++;
			return Task.FromResult(choice);
		});
		Assert.That(result, Is.EqualTo(choice));
		Assert.That(prompts, Is.EqualTo(1));
	}
}
