using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
	private readonly IRecordingHeadTransport? _recordingTransport;
	private readonly Func<Task>? _startOrdinaryPlayback, _stopOrdinaryPlayback, _panicPlayback;
	private bool? _savedOrdinaryFollow;
	private readonly ToggleButton _patternTraversal = new() { Content = "P", Height = 24, Padding = new Avalonia.Thickness(10, 0), VerticalContentAlignment = VerticalAlignment.Center };
	private readonly ToggleButton _sequenceTraversal = new() { Content = "S", Height = 24, Padding = new Avalonia.Thickness(10, 0), VerticalContentAlignment = VerticalAlignment.Center };
	private readonly DispatcherTimer _recordingTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
	private RecordingTraversal _traversal = RecordingTraversal.PatternRepeat;
	private RecordingHeadHandle? _recordingHandle, _parkedRecordingHandle, _drainingRecordingHandle;
	private TaskCompletionSource? _pendingRecordingDrain;
	private RootRowVisit? _presentedRecordingVisit;
	private RecordingCorrectionSession? _correction;
	private long _recordingEpoch;
	private bool _recordingTransition, _publishingRecordingRevision, _recordingRevisionDirty;
	private int _globalPlaybackStopsInFlight;
	private bool TransportTransitionPending => _recordingTransition || _globalPlaybackStopsInFlight != 0;
	private bool _projectingRecording, _applyingRecordingGesture;
	private readonly Queue<MovingGesture> _movingGestures = [];
	private sealed record MovingMidiPress(uint Press, int? MidiChannel, double OnsetBend, RecordingPerformedNote Note)
	{
		public bool Released { get; set; }
	}
	private readonly List<MovingMidiPress> _recordingMidiPresses = [];
	private readonly List<(MovingGesture Gesture, MovingTone Tone)> _recordingFallbacks = [];
	private const int MaximumPendingMovingGestures = 512;

	private sealed record MovingTone(int Channel, double Pitch, ObjectId SelectedSource,
		ObjectId AudibleSource, double AuditionVolume, double? OfferedVolume)
	{
		public RecordingPerformedNote? Press { get; set; }
		public bool LifecycleAttempted { get; set; }
	}
	private sealed record MovingGesture(RecordingTargetDecision Decision, PatternEditMask Mask,
		MovingTone[] Tones, PianoPreviewNoteOn? Midi, PatternEditorPlaybackCursor FallbackCursor,
		NoteDisplacementAction? Lifecycle = null)
	{
		public bool Released { get; set; }
	}

	internal Task SelectRecordingModeForTestingAsync(PatternInputMode mode) => SelectInputModeAsync(mode);
	internal Task SelectRecordingTraversalForTestingAsync(RecordingTraversal traversal) => SelectTraversalAsync(traversal);
	internal void ObserveRecordingForTesting() => ObserveRecording();

	private void InitializeRecordingControls()
	{
		_recordingTimer.Tick += (_, _) => ObserveRecording();
		// Mode changes are acknowledged asynchronously. Gate commands in
		// the editor rather than temporarily graying the whole control.
		_recordHead.IsEnabled = true;
		_recordHead.PlayClick += (_, _) => SelectInputModeFromControl(_inputMode.PlayClickMode);
		_recordHead.RecordClick += (_, _) => SelectInputModeFromControl(_inputMode.RecordClickMode);
		_recordHead.BridgeClick += (_, _) => SelectInputModeFromControl(_inputMode.BridgeClickMode);
		_patternTraversal.Click += (_, _) => _ = SelectTraversalAsync(RecordingTraversal.PatternRepeat);
		_sequenceTraversal.Click += (_, _) => _ = SelectTraversalAsync(RecordingTraversal.SequenceOneShot);
	}

	private void RefreshMovingControls()
	{
		_patternTraversal.IsChecked = _traversal == RecordingTraversal.PatternRepeat;
		_sequenceTraversal.IsChecked = _traversal == RecordingTraversal.SequenceOneShot;
		_recordHead.MovingEnabled = _recordingTransport is not null;
		if (_inputMode.IsRecording)
		{
			_savedOrdinaryFollow ??= _followPlayback;
			_followCheckbox.IsEnabled = false;
			SetEffectiveFollowPlayback(true);
		}
		else
		{
			_followCheckbox.IsEnabled = true;
			if (_savedOrdinaryFollow is bool saved)
			{
				_savedOrdinaryFollow = null;
				SetEffectiveFollowPlayback(saved);
			}
		}
		RefreshScriptRecordingDisplays();
	}

	// Called on the UI dispatcher at ordinary position/snapshot changes.
	// An incompatible document may have no visible row but still be playing.
	internal void SynchronizeOrdinaryPlayback()
	{
		if (_startOrdinaryPlayback is null || TransportTransitionPending || _historyEnded || _recordingHandle.HasValue) return;
		bool playing = _isSchedulingAutomaticRows?.Invoke() == true;
		if (playing && _inputMode.IsResting)
		{
			_inputMode.Select(PatternInputMode.PlayOnly);
			RefreshInputModeControls();
		}
		else if (!playing && _inputMode.Mode == PatternInputMode.PlayOnly)
		{
			_inputMode.Select(_inputMode.RestingMode);
			RefreshInputModeControls();
		}
	}

	// MainWindow brackets panic's input invalidation and actual producer
	// stop. Queued position/snapshot observations must not promote the
	// remembered rest state from an attachment which is still stopping.
	internal void BeginGlobalPlaybackStop() => _globalPlaybackStopsInFlight++;
	internal void EndGlobalPlaybackStop()
	{
		_globalPlaybackStopsInFlight--;
		// A persistent output device need not issue another position
		// notification after detach. Explicitly reconcile on acknowledgement.
		SynchronizeOrdinaryPlayback();
	}

	internal bool HasMovingRecording => _recordingHandle.HasValue;

	// F5 has already completed its producer-side cutoff and handoff.
	internal void AcceptOrdinaryRecordingHandoff()
	{
		if (_recordingHandle.HasValue)
		{
			_parkedRecordingHandle = null;
			EndMovingSession(PatternInputMode.PlayOnly, preserveAdmitted: true);
			DrainMovingGestures();
		}
		else SynchronizeOrdinaryPlayback();
	}

	private async Task<bool> ContinueRecordingAsOrdinaryAsync(RecordingHeadHandle handle)
	{
		if (_recordingTransport is null) return false;
		// In a projected sequence the producer preserves the actual
		// occurrence; in standalone scope F7's parent search is independent
		// of selected row. Explicit parent order can adopt a prefix row.
		ObjectId? arrangement = _context.SequenceId;
		int? occurrence = null;
		if (!arrangement.HasValue)
		{
			var cursor = GetPlaybackCursor();
			if (PlaybackStartResolver.ResolveFromPattern(_workspace.Document, cursor.PatternId, cursor.PatternRow)
				is SequencePlaybackStartLocation sequence)
			{
				arrangement = sequence.SequenceId;
				occurrence = sequence.Order;
			}
		}
		return await _recordingTransport.DisarmRecordingAsync(handle, RecordingTraversal.SequenceOneShot,
			arrangement, occurrence: occurrence);
	}

	internal async Task<bool> TryContinueRecordingForF7Async()
	{
		if (_recordingHandle is null) return false;
		await SelectInputModeAsync(PatternInputMode.PlayOnly);
		return _inputMode.Mode == PatternInputMode.PlayOnly;
	}

	private async Task SelectInputModeAsync(PatternInputMode mode)
	{
		if (_historyEnded || TransportTransitionPending || mode == _inputMode.Mode)
		{
			RefreshInputModeControls();
			return;
		}
		InterruptPatternHistory();
		bool wantsMoving = mode is PatternInputMode.Record or PatternInputMode.PlayRecord;
		if (!wantsMoving && _recordingHandle is null
			&& mode != PatternInputMode.PlayOnly && _inputMode.Mode != PatternInputMode.PlayOnly)
		{
			_inputMode.Select(mode);
			RefreshInputModeControls();
			return;
		}
		if (_recordingTransport is null) { RefreshInputModeControls(); return; }

		long epoch = ++_recordingEpoch;
		_recordingTransition = true;
		RefreshInputModeControls();
		try
		{
			if (mode == PatternInputMode.PlayOnly)
			{
				if (_recordingHandle is { } recording)
				{
					bool accepted = await ContinueRecordingAsOrdinaryAsync(recording);
					if (epoch != _recordingEpoch || _historyEnded) return;
					if (accepted) AcceptOrdinaryRecordingHandoff();
					else _message.Text = "Could not continue the current recording as ordinary playback.";
				}
				else if (_startOrdinaryPlayback is not null)
				{
					await _startOrdinaryPlayback();
					if (epoch == _recordingEpoch && !_historyEnded && _isSchedulingAutomaticRows?.Invoke() == true)
						_inputMode.Select(PatternInputMode.PlayOnly);
				}
			}
			else if (!wantsMoving && _recordingHandle is null && _inputMode.Mode == PatternInputMode.PlayOnly)
			{
				if (_stopOrdinaryPlayback is not null)
				{
					RecordingPause? pause = null;
					if (mode == PatternInputMode.Pause && _context.Rows.Count != 0)
					{
						var cursor = GetPlaybackCursor();
						pause = await _recordingTransport.PauseOrdinaryAsync(_workspace.Document,
							cursor.PatternId, cursor.SequenceId, cursor.SequenceEntryIndex);
					}
					if (epoch != _recordingEpoch || _historyEnded) return;
					if (pause is { } parked) FocusRecordingVisit(parked.Visit);
					else await _stopOrdinaryPlayback();
					if (epoch == _recordingEpoch && !_historyEnded) _inputMode.Select(mode);
				}
			}
			else if (!wantsMoving && _recordingHandle is { } active)
			{
				var pause = await _recordingTransport.PauseRecordingAsync(active);
				if (epoch != _recordingEpoch || _historyEnded) return;
				// Resolve any already admitted gesture which has acquired
				// conclusive evidence before the acknowledged pause.
				DrainMovingGestures();
				if (pause is { } parked)
				{
					_parkedRecordingHandle = active;
					FocusRecordingVisit(parked.Visit);
				}
				EndMovingSession(mode, preserveAdmitted: pause.HasValue
					|| _recordingTransport.GetRecordingHeadSnapshot(active).Availability == RecordingHeadAvailability.Terminal);
			}
			else if (_recordingHandle is { } handle)
			{
				bool accepted = await _recordingTransport.SetRecordingBackingAudibleAsync(handle,
					mode == PatternInputMode.PlayRecord);
				if (epoch == _recordingEpoch && accepted && !_historyEnded)
					_inputMode.Select(mode);
			}
			else if (_context.Rows.Count != 0)
			{
				// Preserve the admitted pre-pause input if its actual row
				// midpoint/successor/queue evidence is still pending. Only an
				// exceptional unresolved gesture delays a new generation.
				if (_pendingRecordingDrain is { } draining) await draining.Task;
				if (epoch != _recordingEpoch || _historyEnded) return;
				var cursor = GetPlaybackCursor();
				var result = await _recordingTransport.StartRecordingAsync(_workspace.Document,
					cursor.PatternId, cursor.PatternRow, cursor.SequenceId, cursor.SequenceEntryIndex,
					_traversal, mode == PatternInputMode.PlayRecord);
				if (epoch != _recordingEpoch || _historyEnded)
				{
					if (result is { } stale) await _recordingTransport.InvalidateRecordingAsync(stale);
					return;
				}
				if (result is { } started)
				{
					_recordingHandle = started;
					_parkedRecordingHandle = null;
					_correction = new(_workspace.Document);
					_inputMode.Select(mode);
					_cursor.SetPosition(_cursor.Row, _cursor.Channel, PatternCellField.Note);
					RefreshCursorVisuals();
					_recordingTimer.Start();
					ObserveRecording();
				}
				else _message.Text = "Recording could not acquire the selected row.";
			}
		}
		catch (Exception error)
		{
			if (epoch == _recordingEpoch && !_historyEnded)
				_message.Text = $"Recording transition failed: {error.Message}";
		}
		finally
		{
			if (epoch == _recordingEpoch)
			{
				_recordingTransition = false;
				SynchronizeOrdinaryPlayback();
				RefreshInputModeControls();
			}
		}
	}

	private async Task SelectTraversalAsync(RecordingTraversal traversal)
	{
		if (_historyEnded || TransportTransitionPending)
		{
			RefreshMovingControls();
			return;
		}
		if (_recordingHandle is { } handle && _recordingTransport is not null)
		{
			try
			{
				if (!await _recordingTransport.SetRecordingTraversalAsync(handle, traversal)
					|| _recordingHandle != handle) return;
			}
			catch (Exception error) { _message.Text = error.Message; return; }
		}
		_traversal = traversal;
		RefreshInputModeControls();
	}

	private bool HandleRecordingShortcut(KeyEventArgs e)
	{
		KeyModifiers modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control;
		if (e.Key == Key.Space && (e.KeyModifiers == modifier || e.KeyModifiers == (modifier | KeyModifiers.Shift)))
		{
			_ = SelectInputModeAsync(e.KeyModifiers == modifier ? PatternInputMode.PlayRecord : PatternInputMode.Record);
			e.Handled = true;
			return true;
		}
		if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.Shift)
		{
			var destination = !_inputMode.IsResting ? _inputMode.RestingMode
				: _inputMode.Mode == PatternInputMode.Pause ? PatternInputMode.Stop : PatternInputMode.Pause;
			_ = SelectInputModeAsync(destination);
			e.Handled = true;
			return true;
		}
		return false;
	}

	private void ObserveRecording()
	{
		if (_recordingTransport is null || _historyEnded) return;
		try
		{
			if (_recordingHandle is not { } handle)
			{
				if (_drainingRecordingHandle is not { } draining) return;
				DrainMovingGestures();
				DrainRecordingFallbacks();
				if (_movingGestures.Count == 0 && _recordingFallbacks.Count == 0)
					CompletePendingRecordingDrain();
				else if (_recordingTransport.GetRecordingHeadSnapshot(draining).Availability == RecordingHeadAvailability.Unavailable)
					CompletePendingRecordingDrain(discard: true);
				return;
			}
			DrainMovingGestures();
			DrainRecordingFallbacks();
			var head = _recordingTransport.GetRecordingHeadSnapshot(handle);
			if (head.Availability == RecordingHeadAvailability.Unavailable)
			{
				EndMovingSession(_inputMode.RestingMode);
				return;
			}
			if (head.Availability == RecordingHeadAvailability.Terminal && !_recordingTransition)
			{
				if (head.Termination?.Destination is { } destination && _context.IsSequence)
					FocusRecordingPosition(destination.PatternId, destination.Row,
						destination.SequenceId, destination.SequenceEntryIndex);
				else if (head.Termination?.Origin is { } origin) FocusRecordingVisit(origin);
				_parkedRecordingHandle = handle;
				EndMovingSession(_inputMode.RestingMode, preserveAdmitted:
					head.Termination?.Reason is not (RecordingHeadEndReason.IncompatibleRevision or RecordingHeadEndReason.Invalidated));
				return;
			}
			var presented = _recordingTransport.GetLatestRecordingPosition(handle);
			if (presented.Visit is not { } visit || presented.Availability != RecordingHeadAvailability.Active)
				return;
			if (_presentedRecordingVisit?.Ordinal == visit.Ordinal
				&& _presentedRecordingVisit?.RootInvocationId == visit.RootInvocationId)
				return;
			_presentedRecordingVisit = visit;
			RefreshScriptRecordingDisplays();
			_projectingRecording = true;
			try
			{
				SetPlaybackPosition(new(visit.PatternId, visit.Row, visit.SequenceId, visit.SequenceEntryIndex));
				if (visit.IsDataPattern) FocusRecordingVisit(visit, focus: false);
			}
			finally { _projectingRecording = false; }
		}
		catch (Exception error)
		{
			_message.Text = $"Recording observation failed: {error.Message}";
			RetireRecordingEditor();
		}
	}

	private void FocusRecordingVisit(RootRowVisit visit, bool focus = true)
		=> FocusRecordingPosition(visit.PatternId, visit.Row, visit.SequenceId, visit.SequenceEntryIndex, focus);

	private void FocusRecordingPosition(ObjectId pattern, int row, ObjectId? sequence, int? order, bool focus = true)
	{
		RevealRecordingPrefix(pattern, row, sequence, order);
		int display = _context.FindPlaybackDisplayRows(pattern, row, sequence, order).FirstOrDefault(-1);
		if (display < 0) return;
		int channel = Math.Min(_cursor.Channel, _context.GetRow(display).Pattern.ChannelCount - 1);
		bool hadFocus = _cellBorders.TryGetValue((_cursor.Row, _cursor.Channel), out var old)
			&& old.IsKeyboardFocusWithin;
		_cursor.SetPosition(display, channel, PatternCellField.Note);
		UpdateCurrentPatternControls();
		RefreshCursorVisuals();
		if (focus || hadFocus) FocusCursorCell();
		ScrollCursorIntoView();
	}

	private async Task RequestMouseRecordingJumpAsync(int row, int channel)
	{
		if (_recordingHandle is not { } handle || _recordingTransport is null) return;
		var target = _context.GetPlaybackCursor(row);
		// Channel selection stays on the currently presented row until a
		// real destination visit is presented.
		int currentChannel = Math.Min(channel, _context.GetRow(_cursor.Row).Pattern.ChannelCount - 1);
		_cursor.SetPosition(_cursor.Row, currentChannel, PatternCellField.Note);
		RefreshCursorVisuals();
		FocusCursorCell();
		if (_presentedRecordingVisit is { } presented && presented.PatternId == target.PatternId
			&& presented.Row == target.PatternRow && presented.SequenceEntryIndex == target.SequenceEntryIndex)
			return;
		if (row == _cursor.Row && _presentedRecordingVisit is null) return;
		try
		{
			if (!await _recordingTransport.RequestRecordingJumpAsync(handle, target.PatternId,
				target.PatternRow, target.SequenceEntryIndex) && _recordingHandle == handle)
				_message.Text = "Recording jump was not accepted.";
		}
		catch (Exception error) { _message.Text = error.Message; }
	}

	private void EndMovingSession(PatternInputMode rest, bool preserveAdmitted = false)
	{
		var previous = _recordingHandle;
		_recordingHandle = null;
		_presentedRecordingVisit = null;
		_recordingRevisionDirty = false;
		_inputMode.Select(rest);
		SetPlaybackPosition(null);
		// A presentation pass may have been suppressed while this editor
		// still owned the recording cursor. Reconcile after relinquishing
		// it, even if ordinary playback remains on the very same row.
		if (previous.HasValue) _invalidateOrdinaryPresentation?.Invoke();
		RefreshInputModeControls();
		if (preserveAdmitted && previous.HasValue
			&& (_movingGestures.Count != 0 || _recordingFallbacks.Count != 0))
		{
			_drainingRecordingHandle = previous;
			_pendingRecordingDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
			_recordingTimer.Start();
		}
		else CompletePendingRecordingDrain();
	}

	private void CompletePendingRecordingDrain(bool discard = false)
	{
		if (discard && _drainingRecordingHandle.HasValue && _movingGestures.Count != 0)
			_message.Text = "Unresolved pre-pause recording input was retired by a newer edit or unavailable context.";
		_movingGestures.Clear();
		_recordingFallbacks.Clear();
		_correction = null;
		_drainingRecordingHandle = null;
		if (!_recordingHandle.HasValue) _recordingTimer.Stop();
		var completion = _pendingRecordingDrain;
		_pendingRecordingDrain = null;
		completion?.TrySetResult();
	}

	private void RetirePendingDrainForIndependentEdit()
	{
		if (_drainingRecordingHandle.HasValue) CompletePendingRecordingDrain(discard: true);
	}

	internal async Task PrepareForRecordingEditorExitAsync()
	{
		if (_recordingHandle is not { } handle || _recordingTransport is null) return;
		long epoch = ++_recordingEpoch;
		_recordingTransition = true;
		try
		{
			bool continued = _inputMode.Mode == PatternInputMode.PlayRecord
				&& await _recordingTransport.DisarmRecordingAsync(handle, _traversal,
					standaloneCurrentPattern: _traversal == RecordingTraversal.PatternRepeat);
			if (epoch != _recordingEpoch || _historyEnded) return;
			if (continued)
			{
				AcceptOrdinaryRecordingHandoff();
				// Actual admitted input may still resolve to the next visit.
				// Wait before destroying the editor's correction/history.
				if (_pendingRecordingDrain is { } drain) await drain.Task;
			}
			else
			{
				await _recordingTransport.PauseRecordingAsync(handle);
				if (epoch != _recordingEpoch || _historyEnded) return;
				DrainMovingGestures();
				EndMovingSession(_inputMode.RestingMode, preserveAdmitted: true);
				if (_pendingRecordingDrain is { } drain) await drain.Task;
				// FIFO release before invalidation preserves the held note's
				// ordinary release rather than the invalidation Cut.
				foreach (var press in _recordingMidiPresses) press.Note.Release();
				await _recordingTransport.InvalidateRecordingAsync(handle);
			}
			if (epoch != _recordingEpoch || _historyEnded) return;
			foreach (var press in _recordingMidiPresses) press.Note.Release();
			_recordingMidiPresses.Clear();
			_parkedRecordingHandle = null;
		}
		finally
		{
			if (epoch == _recordingEpoch)
			{
				_recordingTransition = false;
				RefreshInputModeControls();
			}
		}
	}

	private void RetireRecordingEditor()
	{
		_recordingEpoch++;
		_recordingTransition = true;
		var handle = _recordingHandle ?? _drainingRecordingHandle ?? _parkedRecordingHandle;
		_parkedRecordingHandle = null;
		foreach (var press in _recordingMidiPresses) press.Note.CutOwnedArticulation();
		_recordingMidiPresses.Clear();
		EndMovingSession(_inputMode.RestingMode);
		_recordingTransition = false;
		RefreshInputModeControls();
		if (handle is { } owned && _recordingTransport is not null)
			_ = _recordingTransport.InvalidateRecordingAsync(owned);
	}

	private Task EnterMovingGestureAsync(PatternPitchedGesture gesture, PianoPreviewNoteOn? midi,
		NoteDisplacementAction? lifecycle = null)
	{
		if (_recordingTransport is null || _recordingHandle is not { } handle
			|| (uint)_cursor.Row >= (uint)_context.Rows.Count)
			return Task.CompletedTask;
		if (_movingGestures.Count >= MaximumPendingMovingGestures)
		{
			_message.Text = "Recording input backlog is full.";
			return Task.CompletedTask;
		}
		var decision = _recordingTransport.AdmitRecordingTarget(handle, gesture.Timestamp);
		var resolved = decision.ResolveFromEditor();
		var fallback = _context.GetPlaybackCursor(_cursor.Row);
		var cursor = _presentedRecordingVisit is { } presented
			? new PatternEditorPlaybackCursor(presented.PatternId, presented.Row,
				presented.SequenceId, presented.SequenceEntryIndex) : fallback;
		int channel = _cursor.Channel;
		int count = _context.GetRow(_cursor.Row).Pattern.ChannelCount;
		if (resolved.Visit is { IsDataPattern: true } visit
			&& _workspace.Document.TryGet(visit.PatternId, out var dest) && dest is DataPatternDefinition grid)
			count = grid.ChannelCount;
		var mask = _noteInputState.EditMask;
		ObjectId selected = _noteInputState.SourceId;
		if (!selected.IsNone && (!_workspace.Document.TryGet(selected, out var selectedObject)
			|| selectedObject is null || !PatternSourceCatalog.IsSoundSource(selectedObject.Kind)))
			selected = ObjectId.None;
		var offsets = lifecycle is null && _chordInputState.IsActive
			? _chordInputState.ToneOffsets.Where((_, i) => _chordInputState.EnabledTones[i]).ToArray()
			: new[] { 0 };
		if (lifecycle is null && _chordInputState.IsActive)
		{
			_chordInputState.SetRoot(gesture.RelativeSemitone);
			UpdateChordStatus();
		}
		List<MovingTone> tones = [];
		foreach (int offset in offsets)
		{
			if (channel >= count) break;
			double pitch = gesture.PitchMultiplier * Math.Pow(2, offset / 12.0);
			double volume = _inputAudition?.ReadChannelVolume(cursor, channel) ?? 1;
			var level = _velocity.Resolve(volume, gesture.MidiVelocity);
			ObjectId source = selected;
			if (source.IsNone)
				source = _inputAudition?.ReadChannelSource?.Invoke(cursor, channel) ?? ObjectId.None;
			if (source.IsNone)
				for (int previous = _cursor.Row; previous >= 0 && source.IsNone; previous--)
				{
					var mapped = _context.GetRow(previous);
					if (channel < mapped.Pattern.ChannelCount)
						source = mapped.Pattern.Grid[mapped.PatternRow, channel]?.EffectiveSourceSelectionId ?? ObjectId.None;
				}
			tones.Add(new(channel++, pitch, selected, source, level.Audition, level.Offered));
		}
		var admitted = new MovingGesture(decision, mask, tones.ToArray(), midi, fallback, lifecycle);
		// If no earlier gesture remains unresolved, the common conclusive
		// path commits score/ownership and queues exact Cuts before the new
		// onset. Only an unresolved timing/order race auditions first.
		if (resolved.Availability == RecordingTargetAvailability.Pending || _movingGestures.Count != 0
			|| (lifecycle.HasValue && resolved.Availability == RecordingTargetAvailability.NonEditable))
			foreach (var tone in admitted.Tones)
				StartMovingTone(admitted, tone, resolved);
		_movingGestures.Enqueue(admitted);
		DrainMovingGestures();
		return Task.CompletedTask;
	}

	private void StartMovingTone(MovingGesture gesture, MovingTone tone, RecordingTarget target)
	{
		if (_recordingTransport is null || (gesture.Mask & PatternEditMask.Note) == 0)
			return;
		if (gesture.Lifecycle is { } lifecycle)
		{
			if (tone.LifecycleAttempted) return;
			tone.LifecycleAttempted = true;
			if (!_recordingTransport.PerformRecordingLifecycle(gesture.Decision, tone.Channel, lifecycle))
				_message.Text = "Recording lifecycle audition was not admitted.";
			return;
		}
		if (gesture.Released || tone.Press is not null || tone.AudibleSource.IsNone)
			return;
		if (target.Availability is RecordingTargetAvailability.Editable or RecordingTargetAvailability.Pending)
		{
			StartPatternNote? existing = null;
			if (target.Visit is { } visit && _workspace.Document.TryGet(visit.PatternId, out var value)
				&& value is DataPatternDefinition pattern && (uint)visit.Row < (uint)pattern.RowCount
				&& (uint)tone.Channel < (uint)pattern.ChannelCount)
				existing = pattern.Grid[visit.Row, tone.Channel]?.Note as StartPatternNote;
			bool directBend = gesture.Midi is not null && existing?.Mixdown != true
				&& existing?.EventFilterDefinitionId is null
				&& _workspace.Document.TryGet(tone.AudibleSource, out var source)
				&& source?.Kind is SongObjectKind.Sample or SongObjectKind.FmSynth;
			tone.Press = _recordingTransport.StartPerformedRecordingNote(gesture.Decision, tone.Channel,
				new StartNoteCommand(tone.AudibleSource, tone.Pitch, existing?.PlaybackSpeedMultiplier ?? 1,
					existing?.Mixdown ?? false, tone.AuditionVolume)
					{ EventFilterDefinitionId = existing?.EventFilterDefinitionId }, !tone.SelectedSource.IsNone, directBend);
			if (tone.Press is { } press && gesture.Midi is { } midi)
			{
				if (_recordingMidiPresses.Count >= MaximumHeldVoices)
				{
					var retire = _recordingMidiPresses.FirstOrDefault(p => p.Released) ?? _recordingMidiPresses[0];
					retire.Note.CutOwnedArticulation();
					_recordingMidiPresses.Remove(retire);
				}
				_recordingMidiPresses.Add(new(midi.PressId, midi.MidiChannel, midi.BendFactor, press));
			}
		}
	}

	private void ConsiderRecordingFallback(MovingGesture gesture, MovingTone tone)
	{
		if (gesture.Lifecycle.HasValue || gesture.Released || tone.AudibleSource.IsNone) return;
		switch (tone.Press?.Status)
		{
			case RecordingPerformedNoteStatus.Started or RecordingPerformedNoteStatus.Released
				or RecordingPerformedNoteStatus.Retired:
				return;
			case RecordingPerformedNoteStatus.Pending:
				if (_recordingFallbacks.Count < MaximumHeldVoices)
					_recordingFallbacks.Add((gesture, tone));
				return;
		}
		_ = StartPatternVoiceAsync(gesture.Midi is not null,
			gesture.Midi?.PressId ?? PianoPreviewPlaybackController.AllocateVoiceId(),
			gesture.Midi?.MidiChannel, gesture.FallbackCursor,
			new StartNoteCommand(tone.AudibleSource, tone.Pitch, Volume: tone.AuditionVolume),
			gesture.Midi?.BendFactor ?? 1, gesture.Decision.IngressTimestamp, tone.Channel);
	}

	private void DrainRecordingFallbacks()
	{
		for (int i = _recordingFallbacks.Count - 1; i >= 0; i--)
		{
			var pending = _recordingFallbacks[i];
			if (!pending.Gesture.Released && pending.Tone.Press?.Status == RecordingPerformedNoteStatus.Pending)
				continue;
			_recordingFallbacks.RemoveAt(i);
			ConsiderRecordingFallback(pending.Gesture, pending.Tone);
		}
	}

	private void DrainMovingGestures()
	{
		if (_recordingTransport is null || _correction is not { } correction
			|| (_recordingHandle ?? _drainingRecordingHandle) is not { } handle)
			return;
		while (_movingGestures.TryPeek(out var gesture))
		{
			var target = gesture.Decision.ResolveFromEditor();
			if (target.Availability == RecordingTargetAvailability.Pending) break;
			_movingGestures.Dequeue();
			if (target.Availability != RecordingTargetAvailability.Editable || target.Visit is not { } visit
				|| !_workspace.Document.TryGet(visit.PatternId, out var obj) || obj is not DataPatternDefinition pattern
				|| (uint)visit.Row >= (uint)pattern.RowCount)
			{
				foreach (var tone in gesture.Tones)
					ConsiderRecordingFallback(gesture, tone);
				_message.Text = "Recording target is unavailable or noneditable; audition only.";
				continue;
			}
			List<RecordingCorrectionSession.Entry> entries = [];
			foreach (var tone in gesture.Tones)
			{
				if ((uint)tone.Channel >= (uint)pattern.ChannelCount) break;
				var prior = pattern.Grid[visit.Row, tone.Channel]?.Note as StartPatternNote;
				PatternNoteEntry note = gesture.Lifecycle switch
				{
					NoteDisplacementAction.Off => new PatternNoteOff(),
					NoteDisplacementAction.Cut => new PatternNoteCut(),
					_ => new StartPatternNote(prior?.SourceId ?? ObjectId.None,
						tone.Pitch, prior?.PlaybackSpeedMultiplier ?? 1, prior?.Mixdown ?? false,
						prior?.EventFilterDefinitionId),
				};
				entries.Add(new(tone.Channel, gesture.Mask,
					new(note, tone.SelectedSource, tone.OfferedVolume), tone.Press));
			}
			var plan = correction.Prepare(target, entries,
				v => _recordingTransport.GetNaturalRecordingPredecessor(handle, v));
			if (plan is null) continue;
			bool changed = false, applied;
			_applyingRecordingGesture = true;
			try
			{
				applied = EditPattern(() => correction.TryApply(_workspace, plan, out changed),
					EditorEditBoundary.Discrete);
			}
			finally { _applyingRecordingGesture = false; }
			if (!applied) continue;
			foreach (var move in plan.Moves) move.Performed?.MoveAuthoredVisit(move.To);
			foreach (var prior in plan.Supplanted) prior.CutSupplanted();
			if ((gesture.Mask & PatternEditMask.Note) != 0)
				foreach (var tone in gesture.Tones)
				{
					if ((uint)tone.Channel >= (uint)pattern.ChannelCount) break;
					if (_recordingHandle.HasValue) StartMovingTone(gesture, tone, target);
					if (tone.Press is { } press) correction.BindPerformed(visit, tone.Channel, press);
					ConsiderRecordingFallback(gesture, tone);
				}
			if (!changed) continue;
			foreach (var edit in plan.Changes)
				if (_workspace.Document.TryGet(edit.Cell.PatternId, out var affected)
					&& affected is DataPatternDefinition edited)
					RefreshUnderlyingCell(edited, edit.Cell.Row, edit.Cell.Channel);
			_changed($"Recorded note in {pattern.Name} row {visit.Row}.");
			if (_recordingHandle.HasValue)
			{
				_recordingRevisionDirty = true;
				_ = PublishMovingRevisionAsync();
			}
		}
	}

	private async Task PublishMovingRevisionAsync()
	{
		if (_publishingRecordingRevision || _recordingTransport is null) return;
		_publishingRecordingRevision = true;
		try
		{
			while (_recordingRevisionDirty && _recordingHandle is { } handle)
			{
				_recordingRevisionDirty = false;
				var publication = await _recordingTransport.PublishRecordingRevisionAsync(handle, _workspace.Document);
				if (_recordingHandle != handle) break;
				if (publication != RecordingRevisionPublication.Accepted)
					_message.Text = $"Recording revision: {publication}.";
			}
		}
		catch (Exception error) { _message.Text = $"Recording revision failed: {error.Message}"; }
		finally
		{
			_publishingRecordingRevision = false;
			if (_recordingRevisionDirty && _recordingHandle.HasValue) _ = PublishMovingRevisionAsync();
		}
	}

	private void ReleaseMovingMidiPress(uint press, bool cut = false)
	{
		foreach (var gesture in _movingGestures)
			if (gesture.Midi?.PressId == press) gesture.Released = true;
		foreach (var fallback in _recordingFallbacks)
			if (fallback.Gesture.Midi?.PressId == press) fallback.Gesture.Released = true;
		for (int i = _recordingMidiPresses.Count - 1; i >= 0; i--)
		{
			var owner = _recordingMidiPresses[i];
			if (owner.Press != press || owner.Released) continue;
			owner.Released = true;
			owner.Note.Release(cut);
		}
	}
}
