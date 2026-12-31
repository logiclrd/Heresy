using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGridDrawingTests
{
    private static PatternGridTextCache.Style TextStyle
        => new(new Typeface(FontFamily.Default), 12, Brushes.Black);

    [Test]
    public void ArithmeticEffectPlacementSeeksAcrossLargeStacksAndHitsFrontmostTab()
    {
        var compact = EffectStripLayout.CompactPlacement(1000, 54, 52, 5);
        Assert.That(compact.Visible(0, 54), Is.EqualTo((989, 1000)));
        Assert.That(compact.HitTab(1), Is.EqualTo(998));
        Assert.That(compact.HitTab(2), Is.EqualTo(999));
        Assert.That(compact.HitTab(54), Is.EqualTo(-1));
        var expanded = EffectStripLayout.ExpandedPlacement(1000, 306, 52, 16, 100000);
        Assert.That(expanded.MaximumScroll, Is.EqualTo(51726));
        Assert.That(expanded.Visible(0, 306), Is.EqualTo((994, 1000)));
        Assert.That(expanded.HitTab(305), Is.EqualTo(-1));
        Assert.That(expanded.HitTab(289), Is.EqualTo(999));
        Assert.That(expanded[999], Is.EqualTo(new EffectStripLayoutItem(999, 238, 52)));
        // The explicit legacy array and indexed lookup share the same
        // placement, including narrow reveal and fractional scrolling.
        var array = EffectStripLayout.Expanded(12, 306, 52, 16, 53.25);
        var indexed = EffectStripLayout.ExpandedPlacement(12, 306, 52, 16, 53.25);
        for (int index = 0; index < array.Length; index++)
            Assert.That(indexed[index], Is.EqualTo(array[index]));
    }

    [AvaloniaTest]
    public void EffectPainterOnlyDescribesIntersectingTabsAndReusesStationaryDescriptors()
    {
        var stack = Enumerable.Range(0, 1000).Select(i => (PatternEffect)new TrackerSpeedPatternEffect((byte)(i % 255))).ToArray();
        using var text = new PatternGridTextCache();
        var painter = new PatternGridEffectPainter(text, TextStyle);
        var cell = new Rect(0, 0, 308, 28);
        var state = new EffectStripDecoration(false, false, default, -1, default, true);
        using var bitmap = new RenderTargetBitmap(new PixelSize(308, 28), new Vector(96, 96));
        using var drawing = bitmap.CreateDrawingContext();

        void Draw(EffectStripDecoration selection, Rect visible, double scroll)
        {
            painter.BeginCollection();
            painter.Draw(drawing, stack, cell, visible, selection, scroll);
            painter.EndCollection();
        }

        Draw(state, cell, 0);
        Assert.That(painter.TabSubmissions, Is.EqualTo(11));
        Assert.That(painter.RetainedDescriptors, Is.EqualTo(11));
        Assert.That(painter.DescriptorCreations, Is.EqualTo(11));
        Draw(state, cell, 0);
        Assert.That(painter.DescriptorCreations, Is.EqualTo(11));
        Assert.That(painter.TabSubmissions, Is.EqualTo(22));

        // A fragment on the Note side cannot submit even one compact tab.
        Draw(state, new Rect(0, 0, 30, 28), 0);
        Assert.That(painter.TabSubmissions, Is.EqualTo(22));
        Assert.That(painter.RetainedDescriptors, Is.Zero);

        Draw(state with { Expanded = true }, cell, 100000);
        Assert.That(painter.RetainedDescriptors, Is.EqualTo(6));
        Assert.That(painter.TabSubmissions, Is.EqualTo(28));
        var strip = PatternGridEffectPainter.Bounds(cell, true);
        Assert.That(PatternGridEffectPainter.Hit(stack, strip, new Point(2, 14), true, 100000).EdgeDirection, Is.EqualTo(-1));
        Assert.That(PatternGridEffectPainter.Hit(stack, strip, new Point(290, 14), true, 100000), Is.EqualTo((999, ExpandedEffectField.Parameter, 0)));
        Draw(state with { Expanded = true }, cell, 0);
        Assert.That(painter.RetainedDescriptors, Is.LessThanOrEqualTo(7));
    }

    private sealed class Source(PatternEditorContext context) : IPatternGridVisualSource
    {
        public PatternEditorContext Context { get; } = context;
        public int LabelReads;
        public int ActiveRow = -1;
        public PatternGridCellLabels ReadLabels(int row, int channel)
        {
            LabelReads++;
            var address = Context.GetRow(row);
            var cell = address.Pattern.Grid[address.PatternRow, channel];
            var text = Heresy.UserInterface.ViewModels.PatternCellViewModel.FormatNote(cell?.Note, out var pitch);
            return new(PatternNoteLabelParts.Split(text, ""), "Example", Brushes.Green,
                Heresy.UserInterface.ViewModels.PatternCellViewModel.FormatVolume(cell?.Volume), pitch);
        }

        public PatternGridCellPaintState ReadPaintState(int row, int channel)
            => new(Brushes.DarkGray, Brushes.LightGray, null, row == ActiveRow, Brushes.DeepSkyBlue,
                PatternCellField.Note, default);

        public IBrush? RowBackground(int row) => Brushes.Gray;
        public IBrush TintBrush(uint argb) => Brushes.Orange;
        public PatternGridScriptPaintState ScriptState(int segment) => new(true, 3, 16, Brushes.Green);
    }

    [AvaloniaTest]
    public void RealPainterRetainsOnlyTheIntersectingCellsAcrossLogicalScaleAndScroll()
    {
        PatternGridDraw.Submissions? reference = null;
        foreach (var (rows, channels) in new[] { (128, 8), (400, 8), (4096, 32) })
        {
            DocumentWorkspace workspace = new();
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Test", rows, channels);
            var source = new Source(PatternEditorContext.ForPattern(workspace.Document, pattern));
            var text = new PatternGridTextCache(12);
            var painter = new PatternGridEditorPainter(source, text, TextStyle, TextStyle, TextStyle, 1);
            using var surface = new PatternGridSurface(new ScrollViewer(),
                new PatternGridGeometry(source.Context, painter.ColumnHeaderHeight, _ => 30), painter);
            using var bitmap = new RenderTargetBitmap(new PixelSize(616, 84), new Vector(96, 96));
            using var drawing = bitmap.CreateDrawingContext();
            // Half of row 3, then rows 4, 5 and half of 6. One-and-a-half
            // channels, beginning halfway through channel 1.
            var view = new Rect(54 + 308 + 154, painter.ColumnHeaderHeight + 3 * 28 + 14, 462, 84);
            surface.CountSubmissionsForTesting = true;
            surface.Collect(drawing, view);
            Assert.That(surface.LastCollection.Cells, Is.EqualTo(8));
            Assert.That(surface.LastCollection.Columns, Is.Zero);
            Assert.That(surface.LastCollection.RowHeaders, Is.Zero);
            Assert.That(surface.LastSubmissions.Fills, Is.GreaterThan(0));
            Assert.That(surface.LastSubmissions.Lines, Is.GreaterThan(0));
            reference ??= surface.LastSubmissions;
            Assert.That(surface.LastSubmissions, Is.EqualTo(reference.Value));
            TestContext.Out.WriteLine($"{rows}x{channels}: {surface.LastCollection.Cells} cell sites; {surface.LastSubmissions}");
            Assert.That(source.LabelReads, Is.EqualTo(8));
            Assert.That(painter.RetainedCells, Is.EqualTo(8));
            Assert.That(painter.CellCreations, Is.EqualTo(8));
            source.ActiveRow = 4;
            surface.Collect(drawing, view);
            Assert.That(source.LabelReads, Is.EqualTo(8));
            Assert.That(painter.CellCreations, Is.EqualTo(8));
            // Content changes retire only the affected descriptor.
            painter.InvalidateCell(4, 1);
            surface.Collect(drawing, view);
            Assert.That(source.LabelReads, Is.EqualTo(9));

            var final = new Rect(surface.Geometry.Extent.Width - 1, surface.Geometry.Extent.Height - 1, 1, 1);
            surface.Collect(drawing, final);
            Assert.That(painter.RetainedCells, Is.EqualTo(1));
            Assert.That(painter.RetainedLabels, Is.Zero);
            Assert.That(source.LabelReads, Is.EqualTo(10));
            surface.Collect(drawing, default);
            Assert.That(painter.RetainedCells, Is.Zero);
            // Arbitrary logical hit preparation cannot accumulate unseen
            // measured descriptors between collection passes.
            for (int row = 0; row < 16; row++)
                Assert.That(painter.TryGetCellGeometry(row, 0, out _), Is.True);
            Assert.That(painter.RetainedCells, Is.Zero);
            Assert.That(painter.RetainedInteractionCells, Is.EqualTo(1));
            surface.Collect(drawing, default);
            Assert.That(painter.RetainedInteractionCells, Is.Zero);
            surface.Collect(drawing, new Rect(view.X, view.Y, view.Width / 2, view.Height));
            Assert.That(surface.LastCollection.Cells, Is.EqualTo(8)); // still intersects two channels
            surface.Collect(drawing, new Rect(view.X, view.Y, 100, view.Height));
            Assert.That(surface.LastCollection.Cells, Is.EqualTo(4));
            Assert.That(painter.RetainedCells, Is.EqualTo(4));
        }
    }

    [AvaloniaTest]
    public void EditorAdapterDrawsCurrentLogicalLabelsAndUsesTheirMeasuredHitStops()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Test", 2, 2);
        pattern.Grid[0, 0] = new PatternCell { Note = new PatternNoteOff(), Volume = 0.5 };
        var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { });
        var surface = editor.Surface();
        var painter = editor.DrawingPainterForTesting!;
        using (surface)
        using (var bitmap = new RenderTargetBitmap(new PixelSize(670, 100), new Vector(96, 96)))
        using (var drawing = bitmap.CreateDrawingContext())
        {
            var bounds = new Rect(0, 0, 670, surface.Geometry.Extent.Height);
            surface.Collect(drawing, bounds);
            Assert.That(painter.RetainedCells, Is.EqualTo(4));
            Assert.That(painter.TryGetCellGeometry(0, 0, out var geometry), Is.True);
            Assert.That(geometry.NoteCursor.Width, Is.EqualTo(66));
            Assert.That(geometry.HitTest(geometry.Source.Left + 0.1, 0, true), Is.EqualTo(PatternCellField.Source));
            Assert.That(painter.TryGetCellGeometry(0, 2, out _), Is.False);
            long initial = painter.CellCreations;
            pattern.Grid[0, 0]!.Note = null;
            editor.RefreshUnderlyingCell(pattern, 0, 0);
            surface.Collect(drawing, bounds);
            Assert.That(painter.CellCreations, Is.EqualTo(initial + 1));
            Assert.That(painter.TryGetCellGeometry(0, 0, out geometry), Is.True);
            Assert.That(geometry.NoteCursor.Width, Is.EqualTo(44));
            // Changes to the cursor do not recreate unaffected descriptors.
            editor.SetCursorPositionForTesting(1, 1, PatternCellField.Volume);
            editor.RefreshCursorVisuals();
            surface.Collect(drawing, bounds);
            Assert.That(painter.CellCreations, Is.EqualTo(initial + 1));
        }
    }
}
