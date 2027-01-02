using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

/// <summary>
/// Headless end-to-end profile of native row Insert/Delete (not a microbench
/// of the underlying array shift). Timing is diagnostic, never asserted as
/// a wall-clock threshold on variable GitHub-hosted CI machines.
/// Structural assertions enforce the optimization deterministically.
/// </summary>
[TestFixture]
public sealed class PatternRowMutationPerformanceTests
{
    [AvaloniaTest]
    public void SingleChannelShiftRepaintsOnlyItsSuffixWithoutReplacingAnyControl()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Large", rowCount: 96, channelCount: 8);
        for (int row = 0; row < pattern.RowCount; row++)
            for (int channel = 0; channel < pattern.ChannelCount; channel++)
            {
                PatternCell cell = pattern.Grid.GetOrCreateCell(row, channel);
                cell.Note = new PatternNoteOff();
                cell.Volume = 0.25;
                if (row % 3 == 0)
                    cell.Effects.Add(new TrackerPitchSlideDownPatternEffect(0x11));
            }
        PatternEditorControl editor = Editor(workspace, pattern);

        var focus = editor.CellBounds(80, 3);
        var neighbor = editor.CellBounds(79, 3);
        var sibling = editor.CellBounds(80, 4);
        var grid = editor.Surface();
        PatternCell old80 = pattern.Grid[80, 3]!;
        PatternCell old81 = pattern.Grid[81, 3]!;
        PatternCell untouched = pattern.Grid[80, 4]!;
        uint revision = workspace.Document.AudioRevision;
        editor.SetCursorPositionForTesting(80, 3, PatternCellField.Volume);
        bool result = editor.ApplyRowMutation(PatternRowMutationKind.Insert, allChannels: false);
        Assert.That(result, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(pattern.Grid[80, 3], Is.Null);
            Assert.That(pattern.Grid[81, 3], Is.SameAs(old80));
            Assert.That(pattern.Grid[82, 3], Is.SameAs(old81));
            Assert.That(pattern.Grid[80, 4], Is.SameAs(untouched));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(80));
            Assert.That(editor.CursorForTesting.Channel, Is.EqualTo(3));
            Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Volume));
            Assert.That(editor.Surface(), Is.SameAs(grid),
                "the row shift must not rebuild the Avalonia grid");
            Assert.That(editor.CellBounds(80, 3), Is.EqualTo(focus));
            Assert.That(editor.CellBounds(79, 3), Is.EqualTo(neighbor));
            Assert.That(editor.CellBounds(80, 4), Is.EqualTo(sibling));
        });
        PatternRowMutationTiming timing = editor.LastRowMutationTimingForTesting!;
        Assert.Multiple(() =>
        {
            Assert.That(timing.LogicalCellsInvalidated, Is.EqualTo(16));
            Assert.That(timing.RetainedCellDescriptors, Is.Zero);
            Assert.That(timing.Total, Is.GreaterThanOrEqualTo(timing.DocumentMutation));
        });

        // Delete restores the original sequence without changing cell IDs,
        // effect stack contents, allocations or unrelated channels.
        result = editor.ApplyRowMutation(PatternRowMutationKind.Delete, allChannels: false);
        Assert.That(result, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(pattern.Grid[80, 3], Is.SameAs(old80));
            Assert.That(pattern.Grid[81, 3], Is.SameAs(old81));
            Assert.That(pattern.Grid[80, 4], Is.SameAs(untouched));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 2));
            Assert.That(editor.Surface(), Is.SameAs(grid));
            Assert.That(editor.CellBounds(80, 3), Is.EqualTo(focus));
        });
    }

    [AvaloniaTest]
    public void VisibleRowShiftRetiresOnlyAffectedDescriptorsAndKeepsCurrentDrawingSurface()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Visible", 128, 2);
        pattern.Grid.GetOrCreateCell(2,0).Note = new PatternNoteCut();
        pattern.Grid.GetOrCreateCell(2,1).Note = new PatternNoteOff();
        var editor = Editor(workspace, pattern);
        var surface = editor.Surface();
        var painter = editor.DrawingPainterForTesting!;
        var viewport = new Avalonia.Rect(0, editor.RowBounds(1).Top, 670, 3 * 28);
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(670,140), new Avalonia.Vector(96,96));
        using var drawing = bitmap.CreateDrawingContext();
        surface.Collect(drawing, viewport);
        Assert.That(painter.RetainedCells, Is.EqualTo(6));
        long creations = painter.CellCreations;
        editor.SetCursorPositionForTesting(2,0,PatternCellField.Note);
        Assert.That(editor.ApplyRowMutation(PatternRowMutationKind.Insert, false), Is.True);
        Assert.That(editor.Surface(), Is.SameAs(surface));
        Assert.That(painter.RetainedCells, Is.EqualTo(4));
        Assert.That(painter.CellCreations, Is.EqualTo(creations));
        surface.Collect(drawing, viewport);
        Assert.That(painter.CellCreations, Is.EqualTo(creations + 2));
        Assert.That(editor.ObserveCell(2,0).Labels.Note.Note, Is.Not.EqualTo("CUT"));
        Assert.That(editor.ObserveCell(3,0).Labels.Note.Note, Is.EqualTo("CUT"));
        Assert.That(editor.ObserveCell(2,1).Labels.Note.Note, Is.EqualTo("OFF"));
    }

    [AvaloniaTest]
    public void ShiftInReusedSequencePatternUpdatesEveryOccurrenceButNotSibling()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition reused = PatternDocumentEditor.CreateDataPattern(
            workspace, "Repeated", rowCount: 8, channelCount: 3);
        DataPatternDefinition sibling = PatternDocumentEditor.CreateDataPattern(
            workspace, "Unrelated", rowCount: 5, channelCount: 2);
        PatternCell moved = reused.Grid.GetOrCreateCell(5, 1);
        moved.Note = new PatternNoteCut();
        moved.Effects.Add(new TrackerPitchSlideDownPatternEffect(0x38));
        PatternCell siblingCell = sibling.Grid.GetOrCreateCell(1, 0);
        siblingCell.Note = new PatternNoteOff();
        DataSequenceDefinition sequence = new(
            workspace.Document.AllocateObjectId(), "Order");
        sequence.Entries.Add(new SequenceEntry(reused.Id));
        sequence.Entries.Add(new SequenceEntry(sibling.Id));
        sequence.Entries.Add(new SequenceEntry(reused.Id));
        workspace.Document.Add(sequence);
        PatternEditorContext context = PatternEditorContext.ForSequence(
            workspace.Document, sequence, 0);
        PatternEditorControl editor = new(new Window(), workspace, context,
            () => { }, _ => { });
        var grid = editor.Surface();

        var first = editor.CellBounds(6, 1);
        var second = editor.CellBounds(19, 1); // 8 + 5 + 6
        var other = editor.CellBounds(9, 0);
        uint audioRevision = workspace.Document.AudioRevision;
        editor.SetCursorPositionForTesting(4, 1, PatternCellField.EffectCommand);
        Assert.That(editor.ApplyRowMutation(PatternRowMutationKind.Insert, allChannels: true), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reused.Grid[6, 1], Is.SameAs(moved));
            Assert.That(sibling.Grid[1, 0], Is.SameAs(siblingCell));
            Assert.That(editor.CellBounds(6, 1), Is.EqualTo(first));
            Assert.That(editor.CellBounds(19, 1), Is.EqualTo(second));
            Assert.That(editor.CellBounds(9, 0), Is.EqualTo(other));
            Assert.That(editor.Surface(), Is.SameAs(grid));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audioRevision + 1));
            Assert.That(editor.LastRowMutationTimingForTesting!.LogicalCellsInvalidated, Is.EqualTo(2 * 4 * 3));
        });
    }

    [AvaloniaTest]
    public void ReleaseScaleProfileMeasuresFullRebuildAgainstBoundedInsertAndDelete()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Profile 128x8", rowCount: 128, channelCount: 8);
        for (int row = 0; row < 128; row++)
            for (int channel = 0; channel < 8; channel++)
            {
                PatternCell cell = pattern.Grid.GetOrCreateCell(row, channel);
                cell.Note = new PatternNoteOff();
                if (row % 4 == 0)
                    cell.Effects.Add(new TrackerPitchSlideDownPatternEffect(0x25));
            }
        PatternEditorControl editor = Editor(workspace, pattern);
        editor.SetCursorPositionForTesting(104, 2, PatternCellField.Note);
        var original = editor.Surface();
        List<double> oldTimes = [], newTimes = [];

        // The legacy benchmark is the exact former handler:
        // PatternDocumentEditor.Insert/DeleteRow followed by RefreshGrid.
        for (int index = 0; index < 2; index++)
        {
            long start = Stopwatch.GetTimestamp();
            if (index % 2 == 0)
                PatternDocumentEditor.InsertRow(workspace, pattern, 104, 2);
            else
                PatternDocumentEditor.DeleteRow(workspace, pattern, 104, 2);
            editor.RefreshGrid();
            oldTimes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        var retained = editor.Surface();
        for (int index = 0; index < 3; index++)
        {
            bool result = editor.ApplyRowMutation(index % 2 == 0 ? PatternRowMutationKind.Insert
                    : PatternRowMutationKind.Delete,
                allChannels: false);
            Assert.That(result, Is.True);
            PatternRowMutationTiming t = editor.LastRowMutationTimingForTesting!;
            newTimes.Add(t.Total.TotalMilliseconds);
            Assert.Multiple(() =>
            {
                Assert.That(t.LogicalCellsInvalidated, Is.EqualTo(24));
                Assert.That(t.RetainedCellDescriptors, Is.Zero);
                Assert.That(editor.Surface(), Is.SameAs(retained),
                    "the optimized path must not construct a new grid");
                Assert.That(t.CellRefresh, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
                Assert.That(t.Decorations, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
                Assert.That(t.CursorAndFocus, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
            });
        }
        Assert.That(original, Is.Not.SameAs(retained),
            "the legacy full refresh benchmark must really exercise a new grid");

        double oldMean = oldTimes.Average(), newMean = newTimes.Average();
        TestContext.Out.WriteLine(
            $"Pattern row mutation 128x8, channel 3, row 104: " +
            $"legacy full rebuild {oldMean:F3} ms mean ({string.Join(", ", oldTimes.Select(x => x.ToString("F3")))}); " +
            $"localized {newMean:F3} ms mean ({string.Join(", ", newTimes.Select(x => x.ToString("F3")))}); " +
            $"observed speedup {oldMean / Math.Max(newMean, 0.000001):F2}x; " +
            "24/1024 logical cells invalidated and surface retained.");
        // Timing is observational to avoid CI load-based false failures.
        Assert.That(oldMean, Is.GreaterThan(0));
        Assert.That(newMean, Is.GreaterThan(0));
    }

    private static PatternEditorControl Editor(
        DocumentWorkspace workspace, DataPatternDefinition pattern)
        => new(new Window(), workspace, pattern, () => { }, _ => { });

}
