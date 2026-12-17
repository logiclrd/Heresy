using System;
using System.Collections.Generic;

namespace Heresy.UserInterface.Documents;

public enum EditorEditBoundary
{
    Discrete,
    Inactivity,
    Gesture,
}

/// <summary>
/// Adapter-owned freshness checks. Verify before an edit, capture or replay;
/// acknowledge only a synchronous, successful mutation owned by this session.
/// A stamp must include the relevant document/target identity as well as
/// any shared dependency revisions whose changes would invalidate replay.
/// </summary>
public interface IEditorHistoryRevisionGuard
{
    void Verify();
    void AcknowledgeOwnedChange();
}

public sealed class EditorHistoryRevisionGuard<TStamp> : IEditorHistoryRevisionGuard
    where TStamp : notnull
{
    private readonly Func<TStamp> _read;
    private readonly IEqualityComparer<TStamp> _comparer;
    private TStamp _expected;

    public EditorHistoryRevisionGuard(Func<TStamp> read,
        IEqualityComparer<TStamp>? comparer = null)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _comparer = comparer ?? EqualityComparer<TStamp>.Default;
        _expected = _read();
    }

    public void Verify()
    {
        if (!_comparer.Equals(_expected, _read()))
            throw new InvalidOperationException(
                "The editor's target or shared dependencies changed outside this history session.");
    }

    public void AcknowledgeOwnedChange() => _expected = _read();
}

/// <summary>
/// Independent authoring-thread editor history. The adapter supplies detached
/// snapshots, authored equality, synchronous atomic mutation/restoration,
/// freshness checks and a one-shot scheduler on the same authoring thread.
/// No song-level history, persistence, source application or audio transport
/// is implied by a checkpoint. The adapter owns those domain operations.
/// </summary>
public sealed class EditorHistorySession<TState> : IDisposable where TState : notnull
{
    public static readonly TimeSpan DefaultInactivity = TimeSpan.FromSeconds(5);

    private readonly Func<TState> _capture;
    private readonly Action<TState> _restore;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Action<Exception> _reportTimerError;
    private readonly IEditorHistoryRevisionGuard? _guard;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _inactivity;
    private readonly CheckpointHistory<TState> _history;
    private readonly Func<TState, TState, TState>? _mergeMetadata;
    private EditorEditBoundary? _pending;
    private long _lastEdit;
    private IDisposable? _timer;
    private long _timerGeneration;
    private bool _restoring;
    private bool _editing;
    private bool _disposed;

    public EditorHistorySession(Func<TState> capture, Action<TState> restore,
        Func<TimeSpan, Action, IDisposable> schedule,
        Action<Exception> reportTimerError,
        IEqualityComparer<TState>? comparer = null,
        IEditorHistoryRevisionGuard? guard = null,
        TimeProvider? clock = null,
        TimeSpan? inactivity = null,
        Func<TState, TState, TState>? mergeMetadata = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
        _reportTimerError = reportTimerError ?? throw new ArgumentNullException(nameof(reportTimerError));
        _guard = guard;
        _mergeMetadata = mergeMetadata;
        _clock = clock ?? TimeProvider.System;
        _inactivity = inactivity ?? DefaultInactivity;
        if (_inactivity <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(inactivity));
        _guard?.Verify();
        _history = new(_capture(), comparer);
    }

    public bool IsRestoring => _restoring;
    public bool HasPendingEdit => !_disposed && _pending.HasValue;
    // Pending edits are conservatively treated as undoable until captured.
    public bool CanUndo => !_disposed && (HasPendingEdit || _history.CanUndo);
    public bool CanRedo => !_disposed && !HasPendingEdit && _history.CanRedo;

    /// <summary>
    /// Run a synchronous owned edit; true means an actual mutation occurred,
    /// false means no change. The callback must be atomic on failure. Do not
    /// call this after mutating the domain: the first call captures the
    /// pre-edit selection and verifies that the existing checkpoint is current.
    /// Reentrant notifications during restore are suppressed.
    /// </summary>
    public bool Edit(EditorEditBoundary boundary, Func<bool> mutation)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(mutation);
        if (_restoring) return false;
        if (_editing)
            throw new InvalidOperationException("Cannot nest editor history mutations.");
        if (!Enum.IsDefined(boundary))
            throw new ArgumentOutOfRangeException(nameof(boundary));
        _guard?.Verify();

        // A delayed dispatcher tick must not join edits separated by an
        // already-expired deadline. Flush before performing the new mutation.
        if (_pending == EditorEditBoundary.Inactivity
            && _clock.GetElapsedTime(_lastEdit) >= _inactivity)
            Flush();
        if (_pending.HasValue && (_pending != boundary || boundary == EditorEditBoundary.Discrete))
            Flush();
        if (!_pending.HasValue)
            RefreshCurrentMetadata();

        bool changed;
        _editing = true;
        try { changed = mutation(); }
        finally { _editing = false; }
        if (!changed)
            return false;
        _guard?.AcknowledgeOwnedChange();
        _pending = boundary;
        if (boundary == EditorEditBoundary.Discrete)
            Flush();
        else if (boundary == EditorEditBoundary.Inactivity)
        {
            _lastEdit = _clock.GetTimestamp();
            ArmTimer(_inactivity);
        }
        return true;
    }

    /// <summary>Close a gesture, idle batch or explicit interaction boundary.
    /// A capture failure leaves the pending state intact for a safe retry.</summary>
    public bool Flush()
    {
        ThrowIfDisposed();
        if (_restoring || !_pending.HasValue) return false;
        if (_editing)
            throw new InvalidOperationException("Cannot flush inside an editor mutation.");
        _guard?.Verify();
        TState state = _capture();
        bool recorded = _history.Record(state);
        _pending = null;
        CancelTimer();
        return recorded;
    }

    // Validate the freshly captured authored content before merging optional
    // directional metadata. The merger cannot conceal an external mutation.
    private void RefreshCurrentMetadata()
    {
        TState previous = _history.Current;
        TState captured = _capture();
        _history.RefreshCurrentMetadata(captured);
        if (_mergeMetadata is not null)
            _history.RefreshCurrentMetadata(_mergeMetadata(previous, captured));
    }

    /// <summary>Establish a new baseline after an externally committed,
    /// irreversible domain operation. Call only after successful commit.</summary>
    public void ResetAfterIrreversibleCommit()
    {
        ThrowIfDisposed();
        if (_editing || _restoring) throw new InvalidOperationException("Cannot reset active editor history.");
        TState baseline = _capture();
        _history.Reset(baseline);
        _pending = null;
        CancelTimer();
        _guard?.AcknowledgeOwnedChange();
    }

    public bool TryUndo() => Replay(redo: false);
    public bool TryRedo() => Replay(redo: true);

    private bool Replay(bool redo)
    {
        ThrowIfDisposed();
        if (_restoring) return false;
        if (_editing)
            throw new InvalidOperationException("Cannot replay inside an editor mutation.");
        _guard?.Verify();
        Flush();
        // Even without a revision guard, refuse to discard an uncaptured
        // external mutation. A domain comparer ignores location metadata.
        RefreshCurrentMetadata();
        _restoring = true;
        try
        {
            void Restore(TState state)
            {
                _restore(state);
                _guard?.AcknowledgeOwnedChange();
            }
            return redo ? _history.TryRedo(Restore) : _history.TryUndo(Restore);
        }
        finally { _restoring = false; }
    }

    private void ArmTimer(TimeSpan remaining)
    {
        CancelTimer();
        long generation = _timerGeneration;
        // Scheduler must not invoke the callback synchronously. All calls
        // including timer dispatch are serialized on the authoring thread.
        _timer = _schedule(remaining, () => OnTimer(generation));
    }

    private void OnTimer(long generation)
    {
        if (_disposed || generation != _timerGeneration
            || _pending != EditorEditBoundary.Inactivity) return;
        CancelTimer();
        try
        {
            TimeSpan remaining = _inactivity - _clock.GetElapsedTime(_lastEdit);
            if (remaining > TimeSpan.Zero)
                ArmTimer(remaining);
            else
                Flush();
        }
        catch (Exception error)
        {
            // No silent loss of a pending batch if freshness/capture fails.
            // Report once, leaving an explicit boundary available for retry.
            _reportTimerError(error);
        }
    }

    private void CancelTimer()
    {
        _timerGeneration++;
        IDisposable? timer = _timer;
        _timer = null;
        timer?.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>End the local history's lifetime. The host must explicitly
    /// flush/commit outstanding edits before a successful editor departure.
    /// Disposal itself does not capture, replay, apply or discard live edits.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        if (_editing || _restoring)
            throw new InvalidOperationException("Cannot dispose an active history mutation.");
        _disposed = true;
        _pending = null;
        CancelTimer();
    }
}
