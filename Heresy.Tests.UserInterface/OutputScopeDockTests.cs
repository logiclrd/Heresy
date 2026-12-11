using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Interactivity;

using Heresy.Render.Realtime;
using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class OutputScopeDockTests
{
	[AvaloniaTest]
	public void ScopeCanToggleAndDockToEveryWindowEdgeWithSplitter()
	{
		AudioOutputWaveformCapture capture = new();
		Border content = new();
		OutputScopeDockHost host = new(content, capture);
		Assert.That(host.ScopeVisible, Is.False);
		Assert.That(host.Children, Has.Count.EqualTo(1));
		Assert.That(capture.Enabled, Is.False);
		int transitions = 0;
		host.ScopeVisibilityChanged += (_, _) => transitions++;

		host.SetScopeVisible(true);
		Assert.That(host.ScopeVisible, Is.True);
		Assert.That(capture.Enabled, Is.True);
		Assert.That(host.Children, Has.Count.EqualTo(3));
		foreach (OutputScopeDockEdge edge in Enum.GetValues<OutputScopeDockEdge>())
		{
			host.DockTo(edge);
			Assert.That(host.Edge, Is.EqualTo(edge));
			Assert.That(host.Children.OfType<GridSplitter>().Count(), Is.EqualTo(1));
			Assert.That(host.Children.Contains(content), Is.True);
			if (edge is OutputScopeDockEdge.Top or OutputScopeDockEdge.Bottom)
			{
				Assert.That(host.RowDefinitions.Count, Is.EqualTo(3));
				Assert.That(host.ColumnDefinitions.Count, Is.Zero);
				Assert.That(Grid.GetRow(host.ScopePane),
					Is.EqualTo(edge == OutputScopeDockEdge.Top ? 0 : 2));
			}
			else
			{
				Assert.That(host.ColumnDefinitions.Count, Is.EqualTo(3));
				Assert.That(host.RowDefinitions.Count, Is.Zero);
				Assert.That(Grid.GetColumn(host.ScopePane),
					Is.EqualTo(edge == OutputScopeDockEdge.Left ? 0 : 2));
			}
		}
		host.SetScopeVisible(false);
		Assert.That(host.ScopeVisible, Is.False);
		Assert.That(capture.Enabled, Is.False);
		Assert.That(host.Children, Has.Count.EqualTo(1));
		Assert.That(transitions, Is.EqualTo(2));
		host.Shutdown();
	}

	[AvaloniaTest]
	public async Task DockChangesKeepPatternEditorAttachedAndHistoryAndKeysWorking()
	{
		var work = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 1);
		var window = new Window { Width = 1400, Height = 900 };
		var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
		var document = new ContentControl { Content = editor };
		var host = new OutputScopeDockHost(document, new AudioOutputWaveformCapture());
		window.Content = host;
		int documentDetaches = 0, editorDetaches = 0;
		document.DetachedFromVisualTree += (_, _) => documentDetaches++;
		editor.DetachedFromVisualTree += (_, _) => editorDetaches++;
		window.Show();
		try
		{
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			var cells = (Dictionary<(int, int), Border>)typeof(PatternEditorControl)
				.GetField("_cellBorders", flags)!.GetValue(editor)!;
			var cursor = (PatternEffectCursor)typeof(PatternEditorControl)
				.GetField("_cursor", flags)!.GetValue(editor)!;
			void Press(Key key, PhysicalKey physical, string text = "",
				RawInputModifiers modifiers = RawInputModifiers.None)
			{
				window.KeyPress(key, modifiers, physical, text);
				window.KeyRelease(key, modifiers, physical, text);
			}
			Assert.That(cells[(0, 0)].Focus(), Is.True);
			Press(Key.Z, PhysicalKey.Z, "z");
			Assert.That(pattern.Grid[0, 0]!.Note, Is.TypeOf<StartPatternNote>());
			Assert.That(editor.CanUndo, Is.True);
			host.SetScopeVisible(true);
			foreach (var edge in Enum.GetValues<OutputScopeDockEdge>())
			{
				host.DockTo(edge);
				window.UpdateLayout();
				Assert.That(documentDetaches, Is.Zero);
				Assert.That(editorDetaches, Is.Zero);
				Assert.That(editor.CanUndo, Is.True);
				Assert.That(Grid.GetRow(document),
					Is.EqualTo(edge == OutputScopeDockEdge.Top ? 2 : 0));
				Assert.That(Grid.GetColumn(document),
					Is.EqualTo(edge == OutputScopeDockEdge.Left ? 2 : 0));
				Assert.That(Grid.GetRow(host.ScopePane),
					Is.EqualTo(edge == OutputScopeDockEdge.Bottom ? 2 : 0));
				Assert.That(Grid.GetColumn(host.ScopePane),
					Is.EqualTo(edge == OutputScopeDockEdge.Right ? 2 : 0));
			}
			Assert.That(cells[(1, 0)].Focus(), Is.True);
			Press(Key.Down, PhysicalKey.ArrowDown);
			Assert.That(cursor.Row, Is.EqualTo(2));
			Press(Key.X, PhysicalKey.X, "x");
			Assert.That(pattern.Grid[2, 0]!.Note, Is.TypeOf<StartPatternNote>());
			host.DockTo(OutputScopeDockEdge.Top);
			host.SetScopeVisible(false);
			window.UpdateLayout();
			Assert.That(Grid.GetRow(document), Is.Zero);
			Assert.That(Grid.GetColumn(document), Is.Zero);
			Assert.That(documentDetaches, Is.Zero);
			Assert.That(editorDetaches, Is.Zero);
			Assert.That(editor.CanUndo, Is.True);
			// Undo stays usable after a scope layout change, and the
			// existing editor still accepts physical note input.
			while (editor.CanUndo) editor.ReplayHistory(false);
			Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
			Assert.That(editor.CanRedo, Is.True);
			editor.ReplayHistory(true);
			Assert.That(pattern.Grid[0, 0]!.Note, Is.TypeOf<StartPatternNote>());
		}
		finally { host.Shutdown(); window.Close(); }
	}

	[TestCase(OutputScopeDockEdge.Left, 199.0, 600.0, OutputScopeWaveformOrientation.Clockwise)]
	[TestCase(OutputScopeDockEdge.Right, 199.0, 600.0, OutputScopeWaveformOrientation.Counterclockwise)]
	[TestCase(OutputScopeDockEdge.Left, 200.0, 600.0, OutputScopeWaveformOrientation.Horizontal)]
	[TestCase(OutputScopeDockEdge.Right, 201.0, 600.0, OutputScopeWaveformOrientation.Horizontal)]
	[TestCase(OutputScopeDockEdge.Top, 150.0, 600.0, OutputScopeWaveformOrientation.Horizontal)]
	[TestCase(OutputScopeDockEdge.Bottom, 150.0, 600.0, OutputScopeWaveformOrientation.Horizontal)]
	[TestCase(OutputScopeDockEdge.Left, 0.0, 600.0, OutputScopeWaveformOrientation.Horizontal)]
	[TestCase(OutputScopeDockEdge.Right, 150.0, 0.0, OutputScopeWaveformOrientation.Horizontal)]
	public void OrientationUsesStrictArrangedPaneAspectRatio(
		OutputScopeDockEdge edge, double width, double height,
		OutputScopeWaveformOrientation expected)
		=> Assert.That(OutputScopeGraphGeometry.ChooseOrientation(edge, new Size(width, height)),
			Is.EqualTo(expected));

	[TestCase(OutputScopeWaveformOrientation.Horizontal)]
	[TestCase(OutputScopeWaveformOrientation.Clockwise)]
	[TestCase(OutputScopeWaveformOrientation.Counterclockwise)]
	public void WaveformUsesSameLogicalAxesAndPhysicalPixelSpacing(
		OutputScopeWaveformOrientation orientation)
	{
		// All three presentations have a 300-DIP time axis, 100-DIP
		// amplitude axis. Test the exact quarter-turn, including polarity.
		var size = orientation == OutputScopeWaveformOrientation.Horizontal
			? new Size(300, 100) : new Size(100, 300);
		var geometry = new OutputScopeGraphGeometry(size, orientation);
		Assert.That(geometry.TimeLength, Is.EqualTo(300));
		Assert.That(geometry.AmplitudeExtent, Is.EqualTo(100));
		Assert.That(geometry.FrameCount(1), Is.EqualTo(300));
		Assert.That(geometry.FrameCount(1.25), Is.EqualTo(375));
		Assert.That(geometry.FrameCount(2), Is.EqualTo(600));
		Point oldest = geometry.ToScreen(0, 50);
		Point newest = geometry.ToScreen(300, 50);
		Point positive = geometry.ToScreen(100, 4);
		Point negative = geometry.ToScreen(100, 96);
		switch (orientation)
		{
			case OutputScopeWaveformOrientation.Horizontal:
				Assert.That(oldest, Is.EqualTo(new Point(0, 50)));
				Assert.That(newest, Is.EqualTo(new Point(300, 50)));
				Assert.That(positive, Is.EqualTo(new Point(100, 4)));
				Assert.That(negative, Is.EqualTo(new Point(100, 96)));
				break;
			case OutputScopeWaveformOrientation.Clockwise:
				Assert.That(oldest, Is.EqualTo(new Point(50, 0)));
				Assert.That(newest, Is.EqualTo(new Point(50, 300)));
				Assert.That(positive, Is.EqualTo(new Point(96, 100)));
				Assert.That(negative, Is.EqualTo(new Point(4, 100)));
				break;
			case OutputScopeWaveformOrientation.Counterclockwise:
				Assert.That(oldest, Is.EqualTo(new Point(50, 300)));
				Assert.That(newest, Is.EqualTo(new Point(50, 0)));
				Assert.That(positive, Is.EqualTo(new Point(4, 200)));
				Assert.That(negative, Is.EqualTo(new Point(96, 200)));
				break;
		}
		const double scaling = 1.25;
		Point a = geometry.ToScreen(0.5 / scaling, 50);
		Point b = geometry.ToScreen(1.5 / scaling, 50);
		Assert.That(Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y),
			Is.EqualTo(1.0 / scaling).Within(1e-10));
	}

	[AvaloniaTest]
	public void SideDockResizeAndRedockRotateOnlyGraph()
	{
		var capture = new AudioOutputWaveformCapture();
		var document = new Border();
		var host = new OutputScopeDockHost(document, capture);
		var window = new Window { Width = 1200, Height = 900, Content = host };
		int documentDetaches = 0;
		document.DetachedFromVisualTree += (_, _) => documentDetaches++;
		window.Show();
		try
		{
			host.SetScopeVisible(true);
			var pane = host.ScopePane;
			var graph = pane.Graph;
			var header = (DockPanel)((Grid)pane.Content!).Children[0];
			var selector = header.Children.OfType<ComboBox>().Single();
			foreach (var edge in new[] { OutputScopeDockEdge.Left, OutputScopeDockEdge.Right })
			{
				host.DockTo(edge);
				int track = edge == OutputScopeDockEdge.Left ? 0 : 2;
				host.ColumnDefinitions[track].Width = new GridLength(180);
				window.UpdateLayout();
				Assert.That(pane.Bounds.Width, Is.LessThan(pane.Bounds.Height / 3));
				Assert.That(graph.Orientation, Is.EqualTo(edge == OutputScopeDockEdge.Left
					? OutputScopeWaveformOrientation.Clockwise : OutputScopeWaveformOrientation.Counterclockwise));
				Assert.That(header.Bounds.Width, Is.EqualTo(pane.Bounds.Width).Within(1));
				Assert.That(header.Bounds.Height, Is.LessThan(pane.Bounds.Height / 3));
				Assert.That(selector.RenderTransform, Is.Null);
				host.ColumnDefinitions[track].Width = new GridLength(400);
				window.UpdateLayout();
				Assert.That(pane.Bounds.Width, Is.GreaterThanOrEqualTo(pane.Bounds.Height / 3));
				Assert.That(graph.Orientation, Is.EqualTo(OutputScopeWaveformOrientation.Horizontal));
				host.ColumnDefinitions[track].Width = new GridLength(180);
				window.UpdateLayout();
				Assert.That(graph.Orientation, Is.Not.EqualTo(OutputScopeWaveformOrientation.Horizontal));
			}
			foreach (var edge in new[] { OutputScopeDockEdge.Top, OutputScopeDockEdge.Bottom })
			{
				host.DockTo(edge);
				window.UpdateLayout();
				Assert.That(graph.Orientation, Is.EqualTo(OutputScopeWaveformOrientation.Horizontal));
			}
			Assert.That(documentDetaches, Is.Zero);
			Assert.That(capture.Enabled, Is.True);
		}
		finally { host.Shutdown(); window.Close(); }
	}

	[Test]
	public void DragDropChoosesNearestOfAllFourEdges()
	{
		Size bounds = new(1200, 700);
		Assert.That(OutputScopeDockHost.NearestEdge(
			new Point(10, 350), bounds), Is.EqualTo(OutputScopeDockEdge.Left));
		Assert.That(OutputScopeDockHost.NearestEdge(
			new Point(600, 2), bounds), Is.EqualTo(OutputScopeDockEdge.Top));
		Assert.That(OutputScopeDockHost.NearestEdge(
			new Point(1199, 350), bounds), Is.EqualTo(OutputScopeDockEdge.Right));
		Assert.That(OutputScopeDockHost.NearestEdge(
			new Point(600, 695), bounds), Is.EqualTo(OutputScopeDockEdge.Bottom));
	}

	[AvaloniaTest]
	public void CloseButtonHidesScopeAndStopsAudioCapture()
	{
		AudioOutputWaveformCapture capture = new();
		OutputScopeDockHost host = new(new Border(), capture);
		host.SetScopeVisible(true);
		Grid pane = (Grid)host.ScopePane.Content!;
		DockPanel header = (DockPanel)pane.Children[0];
		Button close = header.Children.OfType<Button>().Single();
		close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(host.ScopeVisible, Is.False);
		Assert.That(capture.Enabled, Is.False);
		host.Shutdown();
	}

	[AvaloniaTest]
	public void SurroundDefaultsToFrontPairAndCanSelectEverySpeaker()
	{
		AudioOutputWaveformCapture capture = new();
		OutputScopePane pane = new(capture);
		var surround = capture.BeginSession(new AudioOutputFormat(48000, 8));
		pane.SetActive(true);
		Grid content = (Grid)pane.Content!;
		DockPanel header = (DockPanel)content.Children[0];
		ComboBox selector = header.Children.OfType<ComboBox>().Single();
		OutputScopeChannelChoice[] items = selector.Items
			.OfType<OutputScopeChannelChoice>().ToArray();
		Assert.That(items.Length, Is.EqualTo(9));
		Assert.That(items[0].Name, Is.EqualTo("Front L + R"));
		Assert.That(pane.Graph.FirstChannel, Is.EqualTo(0));
		Assert.That(pane.Graph.SecondChannel, Is.EqualTo(1));
		Assert.That(items[3].Name, Is.EqualTo("Center"));
		selector.SelectedItem = items[3];
		Assert.That(pane.Graph.FirstChannel, Is.EqualTo(2));
		Assert.That(pane.Graph.SecondChannel, Is.EqualTo(-1));
		Assert.That(items[8].Name, Is.EqualTo("Side R"));
		capture.EndSession(surround);

		capture.BeginSession(new AudioOutputFormat(44100, 1));
		pane.SetActive(true); // forces format-change refresh
		Assert.That(selector.Items.OfType<OutputScopeChannelChoice>().Single()
			.Name, Is.EqualTo("Mono"));
		Assert.That(pane.Graph.SecondChannel, Is.EqualTo(-1));
		pane.Shutdown();
	}
}
