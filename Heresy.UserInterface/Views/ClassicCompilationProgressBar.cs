using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Heresy.UserInterface.Views;

/// <summary>InstallShield-style, whole-block progress indicator. The
/// dimensions are nominal DIPs, exact physical pixels at 100% scaling.
/// Render filled rectangles (not centered pen strokes) for the one-pixel
/// frame, and round every edge to the device-pixel grid at scaled DPI.</summary>
public sealed class ClassicCompilationProgressBar : Control
{
	public const int TickCount = 10;
	public const int TickWidth = 11;
	public const int TickHeight = 17;
	public const int TickPitch = 13;
	public const int OuterHeight = 21;
	public const int OuterWidth = TickCount * TickPitch + 2;

	private sealed record Palette(IBrush Background, IBrush Block, IBrush TopLeft, IBrush BottomRight);
	private static readonly Palette LightPalette = new(
		new SolidColorBrush(Color.FromRgb(0xD4, 0xD0, 0xC8)),
		new SolidColorBrush(Color.FromRgb(0, 0, 0x80)),
		new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)),
		Brushes.White);
	private static readonly Palette DarkPalette = new(
		new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)),
		new SolidColorBrush(Color.FromRgb(0, 0, 0xC0)),
		new SolidColorBrush(Color.FromRgb(0xC0, 0xC0, 0xC0)),
		new SolidColorBrush(Color.FromRgb(0xC0, 0xC0, 0xC0)));

	public ClassicCompilationProgressBar()
	{
		Width = OuterWidth;
		Height = OuterHeight;
		Focusable = false;
		IsHitTestVisible = false;
		UseLayoutRounding = true;
		ClipToBounds = true;
		ActualThemeVariantChanged += (_, _) => InvalidateVisual();
	}

	public int FilledTicks { get; private set; }

	public void SetProgress(int completed, int total)
	{
		int ticks = total > 0
			? (int)((long)Math.Clamp(completed, 0, total) * TickCount / total)
			: 0;
		if (ticks == FilledTicks)
			return;
		FilledTicks = ticks;
		InvalidateVisual();
	}

	private static Rect TickBounds(int index)
		=> new(2 + index * TickPitch, 2, TickWidth, TickHeight);

	public override void Render(DrawingContext context)
	{
		base.Render(context);
		Palette palette = ActualThemeVariant == ThemeVariant.Dark ? DarkPalette : LightPalette;
		double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
		double Snap(double value) => Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale;
		void Paint(IBrush brush, Rect rectangle)
		{
			double left = Snap(rectangle.X), top = Snap(rectangle.Y);
			double right = Snap(rectangle.Right), bottom = Snap(rectangle.Bottom);
			context.DrawRectangle(brush, null, new Rect(left, top, right - left, bottom - top));
		}

		// Frame corner convention: top-left is shadow, bottom-right is
		// highlight. The full client background extends beneath all ticks.
		Paint(palette.Background, new Rect(0, 0, OuterWidth, OuterHeight));
		Paint(palette.TopLeft, new Rect(0, 0, OuterWidth, 1));
		Paint(palette.TopLeft, new Rect(0, 1, 1, OuterHeight - 1));
		Paint(palette.BottomRight, new Rect(OuterWidth - 1, 1, 1, OuterHeight - 1));
		Paint(palette.BottomRight, new Rect(1, OuterHeight - 1, OuterWidth - 1, 1));
		for (int i = 0; i < FilledTicks; i++)
			Paint(palette.Block, TickBounds(i));
	}
}
