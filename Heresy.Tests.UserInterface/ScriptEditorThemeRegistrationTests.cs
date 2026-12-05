using System;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptEditorThemeRegistrationTests
{
	[AvaloniaTest]
	public async Task ComboBoxBodyUsesSameFocusedBorderAsTextBoxInBothThemes()
	{
		var text = new TextBox { Text = "Text", Width = 160 };
		var combo = new ComboBox { ItemsSource = new[] { "Off", "Continue" },
			SelectedIndex = 0, Width = 160 };
		var window = new Window
		{
			Width = 400, Height = 300,
			Content = new StackPanel { Children = { text, combo } },
		};
		window.Show();
		try
		{
			async Task Drain()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
			{
				window.RequestedThemeVariant = theme;
				Assert.That(text.Focus(), Is.True);
				await Drain();
				Border textBorder = text.GetVisualDescendants().OfType<Border>()
					.Single(b => b.Name == "PART_BorderElement");
				Border comboBorder = combo.GetVisualDescendants().OfType<Border>()
					.Single(b => b.Name == "Background");
				var focusedBrush = textBorder.BorderBrush;
				var focusedThickness = textBorder.BorderThickness;
				var normalBrush = comboBorder.BorderBrush;
				var normalThickness = comboBorder.BorderThickness;
				Assert.That(combo.Focus(), Is.True);
				await Drain();
				Assert.That(comboBorder.BorderBrush, Is.EqualTo(focusedBrush), theme.ToString());
				Assert.That(comboBorder.BorderThickness, Is.EqualTo(focusedThickness), theme.ToString());
				// Fluent's keyboard-focus overlay may cover Background.
				// If visible, it must use the same border too.
				var overlay = combo.GetVisualDescendants().OfType<Border>()
					.SingleOrDefault(b => b.Name == "HighlightBackground");
				if (overlay?.IsVisible == true)
				{
					Assert.That(overlay.BorderBrush, Is.EqualTo(focusedBrush));
					Assert.That(overlay.BorderThickness, Is.EqualTo(focusedThickness));
				}
				Assert.That(text.Focus(), Is.True);
				await Drain();
				Assert.That(comboBorder.BorderBrush, Is.EqualTo(normalBrush));
				Assert.That(comboBorder.BorderThickness, Is.EqualTo(normalThickness));
			}
		}
		finally { window.Close(); }
	}

	[Test]
	public void DesktopAppRegistersAvaloniaEditFluentStyles()
	{
		// FluentTheme alone does not provide AvaloniaEdit's TextEditor
		// template: without this resource its editor area renders blank.
		// The production Initialize path calls this same method. A
		// detached styles collection avoids depending on Avalonia's
		// platform-specific asset loader in the NUnit process.
		Styles styles = new();
		Heresy.App.RegisterStyles(styles);

		Assert.That(styles.First(), Is.InstanceOf<FluentTheme>());
		StyleInclude? editorStyles = styles
			.OfType<StyleInclude>()
			.SingleOrDefault(style => style.Source == new Uri(
				"avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml"));
		Assert.That(editorStyles, Is.Not.Null,
			"The real desktop startup must include AvaloniaEdit's Fluent styles.");
		StyleInclude? gridStyles = styles.OfType<StyleInclude>()
			.SingleOrDefault(style => style.Source == new Uri(
				"avares://TreeDataGrid.Avalonia/Themes/Fluent.axaml"));
		Assert.That(gridStyles, Is.Not.Null,
			"The real desktop startup must also load the MIT TreeDataGrid theme.");
	}
}
