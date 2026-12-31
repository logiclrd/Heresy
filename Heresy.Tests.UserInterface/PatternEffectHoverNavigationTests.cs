using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;

using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternEffectHoverNavigationTests
{
	[AvaloniaTest]
	public async Task StationaryPointerDoesNotReopenRebuiltTabsDuringVerticalNavigation()
	{
		DocumentWorkspace workspace = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Hover navigation", rowCount: 12, channelCount: 2);
		for (int row = 0; row < 12; row++)
		{
			PatternCell cell = pattern.Grid.GetOrCreateCell(row, 0);
			cell.Effects.Add(new TonePortamentoPatternEffect(0x11));
			cell.Effects.Add(new VibratoPatternEffect(0x22));
		}

		Window window = new() { Width = 1400, Height = 900 };
		PatternEditorControl editor = new(window, workspace, pattern, () => { }, _ => { });
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);



			Assert.That(editor.FocusSurface(), Is.True);
			window.UpdateLayout();
			Point TabPoint(int row) => editor.TabPoint(window, row, 0, 2, 1, 10);
			Point point = TabPoint(0);
			Point away = editor.CellPoint(window, 0, 0, new Point(10, 10));
			uint documentRevision = workspace.Document.DocumentRevision;
			uint audioRevision = workspace.Document.AudioRevision;

			async Task Settle()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			async Task Press(Key key, PhysicalKey physical)
			{
				window.KeyPress(key, RawInputModifiers.None, physical, "");
				window.KeyRelease(key, RawInputModifiers.None, physical, "");
				await Settle();
			}
			async Task Move(Point target)
			{
				window.MouseMove(target);
				await Settle();
			}

			await Move(away);
			await Move(point);
			Assert.That(editor.ExpandedAt(0,0), Is.True, "moving onto a tab expands it");
			Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Note));
			Assert.That(editor.CursorForTesting.IsExpanded, Is.False, "hover away from the effect cursor is visual only");

			for (int i = 0; i < 6; i++)
			{
				bool down = i % 2 == 0;
				await Press(down ? Key.Down : Key.Up,
					down ? PhysicalKey.ArrowDown : PhysicalKey.ArrowUp);
				Assert.That(editor.CursorForTesting.Row, Is.EqualTo(down ? 1 : 0));
				Assert.That(editor.FocusedAt(editor.CursorForTesting.Row, 0), Is.True);
				Assert.That(editor.ExpandedAt(0,0), Is.False, "keyboard navigation collapses the visual stack");
				// Some platforms issue pointer notifications as the visual
				// tree is rebuilt. Even an identical-coordinate move must
				// not be interpreted as a renewed hover gesture.
				await Move(point);
				Assert.That(editor.ExpandedAt(0,0), Is.False, "stationary pointer cannot reopen the stack");
				Assert.That(editor.CursorForTesting.IsExpanded, Is.False);
			}

			// A real movement, even within the same collapsed tab, rearms
			// hover without requiring the user to leave and re-enter it.
			await Move(point + new Vector(-2, 0));
			Assert.That(editor.ExpandedAt(0,0), Is.True);
			await Press(Key.Down, PhysicalKey.ArrowDown);
			await Press(Key.Up, PhysicalKey.ArrowUp);
			Assert.That(editor.ExpandedAt(0,0), Is.False);

			// Explicit keyboard expansion remains independent of hover.
			for (int i = 0; i < 4; i++)
				await Press(Key.Right, PhysicalKey.ArrowRight);
			Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.EffectCommand));
			await Press(Key.Enter, PhysicalKey.Enter);
			Assert.That(editor.ExpandedAt(0,0), Is.True);
			Assert.That(editor.CursorForTesting.IsExpanded, Is.True);
			await Press(Key.Right, PhysicalKey.ArrowRight);
			Assert.That(editor.CursorForTesting.IsExpanded, Is.True);
			Assert.That(editor.CursorForTesting.ExpandedField, Is.EqualTo(ExpandedEffectField.Parameter));
			await Press(Key.Enter, PhysicalKey.Enter);
			Assert.That(editor.ExpandedAt(0,0), Is.False);
			Assert.That(editor.CursorForTesting.IsExpanded, Is.False);

			// Genuine movement to another row still expands that row's stack.
			await Move(TabPoint(1));
			Assert.That(editor.ExpandedAt(1,0), Is.True);
			Assert.That(editor.ExpandedAt(0,0), Is.False);
			await Move(editor.CellPoint(window, 8, 0, new Point(10, 10)));
			Assert.That(editor.ExpandedAt(1,0), Is.False, "distance-based collapse remains intact");
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(documentRevision));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audioRevision));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task EmptySlotsCollapseWithEnterAndClicksOnlySelectWhileDragsReorder()
	{
		DocumentWorkspace workspace = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(
			workspace, "Stack gestures", rowCount: 8, channelCount: 1);
		PatternCell empty = pattern.Grid.GetOrCreateCell(0, 0);
		empty.Effects.Add(new EmptyTrackerPatternEffect());
		empty.Effects.Add(new EmptyTrackerPatternEffect());
		PatternCell populated = pattern.Grid.GetOrCreateCell(1, 0);
		PatternEffect[] original =
		[
			new TonePortamentoPatternEffect(0x11),
			new VibratoPatternEffect(0x22),
			new ArpeggioPatternEffect(0x33),
		];
		foreach (PatternEffect effect in original)
			populated.Effects.Add(effect);

		Window window = new() { Width = 1400, Height = 900 };
		PatternEditorControl editor = new(window, workspace, pattern, () => { }, _ => { });
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);


			Assert.That(editor.FocusSurface(), Is.True);
			async Task Settle()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			async Task Press(Key key, PhysicalKey physical)
			{
				window.KeyPress(key, RawInputModifiers.None, physical, "");
				window.KeyRelease(key, RawInputModifiers.None, physical, "");
				await Settle();
			}
			for (int i = 0; i < 4; i++)
				await Press(Key.Right, PhysicalKey.ArrowRight);
			Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.EffectCommand));
			await Press(Key.Enter, PhysicalKey.Enter);
			Assert.That(editor.ExpandedAt(0,0), Is.True);
			Assert.That(editor.CursorForTesting.ExpandedField, Is.EqualTo(ExpandedEffectField.Command));
			await Press(Key.Enter, PhysicalKey.Enter);
			Assert.That(editor.ExpandedAt(0,0), Is.False);
			Assert.That(editor.CursorForTesting.IsExpanded, Is.False);

			await Press(Key.Down, PhysicalKey.ArrowDown);
			await Press(Key.Enter, PhysicalKey.Enter);

			Assert.That(editor.ExpandedAt(1,0), Is.True);
			Point Tab(int index, double x) => editor.TabPoint(window, 1, 0, 3, index, x);

			uint doc = workspace.Document.DocumentRevision;
			uint audio = workspace.Document.AudioRevision;
			foreach (int index in new[] { 1, 0, 2 })
			{
				foreach (double x in new[] { 10.0, 35.0 })
				{
					Point point = Tab(index, x);
					window.MouseMove(point);
					window.MouseDown(point, MouseButton.Left);
					await Settle();
					window.MouseUp(point, MouseButton.Left);
					await Settle();
					Assert.That(editor.CursorForTesting.ExpandedEffectIndex, Is.EqualTo(index));
					Assert.That(editor.CursorForTesting.ExpandedField, Is.EqualTo(x < 20
						? ExpandedEffectField.Command : ExpandedEffectField.Parameter));
					Assert.That(populated.Effects, Is.EqualTo(original));
					Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(doc));
					Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio));
				}
			}

			int Outline() => editor.SurfaceDragIndexForTesting;
			Point start = Tab(0, 10), end = Tab(1, 35);
			window.MouseMove(start);
			window.MouseDown(start, MouseButton.Left);
			await Settle();
			Assert.That(Outline(), Is.EqualTo(-1), "press is only a potential drag");
			window.MouseMove(start + new Vector(0, 3));
			await Settle();
			Assert.That(Outline(), Is.EqualTo(-1), "subthreshold movement is still a click");
			window.MouseMove(start + new Vector(0, 4));
			await Settle();
			Assert.That(Outline(), Is.GreaterThanOrEqualTo(0), "vertical movement alone activates drag");
			int retainedOutline = Outline();
			editor.RefreshCursorVisuals();
			editor.SetPlaybackPosition(new(pattern.Id, 1, null, null));
			Assert.That(Outline(), Is.EqualTo(retainedOutline), "row shading must not interrupt a drag");
			editor.SetPlaybackPosition(null);
			Assert.That(Outline(), Is.EqualTo(retainedOutline));

			window.MouseMove(start);
			await Settle();
			Assert.That(Outline(), Is.GreaterThanOrEqualTo(0), "drag stays active after returning to origin");
			window.MouseUp(start, MouseButton.Left);
			await Settle();
			Assert.That(Outline(), Is.EqualTo(-1));
			Assert.That(populated.Effects, Is.EqualTo(original));
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(doc));

			// Losing capture also removes the outline without a mutation.
			window.MouseMove(start);
			window.MouseDown(start, MouseButton.Left);
			window.MouseMove(start + new Vector(3, 3));
			await Settle();
			Assert.That(Outline(), Is.GreaterThanOrEqualTo(0), "diagonal movement crosses radial threshold");
			editor.ReleaseSurfaceDragCaptureForTesting();
			await Settle();
			Assert.That(Outline(), Is.EqualTo(-1));
			window.MouseUp(start, MouseButton.Left);
			await Settle();
			Assert.That(populated.Effects, Is.EqualTo(original));
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(doc));

			window.MouseMove(start);
			window.MouseDown(start, MouseButton.Left);
			await Settle();
			window.MouseMove(end);
			await Settle();
			Assert.That(Outline(), Is.GreaterThanOrEqualTo(0));
			Assert.That(populated.Effects, Is.EqualTo(original), "do not reorder before release");
			window.MouseUp(end, MouseButton.Left);
			await Settle();
			Assert.That(Outline(), Is.EqualTo(-1));
			Assert.That(populated.Effects, Is.EqualTo(new[] { original[1], original[0], original[2] }));
			Assert.That(editor.CursorForTesting.ExpandedEffectIndex, Is.EqualTo(1));
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(doc + 1));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 1));

			start = Tab(1, 35);
			end = Tab(0, 10);
			window.MouseMove(start);
			window.MouseDown(start, MouseButton.Left);
			await Settle();
			window.MouseMove(end);
			window.MouseUp(end, MouseButton.Left);
			await Settle();
			Assert.That(populated.Effects, Is.EqualTo(original));
			Assert.That(editor.CursorForTesting.ExpandedEffectIndex, Is.EqualTo(0));
		}
		finally { window.Close(); }
	}

}
