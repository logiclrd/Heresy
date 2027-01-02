using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

using Heresy.Playback;

namespace Heresy.UserInterface.Diagnostics;

/// <summary>
/// Temporary UI1 measurement only. A fixed-size, append-only journal; the
/// presentation subscriber and UI never wait for or write to the CSV.
/// Initialize from MainWindow before subscribing to position events.
/// </summary>
internal static partial class Ui1Diagnostics
{
    internal enum EventKind
    {
        PositionPost, PositionBegin, PositionRoute, PositionEnd,
        PositionInvalidate, PositionRelease, PositionClose,
        ApplyBegin, ApplyChanged, ApplyEnd,
        CursorBegin, CursorEnd, RefreshBegin, RefreshEnd,
        HeadersBegin, HeadersEnd, PlaybackKeyBegin, PlaybackKeyEnd,
        StopBegin, StopTransportBegin, StopTransportReturn, StopEnd,
        VisualWork, MenuOpenBegin, MenuOpenEnd,
        EditorLife, EditorPhaseBegin, EditorPhaseEnd, EditorPhaseWork,
        EditorProjection, EditorControls, EditorStrips, EditorViewport, EditorMemory,
        EditorSurface, EditorDraw, EditorPrimitives,
    }

    internal readonly record struct Entry(
        long Ticks, int Thread, EventKind Kind, long Id,
        long A = 0, long B = 0, long C = 0, long D = 0, long E = 0,
        long F = 0, long G = 0, long H = 0, long I = 0, long J = 0);

    // No reuse: readers can recognize a reserved but uncommitted slot,
    // without reading a partially written Entry. No writer waits.
    internal sealed class Journal(int capacity)
    {
        private struct Slot
        {
            public Entry Entry;
            public int Ready;
        }

        private readonly Slot[] _slots = new Slot[capacity];
        private long _reserved;
        private long _nextId;

        internal int Capacity => _slots.Length;
        internal long Reserved => Interlocked.Read(ref _reserved);
        internal long Dropped => Math.Max(0, Reserved - Capacity);
        internal long NextId() => Interlocked.Increment(ref _nextId);

        internal void Append(Entry value)
        {
            long index = Interlocked.Increment(ref _reserved) - 1;
            if ((ulong)index >= (ulong)_slots.Length) return;
            ref Slot slot = ref _slots[(int)index];
            slot.Entry = value;
            Volatile.Write(ref slot.Ready, 1);
        }

        internal bool TryRead(int index, out Entry value)
        {
            if ((uint)index < (uint)_slots.Length
                && Volatile.Read(ref _slots[index].Ready) != 0)
            {
                value = _slots[index].Entry;
                return true;
            }
            value = default;
            return false;
        }
    }

    private static readonly Journal? Log = Start();
    private static volatile bool _expired;
    // Explicit type initializer prevents beforefieldinit relaxation; the
    // MainWindow initialization call must finish before notifications occur.
    static Ui1Diagnostics() { }
    internal static void Initialize() { }

    private static bool Enabled => Log is not null && !_expired;

    // UI5's sustained trial needs more than the original three-minute
    // capture window. Both profiles are finite, allocated once at startup;
    // the default (including its memory footprint) is unchanged.
    internal static (int Capacity, int DurationSeconds) CaptureLimits(string? sustained)
        => sustained switch
        {
            null or "" or "0" => (32768, 180),
            "1" => (262144, 600),
            _ => throw new ArgumentException("HERESY_UI1_SUSTAINED must be 0 or 1.")
        };

    private static Journal? Start()
    {
        string? path = Environment.GetEnvironmentVariable("HERESY_UI1_CSV");
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            // Exclusive, never truncate an existing trace. All allocation
            // happens during MainWindow startup, before position subscription.
            var limits = CaptureLimits(Environment.GetEnvironmentVariable("HERESY_UI1_SUSTAINED"));
            Journal result = new(limits.Capacity);
            StreamWriter writer = new(new FileStream(path, FileMode.CreateNew,
                FileAccess.Write, FileShare.Read));
            Thread thread = new(() => Drain(result, writer, limits.DurationSeconds))
            {
                IsBackground = true,
                Name = "Heresy UI1 diagnostics",
            };
            thread.Start();
            return result;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("UI1 diagnostic startup failed: " + error.Message);
            return null;
        }
    }

    private static void Drain(Journal journal, StreamWriter writer, int durationSeconds)
    {
        try
        {
            using (writer)
            {
                writer.WriteLine(FormattableString.Invariant($"# schema=5,frequency={Stopwatch.Frequency},capacity={journal.Capacity},durationLimitSeconds={durationSeconds}"));
                writer.WriteLine("index,ticks,thread,kind,id,a,b,c,d,e,f,g,h,i,j");
                long start = Stopwatch.GetTimestamp();
                int index = 0;
                while (true)
                {
                    bool expired = Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(durationSeconds);
                    if (expired) _expired = true;
                    while (journal.TryRead(index, out Entry e))
                    {
                        writer.WriteLine(FormattableString.Invariant(
                            $"{index},{e.Ticks},{e.Thread},{e.Kind},{e.Id},{e.A},{e.B},{e.C},{e.D},{e.E},{e.F},{e.G},{e.H},{e.I},{e.J}"));
                        index++;
                    }
                    writer.WriteLine(FormattableString.Invariant(
                        $"# reserved={journal.Reserved},dropped={journal.Dropped},flushed={index},expired={(expired ? 1 : 0)}"));
                    writer.Flush();
                    if (expired) break;
                    Thread.Sleep(200);
                }
            }
        }
        catch (Exception error)
        {
            _expired = true;
            Console.Error.WriteLine("UI1 diagnostic export failed: " + error.Message);
        }
    }

    private static void Write(EventKind kind, long id,
        long a = 0, long b = 0, long c = 0, long d = 0, long e = 0,
        long f = 0, long g = 0, long h = 0, long i = 0, long j = 0)
    {
        if (!Enabled) return;
        Log!.Append(new Entry(Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId,
            kind, id, a, b, c, d, e, f, g, h, i, j));
    }

    private static long NewId() => Enabled ? Log!.NextId() : 0;

    private static void Position(EventKind kind, long id, PlaybackPatternPosition? position)
        => Write(kind, id, position?.PatternId.Value ?? 0,
            position?.PatternRow ?? -1, position?.SequenceId?.Value ?? 0,
            position?.SequenceEntryIndex ?? -1, position?.EditorCallsiteSession ?? 0);

    // One stream ID per MainWindow. Versions are the gate's atomic
    // invalidation observations, not separate queued work items.
    internal static long NewPositionStream() => NewId();

    internal static void PositionInvalidated(long stream, long version, bool acquired, int reason)
    {
        if (stream != 0) Write(EventKind.PositionInvalidate, stream, version, acquired ? 1 : 0, reason);
    }

    internal static void PositionScheduled(long stream, long version, bool successor)
    {
        if (stream != 0) Write(EventKind.PositionPost, stream, version, successor ? 1 : 0);
    }

    internal static void PositionReleased(long stream, long version)
    {
        if (stream != 0) Write(EventKind.PositionRelease, stream, version);
    }

    internal static void PositionClosed(long stream, long version)
    {
        if (stream != 0) Write(EventKind.PositionClose, stream, version);
    }

    internal static Scope BeginPosition(long stream, long scheduled, long version)
        => Begin(EventKind.PositionBegin, EventKind.PositionEnd, stream, scheduled, version);
    internal static void Route(long stream, long version, PlaybackPresentationState state,
        PlaybackPatternPosition? position)
    {
        if (stream != 0) Write(EventKind.PositionRoute, stream, position?.PatternId.Value ?? 0,
            position?.PatternRow ?? -1, position?.SequenceId?.Value ?? 0,
            position?.SequenceEntryIndex ?? -1, position?.EditorCallsiteSession ?? 0,
            version, state.TimelineId, state.Snapshot.Generation, state.PositionVersion,
            state.PositionTimestamp);
    }

    internal static Scope BeginApply(PlaybackPatternPosition? position)
    {
        long id = NewId();
        if (id == 0) return default;
        Position(EventKind.ApplyBegin, id, position);
        return new Scope(id, EventKind.ApplyEnd, Stopwatch.GetTimestamp());
    }

    internal static void Changed(long id)
    {
        if (id != 0) Write(EventKind.ApplyChanged, id);
    }

    internal static Scope BeginCursor(int key, int row, int channel)
        => Begin(EventKind.CursorBegin, EventKind.CursorEnd, NewId(), key, row, channel);
    internal static HeaderScope BeginHeaders(int count)
    {
        long id = NewId();
        if (id == 0) return default;
        Write(EventKind.HeadersBegin, id, count);
        return new HeaderScope(id, Stopwatch.GetTimestamp(), _headers);
    }

    internal readonly struct HeaderScope(long id, long start, long headers) : IDisposable
    {
        public void Dispose()
        {
            if (id != 0) Write(EventKind.HeadersEnd, id, Stopwatch.GetTimestamp() - start, _headers - headers);
        }
    }

    internal static MenuScope BeginMenuOpen()
    {
        long id = NewId();
        if (id == 0) return default;
        Write(EventKind.MenuOpenBegin, id);
        return new MenuScope(id, Stopwatch.GetTimestamp(), _menus, _choices);
    }

    internal readonly struct MenuScope(long id, long start, long menus, long choices) : IDisposable
    {
        public void Dispose()
        {
            if (id != 0) Write(EventKind.MenuOpenEnd, id, Stopwatch.GetTimestamp() - start,
                _menus - menus, _choices - choices);
        }
    }
    internal static Scope BeginPlaybackKey(int key)
        => Begin(EventKind.PlaybackKeyBegin, EventKind.PlaybackKeyEnd, NewId(), key);
    internal static Scope BeginStop()
        => Begin(EventKind.StopBegin, EventKind.StopEnd, NewId());
    internal static void StopTransportBegin(long id)
    {
        if (id != 0) Write(EventKind.StopTransportBegin, id);
    }
    internal static void StopTransportReturn(long id)
    {
        if (id != 0) Write(EventKind.StopTransportReturn, id);
    }

    private static Scope Begin(EventKind begin, EventKind end, long id,
        long a = 0, long b = 0, long c = 0)
    {
        if (id == 0) return default;
        Write(begin, id, a, b, c);
        return new Scope(id, end, Stopwatch.GetTimestamp());
    }

    internal readonly struct Scope(long id, EventKind end, long start) : IDisposable
    {
        internal long Id => id;
        public void Dispose()
        {
            if (id != 0) Write(end, id, Stopwatch.GetTimestamp() - start);
        }
    }

    // Only synchronous UI work increments these counters; no per-cell or
    // per-tab journal entries. A refresh takes before/after deltas, so nested
    // work is inclusive. Never hold this scope across an await.
    [ThreadStatic] private static long _cells;
    [ThreadStatic] private static long _states;
    [ThreadStatic] private static long _rebuilds;
    [ThreadStatic] private static long _tabs;
    [ThreadStatic] private static long _menus;
    [ThreadStatic] private static long _choices;
    [ThreadStatic] private static long _rebuildTicks;

    [ThreadStatic] private static long _headers, _propertyWrites, _stateNoOps, _menuShells;
    [ThreadStatic] private static bool _observeWork;
    private static bool CountWork => Enabled || _observeWork || _editorTestLog is not null;

    internal readonly record struct WorkCounts(long Cells, long Headers, long States,
        long Rebuilds, long Tabs, long Menus, long Choices, long PropertyWrites, long StateNoOps, long MenuShells)
    {
        public static WorkCounts operator -(WorkCounts a, WorkCounts b)
            => new(a.Cells - b.Cells, a.Headers - b.Headers, a.States - b.States,
                a.Rebuilds - b.Rebuilds, a.Tabs - b.Tabs, a.Menus - b.Menus, a.Choices - b.Choices,
                a.PropertyWrites - b.PropertyWrites, a.StateNoOps - b.StateNoOps, a.MenuShells - b.MenuShells);
    }

    private static WorkCounts CurrentWork => new(_cells, _headers, _states, _rebuilds, _tabs,
        _menus, _choices, _propertyWrites, _stateNoOps, _menuShells);

    // The tests exercise the same operation sites without setting an
    // environment variable, creating a CSV, or introducing per-cell events.
    internal static WorkObservation ObserveWorkForTesting() => new();
    internal sealed class WorkObservation : IDisposable
    {
        private readonly bool _previous = _observeWork;
        private readonly WorkCounts _start = CurrentWork;
        internal WorkObservation() => _observeWork = true;
        internal WorkCounts Counts => CurrentWork - _start;
        public void Dispose() => _observeWork = _previous;
    }

    internal static void VisitCell() { if (CountWork) _cells++; }
    internal static void VisitHeader() { if (CountWork) _headers++; }
    internal static void VisualState() { if (CountWork) _states++; }
    internal static void NoOpVisualState() { if (CountWork) _stateNoOps++; }
    internal static void PropertyWrite() { if (CountWork) _propertyWrites++; }
    internal static void Tab() { if (CountWork) _tabs++; }
    internal static void Menu() { if (CountWork) _menus++; }
    internal static void MenuShell() { if (CountWork) _menuShells++; }
    internal static void Choice() { if (CountWork) _choices++; }

    internal static RebuildScope BeginRebuild()
    {
        if (CountWork) _rebuilds++;
        return Enabled ? new RebuildScope(Stopwatch.GetTimestamp()) : default;
    }

    internal readonly struct RebuildScope(long start) : IDisposable
    {
        public void Dispose()
        {
            if (start != 0) _rebuildTicks += Stopwatch.GetTimestamp() - start;
        }
    }

    internal static RefreshScope BeginRefresh(int rows, int borders)
    {
        long id = NewId();
        if (id == 0) return default;
        Write(EventKind.RefreshBegin, id, rows, borders);
        return new RefreshScope(id, Stopwatch.GetTimestamp(), rows, borders,
            _cells, _states, _rebuilds, _tabs, _menus, _choices, _rebuildTicks,
            _headers, _propertyWrites, _stateNoOps, _menuShells);
    }

    internal readonly struct RefreshScope(long id, long start, int rows, int borders,
        long cells, long states, long rebuilds, long tabs, long menus, long choices,
        long rebuildTicks, long headers, long writes, long noOps, long shells) : IDisposable
    {
        public void Dispose()
        {
            if (id == 0) return;
            Write(EventKind.RefreshEnd, id,
                Stopwatch.GetTimestamp() - start, rows, borders,
                _cells - cells, _states - states, _rebuilds - rebuilds,
                _tabs - tabs, _menus - menus, _choices - choices,
                _rebuildTicks - rebuildTicks);
            Write(EventKind.VisualWork, id, _headers - headers, _propertyWrites - writes,
                _stateNoOps - noOps, _menuShells - shells);
        }
    }
}
