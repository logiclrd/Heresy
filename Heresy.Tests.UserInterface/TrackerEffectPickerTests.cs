using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Heresy.UserInterface.Diagnostics;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media;

using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class TrackerEffectPickerTests
{
    [Test]
    public void CatalogueNamesColourKeysAndFactoriesMatchKeyboardAndStickers()
    {
        TrackerEffectCommand[] choices =
            PatternEffectCodec.TrackerCommands.ToArray();
        Assert.That(choices.Select(choice => choice.Letter),
            Is.EqualTo(Enumerable.Range('A', 26).Select(i => (char)i)));
        Assert.That(choices.Select(choice => choice.Name),
            Has.All.Not.Empty);
        Assert.That(choices.Select(choice => choice.DisplayName).Distinct().Count(),
            Is.EqualTo(26));
        foreach (TrackerEffectCommand choice in choices)
        {
            foreach (byte parameter in new byte[] { 0, 0x15, 0x73, 0xFF })
            {
                Assert.That(PatternEffectCodec.TryCreateTracker(
                    choice.Letter, parameter, out PatternEffect? effect), Is.True,
                    choice.DisplayName);
                Assert.That(effect, Is.Not.Null);
                Assert.That(effect, Is.EqualTo(choice.Create(parameter)));
                Assert.That(PatternEffectCodec.TryDecodeTracker(
                    effect!, out char roundtrip, out byte actual), Is.True);
                Assert.That(roundtrip, Is.EqualTo(choice.Letter));
                Assert.That(actual, Is.EqualTo(parameter));
                PatternEffectViewModel sticker = PatternEffectViewModel.Create(effect!);
                Assert.That(sticker.ColorKey,
                    Is.EqualTo(PatternEffectCodec.TrackerColorKey(choice.Letter)));
            }
        }

        Assert.That(PatternEffectCodec.TryCreateTracker('?', 0, out _), Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PatternEffectCodec.TrackerColorKey('?'));
    }

    [AvaloniaTest]
    public void EmptyEffectMenuOffersDirectInPlacePickerWithStickerColours()
    {
        List<(int? Index, bool After, char Command)> called = [];
        PatternEffectStripControl strip = NewStrip((i, after, command) =>
            called.Add((i, after, command)));
        strip.SetEffects([]);
        Window window = new() { Width = 500, Height = 300, Content = strip };
        window.Show();
        try
        {
            window.UpdateLayout();
            ContextMenu menu = strip.ContextMenu!;
            Assert.That(menu.ItemsSource, Is.Null);
            using (var work = Ui1Diagnostics.ObserveWorkForTesting())
            {
                Assert.That(strip.OpenKeyboardMenu(0), Is.True);
                Assert.That(menu.IsOpen, Is.True);
                Assert.That(work.Counts.Menus, Is.EqualTo(1));
                Assert.That(work.Counts.Choices, Is.EqualTo(26));
            }
            MenuItem picker = Items(menu).Single(x =>
                (string?)x.Header == "Insert Tracker Effect...");
            Assert.That(Items(picker).Length, Is.EqualTo(26));
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Insert Native Effect..."), Is.True);
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Paste Effect Stack"), Is.True);

            foreach (TrackerEffectCommand choice in PatternEffectCodec.TrackerCommands)
            {
                MenuItem item = Items(picker).Single(x =>
                    (string?)x.Header == choice.DisplayName);
                Border swatch = (Border)item.Icon!;
                Assert.That(swatch.Width, Is.EqualTo(12));
                SolidColorBrush color = (SolidColorBrush)swatch.Background!;
                PatternEffectViewModel sticker = PatternEffectViewModel.Create(
                    choice.Create(0));
                Assert.That(color.Color,
                    Is.EqualTo(StickerColor(sticker.ColorKey)));
            }
            Click(Items(picker).Single(x => (string?)x.Header ==
                PatternEffectCodec.TrackerCommands[6].DisplayName));
            Assert.That(called, Is.EqualTo(
                new[] { ((int?)null, false, 'G') }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void PopulatedEffectMenuRetainsLegacyActionsAndTargetsClickedIndex()
    {
        List<(int? Index, bool After, char Command)> called = [];
        PatternEffectStripControl strip = NewStrip((i, after, command) =>
            called.Add((i, after, command)));
        PatternEffectViewModel tracker = PatternEffectViewModel.Create(
            new TonePortamentoPatternEffect(0x11));
        PatternEffectViewModel native = PatternEffectViewModel.Create(
            new SetPlaybackFrequencyPatternEffect(440));
        strip.SetEffects(new[] { tracker, native });

        Window window = new() { Width = 500, Height = 300, Content = strip };
        window.Show();
        try
        {
            window.UpdateLayout();
            Border tab = (Border)strip._canvas.Children[1];
            ContextMenu menu = tab.ContextMenu!;
            Assert.That(menu.ItemsSource, Is.Null);
            using (var work = Ui1Diagnostics.ObserveWorkForTesting())
            {
                menu.Open(tab);
                Assert.That(menu.IsOpen, Is.True);
                Assert.That(work.Counts.Menus, Is.EqualTo(1));
                Assert.That(work.Counts.Choices, Is.EqualTo(52));
            }
            MenuItem picker = Items(menu).Single(x =>
                (string?)x.Header == "Insert Tracker Effect...");
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Insert Tracker Slot Before"), Is.True);
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Insert Tracker Slot After"), Is.True);
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Insert Native Effect Before..."), Is.True);
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Insert Native Effect After..."), Is.True);
            Assert.That(Items(menu).Any(x =>
                (string?)x.Header == "Edit Parameters..."), Is.True);
            MenuItem before = Items(picker).Single(x =>
                (string?)x.Header == "Before selected");
            MenuItem after = Items(picker).Single(x =>
                (string?)x.Header == "After selected");
            Assert.That(Items(before).Length, Is.EqualTo(26));
            Assert.That(Items(after).Length, Is.EqualTo(26));

            Click(Items(before).Single(x => (string?)x.Header ==
                PatternEffectCodec.TrackerCommands[7].DisplayName));
            if (!menu.IsOpen)
            {
                menu.Open(tab);
                after = Items(Items(menu).Single(x => (string?)x.Header == "Insert Tracker Effect..."))
                    .Single(x => (string?)x.Header == "After selected");
            }
            Click(Items(after).Single(x => (string?)x.Header ==
                PatternEffectCodec.TrackerCommands[18].DisplayName));
            Assert.That(called, Is.EqualTo(
                new[] { ((int?)1, false, 'H'), ((int?)1, true, 'S') }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void PatternEditorPickerInsertsBeforeAfterClickedStackElementWithOneRevision()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
            workspace, "Stack", rowCount: 2, channelCount: 1);
        PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
        cell.Effects.Add(new TonePortamentoPatternEffect(0x17));
        cell.Effects.Add(new SetPlaybackFrequencyPatternEffect(440));
        cell.Effects.Add(new VibratoPatternEffect(0x20));
        PatternEditorControl editor = new(new Window(), workspace, pattern,
            () => { }, _ => { });
        uint revision = workspace.Document.AudioRevision;

        InvokePicker(editor, 0, 0, 1, false, 'S');
        Assert.That(cell.Effects, Is.EqualTo(new PatternEffect[]
        {
            new TonePortamentoPatternEffect(0x17),
            new UndefinedTrackerSpecialPatternEffect(0),
            new SetPlaybackFrequencyPatternEffect(440),
            new VibratoPatternEffect(0x20),
        }));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
        InvokePicker(editor, 0, 0, 2, true, 'G');
        Assert.That(cell.Effects, Is.EqualTo(new PatternEffect[]
        {
            new TonePortamentoPatternEffect(0x17),
            new UndefinedTrackerSpecialPatternEffect(0),
            new SetPlaybackFrequencyPatternEffect(440),
            new TonePortamentoPatternEffect(0),
            new VibratoPatternEffect(0x20),
        }));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 2));
    }

    [AvaloniaTest]
    public void EmptyPickerInsertsDirectlyAndSequencePickerEditsMappedPattern()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition first = PatternDocumentEditor.CreateDataPattern(
            workspace, "First", rowCount: 2, channelCount: 1);
        DataPatternDefinition second = PatternDocumentEditor.CreateDataPattern(
            workspace, "Second", rowCount: 2, channelCount: 1);
        DataSequenceDefinition sequence =
            SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
        sequence.Entries.Add(new SequenceEntry(first.Id));
        sequence.Entries.Add(new SequenceEntry(second.Id));
        PatternEditorContext context = PatternEditorContext.ForSequence(
            workspace.Document, sequence, initialEntryIndex: 1);
        PatternEditorControl editor = new(new Window(), workspace, context,
            () => { }, _ => { });
        uint revision = workspace.Document.AudioRevision;

        InvokePicker(editor, context.InitialDisplayRow, 0, null, false, 'A');
        Assert.That(first.Grid[0, 0], Is.Null);
        Assert.That(second.Grid[0, 0]!.Effects, Is.EqualTo(
            new PatternEffect[] { new TrackerSpeedPatternEffect(0) }));
        Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
    }

    [AvaloniaTest]
    public void ContextRequestTargetsInactiveDisplayedOccurrenceAndRejectsRetiredItems()
    {
        DocumentWorkspace workspace = new();
        var a = PatternDocumentEditor.CreateDataPattern(workspace, "A", 2, 1);
        var b = PatternDocumentEditor.CreateDataPattern(workspace, "B", 2, 1);
        PatternCell cell = a.Grid.GetOrCreateCell(0, 0);
        cell.Effects.Add(new TonePortamentoPatternEffect(0x17));
        cell.Effects.Add(new TonePortamentoPatternEffect(0x17)); // equal, distinct instances
        DataSequenceDefinition sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "ABA");
        sequence.Entries.Add(new SequenceEntry(a.Id));
        sequence.Entries.Add(new SequenceEntry(b.Id));
        sequence.Entries.Add(new SequenceEntry(a.Id));
        var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 1);
        Window window = new() { Width = 1000, Height = 700 };
        PatternEditorControl editor = new(window, workspace, context, () => { }, _ => { });
        window.Content = editor;
        window.Show();
        try
        {
            editor.CellBordersForTesting[(2, 0)].Focus();
            window.UpdateLayout();
            var strip = editor.EffectStripsForTesting[(4, 0)];
            Border tab = (Border)strip._canvas.Children[1];
            Point point = tab.TranslatePoint(new Point(tab.Bounds.Width - 3, tab.Bounds.Height / 2), window)!.Value;
            // Open through Avalonia's real context request (right button).
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            window.UpdateLayout();
            // Moving the pointer may expand the stack before the request.
            tab = (Border)strip._canvas.Children[1];
            ContextMenu menu = tab.ContextMenu!;
            Assert.That(menu.IsOpen, Is.True);
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(2));
            var picker = Items(menu).Single(x => (string?)x.Header == "Insert Tracker Effect...");
            var before = Items(picker).Single(x => (string?)x.Header == "Before selected");
            MenuItem old = Items(before).Single(x => (string?)x.Header == PatternEffectCodec.TrackerCommands[7].DisplayName);
            Click(old);
            Assert.That(cell.Effects, Is.EqualTo(new PatternEffect[]
            {
                new TonePortamentoPatternEffect(0x17), new VibratoPatternEffect(0),
                new TonePortamentoPatternEffect(0x17)
            }));
            Assert.That(b.Grid[0, 0], Is.Null);
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(4));
            Click(old); // menu belonged to the pre-insert stack
            Assert.That(cell.Effects.Count, Is.EqualTo(3));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AwaitedEffectActionIsBoundToLogicalOccurrenceAndGeneration()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 4, 1);
        var cell = pattern.Grid.GetOrCreateCell(2, 0);
        cell.Effects.Add(new TonePortamentoPatternEffect(0x17));
        var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "AA");
        sequence.Entries.Add(new SequenceEntry(pattern.Id));
        sequence.Entries.Add(new SequenceEntry(pattern.Id));
        var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
        var editor = new PatternEditorControl(new Window(), workspace, context, () => { }, _ => { });

        var original = editor.CaptureEffectActionTarget(6, 0);
        Assert.That(original(), Is.True);
        cell.Effects[0] = new TonePortamentoPatternEffect(0x17);
        Assert.That(original(), Is.False, "equal-looking replacement is a different effect");
        var beforeRebuild = editor.CaptureEffectActionTarget(6, 0);
        Assert.That(beforeRebuild(), Is.True);
        editor.RefreshGrid();
        Assert.That(beforeRebuild(), Is.False);
        var beforeClose = editor.CaptureEffectActionTarget(6, 0);
        Assert.That(beforeClose(), Is.True);
        editor.EndHistorySession();
        Assert.That(beforeClose(), Is.False);
    }

    private static PatternEffectStripControl NewStrip(
        Action<int?, bool, char> insert)
        => new(
            viewportWidth: 280, collapsedWidth: 54, rowHeight: 26,
            requestExpansion: () => { },
            requestSelection: (_, _) => { },
            requestEditNative: _ => { },
            requestInsertNative: (_, _) => { },
            requestInsertNativeEmpty: () => { },
            requestCopyStack: () => { },
            requestPasteStack: () => { },
            requestDelete: _ => { },
            requestInsert: (_, _) => { },
            requestReorder: (_, _) => { },
            requestInsertTracker: insert);

    private static MenuItem[] Items(ContextMenu menu)
        => menu.ItemsSource!.Cast<object>().OfType<MenuItem>().ToArray();

    private static MenuItem[] Items(MenuItem menu)
        => menu.ItemsSource!.Cast<object>().OfType<MenuItem>().ToArray();

    private static void Click(MenuItem item)
        => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static Avalonia.Media.Color StickerColor(int key)
    {
        var palette = PatternEffectStripControl.PaletteForTesting;
        return palette[Math.Abs(key % palette.Count)];
    }

    private static void InvokePicker(
        PatternEditorControl editor, int row, int channel,
        int? index, bool after, char command)
        => editor.InsertTrackerEffectAt(row, channel, index, after, command);
}
