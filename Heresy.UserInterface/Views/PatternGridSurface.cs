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
    // Collection lifetime bounds retained descriptors, including pure
    // scroll/resize invalidations and an empty effective viewport.
    void BeginCollection(Rect viewport) { }
    void EndCollection() { }
    void ResetGeometry() { }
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
internal sealed class PatternGridSurface : Control, IDisposable
{
    private readonly ScrollViewer _scroll;
    private readonly IPatternGridPainter _painter;
    private PatternGridGeometry _geometry;
    private Rect _effectiveViewport;
    private PatternGridSegmentHeaders? _measuredHeaders;
    private bool _retired;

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

    // For actual Sequence content this overload couples the header layout
    // lifetime to the very geometry it determined. The geometry-only form
    // above is useful for deterministic traversal tests and plain Patterns.
    public PatternGridSurface(ScrollViewer scroll, PatternGridSegmentHeaders headers, IPatternGridPainter painter)
        : this(scroll, headers.Geometry, painter)
    {
        _measuredHeaders = headers;
    }

    internal event Action? Retired;

    public PatternGridGeometry Geometry => _geometry;

    public void ReplaceGeometry(PatternGridSegmentHeaders headers)
    {
        ObjectDisposedException.ThrowIf(_retired, this);
        if (ReferenceEquals(_measuredHeaders, headers)) return;
        // Transfer ownership atomically on the UI thread: never collect
        // the new geometry using the old measured text or vice versa.
        _measuredHeaders?.Dispose();
        _measuredHeaders = headers;
        _geometry = headers.Geometry;
        _painter.ResetGeometry();
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void Dispose()
    {
        if (_retired) return;
        _retired = true;
        _scroll.ScrollChanged -= OnScrollChanged;
        EffectiveViewportChanged -= OnEffectiveViewportChanged;
        _measuredHeaders?.Dispose();
        _measuredHeaders = null;
        if (_painter is IDisposable disposable) disposable.Dispose();
        _effectiveViewport = default;
        InvalidateVisual();
        var retired = Retired;
        Retired = null;
        retired?.Invoke();
    }

    protected override Size MeasureOverride(Size availableSize) => _geometry.Extent;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_retired)
        {
            _scroll.ScrollChanged += OnScrollChanged;
            InvalidateVisual();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _scroll.ScrollChanged -= OnScrollChanged;
        _effectiveViewport = default;
        if (!_retired) _painter.ResetGeometry();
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
        if (_retired || !this.IsAttachedToVisualTree()) return;
        var offset = _scroll.Offset;
        var extentViewport = new Rect(new Point(offset.X, offset.Y), _scroll.Viewport);
        Rect visible = _geometry.ClipViewport(_effectiveViewport.Intersect(extentViewport));
        Collect(context, visible);
    }

    // This is the actual Render traversal, exposed to deterministic headless
    // tests that provide a drawing context and an independently known view.
    internal void Collect(DrawingContext context, Rect viewport)
    {
        if (_retired) return;
        Rect clip = _geometry.ClipViewport(viewport);
        _painter.BeginCollection(clip);
        try
        {
            if (clip.Width <= 0 || clip.Height <= 0) return;
            CollectVisible(context, clip);
        }
        finally { _painter.EndCollection(); }
    }

    private void CollectVisible(DrawingContext context, Rect clip)
    {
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
                    var visible = bounds.Intersect(clip);
                    if (_measuredHeaders?.Draw(context, band.SegmentIndex, bounds, visible) != true)
                        _painter.SegmentHeader(context, band.SegmentIndex, bounds, visible);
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
