using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MessageBoxTests
{
	[TestCase(MessageBoxIcon.Error, 0x10u)]
	[TestCase(MessageBoxIcon.Warning, 0x30u)]
	[TestCase(MessageBoxIcon.Information, 0x40u)]
	public void WindowsAcknowledgementsUseRequestedIcon(MessageBoxIcon icon, uint expected)
		=> Assert.That(MessageBox.WindowsAcknowledgementFlags(icon), Is.EqualTo(expected));

	[AvaloniaTest]
	[TestCase(false)]
	[TestCase(true)]
	public async Task ManagedConfirmationRetainsSafeDefaultAndCompactLayout(bool okCancel)
	{
		foreach (var policy in ManagedDialogActionOrderTests.Policies)
			await ManagedDialogActionOrderTests.VerifyDialog(
				() => new ErrorMessageDialog("Confirm", "Proceed?", true, okCancel, policy),
				policy, okCancel ? "OK" : "_Yes", okCancel ? "Cancel" : "_No",
				safeDefault: true, focusCancel: false, mnemonics: !okCancel,
				checkContent: dialog =>
				{
					Assert.That(dialog.SizeToContent, Is.EqualTo(SizeToContent.WidthAndHeight));
					Assert.That(dialog.CanResize, Is.False);
					Assert.That(dialog.WindowStartupLocation, Is.EqualTo(WindowStartupLocation.CenterOwner));
					Assert.That(dialog.MinWidth, Is.EqualTo(220));
					Assert.That(dialog.MaxWidth, Is.EqualTo(580));
					var scroll = (ScrollViewer)((Grid)dialog.Content!).Children[0];
					Assert.That(scroll.MaxHeight, Is.EqualTo(360));
					Assert.That(scroll.HorizontalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Disabled));
					Assert.That(scroll.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Auto));
					var text = (TextBlock)scroll.Content!;
					Assert.That(text.Text, Is.EqualTo("Proceed?"));
					Assert.That(text.MaxWidth, Is.EqualTo(520));
					Assert.That(text.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
				});
	}

	[AvaloniaTest]
	public void ManagedAcknowledgementSizesToContentAndIsNotResizable()
	{
		var dialog = new ErrorMessageDialog("Cannot move Sample", "File belongs to another Sample.");
		Assert.That(dialog.SizeToContent, Is.EqualTo(SizeToContent.WidthAndHeight));
		Assert.That(dialog.CanResize, Is.False);
		Assert.That(dialog.WindowStartupLocation, Is.EqualTo(WindowStartupLocation.CenterOwner));
		Assert.That(double.IsNaN(dialog.Width), Is.True);
		Assert.That(double.IsNaN(dialog.Height), Is.True);
		var root = (Grid)dialog.Content!;
		var scroller = (ScrollViewer)root.Children[0];
		var message = (TextBlock)scroller.Content!;
		Assert.That(message.Text, Is.EqualTo("File belongs to another Sample."));
		Assert.That(message.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
		Assert.That(scroller.HorizontalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Disabled));
		Assert.That(scroller.VerticalScrollBarVisibility, Is.EqualTo(ScrollBarVisibility.Auto));
		Assert.That(scroller.MaxHeight, Is.LessThan(double.PositiveInfinity));
		var button = (Button)root.Children[1];
		Assert.That(button.Content, Is.EqualTo("OK"));
		Assert.That(button.IsDefault, Is.True);
		Assert.That(button.IsCancel, Is.True);
	}

	[AvaloniaTest]
	[TestCase(Key.Enter, PhysicalKey.Enter)]
	[TestCase(Key.Escape, PhysicalKey.Escape)]
	public async Task ManagedAcknowledgementDismissesWithEitherKeyboardRole(Key key, PhysicalKey physical)
	{
		var owner = new Window();
		owner.Show();
		try
		{
			foreach (var policy in ManagedDialogActionOrderTests.Policies)
			{
				var dialog = new ErrorMessageDialog("Title", "Message", false, false, policy);
				try
				{
					Task result = dialog.ShowDialog(owner);
					Dispatcher.UIThread.RunJobs();
					Assert.That(((Grid)dialog.Content!).Children[1], Is.InstanceOf<Button>());
					ManagedDialogActionOrderTests.Press(dialog, key, physical);
					Dispatcher.UIThread.RunJobs();
					Assert.That(result.IsCompletedSuccessfully, Is.True);
					await result;
				}
				finally { if (dialog.IsVisible) dialog.Close(); }
			}
		}
		finally { owner.Close(); }
	}
}
