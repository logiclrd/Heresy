using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

internal readonly record struct PatternGridScriptPaintState(bool Moving, int? Row, int? Count,
    IBrush? Highlight);

/// <summary>Editor-state adapter: logical occurrence and current decoration
/// authority remain in the editor. Only visible labels are formatted here;
/// the painter never performs a projection or warning/range analysis.</summary>
internal interface IPatternGridVisualSource
{
    PatternEditorContext Context { get; }
    PatternGridCellLabels ReadLabels(int row, int channel);
    PatternGridCellPaintState ReadPaintState(int row, int channel);
    IBrush? RowBackground(int row);
    IBrush TintBrush(uint argb);
    PatternGridScriptPaintState ScriptState(int segment);
}

/// <summary>Retained presentation only for current intersecting tracker
/// cells and labels. Normal banners use the separately owned measured extent
/// generation; the painter owns fixed furniture and current cell layers.</summary>
internal sealed class PatternGridEditorPainter : IPatternGridPainter, IDisposable
{
    private static readonly IReadOnlyList<PatternEffect> EmptyEffects = Array.Empty<PatternEffect>();
    private static readonly Geometry StopShape = Geometry.Parse("M 0 0 L 12 0 L 12 12 L 0 12 Z");
    private static readonly Geometry PauseShape = Geometry.Parse("M 0 0 L 4 0 L 4 12 L 0 12 Z M 8 0 L 12 0 L 12 12 L 8 12 Z");
    private static readonly Geometry PlayShape = Geometry.Parse("M 0 0 L 12 6 L 0 12 Z");

    private readonly IPatternGridVisualSource _source;
    private readonly PatternGridTextCache _text;
    private readonly PatternGridTextCache.Style _regular, _pitch, _header;
    private readonly PatternGridTextCache.LayoutScope _columnExtent;
    private readonly PatternGridTextCache.PreparedText _rowTitle;
    private readonly PatternGridTextCache.PreparedText? _firstChannelTitle;
    private readonly double _scale;
    private readonly Func<uint, IBrush> _tintBrush;
    private readonly PatternGridEffectPainter _effects;
    private readonly Dictionary<(int Row, int Channel), Entry> _cells = new();
    private readonly List<(int Row, int Channel)> _retireCells = new();
    private ((int Row, int Channel) Address, Entry Entry)? _pendingHit;
    private readonly Dictionary<(int Kind, int Id), Label> _labels = new();
    private readonly List<(int Kind, int Id)> _retireLabels = new();
    private readonly Dictionary<int, ScriptLabel> _scripts = new();
    private readonly List<int> _retireScripts = new();
    private long _frame;
    private bool _disposed;

    private sealed class Entry(PatternGridCellPainter painter)
    {
        public PatternGridCellPainter Painter { get; } = painter;
        public long Frame;
    }
    private sealed class Label(string text)
    {
        public string Text { get; } = text;
        public long Frame;
    }
    private sealed class ScriptLabel
    {
        public string Title = string.Empty, Progress = string.Empty;
        public int? Row, Count;
        public long Frame;
    }

    public PatternGridEditorPainter(IPatternGridVisualSource source, PatternGridTextCache text,
        PatternGridTextCache.Style regular, PatternGridTextCache.Style pitch,
        PatternGridTextCache.Style header, double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0) throw new ArgumentOutOfRangeException(nameof(scale));
        _source = source;
        _text = text;
        _regular = regular;
        _pitch = pitch;
        _header = header;
        _scale = scale;
        _tintBrush = source.TintBrush;
        _effects = new(text, regular);
        _columnExtent = text.BeginLayoutScope();
        _rowTitle = _columnExtent.Prepare("Row", header);
        // Same ASCII, single-line typeface and weight for the channel
        // captions. Only the representative first channel is measured for
        // height; all other channel labels are formatted on visible entry.
        if (source.Context.MaxChannelCount > 0)
            _firstChannelTitle = _columnExtent.Prepare("Channel 1", header);
        ColumnHeaderHeight = Math.Ceiling((Math.Max(_rowTitle.Measurement.Height,
            _firstChannelTitle?.Measurement.Height ?? 0) + 8) * scale) / scale;
    }

    public double ColumnHeaderHeight { get; }
    public PatternGridSegmentHeaders CreateHeaders(Func<PatternEditorSegment, bool> isScript)
        => new(_source.Context, ColumnHeaderHeight, _text, _header, _scale, isScript);
    internal int RetainedCells => _cells.Count;
    internal int RetainedInteractionCells => _pendingHit.HasValue ? 1 : 0;
    internal int RetainedLabels => _labels.Count + _scripts.Count;
    internal int RetainedEffects => _effects.RetainedDescriptors;
    internal int RetainedTextUnits => _text.RetainedTextUnits;
    internal long LayoutCreations => _text.LayoutCreations;
    internal long CellCreations { get; private set; }
    internal long EffectCreations => _effects.DescriptorCreations;
    internal long TabSubmissions => _effects.TabSubmissions;

    public void BeginCollection(Rect viewport)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _frame++;
        _effects.BeginCollection();
    }

    public void EndCollection()
    {
        _retireCells.Clear();
        foreach (var item in _cells)
            if (item.Value.Frame != _frame) _retireCells.Add(item.Key);
        foreach (var address in _retireCells) RemoveCell(address);
        _retireCells.Clear();
        RetirePendingHit();

        _retireLabels.Clear();
        foreach (var item in _labels)
            if (item.Value.Frame != _frame) _retireLabels.Add(item.Key);
        foreach (var key in _retireLabels) _labels.Remove(key);
        _retireLabels.Clear();

        _retireScripts.Clear();
        foreach (var item in _scripts)
            if (item.Value.Frame != _frame) _retireScripts.Add(item.Key);
        foreach (var key in _retireScripts) _scripts.Remove(key);
        _retireScripts.Clear();
        _effects.EndCollection();
    }

    private void RemoveCell((int Row, int Channel) address)
    {
        if (_cells.Remove(address, out var entry)) entry.Painter.Dispose();
        if (_pendingHit is { } pending && pending.Address == address) RetirePendingHit();
    }

    private void RetirePendingHit()
    {
        if (_pendingHit is { } pending) pending.Entry.Painter.Dispose();
        _pendingHit = null;
    }

    public void InvalidateCell(int row, int channel) => RemoveCell((row, channel));

    public void InvalidateLabelsWhere(Func<(int Row, int Channel), bool> predicate)
    {
        _retireCells.Clear();
        foreach (var address in _cells.Keys)
            if (predicate(address)) _retireCells.Add(address);
        foreach (var address in _retireCells) RemoveCell(address);
        _retireCells.Clear();
        if (_pendingHit is { } pending && predicate(pending.Address)) RetirePendingHit();
    }

    public void InvalidateLabels()
    {
        RetirePendingHit();
        foreach (var entry in _cells.Values) entry.Painter.Dispose();
        _cells.Clear();
        _effects.Clear();
    }

    public void ResetGeometry()
    {
        InvalidateLabels();
        _labels.Clear();
        _scripts.Clear();
    }

    private Entry GetCell(int row, int channel)
    {
        var address = (row, channel);
        if (!_cells.TryGetValue(address, out var entry))
        {
            if (_pendingHit is { } pending && pending.Address == address)
            {
                entry = pending.Entry;
                _pendingHit = null;
            }
            else entry = CreateCell(row, channel);
            _cells.Add(address, entry);
        }
        entry.Frame = _frame;
        return entry;
    }

    private Entry CreateCell(int row, int channel)
    {
        CellCreations++;
        return new(new(_text, _regular, _pitch, _source.ReadLabels(row, channel), _scale));
    }

    // Hits are for the visible/current address only. A click that occurs
    // between scroll invalidation and Render may prepare one descriptor,
    // which the next collection either retains or retires.
    public bool TryGetCellGeometry(int row, int channel, out PatternGridCellGeometry geometry)
        => TryGetCellLabels(row, channel, out geometry, out _);

    public bool TryGetCellLabels(int row, int channel, out PatternGridCellGeometry geometry,
        out PatternGridCellLabels labels)
    {
        var context = _source.Context;
        if ((uint)row >= (uint)context.Rows.Count
            || (uint)channel >= (uint)context.GetRow(row).Pattern.ChannelCount)
        {
            geometry = default;
            labels = default;
            return false;
        }
        var address = (row, channel);
        if (_cells.TryGetValue(address, out var entry))
        {
            geometry = entry.Painter.Geometry;
            labels = entry.Painter.Labels;
            return true;
        }
        if (_pendingHit is not { } pending || pending.Address != address)
        {
            RetirePendingHit();
            _pendingHit = (address, CreateCell(row, channel));
        }
        geometry = _pendingHit.Value.Entry.Painter.Geometry;
        labels = _pendingHit.Value.Entry.Painter.Labels;
        return true;
    }

    internal (PatternGridCellGeometry Geometry, PatternGridCellLabels Labels, PatternGridCellPaintState State) ObserveCell(int row, int channel)
    {
        if (!TryGetCellLabels(row, channel, out var geometry, out var labels))
            throw new ArgumentOutOfRangeException(nameof(row));
        return (geometry, labels, _source.ReadPaintState(row, channel));
    }

    internal IBrush? ObserveRowBackground(int row) => _source.RowBackground(row);
    internal PatternGridScriptPaintState ObserveScript(int segment) => _source.ScriptState(segment);

    private string LabelText(int kind, int id)
    {
        var key = (kind, id);
        if (!_labels.TryGetValue(key, out var label))
        {
            label = new(kind == 0 ? $"Channel {id + 1}" : id.ToString("X2", CultureInfo.InvariantCulture));
            _labels.Add(key, label);
        }
        label.Frame = _frame;
        return label.Text;
    }

    public void ColumnHeader(DrawingContext context, int channel, Rect bounds, Rect visible)
    {
        Rect text = HeaderTextBounds(bounds);
        if (channel < 0)
            PatternGridTextCache.DrawPreparedInRect(context, _rowTitle, text, visible);
        else if (channel == 0 && _firstChannelTitle is not null)
            PatternGridTextCache.DrawPreparedInRect(context, _firstChannelTitle, text, visible);
        else if (text.Intersect(visible) is { Width: > 0, Height: > 0 })
            _text.DrawInRect(context, LabelText(0, channel), _header, text, visible);
    }

    private static Rect HeaderTextBounds(Rect bounds) => new(bounds.X + 5, bounds.Y + 4,
        Math.Max(0, bounds.Width - 10), Math.Max(0, bounds.Height - 8));

    public void RowHeader(DrawingContext context, int row, Rect bounds, Rect visible)
    {
        PatternGridDraw.Fill(context, _source.RowBackground(row), bounds, visible);
        Rect text = HeaderTextBounds(bounds);
        if (text.Intersect(visible) is { Width: > 0, Height: > 0 })
            _text.DrawInRect(context, LabelText(1, _source.Context.GetRow(row).PatternRow), _regular, text, visible);
    }

    public void Cell(DrawingContext context, int row, int channel, Rect bounds, Rect visible)
    {
        var address = _source.Context.GetRow(row);
        if ((uint)channel >= (uint)address.Pattern.ChannelCount)
        {
            using var opacity = context.PushOpacity(0.25);
            PatternGridDraw.Fill(context, _source.RowBackground(row), bounds, visible);
            PatternGridDraw.Border(context, Brushes.Gray, bounds, visible, new Thickness(1));
            return;
        }
        var effects = (IReadOnlyList<PatternEffect>?)address.Pattern.Grid[address.PatternRow, channel]?.Effects ?? EmptyEffects;
        GetCell(row, channel).Painter.Draw(context, bounds, visible, _source.ReadPaintState(row, channel),
            effects, _effects, _tintBrush);
    }

    public void PrefixSeparator(DrawingContext context, Rect bounds, Rect visible)
    {
        // The existing 2-DIP stroke has dash units 3 on / 2 off.
        // Start at the first wholly or partly visible dash, preserving
        // phase for arbitrary horizontal scroll positions.
        Rect clip = bounds.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        const double on = 6, cycle = 10;
        double x = bounds.X + Math.Floor((clip.Left - bounds.X) / cycle) * cycle;
        for (; x < clip.Right; x += cycle)
            PatternGridDraw.Fill(context, Brushes.Gray,
                new Rect(x, bounds.Y, Math.Min(on, bounds.Right - x), bounds.Height), clip);
    }

    public void SegmentHeader(DrawingContext context, int segment, Rect bounds, Rect visible)
    {
        // Normal headers are drawn by PatternGridSegmentHeaders, which
        // owns their measured extent. This path is the fixed Script banner.
        var state = _source.ScriptState(segment);
        PatternGridDraw.Border(context, Brushes.Gray, bounds, visible, new Thickness(0, 1, 0, 1));
        Rect identity = new(bounds.X, bounds.Y + 1 + PatternGridGeometry.RowHeight,
            bounds.Width, PatternGridGeometry.RowHeight);
        Rect progress = new(bounds.X, identity.Bottom, bounds.Width, PatternGridGeometry.RowHeight);
        PatternGridDraw.Fill(context, state.Highlight, identity, visible);
        if (!_scripts.TryGetValue(segment, out var label))
        {
            label = new() { Title = PatternGridSegmentHeaders.Format(_source.Context.Segments[segment]) };
            _scripts.Add(segment, label);
        }
        label.Frame = _frame;
        if (state.Row != label.Row || state.Count != label.Count)
        {
            label.Row = state.Row;
            label.Count = state.Count;
            label.Progress = state.Row is int row ? $"Row: {row + 1} / {state.Count}" : string.Empty;
        }
        var title = new Rect(identity.X + 6, identity.Y, identity.Width - 12, identity.Height);
        _text.DrawInRect(context, label.Title, _header, title, visible, trimming: TextTrimming.CharacterEllipsis);
        Rect icon = new(progress.Left + 6, progress.Y + (progress.Height - 16) / 2, 16, 16);
        var iconClip = icon.Intersect(visible);
        if (iconClip.Width > 0 && iconClip.Height > 0)
        {
            using var clipping = context.PushClip(iconClip);
            using var transform = context.PushTransform(Matrix.CreateScale(16.0 / 12, 16.0 / 12)
                * Matrix.CreateTranslation(icon.X, icon.Y));
            PatternGridDraw.CountIcon();
            context.DrawGeometry(state.Moving && state.Row.HasValue ? Brushes.Green : Brushes.Black,
                null, !state.Moving ? StopShape : state.Row.HasValue ? PlayShape : PauseShape);
        }
        if (state.Moving && state.Row.HasValue)
            _text.DrawInRect(context, label.Progress, _regular with { Foreground = Brushes.Green },
                new Rect(progress.X + 30, progress.Y, Math.Max(0, progress.Width - 30), progress.Height), visible);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetGeometry();
        _columnExtent.Dispose();
        _text.Dispose();
    }
}
