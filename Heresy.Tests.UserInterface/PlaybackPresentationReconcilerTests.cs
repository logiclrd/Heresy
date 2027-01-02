using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;
using Avalonia.Threading;

using Heresy.UserInterface.Diagnostics;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PlaybackPresentationReconcilerTests
{
    private sealed class Scheduler
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private int _posts;
        internal int Count => _queue.Count;
        internal int Posts => Volatile.Read(ref _posts);
        internal void Post(Action action)
        {
            Interlocked.Increment(ref _posts);
            _queue.Enqueue(action);
        }
        internal void Service()
        {
            Assert.That(_queue.TryDequeue(out Action? action), Is.True);
            action!();
        }
    }

    // Distinct identity even when the same visual coordinate is repeated.
    private sealed record Observation(int Session, int Order, int? Row);

    [Test]
    public void BurstsHaveOneObligationAndReconcileOnlyCurrentStateIncludingClear()
    {
        Scheduler scheduler = new();
        Observation current = new(0, 0, null);
        List<Observation> applied = [];
        List<long> versions = [];
        PlaybackPresentationReconciler gate = new((_, version) =>
        {
            versions.Add(version);
            applied.Add(current);
        }, scheduler.Post);

        for (int i = 1; i <= 10_000; i++)
        {
            current = new(1, 0, i);
            gate!.Invalidate();
        }
        Assert.That(scheduler.Count, Is.EqualTo(1));
        Assert.That(scheduler.Posts, Is.EqualTo(1));
        Assert.That(applied, Is.Empty);
        scheduler.Service();
        Assert.That(applied, Is.EqualTo(new[] { new Observation(1, 0, 10_000) }));

        current = new(1, 0, null);
        gate.Invalidate();
        // Supersede old clear with the identical coordinate in a new lifetime.
        current = new(2, 0, 10_000);
        gate.Invalidate();
        scheduler.Service();
        current = new(2, 2, 10_000);
        gate.Invalidate();
        scheduler.Service();
        current = new(2, 2, null);
        gate.Invalidate();
        scheduler.Service();

        Assert.That(applied, Is.EqualTo(new Observation[]
        {
            new(1, 0, 10_000), new(2, 0, 10_000), new(2, 2, 10_000), new(2, 2, null),
        }));
        Assert.That(versions, Is.EqualTo(new long[] { 10_000, 10_002, 10_003, 10_004 }));
        Assert.That(scheduler.Posts, Is.EqualTo(4));
        Assert.That(scheduler.Count, Is.Zero);
    }

    [Test]
    public void PublicationBetweenAcquisitionAndSchedulingDoesNotAcquireAnotherOwner()
    {
        Scheduler scheduler = new();
        long served = 0;
        PlaybackPresentationReconciler? gate = null;
        gate = new((_, version) => served = version, callback =>
        {
            gate!.Invalidate(); // already acquired, not yet enqueued
            scheduler.Post(callback);
        });
        gate.Invalidate();
        Assert.That(scheduler.Count, Is.EqualTo(1));
        scheduler.Service();
        Assert.That(served, Is.EqualTo(2));
        Assert.That(scheduler.Count, Is.Zero);
    }

    [Test]
    public async Task PublishersDuringObservationAndApplyConvergeWithoutAdditionalEvent()
    {
        Scheduler scheduler = new();
        int source = 1;
        List<int> applied = [];
        using Barrier observed = new(2);
        using Barrier published = new(2);
        PlaybackPresentationReconciler? gate = null;
        gate = new((_, _) =>
        {
            int value = Volatile.Read(ref source);
            if (value == 1)
            {
                observed.SignalAndWait();
                published.SignalAndWait();
                // Another invalidation from inside the applying callback.
                Interlocked.Increment(ref source);
                gate!.Invalidate();
                Assert.That(scheduler.Count, Is.Zero, "running owner is the obligation");
            }
            applied.Add(value);
        }, scheduler.Post);
        gate.Invalidate();

        Task publisher = Task.Run(() =>
        {
            observed.SignalAndWait();
            Interlocked.Increment(ref source);
            gate!.Invalidate();
            published.SignalAndWait();
        });
        scheduler.Service();
        await publisher;
        Assert.That(applied, Is.EqualTo(new[] { 1 }));
        Assert.That(scheduler.Count, Is.EqualTo(1));
        scheduler.Service();
        Assert.That(applied, Is.EqualTo(new[] { 1, 3 }));
        Assert.That(scheduler.Posts, Is.EqualTo(2));
        Assert.That(scheduler.Count, Is.Zero);
    }

    [Test]
    public async Task ConcurrentPublishersRaceAtomicReleaseRepeatedly()
    {
        Scheduler scheduler = new();
        int source = 0, latest = 0;
        const int rounds = 50, publishers = 4, burst = 37;
        using Barrier start = new(publishers + 1);
        using Barrier finish = new(publishers + 1);
        bool raceRelease = false;
        int active = 0;
        PlaybackPresentationReconciler gate = new((_, _) =>
        {
            Assert.That(Interlocked.Increment(ref active), Is.EqualTo(1));
            latest = Volatile.Read(ref source);
            if (raceRelease)
                start.SignalAndWait(); // no ordering between publishers and acknowledgement CAS
            Interlocked.Decrement(ref active);
        }, scheduler.Post);

        Task[] producers = Enumerable.Range(0, publishers).Select(_ => Task.Run(() =>
        {
            for (int r = 0; r < rounds; r++)
            {
                start.SignalAndWait();
                for (int i = 0; i < burst; i++)
                {
                    Interlocked.Increment(ref source);
                    gate.Invalidate();
                }
                finish.SignalAndWait();
            }
        })).ToArray();
        for (int r = 0; r < rounds; r++)
        {
            gate!.Invalidate();
            raceRelease = true;
            scheduler.Service();
            raceRelease = false;
            finish.SignalAndWait();
            Assert.That(scheduler.Count, Is.EqualTo(1),
                "an invalidation racing release must leave exactly one obligation");
            scheduler.Service();
            Assert.That(latest, Is.EqualTo(Volatile.Read(ref source)));
            Assert.That(scheduler.Count, Is.Zero);
        }
        await Task.WhenAll(producers);
        Assert.That(source, Is.EqualTo(rounds * publishers * burst));
        Assert.That(scheduler.Posts, Is.EqualTo(2 * rounds));
    }

    [Test]
    public void ApplyFailureReleasesOwnershipAndOnlyNewerInvalidationRearms()
    {
        Scheduler scheduler = new();
        bool fail = true;
        int applications = 0;
        PlaybackPresentationReconciler gate = new((_, _) =>
        {
            applications++;
            if (fail) throw new InvalidOperationException("injected apply error");
        }, scheduler.Post);
        gate.Invalidate();
        Assert.Throws<InvalidOperationException>(scheduler.Service);
        Assert.That(scheduler.Count, Is.Zero);
        fail = false;
        gate.Invalidate();
        scheduler.Service();
        Assert.That(applications, Is.EqualTo(2));
        Assert.That(scheduler.Count, Is.Zero);
    }

    [Test]
    public void CloseFencesQueuedAndRacingWorkAndRejectedDispatchRetiresOwnership()
    {
        Scheduler scheduler = new();
        int calls = 0;
        PlaybackPresentationReconciler gate = new((_, _) => calls++, scheduler.Post);
        gate.Invalidate();
        gate.Close();
        gate.Invalidate();
        scheduler.Service();
        Assert.That(calls, Is.Zero);
        Assert.That(scheduler.Posts, Is.EqualTo(1));

        PlaybackPresentationReconciler? closing = null;
        closing = new((_, _) =>
        {
            calls++;
            closing!.Invalidate();
            closing.Close();
        }, scheduler.Post);
        closing.Invalidate();
        scheduler.Service();
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(scheduler.Count, Is.Zero);

        int attempted = 0;
        PlaybackPresentationReconciler rejecting = new((_, _) => calls++, _ =>
        {
            attempted++;
            throw new InvalidOperationException("dispatcher shutdown");
        });
        Assert.Throws<InvalidOperationException>(() => rejecting.Invalidate());
        rejecting.Invalidate();
        Assert.That(attempted, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ActualDispatcherYieldsToInputAndOrdinaryWorkBetweenRearmedPasses()
    {
        List<string> order = [];
        TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PlaybackPresentationReconciler? gate = null;
        int passes = 0;
        gate = new((_, _) =>
        {
            int pass = ++passes;
            order.Add("pass" + pass);
            if (pass == 4)
            {
                finished.SetResult();
                return;
            }
            // Enqueue successor first (its actual scheduling is at the
            // callback tail). Both ordinary and input work must get a turn.
            gate!.Invalidate();
            Dispatcher.UIThread.Post(() => order.Add("input" + pass), DispatcherPriority.Input);
            Dispatcher.UIThread.Post(() => order.Add("normal" + pass), DispatcherPriority.Normal);
        });
        gate.Invalidate();
        Assert.That(order, Is.Empty, "the production scheduler must never apply inline");
        await finished.Task;
        Assert.That(order, Is.EqualTo(new[]
        {
            "pass1", "normal1", "input1", "pass2", "normal2", "input2",
            "pass3", "normal3", "input3", "pass4",
        }));
        gate.Close();
    }
}
