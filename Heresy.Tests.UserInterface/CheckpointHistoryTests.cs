using System;
using System.Collections.Generic;

using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class CheckpointHistoryTests
{
    [Test]
    public void InitialCheckpointAndBoundariesDoNotInvokeRestore()
    {
        CheckpointHistory<string> history = new("initial");
        Assert.That(history.Current, Is.EqualTo("initial"));
        Assert.That(history.CanUndo, Is.False);
        Assert.That(history.CanRedo, Is.False);
        Assert.That(history.TryUndo(_ => Assert.Fail("Unexpected restore")), Is.False);
        Assert.That(history.TryRedo(_ => Assert.Fail("Unexpected restore")), Is.False);
        Assert.That(history.Record("initial"), Is.False);
        Assert.That(history.CanUndo, Is.False);
    }

    [Test]
    public void MultipleStepsReplayInOrderWithoutRecordingNewCheckpoints()
    {
        CheckpointHistory<int> history = new(0);
        history.Record(1);
        history.Record(2);
        history.Record(3);
        List<int> restored = [];
        Assert.That(history.TryUndo(restored.Add), Is.True);
        Assert.That(history.TryUndo(restored.Add), Is.True);
        Assert.That(history.TryUndo(restored.Add), Is.True);
        Assert.That(history.TryUndo(restored.Add), Is.False);
        Assert.That(history.Current, Is.Zero);
        Assert.That(history.TryRedo(restored.Add), Is.True);
        Assert.That(history.TryRedo(restored.Add), Is.True);
        Assert.That(history.TryRedo(restored.Add), Is.True);
        Assert.That(history.TryRedo(restored.Add), Is.False);
        Assert.That(restored, Is.EqualTo(new[] { 2, 1, 0, 1, 2, 3 }));
        Assert.That(history.Current, Is.EqualTo(3));
    }

    [Test]
    public void NoOpAfterUndoPreservesRedoButChangedStateBranches()
    {
        CheckpointHistory<string> history = new("A");
        history.Record("B");
        history.Record("C");
        history.TryUndo(_ => { });
        Assert.That(history.Record("B"), Is.False);
        Assert.That(history.CanRedo, Is.True);
        Assert.That(history.TryRedo(state => Assert.That(state, Is.EqualTo("C"))), Is.True);
        history.TryUndo(_ => { });
        Assert.That(history.Record("D"), Is.True);
        Assert.That(history.CanRedo, Is.False);
        history.TryUndo(state => Assert.That(state, Is.EqualTo("B")));
        history.TryUndo(state => Assert.That(state, Is.EqualTo("A")));
        history.TryRedo(state => Assert.That(state, Is.EqualTo("B")));
        history.TryRedo(state => Assert.That(state, Is.EqualTo("D")));
        Assert.That(history.CanRedo, Is.False);
    }

    [Test]
    public void EqualityCanExcludeLocationMetadataWithoutLosingCheckpointLocation()
    {
        CheckpointHistory<EditorState> history = new(
            new EditorState("initial", 3), new ContentComparer());
        Assert.That(history.Record(new EditorState("initial", 9)), Is.False);
        Assert.That(history.CanUndo, Is.False);
        history.Record(new EditorState("edited", 12));
        history.TryUndo(state => Assert.That(state, Is.EqualTo(new EditorState("initial", 3))));
        history.TryRedo(state => Assert.That(state, Is.EqualTo(new EditorState("edited", 12))));
    }

    [Test]
    public void FailedUndoAndRedoDoNotMoveCursorOrDiscardFuture()
    {
        CheckpointHistory<int> history = new(1);
        history.Record(2);
        history.Record(3);
        Assert.That(() => history.TryUndo(_ => throw new InvalidOperationException("restore")),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(history.Current, Is.EqualTo(3));
        Assert.That(history.CanUndo, Is.True);
        Assert.That(history.CanRedo, Is.False);
        history.TryUndo(_ => { });
        Assert.That(() => history.TryRedo(_ => throw new InvalidOperationException("restore")),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(history.Current, Is.EqualTo(2));
        Assert.That(history.CanUndo, Is.True);
        Assert.That(history.CanRedo, Is.True);
        Assert.That(history.TryRedo(_ => { }), Is.True);
        Assert.That(history.Current, Is.EqualTo(3));
    }

    [Test]
    public void ReplayRejectsRecursiveMutationAndRecoversAfterFailure()
    {
        CheckpointHistory<int> history = new(0);
        history.Record(1);
        foreach (Action mutation in new Action[]
        {
            () => history.Record(2),
            () => history.Reset(2),
            () => history.TryUndo(_ => { }),
            () => history.TryRedo(_ => { }),
        })
        {
            Assert.That(() => history.TryUndo(_ => mutation()),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(history.Current, Is.EqualTo(1));
            Assert.That(history.CanUndo, Is.True);
            Assert.That(history.CanRedo, Is.False);
        }
        Assert.That(history.TryUndo(_ => { }), Is.True);
        Assert.That(history.Current, Is.Zero);
    }

    [Test]
    public void ResetAndBranchingAreIndependentBetweenHistoryInstances()
    {
        CheckpointHistory<int> song = new(0);
        CheckpointHistory<int> editor = new(10);
        CheckpointHistory<int> dialog = new(100);
        song.Record(1);
        editor.Record(11);
        dialog.Record(101);
        song.TryUndo(_ => { });
        editor.TryUndo(_ => { });
        dialog.TryUndo(_ => { });
        dialog.Record(102);
        Assert.That(song.CanRedo, Is.True);
        Assert.That(editor.CanRedo, Is.True);
        Assert.That(dialog.CanRedo, Is.False);
        editor.Reset(20);
        Assert.That(editor.Current, Is.EqualTo(20));
        Assert.That(editor.CanUndo, Is.False);
        Assert.That(editor.CanRedo, Is.False);
        Assert.That(song.CanRedo, Is.True);
        Assert.That(dialog.Current, Is.EqualTo(102));
        song.Reset(50);
        Assert.That(song.Current, Is.EqualTo(50));
        Assert.That(song.CanUndo, Is.False);
        Assert.That(song.CanRedo, Is.False);
    }

    private sealed record EditorState(string Content, int Location);

    private sealed class ContentComparer : IEqualityComparer<EditorState>
    {
        public bool Equals(EditorState? left, EditorState? right)
            => left?.Content == right?.Content;

        public int GetHashCode(EditorState state) => state.Content.GetHashCode();
    }
}
