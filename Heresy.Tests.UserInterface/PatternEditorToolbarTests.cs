using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Headless;
using Avalonia.Input;

using AwesomeAssertions;

using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternEditorToolbarTests
{
	[AvaloniaTest]
	public async Task InitialGridFocusAndInactiveCursorColorsFollowActualFocus()
	{
		DocumentWorkspace workspace = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Focus", rowCount: 4, channelCount: 1);
		Window window = new() { Width = 1300, Height = 800 };
		PatternEditorControl editor = new(window, workspace, pattern, () => { }, _ => { });
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			var first = editor.Surface();
			Assert.That(first.IsKeyboardFocusWithin, Is.True);
			Assert.That(editor.ObserveCell(0, 0).State.CursorBrush, Is.EqualTo(Brushes.DeepSkyBlue));
			Assert.That(editor.ObserveCell(0, 0).State.CursorBrush, Is.EqualTo(Brushes.DeepSkyBlue));
			var rows = editor._rowCount;
			Assert.That(rows.Focus(), Is.True);
			Assert.That(first.IsKeyboardFocusWithin, Is.False);
			Assert.That(editor.ObserveCell(0, 0).State.CursorBrush, Is.EqualTo(Brushes.Gray));
			Assert.That(editor.ObserveCell(0, 0).State.CursorBrush, Is.EqualTo(Brushes.Gray));
			Assert.That(first.Focus(), Is.True);
			Assert.That(editor.ObserveCell(0, 0).State.CursorBrush, Is.EqualTo(Brushes.DeepSkyBlue));
			Assert.That(editor.ObserveCell(0, 0).State.CursorBrush, Is.EqualTo(Brushes.DeepSkyBlue));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public void BackButtonIsOutsideAutoScrollingToolbarContainingTitleThroughApplyLayout()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Verse", rowCount: 2, channelCount: 1);
		PatternEditorControl editor = new(
			new Window(), workspace, pattern, () => { }, _ => { });
		DockPanel root = (DockPanel)editor.Content!;
		DockPanel header = (DockPanel)root.Children[0];

		Button back = header.Children[0].Should().BeOfType<Button>().Which;
		back.Content.Should().Be("← Document");
		ScrollViewer scroll = header.Children[1]
			.Should().BeOfType<ScrollViewer>().Which;
		scroll.HorizontalScrollBarVisibility.Should().Be(ScrollBarVisibility.Auto);
		scroll.VerticalScrollBarVisibility.Should().Be(ScrollBarVisibility.Disabled);
		StackPanel content = scroll.Content.Should().BeOfType<StackPanel>().Which;
		content.Children[0].Should().BeOfType<Grid>();
		Grid controls = content.Children[1].Should()
			.BeOfType<Grid>().Which;
		controls.RowDefinitions.Should().HaveCount(2);
		controls.RowDefinitions[1].Height.IsAuto.Should().BeTrue();
		Grid.GetRow(editor._noteSource).Should().Be(0);
		Grid.GetRow(editor._midiControl).Should().Be(1);
		Grid.GetColumn(editor._midiControl).Should().Be(Grid.GetColumn(editor._noteSource));
		controls.Children.Last().Should().BeOfType<Button>()
			.Which.Content.Should().Be("Apply layout");
	}

	[AvaloniaTest]
	public void ToolbarAlwaysReservesVerticalScrollbarClearance()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Verse", rowCount: 2, channelCount: 1);
		PatternEditorControl editor = new(
			new Window(), workspace, pattern, () => { }, _ => { });
		DockPanel root = (DockPanel)editor.Content!;
		DockPanel header = (DockPanel)root.Children[0];
		Button back = (Button)header.Children[0];
		ScrollViewer scroll = (ScrollViewer)header.Children[1];
		StackPanel toolbar = (StackPanel)scroll.Content!;

		// This clearance is permanent, not toggled with Auto scrollbar
		// visibility: narrow windows must not cover the control bottoms,
		// and resizing must not change the toolbar's requested height.
		scroll.MinHeight.Should().BeGreaterThan(59);
		toolbar.Margin.Bottom.Should().BeGreaterThan(19);
		toolbar.VerticalAlignment.Should().Be(Avalonia.Layout.VerticalAlignment.Top);
		back.VerticalAlignment.Should().Be(Avalonia.Layout.VerticalAlignment.Top);
		scroll.HorizontalScrollBarVisibility.Should().Be(ScrollBarVisibility.Auto);
	}

	[AvaloniaTest]
	public void MaskMiniatureAlwaysShowsTheSameCellTextAndIndependentFieldOpacities()
	{
		PatternEditMaskStatusCell miniature = new();
		StackPanel content = (StackPanel)miniature.Child!;
		TextBlock[] segments =
		[
			miniature.NoteSegment, miniature.SourceSegment,
			miniature.VolumeSegment, miniature.EffectSegment,
		];
		segments.Should().OnlyContain(x => content.Children.Contains(x));
		string.Join(" ", segments.Select(x => x.Text)).Should().Be("C-5 src 48 ...");
		content.Orientation.Should().Be(Avalonia.Layout.Orientation.Horizontal);
		content.Spacing.Should().BeGreaterThan(0);
		for (int bits = 0; bits < 8; bits++)
		{
			PatternEditMask mask = (PatternEditMask)bits;
			miniature.SetMask(mask);
			segments[0].Opacity.Should().Be(
				(mask & PatternEditMask.Note) != 0 ? 1.0 : 0.6);
			segments[1].Opacity.Should().Be(
				(mask & PatternEditMask.Source) != 0 ? 1.0 : 0.6);
			segments[2].Opacity.Should().Be(
				(mask & PatternEditMask.Volume) != 0 ? 1.0 : 0.6);
			segments[3].Opacity.Should().Be(0.6);
			string.Join(" ", segments.Select(x => x.Text))
				.Should().Be("C-5 src 48 ...");
		}
	}

	[AvaloniaTest]
	public async Task MaskClicksToggleOnlyChosenFieldWithoutAuthoringOrNavigating()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Mask", 4, 2);
		Window window = new() { Width = 1600, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { });
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			var display = editor._editMaskDisplay;
			// The actual toolbar is horizontally scrollable and can clip
			// controls even on a nominally wide headless desktop window.
			display.BringIntoView();
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			int row = editor.CursorForTesting.Row, channel = editor.CursorForTesting.Channel;
			uint revision = workspace.Document.DocumentRevision;
			async Task Click(TextBlock part)
			{
				Point point = part.TranslatePoint(new Point(part.Bounds.Width / 2, part.Bounds.Height / 2),
					window)!.Value;
				TestContext.Out.WriteLine($"Mask hit {part.Text}: bounds {part.Bounds}, window point {point}, client {window.ClientSize}");
				Assert.That(new Rect(window.ClientSize).Contains(point), Is.True, "the toolbar must reveal the mask before clicking");
				window.MouseMove(point);
				window.MouseDown(point, MouseButton.Left);
				window.MouseUp(point, MouseButton.Left);
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			}
			await Click(display.SourceSegment);
			Assert.That(editor.EditMaskForTesting, Is.EqualTo(PatternEditMask.Note | PatternEditMask.Volume));
			await Click(display.EffectSegment);
			Assert.That(editor.EditMaskForTesting, Is.EqualTo(PatternEditMask.Note | PatternEditMask.Volume));
			await Click(display.VolumeSegment);
			await Click(display.NoteSegment);
			Assert.That(editor.EditMaskForTesting, Is.EqualTo(PatternEditMask.None));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(row));
			Assert.That(editor.CursorForTesting.Channel, Is.EqualTo(channel));
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public void MaskMiniatureUsesExactSourceHueAndReservesAtLeastOneEnOnRight()
	{
		PatternEditMaskStatusCell miniature = new();
		uint argb = SongSourceColour.FromHue(280);
		SolidColorBrush brush = miniature.Background.Should()
			.BeOfType<SolidColorBrush>().Which;
		brush.Color.Should().Be(Color.FromArgb(
			(byte)(argb >> 24), (byte)(argb >> 16),
			(byte)(argb >> 8), (byte)argb));
		miniature.Margin.Right.Should().BeGreaterThanOrEqualTo(
			miniature.NoteSegment.FontSize,
			"the right gutter must exceed even a full 14-DIP em, not merely one en");
		miniature.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		((StackPanel)miniature.Child!).DesiredSize.Width.Should().BeGreaterThan(0);
		miniature.DesiredSize.Width.Should().BeGreaterThanOrEqualTo(
			((StackPanel)miniature.Child!).DesiredSize.Width + miniature.Margin.Right,
			"the right gutter must be included in the measured width for narrow toolbars");

		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Verse", rowCount: 2, channelCount: 1);
		PatternEditorControl editor = new(
			new Window(), workspace, pattern, () => { }, _ => { });
		PatternEditMaskStatusCell actual = editor._editMaskDisplay;
		actual.Should().NotBeNull();
		DockPanel root = (DockPanel)editor.Content!;
		DockPanel header = (DockPanel)root.Children[0];
		ScrollViewer scroll = (ScrollViewer)header.Children[1];
		StackPanel toolbar = (StackPanel)scroll.Content!;
		Grid controls = (Grid)toolbar.Children[1];
		int index = controls.Children.IndexOf(actual);
		index.Should().BeGreaterThan(0);
		((TextBlock)controls.Children[index - 1]).Text.Should().Be("Mask");
		controls.Children[index + 1].Should().BeOfType<Rectangle>();
		((TextBlock)controls.Children[index + 2]).Text.Should().Be("Edit Vol");
		scroll.HorizontalScrollBarVisibility.Should().Be(ScrollBarVisibility.Auto);
		actual.Margin.Right.Should().BeGreaterThanOrEqualTo(
			actual.NoteSegment.FontSize);
		uint revision = workspace.Document.AudioRevision;
		actual.SetMask(PatternEditMask.None);
		workspace.Document.AudioRevision.Should().Be(revision,
			"the visual mask example never mutates the song");
	}

	[AvaloniaTest]
	public void InlineTitleRenameUpdatesTreeAndDocumentButNotAudio()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Verse", rowCount: 2, channelCount: 1);
		string? notification = null;
		PatternEditorControl editor = new(new Window(), workspace, pattern,
			() => { }, message => notification = message);
		uint revision = workspace.Document.DocumentRevision;
		uint audioRevision = workspace.Document.AudioRevision;

		editor.BeginTitleEdit();
		TextBox input = editor._titleEditor;
		input.IsVisible.Should().BeTrue();
		input.Text.Should().Be("Verse");
		input.Text = "  New Verse  ";
		editor.CloseTitleEdit(true);

		pattern.Name.Should().Be("New Verse");
		workspace.Document.GetSectionRoot(SongTreeSection.Patterns)
			.Children.OfType<SongTreeObject>().Single().Name.Should().Be("New Verse");
		workspace.Document.DocumentRevision.Should().Be(revision + 1);
		workspace.Document.AudioRevision.Should().Be(audioRevision);
		editor._title.Text.Should().Be("New Verse");
		input.IsVisible.Should().BeFalse();
		notification.Should().Contain("Renamed pattern");
	}

	[AvaloniaTest]
	public void EscapeCancellationAndBlankNameLeavePatternUntouched()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Original", rowCount: 2, channelCount: 1);
		PatternEditorControl editor = new(
			new Window(), workspace, pattern, () => { }, _ => { });
		uint revision = workspace.Document.DocumentRevision;

		editor.BeginTitleEdit();
		TextBox input = editor._titleEditor;
		input.Text = "Discarded";
		editor.CloseTitleEdit(false);
		// A later LostFocus cannot commit an already-cancelled edit.
		editor.CloseTitleEdit(true);
		pattern.Name.Should().Be("Original");
		input.IsVisible.Should().BeFalse();

		editor.BeginTitleEdit();
		input.Text = "  ";
		editor.CloseTitleEdit(true);
		pattern.Name.Should().Be("Original");
		workspace.Document.DocumentRevision.Should().Be(revision);
		editor._title.Text.Should().Be("Original");
	}

}
