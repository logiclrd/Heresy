using System;
using System.Linq;
using System.Runtime.InteropServices;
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
		var audio = SampleImportPicker.AudioFileType;
		Assert.That(audio.Patterns, Does.Contain("*.aifc"));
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
		Assert.That(filters[2].Patterns, Does.Contain("*.aifc"));
		var native = SampleImportPicker.CreateNativeOptions(options);
		Assert.That(native.Filters[0].Pattern.Split(';'), Does.Contain("*.aifc"));
		Assert.That(native.Filters[2].Pattern.Split(';'), Does.Contain("*.aifc"));
	}

	[Test]
	public void NativeFilterConfigurationMatchesPortableAndDefaultsToCopy()
	{
		var options = SampleImportPicker.CreateNativeOptions(SampleImportPicker.CreateOptions(
			new FilePickerFileType("Audio sample") { Patterns = ["*.wav", "*.flac"] },
			new FilePickerFileType("Heresy song") { Patterns = ["*.hm", "*.hm.json"] }));
		Assert.That(options.AllowMultiple, Is.True);
		Assert.That(options.SuggestedTypeIndex, Is.EqualTo(3));
		Assert.That(options.Filters.Select(filter => filter.Name),
			Is.EqualTo(new[] { "Audio sample", "Heresy song", "All supported", FilePickerFileTypes.All.Name }));
		Assert.That(options.Filters[2].Pattern, Is.EqualTo("*.wav;*.flac;*.hm;*.hm.json"));
		Assert.That(SampleImportPicker.NativeActions.Select(action => action.Label),
			Is.EqualTo(new[] { "Add As Copy", "Add As Link" }));
		Assert.That(SampleImportPicker.ModeForNativeAction(1), Is.EqualTo(SampleImportMode.Copy));
		Assert.That(SampleImportPicker.ModeForNativeAction(2), Is.EqualTo(SampleImportMode.Link));
		Assert.That(SampleImportPicker.ModeForNativeAction(0), Is.Null);
		Assert.That(SampleImportPicker.ModeForNativeAction(null), Is.Null);
	}

	[Test]
	public async Task WindowsNativeOpenDialogConfiguration()
	{
		if (!OperatingSystem.IsWindows())
		{
			Assert.Ignore("Win32 Common Item Dialog.");
			return;
		}
		await WindowsNativeOpenDialog.VerifyConfigurationForTestingAsync(
			SampleImportPicker.CreateNativeOptions(SampleImportPicker.CreateOptions(
				new FilePickerFileType("Audio sample") { Patterns = ["*.wav"] },
				new FilePickerFileType("Heresy song") { Patterns = ["*.hm", "*.hm.json"] })));
	}

	[TestCase(SampleImportMode.Copy)]
	[TestCase(SampleImportMode.Link)]
	public async Task NativeActionDoesNotPromptAgainForMixedSelection(SampleImportMode mode)
	{
		string[] paths = ["one.wav", "song.hm", "two.flac"];
		var result = await SampleImportPicker.PickWithFallbackAsync(
			() => Task.FromResult<NativeSampleImportSelection?>(new(paths, mode)),
			() => throw new InvalidOperationException("Unexpected portable picker."),
			() => throw new InvalidOperationException("Unexpected mode prompt."));
		Assert.That(result!.Paths, Is.EqualTo(paths));
		Assert.That(result.Mode, Is.EqualTo(mode));
	}

	[Test]
	public async Task NativeCancellationDoesNotReopenOrPrompt()
	{
		var result = await SampleImportPicker.PickWithFallbackAsync(
			() => Task.FromResult<NativeSampleImportSelection?>(null),
			() => throw new InvalidOperationException("Unexpected portable picker."),
			() => throw new InvalidOperationException("Unexpected mode prompt."));
		Assert.That(result, Is.Null);
	}

	[TestCase(SampleImportMode.Copy)]
	[TestCase(SampleImportMode.Link)]
	[TestCase(null)]
	public async Task MissingNativeActionPromptsUsingExistingPaths(SampleImportMode? choice)
	{
		string[] paths = ["tone.wav"];
		int prompts = 0;
		var result = await SampleImportPicker.PickWithFallbackAsync(
			() => Task.FromResult<NativeSampleImportSelection?>(new(paths, null)),
			() => throw new InvalidOperationException("Unexpected portable picker."),
			() => { prompts++; return Task.FromResult(choice); });
		Assert.That(prompts, Is.EqualTo(1));
		if (choice is null) Assert.That(result, Is.Null);
		else
		{
			Assert.That(result!.Paths, Is.EqualTo(paths));
			Assert.That(result.Mode, Is.EqualTo(choice));
		}
	}

	[TestCase(SampleImportMode.Link)]
	[TestCase(null)]
	public async Task NativeSongOnlySelectionNeverPromptsAndAlwaysCopies(SampleImportMode? mode)
	{
		var result = await SampleImportPicker.PickWithFallbackAsync(
			() => Task.FromResult<NativeSampleImportSelection?>(new(["song.hm", "other.hm.json"], mode)),
			() => throw new InvalidOperationException("Unexpected portable picker."),
			() => throw new InvalidOperationException("Unexpected mode prompt."));
		Assert.That(result!.Mode, Is.EqualTo(SampleImportMode.Copy));
	}

	[Test]
	public async Task NativeFailureFallsBackToPortableSelectionAndExplicitMode()
	{
		int picks = 0, prompts = 0;
		var result = await SampleImportPicker.PickWithFallbackAsync(
			() => throw new COMException("Customization unavailable."),
			() => { picks++; return Task.FromResult<System.Collections.Generic.IReadOnlyList<string>>(["tone.wav"]); },
			() => { prompts++; return Task.FromResult<SampleImportMode?>(SampleImportMode.Link); });
		Assert.That(picks, Is.EqualTo(1));
		Assert.That(prompts, Is.EqualTo(1));
		Assert.That(result!.Paths, Is.EqualTo(new[] { "tone.wav" }));
		Assert.That(result.Mode, Is.EqualTo(SampleImportMode.Link));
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
