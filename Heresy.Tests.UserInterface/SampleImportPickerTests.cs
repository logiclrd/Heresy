using System.Threading.Tasks;

using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleImportPickerTests
{
	[TestCase(false, "tone.wav")]
	[TestCase(true, "song.hm")]
	[TestCase(true, "song.hm.json")]
	public async Task IneligibleOrSongOnlySelectionDoesNotPrompt(bool canLink, string path)
	{
		int prompts = 0;
		var result = await SampleImportPicker.ChooseModeAsync(canLink, [path], () =>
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
		var result = await SampleImportPicker.ChooseModeAsync(true, [], () =>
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
		var result = await SampleImportPicker.ChooseModeAsync(true, ["tone.wav", "song.hm", "bell.flac"], () =>
		{
			prompts++;
			return Task.FromResult(choice);
		});
		Assert.That(result, Is.EqualTo(choice));
		Assert.That(prompts, Is.EqualTo(1));
	}
}
