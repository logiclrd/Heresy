using System;
using System.Threading;

namespace Heresy.Core.Sequencing;

/// <summary>
/// Non-persistent, per-source-version holder for immutable compiled factories.
/// A definition and its snapshots share this holder, including empty slots.
/// Editing a compilation input replaces the holder, never mutates it.
/// Compilation is exclusively a preparation operation; playback only reads
/// the published slot. No Roslyn dependency or document state is retained.
/// </summary>
public sealed class PreparedScriptCache<T> where T : class
{
    private sealed record Entry(T? Program, string? Failure);
    private readonly object _gate = new();
    private Entry? _ordinary;
    private Entry? _instrumented;

    /// <summary>Both successful and failed compilations count as prepared.</summary>
    public bool IsPrepared(bool instrumented)
        => Read(instrumented) is not null;

    /// <summary>
    /// Populate the requested slot once, including a deterministic compiler
    /// diagnostic. Unexpected failures propagate and leave the slot empty.
    /// Never call this method from the PCM producer.
    /// </summary>
    public void Prepare(bool instrumented, Func<T> compile)
    {
        ArgumentNullException.ThrowIfNull(compile);
        ref Entry? slot = ref (instrumented ? ref _instrumented : ref _ordinary);
        if (Volatile.Read(ref slot) is not null) return;
        lock (_gate)
        {
            if (slot is not null) return;
            Entry entry;
            try
            {
                entry = new(compile() ?? throw new InvalidOperationException(
                    "The script compiler returned no factory."), null);
            }
            catch (NotSupportedException error)
            {
                entry = new(null, error.Message);
            }
            Volatile.Write(ref slot, entry);
        }
    }

    /// <summary>Lock-free read; never invokes a compiler or creates a program
    /// instance. Failed slots reproduce the diagnostic only when requested.</summary>
    public T GetPrepared(bool instrumented)
    {
        Entry entry = Read(instrumented) ?? throw new InvalidOperationException(
            "The script was not prepared before playback.");
        return entry.Failure is { } failure
            ? throw new NotSupportedException(failure)
            : entry.Program!;
    }

    private Entry? Read(bool instrumented)
        => instrumented ? Volatile.Read(ref _instrumented) : Volatile.Read(ref _ordinary);
}
