using System;
using System.IO;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Headless.NUnit;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Assets;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternSourcePopupFlyoutTests
{
    private static Flyout OpenSource(
        PatternEditorControl editor)
    {
        editor.SetCursorPositionForTesting(0, 0, PatternCellField.Source);
        editor.OnCellKeyDownAsync(0, 0, new Avalonia.Input.KeyEventArgs { Key = Avalonia.Input.Key.Down, KeyModifiers = Avalonia.Input.KeyModifiers.Alt }).GetAwaiter().GetResult();
        return editor.SourceFlyoutForTesting!;
    }

    private static (
        Window Owner,
        DocumentWorkspace Workspace,
        DataPatternDefinition Pattern,
        PatternEditorControl Editor,
        ObjectId First,
        ObjectId Second) Setup()
    {
        DocumentWorkspace workspace = new();
        ObjectId first = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new SampleDefinition(first, "First",
            new ExternalAssetReference(Path.GetFullPath("first.wav"))));
        ObjectId second = workspace.Document.AllocateObjectId();
        workspace.Document.Add(new SampleDefinition(second, "Second",
            new ExternalAssetReference(Path.GetFullPath("second.wav"))));
        DataPatternDefinition pattern =
            PatternDocumentEditor.CreateDataPattern(workspace, "Tracker", 2, 1);
        PatternDocumentEditor.SetSource(workspace, pattern, 0, 0, first);
        Window owner = new() { Width = 1100, Height = 760 };
        PatternEditorControl editor =
            new(owner, workspace, pattern, () => { }, _ => { });
        owner.Content = editor;
        owner.Show();
        owner.UpdateLayout();
        return (owner, workspace, pattern, editor, first, second);
    }

    [AvaloniaTest]
    public void SourcePickerUsesAnchoredVisibleFlyoutWithExistingSourceList()
    {
        var test = Setup();
        try
        {
            Flyout flyout = OpenSource(test.Editor);
            Assert.Multiple(() =>
            {
                Assert.That(flyout.IsOpen, Is.True);
                Assert.That(flyout.Placement, Is.EqualTo(PlacementMode.Bottom));
                Assert.That(flyout.ShowMode, Is.EqualTo(FlyoutShowMode.Standard));
            });
            Border container = (Border)flyout.Content!;
            ListBox list = (ListBox)container.Child!;
            PatternSourceOption[] options =
                (PatternSourceOption[])list.ItemsSource!;
            Assert.Multiple(() =>
            {
                Assert.That(list.Width, Is.EqualTo(300));
                Assert.That(list.MaxHeight, Is.EqualTo(320));
                Assert.That(options.Any(x => x.Id == test.First), Is.True);
                Assert.That(options.Any(x => x.Id == test.Second), Is.True);
                Assert.That(((PatternSourceOption)list.SelectedItem!).Id,
                    Is.EqualTo(test.First));
                Assert.That(TopLevel.GetTopLevel(list), Is.Not.Null,
                    "the dropdown should be hosted in a visible popup root");
            });
            flyout.Hide();
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(test.Editor.SourceFlyoutForTesting, Is.Null);
        }
        finally
        {
            test.Owner.Close();
        }
    }

    [AvaloniaTest]
    public void SourcePickerKeyboardNavigatesProvisionallyAndExplicitlyCommitsOrCancels()
    {
        var test = Setup();
        try
        {
            Flyout first = OpenSource(test.Editor);
            Border container = (Border)first.Content!;
            ListBox list = (ListBox)container.Child!;
            uint before = test.Workspace.Document.AudioRevision;
            // Use the focus established by OpenSourcePopup and Avalonia's
            // routed ListBox navigation. Headless popup roots do not reliably
            // receive simulated raw keyboard ingress; native testing covers it.
            TopLevel popupRoot = TopLevel.GetTopLevel(list)!;
            var focused = popupRoot.FocusManager.GetFocusedElement();
            Assert.That(focused, Is.SameAs(list.ContainerFromItem(list.SelectedItem!)));
            ((InputElement)focused!).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Down, PhysicalKey = PhysicalKey.ArrowDown });
            Assert.That(((PatternSourceOption)list.SelectedItem!).Id, Is.EqualTo(test.Second));
            Assert.That(first.IsOpen, Is.True);
            Assert.That(test.Pattern.Grid[0, 0]!.SourceId, Is.EqualTo(test.First));
            Assert.That(test.Workspace.Document.AudioRevision, Is.EqualTo(before));
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.That(test.Pattern.Grid[0, 0]!.SourceId, Is.EqualTo(test.Second));
            Assert.That(first.IsOpen, Is.False);
            Assert.That(test.Workspace.Document.AudioRevision, Is.EqualTo(before + 1));

            // A new popup preselects the committed Source, and cancelling
            // with light-dismiss/Hide must not edit the document again.
            Flyout second = OpenSource(test.Editor);
            ListBox secondList = (ListBox)((Border)second.Content!).Child!;
            Assert.That(((PatternSourceOption)secondList.SelectedItem!).Id,
                Is.EqualTo(test.Second));
            uint revision = test.Workspace.Document.AudioRevision;
            secondList.SelectedItem = ((PatternSourceOption[])secondList.ItemsSource!).Single(x => x.Id == test.First);
            secondList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.Multiple(() =>
            {
                Assert.That(second.IsOpen, Is.False);
                Assert.That(test.Editor.SourceFlyoutForTesting,
                    Is.Null);
                Assert.That(test.Workspace.Document.AudioRevision,
                    Is.EqualTo(revision));
                Assert.That(test.Pattern.Grid[0, 0]!.SourceId,
                    Is.EqualTo(test.Second));
            });
        }
        finally
        {
            test.Owner.Close();
        }
    }

    [AvaloniaTest]
    public void SourcePickerClickCommitsTheActualItemAndCloses()
    {
        var test = Setup();
        try
        {
            Flyout popup = OpenSource(test.Editor);
            ListBox list = (ListBox)((Border)popup.Content!).Child!;
            test.Owner.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var item = list.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(x => x.Content is PatternSourceOption option && option.Id == test.Second);
            var root = TopLevel.GetTopLevel(item)!;
            Point point = item.TranslatePoint(new Rect(item.Bounds.Size).Center, root)!.Value;
            root.MouseMove(point);
            root.MouseDown(point, MouseButton.Left);
            root.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.That(test.Pattern.Grid[0, 0]!.SourceId, Is.EqualTo(test.Second));
            Assert.That(popup.IsOpen, Is.False);
        }
        finally { test.Owner.Close(); }
    }
}
