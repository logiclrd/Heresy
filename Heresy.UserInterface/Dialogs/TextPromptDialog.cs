using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Heresy.UserInterface.Dialogs;

public sealed class TextPromptDialog : Window
{
	internal readonly TextBox _textBox;

	public TextPromptDialog(
		string title,
		string prompt,
		string initialValue)
	: this(title, prompt, initialValue, DialogActionPolicy.Current)
	{ }

	internal TextPromptDialog(string title, string prompt, string initialValue, DialogActionOrder policy)
	{
		ArgumentNullException.ThrowIfNull(title);
		ArgumentNullException.ThrowIfNull(prompt);
		ArgumentNullException.ThrowIfNull(initialValue);

		Title = title;
		Width = 420;
		Height = 180;
		CanResize = false;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		_textBox =
			new TextBox
			{
				Text = initialValue,
				HorizontalAlignment = HorizontalAlignment.Stretch,
			};

		Button cancel = new() { Content = "Ca_ncel", MinWidth = 80 };
		cancel.Click += (_, _) => Close((string?)null);

		Button accept = new() { Content = "O_K", MinWidth = 80 };
		accept.Click += (_, _) => Accept();
		DialogActionLayout.ConfigureButtons(accept, cancel);

		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(accept, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));

		StackPanel content =
			new()
			{
				Spacing = 12,
			};
		content.Children.Add(new TextBlock { Text = prompt });
		content.Children.Add(_textBox);
		Content = DialogActionLayout.Create(
			content,
			buttons,
			new Thickness(16));

		Opened += (_, _) =>
		{
			_textBox.Focus();
			_textBox.SelectAll();
		};
	}

	internal void Accept()
	{
		string value = (_textBox.Text ?? string.Empty).Trim();
		if (value.Length == 0)
			return;

		Close(value);
	}
}
