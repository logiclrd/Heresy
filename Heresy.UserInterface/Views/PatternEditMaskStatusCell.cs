using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

using Heresy.Core.Objects;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Miniature, fixed-text tracker-cell depiction of the current edit mask.
/// The field bits only affect opacity; no song cell values are displayed.
/// </summary>
public sealed class PatternEditMaskStatusCell : Border
{
	// At 14 DIP font size, the complete 16-DIP right gutter is comfortably
	// larger than one en, and it is measured even when the toolbar scrolls.
	public const double RightGutter = 16;
	public const double DisabledOpacity = 0.6;
	public const double EnabledOpacity = 1.0;

	public event Action<PatternCellField>? FieldClicked;

	public TextBlock NoteSegment { get; } = Segment("C-5");
	public TextBlock SourceSegment { get; } = Segment("src");
	public TextBlock VolumeSegment { get; } = Segment("48");
	public TextBlock EffectSegment { get; } = Segment("...");

	public PatternEditMaskStatusCell()
	{
		uint argb = SongSourceColour.FromHue(280);
		Background = new SolidColorBrush(Color.FromArgb(
			(byte)(argb >> 24), (byte)(argb >> 16),
			(byte)(argb >> 8), (byte)argb));
		Padding = new Thickness(5, 2);
		Margin = new Thickness(0, 0, RightGutter, 0);
		VerticalAlignment = VerticalAlignment.Center;
		IsHitTestVisible = true;

		StackPanel cell = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			VerticalAlignment = VerticalAlignment.Center,
		};
		cell.Children.Add(NoteSegment);
		cell.Children.Add(SourceSegment);
		cell.Children.Add(VolumeSegment);
		cell.Children.Add(EffectSegment);
		Child = cell;
		AddHandler(InputElement.PointerPressedEvent, OnMaskPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
		SetMask(PatternEditMask.Default);
	}

	private void OnMaskPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		// The colored parent owns hit testing, including the blank
		// portions of each text segment. Text glyph hit testing can
		// otherwise send the gesture to their parent.
		PatternCellField? field = Contains(NoteSegment) ? PatternCellField.Note
			: Contains(SourceSegment) ? PatternCellField.Source
			: Contains(VolumeSegment) ? PatternCellField.Volume : null;
		if (field is { } chosen)
		{
			FieldClicked?.Invoke(chosen);
			e.Handled = true;
		}

		bool Contains(TextBlock part)
		{
			var point = e.GetPosition(part);
			return new Rect(part.Bounds.Size).Contains(point);
		}
	}

	public void SetMask(PatternEditMask mask)
	{
		NoteSegment.Opacity = OpacityFor(mask, PatternEditMask.Note);
		SourceSegment.Opacity = OpacityFor(mask, PatternEditMask.Source);
		VolumeSegment.Opacity = OpacityFor(mask, PatternEditMask.Volume);
		// The effect portion is a fixed visual example, never a mask bit.
		EffectSegment.Opacity = DisabledOpacity;
	}

	private static double OpacityFor(PatternEditMask mask, PatternEditMask bit)
		=> (mask & bit) != 0 ? EnabledOpacity : DisabledOpacity;

	private static TextBlock Segment(string text)
		=> new()
		{
			Text = text,
			FontSize = 14,
			VerticalAlignment = VerticalAlignment.Center,
		};
}
