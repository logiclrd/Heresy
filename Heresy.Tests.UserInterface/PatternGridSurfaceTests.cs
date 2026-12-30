using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGridSurfaceTests
{
    private sealed class Painter : IPatternGridPainter
    {
        public readonly List<(string Kind, int Row, int Channel, Rect Bounds, Rect Visible)> Operations = new();

        private void Submit(DrawingContext context, string kind, int row, int channel, Rect bounds, Rect visible)
        {
            Operations.Add((kind, row, channel, bounds, visible));
            // Each record corresponds to an actual DrawingContext call.
            context.FillRectangle(Brushes.Gray, visible);
        }

        public void ColumnHeader(DrawingContext context, int channel, Rect bounds, Rect visible)
            => Submit(context, "column", -1, channel, bounds, visible);
        public void SegmentHeader(DrawingContext context, int segment, Rect bounds, Rect visible)
            => Submit(context, "segment", segment, -1, bounds, visible);
        public void PrefixSeparator(DrawingContext context, Rect bounds, Rect visible)
            => Submit(context, "separator", -1, -1, bounds, visible);
        public void RowHeader(DrawingContext context, int row, Rect bounds, Rect visible)
            => Submit(context, "row", row, -1, bounds, visible);
        public void Cell(DrawingContext context, int row, int channel, Rect bounds, Rect visible)
            => Submit(context, "cell", row, channel, bounds, visible);
    }

    [AvaloniaTest]
    public void CollectionSubmitsOnlyIntersectingFurnitureAndCells()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Large", 1024, 32);
        var geometry = new PatternGridGeometry(PatternEditorContext.ForPattern(workspace.Document, pattern),
            20, _ => 30);
        var scroll = new ScrollViewer();
        var painter = new Painter();
        var surface = new PatternGridSurface(scroll, geometry, painter);

        // A viewport covering the last two DIPs of the first column header,
        // half of row 0 and the next one-and-a-half rows. Horizontal interval
        // covers 2 DIPs of row header, all ch0, 2 DIPs of ch1.
        Rect view = new Rect(52, 18, 312, 44);
        using var bitmap = new RenderTargetBitmap(new PixelSize(400, 100), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
            surface.Collect(context, view);
        Assert.That(painter.Operations.Count, Is.EqualTo(9));
        Assert.That(painter.Operations[0], Is.EqualTo(("column", -1, -1,
            new Rect(0, 0, 54, 20), new Rect(52, 18, 2, 2))));
        Assert.That(painter.Operations[2].Visible, Is.EqualTo(new Rect(362, 18, 2, 2)));
        Assert.That(painter.Operations[8], Is.EqualTo(("cell", 1, 1,
            new Rect(362, 48, 308, 28), new Rect(362, 48, 2, 14))));
        foreach (var operation in painter.Operations)
        {
            Assert.That(operation.Visible.Width, Is.GreaterThan(0));
            Assert.That(operation.Visible.Height, Is.GreaterThan(0));
            Assert.That(operation.Visible, Is.EqualTo(operation.Bounds.Intersect(view)));
        }

        // A pure two-axis jump almost to the end, without constructing any
        // intermediate row/presentation objects.
        painter.Operations.Clear();
        Rect corner = new(geometry.Extent.Width - 1, geometry.Extent.Height - 1, 1, 1);
        using (var context = bitmap.CreateDrawingContext())
            surface.Collect(context, corner);
        Assert.That(painter.Operations.Count, Is.EqualTo(1));
        Assert.That(painter.Operations[0].Row, Is.EqualTo(1023));
        Assert.That(painter.Operations[0].Channel, Is.EqualTo(31));
        Assert.That(painter.Operations[0].Visible, Is.EqualTo(corner));
        painter.Operations.Clear();
        using (var context = bitmap.CreateDrawingContext())
            surface.Collect(context, default);
        Assert.That(painter.Operations, Is.Empty);
        using (var context = bitmap.CreateDrawingContext())
            surface.Render(context); // detached: never paints full extent
        Assert.That(painter.Operations, Is.Empty);
    }
    [AvaloniaTest]
    public void NativeScrollHostRecollectsAfterOffsetChanges()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Scroll", 128, 8);
        var geometry = new PatternGridGeometry(PatternEditorContext.ForPattern(workspace.Document, pattern),
            20, _ => 30);
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var painter = new Painter();
        var surface = new PatternGridSurface(scroll, geometry, painter);
        scroll.Content = surface;
        var window = new Window { Width = 600, Height = 400, Content = scroll };
        window.Show();
        try
        {
            void Frame()
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            Frame();
            Assert.That(scroll.Extent, Is.EqualTo(geometry.Extent));
            Assert.That(painter.Operations.Exists(x => x.Kind == "cell" && x.Row == 0 && x.Channel == 0), Is.True);
            painter.Operations.Clear();
            scroll.Offset = new Vector(54 + 308 * 3, 20 + 28 * 70);
            Frame(); // without an explicit surface InvalidateVisual or Render
            Assert.That(painter.Operations.Exists(x => x.Kind == "cell" && x.Row == 70 && x.Channel == 3), Is.True);
            Assert.That(painter.Operations.Exists(x => x.Kind == "cell" && x.Row == 0), Is.False);
            Assert.That(painter.Operations.Exists(x => x.Kind == "row"), Is.False);
        }
        finally { window.Close(); }
    }

}
