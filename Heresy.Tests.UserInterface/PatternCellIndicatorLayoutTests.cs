using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;

using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternCellIndicatorLayoutTests
{
    private const double CellWidth = 308;

    private static void ArrangeCell(PatternEditorControl editor, int row)
    {
        Border cell = editor.CellBordersForTesting[(row, 0)];
        // The headless cell is not attached to a LayoutManager. Explicitly
        // request a pass, as the live window would after a layout invalidation.
        if (cell.Child is Grid content)
        {
            foreach (Control child in content.Children)
                child.InvalidateMeasure();
            content.InvalidateMeasure();
        }
        cell.InvalidateMeasure();
        cell.Measure(new Size(CellWidth, 28));
        cell.Arrange(new Rect(0, 0, CellWidth, 28));
    }

    private static Border IndicatorArea(PatternEditorControl editor, int row)
        => (Border)editor.NoteSuffixTextsForTesting[(row, 0)].Parent!;

    private static double SourceLeft(PatternEditorControl editor, int row)
    {
        Border source = editor.SourceFieldsForTesting[(row, 0)];
        Border cell = editor.CellBordersForTesting[(row, 0)];
        return source.Bounds.Left + cell.BorderThickness.Left;
    }

    private static PatternCellField FieldAt(
        PatternEditorControl editor, int row, double x)
    {
        double sourceWidthForHitTest =
            CellWidth - 34 - 54 - SourceLeft(editor, row);
        Border cell = editor.CellBordersForTesting[(row, 0)];
        Grid grid = (Grid)cell.Child!;
        return PatternCellFieldGeometry.HitTest(
            x, CellWidth, sourceWidthForHitTest, 34, 54, 0, true,
            octaveLeft: grid.ColumnDefinitions[0].ActualWidth + cell.BorderThickness.Left,
            octaveWidth: grid.ColumnDefinitions[1].ActualWidth);
    }

    [AvaloniaTest]
    public void FlattenedCutShowsFullLabelWithMeasuredAutoIndicatorAndThreeDipGap()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition leaf =
            PatternDocumentEditor.CreateDataPattern(
                workspace, "Leaf", rowCount: 4, channelCount: 1);
        PatternDocumentEditor.SetNote(workspace, leaf, 1, 0,
            new StartPatternNote());
        DataPatternDefinition middle =
            PatternDocumentEditor.CreateDataPattern(
                workspace, "Middle", rowCount: 32, channelCount: 1);
        PatternDocumentEditor.SetNote(workspace, middle, 0, 0,
            new StartPatternNote(leaf.Id));
        PatternDocumentEditor.SetNote(workspace, middle, 24, 0,
            new PatternNoteCut());

        PatternEditorControl editor = new(
            new Window(), workspace, middle, () => { }, _ => { });
        ArrangeCell(editor, 0);
        ArrangeCell(editor, 24);

        var notes = editor.NoteTextsForTesting;
        var octaves = editor.OctaveTextsForTesting;
        var suffixes = editor.NoteSuffixTextsForTesting;
        var noteFields = editor.NoteFieldsForTesting;
        var sourceFields = editor.SourceFieldsForTesting;

        TextBlock cut = notes[(24, 0)];
        TextBlock hint = suffixes[(24, 0)];
        Border indicator = IndicatorArea(editor, 24);
        Border cutSource = sourceFields[(24, 0)];
        Border ordinarySource = sourceFields[(0, 0)];
        Grid content = (Grid)editor.CellBordersForTesting[(24, 0)].Child!;

        Assert.Multiple(() =>
        {
            Assert.That(cut.Text, Is.EqualTo("CUT"),
                "the lifecycle glyph must not consume the Note name field");
            Assert.That(octaves[(24, 0)].Text, Is.Empty);
            Assert.That(hint.Text, Does.Contain("↳"));
            Assert.That(hint.IsVisible, Is.True);
            Assert.That(hint.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(indicator.Padding.Right, Is.EqualTo(3));
            Assert.That(indicator.IsVisible, Is.True);
            Assert.That(content.ColumnDefinitions[2].Width.IsAuto, Is.True);
            Assert.That(content.ColumnDefinitions[3].Width.IsStar, Is.True);
            Assert.That(content.ClipToBounds, Is.True);
            Assert.That(noteFields[(24, 0)].Parent, Is.SameAs(content));
            Assert.That(Grid.GetColumn(indicator), Is.EqualTo(2));
            Assert.That(Grid.GetColumn(cutSource), Is.EqualTo(3));
            Assert.That(indicator.Bounds.Width,
                Is.GreaterThan(3).And.LessThan(28),
                "a single lifecycle glyph should not reserve the old 28 DIPs");
            Assert.That(ordinarySource.Bounds.Width,
                Is.GreaterThan(cutSource.Bounds.Width));
            Assert.That(SourceLeft(editor, 24) - SourceLeft(editor, 0),
                Is.EqualTo(content.ColumnDefinitions[2].ActualWidth).Within(1.1),
                "one-DIP border/pixel alignment aside, the Source click boundary follows the arranged Auto column");
            Assert.That(indicator.Bounds.Right,
                Is.LessThanOrEqualTo(cutSource.Bounds.Left + 0.01),
                "the drawn indicator must not encroach on the Source badge");
            Assert.That(sourceFields[(0, 0)].Width, Is.NaN,
                "Source uses the remaining star width rather than a fixed width");
        });

        Assert.Multiple(() =>
        {
            Assert.That(FieldAt(editor, 24, SourceLeft(editor, 24) - 0.2),
                Is.EqualTo(PatternCellField.Note));
            Assert.That(FieldAt(editor, 24, SourceLeft(editor, 24) + 0.2),
                Is.EqualTo(PatternCellField.Source));
            Assert.That(FieldAt(editor, 24, 50),
                Is.EqualTo(PatternCellField.Octave));
        });

        // More than one hint increases the measured area, yet CUT stays
        // unmodified and the Source field remains the rest of the row.
        PatternEditorControl.SetNoteParts(cut, octaves[(24, 0)], hint,
                "CUT", "⚠ ⏱ ");
        ArrangeCell(editor, 24);
        Assert.Multiple(() =>
        {
            Assert.That(cut.Text, Is.EqualTo("CUT"));
            Assert.That(hint.Text, Is.EqualTo("⚠⏱"));
            Assert.That(indicator.Bounds.Width, Is.GreaterThan(3));
            Assert.That(ToolTip.GetTip(hint)?.ToString(), Does.Contain("CUT"));
        });
    }

    [AvaloniaTest]
    public void MixdownBesidePitchUsesNaturalWidthAndReturnsSpaceOnRefresh()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition leaf =
            PatternDocumentEditor.CreateDataPattern(
                workspace, "New Pattern With A Long Name",
                rowCount: 3, channelCount: 1);
        DataPatternDefinition middle =
            PatternDocumentEditor.CreateDataPattern(
                workspace, "Middle", rowCount: 3, channelCount: 1);
        PatternDocumentEditor.SetSource(workspace, middle, 0, 0, leaf.Id);
        PatternDocumentEditor.SetNote(workspace, middle, 0, 0,
            new StartPatternNote(leaf.Id, mixdown: true));
        PatternDocumentEditor.SetSource(workspace, middle, 1, 0, leaf.Id);

        PatternEditorControl editor = new(
            new Window(), workspace, middle, () => { }, _ => { });
        ArrangeCell(editor, 0);
        ArrangeCell(editor, 1);
        var badges = editor.SourceNameBadgesForTesting;
        var sourceLabels = editor.SourceTextsForTesting;
        var suffixes = editor.NoteSuffixTextsForTesting;
        var notes = editor.NoteTextsForTesting;
        var octaves = editor.OctaveTextsForTesting;
        var sourceFields = editor.SourceFieldsForTesting;
        var cells = editor.CellBordersForTesting;

        Border badge = badges[(0, 0)];
        TextBlock source = sourceLabels[(0, 0)];
        TextBlock mix = suffixes[(0, 0)];
        Border indicator = IndicatorArea(editor, 0);
        Border mixedSourceField = sourceFields[(0, 0)];
        Border ordinarySourceField = sourceFields[(1, 0)];
        double mixWidth = indicator.Bounds.Width;

        Assert.Multiple(() =>
        {
            Assert.That(notes[(0, 0)].Text, Is.EqualTo("C-"));
            Assert.That(octaves[(0, 0)].Text, Is.EqualTo("4"));
            Assert.That(mix.Text, Is.EqualTo(" [mix]"));
            Assert.That(mix.IsVisible, Is.True);
            Assert.That(indicator.IsVisible, Is.True);
            Assert.That(indicator.Padding.Right, Is.EqualTo(3));
            Assert.That(indicator.Bounds.Width, Is.GreaterThan(3));
            Assert.That(source.Text, Is.EqualTo(leaf.Name));
            Assert.That(source.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
            Assert.That(badge.Child, Is.SameAs(source),
                "[mix] belongs beside the pitch, not inside the Source badge");
            Assert.That(badge.Background, Is.TypeOf<SolidColorBrush>());
            Assert.That(source.Foreground, Is.SameAs(Brushes.Black));
            Assert.That(mixedSourceField.Bounds.Width,
                Is.LessThan(ordinarySourceField.Bounds.Width));
            Assert.That(SourceLeft(editor, 0) - SourceLeft(editor, 1),
                Is.EqualTo(((Grid)cells[(0, 0)].Child!)
                    .ColumnDefinitions[2].ActualWidth).Within(1.1),
                "Source must begin after the measured Auto-column, allowing one-DIP border alignment");
            Assert.That(indicator.Bounds.Right,
                Is.LessThanOrEqualTo(mixedSourceField.Bounds.Left + 0.01));
            Assert.That(cells[(0, 0)].Width, Is.EqualTo(CellWidth));
            Assert.That(ToolTip.GetTip(mixedSourceField)?.ToString(),
                Does.StartWith(leaf.Name + " <"));
        });

        Assert.Multiple(() =>
        {
            Assert.That(FieldAt(editor, 0, SourceLeft(editor, 0) - 0.2),
                Is.EqualTo(PatternCellField.Note));
            Assert.That(FieldAt(editor, 0, SourceLeft(editor, 0) + 0.2),
                Is.EqualTo(PatternCellField.Source));
            Assert.That(FieldAt(editor, 1, SourceLeft(editor, 1) + 0.2),
                Is.EqualTo(PatternCellField.Source));
        });

        // Toggling Mixdown off collapses both content and its 3-DIP
        // wrapper padding without rebuilding the Source badge.
        middle.Grid[0, 0]!.Note = new StartPatternNote(leaf.Id);
        editor.RefreshUnderlyingCell(middle, 0, 0);
        ArrangeCell(editor, 0);
        Assert.Multiple(() =>
        {
            Assert.That(suffixes[(0, 0)], Is.SameAs(mix));
            Assert.That(mix.Text, Is.Empty);
            Assert.That(mix.IsVisible, Is.False);
            Assert.That(indicator.IsVisible, Is.False);
            Assert.That(((Grid)cells[(0, 0)].Child!)
                .ColumnDefinitions[2].ActualWidth, Is.Zero,
                "a hidden indicator collapses its Auto column completely");
            Assert.That(badges[(0, 0)], Is.SameAs(badge));
            Assert.That(sourceLabels[(0, 0)], Is.SameAs(source));
            Assert.That(mixedSourceField.Bounds.Width, Is.GreaterThan(140),
                "Source regains its ordinary-row area when the indicator collapses");
            Assert.That(SourceLeft(editor, 0),
                Is.EqualTo(SourceLeft(editor, 1)).Within(1));
            Assert.That(sourceLabels[(0, 0)].Text, Is.EqualTo(leaf.Name));
        });
    }

    [AvaloniaTest]
    public void LongSuffixEllipsizesWithoutEliminatingSource()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(
                workspace, "Long suffix", rowCount: 1, channelCount: 1);
        PatternEditorControl editor = new(
            new Window(), workspace, pattern, () => { }, _ => { });
        TextBlock note = editor.NoteTextsForTesting[(0, 0)];
        TextBlock octave = editor.OctaveTextsForTesting[(0, 0)];
        TextBlock suffix = editor.NoteSuffixTextsForTesting[(0, 0)];
        Border source = editor.SourceFieldsForTesting[(0, 0)];

        string noteText = "C-4 s×12345678901234567890123456789 [mix]";
        PatternEditorControl.SetNoteParts(note, octave, suffix, noteText, "↳ ⏱ ");
        ArrangeCell(editor, 0);
        Assert.Multiple(() =>
        {
            Assert.That(note.Text, Is.EqualTo("C-"));
            Assert.That(octave.Text, Is.EqualTo("4"));
            Assert.That(suffix.Text, Does.StartWith("↳⏱ [mix]"));
            Assert.That(IndicatorArea(editor, 0).Bounds.Width,
                Is.GreaterThan(3));
            Assert.That(source.Bounds.Width, Is.GreaterThanOrEqualTo(63),
                "excessively long suffixes are capped to preserve Source");
            Assert.That(ToolTip.GetTip(suffix)?.ToString(),
                Does.Contain("12345678901234567890123456789"));
        });
    }
    [AvaloniaTest]
    public void DetuningSuperscriptIsAdjacentToOctaveAndDoesNotConsumeIndicatorSpace()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace,
            "Pitch direction", rowCount: 1, channelCount: 1);
        var cell = pattern.Grid.GetOrCreateCell(0, 0);
        double multiplier = Math.Pow(2, 3.125 / 1200);
        cell.Note = new StartPatternNote(multiplier);
        var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { });
        var note = editor.NoteTextsForTesting[(0, 0)];
        var octave = editor.OctaveTextsForTesting[(0, 0)];
        var suffix = editor.NoteSuffixTextsForTesting[(0, 0)];
        ArrangeCell(editor, 0);
        Assert.That(note.Text, Is.EqualTo("C-"));
        Assert.That(octave.Text, Is.EqualTo("4⁺"));
        Assert.That(octave.Bounds.Left, Is.EqualTo(note.Bounds.Right).Within(0.1));
        Assert.That(IndicatorArea(editor, 0).IsVisible, Is.False);
        Assert.That(ToolTip.GetTip(editor.NoteFieldsForTesting[(0, 0)])?.ToString(),
            Does.Contain(multiplier.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        double sourceLeft = SourceLeft(editor, 0);

        // A refreshed note may become flat or exact without stale glyphs
        // or an orphaned tooltip surviving the previous projection.
        cell.Note = new StartPatternNote(Math.Pow(2, -3.125 / 1200));
        editor.RefreshCell(0, 0);
        ArrangeCell(editor, 0);
        Assert.That(octave.Text, Is.EqualTo("4⁻"));
        Assert.That(SourceLeft(editor, 0), Is.EqualTo(sourceLeft).Within(0.1));
        cell.Note = new StartPatternNote();
        editor.RefreshCell(0, 0);
        ArrangeCell(editor, 0);
        Assert.That(octave.Text, Is.EqualTo("4"));
        Assert.That(suffix.IsVisible, Is.False);
        Assert.That(ToolTip.GetTip(editor.NoteFieldsForTesting[(0, 0)]), Is.Null);
    }

    [AvaloniaTest]
    public void PitchedGlyphsMeetAtIndependentStopsAndLifecycleLabelsRetainWidth()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Pitch spacing", rowCount: 2, channelCount: 1);
        PatternEditorControl editor = new(new Window(), workspace, pattern, () => { }, _ => { });
        TextBlock note = editor.NoteTextsForTesting[(0, 0)];
        TextBlock octave = editor.OctaveTextsForTesting[(0, 0)];
        TextBlock suffix = editor.NoteSuffixTextsForTesting[(0, 0)];
        Border nameField = editor.NoteFieldsForTesting[(0, 0)];
        Border octaveField = editor.OctaveFieldsForTesting[(0, 0)];
        Border cell = editor.CellBordersForTesting[(0, 0)];
        void Set(string text, string prefix = "")
        {
            PatternEditorControl.SetNoteParts(note, octave, suffix, text, prefix);
            ArrangeCell(editor, 0);
        }

        Set("CUT");
        double baselineSource = SourceLeft(editor, 0);
        double lifecycleWidth = nameField.Bounds.Width;
        Assert.That(lifecycleWidth, Is.EqualTo(66).Within(1.1));
        Assert.That(Grid.GetColumnSpan(nameField), Is.EqualTo(2));
        Assert.That(note.Text, Is.EqualTo("CUT"));
        Assert.That(note.Bounds.Width, Is.GreaterThanOrEqualTo(note.TextLayout.Width - 0.1));
        foreach (var (pitch, name, number) in new[]
        {
            ("G-3", "G-", "3"), ("F#10", "F#", "10"), ("C--1", "C-", "-1"),
        })
        {
            Set(pitch);
            Assert.That(note.Text, Is.EqualTo(name));
            Assert.That(octave.Text, Is.EqualTo(number));
            Assert.That(Grid.GetColumnSpan(nameField), Is.EqualTo(2));
            Assert.That(nameField.Bounds.Center.X,
                Is.EqualTo((note.Bounds.Left + octave.Bounds.Right) / 2).Within(0.1));
            Assert.That(octaveField.Bounds.Center.X, Is.EqualTo(octave.Bounds.Center.X).Within(0.1));
            Assert.That(octaveField.Bounds.Width, Is.EqualTo(octave.Bounds.Width * 1.2).Within(0.1));
            if (number.Length == 1)
                Assert.That(octaveField.Bounds.Right, Is.LessThan(nameField.Bounds.Right));
            Assert.That(SourceLeft(editor, 0), Is.EqualTo(baselineSource).Within(1.1));
            Assert.That(note.FontFamily, Is.EqualTo(octave.FontFamily));
            Assert.That(octave.Bounds.Left - note.Bounds.Right, Is.EqualTo(0).Within(0.1),
                "no cursor padding separates the two glyph runs");
            Assert.That(note.Bounds.Width, Is.GreaterThanOrEqualTo(note.TextLayout.Width - 0.1));
            Assert.That(octave.Bounds.Width, Is.GreaterThanOrEqualTo(octave.TextLayout.Width - 0.1));
            double inset = cell.BorderThickness.Left;
            Assert.That(FieldAt(editor, 0, note.Bounds.Center.X + inset),
                Is.EqualTo(PatternCellField.Note));
            Assert.That(FieldAt(editor, 0, octave.Bounds.Center.X + inset),
                Is.EqualTo(PatternCellField.Octave));
            Assert.That(FieldAt(editor, 0, 65 + inset),
                Is.EqualTo(PatternCellField.Octave), "empty space retains the input stop");
            editor.SetCursorPositionForTesting(0, 0, PatternCellField.Note);
            editor.RefreshCursorVisuals();
            ArrangeCell(editor, 0);
            Rect beforeNote = note.Bounds, beforeOctave = octave.Bounds;
            Rect beforeContent = cell.Child!.Bounds;
            Assert.That(nameField.BorderBrush, Is.Not.EqualTo(Brushes.Transparent));
            Assert.That(octaveField.BorderBrush, Is.EqualTo(Brushes.Transparent));
            editor.SetCursorPositionForTesting(0, 0, PatternCellField.Octave);
            editor.RefreshCursorVisuals();
            ArrangeCell(editor, 0);
            Assert.That(nameField.BorderBrush, Is.EqualTo(Brushes.Transparent));
            Assert.That(octaveField.BorderBrush, Is.Not.EqualTo(Brushes.Transparent));
            Assert.That(octaveField.Bounds.Width, Is.LessThan(nameField.Bounds.Width));
            Assert.That(note.Bounds, Is.EqualTo(beforeNote));
            Assert.That(octave.Bounds, Is.EqualTo(beforeOctave));
            editor.SetCursorPositionForTesting(1, 0, PatternCellField.Note);
            editor.RefreshCursorVisuals();
            ArrangeCell(editor, 0);
            Assert.That(cell.Child!.Bounds, Is.EqualTo(beforeContent),
                "the outer selection stroke must not move content");
            Assert.That(note.Bounds, Is.EqualTo(beforeNote));
            Assert.That(octave.Bounds, Is.EqualTo(beforeOctave));
        }

        Set("G#12 s×0.75 [mix]", "↳ ⏱ ");
        Assert.That(note.Text, Is.EqualTo("G#"));
        Assert.That(octave.Text, Is.EqualTo("12"));
        Assert.That(suffix.Text, Is.EqualTo("↳⏱ [mix] s×0.75"));
        Assert.That(IndicatorArea(editor, 0).Bounds.Right,
            Is.LessThanOrEqualTo(editor.SourceFieldsForTesting[(0, 0)].Bounds.Left + 0.01));
        Set("OFF", "⚠ ");
        Assert.That(note.Text, Is.EqualTo("OFF"));
        Assert.That(octave.Text, Is.Empty);
        Assert.That(Grid.GetColumnSpan(nameField), Is.EqualTo(2));
        Assert.That(nameField.Bounds.Width, Is.EqualTo(lifecycleWidth));
        Assert.That(note.Bounds.Width, Is.GreaterThanOrEqualTo(note.TextLayout.Width - 0.1));
        Set("—");
        Assert.That(Grid.GetColumnSpan(nameField), Is.EqualTo(1));
        Set("CUT");
        Assert.That(Grid.GetColumnSpan(nameField), Is.EqualTo(2));
        Assert.That(nameField.Bounds.Width, Is.EqualTo(lifecycleWidth));
        Assert.That(SourceLeft(editor, 0), Is.EqualTo(baselineSource).Within(1.1));
    }

    [AvaloniaTest]
    public void MeasuredGeometryMatchesExistingContentSizedInputStops()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 1, 1);
        PatternEditorControl editor = new(new Window(), workspace, pattern, () => { }, _ => { });
        TextBlock note = editor.NoteTextsForTesting[(0, 0)];
        TextBlock octave = editor.OctaveTextsForTesting[(0, 0)];
        TextBlock suffix = editor.NoteSuffixTextsForTesting[(0, 0)];
        // A one-entry LRU deliberately evicts the previously shaped note
        // and octave before the whole label has been measured.
        using var cache = new PatternGridTextCache(1);
        PatternGridTextCache.Style Style(TextBlock block) => new(
            new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
            block.FontSize, block.Foreground ?? Brushes.Black, block.FlowDirection,
            block.TextAlignment, block.LineHeight, block.LetterSpacing);
        foreach (var (text, prefix) in new[] { ("C-4", ""), ("G#12 s×0.75 [mix]", "↳ ⏱ "),
            ("OFF", "⚠ "), ("CUT", ""), ("—", "") })
        {
            PatternEditorControl.SetNoteParts(note, octave, suffix, text, prefix);
            ArrangeCell(editor, 0);
            var parts = PatternNoteLabelParts.Split(text, prefix);
            using var scope = cache.BeginLayoutScope();
            var label = new PatternGridNoteLayout(scope, parts, Style(note), Style(octave), Style(suffix), 1);
            var geometry = label.Geometry;
            Assert.That(geometry.Source.Left, Is.EqualTo(SourceLeft(editor, 0)).Within(0.001),
                text + " with " + prefix + $" (actual {suffix.Bounds.Width}, desired {suffix.DesiredSize.Width})");
            Assert.That(geometry.HitTest(geometry.Source.Left + 0.1, 0, true), Is.EqualTo(PatternCellField.Source));
            Assert.That(geometry.HitTest(geometry.Octave.Right - 0.1, 0, true), Is.EqualTo(PatternCellField.Octave));
            long beforeDraw = cache.LayoutCreations;
            cache.Clear();
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(308, 28), new Vector(96, 96));
            using var drawing = bitmap.CreateDrawingContext();
            label.Draw(drawing, default, new Rect(0, 0, 308, 28));
            Assert.That(cache.LayoutCreations, Is.EqualTo(beforeDraw));

        }
    }

}
