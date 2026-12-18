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
	public const int TickWidth = 11;
	public const int TickHeight = 17;
	public const int TickPitch = 13;
	public const int OuterHeight = 21;
	private const int InnerMargin = 2;
	private int _completed;
	private int _total;
	private int? _indeterminatePhase;
	private int _indeterminateEnd;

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

	internal static (Color Background, Color Block, Color TopLeft, Color BottomRight)
		PaletteColorsForTesting(bool dark)
	{
		Palette palette = dark ? DarkPalette : LightPalette;
		return (((ISolidColorBrush)palette.Background).Color,
			((ISolidColorBrush)palette.Block).Color,
			((ISolidColorBrush)palette.TopLeft).Color,
			((ISolidColorBrush)palette.BottomRight).Color);
	}

	public ClassicCompilationProgressBar()
	{
		Height = OuterHeight;
		HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
		Focusable = false;
		IsHitTestVisible = false;
		UseLayoutRounding = true;
		ClipToBounds = true;
		ActualThemeVariantChanged += (_, _) => InvalidateVisual();
	}

	// A complete final tick must fit inside both inner margins.
	// Unused width (less than one pitch) stays background on the right.
	public static int GetTickCount(double width)
		=> Math.Max(0, (int)Math.Floor((width - 2) / TickPitch));

	public int TickCount => GetTickCount(Bounds.Width);
	public int FilledTicks => _total > 0
		? (int)((long)_completed * TickCount / _total) : 0;

	public void SetProgress(int completed, int total)
	{
		total = Math.Max(total, 0);
		completed = Math.Clamp(completed, 0, total);
		if (_completed == completed && _total == total && _indeterminatePhase is null)
			return;
		_indeterminatePhase = null;
		_completed = completed;
		_total = total;
		InvalidateVisual();
	}

	public void SetIndeterminatePhase(int phase)
		=> SetIndeterminatePhase(phase, 0, 1, 1);

	/// <summary>Keep completed ticks filled and animate only the current
	/// weighted phase, leaving subsequent phases empty.</summary>
	public void SetIndeterminatePhase(int phase, int completed, int end, int total)
	{
		_total = Math.Max(total, 1);
		_completed = Math.Clamp(completed, 0, _total);
		_indeterminateEnd = Math.Clamp(end, _completed, _total);
		_indeterminatePhase = phase;
		InvalidateVisual();
	}

	internal static Rect TickBounds(int index)
		=> new(InnerMargin + index * TickPitch, InnerMargin, TickWidth, TickHeight);

	public override void Render(DrawingContext context)
	{
		base.Render(context);
		double width = Bounds.Width, height = Bounds.Height;
		if (width < 2 || height < 2)
			return;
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
		Paint(palette.Background, new Rect(0, 0, width, height));
		Paint(palette.TopLeft, new Rect(0, 0, width, 1));
		Paint(palette.TopLeft, new Rect(0, 1, 1, height - 1));
		Paint(palette.BottomRight, new Rect(width - 1, 1, 1, height - 1));
		Paint(palette.BottomRight, new Rect(1, height - 1, width - 1, 1));
		int filled = FilledTicks;
		for (int i = 0; i < filled; i++)
			Paint(palette.Block, TickBounds(i));
		if (_indeterminatePhase is int phase)
		{
			int end = (int)((long)_indeterminateEnd * TickCount / _total);
			int start = filled + (int)((uint)phase % (uint)(end - filled + 3)) - 2;
			for (int i = Math.Max(filled, start); i < Math.Min(end, start + 3); i++)
				Paint(palette.Block, TickBounds(i));
		}
	}
}
