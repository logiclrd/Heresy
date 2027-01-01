using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternCellIndicatorLayoutTests
{
    private static readonly PatternGridTextCache.Style Style = new(new Typeface("Default"), 14, Brushes.Black);

    [AvaloniaTest]
    public void FlattenedCutShowsFullLabelWithMeasuredAutoIndicatorAndThreeDipGap()
    {
        DocumentWorkspace workspace = new();
        var leaf = PatternDocumentEditor.CreateDataPattern(workspace, "Leaf", 4, 1);
        PatternDocumentEditor.SetNote(workspace, leaf, 1, 0, new StartPatternNote());
        var middle = PatternDocumentEditor.CreateDataPattern(workspace, "Middle", 32, 1);
        PatternDocumentEditor.SetNote(workspace, middle, 0, 0, new StartPatternNote(leaf.Id));
        PatternDocumentEditor.SetNote(workspace, middle, 24, 0, new PatternNoteCut());
        var editor = new PatternEditorControl(new Window(), workspace, middle, () => { }, _ => { });
        var ordinary = editor.ObserveCell(0,0);
        var cut = editor.ObserveCell(24,0);
        Assert.That(cut.Labels.Note.Note, Is.EqualTo("CUT"));
        Assert.That(cut.Labels.Note.Octave, Is.Empty);
        Assert.That(cut.Labels.Note.Indicator, Does.Contain("↳"));
        Assert.That(cut.Geometry.Indicator.Width, Is.GreaterThan(3).And.LessThan(28));
        Assert.That(cut.Geometry.Source.Width, Is.LessThan(ordinary.Geometry.Source.Width));
        Assert.That(cut.Geometry.Indicator.Right, Is.EqualTo(cut.Geometry.Source.Left));
        Assert.That(cut.Geometry.HitTest(cut.Geometry.Source.Left - .2, 0, true), Is.EqualTo(PatternCellField.Note));
        Assert.That(cut.Geometry.HitTest(cut.Geometry.Source.Left + .2, 0, true), Is.EqualTo(PatternCellField.Source));
        Assert.That(cut.Geometry.HitTest(50, 0, true), Is.EqualTo(PatternCellField.Octave));
    }

    [AvaloniaTest]
    public void MixdownBesidePitchUsesNaturalWidthAndReturnsSpaceOnRefresh()
    {
        DocumentWorkspace workspace = new();
        var leaf = PatternDocumentEditor.CreateDataPattern(workspace, "New Pattern With A Long Name", 3, 1);
        var middle = PatternDocumentEditor.CreateDataPattern(workspace, "Middle", 3, 1);
        PatternDocumentEditor.SetSource(workspace, middle, 0, 0, leaf.Id);
        PatternDocumentEditor.SetNote(workspace, middle, 0, 0, new StartPatternNote(leaf.Id, mixdown:true));
        PatternDocumentEditor.SetSource(workspace, middle, 1, 0, leaf.Id);
        var editor = new PatternEditorControl(new Window(), workspace, middle, () => { }, _ => { });
        var mixed = editor.ObserveCell(0,0);
        var ordinary = editor.ObserveCell(1,0);
        Assert.That((mixed.Labels.Note.Note, mixed.Labels.Note.Octave, mixed.Labels.Note.Indicator), Is.EqualTo(("C-", "4", " [mix]")));
        Assert.That(mixed.Labels.Source, Is.EqualTo(leaf.Name));
        Assert.That(mixed.Labels.SourceBadge, Is.Not.Null);
        Assert.That(mixed.Geometry.Source.Width, Is.LessThan(ordinary.Geometry.Source.Width));
        Assert.That(mixed.Geometry.Source.Left - ordinary.Geometry.Source.Left, Is.EqualTo(mixed.Geometry.Indicator.Width));
        Assert.That(mixed.Geometry.HitTest(mixed.Geometry.Source.Left - .2, 0, true), Is.EqualTo(PatternCellField.Note));
        Assert.That(mixed.Geometry.HitTest(mixed.Geometry.Source.Left + .2, 0, true), Is.EqualTo(PatternCellField.Source));
        middle.Grid[0,0]!.Note = new StartPatternNote(leaf.Id);
        editor.RefreshUnderlyingCell(middle,0,0);
        var refreshed = editor.ObserveCell(0,0);
        Assert.That(refreshed.Labels.Note.Indicator, Is.Empty);
        Assert.That(refreshed.Geometry.Indicator.Width, Is.Zero);
        Assert.That(refreshed.Geometry.Source, Is.EqualTo(ordinary.Geometry.Source));
        Assert.That(refreshed.Labels.SourceBadge, Is.SameAs(mixed.Labels.SourceBadge));
    }

    [AvaloniaTest]
    public void LongSuffixEllipsizesWithoutEliminatingSource()
    {
        using var cache = new PatternGridTextCache();
        using var scope = cache.BeginLayoutScope();
        var parts = PatternNoteLabelParts.Split("C-4 s×12345678901234567890123456789 [mix]", "↳ ⏱ ");
        var label = new PatternGridNoteLayout(scope, parts, Style, Style, Style, 1);
        Assert.That(parts.Note, Is.EqualTo("C-"));
        Assert.That(parts.Octave, Is.EqualTo("4"));
        Assert.That(parts.Indicator, Does.StartWith("↳⏱ [mix]"));
        Assert.That(label.Geometry.Indicator.Width, Is.GreaterThan(3));
        Assert.That(label.Geometry.Source.Width, Is.GreaterThanOrEqualTo(63));
        Assert.That(parts.Tooltip, Does.Contain("12345678901234567890123456789"));
    }

    [AvaloniaTest]
    public void DetuningSuperscriptIsAdjacentToOctaveAndDoesNotConsumeIndicatorSpace()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Pitch direction", 1, 1);
        var cell = pattern.Grid.GetOrCreateCell(0,0);
        double multiplier = Math.Pow(2, 3.125 / 1200);
        cell.Note = new StartPatternNote(multiplier);
        var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { });
        var pitch = editor.ObserveCell(0,0);
        Assert.That(pitch.Labels.Note.Note, Is.EqualTo("C-"));
        Assert.That(pitch.Labels.Note.Octave, Is.EqualTo("4⁺"));
        Assert.That(pitch.Geometry.Note.Right, Is.EqualTo(pitch.Geometry.Octave.Left));
        Assert.That(pitch.Geometry.Indicator.Width, Is.Zero);
        Assert.That(pitch.Labels.PitchTooltip, Does.Contain(multiplier.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        cell.Note = new StartPatternNote(Math.Pow(2, -3.125 / 1200));
        editor.RefreshCell(0,0);
        Assert.That(editor.ObserveCell(0,0).Labels.Note.Octave, Is.EqualTo("4⁻"));
        Assert.That(editor.ObserveCell(0,0).Geometry.Source, Is.EqualTo(pitch.Geometry.Source));
        cell.Note = new StartPatternNote();
        editor.RefreshCell(0,0);
        Assert.That(editor.ObserveCell(0,0).Labels.Note.Octave, Is.EqualTo("4"));
        Assert.That(editor.ObserveCell(0,0).Labels.PitchTooltip, Is.Null);
    }

    [AvaloniaTest]
    public void PitchedGlyphsMeetAtIndependentStopsAndLifecycleLabelsRetainWidth()
    {
        using var cache = new PatternGridTextCache();
        using var scope = cache.BeginLayoutScope();
        var lifecycle = new PatternGridNoteLayout(scope, PatternNoteLabelParts.Split("CUT", ""), Style, Style, Style, 1);
        Assert.That(lifecycle.Geometry.NoteCursor.Width, Is.EqualTo(66));
        foreach (var (pitch, name, number) in new[] { ("G-3","G-","3"),("F#10","F#","10"),("F♯10","F♯","10"),("C--1","C-","-1"),("C♯-1","C♯","-1") })
        {
            var note = new PatternGridNoteLayout(scope, PatternNoteLabelParts.Split(pitch, ""), Style, Style, Style, 1);
            var geometry = note.Geometry;
            Assert.That((note.Parts.Note, note.Parts.Octave), Is.EqualTo((name,number)));
            Assert.That(geometry.Note.Right, Is.EqualTo(geometry.Octave.Left));
            Assert.That(geometry.Source.Left, Is.EqualTo(lifecycle.Geometry.Source.Left));
            Assert.That(geometry.HitTest(geometry.Note.Center.X,0,true), Is.EqualTo(PatternCellField.Note));
            Assert.That(geometry.HitTest(geometry.Octave.Center.X,0,true), Is.EqualTo(PatternCellField.Octave));
            Assert.That(geometry.HitTest(geometry.Octave.Right - .1,0,true), Is.EqualTo(PatternCellField.Octave));
        }
    }

    [AvaloniaTest]
    public void MeasuredGeometryReusesPreparedTextAfterLruEviction()
    {
        using var cache = new PatternGridTextCache(1);
        foreach (var (text, prefix) in new[] { ("C-4",""),("G#12 s×0.75 [mix]","↳ ⏱ "),("G♯12 s×0.75 [mix]","↳ ⏱ "),("OFF","⚠ "),("CUT",""),("—","") })
        {
            using var scope = cache.BeginLayoutScope();
            var label = new PatternGridNoteLayout(scope, PatternNoteLabelParts.Split(text, prefix), Style, Style, Style, 1);
            var geometry = label.Geometry;
            Assert.That(geometry.HitTest(geometry.Source.Left + .1,0,true), Is.EqualTo(PatternCellField.Source));
            Assert.That(geometry.HitTest(geometry.Octave.Right - .1,0,true), Is.EqualTo(PatternCellField.Octave));
            long beforeDraw = cache.LayoutCreations;
            cache.Clear();
            using var bitmap = new RenderTargetBitmap(new PixelSize(308,28), new Vector(96,96));
            using var drawing = bitmap.CreateDrawingContext();
            label.Draw(drawing, default, new Rect(0,0,308,28));
            Assert.That(cache.LayoutCreations, Is.EqualTo(beforeDraw));
        }
    }
}
