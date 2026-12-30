using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.Views;

/// <summary>Compact and expanded strip draw and hit geometry. No tabs,
/// menus, controls or full-stack descriptor arrays are created here.
/// The optional active native interaction peer can use the same placement
/// and selection logic, including the scroll-edge and drag-target rules.</summary>
internal sealed class PatternGridEffectPainter
{
    private static readonly Pen NormalPen = new(PatternEffectStripControl.UnselectedTabBrush, 1);
    private static readonly Pen SelectedPen = new(Brushes.White, 2);
    private static readonly Pen UnfocusedPen = new(Brushes.Gray, 2);
    private static readonly Pen EmptyPen = new(Brushes.White, 1);
    private static readonly Pen EmptyUnfocusedPen = new(Brushes.Gray, 1);
    private static readonly Pen DragPen = new(Brushes.White, 2, new DashStyle(new double[] { 1, 2 }, 0));
    private static readonly IBrush EdgeBrush = new SolidColorBrush(Color.FromArgb(210, 35, 35, 35));

    private readonly PatternGridTextCache _text;
    private readonly PatternGridTextCache.Style _tabStyle, _edgeStyle;
    private readonly record struct Descriptor(PatternEffectViewModel View, string CommandText, string ParameterText);
    private readonly Dictionary<PatternEffect, Descriptor> _descriptors = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PatternEffect> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly List<PatternEffect> _retire = new();
    internal int RetainedDescriptors => _descriptors.Count;
    internal long DescriptorCreations { get; private set; }
    internal long TabSubmissions { get; private set; }

    public PatternGridEffectPainter(PatternGridTextCache text, PatternGridTextCache.Style style)
    {
        _text = text;
        _tabStyle = style with { FontSize = 11, Foreground = Brushes.White };
        _edgeStyle = style with { Typeface = new Typeface(style.Typeface.FontFamily,
            style.Typeface.Style, FontWeight.Bold, style.Typeface.Stretch), Foreground = Brushes.White };
    }

    public void BeginCollection() => _visited.Clear();

    public void EndCollection()
    {
        _retire.Clear();
        foreach (var effect in _descriptors.Keys)
            if (!_visited.Contains(effect)) _retire.Add(effect);
        foreach (var effect in _retire) _descriptors.Remove(effect);
        _retire.Clear();
    }

    public void Clear()
    {
        _descriptors.Clear();
        _visited.Clear();
        _retire.Clear();
    }

    private Descriptor Describe(PatternEffect effect)
    {
        _visited.Add(effect);
        if (_descriptors.TryGetValue(effect, out var descriptor)) return descriptor;
        var view = PatternEffectViewModel.Create(effect);
        descriptor = new(view, view.Command?.ToString() ?? string.Empty,
            view.Parameter?.ToString("X2", CultureInfo.InvariantCulture) ?? string.Empty);
        _descriptors.Add(effect, descriptor);
        DescriptorCreations++;
        return descriptor;
    }

    public void Invalidate(PatternEffect effect) => _descriptors.Remove(effect);

    public static Rect Bounds(Rect cell, bool expanded)
    {
        Rect content = PatternGridDraw.Inset(cell, PatternGridCellGeometry.Inset);
        return expanded ? content : new Rect(content.Right - PatternGridCellGeometry.EffectWidth,
            content.Y, PatternGridCellGeometry.EffectWidth, content.Height);
    }

    public static EffectStripPlacement Placement(int count, double width, bool expanded, double scrollOffset)
        => expanded ? EffectStripLayout.ExpandedPlacement(count, width, PatternEffectStripControl.TabWidth,
            PatternEffectStripControl.EdgeWidth, scrollOffset)
            : EffectStripLayout.CompactPlacement(count, width, PatternEffectStripControl.TabWidth,
            PatternEffectStripControl.RevealWidth);

    public static (int Index, ExpandedEffectField Field, int EdgeDirection) Hit(
        IReadOnlyList<PatternEffect> effects, Rect strip, Point point, bool expanded, double scrollOffset)
    {
        if (point.X < strip.Left || point.X >= strip.Right || point.Y < strip.Top || point.Y >= strip.Bottom)
            return (-1, default, 0);
        var layout = Placement(effects.Count, strip.Width, expanded, scrollOffset);
        double x = point.X - strip.X;
        if (layout.EdgeWidth > 0)
        {
            if (x < layout.EdgeWidth) return (-1, default, -1);
            if (x >= layout.ViewportWidth - layout.EdgeWidth) return (-1, default, 1);
        }
        if (point.Y < strip.Top + 1 || point.Y >= strip.Bottom - 1) return (-1, default, 0);
        int index = layout.HitTab(x);
        if (index < 0) return (-1, default, 0);
        var tab = layout[index];
        var field = !PatternEffectCodec.IsTrackerStyle(effects[index]) ? ExpandedEffectField.Native
            : x - tab.X < Math.Min(20, tab.Width * 0.4) ? ExpandedEffectField.Command : ExpandedEffectField.Parameter;
        return (index, field, 0);
    }

    public void Draw(DrawingContext context, IReadOnlyList<PatternEffect> effects, Rect cell, Rect visible,
        EffectStripDecoration selection, double scrollOffset, int dragSourceIndex = -1)
    {
        Rect strip = Bounds(cell, selection.Expanded);
        Rect clip = strip.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        var placement = Placement(effects.Count, strip.Width, selection.Expanded, scrollOffset);
        var cursorBrush = selection.Focused ? Brushes.White : Brushes.Gray;
        double tabHeight = strip.Height - 2;
        if (effects.Count == 0)
        {
            if (!selection.HasEffectField) return;
            Rect empty = new(strip.Right - Math.Min(PatternEffectStripControl.TabWidth, strip.Width),
                strip.Top + 1, Math.Min(PatternEffectStripControl.TabWidth, strip.Width), tabHeight);
            if (empty.Intersect(clip).Width <= 0 || empty.Intersect(clip).Height <= 0) return;
            using var opacity = context.PushOpacity(0.65);
            PatternGridDraw.Rounded(context, null, selection.Focused ? EmptyPen : EmptyUnfocusedPen, empty, clip, 3);
            DrawEmptySegment(ExpandedEffectField.Command, new Rect(empty.X + 1, empty.Y + 1, 20, empty.Height - 2));
            DrawEmptySegment(ExpandedEffectField.Parameter,
                new Rect(empty.X + 21, empty.Y + 1, Math.Max(0, empty.Width - 22), empty.Height - 2));
            return;
        }

        void DrawEmptySegment(ExpandedEffectField field, Rect segment)
        {
            if (selection.EmptySegment(field)) PatternGridDraw.Border(context, cursorBrush, segment, clip, new Thickness(2));
        }

        // Work is proportional to intersecting tabs, not stack count.
        var (start, end) = placement.Visible(clip.Left - strip.Left, clip.Right - strip.Left);
        for (int index = start; index < end; index++)
        {
            var item = placement[index];
            Rect tab = new(strip.Left + item.X, strip.Top + 1, item.Width, tabHeight);
            Rect tabClip = tab.Intersect(clip);
            if (tabClip.Width <= 0 || tabClip.Height <= 0) continue;
            var descriptor = Describe(effects[index]);
            var effect = descriptor.View;
            bool whole = selection.WholeTab(effects.Count, index, effect.IsTrackerStyle);
            IPen pen = whole ? selection.Focused ? SelectedPen : UnfocusedPen : NormalPen;
            if (!PatternGridDraw.Rounded(context, PatternEffectStripControl.BrushFor(effect.ColorKey), pen, tab, tabClip, 3))
                continue;
            TabSubmissions++;
            Rect inside = PatternGridDraw.Inset(tab, pen.Thickness);
            if (effect.IsTrackerStyle)
            {
                double commandWidth = Math.Min(inside.Width, Math.Min(20, item.Width * 0.4));
                DrawSegment(descriptor.CommandText, ExpandedEffectField.Command,
                    new Rect(inside.X, inside.Y, commandWidth, inside.Height));
                DrawSegment(descriptor.ParameterText, ExpandedEffectField.Parameter, new Rect(inside.X + commandWidth, inside.Y,
                        inside.Width - commandWidth, inside.Height));
            }
            else
            {
                Rect label = new(inside.X + 3, inside.Y, Math.Max(0, inside.Width - 6), inside.Height);
                _text.DrawInRect(context, effect.CompactText, _tabStyle, label, tabClip,
                    TextAlignment.Center, TextTrimming.CharacterEllipsis);
            }

            void DrawSegment(string text, ExpandedEffectField field, Rect bounds)
            {
                bool selected = selection.Segment(effects.Count, index, field);
                if (selected)
                    PatternGridDraw.Border(context, cursorBrush, bounds, tabClip, new Thickness(2));
                Rect label = selected ? PatternGridDraw.Inset(bounds, 2) : bounds;
                _text.DrawInRect(context, text, _tabStyle, label, tabClip, TextAlignment.Center);
            }
        }

        if (selection.Expanded && (uint)dragSourceIndex < (uint)effects.Count)
        {
            var item = placement[dragSourceIndex];
            var rect = new Rect(strip.X + item.X, strip.Y + 1, item.Width, tabHeight);
            PatternGridDraw.Rounded(context, null, DragPen, rect, clip, 0);
        }

        if (placement.EdgeWidth > 0)
        {
            DrawEdge("‹", strip.Left);
            DrawEdge("›", strip.Right - placement.EdgeWidth);
        }
        void DrawEdge(string text, double x)
        {
            Rect edge = new(x, strip.Top, placement.EdgeWidth, strip.Height);
            if (PatternGridDraw.Fill(context, EdgeBrush, edge, clip))
                _text.DrawInRect(context, text, _edgeStyle, edge, clip, TextAlignment.Center);
        }
    }
}
