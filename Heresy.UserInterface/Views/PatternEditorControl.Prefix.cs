using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.Core.Objects;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
	internal TimeSpan LastPrefixRevealTimeForTesting { get; private set; }

	// Prefix reveal changes the logical projection, not the native tree.
	// Preserve cursor, selection and followed occurrence by authored identity.
	private bool RevealRecordingPrefix(ObjectId pattern, int row, ObjectId? sequence, int? order)
	{
		if (_drawingSurface is not { } surface || _drawingPainter is not { } painter) return false;
		using var diagnosticPrefix = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.PrefixReveal);
		long started = Stopwatch.GetTimestamp();
		PatternEditorRow? Before(int display) => (uint)display < (uint)_context.Rows.Count ? _context.GetRow(display) : null;
		var cursor = Before(_cursor.Row);
		var start = _selection.Start;
		var end = _selection.End;
		var startRow = start is { } a ? Before(a.Row) : null;
		var endRow = end is { } b ? Before(b.Row) : null;
		var followedRow = _lastFollowedDisplayRow is int f ? Before(f) : null;
		if (!_context.RevealPrefix(pattern, row, sequence, order)) return false;
		_logicalTargetGeneration++;
		RetireSurfaceInteractions(surface);
		_volumeInput.Reset();
		_volumePreviewAddress = null;
		CollapseVisualEffects(collapseCursor: true);
		int? After(PatternEditorRow? old)
		{
			if (old is null) return null;
			foreach (int display in _context.FindDisplayRows(old.Pattern, old.PatternRow))
				if (_context.GetRow(display).SequenceEntryIndex == old.SequenceEntryIndex) return display;
			return null;
		}
		if (After(cursor) is int next) _cursor.SetPosition(next, _cursor.Channel, _cursor.Field);
		if (start is { } startAddress && After(startRow) is int startDisplay)
			_selection.SetStart(startDisplay, startAddress.Channel);
		if (end is { } endAddress && After(endRow) is int endDisplay)
			_selection.SetEnd(endDisplay, endAddress.Channel);
		_lastFollowedDisplayRow = After(followedRow);
		_flattenedRanges = FlattenedSourceRangeProjection.Analyze(_workspace.Document, _context);
		_sourceTints = _flattenedRanges.ApplyConflictTints(
			PatternSourceTintResolver.Analyze(_workspace.Document, _context));
		RefreshFlattenedIndications();
		RemapPlaybackDisplayRows();
		surface.ReplaceGeometry(painter.CreateHeaders(IsDrawingScriptSegment));
		InvalidateVisualBaseline();
		RefreshCursorVisuals();
		TopLevel.GetTopLevel(this)?.UpdateLayout();
		LastPrefixRevealTimeForTesting = Stopwatch.GetElapsedTime(started);
		ObserveRealization();
		return true;
	}

	internal bool PrefixVisibleForTesting(int order) => _context.Segments.Single(s => s.SequenceEntryIndex == order).VisibleStartRow == 0;
}
