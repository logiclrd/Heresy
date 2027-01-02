using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heresy.Core.Assets;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternGridSurfaceInputTests
{
    private static void Frame(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static (Window Window, PatternEditorControl Editor, PatternGridSurface Surface, ScrollViewer Scroll)
        Open(DocumentWorkspace workspace, DataPatternDefinition pattern)
    {
        Window window = new() { Width = 1100, Height = 800 };
        PatternEditorControl editor = new(window, workspace,
            PatternEditorContext.ForPattern(workspace.Document, pattern), () => { }, _ => { });
        window.Content = editor;
        window.Show();
        Frame(window);
        var surface = editor.DrawingSurfaceForTesting!;
        Assert.That(surface.Focus(), Is.True);
        Frame(window);

        Assert.That(surface.GetVisualChildren(), Is.Empty);
        Assert.That(surface.IsKeyboardFocusWithin, Is.True);
        return (window, editor, surface, surface.GetVisualAncestors().OfType<ScrollViewer>().First());
    }

    private static Rect Cell(PatternGridSurface surface, int row, int channel)
    {
        Assert.That(surface.Geometry.TryGetCellBounds(row, channel, out Rect bounds), Is.True);
        return bounds;
    }

    private static Point WindowPoint(PatternGridSurface surface, Window window, Point local)
        => surface.TranslatePoint(local, window)!.Value;

    private static void Click(Window window, Point point, MouseButton button = MouseButton.Left)
    {
        window.MouseMove(point);
        window.MouseDown(point, button);
        window.MouseUp(point, button);
        Frame(window);
    }

    private static void KeyPress(Window window, Key key, PhysicalKey physical, string text = "",
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, text);
        window.KeyRelease(key, modifiers, physical, text);
        Frame(window);
    }

    [AvaloniaTest]
    public void AutomationPeerDescribesLogicalFocusWithoutRealizingOffscreenCells()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Accessible", 128, 8);
        pattern.Grid.GetOrCreateCell(127, 7).Note = new PatternNoteOff();
        var test = Open(workspace, pattern);
        try
        {
            var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(test.Surface)!;
            Assert.That(peer.GetAutomationControlType(), Is.EqualTo(OperatingSystem.IsWindows()
                ? AutomationControlType.Custom : AutomationControlType.DataGrid));
            Assert.That(peer.GetLocalizedControlType(), Is.EqualTo(OperatingSystem.IsWindows()
                ? "pattern grid" : "data grid"));
            Assert.That(peer.GetLiveSetting(), Is.EqualTo(OperatingSystem.IsLinux()
                ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Off));
            Assert.That(peer.GetName(), Is.EqualTo("Pattern Accessible, Row 0, Channel 1: empty"));
            int count = test.Editor.DrawingPainterForTesting!.RetainedCells;
            test.Editor.SetCursorPositionForTesting(127,7,PatternCellField.Octave);
            test.Editor.RefreshCursorVisuals();
            Assert.That(peer.GetName(), Is.EqualTo("Row 127 Channel 8: OFF"));
            Assert.That(peer.GetHelpText(), Is.EqualTo("Pattern Accessible, Row 127, Channel 8: OFF. Octave: not set"));
            Assert.That(test.Editor.DrawingPainterForTesting!.RetainedCells, Is.EqualTo(count));
            Assert.That(test.Surface.GetVisualChildren(), Is.Empty);
        }
        finally { test.Window.Close(); }
    }

    [AvaloniaTest]
    public void AccessibilityAnnouncesContextWithoutLosingCompleteDescription()
    {
        DocumentWorkspace workspace = new();
        var source = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new SampleDefinition(source, "Supersaw #3",
            new ExternalAssetReference(Path.GetFullPath("supersaw.wav"))));
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Accessible", 128, 8);
        var cell = pattern.Grid.GetOrCreateCell(0, 0);
        cell.Note = new StartPatternNote(pitchMultiplier: Math.Pow(2, 3.0 / 12));
        cell.SourceId = source;
        cell.Volume = .5;
        cell.Effects.Add(new TrackerSpeedPatternEffect(8));
        cell.Effects.Add(new TonePortamentoPatternEffect(0x18));
        cell.Effects.Add(new SetTempoPatternEffect(128));
        pattern.Grid.GetOrCreateCell(12, 0).Note = cell.Note;
        pattern.Grid.GetOrCreateCell(12, 2).Note = new StartPatternNote(pitchMultiplier: Math.Pow(2, 5.0 / 12));

        var (window, editor, surface, scroll) = Open(workspace, pattern);
        try
        {
            var peer = ControlAutomationPeer.CreatePeerForElement(surface)!;
            const string full = "Pattern Accessible, Row 0, Channel 1: D sharp 4 Supersaw #3 Volume 32 with effects";
            Assert.That(peer.GetName(), Is.EqualTo(full));
            Assert.That(Heresy.UserInterface.ViewModels.PatternCellViewModel.Create(
                workspace.Document, pattern, 0, 0).NoteText, Is.EqualTo("D#4"));

            var names = new System.Collections.Generic.List<string>();
            peer.PropertyChanged += (_, change) =>
            {
                if (change.Property != AutomationElementIdentifiers.NameProperty) return;
                Assert.That(peer.GetName(), Is.EqualTo(change.NewValue), "native requery sees published state");
                names.Add((string)change.NewValue!);
            };
            void Move(int row, int channel, PatternCellField field, string expected)
            {
                int before = names.Count;
                editor.SetCursorPositionForTesting(row, channel, field);
                editor.RefreshCursorVisuals();
                Assert.That(peer.GetName(), Is.EqualTo(expected));
                Assert.That(names.Count, Is.EqualTo(before + 1));
                Assert.That(names[^1], Is.EqualTo(expected));
            }

            Move(0, 0, PatternCellField.Octave, "Octave: 4");
            Assert.That(peer.GetHelpText(), Is.EqualTo(full + ". Octave: 4"));
            Move(0, 0, PatternCellField.Source, "Source: Supersaw #3");
            Move(0, 0, PatternCellField.Volume, "Volume: 32");
            cell.Volume = .75;
            editor.RefreshCell(0, 0);
            Assert.That(peer.GetName(), Is.EqualTo("Volume: 48"));
            Assert.That(peer.GetHelpText(), Does.Contain("Volume 48 with effects. Volume: 48"));

            Move(0, 0, PatternCellField.EffectCommand, "3 effects: A 08, G 18 and Set tempo");
            editor.SetExpandedCursorSelectionForTesting(cell, 0, ExpandedEffectField.Command);
            editor.RefreshCursorVisuals();
            Assert.That(peer.GetName(), Is.EqualTo("First effect: A 08"));
            editor.SetExpandedCursorSelectionForTesting(cell, 0, ExpandedEffectField.Parameter);
            editor.RefreshCursorVisuals();
            Assert.That(peer.GetName(), Is.EqualTo("Parameter: 08"));
            editor.SetExpandedCursorSelectionForTesting(cell, 1, ExpandedEffectField.Command);
            editor.RefreshCursorVisuals();
            Assert.That(peer.GetName(), Is.EqualTo("Effect 2: G 18"));
            editor.SetExpandedCursorSelectionForTesting(cell, 2, ExpandedEffectField.Native);
            editor.RefreshCursorVisuals();
            Assert.That(peer.GetName(), Is.EqualTo("Effect 3, last effect: Set tempo"));

            Move(12, 0, PatternCellField.Note, "Row 12: D sharp 4");
            Move(12, 2, PatternCellField.Note, "Channel 3: F-4");
            Move(19, 3, PatternCellField.Note, "Row 19 Channel 4: empty");
            Move(19, 3, PatternCellField.EffectCommand, "No effects");
            int before = names.Count;
            editor.RefreshCursorVisuals();
            editor.SetSelectionRegionForTesting(new PatternSelectionRegion(19, 3, 20, 4));
            editor.RefreshCursorVisuals();
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
            Frame(window);
            Assert.That(peer.GetName(), Is.EqualTo("No effects"));
            Assert.That(names.Count, Is.EqualTo(before));

            Assert.That(editor._noteSource.Focus(), Is.True);
            Frame(window);
            Assert.That(names.Count, Is.EqualTo(before), "leaving the grid does not announce its full name");
            Assert.That(surface.Focus(), Is.True);
            Frame(window);
            Assert.That(peer.GetName(), Is.EqualTo("Pattern Accessible, Row 19, Channel 4: empty"));
            Assert.That(names.Count, Is.EqualTo(before + 1), "focus return republishes the full name");
            Assert.That(peer.GetHelpText(), Is.EqualTo("Pattern Accessible, Row 19, Channel 4: empty. No effects"));
        }
        finally { window.Close(); }
    }

    [Test]
    public void AccessibleOccurrenceAndLargeStackAreUnambiguousAndBounded()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Repeat", 32, 2);
        var cell = pattern.Grid.GetOrCreateCell(12, 0);
        for (int index = 0; index < 1000; index++)
            cell.Effects.Add(new TrackerSpeedPatternEffect(8));
        var cursor = new PatternEffectCursor(12, 0, PatternCellField.EffectCommand);
        var first = PatternGridAccessibleCursor.Capture(workspace.Document, new PatternEditorRow(pattern, 12, 0, false), cursor, null);
        var second = PatternGridAccessibleCursor.Capture(workspace.Document, new PatternEditorRow(pattern, 12, 2, false), cursor, null);
        Assert.That(second.ChangeFrom(first), Is.EqualTo("Pattern Repeat, order 3, Row 12, Channel 1: with effects"));
        Assert.That(second.FieldSummary, Does.StartWith("1000 effects: A 08"));
        Assert.That(second.FieldSummary, Does.EndWith("and 992 more"));
        cursor.SetExpandedSelection(cell, 999, ExpandedEffectField.Parameter);
        var last = PatternGridAccessibleCursor.Capture(workspace.Document, new PatternEditorRow(pattern, 12, 2, false), cursor, null);
        Assert.That(last.ChangeFrom(second), Is.EqualTo("Effect 1000, last effect: A 08"));
        Assert.That(last.Description, Does.EndWith("Parameter: 08"));
    }

    [AvaloniaTest]
    public void LogicalFieldHitKeyboardAndFarRevealUseNoRealizedCells()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Surface", 128, 5);
        pattern.Grid[0, 0] = new PatternCell { Note = new PatternNoteOff(), Volume = .75 };
        var (window, editor, surface, scroll) = Open(workspace, pattern);
        try
        {
            var cell = Cell(surface, 0, 0);
            Assert.That(editor.DrawingPainterForTesting!.TryGetCellGeometry(0, 0, out var fields), Is.True);
            Click(window, WindowPoint(surface, window, cell.Position + new Vector(fields.Octave.Center.X, 14)));
            Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Octave));
            Click(window, WindowPoint(surface, window, cell.Position + new Vector(fields.Source.Center.X, 14)));
            Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Source));
            KeyPress(window, Key.Right, PhysicalKey.ArrowRight);
            Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Volume));

            KeyPress(window, Key.PageDown, PhysicalKey.PageDown);
            int firstPage = editor.CursorForTesting.Row;
            Assert.That(firstPage, Is.GreaterThan(0));
            Rect current = Cell(surface, firstPage, 0);
            Assert.That(current.Bottom, Is.LessThanOrEqualTo(scroll.Offset.Y + scroll.Viewport.Height + .01));
            KeyPress(window, Key.End, PhysicalKey.End, modifiers: (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier);
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(127));
            Assert.That(editor.CursorForTesting.Channel, Is.EqualTo(4));
            current = Cell(surface, 127, 4);
            Assert.That(current.Bottom, Is.LessThanOrEqualTo(scroll.Offset.Y + scroll.Viewport.Height + .01));
            Assert.That(current.Right, Is.LessThanOrEqualTo(scroll.Offset.X + scroll.Viewport.Width + .01));

            scroll.Offset = default;
            Frame(window);
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(127), "manual scroll is not navigation");
            Assert.That(surface.IsKeyboardFocusWithin, Is.True);

        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void CursorRevealAvoidsFluentOverlayScrollBars()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Overlay", 128, 16);
        var (window, editor, surface, scroll) = Open(workspace, pattern);
        try
        {
            var presenter = scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
            var bars = scroll.GetVisualDescendants().OfType<ScrollBar>().ToArray();
            var h = bars.Single(b => b.Orientation == Orientation.Horizontal);
            var v = bars.Single(b => b.Orientation == Orientation.Vertical);
            var viewport = scroll.Viewport;
            var extent = scroll.Extent;
            var usable = new Rect(viewport);
            double right = new Rect(v.TranslatePoint(default, presenter)!.Value, v.Bounds.Size).Left;
            double bottom = new Rect(h.TranslatePoint(default, presenter)!.Value, h.Bounds.Size).Top;
            Assert.That(right, Is.LessThan(usable.Right), "Fluent vertical scrollbar overlays viewport");
            Assert.That(bottom, Is.LessThan(usable.Bottom), "Fluent horizontal scrollbar overlays viewport");

            var target = Cell(surface, 40, 10);
            editor.SetCursorPositionForTesting(39, 10, PatternCellField.Note);
            editor.RefreshCursorVisuals();
            var initial = new Vector(target.Right - viewport.Width, target.Bottom - viewport.Height);
            scroll.Offset = initial;
            Frame(window);
            Assert.That(scroll.Offset, Is.EqualTo(initial), "manual scroll is not revelation");

            KeyPress(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(40));
            Assert.That(target.Right, Is.EqualTo(scroll.Offset.X + right).Within(.01));
            Assert.That(target.Bottom, Is.EqualTo(scroll.Offset.Y + bottom).Within(.01));
            Assert.That(scroll.Viewport, Is.EqualTo(viewport));
            Assert.That(scroll.Extent, Is.EqualTo(extent));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void OctaveSelectionShortcutsReachLogicalSelectionInsteadOfPianoSuppression()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Surface", 64, 3);
        pattern.Grid.GetOrCreateCell(2, 1).Note = new StartPatternNote();
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            editor.SetCursorPositionForTesting(2, 1, PatternCellField.Octave);
            editor.RefreshCursorVisuals();
            uint revision = workspace.Document.AudioRevision;
            KeyPress(window, Key.D, PhysicalKey.D, modifiers: RawInputModifiers.Alt);
            Assert.That(editor.SelectionRegionForTesting, Is.EqualTo(
                new PatternSelectionRegion(2, 1, 2 + pattern.MajorHighlightRows - 1, 1)));
            // Layout-dependent logical L may occupy a tracker piano key
            // position (e.g. Dvorak L at QWERTY P).
            KeyPress(window, Key.L, PhysicalKey.P, modifiers: RawInputModifiers.Alt);
            Assert.That(editor.SelectionRegionForTesting, Is.EqualTo(new PatternSelectionRegion(0, 1, 63, 1)));
            KeyPress(window, Key.L, PhysicalKey.L, modifiers: RawInputModifiers.Alt);
            Assert.That(editor.SelectionRegionForTesting, Is.EqualTo(new PatternSelectionRegion(0, 0, 63, 2)));
            Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Octave));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
            Assert.That(surface.IsKeyboardFocusWithin, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void FileExitShortcutBubblesFromEveryLogicalField()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Surface", 8, 1);
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            int count = 0;
            window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (ApplicationShortcutKeys.Matches(e, Key.Q))
                {
                    count++;
                    e.Handled = true; // observe the same route MainWindow uses, without closing
                }
            }, RoutingStrategies.Bubble);
            foreach (var field in new[] { PatternCellField.Note, PatternCellField.Octave,
                PatternCellField.Source, PatternCellField.Volume, PatternCellField.EffectCommand,
                PatternCellField.EffectParameter })
            {
                editor.SetCursorPositionForTesting(0, 0, field);
                editor.RefreshCursorVisuals();
                int before = count;
                KeyPress(window, Key.Q, PhysicalKey.Q, modifiers: (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier);
                Assert.That(count, Is.EqualTo(before + 1), $"Exit shortcut from {field}");
                Assert.That(surface.IsKeyboardFocusWithin, Is.True);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SurfaceCaptureDistinguishesClickDragAndCaptureLoss()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Surface", 8, 1);
        var cellData = pattern.Grid.GetOrCreateCell(0, 0);
        var first = new TonePortamentoPatternEffect(0x11);
        var second = new VibratoPatternEffect(0x22);
        var third = new ArpeggioPatternEffect(0x33);
        cellData.Effects.Add(first);
        cellData.Effects.Add(second);
        cellData.Effects.Add(third);
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            Rect cell = Cell(surface, 0, 0);
            Rect strip = PatternGridEffectPainter.Bounds(cell, false);
            Point compact = WindowPoint(surface, window, new Point(strip.Right - 20, strip.Center.Y));
            window.MouseMove(compact);
            Frame(window);
            // Resolve the expanded tabs from the same indexed placement that draws them.
            Point Tab(int index, double x)
            {
                Rect expanded = PatternGridEffectPainter.Bounds(cell, true);
                var item = PatternGridEffectPainter.Placement(3, expanded.Width, true, editor.SurfaceEffectScrollForTesting)[index];
                return WindowPoint(surface, window, new Point(expanded.X + item.X + x, expanded.Center.Y));
            }
            var start = Tab(0, 10);
            var end = Tab(2, 35);
            uint before = workspace.Document.DocumentRevision;
            Click(window, start);
            Assert.That(editor.CursorForTesting.ExpandedEffectIndex, Is.Zero);
            Assert.That(editor.CursorForTesting.ExpandedField, Is.EqualTo(ExpandedEffectField.Command));
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(before));

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            Frame(window);
            Assert.That(editor.SurfaceDragIndexForTesting, Is.EqualTo(-1));
            window.MouseMove(start + new Vector(0, 3));
            Frame(window);
            Assert.That(editor.SurfaceDragIndexForTesting, Is.EqualTo(-1));
            window.MouseMove(end);
            Frame(window);
            Assert.That(editor.SurfaceDragIndexForTesting, Is.Zero);
            window.MouseUp(end, MouseButton.Left);
            Frame(window);
            Assert.That(pattern.Grid[0, 0]!.Effects, Is.EqualTo(new PatternEffect[] { second, third, first }));
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(before + 1));
            Assert.That(editor.SurfaceDragIndexForTesting, Is.EqualTo(-1));

            start = Tab(0, 10);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end);
            Frame(window);
            Assert.That(editor.SurfaceDragIndexForTesting, Is.Zero);
            editor.ReleaseSurfaceDragCaptureForTesting();
            // The actual capture-loss path must cancel the edit; the release
            // no longer has any active logical drag target.
            window.MouseUp(end, MouseButton.Left);
            Frame(window);
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(before + 1));
            Assert.That(editor.SurfaceDragIndexForTesting, Is.EqualTo(-1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SourceFlyoutUsesMeasuredAnchorAndRetiresOnClose()
    {
        DocumentWorkspace workspace = new();
        var first = workspace.Document.AllocateObjectId();
        var second = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new SampleDefinition(first, "First", new ExternalAssetReference(Path.GetFullPath("first.wav"))));
        workspace.Document.Add(new SampleDefinition(second, "Second", new ExternalAssetReference(Path.GetFullPath("second.wav"))));
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Surface", 8, 1);
        PatternDocumentEditor.SetSource(workspace, pattern, 0, 0, first);
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            Rect cell = Cell(surface, 0, 0);
            Assert.That(editor.DrawingPainterForTesting!.TryGetCellGeometry(0, 0, out var geometry), Is.True);
            Point sourcePoint = WindowPoint(surface, window, cell.Position + new Vector(geometry.Source.Center.X, 14));
            Click(window, sourcePoint);
            KeyPress(window, Key.Down, PhysicalKey.ArrowDown, modifiers: RawInputModifiers.Alt);
            var popup = editor.SourceFlyoutForTesting!;
            Assert.That(popup, Is.Not.Null);
            Assert.That(popup.IsOpen, Is.True);
            Assert.That(surface.AnchorCount, Is.EqualTo(1));
            Assert.That(surface.AnchorBounds.X, Is.EqualTo(cell.X + geometry.Source.X));
            Assert.That(surface.AnchorBounds.Width, Is.EqualTo(geometry.Source.Width));
            var list = (ListBox)((Border)popup.Content!).Child!;
            var options = (PatternSourceOption[])list.ItemsSource!;
            list.SelectedItem = options.Single(x => x.Id == second);
            Assert.That(pattern.Grid[0, 0]!.SourceId, Is.EqualTo(first), "highlight is provisional");
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Frame(window);
            Assert.That(pattern.Grid[0, 0]!.SourceId, Is.EqualTo(second));
            Assert.That(surface.AnchorCount, Is.Zero);
            Assert.That(surface.IsKeyboardFocusWithin, Is.True);

            Click(window, sourcePoint);
            popup = editor.SourceFlyoutForTesting!;
            Assert.That(popup.IsOpen, Is.True);
            var staleList = (ListBox)((Border)popup.Content!).Child!;
            editor.RefreshGrid();
            Frame(window);
            Assert.That(popup.IsOpen, Is.False);
            Assert.That(surface.IsRetired, Is.True);
            Assert.That(surface.AnchorCount, Is.Zero);
            staleList.SelectedItem = options.Single(x => x.Id == first);
            staleList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.That(pattern.Grid[0, 0]!.SourceId, Is.EqualTo(second), "retired list cannot edit");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void EffectMenuUsesClickedIdentityAndOneNativeAnchor()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Surface", 8, 1);
        var cellData = pattern.Grid.GetOrCreateCell(0, 0);
        var first = new TonePortamentoPatternEffect(0x11);
        var second = new VibratoPatternEffect(0x22);
        var third = new ArpeggioPatternEffect(0x33);
        cellData.Effects.Add(first);
        cellData.Effects.Add(second);
        cellData.Effects.Add(third);
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            editor.SelectExpandedEffect(0, 0, 0, ExpandedEffectField.Command);
            Frame(window);
            Rect strip = PatternGridEffectPainter.Bounds(Cell(surface, 0, 0), true);
            var item = PatternGridEffectPainter.Placement(3, strip.Width, true, 0)[1];
            Point target = WindowPoint(surface, window, new Point(strip.X + item.X + 10, strip.Center.Y));
            Click(window, target, MouseButton.Right);
            var menu = editor.SurfaceMenuForTesting!;
            Assert.That(menu, Is.Not.Null);
            Assert.That(menu.IsOpen, Is.True);
            Assert.That(surface.AnchorCount, Is.EqualTo(1));
            var delete = menu.ItemsSource!.Cast<object>().OfType<MenuItem>().Single(x => Equals(x.Header, "Delete"));
            delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Frame(window);
            Assert.That(pattern.Grid[0, 0]!.Effects, Is.EqualTo(new PatternEffect[] {first, third}));
            Assert.That(surface.AnchorCount, Is.Zero);
            uint revision = workspace.Document.DocumentRevision;
            delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));

            Assert.That(surface.Focus(), Is.True);
            var request = new ContextRequestedEventArgs { RoutedEvent = InputElement.ContextRequestedEvent };
            surface.RaiseEvent(request);
            Assert.That(request.Handled, Is.True);
            menu = editor.SurfaceMenuForTesting!;
            delete = menu.ItemsSource!.Cast<object>().OfType<MenuItem>().Single(x => Equals(x.Header, "Delete"));
            editor.RefreshGrid();
            Frame(window);
            Assert.That(menu.IsOpen, Is.False);
            Assert.That(surface.AnchorCount, Is.Zero);
            delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ManualScrollRetainsPendingVolumeAndLogicalFocusAndHistoryRevealsTheEditedCell()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Volume", 40, 1);
        PatternDocumentEditor.SetVolume(workspace, pattern, 0, 0, 48.0 / 64);
        var (window, editor, surface, scroll) = Open(workspace, pattern);
        try
        {
            Rect cell = Cell(surface, 0, 0);
            Assert.That(editor.DrawingPainterForTesting!.TryGetCellGeometry(0, 0, out var geometry), Is.True);
            Click(window, WindowPoint(surface, window, cell.Position + new Vector(geometry.Volume.Center.X, 14)));
            Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Volume));
            // TextInput is routed to the focused surface, not a fabricated
            // focused Border. One digit remains provisional.
            surface.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "5" });
            uint before = workspace.Document.AudioRevision;
            Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(48.0 / 64));
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
            Frame(window);
            Assert.That(scroll.Offset.Y, Is.GreaterThan(0));
            Assert.That(surface.IsKeyboardFocusWithin, Is.True);
            Assert.That(editor.CursorForTesting.Row, Is.Zero);
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before));
            Assert.That(editor.CanUndo, Is.True, "offscreen draft remains pending");
            Assert.That(editor._noteSource.Focus(), Is.True);
            Frame(window);
            Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(58.0 / 64));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before + 1));
            Assert.That(editor.CursorForTesting.Row, Is.Zero);
            editor.ReplayHistory(false);
            Frame(window);
            Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(48.0 / 64));
            Assert.That(editor.DrawingSurfaceForTesting, Is.SameAs(surface));
            Assert.That(scroll.Offset.Y, Is.LessThanOrEqualTo(cell.Top + .01),
                "history reveals the edited logical region, even when no cell descriptor was retained");

        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void OverflowingStackScrollsAtEdgesAndRevealsKeyboardSelectedTab()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Many effects", 4, 1);
        var effects = pattern.Grid.GetOrCreateCell(0, 0).Effects;
        for (int index = 0; index < 30; index++) effects.Add(new TrackerSpeedPatternEffect((byte)(index + 1)));
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            editor.SelectExpandedEffect(0, 0, 0, ExpandedEffectField.Command);
            Frame(window);
            Rect strip = PatternGridEffectPainter.Bounds(Cell(surface, 0, 0), true);
            var right = WindowPoint(surface, window, new Point(strip.Right - 2, strip.Center.Y));
            window.MouseMove(right);
            Frame(window);
            double first = editor.SurfaceEffectScrollForTesting;
            Assert.That(first, Is.GreaterThan(0));
            window.MouseDown(right, MouseButton.Left);
            window.MouseUp(right, MouseButton.Left);
            Frame(window);
            Assert.That(editor.SurfaceEffectScrollForTesting, Is.GreaterThan(first));
            var left = WindowPoint(surface, window, new Point(strip.Left + 2, strip.Center.Y));
            double before = editor.SurfaceEffectScrollForTesting;
            window.MouseMove(left);
            Frame(window);
            Assert.That(editor.SurfaceEffectScrollForTesting, Is.LessThan(before));
            // Keyboard selection is explicitly made visible even when the
            // selected tab previously lay outside the strip viewport.
            editor.SelectExpandedEffect(0, 0, effects.Count - 1, ExpandedEffectField.Parameter);
            Frame(window);
            var placement = PatternGridEffectPainter.Placement(effects.Count, strip.Width, true,
                editor.SurfaceEffectScrollForTesting);
            Assert.That(editor.SurfaceEffectScrollForTesting, Is.EqualTo(placement.MaximumScroll));
            Assert.That(placement[effects.Count - 1].X + placement.TabWidth,
                Is.EqualTo(strip.Width - placement.EdgeWidth));
            Assert.That(surface.AnchorCount, Is.Zero);
            Assert.That(editor.DrawingPainterForTesting!.RetainedEffects, Is.LessThanOrEqualTo(7));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void FontChangeReplacesBothMeasuredGeometryAndPainterWithoutReplacingFocusHost()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Typography", 8, 2);
        var (window, editor, surface, _) = Open(workspace, pattern);
        try
        {
            var oldPainter = editor.DrawingPainterForTesting!;
            var oldGeometry = surface.Geometry;
            double oldHeight = oldGeometry.GetBand(0).Height;
            editor._message.FontSize += 8;
            Frame(window);
            Assert.That(editor.DrawingSurfaceForTesting, Is.SameAs(surface));
            Assert.That(editor.DrawingPainterForTesting, Is.Not.SameAs(oldPainter));
            Assert.That(surface.Geometry, Is.Not.SameAs(oldGeometry));
            Assert.That(surface.Geometry.GetBand(0).Height, Is.GreaterThan(oldHeight));
            Assert.That(oldPainter.RetainedCells, Is.Zero);
            Assert.That(surface.IsKeyboardFocusWithin, Is.True);

        }
        finally { window.Close(); }
    }
}
