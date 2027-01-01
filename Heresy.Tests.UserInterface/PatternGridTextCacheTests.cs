using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGridTextCacheTests
{
    [AvaloniaTest]
    public void ReusesShapedLayoutForIdenticalGeometryAndStyle()
    {
        using var cache = new PatternGridTextCache();
        var style = new PatternGridTextCache.Style(new Typeface(FontFamily.Default), 12, Brushes.White);
        var first = cache.Measure("C♯4", style);
        Assert.That(cache.Measure("C♯4", style), Is.EqualTo(first));
        Assert.That(cache.LayoutCreations, Is.EqualTo(1));
        Assert.That(first.Width, Is.GreaterThan(0));
        Assert.That(first.Height, Is.GreaterThan(0));
        using (var bitmap = new RenderTargetBitmap(new PixelSize(128, 64), new Vector(96, 96)))
        using (var drawing = bitmap.CreateDrawingContext())
            cache.Draw(drawing, new Point(0, 0), "C♯4", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(1));
        cache.Measure("C♯4", style with { FontSize = 16 });
        cache.Measure("C♯4", style, 8, trimming: TextTrimming.CharacterEllipsis);
        cache.Measure("C♯4", style with { Foreground = Brushes.Gray });
        Assert.That(cache.LayoutCreations, Is.EqualTo(4));
        cache.Clear();
        Assert.That(cache.Count, Is.Zero);
        Assert.That(cache.RetainedTextUnits, Is.Zero);
        cache.Measure("C♯4", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(5));
    }

    [AvaloniaTest]
    public void EvictsLeastRecentlyUsedAndLimitsTotalRetainedText()
    {
        using var cache = new PatternGridTextCache(3, 10);
        var style = new PatternGridTextCache.Style(new Typeface(FontFamily.Default), 12, Brushes.White);
        cache.Measure("abc", style);
        cache.Measure("def", style);
        cache.Measure("ghi", style);
        cache.Measure("abc", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(3));
        cache.Measure("jkl", style);
        Assert.That(cache.Count, Is.EqualTo(3));
        Assert.That(cache.RetainedTextUnits, Is.EqualTo(9));
        cache.Measure("abc", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(4));
        cache.Measure("def", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(5));
        cache.Measure("0123456789", style);
        Assert.That(cache.Count, Is.EqualTo(1));
        Assert.That(cache.RetainedTextUnits, Is.EqualTo(10));
        cache.Measure("01234567890", style);
        cache.Measure("01234567890", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(8));
        Assert.That(cache.Count, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void GeometryScopeRetainsExactLayoutThroughEvictionAndClear()
    {
        using var cache = new PatternGridTextCache(1, 20);
        var style = new PatternGridTextCache.Style(new Typeface(FontFamily.Default), 12, Brushes.White);
        using var geometry = cache.BeginLayoutScope();
        var first = geometry.Prepare("C♯4", style);
        var measure = first.Measurement;
        // Force a different shaped layout to evict the first.
        cache.Measure("D-4", style);
        Assert.That(cache.Count, Is.EqualTo(1));
        Assert.That(geometry.Prepare("C♯4", style), Is.SameAs(first));
        Assert.That(cache.LayoutCreations, Is.EqualTo(2));

        // Even an oversized layout (not eligible for LRU retention) is
        // retained by its live geometry, rather than re-shaped on drawing.
        var large = geometry.Prepare("012345678901234567890", style);
        Assert.That(geometry.Prepare("012345678901234567890", style), Is.SameAs(large));
        cache.Clear();
        Assert.That(cache.Count, Is.Zero);
        Assert.That(first.Measurement, Is.EqualTo(measure));
        using (var bitmap = new RenderTargetBitmap(new PixelSize(200, 64), new Vector(96, 96)))
        using (var drawing = bitmap.CreateDrawingContext())
        {
            first.Draw(drawing, new Point(0, 0));
            large.Draw(drawing, new Point(0, 20));
        }
        Assert.That(cache.LayoutCreations, Is.EqualTo(3));
        geometry.Dispose();
        Assert.That(() => first.Measurement, Throws.TypeOf<System.ObjectDisposedException>());
        Assert.That(() => large.Measurement, Throws.TypeOf<System.ObjectDisposedException>());
    }

    [AvaloniaTest]
    public void PreparedLinesDrawOnlyWhenTheirInkIntersects()
    {
        using var cache = new PatternGridTextCache();
        using var scope = cache.BeginLayoutScope();
        var style = new PatternGridTextCache.Style(new Typeface(FontFamily.Default), 12, Brushes.White);
        var text = scope.Prepare("A\nB", style);
        using var bitmap = new RenderTargetBitmap(new PixelSize(256, 64), new Vector(96, 96));
        using var context = bitmap.CreateDrawingContext();
        Assert.That(text.DrawVisible(context, default, new Rect(0, 0, 256, 64)), Is.EqualTo(2));
        Assert.That(text.DrawVisible(context, default, new Rect(200, 0, 50, 64)), Is.Zero);
        Assert.That(text.DrawVisible(context, default, new Rect(0, 0, 25, 1)), Is.EqualTo(1));
        Assert.That(cache.LayoutCreations, Is.EqualTo(1));
    }

}
