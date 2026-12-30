using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Realtime;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternMovingRecordingTests
{
	// Admission/transport here is deliberately deterministic. The actual
	// renderer and buffered queue contract have separate production tests.
	private sealed class Transport(ObjectId pattern) : IRecordingHeadTransport, ISongPlaybackTransport, IPlaybackPositionTransport
	{
		internal readonly List<string> Commands = [];
		internal readonly List<RecordingPerformedNote> Performed = [];
		internal readonly List<StartNoteCommand> Starts = [];
		internal RecordingHeadHandle Handle = new(1, 1, 8);
		internal RootRowVisit Visit(int row) => new(8, 9, row + 1, pattern,
			null, null, row, 8, null, true, TimeSpan.FromTicks(row * 100), null);
		internal int Presented, Acquired, Target;
		internal bool Forward, Active, PendingTarget, Ordinary;
		internal RootRowVisit? PresentedOverride;
		internal TaskCompletionSource? StopAcknowledgement;
		internal TaskCompletionSource<bool>? BackingAcknowledgement;

		public PlaybackPresentationState CurrentPlaybackPresentation { get; private set; }
		public PlaybackPatternPosition? CurrentPlaybackPosition => CurrentPlaybackPresentation.Position;
		public event EventHandler<PlaybackPositionChangedEventArgs>? PlaybackPositionChanged;
		public event EventHandler? PlaybackPresentationInvalidated;
		internal void PublishOrdinaryPosition(SongDocument document, PlaybackPatternPosition? position)
		{
			CurrentPlaybackPresentation = CurrentPlaybackPresentation with
			{
				Snapshot = new(1, document, document.AudioRevision),
				Position = position,
				TimelineId = 1,
				PositionVersion = CurrentPlaybackPresentation.PositionVersion + 1,
			};
			PlaybackPresentationInvalidated?.Invoke(this, EventArgs.Empty);
			PlaybackPositionChanged?.Invoke(this, new(position));
		}

		public Task<RecordingHeadHandle?> StartRecordingAsync(SongDocument document, ObjectId patternId, int row,
			ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
			RecordingTraversal traversal = RecordingTraversal.PatternRepeat, bool backingAudible = true)
		{
			Commands.Add($"start:{row}:{traversal}:{backingAudible}");
			pattern = patternId;
			Active = true;
			Ordinary = false;
			Presented = Acquired = row;
			return Task.FromResult<RecordingHeadHandle?>(Handle);
		}

		public bool IsSchedulingAutomaticRows => Active || Ordinary
			|| StopAcknowledgement is { Task.IsCompleted: false };

		public Task PlaySongAsync(SongDocument document)
		{
			Commands.Add("restart-song");
			Active = false;
			Ordinary = true;
			return Task.CompletedTask;
		}
		public Task<bool> TryContinueSongAsync(SongDocument document)
		{
			Commands.Add("continue-song");
			if (!Active && !Ordinary) return Task.FromResult(false);
			Active = false;
			Ordinary = true;
			return Task.FromResult(true);
		}
		public Task PlayPatternAsync(SongDocument document, ObjectId patternId, int startRow = 0, bool repeat = false)
		{
			Commands.Add($"play-pattern:{startRow}:{repeat}");
			Active = false;
			Ordinary = true;
			return Task.CompletedTask;
		}
		public Task PlaySequenceAsync(SongDocument document, ObjectId sequenceId, SequencePlaybackPosition? startPosition = null)
		{
			Commands.Add("play-sequence");
			Active = false;
			Ordinary = true;
			return Task.CompletedTask;
		}
		public Task PlayAdHocAsync(SongDocument document, NoteSchedule schedule) => Task.CompletedTask;
		public Task SendLiveEventAsync(SongDocument document, ChannelTarget target, IReadOnlyList<NoteCommand> commands)
			=> Task.CompletedTask;
		public async Task StopAsync()
		{
			Commands.Add("stop");
			if (StopAcknowledgement is { } pending) await pending.Task;
			Active = Ordinary = false;
		}
		public void Dispose() { }

		public Task<RecordingPause?> PauseRecordingAsync(RecordingHeadHandle handle)
		{
			Commands.Add("pause");
			Active = false;
			return Task.FromResult<RecordingPause?>(new(Handle.Generation, Visit(Acquired),
				TimeSpan.Zero, null));
		}

		public Task<bool> DisarmRecordingAsync(RecordingHeadHandle handle, RecordingTraversal traversal,
			ObjectId? arrangement = null, bool standaloneCurrentPattern = false, int? occurrence = null)
		{
			Commands.Add($"disarm:{traversal}");
			Active = false;
			Ordinary = true;
			return Task.FromResult(true);
		}

		public Task InvalidateRecordingAsync(RecordingHeadHandle handle)
		{
			Commands.Add("invalidate");
			Active = false;
			return Task.CompletedTask;
		}

		public Task<bool> SetRecordingBackingAudibleAsync(RecordingHeadHandle handle, bool audible)
		{
			Commands.Add($"audible:{audible}");
			return BackingAcknowledgement?.Task ?? Task.FromResult(true);
		}

		public Task<bool> SetRecordingTraversalAsync(RecordingHeadHandle handle, RecordingTraversal traversal)
		{
			Commands.Add($"traversal:{traversal}");
			return Task.FromResult(true);
		}

		public Task<bool> RequestRecordingJumpAsync(RecordingHeadHandle handle, ObjectId patternId, int row,
			int? sequenceEntryIndex = null)
		{
			Commands.Add($"jump:{row}");
			return Task.FromResult(true);
		}

		public Task<RecordingRevisionPublication> PublishRecordingRevisionAsync(RecordingHeadHandle handle,
			SongDocument document)
		{
			Commands.Add("publish");
			return Task.FromResult(RecordingRevisionPublication.Accepted);
		}

		public RecordingHeadSnapshot GetRecordingHeadSnapshot(RecordingHeadHandle handle)
			=> new(Active ? RecordingHeadAvailability.Active : RecordingHeadAvailability.Terminal,
				Visit(Acquired));
		public RecordingPresentationVisit LookupRecordingPosition(RecordingHeadHandle handle, long timestamp)
			=> GetLatestRecordingPosition(handle);
		public RecordingPresentationVisit GetLatestRecordingPosition(RecordingHeadHandle handle)
			=> new(RecordingHeadAvailability.Active, PresentedOverride ?? Visit(Presented));
		public RootRowVisit? GetNaturalRecordingPredecessor(RecordingHeadHandle handle, RootRowVisit destination)
			=> destination.Row > 0 ? Visit(destination.Row - 1) : null;
		public RecordingTarget LookupRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
			=> new(RecordingTargetAvailability.Editable, handle.Generation, Visit(Target), Forward, false);
		public RecordingTargetDecision AdmitRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
		{
			var captured = LookupRecordingTarget(handle, ingressTimestamp);
			return new(handle, ingressTimestamp,
				() => PendingTarget ? captured with { Availability = RecordingTargetAvailability.Pending, Visit = null } : captured,
				() => true);
		}
		public RecordingPerformedNote? StartPerformedRecordingNote(RecordingTargetDecision decision,
			int channel, StartNoteCommand start, bool selectSource = true, bool enableBend = false)
		{
			Commands.Add($"start-note:{Performed.Count}");
			Starts.Add(start);
			var press = new RecordingPerformedNote(decision, channel, start, selectSource,
				(p, action) => Commands.Add($"release:{Performed.IndexOf(p)}:{action}"),
				(p, _) => Commands.Add($"supplant:{Performed.IndexOf(p)}"),
				(p, visit) => Commands.Add($"move:{Performed.IndexOf(p)}:{visit.Row}"), enableBend,
				p => Commands.Add($"bend:{Performed.IndexOf(p)}:{p.ConsumePitchRatio()}"));
			press.SetStatus(RecordingPerformedNoteStatus.Started);
			Performed.Add(press);
			return press;
		}
		public bool PerformRecordingLifecycle(RecordingTargetDecision decision, int channel, NoteDisplacementAction action)
		{
			Commands.Add($"lifecycle:{channel}:{action}");
			return true;
		}

	}

	[AvaloniaTest]
	public async Task GraphicalRecordHeadTransfersFocusAndDoesNotConsumeGlobalPanic()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Record", 8, 2);
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			var head = editor.GetVisualDescendants().OfType<RecordHeadControls>().Single();
			Assert.That(head.ButtonState, Is.EqualTo(PatternInputMode.Pause));
			ToggleButton Button(string name) => head.GetVisualDescendants().OfType<ToggleButton>()
				.Single(b => AutomationProperties.GetName(b) == name);
			async Task Click(string name)
			{
				var button = Button(name);
				button.BringIntoView();
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				var point = button.TranslatePoint(new Point(button.Bounds.Width / 2,
					button.Bounds.Height / 2), window)!.Value;
				Assert.That(new Rect(window.ClientSize).Contains(point), Is.True);
				window.MouseMove(point);
				window.MouseDown(point, MouseButton.Left);
				window.MouseUp(point, MouseButton.Left);
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			}
			int panicCount = 0;
			window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
			{
				if (e.Key != Key.F8 || e.Handled) return;
				panicCount++;
				// The MainWindow routes this through MidiPreviewRouter's
				// transport invalidation before stopping the audio controller.
				editor.Invalidate();
				e.Handled = true;
			}, RoutingStrategies.Bubble);
			foreach (var (rest, mode, control) in new[]
			{
				(PatternInputMode.Pause, PatternInputMode.Record, "Record"),
				(PatternInputMode.Stop, PatternInputMode.PlayRecord, "Play + Record"),
			})
			{
				await Click(rest.ToString());
				Assert.That(head.ButtonState, Is.EqualTo(rest));
				Assert.That(Button(rest.ToString()).IsChecked, Is.True);
				await Click(control);
				Assert.That(head.ButtonState, Is.EqualTo(mode));
				Assert.That(editor.InputModeForTesting, Is.EqualTo(mode));
				Assert.That(Button("Record").IsChecked, Is.True);
				Assert.That(Button("Play + Record").IsChecked, Is.EqualTo(mode == PatternInputMode.PlayRecord));
				Assert.That(Button("Play").IsChecked, Is.EqualTo(mode == PatternInputMode.PlayRecord));
				Assert.That(editor.PatternGridForTesting!.IsKeyboardFocusWithin, Is.True);
				((InputElement)window.FocusManager!.GetFocusedElement()!).RaiseEvent(new KeyEventArgs
				{
					RoutedEvent = InputElement.KeyDownEvent, Key = Key.F8, PhysicalKey = PhysicalKey.F8,
				});
				Assert.That(editor.InputModeForTesting, Is.EqualTo(rest));
				Assert.That(head.ButtonState, Is.EqualTo(rest));
				Assert.That(transport.Active, Is.False);
			}
			Assert.That(panicCount, Is.EqualTo(2));
			Assert.That(transport.Commands.FindAll(c => c == "invalidate").Count, Is.EqualTo(2));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task IndependentPlayRecordBridgeControlsAndFollowPreference()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Record", 8, 2);
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			recordingTransport: transport, isSchedulingAutomaticRows: () => transport.Active || transport.Ordinary,
			startOrdinaryPlayback: () => { transport.Ordinary = true; return Task.CompletedTask; },
			stopOrdinaryPlayback: () => { transport.Ordinary = false; return Task.CompletedTask; });
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			var head = editor.GetVisualDescendants().OfType<RecordHeadControls>().Single();
			ToggleButton Button(string name) => head.GetVisualDescendants().OfType<ToggleButton>()
				.Single(b => AutomationProperties.GetName(b) == name);
			async Task Click(string name, PatternInputMode expected, bool record, bool play, bool bridge)
			{
				var button = Button(name);
				window.UpdateLayout();
				var point = button.TranslatePoint(new Point(button.Bounds.Width / 2,
					button.Bounds.Height / 2), window)!.Value;
				window.MouseMove(point);
				window.MouseDown(point, MouseButton.Left);
				window.MouseUp(point, MouseButton.Left);
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				Assert.That(head.ButtonState, Is.EqualTo(expected));
				Assert.That(Button("Record").IsChecked, Is.EqualTo(record));
				Assert.That(Button("Play").IsChecked, Is.EqualTo(play));
				Assert.That(Button("Play + Record").IsChecked, Is.EqualTo(bridge));
			}
			// No part of the four equally sized icon buttons is used for
			// the bridge. Owner-tuned symmetric spacer/Bridge rows
			// vertically center the identical full-size icon cells.
			var layout = (Grid)head.Content!;
			Assert.That(layout.RowDefinitions.Count, Is.EqualTo(3));
			Assert.That(layout.RowDefinitions[0].Height.Value, Is.EqualTo(.35));
			Assert.That(layout.RowDefinitions[1].Height.Value, Is.EqualTo(1));
			Assert.That(layout.RowDefinitions[2].Height.Value, Is.EqualTo(.35));
			var upper = new[] { "Stop", "Pause", "Record", "Play" }
				.Select(name => Button(name).GetVisualAncestors().OfType<Viewbox>().First()).ToArray();
			var bridgeRegion = Button("Play + Record").GetVisualAncestors().OfType<Border>()
				.First(b => b.ClipToBounds);
			Assert.That(bridgeRegion.Child, Is.SameAs(Button("Play + Record")));
			Assert.That(bridgeRegion.Margin, Is.EqualTo(new Thickness(0)));
			Assert.That(Grid.GetRow(bridgeRegion), Is.EqualTo(2));
			Assert.That(Grid.GetRowSpan(bridgeRegion), Is.EqualTo(1));
			foreach (var icon in upper)
			{
				Assert.That(icon.GetVisualParent(), Is.SameAs(layout));
				Assert.That(Grid.GetRow(icon), Is.EqualTo(1));
				Assert.That(Grid.GetRowSpan(icon), Is.EqualTo(1));
				Assert.That(icon.Bounds.Height, Is.EqualTo(upper[0].Bounds.Height).Within(1));
				Assert.That(icon.Bounds.Width, Is.EqualTo(upper[0].Bounds.Width).Within(1));
				Assert.That(icon.Bounds.Bottom, Is.LessThanOrEqualTo(bridgeRegion.Bounds.Top + .01));
			}
			editor._followCheckbox.IsChecked = false;
			await Click("Play", PatternInputMode.PlayOnly, false, true, false);
			Assert.That(editor._followCheckbox.IsEnabled, Is.True);
			await Click("Record", PatternInputMode.PlayRecord, true, true, true);
			Assert.That(editor._followCheckbox.IsChecked, Is.True);
			Assert.That(editor._followCheckbox.IsEnabled, Is.False);
			editor._followCheckbox.IsChecked = false;
			Assert.That(editor._followCheckbox.IsChecked, Is.True);
			await Click("Play", PatternInputMode.Record, true, false, false);
			Assert.That(transport.Commands, Does.Contain("audible:False"));
			await Click("Play", PatternInputMode.PlayRecord, true, true, true);
			Assert.That(transport.Commands, Does.Contain("audible:True"));
			await Click("Record", PatternInputMode.PlayOnly, false, true, false);
			Assert.That(transport.Commands, Does.Contain("disarm:SequenceOneShot"));
			Assert.That(editor._followCheckbox.IsEnabled, Is.True);
			Assert.That(editor._followCheckbox.IsChecked, Is.False);
			await Click("Play + Record", PatternInputMode.PlayRecord, true, true, true);
			await Click("Play + Record", PatternInputMode.Pause, false, false, false);
			await Click("Record", PatternInputMode.Record, true, false, false);
			await Click("Record", PatternInputMode.Pause, false, false, false);
			await Click("Play", PatternInputMode.PlayOnly, false, true, false);
			await Click("Play", PatternInputMode.Pause, false, false, false);
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task PendingModeTransitionKeepsButtonsEnabledAndRejectsCompetingCommands()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Record", 8, 2);
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			var head = editor.GetVisualDescendants().OfType<RecordHeadControls>().Single();
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			transport.Commands.Clear();
			var backingAcknowledgement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			transport.BackingAcknowledgement = backingAcknowledgement;
			var transition = editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			Assert.That(transition.IsCompleted, Is.False);
			Assert.That(head.IsEffectivelyEnabled, Is.True);
			Assert.That(head.GetVisualDescendants().OfType<ToggleButton>().All(b => b.IsEffectivelyEnabled), Is.True);
			Assert.That(head.ButtonState, Is.EqualTo(PatternInputMode.PlayRecord),
				"checked state stays committed until the producer acknowledges");

			// Clicking a different mode while a command is outstanding
			// is ignored even though the visual is not grayed out.
			var recordButton = head.GetVisualDescendants().OfType<ToggleButton>()
				.Single(b => AutomationProperties.GetName(b) == "Record");
			recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, recordButton));
			await editor.SelectRecordingTraversalForTestingAsync(RecordingTraversal.SequenceOneShot);
			Assert.That(transport.Commands, Is.EqualTo(new[] { "audible:False" }));
			Assert.That(head.ButtonState, Is.EqualTo(PatternInputMode.PlayRecord));

			backingAcknowledgement.SetResult(true);
			await transition;
			Assert.That(head.ButtonState, Is.EqualTo(PatternInputMode.Record));
			Assert.That(head.IsEffectivelyEnabled, Is.True);
		}
		finally { window.Close(); }
	}


	[AvaloniaTest]
	public async Task ExplicitStopButtonPanicsButShiftEscapeOnlyChangesEditingMode()
	{
		var transport = new Transport(ObjectId.None);
		var window = new MainWindow(transport) { Width = 1800, Height = 800 };
		var workspace = window._workspace;
		window.Show();
		try
		{
			var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 2);
			window.ShowPatternEditor(PatternEditorContext.ForPattern(workspace.Document, pattern),
				() => { }, "Back", "Testing", null, null);
			var editor = (PatternEditorControl)window._mainContent.Content!;
			window.UpdateLayout();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			var head = editor.GetVisualDescendants().OfType<RecordHeadControls>().Single();
			var stop = head.GetVisualDescendants().OfType<ToggleButton>()
				.Single(b => AutomationProperties.GetName(b) == "Stop");
			async Task ShiftEscape()
			{
				var cursor = editor.CursorForTesting;
				var cell = editor.CellBordersForTesting[(cursor.Row, cursor.Channel)];
				cell.Focus();
				cell.RaiseEvent(new KeyEventArgs
				{
					RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape,
					PhysicalKey = PhysicalKey.Escape, KeyModifiers = KeyModifiers.Shift,
				});
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			}
			async Task ClickStop()
			{
				stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, stop));
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				Assert.That(head.ButtonState, Is.EqualTo(PatternInputMode.Stop));
				Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Stop));
			}
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			transport.Commands.Clear();
			await ShiftEscape();
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Stop));
			await ShiftEscape();
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			Assert.That(transport.Commands, Is.Empty, "rest toggle must not panic");

			await ClickStop(); // Pause -> Stop, even with no moving head
			await ClickStop(); // Stop -> Stop must still silence held previews
			Assert.That(transport.Commands, Is.EqualTo(new[] { "stop", "stop" }));

			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			transport.Commands.Clear();
			await ClickStop();
			Assert.That(transport.Commands, Does.Contain("invalidate"));
			Assert.That(transport.Commands, Does.Contain("stop"));
			Assert.That(transport.Commands, Does.Not.Contain("pause"));
			Assert.That(transport.IsSchedulingAutomaticRows, Is.False);
		}
		finally
		{
			workspace.New();
			window.Close();
		}
	}

	[AvaloniaTest]
	public async Task GlobalPlaybackCommandsBubbleFromFocusedMovingNoteCell()
	{
		var transport = new Transport(ObjectId.None);
		var window = new MainWindow(transport) { Width = 1800, Height = 800 };
		var workspace = window._workspace;
		window.Show();
		try
		{
			var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "A", 8, 2);
			var sequence = SequenceDocumentEditor.CreateDataSequence(workspace, "Root");
			SequenceDocumentEditor.InsertEntry(workspace, sequence, 0, pattern.Id);
			SequenceDocumentEditor.SetRootSequence(workspace, sequence);
			var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
			window.ShowPatternEditor(context, () => { }, "Back", "Testing", null, null);
			var editor = (PatternEditorControl)window._mainContent.Content!;
			async Task Press(Key key, PhysicalKey physicalKey, KeyModifiers modifiers = KeyModifiers.None)
			{
				window.UpdateLayout();
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
				var cursor = editor.CursorForTesting;
				var cell = editor.CellBordersForTesting[(cursor.Row, cursor.Channel)];
				cell.Focus();
				Assert.That(editor.PatternGridForTesting!.IsKeyboardFocusWithin, Is.True);
				Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(cell));
				var args = new KeyEventArgs
				{
					RoutedEvent = InputElement.KeyDownEvent, Key = key,
					PhysicalKey = physicalKey, KeyModifiers = modifiers,
				};
				((InputElement)window.FocusManager!.GetFocusedElement()!).RaiseEvent(args);
				Assert.That(args.Handled, Is.True);
				await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			}
			foreach (var mode in new[] { PatternInputMode.Record, PatternInputMode.PlayRecord })
			{
				await editor.SelectRecordingModeForTestingAsync(mode);
				Assert.That(editor.InputModeForTesting, Is.EqualTo(mode));
				transport.Commands.Clear();
				await Press(Key.F7, PhysicalKey.F7);
				Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.PlayOnly));
				Assert.That(transport.Commands, Is.EqualTo(new[] { "disarm:SequenceOneShot" }));
				Assert.That(transport.Active, Is.False);
				Assert.That(transport.Ordinary, Is.True);
			}

			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			transport.Commands.Clear();
			await Press(Key.F5, PhysicalKey.F5);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.PlayOnly));
			Assert.That(transport.Commands, Is.EqualTo(new[] { "continue-song" }));

			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			transport.Commands.Clear();
			await Press(Key.F6, PhysicalKey.F6);
			Assert.That(transport.Commands, Does.Contain("play-sequence"));
			Assert.That(transport.Active, Is.False);

			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			transport.Commands.Clear();
			await Press(Key.F6, PhysicalKey.F6, KeyModifiers.Shift);
			Assert.That(transport.Commands, Does.Contain("play-pattern:0:True"));
			Assert.That(transport.Active, Is.False);

			// Panic retires the recording admission immediately, while the
			// actual scheduler may still be attached until Stop acknowledges.
			// Position/snapshot reconciliation during that interval must
			// not reselect PlayOnly or admit another mode change.
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			var stopAcknowledgement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			transport.StopAcknowledgement = stopAcknowledgement;
			transport.Commands.Clear();
			await Press(Key.F8, PhysicalKey.F8);
			Assert.That(transport.Commands, Does.Contain("stop"));
			Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			editor.SetPlaybackPosition(null);
			editor.SynchronizeOrdinaryPlayback();
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			stopAcknowledgement.SetResult();
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			Assert.That(transport.IsSchedulingAutomaticRows, Is.False);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.PlayRecord),
				"the stop fence must be released after acknowledgement");
		}
		finally
		{
			workspace.New();
			window.Close();
		}
	}

	[AvaloniaTest]
	public async Task HeldPresentationDoesNotConflateRecordingGesturesOrStealMovingCursor()
	{
		var transport = new Transport(ObjectId.None);
		var window = new MainWindow(transport) { Width = 1400, Height = 800 };
		var workspace = window._workspace;
		window.Show();
		try
		{
			var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Record", 8, 2);
			var sample = workspace.Document.AllocateObjectId();
			workspace.Document.Add(new SampleDefinition(sample, "Source",
				new ExternalAssetReference(Path.GetFullPath("not-loaded.wav"))));
			window.ShowPatternEditor(PatternEditorContext.ForPattern(workspace.Document, pattern),
				() => { }, "Back", "Testing", null, null);
			var editor = (PatternEditorControl)window._mainContent.Content!;
			editor.SetInputSourceForTesting(sample);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			transport.Commands.Clear();
			// All of these publications occur within one UI turn while the
			// separate accepted gesture/actual visit authority progresses.
			for (int i = 0; i < 10_000; i++)
				transport.PublishOrdinaryPosition(workspace.Document, new(pattern.Id, i % 8, null, null));
			transport.Target = 1;
			await editor.HandleAsync(new PianoPreviewNoteOn(10, 0, 1, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1 });
			await editor.HandleAsync(new PianoPreviewNoteOff(10) { IsMidi = true });
			transport.Target = 2;
			await editor.HandleAsync(new PianoPreviewNoteOn(11, 4, 1.25, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1.25 });
			await editor.HandleAsync(new PianoPreviewNoteOff(11) { IsMidi = true });
			transport.Presented = transport.Acquired = 3;
			editor.ObserveRecordingForTesting();
			transport.PublishOrdinaryPosition(workspace.Document, new(pattern.Id, 5, null, null));
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			Assert.Multiple(() =>
			{
				Assert.That(editor.CursorForTesting.Row, Is.EqualTo(3));
				Assert.That(editor.PlaybackPositionForTesting?.PatternRow, Is.EqualTo(3));
				Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
				Assert.That(pattern.Grid[2, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.25)));
				Assert.That(transport.Starts.Count, Is.EqualTo(2));
				Assert.That(transport.Commands.Where(c => c.StartsWith("start-note:") || c.StartsWith("release:")),
					Is.EqualTo(new[] { "start-note:0", "release:0:Off", "start-note:1", "release:1:Off" }));
			});
			// No fresh position notification after disarm. The suppressed
			// current ordinary presentation must nevertheless be adopted.
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayOnly);
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.PlayOnly));
			Assert.That(editor.PlaybackPositionForTesting?.PatternRow, Is.EqualTo(5));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(3), "ordinary highlighting is not the edit cursor");
		}
		finally
		{
			workspace.New();
			window.Close();
		}
	}

	[AvaloniaTest]
	public async Task MovingEditorUsesPresentedCursorAndCommitsCorrectionAsSingleUndo()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Record", 8, 2);
		var sample = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(sample, "Source",
			new ExternalAssetReference(Path.GetFullPath("not-loaded.wav"))));
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			inputAudition: new((_, _) => Task.CompletedTask, (_, _) => .75),
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			editor.SetInputSourceForTesting(sample);
			editor.SetInputSkipRowsForTesting(7);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Record));
			transport.Acquired = 1;
			transport.Presented = 0;
			editor.ObserveRecordingForTesting();
			Assert.That(editor.CursorForTesting.Row, Is.Zero);
			await editor.OnCellKeyDownAsync(0, 0, new KeyEventArgs { Key = Key.Right, KeyModifiers = KeyModifiers.Shift });
			Assert.That(editor.CursorForTesting.Channel, Is.EqualTo(1));
			Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Note));
			await editor.OnCellKeyDownAsync(0, 1, new KeyEventArgs { Key = Key.Left });
			Assert.That(editor.CursorForTesting.Channel, Is.Zero);
			transport.Target = 1;
			transport.Forward = true;
			await editor.HandleAsync(new PianoPreviewNoteOn(10, 0, 1, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1 });
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			Assert.That(pattern.Grid[1, 0]!.Volume, Is.EqualTo(.75));
			Assert.That(editor.CursorForTesting.Row, Is.Zero, "moving mode ignores Skip and quantized destination");
			transport.Forward = false;
			await editor.HandleAsync(new PianoPreviewNoteOn(11, 4, 1.25, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1.25 });
			Assert.That(pattern.Grid[0, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.25)));
			Assert.That(transport.Commands, Does.Contain("move:0:0"));
			Assert.That(transport.Commands, Does.Not.Contain("supplant:0"));
			Assert.That(transport.Commands.IndexOf("move:0:0"), Is.LessThan(transport.Commands.IndexOf("start-note:1")));
			await editor.HandleAsync(new PianoPreviewNoteOff(10) { IsMidi = true });
			Assert.That(transport.Commands, Does.Contain("release:0:Off"));
			await editor.SetMidiBendAsync(0, 1.25, null);
			Assert.That(transport.Commands, Does.Contain("bend:0:1.25"));
			Assert.That(transport.Commands, Does.Contain("bend:1:1.25"));
			transport.Presented = 2;
			editor.ObserveRecordingForTesting();
			editor.ReplayHistory(redo: false);
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(2), "Undo must not detach the live cursor");
			Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Note));
			Assert.That(pattern.Grid[0, 0], Is.Null);
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			await editor.OnCellKeyDownAsync(2, 0, new KeyEventArgs { PhysicalKey = PhysicalKey.Period });
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(2), "Clear must ignore the stationary Skip");
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			await editor.SelectRecordingTraversalForTestingAsync(RecordingTraversal.SequenceOneShot);
			Assert.That(transport.Commands, Does.Contain("audible:True"));
			Assert.That(transport.Commands, Does.Contain("traversal:SequenceOneShot"));
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Pause);
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1), "authoritative acquired pause, not presented row");
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			Assert.That(transport.Commands, Does.Contain("pause"));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	[TestCase(PatternInputMode.Stop)]
	[TestCase(PatternInputMode.Pause)]
	[TestCase(PatternInputMode.PlayOnly)]
	[TestCase(PatternInputMode.Record)]
	[TestCase(PatternInputMode.PlayRecord)]
	public async Task ProgramChangeAloneIsNonAuthoringAndDoesNotChangeTransport(PatternInputMode mode)
	{
		var work = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(work, "Data", 8, 1);
		var a = work.Document.AllocateObjectId();
		var b = work.Document.AllocateObjectId();
		work.Document.Add(new SampleDefinition(a, "A", new ExternalAssetReference(Path.GetFullPath("a.wav"))));
		work.Document.Add(new SampleDefinition(b, "B", new ExternalAssetReference(Path.GetFullPath("b.wav"))));
		var transport = new Transport(pattern.Id);
		var window = new Window();
		var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { },
			inputAudition: new((_, _) => Task.CompletedTask, (_, _) => 1),
			recordingTransport: transport, isSchedulingAutomaticRows: () => transport.IsSchedulingAutomaticRows,
			startOrdinaryPlayback: () => { transport.Ordinary = true; return Task.CompletedTask; });
		using var router = new MidiPreviewRouter();
		var port = new MidiDevicePort(1, 1, MidiPortDirection.Input, "Test", "", 0, false, new object());
		router.SetBaseTarget(editor);
		router.Connect(new(port, 1, "Connected"));
		void Receive(MidiEventKind kind, int value, int velocity = 0)
			=> router.Receive(new(port, 1, 1, 100, 0, kind, value, velocity));
		await editor.SelectRecordingModeForTestingAsync(mode);
		Assert.That(editor.InputModeForTesting, Is.EqualTo(mode));
		var cursor = editor.CursorForTesting;
		var revision = work.Document.DocumentRevision;
		var commands = transport.Commands.ToArray();
		Receive(MidiEventKind.ProgramChange, 1);
		Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(1));
		Assert.That(editor.InputModeForTesting, Is.EqualTo(mode));
		Assert.That(editor.CursorForTesting, Is.EqualTo(cursor));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(transport.Commands, Is.EqualTo(commands));
		Assert.That(editor.CanUndo, Is.False);
		Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
		if (mode is PatternInputMode.Record or PatternInputMode.PlayRecord)
		{
			transport.Target = 1;
			transport.PendingTarget = true;
			Receive(MidiEventKind.ProgramChange, 0);
			Receive(MidiEventKind.NoteOn, 60, 127);
			Assert.That(transport.Starts.Single().SourceId, Is.EqualTo(a));
			Assert.That(pattern.Grid[1, 0], Is.Null);
			Receive(MidiEventKind.ProgramChange, 60); // held pitch is not a note event
			Receive(MidiEventKind.ProgramChange, 1);
			transport.Target = 2;
			Receive(MidiEventKind.NoteOn, 64, 127);
			Assert.That(transport.Starts[1].SourceId, Is.EqualTo(b));
			transport.PendingTarget = false;
			editor.ObserveRecordingForTesting();
			Assert.That(pattern.Grid[1, 0]!.SourceId, Is.EqualTo(a));
			Assert.That(pattern.Grid[2, 0]!.SourceId, Is.EqualTo(b));
			Receive(MidiEventKind.NoteOff, 60);
			Assert.That(transport.Commands, Does.Contain("release:0:Off"));
			await router.PanicAsync();
		}
	}

	[AvaloniaTest]
	public async Task AdmittedPendingInputDrainsAfterPauseWithoutRestartingItsArticulation()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Pending", 8, 1);
		var sample = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(sample, "Source",
			new ExternalAssetReference(Path.GetFullPath("not-loaded.wav"))));
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			inputAudition: new((_, _) => Task.CompletedTask, (_, _) => .75),
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			editor.SetInputSourceForTesting(sample);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			transport.Acquired = transport.Target = 1;
			transport.PendingTarget = true;
			await editor.HandleAsync(new PianoPreviewNoteOn(10, 0, 1, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1 });
			Assert.That(transport.Performed.Count, Is.EqualTo(1), "audition before decision");
			Assert.That(pattern.Grid[1, 0], Is.Null);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Pause);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1));
			Assert.That(pattern.Grid[1, 0], Is.Null);
			// A new moving session cannot overtake the pre-pause gesture.
			var restart = editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			Assert.That(restart.IsCompleted, Is.False);
			transport.PendingTarget = false;
			editor.ObserveRecordingForTesting();
			await restart;
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			Assert.That(transport.Performed.Count, Is.EqualTo(1), "no second audition");
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Record));

			// F8 retires the parked handle and prevents any later score write.
			transport.Acquired = transport.Target = 2;
			transport.PendingTarget = true;
			await editor.HandleAsync(new PianoPreviewNoteOn(11, 4, 1.25, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1.25 });
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Pause);
			await editor.HandleAsync(new PianoPreviewStopAll());
			transport.PendingTarget = false;
			editor.ObserveRecordingForTesting();
			Assert.That(pattern.Grid[2, 0], Is.Null);
			Assert.That(transport.Commands, Does.Contain("invalidate"));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task ExplicitTrackerLifecycleAuditionsBeforePendingTargetAndDoesNotSupplantByCut()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Lifecycle", 8, 1);
		var sample = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(sample, "Source",
			new ExternalAssetReference(Path.GetFullPath("not-loaded.wav"))));
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			inputAudition: new((_, _) => Task.CompletedTask, (_, _) => .75),
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			editor.SetInputSourceForTesting(sample);
			editor.SetInputSkipRowsForTesting(7);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			transport.Target = 1;
			transport.Forward = true;
			await editor.HandleAsync(new PianoPreviewNoteOn(10, 0, 1, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1 });
			Assert.That(pattern.Grid[1, 0]!.Note, Is.TypeOf<StartPatternNote>());
			transport.PendingTarget = true;
			KeyEventArgs off = new() { PhysicalKey = PhysicalKey.Backquote };
			await editor.OnCellKeyDownAsync(0, 0, off);
			Assert.That(off.Handled, Is.True);
			Assert.That(transport.Commands, Does.Contain("lifecycle:0:Off"));
			Assert.That(pattern.Grid[1, 0]!.Note, Is.TypeOf<StartPatternNote>(), "decision still pending");
			transport.PendingTarget = false;
			editor.ObserveRecordingForTesting();
			Assert.That(pattern.Grid[1, 0]!.Note, Is.TypeOf<PatternNoteOff>());
			Assert.That(transport.Commands.FindAll(c => c == "lifecycle:0:Off").Count, Is.EqualTo(1));
			Assert.That(transport.Commands, Does.Not.Contain("supplant:0"));
			Assert.That(pattern.Grid[0, 0], Is.Null, "lifecycle is not a pitched correction");
			Assert.That(editor.CursorForTesting.Row, Is.Zero);

			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			transport.Target = 2;
			KeyEventArgs cut = new() { Key = Key.D1, PhysicalKey = PhysicalKey.Digit1 };
			await editor.OnCellKeyDownAsync(0, 0, cut);
			Assert.That(cut.Handled, Is.True);
			Assert.That(pattern.Grid[2, 0]!.Note, Is.TypeOf<PatternNoteCut>());
			Assert.That(transport.Commands.FindAll(c => c == "lifecycle:0:Cut").Count, Is.EqualTo(1));
			Assert.That(editor.CursorForTesting.Row, Is.Zero);
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task LongPrefixRevealKeepsPreRealizedControlsAndOtherAliasesConcealed()
	{
		var workspace = new DocumentWorkspace();
		const int rows = 256;
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Long prefix", rows, 2);
		var sequence = new DataSequenceDefinition(workspace.Document.AllocateObjectId(), "Orders");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, rows - 1));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, rows - 1));
		workspace.Document.Add(sequence);
		var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, context, () => { }, _ => { },
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			Assert.That(context.Rows.Count, Is.EqualTo(2));
			var grid = editor.PatternGridForTesting;
			var prefix = editor.RealizedOccurrenceCellForTesting(0, 0, 1);
			var suffix = editor.RealizedOccurrenceCellForTesting(0, rows - 1, 1);
			var alias = editor.RealizedOccurrenceCellForTesting(1, 0, 1);
			Assert.That(editor.PrefixVisibleForTesting(0), Is.False);
			Assert.That(editor.PrefixVisibleForTesting(1), Is.False);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			transport.PresentedOverride = new RootRowVisit(8, 42, 100, pattern.Id,
				sequence.Id, 0, 0, rows, rows - 1, true, TimeSpan.Zero, null);
			editor.ObserveRecordingForTesting();
			window.UpdateLayout();
			Assert.That(context.Rows.Count, Is.EqualTo(rows + 1));
			Assert.That(editor.CursorForTesting.Row, Is.Zero);
			Assert.That(editor.PatternGridForTesting, Is.SameAs(grid));
			Assert.That(editor.CellBordersForTesting[(0, 1)], Is.SameAs(prefix));
			Assert.That(editor.CellBordersForTesting[(rows - 1, 1)], Is.SameAs(suffix));
			Assert.That(editor.RealizedOccurrenceCellForTesting(1, 0, 1), Is.SameAs(alias));
			Assert.That(editor.PrefixVisibleForTesting(0), Is.True);
			Assert.That(editor.PrefixVisibleForTesting(1), Is.False);
			Assert.That(prefix.Bounds.Height, Is.EqualTo(suffix.Bounds.Height).Within(.01));
			Assert.That(prefix.Bounds.Height, Is.GreaterThan(0));
			Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(rows - 1));
			TestContext.Out.WriteLine($"Reveal 255 prefix rows x 2 channels, existing grid and cells retained: {editor.LastPrefixRevealTimeForTesting.TotalMilliseconds:F2} ms (headless UI/layout).");
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task DrawingSurfacePrefixRevealKeepsSurfaceAndOnlyRevealsPresentedOccurrence()
	{
		var workspace = new DocumentWorkspace();
		const int rows = 256;
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Long prefix", rows, 2);
		var sequence = new DataSequenceDefinition(workspace.Document.AllocateObjectId(), "Orders");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, rows - 1));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, rows - 1));
		workspace.Document.Add(sequence);
		var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, context, () => { }, _ => { },
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			window.UpdateLayout();
			editor.UseDrawingSurfaceForTesting();
			window.UpdateLayout();
			var surface = editor.DrawingSurfaceForTesting!;
			var geometry = surface.Geometry;
			Assert.That(context.Rows.Count, Is.EqualTo(2));
			Assert.That(editor.CellBordersForTesting, Is.Empty);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			transport.PresentedOverride = new RootRowVisit(8, 42, 100, pattern.Id,
				sequence.Id, 0, 0, rows, rows - 1, true, TimeSpan.Zero, null);
			editor.ObserveRecordingForTesting();
			window.UpdateLayout();
			Assert.That(context.Rows.Count, Is.EqualTo(rows + 1));
			Assert.That(editor.CursorForTesting.Row, Is.Zero);
			Assert.That(editor.DrawingSurfaceForTesting, Is.SameAs(surface));
			Assert.That(surface.Geometry, Is.Not.SameAs(geometry));
			Assert.That(surface.Geometry.Extent.Height - geometry.Extent.Height,
				Is.EqualTo((rows - 1) * PatternGridGeometry.RowHeight + PatternGridGeometry.PrefixSeparatorHeight).Within(.01));
			Assert.That(context.Segments[0].VisibleStartRow, Is.Zero);
			Assert.That(context.Segments[1].VisibleStartRow, Is.EqualTo(rows - 1));
			Assert.That(context.GetRow(rows).SequenceEntryIndex, Is.EqualTo(1));
			Assert.That(editor.CellBordersForTesting, Is.Empty);
			Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(rows - 1));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public async Task ScriptStatusFollowsOnlyTheExactPresentedOccurrence()
	{
		var workspace = new DocumentWorkspace();
		var data = PatternDocumentEditor.CreateDataPattern(workspace, "Data", 8, 1);
		var script = new ScriptPatternDefinition(workspace.Document.AllocateObjectId(), "Script");
		workspace.Document.Add(script);
		var sequence = new DataSequenceDefinition(workspace.Document.AllocateObjectId(), "Orders");
		sequence.Entries.Add(new SequenceEntry(data.Id));
		sequence.Entries.Add(new SequenceEntry(script.Id));
		sequence.Entries.Add(new SequenceEntry(script.Id));
		sequence.Entries.Add(new SequenceEntry(data.Id));
		workspace.Document.Add(sequence);
		var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
		var transport = new Transport(data.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var configuration = new UserInterfaceConfiguration();
		var editor = new PatternEditorControl(window, workspace, context, () => { }, _ => { },
			configuration: configuration, recordingTransport: transport,
			isSchedulingAutomaticRows: () => transport.IsSchedulingAutomaticRows,
			startOrdinaryPlayback: () => { transport.Ordinary = true; return Task.CompletedTask; });
		window.Content = editor;
		window.Show();
		try
		{
			void AssertIdentityHighlight(int order, bool active)
			{
				var row = editor.ScriptIdentityRowForTesting(order);
				Assert.That(Grid.GetRow(row), Is.EqualTo(1), "second placeholder row, containing identity");
				Assert.That(((ISolidColorBrush)row.Background!).Color, Is.EqualTo(active
					? configuration.PatternPlaybackRowHighlight : Colors.Transparent));
			}
			void AssertDataHighlight(int order, int row, bool active)
			{
				int displayRow = context.FindPlaybackDisplayRows(data.Id, row, sequence.Id, order).Single();
				var background = (editor.RowHeadersForTesting[displayRow].Background as ISolidColorBrush)?.Color;
				Assert.That(background == configuration.PatternPlaybackRowHighlight, Is.EqualTo(active));
			}

			Assert.That(editor.ScriptProgressForTesting(1), Is.Empty);
			AssertIdentityHighlight(1, false);
			AssertIdentityHighlight(2, false);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			transport.PresentedOverride = new RootRowVisit(8, 42, 100, script.Id,
				sequence.Id, 1, 4, 17, 0, false, TimeSpan.Zero, null);
			editor.ObserveRecordingForTesting();
			Assert.That(editor.ScriptProgressForTesting(1), Is.EqualTo("Row: 5 / 17"));
			using var midi = new MidiPreviewRouter();
			var port = new MidiDevicePort(1, 1, MidiPortDirection.Input, "Test", "", 0, false, new object());
			midi.SetBaseTarget(editor);
			midi.Connect(new(port, 1, "Connected"));
			var revision = workspace.Document.DocumentRevision;
			var cursor = editor.CursorForTesting;
			midi.Receive(new(port, 1, 1, 100, 0, MidiEventKind.ProgramChange, 127, 0));
			Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(editor.NoteSourcesForTesting.Count - 1));
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
			Assert.That(editor.CursorForTesting, Is.EqualTo(cursor));
			Assert.That(editor.ScriptProgressForTesting(2), Is.Empty);
			AssertIdentityHighlight(1, true);
			AssertIdentityHighlight(2, false);
			transport.PresentedOverride = transport.PresentedOverride.Value with
				{ SequenceEntryIndex = 2, PatternCursorId = 43, Ordinal = 101, Row = 0 };
			editor.ObserveRecordingForTesting();
			Assert.That(editor.ScriptProgressForTesting(1), Is.Empty);
			Assert.That(editor.ScriptProgressForTesting(2), Is.EqualTo("Row: 1 / 17"));
			AssertIdentityHighlight(1, false);
			AssertIdentityHighlight(2, true);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Pause);
			Assert.That(editor.ScriptProgressForTesting(2), Is.Empty);
			AssertIdentityHighlight(2, false);

			// Ordinary playback crosses both repeated Script occurrences
			// and then returns to Data row highlighting. Only the exact
			// represented occurrence receives the common background.
			transport.Ordinary = true;
			editor.SetPlaybackPosition(new(data.Id, 3, sequence.Id, 0));
			AssertDataHighlight(0, 3, true);
			AssertIdentityHighlight(1, false);
			editor.SetPlaybackPosition(new PlaybackPatternPosition(script.Id, 4, sequence.Id, 1) { ScriptRowCount = 17 });
			AssertDataHighlight(0, 3, false);
			AssertIdentityHighlight(1, true);
			AssertIdentityHighlight(2, false);
			editor.SetPlaybackPosition(new PlaybackPatternPosition(script.Id, 0, sequence.Id, 2) { ScriptRowCount = 17 });
			AssertIdentityHighlight(1, false);
			AssertIdentityHighlight(2, true);
			editor.SetPlaybackPosition(new PlaybackPatternPosition(script.Id, 0, (ObjectId)12345U, 2) { ScriptRowCount = 17 });
			AssertIdentityHighlight(2, false);
			editor.SetPlaybackPosition(new(data.Id, 1, sequence.Id, 3));
			AssertDataHighlight(3, 1, true);
			AssertIdentityHighlight(1, false);
			AssertIdentityHighlight(2, false);
			transport.Ordinary = false;
			editor.SetPlaybackPosition(null);
			AssertDataHighlight(3, 1, false);
		}
		finally { window.Close(); }
	}
}
