using System;
using System.Collections.Generic;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptEditorHistoryStateTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void RollingTypingAndExplicitSourceSaveHaveIndependentHistory(bool sequence)
    {
        using Fixture f = new(sequence);
        uint initial = f.Workspace.Document.DocumentRevision;
        uint audio = f.Workspace.Document.AudioRevision;
        var originalSelection = new ScriptEditorHistoryState.TextSelection(1, 0, 1);
        f.Selection = originalSelection;
        f.Type("AB", new(2, 2, 0));
        f.Clock.Advance(4);
        Action obsoleteTick = f.Ticks[^1];
        f.Type("ABC", new(3, 3, 0));
        f.Clock.Advance(1);
        obsoleteTick(); // cancelled first deadline cannot close the batch
        Assert.That(f.Session.HasPendingEdit, Is.True);
        f.Clock.Advance(4);
        f.Ticks[^1]();
        Assert.That(f.Session.HasPendingEdit, Is.False);
        Assert.That(f.Applied, Is.EqualTo("A"));
        Assert.That(f.Workspace.Document.DocumentRevision, Is.EqualTo(initial));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(audio));

        f.Type("ABCD", new(4, 1, 3));
        Assert.That(f.SaveSource(), Is.True);
        Assert.That(f.Applied, Is.EqualTo("ABCD"));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(audio + 1));

        Assert.That(f.Session.TryUndo(), Is.True); // undo source Save only
        Assert.That(f.Buffer, Is.EqualTo("ABCD"));
        Assert.That(f.Applied, Is.EqualTo("A"));
        Assert.That(f.Selection, Is.EqualTo(new ScriptEditorHistoryState.TextSelection(4, 1, 3)));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(audio + 2));
        Assert.That(f.Session.TryUndo(), Is.True); // second typing batch
        Assert.That(f.Buffer, Is.EqualTo("ABC"));
        Assert.That(f.Session.TryUndo(), Is.True); // first typing batch
        Assert.That(f.Buffer, Is.EqualTo("A"));
        Assert.That(f.Selection, Is.EqualTo(originalSelection));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(audio + 2));

        Assert.That(f.SaveSource(), Is.False); // clean no-op preserves Redo
        Assert.That(f.Session.CanRedo, Is.True);
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Applied, Is.EqualTo("A"));
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Applied, Is.EqualTo("ABCD"));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(audio + 3));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ImmediateUndoAndDelayedTimerRespectExplicitBoundaries(bool sequence)
    {
        using Fixture f = new(sequence);
        f.Type("AB", new(2, 2, 0));
        f.Clock.Advance(5); // dispatcher tick is delayed
        f.Type("ABC", new(3, 3, 0));
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Buffer, Is.EqualTo("AB"));
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Buffer, Is.EqualTo("A"));
        Assert.That(f.Session.TryRedo(), Is.True);
        f.Type("branch", new(6, 6, 0));
        f.Session.Flush();
        Assert.That(f.Session.CanRedo, Is.False);
        Assert.That(f.Applied, Is.EqualTo("A"));
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Buffer, Is.EqualTo("AB"));
    }

    [Test]
    public void PatternLayoutRestoresInPlaceWithoutApplyingDirtyBuffer()
    {
        using Fixture f = new(sequence: false);
        var pattern = (ScriptPatternDefinition)f.Target;
        var initial = f.Capture();
        f.Type("draft", new(5, 5, 0));
        f.Session.Edit(EditorEditBoundary.Discrete, () =>
        {
            ScriptDocumentEditor.UpdatePatternLayout(f.Workspace, pattern, 32, 4, 2, 8);
            return true;
        });
        uint revision = f.Workspace.Document.AudioRevision;
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Capture().Layout, Is.EqualTo(initial.Layout));
        Assert.That(f.Buffer, Is.EqualTo("draft"));
        Assert.That(pattern.Source, Is.EqualTo("A"));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Capture().Layout, Is.EqualTo(new ScriptEditorHistoryState.PatternLayout(32, 4, 2, 8)));
        Assert.That(f.Workspace.Document.AudioRevision, Is.EqualTo(revision + 2));
        Assert.That(f.Workspace.Document.Objects[pattern.Id], Is.SameAs(pattern));
    }

    [Test]
    public void SequenceRootAndSourceRestoreExactValuesWithOnePublication()
    {
        using Fixture f = new(sequence: true);
        var sequence = (ScriptSequenceDefinition)f.Target;
        SongDocument document = f.Workspace.Document;
        var other = new DataSequenceDefinition(document.AllocateObjectId(), "Other");
        document.Add(other);
        document.RootSequenceId = other.Id;
        var before = f.Capture();
        ScriptDocumentEditor.SetRootSequence(f.Workspace, sequence);
        ScriptDocumentEditor.UpdateSource(f.Workspace, sequence, "new");
        uint revision = document.AudioRevision;
        Assert.That(before.RestoreAuthored(f.Workspace, sequence), Is.True);
        Assert.That(document.RootSequenceId, Is.EqualTo(other.Id));
        Assert.That(sequence.Source, Is.EqualTo("A"));
        Assert.That(document.AudioRevision, Is.EqualTo(revision + 1));
        Assert.That(before.RestoreAuthored(f.Workspace, sequence), Is.False);
        Assert.That(document.AudioRevision, Is.EqualTo(revision + 1));
    }

    [Test]
    public void SelectionOnlyIsEquivalentAndForeignOrStaleReplayIsRefused()
    {
        using Fixture f = new(sequence: false);
        var initial = f.Capture();
        f.Selection = new(1, 0, 1);
        Assert.That(initial.SameContent(f.Capture()), Is.True);
        Assert.That(f.Session.CanUndo, Is.False);
        Assert.That(() => initial.RestoreAuthored(new DocumentWorkspace(), f.Target),
            Throws.TypeOf<InvalidOperationException>());
        f.Type("AB", new(2, 2, 0));
        f.Workspace.Document.MarkChanged(affectsAudio: false);
        Assert.That(() => f.Session.TryUndo(), Throws.TypeOf<InvalidOperationException>());
        Assert.That(f.Buffer, Is.EqualTo("AB"));
        Assert.That(f.Applied, Is.EqualTo("A"));
        Assert.That(f.Session.HasPendingEdit, Is.True);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(int seconds) => _timestamp += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class Tick : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        public DocumentWorkspace Workspace { get; } = new();
        public SongObject Target { get; }
        public ManualClock Clock { get; } = new();
        public List<Action> Ticks { get; } = [];
        public string Buffer = "A";
        public ScriptEditorHistoryState.TextSelection Selection;
        public EditorHistorySession<ScriptEditorHistoryState> Session { get; }

        public string Applied => Target switch
        {
            ScriptPatternDefinition pattern => pattern.Source,
            ScriptSequenceDefinition sequence => sequence.Source,
            _ => throw new InvalidOperationException(),
        };

        public Fixture(bool sequence)
        {
            SongDocument document = Workspace.Document;
            Target = sequence
                ? new ScriptSequenceDefinition(document.AllocateObjectId(), "Script") { Source = "A" }
                : new ScriptPatternDefinition(document.AllocateObjectId(), "Script") { Source = "A" };
            document.Add(Target);
            Session = new(Capture, state =>
            {
                state.RestoreAuthored(Workspace, Target);
                Buffer = state.Buffer;
                Selection = state.Selection;
            }, (_, callback) =>
            {
                Ticks.Add(callback);
                return new Tick();
            }, error => Assert.Fail(error.Message), ScriptEditorHistoryState.Comparer,
                new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                    () => (Workspace.Document, Workspace.Document.DocumentRevision)), Clock);
        }

        public ScriptEditorHistoryState Capture()
            => ScriptEditorHistoryState.Capture(Workspace, Target, Buffer, Selection);

        public void Type(string text, ScriptEditorHistoryState.TextSelection selection)
            => Session.Edit(EditorEditBoundary.Inactivity, () =>
            {
                if (Buffer == text) return false;
                Buffer = text;
                Selection = selection;
                return true;
            });

        public bool SaveSource() => Session.Edit(EditorEditBoundary.Discrete, () =>
        {
            if (Buffer == Applied) return false;
            if (Target is ScriptPatternDefinition pattern)
                ScriptDocumentEditor.UpdateSource(Workspace, pattern, Buffer);
            else
                ScriptDocumentEditor.UpdateSource(Workspace, (ScriptSequenceDefinition)Target, Buffer);
            return true;
        });

        public void Dispose() => Session.Dispose();
    }
}
