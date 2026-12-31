using System;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Measured normal Sequence banners for one current geometry generation.
/// The very same shaped layout that determines an auto-height band is used
/// when that band's text becomes visible, even if the historical LRU evicts
/// it meanwhile. Fixed-height script banners have no extent-measurement cost.
/// </summary>
internal sealed class PatternGridSegmentHeaders : IDisposable
{
    private const double HorizontalPadding = 6;
    private const double VerticalPadding = 4;
    private const double Border = 1;

    private readonly PatternGridTextCache.LayoutScope _scope;
    private readonly PatternGridTextCache.PreparedText?[] _labels;
    private bool _disposed;
    public PatternGridGeometry Geometry { get; }
    internal int DistinctMeasuredLayouts => _scope.Count;

    public PatternGridSegmentHeaders(PatternEditorContext context, double columnHeaderHeight,
        PatternGridTextCache cache, PatternGridTextCache.Style style, double scale,
        Func<PatternEditorSegment, bool> isScriptHeader)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scale);
        if (!double.IsFinite(scale)) throw new ArgumentOutOfRangeException(nameof(scale));

        _scope = cache.BeginLayoutScope();
        _labels = new PatternGridTextCache.PreparedText?[context.IsSequence ? context.Segments.Count : 0];
        double width = PatternGridGeometry.RowHeaderWidth + context.MaxChannelCount * PatternGridGeometry.CellWidth;
        int index = 0;
        try
        {
            Geometry = new PatternGridGeometry(context, columnHeaderHeight, segment =>
            {
                int i = index++;
                if (isScriptHeader(segment)) return PatternGridGeometry.ScriptHeaderHeight;
                var label = _scope.Prepare(Format(segment), style, width - 2 * HorizontalPadding, TextWrapping.Wrap);
                _labels[i] = label;
                // The legacy Border has one-DIP horizontal strokes, four
                // DIPs of vertical padding, and a layout-rounded TextBlock.
                return Math.Ceiling((label.Measurement.Height + 2 * (VerticalPadding + Border)) * scale) / scale;
            });
        }
        catch
        {
            _scope.Dispose();
            throw;
        }
    }

    internal static string Format(PatternEditorSegment segment)
    {
        string order = segment.SequenceEntryIndex?.ToString("D2", CultureInfo.InvariantCulture) ?? "--";
        string text = $"Order {order} — {segment.DisplayName} <{segment.PatternId.Value}> — start row {segment.StartRow}";
        if (!string.IsNullOrWhiteSpace(segment.Status)) text += $" — {segment.Status}";
        return text;
    }

    // Called by the current surface's segment painter. A false result
    // identifies a fixed-height Script banner, whose live state has its own
    // painter. Normal text is never looked up/re-shaped during drawing.
    public bool Draw(DrawingContext context, int segmentIndex, Rect bounds, Rect visible)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var label = _labels[segmentIndex];
        if (label is null) return false;
        Rect clip = bounds.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return true;

        void FillVisible(Rect rectangle)
        {
            var contribution = rectangle.Intersect(clip);
            if (contribution.Width > 0 && contribution.Height > 0)
                PatternGridDraw.Fill(context, Brushes.Gray, contribution, clip);
        }

        FillVisible(new Rect(bounds.Left, bounds.Top, bounds.Width, Border));
        FillVisible(new Rect(bounds.Left, bounds.Bottom - Border, bounds.Width, Border));
        var origin = new Point(bounds.Left + HorizontalPadding, bounds.Top + Border + VerticalPadding);
        // DrawVisible uses the original shaped lines and their measured ink
        // bounds. A horizontal jump into blank banner space emits no text.
        label.DrawVisible(context, origin, clip);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scope.Dispose();
        Array.Clear(_labels);
    }
}
