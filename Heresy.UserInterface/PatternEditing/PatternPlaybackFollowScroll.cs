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
	/// the existing view if it overlaps the row, otherwise reveal its edge.
	/// Supply immediatePredecessor only for a forward-adjacent display row.
	/// Its full bounds permit continuous tracking across the bottom edge
	/// if a clamped center delta makes the successor fully visible.</summary>
	public static double FollowOffset(RowBounds next, double? previousCenter,
		double currentOffset, double viewportHeight, double extentHeight,
		bool initialF7 = false, RowBounds? immediatePredecessor = null)
	{
		if (!double.IsFinite(currentOffset)) return 0;
		if (!next.IsValid || !double.IsFinite(viewportHeight)
			|| !double.IsFinite(extentHeight) || viewportHeight <= 0 || extentHeight <= 0)
			return currentOffset;
		double viewportBottom = currentOffset + viewportHeight;
		double viewportCenter = currentOffset + viewportHeight / 2;
		double maximumOffset = Math.Max(0, extentHeight - viewportHeight);
		// Allow sub-micro-DIP floating-point rounding at an exact edge.
		// This is not a partially visible row allowance.
		const double edgeTolerance = 1e-6;
		bool FullyVisible(RowBounds row, double at)
			=> row.Top >= at - edgeTolerance
				&& row.Bottom <= at + viewportHeight + edgeTolerance;
		bool visible = FullyVisible(next, currentOffset);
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
		else if (!visible && next.Bottom > viewportBottom
			&& immediatePredecessor is { IsValid: true } prior
			&& prior.Center > viewportCenter && next.Center > prior.Center
			&& FullyVisible(prior, currentOffset))
		{
			double trackedOffset = Math.Clamp(currentOffset + next.Center - prior.Center,
				0, maximumOffset);
			// Do not recenter merely because the next adjacent row is
			// below the viewport. A discontinuous jump or an insufficient
			// clamped delta still uses ordinary centering.
			offset = FullyVisible(next, trackedOffset)
				? trackedOffset : next.Center - viewportHeight / 2;
		}
		else if (!visible || previousCenter is not double previous || !double.IsFinite(previous))
			offset = next.Center - viewportHeight / 2;
		else if (next.Center <= viewportCenter)
			offset = currentOffset;
		else if (previous <= viewportCenter)
			offset = next.Center - viewportHeight / 2;
		else
			offset = currentOffset + next.Center - previous;
		return Math.Clamp(offset, 0, maximumOffset);
	}

	/// <summary>Preserve the distance of a visible anchor from its nearest
	/// edge, or retain its centered position. Shrinking may bring an
	/// edge-relative anchor to the midpoint, but never across it before
	/// scroll-range clamping. Offscreen or absent anchors remain top-relative.
	/// Use the offset before viewport coercion, then clamp once.</summary>
	public static double ResizeOffset(double? anchorCenter, double oldOffset,
		double oldHeight, double newHeight, double extentHeight)
	{
		if (!double.IsFinite(oldOffset)) return 0;
		if (!double.IsFinite(oldHeight) || !double.IsFinite(newHeight)
			|| !double.IsFinite(extentHeight) || oldHeight <= 0
			|| newHeight <= 0 || extentHeight <= 0)
			return oldOffset;
		double offset = oldOffset;
		if (anchorCenter is double center && double.IsFinite(center))
		{
			double position = center - oldOffset;
			if (position >= 0 && position <= oldHeight)
			{
				double oldMidpoint = oldHeight / 2;
				double newMidpoint = newHeight / 2;
				// Absorb only floating-point noise around the exact midpoint.
				const double midpointTolerance = 1e-6;
				double desiredPosition =
					Math.Abs(position - oldMidpoint) <= midpointTolerance
						? newMidpoint
						: position < oldMidpoint
							? Math.Min(position, newMidpoint)
							: Math.Max(newHeight - (oldHeight - position), newMidpoint);
				offset += position - desiredPosition;
			}
		}
		// Clamping may prevent the desired anchoring; do not invent a
		// persistent anchor or try to compensate on a subsequent resize.
		return Math.Clamp(offset, 0, Math.Max(0, extentHeight - newHeight));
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
