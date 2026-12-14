using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Compact owned managed message box, with acknowledgement or Yes/No actions.</summary>
internal sealed class ErrorMessageDialog : Window
{
	public ErrorMessageDialog(string title, string message, bool confirm = false, bool okCancel = false)
	{
		ArgumentNullException.ThrowIfNull(title);
		ArgumentNullException.ThrowIfNull(message);
		Title = title;
		SizeToContent = SizeToContent.WidthAndHeight;
		CanResize = false;
		MinWidth = 220;
		MaxWidth = 580;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Control actions;
		if (confirm)
		{
			Button yes = new() { Content = okCancel ? "OK" : "_Yes", MinWidth = 90 };
			Button no = new() { Content = okCancel ? "Cancel" : "_No", MinWidth = 90, IsDefault = true, IsCancel = true };
			yes.Click += (_, _) => Close(true);
			no.Click += (_, _) => Close(false);
			var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
			buttons.Children.Add(yes);
			buttons.Children.Add(no);
			actions = buttons;
		}
		else
		{
			Button ok = new() { Content = "OK", MinWidth = 90, IsDefault = true, IsCancel = true };
			ok.Click += (_, _) => Close();
			actions = ok;
		}
		var content = new ScrollViewer
		{
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			MaxHeight = 360,
			Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
		};
		Content = DialogActionLayout.Create(content, actions, new Thickness(18), spacing: 16);
	}
}
