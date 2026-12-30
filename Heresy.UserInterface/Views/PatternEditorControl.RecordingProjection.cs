using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
	private readonly Dictionary<int, ScriptOccurrenceDisplay> _scriptRecordingDisplays = [];

	// No fabricated tracker cells: the placeholder has exactly four
	// ordinary row heights, and the icon is native vector geometry.
	private sealed class ScriptOccurrenceDisplay
	{
		private static readonly Geometry StopShape = Geometry.Parse("M 0 0 L 12 0 L 12 12 L 0 12 Z");
		private static readonly Geometry PauseShape = Geometry.Parse("M 0 0 L 4 0 L 4 12 L 0 12 Z M 8 0 L 12 0 L 12 12 L 8 12 Z");
		private static readonly Geometry PlayShape = Geometry.Parse("M 0 0 L 12 6 L 0 12 Z");
		public readonly Border Control;
		public readonly Border IdentityRow;
		public readonly ObjectId PatternId;
		private readonly Path _icon = new() { Width = 16, Height = 16, Stretch = Stretch.Uniform,
			VerticalAlignment = VerticalAlignment.Center };
		public TextBlock Progress { get; } = new() { VerticalAlignment = VerticalAlignment.Center };

		public ScriptOccurrenceDisplay(ObjectId patternId, string text)
		{
			PatternId = patternId;
			var content = new Grid();
			for (int row = 0; row < 4; row++)
				content.RowDefinitions.Add(new RowDefinition(new GridLength(RowHeight)));
			var label = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold,
				VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
			// Keep the title's existing text inset inside a full-width
			// row, so its playback background lines up with Data rows.
			IdentityRow = new Border { Child = label, Padding = new Thickness(6, 0) };
			Grid.SetRow(IdentityRow, 1);
			content.Children.Add(IdentityRow);
			var indicator = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
				Margin = new Thickness(6, 0) };
			indicator.Children.Add(_icon);
			indicator.Children.Add(Progress);
			Grid.SetRow(indicator, 2);
			content.Children.Add(indicator);
			Control = new Border { BorderBrush = Brushes.Gray,
				BorderThickness = new Thickness(0, 1, 0, 1),
				Height = 4 * RowHeight, ClipToBounds = true, Child = content };
			Update(false, null, null, default);
		}

		public void Update(bool moving, int? row, int? count, Color rowHighlight)
		{
			if (moving && row.HasValue)
			{
				if (IdentityRow.Background is not ISolidColorBrush existing || existing.Color != rowHighlight)
					IdentityRow.Background = new SolidColorBrush(rowHighlight);
			}
			else IdentityRow.Background = Brushes.Transparent;
			_icon.Data = !moving ? StopShape : row.HasValue ? PlayShape : PauseShape;
			_icon.Fill = moving && row.HasValue ? Brushes.Green : Brushes.Black;
			Progress.Foreground = Brushes.Green;
			Progress.Text = moving && row is int playing
				? $"Row: {playing + 1} / {count}" : "";
		}
	}

	private bool AddScriptRecordingHeader(Grid grid, PatternEditorSegment segment, int row, int span)
	{
		if (segment.SequenceEntryIndex is not int index || segment.Pattern is not null
			|| !_workspace.Document.TryGet(segment.PatternId, out var value)
			|| value is not ScriptPatternDefinition)
			return false;
		var display = new ScriptOccurrenceDisplay(segment.PatternId, SegmentHeaderText(segment));
		_scriptRecordingDisplays[index] = display;
		Grid.SetRow(display.Control, row);
		Grid.SetColumn(display.Control, 0);
		Grid.SetColumnSpan(display.Control, span);
		grid.Children.Add(display.Control);
		return true;
	}

	private void RefreshScriptRecordingDisplays()
	{
		InvalidateDrawingPresentation();
		foreach (var (order, display) in _scriptRecordingDisplays)
		{
			RootRowVisit? current = _presentedRecordingVisit is { IsDataPattern: false } visit
				&& visit.SequenceId == _context.SequenceId && visit.SequenceEntryIndex == order
				&& visit.PatternId == display.PatternId ? visit : null;
			if (_inputMode.Mode == PatternInputMode.PlayOnly
				&& _playbackPosition is { ScriptRowCount: int count } ordinary
				&& ordinary.SequenceId == _context.SequenceId && ordinary.SequenceEntryIndex == order
				&& ordinary.PatternId == display.PatternId)
				display.Update(true, ordinary.PatternRow, count, _configuration.PatternPlaybackRowHighlight);
			else display.Update(!_inputMode.IsResting, current?.Row, current?.RowCount,
				_configuration.PatternPlaybackRowHighlight);
		}
	}

	internal string ScriptProgressForTesting(int sequenceEntryIndex)
		=> _scriptRecordingDisplays[sequenceEntryIndex].Progress.Text ?? "";
	internal Border ScriptIdentityRowForTesting(int sequenceEntryIndex)
		=> _scriptRecordingDisplays[sequenceEntryIndex].IdentityRow;
}
