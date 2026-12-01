using System;

using Avalonia;
using Avalonia.Controls;

namespace Heresy.UserInterface.Views;

/// <summary>Preserve the ordinary equal-pane division when a temporary
/// full-width row is docked outside the document host. Only the lower
/// panes surrender the reserved height. Recompute from the current
/// available height (including any docked scope) on every resize.</summary>
public sealed class DocumentPaneGrid : Grid
{
	private double _reservedBottomHeight;

	public double ReservedBottomHeight
	{
		get => _reservedBottomHeight;
		set
		{
			if (_reservedBottomHeight == value)
				return;
			_reservedBottomHeight = value;
			InvalidateMeasure();
		}
	}

	protected override Size MeasureOverride(Size availableSize)
	{
		if (RowDefinitions.Count == 2)
		{
			GridLength top = ReservedBottomHeight > 0 && double.IsFinite(availableSize.Height)
				? new GridLength(Math.Min(availableSize.Height,
					(availableSize.Height + ReservedBottomHeight) / 2))
				: new GridLength(1, GridUnitType.Star);
			if (RowDefinitions[0].Height != top)
				RowDefinitions[0].Height = top;
		}
		return base.MeasureOverride(availableSize);
	}
}
