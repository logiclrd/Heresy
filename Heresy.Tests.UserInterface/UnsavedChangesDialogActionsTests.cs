using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Interactivity;

using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class UnsavedChangesDialogActionsTests
{
	[Test]
	public void ButtonsHaveOrderedUniqueAccessKeysAndCorrectKeyboardRoles()
	{
		foreach (DialogActionOrder policy in ManagedDialogActionOrderTests.Policies)
		{
			Button[] buttons = UnsavedChangesDialogActions.Create(policy, _ => { });
			string[] expected = policy switch
			{
				DialogActionOrder.MacOS => ["N_o", "Ca_ncel", "_Yes"],
				DialogActionOrder.Gnome => ["Ca_ncel", "N_o", "_Yes"],
				_ => ["_Yes", "N_o", "Ca_ncel"],
			};
			Assert.That(buttons.Select(b => b.Content), Is.EqualTo(expected), policy.ToString());
			foreach (Button button in buttons)
			{
				Assert.That(button.IsDefault, Is.EqualTo(Equals(button.Content, "_Yes")));
				Assert.That(button.IsCancel, Is.EqualTo(Equals(button.Content, "Ca_ncel")));
			}
		}
	}

	[Test]
	public void ButtonsSendSaveDiscardCancelByIdentityIndependentOfPosition()
	{
		foreach (DialogActionOrder policy in ManagedDialogActionOrderTests.Policies)
		{
			List<UnsavedChangesChoice> choices = [];
			Button[] buttons = UnsavedChangesDialogActions.Create(policy, choices.Add);
			foreach ((string caption, UnsavedChangesChoice choice) in new[]
			{
				("_Yes", UnsavedChangesChoice.Save),
				("N_o", UnsavedChangesChoice.Discard),
				("Ca_ncel", UnsavedChangesChoice.Cancel),
			})
			{
				buttons.Single(b => Equals(b.Content, caption))
					.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				Assert.That(choices.Last(), Is.EqualTo(choice));
			}
			Assert.That(choices, Has.Count.EqualTo(3));
		}
	}
}
