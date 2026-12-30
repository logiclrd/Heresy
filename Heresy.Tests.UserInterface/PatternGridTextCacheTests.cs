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
        var first = cache.Measure("C#4", style);
        Assert.That(cache.Measure("C#4", style), Is.EqualTo(first));
        Assert.That(cache.LayoutCreations, Is.EqualTo(1));
        Assert.That(first.Width, Is.GreaterThan(0));
        Assert.That(first.Height, Is.GreaterThan(0));
        using (var bitmap = new RenderTargetBitmap(new PixelSize(128, 64), new Vector(96, 96)))
        using (var drawing = bitmap.CreateDrawingContext())
            cache.Draw(drawing, new Point(0, 0), "C#4", style);
        Assert.That(cache.LayoutCreations, Is.EqualTo(1));
        cache.Measure("C#4", style with { FontSize = 16 });
        cache.Measure("C#4", style, 8, trimming: TextTrimming.CharacterEllipsis);
        cache.Measure("C#4", style with { Foreground = Brushes.Gray });
        Assert.That(cache.LayoutCreations, Is.EqualTo(4));
        cache.Clear();
        Assert.That(cache.Count, Is.Zero);
        Assert.That(cache.RetainedTextUnits, Is.Zero);
        cache.Measure("C#4", style);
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
}
