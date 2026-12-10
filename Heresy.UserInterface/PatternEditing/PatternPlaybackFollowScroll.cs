using System;
using System.Collections.Generic;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Framework-independent scroll math for playback-follow. Coordinates are
/// obtained from laid-out row-header visuals so sequence separators of
/// arbitrary height do not distort the centered playback position.
/// </summary>
public static class PatternPlaybackFollowScroll
{
	public static double CenteredOffset(
		double rowCenter,
		double viewportHeight,
		double extentHeight)
	{
		if (!double.IsFinite(rowCenter)
			|| !double.IsFinite(viewportHeight)
			|| !double.IsFinite(extentHeight)
			|| viewportHeight <= 0
			|| extentHeight <= 0)
		{
			return 0;
		}

		return Math.Clamp(
			rowCenter - viewportHeight / 2,
			0,
			Math.Max(0, extentHeight - viewportHeight));
	}

	/// <summary>Actual content-space bounds, including any intervening
	/// Sequence separator heights.</summary>
	public readonly record struct RowBounds(double Top, double Bottom)
	{
		public double Center => Top + (Bottom - Top) / 2;
		public bool IsValid => double.IsFinite(Top) && double.IsFinite(Bottom)
			&& Bottom > Top && double.IsFinite(Bottom - Top);
	}

	/// <summary>Compute the next vertical offset from pre-scroll geometry.
	/// With no previous row, retain the ordinary first-highlight centering.
	/// Initial F7 reveals the selected row by the minimum distance instead.
	/// An oversized row is centered for ordinary following; for F7, keep
	/// the existing view if it overlaps the row, otherwise reveal its edge.</summary>
	public static double FollowOffset(RowBounds next, double? previousCenter,
		double currentOffset, double viewportHeight, double extentHeight,
		bool initialF7 = false)
	{
		if (!double.IsFinite(currentOffset)) return 0;
		if (!next.IsValid || !double.IsFinite(viewportHeight)
			|| !double.IsFinite(extentHeight) || viewportHeight <= 0 || extentHeight <= 0)
			return currentOffset;
		double viewportBottom = currentOffset + viewportHeight;
		double viewportCenter = currentOffset + viewportHeight / 2;
		bool visible = next.Top >= currentOffset && next.Bottom <= viewportBottom;
		double offset;
		if (initialF7)
		{
			if (next.Bottom - next.Top > viewportHeight)
				offset = next.Bottom <= currentOffset ? next.Bottom - viewportHeight
					: next.Top >= viewportBottom ? next.Top : currentOffset;
			else if (next.Top < currentOffset) offset = next.Top;
			else if (next.Bottom > viewportBottom) offset = next.Bottom - viewportHeight;
			else offset = currentOffset;
		}
		else if (!visible || previousCenter is not double previous || !double.IsFinite(previous))
			offset = next.Center - viewportHeight / 2;
		else if (next.Center <= viewportCenter)
			offset = currentOffset;
		else if (previous <= viewportCenter)
			offset = next.Center - viewportHeight / 2;
		else
			offset = currentOffset + next.Center - previous;
		return Math.Clamp(offset, 0, Math.Max(0, extentHeight - viewportHeight));
	}

	/// <summary>
	/// A standalone Pattern can occur more than once in a Sequence view.
	/// Highlight all matching rows, but follow the one nearest the current
	/// viewport center so playback does not leap between occurrences.
	/// </summary>
	public static int? NearestDisplayRow(
		IEnumerable<(int DisplayRow, double CenterY)> candidates,
		double viewportCenter)
	{
		ArgumentNullException.ThrowIfNull(candidates);
		int? nearest = null;
		double distance = double.PositiveInfinity;
		foreach ((int displayRow, double centerY) in candidates)
		{
			if (!double.IsFinite(centerY))
				continue;
			double candidateDistance = Math.Abs(centerY - viewportCenter);
			if (candidateDistance < distance)
			{
				distance = candidateDistance;
				nearest = displayRow;
			}
		}
		return nearest;
	}
}
