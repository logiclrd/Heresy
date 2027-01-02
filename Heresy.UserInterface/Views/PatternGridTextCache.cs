using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Per-surface, UI-thread-only cache of actual Avalonia shaped text. No cell or
/// occurrence identities are retained here: a pitch/volume/command shared
/// between locations shares the same layout. The historical LRU has bounded
/// count and total UTF-16 units; a current measured geometry explicitly owns
/// its prepared layouts until retired. Ordinary hits neither shape nor
/// allocate nodes. Retire the geometry and clear the cache on style changes.
/// </summary>
internal sealed class PatternGridTextCache : IDisposable
{
    public readonly record struct Style(Typeface Typeface, double FontSize, IBrush Foreground,
        FlowDirection Flow = FlowDirection.LeftToRight, TextAlignment Alignment = TextAlignment.Left,
        double LineHeight = double.NaN, double LetterSpacing = 0);

    private readonly record struct Key(string Text, Style Style, double Width, TextWrapping Wrapping,
        TextTrimming Trimming);
    private readonly record struct Entry(Key Key, PreparedText Text);

    // One shaped result, shared by the LRU and any current geometry scopes.
    // A scope must outlive every geometry or drawing operation derived from it.
    internal sealed class PreparedText
    {
        private readonly TextLayout _layout;
        private int _owners = 1;
        private LineBounds[]? _lines;

        private readonly record struct LineBounds(double Y, Rect Ink, double PrefixBottom, double SuffixTop);

        internal PreparedText(TextLayout layout) => _layout = layout;
        public Metrics Measurement
        {
            get
            {
                ObjectDisposedException.ThrowIf(_owners == 0, this);
                return new(_layout.Width, _layout.Height, _layout.WidthIncludingTrailingWhitespace);
            }
        }

        public void Draw(DrawingContext context, Point origin)
        {
            ObjectDisposedException.ThrowIf(_owners == 0, this);
            _layout.Draw(context, origin);
        }

        /// <summary>
        /// Draw the already shaped lines that can contribute to the clip.
        /// A partially visible line is drawn once with final clipping.
        /// Bounds include font ink overhang, not just nominal line advances.
        /// </summary>
        public int DrawVisible(DrawingContext context, Point origin, Rect clip)
        {
            ObjectDisposedException.ThrowIf(_owners == 0, this);
            if (clip.Width <= 0 || clip.Height <= 0) return 0;
            var lines = _layout.TextLines;
            // Compute the line index only once, lazily, on actual drawing.
            // This is part of this shaped result, not per-occurrence state.
            var bounds = _lines ??= IndexLines(lines);
            var local = new Rect(clip.X - origin.X, clip.Y - origin.Y, clip.Width, clip.Height);
            int lo = 0, hi = bounds.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (bounds[mid].PrefixBottom <= local.Top) lo = mid + 1;
                else hi = mid;
            }
            int count = 0;
            for (int i = lo; i < bounds.Length && bounds[i].SuffixTop < local.Bottom; i++)
            {
                var line = bounds[i];
                Rect intersection = line.Ink.Intersect(local);
                if (intersection.Width <= 0 || intersection.Height <= 0) continue;
                using var clipping = context.PushClip(clip);
                lines[i].Draw(context, new Point(origin.X, origin.Y + line.Y));
                PatternGridDraw.CountTextLine();
                count++;
            }
            return count;
        }

        private static LineBounds[] IndexLines(IReadOnlyList<TextLine> lines)
        {
            var result = new LineBounds[lines.Count];
            double y = 0, bottom = double.NegativeInfinity;
            for (int i = 0; i < result.Length; i++)
            {
                var line = lines[i];
                // OverhangLeading is negative for ink before the start.
                // Taking the absolute trailing overhang is conservative
                // across the sign conventions of layout backends.
                double left = line.Start - Math.Abs(line.OverhangLeading);
                double right = line.Start + line.WidthIncludingTrailingWhitespace + Math.Abs(line.OverhangTrailing);
                double inkBottom = y + line.Height + line.OverhangAfter;
                double top = Math.Min(y, inkBottom - line.Extent);
                double end = Math.Max(y + line.Height, inkBottom);
                Rect ink = new(left, top, Math.Max(0, right - left), Math.Max(0, end - top));
                bottom = Math.Max(bottom, ink.Bottom);
                result[i] = new(y, ink, bottom, 0);
                y += line.Height;
            }
            double suffixTop = double.PositiveInfinity;
            for (int i = result.Length - 1; i >= 0; i--)
            {
                suffixTop = Math.Min(suffixTop, result[i].Ink.Top);
                result[i] = result[i] with { SuffixTop = suffixTop };
            }
            return result;
        }

        internal void Retain() => _owners++;
        internal void Release()
        {
            if (--_owners == 0) _layout.Dispose();
        }
    }

    /// <summary>
    /// Owns shaped layouts for live measured geometry, not historical cells.
    /// The LRU cannot dispose or replace them while the geometry is alive.
    /// Equal keys within the scope share one result even after LRU eviction.
    /// </summary>
    internal sealed class LayoutScope : IDisposable
    {
        private readonly PatternGridTextCache _cache;
        private readonly Dictionary<Key, PreparedText> _prepared = new();
        private bool _disposed;

        internal LayoutScope(PatternGridTextCache cache) => _cache = cache;
        public int Count => _prepared.Count;

        public PreparedText Prepare(string text, Style style, double width = double.PositiveInfinity,
            TextWrapping wrapping = TextWrapping.NoWrap, TextTrimming? trimming = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Key key = new(text, style, width, wrapping, trimming ?? TextTrimming.None);
            if (_prepared.TryGetValue(key, out var prepared)) return prepared;
            prepared = _cache.Get(key, out bool transient);
            if (!transient) prepared.Retain();
            // A transient result transfers its original ownership to this scope.
            _prepared.Add(key, prepared);
            return prepared;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var prepared in _prepared.Values) prepared.Release();
            _prepared.Clear();
        }
    }

    public LayoutScope BeginLayoutScope() => new(this);

    private readonly Dictionary<Key, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _recency = new();
    private readonly int _maxEntries, _maxTextUnits;
    private int _textUnits;

    public PatternGridTextCache(int maxEntries = 2048, int maxTextUnits = 65536)
    {
        if (maxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (maxTextUnits <= 0) throw new ArgumentOutOfRangeException(nameof(maxTextUnits));
        _maxEntries = maxEntries;
        _maxTextUnits = maxTextUnits;
    }

    public readonly record struct Metrics(double Width, double Height, double WidthIncludingTrailingWhitespace);

    // Counts actual constructions, including transient oversized layouts.
    internal long LayoutCreations { get; private set; }
    public int Count => _entries.Count;
    public int RetainedTextUnits => _textUnits;

    public Metrics Measure(string text, Style style, double width = double.PositiveInfinity,
        TextWrapping wrapping = TextWrapping.NoWrap, TextTrimming? trimming = null)
    {
        var prepared = Get(new Key(text, style, width, wrapping, trimming ?? TextTrimming.None), out bool transient);
        try
        {
            return prepared.Measurement;
        }
        finally
        {
            if (transient) prepared.Release();
        }
    }

    public void Draw(DrawingContext context, Point origin, string text, Style style,
        double width = double.PositiveInfinity, TextWrapping wrapping = TextWrapping.NoWrap,
        TextTrimming? trimming = null)
    {
        var prepared = Get(new Key(text, style, width, wrapping, trimming ?? TextTrimming.None), out bool transient);
        try
        {
            prepared.Draw(context, origin);
        }
        finally
        {
            if (transient) prepared.Release();
        }
    }

    /// <summary>Measure, position and draw a label against one prepared result.
    /// For fixed furniture/fields the result need not be retained by a
    /// geometry scope: measurement and draw consume it synchronously.</summary>
    public int DrawInRect(DrawingContext context, string text, Style style, Rect bounds, Rect visible,
        TextAlignment placement = TextAlignment.Left, TextTrimming? trimming = null)
    {
        var clip = bounds.Intersect(visible);
        if (text.Length == 0 || clip.Width <= 0 || clip.Height <= 0) return 0;
        var prepared = Get(new Key(text, style, bounds.Width, TextWrapping.NoWrap,
            trimming ?? TextTrimming.None), out bool transient);
        try
        {
            return DrawPreparedInRect(context, prepared, bounds, clip, placement);
        }
        finally { if (transient) prepared.Release(); }
    }

    public static int DrawPreparedInRect(DrawingContext context, PreparedText text,
        Rect bounds, Rect visible, TextAlignment placement = TextAlignment.Left)
    {
        var clip = bounds.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return 0;
        var metrics = text.Measurement;
        double x = placement switch
        {
            TextAlignment.Center => bounds.Left + (bounds.Width - metrics.WidthIncludingTrailingWhitespace) / 2,
            TextAlignment.Right => bounds.Right - metrics.WidthIncludingTrailingWhitespace,
            _ => bounds.Left,
        };
        return text.DrawVisible(context, new Point(x, bounds.Y + (bounds.Height - metrics.Height) / 2), clip);
    }

    // The cache owns its entries; a current geometry scope can additionally
    // retain the exact measured layout even after eviction from the LRU.
    private PreparedText Get(Key key, out bool transient)
    {
        transient = false;
        if (_entries.TryGetValue(key, out var node))
        {
            if (node != _recency.First)
            {
                _recency.Remove(node);
                _recency.AddFirst(node);
            }
            return node.Value.Text;
        }

        // TextLayout provides width, height and baseline as well as Draw.
        // Consequently paint and hit geometry can use the same exact layout.
        var style = key.Style;
        var layout = new PreparedText(new TextLayout(key.Text, style.Typeface, style.FontSize, style.Foreground,
            textAlignment: style.Alignment, textWrapping: key.Wrapping, textTrimming: key.Trimming,
            flowDirection: style.Flow, maxWidth: key.Width, lineHeight: style.LineHeight,
            letterSpacing: style.LetterSpacing));
        LayoutCreations++;
        if (key.Text.Length > _maxTextUnits)
        {
            transient = true;
            return layout;
        }
        while (_entries.Count >= _maxEntries || _textUnits > _maxTextUnits - key.Text.Length)
        {
            var last = _recency.Last!;
            _entries.Remove(last.Value.Key);
            _textUnits -= last.Value.Key.Text.Length;
            _recency.RemoveLast();
            last.Value.Text.Release();
        }

        _entries.Add(key, _recency.AddFirst(new Entry(key, layout)));
        _textUnits += key.Text.Length;
        return layout;
    }

    public void Clear()
    {
        foreach (var entry in _recency) entry.Text.Release();
        _entries.Clear();
        _recency.Clear();
        _textUnits = 0;
    }

    public void Dispose() => Clear();
}
