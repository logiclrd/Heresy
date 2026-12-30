using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGridSegmentHeaderTests
{
    [AvaloniaTest]
    public void WrappedExtentAndDrawingShareTheOriginalShapingAcrossEviction()
    {
        DocumentWorkspace workspace = new();
        string name = string.Concat(System.Linq.Enumerable.Repeat("Long pattern name ", 12));
        var a = PatternDocumentEditor.CreateDataPattern(workspace, name, 2, 1);
        var b = PatternDocumentEditor.CreateDataPattern(workspace, "Short", 2, 1);
        ObjectId scriptId = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new ScriptPatternDefinition(scriptId, "Script"));
        var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
        sequence.Entries.Add(new SequenceEntry(a.Id));
        sequence.Entries.Add(new SequenceEntry(b.Id));
        sequence.Entries.Add(new SequenceEntry(scriptId));
        var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);

        var reference = new TextBlock { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var style = new PatternGridTextCache.Style(
            new Typeface(reference.FontFamily, reference.FontStyle, reference.FontWeight, reference.FontStretch),
            reference.FontSize, reference.Foreground ?? Brushes.Black, reference.FlowDirection,
            reference.TextAlignment, reference.LineHeight, reference.LetterSpacing);
        using var cache = new PatternGridTextCache(1, 64);
        using var headers = new PatternGridSegmentHeaders(context, 20, cache, style, 1,
            segment => segment.PatternId == scriptId);
        Assert.That(headers.DistinctMeasuredLayouts, Is.EqualTo(2));
        Assert.That(cache.LayoutCreations, Is.EqualTo(2));
        Assert.That(headers.Geometry.GetBand(1).Height, Is.GreaterThan(headers.Geometry.GetBand(3).Height));
        Assert.That(headers.Geometry.GetBand(5).Height, Is.EqualTo(112));

        // Independently measure the legacy Border/TextBlock arrangement.
        foreach (int segment in new[] { 0, 1 })
        {
            var block = new TextBlock
            {
                Text = PatternGridSegmentHeaders.Format(context.Segments[segment]),
                FontFamily = reference.FontFamily,
                FontSize = reference.FontSize,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            var border = new Border
            {
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Padding = new Thickness(6, 4),
                Child = block,
            };
            border.Measure(new Size(362, double.PositiveInfinity));
            Assert.That(headers.Geometry.GetBand(1 + segment * 2).Height,
                Is.EqualTo(border.DesiredSize.Height).Within(1));
        }

        cache.Clear();
        var first = headers.Geometry.GetBand(1);
        var second = headers.Geometry.GetBand(3);
        var script = headers.Geometry.GetBand(5);
        Rect Bounds(PatternGridGeometry.Band band) => new(0, band.Top, 362, band.Height);
        using var bitmap = new RenderTargetBitmap(new PixelSize(362, 400), new Vector(96, 96));
        using var drawing = bitmap.CreateDrawingContext();
        Assert.That(headers.Draw(drawing, 1, Bounds(second), Bounds(second)), Is.True);
        Assert.That(headers.Draw(drawing, 0, Bounds(first), Bounds(first)), Is.True);
        Assert.That(headers.Draw(drawing, 2, Bounds(script), Bounds(script)), Is.False);
        Assert.That(cache.LayoutCreations, Is.EqualTo(2), "Drawing must not reflow the measured headers.");
    }
}
