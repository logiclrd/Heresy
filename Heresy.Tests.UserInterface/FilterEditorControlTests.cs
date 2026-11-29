using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Headless.NUnit;

using Heresy.Core.Filters;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FilterEditorControlTests
{
	[AvaloniaTest]
	public void GroupHeadingsAreDisabledAndAllFilterKindsAreSelectable()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Sweep");
		FilterEditorControl editor = NewEditor(workspace, definition);
		ComboBox selector = Field<ComboBox>(editor, "_kind");

		ComboBoxItem[] options = selector.Items.OfType<ComboBoxItem>().ToArray();
		Assert.That(options.Length, Is.EqualTo(FilterCatalogue.MenuItems.Count));
		Assert.That(options.Count(x => !x.IsEnabled), Is.EqualTo(5));
		Assert.That(options.Where(x => x.IsEnabled)
			.Select(x => (FilterKind)x.Tag!),
			Is.EquivalentTo(Enum.GetValues<FilterKind>()));
		Assert.That(options.Where(x => !x.IsEnabled).All(x => x.Tag is null),
			Is.True);
		Assert.That(options.First(x => x.Tag is FilterKind kind
			&& kind == FilterKind.CombFeedforward).IsEnabled, Is.True);
		Assert.That(selector.SelectedItem, Is.Not.Null);
	}

	[AvaloniaTest]
	public void InvalidNumericDraftDoesNotCommitThenValidDraftCommitsOnce()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Sweep");
		FilterEditorControl editor = NewEditor(workspace, definition);
		Dictionary<string, Control> controls =
			Field<Dictionary<string, Control>>(editor, "_editors");
		TextBox cutoff = (TextBox)controls["CutoffHz"];
		TextBox name = Field<TextBox>(editor, "_name");
		TextBlock message = Field<TextBlock>(editor, "_message");
		uint revision = workspace.Document.AudioRevision;

		cutoff.Text = "NaN";
		name.Text = "low";
		Call(editor, "ApplyDraft");
		Assert.That(message.Text, Does.Contain("finite"));
		Assert.That(definition.GetStage(1).Name, Is.EqualTo("stage1"));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));

		cutoff.Text = "2400";
		Call(editor, "ApplyDraft");
		Assert.That(definition.GetStage(1).Name, Is.EqualTo("low"));
		Assert.That(definition.GetStage(1).DefaultParameters["CutoffHz"]
			.NumericValue, Is.EqualTo(2400));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));

		Call(editor, "ApplyDraft");
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
	}

	[AvaloniaTest]
	public void ChangingKindBuildsNewTypedFieldsAndValidatesAtomically()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Phase");
		FilterEditorControl editor = NewEditor(workspace, definition);
		ComboBox selector = Field<ComboBox>(editor, "_kind");
		ComboBoxItem choice = selector.Items.OfType<ComboBoxItem>()
			.Single(item => item.Tag is FilterKind kind
				&& kind == FilterKind.FirBandPass);
		selector.SelectedItem = choice;

		Dictionary<string, Control> fields =
			Field<Dictionary<string, Control>>(editor, "_editors");
		Assert.That(fields.Keys, Does.Contain("TapCount"));
		Assert.That(fields.Keys, Does.Contain("PhaseResponse"));
		Assert.That(fields["TapCount"], Is.TypeOf<TextBox>());
		ComboBox phase = (ComboBox)fields["PhaseResponse"];
		Assert.That(phase.ItemsSource!.Cast<string>(),
			Is.EquivalentTo(new[] { "Linear", "Minimum", "Maximum" }));
		phase.SelectedItem = "Minimum";
		((TextBox)fields["TapCount"]).Text = "255";
		((TextBox)fields["LowCutoffHz"]).Text = "6000";
		((TextBox)fields["HighCutoffHz"]).Text = "1000";
		uint audio = workspace.Document.AudioRevision;
		Call(editor, "ApplyDraft");
		Assert.That(definition.GetStage(1).Kind, Is.EqualTo(FilterKind.OnePole));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio));

		((TextBox)fields["HighCutoffHz"]).Text = "9000";
		Call(editor, "ApplyDraft");
		Assert.That(definition.GetStage(1).Kind, Is.EqualTo(FilterKind.FirBandPass));
		Assert.That(definition.GetStage(1).DefaultParameters["PhaseResponse"]
			.ChoiceValue, Is.EqualTo("Minimum"));
		Assert.That(definition.GetStage(1).DefaultParameters["TapCount"]
			.NumericValue, Is.EqualTo(255));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 1));
	}

	[AvaloniaTest]
	public void StaleExternalEditDoesNotOverwriteLocallyDirtyFields()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Shared");
		FilterEditorControl editor = NewEditor(workspace, definition);
		TextBox name = Field<TextBox>(editor, "_name");
		name.Text = "local_draft";
		FilterStageDefinition otherEditorBaseline = definition.GetStage(1);
		FilterDocumentEditor.ApplyStage(workspace, definition, 1,
			otherEditorBaseline, "remote", FilterKind.OnePole,
			otherEditorBaseline.DefaultParameters);
		uint revision = workspace.Document.AudioRevision;
		Call(editor, "ApplyDraft");
		Assert.That(definition.GetStage(1).Name, Is.EqualTo("remote"));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		Assert.That(name.Text, Is.EqualTo("local_draft"));
		Assert.That(Field<TextBlock>(editor, "_message").Text,
			Does.Contain("Reload"));

		Call(editor, "ReloadStage");
		Assert.That(name.Text, Is.EqualTo("remote"));
	}

	[AvaloniaTest]
	public void KindReplayRestoresHistoricalGenerationsDefaultsAndDormantOverrides()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Shared");
		FilterInstance use = new(definition);
		use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(1234));
		FilterStageDefinition original = definition.GetStage(1);
		long originalGeneration = use.GetStageGenerationForPersistence(1);
		FilterEditorControl editor = NewEditor(workspace, definition);
		ComboBox selector = Field<ComboBox>(editor, "_kind");
		selector.SelectedItem = selector.Items.OfType<ComboBoxItem>()
			.Single(item => item.Tag is FilterKind kind && kind == FilterKind.FirBandPass);
		Field<TextBox>(editor, "_name").Text = "band";
		var fields = Field<Dictionary<string, Control>>(editor, "_editors");
		((TextBox)fields["TapCount"]).Text = "255";
		((ComboBox)fields["PhaseResponse"]).SelectedItem = "Minimum";
		uint revision = workspace.Document.AudioRevision;
		Call(editor, "ApplyDraft");
		FilterStageDefinition changed = definition.GetStage(1);
		Assert.That(changed.Kind, Is.EqualTo(FilterKind.FirBandPass));
		Assert.That(use.GetOverrides(1), Is.Empty);
		Assert.That(use.GetStageGenerationForPersistence(1), Is.EqualTo(originalGeneration + 1));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
		editor.ReplayHistory(false);
		Assert.That(use.Definition, Is.SameAs(definition));
		Assert.That(definition.GetStage(1), Is.SameAs(original));
		Assert.That(use.GetStageGenerationForPersistence(1), Is.EqualTo(originalGeneration));
		Assert.That(use.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(1234));
		Assert.That(editor.CanUndo, Is.False);
		Assert.That(editor.CanRedo, Is.True);
		editor.ReplayHistory(true);
		Assert.That(definition.GetStage(1), Is.SameAs(changed));
		Assert.That(use.GetOverrides(1), Is.Empty);
		Assert.That(use.GetStageGenerationForPersistence(1), Is.EqualTo(originalGeneration + 1));
		Assert.That(((TextBox)fields["TapCount"]).Text, Is.EqualTo("255"));
		Assert.That(((ComboBox)fields["PhaseResponse"]).SelectedItem, Is.EqualTo("Minimum"));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
	}

	[AvaloniaTest]
	public void AddMoveRemoveRestoreOrderAllocatorAndExistingUse()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Stages");
		// The use exists before the local session, so no out-of-band edit
		// is needed to observe dormant overrides during replay.
		FilterStageDefinition second = FilterDocumentEditor.AddStage(workspace, definition);
		FilterInstance use = new(definition);
		use.SetStageParameter(second.StageId, "CutoffHz", FilterParameterValue.FromNumber(2000));
		var editor = NewEditor(workspace, definition);
		int next = definition.NextStageIdForPersistence;
		uint revision = workspace.Document.AudioRevision;
		Call(editor, "AddStage");
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 2, 3 }));
		Assert.That(definition.NextStageIdForPersistence, Is.EqualTo(next + 1));
		typeof(FilterEditorControl).GetMethod("MoveStage", BindingFlags.NonPublic | BindingFlags.Instance)!
			.Invoke(editor, [-1]);
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 3, 2 }));
		var list = Field<ListBox>(editor, "_stages");
		list.SelectedItem = list.Items.OfType<ListBoxItem>().Single(item => (int)item.Tag! == 2);
		Call(editor, "RemoveStage");
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 3 }));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
		editor.ReplayHistory(false);
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 3, 2 }));
		Assert.That(use.GetOverrides(2)["CutoffHz"].NumericValue, Is.EqualTo(2000));
		editor.ReplayHistory(false);
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 2, 3 }));
		editor.ReplayHistory(false);
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 2 }));
		Assert.That(definition.NextStageIdForPersistence, Is.EqualTo(next));
		Assert.That(definition.StageGenerationsForPersistence.Keys, Is.EquivalentTo(new[] { 1, 2 }));
		Assert.That(editor.CanUndo, Is.False);
		for (int i = 0; i < 3; i++) editor.ReplayHistory(true);
		Assert.That(definition.Stages.Select(stage => stage.StageId), Is.EqualTo(new[] { 1, 3 }));
		Assert.That(definition.StageGenerationsForPersistence.Keys, Is.EquivalentTo(new[] { 1, 2, 3 }));
		Assert.That(editor.CanRedo, Is.False);
	}

	[AvaloniaTest]
	public void MainWindowMenuAndKeyboardRestoreDraftAndCommittedStageWithCaret()
	{
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		MainWindow window = new();
		var work = (DocumentWorkspace)typeof(MainWindow).GetField("_workspace", flags)!.GetValue(window)!;
		window.Show();
		try
		{
			var filter = FilterDocumentEditor.CreateFilter(work, "Filter");
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!.Invoke(window, ["Created", null]);
			typeof(MainWindow).GetMethods(flags).Single(method => method.Name == "ShowFilterEditor"
				&& method.GetParameters().Length == 2
				&& method.GetParameters()[0].ParameterType == typeof(FilterDefinition))
				.Invoke(window, [filter, null]);
			window.UpdateLayout();
			var editor = (FilterEditorControl)((ContentControl)typeof(MainWindow)
				.GetField("_mainContent", flags)!.GetValue(window)!).Content!;
			var undo = (MenuItem)typeof(MainWindow).GetField("_undoSongMenuItem", flags)!.GetValue(window)!;
			var redo = (MenuItem)typeof(MainWindow).GetField("_redoSongMenuItem", flags)!.GetValue(window)!;
			var name = Field<TextBox>(editor, "_name");
			Assert.That(undo.IsEnabled, Is.False);
			Assert.That(name.Focus(), Is.True);
			name.Text = "low";
			Call(editor, "ApplyDraft");
			Assert.That(filter.GetStage(1).Name, Is.EqualTo("low"));
			Assert.That(undo.IsEnabled, Is.True);
			name.Text = "uncommitted";
			name.CaretIndex = 1;
			uint revision = work.Document.AudioRevision;
			window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			Assert.That(name.Text, Is.EqualTo("low"));
			Assert.That(name.CaretIndex, Is.EqualTo(3));
			Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
			undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(filter.GetStage(1).Name, Is.EqualTo("stage1"));
			Assert.That(name.CaretIndex, Is.EqualTo(name.Text!.Length));
			Assert.That(undo.IsEnabled, Is.False);
			Assert.That(redo.IsEnabled, Is.True);
			window.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
			window.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
			Assert.That(filter.GetStage(1).Name, Is.EqualTo("low"));
			name.Text = "draft";
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!.Invoke(window, ["Return", null]);
			Assert.That(editor.CanUndo, Is.True, "draft blocks departure");
			editor.ReplayHistory(false);
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!.Invoke(window, ["Return", null]);
			Assert.That(editor.CanUndo, Is.False);
			Assert.That(undo.IsEnabled, Is.True);
			undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(((FilterDefinition)work.Document.Objects[filter.Id]).GetStage(1).Name, Is.EqualTo("stage1"));
		}
		finally { work.New(); window.Close(); }
	}

	[AvaloniaTest]
	public void FocusedNumericDraftUndoKeepsUnappliedHighShelfTypeAndOtherFields()
	{
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		MainWindow window = new();
		var work = (DocumentWorkspace)typeof(MainWindow).GetField("_workspace", flags)!.GetValue(window)!;
		window.Show();
		try
		{
			var filter = FilterDocumentEditor.CreateFilter(work, "Filter");
			typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!.Invoke(window, ["Created", null]);
			typeof(MainWindow).GetMethods(flags).Single(method => method.Name == "ShowFilterEditor"
				&& method.GetParameters().Length == 2
				&& method.GetParameters()[0].ParameterType == typeof(FilterDefinition))
				.Invoke(window, [filter, null]);
			window.UpdateLayout();
			var editor = (FilterEditorControl)((ContentControl)typeof(MainWindow)
				.GetField("_mainContent", flags)!.GetValue(window)!).Content!;
			var undo = (MenuItem)typeof(MainWindow).GetField("_undoSongMenuItem", flags)!.GetValue(window)!;
			var redo = (MenuItem)typeof(MainWindow).GetField("_redoSongMenuItem", flags)!.GetValue(window)!;
			var selector = Field<ComboBox>(editor, "_kind");
			var highShelf = selector.Items.OfType<ComboBoxItem>().Single(item =>
				item.Tag is FilterKind kind && kind == FilterKind.BiquadHighShelf);
			uint revision = work.Document.DocumentRevision;
			uint audio = work.Document.AudioRevision;
			selector.SelectedItem = highShelf;
			window.UpdateLayout();
			var fields = Field<Dictionary<string, Control>>(editor, "_editors");
			Assert.That(fields.Count, Is.EqualTo(3));
			var gain = (TextBox)fields["GainDb"];
			var cutoff = (TextBox)fields["CutoffHz"];
			string initialCutoff = cutoff.Text!;
			gain.Text = "12";
			Assert.That(cutoff.Focus(), Is.True);
			cutoff.Text = "bad";
			cutoff.CaretIndex = 1;
			cutoff.SelectionStart = 0;
			cutoff.SelectionEnd = 1;
			void Undo()
			{
				window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
				window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			}
			Undo();
			Assert.That(selector.SelectedItem, Is.SameAs(highShelf));
			Assert.That(fields["CutoffHz"], Is.SameAs(cutoff));
			Assert.That(cutoff.Text, Is.EqualTo(initialCutoff));
			Assert.That(cutoff.IsFocused, Is.True);
			Assert.That(cutoff.CaretIndex, Is.EqualTo(initialCutoff.Length));
			Assert.That(cutoff.SelectionStart, Is.EqualTo(initialCutoff.Length));
			Assert.That(cutoff.SelectionEnd, Is.EqualTo(initialCutoff.Length));
			Assert.That(gain.Text, Is.EqualTo("12"), "other drafts survive");
			Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.OnePole));
			Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
			Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
			Assert.That(undo.IsEnabled, Is.True, "the type draft remains");
			Assert.That(redo.IsEnabled, Is.False);
			Assert.That(gain.Focus(), Is.True);
			Undo();
			Assert.That(gain.Text, Is.EqualTo("0"));
			Assert.That(selector.SelectedItem, Is.SameAs(highShelf));
			Undo(); // No changed focused textbox: discard remaining type draft.
			Assert.That(((ComboBoxItem)selector.SelectedItem!).Tag, Is.EqualTo(FilterKind.OnePole));
			Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
			Assert.That(undo.IsEnabled, Is.False);

			// An applied kind change is a domain checkpoint. A subsequent
			// focused parameter draft must not consume that checkpoint.
			selector.SelectedItem = highShelf;
			Call(editor, "ApplyDraft");
			Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.BiquadHighShelf));
			window.UpdateLayout();
			cutoff = (TextBox)fields["CutoffHz"];
			initialCutoff = cutoff.Text!;
			Assert.That(cutoff.Focus(), Is.True);
			cutoff.Text = "1234";
			Undo();
			Assert.That(cutoff.Text, Is.EqualTo(initialCutoff));
			Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.BiquadHighShelf));
			Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
			Undo();
			Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.OnePole));
			Assert.That(redo.IsEnabled, Is.True);
		}
		finally { work.New(); window.Close(); }
	}

	[AvaloniaTest]
	public void StaleHistoryRefusesReplayAndExplicitReloadAllowsNewSession()
	{
		DocumentWorkspace workspace = new();
		FilterDefinition definition = FilterDocumentEditor.CreateFilter(workspace, "Shared");
		var editor = NewEditor(workspace, definition);
		Field<TextBox>(editor, "_name").Text = "local";
		Call(editor, "ApplyDraft");
		FilterStageDefinition baseline = definition.GetStage(1);
		FilterDocumentEditor.ApplyStage(workspace, definition, 1, baseline,
			"remote", baseline.Kind, baseline.DefaultParameters);
		uint revision = workspace.Document.AudioRevision;
		editor.ReplayHistory(false);
		Assert.That(definition.GetStage(1).Name, Is.EqualTo("remote"));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		Call(editor, "ReloadStage");
		Assert.That(editor.CanUndo, Is.False);
		Field<TextBox>(editor, "_name").Text = "new_local";
		Call(editor, "ApplyDraft");
		Assert.That(editor.CanUndo, Is.True);
		editor.ReplayHistory(false);
		Assert.That(definition.GetStage(1).Name, Is.EqualTo("remote"));
	}

	private static FilterEditorControl NewEditor(
		DocumentWorkspace workspace, FilterDefinition definition)
		=> new(workspace, definition, () => { }, _ => { });

	private static T Field<T>(FilterEditorControl editor, string name)
		=> (T)typeof(FilterEditorControl)
			.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
			.GetValue(editor)!;

	private static void Call(FilterEditorControl editor, string method)
		=> typeof(FilterEditorControl).GetMethod(
			method, BindingFlags.NonPublic | BindingFlags.Instance)!
			.Invoke(editor, null);
}
