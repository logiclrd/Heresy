using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Media;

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
	public void ManagedConfirmationDefaultsToNoAndUsesCompactLayout()
	{
		var dialog = new ErrorMessageDialog("Copy Sample files?", "Proceed?", confirm: true);
		Assert.That(dialog.SizeToContent, Is.EqualTo(SizeToContent.WidthAndHeight));
		Assert.That(dialog.WindowStartupLocation, Is.EqualTo(WindowStartupLocation.CenterOwner));
		var root = (Grid)dialog.Content!;
		var buttons = (StackPanel)root.Children[1];
		var yes = (Button)buttons.Children[0];
		var no = (Button)buttons.Children[1];
		Assert.That(yes.Content, Is.EqualTo("_Yes"));
		Assert.That(yes.IsDefault, Is.False);
		Assert.That(no.Content, Is.EqualTo("_No"));
		Assert.That(no.IsDefault, Is.True);
		Assert.That(no.IsCancel, Is.True);
	}

	[AvaloniaTest]
	public void ManagedOkCancelDefaultsToCancel()
	{
		var dialog = new ErrorMessageDialog("Cannot verify Sample references", "Proceed?", confirm: true, okCancel: true);
		var root = (Grid)dialog.Content!;
		var buttons = (StackPanel)root.Children[1];
		var ok = (Button)buttons.Children[0];
		var cancel = (Button)buttons.Children[1];
		Assert.That(ok.Content, Is.EqualTo("OK"));
		Assert.That(ok.IsDefault, Is.False);
		Assert.That(cancel.Content, Is.EqualTo("Cancel"));
		Assert.That(cancel.IsDefault, Is.True);
		Assert.That(cancel.IsCancel, Is.True);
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
}
