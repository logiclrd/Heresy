using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Heresy.UserInterface.Dialogs;

public sealed class ConfirmDialog : Window
{
	public ConfirmDialog(
		string title,
		string message,
		string confirmText)
		: this(title, message, confirmText, DialogActionPolicy.Current)
	{ }

	internal ConfirmDialog(string title, string message, string confirmText, DialogActionOrder policy)
	{
		ArgumentNullException.ThrowIfNull(title);
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(confirmText);

		Title = title;
		Width = 520;
		Height = 260;
		CanResize = false;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button cancel = new() { Content = "Ca_ncel", MinWidth = 90 };
		cancel.Click += (_, _) => Close(false);

		Button confirm = new() { Content = DialogActionLayout.WithConfirmationMnemonic(confirmText), MinWidth = 90 };
		confirm.Click += (_, _) => Close(true);
		DialogActionLayout.ConfigureButtons(confirm, cancel);
		Opened += (_, _) => confirm.Focus();

		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(confirm, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));

		Content =
			DialogActionLayout.Create(
				new TextBlock
				{
					Text = message,
					TextWrapping = TextWrapping.Wrap,
				},
				buttons,
				new Thickness(18),
				spacing: 16);
	}
}
