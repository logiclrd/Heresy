using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Owned acknowledgement of an operation failure, with no
/// confirmation or cancellation decision to make.</summary>
internal sealed class ErrorMessageDialog : Window
{
	public ErrorMessageDialog(string title, string message)
	{
		ArgumentNullException.ThrowIfNull(title);
		ArgumentNullException.ThrowIfNull(message);
		Title = title;
		Width = 560;
		Height = 240;
		MinWidth = 320;
		MinHeight = 180;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button ok = new() { Content = "OK", MinWidth = 90, IsDefault = true, IsCancel = true };
		ok.Click += (_, _) => Close();
		var content = new ScrollViewer
		{
			Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
		};
		Content = DialogActionLayout.Create(content, ok, new Thickness(18), spacing: 16);
	}
}
