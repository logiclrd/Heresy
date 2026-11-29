using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;

using AwesomeAssertions;

using Heresy.Core.Instruments;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.InstrumentEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class InstrumentToneGridSelectionTests
{
	[Test]
	public void RowExtensionUsesDescendingVisualToneOrderAndIncludesEveryColumn()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(84, 3), rows);
		selection.Extend(new(81, 6), rows);

		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(81));
		foreach (int index in new[] { 84, 83, 82, 81 })
			foreach (int column in Enumerable.Range(0, 11))
				selection.Contains(new(index, column), rows).Should().BeTrue();

		selection.Contains(new(80, 4), rows).Should().BeFalse();
		selection.Contains(new(83, 2), rows).Should().BeTrue();
		selection.Contains(new(83, 7), rows).Should().BeTrue();
		selection.Contains(new(85, 4), rows).Should().BeFalse();
	}

	[Test]
	public void FocusInAnyColumnOfSelectedRowPreservesRangeOtherRowsReset()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(82, 3), rows);
		selection.Extend(new(79, 7), rows);

		selection.Focus(new(81, 5), rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(82));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(79));
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(81, 5));
		selection.Contains(new(79, 7), rows).Should().BeTrue();

		selection.Focus(new(81, 8), rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(82));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(79));
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(81, 8));
		selection.Contains(new(82, 0), rows).Should().BeTrue();

		selection.Focus(new(78, 8), rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(78));
		selection.Extent.Should().Be(selection.Anchor);
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(78, 8));
		selection.Contains(new(82, 3), rows).Should().BeFalse();
	}

	[Test]
	public void ExplicitFocusOnlyNavigationDoesNotChangeRangeUntilOutsideEditStarts()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(84, 2), rows);
		selection.Extend(new(82, 2), rows);
		selection.FocusOnly(new(83, 6), rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(82));
		selection.PrepareEdit(new(83, 6), rows);
		selection.EditTargetRows(new(83, 6), rows).Should().Equal(84, 83, 82);

		selection.FocusOnly(new(81, 6), rows);
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(81, 6));
		selection.Contains(new(81, 6), rows).Should().BeFalse();
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(82));
		selection.PrepareEdit(new(81, 6), rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(81));
		selection.Extent.Should().Be(selection.Anchor);
		selection.EditTargetRows(new(81, 6), rows).Should().Equal(81);
	}

	[Test]
	public void ShiftClickExtendsFromOriginalAnchorAndCanReverseBounds()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(81, 8), rows);
		selection.Extend(new(84, 2), rows);
		selection.Extend(new(79, 5), rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(81));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(79));
		selection.Contains(new(80, 7), rows).Should().BeTrue();
		selection.Contains(new(83, 7), rows).Should().BeFalse();
	}

	[Test]
	public void ArrowNeighborsFollowVisualOrderAndStopAtGridEdges()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(84, 3), rows);
		selection.Neighbor(1, 0, rows).Should().Be(new InstrumentToneGridSelection.Cell(83, 3));
		selection.Neighbor(-1, 0, rows).Should().Be(new InstrumentToneGridSelection.Cell(null, 3));
		selection.Neighbor(0, -1, rows).Should().Be(new InstrumentToneGridSelection.Cell(84, 2));
		selection.Neighbor(0, 1, rows).Should().Be(new InstrumentToneGridSelection.Cell(84, 4));

		selection.BeginAt(new(null, 0), rows);
		selection.Neighbor(-1, 0, rows).Should().BeNull();
		selection.Neighbor(0, -1, rows).Should().BeNull();
		selection.BeginAt(new(0, 10), rows);
		selection.Neighbor(1, 0, rows).Should().BeNull();
		selection.Neighbor(0, 1, rows).Should().BeNull();
	}

	[Test]
	public void HorizontalFocusChangesTheEditingCellWithoutChangingSelectedRows()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(82, 4), rows);
		selection.Extend(new(80, 7), rows);
		InstrumentToneGridSelection.Cell? left = selection.Neighbor(0, -1, rows);
		left.Should().NotBeNull();
		selection.Focus(left!.Value, rows);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(82));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(80));
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(80, 6));
		selection.Contains(new(81, 0), rows).Should().BeTrue();
		selection.Contains(new(82, 10), rows).Should().BeTrue();
		selection.EditTargetRows(new(81, 9), rows)
			.Should().BeEquivalentTo([82, 81, 80]);
	}

	[Test]
	public void ReprojectionRetainsIdentitiesAcrossInsertedExtraRowsAndClearsMissingRows()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument =
			InstrumentDocumentEditor.CreateInstrument(workspace, "Stable");
		InstrumentToneGridModel model = new(workspace, instrument);
		InstrumentToneGridRow[] first = model.Rows.ToArray();
		InstrumentToneGridSelection selection = new();
		selection.BeginAt(new(84, 2), first);
		selection.Extend(new(82, 8), first);
		model.SetRow(100, new InstrumentToneGridCells(PitchMultiplier: 1.5));
		InstrumentToneGridRow[] withExtra = model.Rows.ToArray();
		selection.Reconcile(withExtra);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(82));
		selection.Contains(new(83, 6), withExtra).Should().BeTrue();
		selection.Contains(new(100, 6), withExtra).Should().BeFalse();

		// When a previously selected extra row disappears, reuse the
		// surviving focused index, never the recycled visual row number.
		selection.BeginAt(new(100, 1), withExtra);
		selection.Extend(new(84, 3), withExtra);
		model.DeleteRow(100);
		InstrumentToneGridRow[] withoutExtra = model.Rows.ToArray();
		selection.Reconcile(withoutExtra);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
		selection.Extent.Should().Be(selection.Anchor);
	}

	[Test]
	public void MissingFocusedToneFallsBackToSurvivingExtentWithoutLosingColumn()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument =
			InstrumentDocumentEditor.CreateInstrument(workspace, "Focus fallback");
		InstrumentToneGridModel model = new(workspace, instrument);
		foreach (int index in new[] { 100, 101, 102 })
			model.SetRow(index, new(PitchMultiplier: 1.5));
		InstrumentToneGridRow[] withExtras = model.Rows.ToArray();
		InstrumentToneGridSelection selection = new();
		selection.BeginAt(new(102, 2), withExtras);
		selection.Extend(new(100, 8), withExtras);
		selection.Focus(new(101, 5), withExtras);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(102));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(100));
		model.DeleteRow(101);
		InstrumentToneGridRow[] withoutMiddle = model.Rows.ToArray();
		selection.Reconcile(withoutMiddle);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(102));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(100));
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(100, 5));
		selection.Contains(new(102, 10), withoutMiddle).Should().BeTrue();
	}

	[Test]
	public void EntryRowIsDistinctAndCanBeSelectedWithoutSongMutation()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Entry");
		InstrumentToneGridRow[] rows = new InstrumentToneGridModel(
			workspace, instrument).Rows.ToArray();
		InstrumentToneGridSelection selection = new();
		uint revision = workspace.Document.AudioRevision;
		selection.BeginAt(new(null, 0), rows);
		selection.Extend(new(84, 5), rows);
		selection.Contains(new(null, 4), rows).Should().BeTrue();
		selection.Contains(new(84, 5), rows).Should().BeTrue();
		workspace.Document.AudioRevision.Should().Be(revision);
	}

	[TestCase(0, 5, false, -1, true)]
	[TestCase(1, 5, false, -1, false)]
	[TestCase(0, 5, true, -1, false)]
	[TestCase(5, 5, false, 1, true)]
	[TestCase(4, 5, false, 1, false)]
	[TestCase(5, 5, true, 1, false)]
	[TestCase(0, 0, false, 1, true)]
	public void TextBoxTransfersLeftRightOnlyAtAnUnselectedCaretBoundary(
		int caret, int length, bool hasSelection, int delta, bool expected)
	{
		bool result = InstrumentToneGridSelection.CanTransferTextBoundary(
			caret, length, hasSelection, delta);
		result.Should().Be(expected);
	}

	[AvaloniaTest]
	public void ActualEditorKeyRoutePreservesTextAndTransfersBoundaryShiftLeft()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Keyboard");
		InstrumentEditorControl editor = new(
			workspace, instrument, () => { }, _ => { });
		Window owner = new() { Content = editor, Width = 900, Height = 700 };
		owner.Show();
		try
		{
			var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
			var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			selection.BeginAt(new(84, 3), rows);
			TextBox text = new() { Text = "123", CaretIndex = 1 };
			bool Send(Key key, KeyModifiers modifiers = KeyModifiers.None,
				object? source = null)
			{
				KeyEventArgs e = new()
				{
					Key = key, KeyModifiers = modifiers, Source = source ?? text,
					RoutedEvent = InputElement.KeyDownEvent,
				};
				return (bool)typeof(InstrumentEditorControl)
					.GetMethod("HandleGridNavigation",
						BindingFlags.Instance | BindingFlags.NonPublic)!
					.Invoke(editor, new object[] { e })!;
			}

			Send(Key.Left, KeyModifiers.Shift).Should().BeFalse();
			selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(84, 3));
			text.CaretIndex = 0;
			Send(Key.Left, KeyModifiers.Shift).Should().BeTrue();
			selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
			selection.Extent.Should().Be(selection.Anchor);
			selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(84, 2));

			text.CaretIndex = 1;
			Send(Key.Down, KeyModifiers.Shift).Should().BeTrue();
			selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
			selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(83));

			// Shift+Left from another selected row moves to its previous
			// cell, but cannot shrink the two-row range or select columns.
			text.CaretIndex = 0;
			Send(Key.Left, KeyModifiers.Shift).Should().BeTrue();
			selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
			selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(83));
			selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(83, 1));
			selection.Contains(new(84, 10), rows).Should().BeTrue();

			ComboBox popup = new()
			{
				ItemsSource = new[] { "one", "two" },
				IsDropDownOpen = true,
			};
			Send(Key.Down, source: popup).Should().BeFalse();
			selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(83, 1));
		}
		finally
		{
			owner.Close();
		}
	}

	[Test]
	public void SelectAllIncludesEveryToneButNeverTheEntryDraft()
	{
		var (rows, selection) = NewSelection();
		selection.BeginAt(new(82, 6), rows);
		selection.SelectAll(rows);
		foreach (InstrumentToneGridRow row in rows)
		{
			selection.Contains(new(row.Index, 6), rows)
				.Should().Be(row.Index.HasValue);
		}
		selection.Focused.Should().Be(new InstrumentToneGridSelection.Cell(82, 6));
		selection.EditTargetRows(new(80, 2), rows)
			.Should().BeEquivalentTo(rows.Where(r => r.Index.HasValue)
				.Select(r => r.Index!.Value));
	}

	[AvaloniaTest]
	public async Task RowFocusEntersCellsAndHomeEndUseCellOrRowBoundaries()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Navigation");
		InstrumentEditorControl editor = new(workspace, instrument, () => { }, _ => { });
		Menu menu = new() { ItemsSource = new[] { new MenuItem { Header = "_File" } } };
		DockPanel host = new();
		DockPanel.SetDock(menu, Dock.Top);
		host.Children.Add(menu);
		host.Children.Add(editor);
		Window window = new() { Content = host, Width = 1700, Height = 750 };
		window.Show();
		try
		{
			var list = Field<ListBox>(editor, "_rows");
			var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
			uint revision = workspace.Document.AudioRevision;
			async Task Press(Key key, KeyModifiers modifiers = KeyModifiers.None)
			{
				bool ctrl = (modifiers & KeyModifiers.Control) != 0;
				if (ctrl)
					window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
				Control focused = (Control)window.FocusManager!.GetFocusedElement()!;
				KeyEventArgs e = new()
				{
					Key = key, KeyModifiers = modifiers,
					RoutedEvent = InputElement.KeyDownEvent,
				};
				focused.RaiseEvent(e);
				Assert.That(e.Handled, Is.True, key.ToString());
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
				if (ctrl)
				{
					window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);
					await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
					Assert.That(menu.IsKeyboardFocusWithin, Is.False);
					Assert.That(menu.IsOpen, Is.False);
					Assert.That(list.IsKeyboardFocusWithin, Is.True,
						"Ctrl release must not steal focus from the grid");
				}
			}
			void AssertCell(int row, int column)
			{
				var expected = new InstrumentToneGridSelection.Cell(rows[row].Index, column);
				Assert.That(selection.Focused, Is.EqualTo(expected));
				Assert.That(list.SelectedIndex, Is.EqualTo(row));
				var focused = (Visual)window.FocusManager!.GetFocusedElement()!;
				Assert.That(new[] { focused }.Concat(focused.GetVisualAncestors())
					.OfType<Border>().Any(b => Equals(b.Tag, expected)), Is.True,
					"Actual keyboard focus must reach the selected cell");
			}
			list.SelectedIndex = 2;
			list.ScrollIntoView(2);
			window.UpdateLayout();
			Assert.That(list.Focus(), Is.True);
			await Press(Key.Left);
			AssertCell(2, 0);
			await Press(Key.End);
			AssertCell(2, InstrumentToneGridSelection.ColumnCount - 1);
			await Press(Key.Home);
			AssertCell(2, 0);
			await Press(Key.End, KeyModifiers.Control);
			AssertCell(rows.Length - 1, 0);
			await Press(Key.Home, KeyModifiers.Control);
			AssertCell(0, 0);
			list.SelectedIndex = 3;
			list.ScrollIntoView(3);
			window.UpdateLayout();
			Assert.That(list.Focus(), Is.True);
			await Press(Key.Right);
			AssertCell(3, InstrumentToneGridSelection.ColumnCount - 1);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task RowOnlyAndCellShiftNavigationPreserveAnchorAcrossReentry()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Shift navigation");
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		Window window = new() { Width = 1700, Height = 850, Content = editor };
		window.Show();
		try
		{
			var list = Field<ListBox>(editor, "_rows");
			var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
			uint revision = workspace.Document.AudioRevision;
			async Task Drain()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			void Press(Key key, RawInputModifiers modifiers, PhysicalKey physical)
			{
				window.KeyPress(key, modifiers, physical, null);
				window.KeyRelease(key, modifiers, physical, null);
			}
			void AssertRange(int start, int end)
			{
				Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(start)));
				Assert.That(selection.Extent, Is.EqualTo(new InstrumentToneGridSelection.Row(end)));
			}
			list.SelectedIndex = Array.FindIndex(rows, r => r.Index == 84);
			Assert.That(list.Focus(NavigationMethod.Tab), Is.True);
			await Drain();
			Press(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown);
			Press(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown);
			await Drain();
			AssertRange(84, 82);
			Assert.That(list.SelectedItem, Is.EqualTo(rows.Single(r => r.Index == 82)));

			Press(Key.Up, RawInputModifiers.Shift, PhysicalKey.ArrowUp);
			await Drain();
			AssertRange(84, 83);
			Assert.That(Field<TextBox>(editor, "_divisions").Focus(), Is.True);
			await Drain();
			Assert.That(list.Focus(NavigationMethod.Tab), Is.True);
			AssertRange(84, 83);
			Press(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
			await Drain();
			AssertRange(82, 82);

			// Enter a cell using Left, then extend twice without a
			// layout/dispatcher drain in between, as with held Shift+Down.
			Press(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft);
			await Drain();
			Assert.That(selection.Focused, Is.EqualTo(new InstrumentToneGridSelection.Cell(82, 0)));
			Press(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown);
			Press(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown);
			await Drain();
			AssertRange(82, 80);
			Assert.That(selection.Focused, Is.EqualTo(new InstrumentToneGridSelection.Cell(80, 0)));
			Assert.That(list.IsKeyboardFocusWithin, Is.True);

			Assert.That(Field<TextBox>(editor, "_divisions").Focus(), Is.True);
			await Drain();
			// Tab-style focus directly into a cell outside the old range.
			var visible = Field<System.Collections.Generic.Dictionary<InstrumentToneGridSelection.Cell,
				WeakReference<Border>>>(editor, "_visibleCells");
			Assert.That(visible[new(81, 0)].TryGetTarget(out Border? target), Is.True);
			Assert.That(target!.Focus(NavigationMethod.Tab), Is.True);
			AssertRange(82, 80);
			Press(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp);
			await Drain();
			AssertRange(82, 82);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public void ShiftPointerSelectionAndControlAUseActualInstrumentEditorEventRoutes()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Pointer and select all");
		InstrumentEditorControl editor = new(
			workspace, instrument, () => { }, _ => { });
		Window window = new() { Content = editor, Width = 1700, Height = 750 };
		window.Show();
		try
		{
			InstrumentToneGridSelection selection =
				Field<InstrumentToneGridSelection>(editor, "_selection");
			InstrumentToneGridRow[] projected =
				Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			ListBox list = Field<ListBox>(editor, "_rows");
			list.ScrollIntoView(1);
			window.UpdateLayout();
			var visible = Field<System.Collections.Generic.Dictionary<
				InstrumentToneGridSelection.Cell, WeakReference<Border>>>(
					editor, "_visibleCells");
			Point Position(int toneIndex)
			{
				Border surface = visible[new(toneIndex, 0)]
					.TryGetTarget(out Border? cell) ? cell! :
					throw new InvalidOperationException("Expected a realized grid cell.");
				return surface.TranslatePoint(
					new Point(12, surface.Bounds.Height / 2), window)!.Value;
			}
			void Click(Point point, RawInputModifiers modifiers)
			{
				window.MouseMove(point);
				window.MouseDown(point, MouseButton.Left, modifiers);
				window.MouseUp(point, MouseButton.Left, modifiers);
			}
			uint revision = workspace.Document.AudioRevision;
			Click(Position(84), RawInputModifiers.None);
			Click(Position(82), RawInputModifiers.Shift);
			selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
			selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(82));
			selection.Contains(new(83, 8), projected).Should().BeTrue(
				"Shift-click should include intervening complete rows");
			window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
			window.KeyRelease(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
			selection.Contains(new(0, 9), projected).Should().BeTrue();
			selection.Contains(new(84, 9), projected).Should().BeTrue();
			selection.Contains(new(null, 0), projected).Should().BeFalse();
			workspace.Document.AudioRevision.Should().Be(revision,
				"selection must never mutate the Instrument");
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task OrdinaryRowClicksResetRangeAndMouseDropdownPreservesBatch()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Pointer selection");
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		Window window = new() { Width = 1700, Height = 850, Content = editor };
		window.Show();
		try
		{
			var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
			var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			var list = Field<ListBox>(editor, "_rows");
			var visible = Field<System.Collections.Generic.Dictionary<
				InstrumentToneGridSelection.Cell, WeakReference<Border>>>(editor, "_visibleCells");
			async Task Drain()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			Border Cell(int tone, int column)
				=> visible[new(tone, column)].TryGetTarget(out Border? cell)
					? cell! : throw new InvalidOperationException("Expected realized row.");
			Point Center(Control control) => control.TranslatePoint(
				new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
			async Task Click(Point point, RawInputModifiers mods = RawInputModifiers.None)
			{
				window.MouseMove(point);
				window.MouseDown(point, MouseButton.Left, mods);
				window.MouseUp(point, MouseButton.Left, mods);
				await Drain();
			}
			void Range(int anchor, int extent)
			{
				Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(anchor)));
				Assert.That(selection.Extent, Is.EqualTo(new InstrumentToneGridSelection.Row(extent)));
				foreach (int i in Enumerable.Range(Math.Min(anchor, extent), Math.Abs(anchor - extent) + 1))
					Assert.That(selection.Contains(new(i, 7), rows), Is.True);
			}
			list.ScrollIntoView(1);
			await Drain();
			uint revision = workspace.Document.AudioRevision;
			await Click(Center(Cell(84, 0).Child!));
			await Click(Center(Cell(81, 1).Child!), RawInputModifiers.Shift);
			Range(84, 81);
			await Click(Center(Cell(82, 0).Child!));
			Range(82, 82);
			await Click(Center(Cell(84, 1).Child!), RawInputModifiers.Shift);
			Range(82, 84);
			// Click the padding just outside the cell content, then extend
			// back in the opposite direction.
			var row = Cell(83, 0).GetVisualAncestors().OfType<Border>()
				.First(b => b.Tag is InstrumentToneGridRow);
			Point chrome = row.TranslatePoint(new Point(2, row.Bounds.Height / 2), window)!.Value;
			await Click(chrome);
			Range(83, 83);
			await Click(Center(Cell(80, 0).Child!), RawInputModifiers.Shift);
			Range(83, 80);
			var combo = (ComboBox)Cell(81, 2).Child!;
			await Click(Center(combo));
			Assert.That(combo.IsDropDownOpen, Is.True);
			Range(83, 80);
			window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
			window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
			await Drain();
			Range(83, 80);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		}
		finally { window.Close(); }
	}

	[Test]
	public void VirtualizedRowTemplateRebuildPaintsEveryColumnOfSelectedRows()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Projected");
		InstrumentEditorControl editor =
			new(workspace, instrument, () => { }, _ => { });
		ListBox rows = Field<ListBox>(editor, "_rows");
		InstrumentToneGridRow[] projected =
			Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		InstrumentToneGridSelection selection =
			Field<InstrumentToneGridSelection>(editor, "_selection");
		selection.BeginAt(new(84, 2), projected);
		selection.Extend(new(82, 5), projected);
		uint revision = workspace.Document.AudioRevision;

		Border first = (Border)rows.ItemTemplate!.Build(
			projected.Single(row => row.Index == 83))!;
		Grid firstGrid = (Grid)first.Child!;
		AssertSelection(firstGrid, 2, true);
		AssertSelection(firstGrid, 5, true);
		AssertSelection(firstGrid, 6, true);
		first = null!; // model remains; recycled UI is disposable

		Border rebuilt = (Border)rows.ItemTemplate.Build(
			projected.Single(row => row.Index == 83))!;
		Grid grid = (Grid)rebuilt.Child!;
		AssertSelection(grid, 3, true);
		AssertSelection(grid, 1, true);
		AssertSelection(grid, 10, true);
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(84));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(82));
		workspace.Document.AudioRevision.Should().Be(revision);
	}

	private static void AssertSelection(Grid grid, int column, bool expected)
	{
		Border cell = grid.Children.OfType<Border>().Single(
			item => Grid.GetColumn(item) == column);
		// A nontransparent background represents selection; every other
		// cell has an ordinary transparent selection surface.
		bool active = cell.Background is SolidColorBrush brush && brush.Color.A != 0;
		active.Should().Be(expected);
	}

	private static (InstrumentToneGridRow[], InstrumentToneGridSelection) NewSelection()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Selector");
		return (new InstrumentToneGridModel(workspace, instrument).Rows.ToArray(),
			new InstrumentToneGridSelection());
	}

	private static T Field<T>(InstrumentEditorControl editor, string name)
		=> (T)typeof(InstrumentEditorControl).GetField(
			name, BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(editor)!;
}
