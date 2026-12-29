using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Realtime;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class DataSequencePlaybackShortcutsTests
{
    private static KeyEventArgs Press(Control target, Key key,
        KeyModifiers modifiers = KeyModifiers.None)
    {
        KeyEventArgs args = new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
        };
        target.RaiseEvent(args);
        return args;
    }

    [AvaloniaTest]
    public async Task F6InDataSequenceEditorPlaysThisSequenceFromFirstOrder()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport);
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            DataPatternDefinition pattern =
                PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 1);
            DataSequenceDefinition sequence = SequenceDocumentEditor
                .CreateDataSequence(workspace, "Edited sequence");
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, pattern.Id);
            // The active song's root is intentionally some other Sequence.
            DataSequenceDefinition other = SequenceDocumentEditor
                .CreateDataSequence(workspace, "Other root");
            SequenceDocumentEditor.SetRootSequence(workspace, other);
            SequenceEditorControl editor = Open(window, sequence);

            KeyEventArgs f6 = Press(editor._addStartRow, Key.F6);
            Assert.That(f6.Handled, Is.True);
            await Dispatcher.UIThread.InvokeAsync(() => { });

            Assert.That(transport.PlaySequenceId, Is.EqualTo(sequence.Id));
            Assert.That(transport.PlaySequencePosition, Is.Null,
                "Data Sequence F6 starts at order zero, not the song root");
            Assert.That(transport.PlayPatternId, Is.Null);
            Assert.That(workspace.Document.RootSequenceId, Is.EqualTo(other.Id));
            Assert.That(Press(editor, Key.F6, KeyModifiers.Control).Handled, Is.False);
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task F6InProjectedTrackerRestartsSequenceAndShiftF6RepeatsCursorPattern()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport);
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            var first = PatternDocumentEditor.CreateDataPattern(workspace, "First", 8, 1);
            var second = PatternDocumentEditor.CreateDataPattern(workspace, "Second", 8, 1);
            var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "Edited arrangement");
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, first.Id);
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 1, second.Id);
            var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 1);
            window.ShowPatternEditor(context, () => { }, "Back", "Testing", null, null);
            var editor = (PatternEditorControl)window._mainContent.Content!;
            editor.SetCursorPositionForTesting(10, 0, PatternCellField.Note);
            Assert.That(Press(editor, Key.F6).Handled, Is.True);
            await Dispatcher.UIThread.InvokeAsync(() => { });
            Assert.That(transport.PlaySequenceId, Is.EqualTo(sequence.Id));
            Assert.That(transport.PlaySequencePosition, Is.Null);
            Assert.That(Press(editor, Key.F6, KeyModifiers.Shift).Handled, Is.True);
            await Dispatcher.UIThread.InvokeAsync(() => { });
            Assert.That(transport.PlayPatternId, Is.EqualTo(second.Id));
            Assert.That(transport.PlayPatternStartRow, Is.Zero);
            Assert.That(transport.PlayPatternRepeat, Is.True);
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public void PlaybackHighlightTracksActualSequenceOccurrenceAndRebuilds()
    {
        DocumentWorkspace workspace = new();
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 1);
        DataPatternDefinition alternate =
            PatternDocumentEditor.CreateDataPattern(workspace, "B", 8, 1);
        DataSequenceDefinition sequence =
            SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
        SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, pattern.Id);
        SequenceDocumentEditor.InsertEntry(workspace, sequence, 1, pattern.Id);
        SequenceDocumentEditor.InsertEntry(workspace, sequence, 2, alternate.Id);

        SequenceEditorControl editor =
            new(workspace, sequence, () => { }, _ => { }, (_, _) => { });
        IReadOnlyDictionary<int, Border> rows = editor.EntryRowsForTesting;
        Color highlightColor = new UserInterfaceConfiguration().PatternPlaybackRowHighlight;
        void AssertPlaying(int? playing)
        {
            for (int i = 0; i < 3; i++)
            {
                if (playing == i)
                    Assert.That(((SolidColorBrush)rows[i].Background!).Color,
                        Is.EqualTo(highlightColor), "order " + i);
                else
                    Assert.That(rows[i].Background, Is.SameAs(Brushes.Transparent),
                        "order " + i);
            }
        }

        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(pattern.Id, 2, sequence.Id, 1));
        AssertPlaying(1);
        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(pattern.Id, 7, sequence.Id, 0));
        AssertPlaying(0);
        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(alternate.Id, 0, sequence.Id, 2));
        AssertPlaying(2);

        editor.RefreshRows();
        AssertPlaying(2);

        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(pattern.Id, 2, sequence.Id, 2));
        AssertPlaying(null); // Order 2 is now B, not A.
        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(pattern.Id, 2, (ObjectId)987U, 1));
        AssertPlaying(null);
        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(pattern.Id, 2, null, null));
        AssertPlaying(null);
        editor.SetPlaybackPosition(
            new PlaybackPatternPosition(pattern.Id, 2, sequence.Id, 1));
        AssertPlaying(1);
        editor.SetPlaybackPosition(null);
        AssertPlaying(null);
    }

    [AvaloniaTest]
    public async Task LiveTransportPositionUpdatesCurrentEditorAndClearsOnStop()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport);
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            DataPatternDefinition pattern =
                PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 1);
            DataSequenceDefinition sequence =
                SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
            for (int i = 0; i < 25; i++)
                SequenceDocumentEditor.InsertEntry(workspace, sequence, i, pattern.Id);

            transport.PublishPosition(
                new PlaybackPatternPosition(pattern.Id, 2, sequence.Id, 1));
            SequenceEditorControl editor = Open(window, sequence);
            IReadOnlyDictionary<int, Border> rows = editor.EntryRowsForTesting;
            Assert.That(rows[1].Background, Is.Not.SameAs(Brushes.Transparent),
                "opening during active playback adopts the transport position");

            transport.PublishPosition(
                new PlaybackPatternPosition(pattern.Id, 3, sequence.Id, 23));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { },
                DispatcherPriority.Loaded);
            Assert.That(rows[1].Background, Is.SameAs(Brushes.Transparent));
            Assert.That(rows[23].Background, Is.Not.SameAs(Brushes.Transparent));
            ScrollViewer scroll = editor._scroll;
            Assert.That(scroll.Offset.Y, Is.GreaterThan(0),
                "the playing order should be scrolled into view");

            transport.PublishPosition(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(rows[23].Background, Is.SameAs(Brushes.Transparent));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task HeldPositionBurstReconcilesLatestOccurrenceAndSnapshotOnlyChanges()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport);
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 1);
            var alternate = PatternDocumentEditor.CreateDataPattern(workspace, "B", 8, 1);
            var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "A/B/A");
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, pattern.Id);
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 1, alternate.Id);
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 2, pattern.Id);
            var editor = Open(window, sequence);
            async Task Settle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Settle();
            int before = transport.PresentationReads;
            for (int i = 0; i < 10_000; i++)
                transport.PublishPosition(new(pattern.Id, i % 8, sequence.Id, 0));
            transport.PublishPosition(null);
            transport.StartTimeline(workspace.Document);
            transport.PublishPosition(new(pattern.Id, 7, sequence.Id, 2));
            Assert.That(transport.PresentationReads, Is.EqualTo(before),
                "publishing does not read/perform UI work, even on the UI thread");
            await Settle();
            Assert.That(transport.PresentationReads, Is.EqualTo(before + 1));
            Assert.That(editor.EntryRowsForTesting[0].Background, Is.SameAs(Brushes.Transparent));
            Assert.That(editor.EntryRowsForTesting[2].Background, Is.Not.SameAs(Brushes.Transparent));

            // Compatibility can change with no row change or event.
            transport.PublishCompatibility(AutomaticRevisionState.Incompatible);
            await Settle();
            Assert.That(editor.EntryRowsForTesting[2].Background, Is.SameAs(Brushes.Transparent));
            transport.PublishCompatibility(AutomaticRevisionState.Current);
            await Settle();
            Assert.That(editor.EntryRowsForTesting[2].Background, Is.Not.SameAs(Brushes.Transparent));

            // Equal IDs/coordinates from another document are not aliases.
            transport.StartTimeline(new SongDocument());
            transport.PublishPosition(new(pattern.Id, 7, sequence.Id, 2));
            await Settle();
            Assert.That(editor.EntryRowsForTesting[2].Background, Is.SameAs(Brushes.Transparent));
            transport.StartTimeline(workspace.Document);
            transport.PublishPosition(new(pattern.Id, 7, sequence.Id, 2));
            // Switch editors without waiting and without another row event.
            var replacement = Open(window, sequence);
            Assert.That(replacement.EntryRowsForTesting[2].Background, Is.Not.SameAs(Brushes.Transparent));
            await Settle();
            Assert.That(editor.EntryRowsForTesting[2].Background, Is.SameAs(Brushes.Transparent));
            Assert.That(replacement.EntryRowsForTesting[2].Background, Is.Not.SameAs(Brushes.Transparent));
            transport.PublishPosition(null);
            await Settle();
            Assert.That(replacement.EntryRowsForTesting[2].Background, Is.SameAs(Brushes.Transparent));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task HeldCallbackAfterWindowClosureDoesNotReadDisposedTransport()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport);
        var workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 1);
        var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "S");
        SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, pattern.Id);
        Open(window, sequence);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        transport.PublishPosition(new(pattern.Id, 0, sequence.Id, 0));
        workspace.New();
        window.Close();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(transport.Disposed, Is.True);
        Assert.That(transport.ReadsAfterDispose, Is.Zero);
    }

    [AvaloniaTest]
    public async Task FourAndEightInMainWindowForwardActualSequenceOccurrenceRowAndChannel()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport);
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Repeated", 3, 2);
            var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "Sequence");
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, pattern.Id);
            SequenceDocumentEditor.InsertEntry(workspace, sequence, 1, pattern.Id);
            var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
            window.ShowPatternEditor(context, () => { }, "Back", "Testing", null, null);
            var editor = (PatternEditorControl)window._mainContent.Content!;
            for (int display = 0; display < 4; display++)
            {
                bool selected = display % 2 == 0;
                var key = new KeyEventArgs { Key = selected ? Key.D4 : Key.D8,
                    PhysicalKey = selected ? PhysicalKey.Digit4 : PhysicalKey.Digit8 };
                await editor.OnCellKeyDownAsync(display, 1, key);
                Assert.That(key.Handled, Is.True);
            }
            Assert.That(transport.ManualRows.Select(x => x.Cursor), Is.EqualTo(new[]
            {
                new PatternEditorPlaybackCursor(pattern.Id, 0, sequence.Id, 0),
                new PatternEditorPlaybackCursor(pattern.Id, 1, sequence.Id, 0),
                new PatternEditorPlaybackCursor(pattern.Id, 2, sequence.Id, 0),
                new PatternEditorPlaybackCursor(pattern.Id, 0, sequence.Id, 1),
            }));
            Assert.That(transport.ManualRows.All(x => ReferenceEquals(x.Document, workspace.Document)
                && x.Timestamp.HasValue), Is.True);
            Assert.That(transport.ManualRows.Select(x => x.SelectedChannel),
                Is.EqualTo(new int?[] { 1, null, 1, null }));
            Assert.That(transport.AdHocCalls, Is.Zero);
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(4));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task F7InitialFollowPreservesManualViewportAndNextRowTracksSignedDelta()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport) { Width = 1000, Height = 800 };
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Long", 72, 6);
            var context = PatternEditorContext.ForPattern(workspace.Document, pattern);
            window.ShowPatternEditor(context, () => { }, "Back", "Testing", null, null);
            var editor = (PatternEditorControl)window._mainContent.Content!;
            var scroll = editor._scroll;
            var headers = editor.RowHeadersForTesting;
            var grid = editor.PatternGridForTesting!;
            async Task Settle()
            {
                window.UpdateLayout();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
            }
            double Top(int row) => headers[row].TranslatePoint(default, grid)!.Value.Y;
            double Center(int row) => Top(row) + headers[row].Bounds.Height / 2;
            await Settle();
            Assert.That(scroll.Viewport.Height, Is.GreaterThan(4 * headers[0].Bounds.Height));
            const int first = 35;
            editor.SetCursorPositionForTesting(first, 0, PatternCellField.Note);
            scroll.Offset = new Vector(50, Center(first) - scroll.Viewport.Height * 0.65);
            await Settle();
            Vector before = scroll.Offset;
            Assert.That(Center(first) - before.Y, Is.GreaterThan(scroll.Viewport.Height / 2));
            Assert.That(Top(first + 1) + headers[first + 1].Bounds.Height,
                Is.LessThanOrEqualTo(before.Y + scroll.Viewport.Height));
            Assert.That(Press(editor, Key.F7).Handled, Is.True);
            Assert.That(transport.PlayPatternId, Is.EqualTo(pattern.Id));
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y, Is.EqualTo(before.Y).Within(0.5));
            Assert.That(scroll.Offset.X, Is.EqualTo(before.X).Within(0.5));

            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first + 1, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y,
                Is.EqualTo(before.Y + Center(first + 1) - Center(first)).Within(0.5));
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(first));
            Assert.That(scroll.Offset.X, Is.EqualTo(before.X).Within(0.5));

            // Restart while a previous highlight is present. The transport
            // clears its old position before publishing the new timeline.
            scroll.Offset = new Vector(before.X, Top(first) + 5);
            await Settle();
            Assert.That(Press(editor, Key.F7).Handled, Is.True);
            transport.PublishPosition(null);
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y, Is.EqualTo(Top(first)).Within(0.5));
            Assert.That(scroll.Offset.X, Is.EqualTo(before.X).Within(0.5));
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(first));

            // Start below the viewport, reveal to its very bottom, then
            // advance repeatedly. Each successor is initially offscreen.
            scroll.Offset = new Vector(before.X, Top(first) - scroll.Viewport.Height - 5);
            await Settle();
            Assert.That(Press(editor, Key.F7).Handled, Is.True);
            transport.PublishPosition(null);
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first, null, null));
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first + 2, null, null));
            await Settle();
            double Bottom(int row) => Top(row) + headers[row].Bounds.Height;
            Assert.That(scroll.Offset.Y, Is.EqualTo(Bottom(first + 2) - scroll.Viewport.Height).Within(0.5),
                "policy A reveals the current row, not the skipped requested start");
            for (int row = first + 3; row <= first + 5; row++)
            {
                transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, row, null, null));
                await Settle();
                Assert.That(scroll.Offset.Y,
                    Is.EqualTo(Bottom(row) - scroll.Viewport.Height).Within(0.5));
            }
            // A discontinuous offscreen jump must still center.
            int jump = first + 12;
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, jump, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y, Is.EqualTo(Center(jump) - scroll.Viewport.Height / 2).Within(0.5));
            Assert.That(scroll.Offset.X, Is.EqualTo(before.X).Within(0.5));
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(first));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SupersededF7IntentCannotRevealUnrelatedEqualCoordinate()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport) { Width = 1000, Height = 800 };
        var workspace = window._workspace;
        window.Show();
        try
        {
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Long", 72, 2);
            window.ShowPatternEditor(PatternEditorContext.ForPattern(workspace.Document, pattern),
                () => { }, "Back", "Testing", null, null);
            var editor = (PatternEditorControl)window._mainContent.Content!;
            const int row = 35;
            editor.SetCursorPositionForTesting(row, 0, PatternCellField.Note);
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var header = editor.RowHeadersForTesting[row];
            double top = header.TranslatePoint(default, editor.PatternGridForTesting!)!.Value.Y;
            double center = top + header.Bounds.Height / 2;
            var scroll = editor._scroll;
            scroll.Offset = new Vector(0, top - scroll.Viewport.Height - 5);
            Assert.That(Press(editor, Key.F7).Handled, Is.True);
            transport.PublishPosition(new(pattern.Id, row, null, null));
            // The new timeline has no F7 provenance, even with equal coordinates.
            transport.StartTimeline(workspace.Document);
            transport.PublishPosition(new(pattern.Id, row, null, null));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(scroll.Offset.Y, Is.EqualTo(center - scroll.Viewport.Height / 2).Within(0.5));
            // A temporary null lookup of a matching request must not consume F7.
            scroll.Offset = new Vector(0, top - scroll.Viewport.Height - 5);
            Assert.That(Press(editor, Key.F7).Handled, Is.True);
            transport.PublishPosition(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            transport.PublishPosition(new(pattern.Id, row, null, null));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(scroll.Offset.Y,
                Is.EqualTo(top + header.Bounds.Height - scroll.Viewport.Height).Within(0.5));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PreparationBarResizeKeepsPlaybackRowDockedToBottomThroughAdvance()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport) { Width = 1000, Height = 800 };
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            window._preparationTimer.Stop();
            var indicator = window._preparationIndicator;
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Long", 72, 6);
            var context = PatternEditorContext.ForPattern(workspace.Document, pattern);
            window.ShowPatternEditor(context, () => { }, "Back", "Testing", null, null);
            var editor = (PatternEditorControl)window._mainContent.Content!;
            var scroll = editor._scroll;
            var headers = editor.RowHeadersForTesting;
            var grid = editor.PatternGridForTesting!;
            async Task Settle()
            {
                window.UpdateLayout();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
            }
            double Top(int row) => headers[row].TranslatePoint(default, grid)!.Value.Y;
            double Bottom(int row) => Top(row) + headers[row].Bounds.Height;
            await Settle();
            const int first = 35;
            editor.SetCursorPositionForTesting(first, 0, PatternCellField.Note);
            scroll.Offset = new Vector(50, Top(first) - scroll.Viewport.Height - 5);
            await Settle();
            double fullHeight = scroll.Viewport.Height;
            double horizontal = scroll.Offset.X;
            Assert.That(Press(editor, Key.F7).Handled, Is.True);
            // Initial F7 reveal and external resize before the next
            // settled layout, exactly the race with the progress bar.
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first, null, null));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(scroll.Offset.Y, Is.EqualTo(Bottom(first) - fullHeight).Within(0.5));
            indicator.IsVisible = true;
            await Settle();
            Assert.That(scroll.Viewport.Height, Is.LessThan(fullHeight));
            Assert.That(scroll.Offset.Y + scroll.Viewport.Height, Is.EqualTo(Bottom(first)).Within(0.5));

            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, first + 1, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y + scroll.Viewport.Height, Is.EqualTo(Bottom(first + 1)).Within(0.5));
            indicator.IsVisible = false;
            await Settle();
            Assert.That(scroll.Viewport.Height, Is.EqualTo(fullHeight).Within(0.5));
            Assert.That(scroll.Offset.Y + scroll.Viewport.Height, Is.EqualTo(Bottom(first + 1)).Within(0.5));
            Assert.That(scroll.Offset.X, Is.EqualTo(horizontal).Within(0.5));
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(first));

            // Without active Follow, use the edit cursor, not the old
            // playback position. Upper-half cursor remains top-relative.
            editor._followCheckbox.IsChecked = false;
            scroll.Offset = new Vector(horizontal, Top(first) - 20);
            await Settle();
            double upper = scroll.Offset.Y;
            indicator.IsVisible = true;
            await Settle();
            Assert.That(scroll.Offset.Y, Is.EqualTo(upper).Within(0.5));
            indicator.IsVisible = false;
            await Settle();
            Assert.That(scroll.Offset.Y, Is.EqualTo(upper).Within(0.5));

            // Edit cursor bottom docking without playback-follow.
            scroll.Offset = new Vector(horizontal, Bottom(first) - fullHeight);
            await Settle();
            indicator.IsVisible = true;
            await Settle();
            Assert.That(scroll.Offset.Y + scroll.Viewport.Height, Is.EqualTo(Bottom(first)).Within(0.5));
            indicator.IsVisible = false;
            await Settle();
            Assert.That(scroll.Offset.Y + scroll.Viewport.Height, Is.EqualTo(Bottom(first)).Within(0.5));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ReenablingFollowMinimallyRevealsCurrentRowAndTracksNextAdvance()
    {
        RecordingTransport transport = new();
        MainWindow window = new(transport) { Width = 1000, Height = 800 };
        DocumentWorkspace workspace = window._workspace;
        transport.PresentationDocument = workspace.Document;
        window.Show();
        try
        {
            window._preparationTimer.Stop();
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Long", 72, 6);
            var context = PatternEditorContext.ForPattern(workspace.Document, pattern);
            window.ShowPatternEditor(context, () => { }, "Back", "Testing", null, null);
            var editor = (PatternEditorControl)window._mainContent.Content!;
            var scroll = editor._scroll;
            var headers = editor.RowHeadersForTesting;
            var grid = editor.PatternGridForTesting!;
            var follow = editor._followCheckbox;
            async Task Settle()
            {
                window.UpdateLayout();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
            }
            double Top(int row) => headers[row].TranslatePoint(default, grid)!.Value.Y;
            double Bottom(int row) => Top(row) + headers[row].Bounds.Height;
            double Center(int row) => (Top(row) + Bottom(row)) / 2;
            await Settle();
            const int playing = 35;
            int editRow = editor.CursorForTesting.Row;
            follow.IsChecked = false;
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, playing, null, null));
            await Settle();
            scroll.Offset = new Vector(50, Center(playing) - scroll.Viewport.Height * 0.65);
            await Settle();
            Vector before = scroll.Offset;
            follow.IsChecked = true;
            await Settle();
            Assert.That(scroll.Offset.Y, Is.EqualTo(before.Y).Within(0.5));
            Assert.That(scroll.Offset.X, Is.EqualTo(before.X).Within(0.5));
            // Next visible advance follows the ordinary signed row-center delta.
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, playing + 1, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y,
                Is.EqualTo(before.Y + Center(playing + 1) - Center(playing)).Within(0.5));

            // Rejoin with the highlight wholly/partly outside either edge.
            foreach (double requested in new[] { Top(playing + 1) + 5, Bottom(playing + 1) + 5,
                Bottom(playing + 1) - scroll.Viewport.Height - 5,
                Top(playing + 1) - scroll.Viewport.Height - 5 })
            {
                follow.IsChecked = false;
                scroll.Offset = new Vector(before.X, requested);
                await Settle();
                double expected = scroll.Offset.Y > Top(playing + 1)
                    ? Top(playing + 1) : Bottom(playing + 1) - scroll.Viewport.Height;
                follow.IsChecked = true;
                await Settle();
                Assert.That(scroll.Offset.Y, Is.EqualTo(expected).Within(0.5));
                Assert.That(scroll.Offset.X, Is.EqualTo(before.X).Within(0.5));
            }
            // Last rejoin leaves the highlight at the bottom; the next
            // offscreen immediate successor keeps that bottom position.
            transport.PublishPosition(new PlaybackPatternPosition(pattern.Id, playing + 2, null, null));
            await Settle();
            Assert.That(scroll.Offset.Y + scroll.Viewport.Height,
                Is.EqualTo(Bottom(playing + 2)).Within(0.5));
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(editRow));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    private static SequenceEditorControl Open(
        MainWindow window, DataSequenceDefinition sequence)
    {
        window.ShowSequenceEditor(sequence, null);
        window.UpdateLayout();
        return (SequenceEditorControl)window._mainContent.Content!;
    }

    private sealed class RecordingTransport :
        ISongPlaybackTransport, IPlaybackPositionTransport, IPlaybackCursorStartTransport,
        IPlaybackSnapshotTransport, IManualPatternPlaybackTransport
    {
        public List<(SongDocument Document, PatternEditorPlaybackCursor Cursor, long? Timestamp, int? SelectedChannel)> ManualRows { get; } = [];
        public int AdHocCalls { get; private set; }
        public Task AuditionPatternRowAsync(SongDocument document, ObjectId patternId, int row,
            ObjectId? sequenceId = null, int? sequenceEntryIndex = null, long? inputTimestamp = null,
            int? selectedChannel = null, DataPatternDefinition.CapturedRow? capture = null)
        {
            ManualRows.Add((document, new(patternId, row, sequenceId, sequenceEntryIndex), inputTimestamp, selectedChannel));
            return Task.CompletedTask;
        }
        public ObjectId? PlaySequenceId { get; private set; }
        public SequencePlaybackPosition? PlaySequencePosition { get; private set; }
        public ObjectId? PlayPatternId { get; private set; }
        public int PlayPatternStartRow { get; private set; }
        public bool PlayPatternRepeat { get; private set; }
        private PlaybackPresentationState _presentation;
        public SongDocument? PresentationDocument
        {
            get => _presentation.Snapshot.SourceDocument;
            set => _presentation = _presentation with
            {
                Snapshot = new(_presentation.Snapshot.Generation + 1, value, value?.AudioRevision ?? 0),
            };
        }
        public int PresentationReads { get; private set; }
        public int ReadsAfterDispose { get; private set; }
        public bool Disposed { get; private set; }
        public PlaybackPresentationState CurrentPlaybackPresentation
        {
            get
            {
                PresentationReads++;
                if (Disposed) ReadsAfterDispose++;
                return _presentation;
            }
        }
        public PlaybackSnapshotInfo CurrentPlaybackSnapshot => _presentation.Snapshot;
        public PlaybackPatternPosition? CurrentPlaybackPosition => _presentation.Position;
        public event EventHandler<PlaybackPositionChangedEventArgs>? PlaybackPositionChanged;
        public event EventHandler? PlaybackPresentationInvalidated;
        public event EventHandler<PlaybackSnapshotChangedEventArgs>? PlaybackSnapshotChanged;

        public void PublishPosition(PlaybackPatternPosition? position)
        {
            _presentation = _presentation with
            {
                Position = position,
                PositionVersion = _presentation.PositionVersion + 1,
            };
            PlaybackPresentationInvalidated?.Invoke(this, EventArgs.Empty);
            PlaybackPositionChanged?.Invoke(this, new PlaybackPositionChangedEventArgs(position));
        }

        public void PublishCompatibility(AutomaticRevisionState state)
        {
            _presentation = _presentation with
            {
                Snapshot = _presentation.Snapshot with
                {
                    Generation = _presentation.Snapshot.Generation + 1,
                    AutomaticRevision = state,
                },
            };
            PlaybackSnapshotChanged?.Invoke(this, new(_presentation.Snapshot));
        }

        public void StartTimeline(SongDocument document, long? cursorStartId = null)
        {
            PresentationDocument = document;
            _presentation = _presentation with
            {
                TimelineId = _presentation.TimelineId + 1,
                CursorStartId = cursorStartId,
            };
            PublishPosition(null);
            PlaybackSnapshotChanged?.Invoke(this, new(_presentation.Snapshot));
        }

        public Task PlayFromCursorAsync(SongDocument document, PlaybackStartLocation start,
            long cursorStartId)
        {
            // Model completion of preparation with a timeline installed,
            // but presentation-clock lookup not yet available.
            switch (start)
            {
                case SequencePlaybackStartLocation sequence:
                    PlaySequenceId = sequence.SequenceId;
                    PlaySequencePosition = new(sequence.Order, sequence.Row);
                    break;
                case PatternPlaybackStartLocation pattern:
                    PlayPatternId = pattern.PatternId;
                    PlayPatternStartRow = pattern.Row;
                    PlayPatternRepeat = false;
                    break;
            }
            StartTimeline(document, cursorStartId);
            return Task.CompletedTask;
        }

        public Task PlaySongAsync(SongDocument document) => Task.CompletedTask;

        public Task PlaySequenceAsync(
            SongDocument document, ObjectId sequenceId,
            SequencePlaybackPosition? startPosition = null)
        {
            PlaySequenceId = sequenceId;
            PlaySequencePosition = startPosition;
            StartTimeline(document);
            return Task.CompletedTask;
        }

        public Task PlayPatternAsync(
            SongDocument document, ObjectId patternId,
            int startRow = 0, bool repeat = false)
        {
            PlayPatternId = patternId;
            PlayPatternStartRow = startRow;
            PlayPatternRepeat = repeat;
            StartTimeline(document);
            return Task.CompletedTask;
        }

        public Task PlayAdHocAsync(SongDocument document, NoteSchedule schedule)
        {
            AdHocCalls++;
            return Task.CompletedTask;
        }

        public Task SendLiveEventAsync(SongDocument document,
            ChannelTarget target, IReadOnlyList<NoteCommand> commands)
            => Task.CompletedTask;

        public Task StopAsync()
        {
            PresentationDocument = null;
            _presentation = _presentation with { TimelineId = _presentation.TimelineId + 1, CursorStartId = null };
            PublishPosition(null);
            PlaybackSnapshotChanged?.Invoke(this, new(_presentation.Snapshot));
            return Task.CompletedTask;
        }
        public void Dispose() => Disposed = true;
    }
}
