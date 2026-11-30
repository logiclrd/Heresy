using System;
using System.Threading;

namespace Heresy.Core.Sequencing;

/// <summary>
/// Non-persistent, per-expression-version holder for a stateless scalar
/// evaluator. A definition and its frozen clones share even an empty holder.
/// Only preparation invokes the compiler; successful reads are lock-free.
/// </summary>
public sealed class PreparedScalarScriptCache<T> where T : Delegate
{
    private sealed record Entry(T? Evaluator, string? Failure);
    private readonly object _gate = new();
    private Entry? _entry;

    public bool IsPrepared => Volatile.Read(ref _entry) is not null;

    /// <summary>
    /// Publish a successful evaluator or the deterministic compilation
    /// diagnostic once. Exceptions from preparation are not cached.
    /// </summary>
    public void Prepare(Func<(T? Evaluator, string? Failure)> compile)
    {
        ArgumentNullException.ThrowIfNull(compile);
        if (IsPrepared) return;
        lock (_gate)
        {
            if (_entry is not null) return;
            var (evaluator, failure) = compile();
            if ((evaluator is null) == (failure is null))
                throw new InvalidOperationException(
                    "Expected a scalar evaluator or a compiler diagnostic.");
            Volatile.Write(ref _entry, new Entry(evaluator, failure));
        }
    }

    /// <summary>Read the immutable result; never compile on demand.</summary>
    public (T? Evaluator, string? Failure) GetPrepared()
    {
        Entry entry = Volatile.Read(ref _entry) ?? throw new InvalidOperationException(
            "The scalar script was not prepared before playback.");
        return (entry.Evaluator, entry.Failure);
    }
}
