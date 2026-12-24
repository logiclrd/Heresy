using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

using Heresy.Core.Assets;
using Heresy.Playback;
using Heresy.Render.Samples;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.SampleEditing;
using Heresy.UserInterface.Views;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

public sealed class SampleEditorDialog : Window
{
	private readonly DocumentWorkspace _workspace;
	private readonly SampleDefinition _sample;
	private readonly PatternLiveAuditionActions? _liveAudition;
	private readonly Func<Task>? _stopAuditionAsync;
	internal readonly TextBox _name;
	internal readonly ComboBox _loopMode;
	internal readonly TextBox _regionStart;
	internal readonly TextBox _regionEnd;
	internal readonly TextBox _loopStart;
	internal readonly TextBox _loopEnd;
	private readonly TextBox _loopAssistantRadiusMs;
	private readonly TextBox _relativePath;
	private readonly TextBox _resolvedPath;
	internal readonly Button _relinkButton = new() { Content = "Relin_k..." };
	internal readonly Button _moveButton = new() { Content = "_Move..." };
	internal readonly Button _trimButton = new() { Content = "T_rim...", IsEnabled = false };
	internal readonly Button _convertButton = new() { Content = "_Convert...", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
	private bool _movePreservesSource;
	internal readonly Button _refreshHashButton = new() { Content = "Check & _Accept Updated File", IsEnabled = false };
	private readonly TextBlock _integrityStatus;
	private readonly TextBox _expectedHash;
	private readonly TextBox _actualHash;
	private readonly SampleWaveformControl _waveform;
	private readonly TextBlock _waveformSummary;
	private readonly TextBlock _message;
	internal readonly PianoPreviewPlaybackController _previewPlayback;
    internal PianoPreviewPlaybackController PreviewPlayback => _previewPlayback;
    internal PianoTestControl PianoTest => _pianoTest;
	private readonly PianoTestControl _pianoTest;
	private readonly SongDocument _sessionDocument;
	private readonly EditorHistorySession<SampleHistoryState> _history;
	internal readonly MenuItem _undo = new() { Header = "_Undo", IsEnabled = false };
	internal readonly MenuItem _redo = new() { Header = "_Redo", IsEnabled = false };
	internal readonly MenuItem _closeMenuItem = new() { Header = "_Close" };
	private bool _refreshingHistory;
	private bool _projectingLoop;
	private bool _closed;
	private enum EditTarget { Name, Loop, Region, Audio, Placement }
	private EditTarget _historyTarget;
	private sealed record SampleHistoryState(string Name, SampleLoop Loop, SampleRegion Region,
		SampleHistoryPayload Audio, string[] PlacementNames, EditTarget Target);
	private sealed class SampleHistoryComparer : IEqualityComparer<SampleHistoryState>
	{
		public bool Equals(SampleHistoryState? a, SampleHistoryState? b)
			=> ReferenceEquals(a, b) || (a is not null && b is not null
				&& a.Name == b.Name && a.Loop == b.Loop && a.Region == b.Region
				&& a.PlacementNames.SequenceEqual(b.PlacementNames)
				&& !a.Audio.CrossesPlacementBoundary(b.Audio)
				&& a.Audio.HasSameLinkedSourceEdit(b.Audio)
				&& SameAudio(a.Audio, b.Audio));
		public int GetHashCode(SampleHistoryState state) => state.Name.GetHashCode();
	}

	private static bool SameAudio(SampleHistoryPayload a, SampleHistoryPayload b)
		=> a.Encoding.Sha256 == b.Encoding.Sha256 && a.Pcm.HasSameAudio(b.Pcm);

	public SampleEditorDialog(
		DocumentWorkspace workspace,
		SampleDefinition sample,
		PatternLiveAuditionActions? liveAudition = null,
		Func<Task>? stopAuditionAsync = null,
		bool initialImport = false)
	{
		_workspace = workspace
			?? throw new ArgumentNullException(nameof(workspace));
		_sessionDocument = _workspace.Document;
		_liveAudition = liveAudition;
		_stopAuditionAsync = stopAuditionAsync;
		_sample = sample
			?? throw new ArgumentNullException(nameof(sample));

		Title = $"Sample — {sample.Name}";
		Width = 700;
		Height = 650;
		MinWidth = 560;
		MinHeight = 520;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		_name = new TextBox { Text = sample.Name };
		_regionStart = new TextBox { Text = sample.Region.StartFrame.ToString(CultureInfo.CurrentCulture) };
		_regionEnd = new TextBox { PlaceholderText = "Asset end", Text = sample.Region.EndFrameExclusive?.ToString(CultureInfo.CurrentCulture) ?? string.Empty };
		_loopMode =
			new ComboBox
			{
				ItemsSource = Enum.GetValues<SampleLoopMode>(),
				SelectedItem = sample.Loop.Mode,
			};
		_loopStart =
			new TextBox
			{
				Text = sample.Loop.StartFrame.ToString(CultureInfo.CurrentCulture),
			};
		_loopEnd =
			new TextBox
			{
				Text = sample.Loop.EndFrameExclusive.ToString(CultureInfo.CurrentCulture),
			};
		_loopAssistantRadiusMs =
			new TextBox
			{
				Text = "20",
				Width = 70,
			};

		_relativePath = ReadOnlyTextBox();
		_resolvedPath = ReadOnlyTextBox();
		_relinkButton.IsEnabled = !initialImport;
		_integrityStatus =
			new TextBlock
			{
				FontWeight = FontWeight.SemiBold,
			};
		_expectedHash = ReadOnlyTextBox();
		_actualHash = ReadOnlyTextBox();
		_waveform =
			new SampleWaveformControl
			{
				Height = 180,
				HorizontalAlignment = HorizontalAlignment.Stretch,
			};
		_waveform.RegionPreviewChanged += (_, _) => PreviewRegion(_waveform.Region);
		_waveform.RegionCommitted += (_, _) => CommitWaveformRegion(_waveform.Region);
		_waveform.LoopPreviewChanged +=
			(_, e) => PreviewWaveformLoop(e.Loop);
		_waveform.LoopCommitted +=
			(_, e) => CommitWaveformLoop(e.Loop);
		_waveformSummary =
			new TextBlock
			{
				TextWrapping = TextWrapping.Wrap,
			};
		_message =
			new TextBlock
			{
				TextWrapping = TextWrapping.Wrap,
			};

		_previewPlayback = new PianoPreviewPlaybackController(
			sample.Id, PianoPreviewPlaybackController.SampleVoiceIdBase,
			liveAudition, globalStop: stopAuditionAsync,
			onError: error => _message.Text = error,
			prepareSamplePreview: PrepareSamplePreview);
		_pianoTest = new PianoTestControl(
			_previewPlayback.HandleAsync,
			() => _previewPlayback.HasVoices,
			_previewPlayback.StopOwnVoicesAsync);

		_history = new(CaptureHistory, RestoreHistory, DispatcherEditorHistoryScheduler.Schedule,
			error => _message.Text = error.Message, new SampleHistoryComparer(),
			new EditorHistoryRevisionGuard<(SongDocument, uint)>(
				() => (_workspace.Document, _workspace.Document.DocumentRevision)));
		Closed += (_, _) =>
		{
			_closed = true;
			_history.Dispose();
			_ = _previewPlayback.CloseAsync();
		};
		_closeMenuItem.Click += (_, _) => Close();
		_undo.Click += (_, _) => ReplayHistory(false);
		_redo.Click += (_, _) => ReplayHistory(true);
		ToolTip.SetTip(_undo, ApplicationShortcutKeys.UndoHint);
		ToolTip.SetTip(_redo, ApplicationShortcutKeys.RedoHint);
		AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, RoutingStrategies.Tunnel);
		AddHandler(InputElement.KeyDownEvent, (_, e) => _waveform.UpdateHoverModifiers(e.KeyModifiers), RoutingStrategies.Tunnel, handledEventsToo: true);
		AddHandler(InputElement.KeyUpEvent, (_, e) => _waveform.UpdateHoverModifiers(e.KeyModifiers), RoutingStrategies.Tunnel, handledEventsToo: true);
		_name.LostFocus += (_, _) => CommitNameField();
		_regionStart.LostFocus += (_, _) => TryCommitRegionFields();
		_regionEnd.LostFocus += (_, _) => TryCommitRegionFields();
		_regionStart.TextChanged += (_, _) => RefreshHistoryActions();
		_regionEnd.TextChanged += (_, _) => RefreshHistoryActions();
		_loopStart.LostFocus += (_, _) => TryCommitLoopFields(editedBoundary: SampleLoopBoundary.Start);
		_loopEnd.LostFocus += (_, _) => TryCommitLoopFields(editedBoundary: SampleLoopBoundary.End);
		_name.TextChanged += (_, _) => RefreshHistoryActions();
		_loopStart.TextChanged += (_, _) => RefreshHistoryActions();
		_loopEnd.TextChanged += (_, _) => RefreshHistoryActions();
		_loopMode.SelectionChanged += (_, _) =>
		{
			// SelectionChanged is the commit boundary for both mouse and
			// keyboard selection, not loss of focus. Ignore projections
			// from history, waveform gestures and validation rollback.
			if (!_closed && !_refreshingHistory && !_projectingLoop
				&& _loopMode.SelectedItem is SampleLoopMode mode
				&& mode != _sample.Loop.Mode)
				TryCommitLoopFields();
			RefreshHistoryActions();
		};
		// The waveform may not take focus itself. Commit typed values
		// before it begins a gesture and overwrites its field projection.
		_waveform.AddHandler(InputElement.PointerPressedEvent, (_, e) => { if (!CommitPendingFields()) e.Handled = true; },
			RoutingStrategies.Tunnel);
		Closing += (_, e) =>
		{
			if (!CommitPendingFields()) e.Cancel = true;
		};

		Content = BuildContent();
		RefreshWaveform();
		RefreshDiagnostics();
		// Recheck when returning from an external file editor.
		Activated += (_, _) =>
		{
			if (_closed) return;
			if (IsFilesystemAsset) RefreshDiagnostics();
			else RefreshMoveButton();
		};
	}

	private void VerifyTarget()
	{
		if (!ReferenceEquals(_workspace.Document, _sessionDocument)
			|| !_sessionDocument.TryGet(_sample.Id, out SongObject? current)
			|| !ReferenceEquals(current, _sample))
			throw new InvalidOperationException("The Sample editor's target is no longer current.");
	}

	private IEnumerable<SongTreeObject> Placements(SongTreeFolder folder)
	{
		foreach (SongTreeNode child in folder.Children)
		{
			if (child is SongTreeObject obj && obj.ObjectId == _sample.Id) yield return obj;
			else if (child is SongTreeFolder nested)
				foreach (SongTreeObject placement in Placements(nested)) yield return placement;
		}
	}

	private SampleHistoryState CaptureHistory()
	{
		VerifyTarget();
		return new(_sample.Name, _sample.Loop, _sample.Region, SampleHistoryPayload.Capture(_sample, _workspace.FilePath),
			Placements(_sessionDocument.Root).Select(node => node.Name).ToArray(), _historyTarget);
	}

	private void RestoreHistory(SampleHistoryState state)
	{
		VerifyTarget();
		SongTreeObject[] placements = Placements(_sessionDocument.Root).ToArray();
		if (placements.Length != state.PlacementNames.Length)
			throw new InvalidOperationException("Sample tree placements changed outside this session.");
		var current = SampleHistoryPayload.Capture(_sample);
		if (current.CrossesPlacementBoundary(state.Audio))
		{
			_workspace.RestoreSamplePlacement(_sample, state.Audio, state.Name, state.Loop, state.PlacementNames, state.Region);
			_historyTarget = state.Target;
			return;
		}
		bool audioChanged = !SameAudio(current, state.Audio);
		bool affectsAudio = audioChanged || _sample.Loop != state.Loop || _sample.Region != state.Region;
		// Only restore the payload on a real encoding/audio change. Metadata
		// replay retains the current persisted asset location and marker.
		if (audioChanged || !current.HasSameLinkedSourceEdit(state.Audio))
			state.Audio.RestoreInto(_sample);
		_sample.Name = state.Name;
		_sample.Loop = state.Loop;
		_sample.Region = state.Region;
		for (int i = 0; i < placements.Length; i++) placements[i].Name = state.PlacementNames[i];
		_historyTarget = state.Target;
		_sessionDocument.MarkChanged(affectsAudio);
	}

	private bool EditHistory(EditTarget target, Action edit)
	{
		_historyTarget = target;
		try
		{
			return _history.Edit(EditorEditBoundary.Discrete, () =>
			{
				uint revision = _sessionDocument.DocumentRevision;
				edit();
				return revision != _sessionDocument.DocumentRevision;
			});
		}
		finally { RefreshHistoryActions(); }
	}

	private bool HasPendingFields()
		=> (_name.Text ?? string.Empty).Trim() != _sample.Name
			|| RegionFieldsPending()
			|| _loopMode.SelectedItem is not SampleLoopMode mode || mode != _sample.Loop.Mode
			|| !long.TryParse(_loopStart.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out long start)
			|| start != _sample.Loop.StartFrame
			|| !long.TryParse(_loopEnd.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out long end)
			|| end != _sample.Loop.EndFrameExclusive;

	private void RefreshHistoryActions()
	{
		bool pending = !_closed && HasPendingFields();
		_undo.IsEnabled = !_closed && (pending || _history.CanUndo);
		_redo.IsEnabled = !_closed && !pending && _history.CanRedo;
	}

	private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled) return;
		bool undo = ApplicationShortcutKeys.IsUndo(e);
		bool redo = ApplicationShortcutKeys.IsRedo(e);
		if (!undo && !redo) return;
		e.Handled = true;
		ReplayHistory(redo);
	}

	internal void ReplayHistory(bool redo)
	{
		if (_closed || _refreshingHistory) return;
		try
		{
			// Capture the visible text before committing a still-focused edit.
			// Replay may replace that text in the same command.
			TextBox[] fields = [_name, _regionStart, _regionEnd, _loopStart, _loopEnd, _relativePath,
				_resolvedPath, _expectedHash, _actualHash];
			var previousText = fields.ToDictionary(field => field, field => field.Text);
			TextBox? focusedField = fields.FirstOrDefault(field => field.IsFocused);

			// Finalize a valid focused edit and replay in the same action.
			// Invalid input is restored without moving the history cursor.
			uint audioRevision = _sessionDocument.AudioRevision;
			SampleHistoryPayload before = SampleHistoryPayload.Capture(_sample);
			if (!CommitPendingFields(restartPreview: false))
			{
				// Validation has already restored the last committed text.
				// This is an Undo of the draft, even though the authored
				// cursor did not move.
				foreach (TextBox field in fields)
					HistoryTextBoxCaret.MoveToEndIfChanged(field, previousText[field]);
				if (_sessionDocument.AudioRevision != audioRevision)
					_ = ReferenceEquals(before.Pcm, _sample.PcmData) ? UpdateOngoingNotesAsync() : RestartOngoingNotesAsync();
				return;
			}
			_refreshingHistory = true;
			if (!(redo ? _history.TryRedo() : _history.TryUndo()))
			{
				foreach (TextBox field in fields)
					HistoryTextBoxCaret.MoveToEndIfChanged(field, previousText[field]);
				if (_sessionDocument.AudioRevision != audioRevision)
					_ = ReferenceEquals(before.Pcm, _sample.PcmData) ? UpdateOngoingNotesAsync() : RestartOngoingNotesAsync();
				return;
			}
			_name.Text = _sample.Name;
			RefreshWaveform();
			// Historical replacement data is pending and diagnostics require
			// no old-file access. A metadata-only replay leaves diagnostics alone.
			var after = SampleHistoryPayload.Capture(_sample);
			bool placementChanged = before.CrossesPlacementBoundary(after);
			if (placementChanged || !SameAudio(before, after)) RefreshDiagnostics();
			Title = $"Sample — {_sample.Name}";
			if (focusedField is not null && previousText[focusedField] != focusedField.Text)
				focusedField.Focus();
			else if (_historyTarget == EditTarget.Name) _name.Focus();
			else if (_historyTarget == EditTarget.Loop) _loopStart.Focus();
			else if (_historyTarget == EditTarget.Region) _regionStart.Focus();
			else _name.Focus();
			foreach (TextBox field in fields)
				HistoryTextBoxCaret.MoveToEndIfChanged(field, previousText[field]);
			_message.Text = redo ? "Redid Sample edit" : "Undid Sample edit";
			if (placementChanged)
				AppendPlacementWarnings();
			if (_sessionDocument.AudioRevision != audioRevision)
					_ = ReferenceEquals(before.Pcm, _sample.PcmData) ? UpdateOngoingNotesAsync() : RestartOngoingNotesAsync();
		}
		catch (Exception ex) { _message.Text = ex.Message; }
		finally { _refreshingHistory = false; RefreshHistoryActions(); }
	}

	private Control BuildContent()
	{
		Grid form = new();
		form.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
		form.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));

		int row = 0;

		TextBlock waveformHeading =
			new()
			{
				Text = "Decoded waveform",
				FontSize = 18,
				FontWeight = FontWeight.SemiBold,
				Margin = new Thickness(0, 0, 0, 4),
			};
		AddFullWidth(form, ref row, waveformHeading);
		AddFullWidth(
			form,
			ref row,
			new Border
			{
				BorderBrush = Brushes.Gray,
				BorderThickness = new Thickness(1),
				Child = _waveform,
			});
		AddFullWidth(form, ref row, _waveformSummary);
		AddFullWidth(form, ref row, BuildAuditionArea());

		AddField(form, ref row, "Name", _name);
		AddField(form, ref row, "Sample start frame", _regionStart);
		AddField(form, ref row, "Sample end frame (exclusive)", _regionEnd);
		Button resetRegion = new() { Content = "Re_set Sample Region" };
		resetRegion.Click += (_, _) => { if (CommitPendingFields()) CommitWaveformRegion(default); };
		_trimButton.Click += async (_, _) => await TrimAsync();
		ToolTip.SetTip(_trimButton, "Remove PCM outside the Sample region. Keep all frames inside it, including any unreachable post-loop tail.");
		StackPanel regionActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
		regionActions.Children.Add(resetRegion);
		regionActions.Children.Add(_trimButton);
		AddField(form, ref row, string.Empty, regionActions);
		AddFullWidth(form, ref row, new TextBlock { Text = "Drag waveform: Sample region. Shift+drag: Loop region. Drag either boundary directly; Shift selects Loop when both match.", TextWrapping = TextWrapping.Wrap });
		AddField(form, ref row, "Loop mode", _loopMode);
		AddField(form, ref row, "Loop start frame", _loopStart);
		AddField(form, ref row, "Loop end frame (exclusive)", _loopEnd);

		Button findNaturalLoop =
			new()
			{
				Content = "_Find natural loop",
			};
		findNaturalLoop.Click +=
			(_, _) => FindNaturalLoop();

		StackPanel loopAssistant =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 6,
				VerticalAlignment = VerticalAlignment.Center,
			};
		loopAssistant.Children.Add(
			new TextBlock
			{
				Text = "Search ±",
				VerticalAlignment = VerticalAlignment.Center,
			});
		loopAssistant.Children.Add(_loopAssistantRadiusMs);
		loopAssistant.Children.Add(
			new TextBlock
			{
				Text = "ms",
				VerticalAlignment = VerticalAlignment.Center,
			});
		loopAssistant.Children.Add(findNaturalLoop);
		AddField(form, ref row, "Loop assistant", loopAssistant);

		TextBlock assetHeading =
			new()
			{
				Text = "Encoded storage",
				FontSize = 18,
				FontWeight = FontWeight.SemiBold,
				Margin = new Thickness(0, 14, 0, 2),
			};
		AddFullWidth(form, ref row, assetHeading);
		AddField(form, ref row, "Full path", _relativePath);
		AddField(form, ref row, "Storage", _resolvedPath);
		_relinkButton.Click += async (_, _) => await RelinkAsync();
		_moveButton.IsVisible = _workspace.CanMoveSample(_sample);
		_moveButton.Click += async (_, _) => await MoveAsync();
		_refreshHashButton.Click += (_, _) => RefreshHash();
		StackPanel storageButtons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
		storageButtons.Children.Add(_relinkButton);
		storageButtons.Children.Add(_moveButton);
		storageButtons.Children.Add(_refreshHashButton);
		AddField(form, ref row, string.Empty, storageButtons);
		_convertButton.Click += async (_, _) => await ConvertAsync();
		ToolTip.SetTip(_convertButton, "Re-encode the entire audio asset, preserving Sample and Loop coordinates.");
		AddField(form, ref row, string.Empty, _convertButton);
		AddField(form, ref row, "Integrity", _integrityStatus);
		AddField(form, ref row, "Expected SHA-256", _expectedHash);
		AddField(form, ref row, "Actual SHA-256", _actualHash);
		AddFullWidth(form, ref row, _message);

		Button close = new() { Content = "C_lose", IsCancel = true };
		close.Click += (_, _) => Close();

		StackPanel buttons =
			new()
			{
				Orientation = Orientation.Horizontal,
				HorizontalAlignment = HorizontalAlignment.Right,
				Spacing = 8,
			};
		buttons.Children.Add(close);

		Control body = DialogActionLayout.Create(
			new ScrollViewer
			{
				Content = form,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			},
			buttons,
			new Thickness(18));
		DockPanel layout = new();
		Menu menu = BuildMenu();
		DockPanel.SetDock(menu, Dock.Top);
		layout.Children.Add(menu);
		layout.Children.Add(body);
		return layout;
	}

	private Menu BuildMenu()
	{
		// As in MainWindow, the dialog's tunnel handler owns the shortcuts.
		// Do not register a second InputGesture for the same operation.
		return new Menu
		{
			ItemsSource = new object[]
			{
				new MenuItem { Header = "_File", ItemsSource = new object[] { _closeMenuItem } },
				new MenuItem { Header = "_Edit", ItemsSource = new object[] { _undo, _redo } },
			},
		};
	}

	private Control BuildAuditionArea() => _pianoTest;

	private SampleSound PrepareSamplePreview()
		=> new(_sample, new InMemorySampleDataProvider().GetSampleData(_sample));

	private Task UpdateOngoingNotesAsync()
		=> _sample.PcmData is null ? Task.CompletedTask
			: _previewPlayback.UpdateSampleSoundingAsync(PrepareSamplePreview());

	// Encoding replacement still follows the existing explicit restart path.
	private Task RestartOngoingNotesAsync()
		=> _previewPlayback.RestartSoundingAsync();

	internal bool CommitNameField()
	{
		if (_closed || _refreshingHistory) return true;
		try
		{
			string name = (_name.Text ?? string.Empty).Trim();
			if (name.Length == 0)
				throw new ArgumentException("Sample name must not be empty.");
			bool changed = name != _sample.Name && EditHistory(EditTarget.Name,
				() => SongTreeEditor.RenameObject(_workspace.Document, _sample.Id, name));
			_name.Text = _sample.Name;
			Title = $"Sample — {_sample.Name}";
			if (changed) _message.Text = "Sample name updated.";
			return true;
		}
		catch (Exception ex)
		{
			_name.Text = _sample.Name;
			_message.Text = ex.Message;
			return false;
		}
		finally { RefreshHistoryActions(); }
	}

	// Keep this entry point for the ordinary focus-loss boundary.
	internal void CommitLoopFields() => TryCommitLoopFields();

	private bool TryCommitLoopFields(bool restartPreview = true, SampleLoopBoundary? editedBoundary = null)
	{
		if (_closed || _refreshingHistory) return true;
		try
		{
			SampleLoop loop = ReadLoopFromFields(editedBoundary);
			bool changed = loop != _sample.Loop && EditHistory(EditTarget.Loop,
				() => SampleDocumentEditor.UpdateMetadata(_workspace, _sample, loop));
			ProjectCommittedLoop();
			if (changed)
			{
				_message.Text = "Sample loop updated.";
				if (restartPreview) _ = UpdateOngoingNotesAsync();
			}
			return true;
		}
		catch (Exception ex)
		{
			ProjectCommittedLoop();
			_message.Text = ex.Message;
			return false;
		}
		finally { RefreshHistoryActions(); }
	}

	private bool RegionFieldsPending()
		=> !long.TryParse(_regionStart.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out long start)
			|| start != _sample.Region.StartFrame
			|| (string.IsNullOrWhiteSpace(_regionEnd.Text)
				? _sample.Region.EndFrameExclusive.HasValue
				: !long.TryParse(_regionEnd.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out long end)
					|| end != _sample.Region.EndFrameExclusive);

	private SampleRegion ReadRegion()
	{
		if (!long.TryParse(_regionStart.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out long start))
			throw new ArgumentException("Sample frame positions must be integers.");
		long? end = null;
		if (!string.IsNullOrWhiteSpace(_regionEnd.Text))
		{
			if (!long.TryParse(_regionEnd.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out long parsed))
				throw new ArgumentException("Sample frame positions must be integers.");
			end = parsed;
		}
		return new SampleRegion(start, end);
	}

	private void PreviewRegion(SampleRegion region)
	{
		_regionStart.Text = region.StartFrame.ToString(CultureInfo.CurrentCulture);
		_regionEnd.Text = region.EndFrameExclusive?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
	}

	private void ProjectCommittedRegion()
	{
		_waveform.SetRegion(_sample.Region);
		_regionEnd.PlaceholderText = $"Asset end ({_sample.PcmData?.FrameCount ?? 0})";
		_trimButton.IsEnabled = CanTrim();
		_convertButton.IsEnabled = _sample.PcmData is { FrameCount: > 0 };
		PreviewRegion(_sample.Region);
		RefreshHistoryActions();
	}

	private bool TryCommitRegionFields(bool restartPreview = true)
	{
		if (_closed || _refreshingHistory || !RegionFieldsPending()) return true;
		try
		{
			SampleRegion region = ReadRegion();
			bool changed = EditHistory(EditTarget.Region,
				() => SampleDocumentEditor.UpdateRegion(_workspace, _sample, region));
			ProjectCommittedRegion();
			if (changed && restartPreview) _ = UpdateOngoingNotesAsync();
			return true;
		}
		catch (Exception ex)
		{
			ProjectCommittedRegion();
			_message.Text = ex.Message;
			return false;
		}
		finally { RefreshHistoryActions(); }
	}

	internal void CommitWaveformRegion(SampleRegion region)
	{
		if (_closed || _refreshingHistory) return;
		try
		{
			bool changed = EditHistory(EditTarget.Region,
				() => SampleDocumentEditor.UpdateRegion(_workspace, _sample, region));
			ProjectCommittedRegion();
			if (changed)
			{
				_message.Text = "Sample region updated.";
				_ = UpdateOngoingNotesAsync();
			}
		}
		catch (Exception ex)
		{
			ProjectCommittedRegion();
			_message.Text = ex.Message;
		}
	}

	private bool CanTrim()
	{
		if (_sample.PcmData is not SamplePcmData pcm) return false;
		var (start, end) = _sample.Region.Resolve(pcm.FrameCount);
		return start < end && (start != 0 || end != pcm.FrameCount);
	}

	private async Task TrimAsync()
	{
		if (_closed || !CommitPendingFields() || !CanTrim()) return;
		try
		{
			VerifyTarget();
			SamplePcmData pcm = _sample.PcmData!;
			SampleRegion region = _sample.Region;
			SampleLoop loop = _sample.Loop;
			uint revision = _sessionDocument.DocumentRevision;
			string? originalSong = _workspace.FilePath;
			bool songWillBeSaved = SampleAssetReplacement.RequiresSongSave(_sample);
			var originalAsset = _sample.Asset;
			var originalPending = _sample.PendingAsset;
			var (start, end) = region.Resolve(pcm.FrameCount);
			var output = _sample.DescribeTrimOutput();
			if (!output.CanRemoveFrames)
			{
				const string noOp = "No complete compressed audio frames can be safely removed. The retained frames are needed for the Sample region or decoder context.";
				_message.Text = noOp;
				await MessageBox.Show(this, noOp, "Trim Sample");
				return;
			}
			long leading = start - output.LeadingResidualFrames;
			long trailing = pcm.FrameCount - end - output.TrailingResidualFrames;
			bool residual = output.LeadingResidualFrames != 0 || output.TrailingResidualFrames != 0;
			string regionNotice = residual
				? $"The Sample region will retain its exact playback boundaries, leaving {output.LeadingResidualFrames:N0} leading and {output.TrailingResidualFrames:N0} trailing excluded PCM frames in the retained encoded audio. "
				: "The Sample region will reset to the whole new asset, ";
			string encodingNotice = output.PreservesSourceRepresentation
				? "The original sample representation will be preserved without requantization. "
				: "The retained decoded PCM will be stored exactly, without further quantization. ";
			string sizeNotice = output.SourceByteCount is long originalBytes
				? $"The original encoding is {originalBytes:N0} bytes."
					+ (output.ByteCount > originalBytes ? " The new encoding is larger. " : " ")
				: string.Empty;
			string link = _sample.Asset?.IsLinked == true
				? "\n\nThis Sample will become a song-owned copy; the original linked file will remain unchanged."
				: string.Empty;
			string message = $"Remove {leading:N0} leading and {trailing:N0} trailing PCM frames?\n\n"
				+ $"The retained {pcm.FrameCount - leading - trailing:N0} frames will be stored as {output.Format} ({output.ByteCount:N0} bytes). "
				+ encodingNotice + sizeNotice
				+ (output.Format.Contains("Layer III", StringComparison.Ordinal) ? "Native MP3 gapless metadata excludes required decoder-only context. " : string.Empty)
				+ regionNotice
				+ (residual ? "Loop boundaries will be rebased." : "and loop boundaries will be rebased.")
				+ (songWillBeSaved ? " The original file will be retired only if it is safe to do so." : string.Empty)
				+ link;
			void VerifyUnchanged()
			{
				VerifyTarget();
				if (_closed || _sessionDocument.DocumentRevision != revision || _workspace.FilePath != originalSong
					|| !ReferenceEquals(_sample.PcmData, pcm) || _sample.Region != region || _sample.Loop != loop
					|| _sample.Asset != originalAsset || !ReferenceEquals(_sample.PendingAsset, originalPending))
					throw new InvalidOperationException("Sample changed while confirming Trim. Try again.");
			}
			await ConfirmPhysicalOperationAsync("Trim", message, songWillBeSaved, originalSong, VerifyUnchanged, CommitTrim);

		}
		catch (Exception ex)
		{
			if (!_closed) await ReportTrimFailureAsync(ex);
		}
	}

	// Shared confirmation, untitled Save As and approved external-copy
	// policy for both physical operations. No publication before approval.
	private delegate bool CommitPhysical(out SampleReplacementResult result, out Exception? failure,
		string? savePath, JsonAssetPathMode? mode, IReadOnlySet<ObjectId>? approved);

	private async Task ConfirmPhysicalOperationAsync(string operation, string message, bool songWillBeSaved,
		string? originalSong, Action verifyUnchanged, CommitPhysical commit)
	{
		if (!await IrreversibleSampleOperationDialog.AskAsync(this, operation + " Sample", operation,
			message, songWillBeSaved) || _closed) return;
		verifyUnchanged();
		string? savePath = null;
		JsonAssetPathMode? mode = null;
		IReadOnlySet<ObjectId>? approved = null;
		if (songWillBeSaved && originalSong is null)
		{
			if (!StorageProvider.CanSave)
				throw new InvalidOperationException("This platform does not provide a save-file picker.");
			var selection = await SongSaveFilePicker.PickAsync(this, null, null);
			if (selection is null || _closed) return;
			verifyUnchanged();
			savePath = selection.Path;
			mode = SongSaveFilePicker.GetSelectedJsonMode(savePath, selection.SelectedFileType);
			if (SongDocumentStorage.IsJsonPath(savePath) && mode is null)
			{
				mode = await new JsonPathModeDialog(JsonAssetPathMode.Relative).ShowAuditionDialog<JsonAssetPathMode?>(this);
				if (mode is null || _closed) return;
				verifyUnchanged();
			}
			if (mode == JsonAssetPathMode.Relative)
			{
				var copies = SongDocumentStorage.GetExternalCopyCandidates(savePath, _sessionDocument)
					.Where(id => id != _sample.Id).ToHashSet();
				if (copies.Count > 0 && !await MessageBox.AskYesNo(this,
					$"{copies.Count} other Sample reference(s) must be copied into the local PCM directory. "
					+ "Their original files will remain unchanged. Proceed?", "Copy Sample files?")) return;
				approved = copies;
			}
		}
		if (_closed) return;
		verifyUnchanged();
		if (commit(out var result, out var failure, savePath, mode, approved))
		{
			if (result.RetainedOriginalPath is not null && !_closed)
				await new SampleRetentionNoticeDialog(this, result).ShowAuditionDialog(this);
		}
		else if (failure is not null && !_closed)
			await ReportPhysicalFailureAsync(operation, failure);
	}

	private async Task ConvertAsync()
	{
		if (_closed || !CommitPendingFields() || _sample.PcmData is not { FrameCount: > 0 }) return;
		try
		{
			VerifyTarget();
			var source = SampleHistoryPayload.Capture(_sample);
			var region = _sample.Region;
			var loop = _sample.Loop;
			var asset = _sample.Asset;
			var pending = _sample.PendingAsset;
			uint revision = _sessionDocument.DocumentRevision;
			string? originalSong = _workspace.FilePath;
			bool songWillBeSaved = SampleAssetReplacement.RequiresSongSave(_sample);
			void VerifyUnchanged()
			{
				VerifyTarget();
				if (_closed || _sessionDocument.DocumentRevision != revision || _workspace.FilePath != originalSong
					|| !ReferenceEquals(_sample.PcmData, source.Pcm) || _sample.Region != region || _sample.Loop != loop
					|| _sample.Asset != asset || !ReferenceEquals(_sample.PendingAsset, pending))
					throw new InvalidOperationException("Sample changed while preparing conversion. Try again.");
			}
			// Do not mix the original Test voices with candidate audition.
			await _previewPlayback.StopOwnVoicesAsync();
			VerifyUnchanged();
			var dialog = new SampleConversionDialog(_sample, source, _liveAudition, _stopAuditionAsync);
			using var candidate = await dialog.ShowAuditionDialog<SampleConversionCandidate?>(this);
			await dialog.StopAuditionAsync();
			if (candidate is null || _closed) return;
			VerifyUnchanged();
			if (candidate.IsIdenticalEncoding)
			{
				_message.Text = "The selected encoding is identical; no changes were made.";
				return;
			}
			string quality = candidate.IsBitExact
				? "The decoded PCM is bit-exact."
				: candidate.Option.IsLossy ? "The decoded PCM has changed due to lossy compression."
				: "The decoded PCM has changed due to integer quantization or clipping.";
			string size = candidate.ByteCount > source.Encoding.Bytes.Length ? " The new encoding is larger." : string.Empty;
			string link = asset?.IsLinked == true
				? "\n\nThis Sample will become a song-owned copy; the original linked file will remain unchanged."
				: string.Empty;
			string message = $"Convert all {source.Pcm.FrameCount:N0} frames to {candidate.Option.Format}?\n\n"
				+ $"Original: {source.Encoding.Bytes.Length:N0} bytes. Candidate: {candidate.ByteCount:N0} bytes "
				+ $"({candidate.ActualBitrate / 1000:N1} kb/s actual).{size}\n\n"
				+ quality + " Sample rate, channel order, Sample region and loop coordinates will remain unchanged."
				+ (songWillBeSaved ? " The original file will be retired only if it is safe to do so." : string.Empty)
				+ link;
			await ConfirmPhysicalOperationAsync("Convert", message, songWillBeSaved, originalSong, VerifyUnchanged,
				(out SampleReplacementResult result, out Exception? failure, string? path,
					JsonAssetPathMode? mode, IReadOnlySet<ObjectId>? approved) =>
					CommitConversion(candidate, out result, out failure, path, mode, approved));
		}
		catch (Exception ex)
		{
			if (!_closed) await ReportPhysicalFailureAsync("Convert", ex);
		}
	}

	private Task ReportTrimFailureAsync(Exception failure) => ReportPhysicalFailureAsync("Trim", failure);

	private async Task ReportPhysicalFailureAsync(string operation, Exception failure)
	{
		string diagnostic = $"{operation} failed: {failure.Message}";
		_message.Text = diagnostic;
		// The scrollable status text may be outside the visible area. A
		// failed irreversible command must give an owned acknowledgement.
		await MessageBox.Show(this, diagnostic, operation + " Sample");
	}

	internal bool CommitTrim(string? savePath = null, JsonAssetPathMode? mode = null)
		=> CommitTrim(out _, savePath, mode);

	internal bool CommitTrim(out SampleReplacementResult result, string? savePath = null,
		JsonAssetPathMode? mode = null, IReadOnlySet<ObjectId>? approved = null)
		=> CommitTrim(out result, out _, savePath, mode, approved);

	internal bool CommitTrim(out SampleReplacementResult result, out Exception? failure, string? savePath = null,
		JsonAssetPathMode? mode = null, IReadOnlySet<ObjectId>? approved = null)
	{
		result = new(false);
		failure = null;
		if (_closed || _refreshingHistory || !CommitPendingFields() || !CanTrim()) return false;
		return CommitPhysicalReplacement(() => SampleDocumentEditor.Trim(_workspace, _sample, savePath, mode, approved),
			"Trim", "trimmed", out result, out failure);
	}

	internal bool CommitConversion(SampleConversionCandidate candidate, out SampleReplacementResult result,
		out Exception? failure, string? savePath = null, JsonAssetPathMode? mode = null,
		IReadOnlySet<ObjectId>? approved = null)
	{
		result = new(false);
		failure = null;
		if (_closed || _refreshingHistory || !CommitPendingFields()) return false;
		return CommitPhysicalReplacement(() => SampleDocumentEditor.ConvertSample(_workspace, _sample, candidate, savePath, mode, approved),
			"Convert", "converted", out result, out failure);
	}

	private bool CommitPhysicalReplacement(Func<SampleReplacementResult> commit, string operation, string past,
		out SampleReplacementResult result, out Exception? failure)
	{
		result = new(false);
		failure = null;
		try
		{
			result = commit();
			if (!result.Committed) return false;
			_historyTarget = EditTarget.Audio;
			_history.ResetAfterIrreversibleCommit();
			RefreshWaveform();
			RefreshDiagnostics();
			RefreshHistoryActions();
			_message.Text = result.SongSaved
				? $"Sample {past} and song saved. Undo/Redo history cleared."
				: $"Sample {past}. Pending song save. Undo/Redo history cleared.";
			_ = RestartOngoingNotesAsync();
			return true;
		}
		catch (Exception ex)
		{
			failure = ex;
			_message.Text = $"{operation} failed: {ex.Message}";
			return false;
		}
	}

	private bool CommitPendingFields(bool restartPreview = true)
	{
		if (_closed || _refreshingHistory) return true;
		// Only commit fields that actually differ. A focus-only event must
		// not refresh history metadata or produce a spurious operation.
		bool nameOk = (_name.Text ?? string.Empty).Trim() == _sample.Name || CommitNameField();
		SampleLoopBoundary? boundary = _loopStart.IsFocused ? SampleLoopBoundary.Start
			: _loopEnd.IsFocused ? SampleLoopBoundary.End : null;
		bool loopOk = TryCommitLoopFields(restartPreview, boundary);
		bool regionOk = TryCommitRegionFields(restartPreview);
		return nameOk && loopOk && regionOk;
	}

	/// <summary>Start from the actual external asset directory, even if
	/// the file itself is missing. Walk up to an existing ancestor. For
	/// pending/embedded assets use the existing song storage directory.
	/// No directories are created merely to open a picker.</summary>
	internal string? GetAssetPickerStartDirectory()
	{
		if (_sample.Asset is ExternalAssetReference asset
			&& (asset.IsLinked || File.Exists(asset.FullPath)
				|| !HeresyModulePath.TrySplit(asset.FullPath, out _, out _)))
		{
			string? directory = Path.GetDirectoryName(asset.FullPath);
			while (!string.IsNullOrEmpty(directory))
			{
				if (Directory.Exists(directory))
					return directory;
				directory = Path.GetDirectoryName(directory);
			}
		}
		if (_workspace.FilePath is not string manifest)
			return null;
		string ownedDirectory = manifest + ".pcm";
		return SongDocumentStorage.IsJsonPath(manifest) && Directory.Exists(ownedDirectory)
			? ownedDirectory : Path.GetDirectoryName(manifest);
	}

	private async Task RelinkAsync()
	{
		using var suspension = MidiPreviewWindowContext.Suspend(this);
		if (!_relinkButton.IsEnabled || !CommitPendingFields()) return;
		if (!StorageProvider.CanOpen)
		{
			_message.Text = "This platform does not provide an open-file picker.";
			return;
		}

		IReadOnlyList<IStorageFile> files;
		try
		{
			string? directory = GetAssetPickerStartDirectory();
			IStorageFolder? folder = directory is not null
				? await StorageProvider.TryGetFolderFromPathAsync(new Uri(directory)) : null;
			if (_closed) return;
			files = await StorageProvider.OpenFilePickerAsync(
				new FilePickerOpenOptions
				{
					Title = "Relink sample asset",
					SuggestedStartLocation = folder,
					AllowMultiple = false,
					FileTypeFilter = new[] { SampleImportPicker.AudioFileType, FilePickerFileTypes.All },
				});
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
			return;
		}
		if (files.Count == 0)
			return;

		string? path = files[0].TryGetLocalPath();
		if (path is null)
		{
			_message.Text = "The selected file does not expose a local filesystem path.";
			return;
		}

		try
		{
			CommitRelink(path);
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private async Task MoveAsync()
	{
		if (OperatingSystem.IsWindows())
		{
			await MoveWithPreparedPickerAsync(PickWindowsMoveAsync, ShowMoveErrorAsync, ShowMoveSharedDestinationAsync, ConfirmUninspectableManifestsAsync);
			return;
		}
		if (!StorageProvider.CanSave)
		{
			_message.Text = "This platform does not provide a save-file picker.";
			return;
		}

		// Linux's portal returns the accepted path, not a separate
		// overwrite-confirmed bit. The owner accepts the short ambiguity
		// before first inspection; request the native overwrite prompt
		// and treat successful return as authority for that observation.
		if (OperatingSystem.IsLinux())
			await MoveWithNativeAuthorizationAsync((directory, name) => PickMovePathAsync(directory, name, true), ShowMoveErrorAsync, ShowMoveSharedDestinationAsync, ConfirmUninspectableManifestsAsync);
		else
			await MoveWithPickerAsync((directory, name) => PickMovePathAsync(directory, name, false),
				async destination => await new ConfirmDialog("Reuse existing Sample file",
					$"The existing file '{destination}' has exactly the retained encoded bytes. Use it without modifying it? The song will be saved.", "Reuse").ShowAuditionDialog<bool>(this), ShowMoveErrorAsync, ShowMoveSharedDestinationAsync, ConfirmUninspectableManifestsAsync);
	}

	private Task<bool> ConfirmUninspectableManifestsAsync(string message)
		=> MessageBox.AskOkCancel(this, message, "Cannot verify Sample references");

	private Task ShowMoveSharedDestinationAsync(string message)
	{
		if (OperatingSystem.IsWindows()) Console.WriteLine("Sample Move: displaying shared-destination notice.");
		return MessageBox.Show(this, message, "Shared Sample destination", MessageBoxIcon.Information);
	}

	private Task ShowMoveErrorAsync(string message)
		=> MessageBox.Show(this, message, "Cannot move Sample");

	private async Task<string?> PickMovePathAsync(string directory, string fileName, bool overwritePrompt)
	{
		using var suspension = MidiPreviewWindowContext.Suspend(this);
		IStorageFolder? folder = await StorageProvider.TryGetFolderFromPathAsync(new Uri(directory));
		string extension = Path.GetExtension(fileName);
		var file = await StorageProvider.SaveFilePickerWithResultAsync(new FilePickerSaveOptions
		{
			Title = "Move sample asset",
			SuggestedStartLocation = folder,
			SuggestedFileName = fileName,
			DefaultExtension = extension.TrimStart('.'),
			ShowOverwritePrompt = overwritePrompt,
			FileTypeChoices = new[] { new FilePickerFileType("Current encoded format") { Patterns = new[] { "*" + extension } } },
		});
		if (file.File is null) return null;
		return file.File.TryGetLocalPath()
			?? throw new InvalidOperationException("The selected destination does not expose a local filesystem path.");
	}

	[SupportedOSPlatform("windows")]
	private Task<PreparedSampleMove?> PickWindowsMoveAsync(string directory, string fileName,
		Func<string, bool, PreparedSampleMove> prepare)
	{
		var owner = TryGetPlatformHandle();
		if (owner is null || owner.Handle == IntPtr.Zero)
			throw new InvalidOperationException("The Sample editor has no native owner window.");
		string extension = Path.GetExtension(fileName);
		var result = WindowsNativeSaveDialog.Show(owner.Handle,
			new WindowsNativeSaveDialog.Options("Move sample asset", directory, fileName, extension,
				"Current encoded format", "*" + extension, "Move") { PreserveShellLinks = true },
			path => WindowsMoveDecision(prepare(path, true)));
		return Task.FromResult(result is null ? null
			: result.Decision.Token as PreparedSampleMove
				?? throw new InvalidOperationException("The native picker returned no prepared Sample Move."));
	}

	internal static NativeSaveDestinationDecision WindowsMoveDecision(PreparedSampleMove prepared)
		=> new(prepared.RequiresDestinationConfirmation, prepared);

	// Linux acceptance is the authorization; prepare exactly once after
	// the returned path. A distinct existing file does not need a second
	// Heresy prompt. No destructive replacement on unsupported platforms.
	internal Task<bool> MoveWithNativeAuthorizationAsync(Func<string, string, Task<string?>> pick,
		Func<string, Task>? reportError = null, Func<string, Task>? informSharedDestination = null,
		Func<string, Task<bool>>? confirmUninspectable = null)
		=> MoveWithPreparedPickerAsync(async (directory, name, prepare) =>
		{
			string? path = await pick(directory, name);
			return path is null ? null : prepare(path, true);
		}, reportError, informSharedDestination, confirmUninspectable);

	// Strict fallback for other providers and the existing headless tests.
	internal Task<bool> MoveWithPickerAsync(Func<string, string, Task<string?>> pick,
		Func<string, Task<bool>> confirm, Func<string, Task>? reportError = null,
		Func<string, Task>? informSharedDestination = null, Func<string, Task<bool>>? confirmUninspectable = null)
		=> MoveWithPreparedPickerAsync(async (directory, name, prepare) =>
		{
			string? path = await pick(directory, name);
			if (path is null) return null;
			var prepared = prepare(path, false);
			return !prepared.RequiresDestinationConfirmation || await confirm(prepared.Destination)
				? prepared : null;
		}, reportError, informSharedDestination, confirmUninspectable);

	// A successful picker returns the exact prepared capability whose
	// selection it authorized, or null on cancellation/refusal. All
	// providers share a single history/commit boundary. Validation can be
	// called inside the native modal loop, or after an async portal result.
	internal async Task<bool> MoveWithPreparedPickerAsync(
		Func<string, string, Func<string, bool, PreparedSampleMove>, Task<PreparedSampleMove?>> pick,
		Func<string, Task>? reportError = null, Func<string, Task>? informSharedDestination = null,
		Func<string, Task<bool>>? confirmUninspectable = null)
	{
		if (_closed || !_workspace.CanMoveSample(_sample) || !_moveButton.IsEnabled || !CommitPendingFields()) return false;
		// Capture the promise conveyed by the visible caption before
		// entering the picker. A later assessment may restrict retirement,
		// but must never upgrade a copy-only action to a deletion.
		bool preserveSource = _movePreservesSource;
		_moveButton.IsEnabled = false;
		try
		{
			VerifyTarget();
			string manifest = _workspace.FilePath!;
			var mode = _workspace.JsonPathMode;
			uint revision = _sessionDocument.DocumentRevision;
			var asset = _sample.Asset;
			var pending = _sample.PendingAsset;
			var pcm = _sample.PcmData;
			var encoding = SampleHistoryPayload.Capture(_sample).Encoding;
			void VerifySelectionContext()
			{
				if (_closed)
					throw new InvalidOperationException("The Sample editor has closed.");
				VerifyTarget();
				if (_workspace.FilePath != manifest || _workspace.JsonPathMode != mode
					|| _sessionDocument.DocumentRevision != revision || !ReferenceEquals(_sample.Asset, asset)
					|| !ReferenceEquals(_sample.PendingAsset, pending) || !ReferenceEquals(_sample.PcmData, pcm)
					|| !ReferenceEquals(SampleHistoryPayload.Capture(_sample).Encoding, encoding))
					throw new InvalidOperationException("The Sample or workspace changed while choosing or confirming a Move destination.");
			}

			string directory = GetAssetPickerStartDirectory() ?? Path.GetDirectoryName(manifest)!;
			string name = Path.GetFileName(asset?.FullPath ?? encoding.FileName);
			PreparedSampleMove? latestPrepared = null;
			var accepted = await pick(directory, name, (destination, allowOverwrite) =>
			{
				latestPrepared = null;
				VerifySelectionContext();
				return latestPrepared = _workspace.PrepareSampleMove(_sample, destination, allowOverwrite, preserveSource);
			});
			if (accepted is null || _closed) return false;
			VerifySelectionContext();
			if (!ReferenceEquals(accepted, latestPrepared))
				throw new InvalidOperationException("The picker did not return its most recently validated Move destination.");
			if (OperatingSystem.IsWindows())
				Console.WriteLine($"Sample Move: accepted='{accepted.Destination}', sharedAlias={accepted.DestinationThroughOwnedAlias}, noOp={accepted.IsNoOp}, noticeCallback={informSharedDestination is not null}.");
			if (!accepted.IsNoOp && !accepted.RestoresMissingFile && accepted.DestinationThroughOwnedAlias && informSharedDestination is not null)
			{
				await informSharedDestination($"The selected destination '{accepted.Destination}' passes through a symbolic link or reparse point inside the song's PCM directory. It will be treated as shared rather than exclusively owned by the song. A subsequent Move from this location will preserve the original file while that alias remains.");
				if (OperatingSystem.IsWindows()) Console.WriteLine("Sample Move: shared-destination notice completed.");
				VerifySelectionContext();
			}
			if (accepted.RetirementManifestFailures.Count != 0 || accepted.OverwriteManifestFailures.Count != 0)
			{
				if (confirmUninspectable is null || !await confirmUninspectable(
					FormatUninspectableManifestWarning(accepted.RetirementManifestFailures, accepted.OverwriteManifestFailures)))
					return false;
				VerifySelectionContext();
				accepted.AuthorizeUninspectableManifests();
			}
			SampleMoveOutcome outcome = default;
			bool completed = accepted.RestoresMissingFile
				? _workspace.MoveSample(accepted, reuseConfirmed: true, out outcome)
				: EditHistory(EditTarget.Placement, () => _workspace.MoveSample(accepted, reuseConfirmed: true, out outcome));
			if (!completed)
			{
				_message.Text = "Sample is already at the selected location.";
				return false;
			}
			RefreshDiagnostics();
			ShowMoveOutcome(outcome);
			return true;
		}
		catch (Exception ex)
		{
			string message = SampleHistoryPersistence.DescribeMoveFailure(ex, _sample.Id);
			_message.Text = message;
			if (!_closed && reportError is not null)
				await reportError(message);
			return false;
		}
		finally { _moveButton.IsEnabled = true; RefreshMoveButton(); }
	}

	// Presentation only: the original operation-specific failure lists remain
	// separate on the prepared Move and define its authorization scope.
	internal static string FormatUninspectableManifestWarning(
		IReadOnlyList<SampleManifestInspectionFailure> retirement,
		IReadOnlyList<SampleManifestInspectionFailure> overwrite)
	{
		bool removes = retirement.Count != 0;
		bool replaces = overwrite.Count != 0;
		string action = removes && replaces ? "removing the original filename and overwriting the destination"
			: removes ? "removing the original filename" : "overwriting the destination";
		var entries = retirement.Concat(overwrite)
			.GroupBy(failure => failure.Path, StringComparer.Ordinal)
			.OrderBy(group => group.Key, StringComparer.Ordinal)
			.Select(group =>
			{
				bool source = retirement.Any(failure => string.Equals(failure.Path, group.Key, StringComparison.Ordinal));
				bool destination = overwrite.Any(failure => string.Equals(failure.Path, group.Key, StringComparison.Ordinal));
				string scope = removes && replaces && source != destination
					? source ? " (original filename)" : " (destination)" : "";
				return group.Key + scope + ": " + string.Join("; ",
					group.Select(failure => failure.Diagnostic).Distinct(StringComparer.Ordinal));
			});
		string message = $"Before {action}, Heresy needs to check other songs, but these files could not be inspected:\n\n"
			+ string.Join("\n", entries);
		if (removes)
			message += "\n\nIf other songs reference the original filename, those references will become broken.";
		if (replaces)
			message += "\n\nOther songs referencing the destination may no longer load their Samples correctly.";
		return message + "\n\nProceed anyway?";
	}

	// Headless qualification uses the strict non-confirming entry point.
	internal bool CommitMove(string path)
	{
		if (_closed || !CommitPendingFields()) return false;
		VerifyTarget();
		SampleMoveOutcome outcome = default;
		// A successful filesystem-only recovery leaves history unchanged.
		if (!EditHistory(EditTarget.Placement, () => _workspace.MoveSample(_sample, path, out outcome))
			&& !outcome.RestoredMissingFile)
			return false;
		RefreshDiagnostics();
		ShowMoveOutcome(outcome);
		return true;
	}

	internal string? MoveStatusForTesting => _message.Text;

	private void ShowMoveOutcome(SampleMoveOutcome outcome)
	{
		_message.Text = outcome.RestoredMissingFile ? "Missing Sample file restored from retained encoding."
			: outcome.PathOnly ? "Sample path updated and song saved. Both file names preserved."
			: outcome.SourceRemoved
			? "Sample moved and song saved."
			: outcome.RetirementDeferred
				? "Sample placed and song saved. Original removal may be deferred."
				: outcome.ReusedExisting
					? "Existing Sample file reused and song saved. Original not retired."
					: "A copy was made of the sample. Song saved.";
		AppendPlacementWarnings();
	}

	private void AppendPlacementWarnings()
	{
		if (_workspace.LastPlacementWarnings.Count != 0)
			_message.Text += " " + string.Join(" ", _workspace.LastPlacementWarnings.Select(
				warning => $"Original '{warning.OriginalPath}': {warning.Diagnostic}"));
	}

	internal void CommitRelink(string path)
	{
		if (_closed || !CommitPendingFields()) return;
		if (!EditHistory(EditTarget.Audio, () => SampleDocumentEditor.Relink(_workspace, _sample, path))) return;
		RefreshWaveform();
		RefreshDiagnostics();
		_message.Text = _sample.Asset?.IsLinked == true
			? "Replacement external Sample linked and decoded."
			: "Replacement sample imported into the song and decoded.";
		_ = RestartOngoingNotesAsync();
	}

	private void RefreshHash()
	{
		try
		{
			if (!CommitPendingFields()) return;
			RefreshDiagnostics();
			if (!_refreshHashButton.IsEnabled) return;
			if (!EditHistory(EditTarget.Audio, () => SampleDocumentEditor.RefreshHash(_workspace, _sample))) return;
			RefreshWaveform();
			RefreshDiagnostics();
			_message.Text = "The persisted encoding was reloaded into memory and accepted.";
			_ = RestartOngoingNotesAsync();
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private SampleLoop ReadLoopFromFields(SampleLoopBoundary? editedBoundary = null)
	{
		if (!long.TryParse(
			_loopStart.Text,
			NumberStyles.Integer,
			CultureInfo.CurrentCulture,
			out long loopStart)
			|| !long.TryParse(
				_loopEnd.Text,
				NumberStyles.Integer,
				CultureInfo.CurrentCulture,
				out long loopEnd))
		{
			throw new ArgumentException(
				"Loop frame positions must be integers.");
		}

		SampleLoopMode loopMode =
			_loopMode.SelectedItem is SampleLoopMode selectedMode
				? selectedMode
				: SampleLoopMode.None;
		// An untouched empty inactive range has no valid active mode.
		// Enabling looping on it starts with the entire decoded sample.
		if (_sample.Loop.Mode == SampleLoopMode.None && loopMode != SampleLoopMode.None
			&& loopStart == 0 && loopEnd == 0
			&& _sample.Loop.StartFrame == 0 && _sample.Loop.EndFrameExclusive == 0
			&& _sample.PcmData is { FrameCount: > 0 } pcm)
			loopEnd = pcm.FrameCount;
		// A typed endpoint is authoritative. Push the opposite endpoint
		// only as far as necessary to keep a legal interval. Negative
		// inputs and active ranges outside PCM remain validation errors.
		if (loopStart < 0 || loopEnd < 0)
			throw new ArgumentException("Loop frame positions must not be negative.");
		bool startChanged = loopStart != _sample.Loop.StartFrame;
		bool endChanged = loopEnd != _sample.Loop.EndFrameExclusive;
		// Zero is the only end position that cannot be pushed back by
		// one frame. Explicitly editing the exclusive end to zero clears
		// the range and disables looping in the same history operation.
		// An untouched zero end must not prevent setting a positive start.
		if (loopEnd == 0 && (loopStart == 0
			|| (endChanged && (editedBoundary == SampleLoopBoundary.End
				|| (editedBoundary is null && !startChanged)))))
			return new SampleLoop(SampleLoopMode.None, 0, 0);
		// Stored inactive ranges may be empty (notably the initial 0..0).
		// Merely focusing a field or replaying such a range must not author
		// a new loop. But an actual endpoint edit always uses the exclusive
		// end convention, even while the loop mode is None.
		if (loopEnd <= loopStart
			&& (startChanged || endChanged || loopMode != SampleLoopMode.None))
		{
			// The fallback handles explicit commit boundaries without a
			// focused endpoint (e.g. a menu action after focus moved).
			if (editedBoundary is null && startChanged != endChanged)
				editedBoundary = startChanged ? SampleLoopBoundary.Start : SampleLoopBoundary.End;
			switch (editedBoundary)
			{
				case SampleLoopBoundary.Start:
					loopEnd = checked(loopStart + 1);
					break;
				case SampleLoopBoundary.End:
					loopStart = loopEnd - 1;
					break;
			}
		}
		return new SampleLoop(loopMode, loopStart, loopEnd);
	}

	private void FindNaturalLoop()
	{
		try
		{
			if (!CommitPendingFields()) return;
			SamplePcmData pcm =
				_sample.PcmData
					?? throw new InvalidOperationException(
						"The sample has no decoded PCM to analyze.");
			SampleLoop loop =
				ReadLoopFromFields();

			if (!double.TryParse(
				_loopAssistantRadiusMs.Text,
				NumberStyles.Float,
				CultureInfo.CurrentCulture,
				out double radiusMs)
				|| !(radiusMs > 0.0)
				|| !double.IsFinite(radiusMs))
			{
				throw new ArgumentException(
					"Loop assistant search radius must be a finite number greater than zero.");
			}

			double radiusFramesExact =
				radiusMs
					* pcm.SampleRate
					/ 1000.0;
			if (radiusFramesExact > long.MaxValue)
			{
				throw new ArgumentOutOfRangeException(
					nameof(radiusMs),
					"Loop assistant search radius is too large.");
			}

			long radiusFrames =
				Math.Max(
					1,
					(long)Math.Round(
						radiusFramesExact,
						MidpointRounding.AwayFromZero));
			SampleLoopAssistantResult result =
				SampleLoopAssistant.Find(
					pcm,
					loop,
					radiusFrames);

			bool changed = EditHistory(EditTarget.Loop,
				() => SampleDocumentEditor.UpdateMetadata(_workspace, _sample, result.SuggestedLoop));
			ProjectCommittedLoop();
			if (changed) _ = UpdateOngoingNotesAsync();

			string radiusDescription =
				$"±{radiusMs:0.###} ms ({radiusFrames} frames)";
			if (!result.Changed)
			{
				_message.Text =
					$"The current loop is already the best candidate within {radiusDescription}.";
				return;
			}

			string improvement;
			if (double.IsFinite(result.OriginalScore)
				&& result.OriginalScore > 0.0
				&& double.IsFinite(result.SuggestedScore))
			{
				double percent =
					Math.Clamp(
						(1.0
							- (result.SuggestedScore
								/ result.OriginalScore))
							* 100.0,
						0.0,
						100.0);
				improvement =
					$" Estimated discontinuity reduced by {percent:0.#}%.";
			}
			else if (!double.IsFinite(result.OriginalScore)
				&& double.IsFinite(result.SuggestedScore))
			{
				improvement =
					" Found a finite seam where the original candidate contained non-finite PCM.";
			}
			else
			{
				improvement = string.Empty;
			}

			_message.Text =
				$"Loop updated: frames {result.SuggestedLoop.StartFrame}..{result.SuggestedLoop.EndFrameExclusive} within {radiusDescription}.{improvement}";
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private void RefreshWaveform()
	{
		_waveform.SetPcmData(_sample.PcmData);
		ProjectCommittedRegion();
		ProjectCommittedLoop();

		if (_sample.PcmData is not SamplePcmData pcm)
		{
			_waveform.Height = 120;
			_waveformSummary.Text =
				"No decoded PCM is available for this sample.";
			return;
		}

		_waveform.Height =
			Math.Clamp(
				pcm.ChannelCount * 72.0,
				140.0,
				360.0);

		double durationSeconds =
			pcm.FrameCount / (double)pcm.SampleRate;
		_waveformSummary.Text =
			$"{pcm.ChannelCount} channel{(pcm.ChannelCount == 1 ? string.Empty : "s")} · "
			+ $"{pcm.SampleRate} Hz · "
			+ $"{pcm.FrameCount} frame{(pcm.FrameCount == 1 ? string.Empty : "s")} · "
			+ $"{durationSeconds:0.###} s";
	}

	private void ProjectCommittedLoop()
	{
		_projectingLoop = true;
		try
		{
			_waveform.SetLoop(_sample.Loop);
			_loopMode.SelectedItem = _sample.Loop.Mode;
			PreviewWaveformLoop(_sample.Loop);
		}
		finally
		{
			_projectingLoop = false;
			RefreshHistoryActions();
		}
	}

	private void PreviewWaveformLoop(
		SampleLoop loop)
	{
		_loopStart.Text =
			loop.StartFrame.ToString(
				CultureInfo.CurrentCulture);
		_loopEnd.Text =
			loop.EndFrameExclusive.ToString(
				CultureInfo.CurrentCulture);
	}

	internal async void CommitWaveformLoop(SampleLoop loop)
	{
		if (_closed || _refreshingHistory) return;
		try
		{
			if (!CommitNameField()) return;
			bool changed = EditHistory(EditTarget.Loop, () => SampleDocumentEditor.UpdateMetadata(_workspace, _sample, loop));
			ProjectCommittedLoop();
			_message.Text =
				$"Loop range updated to frames {loop.StartFrame}..{loop.EndFrameExclusive}.";
			if (changed)
				await UpdateOngoingNotesAsync();
		}
		catch (Exception ex)
		{
			ProjectCommittedLoop();
			_message.Text = ex.Message;
		}
	}

	private bool IsFilesystemAsset => _sample.Asset is ExternalAssetReference asset
		&& (asset.IsLinked || !HeresyModulePath.TrySplit(asset.FullPath, out _, out _));

	private void RefreshMoveButton()
	{
		_moveButton.IsVisible = _workspace.CanMoveSample(_sample);
		if (!_moveButton.IsVisible)
			return;
		_movePreservesSource = !_workspace.CanRetireMoveSource(_sample, out string diagnostic);
		_moveButton.Content = _movePreservesSource ? "_Move (make copy)..." : "_Move...";
		ToolTip.SetTip(_moveButton, diagnostic);
	}

	internal void RefreshDiagnostics()
	{
		RefreshMoveButton();
		_refreshHashButton.IsEnabled = false;
		_relativePath.Text =
			_sample.Asset?.FullPath
				?? "(pending save into current song)";
		_expectedHash.Text =
			_sample.Asset?.Sha256
				?? _sample.PendingAsset?.Sha256
				?? "(not recorded)";

		try
		{
			ExternalAssetCheck check =
				SampleDocumentEditor.CheckAsset(_workspace, _sample);
			if (_sample.Asset?.IsLinked == true)
			{
				_resolvedPath.Text = "Linked external file";
			}
			else if (_sample.Asset is ExternalAssetReference asset
				&& HeresyModulePath.TrySplit(
					asset.FullPath,
					out string archivePath,
					out string entryPath))
			{
				_resolvedPath.Text = $"{archivePath} → {entryPath}";
			}
			else
			{
				_resolvedPath.Text = "Filesystem";
			}
			_actualHash.Text = check.ActualSha256 ?? "(unavailable)";
			_refreshHashButton.IsEnabled = IsFilesystemAsset && check.Status == ExternalAssetStatus.HashMismatch;
			_integrityStatus.Text = check.Status switch
			{
				ExternalAssetStatus.Pending => "Pending — encoded bytes are owned in memory until the song is saved",
				ExternalAssetStatus.Match => "OK — persisted encoding matches recorded SHA-256",
				ExternalAssetStatus.Missing => "Missing — referenced file was not found",
				ExternalAssetStatus.Unhashed => "Unhashed — file exists but no SHA-256 is recorded",
				ExternalAssetStatus.HashMismatch => "Changed — file content differs from recorded SHA-256",
				_ => check.Status.ToString(),
			};
		}
		catch (Exception ex)
		{
			_resolvedPath.Text = "(unavailable)";
			_actualHash.Text = "(unavailable)";
			_integrityStatus.Text = "Unavailable";
			_message.Text = ex.Message;
		}
	}

	private static TextBox ReadOnlyTextBox()
		=> new()
		{
			IsReadOnly = true,
			TextWrapping = TextWrapping.Wrap,
		};

	private static void AddField(
		Grid grid,
		ref int row,
		string label,
		Control control)
	{
		grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
		TextBlock labelBlock =
			new()
			{
				Text = label,
				Margin = new Thickness(0, 5, 12, 5),
				VerticalAlignment = VerticalAlignment.Center,
			};
		Grid.SetRow(labelBlock, row);
		Grid.SetColumn(labelBlock, 0);
		grid.Children.Add(labelBlock);

		control.Margin = new Thickness(0, 3);
		Grid.SetRow(control, row);
		Grid.SetColumn(control, 1);
		grid.Children.Add(control);
		row++;
	}

	private static void AddFullWidth(
		Grid grid,
		ref int row,
		Control control)
	{
		grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
		Grid.SetRow(control, row);
		Grid.SetColumn(control, 0);
		Grid.SetColumnSpan(control, 2);
		grid.Children.Add(control);
		row++;
	}
}
