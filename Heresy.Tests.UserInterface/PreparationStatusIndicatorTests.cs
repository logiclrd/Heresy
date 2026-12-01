using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;

using Heresy.Core.Objects;
using Heresy.Playback;
using Heresy.Scripting.Compilation;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PreparationStatusIndicatorTests
{
	private static long At(int milliseconds) => (long)(Stopwatch.Frequency * (milliseconds / 1000.0));
	private static DocumentCompilationState Idle => new(0, false, null, null);
	private static TextBlock Label(PreparationStatusIndicator indicator)
		=> indicator.StatusLabel;
	private static ClassicCompilationProgressBar Bar(PreparationStatusIndicator indicator)
		=> indicator.Children.OfType<ClassicCompilationProgressBar>().Single();
	private static PlaybackPreparationStatus Demand(SongDocument document, long generation,
		PlaybackPreparationPhase phase, int completed = 0, int total = 0)
		=> new(document, new(generation, SongDocumentSnapshot.Create(document), phase, completed, total));

	[AvaloniaTest]
	public void ClassicGeometryAndExactPalette()
	{
		var bar = new ClassicCompilationProgressBar();
		bar.Measure(new Size(132, 21));
		bar.Arrange(new Rect(0, 0, 132, 21));
		Assert.Multiple(() =>
		{
			Assert.That(bar.Bounds.Width, Is.EqualTo(132));
			Assert.That(bar.TickCount, Is.EqualTo(10));
			Assert.That(bar.Height, Is.EqualTo(21));
			Assert.That(bar.IsHitTestVisible, Is.False);
			Assert.That(bar.Focusable, Is.False);
			Assert.That(bar.UseLayoutRounding, Is.True);
		});
		var type = typeof(ClassicCompilationProgressBar);
		const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
		var tick = type.GetMethod("TickBounds", flags)!;
		Rect first = (Rect)tick.Invoke(null, [0])!;
		Rect second = (Rect)tick.Invoke(null, [1])!;
		Rect last = (Rect)tick.Invoke(null, [9])!;
		Assert.Multiple(() =>
		{
			Assert.That(first, Is.EqualTo(new Rect(2, 2, 11, 17)));
			Assert.That(second.X - first.Right, Is.EqualTo(2));
			Assert.That(last.Right, Is.EqualTo(bar.Bounds.Width - 2));
			Assert.That(first.Bottom, Is.EqualTo(bar.Height - 2));
		});
		Color PaletteColor(string palette, string component)
		{
			object colors = type.GetField(palette, flags)!.GetValue(null)!;
			return ((ISolidColorBrush)colors.GetType().GetProperty(component)!.GetValue(colors)!).Color;
		}
		Assert.Multiple(() =>
		{
			Assert.That(PaletteColor("LightPalette", "Background"), Is.EqualTo(Color.Parse("#D4D0C8")));
			Assert.That(PaletteColor("LightPalette", "Block"), Is.EqualTo(Color.Parse("#000080")));
			Assert.That(PaletteColor("LightPalette", "TopLeft"), Is.EqualTo(Color.Parse("#808080")));
			Assert.That(PaletteColor("LightPalette", "BottomRight"), Is.EqualTo(Color.Parse("#FFFFFF")));
			Assert.That(PaletteColor("DarkPalette", "Background"), Is.EqualTo(Color.Parse("#202020")));
			Assert.That(PaletteColor("DarkPalette", "Block"), Is.EqualTo(Color.Parse("#0000C0")));
			Assert.That(PaletteColor("DarkPalette", "TopLeft"), Is.EqualTo(Color.Parse("#C0C0C0")));
			Assert.That(PaletteColor("DarkPalette", "BottomRight"), Is.EqualTo(Color.Parse("#C0C0C0")));
		});
		bar.SetProgress(2, 3);
		Assert.That(bar.FilledTicks, Is.EqualTo(6));
		bar.SetProgress(3, 3);
		Assert.That(bar.FilledTicks, Is.EqualTo(10));
		bar.Measure(new Size(147, 21));
		bar.Arrange(new Rect(0, 0, 147, 21));
		Assert.That(bar.TickCount, Is.EqualTo(11));
		Assert.That(bar.FilledTicks, Is.EqualTo(11));
		bar.Measure(new Size(132, 21));
		bar.Arrange(new Rect(0, 0, 132, 21));
		bar.SetProgress(20, 3);
		Assert.That(bar.FilledTicks, Is.EqualTo(10));
		bar.SetProgress(-1, 3);
		Assert.That(bar.FilledTicks, Is.Zero);
		bar.SetProgress(3, 0);
		Assert.That(bar.FilledTicks, Is.Zero);
	}

	[AvaloniaTest]
	public void DelayPhaseChangePriorityAndStaleDocumentIsolation()
	{
		var indicator = new PreparationStatusIndicator();
		Bar(indicator).Measure(new Size(132, 21));
		Bar(indicator).Arrange(new Rect(0, 0, 132, 21));
		SongDocument current = new(), foreign = new();
		DocumentCompilationState warmup = new(7, true, new ScriptWarmupProgress(3, 8), null);
		indicator.Update(current, warmup, null, At(0));
		indicator.Update(current, warmup, null, At(149));
		Assert.That(indicator.IsVisible, Is.False);
		indicator.Update(current, warmup, null, At(151));
		Assert.That(indicator.IsVisible, Is.True);
		Assert.That(Label(indicator).Text, Is.EqualTo("Compiling scripts… 3/8"));
		Assert.That(Label(indicator).FontWeight, Is.EqualTo(FontWeight.Bold));
		Assert.That(Bar(indicator).FilledTicks, Is.EqualTo(3));
		indicator.Update(current, warmup,
			Demand(foreign, 1, PlaybackPreparationPhase.PreparingAudio), At(200));
		Assert.That(indicator.IsVisible, Is.True, "foreign demand cannot replace current warmup");
		Assert.That(Bar(indicator).FilledTicks, Is.EqualTo(3));

		var demand = Demand(current, 1, PlaybackPreparationPhase.CompilingScripts, 1, 5);
		indicator.Update(current, warmup, demand, At(250));
		Assert.That(indicator.IsVisible, Is.False, "new operation has its own delay");
		indicator.Update(current, warmup, demand, At(401));
		Assert.That(Label(indicator).Text, Is.EqualTo("Compiling scripts… 1/5"));
		Assert.That(Bar(indicator).FilledTicks, Is.EqualTo(2));
		indicator.Update(current, Idle, demand with
		{
			State = demand.State with { Phase = PlaybackPreparationPhase.CompilingExpressions }
		}, At(420));
		Assert.That(indicator.IsVisible, Is.True);
		Assert.That(Label(indicator).Text, Is.EqualTo("Compiling expressions…"));
		Assert.That(Bar(indicator).FilledTicks, Is.Zero);
		indicator.Update(current, Idle, demand with
		{
			State = demand.State with { Phase = PlaybackPreparationPhase.PreparingAudio }
		}, At(430));
		Assert.That(indicator.IsVisible, Is.True);
		Assert.That(Label(indicator).Text, Is.EqualTo("Preparing audio…"));
		Assert.That(Bar(indicator).FilledTicks, Is.Zero);
		indicator.Update(foreign, Idle, demand, At(440));
		Assert.That(indicator.IsVisible, Is.False);
		Assert.That(Label(indicator).Text, Is.Empty);
		indicator.Update(current, Idle, demand, At(450));
		indicator.Update(current, Idle, null, At(500));
		Assert.That(indicator.IsVisible, Is.False, "fast demand never appears");
		indicator.Update(current, warmup with { Progress = null }, null, At(550));
		indicator.Update(current, warmup with { Progress = null }, null, At(701));
		Assert.That(indicator.IsVisible, Is.True);
		Assert.That(Label(indicator).Text, Is.EqualTo("Compiling scripts…"));
		Assert.That(Bar(indicator).FilledTicks, Is.Zero);
		indicator.Update(current, warmup with { Running = false, Error = "failure" }, null, At(750));
		Assert.That(indicator.IsVisible, Is.False);
	}

	[AvaloniaTest]
	public void FastSuccessfulCompilationStillShowsFullBarForOneSecond()
	{
		var indicator = new PreparationStatusIndicator();
		var bar = Bar(indicator);
		bar.Measure(new Size(132, 21));
		bar.Arrange(new Rect(0, 0, 132, 21));
		SongDocument document = new(), foreign = new();
		var done = new DocumentCompilationState(8, false, new ScriptWarmupProgress(1, 1), null)
		{ CompletedAt = At(20) };
		indicator.Update(document, done, null, At(50));
		Assert.That(indicator.IsVisible, Is.True, "completed between polls");
		Assert.That(bar.FilledTicks, Is.EqualTo(bar.TickCount));
		Assert.That(Label(indicator).Text, Is.EqualTo("Compilation complete"));
		indicator.Update(document, done, null, At(1019));
		Assert.That(indicator.IsVisible, Is.True);
		indicator.Update(document, done, null, At(1021));
		Assert.That(indicator.IsVisible, Is.False);
		indicator.Update(document, Idle, null, At(1100));
		Assert.That(indicator.IsVisible, Is.False);
		var demand = Demand(document, 4, PlaybackPreparationPhase.CompilingScripts, 1, 1);
		demand = demand with { State = demand.State with { CompletedAt = At(1150) } };
		indicator.Update(document, Idle, null, At(1200), demand);
		Assert.That(indicator.IsVisible, Is.True);
		Assert.That(bar.FilledTicks, Is.EqualTo(bar.TickCount));
		indicator.Update(foreign, Idle, null, At(1250), demand);
		Assert.That(indicator.IsVisible, Is.False);
		indicator.Update(document, new(9, false, new ScriptWarmupProgress(1, 2), "failure"),
			null, At(1300));
		Assert.That(indicator.IsVisible, Is.False);
	}

	[AvaloniaTest]
	public void MainWindowHostsFullWidthIndicatorAndPreservesUpperPaneDivision()
	{
		MainWindow window = new();
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
		var indicator = Field<PreparationStatusIndicator>("_preparationIndicator");
		var workspace = Field<DocumentWorkspace>("_workspace");
		var status = Field<TextBlock>("_status");
		var content = Field<ContentControl>("_mainContent");
		var panes = Field<DocumentPaneGrid>("_documentView");
		var upper = panes.Children.OfType<Border>().First(pane => Grid.GetRow(pane) == 0);
		var lower = panes.Children.OfType<Border>().First(pane => Grid.GetRow(pane) == 1);
		var timer = Field<Avalonia.Threading.DispatcherTimer>("_preparationTimer");
		window.Show();
		try
		{
			timer.Stop(); // drive deterministic observations rather than wall time
			window.UpdateLayout();
			var height = content.Bounds.Height;
			var upperBounds = upper.Bounds;
			var lowerBounds = lower.Bounds;
			Assert.That(height, Is.GreaterThan(0));
			string? originalStatus = status.Text;
			Assert.That(DockPanel.GetDock(indicator), Is.EqualTo(Dock.Bottom));
			Assert.That(DockPanel.GetDock(indicator.StatusLabel), Is.EqualTo(Dock.Right));
			var warmup = new DocumentCompilationState(3, true, new ScriptWarmupProgress(1, 2), null);
			indicator.Update(workspace.Document, warmup, null, At(0));
			indicator.Update(workspace.Document, warmup, null, At(151));
			window.UpdateLayout();
			Assert.That(indicator.IsVisible, Is.True);
			Assert.Multiple(() =>
			{
				Assert.That(content.Bounds.Height, Is.EqualTo(height - 21));
				Assert.That(upper.Bounds, Is.EqualTo(upperBounds));
				Assert.That(lower.Bounds.Y, Is.EqualTo(lowerBounds.Y));
				Assert.That(lower.Bounds.Height, Is.EqualTo(lowerBounds.Height - 21));
				Assert.That(indicator.Bounds.Width, Is.EqualTo(window.ClientSize.Width));
				Assert.That(Bar(indicator).Bounds.Width, Is.EqualTo(indicator.Bounds.Width));
				Assert.That(Bar(indicator).Bounds.Height, Is.EqualTo(21));
				Assert.That(status.Text, Is.EqualTo(originalStatus));
			});
			window.RequestedThemeVariant = ThemeVariant.Dark;
			window.UpdateLayout();
			Assert.That(Bar(indicator).ActualThemeVariant, Is.EqualTo(ThemeVariant.Dark));
			window.RequestedThemeVariant = ThemeVariant.Light;
			window.UpdateLayout();
			Assert.That(Bar(indicator).ActualThemeVariant, Is.EqualTo(ThemeVariant.Light));
			workspace.New();
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!
				.Invoke(window, ["New song", null]);
			Assert.That(indicator.IsVisible, Is.False);
			window.UpdateLayout();
			Assert.That(content.Bounds.Height, Is.EqualTo(height));
			Assert.That(upper.Bounds, Is.EqualTo(upperBounds));
			Assert.That(lower.Bounds, Is.EqualTo(lowerBounds));
		}
		finally { window.Close(); }
		Assert.That(timer.IsEnabled, Is.False);
	}
}
