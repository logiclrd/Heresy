using System;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

using Order = Heresy.UserInterface.Dialogs.DialogActionOrder;

namespace Heresy.Tests.UserInterface;

[TestFixture]
internal sealed class ManagedDialogActionOrderTests
{
	internal static readonly Order[] Policies =
		[Order.Windows, Order.Kde, Order.MacOS, Order.Gnome, Order.Fallback];

	private static bool CancelBeforeAccept(Order policy) => policy is Order.MacOS or Order.Gnome;

	internal static Button[] AssertFooter(Window dialog, Order policy, string affirmative, string negative)
	{
		var grid = (Grid)dialog.Content!;
		var panel = (StackPanel)grid.Children[1];
		var buttons = panel.Children.Cast<Button>().ToArray();
		Assert.That(buttons.Select(b => b.Content), Is.EqualTo(CancelBeforeAccept(policy)
			? new[] { negative, affirmative } : new[] { affirmative, negative }));
		Assert.That(panel.Orientation, Is.EqualTo(Orientation.Horizontal));
		Assert.That(panel.Spacing, Is.EqualTo(8));
		Assert.That(panel.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Right));
		Assert.That(panel.VerticalAlignment, Is.EqualTo(VerticalAlignment.Bottom));
		Assert.That(Grid.GetRow(panel), Is.EqualTo(1));
		Assert.That(grid.Margin, Is.EqualTo(new Thickness(18)));
		Assert.That(grid.RowSpacing, Is.EqualTo(16));
		Assert.That(grid.RowDefinitions[0].Height.IsStar, Is.True);
		Assert.That(grid.RowDefinitions[1].Height.IsAuto, Is.True);
		Assert.That(buttons.All(b => b.MinWidth == 90), Is.True);
		return buttons;
	}

	internal static void AssertVisualOrder(Button[] buttons)
	{
		for (int i = 1; i < buttons.Length; i++)
			Assert.That(buttons[i].Bounds.Left, Is.GreaterThanOrEqualTo(buttons[i - 1].Bounds.Right));
		Assert.That(buttons.All(b => b.Bounds.Width > 0 && b.Bounds.Height > 0), Is.True);
	}

	internal static void Press(Window window, Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None, string? symbol = null)
	{
		window.KeyPress(key, modifiers, physical, symbol);
		if (window.IsVisible)
			window.KeyRelease(key, modifiers, physical, symbol);
	}

	internal static void AssertTabOrder(Window window, Button[] buttons)
	{
		Assert.That(buttons[0].Focus(), Is.True);
		for (int i = 1; i < buttons.Length; i++)
		{
			Press(window, Key.Tab, PhysicalKey.Tab);
			Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(buttons[i]), $"Tab to {buttons[i].Content}");
		}
		for (int i = buttons.Length - 2; i >= 0; i--)
		{
			Press(window, Key.Tab, PhysicalKey.Tab, RawInputModifiers.Shift);
			Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(buttons[i]), $"Shift+Tab to {buttons[i].Content}");
		}
	}

	internal static void Click(Window window, Button button)
	{
		Point p = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
		window.MouseDown(p, MouseButton.Left);
		window.MouseUp(p, MouseButton.Left);
	}

	// Each input is tested with a newly opened dialog, so tab/click testing
	// cannot accidentally change the initial keyboard focus qualification.
	internal static async Task VerifyDialog(
		Func<Window> create, Order policy, string affirmative, string negative,
		bool safeDefault, bool focusCancel, bool mnemonics = true,
		Action<Window>? checkContent = null)
	{
		Window owner = new() { Width = 700, Height = 500 };
		owner.Show();
		try
		{
			async Task Exercise(Action<Window, Button[], Button, Button> invoke, bool expected, string action = "")
			{
				Window dialog = create();
				try
				{
					Task<bool> result = dialog.ShowDialog<bool>(owner);
					Dispatcher.UIThread.RunJobs();
					Assert.That(dialog.Owner, Is.SameAs(owner));
					Button[] buttons = AssertFooter(dialog, policy, affirmative, negative);
					Button accept = buttons.Single(b => Equals(b.Content, affirmative));
					Button cancel = buttons.Single(b => Equals(b.Content, negative));
					Assert.That(accept.IsDefault, Is.EqualTo(!safeDefault));
					Assert.That(accept.IsCancel, Is.False);
					Assert.That(cancel.IsDefault, Is.EqualTo(safeDefault));
					Assert.That(cancel.IsCancel, Is.True);
					Assert.That(dialog.FocusManager!.GetFocusedElement(),
						focusCancel ? Is.SameAs(cancel) : Is.SameAs(accept));
					AssertVisualOrder(buttons);
					checkContent?.Invoke(dialog);
					invoke(dialog, buttons, accept, cancel);
					Dispatcher.UIThread.RunJobs();
					Assert.That(result.IsCompletedSuccessfully, Is.True, $"{policy}: {action} must dismiss the dialog");
					Assert.That(await result, Is.EqualTo(expected));
				}
				finally
				{
					if (dialog.IsVisible) dialog.Close();
				}
			}

			await Exercise((d, _, _, _) => Press(d, Key.Enter, PhysicalKey.Enter), !safeDefault, "Enter");
			await Exercise((d, _, _, _) => Press(d, Key.Escape, PhysicalKey.Escape), false, "Escape");
			await Exercise((d, _, a, _) => Click(d, a), true, "affirmative click");
			await Exercise((d, _, _, c) => Click(d, c), false, "negative click");
			await Exercise((d, _, _, _) => d.Close(), false, "window close");
			await Exercise((d, buttons, a, _) =>
			{
				AssertTabOrder(d, buttons);
				Assert.That(a.Focus(), Is.True);
				Press(d, Key.Enter, PhysicalKey.Enter);
			}, true, "Tab navigation then focused Enter");
			if (mnemonics)
			{
				foreach (var (caption, expected) in new[] { (affirmative, true), (negative, false) })
				{
					string symbol = caption[caption.IndexOf('_') + 1].ToString();
					await Exercise((d, _, _, _) => Press(d, Enum.Parse<Key>(symbol, true),
						Enum.Parse<PhysicalKey>(symbol, true), RawInputModifiers.Alt, symbol.ToLowerInvariant()),
						expected, "Alt+" + symbol);
				}
			}
		}
		finally { owner.Close(); }
	}

	[AvaloniaTest]
	public async Task OrdinaryConfirmUsesStandardSemanticsAcrossAllPolicies()
	{
		foreach (Order policy in Policies)
			await VerifyDialog(() => new ConfirmDialog("Shrink pattern", "Discard extra rows?", "Shrink", policy),
				policy, "_Shrink", "Ca_ncel", safeDefault: false, focusCancel: false,
				checkContent: d =>
				{
					Assert.That(d.Width, Is.EqualTo(520));
					Assert.That(d.Height, Is.EqualTo(260));
					Assert.That(d.CanResize, Is.False);
					Assert.That(d.WindowStartupLocation, Is.EqualTo(WindowStartupLocation.CenterOwner));
					Assert.That(((TextBlock)((Grid)d.Content!).Children[0]).Text, Is.EqualTo("Discard extra rows?"));
				});
	}

	[AvaloniaTest]
	[TestCase("Trim", true)]
	[TestCase("Trim", false)]
	[TestCase("Convert", true)]
	[TestCase("Convert", false)]
	public async Task IrreversibleConfirmationUsesSafeFocusAndRetainsPersistenceWarning(string operation, bool songWillBeSaved)
	{
		foreach (Order policy in Policies)
			await VerifyDialog(() => new IrreversibleSampleOperationDialog(operation + " Sample", operation, operation + " details",
					songWillBeSaved, policy), policy, "_" + operation, "Ca_ncel", safeDefault: true, focusCancel: true,
				checkContent: d =>
				{
					Assert.That(d.Width, Is.EqualTo(540));
					Assert.That(d.SizeToContent, Is.EqualTo(SizeToContent.Height));
					Assert.That(d.CanResize, Is.False);
					Assert.That(d.WindowStartupLocation, Is.EqualTo(WindowStartupLocation.CenterOwner));
					var scroll = (ScrollViewer)((Grid)d.Content!).Children[0];
					Assert.That(scroll.MaxHeight, Is.EqualTo(360));
					Assert.That(scroll.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Auto));
					Assert.That(scroll.HorizontalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Disabled));
					var lines = ((StackPanel)scroll.Content!).Children.Cast<TextBlock>().ToArray();
					Assert.That(lines.Select(t => t.Text), Is.EqualTo(new[]
					{
						operation + " details",
						songWillBeSaved
							? "The entire song will be saved, and all existing Undo/Redo history will be cleared."
							: "The song will not be saved. All existing Undo/Redo history will be cleared.",
						"This operation cannot be undone.",
					}));
					Assert.That(lines[2].FontWeight, Is.EqualTo(FontWeight.Bold));
				});
	}

	[AvaloniaTest]
	public void LongConfirmationTextScrollsWithoutDisplacingFooter()
	{
		string details = string.Join("\n", Enumerable.Repeat("Long confirmation details.", 80));
		foreach (Order policy in Policies)
		{
			foreach (Window dialog in new Window[]
			{
				new ErrorMessageDialog("Confirm", details, true, false, policy),
				new IrreversibleSampleOperationDialog("Trim Sample", "Trim", details, true, policy),
			})
			{
				dialog.Show();
				try
				{
					Dispatcher.UIThread.RunJobs();
					var grid = (Grid)dialog.Content!;
					var scroll = (ScrollViewer)grid.Children[0];
					var panel = (StackPanel)grid.Children[1];
					Assert.That(scroll.Extent.Height, Is.GreaterThan(scroll.Viewport.Height));
					Assert.That(scroll.Bounds.Height, Is.LessThanOrEqualTo(360));
					Assert.That(panel.Bounds.Top, Is.GreaterThanOrEqualTo(scroll.Bounds.Bottom));
					Assert.That(panel.Bounds.Bottom, Is.EqualTo(grid.Bounds.Height).Within(1));
					AssertVisualOrder(panel.Children.Cast<Button>().ToArray());
				}
				finally { dialog.Close(); }
			}
		}
	}

}
