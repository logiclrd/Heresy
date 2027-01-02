using System;
using System.Diagnostics;

namespace Heresy.UserInterface.Diagnostics;

internal static partial class Ui1Diagnostics
{
    // Append-only schema 4 additions. These are UI-side observations only.
    // The owner is a context, open request or editor, linked by EditorLife.
    internal enum EditorPhase
    {
        Projection = 1, Construct = 2, Grid = 3, RetireGrid = 4,
        Warnings = 5, Seek = 6, Ranges = 7, Tints = 8, Realize = 9,
        GridAttach = 10, InitialPresentation = 11, InitialFocus = 12,
        Host = 13, Attached = 14, LoadedFocus = 15, Scroll = 16,
        UnderlyingEdit = 17, IndicationsRefresh = 18, RangesRefresh = 19,
        HistoryEdit = 20, HistoryReplay = 21, RowMutation = 22,
        PrefixReveal = 23, Focus = 24, CursorReveal = 25, HistoryClose = 26, HostConstruct = 27, Inventory = 28, Measure = 29, Arrange = 30, DrawCollection = 31,
    }

    internal enum EditorLife
    {
        Context = 1, Request = 2, Constructed = 3, Installed = 4,
        NotInstalled = 5, Cancelled = 6, Failed = 7, Reused = 8,
        HistoryEnded = 9, Detached = 10, Attached = 11, Loaded = 12,
        FirstLayout = 13, ProtectionComplete = 14, GridReplacement = 15, Constructing = 16,
        HostDetached = 17, ProtectionFailed = 18, FirstCollection = 19,
    }

    // Test-only bounded collector, on the calling UI thread. Never changes
    // the production journal or enables its background writer.
    [ThreadStatic] private static Journal? _editorTestLog;
    [ThreadStatic] private static long _editorRepaints, _editorDescriptors,
        _editorIndications, _editorRangeLayers, _editorTintWrites;
    internal static bool EditorEnabled => Enabled || _editorTestLog is not null;
    internal static long NewEditorId() => _editorTestLog?.NextId() ?? NewId();

    internal sealed class EditorObservation : IDisposable
    {
        private readonly Journal? _previous = _editorTestLog;
        internal Journal Journal { get; } = new(4096);
        internal EditorObservation() => _editorTestLog = Journal;
        public void Dispose() => _editorTestLog = _previous;
    }

    private static void EditorWrite(EventKind kind, long id,
        long a = 0, long b = 0, long c = 0, long d = 0, long e = 0,
        long f = 0, long g = 0, long h = 0, long i = 0, long j = 0)
    {
        if (id == 0) return;
        if (_editorTestLog is Journal test)
            test.Append(new Entry(Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId,
                kind, id, a, b, c, d, e, f, g, h, i, j));
        else Write(kind, id, a, b, c, d, e, f, g, h, i, j);
    }

    internal static void EditorMilestone(long owner, EditorLife life, long related = 0,
        long detail = 0, long extra = 0)
        => EditorWrite(EventKind.EditorLife, owner, (long)life, related, detail, extra);

    internal static EditorScope BeginEditorPhase(long owner, EditorPhase phase)
    {
        if (owner == 0 || !EditorEnabled) return default;
        long id = NewEditorId();
        EditorWrite(EventKind.EditorPhaseBegin, id, owner, (long)phase);
        return new EditorScope(id, owner, phase, Stopwatch.GetTimestamp(),
            GC.GetAllocatedBytesForCurrentThread(), GC.CollectionCount(0),
            GC.CollectionCount(1), GC.CollectionCount(2), _editorRepaints, CurrentWork,
            _editorDescriptors, _editorIndications, _editorRangeLayers, _editorTintWrites);
    }

    // Synchronous scope ONLY. No scope is held over an await. GC counts
    // are process-wide and may reflect activity of other threads.
    internal readonly struct EditorScope(long id, long owner, EditorPhase phase,
        long start, long allocated, int gc0, int gc1, int gc2, long repaints,
        WorkCounts work, long descriptors, long indications, long rangeLayers, long tintWrites) : IDisposable
    {
        public void Dispose()
        {
            if (id == 0) return;
            long elapsed = Stopwatch.GetTimestamp() - start;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            EditorWrite(EventKind.EditorPhaseEnd, id, owner, (long)phase, elapsed,
                bytes, GC.CollectionCount(0) - gc0, GC.CollectionCount(1) - gc1,
                GC.CollectionCount(2) - gc2, _editorRepaints - repaints,
                _tabs - work.Tabs, _menuShells - work.MenuShells);
            EditorWrite(EventKind.EditorPhaseWork, id, _cells - work.Cells,
                _headers - work.Headers, _rebuilds - work.Rebuilds,
                _menus - work.Menus, _choices - work.Choices, _editorDescriptors - descriptors,
                _editorIndications - indications, _editorRangeLayers - rangeLayers, _editorTintWrites - tintWrites);
        }
    }

    internal static void EditorRepaint()
    {
        if (EditorEnabled) _editorRepaints++;
    }

    internal static void EditorDescriptor() { if (EditorEnabled) _editorDescriptors++; }
    internal static void EditorIndication() { if (EditorEnabled) _editorIndications++; }
    internal static void EditorRangeLayer() { if (EditorEnabled) _editorRangeLayers++; }
    internal static void EditorTintWrite() { if (EditorEnabled) _editorTintWrites++; }

    internal static void EditorProjection(long context, int rows, int segments, int channels,
        int editableSegments, int initialRow)
        => EditorWrite(EventKind.EditorProjection, context, rows, segments, channels,
            editableSegments, initialRow);

    internal static void EditorControls(long editor, int revision, int logicalRows, int channels,
        int rows, int hiddenRows, int cells, int ghosts, int headers, int strips, int topChildren)
        => EditorWrite(EventKind.EditorControls, editor, revision, logicalRows, channels,
            rows, hiddenRows, cells, ghosts, headers, strips, topChildren);

    internal static void EditorStripCounts(long editor, int revision, long tabs, long shells,
        long populated)
        => EditorWrite(EventKind.EditorStrips, editor, revision, tabs, shells, populated);

    internal static void EditorSurface(long editor, int revision, int rows, int channels,
        int bands, int anchors, int cells, int interactionCells, int labels, int effects, int textUnits)
        => EditorWrite(EventKind.EditorSurface, editor, revision, rows, channels, bands,
            anchors, cells, interactionCells, labels, effects, textUnits);

    internal static void EditorDraw(long editor, int revision, int cells, int columns, int rowHeaders,
        int segments, int separators, long tabs, long layouts, long cellCreations, long effectCreations)
        => EditorWrite(EventKind.EditorDraw, editor, revision, cells, columns, rowHeaders,
            segments, separators, tabs, layouts, cellCreations, effectCreations);

    internal static void EditorPrimitives(long editor, int revision, int fills, int rounded,
        int lines, int icons)
        => EditorWrite(EventKind.EditorPrimitives, editor, revision, fills, rounded, lines, icons);

    internal static void EditorViewport(long editor, int revision, double width, double height,
        double extentWidth, double extentHeight, double offsetX, double offsetY, bool focused,
        int row, int channel)
        => EditorWrite(EventKind.EditorViewport, editor, revision, Dip(width), Dip(height),
            Dip(extentWidth), Dip(extentHeight), Dip(offsetX), Dip(offsetY), focused ? 1 : 0, row, channel);

    private static long Dip(double value) => double.IsFinite(value) ? (long)Math.Round(value * 1000) : -1;

    // No forced collection. The GC heap/committed observations are from the
    // last GC, not current retained visual bytes. Working set is process-wide.
    internal static void EditorMemory(long owner, EditorLife boundary)
    {
        if (owner == 0 || !EditorEnabled) return;
        var info = GC.GetGCMemoryInfo();
        long workingSet;
        try { workingSet = Environment.WorkingSet; }
        catch (Exception) { workingSet = -1; }
        EditorWrite(EventKind.EditorMemory, owner, (long)boundary,
            GC.GetTotalMemory(false), info.HeapSizeBytes, info.TotalCommittedBytes,
            workingSet, GC.CollectionCount(0), GC.CollectionCount(1),
            GC.CollectionCount(2), GC.GetTotalAllocatedBytes(false));
    }
}
