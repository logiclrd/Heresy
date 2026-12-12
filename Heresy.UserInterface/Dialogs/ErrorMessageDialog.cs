using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
		SizeToContent = SizeToContent.WidthAndHeight;
		CanResize = false;
		MinWidth = 220;
		MaxWidth = 580;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button ok = new() { Content = "OK", MinWidth = 90, IsDefault = true, IsCancel = true };
		ok.Click += (_, _) => Close();
		var content = new ScrollViewer
		{
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			MaxHeight = 360,
			Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
		};
		Content = DialogActionLayout.Create(content, ok, new Thickness(18), spacing: 16);
	}
}
