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
	private static bool CancelFirst(Order policy) => policy is Order.MacOS or Order.Gnome;
	private static string[] Binary(Order policy, string accept, string cancel = "Cancel")
		=> CancelFirst(policy) ? [cancel, accept] : [accept, cancel];
	private static string[] Triple(Order policy, string accept, string other, string cancel)
		=> CancelFirst(policy) ? [other, cancel, accept] : [accept, other, cancel];

	private static StackPanel Footer(Window dialog) => dialog.Content switch
	{
		Grid grid => (StackPanel)grid.Children.Last(),
		DockPanel dock => (StackPanel)dock.Children[1],
		_ => throw new InvalidOperationException("Unexpected dialog layout."),
	};

	private static Button Find(Button[] buttons, string caption)
		=> buttons.Single(b => Equals(b.Content, caption));

	private static Button[] CheckFooter(Window dialog, string[] expected, string? enter, string? escape,
		bool tab = true, bool verifyBottom = true)
	{
		StackPanel footer = Footer(dialog);
		Button[] buttons = footer.Children.Cast<Button>().ToArray();
		Assert.That(buttons.Select(b => b.Content), Is.EqualTo(expected), dialog.Title);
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
		(string Caption, T Result)[] choices, string enter, string escape, T closeResult,
		(Key Key, PhysicalKey Physical, string Symbol, T Result)[]? mnemonics = null)
	{
		foreach (var choice in choices)
			await Exercise<T>(create, (d, _) =>
			{
				Button[] buttons = CheckFooter(d, expected, enter, escape);
				Click(d, Find(buttons, choice.Caption));
			}, result => Assert.That(result, Is.EqualTo(choice.Result)));
		foreach (var key in new[] { (Key.Enter, PhysicalKey.Enter, enter), (Key.Escape, PhysicalKey.Escape, escape) })
			await Exercise<T>(create, (d, _) => Press(d, key.Item1, key.Item2),
				result => Assert.That(result, Is.EqualTo(choices.Single(c => c.Caption == key.Item3).Result)));
		await Exercise<T>(create, (d, _) => d.Close(), result => Assert.That(result, Is.EqualTo(closeResult)));
		foreach (var mnemonic in mnemonics ?? [])
			await Exercise<T>(create, (d, _) => Press(d, mnemonic.Key, mnemonic.Physical,
				RawInputModifiers.Alt, mnemonic.Symbol), result => Assert.That(result, Is.EqualTo(mnemonic.Result)));
	}

	[AvaloniaTest]
	public async Task UnsavedPromptsRetainThreeDistinctOutcomesAcrossAllPolicies()
	{
		foreach (Order policy in Policies)
		{
			await VerifyChoices<Choice?>(() => new UnsavedChangesDialog("song", policy),
				Triple(policy, "_Yes", "_No", "_Cancel"),
				[("_Yes", Choice.Save), ("_No", Choice.Discard), ("_Cancel", Choice.Cancel)],
				"_Yes", "_Cancel", null,
				[(Key.Y, PhysicalKey.Y, "y", Choice.Save), (Key.N, PhysicalKey.N, "n", Choice.Discard),
					(Key.C, PhysicalKey.C, "c", Choice.Cancel)]);
			foreach (bool release in new[] { false, true })
				await VerifyChoices<Choice?>(() => new UnsavedScriptSourceDialog("script", release, policy),
					Triple(policy, "_Save", "_Discard", "_Cancel"),
					[("_Save", Choice.Save), ("_Discard", Choice.Discard), ("_Cancel", Choice.Cancel)],
					"_Save", "_Cancel", null,
					[(Key.S, PhysicalKey.S, "s", Choice.Save), (Key.D, PhysicalKey.D, "d", Choice.Discard),
						(Key.C, PhysicalKey.C, "c", Choice.Cancel)]);
			await VerifyChoices<Choice?>(() => new UnsavedToneChangesDialog(1, policy),
				Triple(policy, "_Update Tone", "_Discard Changes", "_Cancel"),
				[("_Update Tone", Choice.Save), ("_Discard Changes", Choice.Discard), ("_Cancel", Choice.Cancel)],
				"_Update Tone", "_Cancel", null,
				[(Key.U, PhysicalKey.U, "u", Choice.Save), (Key.D, PhysicalKey.D, "d", Choice.Discard),
					(Key.C, PhysicalKey.C, "c", Choice.Cancel)]);
		}
	}

	[AvaloniaTest]
	public async Task AlternateClosingChoicesHaveStableOrderIndependentOfDefault()
	{
		foreach (Order policy in Policies)
		{
			foreach (JsonAssetPathMode preference in new[] { JsonAssetPathMode.Relative, JsonAssetPathMode.Absolute })
				await VerifyChoices<JsonAssetPathMode?>(() => new JsonPathModeDialog(preference, policy),
					Triple(policy, "_Relative paths", "_Absolute paths", "_Cancel"),
					[("_Relative paths", JsonAssetPathMode.Relative), ("_Absolute paths", JsonAssetPathMode.Absolute), ("_Cancel", null)],
					preference == JsonAssetPathMode.Relative ? "_Relative paths" : "_Absolute paths", "_Cancel", null,
					[(Key.R, PhysicalKey.R, "r", JsonAssetPathMode.Relative), (Key.A, PhysicalKey.A, "a", JsonAssetPathMode.Absolute),
						(Key.C, PhysicalKey.C, "c", null)]);
			await VerifyChoices<SampleImportMode?>(() => new SampleImportModeDialog(policy),
				Triple(policy, "Add As _Copy", "Add As _Link", "_Cancel"),
				[("Add As _Copy", SampleImportMode.Copy), ("Add As _Link", SampleImportMode.Link), ("_Cancel", null)],
				"Add As _Copy", "_Cancel", null,
				[(Key.L, PhysicalKey.L, "l", SampleImportMode.Link)]);
			var request = new SampleAssetRecoveryRequest(new ObjectId(1), "Sample",
				Path.GetFullPath("missing.wav"), null, "File not found");
			await VerifyChoices<SampleAssetRecoveryChoice>(() => new SampleAssetRecoveryDialog(request, policy),
				Triple(policy, "Choose _File...", "Search _Folder...", "_Cancel"),
				[("Choose _File...", SampleAssetRecoveryChoice.ChooseFile), ("Search _Folder...", SampleAssetRecoveryChoice.SearchFolder), ("_Cancel", SampleAssetRecoveryChoice.Cancel)],
				"Choose _File...", "_Cancel", SampleAssetRecoveryChoice.Cancel,
				[(Key.C, PhysicalKey.C, "c", SampleAssetRecoveryChoice.Cancel)]);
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
					Button[] buttons = CheckFooter(d, Binary(policy, "OK"), "OK", "Cancel");
					prompt._textBox.Text = "  ";
					Click(d, Find(buttons, "OK"));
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
				Click(d, Find(CheckFooter(d, Binary(policy, "Apply"), "Apply", "Cancel"), "Apply")),
				result => Assert.That(((StartPatternNote)result!.Note!).Mixdown, Is.True));
			await Exercise<PatternNoteEditResult?>(() => new PatternNoteEditorDialog(new SongDocument(), 0, 0,
				null, policy), (d, _) => Press(d, Key.Escape, PhysicalKey.Escape),
				result => Assert.That(result, Is.Null));
			foreach (bool create in new[] { false, true })
			{
				string caption = create ? "Insert" : "Apply";
				Func<Window> dialog = () => create
					? new NativePatternEffectEditorDialog(new SongDocument(), policy)
					: new NativePatternEffectEditorDialog(new SetSpeedPatternEffect(6), new SongDocument(), policy);
				await Exercise<NativePatternEffectEditResult?>(dialog, (d, _) =>
					Click(d, Find(CheckFooter(d, Binary(policy, caption), caption, "Cancel"), caption)),
					result => Assert.That(result, Is.Not.Null));
				await Exercise<NativePatternEffectEditResult?>(dialog, (d, _) => Press(d, Key.Escape, PhysicalKey.Escape),
					result => Assert.That(result, Is.Null));
			}
			await Exercise<RenderConfiguration?>(() => new AudioOutputSettingsDialog(AudioOutputSettings.Preset(44100, 2), policy),
				(d, _) => Click(d, Find(CheckFooter(d, Binary(policy, "Apply"), "Apply", "Cancel"), "Apply")),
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
	public async Task CustomFilterFootersDoNotIntroduceKeyboardDefaultsOrChangeClosingSemantics()
	{
		foreach (Order policy in Policies)
		{
			int verifications = 0, acceptances = 0;
			var definition = FilterDocumentEditor.CreateFilter(new DocumentWorkspace(), "Filter");
			Func<Window> instrument = () => new InstrumentFilterDialog("Filter", new FilterInstance(definition),
				() => verifications++, _ => acceptances++, policy);
			await Exercise<object?>(instrument, (d, _) =>
				Click(d, Find(CheckFooter(d, Binary(policy, "OK"), null, null), "OK")), _ => { });
			Assert.That(verifications, Is.EqualTo(1));
			await Exercise<object?>(instrument, (d, _) =>
				Click(d, Find(CheckFooter(d, Binary(policy, "OK"), null, null), "Cancel")), _ => { });
			await Exercise<object?>(instrument, (d, _) => Press(d, Key.Escape, PhysicalKey.Escape), _ => { });
			Assert.That(verifications, Is.EqualTo(1), "Cancel and custom Escape bypass verification");
			await Exercise<object?>(instrument, (d, _) => d.Close(), _ => { });
			Assert.That(verifications, Is.EqualTo(2), "Titlebar close retains acceptance route");
			Assert.That(acceptances, Is.Zero, "Unchanged filter is not republished");

			await Exercise<FilterInstance?>(() => new SpeakerFilterChainDialog(null, 48000, 0, policy),
				(d, result) =>
				{
					Button[] buttons = CheckFooter(d, Binary(policy, "Apply chain"), null, null);
					var editor = (TextBox)((Grid)d.Content!).Children[1];
					editor.Focus();
					editor.CaretIndex = editor.Text!.Length;
					Press(d, Key.Enter, PhysicalKey.Enter);
					Assert.That(result.IsCompleted, Is.False);
					Assert.That(editor.Text, Does.EndWith("\n"));
					editor.Text = "invalid kind";
					Click(d, Find(buttons, "Apply chain"));
					Assert.That(result.IsCompleted, Is.False);
					editor.Text = SpeakerFilterChainText.Default;
					Click(d, Find(buttons, "Apply chain"));
				}, result => Assert.That(result, Is.Not.Null));
			await Exercise<FilterInstance?>(() => new SpeakerFilterChainDialog(null, 48000, 0, policy),
				(d, _) => Click(d, Find(CheckFooter(d, Binary(policy, "Apply chain"), null, null), "Cancel")),
				result => Assert.That(result, Is.Null));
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
	public async Task SampleConversionKeepsDisabledAndReadyOkInTheSameSemanticSlot()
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
				Button[] buttons = CheckFooter(dialog, Binary(policy, "OK"), "OK", "Cancel", tab: false);
				Assert.That(dialog._ok, Is.SameAs(Find(buttons, "OK")));
				Assert.That(dialog._ok.IsEnabled, Is.False);
				Press(dialog, Key.Enter, PhysicalKey.Enter);
				Assert.That(result.IsCompleted, Is.False);
				await dialog.SelectAsync(SampleAudioCodec.ConversionOptions.Single(o => o.Encoding == SampleConversionEncoding.WavePcm16));
				Assert.That(dialog._ok.IsEnabled, Is.True);
				Assert.That(CheckFooter(dialog, Binary(policy, "OK"), "OK", "Cancel"), Is.EqualTo(buttons));
				var ready = dialog.CurrentCandidate;
				Click(dialog, dialog._ok);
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
		Assert.That(group.Children.Cast<Button>().Select(b => b.Content), Is.EqualTo(new[] { "Select all", "Select none" }));
		var choices = ((StackPanel)((ScrollViewer)grid.Children[2]).Content!).Children.Cast<CheckBox>().ToArray();
		Click(dialog, (Button)group.Children[1]);
		Assert.That(choices.All(c => c.IsChecked == false), Is.True);
		Click(dialog, (Button)group.Children[0]);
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
				Button[] buttons = CheckFooter(d, Binary(policy, "Import selected"), "Import selected", "Cancel");
				VerifySelectionGroup(d);
				Click(d, Find(buttons, "Import selected"));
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
					Button[] buttons = CheckFooter(d, Binary(policy, "Import selected"), "Import selected", "Cancel");
					VerifySelectionGroup(d);
					Click(d, Find(buttons, "Cancel"));
				}, result => Assert.That(result, Is.Null));
			foreach (bool commit in new[] { false, true })
			{
				string import = commit ? "Import" : "Import (not available yet)";
				string cancel = commit ? "Cancel" : "Close preview";
				string[] expected = ["Reset to defaults", .. Binary(policy, import, cancel)];
				await Exercise<FmImportCommitResult?>(() => new FmSynthImportPlanPreviewDialog(synths, [synth.Id], destination, commit, null, policy),
					(d, result) =>
					{
						Button[] buttons = CheckFooter(d, expected, import, cancel);
						Assert.That(Find(buttons, import).IsEnabled, Is.EqualTo(commit));
						if (!commit)
						{
							((FmSynthImportPlanPreviewDialog)d).GridControl.Focus();
							Press(d, Key.Enter, PhysicalKey.Enter);
							Assert.That(result.IsCompleted, Is.False);
							Assert.That(destination.Objects, Is.Empty);
						}
						Click(d, Find(buttons, "Reset to defaults"));
						Assert.That(result.IsCompleted, Is.False);
						Assert.That(CheckFooter(d, expected, import, cancel), Is.EqualTo(buttons));
						Click(d, Find(buttons, cancel));
					}, result => Assert.That(result, Is.Null));
			}
			Assert.That(destination.Objects, Is.Empty);
		}
	}
	[AvaloniaTest]
	public async Task FmImportSelectedOpensOrderedPlanAndFailedCommitRetainsSingleReturnAction()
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
					Button[] selectorButtons = CheckFooter(d, Binary(policy, "Import selected"), "Import selected", "Cancel");
					Click(d, Find(selectorButtons, "Import selected"));
					Dispatcher.UIThread.RunJobs();
					var plan = d.OwnedWindows.OfType<FmSynthImportPlanPreviewDialog>().Single();
					string[] expected = ["Reset to defaults", .. Binary(policy, "Import")];
					Button[] buttons = CheckFooter(plan, expected, "Import", "Cancel");
					Assert.That(Find(selectorButtons, "Import selected").IsEnabled, Is.False);
					Assert.That(result.IsCompleted, Is.False);
					var original = synth.Graph;
					// Stage B detects an unmarked source change, before any
					// mutation to the destination. The single-action child
					// must return to the very same plan and button instances.
					synth.Graph = new FmSynthGraph([new FmConstantNode(0, 2)], 0);
					Click(plan, Find(buttons, "Import"));
					Dispatcher.UIThread.RunJobs();
					Window failed = plan.OwnedWindows.Single();
					Button back = Footer(failed).Children.OfType<Button>().Single();
					Assert.That(back.Content, Is.EqualTo("Return to plan"));
					Assert.That(destination.Objects, Is.Empty);
					Click(failed, back);
					Dispatcher.UIThread.RunJobs();
					Assert.That(plan.IsVisible, Is.True);
					Assert.That(CheckFooter(plan, expected, "Import", "Cancel"), Is.EqualTo(buttons));
					synth.Graph = original;
					Click(plan, Find(buttons, "Import"));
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
		Rect? minimumSpeakerFooter = null;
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
					Binary(policy, "Import selected"), "Import selected", "Cancel"),
				(new FmSynthImportSelectionDialog(input, new SongDocument(), null, policy),
					Binary(policy, "Import selected"), "Import selected", "Cancel"),
				(new FmSynthImportPlanPreviewDialog(input, [synth.Id], new SongDocument(), true, null, policy),
					["Reset to defaults", .. Binary(policy, "Import")], "Import", "Cancel"),
				(new SpeakerFilterChainDialog(null, 48000, 0, policy), Binary(policy, "Apply chain"), null, null),
				(new AudioOutputSettingsDialog(AudioOutputSettings.Preset(48000, 2), policy),
					Binary(policy, "Apply"), "Apply", "Cancel"),
				(new SampleConversionDialog(sample, SampleHistoryPayload.Capture(sample), null, null, null, policy),
					Binary(policy, "OK"), "OK", "Cancel"),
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
					// At the speaker dialog's absolute minimum, long catalogue
					// help can overrun the available height. D1's original
					// footer and the migrated footer had identical bounds.
					// Compare the minimum geometry across policies; at a
					// usable height all footers must fit.
					bool speaker = dialog is SpeakerFilterChainDialog;
					Assert.That(CheckFooter(dialog, expected, enter, escape, tab: false,
						verifyBottom: !speaker), Is.EqualTo(buttons));
					var footer = Footer(dialog);
					if (speaker)
					{
						minimumSpeakerFooter ??= footer.Bounds;
						Assert.That(footer.Bounds, Is.EqualTo(minimumSpeakerFooter.Value));
						dialog.Height = dialog.MinHeight + 120;
						dialog.UpdateLayout();
						Dispatcher.UIThread.RunJobs();
						Assert.That(CheckFooter(dialog, expected, enter, escape, tab: false), Is.EqualTo(buttons));
					}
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
			Assert.That(close.Content, Is.EqualTo("Close"));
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
				Assert.That(cancel.Content, Is.EqualTo("Cancel"));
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
				Assert.That(ok.Content, Is.EqualTo("OK"));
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
