using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Heresy.Render.Realtime;

/// <summary>Opt-in bounded latency journal. No I/O, formatting or logging
/// allocation on recording path. Export at normal process exit.</summary>
public static class AuditionLatencyTrace
{
    private static readonly string? Path = Environment.GetEnvironmentVariable("HERESY_AUDITION_TRACE");
    private static readonly Entry[]? Entries = string.IsNullOrWhiteSpace(Path) ? null : new Entry[32768];
    private static readonly AsyncLocal<long> Ambient = new();
    private static readonly long Origin = Stopwatch.GetTimestamp();
    private static long _nextId;
    private static int _count, _closed;
    private struct Entry
    {
        internal long Ticks, Id, A, B, C;
        internal string? Stage;
        internal int Thread, Published;
    }
    static AuditionLatencyTrace()
    {
        if (Entries is not null) AppDomain.CurrentDomain.ProcessExit += (_, _) => Export();
    }
    public static long CurrentId => Entries is null ? 0 : Ambient.Value;
    public readonly struct Scope : IDisposable
    {
        private readonly long _previous;
        private readonly bool _changed;
        internal Scope(long id)
        {
            _previous = CurrentId;
            _changed = id != _previous;
            if (_changed) Ambient.Value = id;
        }
        public void Dispose()
        {
            if (_changed) Ambient.Value = _previous;
        }
    }
    public static Scope Begin(string stage, long a = 0, long b = 0, long c = 0)
    {
        if (Entries is null) return default;
        long id = CurrentId;
        if (id == 0) id = Interlocked.Increment(ref _nextId);
        var scope = new Scope(id);
        Mark(id, stage, a, b, c);
        return scope;
    }
    // The explicit control-worker queue does not flow ExecutionContext.
    public static Scope Attach(long id) => Entries is null ? default : new Scope(id);
    public static void Mark(string stage, long a = 0, long b = 0, long c = 0)
        => Mark(CurrentId, stage, a, b, c);
    // Producer uses this overload, with no AsyncLocal change.
    public static void Mark(long id, string stage, long a = 0, long b = 0, long c = 0)
    {
        if (id == 0 || Entries is not { } entries || Volatile.Read(ref _closed) != 0) return;
        if (Volatile.Read(ref _count) >= entries.Length) return;
        int index = Interlocked.Increment(ref _count) - 1;
        if ((uint)index >= (uint)entries.Length) return;
        ref Entry entry = ref entries[index];
        entry.Ticks = Stopwatch.GetTimestamp() - Origin;
        entry.Id = id;
        entry.Stage = stage;
        entry.A = a;
        entry.B = b;
        entry.C = c;
        entry.Thread = Environment.CurrentManagedThreadId;
        Volatile.Write(ref entry.Published, 1);
    }
    private static void Export()
    {
        if (Entries is not { } entries || Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            using var output = new StreamWriter(Path!, append: false);
            output.WriteLine("sequence,ms,id,thread,stage,a,b,c");
            int count = Math.Min(Volatile.Read(ref _count), entries.Length);
            for (int i = 0; i < count; i++)
            {
                ref Entry entry = ref entries[i];
                if (Volatile.Read(ref entry.Published) == 0) continue;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{i},{1000.0 * entry.Ticks / Stopwatch.Frequency:F6},{entry.Id},{entry.Thread},{entry.Stage},{entry.A},{entry.B},{entry.C}"));
            }
            if (count == entries.Length) Console.Error.WriteLine("Audition trace reached capacity.");
        }
        catch (Exception error) { Console.Error.WriteLine("Audition trace export failed: " + error.Message); }
    }
}
