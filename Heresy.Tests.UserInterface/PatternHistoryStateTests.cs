using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternHistoryStateTests
{
    private sealed class Comparer : IEqualityComparer<PatternHistoryState>
    {
        public bool Equals(PatternHistoryState? a, PatternHistoryState? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.SameContent(b));
        public int GetHashCode(PatternHistoryState state) => 0;
    }

    private sealed class Clock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(int seconds) => _now += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class Tick : IDisposable
    {
        public void Dispose() { }
    }

    [Test]
    public void RepeatedSequenceOccurrencesRestoreAllAuthoredCellsAndLayoutOnce()
    {
        DocumentWorkspace work = new();
        var a = PatternDocumentEditor.CreateDataPattern(work, "First", 6, 3);
        var b = PatternDocumentEditor.CreateDataPattern(work, "Second", 4, 2);
        var unrelated = PatternDocumentEditor.CreateDataPattern(work, "Outside", 2, 1);
        var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        sequence.Entries.Add(new SequenceEntry(a.Id, 2));
        sequence.Entries.Add(new SequenceEntry(b.Id));
        sequence.Entries.Add(new SequenceEntry(a.Id, 4));
        var context = PatternEditorContext.ForSequence(work.Document, sequence, 0);
        var grid = a.Grid;
        var cell = a.Grid.GetOrCreateCell(0, 2); // hidden by both occurrences
        cell.Note = new StartPatternNote((ObjectId)999U, 1.25, 1.5, true, (ObjectId)998U);
        cell.SourceId = (ObjectId)997U;
        cell.Volume = .375;
        cell.Effects.Add(new EmptyTrackerPatternEffect(123));
        cell.Effects.Add(new SetNoteVolumePatternEffect(.5));
        b.Grid.GetOrCreateCell(3, 1).Note = new PatternNoteOff();
        unrelated.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
        work.Document.MarkChanged(true);
        string before = SongDocumentJson.SerializeAuthoringSnapshot(work.Document);
        var initial = PatternHistoryState.Capture(work, context);
        Assert.That(initial.SameContent(PatternHistoryState.Capture(work, context)), Is.True);

        cell.Effects.Reverse();
        cell.Volume = .9;
        PatternDocumentEditor.UpdateLayout(work, a, 1, 1, 3, 12);
        PatternDocumentEditor.DeleteRow(work, b, 0, null);
        SongTreeEditor.RenameObject(work.Document, a.Id, "Renamed");
        context.Refresh();
        string after = SongDocumentJson.SerializeAuthoringSnapshot(work.Document);
        var changed = PatternHistoryState.Capture(work, context);
        Assert.That(initial.SameContent(changed), Is.False);
        uint revision = work.Document.DocumentRevision, audio = work.Document.AudioRevision;
        int notifications = 0;
        work.Document.Changed += (_, args) =>
        {
            ++notifications;
            Assert.That(args.AffectsAudio, Is.True);
            Assert.That(a.Grid.RowCount, Is.EqualTo(a.RowCount));
            Assert.That(b.Grid.ChannelCount, Is.EqualTo(b.ChannelCount));
        };
        Assert.That(initial.Restore(work, context), Is.True);
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1));
        Assert.That(notifications, Is.EqualTo(1));
        Assert.That(a.Grid, Is.SameAs(grid));
        Assert.That(a.Grid[0, 2], Is.Not.SameAs(cell));
        Assert.That(a.Grid[0, 2]!.Effects, Is.EqualTo(new PatternEffect[]
            { new EmptyTrackerPatternEffect(123), new SetNoteVolumePatternEffect(.5) }));
        Assert.That(a.NoteEventBounds.LastChannel, Is.EqualTo(2));
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(work.Document), Is.EqualTo(before));
        Assert.That(initial.Restore(work, context), Is.False);
        Assert.That(changed.Restore(work, context), Is.True);
        Assert.That(SongDocumentJson.SerializeAuthoringSnapshot(work.Document), Is.EqualTo(after));
        Assert.That(notifications, Is.EqualTo(2));
    }

    [Test]
    public void ReplayReportsOnlyChangedCellsAndRetainsUntouchedLiveCells()
    {
        DocumentWorkspace work = new();
        var a = PatternDocumentEditor.CreateDataPattern(work, "A", 8, 2);
        var b = PatternDocumentEditor.CreateDataPattern(work, "B", 8, 2);
        var seq = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        seq.Entries.Add(new SequenceEntry(a.Id));
        seq.Entries.Add(new SequenceEntry(b.Id));
        seq.Entries.Add(new SequenceEntry(a.Id));
        var context = PatternEditorContext.ForSequence(work.Document, seq, 0);
        PatternDocumentEditor.SetNote(work, a, 0, 1, new PatternNoteCut());
        var untouched = a.Grid[0, 1];
        var before = PatternHistoryState.Capture(work, context);
        PatternDocumentEditor.SetNote(work, a, 7, 0, new StartPatternNote());
        PatternDocumentEditor.SetNote(work, b, 0, 0, new StartPatternNote());
        var after = PatternHistoryState.Capture(work, context);
        Assert.That(before.Restore(work, context, out var undo), Is.True);
        Assert.That(undo.RequiresGridRebuild, Is.False);
        Assert.That(undo.Cells, Is.EquivalentTo(new[]
        {
            new PatternHistoryState.ChangedCell(a, 7, 0),
            new PatternHistoryState.ChangedCell(b, 0, 0),
        }));
        Assert.That(a.Grid[0, 1], Is.SameAs(untouched));
        Assert.That(after.Restore(work, context, out var redo), Is.True);
        Assert.That(redo.Cells, Is.EquivalentTo(undo.Cells));
        Assert.That(a.Grid[0, 1], Is.SameAs(untouched));
    }

    [Test]
    public void RenameOnlyReplayRestoresEveryTreeOccurrenceWithoutAudioRevision()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Original");
        var root = work.Document.GetSectionRoot(SongTreeSection.Patterns);
        var first = (SongTreeObject)root.Children.Single();
        var second = new SongTreeObject("Alternate", pattern.Id);
        root.Children.Add(second);
        work.Document.MarkChanged(false);
        var context = PatternEditorContext.ForPattern(work.Document, pattern);
        var before = PatternHistoryState.Capture(work, context);
        SongTreeEditor.RenameObject(work.Document, pattern.Id, "New");
        var after = PatternHistoryState.Capture(work, context);
        uint audio = work.Document.AudioRevision;
        Assert.That(before.Restore(work, context), Is.True);
        Assert.That(pattern.Name, Is.EqualTo("Original"));
        Assert.That(first.Name, Is.EqualTo("Original"));
        Assert.That(second.Name, Is.EqualTo("Alternate"));
        Assert.That(after.Restore(work, context), Is.True);
        Assert.That(first.Name, Is.EqualTo("New"));
        Assert.That(second.Name, Is.EqualTo("New"));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
    }

    [Test]
    public void MissingSecondTargetRefusesWithoutRestoringFirst()
    {
        DocumentWorkspace work = new();
        var a = PatternDocumentEditor.CreateDataPattern(work, "A", 4, 1);
        var b = PatternDocumentEditor.CreateDataPattern(work, "B", 4, 1);
        var seq = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        seq.Entries.Add(new SequenceEntry(a.Id));
        seq.Entries.Add(new SequenceEntry(b.Id));
        var context = PatternEditorContext.ForSequence(work.Document, seq, 0);
        var before = PatternHistoryState.Capture(work, context);
        PatternDocumentEditor.SetNote(work, a, 0, 0, new PatternNoteCut());
        work.Document.Remove(b.Id);
        uint revision = work.Document.DocumentRevision;
        Assert.Throws<InvalidOperationException>(() => before.Restore(work, context));
        Assert.That(a.Grid[0, 0]!.Note, Is.TypeOf<PatternNoteCut>());
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
    }

    [Test]
    public void InactivityAndForcedLayoutBoundaryReplayRealPatternStates()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 2);
        var context = PatternEditorContext.ForPattern(work.Document, pattern);
        Clock clock = new();
        using var history = new EditorHistorySession<PatternHistoryState>(
            () => PatternHistoryState.Capture(work, context),
            state => state.Restore(work, context), (_, _) => new Tick(),
            error => throw error, new Comparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (work.Document, work.Document.DocumentRevision)), clock);
        void Note(int row)
            => history.Edit(EditorEditBoundary.Inactivity, () =>
            {
                PatternDocumentEditor.SetNote(work, pattern, row, 0, new StartPatternNote());
                return true;
            });

        Note(0);
        clock.Advance(4);
        Note(1);
        clock.Advance(4);
        Note(2); // more than 5s from first edit, less than 5s from last
        Assert.That(history.HasPendingEdit, Is.True);
        clock.Advance(6);
        Note(3); // expired deadline, even if timer has not fired
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(pattern.Grid[3, 0], Is.Null);
        Assert.That(pattern.Grid[2, 0]!.Note, Is.TypeOf<StartPatternNote>());
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
        Assert.That(history.TryRedo(), Is.True);
        Assert.That(history.TryRedo(), Is.True);

        Note(4);
        Assert.That(history.Flush(), Is.True); // outside-grid boundary
        Note(5);
        history.Edit(EditorEditBoundary.Discrete, () =>
        {
            PatternDocumentEditor.UpdateLayout(work, pattern, 3, 1, 2, 8);
            return true;
        });
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(pattern.RowCount, Is.EqualTo(8));
        Assert.That(pattern.Grid[5, 0]!.Note, Is.TypeOf<StartPatternNote>());
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(pattern.Grid[5, 0], Is.Null);
        Assert.That(pattern.Grid[4, 0]!.Note, Is.TypeOf<StartPatternNote>());
        Assert.That(history.TryUndo(), Is.True);
        Assert.That(pattern.Grid[4, 0], Is.Null);
        Assert.That(pattern.Grid[3, 0]!.Note, Is.TypeOf<StartPatternNote>());
    }
}
