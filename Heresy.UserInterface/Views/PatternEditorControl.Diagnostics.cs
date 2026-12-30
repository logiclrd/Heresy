using System;
using System.Linq;

using Avalonia;
using Avalonia.Controls;

using Heresy.UserInterface.Diagnostics;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
    internal long DiagnosticId { get; } = Ui1Diagnostics.NewEditorId();
    private int _diagnosticGridRevision;

    protected override Size MeasureOverride(Size availableSize)
    {
        using var measurement = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Measure);
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        using var measurement = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Arrange);
        return base.ArrangeOverride(finalSize);
    }

    private void ObserveRealization()
    {
        if (DiagnosticId == 0 || !Ui1Diagnostics.EditorEnabled) return;
        using var observation = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Inventory);
        long tabs = 0, shells = 0, populated = 0;
        foreach (var strip in _effectStrips.Values)
        {
            var count = strip.DiagnosticCounts();
            tabs += count.Tabs;
            shells += count.Shells;
            populated += count.Populated;
        }
        Ui1Diagnostics.EditorControls(DiagnosticId, _diagnosticGridRevision,
            _context.Rows.Count, _realizedChannelCount, _realizedRows.Count, _realizedRows.Keys.Count(key => key < 0),
            _cellBorders.Count, _unavailableCells.Count, _rowHeaders.Count, _effectStrips.Count,
            _patternGrid?.Children.Count ?? 0);
        Ui1Diagnostics.EditorStripCounts(DiagnosticId, _diagnosticGridRevision, tabs, shells, populated);
    }

    private void ObserveViewport()
    {
        if (DiagnosticId == 0 || !Ui1Diagnostics.EditorEnabled) return;
        Ui1Diagnostics.EditorViewport(DiagnosticId, _diagnosticGridRevision,
            _scroll.Viewport.Width, _scroll.Viewport.Height, _scroll.Extent.Width,
            _scroll.Extent.Height, _scroll.Offset.X, _scroll.Offset.Y, GridHasKeyboardFocus,
            _cursor.Row, _cursor.Channel);
    }

    private void ObserveFirstLayout(object? sender, EventArgs args)
    {
        if (!Ui1Diagnostics.EditorEnabled || _historyEnded)
        {
            LayoutUpdated -= ObserveFirstLayout;
            return;
        }
        if (TopLevel.GetTopLevel(this) is null || _scroll.Viewport.Height <= 0) return;
        LayoutUpdated -= ObserveFirstLayout;
        Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.FirstLayout,
            _diagnosticGridRevision);
        ObserveViewport();
        Ui1Diagnostics.EditorMemory(DiagnosticId, Ui1Diagnostics.EditorLife.FirstLayout);
    }
}
