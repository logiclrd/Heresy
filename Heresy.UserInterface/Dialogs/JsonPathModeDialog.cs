using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using Heresy.Core.Persistence;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Path representation is independent of the native file filter.
/// Cancel (including closing the window) must not select either mode.</summary>
internal sealed class JsonPathModeDialog : Window
{
	public JsonPathModeDialog(JsonAssetPathMode preferredMode)
	: this(preferredMode, DialogActionPolicy.Current)
	{ }

	internal JsonPathModeDialog(JsonAssetPathMode preferredMode, DialogActionOrder policy)
	{
		Title = "Heresy JSON path mode";
		Width = 540;
		SizeToContent = SizeToContent.Height;
		CanResize = false;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button relative = new() { Content = "_Relative paths", MinWidth = 120 };
		Button absolute = new() { Content = "_Absolute paths", MinWidth = 120 };
		Button cancel = new() { Content = "Ca_ncel", MinWidth = 90 };
		relative.Click += (_, _) => Close(JsonAssetPathMode.Relative);
		absolute.Click += (_, _) => Close(JsonAssetPathMode.Absolute);
		cancel.Click += (_, _) => Close();
		DialogActionLayout.ConfigureButtons(
			preferredMode == JsonAssetPathMode.Absolute ? absolute : relative, cancel);
		Opened += (_, _) => (preferredMode == JsonAssetPathMode.Absolute ? absolute : relative).Focus();

		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(relative, DialogActionRole.Accept), (absolute, DialogActionRole.Alternate), (cancel, DialogActionRole.Cancel));

		Content = DialogActionLayout.Create(new TextBlock
		{
			Text = "Choose how Sample asset paths are stored in this JSON song.\n\n"
				+ "Relative paths: portable within the song's directory tree. "
				+ "Samples outside that tree can be copied into the local PCM directory with your confirmation.\n\n"
				+ "Absolute paths: full filesystem paths, including files outside that tree.",
			TextWrapping = TextWrapping.Wrap,
		}, buttons, new Thickness(18), spacing: 16);
	}
}
