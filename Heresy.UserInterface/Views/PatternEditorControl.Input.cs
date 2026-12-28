using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Realtime;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
	private readonly PatternInputModeState _inputMode = new();
	private readonly PatternVelocityState _velocity;
	private readonly PatternInputAuditionActions? _inputAudition;
	private readonly RecordHeadControls _recordHead = new() { Height = 40 };
	private readonly ComboBox _velocityInput = new();
	internal readonly CheckBox _midiControl = new() { Content = "MIDI Control" };
	private bool _selectingMidiSource;
	private readonly ComboBoxItem[] _velocityChoices = Enum.GetValues<PatternVelocityMode>()
		.Select(mode => new ComboBoxItem { Content = mode.ToString(), Tag = mode }).ToArray();
	private bool _refreshingInputControls;
	internal PatternInputMode InputModeForTesting => _inputMode.Mode;
	internal PatternVelocityMode VelocityForTesting => _velocity.Mode;
	internal void SelectVelocityForTesting(PatternVelocityMode mode) => _velocity.Select(mode);


	private void AddInputModeControls(ToolbarBuilder layout)
	{
		layout.AddControl(_recordHead);
		StackPanel traversal = new() { Orientation = Orientation.Horizontal };
		traversal.Children.Add(_patternTraversal);
		traversal.Children.Add(_sequenceTraversal);
		layout.AddControl(traversal);
		layout.AddDivider();
		layout.AddControl(new TextBlock { Text = "Velocity", VerticalAlignment = VerticalAlignment.Center });
		_velocityInput.ItemsSource = _velocityChoices;
		layout.AddControl(_velocityInput);
		RefreshInputModeControls();
		_recordHead.StopClick += async (_, _) => await StopFromControlAsync();
		_recordHead.PauseClick += (_, _) => SelectInputModeFromControl(PatternInputMode.Pause);
		// SelectionChanged cannot observe deliberate re-selection of the
		// current Channel item (the initial automatic choice).
		foreach (var item in _velocityChoices)
			item.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
			{
				if (item.Tag is PatternVelocityMode chosen) _velocity.Select(chosen);
			}, RoutingStrategies.Tunnel, handledEventsToo: true);
		_velocityInput.AddHandler(InputElement.KeyDownEvent, (_, e) =>
		{
			if (_velocityInput.IsDropDownOpen && e.Key == Key.Enter
				&& _velocityInput.SelectedItem is ComboBoxItem { Tag: PatternVelocityMode chosen })
				_velocity.Select(chosen);
		}, RoutingStrategies.Tunnel);
		_velocityInput.SelectionChanged += (_, _) =>
		{
			if (_refreshingInputControls || _velocityInput.SelectedItem is not ComboBoxItem { Tag: PatternVelocityMode mode })
				return;
			InterruptPatternHistory();
			_velocity.Select(mode);
		};
	}

	// Only the explicit Stop button includes global panic. Shift-Escape
	// and ordinary rest selection remain non-panic editing operations.
	private async Task StopFromControlAsync()
	{
		if (_historyEnded) return;
		FocusCursorCell();
		if (_panicPlayback is null)
		{
			await SelectInputModeAsync(PatternInputMode.Stop);
			return;
		}

		// Remember Stop before F8 invalidates the exact active/parked
		// admission and every held input. This also works when already
		// resting in Pause or Stop, or when a transition is pending.
		InterruptPatternHistory();
		_inputMode.Select(PatternInputMode.Stop);
		RefreshInputModeControls();
		try { await _panicPlayback(); }
		catch (Exception error) { _message.Text = $"Playback failed: {error.Message}"; }
	}

	private void SelectInputModeFromControl(PatternInputMode mode)
	{
		// Return keyboard ownership before any asynchronous transport
		// transition. The presented visit will keep focus on the grid;
		// do not steal it back if the user leaves while awaiting the ack.
		FocusCursorCell();
		_ = SelectInputModeAsync(mode);
	}

	private void RefreshInputModeControls()
	{
		_refreshingInputControls = true;
		try
		{
			_recordHead.ButtonState = _inputMode.Mode;
			RefreshMovingControls();
			_velocityInput.SelectedItem = _velocityChoices.First(item => Equals(item.Tag, _velocity.Mode));
		}
		finally { _refreshingInputControls = false; }
	}

	void IMidiPreviewTarget.InputConnectionChanged(bool connected)
	{
		_midiControl.IsVisible = connected;
		_velocity.InputConnectionChanged(connected);
		RefreshInputModeControls();
	}

	void IMidiProgramChangeTarget.SelectMidiProgram(int program)
	{
		if (!CanAcceptCellInput || !_midiControl.IsVisible || _midiControl.IsChecked != true
			|| PatternSourceNavigation.ProgramIndex(_noteSources.Length, program) is not int index)
			return;

		// Use the actual toolbar order and synchronous SelectionChanged path,
		// but an unsolicited external event must not focus/scroll the grid or
		// commit a provisional volume digit via InterruptPatternHistory.
		_selectingMidiSource = true;
		try { _noteSource.SelectedIndex = index; }
		finally { _selectingMidiSource = false; }
	}

	private StartNoteCommand? SelectedSourceStart(double pitch)
	{
		var source = _noteInputState.SourceId;
		return !source.IsNone && _workspace.Document.TryGet(source, out var value)
			&& value is not null && PatternSourceCatalog.IsSoundSource(value.Kind)
			? new StartNoteCommand(source, pitch) : null;
	}

	// All cursor/mask/history work, including projection and capture of the
	// complete audition group, occurs on the dispatcher before any audio await.
	private Task EnterPitchedGestureAsync(PatternPitchedGesture gesture, bool lifecyclePitchEntry = false,
		PianoPreviewNoteOn? midi = null, uint? pcHoldPress = null)
	{
		if (_historyEnded || !ReferenceEquals(_historyDocument, _workspace.Document) || _historyReplaying)
			return Task.CompletedTask;
		if (_inputMode.IsRecording)
			return EnterMovingGestureAsync(gesture, midi);
		if ((uint)_cursor.Row >= (uint)_context.Rows.Count)
		{
			// A zero-row Pattern has no manual row context to prepare.
			// Stop remains a selected-Source audition, with ordinary
			// ad-hoc Hold and the normal initial channel volume.
			if (_inputMode.EditingMode == PatternInputMode.Stop && midi is not null
				&& SelectedSourceStart(gesture.PitchMultiplier) is { } emptySource)
				return StartPatternVoiceAsync(true, midi.PressId, midi.MidiChannel, null,
					emptySource with { Volume = _velocity.Resolve(1, gesture.MidiVelocity).Audition },
					midi.BendFactor, gesture.Timestamp);
			return Task.CompletedTask;
		}

		int displayRow = _cursor.Row, channel = _cursor.Channel;
		PatternEditorRow row = _context.GetRow(displayRow);
		if ((uint)channel >= (uint)row.Pattern.ChannelCount)
			return Task.CompletedTask;
		var playbackCursor = _context.GetPlaybackCursor(displayRow);
		double volume = _inputAudition?.ReadChannelVolume(playbackCursor, channel) ?? 1.0;
		PatternGestureVolume level = _velocity.Resolve(volume, gesture.MidiVelocity);

		if (_inputMode.EditingMode == PatternInputMode.Stop)
		{
			if (SelectedSourceStart(gesture.PitchMultiplier) is { } selected)
			{
				if (midi is not null)
					return StartPatternVoiceAsync(true, midi.PressId, midi.MidiChannel, playbackCursor,
						selected with { Volume = level.Audition }, midi.BendFactor, gesture.Timestamp);
				if (pcHoldPress is uint press)
					return StartPatternVoiceAsync(false, press, null, playbackCursor,
						selected with { Volume = level.Audition }, 1, gesture.Timestamp);
			}
			return Task.CompletedTask;
		}
		if (_inputMode.EditingMode != PatternInputMode.Pause)
			return Task.CompletedTask;
		int count = _chordInputState.IsActive
			? Math.Min(row.Pattern.ChannelCount - channel, _chordInputState.EnabledTones.Count(enabled => enabled))
			: 1;
		ObjectId[] rememberedSources = new ObjectId[count];
		if (_inputAudition?.ReadChannelSource is { } readSource)
			for (int i = 0; i < count; i++)
				rememberedSources[i] = readSource(playbackCursor, channel + i);
		if (midi is not null)
		{
			CommitPendingVolumeOnFocusLoss();
			if (_editingTitlePattern is not null) CloseTitleEdit(commit: true);
			_volumeInput.Reset();
			if (_expandedCell is not null) CollapseVisualEffects(collapseCursor: false);
			_cursor.SetPosition(displayRow, channel, PatternCellField.Note);
		}

		double? offered = level.Offered;
		bool applied, changed;
		IReadOnlyList<int> channels;
		if (_chordInputState.IsActive)
		{
			var result = EditCurrentPattern(_context, _cursor, mapped =>
				PatternChordEditor.ApplyRootPitch(_workspace, mapped.Pattern, _cursor,
					_noteInputState, _chordInputState, gesture.RelativeSemitone,
					gesture.PitchMultiplier, offered, advance: true));
			(applied, changed, channels) = (result.NoteApplied, result.Changed, result.Channels);
			UpdateChordStatus();
		}
		else
		{
			var result = EditCurrentPattern(_context, _cursor, mapped =>
				PatternNoteKeyboardEditor.ApplyPitch(_workspace, mapped.Pattern, _cursor,
					_noteInputState, gesture.PitchMultiplier, offered, advance: true));
			(applied, changed, channels) = (result.NoteApplied, result.Changed, new[] { channel });
		}
		if (lifecyclePitchEntry && row.Pattern.Grid[row.PatternRow, channel]?.Note is not StartPatternNote)
			_cursor.SetPosition(_cursor.Row, _cursor.Channel, PatternCellField.Octave);
		if (changed)
		{
			foreach (int edited in channels) RefreshUnderlyingCell(row.Pattern, row.PatternRow, edited);
			_changed($"Entered pitch in {row.Pattern.Name} row {row.PatternRow}, channel {channel + 1}");
		}
		UpdateCurrentPatternControls();
		RefreshCursorVisuals();
		FocusCursorCell();
		if (!applied) return Task.CompletedTask;
		if (_manualRowAudition is not null)
			return PlayPausedAuthoredNotesAsync(row, playbackCursor, displayRow, channel,
				channels, rememberedSources, level.Audition, gesture.Timestamp, midi);
		if (midi is null)
			return PlayEnteredNotesAsync(row, playbackCursor, channels, gesture.Timestamp,
				level.Audition);

		var starts = new List<Task>(channels.Count);
		foreach (int edited in channels)
		{
			if (row.Pattern.Grid[row.PatternRow, edited]?.Note is not StartPatternNote note) continue;
			// The new cell's explicit selection wins. Otherwise prefer the
			// real live sequencing context; if no Source has yet been
			// selected there, use the legacy held-preview inheritance,
			// extended across the displayed Sequence occurrences.
			ObjectId resolved = ResolvePausedAudibleSource(row, displayRow, channel, edited, rememberedSources);
			StartNoteCommand? start = resolved.IsNone ? null : new StartNoteCommand(resolved,
				note.PitchMultiplier, note.PlaybackSpeedMultiplier, note.Mixdown)
				{ EventFilterDefinitionId = note.EventFilterDefinitionId };
			if (start is null) continue;
			starts.Add(StartPatternVoiceAsync(true, midi.PressId, midi.MidiChannel,
				playbackCursor, start with { Volume = level.Audition }, midi.BendFactor, gesture.Timestamp, edited));
		}
		return Task.WhenAll(starts);
	}

	private ObjectId ResolvePausedAudibleSource(PatternEditorRow row, int displayRow,
		int firstChannel, int channel, ObjectId[] rememberedSources)
	{
		ObjectId resolved = row.Pattern.Grid[row.PatternRow, channel]?.EffectiveSourceSelectionId ?? ObjectId.None;
		if (resolved.IsNone && (uint)(channel - firstChannel) < (uint)rememberedSources.Length)
			resolved = rememberedSources[channel - firstChannel];
		for (int prior = displayRow - 1; prior >= 0 && resolved.IsNone; prior--)
		{
			var previous = _context.GetRow(prior);
			if (channel < previous.Pattern.ChannelCount)
				resolved = previous.Pattern.Grid[previous.PatternRow, channel]?.EffectiveSourceSelectionId ?? ObjectId.None;
		}
		return resolved;
	}

	private async Task PlayPausedAuthoredNotesAsync(PatternEditorRow row, PatternEditorPlaybackCursor cursor,
		int displayRow, int firstChannel, IReadOnlyList<int> channels, ObjectId[] rememberedSources,
		double level, long timestamp, PianoPreviewNoteOn? midi)
	{
		if (_manualRowAudition is null || channels.Count == 0) return;
		if (midi is not null && _pendingMidiHold >= MaximumHeldVoices)
		{
			await CutPatternVoicesAsync(true);
			return;
		}
		List<ManualAuthoredNote> notes = [];
		foreach (int channel in channels)
		{
			if (row.Pattern.Grid[row.PatternRow, channel]?.Note is not StartPatternNote note) continue;
			var source = ResolvePausedAudibleSource(row, displayRow, firstChannel, channel, rememberedSources);
			bool enableBend = midi is not null && !note.Mixdown && note.EventFilterDefinitionId is null;
			var authored = new ManualAuthoredNote(row.Pattern.Id, row.PatternRow, channel, source, enableBend);
			notes.Add(authored);
			if (midi is not null)
			{
				if (_inputVoices.Count(v => v.Midi) >= MaximumHeldVoices)
				{
					var retired = _inputVoices.FirstOrDefault(v => v.Midi && v.Released)
						?? _inputVoices.First(v => v.Midi);
					_inputVoices.Remove(retired);
					_ = SendHoldAsync(retired, new NoteCutCommand(), timestamp);
				}
				_inputVoices.Add(new PatternHeldVoice(true, midi.PressId, midi.MidiChannel,
					PianoPreviewPlaybackController.AllocateVoiceId(), cursor, null, authored, midi.BendFactor));
			}
		}
		int? selectedChannel = channels.Count == 1 ? channels[0] : null;
		var capture = selectedChannel is int selected
			? row.Pattern.CaptureRow(row.PatternRow, selected)
			: row.Pattern.CaptureChannels(row.PatternRow, channels);
		capture = capture.WithAuditionNoteVolume(level)
			.WithManualAuthorship(notes, midi is null ? default : Admission(true));
		if (midi is not null) _pendingMidiHold++;
		try
		{
			await _manualRowAudition(cursor, timestamp, selectedChannel, capture);
		}
		catch (Exception ex)
		{
			if (!_historyEnded) _message.Text = $"Authored Pause playback failed: {ex.Message}";
		}
		finally { if (midi is not null) _pendingMidiHold--; }
	}

	// A press can own a chord. Retain released tails for bend and device
	// retirement, limiting the total in each ownership domain. Voice IDs
	// never repeat when a context, key or MIDI channel is reused.
	private sealed record PatternHeldVoice(bool Midi, uint Press, int? MidiChannel, uint Voice,
		PatternEditorPlaybackCursor? Cursor, PreviewPitchControl? Pitch,
		ManualAuthoredNote? Authored = null, double OnsetBend = 1)
	{
		public bool Released { get; set; }
	}
	private const int MaximumHeldVoices = 512;
	private readonly List<PatternHeldVoice> _inputVoices = [];
	private CancellationTokenSource _midiAdmissions = new(), _pcAdmissions = new();
	private int _pendingMidiHold, _pendingPcHold;

	public event Action? OwnershipInvalidated;

	public async Task HandleAsync(PianoPreviewEvent evt)
	{
		try
		{
			switch (evt)
			{
				case PianoPreviewNoteOn { MidiChannel: not null } on:
					await EnterPitchedGestureAsync(new(on.ChromaticNote,
						on.ExactOnsetPitch ?? on.PitchMultiplier * on.BendFactor,
						on.MidiVelocity, on.InputTimestamp ?? System.Diagnostics.Stopwatch.GetTimestamp()), midi: on);
					break;
				case PianoPreviewNoteOff { IsMidi: true } off:
					ReleaseMovingMidiPress(off.PressId);
					await ReleasePatternPressAsync(true, off.PressId, off.InputTimestamp);
					break;
				case PianoPreviewStopAll:
					foreach (var press in _recordingMidiPresses) press.Note.CutOwnedArticulation();
					RetireRecordingEditor();
					OwnershipInvalidated?.Invoke();
					await Task.WhenAll(CutPatternVoicesAsync(true), CutPatternVoicesAsync(false));
					break;
			}
		}
		catch (Exception ex) { _message.Text = $"Pattern MIDI input failed: {ex.Message}"; }
	}

	private Task StartPatternVoiceAsync(bool midi, uint press, int? midiChannel,
		PatternEditorPlaybackCursor? cursor, StartNoteCommand start, double bend, long timestamp, int? logicalChannel = null)
	{
		if ((_inputAudition is null && _liveAudition is null) || _historyEnded) return Task.CompletedTask;
		if ((midi ? _pendingMidiHold : _pendingPcHold) >= MaximumHeldVoices)
		{
			// Do not retain an unbounded backlog when preparation is stalled.
			return CutPatternVoicesAsync(midi);
		}
		if (_inputVoices.Count(v => v.Midi == midi) >= MaximumHeldVoices)
		{
			var retire = _inputVoices.FirstOrDefault(v => v.Midi == midi && v.Released)
				?? _inputVoices.First(v => v.Midi == midi);
			_inputVoices.Remove(retire);
			_ = SendHoldAsync(retire, new NoteCutCommand(), timestamp);
		}
		PreviewPitchControl? control = null;
		NoteCommand command = start;
		if (midi && !start.Mixdown && start.EventFilterDefinitionId is null
			&& _workspace.Document.TryGet(start.SourceId, out var source)
			&& source?.Kind is SongObjectKind.Sample or SongObjectKind.FmSynth)
		{
			control = new();
			command = new StartDirectPreviewCommand(start.SourceId,
				start.PitchMultiplier / bend, new(control, bend),
				start.PlaybackSpeedMultiplier, start.Volume ?? 1.0);
		}
		var voice = new PatternHeldVoice(midi, press, midiChannel,
			PianoPreviewPlaybackController.AllocateVoiceId(), cursor, control);
		_inputVoices.Add(voice);
		return SendHoldAsync(voice, command, timestamp, Admission(midi), logicalChannel);
	}

	private CancellationToken Admission(bool midi) => (midi ? _midiAdmissions : _pcAdmissions).Token;

	private async Task SendHoldAsync(PatternHeldVoice voice, NoteCommand command, long? timestamp,
		CancellationToken cancellation = default, int? logicalChannel = null)
	{
		if (_inputAudition is null && _liveAudition is null) return;
		if (voice.Authored is { } authored)
			command = command switch
			{
				NoteOffCommand => new ManualAuthoredNoteControlCommand(authored, NoteDisplacementAction.Off),
				NoteCutCommand => new ManualAuthoredNoteControlCommand(authored, NoteDisplacementAction.Cut),
				_ => command,
			};
		if (voice.Midi) _pendingMidiHold++; else _pendingPcHold++;
		try
		{
			var evt = new LivePlaybackEvent(ChannelTarget.Virtual(voice.Voice), [command])
				{ InputTimestamp = timestamp, AdmissionCancellation = cancellation, PatternEntryChannel = logicalChannel };
			if (voice.Cursor is { } cursor && _inputAudition is not null)
				await _inputAudition.SendHoldAsync(cursor, evt);
			else if (_liveAudition is not null)
				await _liveAudition.SendEventAsync(evt);
		}
		catch (Exception ex)
		{
			if (!cancellation.IsCancellationRequested && !_historyEnded)
				_message.Text = $"Pattern Hold failed: {ex.Message}";
		}
		finally { if (voice.Midi) _pendingMidiHold--; else _pendingPcHold--; }
	}

	private Task ReleasePatternPressAsync(bool midi, uint press, long? timestamp)
	{
		var tasks = new List<Task>();
		foreach (var voice in _inputVoices)
		{
			if (voice.Midi != midi || voice.Press != press || voice.Released) continue;
			voice.Released = true;
			tasks.Add(SendHoldAsync(voice, new NoteOffCommand(), timestamp, Admission(midi)));
		}
		return Task.WhenAll(tasks);
	}

	public Task SetMidiBendAsync(int channel, double factor, long? timestamp)
	{
		foreach (var press in _recordingMidiPresses)
			if (press.MidiChannel == channel) press.Note.SetPitchRatio(factor / press.OnsetBend);
		if (_pendingMidiHold >= MaximumHeldVoices) return CutPatternVoicesAsync(true);
		var tasks = new List<Task>();
		foreach (var voice in _inputVoices)
		{
			if (voice.MidiChannel != channel) continue;
			if (voice.Authored is { EnableBend: true } authored)
				tasks.Add(SendHoldAsync(voice, new ManualAuthoredNoteControlCommand(authored,
					PitchRatio: factor / voice.OnsetBend), timestamp, Admission(true)));
			else if (voice.Pitch is { } pitch)
				tasks.Add(SendHoldAsync(voice, new SetExternalPreviewPitchCommand(pitch, factor),
					timestamp, Admission(true)));
		}
		return Task.WhenAll(tasks);
	}

	private void CancelAdmissions(bool midi)
	{
		var previous = midi ? _midiAdmissions : _pcAdmissions;
		if (midi) _midiAdmissions = new(); else _pcAdmissions = new();
		previous.Cancel();
		previous.Dispose();
	}

	private Task CutPatternVoicesAsync(bool midi)
	{
		CancelAdmissions(midi);
		var voices = _inputVoices.Where(v => v.Midi == midi).ToArray();
		_inputVoices.RemoveAll(v => v.Midi == midi);
		return Task.WhenAll(voices.Select(v => SendHoldAsync(v, new NoteCutCommand(), null)));
	}

	// Normal editor departure releases owned articulations, not scheduled
	// backing voices. Remove these owners before the router clears its
	// physical bindings; its generic StopMidi cannot then cut their tails.
	internal void ReleaseMidiForEditorExit()
	{
		foreach (var press in _recordingMidiPresses) press.Note.Release();
		_recordingMidiPresses.Clear();
		foreach (var voice in _inputVoices.Where(v => v.Midi && !v.Released))
		{
			voice.Released = true;
			_ = SendHoldAsync(voice, new NoteOffCommand(), null);
		}
		_inputVoices.RemoveAll(v => v.Midi);
	}

	public Task StopMidiAsync()
	{
		foreach (var press in _recordingMidiPresses) press.Note.CutOwnedArticulation();
		_recordingMidiPresses.Clear();
		foreach (var gesture in _movingGestures)
			if (gesture.Midi is not null) gesture.Released = true;
		foreach (var fallback in _recordingFallbacks)
			if (fallback.Gesture.Midi is not null) fallback.Gesture.Released = true;
		return CutPatternVoicesAsync(true);
	}

	public void Invalidate()
	{
		RetireRecordingEditor();
		OwnershipInvalidated?.Invoke();
		CancelAdmissions(true);
		CancelAdmissions(false);
		_inputVoices.Clear();
		// Keep currently held physical keys disarmed until confirmed KeyUp.
		// Clearing the repeat filter here would restart a held key after F8.
		// Focus loss/editor teardown still clears the physical input state.
	}
}
