using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Media;

using AwesomeAssertions;

using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternStatusViewportTests
{
	[AvaloniaTest]
	public void StatusViewportMeasuresTwoAndQuarterActualTextLinesIncludingThemeAndFontChanges()
	{
		(Window owner, PatternEditorControl editor) =
			OpenEditor(width: 1050, height: 780);
		ScrollViewer scroll = editor._statusScroll;
		TextBlock diagnostic = editor._message;
		Grid body = editor.GridAndStatusForTesting!;
		Border border = body.Children.OfType<Border>()
			.Single(b => ReferenceEquals(b.Child, scroll));

		double firstFontLine = SingleLineHeight(diagnostic);
		scroll.Bounds.Height.Should().BeApproximately(firstFontLine * 2.25, 0.6);
				border.Bounds.Height.Should().BeApproximately(
			scroll.Bounds.Height + border.Padding.Top + border.Padding.Bottom, 0.6);
		scroll.VerticalScrollBarVisibility.Should().Be(ScrollBarVisibility.Auto);
		scroll.HorizontalScrollBarVisibility.Should().Be(ScrollBarVisibility.Disabled);
		scroll.AllowAutoHide.Should().BeFalse();

		diagnostic.FontSize = 21;
		owner.UpdateLayout();
		double secondFontLine = SingleLineHeight(diagnostic);
		secondFontLine.Should().BeGreaterThan(firstFontLine);
		scroll.Bounds.Height.Should().BeApproximately(secondFontLine * 2.25, 0.6);
				border.Bounds.Height.Should().BeApproximately(
			scroll.Bounds.Height + border.Padding.Top + border.Padding.Bottom, 0.6);
		owner.Close();
	}

	[AvaloniaTest]
	public void ShortAndLongDiagnosticsAutomaticallyToggleStatusOverflowWithoutResizingGrid()
	{
		(Window owner, PatternEditorControl editor) =
			OpenEditor(width: 1040, height: 780);
		ScrollViewer status = editor._statusScroll;
		ScrollViewer grid = editor._scroll;
		TextBlock diagnostic = editor._message;
		TextBlock hint = editor._effectHint;
		uint revision = editor._workspace.Document.AudioRevision;

		diagnostic.Text = "Ready.";
		editor.SetCursorPositionForTesting(0, 0, PatternCellField.Note);
		editor.RefreshCursorVisuals();
		owner.UpdateLayout();
		hint.IsVisible.Should().BeFalse();
		status.ScrollBarMaximum.Y.Should().Be(0);
		status.Extent.Height.Should().BeLessThanOrEqualTo(
			status.Viewport.Height + 0.01);
		double statusHeight = status.Bounds.Height;
		double gridHeight = grid.Viewport.Height;

		diagnostic.Text = string.Join(" ", Enumerable.Repeat(
			"A multiline diagnostic that needs a scrollbar.", 75));
		editor.SetCursorPositionForTesting(0, 0, PatternCellField.EffectCommand);
		editor.RefreshCursorVisuals();
		owner.UpdateLayout();
		hint.IsVisible.Should().BeTrue();
		status.ScrollBarMaximum.Y.Should().BeGreaterThan(0);
		status.Extent.Height.Should().BeGreaterThan(status.Viewport.Height);
		status.Bounds.Height.Should().BeApproximately(statusHeight, 0.6);
		grid.Viewport.Height.Should().BeApproximately(gridHeight, 0.01);
		status.Offset = new Vector(0, 12);
		owner.UpdateLayout();
		status.Offset.Y.Should().BeGreaterThan(0);
		diagnostic.Text.Should().Contain("multiline diagnostic");
		hint.Text.Should().Contain("Type a tracker command");

		diagnostic.Text = "Ready.";
		editor.SetCursorPositionForTesting(0, 0, PatternCellField.Note);
		editor.RefreshCursorVisuals();
		owner.UpdateLayout();
		hint.IsVisible.Should().BeFalse();
		status.ScrollBarMaximum.Y.Should().Be(0);
		status.Bounds.Height.Should().BeApproximately(statusHeight, 0.6);
		grid.Viewport.Height.Should().BeApproximately(gridHeight, 0.01);
		editor._workspace.Document.AudioRevision.Should().Be(revision);
		owner.Close();
	}

	[AvaloniaTest]
	public void NarrowLayoutWrapsBothStatusLinesButKeepsSameViewportHeight()
	{
		(Window owner, PatternEditorControl editor) =
			OpenEditor(width: 960, height: 720);
		ScrollViewer scroll = editor._statusScroll;
		TextBlock diagnostic = editor._message;
		TextBlock hint = editor._effectHint;
		double fixedHeight = scroll.Bounds.Height;
		diagnostic.Text = string.Join(" ", Enumerable.Repeat(
			"Error that must remain visible when the effect hint appears.", 12));
		editor.SetCursorPositionForTesting(0, 0, PatternCellField.EffectCommand);
		editor.RefreshCursorVisuals();
		owner.UpdateLayout();
		hint.IsVisible.Should().BeTrue();
		owner.Width = 450;
		owner.UpdateLayout();
		scroll.Bounds.Height.Should().BeApproximately(fixedHeight, 0.6);
		scroll.ScrollBarMaximum.Y.Should().BeGreaterThan(0);
		diagnostic.Text.Should().StartWith("Error");
		hint.Text.Should().Contain("Type a tracker command");
		owner.Close();
	}

	[AvaloniaTest]
	public async Task ControlTabLeavesGridAndStatusPaneSupportsKeyboardAndPointerResize()
	{
		(Window window, PatternEditorControl editor) = OpenEditor(1300, 850);
		try
		{
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			var cells = editor.CellBordersForTesting;
			var status = editor._statusScroll;
			var grid = editor._scroll;
			var diagnostic = editor._message;
			var apply = editor.GetVisualDescendants().OfType<Button>()
				.Single(b => Equals(b.Content, "Apply layout"));
			var splitter = editor.GetVisualDescendants().OfType<GridSplitter>()
				.Single(b => b.Name == "PatternStatusSplitter");
			uint revision = editor._workspace.Document.AudioRevision;
			editor.SetCursorPositionForTesting(20, 1, PatternCellField.Note);
			grid.Offset = new Vector(0, Math.Max(0, grid.ScrollBarMaximum.Y));
			window.UpdateLayout();
			Assert.That(cells[(20, 1)].Focus(), Is.True);
			void Press(Key key, KeyModifiers modifiers)
			{
				var source = (Control)window.FocusManager!.GetFocusedElement()!;
				var args = new KeyEventArgs
				{
					RoutedEvent = InputElement.KeyDownEvent,
					Key = key, KeyModifiers = modifiers,
				};
				source.RaiseEvent(args);
				Assert.That(args.Handled, Is.True);
				window.UpdateLayout();
			}
			Press(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift);
			Assert.That(apply.IsKeyboardFocusWithin, Is.True);
			Assert.That(cells[(20, 1)].Focus(), Is.True);
			Press(Key.Tab, KeyModifiers.Control);
			Assert.That(status.IsKeyboardFocusWithin, Is.True);
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(20));
			Assert.That(editor.CursorForTesting.Channel, Is.EqualTo(1));
			Assert.That(diagnostic, Is.InstanceOf<SelectableTextBlock>());

			diagnostic.Text = string.Join(" ", Enumerable.Repeat("Long instructions.", 200));
			window.UpdateLayout();
			status.Offset = new Vector(0, 0);
			Press(Key.Down, KeyModifiers.None);
			Assert.That(status.Offset.Y, Is.GreaterThan(0));
			Press(Key.Up, KeyModifiers.None);
			Assert.That(status.Offset.Y, Is.LessThanOrEqualTo(0.01));
			double initial = status.Bounds.Height;
			Press(Key.Up, KeyModifiers.Alt);
			Assert.That(status.Bounds.Height, Is.GreaterThan(initial));
			Press(Key.Down, KeyModifiers.Alt);
			Assert.That(status.Bounds.Height, Is.EqualTo(initial).Within(1.1));

			var start = splitter.TranslatePoint(new Point(20, splitter.Bounds.Height / 2), window)!.Value;
			window.MouseMove(start);
			window.MouseDown(start, MouseButton.Left);
			window.MouseMove(start - new Vector(0, 40));
			window.MouseUp(start - new Vector(0, 40), MouseButton.Left);
			window.UpdateLayout();
			Assert.That(status.Bounds.Height, Is.GreaterThan(initial + 20));
			double resized = status.Bounds.Height;
			diagnostic.FontSize += 2;
			window.UpdateLayout();
			Assert.That(status.Bounds.Height, Is.EqualTo(resized).Within(1));
			Assert.That(editor._workspace.Document.AudioRevision, Is.EqualTo(revision));
		}
		finally { window.Close(); }
	}

	private static double SingleLineHeight(TextBlock reference)
	{
		TextBlock measurement = new()
		{
			Text = "Ag",
			TextWrapping = TextWrapping.NoWrap,
			FontFamily = reference.FontFamily,
			FontSize = reference.FontSize,
			FontWeight = reference.FontWeight,
			FontStyle = reference.FontStyle,
			LineHeight = reference.LineHeight,
			LineSpacing = reference.LineSpacing,
		};
		measurement.Measure(new Size(
			double.PositiveInfinity, double.PositiveInfinity));
		return measurement.DesiredSize.Height;
	}

	private static (Window Window, PatternEditorControl Editor) OpenEditor(
		double width, double height)
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Status", rowCount: 32, channelCount: 2);
		Window owner = new() { Width = width, Height = height };
		PatternEditorControl editor = new(
			owner, workspace, pattern, () => { }, _ => { });
		owner.Content = editor;
		owner.Show();
		owner.UpdateLayout();
		return (owner, editor);
	}

}
