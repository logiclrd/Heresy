using System;
using System.Collections.Generic;
using Avalonia;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Logical content geometry for the Pattern surface. Rows are represented by
/// runs, not by visual nodes or individual rectangles. Header heights are
/// supplied by the caller's actual text metrics; they affect the scroll
/// extent even when the headers are offscreen.
/// </summary>
internal sealed class PatternGridGeometry
{
    public const double CellWidth = 308;
    public const double RowHeaderWidth = 54;
    public const double RowHeight = 28;
    public const double PrefixSeparatorHeight = 2;
    public const double ScriptHeaderHeight = 4 * RowHeight;

    public enum BandKind { Columns, Segment, Rows, PrefixSeparator }

    // Half-open index intervals; an empty interval contains no work.
    public readonly record struct Interval(int Start, int End)
    {
        public int Count => End - Start;
    }

    public readonly record struct Band(BandKind Kind, int SegmentIndex,
        double Top, double Height, int FirstDisplayRow, int RowCount)
    {
        public double Bottom => Top + Height;
    }

    private readonly Band[] _bands;
    // Index into _bands, one entry for each contiguous editable row run.
    private readonly int[] _rowBands;

    public int ChannelCount { get; }
    public Size Extent { get; }
    public int BandCount => _bands.Length;

    public PatternGridGeometry(PatternEditorContext context, double columnHeaderHeight,
        Func<PatternEditorSegment, double> segmentHeaderHeight)
    {
        ChannelCount = context.MaxChannelCount;
        double width = RowHeaderWidth + ChannelCount * CellWidth;
        var bands = new List<Band>();
        var rowBands = new List<int>();
        double top = 0;

        void Add(BandKind kind, int segmentIndex, double height,
            int firstRow = 0, int count = 0)
        {
            if (!double.IsFinite(height) || height < 0)
                throw new ArgumentOutOfRangeException(nameof(height));
            if (height == 0)
                return;
            if (kind == BandKind.Rows)
                rowBands.Add(bands.Count);
            bands.Add(new Band(kind, segmentIndex, top, height, firstRow, count));
            top += height;
            if (!double.IsFinite(top))
                throw new ArgumentOutOfRangeException(nameof(height));
        }

        Add(BandKind.Columns, -1, columnHeaderHeight);
        for (int i = 0; i < context.Segments.Count; i++)
        {
            PatternEditorSegment segment = context.Segments[i];
            if (context.IsSequence)
                Add(BandKind.Segment, i, segmentHeaderHeight(segment));

            int count = segment.DisplayRowCount;
            if (count == 0)
                continue;

            // The normal entry point separator appears only after an actual
            // StartRow prefix becomes visible. An unrevealed prefix consumes
            // no logical display rows or height.
            int prefix = segment.StartRow - segment.VisibleStartRow;
            if (prefix > 0)
            {
                Add(BandKind.Rows, i, prefix * RowHeight, segment.FirstDisplayRow, prefix);
                Add(BandKind.PrefixSeparator, i, PrefixSeparatorHeight);
            }
            int suffix = count - prefix;
            if (suffix > 0)
                Add(BandKind.Rows, i, suffix * RowHeight, segment.FirstDisplayRow + prefix, suffix);
        }
        _bands = bands.ToArray();
        _rowBands = rowBands.ToArray();
        Extent = new Size(width, top);
    }

    public Band GetBand(int index) => _bands[index];

    public Rect ClipViewport(Rect viewport)
    {
        if (!double.IsFinite(viewport.X) || !double.IsFinite(viewport.Y)
            || !double.IsFinite(viewport.Width) || !double.IsFinite(viewport.Height)
            || !double.IsFinite(viewport.Right) || !double.IsFinite(viewport.Bottom)
            || viewport.Width <= 0 || viewport.Height <= 0)
            return default;

        double left = Math.Max(0, viewport.Left);
        double right = Math.Min(Extent.Width, viewport.Right);
        double top = Math.Max(0, viewport.Top);
        double bottom = Math.Min(Extent.Height, viewport.Bottom);
        return right > left && bottom > top
            ? new Rect(left, top, right - left, bottom - top)
            : default;
    }

    /// <summary>Directly seek to the first intersecting run/furniture band.</summary>
    public Interval VisibleBands(Rect viewport)
    {
        Rect clip = ClipViewport(viewport);
        if (clip.Width == 0 || clip.Height == 0)
            return default;
        int start = FirstBandEndingAfter(clip.Top);
        int end = FirstBandStartingAtOrAfter(clip.Bottom);
        return new Interval(start, end);
    }

    public Interval VisibleRows(Band band, Rect viewport)
    {
        if (band.Kind != BandKind.Rows)
            return default;
        Rect clip = ClipViewport(viewport);
        if (clip.Width == 0 || clip.Height == 0
            || clip.Top >= band.Bottom || clip.Bottom <= band.Top)
            return default;

        int first = (int)Math.Floor(Math.Max(0, clip.Top - band.Top) / RowHeight);
        int end = (int)Math.Ceiling(Math.Min(band.Height, clip.Bottom - band.Top) / RowHeight);
        return new Interval(band.FirstDisplayRow + first, band.FirstDisplayRow + end);
    }

    public Interval VisibleChannels(Rect viewport)
    {
        Rect clip = ClipViewport(viewport);
        if (clip.Width == 0 || clip.Height == 0 || clip.Right <= RowHeaderWidth)
            return default;
        int first = (int)Math.Floor(Math.Max(0, clip.Left - RowHeaderWidth) / CellWidth);
        int end = (int)Math.Ceiling((clip.Right - RowHeaderWidth) / CellWidth);
        return new Interval(first, end);
    }

    public bool RowHeadersVisible(Rect viewport)
    {
        Rect clip = ClipViewport(viewport);
        return clip.Width > 0 && clip.Height > 0 && clip.Left < RowHeaderWidth;
    }

    public bool TryGetRowBounds(int displayRow, out Rect bounds)
    {
        int low = 0, high = _rowBands.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            Band band = _bands[_rowBands[middle]];
            if (displayRow < band.FirstDisplayRow)
                high = middle;
            else if (displayRow - band.FirstDisplayRow >= band.RowCount)
                low = middle + 1;
            else
            {
                double top = band.Top + (displayRow - band.FirstDisplayRow) * RowHeight;
                bounds = new Rect(0, top, Extent.Width, RowHeight);
                return true;
            }
        }
        bounds = default;
        return false;
    }

    public bool TryGetCellBounds(int displayRow, int channel, out Rect bounds)
    {
        if ((uint)channel < (uint)ChannelCount && TryGetRowBounds(displayRow, out Rect row))
        {
            bounds = new Rect(RowHeaderWidth + channel * CellWidth, row.Top, CellWidth, RowHeight);
            return true;
        }
        bounds = default;
        return false;
    }

    /// <summary>
    /// Content-space hit; excludes all furniture, but includes ghost channels.
    /// The editor must check that the logical occurrence admits the channel.
    /// </summary>
    public bool TryHitCell(Point point, out int displayRow, out int channel)
    {
        displayRow = channel = -1;
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)
            || point.X < RowHeaderWidth || point.X >= Extent.Width
            || point.Y < 0 || point.Y >= Extent.Height)
            return false;
        Band band = _bands[FirstBandEndingAfter(point.Y)];
        if (band.Kind != BandKind.Rows)
            return false;
        displayRow = band.FirstDisplayRow + (int)Math.Floor((point.Y - band.Top) / RowHeight);
        channel = (int)Math.Floor((point.X - RowHeaderWidth) / CellWidth);
        return true;
    }

    private int FirstBandEndingAfter(double y)
    {
        int low = 0, high = _bands.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_bands[middle].Bottom <= y) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private int FirstBandStartingAtOrAfter(double y)
    {
        int low = 0, high = _bands.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_bands[middle].Top < y) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}
