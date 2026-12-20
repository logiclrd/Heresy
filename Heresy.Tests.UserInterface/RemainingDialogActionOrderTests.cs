using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Configuration;
using Heresy.UserInterface;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

using Order = Heresy.UserInterface.Dialogs.DialogActionOrder;
using Choice = Heresy.UserInterface.Documents.UnsavedChangesChoice;
using static Heresy.Tests.UserInterface.ManagedDialogActionOrderTests;

namespace Heresy.Tests.UserInterface;

[TestFixture]
internal sealed class RemainingDialogActionOrderTests
{
	private static bool CancelBeforeAccept(Order policy) => policy is Order.MacOS or Order.Gnome;
	private static string[] Binary(Order policy, string accept, string cancel = "Ca_ncel")
		=> CancelBeforeAccept(policy) ? [cancel, accept] : [accept, cancel];
	private static string[] Triple(Order policy, string accept, string other, string cancel)
		=> policy switch
		{
			Order.MacOS => [other, cancel, accept],
			Order.Gnome => [cancel, other, accept],
			_ => [accept, other, cancel],
		};

	private static string[] WithReset(Order policy, string accept, string cancel = "Ca_ncel")
		=> policy == Order.Gnome
			? [cancel, "_Reset to defaults", accept]
			: ["_Reset to defaults", .. Binary(policy, accept, cancel)];

	private static StackPanel Footer(Window dialog) => dialog.Content switch
	{
		Grid grid => (StackPanel)grid.Children.Last(),
		DockPanel dock => (StackPanel)dock.Children[1],
		_ => throw new InvalidOperationException("Unexpected dialog layout."),
	};

	private static string Mnemonic(string caption)
	{
		int index = caption.IndexOf('_');
		Assert.That(index, Is.InRange(0, caption.Length - 2), caption);
		return caption[index + 1].ToString().ToUpperInvariant();
	}

	private static void PressMnemonic(Window dialog, string caption)
	{
		string symbol = Mnemonic(caption);
		Press(dialog, Enum.Parse<Key>(symbol), Enum.Parse<PhysicalKey>(symbol),
			RawInputModifiers.Alt, symbol.ToLowerInvariant());
	}

	private static Button Find(Button[] buttons, string caption)
		=> buttons.Single(b => Equals(b.Content, caption));

	private static Button[] CheckFooter(Window dialog, string[] expected, string? enter, string? escape,
		bool tab = true, bool verifyBottom = true)
	{
		StackPanel footer = Footer(dialog);
		Button[] buttons = footer.Children.Cast<Button>().ToArray();
		Assert.That(buttons.Select(b => b.Content), Is.EqualTo(expected), dialog.Title);
		string[] mnemonics = expected.Select(Mnemonic).ToArray();
		Assert.That(mnemonics.Distinct().Count(), Is.EqualTo(buttons.Length), dialog.Title);
		Assert.That(footer.Spacing, Is.EqualTo(8));
		Assert.That(footer.Orientation, Is.EqualTo(Orientation.Horizontal));
		Assert.That(footer.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Right));
		foreach (Button b in buttons)
		{
			Assert.That(b.IsDefault, Is.EqualTo(Equals(b.Content, enter)), b.Content?.ToString());
			Assert.That(b.IsCancel, Is.EqualTo(Equals(b.Content, escape)), b.Content?.ToString());
		}
		AssertVisualOrder(buttons);
		if (dialog.Content is Grid grid)
		{
			Assert.That(Grid.GetRow(footer), Is.EqualTo(grid.RowDefinitions.Count - 1));
			Assert.That(footer.Bounds.Right, Is.EqualTo(grid.Bounds.Width).Within(1));
			if (verifyBottom)
				Assert.That(footer.Bounds.Bottom, Is.EqualTo(grid.Bounds.Height).Within(1), dialog.Title);
		}
		else
		{
			Assert.That(DockPanel.GetDock(footer), Is.EqualTo(Dock.Bottom));
			Assert.That(footer.Margin, Is.EqualTo(new Thickness(10)));
		}
		if (tab)
			AssertTabOrder(dialog, buttons.Where(b => b.IsEnabled).ToArray());
		return buttons;
	}

	private static async Task Exercise<T>(Func<Window> create,
		Action<Window, Task<T>> action, Action<T> check, Action<Window>? onOpened = null)
	{
		Window owner = new() { Width = 800, Height = 600 };
		owner.Show();
		Window dialog = create();
		try
		{
			Task<T> result = dialog.ShowDialog<T>(owner);
			onOpened?.Invoke(dialog);
			Dispatcher.UIThread.RunJobs();
			Assert.That(dialog.Owner, Is.SameAs(owner));
			action(dialog, result);
			Dispatcher.UIThread.RunJobs();
			Assert.That(result.IsCompletedSuccessfully, Is.True, dialog.Title);
			check(await result);
		}
		finally
		{
			if (dialog.IsVisible) dialog.Close();
			owner.Close();
		}
	}

	private static async Task VerifyChoices<T>(Func<Window> create, string[] expected,
		(string Caption, T Result)[] choices, string enter, string escape, T closeResult)
	{
		foreach (var choice in choices)
			await Exercise<T>(create, (d, _) =>
			{
				Assert.That(d.FocusManager!.GetFocusedElement(),
					Is.SameAs(Find(Footer(d).Children.Cast<Button>().ToArray(), enter)));
				Button[] buttons = CheckFooter(d, expected, enter, escape);
				Click(d, Find(buttons, choice.Caption));
			}, result => Assert.That(result, Is.EqualTo(choice.Result)));
		foreach (var key in new[] { (Key.Enter, PhysicalKey.Enter, enter), (Key.Escape, PhysicalKey.Escape, escape) })
			await Exercise<T>(create, (d, _) => Press(d, key.Item1, key.Item2),
				result => Assert.That(result, Is.EqualTo(choices.Single(c => c.Caption == key.Item3).Result)));
		await Exercise<T>(create, (d, _) => d.Close(), result => Assert.That(result, Is.EqualTo(closeResult)));
		foreach (var choice in choices)
		{
			string symbol = Mnemonic(choice.Caption);
			await Exercise<T>(create, (d, _) => Press(d, Enum.Parse<Key>(symbol),
				Enum.Parse<PhysicalKey>(symbol), RawInputModifiers.Alt, symbol.ToLowerInvariant()),
				result => Assert.That(result, Is.EqualTo(choice.Result)));
		}
	}

	[AvaloniaTest]
	public async Task UnsavedPromptsRetainThreeDistinctOutcomesAcrossAllPolicies()
	{
		foreach (Order policy in Policies)
		{
			await VerifyChoices<Choice?>(() => new UnsavedChangesDialog("song", policy),
				Triple(policy, "_Yes", "N_o", "Ca_ncel"),
				[("_Yes", Choice.Save), ("N_o", Choice.Discard), ("Ca_ncel", Choice.Cancel)],
				"_Yes", "Ca_ncel", null);
			foreach (bool release in new[] { false, true })
				await VerifyChoices<Choice?>(() => new UnsavedScriptSourceDialog("script", release, policy),
					Triple(policy, "S_ave", "_Discard", "Ca_ncel"),
					[("S_ave", Choice.Save), ("_Discard", Choice.Discard), ("Ca_ncel", Choice.Cancel)],
					"S_ave", "Ca_ncel", null);
			await VerifyChoices<Choice?>(() => new UnsavedToneChangesDialog(1, policy),
				Triple(policy, "_Update Tone", "_Discard Changes", "Ca_ncel"),
				[("_Update Tone", Choice.Save), ("_Discard Changes", Choice.Discard), ("Ca_ncel", Choice.Cancel)],
				"_Update Tone", "Ca_ncel", null);
		}
	}

	[AvaloniaTest]
	public async Task AlternateClosingChoicesHaveStableOrderIndependentOfDefault()
	{
		foreach (Order policy in Policies)
		{
			foreach (JsonAssetPathMode preference in new[] { JsonAssetPathMode.Relative, JsonAssetPathMode.Absolute })
				await VerifyChoices<JsonAssetPathMode?>(() => new JsonPathModeDialog(preference, policy),
					Triple(policy, "_Relative paths", "_Absolute paths", "Ca_ncel"),
					[("_Relative paths", JsonAssetPathMode.Relative), ("_Absolute paths", JsonAssetPathMode.Absolute), ("Ca_ncel", null)],
					preference == JsonAssetPathMode.Relative ? "_Relative paths" : "_Absolute paths", "Ca_ncel", null);
			await VerifyChoices<SampleImportMode?>(() => new SampleImportModeDialog(policy),
				Triple(policy, "Add As _Copy", "Add As _Link", "Ca_ncel"),
				[("Add As _Copy", SampleImportMode.Copy), ("Add As _Link", SampleImportMode.Link), ("Ca_ncel", null)],
				"Add As _Copy", "Ca_ncel", null);
		}
	}

	[AvaloniaTest]
	public async Task RecoveryHasSafeInitialFocusButNoGlobalDefault()
	{
		foreach (Order policy in Policies)
		{
			var request = new SampleAssetRecoveryRequest(new ObjectId(1), "Sample",
				Path.GetFullPath("missing.wav"), null, "File not found");
			Func<Window> create = () => new SampleAssetRecoveryDialog(request, policy);
			// Both lookup paths are equally-ranked alternatives: preserve
			// their declaration order and let the policy place Cancel.
			string[] expected = policy == Order.Gnome
				? ["Ca_ncel", "Choose _File...", "_Search Folder..."]
				: ["Choose _File...", "_Search Folder...", "Ca_ncel"];
			(string Caption, SampleAssetRecoveryChoice Choice)[] choices =
			[
				("Choose _File...", SampleAssetRecoveryChoice.ChooseFile),
				("_Search Folder...", SampleAssetRecoveryChoice.SearchFolder),
				("Ca_ncel", SampleAssetRecoveryChoice.Cancel),
			];
			foreach (var (caption, choice) in choices)
			{
				await Exercise<SampleAssetRecoveryChoice>(create, (d, _) =>
				{
					Assert.That(d.FocusManager!.GetFocusedElement(),
						Is.SameAs(Find(Footer(d).Children.Cast<Button>().ToArray(), "Ca_ncel")));
					Button[] buttons = CheckFooter(d, expected, null, "Ca_ncel");
					Click(d, Find(buttons, caption));
				}, result => Assert.That(result, Is.EqualTo(choice)));
				await Exercise<SampleAssetRecoveryChoice>(create, (d, result) =>
				{
					d.FocusManager!.Focus(null);
					Assert.That(d.FocusManager.GetFocusedElement(), Is.Null);
					Press(d, Key.Enter, PhysicalKey.Enter);
					Assert.That(result.IsCompleted, Is.False);
					Button button = Find(Footer(d).Children.Cast<Button>().ToArray(), caption);
					Assert.That(button.Focus(), Is.True);
					Press(d, Key.Enter, PhysicalKey.Enter);
				}, result => Assert.That(result, Is.EqualTo(choice)));
				await Exercise<SampleAssetRecoveryChoice>(create, (d, _) =>
					PressMnemonic(d, caption), result => Assert.That(result, Is.EqualTo(choice)));
			}
			await Exercise<SampleAssetRecoveryChoice>(create, (d, _) =>
				Press(d, Key.Enter, PhysicalKey.Enter),
				result => Assert.That(result, Is.EqualTo(SampleAssetRecoveryChoice.Cancel)));
			await Exercise<SampleAssetRecoveryChoice>(create, (d, _) =>
			{
				Assert.That(Find(Footer(d).Children.Cast<Button>().ToArray(), "Choose _File...").Focus(), Is.True);
				Press(d, Key.Escape, PhysicalKey.Escape);
			}, result => Assert.That(result, Is.EqualTo(SampleAssetRecoveryChoice.Cancel)));
			await Exercise<SampleAssetRecoveryChoice>(create, (d, _) => d.Close(),
				result => Assert.That(result, Is.EqualTo(SampleAssetRecoveryChoice.Cancel)));
		}
	}

	[AvaloniaTest]
	public async Task TextPromptPreservesInitialSelectionAndValidation()
	{
		foreach (Order policy in Policies)
		{
			await Exercise<string?>(() => new TextPromptDialog("Rename", "Name", "Initial", policy),
				(d, result) =>
				{
					var prompt = (TextPromptDialog)d;
					Assert.That(d.FocusManager!.GetFocusedElement(), Is.SameAs(prompt._textBox));
					Button[] buttons = CheckFooter(d, Binary(policy, "O_K"), "O_K", "Ca_ncel");
					prompt._textBox.Text = "  ";
					Click(d, Find(buttons, "O_K"));
					Assert.That(result.IsCompleted, Is.False);
					prompt._textBox.Text = "  Name  ";
					prompt._textBox.Focus();
					Press(d, Key.Enter, PhysicalKey.Enter);
				}, result => Assert.That(result, Is.EqualTo("Name")), onOpened: d =>
				{
					// Baseline D1 also selects on Opened; headless dispatcher
					// activation subsequently clears selection on both versions.
					Assert.That(((TextPromptDialog)d)._textBox.SelectedText, Is.EqualTo("Initial"));
				});
			await Exercise<string?>(() => new TextPromptDialog("Rename", "Name", "Initial", policy),
				(d, _) => Press(d, Key.Escape, PhysicalKey.Escape), result => Assert.That(result, Is.Null));
		}
	}

	[AvaloniaTest]
	public async Task PatternEditorsAndAudioSettingsKeepTheirClosingActions()
	{
		foreach (Order policy in Policies)
		{
			await Exercise<PatternNoteEditResult?>(() => new PatternNoteEditorDialog(new SongDocument(), 0, 0,
				new StartPatternNote(mixdown: true), policy), (d, _) =>
				PressMnemonic(d, (string)Find(CheckFooter(d, Binary(policy, "_Apply"), "_Apply", "Ca_ncel"), "_Apply").Content!),
				result => Assert.That(((StartPatternNote)result!.Note!).Mixdown, Is.True));
			await Exercise<PatternNoteEditResult?>(() => new PatternNoteEditorDialog(new SongDocument(), 0, 0,
				null, policy), (d, _) => Press(d, Key.Escape, PhysicalKey.Escape),
				result => Assert.That(result, Is.Null));
			foreach (bool create in new[] { false, true })
			{
				string caption = create ? "_Insert" : "_Apply";
				Func<Window> dialog = () => create
					? new NativePatternEffectEditorDialog(new SongDocument(), policy)
					: new NativePatternEffectEditorDialog(new SetSpeedPatternEffect(6), new SongDocument(), policy);
				await Exercise<NativePatternEffectEditResult?>(dialog, (d, _) =>
					PressMnemonic(d, (string)Find(CheckFooter(d, Binary(policy, caption), caption, "Ca_ncel"), caption).Content!),
					result => Assert.That(result, Is.Not.Null));
				await Exercise<NativePatternEffectEditResult?>(dialog, (d, _) => Press(d, Key.Escape, PhysicalKey.Escape),
					result => Assert.That(result, Is.Null));
			}
			await Exercise<RenderConfiguration?>(() => new AudioOutputSettingsDialog(AudioOutputSettings.Preset(44100, 2), policy),
				(d, _) => PressMnemonic(d, (string)Find(CheckFooter(d, Binary(policy, "_Apply"), "_Apply", "Ca_ncel"), "_Apply").Content!),
				result =>
				{
					Assert.That(result!.SampleRate, Is.EqualTo(44100));
					Assert.That(result.OutputChannelCount, Is.EqualTo(2));
				});
			await Exercise<RenderConfiguration?>(() => new AudioOutputSettingsDialog(AudioOutputSettings.Preset(44100, 2), policy),
				(d, _) => Press(d, Key.Escape, PhysicalKey.Escape), result => Assert.That(result, Is.Null));
		}
	}

	[AvaloniaTest]
	public async Task AudioOutputHeadersShareColumnsAndSpeakerActionsHaveDistinctAccessKeys()
	{
		foreach (Order policy in Policies)
		{
			await Exercise<RenderConfiguration?>(() => new AudioOutputSettingsDialog(
				AudioOutputSettings.Preset(48000, 8), policy), (d, _) =>
			{
				var main = (Grid)((Grid)d.Content!).Children[0];
				var scroll = (ScrollViewer)main.Children[2];
				var speakers = (Grid)scroll.Content!;
				Assert.That(speakers.ColumnDefinitions.Count, Is.EqualTo(8));
				Assert.That(speakers.RowDefinitions.Count, Is.EqualTo(9));
				for (int col = 0; col < 8; col++)
				{
					Control header = speakers.Children.Single(c => Grid.GetRow(c) == 0 && Grid.GetColumn(c) == col);
					Assert.That(header, Is.InstanceOf<TextBlock>());
					foreach (Control cell in speakers.Children.Where(c => Grid.GetRow(c) > 0 && Grid.GetColumn(c) == col))
						Assert.That(cell.Bounds.Left, Is.EqualTo(header.Bounds.Left).Within(1));
				}
				Button[] edits = speakers.Children.OfType<Button>().ToArray();
				Assert.That(edits.Select(b => Mnemonic((string)b.Content!)), Is.EqualTo(
					Enumerable.Range(1, 8).Select(n => n.ToString())));
				// Make a single speaker's chain available. Numeric access key
				// must open that speaker's editor, not an ambiguous sibling.
				ComboBox filter = speakers.Children.OfType<ComboBox>().Last();
				filter.SelectedIndex = (int)OutputFilterType.Chain;
				Press(d, Key.D8, PhysicalKey.Digit8, RawInputModifiers.Alt, "8");
				Dispatcher.UIThread.RunJobs();
				var chain = d.OwnedWindows.OfType<SpeakerFilterChainDialog>().Single();
				Assert.That(chain.Title, Does.StartWith("Speaker 8"));
				Press(chain, Key.Escape, PhysicalKey.Escape);
				Press(d, Key.N, PhysicalKey.N, RawInputModifiers.Alt, "n");
			}, result => Assert.That(result, Is.Null));
		}
	}

	[AvaloniaTest]
	public async Task FilterFootersPreserveValidationAndClosingSemantics()
	{
		foreach (Order policy in Policies)
		{
			int verifications = 0, acceptances = 0;
			var definition = FilterDocumentEditor.CreateFilter(new DocumentWorkspace(), "Filter");
			Func<Window> instrument = () => new InstrumentFilterDialog("Filter", new FilterInstance(definition),
				() => verifications++, _ => acceptances++, policy);
			await Exercise<object?>(instrument, (d, _) =>
				Click(d, Find(CheckFooter(d, Binary(policy, "O_K"), "O_K", null), "O_K")), _ => { });
			Assert.That(verifications, Is.EqualTo(1));
			await Exercise<object?>(instrument, (d, _) =>
				PressMnemonic(d, (string)Find(CheckFooter(d, Binary(policy, "O_K"), "O_K", null), "Ca_ncel").Content!), _ => { });
			await Exercise<object?>(instrument, (d, _) => Press(d, Key.Escape, PhysicalKey.Escape), _ => { });
			Assert.That(verifications, Is.EqualTo(1), "Cancel and custom Escape bypass verification");
			await Exercise<object?>(instrument, (d, _) => d.Close(), _ => { });
			Assert.That(verifications, Is.EqualTo(2), "Titlebar close retains acceptance route");
			Assert.That(acceptances, Is.Zero, "Unchanged filter is not republished");

			await Exercise<FilterInstance?>(() => new SpeakerFilterChainDialog(null, 48000, 0, policy),
				(d, result) =>
				{
					Button[] buttons = CheckFooter(d, Binary(policy, "_Apply chain"), null, "Ca_ncel");
					var editor = (TextBox)((Grid)d.Content!).Children[1];
					editor.Focus();
					editor.CaretIndex = editor.Text!.Length;
					Press(d, Key.Enter, PhysicalKey.Enter);
					Assert.That(result.IsCompleted, Is.False);
					Assert.That(editor.Text, Does.EndWith("\n"));
					editor.Text = "invalid kind";
					Click(d, Find(buttons, "_Apply chain"));
					Assert.That(result.IsCompleted, Is.False);
					editor.Text = SpeakerFilterChainText.Default;
					editor.Focus();
					PressMnemonic(d, "_Apply chain");
				}, result => Assert.That(result, Is.Not.Null));
			await Exercise<FilterInstance?>(() => new SpeakerFilterChainDialog(null, 48000, 0, policy),
				(d, _) =>
				{
					CheckFooter(d, Binary(policy, "_Apply chain"), null, "Ca_ncel");
					((TextBox)((Grid)d.Content!).Children[1]).Focus();
					Press(d, Key.Escape, PhysicalKey.Escape);
				},
				result => Assert.That(result, Is.Null));
		}
	}

	[AvaloniaTest]
	[TestCase(false)]
	[TestCase(true)]
	public async Task ToneFilterDialogDefaultYieldsToLocalApplyAndValidatesBeforeAccepting(bool stageListFocus)
	{
		foreach (Order policy in Policies)
		{
			var definition = FilterDocumentEditor.CreateFilter(new DocumentWorkspace(), "Filter");
			var original = new FilterInstance(definition);
			FilterInstance? accepted = null;
			int acceptances = 0, verifications = 0;
			await Exercise<object?>(() => new InstrumentFilterDialog("Filter", original,
				() => verifications++, next => { accepted = next; acceptances++; }, policy), (d, result) =>
			{
				var editor = ((InstrumentFilterDialog)d)._editor;
				d.FocusManager!.Focus(null);
				Button ok = Find(CheckFooter(d, Binary(policy, "O_K"), "O_K", null, tab: false), "O_K");
				Assert.That(editor._apply.IsDefault, Is.False);
				editor.OverrideTogglesForTesting["CutoffHz"].IsChecked = true;
				var input = (TextBox)editor.EditorsForTesting["CutoffHz"];
				Assert.That(input.Focus(), Is.True);
				input.Text = "2400";
				Assert.That(editor._apply.IsDefault, Is.True);
				Assert.That(ok.IsDefault, Is.False);
				Press(d, Key.Enter, PhysicalKey.Enter);
				Assert.That(result.IsCompleted, Is.False, "Local Apply is not dialog acceptance");
				Assert.That(acceptances, Is.Zero);
				Assert.That(editor.HasPendingHistoryDraft, Is.False);

				void FocusOutsideFields()
				{
					if (stageListFocus)
					{
						d.UpdateLayout();
						var item = (ListBoxItem)editor._stages.SelectedItem!;
						Assert.That(item.Focus(), Is.True);
						Assert.That(d.FocusManager.GetFocusedElement(), Is.SameAs(item));
						Assert.That(editor._stages.IsKeyboardFocusWithin, Is.True);
					}
					else
					{
						d.FocusManager.Focus(null);
						Assert.That(d.FocusManager.GetFocusedElement(), Is.Null);
					}
				}

				// A dirty invalid draft must not escape through the global OK.
				input = (TextBox)editor.EditorsForTesting["CutoffHz"];
				input.Text = "invalid";
				FocusOutsideFields();
				Assert.That(ok.IsDefault, Is.True);
				Assert.That(editor._apply.IsDefault, Is.False);
				int beforeInvalid = verifications;
				Press(d, Key.Enter, PhysicalKey.Enter);
				Assert.That(result.IsCompleted, Is.False);
				Assert.That(acceptances, Is.Zero);
				Assert.That(verifications, Is.EqualTo(beforeInvalid + 1),
					"Invalid draft must reach the dialog's acceptance check, not merely swallow Enter");

				input.Text = "3600";
				if (stageListFocus)
				{
					// Reproduce the owner's sequence: apply the corrected
					// field, then move to a stage row and press Enter.
					Assert.That(input.Focus(), Is.True);
					Press(d, Key.Enter, PhysicalKey.Enter);
					Assert.That(result.IsCompleted, Is.False);
					Assert.That(editor.HasPendingHistoryDraft, Is.False);
				}
				FocusOutsideFields();
				Assert.That(ok.IsDefault, Is.True);
				Press(d, Key.Enter, PhysicalKey.Enter);
			}, _ => { });
			Assert.That(acceptances, Is.EqualTo(1));
			Assert.That(accepted!.GetStageParameters(1).GetParameter("CutoffHz").NumericValue, Is.EqualTo(3600));
			Assert.That(original.HasSameHistoryOverrides(new FilterInstance(definition)), Is.True);
		}
	}

	private static SampleDefinition Sample(SongDocument song)
	{
		var sample = SampleDefinition.CreateImported(song.AllocateObjectId(), "Tone", "tone.wav",
			SampleAudioCodec.EncodeFloatWave(new SamplePcmData(8000, 1, [0.1f, -0.5f, 0.25f])));
		song.Add(sample);
		return sample;
	}

	[AvaloniaTest]
	[TestCase(false)]
	[TestCase(true)]
	public async Task SampleConversionKeepsDisabledAndReadyOkInTheSameSemanticSlot(bool mnemonic)
	{
		foreach (Order policy in Policies)
		{
			var sample = Sample(new SongDocument());
			var source = SampleHistoryPayload.Capture(sample);
			Window owner = new() { Width = 800, Height = 600 };
			owner.Show();
			var dialog = new SampleConversionDialog(sample, source, null, null, null, policy);
			try
			{
				var result = dialog.ShowDialog<SampleConversionCandidate?>(owner);
				Dispatcher.UIThread.RunJobs();
				Button[] buttons = CheckFooter(dialog, Binary(policy, "O_K"), "O_K", "Ca_ncel", tab: false);
				Assert.That(dialog._ok, Is.SameAs(Find(buttons, "O_K")));
				Assert.That(dialog._ok.IsEnabled, Is.False);
				PressMnemonic(dialog, "O_K");
				Assert.That(result.IsCompleted, Is.False);
				Press(dialog, Key.Enter, PhysicalKey.Enter);
				Assert.That(result.IsCompleted, Is.False);
				var item = dialog._options.Items.OfType<ListBoxItem>()
					.Single(i => i.DataContext is SampleConversionOption o && o.Encoding == SampleConversionEncoding.WavePcm16);
				dialog._options.ScrollIntoView(item);
				Dispatcher.UIThread.RunJobs();
				Assert.That(item.Focus(), Is.True);
				dialog._options.SelectedItem = item;
				var timeout = DateTime.UtcNow.AddSeconds(10);
				while (!dialog._ok.IsEnabled && DateTime.UtcNow < timeout)
					await Task.Delay(10);
				Assert.That(dialog._ok.IsEnabled, Is.True);
				Assert.That(CheckFooter(dialog, Binary(policy, "O_K"), "O_K", "Ca_ncel"), Is.EqualTo(buttons));
				var ready = dialog.CurrentCandidate;
				Assert.That(item.Focus(), Is.True);
				Assert.That(dialog._options.IsKeyboardFocusWithin, Is.True);
				if (mnemonic) PressMnemonic(dialog, "O_K");
				else Press(dialog, Key.Enter, PhysicalKey.Enter);
				Assert.That(result.IsCompletedSuccessfully, Is.True);
				using var candidate = await result;
				Assert.That(candidate, Is.SameAs(ready));
			}
			finally
			{
				if (dialog.IsVisible) dialog.Close();
				owner.Close();
			}
		}
	}

	private static void VerifySelectionGroup(Window dialog)
	{
		Grid grid = (Grid)dialog.Content!;
		var group = (StackPanel)grid.Children[1];
		Assert.That(group.Children.Cast<Button>().Select(b => b.Content), Is.EqualTo(new[] { "Select _all", "Select n_one" }));
		var choices = ((StackPanel)((ScrollViewer)grid.Children[2]).Content!).Children.Cast<CheckBox>().ToArray();
		Press(dialog, Key.O, PhysicalKey.O, RawInputModifiers.Alt, "o");
		Assert.That(choices.All(c => c.IsChecked == false), Is.True);
		Press(dialog, Key.A, PhysicalKey.A, RawInputModifiers.Alt, "a");
		Assert.That(choices.All(c => c.IsChecked == true), Is.True);
	}

	[AvaloniaTest]
	public async Task SelectionAndPlanFootersRetainSeparateContentActionsAndTransactions()
	{
		foreach (Order policy in Policies)
		{
			SongDocument song = new();
			SampleDefinition sample = Sample(song);
			var samples = new SongSampleImportSource(Path.GetFullPath("source.hm"), song, [sample]);
			await Exercise<ObjectId[]?>(() => new SampleImportSelectionDialog(samples, policy), (d, _) =>
			{
				Button[] buttons = CheckFooter(d, Binary(policy, "_Import selected"), "_Import selected", "Ca_ncel");
				VerifySelectionGroup(d);
				PressMnemonic(d, "_Import selected");
			}, result => Assert.That(result, Is.EqualTo(new[] { sample.Id })));
			await Exercise<ObjectId[]?>(() => new SampleImportSelectionDialog(samples, policy),
				(d, _) => Press(d, Key.Escape, PhysicalKey.Escape), result => Assert.That(result, Is.Null));

			var synth = new FmSynthDefinition(song.AllocateObjectId(), "Synth", new FmSynthGraph([new FmConstantNode(0, 1)], 0));
			song.Add(synth);
			var synths = new SongFmSynthImportSource(Path.GetFullPath("source.hm"), song, [synth]);
			SongDocument destination = new();
			await Exercise<FmSynthImportSelectionResult?>(() => new FmSynthImportSelectionDialog(synths, destination, null, policy),
				(d, _) =>
				{
					Button[] buttons = CheckFooter(d, Binary(policy, "_Import selected"), "_Import selected", "Ca_ncel");
					VerifySelectionGroup(d);
					Click(d, Find(buttons, "Ca_ncel"));
				}, result => Assert.That(result, Is.Null));
			foreach (bool commit in new[] { false, true })
			{
				string import = commit ? "_Import" : "_Import (not available yet)";
				string cancel = commit ? "Ca_ncel" : "C_lose preview";
				string[] expected = WithReset(policy, import, cancel);
				await Exercise<FmImportCommitResult?>(() => new FmSynthImportPlanPreviewDialog(synths, [synth.Id], destination, commit, null, policy),
					(d, result) =>
					{
						Button[] buttons = CheckFooter(d, expected, import, cancel);
						Assert.That(Find(buttons, import).IsEnabled, Is.EqualTo(commit));
						Assert.That(Find(buttons, import).MinWidth, Is.EqualTo(commit ? 90 : 178));
						if (!commit)
						{
							// Tab traversal leaves the first footer action focused; the
							// TreeDataGrid itself is not focusable. Check Enter on the
							// disabled default independently of any focused button.
							d.FocusManager!.Focus(null);
							Assert.That(d.FocusManager.GetFocusedElement(), Is.Null);
							Press(d, Key.Enter, PhysicalKey.Enter);
							Assert.That(result.IsCompleted, Is.False, policy.ToString());
							PressMnemonic(d, import);
							Assert.That(result.IsCompleted, Is.False, policy.ToString());
							Assert.That(destination.Objects, Is.Empty);
						}
						PressMnemonic(d, "_Reset to defaults");
						Assert.That(result.IsCompleted, Is.False);
						Assert.That(CheckFooter(d, expected, import, cancel), Is.EqualTo(buttons));
						PressMnemonic(d, cancel);
					}, result => Assert.That(result, Is.Null));
			}
			Assert.That(destination.Objects, Is.Empty);
		}
	}
	[AvaloniaTest]
	[TestCase(Key.Enter, PhysicalKey.Enter)]
	[TestCase(Key.Escape, PhysicalKey.Escape)]
	[TestCase(Key.Space, PhysicalKey.Space)]
	[TestCase(Key.R, PhysicalKey.R)]
	public async Task FmImportSelectedOpensOrderedPlanAndFailedCommitRetainsSingleReturnAction(
		Key dismissKey, PhysicalKey physicalKey)
	{
		foreach (Order policy in Policies)
		{
			SongDocument source = new(), destination = new();
			var synth = new FmSynthDefinition(source.AllocateObjectId(), "Root",
				new FmSynthGraph([new FmConstantNode(0, 1)], 0));
			source.Add(synth);
			var input = new SongFmSynthImportSource(Path.GetFullPath("source.hm"), source, [synth]);
			await Exercise<FmSynthImportSelectionResult?>(() => new FmSynthImportSelectionDialog(input, destination, null, policy),
				(d, result) =>
				{
					Button[] selectorButtons = CheckFooter(d, Binary(policy, "_Import selected"), "_Import selected", "Ca_ncel");
					PressMnemonic(d, "_Import selected");
					Dispatcher.UIThread.RunJobs();
					var plan = d.OwnedWindows.OfType<FmSynthImportPlanPreviewDialog>().Single();
					string[] expected = WithReset(policy, "_Import");
					Button[] buttons = CheckFooter(plan, expected, "_Import", "Ca_ncel");
					Assert.That(Find(selectorButtons, "_Import selected").IsEnabled, Is.False);
					Assert.That(result.IsCompleted, Is.False);
					var original = synth.Graph;
					// Stage B detects an unmarked source change, before any
					// mutation to the destination. The single-action child
					// must return to the very same plan and button instances.
					synth.Graph = new FmSynthGraph([new FmConstantNode(0, 2)], 0);
					Click(plan, Find(buttons, "_Import"));
					Dispatcher.UIThread.RunJobs();
					Window failed = plan.OwnedWindows.Single();
					Button back = Footer(failed).Children.OfType<Button>().Single();
					Assert.That(back.Content, Is.EqualTo("_Return to plan"));
					Assert.That(back.IsDefault && back.IsCancel, Is.True);
					Assert.That(failed.FocusManager!.GetFocusedElement(), Is.SameAs(back));
					Assert.That(destination.Objects, Is.Empty);
					if (dismissKey == Key.R)
						PressMnemonic(failed, "_Return to plan");
					else
						Press(failed, dismissKey, physicalKey);
					Dispatcher.UIThread.RunJobs();
					Assert.That(failed.IsVisible, Is.False);
					Assert.That(plan.OwnedWindows, Is.Empty);
					Assert.That(plan.IsVisible, Is.True);
					Assert.That(result.IsCompleted, Is.False);
					Assert.That(destination.Objects, Is.Empty);
					Assert.That(CheckFooter(plan, expected, "_Import", "Ca_ncel"), Is.EqualTo(buttons));
					synth.Graph = original;
					PressMnemonic(plan, "_Import");
					Dispatcher.UIThread.RunJobs();
				}, result =>
				{
					Assert.That(result!.Commit.IsCommitted, Is.True);
					Assert.That(result.Commit.SelectedRootIds, Has.Count.EqualTo(1));
					Assert.That(destination.Objects, Has.Count.EqualTo(1));
				});
		}
	}

	[AvaloniaTest]
	public void ResizableCustomFootersRetainBottomPlacementAtMinimumSize()
	{
		foreach (Order policy in Policies)
		{
			SongDocument song = new();
			SampleDefinition sample = Sample(song);
			var synth = new FmSynthDefinition(song.AllocateObjectId(), "Synth", new FmSynthGraph([new FmConstantNode(0, 1)], 0));
			song.Add(synth);
			var input = new SongFmSynthImportSource(Path.GetFullPath("source.hm"), song, [synth]);
			foreach (var (dialog, expected, enter, escape) in new (Window, string[], string?, string?)[]
			{
				(new SampleImportSelectionDialog(new SongSampleImportSource("source.hm", song, [sample]), policy),
					Binary(policy, "_Import selected"), "_Import selected", "Ca_ncel"),
				(new FmSynthImportSelectionDialog(input, new SongDocument(), null, policy),
					Binary(policy, "_Import selected"), "_Import selected", "Ca_ncel"),
				(new FmSynthImportPlanPreviewDialog(input, [synth.Id], new SongDocument(), true, null, policy),
					WithReset(policy, "_Import"), "_Import", "Ca_ncel"),
				(new SpeakerFilterChainDialog(null, 48000, 0, policy), Binary(policy, "_Apply chain"), null, "Ca_ncel"),
				(new AudioOutputSettingsDialog(AudioOutputSettings.Preset(48000, 2), policy),
					Binary(policy, "_Apply"), "_Apply", "Ca_ncel"),
				(new SampleConversionDialog(sample, SampleHistoryPayload.Capture(sample), null, null, null, policy),
					Binary(policy, "O_K"), "O_K", "Ca_ncel"),
			})
			{
				dialog.Show();
				try
				{
					Dispatcher.UIThread.RunJobs();
					Button[] buttons = CheckFooter(dialog, expected, enter, escape, tab: false);
					dialog.WindowState = WindowState.Normal;
					dialog.Width = dialog.MinWidth;
					dialog.Height = dialog.MinHeight;
					dialog.UpdateLayout();
					Dispatcher.UIThread.RunJobs();
					Assert.That(CheckFooter(dialog, expected, enter, escape, tab: false), Is.EqualTo(buttons));
					var footer = Footer(dialog);
					Assert.That(footer.Bounds.Width, Is.LessThanOrEqualTo(((Grid)dialog.Content!).Bounds.Width));
					Assert.That(footer.Bounds.Top, Is.GreaterThanOrEqualTo(0));
				}
				finally { dialog.Close(); }
			}
		}
	}

	[AvaloniaTest]
	public async Task SingleActionWindowsKeepTheirOwnClosureAndCancelContracts()
	{
		var workspace = new DocumentWorkspace();
		var sample = Sample(workspace.Document);
		await Exercise<object?>(() => new SampleEditorDialog(workspace, sample), (d, _) =>
		{
			Grid body = (Grid)((DockPanel)d.Content!).Children[1];
			var actions = (StackPanel)body.Children[1];
			Button close = actions.Children.OfType<Button>().Single();
			Assert.That(close.Content, Is.EqualTo("C_lose"));
			Assert.That(close.IsCancel, Is.True);
			Assert.That(close.IsDefault, Is.False);
			Click(d, close);
		}, _ => { });

		Window owner = new() { Width = 800, Height = 600 };
		owner.Show();
		try
		{
			// No actual export or storage operation: progress Cancel is
			// a token signal, and the retention path is an inert link.
			using var token = new CancellationTokenSource();
			var progress = new ExportProgressDialog("example.wav", token);
			progress.Show(owner);
			try
			{
				Dispatcher.UIThread.RunJobs();
				Button cancel = Footer(progress).Children.OfType<Button>().Single();
				Assert.That(cancel.Content, Is.EqualTo("Ca_ncel"));
				Assert.That(cancel.IsCancel, Is.True);
				Click(progress, cancel);
				Assert.That(token.IsCancellationRequested, Is.True);
				Assert.That(cancel.IsEnabled, Is.False);
				Assert.That(progress.IsVisible, Is.True, "only the owning render workflow closes progress");
			}
			finally { progress.Close(); }

			var notice = new SampleRetentionNoticeDialog(owner,
				new SampleReplacementResult(true, Path.GetFullPath("retained.wav"), Linked: true));
			try
			{
				var result = notice.ShowDialog<object?>(owner);
				Dispatcher.UIThread.RunJobs();
				var grid = (Grid)notice.Content!;
				var ok = (Button)grid.Children[1];
				Assert.That(ok.Content, Is.EqualTo("O_K"));
				Assert.That(ok.IsDefault && ok.IsCancel, Is.True);
				var content = (StackPanel)((ScrollViewer)grid.Children[0]).Content!;
				Assert.That(content.Children.OfType<Button>().Count(), Is.EqualTo(1), "the reveal link remains in content");
				Press(notice, Key.Escape, PhysicalKey.Escape);
				Assert.That(result.IsCompletedSuccessfully, Is.True);
				await result;
			}
			finally { if (notice.IsVisible) notice.Close(); }
		}
		finally { owner.Close(); }
	}

}
