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
    private IPatternGridPainter _painter;
    private PatternGridGeometry _geometry;
    private Rect _effectiveViewport;
    private PatternGridSegmentHeaders? _measuredHeaders;
    private bool _retired;
    private Border? _anchor;
    private Rect _anchorBounds;

    // This is the only native child of the surface, present solely while
    // an interaction needs a real placement target. It never receives hits
    // or contributes to the measured logical extent.
    internal Border AcquireAnchor(Rect bounds)
    {
        ObjectDisposedException.ThrowIf(_retired, this);
        if (_anchor is not null) ReleaseAnchor(_anchor);
        _anchorBounds = bounds;
        _anchor = new Border { Focusable = false, IsHitTestVisible = false };
        LogicalChildren.Add(_anchor);
        VisualChildren.Add(_anchor);
        InvalidateMeasure();
        TopLevel.GetTopLevel(this)?.UpdateLayout();
        return _anchor;
    }

    internal void ReleaseAnchor(Border target)
    {
        if (!ReferenceEquals(_anchor, target)) return;
        _anchor = null;
        VisualChildren.Remove(target);
        LogicalChildren.Remove(target);
        _anchorBounds = default;
        InvalidateMeasure();
    }

    internal int AnchorCount => _anchor is null ? 0 : 1;
    internal bool IsRetired => _retired;
    internal Rect AnchorBounds => _anchorBounds;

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

    // A typography or device-scale change invalidates both the calculated
    // extent and the prepared draw data. Swap the complete generation in
    // place; retaining the native focus/scroll host does not retain shapes
    // calculated with the old metrics.
    public void ReplacePresentation(PatternGridSegmentHeaders headers, IPatternGridPainter painter)
    {
        ObjectDisposedException.ThrowIf(_retired, this);
        _measuredHeaders?.Dispose();
        if (_painter is IDisposable disposable) disposable.Dispose();
        _measuredHeaders = headers;
        _painter = painter;
        _geometry = headers.Geometry;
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
        if (_anchor is not null) ReleaseAnchor(_anchor);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _anchor?.Measure(_anchorBounds.Size);
        return _geometry.Extent;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _anchor?.Arrange(_anchorBounds);
        return finalSize;
    }

    internal Rect CurrentViewport
    {
        get
        {
            var offset = _scroll.Offset;
            return _geometry.ClipViewport(_effectiveViewport.Intersect(
                new Rect(new Point(offset.X, offset.Y), _scroll.Viewport)));
        }
    }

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
        Collect(context, CurrentViewport);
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
