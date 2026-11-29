using System;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>Minimum movement to expose a changed range. When it cannot
/// fit, anchor its preferred edge (bottom vertically, left horizontally).
/// The result is independent of Undo/Redo direction and focus order.</summary>
public static class PatternHistoryViewport
{
    public static double Offset(double start, double end, double current,
        double viewport, double extent, bool preferEnd)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end)
            || !double.IsFinite(current) || !double.IsFinite(viewport)
            || !double.IsFinite(extent) || viewport <= 0 || end < start)
            return current;

        double requested = end - start > viewport
            ? preferEnd ? end - viewport : start
            : Math.Clamp(current, end - viewport, start);
        return Math.Clamp(requested, 0, Math.Max(0, extent - viewport));
    }
}
