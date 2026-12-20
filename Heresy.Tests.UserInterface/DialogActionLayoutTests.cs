using System.Collections.Generic;
using System.Linq;

using AwesomeAssertions;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Layout;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class DialogActionLayoutTests
{
	[Test]
	public void ConfirmAndCancelButtonsUseStandardDialogKeyboardRoles()
	{
		Button accept = new();
		Button cancel = new();

		DialogActionLayout.ConfigureButtons(accept, cancel);

		accept.IsDefault.Should().BeTrue();
		accept.IsCancel.Should().BeFalse();
		cancel.IsCancel.Should().BeTrue();
		cancel.IsDefault.Should().BeFalse();
	}

	[Test]
	public void FooterOccupiesBottomRightBelowFlexibleContent()
	{
		Border content = new();
		StackPanel actions = new();
		Thickness margin = new(18);

		Grid layout =
			DialogActionLayout.Create(
				content,
				actions,
				margin,
				spacing: 12);

		layout.Children.Should().ContainInOrder(content, actions);
		layout.RowDefinitions.Should().HaveCount(2);
		layout.RowDefinitions[0].Height.IsStar.Should().BeTrue();
		layout.RowDefinitions[1].Height.IsAuto.Should().BeTrue();
		Grid.GetRow(content).Should().Be(0);
		Grid.GetRow(actions).Should().Be(1);
		actions.HorizontalAlignment.Should().Be(HorizontalAlignment.Right);
		actions.VerticalAlignment.Should().Be(VerticalAlignment.Bottom);
		layout.Margin.Should().Be(margin);
		layout.RowSpacing.Should().Be(12);
	}

	[AvaloniaTest]
	public void SharedAssemblyUsesOriginalControlsAndFollowsVisualOrderInBothTabDirections()
	{
		foreach (var policy in ManagedDialogActionOrderTests.Policies)
		{
			Button accept = new() { Content = "_Accept", MinWidth = 70 };
			Button alternate = new() { Content = "Alternate" };
			Button cancel = new() { Content = "_Cancel", IsCancel = true, IsDefault = true };
			Button apply = new() { Content = "_Apply" };
			Button discard = new() { Content = "Discard", IsEnabled = false };
			Button reset = new() { Content = "Reset" };
			Button help = new() { Content = "Help" };
			Button alternate2 = new() { Content = "Alternate 2" };

			(Button, DialogActionRole)[] declarations =
			[
				(cancel, DialogActionRole.Cancel), (alternate, DialogActionRole.Alternate),
				(help, DialogActionRole.Help), (accept, DialogActionRole.Accept),
				(alternate2, DialogActionRole.Alternate), (apply, DialogActionRole.Apply),
				(reset, DialogActionRole.Reset), (discard, DialogActionRole.Discard),
			];

			Button[] expected = policy switch
			{
				DialogActionOrder.Kde => [help, reset, accept, alternate, alternate2, apply, discard, cancel],
				DialogActionOrder.MacOS =>
					[help, reset, apply, discard, alternate, alternate2, cancel, accept],
				DialogActionOrder.Gnome =>
					[cancel, help, reset, apply, discard, alternate, alternate2, accept],
				_ => [reset, accept, alternate, alternate2, discard, cancel, apply, help],
			};
			List<Button> invoked = [];
			foreach (var (button, _) in declarations)
				button.Click += (_, _) => invoked.Add(button);

			var panel = DialogActionLayout.CreateButtons(policy, 8, declarations);
			Assert.That(panel.Children, Is.EqualTo(expected));
			Assert.That(cancel.IsCancel && cancel.IsDefault, Is.True);
			Assert.That(accept.IsDefault || accept.IsCancel, Is.False);
			Assert.That(discard.IsEnabled, Is.False);
			Assert.That(accept.Content, Is.EqualTo("_Accept"));
			Assert.That(accept.MinWidth, Is.EqualTo(70));
			Assert.That(cancel.Content, Is.EqualTo("_Cancel"));

			// Changing the keyboard default, enabled state and text is not
			// a request to move existing controls.
			cancel.IsDefault = false;
			accept.IsDefault = true;
			discard.IsEnabled = true;
			accept.Content = "_Renamed";
			Assert.That(panel.Children, Is.EqualTo(expected));
			Assert.That(DialogActionPolicy.Order(policy, declarations), Is.EqualTo(expected));

			var before = new TextBox { Text = "Content" };
			var root = DialogActionLayout.Create(before, panel, new Thickness(18));
			var window = new Window { Width = 1000, Height = 300, Content = root };
			window.Show();
			try
			{
				Dispatcher.UIThread.RunJobs();
				ManagedDialogActionOrderTests.AssertVisualOrder(expected);
				Assert.That(panel.Bounds.Right, Is.EqualTo(root.Bounds.Width).Within(1));
				Assert.That(panel.Bounds.Bottom, Is.EqualTo(root.Bounds.Height).Within(1));
				Assert.That(before.Focus(), Is.True);
				ManagedDialogActionOrderTests.Press(window, Key.Tab, PhysicalKey.Tab);
				Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(expected[0]));
				ManagedDialogActionOrderTests.AssertTabOrder(window, expected);
				ManagedDialogActionOrderTests.Press(window, Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
				Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(before));
				foreach (Button button in expected)
					button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				Assert.That(invoked, Is.EqualTo(expected));
			}
			finally { window.Close(); }
		}
	}

}
