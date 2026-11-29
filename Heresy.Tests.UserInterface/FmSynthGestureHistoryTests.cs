using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Heresy.Core.FmSynthesis;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthGestureHistoryTests
{
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    [AvaloniaTest]
    public void NodeDragUndoCancelsPreviewBeforeMovingHistoryEvenWithMouseHeld()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Gesture");
        int extra = FmSynthDocumentEditor.AddConstantNode(work, synth, 0.5, 350, 180);
        int publications = 0;
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { },
            publishSynthEditAsync: () =>
            {
                ++publications;
                return System.Threading.Tasks.Task.CompletedTask;
            });
        var canvas = Field<FmSynthGraphCanvas>(editor, "_canvas");
        Window window = new() { Width = 1500, Height = 900, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            Point Body()
            {
                Border border = Field<Dictionary<int, Border>>(canvas, "_nodeControls")[extra];
                return border.TranslatePoint(new Point(40, 32), window)!.Value;
            }
            FmSynthNodePosition Position() => synth.NodePositions.Single(p => p.NodeId == extra);
            void Start(Point point)
            {
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
            }
            void Move(Point point)
            {
                window.MouseMove(point);
                window.UpdateLayout();
            }

            void Undo()
            {
                window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
                window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
                window.UpdateLayout();
            }

            var initial = Position();
            uint doc = work.Document.DocumentRevision;
            uint audio = work.Document.AudioRevision;
            Point start = Body();
            Start(start);
            Move(start + new Vector(20, 15));
            Move(start + new Vector(50, 35));
            Assert.That(Position(), Is.EqualTo(initial));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc));
            Assert.That(editor.CanUndo, Is.True, "Undo can cancel a preview without a checkpoint");
            window.MouseUp(start + new Vector(50, 35), MouseButton.Left);
            window.UpdateLayout();
            var first = Position();
            Assert.That(first, Is.Not.EqualTo(initial));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc + 1));
            Assert.That(editor.CanUndo, Is.True);

            start = Body();
            Start(start);
            Move(start + new Vector(70, 45));
            window.MouseUp(start + new Vector(70, 45), MouseButton.Left);
            window.UpdateLayout();
            var second = Position();
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc + 2));
            editor.ReplayHistory(false);
            window.UpdateLayout();
            Assert.That(Position(), Is.EqualTo(first));

            start = Body();
            Start(start);
            Move(start + new Vector(30, 25));
            Assert.That(Position(), Is.EqualTo(first));
            Assert.That(Field<int?>(canvas, "_dragNodeId"), Is.EqualTo(extra));
            uint beforeUndo = work.Document.DocumentRevision;
            Undo();
            Assert.That(Position(), Is.EqualTo(first), "first Undo cancels only the preview");
            Assert.That(Field<Dictionary<int, FmSynthNodePosition>>(canvas, "_positions")[extra],
                Is.EqualTo(first));
            Assert.That(Field<int?>(canvas, "_dragNodeId"), Is.Null);
            Assert.That(Field<IPointer?>(canvas, "_gesturePointer"), Is.Null);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeUndo));
            Assert.That(editor.CanUndo, Is.True);
            Assert.That(editor.CanRedo, Is.True, "cancellation preserves the existing future");
            // Still holding the original mouse button, issue another chord.
            Undo();
            Assert.That(Position(), Is.EqualTo(initial));
            window.MouseUp(start + new Vector(30, 25), MouseButton.Left);
            window.UpdateLayout();
            Assert.That(Position(), Is.EqualTo(initial));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeUndo + 1));
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(editor.CanRedo, Is.True);

            start = Body();
            Start(start);
            Move(start + new Vector(35, 30));
            uint emptyRevision = work.Document.DocumentRevision;
            Assert.That(editor.CanUndo, Is.True);
            Undo();
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(Field<Dictionary<int, FmSynthNodePosition>>(canvas, "_positions")[extra],
                Is.EqualTo(initial));
            Undo();
            window.MouseUp(start + new Vector(35, 30), MouseButton.Left);
            Assert.That(Position(), Is.EqualTo(initial));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(emptyRevision));
            Assert.That(editor.CanRedo, Is.True);
            editor.ReplayHistory(true);
            Assert.That(Position(), Is.EqualTo(first));
            editor.ReplayHistory(true);
            Assert.That(Position(), Is.EqualTo(second));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
            Assert.That(publications, Is.Zero, "layout history does not publish audio");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void WaypointDragAndCaptureLossPreserveHistoryGranularity()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Waypoint");
        int op = FmSynthDocumentEditor.AddOperatorNode(work, synth, FmOperatorKind.Add, [0], 520, 80);
        FmSynthDocumentEditor.SetRoutingHint(work, synth, 0, op, 0,
            [new FmSynthRoutePoint(350, 200)]);
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        var canvas = Field<FmSynthGraphCanvas>(editor, "_canvas");
        Window window = new() { Width = 1500, Height = 900, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            FmSynthRoutePoint Waypoint() => synth.ConnectionRoutingHints.Single().RoutePoints.Single();
            Point Hit()
            {
                FmSynthRoutePoint point = Waypoint();
                return Field<Canvas>(canvas, "_canvas")
                    .TranslatePoint(new Point(point.X, point.Y), window)!.Value;
            }
            Point start = Hit();
            var original = Waypoint();
            uint doc = work.Document.DocumentRevision;
            uint audio = work.Document.AudioRevision;
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(20, 30));
            window.MouseMove(start + new Vector(50, 70));
            window.UpdateLayout();
            Assert.That(Waypoint(), Is.EqualTo(original));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc));
            Assert.That(editor.CanUndo, Is.True);
            window.MouseUp(start + new Vector(50, 70), MouseButton.Left);
            window.UpdateLayout();
            var moved = Waypoint();
            Assert.That(moved, Is.Not.EqualTo(original));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc + 1));

            start = Hit();
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(30, 20));
            IPointer pointer = Field<IPointer>(canvas, "_gesturePointer");
            pointer.Capture(null);
            window.MouseUp(start + new Vector(30, 20), MouseButton.Left);
            window.UpdateLayout();
            Assert.That(Waypoint(), Is.EqualTo(moved));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(doc + 1));
            editor.ReplayHistory(false);
            Assert.That(Waypoint(), Is.EqualTo(original));
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            Assert.That(Waypoint(), Is.EqualTo(moved));
            window.UpdateLayout();

            // The prior press was on this same waypoint. Headless events
            // arrive within the double-click interval; another immediate
            // press there would delete the waypoint, not initiate a drag.
            // A separate presentation-only node selection breaks the pair.
            Border body = Field<Dictionary<int, Border>>(canvas, "_nodeControls")[0];
            Point bodyPoint = body.TranslatePoint(new Point(40, 32), window)!.Value;
            uint beforeCancel = work.Document.DocumentRevision;
            window.MouseMove(bodyPoint);
            window.MouseDown(bodyPoint, MouseButton.Left);
            window.MouseUp(bodyPoint, MouseButton.Left);
            window.UpdateLayout();
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeCancel));

            start = Hit();
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            Assert.That(Field<object?>(canvas, "_waypointDrag"), Is.Not.Null,
                "a drag must have started, not waypoint deletion");
            window.MouseMove(start + new Vector(45, 35));
            Assert.That(Waypoint(), Is.EqualTo(moved));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeCancel));
            Assert.That(editor.CanUndo, Is.True);
            editor.ReplayHistory(false);
            Assert.That(Waypoint(), Is.EqualTo(moved));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeCancel));
            Assert.That(Field<IPointer?>(canvas, "_gesturePointer"), Is.Null);
            editor.ReplayHistory(false);
            Assert.That(Waypoint(), Is.EqualTo(original));
            window.MouseUp(start + new Vector(45, 35), MouseButton.Left);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeCancel + 1));
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(editor.CanRedo, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        }
        finally { window.Close(); }
    }
}
