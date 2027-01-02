using System;
using System.Threading;

using Avalonia.Threading;

namespace Heresy.UserInterface.Diagnostics;

/// <summary>
/// One outstanding UI reconciliation obligation (scheduled OR running).
/// Each invalidation publishes a version and atomically acquires ownership
/// if idle. An owning callback acknowledges only the version sampled BEFORE
/// reading the source. A concurrent invalidation may cause one conservative
/// extra pass, but cannot be acknowledged without observation.
/// </summary>
internal sealed class PlaybackPresentationReconciler
{
    // One atomic word: [monotonic invalidation version | closed | owned].
    // Only the owner writes _scheduledVersion. The scheduler must enqueue,
    // never call inline; the consumer is serialized by the UI dispatcher.
    private const long Owned = 1, Closed = 2, VersionIncrement = 4;
    private long _state;
    private long _scheduledVersion;
    private readonly Action<Action> _schedule;
    private readonly Action<long, long> _reconcile;
    private readonly Action _run;
    private readonly long _streamId;

    internal PlaybackPresentationReconciler(Action<long, long> reconcile,
        Action<Action>? schedule = null)
    {
        _reconcile = reconcile;
        _schedule = schedule ?? Post;
        _run = Run;
        _streamId = Ui1Diagnostics.NewPositionStream();
    }

    // Background is below Avalonia Input, Loaded and ordinary dispatcher
    // work. Never drain dirty state synchronously in a callback.
    private static void Post(Action callback)
        => Dispatcher.UIThread.Post(callback, DispatcherPriority.Background);

    internal void Invalidate(int reason = 0)
    {
        long previous, next;
        do
        {
            previous = Interlocked.Read(ref _state);
            if ((previous & Closed) != 0) return;
            next = (previous + VersionIncrement) | Owned;
        }
        while (Interlocked.CompareExchange(ref _state, next, previous) != previous);

        bool acquired = (previous & Owned) == 0;
        Ui1Diagnostics.PositionInvalidated(_streamId, next >> 2, acquired, reason);
        if (acquired) Schedule(next >> 2, successor: false);
    }

    private void Schedule(long version, bool successor)
    {
        // Close may race with a publisher that is between acquisition and
        // posting. Such a delegate is harmless; Run checks the closed bit.
        _scheduledVersion = version;
        Ui1Diagnostics.PositionScheduled(_streamId, version, successor);
        try { _schedule(_run); }
        catch
        {
            // The dispatcher rejected the obligation. It cannot be serviced;
            // fence this stream rather than leave a permanently pending owner.
            Close();
            throw;
        }
    }

    private void Run()
    {
        long observation = Interlocked.Read(ref _state);
        if ((observation & Closed) != 0) return;
        long version = observation >> 2;
        long scheduled = _scheduledVersion;
        try
        {
            using var scope = Ui1Diagnostics.BeginPosition(_streamId, scheduled, version);
            _reconcile(_streamId, version);
        }
        finally { Complete(observation); }
    }

    private void Complete(long observation)
    {
        // CAS is the acknowledgement/release linearization point. If it
        // succeeds, any subsequent invalidation acquires a fresh owner.
        // If it fails, ownership is still ours (unless Close retired it).
        long current = Interlocked.CompareExchange(ref _state,
            observation & ~Owned, observation);
        if (current == observation)
        {
            Ui1Diagnostics.PositionReleased(_streamId, observation >> 2);
            return;
        }
        if ((current & Closed) == 0)
            Schedule(current >> 2, successor: true);
    }

    internal void Close()
    {
        long previous = Interlocked.Or(ref _state, Closed);
        if ((previous & Closed) == 0)
            Ui1Diagnostics.PositionClosed(_streamId, previous >> 2);
    }
}
