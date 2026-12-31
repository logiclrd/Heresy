using System;
using Avalonia;
using Avalonia.Media;

namespace Heresy.UserInterface.Views;

/// <summary>Grid-specific primitive submissions. Rectangular fills and
/// individual border sides are intersected before submission. Rounded
/// furniture retains its original shape, with an explicit visible clip.</summary>
internal static class PatternGridDraw
{
    internal readonly record struct Submissions(int Fills, int Rounded, int Lines, int Icons);
    [ThreadStatic] private static bool _counting;
    [ThreadStatic] private static int _fills, _rounded, _lines, _icons;
    internal static void BeginCount() { _counting = true; _fills = _rounded = _lines = _icons = 0; }
    internal static Submissions EndCount()
    {
        _counting = false;
        return new(_fills, _rounded, _lines, _icons);
    }
    internal static void CountFill() { if (_counting) _fills++; }
    internal static void CountTextLine() { if (_counting) _lines++; }
    internal static void CountIcon() { if (_counting) _icons++; }

    public static bool Fill(DrawingContext context, IBrush? brush, Rect bounds, Rect visible)
    {
        if (brush is null || ReferenceEquals(brush, Brushes.Transparent)) return false;
        Rect clip = bounds.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return false;
        context.FillRectangle(brush, clip);
        CountFill();
        return true;
    }

    public static int Border(DrawingContext context, IBrush? brush, Rect bounds, Rect visible, Thickness thickness)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return 0;
        double top = Math.Min(thickness.Top, bounds.Height);
        double bottom = Math.Min(thickness.Bottom, bounds.Height - top);
        double left = Math.Min(thickness.Left, bounds.Width);
        double right = Math.Min(thickness.Right, bounds.Width - left);
        // Avoid painting shared corners twice (especially translucent ranges).
        int count = 0;
        if (top > 0 && Fill(context, brush, new Rect(bounds.X, bounds.Y, bounds.Width, top), visible)) count++;
        if (bottom > 0 && Fill(context, brush, new Rect(bounds.X, bounds.Bottom - bottom, bounds.Width, bottom), visible)) count++;
        double middle = bounds.Height - top - bottom;
        if (middle > 0)
        {
            if (left > 0 && Fill(context, brush, new Rect(bounds.X, bounds.Y + top, left, middle), visible)) count++;
            if (right > 0 && Fill(context, brush, new Rect(bounds.Right - right, bounds.Y + top, right, middle), visible)) count++;
        }
        return count;
    }

    public static bool Rounded(DrawingContext context, IBrush? fill, IPen? border,
        Rect bounds, Rect visible, double radius)
    {
        Rect clip = bounds.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return false;
        using var clipping = context.PushClip(clip);
        // A Pen is centred on its rectangle; inset by half its thickness
        // to match the inside-border convention of the old Border control.
        double inset = border?.Thickness / 2 ?? 0;
        Rect shape = Inset(bounds, inset);
        if (shape.Width <= 0 || shape.Height <= 0) return false;
        double corner = Math.Max(0, radius - inset);
        context.DrawRectangle(fill, border, shape, corner, corner);
        if (_counting) _rounded++;
        return true;
    }

    public static Rect Inset(Rect bounds, double inset)
        => new(bounds.X + inset, bounds.Y + inset, Math.Max(0, bounds.Width - 2 * inset),
            Math.Max(0, bounds.Height - 2 * inset));

    public static Rect Translate(Rect relative, Point origin) => new(relative.X + origin.X,
        relative.Y + origin.Y, relative.Width, relative.Height);
}
