using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Portable fallback when the native Open dialog cannot offer
/// an import action. No import occurs before the user chooses.</summary>
internal sealed class SampleImportModeDialog : Window
{
	public SampleImportModeDialog()
		: this(DialogActionPolicy.Current)
	{ }

	internal SampleImportModeDialog(DialogActionOrder policy)
	{
		Title = "Import audio";
		Width = 540;
		SizeToContent = SizeToContent.Height;
		CanResize = false;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button copy = new() { Content = "Add As _Copy", MinWidth = 120 };
		Button link = new() { Content = "Add As _Link", MinWidth = 120 };
		Button cancel = new() { Content = "Ca_ncel", MinWidth = 90 };
		copy.Click += (_, _) => Close(SampleImportMode.Copy);
		link.Click += (_, _) => Close(SampleImportMode.Link);
		cancel.Click += (_, _) => Close();
		DialogActionLayout.ConfigureButtons(copy, cancel);
		Opened += (_, _) => copy.Focus();

		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(copy, DialogActionRole.Accept), (link, DialogActionRole.Alternate), (cancel, DialogActionRole.Cancel));

		Content = DialogActionLayout.Create(new TextBlock
		{
			Text = "Choose how the selected audio files are added.\n\n"
				+ "Add As Copy: keep song-owned copies when the song is saved.\n\n"
				+ "Add As Link: retain references to the original files. The song depends on those files remaining available and unchanged.\n\n"
				+ "Samples imported from another Heresy song are always copied.",
			TextWrapping = TextWrapping.Wrap,
		}, buttons, new Thickness(18), spacing: 16);
	}
}
