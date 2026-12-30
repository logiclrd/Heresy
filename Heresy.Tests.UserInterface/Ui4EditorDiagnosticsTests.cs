using System;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;

using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;
using static Heresy.UserInterface.Diagnostics.Ui1Diagnostics;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class Ui4EditorDiagnosticsTests
{
    private static Entry[] Entries(Journal journal)
        => Enumerable.Range(0, (int)journal.Reserved).Select(i =>
        {
            Assert.That(journal.TryRead(i, out var entry), Is.True);
            return entry;
        }).ToArray();

    [AvaloniaTest]
    public void RealizationCountsHiddenAliasesGhostsAndReplacementIndependentlyOfLogicalProjection()
    {
        DocumentWorkspace workspace = new();
        var a = PatternDocumentEditor.CreateDataPattern(workspace, "A", 4, 2);
        var b = PatternDocumentEditor.CreateDataPattern(workspace, "B", 2, 1);
        a.Grid.GetOrCreateCell(0, 0).Effects.Add(new TonePortamentoPatternEffect(1));
        var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "ABA");
        sequence.Entries.Add(new SequenceEntry(a.Id, 1));
        sequence.Entries.Add(new SequenceEntry(b.Id));
        sequence.Entries.Add(new SequenceEntry(a.Id));

        using var observation = new EditorObservation();
        var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
        PatternEditorControl editor = new(new Window(), workspace, context, () => { }, _ => { });
        var grid = editor.PatternGridForTesting;
        var hidden = editor.RealizedOccurrenceCellForTesting(0, 0, 0);
        Assert.That(editor.PrefixVisibleForTesting(0), Is.False);
        editor.RefreshGrid();
        Assert.That(editor.PatternGridForTesting, Is.Not.SameAs(grid));
        Assert.That(editor.RealizedOccurrenceCellForTesting(0, 0, 0), Is.Not.SameAs(hidden));
        editor.EndHistorySession();
        editor.EndHistorySession(); // idempotent lifetime boundary

        var entries = Entries(observation.Journal);
        var projection = entries.Single(e => e.Kind == EventKind.EditorProjection);
        Assert.That(projection.Id, Is.EqualTo(context.DiagnosticId));
        Assert.That((projection.A, projection.B, projection.C, projection.D), Is.EqualTo((9L, 3L, 2L, 3L)));
        var controls = entries.Where(e => e.Kind == EventKind.EditorControls).ToArray();
        Assert.That(controls.Select(e => e.A), Is.EqualTo(new[] { 1L, 2L }));
        foreach (var c in controls)
            Assert.Multiple(() =>
            {
                Assert.That(c.Id, Is.EqualTo(editor.DiagnosticId));
                Assert.That((c.B, c.C, c.D, c.E), Is.EqualTo((9L, 2L, 10L, 1L)));
                Assert.That((c.F, c.G, c.H, c.I), Is.EqualTo((18L, 2L, 10L, 18L)));
            });
        var strips = entries.Where(e => e.Kind == EventKind.EditorStrips).ToArray();
        Assert.That(strips, Has.Length.EqualTo(2));
        foreach (var item in strips)
            Assert.That((item.B, item.C, item.D), Is.EqualTo((2L, 18L, 0L)));
        Assert.That(entries.Count(e => e.Kind == EventKind.EditorLife
            && e.A == (long)EditorLife.GridReplacement), Is.EqualTo(1));
        Assert.That(entries.Count(e => e.Kind == EventKind.EditorLife
            && e.A == (long)EditorLife.HistoryEnded), Is.EqualTo(1));
        var beginnings = entries.Where(e => e.Kind == EventKind.EditorPhaseBegin).ToArray();
        var endings = entries.Where(e => e.Kind == EventKind.EditorPhaseEnd).ToArray();
        Assert.That(endings.Select(e => e.Id), Is.EquivalentTo(beginnings.Select(e => e.Id)));
        foreach (var end in endings)
        {
            var begin = beginnings.Single(e => e.Id == end.Id);
            Assert.That((end.A, end.B, end.Thread), Is.EqualTo((begin.A, begin.B, begin.Thread)));
            Assert.That(end.D, Is.GreaterThanOrEqualTo(0));
        }
        // Construction must not populate full menus (the existing UI3
        // work sites count operation deltas within each new phase).
        Assert.That(entries.Where(e => e.Kind == EventKind.EditorPhaseWork)
            .All(e => e.D == 0 && e.E == 0), Is.True);
        Assert.That(observation.Journal.Dropped, Is.Zero);
    }

    [AvaloniaTest]
    public void HostDistinguishesSameInstanceFromNewEditorAndDeparture()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 3);
        using var observation = new EditorObservation();
        MainWindow owner = new(workspace);
        PatternEditorControl editor = new(owner, workspace, pattern, () => { }, _ => { });
        Assert.That(owner.TrySetEditorContent(editor), Is.True);
        Assert.That(owner.TrySetEditorContent(editor), Is.True);
        Assert.That(owner.TrySetEditorContent(new Border()), Is.True);
        owner.ShowPatternEditor(PatternEditorContext.ForPattern(workspace.Document, pattern),
            () => { }, "Back", "Test");
        Assert.That(owner.TrySetEditorContent(new Border()), Is.True);

        var entries = Entries(observation.Journal);
        var first = entries.Where(e => e.Kind == EventKind.EditorLife && e.Id == editor.DiagnosticId).ToArray();
        Assert.That(first.Count(e => e.A == (long)EditorLife.Reused), Is.EqualTo(1));
        Assert.That(first.Count(e => e.A == (long)EditorLife.Installed), Is.EqualTo(1));
        Assert.That(first.Count(e => e.A == (long)EditorLife.HostDetached), Is.EqualTo(1));
        Assert.That(entries.Count(e => e.Kind == EventKind.EditorControls), Is.EqualTo(2));
        var request = entries.Single(e => e.Kind == EventKind.EditorLife && e.A == (long)EditorLife.Request);
        var constructed = entries.Single(e => e.Kind == EventKind.EditorLife && e.Id == request.Id
            && e.A == (long)EditorLife.Constructed);
        Assert.That(constructed.B, Is.Not.EqualTo(editor.DiagnosticId));
        Assert.That(entries.Any(e => e.Kind == EventKind.EditorLife && e.Id == constructed.B
            && e.A == (long)EditorLife.Constructing && e.B == request.B), Is.True);
        Assert.That(observation.Journal.Dropped, Is.Zero);
    }

    [AvaloniaTest]
    public void DisabledObservationStillRealizesAndRetainsCellIdentityOnNavigation()
    {
        if (Environment.GetEnvironmentVariable("HERESY_UI1_CSV") is { Length: > 0 })
            Assert.Ignore("Explicit diagnostic run; default-disabled case requires no journal.");
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 2);
        PatternEditorControl editor = new(new Window(), workspace, pattern, () => { }, _ => { });
        Assert.That(editor.DiagnosticId, Is.Zero);
        var first = editor.CellBordersForTesting[(0, 0)];
        editor.SetCursorPositionForTesting(1, 1, PatternCellField.Source);
        editor.RefreshCursorVisuals();
        Assert.That(editor.CellBordersForTesting[(0, 0)], Is.SameAs(first));
        Assert.That(editor.CellBordersForTesting, Has.Count.EqualTo(16));
        Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1));
        editor.EndHistorySession();
    }
}
