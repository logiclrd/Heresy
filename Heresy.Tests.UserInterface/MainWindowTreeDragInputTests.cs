using System;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MainWindowTreeDragInputTests
{
    [AvaloniaTest]
    public void HandledTreeViewPointerPressStillArmsDragFromObjectRow()
    {
        MainWindow window = new() { Width = 1200, Height = 800 };
        DocumentWorkspace workspace = window._workspace;
        SongDocument song = workspace.Document;
        song.Add(new DataPatternDefinition(song.AllocateObjectId(), "Drag me"));
        window.RefreshDocumentView("Ready", null);

        window.Show();
        try
        {
            TreeViewItem row = window.GetTreeForTesting(SongTreeSection.Patterns)
                .ItemsSource!.Cast<TreeViewItem>().Single();
            window.UpdateLayout();

            Point? point = row.TranslatePoint(new Point(70, 10), window);
            Assert.That(point.HasValue, Is.True, "The pattern row must be arranged");
            window.MouseMove(point!.Value);
            window.MouseDown(point.Value, MouseButton.Left);

            object? candidate = window.DragCandidateForTesting;
            Assert.That(candidate, Is.SameAs(row.Tag),
                "Drag arming must see pointer presses handled by TreeViewItem");
            window.MouseUp(point.Value, MouseButton.Left);
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }
    [AvaloniaTest]
    public void CapturedTreeDragKeepsPointerBeyondViewportAndReleasesOnMouseUp()
    {
        MainWindow window = new() { Width = 1200, Height = 800 };
        DocumentWorkspace workspace = window._workspace;
        SongDocument song = workspace.Document;
        song.Add(new DataPatternDefinition(song.AllocateObjectId(), "Drag me"));
        window.RefreshDocumentView("Ready", null);

        window.Show();
        try
        {
            TreeView tree = window.GetTreeForTesting(SongTreeSection.Patterns);
            TreeViewItem row = tree.ItemsSource!.Cast<TreeViewItem>().Single();
            window.UpdateLayout();
            Point point = row.TranslatePoint(new Point(70, 10), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            Point beyondThreshold = new Point(point.X + 18, point.Y);
            window.MouseMove(beyondThreshold);

            object? armed = window.DragCandidateForTesting;
            object? activeTree = window.DragTreeForTesting;
            object? dragging = window.DragInProgressForTesting;

            IPointer? pointer = window.DragPointerForTesting;
            Assert.That(pointer, Is.Not.Null,
                $"After threshold: armed={armed is not null}, activeTree={ReferenceEquals(activeTree, tree)}, dragInProgress={dragging}");
            Assert.That(pointer!.Captured, Is.SameAs(tree),
                "The tree must own the capture for the entire drag");

            Point treeBottom = tree.TranslatePoint(
                new Point(0, tree.Bounds.Height), window)!.Value;
            Point beyondEdge = new(point.X, treeBottom.Y + 24);
            window.MouseMove(beyondEdge);
            Point dragPosition = window.DragPositionForTesting;
            Assert.That(dragPosition.Y, Is.GreaterThan(tree.Bounds.Height),
                "Captured mouse movements must keep arriving outside the viewport");
            window.MouseUp(beyondEdge, MouseButton.Left);

            Assert.That(pointer.Captured, Is.Null);
            Assert.That(window.DragInProgressForTesting,
                Is.False);
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ChangingInsertionOverlayDoesNotMoveRows()
    {
        MainWindow window = new() { Width = 1200, Height = 800 };
        DocumentWorkspace workspace = window._workspace;
        SongDocument song = workspace.Document;
        song.Add(new DataPatternDefinition(song.AllocateObjectId(), "First"));
        song.Add(new DataPatternDefinition(song.AllocateObjectId(), "Second"));
        window.RefreshDocumentView("Ready", null);
        window.Show();
        try
        {
            TreeView tree = window.GetTreeForTesting(SongTreeSection.Patterns);
            TreeViewItem[] rows = tree.ItemsSource!.Cast<TreeViewItem>().ToArray();
            Border firstHeader = (Border)rows[0].Header!;
            Grid overlayLayer = (Grid)firstHeader.Child!;
            Border guide = (Border)overlayLayer.Children[1];
            window.UpdateLayout();
            double height = firstHeader.Bounds.Height;
            double secondY = rows[1].TranslatePoint(new Point(0, 0), tree)!.Value.Y;
            foreach (SongTreeDropPlacement placement in new[]
            {
                SongTreeDropPlacement.Before,
                SongTreeDropPlacement.Into,
                SongTreeDropPlacement.After,
            })
            {
                window.ShowTreeDropHighlight(firstHeader, placement);
                window.UpdateLayout();
                Assert.That(firstHeader.Bounds.Height, Is.EqualTo(height).Within(0.0001));
                Assert.That(rows[1].TranslatePoint(new Point(0, 0), tree)!.Value.Y,
                    Is.EqualTo(secondY).Within(0.0001));
                Assert.That(guide.BorderThickness, Is.Not.EqualTo(new Thickness(0)));
            }
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

}
