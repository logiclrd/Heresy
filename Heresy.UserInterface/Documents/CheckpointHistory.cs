using System;
using System.Collections.Generic;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// A single independent history of detached domain checkpoints. The caller
/// owns capture, equality, replay and all batching/gesture boundaries. States
/// must not be mutated after recording, including by a restore callback.
/// </summary>
public sealed class CheckpointHistory<TState> where TState : notnull
{
    private readonly IEqualityComparer<TState> _comparer;
    private readonly List<TState> _states;
    private int _cursor;
    private bool _restoring;

    public CheckpointHistory(
        TState initial, IEqualityComparer<TState>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _comparer = comparer ?? EqualityComparer<TState>.Default;
        _states = [initial];
    }

    public TState Current => _states[_cursor];
    public bool CanUndo => _cursor > 0;
    public bool CanRedo => _cursor + 1 < _states.Count;

    /// <summary>
    /// Record one completed authored change. An equal checkpoint is a no-op
    /// even after Undo; only an actual change invalidates the future branch.
    /// </summary>
    public bool Record(TState state)
    {
        EnsureNotRestoring();
        ArgumentNullException.ThrowIfNull(state);
        if (_comparer.Equals(Current, state))
            return false;

        if (CanRedo)
            _states.RemoveRange(_cursor + 1, _states.Count - _cursor - 1);
        _states.Add(state);
        _cursor++;
        return true;
    }

    /// <summary>Refresh selection/caret metadata at the current position.
    /// The supplied state must be authored-equivalent; neither the cursor
    /// nor the future branch changes. Only use with a domain comparer
    /// that deliberately excludes the metadata being refreshed.</summary>
    public void RefreshCurrentMetadata(TState state)
    {
        EnsureNotRestoring();
        ArgumentNullException.ThrowIfNull(state);
        if (!_comparer.Equals(Current, state))
            throw new InvalidOperationException(
                "Cannot replace a checkpoint with a different authored state.");
        _states[_cursor] = state;
    }

    /// <summary>Establish a fresh baseline, e.g. a successful New/Open
    /// or a new editor session. Saving does not reset a history.</summary>
    public void Reset(TState initial)
    {
        EnsureNotRestoring();
        ArgumentNullException.ThrowIfNull(initial);
        _states.Clear();
        _states.Add(initial);
        _cursor = 0;
    }

    public bool TryUndo(Action<TState> restore)
        => TryMove(-1, restore);

    public bool TryRedo(Action<TState> restore)
        => TryMove(1, restore);

    private bool TryMove(int delta, Action<TState> restore)
    {
        EnsureNotRestoring();
        ArgumentNullException.ThrowIfNull(restore);
        int target = _cursor + delta;
        if (target < 0 || target >= _states.Count)
            return false;

        // A domain adapter must stage/validate its restore atomically.
        // Never advance the history cursor for a failed restore, and never
        // accept a reentrant edit or replay while the callback is running.
        _restoring = true;
        try
        {
            restore(_states[target]);
            _cursor = target;
            return true;
        }
        finally
        {
            _restoring = false;
        }
    }

    private void EnsureNotRestoring()
    {
        if (_restoring)
            throw new InvalidOperationException(
                "Cannot mutate a history while restoring a checkpoint.");
    }
}
