using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heresy.Core.Patterns;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
    private static readonly IReadOnlyList<PatternEffect> NoSurfaceEffects = Array.Empty<PatternEffect>();
    private double _surfaceEffectScroll;
    private DispatcherTimer? _surfaceEdgeTimer, _surfaceTooltipTimer;
    private int _surfaceEdgeDirection;
    private IPointer? _surfaceDragPointer;
    private (int Row, int Channel) _surfaceDragAddress;
    private int _surfaceDragIndex = -1;
    private Point _surfaceDragStart;
    private bool _surfaceDragActive;
    private Func<bool>? _surfaceDragValid;
    private ContextMenu? _surfaceMenu;
    private Border? _surfaceAnchor;
    private (int Row, int Channel, PatternCellField Field, int Effect)? _surfaceTooltipTarget;
    private long _surfaceMenuSession;
    private bool _retiringSurfacePopup;

    internal double SurfaceEffectScrollForTesting => _surfaceEffectScroll;
    internal int SurfaceDragIndexForTesting => _surfaceDragActive ? _surfaceDragIndex : -1;
    internal void ReleaseSurfaceDragCaptureForTesting() => _surfaceDragPointer!.Capture(null);
    internal ContextMenu? SurfaceMenuForTesting => _surfaceMenu;

    private readonly record struct SurfaceHit(int Row, int Channel, Rect Bounds,
        PatternCellField Field, int Effect, ExpandedEffectField EffectField,
        int EdgeDirection, bool InStrip, bool Expanded);

    private bool ValidSurfaceAddress(int row, int channel)
        => (uint)row < (uint)_context.Rows.Count
        && (uint)channel < (uint)_context.GetRow(row).Pattern.ChannelCount;

    private IReadOnlyList<PatternEffect> SurfaceEffects(int row, int channel)
    {
        var mapped = _context.GetRow(row);
        return (IReadOnlyList<PatternEffect>?)mapped.Pattern.Grid[mapped.PatternRow, channel]?.Effects
            ?? NoSurfaceEffects;
    }

    private bool TrySurfaceHit(Point point, out SurfaceHit hit)
    {
        hit = default;
        if (_drawingSurface is not { } surface || _drawingPainter is not { } painter
            || IsDrawingSurfaceInstalled && !surface.CurrentViewport.Contains(point)
            || !surface.Geometry.TryHitCell(point, out int row, out int channel)
            || !ValidSurfaceAddress(row, channel)
            || !surface.Geometry.TryGetCellBounds(row, channel, out Rect bounds))
            return false;
        bool expanded = _expandedCell == (row, channel);
        var effects = SurfaceEffects(row, channel);
        Rect strip = PatternGridEffectPainter.Bounds(bounds, expanded);
        var tab = PatternGridEffectPainter.Hit(effects, strip, point, expanded, expanded ? _surfaceEffectScroll : 0);
        bool inStrip = strip.Contains(point);
        PatternCellField field;
        if (tab.Index >= 0)
            field = tab.Field == ExpandedEffectField.Parameter ? PatternCellField.EffectParameter : PatternCellField.EffectCommand;
        else if (tab.EdgeDirection != 0)
            field = PatternCellField.EffectCommand;
        else
        {
            if (!painter.TryGetCellGeometry(row, channel, out var geometry)) return false;
            field = geometry.HitTest(point.X - bounds.X, effects.Count,
                effects.Count != 1 || PatternEffectCodec.IsTrackerStyle(effects[0]));
        }
        hit = new(row, channel, bounds, field, tab.Index, tab.Field, tab.EdgeDirection, inStrip, expanded);
        return true;
    }

    private void WireDrawingInput(PatternGridSurface surface)
    {
        bool Current() => ReferenceEquals(_drawingSurface, surface) && !surface.IsRetired && CanAcceptCellInput;
        surface.KeyDown += async (_, e) =>
        {
            if (!Current()) { e.Handled = true; return; }
            if (ValidSurfaceAddress(_cursor.Row, _cursor.Channel))
                await OnCellKeyDownAsync(_cursor.Row, _cursor.Channel, e);
        };
        surface.KeyUp += (_, e) => { if (Current()) OnCellKeyUp(e); else e.Handled = true; };
        surface.TextInput += (_, e) =>
        {
            if (!Current()) { e.Handled = true; return; }
            if (ValidSurfaceAddress(_cursor.Row, _cursor.Channel))
                OnCellTextInput(_cursor.Row, _cursor.Channel, e);
        };
        surface.PointerPressed += (_, e) => { if (Current()) OnSurfacePressed(surface, e); else e.Handled = true; };
        surface.PointerMoved += (_, e) => { if (Current()) OnSurfaceMoved(surface, e); };
        surface.PointerReleased += (_, e) => { if (Current()) OnSurfaceReleased(surface, e); };
        surface.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Source, surface)) CancelSurfaceDrag();
        };
        surface.PointerExited += (_, _) =>
        {
            if (_surfaceDragPointer is null) StopSurfaceEdge();
            SetSurfaceTooltip(null, null);
        };
        surface.ContextRequested += (_, e) => { if (Current()) OnSurfaceContextRequested(surface, e); else e.Handled = true; };
        surface.LostFocus += (_, _) =>
        {
            if (!Current()) return;
            CommitPendingVolumeOnFocusLoss();
            InterruptPatternHistory();
            RefreshCursorVisuals();
        };
        surface.DetachedFromVisualTree += (_, _) =>
        {
            if (ReferenceEquals(_drawingSurface, surface)) RetireSurfaceInteractions(surface);
        };
    }

    private void OnSurfacePressed(PatternGridSurface surface, PointerPressedEventArgs e)
    {
        if (IgnoreCellInput(e)) return;
        SetSurfaceTooltip(null, null);
        Point point = e.GetPosition(surface);
        if (!TrySurfaceHit(point, out var hit)) return; // headers and ghosts are not editable
        var properties = e.GetCurrentPoint(surface).Properties;
        bool right = properties.IsRightButtonPressed;
        if (right && hit.InStrip) return; // context request addresses the actual tab
        if (_recordingHandle.HasValue)
        {
            e.Handled = true;
            _ = RequestMouseRecordingJumpAsync(hit.Row, hit.Channel);
            return;
        }
        if (hit.EdgeDirection != 0)
        {
            ScrollSurfaceEffects(hit.EdgeDirection * 12);
            e.Handled = true;
            return;
        }
        if (hit.Effect >= 0)
        {
            CommitPendingVolumeOnFocusLoss();
            SelectExpandedEffect(hit.Row, hit.Channel, hit.Effect, hit.EffectField);
            if (hit.EffectField == ExpandedEffectField.Native && properties.IsLeftButtonPressed && e.ClickCount >= 2)
                _ = EditNativeEffectAtAsync(hit.Row, hit.Channel, hit.Effect);
            else if (hit.Expanded && properties.IsLeftButtonPressed && _expandedCell == (hit.Row, hit.Channel))
            {
                CancelSurfaceDrag();
                _surfaceDragAddress = (hit.Row, hit.Channel);
                _surfaceDragIndex = hit.Effect;
                _surfaceDragStart = point;
                _surfaceDragPointer = e.Pointer;
                _surfaceDragValid = CaptureEffectActionTarget(hit.Row, hit.Channel);
                e.Pointer.Capture(surface);
            }
            e.Handled = true;
            return;
        }
        NavigatePointerCell(hit.Row, hit.Channel, hit.Field, properties.IsLeftButtonPressed);
        e.Handled = true;
    }

    // The old cell and the surface both route ordinary field selection to
    // this command. The field has already been resolved from its own exact
    // layout, and a pending volume is committed before the address changes.
    private void NavigatePointerCell(int row, int channel, PatternCellField field, bool left)
    {
        bool sourceWasActive = _cursor.Row == row && _cursor.Channel == channel
            && _cursor.Field == PatternCellField.Source;
        if (_expandedCell == (row, channel)) CollapseVisualEffects(collapseCursor: true);
        if (_volumePreviewAddress is (int pendingRow, int pendingChannel)
            && (pendingRow != row || pendingChannel != channel || field != PatternCellField.Volume))
            CommitPendingVolumeOnFocusLoss(pendingRow, pendingChannel);
        _volumeInput.Reset();
        _cursor.SetPosition(row, channel, field);
        UpdateCurrentPatternControls();
        FocusCursorCell();
        RefreshCursorVisuals();
        if (field == PatternCellField.Source && sourceWasActive && left)
            OpenSourceAt(row, channel);
    }

    private void OnSurfaceMoved(PatternGridSurface surface, PointerEventArgs e)
    {
        Point point = e.GetPosition(surface);
        if (ReferenceEquals(_surfaceDragPointer, e.Pointer))
        {
            // Cell edits and topology replacement cancel capture explicitly.
            // The exact effect-identity fence is checked once on drop, not
            // by traversing a potentially large stack at pointer frequency.
            if (!_surfaceDragActive && HasSurfaceDragDisplacement(point))
            {
                _surfaceDragActive = true;
                surface.InvalidateVisual();
            }
            int edge = TrySurfaceHit(point, out var dragHit) && (dragHit.Row, dragHit.Channel) == _surfaceDragAddress
                ? dragHit.EdgeDirection : 0;
            SetSurfaceEdge(edge);
            return;
        }
        Point rootPoint = e.GetPosition(this);
        if (_lastEffectPointerPosition == rootPoint) return;
        _lastEffectPointerPosition = rootPoint;
        if (!TrySurfaceHit(point, out var hit))
        {
            StopSurfaceEdge();
            SetSurfaceTooltip(null, null);
            CollapseSurfaceForDistance(point);
            return;
        }

        if (hit.Effect >= 0 && !hit.Expanded)
        {
            ExpandVisualEffects(hit.Row, hit.Channel);
            // Hover expansion changes the tab placement, but must not
            // repeatedly expand or scroll on layout-generated events.
            StopSurfaceEdge();
        }
        else SetSurfaceEdge(hit.EdgeDirection);
        UpdateSurfaceTooltip(hit);
        CollapseSurfaceForDistance(point);
    }

    private void UpdateSurfaceTooltip(SurfaceHit hit)
    {
        var key = (hit.Row, hit.Channel, hit.Field, hit.Effect);
        if (_surfaceTooltipTarget == key) return;
        string? tip = null;
        if (hit.Effect >= 0)
            tip = PatternEffectViewModel.Create(SurfaceEffects(hit.Row, hit.Channel)[hit.Effect]).CompactText;
        else if (_drawingPainter?.TryGetCellLabels(hit.Row, hit.Channel, out _, out var labels) == true)
            tip = hit.Field switch
            {
                PatternCellField.Note or PatternCellField.Octave => labels.PitchTooltip,
                PatternCellField.Source => labels.SourceTooltip ?? labels.Source,
                _ => labels.WarningTooltip
            };
        SetSurfaceTooltip(key, tip);
    }

    private void SetSurfaceTooltip((int Row, int Channel, PatternCellField Field, int Effect)? target, string? tip)
    {
        if (_surfaceTooltipTarget == target) return;
        _surfaceTooltipTarget = target;
        _surfaceTooltipTimer?.Stop();
        if (_drawingSurface is not { } surface) return;
        ToolTip.SetIsOpen(surface, false);
        ToolTip.SetTip(surface, tip);
        if (tip is null || _surfaceDragPointer is not null) return;
        // PointerEntered is no longer a field transition. Preserve the
        // native tooltip delay with one timer keyed to the logical hit.
        if (_surfaceTooltipTimer is null)
        {
            _surfaceTooltipTimer = new DispatcherTimer();
            _surfaceTooltipTimer.Tick += (_, _) =>
            {
                _surfaceTooltipTimer.Stop();
                if (_surfaceTooltipTarget is not null && _drawingSurface is { IsRetired: false } current
                    && current.IsPointerOver && _surfaceDragPointer is null
                    && _surfaceMenu is null && _sourceFlyout is null && CanAcceptCellInput)
                    ToolTip.SetIsOpen(current, true);
            };
        }
        _surfaceTooltipTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, ToolTip.GetShowDelay(surface)));
        _surfaceTooltipTimer.Start();
    }

    private void CollapseSurfaceForDistance(Point point)
    {
        if (_surfaceDragPointer is not null || _expandedCell is not { } address
            || _drawingSurface?.Geometry.TryGetRowBounds(address.Row, out Rect row) != true) return;
        if (EffectStripLayout.ShouldCollapseForPointer(new(row.X, row.Y, row.Width, row.Height),
            new(point.X, point.Y), RowHeight, distanceInRowHeights: 5))
        {
            CollapseVisualEffects(collapseCursor: true);
            RefreshCursorVisuals();
        }
    }

    private bool HasSurfaceDragDisplacement(Point point)
    {
        Vector delta = point - _surfaceDragStart;
        return delta.X * delta.X + delta.Y * delta.Y >= 16;
    }

    private void OnSurfaceReleased(PatternGridSurface surface, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(_surfaceDragPointer, e.Pointer)
            || e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
        Point point = e.GetPosition(surface);
        var address = _surfaceDragAddress;
        int source = _surfaceDragIndex, target = source;
        bool valid = _surfaceDragValid?.Invoke() == true && _expandedCell == address;
        bool moved = _surfaceDragActive || HasSurfaceDragDisplacement(point);
        if (valid && surface.Geometry.TryGetCellBounds(address.Row, address.Channel, out Rect cell))
        {
            var strip = PatternGridEffectPainter.Bounds(cell, true);
            var layout = PatternGridEffectPainter.Placement(SurfaceEffects(address.Row, address.Channel).Count,
                strip.Width, true, _surfaceEffectScroll);
            target = layout.DragTarget(point.X - strip.X);
        }
        CancelSurfaceDrag();
        if (valid && moved && source != target)
            ReorderEffectByDrag(address.Row, address.Channel, source, target);
        e.Handled = true;
    }

    private void CancelSurfaceDrag()
    {
        var pointer = _surfaceDragPointer;
        bool wasActive = _surfaceDragActive;
        _surfaceDragPointer = null;
        _surfaceDragIndex = -1;
        _surfaceDragActive = false;
        _surfaceDragValid = null;
        StopSurfaceEdge();
        if (pointer is not null && ReferenceEquals(pointer.Captured, _drawingSurface)) pointer.Capture(null);
        if (wasActive) _drawingSurface?.InvalidateVisual();
    }

    private void ResetSurfaceExpansion()
    {
        CancelSurfaceDrag();
        _surfaceEffectScroll = 0;
    }

    private void SetSurfaceEdge(int direction)
    {
        if (_surfaceEdgeDirection == direction) return;
        _surfaceEdgeDirection = direction;
        if (direction == 0) { _surfaceEdgeTimer?.Stop(); return; }
        ScrollSurfaceEffects(direction * 12);
        if (_surfaceEdgeTimer is null)
        {
            _surfaceEdgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _surfaceEdgeTimer.Tick += (_, _) =>
            {
                if (_surfaceEdgeDirection != 0 && IsDrawingSurfaceInstalled)
                    ScrollSurfaceEffects(_surfaceEdgeDirection * 12);
                else StopSurfaceEdge();
            };
        }
        _surfaceEdgeTimer.Start();
    }

    private void StopSurfaceEdge()
    {
        _surfaceEdgeDirection = 0;
        _surfaceEdgeTimer?.Stop();
    }

    private void ScrollSurfaceEffects(double delta)
    {
        if (_expandedCell is not { } address || !ValidSurfaceAddress(address.Row, address.Channel)
            || _drawingSurface is not { } surface) return;
        double max = EffectStripLayout.GetMaximumExpandedScroll(SurfaceEffects(address.Row, address.Channel).Count,
            CellWidth - 2, PatternEffectAppearance.TabWidth, PatternEffectAppearance.EdgeWidth);
        double next = Math.Clamp(_surfaceEffectScroll + delta, 0, max);
        if (next == _surfaceEffectScroll) return;
        _surfaceEffectScroll = next;
        surface.InvalidateVisual();
    }

    private Func<bool> CaptureSurfaceSourceTarget(PatternGridSurface surface, int row, int channel)
    {
        var address = _context.GetRow(row);
        var cell = address.Pattern.Grid[address.PatternRow, channel];
        var source = cell?.EffectiveSourceColumnId;
        long generation = _logicalTargetGeneration;
        return () => CanAcceptCellInput && ReferenceEquals(_drawingSurface, surface)
            && !surface.IsRetired && generation == _logicalTargetGeneration && ValidSurfaceAddress(row, channel)
            && ReferenceEquals(_context.GetRow(row), address)
            && ReferenceEquals(address.Pattern.Grid[address.PatternRow, channel], cell)
            && cell?.EffectiveSourceColumnId == source;
    }

    private bool OpenSourceAt(int row, int channel)
    {
        if (IsDrawingSurfaceInstalled && _drawingSurface is { } surface
            && TrySurfaceSourceBounds(row, channel, out Rect bounds))
        {
            RetireSurfacePopup(surface);
            if (_cursor.Row == row && _cursor.Channel == channel) RevealDrawingCursor(horizontal: true);
            var anchor = surface.AcquireAnchor(bounds);
            _surfaceAnchor = anchor;
            var valid = CaptureSurfaceSourceTarget(surface, row, channel);
            OpenSourcePopup(row, channel, anchor, valid, () => ReleaseSurfaceAnchor(surface, anchor));
            return true;
        }
        return false;
    }

    private bool TrySurfaceSourceBounds(int row, int channel, out Rect bounds)
    {
        bounds = default;
        if (_drawingSurface?.Geometry.TryGetCellBounds(row, channel, out Rect cell) != true
            || _drawingPainter?.TryGetCellGeometry(row, channel, out var geometry) != true) return false;
        Rect source = PatternGridDraw.Translate(geometry.Source, cell.Position);
        bounds = new(source.X, source.Y + 1, source.Width, Math.Max(0, source.Height - 2));
        return true;
    }

    private void OnSurfaceContextRequested(PatternGridSurface surface, ContextRequestedEventArgs e)
    {
        if (IgnoreCellInput(e)) return;
        if (e.TryGetPosition(surface, out Point point))
        {
            if (!TrySurfaceHit(point, out var hit)) return;
            if (hit.Effect >= 0 || hit.InStrip && SurfaceEffects(hit.Row, hit.Channel).Count == 0)
                e.Handled = OpenSurfaceEffectMenu(surface, hit.Row, hit.Channel, hit.Effect >= 0 ? hit.Effect : null, revealTab: false);
            else if (!hit.Expanded && hit.Field == PatternCellField.Source
                && TrySurfaceSourceBounds(hit.Row, hit.Channel, out Rect bounds))
            {
                RetireSurfacePopup(surface);
                var valid = CaptureSurfaceSourceTarget(surface, hit.Row, hit.Channel);
                MenuItem clear = new() { Header = "Clear" };
                OpenSurfaceMenu(surface, bounds, valid, guarded =>
                {
                    clear.Click += (_, _) => { if (guarded()) ClearSource(hit.Row, hit.Channel); };
                    return [clear];
                });
                e.Handled = true;
            }
        }
        else if (ValidSurfaceAddress(_cursor.Row, _cursor.Channel)
            && _cursor.Field is PatternCellField.EffectCommand or PatternCellField.EffectParameter)
        {
            var effects = SurfaceEffects(_cursor.Row, _cursor.Channel);
            e.Handled = OpenSurfaceEffectMenu(surface, _cursor.Row, _cursor.Channel,
                effects.Count == 0 ? null : Math.Clamp(_cursor.IsExpanded ? _cursor.ExpandedEffectIndex : 0, 0, effects.Count - 1), revealTab: true);
        }
    }

    private bool OpenSurfaceEffectMenu(PatternGridSurface surface, int row, int channel, int? index, bool revealTab)
    {
        if (!ValidSurfaceAddress(row, channel) || !surface.Geometry.TryGetCellBounds(row, channel, out Rect cell)) return false;
        var effects = SurfaceEffects(row, channel);
        if (index is int i ? (uint)i >= (uint)effects.Count : effects.Count != 0) return false;
        if (revealTab) RevealDrawingCursor(horizontal: true);
        bool expanded = _expandedCell == (row, channel);
        Rect strip = PatternGridEffectPainter.Bounds(cell, expanded);
        Rect bounds = strip;
        PatternEffectViewModel? effect = null;
        if (index is int tab)
        {
            var placement = PatternGridEffectPainter.Placement(effects.Count, strip.Width, expanded, _surfaceEffectScroll);
            var item = placement[tab];
            // Keyboard menu uses the selected tab even if it has scrolled
            // under an edge. Expose it before anchoring; not a reflow.
            if (revealTab && expanded && placement.EdgeWidth > 0)
            {
                if (item.X < placement.EdgeWidth)
                    ScrollSurfaceEffects(item.X - placement.EdgeWidth);
                else if (item.X + item.Width > strip.Width - placement.EdgeWidth)
                    ScrollSurfaceEffects(item.X + item.Width - (strip.Width - placement.EdgeWidth));
                placement = PatternGridEffectPainter.Placement(effects.Count, strip.Width, true, _surfaceEffectScroll);
                item = placement[tab];
            }
            bounds = new Rect(strip.X + item.X, strip.Y + 1, item.Width, strip.Height - 2).Intersect(strip);
            if (bounds.Width <= 0) bounds = strip;
            effect = PatternEffectViewModel.Create(effects[tab]);
        }
        var valid = CaptureEffectActionTarget(row, channel);
        var actions = new EffectMenuActions(
            (i, field) => SelectExpandedEffect(row, channel, i, field),
            i => _ = EditNativeEffectAtAsync(row, channel, i),
            (i, after) => _ = InsertNativeEffectAtAsync(row, channel, i, after),
            () => _ = InsertNativeEffectAtAsync(row, channel, null, false),
            () => _ = CopyEffectStackAsync(row, channel),
            () => _ = PasteEffectStackAsync(row, channel),
            i => DeleteEffectAt(row, channel, i),
            (i, after) => InsertEffectAt(row, channel, i, after),
            (i, after, command) => InsertTrackerEffectAt(row, channel, i, after, command));
        OpenSurfaceMenu(surface, bounds, valid, guarded => index is int selected
            ? PatternEffectMenuItems.BuildContextMenuItems(actions, selected, effect!, guarded)
            : PatternEffectMenuItems.BuildEmptyContextMenuItems(actions, guarded), keyboard: revealTab);
        return true;
    }

    private void OpenSurfaceMenu(PatternGridSurface surface, Rect bounds, Func<bool> valid,
        Func<Func<bool>, object[]> build, bool keyboard = false)
    {
        RetireSurfacePopup(surface);
        var anchor = surface.AcquireAnchor(bounds);
        _surfaceAnchor = anchor;
        ContextMenu menu = new() { Placement = keyboard ? PlacementMode.Bottom : PlacementMode.Pointer };
        _surfaceMenu = menu;
        anchor.ContextMenu = menu;
        long session = ++_surfaceMenuSession;
        bool Current() => session == _surfaceMenuSession && ReferenceEquals(_surfaceMenu, menu)
            && ReferenceEquals(_drawingSurface, surface) && !surface.IsRetired && valid();
        using (Ui1Diagnostics.BeginMenuOpen())
            menu.ItemsSource = build(Current);
        menu.Closed += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, menu)) return;
            if (ReferenceEquals(_surfaceMenu, menu))
            {
                _surfaceMenu = null;
                _surfaceMenuSession++;
            }
            ReleaseSurfaceAnchor(surface, anchor);
            Dispatcher.UIThread.Post(() => menu.ItemsSource = null, DispatcherPriority.Background);
        };
        menu.Open(anchor);
    }

    private void ReleaseSurfaceAnchor(PatternGridSurface surface, Border anchor)
    {
        if (ReferenceEquals(_surfaceAnchor, anchor)) _surfaceAnchor = null;
        surface.ReleaseAnchor(anchor);
    }

    private void RetireSurfacePopup(PatternGridSurface surface)
    {
        _retiringSurfacePopup = true;
        try
        {
            _surfaceMenuSession++;
            var menu = _surfaceMenu;
            _surfaceMenu = null;
            menu?.Close();
            if (_surfaceAnchor is not null)
            {
                _sourceFlyout?.Hide();
                if (_surfaceAnchor is { } anchor) ReleaseSurfaceAnchor(surface, anchor);
            }
        }
        finally { _retiringSurfacePopup = false; }
    }

    private void RetireSurfaceInteractions(PatternGridSurface surface)
    {
        ResetSurfaceExpansion();
        RetireSurfacePopup(surface);
        SetSurfaceTooltip(null, null);
    }
}
