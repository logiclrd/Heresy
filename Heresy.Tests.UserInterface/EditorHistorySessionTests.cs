using System;
using System.Collections.Generic;

using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class EditorHistorySessionTests
{
    [Test]
    public void IdleDeadlineMovesAfterEveryActualEditAndOldTicksAreInert()
    {
        using Fixture f = new();
        f.Edit(1);
        var old = f.Scheduler.Last;
        f.Clock.Advance(4);
        f.Edit(2);
        Assert.That(old.Disposed, Is.True);
        f.Clock.Advance(1);
        old.FireEvenIfDisposed();
        Assert.That(f.Session.HasPendingEdit, Is.True);
        f.Clock.Advance(3);
        f.Edit(2); // no-op does not reset the deadline
        f.Clock.Advance(1);
        f.Scheduler.Last.FireEvenIfDisposed();
        Assert.That(f.Session.HasPendingEdit, Is.False);
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.Zero);
        Assert.That(f.Session.TryUndo(), Is.False);
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Value, Is.EqualTo(2));
    }

    [Test]
    public void DelayedTickDoesNotMergeEditsAcrossExpiredDeadline()
    {
        using Fixture f = new();
        f.Edit(1);
        f.Clock.Advance(6); // the dispatcher has not processed its tick
        f.Edit(2);
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.EqualTo(1));
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.Zero);
    }

    [Test]
    public void EarlyTickRearmsOnlyForRemainingIdleDuration()
    {
        using Fixture f = new();
        f.Edit(1);
        f.Clock.Advance(2);
        f.Scheduler.Last.FireEvenIfDisposed();
        Assert.That(f.Session.HasPendingEdit, Is.True);
        Assert.That(f.Scheduler.Last.Delay, Is.EqualTo(TimeSpan.FromSeconds(3)));
        f.Clock.Advance(3);
        f.Scheduler.Last.FireEvenIfDisposed();
        Assert.That(f.Session.HasPendingEdit, Is.False);
    }

    [Test]
    public void FirstUndoFlushesAndUndoesTheStillOpenBatch()
    {
        using Fixture f = new();
        f.Edit(1);
        f.Edit(2);
        var tick = f.Scheduler.Last;
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.Zero);
        Assert.That(f.Session.HasPendingEdit, Is.False);
        Assert.That(f.Session.CanRedo, Is.True);
        tick.FireEvenIfDisposed();
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Value, Is.EqualTo(2));
    }

    [Test]
    public void ExplicitBoundarySeparatesBatchesAndDiscreteEditIsSeparate()
    {
        using Fixture f = new();
        f.Edit(1);
        f.Edit(2);
        Assert.That(f.Session.Flush(), Is.True);
        Assert.That(f.Session.Flush(), Is.False);
        f.Edit(3);
        f.Edit(4);
        f.Edit(5, EditorEditBoundary.Discrete);
        foreach (int expected in new[] { 4, 2, 0 })
        {
            Assert.That(f.Session.TryUndo(), Is.True);
            Assert.That(f.Value, Is.EqualTo(expected));
        }
    }

    [Test]
    public void GestureHasNoIdleTimerAndClosesAsOneStep()
    {
        using Fixture f = new();
        f.Edit(1, EditorEditBoundary.Gesture);
        f.Clock.Advance(20);
        f.Edit(2, EditorEditBoundary.Gesture);
        Assert.That(f.Scheduler.Ticks, Is.Empty);
        Assert.That(f.Session.Flush(), Is.True);
        f.Edit(3, EditorEditBoundary.Discrete);
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.EqualTo(2));
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.Zero);
    }

    [Test]
    public void NetNoOpBatchPreservesRedoButDivergentBatchDoesNot()
    {
        using Fixture f = new();
        f.Edit(1, EditorEditBoundary.Discrete);
        f.Edit(2, EditorEditBoundary.Discrete);
        f.Session.TryUndo();
        f.Edit(3);
        f.Edit(1);
        Assert.That(f.Session.Flush(), Is.False);
        Assert.That(f.Session.CanRedo, Is.True);
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Value, Is.EqualTo(2));
        f.Session.TryUndo();
        f.Edit(4);
        Assert.That(f.Session.TryRedo(), Is.False);
        Assert.That(f.Value, Is.EqualTo(4));
        Assert.That(f.Session.CanRedo, Is.False);
    }

    [Test]
    public void ReplayNotificationsAreSuppressedAndFailedRestoreKeepsCursor()
    {
        using Fixture f = new();
        f.Edit(1, EditorEditBoundary.Discrete);
        f.FailRestore = true;
        Assert.That(() => f.Session.TryUndo(), Throws.TypeOf<InvalidOperationException>());
        Assert.That(f.Value, Is.EqualTo(1));
        Assert.That(f.Session.CanUndo, Is.True);
        Assert.That(f.Session.CanRedo, Is.False);
        Assert.That(f.Session.IsRestoring, Is.False);
        f.FailRestore = false;
        f.DuringRestore = () =>
        {
            Assert.That(f.Session.IsRestoring, Is.True);
            Assert.That(f.Session.Edit(EditorEditBoundary.Discrete,
                () => throw new Exception("must not run")), Is.False);
            Assert.That(f.Session.Flush(), Is.False);
            Assert.That(f.Session.TryUndo(), Is.False);
        };
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.Zero);
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Value, Is.EqualTo(1));
    }

    [Test]
    public void StaleSharedRevisionRefusesTimerFlushAndReplayWithoutLosingPendingEdit()
    {
        using Fixture f = new();
        f.Edit(1);
        f.ExternalRevision++;
        f.Clock.Advance(5);
        f.Scheduler.Last.FireEvenIfDisposed();
        Assert.That(f.Errors, Has.Count.EqualTo(1));
        Assert.That(f.Session.HasPendingEdit, Is.True);
        Assert.That(() => f.Session.TryUndo(), Throws.TypeOf<InvalidOperationException>());
        Assert.That(() => f.Edit(2), Throws.TypeOf<InvalidOperationException>());
        Assert.That(f.Value, Is.EqualTo(1));
        Assert.That(f.Session.HasPendingEdit, Is.True);
    }

    [Test]
    public void CaptureFailureRetainsPendingBatchAndAllowsRetry()
    {
        using Fixture f = new();
        f.Edit(1);
        f.FailCapture = true;
        f.Clock.Advance(5);
        f.Scheduler.Last.FireEvenIfDisposed();
        Assert.That(f.Errors, Has.Count.EqualTo(1));
        Assert.That(f.Session.HasPendingEdit, Is.True);
        f.FailCapture = false;
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Value, Is.Zero);
    }

    [Test]
    public void MetadataRefreshDoesNotCreateStepsAndRestoresPreEditLocation()
    {
        using Fixture f = new();
        f.Location = 7;
        f.Edit(1);
        f.Location = 9;
        f.Session.Flush();
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Location, Is.EqualTo(7));
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Location, Is.EqualTo(9));
        f.Location = 12;
        Assert.That(f.Session.TryRedo(), Is.False);
        Assert.That(f.Session.TryUndo(), Is.True);
        Assert.That(f.Session.TryRedo(), Is.True);
        Assert.That(f.Location, Is.EqualTo(12));
    }

    [Test]
    public void DisposedSessionCannotReplayAndLateTimerCannotTouchNewSession()
    {
        using Fixture f = new();
        f.Edit(1);
        var tick = f.Scheduler.Last;
        f.Session.Dispose();
        using Fixture next = new();
        tick.FireEvenIfDisposed();
        Assert.That(next.Session.CanUndo, Is.False);
        Assert.That(f.Value, Is.EqualTo(1));
        Assert.That(f.Session.CanUndo, Is.False);
        Assert.That(() => f.Session.TryUndo(), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public void NestedHistoriesAreIndependentAndIdleDoesNotApplyScriptBuffer()
    {
        ManualClock clock = new();
        ManualScheduler scheduler = new();
        string buffer = "A", applied = "A";
        using EditorHistorySession<(string Buffer, string Applied)> parent = new(
            () => (buffer, applied),
            state => { buffer = state.Buffer; applied = state.Applied; },
            scheduler.Schedule, error => Assert.Fail(error.Message), clock: clock);
        parent.Edit(EditorEditBoundary.Inactivity, () => { buffer = "B"; return true; });
        clock.Advance(5);
        scheduler.Last.FireEvenIfDisposed();
        Assert.That(applied, Is.EqualTo("A"));
        Assert.That(parent.CanUndo, Is.True);
        parent.Edit(EditorEditBoundary.Discrete, () => { applied = buffer; return true; });
        using Fixture dialog = new();
        dialog.Edit(1, EditorEditBoundary.Discrete);
        dialog.Session.TryUndo();
        Assert.That((buffer, applied), Is.EqualTo(("B", "B")));
        parent.TryUndo();
        Assert.That((buffer, applied), Is.EqualTo(("B", "A")));
        parent.TryUndo();
        Assert.That((buffer, applied), Is.EqualTo(("A", "A")));
        Assert.That(dialog.Session.CanRedo, Is.True);
    }

    private sealed record State(int Value, int Location);

    private sealed class ContentComparer : IEqualityComparer<State>
    {
        public bool Equals(State? x, State? y) => x?.Value == y?.Value;
        public int GetHashCode(State state) => state.Value;
    }

    private sealed class Fixture : IDisposable
    {
        public int Value;
        public int Location;
        public int ExternalRevision;
        private int _ownedRevision;
        public bool FailRestore;
        public bool FailCapture;
        public Action? DuringRestore;
        public ManualClock Clock { get; } = new();
        public ManualScheduler Scheduler { get; } = new();
        public List<Exception> Errors { get; } = [];
        public EditorHistorySession<State> Session { get; }

        public Fixture()
        {
            Session = new(
                () => FailCapture ? throw new InvalidOperationException("capture") : new State(Value, Location),
                state =>
                {
                    if (FailRestore) throw new InvalidOperationException("restore");
                    DuringRestore?.Invoke();
                    Value = state.Value;
                    Location = state.Location;
                    _ownedRevision++;
                },
                Scheduler.Schedule, Errors.Add, new ContentComparer(),
                new EditorHistoryRevisionGuard<(int, int)>(() => (_ownedRevision, ExternalRevision)), Clock);
        }

        public bool Edit(int value, EditorEditBoundary boundary = EditorEditBoundary.Inactivity)
            => Session.Edit(boundary, () =>
            {
                if (Value == value) return false;
                Value = value;
                _ownedRevision++;
                return true;
            });

        public void Dispose() => Session.Dispose();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(int seconds) => _timestamp += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class ManualScheduler
    {
        public List<Tick> Ticks { get; } = [];
        public Tick Last => Ticks[^1];
        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            Tick tick = new(delay, callback);
            Ticks.Add(tick);
            return tick;
        }

        public sealed class Tick(TimeSpan delay, Action callback) : IDisposable
        {
            public TimeSpan Delay { get; } = delay;
            public bool Disposed { get; private set; }
            public void FireEvenIfDisposed() => callback();
            public void Dispose() => Disposed = true;
        }
    }
}
