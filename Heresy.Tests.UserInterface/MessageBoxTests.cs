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
