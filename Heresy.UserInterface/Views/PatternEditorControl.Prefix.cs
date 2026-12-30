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
	// A routed control keeps its occurrence and authored row for its whole
	// lifetime. Only the visible display index changes when a prefix opens.
	private sealed class RealizedRowAddress(PatternEditorRow row, int displayRow)
	{
		public PatternEditorRow Row { get; } = row;
		public int DisplayRow { get; set; } = displayRow;
	}

	private sealed record PrefixLayout(Grid Prefix, Line Separator);
	private readonly Dictionary<int, RealizedRowAddress> _realizedRows = [];
	private readonly Dictionary<int, PrefixLayout> _prefixLayouts = [];
	private int _nextHiddenRow;
	internal TimeSpan LastPrefixRevealTimeForTesting { get; private set; }

	private void AddRealizedRow(Grid grid, int gridRow, int channelCount,
		int displayRow, PatternEditorRow row)
	{
		RealizedRowAddress address = new(row, displayRow);
		_realizedRows.Add(displayRow, address);
		grid.RowDefinitions.Add(new RowDefinition(new GridLength(RowHeight)));
		IBrush? background = GetDisplayRowBackground(displayRow, row.Pattern, row.PatternRow);
		AddPlaybackRowHeader(grid, displayRow, row.PatternRow, gridRow, background);
		for (int channel = 0; channel < channelCount; channel++)
		{
			Border cell = channel < row.Pattern.ChannelCount
				? BuildCell(address, row, channel, background)
				: BuildUnavailableCell(background);
			if (channel >= row.Pattern.ChannelCount)
				_unavailableCells[(displayRow, channel)] = cell;
			Grid.SetRow(cell, gridRow);
			Grid.SetColumn(cell, channel + 1);
			grid.Children.Add(cell);
		}
	}

	private static Grid MakeSegmentRows(int channelCount)
	{
		Grid grid = new() { ClipToBounds = true };
		grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(RowHeaderWidth)));
		for (int channel = 0; channel < channelCount; channel++)
			grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(CellWidth)));
		return grid;
	}

	private static void AddSegmentPart(Grid parent, Control child, int channelCount, ref int gridRow)
	{
		parent.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
		Grid.SetRow(child, gridRow++);
		Grid.SetColumnSpan(child, channelCount + 1);
		parent.Children.Add(child);
	}

	private void AddPrefixAndSuffix(Grid grid, PatternEditorSegment segment, int order,
		int channelCount, ref int gridRow)
	{
		var pattern = segment.Pattern!;
		bool revealed = segment.VisibleStartRow == 0;
		Grid prefix = MakeSegmentRows(channelCount);
		prefix.Height = revealed ? double.NaN : 0;
		prefix.IsVisible = revealed;
		prefix.IsHitTestVisible = revealed;
		prefix.IsEnabled = revealed;
		for (int row = 0; row < segment.StartRow; row++)
		{
			int displayRow = revealed ? segment.FirstDisplayRow + row : --_nextHiddenRow;
			AddRealizedRow(prefix, row, channelCount, displayRow,
				new PatternEditorRow(pattern, row, order, row == 0));
		}
		// A separate two-DIP separator marks the normal entry point without
		// giving it a fictitious authored row or changing normal row height.
		Line separator = new()
		{
			StartPoint = new Point(0, 1), EndPoint = new Point(RowHeaderWidth + channelCount * CellWidth, 1),
			Stroke = Brushes.Gray, StrokeThickness = 2, StrokeDashArray = new() { 3, 2 },
			Height = 2, Stretch = Stretch.None, IsVisible = revealed, IsHitTestVisible = false,
		};
		Grid suffix = MakeSegmentRows(channelCount);
		for (int row = segment.StartRow; row < pattern.RowCount; row++)
		{
			int displayRow = segment.FirstDisplayRow + row - segment.VisibleStartRow;
			AddRealizedRow(suffix, row - segment.StartRow, channelCount, displayRow, _context.GetRow(displayRow));
		}
		AddSegmentPart(grid, prefix, channelCount, ref gridRow);
		AddSegmentPart(grid, separator, channelCount, ref gridRow);
		AddSegmentPart(grid, suffix, channelCount, ref gridRow);
		_prefixLayouts.Add(order, new(prefix, separator));
	}

	private bool RevealRecordingPrefix(ObjectId pattern, int row, ObjectId? sequence, int? order)
	{
		if (IsDrawingSurfaceInstalled) return RevealDrawingPrefix(pattern, row, sequence, order);
		if (order is not int index || !_prefixLayouts.TryGetValue(index, out var layout)
			|| layout.Prefix.IsVisible)
			return false;
		using var diagnosticPrefix = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.PrefixReveal);
		long started = Stopwatch.GetTimestamp();
		if (!_context.RevealPrefix(pattern, row, sequence, order))
			return false;
		_logicalTargetGeneration++;
		RetireDrawingSurface();

		// Every map is keyed by the same display index. Translate them as
		// one transaction; hidden rows belonging to other occurrences remain
		// at their unique negative keys.
		var projected = _context.Rows.Select((r, i) => (Row: r, Index: i))
			.ToDictionary(x => (x.Row.Pattern.Id, x.Row.SequenceEntryIndex, x.Row.PatternRow), x => x.Index);
		var indices = new Dictionary<int, int>(_realizedRows.Count);
		foreach (var (old, address) in _realizedRows)
		{
			var r = address.Row;
			indices.Add(old, projected.TryGetValue((r.Pattern.Id, r.SequenceEntryIndex, r.PatternRow),
				out int visible) ? visible : old);
		}

		// No callbacks run against intermediate indices. Popups that capture
		// visible coordinates and provisional volume input are retired first.
		RetireEffectMenus();
		InvalidateVisualBaseline();
		_sourceFlyout?.Hide();
		_volumeInput.Reset();
		_volumePreviewAddress = null;
		CollapseVisualEffects(collapseCursor: true);
		_cursor.SetPosition(indices[_cursor.Row], _cursor.Channel, _cursor.Field);
		if (_selection.Start is { } start) _selection.SetStart(indices[start.Row], start.Channel);
		if (_selection.End is { } end) _selection.SetEnd(indices[end.Row], end.Channel);
		if (_lastFollowedDisplayRow is int followed) _lastFollowedDisplayRow = indices[followed];

		RekeyCells(_cellBorders, indices);
		RekeyCells(_unavailableCells, indices);
		RekeyCells(_cellTintLayers, indices);
		RekeyCells(_rangeOverlayLayers, indices);
		RekeyCells(_noteFields, indices);
		RekeyCells(_noteTexts, indices);
		RekeyCells(_octaveFields, indices);
		RekeyCells(_octaveTexts, indices);
		RekeyCells(_noteSuffixTexts, indices);
		RekeyCells(_sourceFields, indices);
		RekeyCells(_sourceTexts, indices);
		RekeyCells(_sourceNameBadges, indices);
		RekeyCells(_volumeFields, indices);
		RekeyCells(_volumeTexts, indices);
		RekeyCells(_effectStrips, indices);
		RekeyRows(_rowHeaders, indices);
		foreach (var (old, address) in _realizedRows) address.DisplayRow = indices[old];
		RekeyRows(_realizedRows, indices);

		// Newly visible cells may have changed while concealed (linked
		// occurrences share data). Update their existing controls in place.
		_flattenedRanges = FlattenedSourceRangeProjection.Analyze(_workspace.Document, _context);
		_sourceTints = _flattenedRanges.ApplyConflictTints(
			PatternSourceTintResolver.Analyze(_workspace.Document, _context));
		RefreshFlattenedIndications();
		foreach (var (address, layer) in _cellTintLayers)
			layer.Background = GetSourceTintBrush(address.Row, address.Channel);
		foreach (var (address, layer) in _rangeOverlayLayers)
			PopulateRangeOverlays(layer, _flattenedRanges, address);
		foreach (var (old, current) in indices)
			if (old < 0 && current >= 0)
				for (int channel = 0; channel < _context.GetRow(current).Pattern.ChannelCount; channel++)
					RefreshCell(current, channel);
		RemapPlaybackDisplayRows();
		layout.Prefix.Height = double.NaN;
		layout.Prefix.IsEnabled = layout.Prefix.IsHitTestVisible = layout.Prefix.IsVisible = true;
		layout.Separator.IsVisible = true;
		InvalidateVisualBaseline();
		RefreshCursorVisuals();
		// Resolve geometry before the caller focuses/presents its actual row.
		_patternGrid?.InvalidateMeasure();
		TopLevel.GetTopLevel(this)?.UpdateLayout();
		LastPrefixRevealTimeForTesting = Stopwatch.GetElapsedTime(started);
		ObserveRealization();
		return true;
	}

	// Prefix reveal changes the logical projection, not the native tree.
	// Preserve cursor, selection and followed occurrence by authored identity.
	private bool RevealDrawingPrefix(ObjectId pattern, int row, ObjectId? sequence, int? order)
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

	private static void RekeyCells<T>(Dictionary<(int Row, int Channel), T> map,
		Dictionary<int, int> indices)
	{
		var old = map.ToArray();
		map.Clear();
		foreach (var (address, value) in old) map.Add((indices[address.Row], address.Channel), value);
	}

	private static void RekeyRows<T>(Dictionary<int, T> map, Dictionary<int, int> indices)
	{
		var old = map.ToArray();
		map.Clear();
		foreach (var (row, value) in old) map.Add(indices[row], value);
	}

	internal Border RealizedOccurrenceCellForTesting(int order, int row, int channel)
		=> _cellBorders[(_realizedRows.Values.Single(a =>
			a.Row.SequenceEntryIndex == order && a.Row.PatternRow == row).DisplayRow, channel)];
	internal bool PrefixVisibleForTesting(int order) => _prefixLayouts[order].Prefix.IsVisible;
}
