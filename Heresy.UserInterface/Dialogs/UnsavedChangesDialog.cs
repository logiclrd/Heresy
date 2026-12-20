using System;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;


namespace Heresy.UserInterface.Dialogs;

public sealed class UnsavedChangesDialog : Window
{
	public UnsavedChangesDialog(
		string documentName)
	: this(documentName, DialogActionPolicy.Current)
	{ }

	internal UnsavedChangesDialog(string documentName, DialogActionOrder policy)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(documentName);

		Title = "Save changes?";
		Width = 520;
		Height = 240;
		CanResize = false;
		WindowStartupLocation =
			WindowStartupLocation.CenterOwner;

		// Action identity, keyboard roles and semantic order are shared with the
		// independently testable action factory.
		StackPanel buttons = UnsavedChangesDialogActions.CreateRow(policy,
			choice => Close(choice));
		// Resolve by semantic default, not position in the platform-ordered row.
		Opened += (_, _) => buttons.Children.OfType<Button>().Single(button => button.IsDefault).Focus();

		Content =
			DialogActionLayout.Create(
				new TextBlock
				{
					Text =
						$"Save changes to {documentName}?",
					TextWrapping =
						TextWrapping.Wrap,
				},
				buttons,
				new Thickness(18),
				spacing: 16);
	}
}
