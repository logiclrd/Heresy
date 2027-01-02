using System;
using Avalonia;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGridGeometryTests
{
    private static PatternGridGeometry Standalone(int rows, int channels)
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", rows, channels);
        return new(PatternEditorContext.ForPattern(workspace.Document, pattern), 20,
            _ => throw new InvalidOperationException("Standalone grid has no segment banners."));
    }

    [TestCase(128, 8)]
    [TestCase(400, 8)]
    [TestCase(1024, 16)]
    [TestCase(4096, 32)]
    public void ConstantViewportProducesSameRowAndChannelIntervals(int rows, int channels)
    {
        var geometry = Standalone(rows, channels);
        Assert.That(geometry.Extent, Is.EqualTo(new Size(54 + channels * 308, 20 + rows * 28)));
        Assert.That(geometry.BandCount, Is.EqualTo(2));
        // View begins halfway through row 3 and channel 1.
        Rect viewport = new(54 + 308 + 154, 20 + 3 * 28 + 14, 308 * 2, 28 * 4);
        var bands = geometry.VisibleBands(viewport);
        Assert.That(bands, Is.EqualTo(new PatternGridGeometry.Interval(1, 2)));
        Assert.That(geometry.VisibleRows(geometry.GetBand(bands.Start), viewport),
            Is.EqualTo(new PatternGridGeometry.Interval(3, 8)));
        Assert.That(geometry.VisibleChannels(viewport),
            Is.EqualTo(new PatternGridGeometry.Interval(1, 4)));
        Assert.That(geometry.RowHeadersVisible(viewport), Is.False);

        Rect corner = new(geometry.Extent.Width - 1, geometry.Extent.Height - 1, 100, 100);
        Assert.That(geometry.VisibleRows(geometry.GetBand(1), corner),
            Is.EqualTo(new PatternGridGeometry.Interval(rows - 1, rows)));
        Assert.That(geometry.VisibleChannels(corner),
            Is.EqualTo(new PatternGridGeometry.Interval(channels - 1, channels)));
        Assert.That(geometry.TryHitCell(corner.Position, out int r, out int c), Is.True);
        Assert.That((r, c), Is.EqualTo((rows - 1, channels - 1)));
    }

    [Test]
    public void HalfOpenIntervalsRejectFurnitureAndDoNotIncludeTouchingEdges()
    {
        var geometry = Standalone(4, 3);
        var data = geometry.GetBand(1);
        Assert.That(geometry.VisibleBands(new Rect(0, 0, 54, 20)),
            Is.EqualTo(new PatternGridGeometry.Interval(0, 1)));
        Assert.That(geometry.VisibleChannels(new Rect(0, 0, 54, 20)).Count, Is.Zero);
        Assert.That(geometry.RowHeadersVisible(new Rect(0, 0, 54, 20)), Is.True);
        Rect exactCell = new(54, 20, 308, 28);
        Assert.That(geometry.VisibleRows(data, exactCell), Is.EqualTo(new PatternGridGeometry.Interval(0, 1)));
        Assert.That(geometry.VisibleChannels(exactCell), Is.EqualTo(new PatternGridGeometry.Interval(0, 1)));
        Assert.That(geometry.TryHitCell(new Point(54, 20), out int r, out int c), Is.True);
        Assert.That((r, c), Is.EqualTo((0, 0)));
        Assert.That(geometry.TryHitCell(new Point(362, 48), out r, out c), Is.True);
        Assert.That((r, c), Is.EqualTo((1, 1)));
        Assert.That(geometry.TryHitCell(new Point(53.99, 20), out _, out _), Is.False);
        Assert.That(geometry.TryHitCell(new Point(54, 19.99), out _, out _), Is.False);
        Assert.That(geometry.TryHitCell(new Point(geometry.Extent.Width, 20), out _, out _), Is.False);
        Assert.That(geometry.TryHitCell(new Point(54, geometry.Extent.Height), out _, out _), Is.False);
        foreach (Rect empty in new[] { default(Rect), new Rect(10, 10, 0, 20),
            new Rect(-20, -20, 20, 20), new Rect(0, 132, 20, 20) })
        {
            Assert.That(geometry.VisibleBands(empty).Count, Is.Zero);
            Assert.That(geometry.VisibleChannels(empty).Count, Is.Zero);
            Assert.That(geometry.RowHeadersVisible(empty), Is.False);
        }
    }

    [Test]
    public void PrefixRevealAndScriptFurnitureChangeExtentAndOccurrenceBounds()
    {
        DocumentWorkspace workspace = new();
        var a = PatternDocumentEditor.CreateDataPattern(workspace, "A", 4, 2);
        var b = PatternDocumentEditor.CreateDataPattern(workspace, "B", 2, 1);
        ObjectId scriptId = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new ScriptPatternDefinition(scriptId, "Script"));
        var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
        sequence.Entries.Add(new SequenceEntry(a.Id, 2));
        sequence.Entries.Add(new SequenceEntry(scriptId));
        sequence.Entries.Add(new SequenceEntry(b.Id));
        sequence.Entries.Add(new SequenceEntry(a.Id, 2));
        var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
        PatternGridGeometry GetGeometry() => new(context, 20,
            s => s.PatternId == scriptId ? 112 : s.PatternId == b.Id ? 42 : 30);
        var hidden = GetGeometry();
        // 20 column header, 30 and two A rows, 112 script, 42 + two B,
        // 30 + two A; no hidden prefixes/separators.
        Assert.That(hidden.Extent, Is.EqualTo(new Size(670, 402)));
        Assert.That(hidden.TryGetCellBounds(0, 1, out Rect original), Is.True);
        Assert.That(original, Is.EqualTo(new Rect(362, 50, 308, 28)));
        Assert.That(hidden.TryHitCell(new Point(362, 106), out _, out _), Is.False);

        Assert.That(context.RevealPrefix(a.Id, 0, sequence.Id, 0), Is.True);
        var revealed = GetGeometry();
        Assert.That(revealed.Extent, Is.EqualTo(new Size(670, 460)));
        Assert.That(revealed.TryGetCellBounds(2, 1, out Rect entryPoint), Is.True);
        Assert.That(entryPoint, Is.EqualTo(new Rect(362, 108, 308, 28)));
        Assert.That(revealed.TryHitCell(new Point(362, 107), out _, out _), Is.False);
        Assert.That(revealed.TryHitCell(entryPoint.Center, out int r, out int c), Is.True);
        Assert.That((r, c), Is.EqualTo((2, 1)));
        Assert.That(context.GetRow(r).PatternRow, Is.EqualTo(2));
        Assert.That(context.GetRow(r).SequenceEntryIndex, Is.Zero);
        Assert.That(revealed.TryGetCellBounds(7, 1, out Rect last), Is.True);
        Assert.That(last.Bottom, Is.EqualTo(460));
        Assert.That(context.GetRow(7).SequenceEntryIndex, Is.EqualTo(3));
    }
}
