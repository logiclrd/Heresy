using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Heresy.Core.Filters;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class NativePatternEffectDialogKeyboardTests
{
	[AvaloniaTest]
	public void ControlEnterAndApplyButtonReturnTheSameEditedEffect()
	{
		using Modal keyboard = new(new SetSpeedPatternEffect(6));
		TextBox input = keyboard.Input("ticksPerRow");
		input.Text = "9";
		Assert.That(input.Focus(), Is.True);

		KeyEventArgs pressed = Press(input, Key.Enter, KeyModifiers.Control);
		Assert.That(pressed.Handled, Is.True);
		Assert.That(keyboard.Result.IsCompletedSuccessfully, Is.True);

		using Modal clicked = new(new SetSpeedPatternEffect(6));
		clicked.Input("ticksPerRow").Text = "9";
		clicked.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(clicked.Result.IsCompletedSuccessfully, Is.True);

		PatternEffect effect = keyboard.Result.Result!.Effect;
		Assert.That(effect, Is.EqualTo(clicked.Result.Result!.Effect));
		Assert.That(effect, Is.EqualTo(new SetSpeedPatternEffect(9)));

		// The dialog returns a value; only the caller's stack transaction
		// changes authoring state, and it does so once.
		DocumentWorkspace work = new();
		DataPatternDefinition pattern = PatternDocumentEditor.CreateDataPattern(
			work, "Edit", rowCount: 1, channelCount: 1);
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Effects.Add(new SetSpeedPatternEffect(6));
		uint before = work.Document.AudioRevision;
		Assert.That(work.Document.AudioRevision, Is.EqualTo(before));
		Assert.That(PatternEffectStackEditor.ReplaceSelected(work, pattern,
			new PatternEffectCursor(0, 0, PatternCellField.EffectCommand),
			effect), Is.True);
		Assert.That(cell.Effects.Single(), Is.EqualTo(effect));
		Assert.That(work.Document.AudioRevision, Is.EqualTo(before + 1));
	}

	[AvaloniaTest]
	public void InvalidDraftStaysOpenWithDiagnosticUntilCorrected()
	{
		using Modal modal = new(new SetPlaybackFrequencyPatternEffect(440));
		TextBox input = modal.Input("frequency");
		input.Text = "not-a-number";
		KeyEventArgs invalid = Press(input, Key.Enter, KeyModifiers.Control);
		Assert.That(invalid.Handled, Is.True);
		Assert.That(modal.Result.IsCompleted, Is.False);
		Assert.That(modal.Dialog.IsVisible, Is.True);
		Assert.That(modal.Message.Text, Does.Contain("valid number"));
		Assert.That(input.Text, Is.EqualTo("not-a-number"));

		input.Text = "880";
		KeyEventArgs valid = Press(input, Key.Enter, KeyModifiers.Control);
		Assert.That(valid.Handled, Is.True);
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetPlaybackFrequencyPatternEffect(880)));
	}

	[AvaloniaTest]
	public void ControlEnterInCreationModeUsesInsertButtonSemantics()
	{
		using Modal keyboard = new();
		NativePatternEffectChoice speed =
			((IEnumerable<NativePatternEffectChoice>)keyboard.TypeSelector.ItemsSource!)
			.Single(choice => choice.Kind == NativePatternEffectKind.Speed);
		keyboard.TypeSelector.SelectedItem = speed;
		keyboard.Input("ticksPerRow").Text = "8";
		Assert.That(keyboard.Button("Insert").IsDefault, Is.True);
		KeyEventArgs pressed = Press(keyboard.Input("ticksPerRow"),
			Key.Enter, KeyModifiers.Control);
		Assert.That(pressed.Handled, Is.True);
		Assert.That(keyboard.Result.IsCompletedSuccessfully, Is.True);

		using Modal clicked = new();
		clicked.TypeSelector.SelectedItem =
			((IEnumerable<NativePatternEffectChoice>)clicked.TypeSelector.ItemsSource!)
			.Single(choice => choice.Kind == NativePatternEffectKind.Speed);
		clicked.Input("ticksPerRow").Text = "8";
		clicked.Button("Insert").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(clicked.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(keyboard.Result.Result!.Effect,
			Is.EqualTo(clicked.Result.Result!.Effect));
		Assert.That(keyboard.Result.Result.Effect,
			Is.EqualTo(new SetSpeedPatternEffect(8)));
	}

	[AvaloniaTest]
	public void ParametricFieldsFitDialogInBothCreationAndEditingModes()
	{
		using (Modal creation = new())
		{
			creation.TypeSelector.SelectedItem =
				((IEnumerable<NativePatternEffectChoice>)creation.TypeSelector.ItemsSource!)
				.Single(choice => choice.Kind == NativePatternEffectKind.Parametric);
			AssertParametricLayout(creation);
			// Switching types must rebuild the compact form, not leave stale
			// column spans or dimensions from the expression editor.
			creation.TypeSelector.SelectedItem =
				((IEnumerable<NativePatternEffectChoice>)creation.TypeSelector.ItemsSource!)
				.Single(choice => choice.Kind == NativePatternEffectKind.Speed);
			Assert.That(Grid.GetColumnSpan(creation.Input("ticksPerRow")), Is.EqualTo(1));
			Assert.That(creation.Dialog.Width, Is.EqualTo(520));
			creation.TypeSelector.SelectedItem =
				((IEnumerable<NativePatternEffectChoice>)creation.TypeSelector.ItemsSource!)
				.Single(choice => choice.Kind == NativePatternEffectKind.Parametric);
			AssertParametricLayout(creation);
		}
		using Modal editing = new(new ParametricPatternEffect(
			ParametricEffectParameter.NoteVolume, TimeSpan.FromSeconds(3),
			"-0.04 * elapsedSeconds"));
		AssertParametricLayout(editing);
	}

	private static void AssertParametricLayout(Modal modal)
	{
		// Changing the creation type replaces every field and queues a
		// layout pass. Measuring/arranging the same root at the same size
		// can reuse its cached layout before that invalidation propagates.
		// Let the attached window's layout manager complete the work.
		Grid root = (Grid)modal.Dialog.Content!;
		Grid form = modal.Form;
		Dispatcher.UIThread.RunJobs();
		form.InvalidateMeasure();
		form.InvalidateArrange();
		root.InvalidateMeasure();
		root.InvalidateArrange();
		modal.Dialog.UpdateLayout();
		Size client = modal.Dialog.ClientSize;
		TextBox expression = modal.Input("expression");
		// The fallback must be the attached dialog's themed font, not
		// the default of a detached TextBox on a headless machine.
		var expectedFont = ScriptEditorFonts.SelectedFamily
			?? modal.Input("duration").FontFamily;
		Assert.That(expression.FontFamily, Is.EqualTo(expectedFont));
		TextBlock guidance = form.Children.OfType<TextBlock>()
			.Single(label => label.Text!.StartsWith("C# delta expression",
				StringComparison.Ordinal));
		Assert.Multiple(() =>
		{
			Assert.That(form.Bounds.Width, Is.LessThanOrEqualTo(client.Width - 36 + 1));
			Assert.That(Grid.GetColumnSpan(guidance), Is.EqualTo(2));
			Assert.That(Grid.GetColumnSpan(expression), Is.EqualTo(2));
			Assert.That(Grid.GetRow(expression), Is.EqualTo(Grid.GetRow(guidance) + 1));
			Assert.That(expression.Bounds.Width, Is.GreaterThan(form.Bounds.Width * .9));
			foreach (string key in new[] { "parameter", "duration", "expression", "commit" })
			{
				Control input = modal.FieldInput(key);
				Assert.That(input.Bounds.Width, Is.GreaterThanOrEqualTo(100), key);
				Assert.That(input.Bounds.X, Is.GreaterThanOrEqualTo(-1), key);
				Assert.That(input.Bounds.Right, Is.LessThanOrEqualTo(form.Bounds.Width + 1), key);
				Assert.That(input.Bounds.Height, Is.GreaterThan(0), key);
			}
		});
	}

	[AvaloniaTest]
	public void ControlEnterFromMultilineFilterEditorValidatesWithoutInsertingNewline()
	{
		SongDocument song = new();
		ObjectId id = song.AllocateObjectId();
		song.Add(new FilterDefinition(id, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		using Modal modal = new(
			new SetNoteFilterAssignmentsPatternEffect(
				"stage2.CutoffHz = 2500", id), song);
		TextBox assignments = modal.Input("assignments");
		Assert.That(assignments.AcceptsReturn, Is.True);
		string authored = "stage2.CutoffHz = 1800";
		assignments.Text = authored;
		Assert.That(assignments.Focus(), Is.True);

		KeyEventArgs pressed = Press(assignments, Key.Enter,
			KeyModifiers.Control);
		Assert.That(pressed.Handled, Is.True);
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(assignments.Text, Is.EqualTo(authored));
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetNoteFilterAssignmentsPatternEffect(authored, id)));
	}

	[AvaloniaTest]
	public void FilterInvalidDraftWarnsFirstAndOnlyUnchangedSecondApplyCommits()
	{
		SongDocument song = new();
		ObjectId id = song.AllocateObjectId();
		song.Add(new FilterDefinition(id, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		using Modal modal = new(new SetNoteFilterAssignmentsPatternEffect(
			"stage2.CutoffHz = 1200", id), song);
		TextBox assignments = modal.Input("assignments");
		assignments.Text = "stage2.CutoffHz = 1500\nstage2.Invalid = 12";
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.Multiple(() =>
		{
			Assert.That(modal.Result.IsCompleted, Is.False);
			Assert.That(modal.Message.Text, Does.Contain("warning").IgnoreCase);
			Assert.That(modal.Message.Text, Does.Contain("again"));
		});
		// Editing after the warning is a new draft requiring another warning.
		assignments.Text = "stage2.CutoffHz = 1700\nstage2.Invalid = 12";
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompleted, Is.False);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetNoteFilterAssignmentsPatternEffect(
				"stage2.CutoffHz = 1700\nstage2.Invalid = 12", id)));
	}

	[AvaloniaTest]
	public void EditingThenRestoringOriginalInvalidFilterTextRequiresFreshWarning()
	{
		SongDocument song = new();
		ObjectId id = song.AllocateObjectId();
		song.Add(new FilterDefinition(id, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		using Modal modal = new(new SetNoteFilterAssignmentsPatternEffect(
			"stage2.CutoffHz = 1200", id), song);
		TextBox input = modal.Input("assignments");
		const string exact = "# Keep this comment  \nstage2.CutoffHz = 1800 \nstage2.Unknown = 3\n";
		input.Text = exact;
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.Multiple(() =>
		{
			Assert.That(modal.Result.IsCompleted, Is.False);
			Assert.That(modal.Message.Text, Does.Contain("Assignment warning:"));
			Assert.That(modal.Message.Text, Does.Contain("Unknown"));
			Assert.That(input.Text, Is.EqualTo(exact));
		});
		// Restoring byte-for-byte identical values is still an *edit*.
		// Comparing only the final draft tuple would incorrectly accept it.
		input.Text = exact + " ";
		input.Text = exact;
		Assert.That(modal.Message.Text, Is.Empty,
			"the old confirmation prompt must not survive an editing gesture");
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.Multiple(() =>
		{
			Assert.That(modal.Result.IsCompleted, Is.False);
			Assert.That(modal.Message.Text, Does.Contain("Assignment warning:"));
			Assert.That(modal.Message.Text, Does.Contain("again"));
		});
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetNoteFilterAssignmentsPatternEffect(exact, id)),
			"explicit acknowledgement must preserve exact user text, "
			+ "including comments, trailing whitespace and unknown lines");
	}

	[AvaloniaTest]
	public void ChangingThenRestoringFilterSelectionRevokesChannelTextAcknowledgement()
	{
		SongDocument song = new();
		ObjectId originalId = song.AllocateObjectId();
		ObjectId otherId = song.AllocateObjectId();
		song.Add(new FilterDefinition(originalId, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		song.Add(new FilterDefinition(otherId, "Second Filter", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		const string invalid = "stage2.CutoffHz = 1600\nstage2.Missing = 1";
		using Modal modal = new(new SetChannelFilterAssignmentsPatternEffect(
			invalid, originalId), song);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompleted, Is.False);
		TextBox selection = modal.Input("filterId");
		selection.Text = otherId.ToString();
		selection.Text = originalId.ToString();
		Assert.That(modal.Message.Text, Is.Empty);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompleted, Is.False,
			"a prior warning is not acknowledgement for an edited-and-restored selection");
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetChannelFilterAssignmentsPatternEffect(invalid, originalId)));
	}

	[AvaloniaTest]
	public void InsertingInvalidFilterAssignmentsViaControlEnterRequiresTwoActions()
	{
		SongDocument song = new();
		ObjectId id = song.AllocateObjectId();
		song.Add(new FilterDefinition(id, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		using Modal modal = new(song: song);
		NativePatternEffectChoice choice =
			((IEnumerable<NativePatternEffectChoice>)modal.TypeSelector.ItemsSource!)
			.Single(x => x.Kind == NativePatternEffectKind.ChannelFilterAssignments);
		modal.TypeSelector.SelectedItem = choice;
		modal.Input("filterId").Text = id.ToString();
		TextBox source = modal.Input("assignments");
		const string authored = "stage2.CutoffHz = 2200\nstage2.Unsupported = 2";
		source.Text = authored;
		Assert.That(source.Focus(), Is.True);
		KeyEventArgs warning = Press(source, Key.Enter, KeyModifiers.Control);
		Assert.Multiple(() =>
		{
			Assert.That(warning.Handled, Is.True);
			Assert.That(modal.Result.IsCompleted, Is.False);
			Assert.That(modal.Message.Text, Does.Contain("warning").IgnoreCase);
			Assert.That(source.Text, Is.EqualTo(authored),
				"Ctrl+Enter should not insert newlines into multiline assignment text");
		});
		KeyEventArgs accepted = Press(source, Key.Enter, KeyModifiers.Control);
		Assert.That(accepted.Handled, Is.True);
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetChannelFilterAssignmentsPatternEffect(authored, id)));
	}

	[AvaloniaTest]
	public void ValidFilterAssignmentAppliesImmediatelyAndCancelAfterWarningDoesNotCommit()
	{
		SongDocument song = new();
		ObjectId id = song.AllocateObjectId();
		song.Add(new FilterDefinition(id, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
		]));
		const string valid = "stage2.CutoffHz = 2100";
		using (Modal modal = new(new SetNoteFilterAssignmentsPatternEffect(
			"stage2.CutoffHz = 1200", id), song))
		{
			modal.Input("assignments").Text = valid;
			modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
			Assert.That(modal.Result.Result!.Effect,
				Is.EqualTo(new SetNoteFilterAssignmentsPatternEffect(valid, id)));
		}
		using (Modal modal = new(new SetChannelFilterAssignmentsPatternEffect(
			valid, id), song))
		{
			modal.Input("assignments").Text = "stage2.Unknown = 9";
			modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(modal.Result.IsCompleted, Is.False);
			modal.Button("Cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
			Assert.That(modal.Result.Result, Is.Null);
		}
	}

	[AvaloniaTest]
	public void AssistantEditsAndRestoredStageSelectionRevokeAnEarlierWarning()
	{
		SongDocument song = new();
		ObjectId id = song.AllocateObjectId();
		song.Add(new FilterDefinition(id, "EQ", [
			new FilterStageDefinition(2, "stage2", FilterKind.BiquadLowPass),
			new FilterStageDefinition(3, "stage3", FilterKind.BiquadLowPass),
		]));
		const string invalid = "stage2.CutoffHz = 1800\nstage2.Unknown = 4";
		using Modal modal = new(new SetChannelFilterAssignmentsPatternEffect(
			invalid, id), song);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Message.Text, Does.Contain("Assignment warning:"));
		// The assistant's independent draft controls count as editing,
		// even before its Update button changes the effect's raw text.
		TextBox annotation = modal.Assistant.Children.OfType<TextBox>().Single();
		string originalAnnotation = annotation.Text ?? "";
		annotation.Text = "temporary explanation";
		annotation.Text = originalAnnotation;
		Assert.That(modal.Message.Text, Is.Empty);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompleted, Is.False,
			"editing then restoring assistant fields still requires a fresh warning");
		StackPanel selector = modal.Assistant.Children.OfType<StackPanel>().First();
		ComboBox stage = selector.Children.OfType<ComboBox>().Last();
		stage.SelectedIndex = 1;
		stage.SelectedIndex = 0;
		Assert.That(modal.Message.Text, Is.Empty);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompleted, Is.False,
			"changing and restoring a stage must also revoke acknowledgement");
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result!.Effect,
			Is.EqualTo(new SetChannelFilterAssignmentsPatternEffect(invalid, id)));
	}

	[AvaloniaTest]
	public void InvalidFilterSelectionCannotBeBypassedByRepeatedApply()
	{
		SongDocument song = new();
		using Modal modal = new(new SetChannelFilterAssignmentsPatternEffect(
			"stage2.CutoffHz = 1500", (ObjectId)999U), song);
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		modal.Button("Apply").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompleted, Is.False);
		Assert.That(modal.Message.Text, Does.Contain("existing shared Filter"));
	}

	[AvaloniaTest]
	public void OtherModifiersHandledKeysAndCancellationDoNotApplyShortcut()
	{
		using Modal modal = new(new SetSpeedPatternEffect(6));
		TextBox input = modal.Input("ticksPerRow");
		input.Text = "10";
		// Test this dialog's explicit shortcut filter in isolation:
		// Avalonia's existing IsDefault button may independently process
		// other Enter combinations in the complete routed keyboard pipeline.
		foreach (KeyModifiers modifiers in new[] {
			KeyModifiers.None, KeyModifiers.Shift, KeyModifiers.Alt,
			KeyModifiers.Control | KeyModifiers.Shift,
			KeyModifiers.Control | KeyModifiers.Alt,
		})
		{
			KeyEventArgs other = new()
			{
				RoutedEvent = InputElement.KeyDownEvent,
				Key = Key.Enter,
				KeyModifiers = modifiers,
			};
			InvokeShortcutHandler(modal.Dialog, other);
			Assert.That(other.Handled, Is.False);
			Assert.That(modal.Result.IsCompleted, Is.False);
		}
		KeyEventArgs prior = new()
		{
			RoutedEvent = InputElement.KeyDownEvent,
			Key = Key.Enter,
			KeyModifiers = KeyModifiers.Control,
			Handled = true,
		};
		InvokeShortcutHandler(modal.Dialog, prior);
		Assert.That(prior.Handled, Is.True);
		Assert.That(modal.Result.IsCompleted, Is.False);
		Assert.That(modal.Button("Cancel").IsCancel, Is.True);

		// The ordinary Cancel path still closes without a created/edited effect.
		modal.Button("Cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(modal.Result.IsCompletedSuccessfully, Is.True);
		Assert.That(modal.Result.Result, Is.Null);
	}

	private static void InvokeShortcutHandler(
		NativePatternEffectEditorDialog dialog, KeyEventArgs e) =>
		typeof(NativePatternEffectEditorDialog)
			.GetMethod("OnDialogKeyDown",
				BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(dialog, [dialog, e]);

	private static KeyEventArgs Press(Control target, Key key,
		KeyModifiers modifiers = KeyModifiers.None, bool alreadyHandled = false)
	{
		KeyEventArgs e = new()
		{
			RoutedEvent = InputElement.KeyDownEvent,
			Key = key,
			KeyModifiers = modifiers,
			Handled = alreadyHandled,
		};
		target.RaiseEvent(e);
		return e;
	}

	private sealed class Modal : IDisposable
	{
		private readonly Window _owner;
		public NativePatternEffectEditorDialog Dialog { get; }
		public Task<NativePatternEffectEditResult?> Result { get; }

		public Modal(PatternEffect? effect = null, SongDocument? song = null)
		{
			_owner = new Window { Width = 800, Height = 600 };
			_owner.Show();
			Dialog = effect is null
				? new NativePatternEffectEditorDialog(song)
				: new NativePatternEffectEditorDialog(effect, song);
			Result = Dialog.ShowDialog<NativePatternEffectEditResult?>(_owner);
		}

		public Control FieldInput(string key) =>
			Field<Dictionary<string, Control>>("_inputs")[key];

		public TextBox Input(string key) => (TextBox)FieldInput(key);
		public Grid Form => Field<Grid>("_form");

		public TextBlock Message => Field<TextBlock>("_message");
		public StackPanel Assistant => Field<StackPanel>("_assistant");
		public ComboBox TypeSelector => Field<ComboBox>("_typeSelector");

		public Button Button(string label) =>
			((Grid)Dialog.Content!).Children.OfType<StackPanel>()
				.Last().Children.OfType<Button>()
				.Single(button => Equals(button.Content, label));

		private T Field<T>(string name) =>
			(T)typeof(NativePatternEffectEditorDialog)
				.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
				.GetValue(Dialog)!;

		public void Dispose()
		{
			if (Dialog.IsVisible)
				Dialog.Close();
			_owner.Close();
		}
	}
}
