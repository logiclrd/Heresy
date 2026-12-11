using System;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;

using Heresy.Core.FmSynthesis;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthUntangleTests
{
	private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

	[Test]
	public void ReorderPreservesEveryOccurrenceAndRemapsHintsAtomically()
	{
		DocumentWorkspace work = new();
		var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Untangle");
		int a = FmSynthDocumentEditor.AddConstantNode(work, synth, 1, 20, 0);
		int b = FmSynthDocumentEditor.AddConstantNode(work, synth, 2, 20, 200);
		int op = FmSynthDocumentEditor.AddOperatorNode(work, synth,
			FmOperatorKind.Add, [b, a, b], 400, 100);
		int other = FmSynthDocumentEditor.AddOperatorNode(work, synth,
			FmOperatorKind.Multiply, [a], 800, 100);
		FmSynthDocumentEditor.SetRoutingHint(work, synth, b, op, 0, [new(220, 200)]);
		FmSynthDocumentEditor.SetRoutingHint(work, synth, a, op, 1, [new(220, 20)]);
		FmSynthDocumentEditor.SetRoutingHint(work, synth, b, op, 2, [new(230, 250)]);
		FmSynthDocumentEditor.SetRoutingHint(work, synth, a, other, 0, [new(600, 50)]);
		var positions = synth.NodePositions.ToArray();
		uint revision = work.Document.DocumentRevision;
		uint audio = work.Document.AudioRevision;
		Assert.That(() => FmSynthDocumentEditor.ReorderOperatorInputs(work, synth, op, [0, 0, 2]),
			Throws.ArgumentException);
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(FmSynthDocumentEditor.ReorderOperatorInputs(work, synth, op, [1, 0, 2]), Is.True);
		Assert.That(((FmOperatorNode)synth.Graph.Nodes.Single(n => n.Id == op)).InputNodeIds,
			Is.EqualTo(new[] { a, b, b }));
		Assert.That(synth.ConnectionRoutingHints.Single(h => h.TargetNodeId == op && h.TargetInputIndex == 0).RoutePoints[0],
			Is.EqualTo(new FmSynthRoutePoint(220, 20)));
		Assert.That(synth.ConnectionRoutingHints.Single(h => h.TargetNodeId == op && h.TargetInputIndex == 1).RoutePoints[0],
			Is.EqualTo(new FmSynthRoutePoint(220, 200)));
		Assert.That(synth.ConnectionRoutingHints.Single(h => h.TargetNodeId == op && h.TargetInputIndex == 2).RoutePoints[0],
			Is.EqualTo(new FmSynthRoutePoint(230, 250)));
		Assert.That(synth.ConnectionRoutingHints.Single(h => h.TargetNodeId == other).RoutePoints[0],
			Is.EqualTo(new FmSynthRoutePoint(600, 50)));
		Assert.That(synth.NodePositions, Is.EqualTo(positions));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
		Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1));
		Assert.That(FmSynthDocumentEditor.ReorderOperatorInputs(work, synth, op, [0, 1, 2]), Is.False);
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
		// Swapping equal operands with distinct routing is a layout edit.
		Assert.That(FmSynthDocumentEditor.ReorderOperatorInputs(work, synth, op, [0, 2, 1]), Is.True);
		Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1));
		Assert.That(synth.ConnectionRoutingHints.Single(h => h.TargetNodeId == op && h.TargetInputIndex == 1).RoutePoints[0],
			Is.EqualTo(new FmSynthRoutePoint(230, 250)));
	}

	[AvaloniaTest]
	public void InspectorUntangleUsesIncomingHeightAndOneUndoStep()
	{
		DocumentWorkspace work = new();
		var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Untangle");
		int a = FmSynthDocumentEditor.AddConstantNode(work, synth, 1, 20, 0);
		int b = FmSynthDocumentEditor.AddConstantNode(work, synth, 2, 20, 200);
		int c = FmSynthDocumentEditor.AddConstantNode(work, synth, 3, 40, 200);
		int op = FmSynthDocumentEditor.AddOperatorNode(work, synth,
			FmOperatorKind.Add, [b, c, a, b], 400, 100);
		// Last waypoint approaches above A even though B's node is lower.
		FmSynthDocumentEditor.SetRoutingHint(work, synth, b, op, 3, [new(240, 250), new(320, -40)]);
		var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
		typeof(FmSynthEditorControl).GetMethod("SelectNode", Flags)!.Invoke(editor, [op]);
		var inspector = (StackPanel)typeof(FmSynthEditorControl).GetField("_inspector", Flags)!.GetValue(editor)!;
		Button Untangle() => inspector.Children.OfType<Button>().Single(button => Equals(button.Content, "Untangle"));
		TextBox Inputs() => inspector.Children.OfType<TextBox>().Single(box => box.Text?.Contains(",") == true);
		int[] Current() => ((FmOperatorNode)synth.Graph.Nodes.Single(n => n.Id == op)).InputNodeIds.ToArray();
		uint rev = work.Document.DocumentRevision;
		Assert.That(inspector.Children.IndexOf(Untangle()), Is.EqualTo(inspector.Children.IndexOf(Inputs()) + 1));
		Untangle().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(Current(), Is.EqualTo(new[] { b, a, b, c }));
		Assert.That(Inputs().Text, Is.EqualTo(string.Join(", ", Current())));
		Assert.That(synth.ConnectionRoutingHints.Single().TargetInputIndex, Is.Zero);
		Assert.That(editor.CanUndo, Is.True);
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(rev + 1));
		Untangle().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(rev + 1));
		editor.ReplayHistory(false);
		Assert.That(Current(), Is.EqualTo(new[] { b, c, a, b }));
		Assert.That(synth.ConnectionRoutingHints.Single().TargetInputIndex, Is.EqualTo(3));
		Assert.That(editor.CanUndo, Is.False);
		editor.ReplayHistory(true);
		Assert.That(Current(), Is.EqualTo(new[] { b, a, b, c }));
		Assert.That(synth.ConnectionRoutingHints.Single().TargetInputIndex, Is.Zero);
		Assert.That(Inputs().Text, Is.EqualTo(string.Join(", ", Current())));
		Assert.That(editor.CanRedo, Is.False);
	}
}
