using System;
using System.Collections.Generic;

namespace Heresy.UserInterface.PatternEditing;

public readonly record struct EffectStripLayoutItem(
	int Index,
	double X,
	double Width);

public readonly record struct EffectStripPoint(double X, double Y);

public readonly record struct EffectStripRect(
	double X,
	double Y,
	double Width,
	double Height);

/// <summary>
/// Arithmetic placement shared by the native strip and the custom surface.
/// It is independent of effect count in memory, and can seek directly to
/// the first tab intersecting a horizontal slice (including partial tabs).
/// </summary>
internal readonly record struct EffectStripPlacement(int Count, double FirstX, double Step,
    double TabWidth, double ViewportWidth, double EdgeWidth, double MaximumScroll)
{
    public EffectStripLayoutItem this[int index] => (uint)index < (uint)Count
        ? new(index, FirstX + index * Step, TabWidth)
        : throw new ArgumentOutOfRangeException(nameof(index));

    public (int Start, int End) Visible(double left, double right)
    {
        left = Math.Max(0, left);
        right = Math.Min(ViewportWidth, right);
        if (Count == 0 || !(right > left)) return default;
        if (Step == 0)
            return FirstX < right && FirstX + TabWidth > left ? (0, Count) : default;
        // A tab just touching the slice does not intersect it.
        int start = (int)Math.Clamp(Math.Floor((left - FirstX - TabWidth) / Step) + 1, 0, Count);
        int end = (int)Math.Clamp(Math.Ceiling((right - FirstX) / Step), start, Count);
        return (start, end);
    }

    // Unlike HitTab, a captured drag can finish outside either edge.
    // Clamp to the containing slot, without jumping at half-tab width.
    public int DragTarget(double x)
        => Count == 0 || Step <= 0 ? 0
            : (int)Math.Clamp(Math.Floor((x - FirstX) / Step), 0, Count - 1);

    // Tabs paint in ascending order, so overlapped compact tabs hit the
    // last (frontmost) tab. Scroll edge controls sit above every tab.
    public int HitTab(double x)
    {
        if (Count == 0 || x < 0 || x >= ViewportWidth
            || EdgeWidth > 0 && (x < EdgeWidth || x >= ViewportWidth - EdgeWidth))
            return -1;
        int index = Step == 0 ? Count - 1
            : (int)Math.Clamp(Math.Floor((x - FirstX) / Step), 0, Count - 1);
        var item = this[index];
        return x >= item.X && x < item.X + item.Width ? index : -1;
    }
}

public static class EffectStripLayout
{
	public static EffectStripLayoutItem[] Compact(
		int effectCount,
		double viewportWidth,
		double tabWidth,
		double revealWidth)
        => Items(CompactPlacement(effectCount, viewportWidth, tabWidth, revealWidth));

    internal static EffectStripPlacement CompactPlacement(int effectCount, double viewportWidth,
        double tabWidth, double revealWidth)
    {
        Validate(effectCount, viewportWidth, tabWidth);
        if (revealWidth < 0) throw new ArgumentOutOfRangeException(nameof(revealWidth));
        double width = Math.Min(tabWidth, viewportWidth);
        double step = effectCount <= 1 ? 0 : revealWidth;
        return new(effectCount, viewportWidth - width - step * (effectCount - 1), step,
            width, viewportWidth, 0, 0);
    }

    public static EffectStripLayoutItem[] Expanded(int effectCount, double viewportWidth,
        double tabWidth, double edgeControlWidth, double scrollOffset)
        => Items(ExpandedPlacement(effectCount, viewportWidth, tabWidth, edgeControlWidth, scrollOffset));

    internal static EffectStripPlacement ExpandedPlacement(int effectCount, double viewportWidth,
        double tabWidth, double edgeControlWidth, double scrollOffset)
    {
        double maxScroll = GetMaximumExpandedScroll(effectCount, viewportWidth, tabWidth, edgeControlWidth);
        double edge = maxScroll > 0 ? Math.Min(edgeControlWidth, viewportWidth / 2) : 0;
        double firstX = maxScroll > 0 ? edge : Math.Max(0, viewportWidth - effectCount * tabWidth);
        return new(effectCount, firstX - Math.Clamp(scrollOffset, 0, maxScroll), tabWidth,
            tabWidth, viewportWidth, edge, maxScroll);
    }

    private static EffectStripLayoutItem[] Items(EffectStripPlacement placement)
    {
        if (placement.Count == 0) return [];
        var result = new EffectStripLayoutItem[placement.Count];
        for (int i = 0; i < result.Length; i++) result[i] = placement[i];
        return result;
    }

	public static double GetMaximumExpandedScroll(
		int effectCount,
		double viewportWidth,
		double tabWidth,
		double edgeControlWidth)
	{
		Validate(effectCount, viewportWidth, tabWidth);
		if (edgeControlWidth < 0)
			throw new ArgumentOutOfRangeException(nameof(edgeControlWidth));
		if (effectCount == 0)
			return 0;

		double total = effectCount * tabWidth;
		if (total <= viewportWidth)
			return 0;

		double innerWidth =
			Math.Max(0, viewportWidth - (2 * edgeControlWidth));
		return Math.Max(0, total - innerWidth);
	}

	public static bool ShouldCollapseForPointer(
		EffectStripRect rowBounds,
		EffectStripPoint pointer,
		double rowHeight,
		double distanceInRowHeights)
	{
		if (rowHeight <= 0)
			throw new ArgumentOutOfRangeException(nameof(rowHeight));
		if (distanceInRowHeights < 0)
			throw new ArgumentOutOfRangeException(nameof(distanceInRowHeights));

		double margin = rowHeight * distanceInRowHeights;
		double left = rowBounds.X - margin;
		double right = rowBounds.X + rowBounds.Width + margin;
		double top = rowBounds.Y - margin;
		double bottom = rowBounds.Y + rowBounds.Height + margin;
		return pointer.X < left
			|| pointer.X > right
			|| pointer.Y < top
			|| pointer.Y > bottom;
	}

	private static void Validate(
		int effectCount,
		double viewportWidth,
		double tabWidth)
	{
		if (effectCount < 0)
			throw new ArgumentOutOfRangeException(nameof(effectCount));
		if (!(viewportWidth > 0))
			throw new ArgumentOutOfRangeException(nameof(viewportWidth));
		if (!(tabWidth > 0))
			throw new ArgumentOutOfRangeException(nameof(tabWidth));
	}
}
