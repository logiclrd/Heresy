using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Heresy.UserInterface;

using AwesomeAssertions;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.UserInterface.Dialogs;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.InstrumentEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class InstrumentToneGridBatchEditorTests
{
	[AvaloniaTest]
	public async Task KeyboardPopupOwnsNavigationAndEditsInsideOrOutsideRange()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Popup");
		ObjectId sound = AddSource(workspace);
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		var window = new Window { Width = 1700, Height = 850, Content = editor };
		window.Show();
		try
		{
			var list = Field<ListBox>(editor, "_rows");
			var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
			var visible = Field<Dictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>>>(
				editor, "_visibleCells");

			async Task Drain()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}

			ComboBox Box(int tone)
			{
				Assert.That(visible[new(tone, 2)].TryGetTarget(out Border? surface), Is.True);
				return (ComboBox)surface!.Child!;
			}

			async Task KeyChord(Key key, RawInputModifiers mods, PhysicalKey physical)
			{
				window.KeyPress(key, mods, physical, null);
				window.KeyRelease(key, mods, physical, null);
				await Drain();
			}

			async Task Open(ComboBox box)
			{
				window.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
				window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
				window.KeyRelease(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
				window.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
				await Drain();
				Assert.That(box.IsDropDownOpen, Is.True);
				Assert.That(box.ContainerFromIndex(box.SelectedIndex), Is.InstanceOf<ComboBoxItem>());
				Assert.That(((ComboBoxItem)box.ContainerFromIndex(box.SelectedIndex)!).IsKeyboardFocusWithin,
					Is.True, "popup item must own keyboard focus");
			}

			async Task ChooseSource(ComboBox box)
			{
				var choices = box.ItemsSource!.Cast<object>().ToArray();
				int destination = Array.FindIndex(choices, choice =>
					(ObjectId?)choice.GetType().GetProperty("Id")!.GetValue(choice) == sound);
				Assert.That(destination, Is.GreaterThanOrEqualTo(0));
				int start = box.SelectedIndex;
				int delta = Math.Sign(destination - start);
				for (int i = start; i != destination; i += delta)
					await KeyChord(delta > 0 ? Key.Down : Key.Up, RawInputModifiers.None,
						delta > 0 ? PhysicalKey.ArrowDown : PhysicalKey.ArrowUp);
				Assert.That(((ComboBoxItem)box.ContainerFromIndex(destination)!).IsKeyboardFocusWithin,
					Is.True, "navigate to the named source, not an assumed item index");
				await KeyChord(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
			}

			list.ScrollIntoView(1);
			await Drain();
			Assert.That(Box(84).Focus(), Is.True);
			Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(84)));
			await KeyChord(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown);
			await KeyChord(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown);
			Assert.That(selection.Extent, Is.EqualTo(new InstrumentToneGridSelection.Row(82)));
			await KeyChord(Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight);
			await KeyChord(Key.Left, RawInputModifiers.Control, PhysicalKey.ArrowLeft);
			Assert.That(selection.Focused, Is.EqualTo(new InstrumentToneGridSelection.Cell(82, 2)));
			Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(84)));
			uint revision = workspace.Document.AudioRevision;
			var inside = Box(82);
			await Open(inside);
			await KeyChord(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
			Assert.That(selection.Focused, Is.EqualTo(new InstrumentToneGridSelection.Cell(82, 2)),
				"popup arrows must not move the grid cursor");
			await KeyChord(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
			Assert.That(inside.IsDropDownOpen, Is.False);
			Assert.That(list.IsKeyboardFocusWithin, Is.True);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));

			await Open(inside);
			await ChooseSource(inside);
			Assert.That(inside.IsDropDownOpen, Is.False);
			foreach (int tone in new[] { 84, 83, 82 })
				Assert.That(model.Rows.Single(r => r.Index == tone).Cells.SourceId, Is.EqualTo(sound));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));

			await KeyChord(Key.Down, RawInputModifiers.Control, PhysicalKey.ArrowDown);
			Assert.That(selection.Focused, Is.EqualTo(new InstrumentToneGridSelection.Cell(81, 2)));
			Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(84)));
			Assert.That(selection.Extent, Is.EqualTo(new InstrumentToneGridSelection.Row(82)));
			Assert.That(selection.Contains(new(81, 2), model.Rows.ToArray()), Is.False);
			var outside = Box(81);
			await Open(outside);
			Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(81)));
			Assert.That(selection.Extent, Is.EqualTo(selection.Anchor));
			await ChooseSource(outside);
			Assert.That(model.Rows.Single(r => r.Index == 81).Cells.SourceId, Is.EqualTo(sound));
			Assert.That(model.Rows.Single(r => r.Index == 80).Cells.SourceId, Is.Null);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 2));

			// Leaving and returning by ordinary row focus preserves the
			// range until the next unmodified navigation gesture.
			rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
			selection.BeginAt(new(84, 2), rows);
			selection.Extend(new(82, 2), rows);
			Assert.That(Field<TextBox>(editor, "_divisions").Focus(), Is.True);
			await Drain();
			Assert.That(list.Focus(NavigationMethod.Tab), Is.True);
			Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(84)));
			Assert.That(selection.Extent, Is.EqualTo(new InstrumentToneGridSelection.Row(82)));
			list.SelectedIndex = Array.FindIndex(rows, r => r.Index == 83);
			await KeyChord(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
			Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(82)));
			Assert.That(selection.Extent, Is.EqualTo(selection.Anchor));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task KeyboardVisitsBothFadeAndNnaAndPreservesPopupFocus()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Fade navigation");
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		var window = new Window { Width = 1800, Height = 850, Content = editor };
		window.Show();
		try
		{
			var list = Field<ListBox>(editor, "_rows");
			var visible = Field<Dictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>>>(editor, "_visibleCells");
			async Task Drain()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			T Cell<T>(int tone, int column) where T : Control
				=> (T)(visible[new(tone, column)].TryGetTarget(out Border? cell)
					? cell!.Child! : throw new InvalidOperationException("Cell not realized."));
			async Task Press(Key key, PhysicalKey physical)
			{
				window.KeyPress(key, RawInputModifiers.None, physical, null);
				window.KeyRelease(key, RawInputModifiers.None, physical, null);
				await Drain();
			}
			list.ScrollIntoView(1);
			await Drain();
			var panel = Cell<StackPanel>(84, 5);
			var fade = panel.Children.OfType<TextBox>().Single();
			var nna = panel.Children.OfType<ComboBox>().Single();
			var volume = Cell<ComboBox>(84, 6);
			Assert.That(fade.Focus(), Is.True);
			fade.CaretIndex = fade.Text?.Length ?? 0;
			await Press(Key.Right, PhysicalKey.ArrowRight);
			Assert.That(nna.IsKeyboardFocusWithin, Is.True);
			await Press(Key.Right, PhysicalKey.ArrowRight);
			Assert.That(volume.IsKeyboardFocusWithin, Is.True);
			await Press(Key.Left, PhysicalKey.ArrowLeft);
			Assert.That(nna.IsKeyboardFocusWithin, Is.True);
			await Press(Key.Left, PhysicalKey.ArrowLeft);
			Assert.That(fade.IsFocused, Is.True);
			fade.CaretIndex = fade.Text?.Length ?? 0;
			await Press(Key.Right, PhysicalKey.ArrowRight);
			window.KeyPress(Key.LeftAlt, RawInputModifiers.Alt, PhysicalKey.AltLeft, null);
			window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
			window.KeyRelease(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
			window.KeyRelease(Key.LeftAlt, RawInputModifiers.None, PhysicalKey.AltLeft, null);
			await Drain();
			Assert.That(nna.IsDropDownOpen, Is.True);
			await Press(Key.Escape, PhysicalKey.Escape);
			Assert.That(nna.IsDropDownOpen, Is.False);
			Assert.That(nna.IsKeyboardFocusWithin, Is.True);
			await Press(Key.Down, PhysicalKey.ArrowDown);
			Assert.That(Cell<StackPanel>(83, 5).Children.OfType<ComboBox>().Single().IsKeyboardFocusWithin, Is.True);
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public void SourceSelectionAcrossRowsPublishesMultipleDraftsInOneRevision()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "UI source");
		ObjectId sourceId = AddSource(workspace);
		InstrumentEditorControl editor = new(workspace, instrument,
			() => { }, _ => { });
		InstrumentToneGridModel model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(1, new(PitchMultiplier: 1.25));
		model.SetRow(2, new(PitchMultiplier: 1.5));
		model.SetRow(3, new(PitchMultiplier: 1.75));
		Refresh(editor);
		var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
		var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(3, 2), rows);
		selection.Extend(new(1, 5), rows);
		ComboBox source = RowCell<ComboBox>(editor, 2, 2);
		object choice = source.ItemsSource!.Cast<object>().Single(x =>
			(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == sourceId);
		uint before = workspace.Document.AudioRevision;
		source.SelectedItem = choice;

		workspace.Document.AudioRevision.Should().Be(before + 1);
		instrument.ToneSpecifications.Should().HaveCount(3);
		model.Rows.Single(row => row.Index == 1).Cells.PitchMultiplier.Should().Be(1.25);
		model.Rows.Single(row => row.Index == 2).Cells.PitchMultiplier.Should().Be(1.5);
		model.Rows.Single(row => row.Index == 3).Cells.PitchMultiplier.Should().Be(1.75);
		foreach (int i in new[] { 1, 2, 3 })
			model.Rows.Single(r => r.Index == i).Cells.SourceId.Should().Be(sourceId);
		model.Rows.Single(r => r.Index == 0).Cells.SourceId.Should().BeNull();
		selection.Anchor.Should().Be(new InstrumentToneGridSelection.Row(3));
		selection.Extent.Should().Be(new InstrumentToneGridSelection.Row(1));
	}

	[AvaloniaTest]
	public void EditingAnyColumnOnSelectedRowUpdatesEverySelectedRow()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Selective fields");
		ObjectId source = AddSource(workspace);
		ObjectId envelope = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new NodeEnvelopeDefinition(envelope, "Volume"));
		InstrumentEditorControl editor = new(workspace, instrument,
			() => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(1, new(SourceId: source));
		model.SetRow(2, new(SourceId: source));
		Refresh(editor);
		var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
		var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(2, 2), rows);
		selection.Extend(new(1, 5), rows);
		uint before = workspace.Document.AudioRevision;

		ComboBox nna = RowCell<StackPanel>(editor, 2, 5)
			.Children.OfType<ComboBox>().Single();
		nna.SelectedItem = InstrumentNnaAction.Off;
		workspace.Document.AudioRevision.Should().Be(before + 1);
		model.Rows.Single(r => r.Index == 1).Cells.Nna.Action
			.Should().Be(InstrumentNnaAction.Off);
		model.Rows.Single(r => r.Index == 2).Cells.Nna.Action
			.Should().Be(InstrumentNnaAction.Off);

		// Volume column 6 lies outside the old rectangular horizontal
		// bounds. Whole-row selection must still propagate this field
		// across both selected tones using ONE atomic edit transaction.
		ComboBox volume = RowCell<ComboBox>(editor, 2, 6);
		object option = volume.ItemsSource!.Cast<object>().Single(x =>
			(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == envelope);
		volume.SelectedItem = option;
		workspace.Document.AudioRevision.Should().Be(before + 2);
		model.Rows.Single(r => r.Index == 2).Cells.VolumeEnvelopeId.Should().Be(envelope);
		model.Rows.Single(r => r.Index == 1).Cells.VolumeEnvelopeId.Should().Be(envelope);
	}

	[AvaloniaTest]
	public void PitchEntryUsesDivisionUnitsAndWritesOneConstantValueNotRamp()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Forty-eight", divisions: 48);
		ObjectId source = AddSource(workspace);
		InstrumentEditorControl editor = new(workspace, instrument,
			() => { }, _ => { });
		InstrumentToneGridModel model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(10, new(SourceId: source, PitchMultiplier: 1.3));
		model.SetRow(11, new(SourceId: source, PitchMultiplier: 0.8));
		Refresh(editor);
		var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
		var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(11, 3), rows);
		selection.Extend(new(10, 5), rows);
		TextBox pitch = RowCell<TextBox>(editor, 11, 3);
		uint before = workspace.Document.AudioRevision;

		pitch.Text = "5";
		pitch.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
		workspace.Document.AudioRevision.Should().Be(before + 1);
		double expected = Math.Pow(2, 5.0 / 48);
		model.Rows.Single(r => r.Index == 10).Cells.PitchMultiplier
			.Should().BeApproximately(expected, 1e-14);
		model.Rows.Single(r => r.Index == 11).Cells.PitchMultiplier
			.Should().BeApproximately(expected, 1e-14);
		InstrumentToneNoteNotation.FormatDisplayPitch(expected, 48,
			CultureInfo.InvariantCulture).Should().Be("5");
	}

	[AvaloniaTest]
	public void InvalidMultiRowPitchRejectsWithoutClobberingAnyCell()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Rollback");
		ObjectId source = AddSource(workspace);
		InstrumentEditorControl editor = new(workspace, instrument,
			() => { }, _ => { });
		InstrumentToneGridModel model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(1, new(SourceId: source, PitchMultiplier: 1.3));
		model.SetRow(2, new(SourceId: source, PitchMultiplier: 1.7));
		Refresh(editor);
		var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
		var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(2, 3), rows);
		selection.Extend(new(1, 3), rows);
		uint before = workspace.Document.AudioRevision;
		TextBox pitch = RowCell<TextBox>(editor, 2, 3);
		pitch.Text = "999999";
		pitch.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));

		workspace.Document.AudioRevision.Should().Be(before);
		model.Rows.Single(r => r.Index == 1).Cells.PitchMultiplier.Should().Be(1.3);
		model.Rows.Single(r => r.Index == 2).Cells.PitchMultiplier.Should().Be(1.7);
		Field<TextBlock>(editor, "_message").Text.Should().NotBeNullOrEmpty();
	}

	[AvaloniaTest]
	public void SinglePitchDisplayDoesNotAlterExactExistingMultiplierOnFocus()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Exact", divisions: 48);
		ObjectId source = AddSource(workspace);
		double exact = Math.Pow(2, 5.0 / 48);
		InstrumentToneGridModel before = new(workspace, instrument);
		before.SetRow(4, new(SourceId: source, PitchMultiplier: exact));
		InstrumentEditorControl editor = new(workspace, instrument,
			() => { }, _ => { });
		TextBox input = RowCell<TextBox>(editor, 4, 3);
		input.Text.Should().Be("5");
		uint revision = workspace.Document.AudioRevision;
		input.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
		workspace.Document.AudioRevision.Should().Be(revision);
		instrument.ToneSpecifications[instrument.ToneTable[4]]
			.PitchMultiplier.Should().Be(exact);
	}

	[AvaloniaTest]
	public void ToneFilterDefinitionChoiceAppliesToSelectedRowsWithIndependentInstances()
	{
		DocumentWorkspace workspace = new();
		InstrumentDefinition instrument = InstrumentDocumentEditor.CreateInstrument(
			workspace, "Filters");
		ObjectId source = AddSource(workspace);
		ObjectId filterId = workspace.Document.AllocateObjectId();
		Heresy.Core.Filters.FilterDefinition filter = new(filterId, "Filter");
		workspace.Document.Add(filter);
		InstrumentEditorControl editor = new(workspace, instrument,
			() => { }, _ => { });
		InstrumentToneGridModel model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(1, new(SourceId: source));
		model.SetRow(2, new(SourceId: source));
		Refresh(editor);
		var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
		var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(2, 10), rows);
		selection.Extend(new(1, 10), rows);
		ComboBox chooser = RowCell<StackPanel>(editor, 2, 10)
			.Children.OfType<ComboBox>().Single();
		object choice = chooser.ItemsSource!.Cast<object>().Single(o =>
			(ObjectId?)o.GetType().GetProperty("Id")!.GetValue(o) == filterId);
		uint previousRevision = workspace.Document.AudioRevision;
		chooser.SelectedItem = choice;
		workspace.Document.AudioRevision.Should().Be(previousRevision + 1);
		var a = model.Rows.Single(r => r.Index == 1).Cells.FilterConfiguration;
		var b = model.Rows.Single(r => r.Index == 2).Cells.FilterConfiguration;
		a.Should().NotBeNull();
		b.Should().NotBeNull();
		a!.DefinitionId.Should().Be(filterId);
		b!.DefinitionId.Should().Be(filterId);
		a.Should().NotBeSameAs(b);
		a.Should().NotBeSameAs(
			instrument.ToneSpecifications[instrument.ToneTable[1]].FilterConfiguration);
	}
 
	[AvaloniaTest]
	public void LocalHistoryRestoresMultiRowBatchIncludingSourceLessDrafts()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "History");
		ObjectId sourceId = AddSource(workspace);
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(1, new(PitchMultiplier: 1.25));
		model.SetRow(2, new(PitchMultiplier: 1.5));
		Refresh(editor);
		var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
		var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(2, 2), rows);
		selection.Extend(new(1, 2), rows);
		var box = RowCell<ComboBox>(editor, 2, 2);
		uint revision = workspace.Document.AudioRevision;
		box.SelectedItem = box.ItemsSource!.Cast<object>().Single(x =>
			(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == sourceId);
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
		Assert.That(editor.CanUndo, Is.True);
		editor.ReplayHistory(false);
		Assert.That(instrument.ToneSpecifications, Is.Empty);
		Assert.That(model.Rows.Single(r => r.Index == 1).Cells.PitchMultiplier, Is.EqualTo(1.25));
		Assert.That(model.Rows.Single(r => r.Index == 2).Cells.PitchMultiplier, Is.EqualTo(1.5));
		Assert.That(model.Rows.Single(r => r.Index == 1).Cells.SourceId, Is.Null);
		Assert.That(selection.Anchor, Is.EqualTo(new InstrumentToneGridSelection.Row(2)));
		Assert.That(selection.Extent, Is.EqualTo(new InstrumentToneGridSelection.Row(1)));
		Assert.That(editor.CanUndo, Is.False);
		Assert.That(editor.CanRedo, Is.True);
		editor.ReplayHistory(true);
		Assert.That(instrument.ToneSpecifications, Has.Count.EqualTo(2));
		Assert.That(model.Rows.Single(r => r.Index == 2).Cells.SourceId, Is.EqualTo(sourceId));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));

		// A source-less field edit is locally undoable without publishing
		// a saved Instrument or advancing the audio revision.
		rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
		selection.BeginAt(new(3, 3), rows);
		var pitch = RowCell<TextBox>(editor, 3, 3);
		pitch.Text = "12";
		pitch.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
		Assert.That(model.Rows.Single(r => r.Index == 3).Cells.PitchMultiplier, Is.EqualTo(2));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
		editor.ReplayHistory(false);
		Assert.That(model.Rows.Single(r => r.Index == 3).Cells.PitchMultiplier, Is.EqualTo(1));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
		editor.ReplayHistory(true);
		Assert.That(model.Rows.Single(r => r.Index == 3).Cells.PitchMultiplier, Is.EqualTo(2));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
	}

	[AvaloniaTest]
	public void LookupAndBlanketNnaReplayPreserveExactToneMappingButClearEntryTemplate()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Lookup");
		ObjectId sourceId = AddSource(workspace);
		var filter = FilterDocumentEditor.CreateFilter(workspace, "Shared");
		var use = new Heresy.Core.Filters.FilterInstance(filter);
		use.SetStageParameter(1, "CutoffHz", Heresy.Core.Filters.FilterParameterValue.FromNumber(1234));
		filter.ChangeStageKind(1, Heresy.Core.Filters.FilterKind.BiquadHighShelf);
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(5, new(SourceId: sourceId, PitchMultiplier: 1.25, FilterConfiguration: use));
		model.SetRow(6, new(SourceId: sourceId, PitchMultiplier: 1.25, FilterConfiguration: use));
		model.SetRow(90, new(PitchMultiplier: 1.75));
		model.SetEntryDraft(120, new(PitchMultiplier: 1.5));
		Refresh(editor);
		var table = instrument.ToneTable.ToArray();
		uint audio = workspace.Document.AudioRevision;
		Field<TextBox>(editor, "_divisions").Text = "48";
		Field<TextBox>(editor, "_offset").Text = "2";
		typeof(InstrumentEditorControl).GetMethod("ApplyLookup", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(editor, []);
		Assert.That(instrument.Divisions, Is.EqualTo(48));
		Assert.That(instrument.Offset, Is.EqualTo(2));
		Assert.That(model.EntryIndex, Is.Null);
		Field<ComboBox>(editor, "_nnaOverride").SelectedItem = InstrumentNnaOverride.Continue;
		Assert.That(instrument.NnaOverride, Is.EqualTo(InstrumentNnaOverride.Continue));
		editor.ReplayHistory(false);
		Assert.That(instrument.NnaOverride, Is.EqualTo(InstrumentNnaOverride.UseToneNna));
		editor.ReplayHistory(false);
		Assert.That(instrument.Divisions, Is.EqualTo(12));
		Assert.That(instrument.Offset, Is.Zero);
		Assert.That(instrument.ToneTable, Is.EqualTo(table));
		Assert.That(model.EntryIndex, Is.Null);
		Assert.That(model.EntryCells, Is.EqualTo(InstrumentToneGridCells.Empty));
		Assert.That(model.Rows.Single(r => r.Index == 90).Cells.PitchMultiplier, Is.EqualTo(1.75));
		var restored = instrument.ToneSpecifications[instrument.ToneTable[5]].FilterConfiguration!;
		Assert.That(restored.Definition, Is.SameAs(filter));
		Assert.That(restored.HasSameHistoryOverrides(use), Is.True);
		Assert.That(editor.CanUndo, Is.False);
		editor.ReplayHistory(true);
		editor.ReplayHistory(true);
		Assert.That(instrument.Divisions, Is.EqualTo(48));
		Assert.That(instrument.NnaOverride, Is.EqualTo(InstrumentNnaOverride.Continue));
		Assert.That(instrument.ToneTable, Is.EqualTo(table));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 6));
	}

	[AvaloniaTest]
	public void MainWindowLookupHistoryAndFocusedDraftUseActiveLocalCommands()
	{
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		MainWindow window = new();
		var work = (DocumentWorkspace)typeof(MainWindow).GetField("_workspace", flags)!.GetValue(window)!;
		window.Show();
		try
		{
			var instrument = InstrumentDocumentEditor.CreateInstrument(work, "History");
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!.Invoke(window, ["Created", null]);
			typeof(MainWindow).GetMethods(flags).Single(method => method.Name == "ShowInstrumentEditor"
				&& method.GetParameters().Length == 2
				&& method.GetParameters()[0].ParameterType == typeof(InstrumentDefinition))
				.Invoke(window, [instrument, null]);
			window.UpdateLayout();
			var editor = (InstrumentEditorControl)((ContentControl)typeof(MainWindow)
				.GetField("_mainContent", flags)!.GetValue(window)!).Content!;
			var undo = (MenuItem)typeof(MainWindow).GetField("_undoSongMenuItem", flags)!.GetValue(window)!;
			var redo = (MenuItem)typeof(MainWindow).GetField("_redoSongMenuItem", flags)!.GetValue(window)!;
			var divisions = Field<TextBox>(editor, "_divisions");
			Assert.That(undo.IsEnabled, Is.False);
			Assert.That(divisions.Focus(), Is.True);
			divisions.Text = "48";
			typeof(InstrumentEditorControl).GetMethod("ApplyLookup", flags)!.Invoke(editor, []);
			Assert.That(instrument.Divisions, Is.EqualTo(48));
			Assert.That(undo.IsEnabled, Is.True);
			divisions.Text = "12345";
			divisions.CaretIndex = 2;
			uint audio = work.Document.AudioRevision;
			window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			Assert.That(divisions.Text, Is.EqualTo("48"));
			Assert.That(divisions.IsFocused, Is.True);
			Assert.That(divisions.CaretIndex, Is.EqualTo(2));
			Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
			undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(instrument.Divisions, Is.EqualTo(12));
			Assert.That(divisions.Text, Is.EqualTo("12"));
			Assert.That(divisions.CaretIndex, Is.EqualTo(2));
			Assert.That(undo.IsEnabled, Is.False);
			Assert.That(redo.IsEnabled, Is.True);
			window.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
			window.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
			Assert.That(instrument.Divisions, Is.EqualTo(48));
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!.Invoke(window, ["Return", null]);
			Assert.That(editor.CanUndo, Is.False);
			Assert.That(undo.IsEnabled, Is.True);
			undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(((InstrumentDefinition)work.Document.Objects[instrument.Id]).Divisions, Is.EqualTo(12));
		}
		finally { work.New(); window.Close(); }
	}

	[AvaloniaTest]
	public async Task UndoInsertionClearsTemplateAndFocusLossDoesNotReinsert()
	{
		DocumentWorkspace workspace = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(workspace, "Insertion");
		ObjectId source = AddSource(workspace);
		var editor = new InstrumentEditorControl(workspace, instrument, () => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		Window window = new() { Width = 1700, Height = 850, Content = editor };
		window.Show();
		try
		{
			var visible = Field<Dictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>>>(editor, "_visibleCells");
			async Task Drain()
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				window.UpdateLayout();
			}
			T Entry<T>(int column) where T : Control
				=> (T)(visible[new(null, column)].TryGetTarget(out Border? cell)
					? cell!.Child! : throw new InvalidOperationException("Entry row not realized."));
			await Drain();
			var index = Entry<TextBox>(0);
			Assert.That(index.Focus(), Is.True);
			index.Text = "5";
			var box = Entry<ComboBox>(2);
			box.SelectedItem = box.ItemsSource!.Cast<object>().Single(x =>
				(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == source);
			var header = Field<TextBox>(editor, "_divisions");
			Assert.That(header.Focus(), Is.True);
			await Drain();
			Assert.That(model.Rows.Single(r => r.Index == 5).Cells.SourceId, Is.EqualTo(source));
			Assert.That(model.EntryIndex, Is.Null);
			editor.ReplayHistory(false);
			await Drain();
			Assert.That(model.EntryIndex, Is.Null);
			Assert.That(model.EntryCells, Is.EqualTo(InstrumentToneGridCells.Empty));
			Assert.That(Entry<TextBox>(0).Text, Is.Null.Or.Empty);
			Assert.That(model.Rows.Single(r => r.Index == 5).Cells.SourceId, Is.Null);
			uint revision = workspace.Document.AudioRevision;
			Assert.That(Entry<TextBox>(0).Focus(), Is.True);
			Assert.That(header.Focus(), Is.True);
			await Drain();
			Assert.That(model.Rows.Single(r => r.Index == 5).Cells.SourceId, Is.Null);
			Assert.That(model.EntryIndex, Is.Null);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			Assert.That(editor.CanRedo, Is.True);
			editor.ReplayHistory(true);
			await Drain();
			Assert.That(model.Rows.Single(r => r.Index == 5).Cells.SourceId, Is.EqualTo(source));
			Assert.That(model.EntryIndex, Is.Null);
			editor.ReplayHistory(false);
			await Drain();
			index = Entry<TextBox>(0);
			Assert.That(index.Focus(), Is.True);
			Assert.That(index.Text, Is.Null.Or.Empty);
			index.Text = "6";
			box = Entry<ComboBox>(2);
			box.SelectedItem = box.ItemsSource!.Cast<object>().Single(x =>
				(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == source);
			Assert.That(header.Focus(), Is.True);
			await Drain();
			Assert.That(model.Rows.Single(r => r.Index == 6).Cells.SourceId, Is.EqualTo(source));
			Assert.That(model.Rows.Single(r => r.Index == 5).Cells.SourceId, Is.Null);
			Assert.That(editor.CanRedo, Is.False);
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task NestedFilterDialogOwnsHistoryAndAcceptsOneParentBatch()
	{
		DocumentWorkspace work = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(work, "Nested");
		ObjectId source = AddSource(work);
		var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
		FilterDocumentEditor.AddStage(work, filter);
		var useA = new FilterInstance(filter);
		useA.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(1200));
		var useB = new FilterInstance(filter);
		useB.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(1500));
		var editor = new InstrumentEditorControl(work, instrument, () => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		model.SetRow(84, new(SourceId: source, FilterConfiguration: useA));
		model.SetRow(83, new(SourceId: source, FilterConfiguration: useB));
		Refresh(editor);
		Window owner = new() { Width = 1800, Height = 850, Content = editor };
		owner.Show();
		const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
		InstrumentFilterDialog? dialog = null;
		try
		{
			async Task Drain()
			{
				owner.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				owner.UpdateLayout();
				dialog?.UpdateLayout();
			}
			var selection = Field<InstrumentToneGridSelection>(editor, "_selection");
			var list = Field<ListBox>(editor, "_rows");
			var visible = Field<Dictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>>>(editor, "_visibleCells");
			T DialogField<T>(string name) => (T)typeof(InstrumentFilterDialog).GetField(name, flags)!.GetValue(dialog)!;
			T ControlField<T>(FilterInstanceEditorControl child, string name)
				=> (T)typeof(FilterInstanceEditorControl).GetField(name, flags)!.GetValue(child)!;
			FilterInstance Use(int tone) => model.Rows.Single(r => r.Index == tone).Cells.FilterConfiguration!;
			double Cutoff(int tone) => Use(tone).GetStageParameters(1).GetParameter("CutoffHz").NumericValue;
			async Task<FilterInstanceEditorControl> Open()
			{
				list.ScrollIntoView(1);
				await Drain();
				var rows = Field<InstrumentToneGridRow[]>(editor, "_projectedRows");
				selection.BeginAt(new(84, 10), rows);
				selection.Extend(new(83, 10), rows);
				Assert.That(visible[new(84, 10)].TryGetTarget(out Border? cell), Is.True);
				var button = ((StackPanel)cell!.Child!).Children.OfType<Button>().Single();
				button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				dialog = Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog");
				Assert.That(dialog, Is.Not.Null);
				await Drain();
				return DialogField<FilterInstanceEditorControl>("_editor");
			}
			TextBox Value(FilterInstanceEditorControl child)
				=> (TextBox)ControlField<Dictionary<string, Control>>(child, "_editors")["CutoffHz"];
			void Set(FilterInstanceEditorControl child, string value)
			{
				ControlField<Dictionary<string, CheckBox>>(child, "_overrideToggles")["CutoffHz"].IsChecked = true;
				Value(child).Text = value;
				ControlField<Button>(child, "_apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			}
			void Undo()
			{
				InstrumentFilterDialog active = dialog
					?? throw new InvalidOperationException("Expected an open nested Filter dialog.");
				active.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
				active.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			}
			void ParentUnchanged(uint revision)
			{
				Assert.That(Cutoff(84), Is.EqualTo(1200));
				Assert.That(Cutoff(83), Is.EqualTo(1500));
				Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
				Assert.That(editor.CanUndo, Is.False);
			}
			uint revision = work.Document.AudioRevision;
			var child = await Open();
			Assert.That(DialogField<MenuItem>("_undo").IsEnabled, Is.False);
			Set(child, "2400");
			Set(child, "3600");
			Assert.That(DialogField<MenuItem>("_undo").IsEnabled, Is.True);
			ParentUnchanged(revision);
			Assert.That(Value(child).Focus(), Is.True);
			Value(child).Text = "bad";
			Value(child).CaretIndex = 1;
			Undo();
			Assert.That(Value(child).Text, Is.EqualTo("3600"));
			Assert.That(Value(child).CaretIndex, Is.EqualTo(4));
			Undo();
			Assert.That(Value(child).Text, Is.EqualTo("2400"));
			DialogField<MenuItem>("_redo").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(Value(child).Text, Is.EqualTo("3600"));
			Undo();
			Undo();
			Assert.That(Value(child).Text, Is.EqualTo("1200"));
			Assert.That(DialogField<MenuItem>("_undo").IsEnabled, Is.False);
			Undo(); // no fallthrough to the parent
			ParentUnchanged(revision);
			dialog!.Close(); // net no-op: don't homogenize the other selected row
			await Drain();
			ParentUnchanged(revision);

			child = await Open();
			Set(child, "2200");
			InstrumentFilterDialog cancelled = dialog
				?? throw new InvalidOperationException("Expected an open nested Filter dialog.");
			bool closed = false;
			cancelled.Closed += (_, _) => closed = true;
			cancelled.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
			Assert.That(closed, Is.True, "Escape closes the nested dialog");
			// Escape closes the native TopLevel during KeyPress. Do not send input
			// or run layout on that disposed window; release on the surviving owner.
			dialog = null;
			await Drain();
			owner.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
			Assert.That(Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog"), Is.Null);
			ParentUnchanged(revision);

			child = await Open();
			Set(child, "2500");
			var stages = ControlField<ListBox>(child, "_stages");
			stages.SelectedIndex = 1;
			Set(child, "3200");
			Assert.That(Value(child).Focus(), Is.True);
			Undo();
			Assert.That(ControlField<ListBox>(child, "_stages").SelectedIndex, Is.EqualTo(1));
			Assert.That(Value(child).Text, Is.EqualTo("1000"));
			DialogField<MenuItem>("_redo").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(Value(child).Text, Is.EqualTo("3200"));
			Value(child).Text = "bad";
			dialog!.Close();
			Assert.That(dialog.IsVisible, Is.True, "invalid acceptance stays open");
			ParentUnchanged(revision);
			Value(child).Text = "3500"; // OK also commits this pending draft
			dialog.Close();
			await Drain();
			Assert.That(Cutoff(84), Is.EqualTo(2500));
			Assert.That(Cutoff(83), Is.EqualTo(2500));
			Assert.That(Use(83).GetStageParameters(2).GetParameter("CutoffHz").NumericValue, Is.EqualTo(3500));
			Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
			Assert.That(editor.CanUndo, Is.True);
			editor.ReplayHistory(false);
			await Drain();
			ParentUnchanged(revision + 2);
			Assert.That(editor.CanRedo, Is.True);
			// An unchanged dialog must not cut the parent's redo branch.
			child = await Open();
			dialog!.Close();
			await Drain();
			Assert.That(editor.CanRedo, Is.True);
			editor.ReplayHistory(true);
			await Drain();
			Assert.That(Cutoff(84), Is.EqualTo(2500));
			Assert.That(Cutoff(83), Is.EqualTo(2500));
			Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 3));
		}
		finally
		{
			if (dialog?.IsVisible == true)
				typeof(InstrumentFilterDialog).GetMethod("Cancel", flags)!.Invoke(dialog, []);
			owner.Close();
		}
	}

	[AvaloniaTest]
	public async Task NestedFilterOnEntryTemplateDoesNotCommitUntilLeavingEntryRow()
	{
		DocumentWorkspace work = new();
		var instrument = InstrumentDocumentEditor.CreateInstrument(work, "Entry Filter");
		ObjectId source = AddSource(work);
		var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
		var editor = new InstrumentEditorControl(work, instrument, () => { }, _ => { });
		var model = Field<InstrumentToneGridModel>(editor, "_model");
		Window owner = new() { Width = 1800, Height = 850, Content = editor };
		owner.Show();
		const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
		InstrumentFilterDialog? dialog = null;
		try
		{
			async Task Drain()
			{
				owner.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				owner.UpdateLayout();
			}
			var visible = Field<Dictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>>>(editor, "_visibleCells");
			T Entry<T>(int column) where T : Control
				=> (T)(visible[new(null, column)].TryGetTarget(out Border? cell)
					? cell!.Child! : throw new InvalidOperationException("Entry row not realized."));
			await Drain();
			var index = Entry<TextBox>(0);
			Assert.That(index.Focus(), Is.True);
			index.Text = "7";
			var sourceBox = Entry<ComboBox>(2);
			sourceBox.SelectedItem = sourceBox.ItemsSource!.Cast<object>().Single(x =>
				(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == source);
			var filterCell = Entry<StackPanel>(10);
			var choice = filterCell.Children.OfType<ComboBox>().Single();
			choice.SelectedItem = choice.ItemsSource!.Cast<object>().Single(x =>
				(ObjectId?)x.GetType().GetProperty("Id")!.GetValue(x) == filter.Id);
			var button = filterCell.Children.OfType<Button>().Single();
			Assert.That(button.Focus(), Is.True);
			uint revision = work.Document.AudioRevision;
			button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			dialog = Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog");
			Assert.That(dialog, Is.Not.Null);
			await Drain();
			var child = (FilterInstanceEditorControl)typeof(InstrumentFilterDialog).GetField("_editor", flags)!.GetValue(dialog)!;
			var toggles = (Dictionary<string, CheckBox>)typeof(FilterInstanceEditorControl).GetField("_overrideToggles", flags)!.GetValue(child)!;
			var fields = (Dictionary<string, Control>)typeof(FilterInstanceEditorControl).GetField("_editors", flags)!.GetValue(child)!;
			toggles["CutoffHz"].IsChecked = true;
			((TextBox)fields["CutoffHz"]).Text = "4567";
			Assert.That(model.EntryIndex, Is.EqualTo(7));
			Assert.That(instrument.ToneSpecifications, Is.Empty);
			dialog!.Close();
			await Drain();
			Assert.That(model.EntryIndex, Is.EqualTo(7));
			Assert.That(model.EntryCells.FilterConfiguration!.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(4567));
			Assert.That(instrument.ToneSpecifications, Is.Empty);
			Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
			Assert.That(editor.CanUndo, Is.False);
			Assert.That(Entry<TextBox>(0).Focus(), Is.True);
			Assert.That(Field<TextBox>(editor, "_divisions").Focus(), Is.True);
			await Drain();
			Assert.That(model.EntryIndex, Is.Null);
			Assert.That(model.Rows.Single(row => row.Index == 7).Cells.SourceId, Is.EqualTo(source));
			Assert.That(model.Rows.Single(row => row.Index == 7).Cells.FilterConfiguration!.GetOverrides(1)["CutoffHz"].NumericValue,
				Is.EqualTo(4567));
			Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
			editor.ReplayHistory(false);
			await Drain();
			Assert.That(model.EntryIndex, Is.Null);
			Assert.That(instrument.ToneSpecifications, Is.Empty);
			Assert.That(editor.CanRedo, Is.True);
			editor.ReplayHistory(true);
			await Drain();
			Assert.That(model.Rows.Single(row => row.Index == 7).Cells.FilterConfiguration!.GetOverrides(1)["CutoffHz"].NumericValue,
				Is.EqualTo(4567));
		}
		finally
		{
			if (dialog?.IsVisible == true)
				typeof(InstrumentFilterDialog).GetMethod("Cancel", flags)!.Invoke(dialog, []);
			owner.Close();
		}
	}

	private static T RowCell<T>(InstrumentEditorControl editor,
		int toneIndex, int column) where T : Control
	{
		ListBox list = Field<ListBox>(editor, "_rows");
		var row = list.ItemsSource!.Cast<InstrumentToneGridRow>().Single(r =>
			r.Index == toneIndex);
		Grid grid = (Grid)((Border)list.ItemTemplate!.Build(row)!).Child!;
		return (T)((Border)grid.Children.Single(control =>
			Grid.GetColumn(control) == column)).Child!;
	}

	private static void Refresh(InstrumentEditorControl editor)
		=> typeof(InstrumentEditorControl).GetMethod(
			"RefreshRows", BindingFlags.NonPublic | BindingFlags.Instance)!
			.Invoke(editor, new object?[] { null });

	private static T Field<T>(InstrumentEditorControl editor, string name)
		=> (T)typeof(InstrumentEditorControl).GetField(
			name, BindingFlags.NonPublic | BindingFlags.Instance)!
			.GetValue(editor)!;

	private static ObjectId AddSource(DocumentWorkspace workspace)
	{
		ObjectId id = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new DataPatternDefinition(id, "Source"));
		return id;
	}
}
