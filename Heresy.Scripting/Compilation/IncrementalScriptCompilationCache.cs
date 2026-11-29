using System;
using System.Collections.Generic;

using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;

namespace Heresy.Scripting.Compilation;

/// <summary>
/// Bounded, preparation-thread cache of immutable compiled Pattern and
/// Sequence factories. Never retains a song, invocation, RNG, timeline,
/// or mutable definition. Each invocation still creates its own program.
/// Exact authored source, Pattern dimensions and instrumentation mode
/// identify the compiled factory. Compilation (including failure) is
/// serialized within this cache; never call from a PCM producer.
/// </summary>
public sealed class IncrementalScriptCompilationCache
{
    private readonly record struct Key(bool Sequence, string Source,
        int Rows, int Channels, bool Instrumented);
    private sealed record Entry(Key Key, object? Program, string? Failure);

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<Key, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recency = new();
    private readonly RoslynIncrementalScriptSourceCompiler _compiler = new();

    public IncrementalScriptCompilationCache(int capacity = 512)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public IIncrementalRawPatternNoteGenerator CompilePattern(
        ScriptPatternDefinition source, bool instrumentActionCallsites = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Get(new Key(false, source.Source, source.RowCount, source.ChannelCount,
            instrumentActionCallsites),
            () => _compiler.CompilePattern(source, instrumentActionCallsites));
    }

    public ISequenceEntrySourceFactory CompileSequence(
        ScriptSequenceDefinition source, bool instrumentPlayCallsites = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Get(new Key(true, source.Source, 0, 0, instrumentPlayCallsites),
            () => _compiler.CompileSequence(source, instrumentPlayCallsites));
    }

    private T Get<T>(Key key, Func<T> compile) where T : class
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _recency.Remove(existing);
                _recency.AddFirst(existing);
                return Result<T>(existing.Value);
            }

            Entry entry;
            try { entry = new(key, compile(), null); }
            catch (NotSupportedException error)
            {
                // Retain deterministic compilation diagnostics, not exception
                // instances or their captured stack traces across snapshots.
                entry = new(key, null, error.Message);
            }
            var node = _recency.AddFirst(entry);
            _entries.Add(key, node);
            if (_entries.Count > _capacity)
            {
                var oldest = _recency.Last!;
                _entries.Remove(oldest.Value.Key);
                _recency.RemoveLast();
            }
            return Result<T>(entry);
        }
    }

    private static T Result<T>(Entry entry) where T : class
        => entry.Failure is { } failure
            ? throw new NotSupportedException(failure)
            : (T)entry.Program!;
}
