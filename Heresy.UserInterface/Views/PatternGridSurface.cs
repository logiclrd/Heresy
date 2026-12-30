using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Specialized grid drawing traversal. The painter implements cell and
/// furniture responsibilities, receiving both the logical bounds and their
/// visible intersection. It must cull its individual text/layers within that
/// intersection before submitting draw operations.
/// </summary>
internal interface IPatternGridPainter
{
    void ColumnHeader(DrawingContext context, int channel, Rect bounds, Rect visible);
    void SegmentHeader(DrawingContext context, int segment, Rect bounds, Rect visible);
    void PrefixSeparator(DrawingContext context, Rect bounds, Rect visible);
    void RowHeader(DrawingContext context, int row, Rect bounds, Rect visible);
    void Cell(DrawingContext context, int row, int channel, Rect bounds, Rect visible);
}

/// <summary>
/// Full logical extent, one focusable Avalonia drawing surface. Offset changes
/// explicitly invalidate collection; EffectiveViewport also accounts for
/// clipping and changes of parent geometry. No fallback full-extent rendering
/// when detached or before the first usable viewport.
/// </summary>
internal sealed class PatternGridSurface : Control
{
    private readonly ScrollViewer _scroll;
    private readonly IPatternGridPainter _painter;
    private PatternGridGeometry _geometry;
    private Rect _effectiveViewport;

    public PatternGridSurface(ScrollViewer scroll, PatternGridGeometry geometry, IPatternGridPainter painter)
    {
        _scroll = scroll;
        _geometry = geometry;
        _painter = painter;
        Focusable = true;
        IsTabStop = true;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        ClipToBounds = true;
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    public PatternGridGeometry Geometry
    {
        get => _geometry;
        set
        {
            if (ReferenceEquals(_geometry, value)) return;
            _geometry = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize) => _geometry.Extent;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scroll.ScrollChanged += OnScrollChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _scroll.ScrollChanged -= OnScrollChanged;
        _effectiveViewport = default;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (_effectiveViewport == e.EffectiveViewport) return;
        _effectiveViewport = e.EffectiveViewport;
        InvalidateVisual();
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, _scroll))
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!this.IsAttachedToVisualTree()) return;
        var offset = _scroll.Offset;
        var extentViewport = new Rect(new Point(offset.X, offset.Y), _scroll.Viewport);
        Rect visible = _geometry.ClipViewport(_effectiveViewport.Intersect(extentViewport));
        Collect(context, visible);
    }

    // This is the actual Render traversal, exposed to deterministic headless
    // tests that provide a drawing context and an independently known view.
    internal void Collect(DrawingContext context, Rect viewport)
    {
        Rect clip = _geometry.ClipViewport(viewport);
        if (clip.Width <= 0 || clip.Height <= 0) return;

        // A transparent visible-only backdrop provides the same native input
        // hit surface over blank/ghost regions, without a full-size rectangle.
        using var clipping = context.PushClip(clip);
        context.FillRectangle(Brushes.Transparent, clip);
        var bands = _geometry.VisibleBands(clip);
        var channels = _geometry.VisibleChannels(clip);
        bool rowHeaders = _geometry.RowHeadersVisible(clip);

        for (int index = bands.Start; index < bands.End; index++)
        {
            var band = _geometry.GetBand(index);
            Rect bounds = new(0, band.Top, _geometry.Extent.Width, band.Height);
            switch (band.Kind)
            {
                case PatternGridGeometry.BandKind.Columns:
                    if (rowHeaders)
                    {
                        Rect header = new(0, band.Top, PatternGridGeometry.RowHeaderWidth, band.Height);
                        _painter.ColumnHeader(context, -1, header, header.Intersect(clip));
                    }
                    for (int channel = channels.Start; channel < channels.End; channel++)
                    {
                        Rect header = new(PatternGridGeometry.RowHeaderWidth + channel * PatternGridGeometry.CellWidth,
                            band.Top, PatternGridGeometry.CellWidth, band.Height);
                        _painter.ColumnHeader(context, channel, header, header.Intersect(clip));
                    }
                    break;

                case PatternGridGeometry.BandKind.Segment:
                    _painter.SegmentHeader(context, band.SegmentIndex, bounds, bounds.Intersect(clip));
                    break;

                case PatternGridGeometry.BandKind.PrefixSeparator:
                    _painter.PrefixSeparator(context, bounds, bounds.Intersect(clip));
                    break;

                case PatternGridGeometry.BandKind.Rows:
                    var rows = _geometry.VisibleRows(band, clip);
                    // Arithmetic within the already-resolved band. No lookup
                    // per cell, and no traversal of preceding hidden rows.
                    for (int row = rows.Start; row < rows.End; row++)
                    {
                        double y = band.Top + (row - band.FirstDisplayRow) * PatternGridGeometry.RowHeight;
                        if (rowHeaders)
                        {
                            Rect header = new(0, y, PatternGridGeometry.RowHeaderWidth, PatternGridGeometry.RowHeight);
                            _painter.RowHeader(context, row, header, header.Intersect(clip));
                        }
                        for (int channel = channels.Start; channel < channels.End; channel++)
                        {
                            Rect cell = new(PatternGridGeometry.RowHeaderWidth + channel * PatternGridGeometry.CellWidth,
                                y, PatternGridGeometry.CellWidth, PatternGridGeometry.RowHeight);
                            _painter.Cell(context, row, channel, cell, cell.Intersect(clip));
                        }
                    }
                    break;
            }
        }
    }
}
