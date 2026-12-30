using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Per-surface, UI-thread-only cache of actual Avalonia shaped text. No cell or
/// occurrence identities are retained here: a pitch/volume/command shared
/// between locations shares the same layout. Both count and total retained
/// UTF-16 units are bounded. Ordinary hits neither shape nor allocate nodes.
/// The owner clears the cache on theme/font/scale changes and retirement.
/// </summary>
internal sealed class PatternGridTextCache : IDisposable
{
    public readonly record struct Style(Typeface Typeface, double FontSize, IBrush Foreground,
        FlowDirection Flow = FlowDirection.LeftToRight, TextAlignment Alignment = TextAlignment.Left,
        double LineHeight = double.NaN, double LetterSpacing = 0);

    private readonly record struct Key(string Text, Style Style, double Width, TextWrapping Wrapping,
        TextTrimming Trimming);
    private readonly record struct Entry(Key Key, TextLayout Layout);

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
        var layout = Get(text, style, width, wrapping, trimming, out bool transient);
        try
        {
            return new Metrics(layout.Width, layout.Height, layout.WidthIncludingTrailingWhitespace);
        }
        finally
        {
            if (transient) layout.Dispose();
        }
    }

    public void Draw(DrawingContext context, Point origin, string text, Style style,
        double width = double.PositiveInfinity, TextWrapping wrapping = TextWrapping.NoWrap,
        TextTrimming? trimming = null)
    {
        var layout = Get(text, style, width, wrapping, trimming, out bool transient);
        try
        {
            layout.Draw(context, origin);
        }
        finally
        {
            if (transient) layout.Dispose();
        }
    }

    // Layout ownership never escapes the cache. A drawing or measurement
    // consumes it synchronously, permitting immediate disposal on eviction.
    private TextLayout Get(string text, Style style, double width,
        TextWrapping wrapping, TextTrimming? trimming, out bool transient)
    {
        transient = false;
        Key key = new(text, style, width, wrapping, trimming ?? TextTrimming.None);
        if (_entries.TryGetValue(key, out var node))
        {
            if (node != _recency.First)
            {
                _recency.Remove(node);
                _recency.AddFirst(node);
            }
            return node.Value.Layout;
        }

        // TextLayout provides width, height and baseline as well as Draw.
        // Consequently paint and hit geometry can use the same exact layout.
        var layout = new TextLayout(text, style.Typeface, style.FontSize, style.Foreground,
            textAlignment: style.Alignment, textWrapping: wrapping, textTrimming: key.Trimming,
            flowDirection: style.Flow, maxWidth: width, lineHeight: style.LineHeight,
            letterSpacing: style.LetterSpacing);
        LayoutCreations++;
        if (text.Length > _maxTextUnits)
        {
            transient = true;
            return layout;
        }
        while (_entries.Count >= _maxEntries || _textUnits > _maxTextUnits - text.Length)
        {
            var last = _recency.Last!;
            _entries.Remove(last.Value.Key);
            _textUnits -= last.Value.Key.Text.Length;
            _recency.RemoveLast();
            last.Value.Layout.Dispose();
        }

        _entries.Add(key, _recency.AddFirst(new Entry(key, layout)));
        _textUnits += text.Length;
        return layout;
    }

    public void Clear()
    {
        foreach (var entry in _recency) entry.Layout.Dispose();
        _entries.Clear();
        _recency.Clear();
        _textUnits = 0;
    }

    public void Dispose() => Clear();
}
