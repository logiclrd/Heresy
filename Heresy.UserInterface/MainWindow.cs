using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Controls.Templates;
using Avalonia.Styling;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Diagnostics;
using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.File;
using Heresy.Render.Realtime;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Exporting;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Styling;
using Heresy.UserInterface.ViewModels;
using Heresy.UserInterface.Views;

namespace Heresy.UserInterface;

public sealed class MainWindow : Window
{
	private static readonly FilePickerFileType SongFileType =
		new("Heresy song")
		{
			Patterns = new[] { "*.hm", "*.hm.json" },
		};

	private static readonly FilePickerFileType FlacRenderFileType =
		new("FLAC audio")
		{
			Patterns = new[] { "*.flac" },
		};

	private static readonly FilePickerFileType Mp3RenderFileType =
		new("MP3 audio")
		{
			Patterns = new[] { "*.mp3" },
		};

	private static readonly FilePickerFileType WaveRenderFileType =
		new("WAV audio (16-bit PCM)")
		{
			Patterns = new[] { "*.wav" },
		};

	private static readonly FilePickerFileType Wave8RenderFileType =
		new("WAV audio (8-bit PCM)")
		{
			Patterns = new[] { "*.wav" },
		};

	private static readonly FilePickerFileType Wave24RenderFileType =
		new("WAV audio (24-bit PCM)")
		{
			Patterns = new[] { "*.wav" },
		};

	private static readonly FilePickerFileType Wave32RenderFileType =
		new("WAV audio (32-bit PCM)")
		{
			Patterns = new[] { "*.wav" },
		};

	internal readonly DocumentWorkspace _workspace;
	private readonly ISongPlaybackTransport? _playbackTransport;
	private readonly SongExportService _exportService;
	private readonly AudioOutputSettings _audioOutputSettings;
	private readonly MidiDeviceService? _midi;
	private readonly MidiPreviewRouter _midiPreview;
	private readonly IPlaybackPositionTransport? _playbackPositionTransport;
	private readonly PlaybackPresentationReconciler _playbackPresentation;
	private SongDocument? _presentationEditorDocument;
	private readonly IPlaybackRuntimeDiagnosticsTransport?
		_runtimeDiagnosticsTransport;
	private readonly IPlaybackAudioHealthTransport? _audioHealthTransport;
	private readonly IPlaybackSnapshotTransport? _playbackSnapshotTransport;
	private SongDocument? _observedDocument;
	private PlaybackSnapshotInfo _playbackSnapshot;
	private long _lastPlaybackSnapshotGeneration = -1;
	internal readonly TextBlock _playbackSnapshotIndicator = new()
	{
		IsVisible = false,
		VerticalAlignment = VerticalAlignment.Center,
		Margin = new Thickness(12, 0),
	};
	private readonly TextBlock _underrunIndicator = new()
	{
		IsVisible = false,
		VerticalAlignment = VerticalAlignment.Center,
		Margin = new Thickness(12, 0),
	};
	private long _lastAudioHealthSessionId = -1;
	private readonly Button _diagnosticsButton =
		new() { Content = "Warnings", IsVisible = false };
	private readonly List<string> _runtimeDiagnosticMessages = [];
	private Window? _runtimeDiagnosticsWindow;
	private ListBox? _runtimeDiagnosticsList;
	private bool _windowClosed;
	private long _editorNavigationEpoch;
	private long _patternOpenRequest;
	internal readonly DocumentCompilationWarmup _compilationWarmup = new();
	private uint _observedPreparationRevision;
	internal readonly PreparationStatusIndicator _preparationIndicator = new();
	internal readonly DispatcherTimer _preparationTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
	private const int MaximumVisibleRuntimeDiagnostics = 500;
	private readonly UserInterfaceConfiguration _uiConfiguration = new();
	private readonly Dictionary<SongTreeSection, TreeView> _trees = [];
	internal readonly TextBlock _status;
	internal readonly ContentControl _mainContent = new();
	private readonly OutputScopeDockHost _scopeHost;
	private MenuItem? _scopeMenuItem;
	private MenuItem? _playbackMenuItem;
	private Ellipse? _audioActivityDot;
	private readonly IAudioOutputActivity? _audioActivity;
	private static readonly IBrush IdleAudioBrush = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
	private static readonly IBrush ActiveAudioLightBrush = new SolidColorBrush(Color.FromRgb(0, 0x80, 0));
	private static readonly IBrush ActiveAudioDarkBrush = new SolidColorBrush(Color.FromRgb(0, 0xC0, 0));
	private MenuItem? _undoSongMenuItem;
	private MenuItem? _redoSongMenuItem;
	private Control? _documentView;

	private SongTreeItemViewModel? _selectedItem;
	private TreeView? _selectedTree;
	private SongTreeItemViewModel? _dragCandidate;
	private Point _dragStart;
	private bool _dragInProgress;
	private TreeView? _dragTree;
	private IPointer? _dragPointer;
	private bool _startingTreeCapture;
	private SongTreeNode? _draggingNode;
	private Point _dragPosition;
	private SongTreeDropPlan? _pendingTreeDrop;
	private readonly Dictionary<TreeView, List<(SongTreeItemViewModel Item, Border Marker)>>
		_treeRowTargets = [];
	private readonly Dictionary<TreeView, Border> _treeRootTargets = [];
	private readonly Dictionary<Border, Border> _dropOverlays = [];
	private readonly DispatcherTimer _dragAutoScrollTimer =
		new() { Interval = TimeSpan.FromMilliseconds(16) };
	private DateTimeOffset _dragAutoScrollLastTick;
	private Border? _dropHighlight;
	private SongTreeDropPlacement? _dropHighlightPlacement;
	private bool _closeApproved;
	private bool _closePromptInProgress;
	private bool _scriptSourcePromptInProgress;
	private bool _recordingExitPending;
	private Action? _recordingExitContinuation;
	private CancellationTokenSource? _exportCancellation;
	private bool _renderAudioPending;
	private bool _renamePromptInProgress;
	private bool _deletePromptInProgress;
	private TextPromptDialog? _activeRenamePrompt;

	// Inspect existing window state without permitting raw field replacement.
	internal MenuItem? UndoSongMenuItemForTesting => _undoSongMenuItem;
	internal MenuItem? RedoSongMenuItemForTesting => _redoSongMenuItem;
	internal Control? DocumentViewForTesting => _documentView;
	internal TextPromptDialog? ActiveRenamePromptForTesting => _activeRenamePrompt;
	internal TreeView GetTreeForTesting(SongTreeSection section) => _trees[section];
	internal IEnumerable<SongTreeSection> TreeSectionsForTesting => _trees.Keys;
	internal SongTreeItemViewModel? DragCandidateForTesting => _dragCandidate;
	internal TreeView? DragTreeForTesting => _dragTree;
	internal bool DragInProgressForTesting => _dragInProgress;
	internal IPointer? DragPointerForTesting => _dragPointer;
	internal Point DragPositionForTesting => _dragPosition;

	// Deliberately install a fixture editor without the normal navigation,
	// history, or pending-edit preflight. Tests drive those paths separately.
	internal void SetEditorContentForTesting(Control editor)
	{
		_presentationEditorDocument = _workspace.Document;
		BindPatternPresentation(editor);
		_mainContent.Content = editor;
	}

	public MainWindow()
		: this(new DocumentWorkspace(), null, null) { }

	public MainWindow(
		ISongPlaybackTransport playbackTransport)
		: this(new DocumentWorkspace(), playbackTransport, null) { }

	public MainWindow(
		ISongPlaybackTransport playbackTransport,
		AudioOutputSettings settings,
		AudioOutputWaveformCapture? scopeCapture = null,
		MidiDeviceService? midi = null)
		: this(new DocumentWorkspace(), playbackTransport, null,
			settings, scopeCapture, midi) { }

	public MainWindow(
		ISongPlaybackTransport playbackTransport,
		SongExportService exportService)
		: this(
			new DocumentWorkspace(),
			playbackTransport,
			exportService)
	{
	}

	internal MainWindow(
		DocumentWorkspace workspace)
		: this(workspace, null, null) { }

	internal MainWindow(
		DocumentWorkspace workspace,
		ISongPlaybackTransport? playbackTransport)
		: this(workspace, playbackTransport, null) { }

	internal MainWindow(
		DocumentWorkspace workspace,
		ISongPlaybackTransport? playbackTransport,
		SongExportService? exportService,
		AudioOutputSettings? audioOutputSettings = null,
		AudioOutputWaveformCapture? scopeCapture = null,
		MidiDeviceService? midi = null)
	{
		Ui1Diagnostics.Initialize();
		_playbackPresentation = new(ReconcilePlaybackPresentation);
		_scopeHost = new OutputScopeDockHost(_mainContent,
			scopeCapture ?? new AudioOutputWaveformCapture());
		_dragAutoScrollTimer.Tick += (_, _) => TickTreeDragAutoScroll();
		_scopeHost.ScopeVisibilityChanged += (_, _) =>
		{
			if (_scopeMenuItem is not null)
				_scopeMenuItem.IsChecked = _scopeHost.ScopeVisible;
		};
		_workspace = workspace
			?? throw new ArgumentNullException(nameof(workspace));
		_workspace.SharedAudioObjectCommitted += OnSharedAudioObjectCommitted;
		_workspace.SavedBaselineEstablished += OnSavedBaselineEstablished;
		_playbackTransport = playbackTransport;
		_audioActivity = playbackTransport as IAudioOutputActivity;
		_audioOutputSettings = audioOutputSettings ?? new AudioOutputSettings();
		_midi = midi;
		_midiPreview = new MidiPreviewRouter(midi);
		MidiPreviewWindowContext.Register(this, _midiPreview);
		_exportService = exportService ??
			new SongExportService(new OfflineSongRenderPlanFactory(
				() => _audioOutputSettings.Current));
		_playbackPositionTransport =
			playbackTransport as IPlaybackPositionTransport;
		_runtimeDiagnosticsTransport =
			playbackTransport as IPlaybackRuntimeDiagnosticsTransport;
		_audioHealthTransport =
			playbackTransport as IPlaybackAudioHealthTransport;
		_playbackSnapshotTransport =
			playbackTransport as IPlaybackSnapshotTransport;
		if (_playbackSnapshotTransport is not null)
		{
			_playbackSnapshot = _playbackSnapshotTransport.CurrentPlaybackSnapshot;
			_lastPlaybackSnapshotGeneration = _playbackSnapshot.Generation;
			_playbackSnapshotTransport.PlaybackSnapshotChanged +=
				OnPlaybackSnapshotChanged;
		}
		if (_audioHealthTransport is not null)
			_audioHealthTransport.AudioHealthChanged += OnAudioHealthChanged;
		if (_runtimeDiagnosticsTransport is not null)
			_runtimeDiagnosticsTransport.RuntimeDiagnostics +=
				OnRuntimeDiagnostics;
		_diagnosticsButton.Click += (_, _) => ShowRuntimeDiagnostics();
		if (_playbackPositionTransport is not null)
		{
			_playbackPositionTransport.PlaybackPresentationInvalidated +=
				OnPlaybackPresentationInvalidated;
		}

		// Resolve the compiled Avalonia resource rather than a filesystem path;
		// the same multi-resolution ICO is used by the Windows native apphost.
		Icon = new WindowIcon(AssetLoader.Open(
			new Uri("avares://Heresy.UserInterface/Images/Icon.ico")));

		Width = 1200;
		Height = 760;
		MinWidth = 760;
		MinHeight = 480;

		_status =
			new TextBlock
			{
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
			};

		Content = BuildShell();
		if (_audioActivity is not null) _audioActivity.IsActiveChanged += OnAudioActivityChanged;
		ActualThemeVariantChanged += OnAudioActivityThemeChanged;
		UpdateAudioActivityIndicator();
		_preparationTimer.Tick += (_, _) => UpdatePreparationIndicator();
		Opened += (_, _) =>
		{
			UpdatePreparationIndicator();
			_preparationTimer.Start();
		};
		// Tree activation must run before TreeViewItem's class handlers.
		// Script shortcuts also precede the global File menu gesture.
		// Each command has a narrowly scoped source/selection gate.
		AddHandler(
			InputElement.KeyDownEvent,
			OnNavigationAndScriptShortcutPreviewKeyDown,
			RoutingStrategies.Tunnel);
		Closing += OnClosing;
		Closed += (_, _) =>
		{
			_windowClosed = true;
			_playbackPresentation.Close();
			_midiPreview.Dispose();
			if (_audioActivity is not null) _audioActivity.IsActiveChanged -= OnAudioActivityChanged;
			ActualThemeVariantChanged -= OnAudioActivityThemeChanged;
			_preparationTimer.Stop();
			_preparationIndicator.Reset();
			_compilationWarmup.Cancel();
			CancelTreeDrag();
			_exportCancellation?.Cancel();
			if (_runtimeDiagnosticsTransport is not null)
				_runtimeDiagnosticsTransport.RuntimeDiagnostics -=
					OnRuntimeDiagnostics;
			if (_audioHealthTransport is not null)
				_audioHealthTransport.AudioHealthChanged -= OnAudioHealthChanged;
			if (_playbackSnapshotTransport is not null)
				_playbackSnapshotTransport.PlaybackSnapshotChanged -=
					OnPlaybackSnapshotChanged;
			if (_observedDocument is not null)
				_observedDocument.Changed -= OnDocumentChanged;
			_workspace.SharedAudioObjectCommitted -= OnSharedAudioObjectCommitted;
			_workspace.SavedBaselineEstablished -= OnSavedBaselineEstablished;
			_runtimeDiagnosticsWindow?.Close();
			_scopeHost.Shutdown();
			if (_playbackPositionTransport is not null)
			{
				_playbackPositionTransport.PlaybackPresentationInvalidated -=
					OnPlaybackPresentationInvalidated;
			}
			_playbackTransport?.Dispose();
		};
		RefreshDocumentView("New song");
	}

	private Control BuildShell()
	{
		DockPanel root = new();

		Menu menu = BuildMenu();
		DockPanel.SetDock(menu, Dock.Top);
		root.Children.Add(menu);

		Border statusBar =
			new()
			{
				BorderThickness = new Thickness(0, 1, 0, 0),
				BorderBrush = Brushes.Gray,
				Padding = new Thickness(10, 5),
				Child = new DockPanel
				{
					MinHeight = ClassicCompilationProgressBar.OuterHeight,
					Children =
					{
						_preparationIndicator.StatusLabel,
						_playbackSnapshotIndicator,
						_underrunIndicator,
						_diagnosticsButton,
						_status,
					},
				},
			};
		DockPanel.SetDock(_preparationIndicator.StatusLabel, Dock.Right);
		DockPanel.SetDock(_playbackSnapshotIndicator, Dock.Right);
		DockPanel.SetDock(_underrunIndicator, Dock.Right);
		DockPanel.SetDock(_diagnosticsButton, Dock.Right);
		DockPanel.SetDock(statusBar, Dock.Bottom);
		root.Children.Add(statusBar);

		// The bar occupies its own full-window-width row above the status
		// bar. When hidden, DockPanel gives all its space back to the host.
		DockPanel.SetDock(_preparationIndicator, Dock.Bottom);
		root.Children.Add(_preparationIndicator);

		_documentView = BuildDocumentView();
		_preparationIndicator.PropertyChanged += (_, e) =>
		{
			if (e.Property == Visual.IsVisibleProperty
				&& _documentView is DocumentPaneGrid panes)
				panes.ReservedBottomHeight = _preparationIndicator.IsVisible
					? ClassicCompilationProgressBar.OuterHeight : 0;
		};
		_mainContent.Content = _documentView;
		root.Children.Add(_scopeHost);
		return root;
	}

	private Control BuildDocumentView()
	{
		DocumentPaneGrid body = new();
		// Four equal tracks accommodate two half-width top panes and
		// four quarter-width bottom panes in a single grid.
		for (int column = 0; column < DocumentPaneLayout.ColumnCount; column++)
		{
			body.ColumnDefinitions.Add(
				new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
		}
		body.RowDefinitions.Add(
			new RowDefinition(new GridLength(1, GridUnitType.Star)));
		body.RowDefinitions.Add(
			new RowDefinition(new GridLength(1, GridUnitType.Star)));

		foreach (DocumentPanePosition pane in DocumentPaneLayout.Panes)
		{
			AddSectionPane(body, pane.Section, pane.Row, pane.Column,
				pane.ColumnSpan);
		}
		return body;
	}

	private void AddSectionPane(
		Grid body,
		SongTreeSection section,
		int row,
		int column,
		int columnSpan)
	{
		SongObjectTree tree = new() { Background = Brushes.Transparent, Focusable = true, IsTabStop = true };
		tree.AccessKeyAction = () => FocusDocumentTree(tree);
		tree.KeyDown += (_, e) =>
		{
			if (_dragInProgress && e.Key == Key.Escape)
			{
				CancelTreeDrag();
				e.Handled = true;
			}
		};
		_trees.Add(section, tree);
		_treeRowTargets.Add(tree, []);
		tree.AddHandler(InputElement.PointerMovedEvent,
			(_, e) => OnCapturedTreePointerMoved(tree, e),
			RoutingStrategies.Bubble, handledEventsToo: true);
		tree.AddHandler(InputElement.PointerReleasedEvent,
			(_, e) => OnCapturedTreePointerReleased(tree, e),
			RoutingStrategies.Bubble, handledEventsToo: true);
		tree.PointerCaptureLost += (_, _) =>
		{
			// Capturing the tree may notify a formerly captured child.
			// Ignore that bubbled notification while capture is ours.
			if (_dragInProgress
				&& !_startingTreeCapture
				&& ReferenceEquals(_dragTree, tree)
				&& !ReferenceEquals(_dragPointer?.Captured, tree))
				CancelTreeDrag();
		};
		tree.SelectionChanged += (_, _) =>
		{
			if (tree.SelectedItem is TreeViewItem treeItem
				&& treeItem.Tag is SongTreeItemViewModel item)
			{
				SelectTreeItem(item, tree);
			}
		};

		Label title =
			new()
			{
				Target = tree,
				Content = section switch
				{
					SongTreeSection.Sequences => "_Sequences",
					SongTreeSection.Patterns => "_Patterns",
					SongTreeSection.Samples => "P_atches",
					SongTreeSection.Filters => "F_ilters",
					SongTreeSection.Envelopes => "E_nvelopes",
					SongTreeSection.Instruments => "Instr_uments",
					_ => SongTreeSections.GetName(section),
				},
				IsHitTestVisible = false,
				Padding = new Thickness(0),
				FontSize = 17,
				FontWeight = FontWeight.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
			};

		// An always-accessible root target also works when the tree fills
		// the pane; hover the section heading to move an item out of a folder.
		Grid rootDropLayer = new();
		rootDropLayer.Children.Add(title);
		Border rootGuide = new()
		{
			IsHitTestVisible = false,
			BorderBrush = Brushes.DodgerBlue,
		};
		rootDropLayer.Children.Add(rootGuide);
		Border rootDropTarget = new()
		{
			Child = rootDropLayer,
			Background = Brushes.Transparent,
			Padding = new Thickness(3, 1),
		};
		ToolTip.SetTip(rootDropTarget,
			"Drop an item here to move it to this section's root");
		_treeRootTargets.Add(tree, rootDropTarget);
		_dropOverlays.Add(rootDropTarget, rootGuide);

		Button newFolder = new() { Content = "+ Folder" };
		newFolder.Click += async (_, _) => await CreateFolderAsync(section);

		WrapPanel actions =
			new()
			{
				Orientation = Orientation.Horizontal,
				HorizontalAlignment = HorizontalAlignment.Stretch,
			};
		if (section == SongTreeSection.Sequences)
		{
			Button newSequence = new() { Content = "+ Sequence" };
			newSequence.Click += async (_, _) => await CreateSequenceAsync();
			actions.Children.Add(newSequence);

			Button newScriptSequence = new() { Content = "+ Script" };
			newScriptSequence.Click += async (_, _) =>
				await CreateScriptSequenceAsync();
			actions.Children.Add(newScriptSequence);
		}
		if (section == SongTreeSection.Patterns)
		{
			Button newPattern = new() { Content = "+ Pattern" };
			newPattern.Click += async (_, _) => await CreatePatternAsync();
			actions.Children.Add(newPattern);

			Button newScriptPattern = new() { Content = "+ Script" };
			newScriptPattern.Click += async (_, _) =>
				await CreateScriptPatternAsync();
			actions.Children.Add(newScriptPattern);
		}
		if (section == SongTreeSection.Instruments)
		{
			Button newInstrument = new() { Content = "+ Instrument" };
			newInstrument.Click += async (_, _) => await CreateInstrumentAsync();
			actions.Children.Add(newInstrument);
			Button newScriptInstrument = new() { Content = "+ Script" };
			newScriptInstrument.Click += async (_, _) =>
				await CreateScriptInstrumentAsync();
			actions.Children.Add(newScriptInstrument);
		}
		if (section == SongTreeSection.Filters)
		{
			Button newFilter = new() { Content = "+ Filter" };
			newFilter.Click += async (_, _) => await CreateFilterAsync();
			actions.Children.Add(newFilter);
		}
		if (section == SongTreeSection.Envelopes)
		{
			Button newEnvelope = new() { Content = "+ Envelope" };
			newEnvelope.Click += async (_, _) => await CreateEnvelopeAsync();
			actions.Children.Add(newEnvelope);
			Button newScriptEnvelope = new() { Content = "+ Script" };
			newScriptEnvelope.Click += async (_, _) =>
				await CreateScriptEnvelopeAsync();
			actions.Children.Add(newScriptEnvelope);
		}
		if (section == SongTreeSection.Samples)
		{
			Button newFmSynth = new() { Content = "+ Synth" };
			newFmSynth.Click += async (_, _) => await CreateFmSynthAsync();
			actions.Children.Add(newFmSynth);

			Button importFmSynth = new() { Content = "+ Import Synths" };
			importFmSynth.Click += async (_, _) => await ImportFmSynthsAsync();
			actions.Children.Add(importFmSynth);

			Button import = new() { Content = "+ Import Audio" };
			import.Click += async (_, _) => await ImportSamplesAsync();
			actions.Children.Add(import);
		}
		actions.Children.Add(newFolder);

		// A quarter-width Patches pane can have several import/create
		// actions. Put them below the title and wrap instead of clipping
		// or forcing the document tree wider than its grid column.
		foreach (Control action in actions.Children)
			action.Margin = new Thickness(2, 1);
		StackPanel header =
			new()
			{
				Margin = new Thickness(8, 6),
				Spacing = 3,
			};
		header.Children.Add(rootDropTarget);
		header.Children.Add(actions);

		Grid pane = new();
		pane.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
		pane.RowDefinitions.Add(
			new RowDefinition(new GridLength(1, GridUnitType.Star)));
		Grid.SetRow(header, 0);
		pane.Children.Add(header);
		Grid.SetRow(tree, 1);
		pane.Children.Add(tree);

		Border border =
			new()
			{
				BorderThickness = new Thickness(1),
				BorderBrush = Brushes.Gray,
				Margin = new Thickness(4),
				Child = pane,
			};
		Grid.SetRow(border, row);
		Grid.SetColumn(border, column);
		Grid.SetColumnSpan(border, columnSpan);
		body.Children.Add(border);
	}

	private Menu BuildMenu()
	{
		MenuItem newItem =
			new()
			{
				Header = "_New",
				InputGesture = ApplicationShortcutKeys.Gesture(Key.N),
			};
		newItem.Click += async (_, _) => await NewDocumentAsync();

		MenuItem openItem =
			new()
			{
				Header = "_Open...",
				InputGesture = ApplicationShortcutKeys.Gesture(Key.O),
			};
		openItem.Click += async (_, _) => await OpenDocumentAsync();

		MenuItem saveItem =
			new()
			{
				Header = "_Save",
				InputGesture = ApplicationShortcutKeys.Gesture(Key.S),
			};
		saveItem.Click += async (_, _) => await SaveDocumentAsync();

		MenuItem saveAsItem = new() { Header = "Save _As..." };
		saveAsItem.Click += async (_, _) =>
		{
			Console.Error.WriteLine("Song Save As: menu Click.");
			await SaveDocumentAsAsync();
		};

		MenuItem renderItem = new() { Header = "_Render Audio..." };
		renderItem.Click += async (_, _) => await RenderAudioAsync();

		MenuItem exitItem =
			new()
			{
				Header = "E_xit",
				InputGesture = ApplicationShortcutKeys.Gesture(Key.Q),
			};
		exitItem.Click += (_, _) => Close();

		MenuItem file =
			new()
			{
				Header = "_File",
				ItemsSource = new object[]
				{
					newItem,
					openItem,
					new Separator(),
					saveItem,
					saveAsItem,
					new Separator(),
					renderItem,
					new Separator(),
					exitItem,
				},
			};

		MenuItem undoImport = new()
		{
			Header = "_Undo",
			IsEnabled = false,
		};
		undoImport.Click += (_, _) => ReplayActiveHistory(redo: false);
		ToolTip.SetTip(undoImport,
			$"{ApplicationShortcutKeys.UndoHint} in the active song view or history-enabled editor");
		_undoSongMenuItem = undoImport;
		MenuItem redoImport = new()
		{
			Header = "_Redo",
			IsEnabled = false,
		};
		redoImport.Click += (_, _) => ReplayActiveHistory(redo: true);
		ToolTip.SetTip(redoImport,
			$"{ApplicationShortcutKeys.RedoHint} in the active song view or history-enabled editor");
		_redoSongMenuItem = redoImport;
		// These menu items have no InputGesture: an application-global
		// gesture would steal Ctrl+Z from the individual editors.
		MenuItem edit = new()
		{
			Header = "_Edit",
			ItemsSource = new object[] { undoImport, redoImport },
		};

		MenuItem audioOutputItem =
			new() { Header = "_Audio Output..." };
		audioOutputItem.Click += async (_, _) =>
			await ConfigureAudioOutputAsync();
		MenuItem midiDevicesItem = new() { Header = "_MIDI Devices...", IsEnabled = _midi is not null };
		midiDevicesItem.Click += async (_, _) => await ConfigureMidiDevicesAsync();
		MenuItem expensiveSeekHintsItem = new()
		{
			Header = "Show expensive source _seek hints",
			ToggleType = MenuItemToggleType.CheckBox,
			IsChecked = _uiConfiguration.ShowReplayRequiredSeekHints,
		};
		expensiveSeekHintsItem.Click += (_, _) =>
		{
			_uiConfiguration.ShowReplayRequiredSeekHints =
				expensiveSeekHintsItem.IsChecked;
			if (_mainContent.Content is PatternEditorControl editor)
				editor.RefreshSeekHints();
		};
		MenuItem options = new()
		{
			Header = "_Options",
			ItemsSource = new object[]
			{
				audioOutputItem,
				midiDevicesItem,
				new Separator(),
				expensiveSeekHintsItem,
			},
		};
		MenuItem scopeItem = new()
		{
			Header = "Output _oscilloscope",
			ToggleType = MenuItemToggleType.CheckBox,
			IsChecked = _scopeHost.ScopeVisible,
		};
		scopeItem.Click += (_, _) =>
			_scopeHost.SetScopeVisible(scopeItem.IsChecked);
		_scopeMenuItem = scopeItem;
		MenuItem diagnosticsItem =
			new() { Header = "Runtime _Diagnostics..." };
		diagnosticsItem.Click += (_, _) => ShowRuntimeDiagnostics();
		MenuItem view = new()
		{
			Header = "_View",
			ItemsSource = new object[]
			{
				scopeItem,
				new Separator(),
				diagnosticsItem,
			},
		};
		MenuItem play = new()
		{
			Header = "_Play song",
			InputGesture = new KeyGesture(Key.F5, KeyModifiers.None),
		};
		play.Click += async (_, _) => await HandlePlaybackKeyAsync(Key.F5);
		MenuItem restart = new()
		{
			Header = "_Restart song",
			InputGesture = ApplicationShortcutKeys.Gesture(Key.F5),
		};
		restart.Click += async (_, _) => await HandlePlaybackKeyAsync(Key.F5, forceRestart: true);
		MenuItem stop = new()
		{
			Header = "_Stop all",
			InputGesture = new KeyGesture(Key.F8, KeyModifiers.None),
		};
		stop.Click += async (_, _) => await HandlePlaybackKeyAsync(Key.F8);
		var dot = new Ellipse
		{
			Fill = IdleAudioBrush,
			Stroke = null,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false,
		};
		var playback = new MenuItem
		{
			Header = dot,
			ItemsSource = new object[] { play, restart, stop },
		};
		void ResizeDot() => dot.Width = dot.Height = playback.FontSize / 2.0;
		ResizeDot();
		playback.PropertyChanged += (_, change) =>
		{
			if (change.Property == MenuItem.FontSizeProperty) ResizeDot();
		};
		_playbackMenuItem = playback;
		_audioActivityDot = dot;
		DockPanel.SetDock(playback, Dock.Right);
		return new Menu
		{
			ItemsPanel = new FuncTemplate<Panel?>(() => new DockPanel { LastChildFill = false }),
			ItemsSource = new object[] { file, edit, view, options, playback },
		};
	}

	private void OnAudioActivityChanged(object? sender, EventArgs args)
		=> Dispatcher.UIThread.Post(UpdateAudioActivityIndicator);

	private void OnAudioActivityThemeChanged(object? sender, EventArgs args)
		=> UpdateAudioActivityIndicator();

	private void UpdateAudioActivityIndicator()
	{
		if (_windowClosed || _audioActivityDot is not { } dot
			|| _playbackMenuItem is not { } menu) return;
		bool active = _audioActivity?.IsActive == true;
		dot.Fill = active
			? ActualThemeVariant == ThemeVariant.Dark ? ActiveAudioDarkBrush : ActiveAudioLightBrush
			: IdleAudioBrush;
		string label = active ? "Audio device active" : "Audio device inactive";
		AutomationProperties.SetName(menu, label + " — Playback (Alt+L)");
		ToolTip.SetTip(menu, label + " (Alt+L)");
	}

	internal async Task NewDocumentAsync()
	{
		if (!await ConfirmCanReplaceDocumentAsync())
			return;

		_workspace.New();
		RefreshDocumentView("New song");
	}

	private async Task OpenDocumentAsync()
	{
		if (!StorageProvider.CanOpen)
		{
			SetStatus("This platform does not provide an open-file picker.");
			return;
		}

		try
		{
			// Picker-first: canceling the picker never prompts the user to
			// save. Once a usable path exists, the same guard as New/Exit
			// protects the current document before the load begins.
			List<string> recoveryFolders = [];
			HashSet<string> attemptedPaths = new(
				OperatingSystem.IsWindows()
					? StringComparer.OrdinalIgnoreCase
					: StringComparer.Ordinal);
			await DocumentOpenWorkflow.TryOpenWithRecoveryAsync(
				SelectDocumentPathAsync,
				ConfirmCanReplaceDocumentAsync,
				async path =>
				{
					await _workspace.OpenWithRecoveryAsync(
						path,
						request => LocateRecoveredSampleAsync(
							request, recoveryFolders, attemptedPaths));
					RefreshDocumentView(
						$"Opened {_workspace.DisplayName}"
						+ (_workspace.IsModified
							? " (recovered samples; save to preserve them)"
							: ""));
				});
		}
		catch (OperationCanceledException)
		{
			SetStatus("Open canceled; the current document was preserved.");
		}
		catch (Exception ex)
		{
			SetStatus($"Open failed: {ex.Message}");
		}
	}

	private async Task<string?> LocateRecoveredSampleAsync(
		SampleAssetRecoveryRequest request,
		List<string> searchFolders,
		HashSet<string> attemptedPaths)
	{
		foreach (string folder in searchFolders)
		{
			string? match = await Task.Run(
				() => SampleAssetRecoveryFolderSearch.FindMatch(request, folder));
			if (match is not null && attemptedPaths.Add($"{request.SampleId.Value}:{match}"))
				return match;
		}

		while (true)
		{
			SampleAssetRecoveryChoice choice =
				await new SampleAssetRecoveryDialog(request)
					.ShowAuditionDialog<SampleAssetRecoveryChoice>(this);
			if (choice == SampleAssetRecoveryChoice.Cancel)
				return null;

			if (choice == SampleAssetRecoveryChoice.ChooseFile)
			{
				IReadOnlyList<IStorageFile> choices =
					await StorageProvider.OpenFilePickerAsync(
						new FilePickerOpenOptions
						{
							Title = $"Locate sample: {request.SampleName}",
							AllowMultiple = false,
							FileTypeFilter = new[] { SampleImportPicker.AudioFileType, FilePickerFileTypes.All },
						});
				if (choices.Count == 0)
					continue;
				string? filePath = choices[0].TryGetLocalPath();
				if (filePath is null)
				{
					SetStatus("The chosen sample has no local filesystem path.");
					continue;
				}
				attemptedPaths.Add($"{request.SampleId.Value}:{filePath}");
				return filePath;
			}

			if (!StorageProvider.CanPickFolder)
			{
				SetStatus("This platform does not provide a folder picker.");
				continue;
			}

			IReadOnlyList<IStorageFolder> folders =
				await StorageProvider.OpenFolderPickerAsync(
					new FolderPickerOpenOptions
					{
						Title = "Search for missing Heresy samples",
						AllowMultiple = false,
					});
			if (folders.Count == 0)
				continue;
			string? folderPath = folders[0].TryGetLocalPath();
			if (folderPath is null)
			{
				SetStatus("The selected folder has no local filesystem path.");
				continue;
			}
			if (!searchFolders.Contains(folderPath))
				searchFolders.Add(folderPath);
			string? recovered = await Task.Run(
				() => SampleAssetRecoveryFolderSearch.FindMatch(request, folderPath));
			if (recovered is not null && attemptedPaths.Add($"{request.SampleId.Value}:{recovered}"))
				return recovered;
			SetStatus(
				"No SHA-256-verified matching sample was found in that folder. "
				+ "Choose the file directly if it was renamed or has no stored hash.");
		}
	}

	private async Task<string?> SelectDocumentPathAsync()
	{
		using var suspension = MidiPreviewWindowContext.Suspend(this);
		IReadOnlyList<IStorageFile> files =
			await StorageProvider.OpenFilePickerAsync(
				new FilePickerOpenOptions
				{
					Title = "Open Heresy song",
					AllowMultiple = false,
					FileTypeFilter = new[] { SongFileType },
				});

		if (files.Count == 0)
			return null;

		string? path = files[0].TryGetLocalPath();
		if (path is null)
		{
			SetStatus("The selected file does not expose a local filesystem path.");
			return null;
		}

		return path;
	}

	internal async Task<bool> SaveDocumentAsync()
	{
		CommitPendingPatternVolume();
		if (!TrySaveCurrentScriptSource())
			return false;
		if (!TryCommitPendingEnvelopeFields()
			|| !TryLeaveSynthEditor())
			return false;
		if (_workspace.FilePath is null)
			return await SaveDocumentAsAsync();

		try
		{
			_workspace.Save();
			RefreshAfterPersistence($"Saved {_workspace.DisplayName}", _selectedItem?.Node);
			return true;
		}
		catch (Exception ex)
		{
			SetStatus($"Save failed: {ex.Message}");
			return false;
		}
	}

	private async Task<bool> SaveDocumentAsAsync()
	{
		Console.Error.WriteLine("Song Save As: entered.");
		try
		{
			CommitPendingPatternVolume();
			Console.Error.WriteLine("Song Save As: pattern volume committed; checking script source.");
			if (!TrySaveCurrentScriptSource())
			{
				Console.Error.WriteLine("Song Save As: blocked by script source.");
				return false;
			}
			Console.Error.WriteLine("Song Save As: checking Envelope fields.");
			if (!TryCommitPendingEnvelopeFields())
			{
				Console.Error.WriteLine("Song Save As: blocked by Envelope fields.");
				return false;
			}
			Console.Error.WriteLine("Song Save As: checking active editor.");
			if (!TryLeaveSynthEditor())
			{
				Console.Error.WriteLine("Song Save As: blocked by active editor.");
				return false;
			}
			if (!StorageProvider.CanSave)
			{
				Console.Error.WriteLine("Song Save As: storage provider cannot save.");
				SetStatus("This platform does not provide a save-file picker.");
				return false;
			}
			Console.Error.WriteLine("Song Save As: invoking picker.");
			var result = await SongSaveFilePicker.PickAsync(this, _workspace.FilePath, _workspace.JsonPathMode);
			if (result is null)
			{
				Console.Error.WriteLine("Song Save As: picker cancelled.");
				return false;
			}
			string path = result.Path;

			JsonAssetPathMode jsonPathMode = JsonAssetPathMode.Relative;
			// Both JSON filters match the same set of names. Use the actual
			// selected filter identity, never infer mode from an extension.
			// Prompt only if the platform did not identify it.
			JsonAssetPathMode? selectedMode = SongSaveFilePicker.GetSelectedJsonMode(path, result.SelectedFileType);
			Console.Error.WriteLine($"Song Save As: path='{path}', selected filter='{result.SelectedFileType?.Name ?? "(unreported)"}'.");
			if (SongDocumentStorage.IsJsonPath(path))
			{
				JsonAssetPathMode? choice = selectedMode;
				if (choice is null)
				{
					choice = await new JsonPathModeDialog(
						_workspace.JsonPathMode ?? JsonAssetPathMode.Relative)
						.ShowAuditionDialog<JsonAssetPathMode?>(this);
				}
				if (choice is null)
					return false;
				jsonPathMode = choice.Value;
			}

			Console.Error.WriteLine($"Song Save As: preparing save, mode={jsonPathMode}.");
			if (!await _workspace.SaveAsWithExternalCopyConfirmationAsync(path, jsonPathMode,
				count =>
				{
					Console.Error.WriteLine($"Song Save As: asking to copy {count} external Sample reference(s).");
					return MessageBox.AskYesNo(this,
					$"{count} Sample reference(s) cannot be stored as relative paths at the selected destination. "
					+ "To save this song, the affected Sample files will be copied into the song's local PCM directory. "
					+ "The original files will remain unchanged.\n\nProceed with Save As?",
					"Copy Sample files?");
				}))
			{
				Console.Error.WriteLine("Song Save As: copy declined.");
				return false;
			}
			Console.Error.WriteLine("Song Save As: persistence completed.");
			RefreshAfterPersistence($"Saved {_workspace.DisplayName}", _selectedItem?.Node);
			return true;
		}
		catch (Exception ex)
		{
			// TODO: navigate directly to the offending Sample when applicable.
			Console.Error.WriteLine($"Song Save As: exception: {ex}");
			SetStatus($"Save failed: {ex.Message}");
			await MessageBox.Show(this, ex.Message, "Save failed");
			return false;
		}
	}

	private async Task RenderAudioAsync()
	{
		if (_renderAudioPending)
		{
			SetStatus("An audio export is already being prepared or rendered.");
			return;
		}
		_renderAudioPending = true;
		try
		{
			await RenderAudioCoreAsync();
		}
		finally
		{
			_renderAudioPending = false;
		}
	}

	private async Task RenderAudioCoreAsync()
	{
		using var suspension = MidiPreviewWindowContext.Suspend(this);
		if (_exportCancellation is not null)
		{
			SetStatus("An audio export is already running.");
			return;
		}
		if (!StorageProvider.CanSave)
		{
			SetStatus("This platform does not provide a save-file picker.");
			return;
		}

		if (_workspace.Document.RootSequenceId.IsNone)
		{
			SetStatus("Render failed: the song does not have a root sequence.");
			return;
		}

		SaveFilePickerResult result =
			await StorageProvider.SaveFilePickerWithResultAsync(
				new FilePickerSaveOptions
				{
					Title = "Render Heresy song",
					SuggestedFileName =
						GetSuggestedRenderFileName(),
					DefaultExtension = "flac",
					FileTypeChoices =
						new[]
						{
							FlacRenderFileType,
							Mp3RenderFileType,
							WaveRenderFileType,
							Wave8RenderFileType,
							Wave24RenderFileType,
							Wave32RenderFileType,
						},
				});

		IStorageFile? file = result.File;
		if (file is null)
			return;

		string? path = file.TryGetLocalPath();
		if (path is null)
		{
			SetStatus("The selected render destination does not expose a local filesystem path.");
			return;
		}

		OfflineAudioFileFormat format =
			ResolveRenderFormat(
				result.SelectedFileType?.Name,
				path);
		WavePcmBitDepth waveBitDepth = ResolveWaveBitDepth(
			result.SelectedFileType?.Name);

		using CancellationTokenSource cancellation = new();
		_exportCancellation = cancellation;
		ExportProgressDialog progressWindow = new(
			Path.GetFileName(path), cancellation);
		// The dialog coalesces worker progress into at most one pending
		// UI dispatcher update, even if offline PCM runs much faster than
		// realtime. The renderer never touches Avalonia controls.
		IProgress<OfflineRenderProgress> progress =
			progressWindow.CreateProgressReporter();
		// Export reports are delivered on the UI synchronization context,
		// not from the coroutine worker. Reuse realtime's bounded history.
		IProgress<SequencingDiagnostic[]> exportDiagnostics =
			new Progress<SequencingDiagnostic[]>(batch =>
			{
				if (!_windowClosed)
					AppendRuntimeDiagnostics(batch, "Export");
			});
		SetStatus($"Rendering {Path.GetFileName(path)}...");
		try
		{
			progressWindow.Show(this);
			OfflineRenderResult render =
				await _exportService.ExportAsync(
					_workspace.Document,
					path,
					format,
					progress,
					cancellation.Token,
					exportDiagnostics,
					waveBitDepth);
			if (!_windowClosed)
				SetStatus(
					$"Rendered {Path.GetFileName(path)} ({render.TotalFrameCount:N0} frames).");
		}
		catch (OperationCanceledException) when (
			cancellation.IsCancellationRequested)
		{
			if (!_windowClosed)
				SetStatus($"Canceled audio export: {Path.GetFileName(path)}. "
					+ "Existing destination preserved.");
		}
		catch (PlaybackSourceCompilationException ex)
		{
			if (!_windowClosed)
				SetStatus(
					$"Render failed while compiling the song: {ex.Message}");
		}
		catch (Exception ex)
		{
			if (!_windowClosed)
				SetStatus($"Render failed: {ex.Message}");
		}
		finally
		{
			progressWindow.Close();
			_exportCancellation = null;
		}
	}

	private string GetSuggestedRenderFileName()
		=> SongDocumentStorage.GetSongBaseName(_workspace.FilePath) + ".flac";

	private static OfflineAudioFileFormat ResolveRenderFormat(
		string? selectedFileTypeName,
		string path)
	{
		if (string.Equals(
			selectedFileTypeName,
			Mp3RenderFileType.Name,
			StringComparison.Ordinal))
		{
			return OfflineAudioFileFormat.Mp3;
		}
		if (string.Equals(selectedFileTypeName, WaveRenderFileType.Name,
				StringComparison.Ordinal)
			|| string.Equals(selectedFileTypeName, Wave8RenderFileType.Name,
					StringComparison.Ordinal)
			|| string.Equals(selectedFileTypeName, Wave24RenderFileType.Name,
					StringComparison.Ordinal)
			|| string.Equals(selectedFileTypeName, Wave32RenderFileType.Name,
					StringComparison.Ordinal))
		{
			return OfflineAudioFileFormat.Wave;
		}
		if (string.Equals(
			selectedFileTypeName,
			FlacRenderFileType.Name,
			StringComparison.Ordinal))
		{
			return OfflineAudioFileFormat.Flac;
		}

		return Path.GetExtension(path).ToLowerInvariant() switch
		{
			".mp3" => OfflineAudioFileFormat.Mp3,
			".wav" => OfflineAudioFileFormat.Wave,
			_ => OfflineAudioFileFormat.Flac,
		};
	}

	private static WavePcmBitDepth ResolveWaveBitDepth(string? fileTypeName)
	{
		if (string.Equals(fileTypeName, Wave8RenderFileType.Name,
			StringComparison.Ordinal))
			return WavePcmBitDepth.Pcm8;
		if (string.Equals(fileTypeName, Wave24RenderFileType.Name,
			StringComparison.Ordinal))
			return WavePcmBitDepth.Pcm24;
		if (string.Equals(fileTypeName, Wave32RenderFileType.Name,
			StringComparison.Ordinal))
			return WavePcmBitDepth.Pcm32;
		return WavePcmBitDepth.Pcm16;
	}

	private async Task ConfigureMidiDevicesAsync()
	{
		if (_midi is not { } midi)
			return;
		var selection = await new MidiDeviceDialog(midi, _midiPreview.Sensitivity).ShowAuditionDialog<MidiDeviceDialog.Selection?>(this);
		if (selection is null)
			return;
		try
		{
			_midiPreview.Sensitivity = selection.Sensitivity;
			if (!selection.Input.Keep)
				await midi.SelectInputAsync(selection.Input.Port);
			SetStatus($"MIDI input: {midi.State.Input.Status}");
		}
		catch (OperationCanceledException) { }
	}

	private async Task ConfigureAudioOutputAsync()
	{
		AudioOutputSettingsDialog dialog = new(_audioOutputSettings.Current);
		RenderConfiguration? configuration =
			await dialog.ShowAuditionDialog<RenderConfiguration?>(this);
		if (configuration is null)
			return;
		try
		{
			// SDL output sessions cannot have their sample rate/channel
			// format changed while callbacks are running. The transport
			// fully stops the old session before the new configuration
			// becomes visible to the next playback request.
			if (_playbackTransport is not null)
				await StopPlaybackAndInvalidateInputAsync();
			_audioOutputSettings.Set(configuration);
			SetStatus($"Audio output: {configuration.SampleRate:N0} Hz, "
				+ $"{configuration.OutputChannelCount} speaker feeds. "
				+ "Changes apply to the next playback and export.");
		}
		catch (Exception ex)
		{
			SetStatus($"Could not change audio output: {ex.Message}");
		}
	}

	/// <summary>Complete a first Pattern volume digit before host actions
	/// that may save, replace or close the document. This can change the
	/// unsaved state; always run it before the unsaved-changes guard.</summary>
	private void CommitPendingPatternVolume()
	{
		if (_mainContent.Content is PatternEditorControl pattern)
			pattern.CommitPendingVolumeOnLeavingEditor();
	}

	/// <summary>Finish independently edited Envelope parameters before Save
	/// and unsaved-change decisions, even when a field retains keyboard focus.
	/// An invalid draft blocks leaving instead of silently being discarded.</summary>
	private bool TryCommitPendingEnvelopeFields()
	{
		bool valid = _mainContent.Content switch
		{
			EnvelopeEditorControl editor => editor.TryCommitPendingFields(),
			FmSynthEditorControl synth => synth.TryCommitPendingEnvelopeFields(),
			_ => true,
		};
		if (!valid)
			SetStatus("Correct the invalid Envelope parameter before leaving "
				+ "or saving this editor.");
		return valid;
	}

	private bool TryLeaveSynthEditor()
	{
		if (_mainContent.Content is FilterEditorControl filter)
			return filter.CanLeaveWithCommittedStage();
		if (_mainContent.Content is not FmSynthEditorControl synth
			|| synth.TryCommitPendingFilterChanges())
			return true;
		SetStatus("The Synth Filter's unsaved override draft could not "
			+ "be applied. Fix it or Reload before leaving this editor.");
		return false;
	}

	private IScriptSourceEditor? CurrentScriptSourceEditor =>
		_mainContent.Content switch
		{
			IScriptSourceEditor script => script,
			FmSynthEditorControl synth => synth.ActiveScriptSourceEditor,
			_ => null,
		};

	private bool TrySaveCurrentScriptSource()
	{
		if (CurrentScriptSourceEditor is ScriptEditorControl sharedScript)
			sharedScript.FlushScriptHistory();
		if (_mainContent.Content is ScriptEnvelopeEditorControl envelopeScript)
			envelopeScript.FlushEnvelopeHistory();
		if (_mainContent.Content is ScriptInstrumentEditorControl instrumentScript)
			instrumentScript.FlushInstrumentHistory();
		if (CurrentScriptSourceEditor is not { HasUnsavedScriptSource: true } script)
			return true;
		if (script.TrySaveScriptSource())
			return true;
		SetStatus("Correct the script source error before saving the song.");
		return false;
	}

	private async Task<bool> ConfirmCanLeaveScriptSourceAsync()
	{
		IScriptSourceEditor? source = CurrentScriptSourceEditor;
		if (source is ScriptEditorControl sharedScript)
			sharedScript.FlushScriptHistory();
		if (_mainContent.Content is ScriptEnvelopeEditorControl envelopeScript)
			envelopeScript.FlushEnvelopeHistory();
		if (_mainContent.Content is ScriptInstrumentEditorControl instrumentScript)
			instrumentScript.FlushInstrumentHistory();
		if (source is null || !source.HasUnsavedScriptSource)
			return true;
		return await ScriptSourceLeaveGuard.CanProceedAsync(
			source,
			async () =>
			{
				UnsavedScriptSourceDialog dialog =
					new(source.ScriptSourceDisplayName, includesReleaseLimit: source is ScriptEnvelopeEditorControl);
				return await dialog.ShowAuditionDialog<UnsavedChangesChoice?>(this)
					?? UnsavedChangesChoice.Cancel;
			});
	}

	private async Task RetryEditorTransitionAfterScriptPromptAsync(
		IScriptSourceEditor source, Control editor, Action? retry)
	{
		_scriptSourcePromptInProgress = true;
		try
		{
			if (!await ConfirmCanLeaveScriptSourceAsync()
				|| !ReferenceEquals(CurrentScriptSourceEditor, source))
				return;

			if (retry is not null)
			{
				retry();
			}
			else if (TrySetEditorContent(editor))
			{
				UpdateWindowTitle();
				SetStatus("Editor opened.");
			}
		}
		finally
		{
			_scriptSourcePromptInProgress = false;
		}
	}

	private async Task CompleteRecordingEditorExitAsync(PatternEditorControl departing)
	{
		try
		{
			await departing.PrepareForRecordingEditorExitAsync();
			var continuation = _recordingExitContinuation;
			_recordingExitPending = false;
			_recordingExitContinuation = null;
			if (!_windowClosed && ReferenceEquals(_mainContent.Content, departing))
				continuation?.Invoke();
		}
		catch (Exception error)
		{
			_recordingExitPending = false;
			_recordingExitContinuation = null;
			SetStatus($"Could not leave recording editor: {error.Message}");
		}
	}

	internal bool TrySetEditorContent(Control editor, Action? retry = null)
	{
		var previousPattern = _mainContent.Content as PatternEditorControl;
		long diagnosticEditor = (editor as PatternEditorControl)?.DiagnosticId ?? previousPattern?.DiagnosticId ?? 0;
		using var diagnosticHost = Ui1Diagnostics.BeginEditorPhase(diagnosticEditor, Ui1Diagnostics.EditorPhase.Host);
		bool sameEditor = ReferenceEquals(_mainContent.Content, editor);
		// Invalidate any deferred Pattern open when navigation intervenes.
		_editorNavigationEpoch++;
		// New/Open have already preflighted and installed their new
		// document before refreshing the main view. Never try to commit
		// fields from the old editor against the replacement document.
		// A failed/cancelled load never changes the document identity,
		// so it cannot use this bypass or end the current session.
		bool replacedDocument = ReferenceEquals(editor, _documentView)
			&& _observedDocument is not null
			&& !ReferenceEquals(_observedDocument, _workspace.Document);
		if (!replacedDocument)
		{
			if (!ReferenceEquals(_mainContent.Content, editor)
				&& _mainContent.Content is ScriptEditorControl leavingScript)
				leavingScript.FlushScriptHistory();
			if (!ReferenceEquals(_mainContent.Content, editor)
				&& _mainContent.Content is ScriptEnvelopeEditorControl leavingEnvelopeScript)
				leavingEnvelopeScript.FlushEnvelopeHistory();
			if (!ReferenceEquals(_mainContent.Content, editor)
				&& _mainContent.Content is ScriptInstrumentEditorControl leavingInstrumentScript)
				leavingInstrumentScript.FlushInstrumentHistory();
			if (!ReferenceEquals(_mainContent.Content, editor)
				&& CurrentScriptSourceEditor is { HasUnsavedScriptSource: true } source)
			{
				if (!_scriptSourcePromptInProgress)
					_ = RetryEditorTransitionAfterScriptPromptAsync(source, editor, retry);
				return false;
			}

			CommitPendingPatternVolume();
			if (!TryCommitPendingEnvelopeFields() || !TryLeaveSynthEditor())
				return false;
		}
		if (!replacedDocument && !ReferenceEquals(_mainContent.Content, editor)
			&& _mainContent.Content is PatternEditorControl recordingEditor
			&& (recordingEditor.HasMovingRecording || _recordingExitPending))
		{
			// Keep the authoring/history context alive until the producer
			// acknowledges admission cutoff and admitted gestures settle.
			_recordingExitContinuation = retry ?? (() =>
			{
				if (!TrySetEditorContent(editor)) return;
				UpdateWindowTitle();
				SetStatus("Editor opened.");
			});
			if (!_recordingExitPending)
			{
				_recordingExitPending = true;
				_ = CompleteRecordingEditorExitAsync(recordingEditor);
			}
			return false;
		}
		// Leaving the editor does not stop its audible F6 audition.
		// It only revokes its transient source-call provenance; ordinary
		// row tracking and the same music continue in another view.
		if (!ReferenceEquals(_mainContent.Content, editor)
			&& _mainContent.Content is ScriptEditorControl departing
			&& departing.EditorCallsiteTraceSession is long departingSession)
			(_playbackTransport as IEditorCallsiteTraceLifecycleTransport)
				?.DeactivateEditorCallsiteTrace(departingSession);
		// A successful departure completes the current session, including
		// editor-to-editor transitions. A document replacement (New/Open)
		// has already established a new baseline and must not record the old
		// session against it.
		if (!ReferenceEquals(_mainContent.Content, editor)
			&& !ReferenceEquals(_mainContent.Content, _documentView)
			&& ReferenceEquals(_observedDocument, _workspace.Document))
			_workspace.RecordSongCheckpoint(_selectedItem?.Node);
		if (!ReferenceEquals(_mainContent.Content, editor))
		{
			if (_mainContent.Content is IEditorHistoryCommands departingHistory)
				departingHistory.HistoryStateChanged -= OnEditorHistoryStateChanged;
			if (_mainContent.Content is SequenceEditorControl departingSequence)
				departingSequence.EndHistorySession();
			if (_mainContent.Content is EnvelopeEditorControl departingEnvelope)
				departingEnvelope.EndHistorySession();
			if (_mainContent.Content is FilterEditorControl departingFilter)
				departingFilter.EndHistorySession();
			if (_mainContent.Content is InstrumentEditorControl departingInstrument)
				departingInstrument.EndHistorySession();
			if (_mainContent.Content is FmSynthEditorControl departingSynth)
				departingSynth.EndHistorySession();
			if (_mainContent.Content is PatternEditorControl departingPattern)
			{
				if (!replacedDocument) departingPattern.ReleaseMidiForEditorExit();
				departingPattern.EndHistorySession();
			}
			if (_mainContent.Content is ScriptEditorControl departingScript)
				departingScript.EndHistorySession();
			if (_mainContent.Content is ScriptEnvelopeEditorControl departingEnvelopeScript)
				departingEnvelopeScript.EndHistorySession();
			if (_mainContent.Content is ScriptInstrumentEditorControl departingInstrumentScript)
				departingInstrumentScript.EndHistorySession();
			_midiPreview.SetBaseTarget(editor switch
			{
				PatternEditorControl pattern => pattern,
				FmSynthEditorControl synth => synth.PreviewPlayback,
				_ => null
			});
			if (editor is FmSynthEditorControl incomingSynth) incomingSynth.PianoTest.BindMidi(_midiPreview);
			_presentationEditorDocument = _workspace.Document;
			BindPatternPresentation(editor);
			_mainContent.Content = editor;
			// New editors adopt one coherent current state immediately, even
			// without a new row event. The pending stream (if any) still owns
			// its obligation and will read the current editor when serviced.
			ReconcilePlaybackPresentation(0, 0);
			if (editor is IEditorHistoryCommands incomingHistory)
				incomingHistory.HistoryStateChanged += OnEditorHistoryStateChanged;
		}
		UpdateSongUndoActions();
		if (editor is PatternEditorControl installed)
			Ui1Diagnostics.EditorMilestone(installed.DiagnosticId, sameEditor
				? Ui1Diagnostics.EditorLife.Reused : Ui1Diagnostics.EditorLife.Installed);
		if (!sameEditor && previousPattern is not null)
		{
			Ui1Diagnostics.EditorMilestone(previousPattern.DiagnosticId, Ui1Diagnostics.EditorLife.HostDetached);
			Ui1Diagnostics.EditorMemory(previousPattern.DiagnosticId, Ui1Diagnostics.EditorLife.HostDetached);
		}
		return true;
	}

	internal async Task<bool> ConfirmCanReplaceDocumentAsync()
	{
		CommitPendingPatternVolume();
		if (!TryCommitPendingEnvelopeFields())
			return false;
		if (!await ConfirmCanLeaveScriptSourceAsync())
			return false;
		// The script-source prompt runs before the song-level Save guard:
		// saving source applies to the song; discarding does not.
		if (!TryLeaveSynthEditor())
			return false;
		return await UnsavedChangesGuard.CanProceedAsync(
			_workspace,
			async () =>
			{
				UnsavedChangesDialog dialog =
					new(_workspace.DisplayName);
				UnsavedChangesChoice? choice =
					await dialog.ShowAuditionDialog<UnsavedChangesChoice?>(
						this);
				return choice
					?? UnsavedChangesChoice.Cancel;
			},
			SaveDocumentAsync);
	}

	private async void OnClosing(
		object? sender,
		WindowClosingEventArgs e)
	{
		_ = sender;
		if (_closeApproved)
			return;

		CommitPendingPatternVolume();
		if (!TryCommitPendingEnvelopeFields())
		{
			e.Cancel = true;
			return;
		}

		if (!_workspace.IsModified
			&& CurrentScriptSourceEditor is not { HasUnsavedScriptSource: true })
		{
			if (!TryLeaveSynthEditor())
				e.Cancel = true;
			return;
		}

		e.Cancel = true;
		if (_closePromptInProgress)
			return;

		_closePromptInProgress = true;
		try
		{
			if (!await ConfirmCanReplaceDocumentAsync())
				return;

			_closeApproved = true;
			Close();
		}
		finally
		{
			_closePromptInProgress = false;
		}
	}

	private async Task CreateSequenceAsync()
	{
		TextPromptDialog dialog =
			new("New sequence", "Sequence name:", "New Sequence");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			DataSequenceDefinition sequence =
				SequenceDocumentEditor.CreateDataSequence(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Sequences));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Sequences),
					sequence.Id);
			RefreshDocumentView($"Created sequence {sequence.Name}", node);
			ShowSequenceEditor(sequence, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create sequence: {ex.Message}");
		}
	}

	private async Task CreateScriptSequenceAsync()
	{
		TextPromptDialog dialog =
			new(
				"New script sequence",
				"Sequence name:",
				"New Script Sequence");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			ScriptSequenceDefinition sequence =
				ScriptDocumentEditor.CreateScriptSequence(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Sequences));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(
						SongTreeSection.Sequences),
					sequence.Id);
			RefreshDocumentView(
				$"Created script sequence {sequence.Name}",
				node);
			ShowScriptEditor(sequence, node);
		}
		catch (Exception ex)
		{
			SetStatus(
				$"Could not create script sequence: {ex.Message}");
		}
	}

	private async Task CreatePatternAsync()
	{
		TextPromptDialog dialog =
			new("New pattern", "Pattern name:", "New Pattern");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			DataPatternDefinition pattern =
				PatternDocumentEditor.CreateDataPattern(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Patterns));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Patterns),
					pattern.Id);
			RefreshDocumentView($"Created pattern {pattern.Name}", node);
			ShowPatternEditor(pattern, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create pattern: {ex.Message}");
		}
	}

	private async Task CreateScriptPatternAsync()
	{
		TextPromptDialog dialog =
			new(
				"New script pattern",
				"Pattern name:",
				"New Script Pattern");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			ScriptPatternDefinition pattern =
				ScriptDocumentEditor.CreateScriptPattern(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Patterns));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(
						SongTreeSection.Patterns),
					pattern.Id);
			RefreshDocumentView(
				$"Created script pattern {pattern.Name}",
				node);
			ShowScriptEditor(pattern, node);
		}
		catch (Exception ex)
		{
			SetStatus(
				$"Could not create script pattern: {ex.Message}");
		}
	}

	private async Task CreateInstrumentAsync()
	{
		TextPromptDialog dialog =
			new("New instrument", "Instrument name:", "New Instrument");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			InstrumentDefinition instrument =
				InstrumentDocumentEditor.CreateInstrument(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Instruments));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Instruments),
					instrument.Id);
			RefreshDocumentView($"Created instrument {instrument.Name}", node);
			ShowInstrumentEditor(instrument, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create instrument: {ex.Message}");
		}
	}

	private async Task CreateScriptInstrumentAsync()
	{
		TextPromptDialog dialog = new(
			"New script Instrument", "Instrument name:", "Script Instrument");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			ScriptInstrumentDefinition instrument =
				ScriptInstrumentDocumentEditor.Create(_workspace, name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Instruments));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Instruments),
					instrument.Id);
			RefreshDocumentView(
				$"Created script Instrument {instrument.Name}", node);
			ShowInstrumentEditor(instrument, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create script Instrument: {ex.Message}");
		}
	}

	private async Task CreateFilterAsync()
	{
		TextPromptDialog dialog =
			new("New Filter", "Filter name:", "New Filter");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			FilterDefinition filter = FilterDocumentEditor.CreateFilter(
				_workspace, name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Filters));
			SongTreeObject? node = FindTreeObject(
				_workspace.Document.GetSectionRoot(SongTreeSection.Filters),
				filter.Id);
			RefreshDocumentView($"Created Filter {filter.Name}", node);
			ShowFilterEditor(filter, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create Filter: {ex.Message}");
		}
	}

	private async Task CreateEnvelopeAsync()
	{
		TextPromptDialog dialog =
			new("New envelope", "Envelope name:", "New Envelope");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			NodeEnvelopeDefinition envelope =
				EnvelopeDocumentEditor.CreateNodeEnvelope(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Envelopes));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Envelopes),
					envelope.Id);
			RefreshDocumentView($"Created envelope {envelope.Name}", node);
			ShowEnvelopeEditor(envelope, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create envelope: {ex.Message}");
		}
	}

	private async Task CreateScriptEnvelopeAsync()
	{
		TextPromptDialog dialog =
			new("New script envelope", "Envelope name:", "Script Envelope");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			ScriptEnvelopeDefinition envelope =
				EnvelopeDocumentEditor.CreateScriptEnvelope(
					_workspace, name, releaseDuration: TimeSpan.Zero,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Envelopes));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Envelopes),
					envelope.Id);
			RefreshDocumentView($"Created script Envelope {envelope.Name}", node);
			ShowEnvelopeEditor(envelope, node);
		}
		catch (Exception ex)
		{
			SetStatus($"Could not create script Envelope: {ex.Message}");
		}
	}

	private async Task CreateFmSynthAsync()
	{
		TextPromptDialog dialog =
			new("New Synth", "Synth name:", "New Synth");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		try
		{
			FmSynthDefinition synth =
				FmSynthDocumentEditor.CreateFmSynth(
					_workspace,
					name,
					destinationFolder: GetFolderForNewChild(SongTreeSection.Samples));
			SongTreeObject? node =
				FindTreeObject(
					_workspace.Document.GetSectionRoot(
						SongTreeSection.Samples),
					synth.Id);
			RefreshDocumentView(
				$"Created synth {synth.Name}",
				node);
			ShowFmSynthEditor(
				synth,
				node);
		}
		catch (Exception ex)
		{
			SetStatus(
				$"Could not create synth: {ex.Message}");
		}
	}

	private async Task ImportFmSynthsAsync()
	{
		using var suspension = MidiPreviewWindowContext.Suspend(this);
		SongTreeFolder destinationFolder;
		try
		{
			destinationFolder = GetFolderForNewChild(SongTreeSection.Samples);
		}
		catch (InvalidOperationException error)
		{
			SetStatus($"Cannot import Synths: {error.Message}");
			return;
		}
		if (!StorageProvider.CanOpen)
		{
			SetStatus("This platform does not provide an open-file picker.");
			return;
		}

		IReadOnlyList<IStorageFile> files =
			await StorageProvider.OpenFilePickerAsync(
				new FilePickerOpenOptions
				{
					Title = "Import synths",
					AllowMultiple = true,
					FileTypeFilter =
						new[]
						{
							SongFileType,
							FilePickerFileTypes.All,
						},
				});
		if (files.Count == 0)
			return;

		int imported = 0;
		int copiedObjects = 0;
		int reusedDefinitions = 0;
		SongTreeNode? selectNode = null;
		FmSynthDefinition? firstSynth = null;
		foreach (IStorageFile file in files)
		{
			string? path =
				file.TryGetLocalPath();
			if (path is null)
				continue;

			try
			{
				SongFmSynthImportSource source =
					FmSynthDocumentEditor.LoadImportSource(
						path);
				if (source.Synths.Count == 0)
				{
					SetStatus(
						$"{file.Name} contains no synths to import.");
					continue;
				}

				FmSynthImportSelectionDialog dialog =
					new(source, _workspace.Document, destinationFolder);
				FmSynthImportSelectionResult? accepted =
					await dialog.ShowAuditionDialog<FmSynthImportSelectionResult?>(this);
				if (accepted is null)
					continue; // selection/plan cancellation does not mutate the song

				// Each accepted import transaction is one discrete breadcrumb.
				ObjectId firstRoot = accepted.Commit.SelectedRootIds.FirstOrDefault();
				_workspace.RecordSongCheckpoint(FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Samples), firstRoot));
				UpdateSongUndoActions();

				// The accepted transaction contains the *new* explicitly
				// selected root IDs. Its other copies are shared dependencies,
				// not additional Synths chosen by the user.
				foreach (ObjectId rootId in accepted.Commit.SelectedRootIds)
				{
					if (!_workspace.Document.TryGet(rootId, out SongObject? added)
						|| added is not FmSynthDefinition synth)
						throw new InvalidOperationException(
							$"Committed import root #{rootId.Value} is not a Synth.");
					firstSynth ??= synth;
					selectNode ??= FindTreeObject(
						_workspace.Document.GetSectionRoot(
							SongTreeSection.Samples), rootId);
					imported++;
				}
				copiedObjects += accepted.Commit.Preparation.PreparedObjects.Count;
				reusedDefinitions += accepted.Summary.AutomaticallyReusedObjectCount
					+ accepted.Summary.ManuallyReusedObjectCount;
			}
			catch (Exception ex)
			{
				SetStatus(
					$"Synth import failed for {file.Name}: {ex.Message}");
			}
		}

		if (imported == 0)
			return; // cancel/close is not a failed import

		string importStatus = $"Imported {imported} synth" +
			(imported == 1 ? "" : "s") +
			$" · {copiedObjects} new object" +
			(copiedObjects == 1 ? "" : "s") +
			$" · {reusedDefinitions} reused definition" +
			(reusedDefinitions == 1 ? "" : "s");
		RefreshDocumentView(importStatus, selectNode);

		if (imported == 1
			&& firstSynth is not null)
		{
			ShowFmSynthEditor(
				firstSynth,
				selectNode);
		}
	}

	private async Task ImportSamplesAsync()
	{
		SongTreeFolder destinationFolder;
		try
		{
			destinationFolder = GetFolderForNewChild(SongTreeSection.Samples);
		}
		catch (InvalidOperationException error)
		{
			SetStatus($"Cannot import audio: {error.Message}");
			return;
		}
		if (!StorageProvider.CanOpen)
		{
			SetStatus("This platform does not provide an open-file picker.");
			return;
		}

		var context = SampleImportContext.Capture(_workspace);
		SampleImportSelection? selection;
		try
		{
			selection = await SampleImportPicker.PickAsync(this,
				SampleImportPicker.CreateOptions(SampleImportPicker.AudioFileType, SongFileType));
			if (selection is null)
				return;
			context.RequireCurrent(_workspace);
		}
		catch (Exception error)
		{
			SetStatus($"Cannot import audio: {error.Message}");
			return;
		}

		int imported = 0;
		int successfulFiles = 0;
		var failures = new List<(string Path, string Diagnostic)>();
		SongTreeNode? selectNode = null;
		SampleDefinition? firstSample = null;
		foreach (string path in selection.Paths)
		{
			string fileName = Path.GetFileName(path);
			try
			{
				if (SongDocumentStorage.IsPackagePath(path)
					|| SongDocumentStorage.IsJsonPath(path))
				{
					SongSampleImportSource source =
						SampleDocumentEditor.LoadImportSource(path);
					if (source.Samples.Count == 0)
					{
						SetStatus(
							$"{fileName} contains no samples to import.");
						continue;
					}

					SampleImportSelectionDialog dialog =
						new(source);
					var songSelectionContext = SampleImportContext.Capture(_workspace);
					ObjectId[]? selected =
						await dialog.ShowAuditionDialog<ObjectId[]?>(this);
					try { songSelectionContext.RequireCurrent(_workspace); }
					catch (InvalidOperationException error)
					{
						// Stop the entire remaining selection if a modal
						// await invalidated its destination.
						if (imported != 0 && ReferenceEquals(_workspace.Document, context.Document))
							RefreshDocumentView(error.Message, selectNode);
						else
							SetStatus(error.Message);
						string? failure = SampleImportFeedback.FailureMessage(successfulFiles, imported, failures);
						if (failure is not null)
							await MessageBox.Show(this, failure, "Audio import results");
						return;
					}
					if (selected is null || selected.Length == 0)
						continue;

					IReadOnlyList<SampleDefinition> songSamples =
						SampleDocumentEditor.ImportFromSong(
							_workspace,
							source,
							selected,
							destinationFolder);
					if (songSamples.Count != 0)
						successfulFiles++;
					foreach (SampleDefinition songSample in songSamples)
					{
						firstSample ??= songSample;
						selectNode ??= FindTreeObject(
							_workspace.Document.GetSectionRoot(
								SongTreeSection.Samples),
							songSample.Id);
						imported++;
					}
					continue;
				}

				SampleDefinition sample =
					SampleDocumentEditor.Import(_workspace, path,
						destinationFolder: destinationFolder, mode: selection.Mode);
				firstSample ??= sample;
				selectNode ??= FindTreeObject(
					_workspace.Document.GetSectionRoot(SongTreeSection.Samples),
					sample.Id);
				imported++;
				successfulFiles++;
			}
			catch (Exception ex)
			{
				failures.Add((path, ex.Message));
			}
		}

		string status = SampleImportFeedback.Status(imported, failures.Count);
		if (imported == 0)
			SetStatus(status);
		else
			RefreshDocumentView(status, selectNode);

		string? failureMessage = SampleImportFeedback.FailureMessage(successfulFiles, imported, failures);
		var completionContext = SampleImportContext.Capture(_workspace);
		if (failureMessage is not null)
		{
			await MessageBox.Show(this, failureMessage, "Audio import results");
			if (_windowClosed)
				return;
			try { completionContext.RequireCurrent(_workspace); }
			catch (InvalidOperationException) { return; }
		}

		if (imported == 1 && firstSample is not null)
		{
			await ShowSampleEditorAsync(firstSample, selectNode, initialImport: true);
			if (failures.Count != 0 && ReferenceEquals(_workspace.Document, context.Document))
				SetStatus(status);
		}
	}

	private async Task CreateFolderAsync(SongTreeSection section)
	{
		SongTreeFolder parent = GetFolderForNewChild(section);
		TextPromptDialog dialog =
			new("New folder", "Folder name:", "New Folder");
		string? name = await dialog.ShowAuditionDialog<string?>(this);
		if (name is null)
			return;

		SongTreeFolder folder =
			SongTreeEditor.CreateFolder(_workspace.Document, parent, name);
		RefreshDocumentView($"Created folder {folder.Name}", folder);
	}

	private async Task RenameSelectedAsync()
	{
		if (_renamePromptInProgress)
			return;
		SongTreeItemViewModel? selected = _selectedItem;
		TreeView? origin = _selectedTree;
		if (selected is null || origin is null || !CanRenameTreeItem(selected))
			return;
		_renamePromptInProgress = true;
		try
		{
			await RenameSelectedCoreAsync(selected);
		}
		finally
		{
			_renamePromptInProgress = false;
			RestoreTreeSelectionFocus(origin, selected.Node);
		}
	}

	// RefreshDocumentView replaces every row control. Find the new selected
	// container by occurrence identity instead of focusing the detached row
	// or looking up a possibly duplicated name/ObjectId. The same path handles
	// Cancel, for which the original container remains selected.
	private void RestoreTreeSelectionFocus(TreeView origin, SongTreeNode node)
	{
		bool StillSelected()
			=> !_renamePromptInProgress
				&& ReferenceEquals(_mainContent.Content, _documentView)
				&& ReferenceEquals(_selectedTree, origin)
				&& ReferenceEquals(_selectedItem?.Node, node);

		bool TryFocus()
		{
			if (!StillSelected()) return true;
			if (!ReferenceEquals(TopLevel.GetTopLevel(origin), this)) return false;
			if (origin.SelectedItem is TreeViewItem row
				&& row.Tag is SongTreeItemViewModel item
				&& ReferenceEquals(item.Node, node)
				&& ReferenceEquals(TopLevel.GetTopLevel(row), this)
				&& row.Focus())
				return true;
			return false;
		}

		UpdateLayout();
		if (TryFocus()) return;
		Dispatcher.UIThread.Post(() =>
		{
			if (!TryFocus() && StillSelected()
				&& ReferenceEquals(TopLevel.GetTopLevel(origin), this))
				origin.Focus();
		}, DispatcherPriority.Loaded);
	}

	private async Task RenameSelectedCoreAsync(SongTreeItemViewModel selected)
	{

		if (selected.Node is SongTreeFolder folder)
		{
			string? name = await PromptRenameAsync(
				"Rename folder", "Folder name:", folder.Name);
			if (name is null)
				return;

			SongTreeEditor.RenameFolder(_workspace.Document, folder, name);
			RefreshDocumentView($"Renamed folder to {folder.Name}", folder);
			return;
		}

		if (selected.ObjectId is not ObjectId objectId
			|| selected.IsMissingReference)
		{
			SetStatus("Missing object references cannot be renamed.");
			return;
		}

		string? objectName = await PromptRenameAsync(
			"Rename object", "Object name:", selected.DisplayName);
		if (objectName is null)
			return;

		SongTreeEditor.RenameObject(_workspace.Document, objectId, objectName);
		RefreshDocumentView($"Renamed object to {objectName.Trim()}", selected.Node);
	}

	/// <summary>F2 applies only to the focused song-tree list, using
	/// the same rename dialog as its context menu. Do not catch F2 at
	/// window level: a TextBox or Pattern editor might own keyboard focus.
	/// </summary>
	private async Task<string?> PromptRenameAsync(
		string title, string label, string currentName)
	{
		TextPromptDialog dialog = new(title, label, currentName);
		_activeRenamePrompt = dialog;
		try
		{
			return await dialog.ShowAuditionDialog<string?>(this);
		}
		finally
		{
			if (ReferenceEquals(_activeRenamePrompt, dialog))
				_activeRenamePrompt = null;
		}
	}

	private void OnTreeRenameKeyDown(TreeView tree, KeyEventArgs e)
	{
		if (!RenameKeyboardShortcut.IsRequested(
			e.Key, e.KeyModifiers, e.Handled))
			return;
		if (tree.SelectedItem is not TreeViewItem selectedControl
			|| selectedControl.Tag is not SongTreeItemViewModel selected
			|| !CanRenameTreeItem(selected)
			|| !ReferenceEquals(_selectedTree, tree)
			|| !ReferenceEquals(_selectedItem, selected))
			return;

		e.Handled = true;
		_ = RenameSelectedAsync();
	}

	// Tree templates and focus scopes may put focus on an ancestor or
	// descendant rather than on the selected TreeViewItem itself. Route
	// from the window preview before TreeViewItem can consume Enter.
	private static bool IsTreeNavigationSource(TreeView tree, Visual? source)
	{
		if (source is null) return false;
		if (ReferenceEquals(source, tree)
			|| tree.GetVisualAncestors().Any(v => ReferenceEquals(v, source)))
			return true;
		foreach (Visual visual in new[] { source }.Concat(source.GetVisualAncestors()))
		{
			if (ReferenceEquals(visual, tree)) return true;
			if (visual is Button or TextBox or ComboBox or MenuItem
				or Menu or Avalonia.Controls.ContextMenu or Avalonia.Controls.Primitives.ScrollBar)
				return false;
		}
		return false;
	}

	private async Task OnTreeActivationKeyDownAsync(
		SongTreeSection section, TreeView tree, KeyEventArgs e)
	{
		if (e.Handled || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None
			|| _renamePromptInProgress || _dragInProgress
			|| !ReferenceEquals(_mainContent.Content, _documentView)
			|| !IsTreeNavigationSource(tree, e.Source as Visual)
			|| tree.SelectedItem is not TreeViewItem row
			|| row.Tag is not SongTreeItemViewModel item
			|| !ReferenceEquals(_selectedTree, tree)
			|| !ReferenceEquals(_selectedItem, item))
			return;

		SongTreeActivationKind activation = SongTreeDefaultActivation.Resolve(section, item);
		if (activation == SongTreeActivationKind.None)
			return;

		e.Handled = true;
		ClearDragCandidate(item);
		await ActivateTreeItemAsync(activation, item);
	}

	private static bool CanRenameTreeItem(SongTreeItemViewModel item)
		=> item.IsFolder || !item.IsMissingReference;

	private async Task DeleteSelectedAsync()
	{
		if (_deletePromptInProgress) return;
		_deletePromptInProgress = true;
		try { await DeleteSelectedCoreAsync(); }
		finally { _deletePromptInProgress = false; }
	}

	private async Task DeleteSelectedCoreAsync()
	{
		SongTreeItemViewModel? selected = _selectedItem;
		if (selected?.Node is SongTreeFolder folder)
		{
			await DeleteFolderAsync(folder);
			return;
		}
		if (selected?.Node is not SongTreeObject objectNode)
			return;

		SongTreeFolder parent =
			SongTreeEditor.GetParent(_workspace.Document, objectNode)
			?? _workspace.Document.GetSectionRoot(
				SongTreeSections.ForKind(selected.Kind));

		if (selected.IsMissingReference)
		{
			ConfirmDialog missingDialog =
				new(
					"Remove missing tree entry",
					$"Remove the missing reference '{selected.DisplayName}' from this folder? "
					+ "Other unresolved references to the same object ID are not changed.",
					"Remove");
			if (!await missingDialog.ShowAuditionDialog<bool>(this))
				return;

			SongTreeEditor.RemoveNode(_workspace.Document, objectNode);
			RefreshDocumentView("Removed missing tree entry", parent);
			return;
		}

		ObjectId objectId = objectNode.ObjectId;
		SongReferenceAnalysis analysis =
			SongReferenceAnalyzer.Analyze(_workspace.Document);
		SongReference[] meaningfulReferences =
			analysis.References
				.Where(reference =>
					reference.TargetId == objectId
					&& reference.Kind != SongReferenceKind.Tree)
				.ToArray();

		string message = BuildDeleteMessage(
			selected.DisplayName,
			meaningfulReferences,
			analysis.HasOpaqueScriptReferences);
		ConfirmDialog deleteDialog =
			new("Delete object", message, "Delete");
		if (!await deleteDialog.ShowAuditionDialog<bool>(this))
			return;

		SongTreeEditor.DeleteObject(_workspace.Document, objectId);
		RefreshDocumentView($"Deleted {selected.DisplayName}", parent);
	}

	private async Task DeleteFolderAsync(SongTreeFolder folder)
	{
		SongDocument document = _workspace.Document;
		SongTreeFolder? parent = SongTreeEditor.GetParent(document, folder);
		if (parent is null || ReferenceEquals(parent, document.Root))
			return;

		IReadOnlySet<ObjectId> ids = document.GetFolderDeletionObjectIds(folder);
		if (ids.Count != 0)
		{
			SongReferenceAnalysis analysis = SongReferenceAnalyzer.Analyze(document);
			SongReference[] external = analysis.References.Where(reference =>
				ids.Contains(reference.TargetId) && reference.Kind != SongReferenceKind.Tree
				&& (reference.SourceObjectId is not ObjectId source || !ids.Contains(source))).ToArray();
			StringBuilder message = new();
			message.Append($"Delete folder '{folder.Name}' and {ids.Count} object{(ids.Count == 1 ? "" : "s")} from the song?");
			message.Append("\n\nAll nested folders and tree entries will be removed, as will any other tree placements of the deleted objects.");
			if (external.Length != 0)
			{
				message.Append("\n\nReferences from outside the folder:");
				foreach (SongReference reference in external.Take(8))
					message.Append($"\n • {DescribeReference(reference)} → {document.Objects[reference.TargetId].Name}");
				if (external.Length > 8)
					message.Append($"\n • {external.Length - 8} more reference(s)");
			}
			if (analysis.HasOpaqueScriptReferences)
				message.Append("\n\nScript objects may also contain references that cannot be analyzed exactly.");
			if (external.Length != 0 || analysis.HasOpaqueScriptReferences)
				message.Append("\n\nDeletion will not rewrite those references; they remain unresolved until restored or edited.");
			ConfirmDialog dialog = new("Delete folder", message.ToString(), "Delete");
			uint revision = document.DocumentRevision;
			if (!await dialog.ShowAuditionDialog<bool>(this)
				|| !ReferenceEquals(_workspace.Document, document)
				|| document.DocumentRevision != revision)
				return;
		}

		document.RemoveFolder(folder);
		RefreshDocumentView($"Deleted folder {folder.Name} ({ids.Count} object(s))", parent);
	}

	/// <summary>
	/// Duplicate the exact clicked tree occurrence (not another placement
	/// of the same definition). All clone, dependency and Sample preflight
	/// runs before the atomic document commit. Do not register this in the
	/// obsolete single-Synth-import Undo history; a unified whole-song
	/// history will supersede that separate mechanism.
	/// </summary>
	private void DuplicateTreeObject(SongTreeItemViewModel item, bool deep)
	{
		if (item.Node is not SongTreeObject occurrence
			|| item.IsMissingReference
			|| !_workspace.Document.TryGet(occurrence.ObjectId, out SongObject? original)
			|| original is null)
		{
			SetStatus("The selected object is no longer available to duplicate.");
			return;
		}
		if (deep && !SongObjectDuplicateTreePlacement.HasDeepOption(original))
		{
			SetStatus("This object has no deep duplication operation.");
			return;
		}

		try
		{
			SongImportBatchEdit receipt = deep
				? SongObjectDeepDuplication.Commit(
					SongObjectDeepDuplication.Prepare(_workspace.Document, original.Id),
					occurrence)
				: SongObjectDuplication.Commit(
					SongObjectDuplication.Prepare(_workspace.Document, original.Id),
					occurrence);

			ObjectId copiedId = receipt.ImportedObjectIds[0];
			SongTreeObject selectedCopy =
				SongObjectDuplicateTreePlacement.FindCommittedRoot(
					_workspace.Document, copiedId, occurrence);
			RefreshDocumentView(
				deep
					? $"Deep-duplicated {original.Name} as {selectedCopy.Name}"
						+ $" ({receipt.ImportedObjectIds.Count} object(s))"
					: $"Duplicated {original.Name} as {selectedCopy.Name}",
				selectedCopy);
		}
		catch (Exception error)
		{
			SetStatus($"Cannot {(deep ? "deep-duplicate" : "duplicate")} "
				+ $"{original.Name}: {error.Message}");
		}
	}

	private SongTreeFolder GetFolderForNewChild(SongTreeSection section)
		=> SongTreeEditor.ResolveCreationFolder(
			_workspace.Document, section, _selectedItem?.Node);

	private string BuildDeleteMessage(
		string displayName,
		IReadOnlyList<SongReference> references,
		bool hasOpaqueScriptReferences)
	{
		StringBuilder message = new();
		message.Append("Delete '");
		message.Append(displayName);
		message.Append("' from the song?");

		if (references.Count != 0)
		{
			message.Append("\n\nThis object is still referenced by:\n");
			int shown = Math.Min(references.Count, 8);
			for (int index = 0; index < shown; index++)
			{
				message.Append(" • ");
				message.Append(DescribeReference(references[index]));
				message.Append('\n');
			}
			if (shown < references.Count)
			{
				message.Append(" • ");
				message.Append(references.Count - shown);
				message.Append(" more reference(s)\n");
			}
		}

		if (hasOpaqueScriptReferences)
		{
			message.Append(
				"\nOne or more script objects exist. Script references cannot yet be analyzed exactly, so they may also refer to this ID.\n");
		}

		if (references.Count != 0 || hasOpaqueScriptReferences)
		{
			message.Append(
				"\nDeletion will not rewrite those references. They will remain as unresolved object IDs until the object is restored or the references are edited.");
		}
		else
		{
			message.Append("\n\nNo musical references to this object were found.");
		}

		return message.ToString();
	}

	private string DescribeReference(SongReference reference)
	{
		string sourceName = "Song";
		if (reference.SourceObjectId is ObjectId sourceId)
		{
			if (_workspace.Document.TryGet(sourceId, out SongObject? source)
				&& source is not null)
			{
				sourceName = source.Name;
			}
			else
			{
				sourceName = $"Object <{sourceId.Value}>";
			}
		}

		return reference.Kind switch
		{
			SongReferenceKind.RootSequence => "the song root sequence",
			SongReferenceKind.PatternNoteSource => $"{sourceName}: pattern note source",
			SongReferenceKind.SequencePattern => $"{sourceName}: sequence pattern entry",
			SongReferenceKind.InstrumentSource => $"{sourceName}: instrument tone source",
			SongReferenceKind.InstrumentVolumeEnvelope => $"{sourceName}: volume envelope",
			SongReferenceKind.InstrumentPitchEnvelope => $"{sourceName}: pitch envelope",
			SongReferenceKind.InstrumentPanningEnvelope => $"{sourceName}: panning envelope",
			SongReferenceKind.InstrumentFilterEnvelope => $"{sourceName}: filter envelope",
			SongReferenceKind.Tree => $"{sourceName}: tree placement",
			_ => sourceName,
		};
	}

	internal void RefreshDocumentView(
		string status,
		SongTreeNode? selectNode = null)
	{
		bool returningFromEditor = !ReferenceEquals(_mainContent.Content, _documentView);
		if (_documentView is not null && !TrySetEditorContent(_documentView,
			() => RefreshDocumentView(status, selectNode)))
			return;
		// A refresh after a discrete main-view operation records its final
		// state. Returning from an editor was recorded by the transition.
		// New/Open and history replay replace the document, so do not record
		// another checkpoint when rebuilding their views.
		if (!returningFromEditor && ReferenceEquals(_observedDocument, _workspace.Document))
			_workspace.RecordSongCheckpoint(selectNode ?? _selectedItem?.Node);
		TrackWorkspaceDocument();
		ClearTreeDropHighlight();
		foreach (List<(SongTreeItemViewModel Item, Border Marker)> rows
			in _treeRowTargets.Values)
			rows.Clear();
		// Preserve the six fixed section heading overlays; old row overlays
		// belong to detached tree controls after refresh.
		foreach (Border marker in _dropOverlays.Keys
			.Except(_treeRootTargets.Values).ToArray())
			_dropOverlays.Remove(marker);
		UpdateWindowTitle();

		_selectedItem = null;
		_selectedTree = null;
		TreeView? selectedTree = null;
		TreeViewItem? selectedControl = null;
		SongTreeItemViewModel? selectedItem = null;

		foreach (SongTreeSection section in SongTreeSections.DocumentOrder)
		{
			TreeView tree = _trees[section];
			tree.SelectedItem = null;

			SongTreeItemViewModel sectionRoot =
				SongTreeItemViewModel.Create(
					_workspace.Document,
					_workspace.Document.GetSectionRoot(section));

			TreeViewItem? localSelectedControl = null;
			SongTreeItemViewModel? localSelectedItem = null;
			object[] children = new object[sectionRoot.Children.Count];
			for (int index = 0; index < sectionRoot.Children.Count; index++)
			{
				children[index] = BuildTreeItem(
					tree,
					section,
					sectionRoot.Children[index],
					selectNode,
					ref localSelectedControl,
					ref localSelectedItem);
			}
			tree.ItemsSource = children;

			if (localSelectedControl is not null && localSelectedItem is not null)
			{
				selectedTree = tree;
				selectedControl = localSelectedControl;
				selectedItem = localSelectedItem;
			}
		}

		if (selectedTree is not null
			&& selectedControl is not null
			&& selectedItem is not null)
		{
			selectedTree.SelectedItem = selectedControl;
			SelectTreeItem(selectedItem, selectedTree);
			if (returningFromEditor)
				RestoreTreeSelectionFocus(selectedTree, selectedItem.Node);
		}

		SetStatus(status);
		UpdateSongUndoActions();
	}

	private TreeViewItem BuildTreeItem(
		TreeView tree,
		SongTreeSection section,
		SongTreeItemViewModel item,
		SongTreeNode? selectNode,
		ref TreeViewItem? selectedControl,
		ref SongTreeItemViewModel? selectedItem)
	{
		TextBlock header =
			new()
			{
				Text = item.IsMissingReference
					? $"⚠ {item.DisplayName}"
					: item.DisplayName,
				FontStyle = item.IsMissingReference
					? FontStyle.Italic
					: FontStyle.Normal,
			};

		// The type-coloured inset belongs to the *name*, not the tree row:
		// preserve row selection/drag affordances and uncoloured folders.
		// Missing references retain their warning presentation.
		Control headerContent = header;
		if (!item.IsFolder && !item.IsMissingReference
			&& item.ObjectId is ObjectId objectId
			&& _workspace.Document.TryGet(objectId, out SongObject? songObject)
			&& SongObjectTypePalette.ForObject(songObject) is Color typeColour)
		{
			header.Foreground = Brushes.Black;
			headerContent = new Border
			{
				Background = new SolidColorBrush(typeColour),
				Padding = new Thickness(3, 1),
				CornerRadius = new CornerRadius(2),
				Child = header,
			};
		}

		// A visible top/bottom insertion guide or enclosing folder outline
		// is drawn on this header, independently of theme selection colours.
		// The guide is a separate, non-hit-testable Grid child. It draws
		// over the name without changing the measured size of the row:
		// changing BorderThickness on the content Border caused jitter.
		Grid markerLayer = new();
		markerLayer.Children.Add(headerContent);
		Border overlay = new()
		{
			IsHitTestVisible = false,
			BorderBrush = Brushes.DodgerBlue,
		};
		markerLayer.Children.Add(overlay);
		Border dropMarker = new()
		{
			Child = markerLayer,
			Background = Brushes.Transparent,
			Padding = new Thickness(1),
		};
		_dropOverlays.Add(dropMarker, overlay);
		_treeRowTargets[tree].Add((item, dropMarker));
		TreeViewItem result =
			new()
			{
				Header = dropMarker,
				IsExpanded = item.IsFolder,
				Tag = item,
			};

		if (selectNode is not null && ReferenceEquals(item.Node, selectNode))
		{
			selectedControl = result;
			selectedItem = item;
		}

		object[] children = new object[item.Children.Count];
		for (int index = 0; index < item.Children.Count; index++)
		{
			children[index] = BuildTreeItem(
				tree,
				section,
				item.Children[index],
				selectNode,
				ref selectedControl,
				ref selectedItem);
		}
		result.ItemsSource = children;

		// TreeViewItem class handlers can mark PointerPressed handled while
		// selecting the row. A plain PointerPressed += listener then never
		// sees the press and no drag can begin. Tunnel through all nested rows
		// (outer first, deepest last), even for already-handled events.
		result.AddHandler(
			InputElement.PointerPressedEvent,
			(_, e) => OnTreePointerPressed(tree, result, item, e),
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		result.DoubleTapped += async (_, e) =>
			await OnTreeDoubleTappedAsync(
				section,
				tree,
				result,
				item,
				e);


		result.ContextMenu = BuildTreeContextMenu(section, tree, item, result);
		return result;
	}

	private ContextMenu BuildTreeContextMenu(
		SongTreeSection section,
		TreeView tree,
		SongTreeItemViewModel item,
		TreeViewItem control)
	{
		MenuItem newFolder = new() { Header = "New Folder..." };
		newFolder.Click += async (_, _) =>
		{
			tree.SelectedItem = control;
			SelectTreeItem(item, tree);
			await CreateFolderAsync(section);
		};

		MenuItem rename =
			new()
			{
				Header = "Rename...",
				IsEnabled = CanRenameTreeItem(item),
			};
		rename.Click += async (_, _) =>
		{
			tree.SelectedItem = control;
			SelectTreeItem(item, tree);
			await RenameSelectedAsync();
		};

		MenuItem delete =
			new()
			{
				Header = item.Node is SongTreeFolder folder
					? (_workspace.Document.GetFolderDeletionObjectIds(folder).Count == 0
						? "Delete Folder" : "Delete Folder...")
					: item.IsMissingReference ? "Remove from Tree..." : "Delete Object...",
			};
		delete.Click += async (_, _) =>
		{
			tree.SelectedItem = control;
			SelectTreeItem(item, tree);
			await DeleteSelectedAsync();
		};

		List<object> items = [];
		SongTreeActivationKind activation =
			SongTreeDefaultActivation.Resolve(
				section,
				item);
		if (activation != SongTreeActivationKind.None)
		{
			MenuItem edit =
				new()
				{
					Header =
						SongTreeDefaultActivation.GetMenuHeader(
							activation),
					FontWeight =
						FontWeight.Bold,
				};
			edit.Click += async (_, _) =>
			{
				tree.SelectedItem = control;
				SelectTreeItem(item, tree);
				await ActivateTreeItemAsync(
					activation,
					item);
			};
			items.Add(edit);
			items.Add(new Separator());
		}
		items.Add(newFolder);
		items.Add(rename);

		// Duplicating an organizational tree occurrence creates one new
		// definition. Deep duplication is offered only where reference
		// traversal has meaningful semantics for the runtime object type.
		if (item.Node is SongTreeObject sourceOccurrence
			&& !item.IsMissingReference
			&& _workspace.Document.TryGet(sourceOccurrence.ObjectId,
				out SongObject? source)
			&& source is not null)
		{
			MenuItem shallow = new() { Header = "Duplicate" };
			shallow.Click += (_, _) =>
			{
				tree.SelectedItem = control;
				SelectTreeItem(item, tree);
				DuplicateTreeObject(item, deep: false);
			};
			items.Add(shallow);

			if (SongObjectDuplicateTreePlacement.HasDeepOption(source))
			{
				MenuItem deep = new() { Header = "Duplicate (deep)" };
				deep.Click += (_, _) =>
				{
					tree.SelectedItem = control;
					SelectTreeItem(item, tree);
					DuplicateTreeObject(item, deep: true);
				};
				items.Add(deep);
			}
		}

		items.Add(new Separator());
		items.Add(delete);

		return new ContextMenu
		{
			ItemsSource = items,
		};
	}

	private async Task ActivateTreeItemAsync(
		SongTreeActivationKind activation,
		SongTreeItemViewModel item)
	{
		switch (activation)
		{
			case SongTreeActivationKind.Sequence:
				ShowSequenceEditor(item);
				break;
			case SongTreeActivationKind.Pattern:
				ShowPatternEditor(item);
				break;
			case SongTreeActivationKind.Instrument:
				ShowInstrumentEditor(item);
				break;
			case SongTreeActivationKind.Envelope:
				ShowEnvelopeEditor(item);
				break;
			case SongTreeActivationKind.Sample:
				await ShowSampleEditorAsync(item);
				break;
			case SongTreeActivationKind.FmSynth:
				ShowFmSynthEditor(item);
				break;
			case SongTreeActivationKind.Filter:
				ShowFilterEditor(item);
				break;
			case SongTreeActivationKind.None:
				break;
			default:
				throw new ArgumentOutOfRangeException(
					nameof(activation));
		}
	}

	private void ShowSequenceEditor(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject))
		{
			SetStatus("The selected sequence is not available.");
			return;
		}

		if (songObject is DataSequenceDefinition sequence)
		{
			ShowSequenceEditor(sequence, item.Node);
			return;
		}

		if (songObject is ScriptSequenceDefinition scriptSequence)
		{
			ShowScriptEditor(scriptSequence, item.Node);
			return;
		}

		SetStatus("The selected sequence type is not editable.");
	}

	internal void ShowSequenceEditor(
		DataSequenceDefinition sequence,
		SongTreeNode? selectNode)
	{
		SequenceEditorControl editor =
			new(
				_workspace,
				sequence,
				() => RefreshDocumentView(
					$"Edited sequence {sequence.Name}",
					selectNode),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				},
				(entryIndex, patternId) =>
					ShowSequencePattern(
						sequence,
						selectNode,
						entryIndex,
						patternId),
				_uiConfiguration);
		if (!TrySetEditorContent(editor))
			return;
		editor.FocusHistoryTarget();
		UpdateWindowTitle();
		SetStatus($"Editing sequence {sequence.Name}");
	}

	private void ShowSequencePattern(
		DataSequenceDefinition sequence,
		SongTreeNode? sequenceNode,
		int entryIndex,
		ObjectId patternId)
	{
		if (!_workspace.Document.TryGet(
			patternId,
			out SongObject? songObject)
			|| songObject is not PatternDefinition)
		{
			SetStatus(
				$"Sequence order {entryIndex} references a missing pattern.");
			return;
		}

		if (songObject is ScriptPatternDefinition scriptPattern)
		{
			ShowScriptEditor(
				scriptPattern,
				sequenceNode,
				() => ShowSequenceEditor(sequence, sequenceNode),
				"← Sequence");
			return;
		}

		if (songObject is not DataPatternDefinition pattern)
		{
			SetStatus("The referenced pattern type is not editable.");
			return;
		}

		PatternEditorContext context =
			PatternEditorContext.ForSequence(
				_workspace.Document,
				sequence,
				entryIndex);
		ShowPatternEditor(
			context,
			() => ShowSequenceEditor(sequence, sequenceNode),
			"← Sequence",
			$"Editing sequence {sequence.Name} from order {entryIndex}");
	}

	private void ShowPatternEditor(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject))
		{
			SetStatus("The selected pattern is not available.");
			return;
		}

		if (songObject is DataPatternDefinition pattern)
		{
			ShowPatternEditor(pattern, item.Node);
			return;
		}

		if (songObject is ScriptPatternDefinition scriptPattern)
		{
			ShowScriptEditor(scriptPattern, item.Node);
			return;
		}

		SetStatus("The selected pattern type is not editable.");
	}

	private void ShowPatternEditor(
		DataPatternDefinition pattern,
		SongTreeNode? selectNode,
		Action? closeOverride = null,
		string backLabel = "← Document",
		PatternEditorOpenState? initialState = null)
	{
		PatternEditorContext context =
			PatternEditorContext.ForPattern(
				_workspace.Document,
				pattern);
		Action close =
			closeOverride
				?? (() => RefreshDocumentView(
					$"Edited pattern {pattern.Name}",
					selectNode));
		Action<PatternEditorSwitchRequest>? switchPattern =
			selectNode is SongTreeObject currentNode
				? request =>
					SwitchTreePattern(
						currentNode,
						request,
						closeOverride,
						backLabel)
				: null;
		ShowPatternEditor(
			context,
			close,
			backLabel,
			$"Editing pattern {pattern.Name}",
			switchPattern,
			initialState);
	}

	internal void ShowPatternEditor(
		PatternEditorContext context,
		Action close,
		string backLabel,
		string status,
		Action<PatternEditorSwitchRequest>? switchPattern = null,
		PatternEditorOpenState? initialState = null)
	{
		long request = ++_patternOpenRequest;
		long diagnosticRequest = Ui1Diagnostics.NewEditorId();
		Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.Request,
			context.DiagnosticId, request);
		int elevatedMs = int.TryParse(Environment.GetEnvironmentVariable("HERESY_SDL_EDITOR_BUFFER_MS"),
			out int configured) && configured is >= 20 and <= 2000 ? configured : 200;
		// The selected backend decides whether protection is supported
		// and enabled. Merely asking must not initialize an idle device.
		IAudioBufferReservation? reserve =
			(_playbackTransport as IPlaybackBufferReservationTransport)?.ReserveBuffer(elevatedMs);
		if (reserve is null)
		{
			OpenPatternEditorMeasured(diagnosticRequest, context, close, backLabel, status, switchPattern, initialState);
			return;
		}
		_ = OpenPatternEditorProtectedAsync(reserve, request, diagnosticRequest, context, close,
			backLabel, status, switchPattern, initialState);
	}

	private async Task OpenPatternEditorProtectedAsync(
		IAudioBufferReservation reserve, long request, long diagnosticRequest, PatternEditorContext context,
		Action close, string backLabel, string status,
		Action<PatternEditorSwitchRequest>? switchPattern,
		PatternEditorOpenState? initialState)
	{
		using (reserve)
		{
			var document = _workspace.Document;
			var previousContent = _mainContent.Content;
			var previousSelection = _selectedItem?.Node;
			long epoch = _editorNavigationEpoch;
			bool Current() => !_windowClosed && request == _patternOpenRequest
				&& ReferenceEquals(document, _workspace.Document);
			TimeSpan timeout = TimeSpan.FromMilliseconds(100);
			long began = Stopwatch.GetTimestamp();
			try
			{
				// The explicit test switch exercises fallback without requiring
				// a song that is too expensive to reach the elevated target.
				bool forcePause = Environment.GetEnvironmentVariable("HERESY_SDL_EDITOR_FORCE_PAUSE") == "1";
				bool prefilled = !forcePause && await reserve.WaitUntilFilledAsync(timeout);
				if (!Current() || epoch != _editorNavigationEpoch
					|| !ReferenceEquals(previousContent, _mainContent.Content)
					|| !ReferenceEquals(previousSelection, _selectedItem?.Node))
				{
					Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.Cancelled);
					return;
				}
				double prefillMs = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
				long pauseBegan = Stopwatch.GetTimestamp();
				bool paused = false, recovered = false, gcReady = false;
				double gcMs = 0;
				string? gcSetting = Environment.GetEnvironmentVariable("HERESY_SDL_EDITOR_GC_GENERATION");
				bool forceGc = int.TryParse(gcSetting, out int generation)
					&& generation >= 0 && generation <= GC.MaxGeneration;
				// A failed or cancelled acquisition must not strand a device.
				// The nested scope resumes before the elevated reserve is released.
				using (IDisposable? pauseScope = prefilled ? null : reserve.PauseScope())
				{
					paused = pauseScope is not null;
					if (!OpenPatternEditorMeasured(diagnosticRequest, context, close, backLabel, status, switchPattern, initialState))
						return;
					var editor = _mainContent.Content;
					long installedEpoch = _editorNavigationEpoch;
					bool StillInstalled() => Current() && installedEpoch == _editorNavigationEpoch
						&& ReferenceEquals(editor, _mainContent.Content);
					// Best effort layout/render settling, not a compositor fence.
					await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
					await Task.Delay(25);
					if (!StillInstalled())
					{
						Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.Cancelled, detail: 1);
						return;
					}

					// Always give the producer a second bounded chance, including
					// during a physical pause. A timeout still releases the pause.
					recovered = await reserve.WaitUntilFilledAsync(timeout);
					if (forceGc && prefilled && recovered && reserve.IsActive && StillInstalled())
					{
						gcReady = true;
						long gcStart = Stopwatch.GetTimestamp();
						GC.Collect(generation, GCCollectionMode.Forced,
							blocking: true, compacting: false);
						gcMs = Stopwatch.GetElapsedTime(gcStart).TotalMilliseconds;
						recovered = await reserve.WaitUntilFilledAsync(timeout);
					}
				}
				Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.ProtectionComplete,
					detail: prefilled ? 1 : 0, extra: recovered ? 1 : 0);
				if (!string.IsNullOrWhiteSpace(
					Environment.GetEnvironmentVariable("HERESY_SDL_PUSH_CSV")))
					Console.Error.WriteLine($"Elastic Pattern: prefill={prefilled} ({prefillMs:F1} ms), "
						+ $"forced pause test={forcePause}, paused={paused}, "
						+ $"pause scope={(paused ? Stopwatch.GetElapsedTime(pauseBegan).TotalMilliseconds : 0):F1} ms, "
						+ $"GC requested={forceGc}, ready={gcReady}, GC call={gcMs:F1} ms, "
						+ $"recovered={recovered}, total={Stopwatch.GetElapsedTime(began).TotalMilliseconds:F1} ms.");
			}
			catch (Exception error)
			{
				Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.ProtectionFailed);
				Console.Error.WriteLine($"Elastic Pattern editor open failed: {error}");
				if (Current()) SetStatus($"Could not open Pattern editor: {error.Message}");
			}
		}
	}

	private bool OpenPatternEditorMeasured(long diagnosticRequest,
		PatternEditorContext context, Action close, string backLabel, string status,
		Action<PatternEditorSwitchRequest>? switchPattern, PatternEditorOpenState? initialState)
	{
		try
		{
			return OpenPatternEditorCore(diagnosticRequest, context, close, backLabel, status, switchPattern, initialState);
		}
		catch
		{
			Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.Failed);
			throw;
		}
	}

	private bool OpenPatternEditorCore(
		long diagnosticRequest, PatternEditorContext context,
		Action close,
		string backLabel,
		string status,
		Action<PatternEditorSwitchRequest>? switchPattern,
		PatternEditorOpenState? initialState)
	{
		PatternEditorControl editor;
		using (Ui1Diagnostics.BeginEditorPhase(diagnosticRequest, Ui1Diagnostics.EditorPhase.HostConstruct))
			editor = new(
				this,
				_workspace,
				context,
				close,
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				},
				backLabel,
				_uiConfiguration,
				_playbackTransport is null
					? null
					: schedule =>
					{
						_compilationWarmup.Cancel();
						return _playbackTransport.PlayAdHocAsync(_workspace.Document, schedule);
					},
				_playbackTransport is null
					? null
					: new PatternLiveAuditionActions(
						liveEvent =>
						{
							_compilationWarmup.Cancel();
							return _playbackTransport.SendLiveEventAsync(_workspace.Document, liveEvent);
						}),
				switchPattern,
				initialState,
				manualRowAudition: _playbackTransport is IManualPatternPlaybackTransport manual
					? (cursor, timestamp, selectedChannel, capture) =>
					{
						_compilationWarmup.Cancel();
						return manual.AuditionPatternRowAsync(
							_workspace.Document, cursor.PatternId, cursor.PatternRow,
							cursor.SequenceId, cursor.SequenceEntryIndex, timestamp, selectedChannel, capture);
					}
					: null,
				inputAudition: _playbackTransport is IManualPatternPlaybackTransport input
					? new PatternInputAuditionActions(
						(cursor, evt) =>
						{
							_compilationWarmup.Cancel();
							return input.SendPatternHoldEventAsync(_workspace.Document, cursor.PatternId,
								cursor.PatternRow, cursor.SequenceId, cursor.SequenceEntryIndex, evt);
						},
						(cursor, channel) =>
						{
							input.TryReadManualChannelVolume(_workspace.Document, cursor.PatternId,
								cursor.SequenceId, channel, out double volume);
							return volume;
						},
						(cursor, channel) =>
						{
							input.TryReadManualChannelSource(_workspace.Document, cursor.PatternId,
								cursor.SequenceId, channel, out ObjectId source);
							return source;
						})
					: null,
				midiConnected: _midiPreview.InputConnected,
				recordingTransport: _playbackTransport as IRecordingHeadTransport,
				isSchedulingAutomaticRows: () => _playbackTransport?.IsSchedulingAutomaticRows == true,
				startOrdinaryPlayback: _playbackTransport is null ? null : PlayFromCurrentRowAsync,
				stopOrdinaryPlayback: _playbackTransport is null ? null : () => _playbackTransport.StopAsync(),
				panicPlayback: _playbackTransport is null ? null : () => HandlePlaybackKeyAsync(Key.F8));
		Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.Constructed,
			editor.DiagnosticId);
		if (!TrySetEditorContent(editor))
		{
			// A normal deferred history/recording transition can install this
			// same instance later; the host's Installed event is authoritative.
			Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.NotInstalled,
				editor.DiagnosticId);
			return false;
		}
		UpdateWindowTitle();
		SetStatus(status);
		Ui1Diagnostics.EditorMilestone(diagnosticRequest, Ui1Diagnostics.EditorLife.Installed,
			editor.DiagnosticId);
		return true;
	}

	private void SwitchTreePattern(
		SongTreeObject currentNode,
		PatternEditorSwitchRequest request,
		Action? closeOverride,
		string backLabel)
	{
		int delta = request.Delta;
		SongTreeObject? targetNode =
			PatternTreeNavigation.FindAdjacent(
				_workspace.Document,
				currentNode,
				delta);
		if (targetNode is null)
		{
			SetStatus(
				delta > 0
					? "There is no next tracker-editable pattern in the Patterns tree."
					: "There is no previous tracker-editable pattern in the Patterns tree.");
			return;
		}

		if (!_workspace.Document.TryGet(
				targetNode.ObjectId,
				out SongObject? songObject)
			|| songObject is not DataPatternDefinition pattern)
		{
			SetStatus(
				"The adjacent pattern is no longer available.");
			return;
		}

		ShowPatternEditor(
			pattern,
			targetNode,
			closeOverride,
			backLabel,
			request.State);
	}

	private void ShowScriptEditor(
		ScriptPatternDefinition pattern,
		SongTreeNode? selectNode,
		Action? closeOverride = null,
		string backLabel = "← Document")
	{
		ScriptEditorControl editor =
			new(
				_workspace,
				pattern,
				closeOverride
					?? (() => RefreshDocumentView(
						$"Edited script pattern {pattern.Name}",
						selectNode)),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				},
				backLabel,
				() => _ = HandlePlaybackKeyAsync(Key.F6),
				() => _ = HandleFileMenuCommandAsync(FileMenuCommand.Save));
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing script pattern {pattern.Name}");
	}

	private void ShowScriptEditor(
		ScriptSequenceDefinition sequence,
		SongTreeNode? selectNode,
		Action? closeOverride = null,
		string backLabel = "← Document")
	{
		ScriptEditorControl editor =
			new(
				_workspace,
				sequence,
				closeOverride
					?? (() => RefreshDocumentView(
						$"Edited script sequence {sequence.Name}",
						selectNode)),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				},
				backLabel,
				() => _ = HandlePlaybackKeyAsync(Key.F6),
				() => _ = HandleFileMenuCommandAsync(FileMenuCommand.Save));
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing script sequence {sequence.Name}");
	}

	private void ShowFilterEditor(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject)
			|| songObject is not FilterDefinition filter)
		{
			SetStatus("The selected Filter is not available.");
			return;
		}

		ShowFilterEditor(filter, item.Node);
	}

	internal void ShowFilterEditor(
		FilterDefinition filter, SongTreeNode? selectNode)
	{
		FilterEditorControl editor = new(
			_workspace,
			filter,
			() => RefreshDocumentView(
				$"Edited Filter {filter.Name}", selectNode),
			message =>
			{
				UpdateWindowTitle();
				SetStatus(message);
			});
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing Filter {filter.Name}");
	}

	private void ShowInstrumentEditor(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject))
		{
			SetStatus("The selected instrument is not available.");
			return;
		}

		switch (songObject)
		{
			case InstrumentDefinition table:
				ShowInstrumentEditor(table, item.Node);
				break;
			case ScriptInstrumentDefinition scripted:
				ShowInstrumentEditor(scripted, item.Node);
				break;
			default:
				SetStatus("The selected Instrument type is not editable.");
				break;
		}
	}

	internal void ShowInstrumentEditor(
		InstrumentDefinition instrument,
		SongTreeNode? selectNode)
	{
		InstrumentEditorControl editor =
			new(
				_workspace,
				instrument,
				() => RefreshDocumentView(
					$"Edited instrument {instrument.Name}",
					selectNode),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				});
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing instrument {instrument.Name}");
	}

	private void ShowInstrumentEditor(
		ScriptInstrumentDefinition definition,
		SongTreeNode? selectNode)
	{
		ScriptInstrumentEditorControl editor = new(
			_workspace, definition,
			() => RefreshDocumentView(
				$"Edited Instrument {definition.Name}", selectNode),
			message =>
			{
				UpdateWindowTitle();
				SetStatus(message);
			});
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing script Instrument {definition.Name}");
	}

	private void ShowEnvelopeEditor(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject))
		{
			SetStatus("The selected envelope is not available.");
			return;
		}

		switch (songObject)
		{
			case NodeEnvelopeDefinition nodes:
				ShowEnvelopeEditor(nodes, item.Node);
				break;
			case ScriptEnvelopeDefinition script:
				ShowEnvelopeEditor(script, item.Node);
				break;
			default:
				SetStatus("The selected envelope type is not editable.");
				break;
		}
	}

	internal void ShowEnvelopeEditor(
		NodeEnvelopeDefinition envelope,
		SongTreeNode? selectNode)
	{
		EnvelopeEditorControl editor =
			new(
				_workspace,
				envelope,
				() => RefreshDocumentView(
					$"Edited envelope {envelope.Name}",
					selectNode),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				});
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing envelope {envelope.Name}");
	}

	internal void ShowEnvelopeEditor(
		ScriptEnvelopeDefinition envelope, SongTreeNode? selectNode)
	{
		ScriptEnvelopeEditorControl editor =
			new(_workspace, envelope,
				() => RefreshDocumentView(
					$"Edited envelope {envelope.Name}", selectNode),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				});
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing script Envelope {envelope.Name}");
	}

	private void ShowFmSynthEditor(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject)
			|| songObject is not FmSynthDefinition synth)
		{
			SetStatus("The selected synth is not available.");
			return;
		}

		ShowFmSynthEditor(
			synth,
			item.Node);
	}

	internal void ShowFmSynthEditor(
		FmSynthDefinition synth,
		SongTreeNode? selectNode)
	{
		var document = _workspace.Document;
		FmSynthEditorControl editor =
			new(
				_workspace,
				synth,
				() => RefreshDocumentView(
					$"Edited synth {synth.Name}",
					selectNode),
				message =>
				{
					UpdateWindowTitle();
					SetStatus(message);
				},
				_playbackTransport is null
					? null
					: new PatternLiveAuditionActions(
						liveEvent =>
						{
							_compilationWarmup.Cancel();
							return SendEditorAuditionAsync(document, liveEvent);
						}),
				_playbackTransport is ILiveSynthEditTransport synthEdits
					? () => synthEdits.PublishSynthEditAsync(
						_workspace.Document, synth.Id)
					: null);
		if (!TrySetEditorContent(editor))
			return;
		UpdateWindowTitle();
		SetStatus($"Editing synth {synth.Name}");
	}

	private async Task ShowSampleEditorAsync(SongTreeItemViewModel item)
	{
		if (item.ObjectId is not ObjectId id
			|| !_workspace.Document.TryGet(id, out SongObject? songObject)
			|| songObject is not SampleDefinition sample)
		{
			SetStatus("The selected sample is not available.");
			return;
		}

		await ShowSampleEditorAsync(sample, item.Node);
	}

	private async Task ShowSampleEditorAsync(
		SampleDefinition sample,
		SongTreeNode? selectNode,
		bool initialImport = false)
	{
		var document = _workspace.Document;
		SampleEditorDialog dialog = new(
			_workspace, sample,
			_playbackTransport is null
				? null
				: new PatternLiveAuditionActions(liveEvent =>
				{
					_compilationWarmup.Cancel();
					return SendEditorAuditionAsync(document, liveEvent);
				}),
			_playbackTransport is null
				? null : () => { _midiPreview.InvalidateTransport(); return _playbackTransport.StopAsync(); },
			initialImport: initialImport);
		await dialog.ShowAuditionDialog(this);
		RefreshDocumentView($"Updated sample {sample.Name}", selectNode);
		if (selectNode is not null && _selectedTree is TreeView origin)
			RestoreTreeSelectionFocus(origin, selectNode);
	}

    private Task SendEditorAuditionAsync(SongDocument document, LivePlaybackEvent evt)
    {
        if (_playbackTransport is null || !ReferenceEquals(document, _workspace.Document) || _windowClosed)
            return Task.CompletedTask;
        return _playbackTransport.SendLiveEventAsync(document, evt);
    }

	private static SongTreeObject? FindTreeObject(
		SongTreeFolder folder,
		ObjectId id)
	{
		foreach (SongTreeNode child in folder.Children)
		{
			if (child is SongTreeObject songObject && songObject.ObjectId == id)
				return songObject;
			if (child is SongTreeFolder childFolder)
			{
				SongTreeObject? nested = FindTreeObject(childFolder, id);
				if (nested is not null)
					return nested;
			}
		}

		return null;
	}

	private void OnTreePointerPressed(
		TreeView tree,
		TreeViewItem control,
		SongTreeItemViewModel item,
		PointerPressedEventArgs e)
	{
		tree.SelectedItem = control;
		SelectTreeItem(item, tree);

		if (!e.GetCurrentPoint(tree).Properties.IsLeftButtonPressed)
		{
			ClearDragCandidate(item);
			return;
		}

		_dragCandidate = item;
		_dragTree = tree;
		_dragStart = e.GetPosition(tree);
	}

	private async Task OnTreeDoubleTappedAsync(
		SongTreeSection section,
		TreeView tree,
		TreeViewItem control,
		SongTreeItemViewModel item,
		TappedEventArgs e)
	{
		tree.SelectedItem = control;
		SelectTreeItem(item, tree);
		ClearDragCandidate(item);

		SongTreeActivationKind activation =
			SongTreeDefaultActivation.Resolve(
				section,
				item);
		if (activation == SongTreeActivationKind.None)
			return;

		e.Handled = true;
		await ActivateTreeItemAsync(
			activation,
			item);
	}

	private void OnCapturedTreePointerMoved(TreeView tree, PointerEventArgs e)
	{
		if (!ReferenceEquals(_dragTree, tree))
			return;

		Point current = e.GetPosition(tree);
		if (!_dragInProgress)
		{
			if (_dragCandidate is null)
				return;
			// The candidate was established by a left-button press. In some
			// backends a synthesized PointerMoved has no button flags even
			// while held; the actual release/capture-loss events govern
			// the end of the gesture instead.

			double dx = current.X - _dragStart.X;
			double dy = current.Y - _dragStart.Y;
			if (dx * dx + dy * dy < 36.0)
				return;

			_draggingNode = _dragCandidate.Node;
			_dragCandidate = null;
			_dragPointer = e.Pointer;
			// Tree-only moves never cross sections, so unlike a native
			// drag operation we can retain capture and keep receiving pointer
			// moves/releases even when the cursor leaves the tree viewport.
			// The old row's PointerCaptureLost can bubble through the
			// tree before Avalonia installs the new capture. Ignore that
			// intermediate notification and verify capture after it settles.
			_startingTreeCapture = true;
			try
			{
				e.Pointer.Capture(tree);
			}
			finally
			{
				_startingTreeCapture = false;
			}
			if (!ReferenceEquals(e.Pointer.Captured, tree))
			{
				CancelTreeDrag();
				return;
			}
			_dragInProgress = true;
			_dragAutoScrollLastTick = DateTimeOffset.UtcNow;
			_dragAutoScrollTimer.Start();
		}

		_dragPosition = current;
		UpdateCapturedTreeDropTarget();
		e.Handled = true;
	}

	private void OnCapturedTreePointerReleased(TreeView tree, PointerReleasedEventArgs e)
	{
		if (!ReferenceEquals(tree, _dragTree))
			return;
		if (!_dragInProgress)
		{
			CancelTreeDrag();
			return;
		}

		_dragPosition = e.GetPosition(tree);
		UpdateCapturedTreeDropTarget();
		SongTreeDropPlan? plan = _pendingTreeDrop;
		SongTreeNode? moving = _draggingNode;
		CancelTreeDrag();
		e.Handled = true;
		if (plan is null || moving is null || !plan.Value.CanApply(_workspace.Document, moving))
			return;

		try
		{
			uint before = _workspace.Document.DocumentRevision;
			plan.Value.Apply(_workspace.Document, moving);
			if (_workspace.Document.DocumentRevision != before)
				RefreshAfterTreeDrop(tree, moving);
			else
				SetStatus("Song tree unchanged");
		}
		catch (InvalidOperationException ex)
		{
			SetStatus(ex.Message);
		}
	}

	/// <summary>
	/// Recreate the tree projection after an organizational move without
	/// letting programmatic selection drag the viewport to a new location.
	/// All panes retain their previous offsets; the moved row is revealed
	/// only when some part of its header falls outside the original viewport.
	/// </summary>
	internal void RefreshAfterTreeDrop(TreeView movedTree, SongTreeNode moving)
	{
		var snapshots = _trees.Values.Select(tree =>
		{
			ScrollViewer? viewer = tree.GetVisualDescendants()
				.OfType<ScrollViewer>().FirstOrDefault();
			return (
				Tree: tree,
				Viewer: viewer,
				Offset: viewer?.Offset ?? default,
				AutoScroll: tree.AutoScrollToSelectedItem);
		}).ToArray();

		// TreeView normally invokes BringIntoView for a new selection.
		// Turn that behavior off while replacing the children; it would
		// otherwise fight the requested minimal drop scrolling.
		foreach (var snapshot in snapshots)
			snapshot.Tree.AutoScrollToSelectedItem = false;

		try
		{
			RefreshDocumentView("Reorganized song tree", moving);
			UpdateLayout();

			// Rebuilding ItemsSource can reset the ScrollViewer offsets.
			// Restore every pane before measuring the moved row.
			foreach (var snapshot in snapshots)
			{
				if (snapshot.Viewer is not null)
					snapshot.Viewer.Offset = snapshot.Offset;
			}
			UpdateLayout();

			var movedSnapshot = snapshots.FirstOrDefault(x =>
				ReferenceEquals(x.Tree, movedTree));
			ScrollViewer? viewer = movedSnapshot.Viewer;
			if (viewer is null)
				return;

			Border? row = _treeRowTargets[movedTree]
				.Where(x => ReferenceEquals(x.Item.Node, moving))
				.Select(x => x.Marker)
				.FirstOrDefault();
			if (row is null)
				return;

			Point? position = row.TranslatePoint(new Point(0, 0), viewer);
			if (position is not Point point)
				return;

			// Header bounds, not TreeViewItem.Bounds: a folder item's
			// latter rectangle can encompass all of its descendants.
			double desired = SongTreeDropVisibility.MinimalOffset(
				movedSnapshot.Offset.Y,
				viewer.Viewport.Height,
				viewer.Extent.Height,
				viewer.Offset.Y + point.Y,
				row.Bounds.Height);
			if (Math.Abs(desired - viewer.Offset.Y) > 0.001)
				viewer.Offset = new Vector(viewer.Offset.X, desired);
		}
		finally
		{
			// The selection is now visible, so restoring the normal
			// automatic-scroll policy does not move the viewport.
			foreach (var snapshot in snapshots)
				snapshot.Tree.AutoScrollToSelectedItem = snapshot.AutoScroll;
		}
	}

	private void ClearDragCandidate(SongTreeItemViewModel item)
	{
		if (ReferenceEquals(_dragCandidate, item) && !_dragInProgress)
			CancelTreeDrag();
	}

	private void CancelTreeDrag()
	{
		IPointer? pointer = _dragPointer;
		_dragPointer = null;
		_dragTree = null;
		_dragCandidate = null;
		_draggingNode = null;
		_dragInProgress = false;
		_pendingTreeDrop = null;
		_dragAutoScrollTimer.Stop();
		ClearTreeDropHighlight();
		// Clear state before capture release, since PointerCaptureLost can
		// synchronously fire again.
		if (pointer is not null && pointer.Captured is not null)
			pointer.Capture(null);
	}

	private void UpdateCapturedTreeDropTarget()
	{
		_pendingTreeDrop = null;
		if (!_dragInProgress || _dragTree is not TreeView tree
			|| _draggingNode is not SongTreeNode moving)
		{
			ClearTreeDropHighlight();
			return;
		}

		SongTreeDropPlan? candidate = null;
		Border? marker = null;

		// The pane heading is deliberately outside the scrolling tree and
		// remains an explicit destination for moving children to section root.
		if (IsOverSectionHeading(tree, _dragPosition))
		{
			marker = _treeRootTargets[tree];
			SongTreeSection section = _trees.Single(pair =>
				ReferenceEquals(pair.Value, tree)).Key;
			candidate = SongTreeDropPlan.ForSectionRoot(
				_workspace.Document.GetSectionRoot(section));
		}
		else if (_dragPosition.X >= 0 && _dragPosition.X <= tree.Bounds.Width
			&& _dragPosition.Y >= 0 && _dragPosition.Y <= tree.Bounds.Height)
		{
			// Get the actual header positions, not a TreeViewItem.Bounds
			// containing all of its expanded descendants. Capture changes
			// routing, so hit testing must use pointer coordinates explicitly.
			foreach ((SongTreeItemViewModel item, Border row) in _treeRowTargets[tree])
			{
				Point? origin = row.TranslatePoint(new Point(0, 0), tree);
				if (origin is null || row.Bounds.Height <= 0)
					continue;
				double dy = _dragPosition.Y - origin.Value.Y;
				if (dy < 0 || dy >= row.Bounds.Height)
					continue;
				candidate = SongTreeDropPlan.ForRow(
					item.Node, dy / row.Bounds.Height);
				marker = row;
				break;
			}

			// Blank space in a section is also its invisible section root.
			if (candidate is null)
			{
				SongTreeSection section = _trees.Single(pair =>
					ReferenceEquals(pair.Value, tree)).Key;
				candidate = SongTreeDropPlan.ForSectionRoot(
					_workspace.Document.GetSectionRoot(section));
			}
		}

		if (candidate is SongTreeDropPlan plan
			&& plan.CanApply(_workspace.Document, moving))
		{
			_pendingTreeDrop = plan;
			if (marker is not null)
				ShowTreeDropHighlight(marker, plan.Placement);
			else
				ClearTreeDropHighlight();
		}
		else
		{
			ClearTreeDropHighlight();
		}
	}

	private bool IsOverSectionHeading(TreeView tree, Point treePosition)
	{
		if (!_treeRootTargets.TryGetValue(tree, out Border? heading))
			return false;
		Point? point = tree.TranslatePoint(treePosition, heading);
		return point is Point local && local.X >= 0 && local.Y >= 0
			&& local.X <= heading.Bounds.Width && local.Y <= heading.Bounds.Height;
	}

	private void TickTreeDragAutoScroll()
	{
		if (!_dragInProgress || _dragTree is not TreeView tree)
		{
			_dragAutoScrollTimer.Stop();
			return;
		}

		DateTimeOffset now = DateTimeOffset.UtcNow;
		double elapsed = (now - _dragAutoScrollLastTick).TotalSeconds;
		_dragAutoScrollLastTick = now;
		if (IsOverSectionHeading(tree, _dragPosition))
			return;

		ScrollViewer? viewer = tree.GetVisualDescendants()
			.OfType<ScrollViewer>().FirstOrDefault();
		if (viewer is null)
			return;
		Point? local = tree.TranslatePoint(_dragPosition, viewer);
		if (local is not Point point)
			return;

		double speed = SongTreeDragAutoScroll.Velocity(
			point.Y, 0, viewer.Viewport.Height);
		if (speed == 0)
			return;

		double next = SongTreeDragAutoScroll.AdvanceOffset(
			viewer.Offset.Y, viewer.Extent.Height,
			viewer.Viewport.Height, speed, elapsed);
		if (Math.Abs(next - viewer.Offset.Y) < 0.001)
			return;
		viewer.Offset = new Vector(viewer.Offset.X, next);
		UpdateCapturedTreeDropTarget();
	}

	internal void ShowTreeDropHighlight(
		Border marker,
		SongTreeDropPlacement placement)
	{
		if (ReferenceEquals(_dropHighlight, marker)
			&& _dropHighlightPlacement == placement)
			return;

		ClearTreeDropHighlight();
		if (!_dropOverlays.TryGetValue(marker, out Border? overlay))
			return;
		_dropHighlight = marker;
		_dropHighlightPlacement = placement;
		overlay.BorderThickness = placement switch
		{
			SongTreeDropPlacement.Before => new Thickness(0, 2, 0, 0),
			SongTreeDropPlacement.After => new Thickness(0, 0, 0, 2),
			_ => new Thickness(2),
		};
	}

	private void ClearTreeDropHighlight(Border? marker = null)
	{
		if (_dropHighlight is null
			|| (marker is not null && !ReferenceEquals(marker, _dropHighlight)))
			return;

		if (_dropOverlays.TryGetValue(_dropHighlight, out Border? overlay))
			overlay.BorderThickness = new Thickness(0);
		_dropHighlight = null;
		_dropHighlightPlacement = null;
	}

	private void SelectTreeItem(
		SongTreeItemViewModel item,
		TreeView tree)
	{
		if (!ReferenceEquals(_selectedTree, tree))
		{
			foreach (TreeView other in _trees.Values)
			{
				if (!ReferenceEquals(other, tree))
					other.SelectedItem = null;
			}
		}

		_selectedItem = item;
		_selectedTree = tree;
		SetStatus(DescribeSelection(item));
	}

	private static string DescribeSelection(SongTreeItemViewModel item)
	{
		if (item.IsFolder)
		{
			return $"{item.DisplayName} — folder, {item.Children.Count} item{(item.Children.Count == 1 ? string.Empty : "s")}";
		}

		string id = item.ObjectId?.Value.ToString() ?? "—";
		return item.IsMissingReference
			? $"{item.DisplayName} — missing {item.Kind} reference, Object ID {id}"
			: $"{item.DisplayName} — {item.Kind}, Object ID {id}";
	}

	private void RefreshAfterPersistence(
		string status,
		SongTreeNode? selectNode)
	{
		UpdateWindowTitle();
		if (_documentView is not null
			&& ReferenceEquals(_mainContent.Content, _documentView))
		{
			RefreshDocumentView(status, selectNode);
		}
		else
		{
			SetStatus(status);
		}
	}

	private void OnSavedBaselineEstablished(object? sender, EventArgs e)
	{
		if (!_windowClosed)
			UpdateWindowTitle();
	}

	// WindowAutomationPeer normally ignores AutomationProperties.Name and
	// returns Window.Title. Keep the native title unchanged, but expose a
	// pronunciation-friendly title through Linux accessibility.
	protected override AutomationPeer OnCreateAutomationPeer()
		=> OperatingSystem.IsLinux() ? new SpokenTitleWindowPeer(this) : base.OnCreateAutomationPeer();

	private sealed class SpokenTitleWindowPeer(Window owner) : WindowAutomationPeer(owner)
	{
		protected override string? GetNameCore() => base.GetNameCore()?.Replace('—', '-');
	}

	private sealed class SpokenTitleWindow : Window
	{
		protected override AutomationPeer OnCreateAutomationPeer()
			=> OperatingSystem.IsLinux() ? new SpokenTitleWindowPeer(this) : base.OnCreateAutomationPeer();
	}

	private void UpdateWindowTitle()
	{
		Title =
			_workspace.IsModified
				? $"{_workspace.DisplayName} * — Heresy"
				: $"{_workspace.DisplayName} — Heresy";
	}

	/// <summary>Resolve the command tier from the active view, not from
	/// the focused control. Unsupported editors cannot fall through.</summary>
	internal void UpdateSongUndoActions()
	{
		bool inDocumentTrees = _documentView is not null &&
			ReferenceEquals(_mainContent.Content, _documentView);
		IEditorHistoryCommands? editor = _mainContent.Content as IEditorHistoryCommands;
		if (_undoSongMenuItem is not null)
			_undoSongMenuItem.IsEnabled = editor?.CanUndo ?? (inDocumentTrees && _workspace.CanUndoSong);
		if (_redoSongMenuItem is not null)
			_redoSongMenuItem.IsEnabled = editor?.CanRedo ?? (inDocumentTrees && _workspace.CanRedoSong);
	}

	private void OnEditorHistoryStateChanged(object? sender, EventArgs e)
	{
		if (ReferenceEquals(sender, _mainContent.Content))
			UpdateSongUndoActions();
	}

	private void ReplayActiveHistory(bool redo)
	{
		if (_mainContent.Content is IEditorHistoryCommands editor)
		{
			editor.ReplayHistory(redo);
			UpdateSongUndoActions();
		}
		else if (ReferenceEquals(_mainContent.Content, _documentView))
			ReplaySongHistory(redo);
	}

	private void ReplaySongHistory(bool redo)
	{
		if (_documentView is null ||
			!ReferenceEquals(_mainContent.Content, _documentView)
			|| _renamePromptInProgress || _dragInProgress)
			return;
		try
		{
			SongTreeHistorySelection? previous = SongTreeHistorySelection.Capture(
				_workspace.Document, _selectedItem?.Node);
			// Defensive boundary: if an authored edit was not yet captured,
			// record it rather than silently losing it. A divergent edit also
			// correctly invalidates any prior Redo branch.
			_workspace.RecordSongCheckpoint(_selectedItem?.Node);
			bool moved = redo ? _workspace.TryRedoSong() : _workspace.TryUndoSong();
			if (!moved)
				return;
			SongTreeNode? selectNode = _workspace.ResolveSongCheckpointSelection()
				?? previous?.Resolve(_workspace.Document);
			string message = redo ? "Redid song edit" : "Undid song edit";
			if (_workspace.LastPlacementWarnings.Count != 0)
				message += " " + string.Join(" ", _workspace.LastPlacementWarnings.Select(
					warning => $"Original '{warning.OriginalPath}': {warning.Diagnostic}"));
			RefreshDocumentView(message, selectNode);
			if (selectNode is not null && _selectedTree is TreeView origin)
				RestoreTreeSelectionFocus(origin, selectNode);
			else if (_selectedTree is null)
				_trees[SongTreeSection.Sequences].Focus();
			// Frozen playback keeps its own original document. TrackWorkspaceDocument
			// rebinds Changed and the snapshot indicator; a new audition/playback
			// request uses the restored authoring document.
		}
		catch (Exception error)
		{
			SetStatus($"Cannot {(redo ? "redo" : "undo")} song edit: {error.Message}");
		}
		finally
		{
			UpdateSongUndoActions();
		}
	}

	/// <summary>
	/// Script-source focus has priority over File Save, including AvaloniaEdit's
	/// internal TextArea and button template children. F6 tests the active
	/// Script Pattern/Sequence without relying on those controls bubbling.
	/// </summary>
	// Native access-key dispatch owns the Alt press/release state. Never
	// intercept an Alt-letter before the framework has seen the chord.
	private void FocusDocumentTree(TreeView tree)
	{
		if (_renamePromptInProgress || _dragInProgress
			|| !ReferenceEquals(_mainContent.Content, _documentView))
			return;
		if (tree.SelectedItem is not TreeViewItem
			&& tree.ItemsSource?.OfType<TreeViewItem>().FirstOrDefault() is { } first)
			tree.SelectedItem = first;
		if (tree.SelectedItem is TreeViewItem row
			&& row.Tag is SongTreeItemViewModel item)
		{
			SelectTreeItem(item, tree);
			RestoreTreeSelectionFocus(tree, item.Node);
		}
		else
		{
			foreach (TreeView other in _trees.Values)
				if (!ReferenceEquals(other, tree)) other.SelectedItem = null;
			_selectedTree = tree;
			_selectedItem = null;
			tree.Focus();
		}
	}

	// Use visual tree order, not object IDs or names. End stops at the
	// last visible row, descending into expanded folders but never
	// expanding a collapsed folder as a side effect of navigation.
	private static TreeViewItem? TreeBoundary(TreeView tree, bool last)
	{
		var rows = tree.ItemsSource?.OfType<TreeViewItem>();
		TreeViewItem? row = last ? rows?.LastOrDefault() : rows?.FirstOrDefault();
		if (last)
			while (row is { IsExpanded: true }
				&& row.ItemsSource?.OfType<TreeViewItem>().LastOrDefault() is { } child)
				row = child;
		return row;
	}

	private void NavigateTreeBoundary(TreeView tree, bool last)
	{
		if (TreeBoundary(tree, last) is not { } row
			|| row.Tag is not SongTreeItemViewModel item)
			return;
		tree.SelectedItem = row;
		SelectTreeItem(item, tree);
		RestoreTreeSelectionFocus(tree, item.Node);
		// A folder container includes its subtree. Reveal its actual row
		// header rather than requesting the entire subtree be visible.
		if (row.Header is Control header)
			header.BringIntoView();
	}

	internal void OnNavigationAndScriptShortcutPreviewKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled)
			return;

		// Resolve both history tiers from the active view, not keyboard
		// focus. In particular, menu/status/toolbar focus in the song
		// view must use song history just as a focused tree does.
		// Nested modal windows have their own routes; unsupported editor
		// views retain native shortcuts and never fall through to song.
		if (_mainContent.Content is IEditorHistoryCommands
			|| ReferenceEquals(_mainContent.Content, _documentView))
		{
			bool undo = ApplicationShortcutKeys.IsUndo(e);
			bool redo = ApplicationShortcutKeys.IsRedo(e);
			if (undo || redo)
			{
				e.Handled = true;
				ReplayActiveHistory(redo);
				return;
			}
		}

		if (e.KeyModifiers == KeyModifiers.None
			&& e.Key is Key.F2 or Key.Enter or Key.Home or Key.End or Key.Delete
			&& !_dragInProgress
			&& !_renamePromptInProgress
			&& ReferenceEquals(_mainContent.Content, _documentView)
			&& e.Source is Visual treeSource
			&& (_trees.Values.FirstOrDefault(candidate =>
				ReferenceEquals(candidate, treeSource)
				|| treeSource.GetVisualAncestors().Any(v => ReferenceEquals(v, candidate)))
				?? _selectedTree) is TreeView tree
			&& IsTreeNavigationSource(tree, treeSource))
		{
			if (e.Key is Key.Home or Key.End)
			{
				e.Handled = true;
				NavigateTreeBoundary(tree, e.Key == Key.End);
			}
			else if (e.Key == Key.F2)
				OnTreeRenameKeyDown(tree, e);
			else if (e.Key == Key.Delete)
			{
				// Unlike navigation, a destructive shortcut must originate inside the tree.
				if (!_deletePromptInProgress
					&& (ReferenceEquals(treeSource, tree) || treeSource.GetVisualAncestors().Any(v => ReferenceEquals(v, tree)))
					&& tree.SelectedItem is TreeViewItem row
					&& row.Tag is SongTreeItemViewModel item
					&& ReferenceEquals(_selectedTree, tree)
					&& ReferenceEquals(_selectedItem, item))
				{
					e.Handled = true;
					_ = DeleteSelectedAsync();
				}
			}
			else
				_ = OnTreeActivationKeyDownAsync(
					_trees.Single(pair => ReferenceEquals(pair.Value, tree)).Key, tree, e);
			if (e.Handled) return;
		}

		if (ApplicationShortcutKeys.Matches(e, Key.S)
			&& CurrentScriptSourceEditor is IScriptSourceShortcutTarget script)
		{
			ScriptSourceSaveShortcutRoute route =
				script.TryHandleSourceSaveShortcut(e.Source as Visual);
			if (route != ScriptSourceSaveShortcutRoute.NotApplicable)
			{
				e.Handled = true;
				if (route == ScriptSourceSaveShortcutRoute.SaveDocument)
					_ = HandleFileMenuCommandAsync(FileMenuCommand.Save);
				return;
			}
		}

		if (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.None
			&& _mainContent.Content is ScriptEditorControl or SequenceEditorControl)
		{
			e.Handled = true;
			_ = HandlePlaybackKeyAsync(Key.F6);
		}
	}

	protected override void OnKeyDown(
		KeyEventArgs e)
	{
		if (KeyboardDiagnosticTrace.IsEnabled)
			KeyboardDiagnosticTrace.Write(this, e, "MainWindow.OnKeyDown");
		if (e.Handled)
		{
			base.OnKeyDown(e);
			return;
		}
		// Bubble, not tunnel: a local editor, open dropdown or inline
		// rename gets the first opportunity to cancel its own operation.
		if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None
			&& _mainContent.Content is Control editor
			&& e.Source is Visual source
			&& (ReferenceEquals(source, editor)
				|| source.GetVisualAncestors().Any(v => ReferenceEquals(v, editor))
				|| editor.GetVisualAncestors().Any(v => ReferenceEquals(v, source)))
			&& EditorBackNavigation.GetAction(editor) is Action back)
		{
			e.Handled = true;
			back();
			return;
		}

		if (e.Key == Key.L && e.KeyModifiers == KeyModifiers.Alt
			&& _playbackMenuItem is { } playback)
		{
			e.Handled = true;
			playback.Focus();
			playback.IsSubMenuOpen = true;
			return;
		}

		if (ApplicationShortcutKeys.Matches(e, Key.F5))
		{
			e.Handled = true;
			_ = HandlePlaybackKeyAsync(Key.F5, forceRestart: true);
			return;
		}
		if (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.Shift
			&& _mainContent.Content is PatternEditorControl)
		{
			e.Handled = true;
			_ = HandlePlaybackKeyAsync(Key.F6, standalonePattern: true);
			return;
		}
		if (e.KeyModifiers == KeyModifiers.None
			&& e.Key is
				Key.F5
				or Key.F6
				or Key.F7
				or Key.F8)
		{
			e.Handled = true;
			_ = HandlePlaybackKeyAsync(e.Key);
			return;
		}

		if (FileMenuKeyboard.TryGetCommand(
			e.Key,
			e.KeyModifiers,
			e.Handled,
			out FileMenuCommand command))
		{
			if (KeyboardDiagnosticTrace.IsEnabled)
				KeyboardDiagnosticTrace.Write(this, e, $"file-command={command}");
			e.Handled = true;
			_ = HandleFileMenuCommandAsync(command);
			return;
		}

		base.OnKeyDown(e);
	}

	private async Task HandleFileMenuCommandAsync(
		FileMenuCommand command)
	{
		switch (command)
		{
			case FileMenuCommand.New:
				await NewDocumentAsync();
				break;

			case FileMenuCommand.Open:
				await OpenDocumentAsync();
				break;

			case FileMenuCommand.Save:
				await SaveDocumentAsync();
				break;

			case FileMenuCommand.Exit:
				Close();
				break;

			default:
				throw new ArgumentOutOfRangeException(nameof(command));
		}
	}

	private long _playbackKeyIntent;

	private async Task HandlePlaybackKeyAsync(
		Key key, bool forceRestart = false, bool standalonePattern = false)
	{
		using var ui1Key = Ui1Diagnostics.BeginPlaybackKey((int)key);
		if (_playbackTransport is null)
		{
			SetStatus(
				"Realtime playback is not configured in this host.");
			return;
		}

		long intent = ++_playbackKeyIntent;
		try
		{
			if ((key is Key.F5 or Key.F6)
				&& _mainContent.Content is PatternEditorControl following)
				following.CancelInitialPlaybackFollow();
			if (key == Key.F5 && !forceRestart)
			{
				var document = _workspace.Document;
				bool continued = await _playbackTransport.TryContinueSongAsync(document);
				// A subsequent panic, restart or document replacement
				// supersedes the pending continuation and its cold fallback.
				if (intent != _playbackKeyIntent || !ReferenceEquals(document, _workspace.Document))
					return;
				if (continued)
				{
					if (_mainContent.Content is PatternEditorControl existingFollow)
					{
						existingFollow.AcceptOrdinaryRecordingHandoff();
						existingFollow.CancelInitialPlaybackFollow();
					}
					SetStatus("Continuing playback in the root sequence.");
					return;
				}
			}
			if (key == Key.F7 && _mainContent.Content is PatternEditorControl recording
				&& recording.HasMovingRecording)
			{
				bool continued = await recording.TryContinueRecordingForF7Async();
				if (intent != _playbackKeyIntent) return;
				if (continued)
				{
					SetStatus("Continuing playback from the actual recording position.");
					return;
				}
			}
			if (key is Key.F5 or Key.F6 or Key.F7)
				_midiPreview.InvalidateTransport();
			if (key is Key.F5 or Key.F6 or Key.F7)
				_compilationWarmup.Cancel();
			switch (key)
			{
				case Key.F5:
					await _playbackTransport.RestartSongAsync(
						_workspace.Document);
					SetStatus("Playing song from the root sequence.");
					break;

				case Key.F6:
					await PlayCurrentPatternAsync(standalonePattern);
					break;

				case Key.F7:
					await PlayFromCurrentRowAsync();
					break;

				case Key.F8:
					await StopPlaybackAndInvalidateInputAsync();
					if (intent == _playbackKeyIntent) SetStatus("Playback stopped.");
					break;
			}
		}
		catch (Exception ex)
		{
			SetStatus(
				$"Playback failed: {ex.Message}");
		}
	}

	// Invalidate input immediately, but suppress adoption of a still-
	// attached automatic head until the stop has been acknowledged.
	private async Task StopPlaybackAndInvalidateInputAsync()
	{
		using var ui1Stop = Ui1Diagnostics.BeginStop();
		if (_playbackTransport is null) return;
		var stoppingEditor = _mainContent.Content as PatternEditorControl;
		stoppingEditor?.BeginGlobalPlaybackStop();
		try
		{
			_midiPreview.InvalidateTransport();
			stoppingEditor?.CancelInitialPlaybackFollow();
			Ui1Diagnostics.StopTransportBegin(ui1Stop.Id);
			await _playbackTransport.StopAsync();
			Ui1Diagnostics.StopTransportReturn(ui1Stop.Id);
		}
		finally
		{
			stoppingEditor?.EndGlobalPlaybackStop();
			if (_mainContent.Content is PatternEditorControl current
				&& !ReferenceEquals(current, stoppingEditor))
				current.SynchronizeOrdinaryPlayback();
			_playbackPresentation.Invalidate(3);
		}
	}

	private async Task PlayCurrentPatternAsync(bool standalonePattern = false)
	{
		if (_playbackTransport is null)
			return;

		if (_mainContent.Content is SequenceEditorControl dataSequence)
		{
			await _playbackTransport.PlaySequenceAsync(
				_workspace.Document, dataSequence.SequenceId);
			SetStatus($"Playing sequence {dataSequence.SequenceName} from the beginning.");
			return;
		}

		if (_mainContent.Content is ScriptEditorControl script)
		{
			// Test the code currently visible to the author, not an older
			// applied version. This saves source to the song only, never disk.
			if (!script.TrySaveScriptSource())
			{
				SetStatus("Cannot test script: save its source first.");
				return;
			}

			if (script.ScriptPatternId is ObjectId scriptPatternId)
			{
				if (_playbackTransport is IEditorPatternPlaybackTransport patternTracing)
				{
					long session = EditorCallsiteSessionIds.Next();
					script.BeginEditorPatternTrace(session);
					await patternTracing.PlayEditorPatternAsync(
						_workspace.Document, scriptPatternId, session);
					// A source preparation can complete after the user has
					// navigated away. Never re-enable its orphaned trace.
					if (!_windowClosed)
					{
						if (!ReferenceEquals(_mainContent.Content, script))
							(_playbackTransport as IEditorCallsiteTraceLifecycleTransport)
								?.DeactivateEditorCallsiteTrace(session);
						_playbackPresentation.Invalidate(3);
					}
				}
				else
				{
					await _playbackTransport.PlayPatternAsync(
						_workspace.Document, scriptPatternId,
						startRow: 0, repeat: true);
				}
				SetStatus($"Playing script pattern {script.ScriptSourceDisplayName} repeatedly.");
				return;
			}

			if (script.ScriptSequenceId is ObjectId scriptSequenceId)
			{
				if (_playbackTransport is IEditorSequencePlaybackTransport tracing)
				{
					long session = EditorCallsiteSessionIds.Next();
					script.BeginEditorSequenceTrace(session);
					await tracing.PlayEditorSequenceAsync(
						_workspace.Document, scriptSequenceId, session);
					if (!_windowClosed)
					{
						if (!ReferenceEquals(_mainContent.Content, script))
							(_playbackTransport as IEditorCallsiteTraceLifecycleTransport)
								?.DeactivateEditorCallsiteTrace(session);
						_playbackPresentation.Invalidate(3);
					}
				}
				else
				{
					await _playbackTransport.PlaySequenceAsync(
						_workspace.Document, scriptSequenceId);
				}
				SetStatus($"Playing script sequence {script.ScriptSourceDisplayName} from the beginning.");
				return;
			}
		}

		if (_mainContent.Content
			is not PatternEditorControl editor)
		{
			SetStatus(
				"F6 requires an open Pattern or Sequence editor.");
			return;
		}

		if (!standalonePattern && editor.PlaybackSequenceId is ObjectId editedSequence)
		{
			await _playbackTransport.PlaySequenceAsync(_workspace.Document, editedSequence);
			SetStatus("Playing the edited sequence from the beginning.");
			return;
		}
		PatternEditorPlaybackCursor cursor =
			editor.GetPlaybackCursor();

		await _playbackTransport.PlayPatternAsync(
			_workspace.Document,
			cursor.PatternId,
			startRow: 0,
			repeat: true);

		string name =
			_workspace.Document.TryGet(
				cursor.PatternId,
				out SongObject? songObject)
				&& songObject is not null
					? songObject.Name
					: $"Pattern <{cursor.PatternId.Value}>";
		SetStatus(
			$"Playing {name} repeatedly.");
	}

	private async Task PlayFromCurrentRowAsync()
	{
		if (_playbackTransport is null)
			return;

		if (_mainContent.Content
			is not PatternEditorControl editor)
		{
			SetStatus(
				"F7 requires an open tracker pattern view.");
			return;
		}

		PatternEditorPlaybackCursor cursor =
			editor.GetPlaybackCursor();
		PlaybackStartLocation start =
			PlaybackStartResolver.ResolveFromPattern(
				_workspace.Document,
				cursor.PatternId,
				cursor.PatternRow,
				cursor.SequenceId,
				cursor.SequenceEntryIndex);

		var document = _workspace.Document;
		long followId = editor.BeginF7Follow();
		bool CurrentEditor() => !_windowClosed
			&& ReferenceEquals(_mainContent.Content, editor)
			&& ReferenceEquals(document, _workspace.Document);
		try
		{
			if (_playbackTransport is IPlaybackCursorStartTransport cursorStart)
				await cursorStart.PlayFromCursorAsync(document, start, followId);
			else
			{
				// No exact request provenance, so no F7-specific reveal.
				editor.CancelInitialPlaybackFollow(followId);
				switch (start)
				{
					case SequencePlaybackStartLocation sequence:
						await _playbackTransport.PlaySequenceAsync(document, sequence.SequenceId,
							new SequencePlaybackPosition(sequence.Order, sequence.Row));
						break;
					case PatternPlaybackStartLocation pattern:
						await _playbackTransport.PlayPatternAsync(document, pattern.PatternId,
							pattern.Row, repeat: false);
						break;
					default:
						throw new InvalidOperationException("Unsupported playback start location.");
				}
			}

			if (!CurrentEditor()) return;
			// Successful completion is not proof of an installed timeline
			// (e.g. a superseded start). The exact current token is.
			var state = _playbackPositionTransport?.CurrentPlaybackPresentation ?? default;
			editor.CompleteF7Start(followId,
				state.IsCompatibleWith(document) && state.CursorStartId == followId);
			_playbackPresentation.Invalidate(3);
			SetStatus(start switch
			{
				SequencePlaybackStartLocation sequence => $"Playing from sequence <{sequence.SequenceId.Value}> "
					+ $"order {sequence.Order}, row {sequence.Row}.",
				PatternPlaybackStartLocation pattern => $"Playing pattern <{pattern.PatternId.Value}> from row {pattern.Row}.",
				_ => throw new InvalidOperationException("Unsupported playback start location."),
			});
		}
		catch
		{
			if (CurrentEditor()) editor.CancelInitialPlaybackFollow(followId);
			throw;
		}
	}

	// Called under the transport's position gate. Do NOT read the source
	// here (the lazy facade has an outer lock), mutate UI, or wait for it.
	private void OnPlaybackPresentationInvalidated(object? sender, EventArgs e)
		=> _playbackPresentation.Invalidate(1);

	private void BindPatternPresentation(Control editor)
	{
		if (editor is PatternEditorControl pattern)
			pattern.BindPlaybackPresentation(() => _playbackPresentation.Invalidate(3),
				IsCurrentF7Presentation);
	}

	private bool IsCurrentF7Presentation(long timelineId, long version, long? startId)
	{
		if (_windowClosed || !ReferenceEquals(_presentationEditorDocument, _workspace.Document))
			return false;
		var state = _playbackPositionTransport?.CurrentPlaybackPresentation ?? default;
		return state.TimelineId == timelineId && state.PositionVersion == version
			&& state.CursorStartId == startId && state.IsCompatibleWith(_workspace.Document);
	}

	private void ReconcilePlaybackPresentation(long stream, long version)
	{
		if (_windowClosed || !ReferenceEquals(_presentationEditorDocument, _workspace.Document))
			return;
		if (_mainContent.Content is not (PatternEditorControl or SequenceEditorControl or ScriptEditorControl))
			return;

		var state = _playbackPositionTransport?.CurrentPlaybackPresentation ?? default;
		bool compatible = state.IsCompatibleWith(_workspace.Document);
		var position = compatible ? state.Position : null;
		Ui1Diagnostics.Route(stream, version, state, position);
		// A later publication may supersede this coherent read during apply;
		// the owning gate will then schedule another current-state pass.
		if (_mainContent.Content is PatternEditorControl pattern)
			pattern.SetPlaybackPresentation(state, compatible);
		else if (_mainContent.Content is SequenceEditorControl sequence)
			sequence.SetPlaybackPresentation(position, state.TimelineId);
		else if (_mainContent.Content is ScriptEditorControl script)
			script.SetPlaybackPosition(position?.EditorCallsiteSession == state.ActiveEditorTraceSession
				? position : null);
	}

	/// <summary>Only UI-thread delivery updates labels or warning history.
	/// In particular, no UI work is performed on SDL's audio callback.</summary>
	private void OnAudioHealthChanged(
		object? sender,
		PlaybackAudioHealthChangedEventArgs e)
	{
		_ = sender;
		Dispatcher.UIThread.Post(() =>
		{
			if (_windowClosed || e.SessionId < _lastAudioHealthSessionId)
				return;
			_lastAudioHealthSessionId = e.SessionId;
			_underrunIndicator.IsVisible = e.IsActive && e.UnderrunCount > 0;
			if (_underrunIndicator.IsVisible)
				_underrunIndicator.Text = $"Audio underruns: {e.UnderrunCount:N0}";

			if (e.IsNewFault && e.Fault is not null)
			{
				_runtimeDiagnosticMessages.Add(
					$"[Playback] Audio output failure: {e.Fault.GetType().Name}: {e.Fault.Message}");
				if (_runtimeDiagnosticMessages.Count > MaximumVisibleRuntimeDiagnostics)
					_runtimeDiagnosticMessages.RemoveRange(
						0, _runtimeDiagnosticMessages.Count - MaximumVisibleRuntimeDiagnostics);
				UpdateRuntimeDiagnosticsView();
				SetStatus($"Audio playback failed: {e.Fault.Message}");
			}
		});
	}

	/// <summary>Shared authoring editors identify the exact Filter/Envelope
	/// whose audio content was committed. Queue dependent Synth publications
	/// through the transport's command gate; never reopen playback here.</summary>
	private void OnSharedAudioObjectCommitted(
		object? sender, SharedAudioObjectCommittedEventArgs e)
	{
		if (_windowClosed || !ReferenceEquals(sender, _workspace)
			|| !ReferenceEquals(e.Document, _workspace.Document)
			|| _playbackTransport is not ILiveSynthEditTransport)
			return;
		if (Dispatcher.UIThread.CheckAccess())
			_ = PublishSharedAudioObjectEditAsync(e.Document, e.ObjectId);
		else
			Dispatcher.UIThread.Post(() =>
			{
				if (!_windowClosed && ReferenceEquals(e.Document, _workspace.Document))
					_ = PublishSharedAudioObjectEditAsync(e.Document, e.ObjectId);
			});
	}

	private async Task PublishSharedAudioObjectEditAsync(
		SongDocument document, ObjectId objectId)
	{
		if (_playbackTransport is not ILiveSynthEditTransport edits)
			return;
		try
		{
			await edits.PublishSharedObjectEditAsync(document, objectId);
		}
		catch (Exception error)
		{
			if (!_windowClosed && ReferenceEquals(document, _workspace.Document))
				SetStatus($"Could not publish shared Synth dependency: {error.Message}");
		}
	}

	/// <summary>Document notifications are raised by the editing caller;
	/// they do not imply that the frozen playback snapshot has changed.</summary>
	private void OnDocumentChanged(
		object? sender,
		SongDocumentChangedEventArgs e)
	{
		if (!e.AffectsAudio)
			return;
		void Update()
		{
			if (_windowClosed || !ReferenceEquals(sender, _workspace.Document)
				|| !ReferenceEquals(sender, _observedDocument))
				return;
			UpdatePlaybackSnapshotIndicator();
			// Fast tracker note edits do not change preparation inputs.
			var document = _workspace.Document;
			if (_observedPreparationRevision != document.AuditionPreparationRevision)
			{
				_observedPreparationRevision = document.AuditionPreparationRevision;
				_compilationWarmup.ObserveEdits(document);
			}
		}
		if (Dispatcher.UIThread.CheckAccess())
			Update();
		else
			Dispatcher.UIThread.Post(Update);
	}

	private void TrackWorkspaceDocument()
	{
		SongDocument document = _workspace.Document;
		if (!ReferenceEquals(document, _observedDocument))
		{
			if (_observedDocument is not null)
				_observedDocument.Changed -= OnDocumentChanged;
			_observedDocument = document;
			_observedPreparationRevision = document.AuditionPreparationRevision;
			document.Changed += OnDocumentChanged;
			_preparationIndicator.Reset();
			_compilationWarmup.Start(document);
			_playbackPresentation.Invalidate(3);
		}
		UpdatePlaybackSnapshotIndicator();
	}

	private void UpdatePreparationIndicator()
	{
		if (_windowClosed || !ReferenceEquals(_observedDocument, _workspace.Document))
		{
			_preparationIndicator.Reset();
			return;
		}
		var preparation = _playbackTransport as IPlaybackPreparationTransport;
		_preparationIndicator.Update(_workspace.Document, _compilationWarmup.State,
			preparation?.CurrentPreparation, Stopwatch.GetTimestamp(),
			preparation?.CompletedPreparation);
	}

	private void OnPlaybackSnapshotChanged(
		object? sender,
		PlaybackSnapshotChangedEventArgs e)
	{
		_ = sender;
		PlaybackSnapshotInfo snapshot = e.Snapshot;
		// Preserve every snapshot notification's independent UI ownership
		// and indicator side effects. Only visual row delivery coalesces.
		_playbackPresentation.Invalidate(2);
		Dispatcher.UIThread.Post(() =>
		{
			if (_windowClosed ||
				snapshot.Generation < _lastPlaybackSnapshotGeneration)
				return;
			_lastPlaybackSnapshotGeneration = snapshot.Generation;
			_playbackSnapshot = snapshot;
			UpdatePlaybackSnapshotIndicator();
			if (_mainContent.Content is PatternEditorControl editor
				&& ReferenceEquals(_presentationEditorDocument, _workspace.Document))
				editor.SynchronizeOrdinaryPlayback();
		});
	}

	// Deliberately bypass notification ordering and UI refresh so tests can
	// exercise those transitions independently with a synthetic snapshot.
	internal void SetPlaybackSnapshotForTesting(PlaybackSnapshotInfo snapshot)
		=> _playbackSnapshot = snapshot;

	internal void UpdatePlaybackSnapshotIndicator()
	{
		PlaybackSnapshotIndicatorState state =
			PlaybackSnapshotIndicator.GetState(
				_playbackSnapshot, _workspace.Document);
		_playbackSnapshotIndicator.IsVisible =
			state is PlaybackSnapshotIndicatorState.OlderAudio
				or PlaybackSnapshotIndicatorState.DifferentDocument
				or PlaybackSnapshotIndicatorState.IncompatibleStructure
				or PlaybackSnapshotIndicatorState.RevisionPreparationFailed;
		_playbackSnapshotIndicator.Text = state switch
		{
			PlaybackSnapshotIndicatorState.OlderAudio =>
				"Playback uses older audio",
			PlaybackSnapshotIndicatorState.DifferentDocument =>
				"Playback uses another song",
			PlaybackSnapshotIndicatorState.IncompatibleStructure =>
				"Playback uses older song structure",
			PlaybackSnapshotIndicatorState.RevisionPreparationFailed =>
				"Playback revision preparation failed",
			_ => string.Empty,
		};
		ToolTip.SetTip(_playbackSnapshotIndicator, state switch
		{
			PlaybackSnapshotIndicatorState.OlderAudio =>
				"At least one playing note could not adopt an applicable Synth "
				+ "edit. Compatible edits may still update that note; new notes "
				+ "may use newly prepared audio. The warning disappears when "
				+ "the last affected note ends.",
			PlaybackSnapshotIndicatorState.IncompatibleStructure =>
				"Playback retains the last compatible song structure. Restart playback to use current layout, arrangement or resources.",
			PlaybackSnapshotIndicatorState.RevisionPreparationFailed =>
				"A newer Data Pattern revision could not be prepared. Playback retains the last valid catalog.",
			PlaybackSnapshotIndicatorState.DifferentDocument =>
				"Playback was started from another song document. Stop or "
				+ "restart playback to use this song.",
			_ => null,
		});
	}

	private void OnRuntimeDiagnostics(
		object? sender,
		PlaybackRuntimeDiagnosticsEventArgs e)
	{
		_ = sender;
		// Source compilation and transport callbacks can complete on a
		// worker thread. Never touch Avalonia controls until dispatched.
		SequencingDiagnostic[] snapshot = e.Diagnostics.ToArray();
		Dispatcher.UIThread.Post(() =>
		{
			if (!_windowClosed)
				AppendRuntimeDiagnostics(snapshot);
		});
	}

	/// <summary>Both realtime and offline reports use the same bounded
	/// in-app warning history and existing clear/open commands. Call only
	/// from Avalonia's UI dispatcher.</summary>
	private void AppendRuntimeDiagnostics(
		IReadOnlyList<SequencingDiagnostic> batch,
		string? origin = null)
	{
		string prefix = origin is null ? string.Empty : $"[{origin}] ";
		foreach (SequencingDiagnostic warning in batch)
		{
			if (!_uiConfiguration.ShouldDisplayRuntimeDiagnostic(warning.Code))
				continue;
			_runtimeDiagnosticMessages.Add(
				$"{prefix}{warning.Code}: {warning.Message}");
		}
		if (_runtimeDiagnosticMessages.Count > MaximumVisibleRuntimeDiagnostics)
			_runtimeDiagnosticMessages.RemoveRange(
				0,
				_runtimeDiagnosticMessages.Count - MaximumVisibleRuntimeDiagnostics);
		UpdateRuntimeDiagnosticsView();
	}

	private void UpdateRuntimeDiagnosticsView()
	{
		int count = _runtimeDiagnosticMessages.Count;
		_diagnosticsButton.IsVisible = count != 0;
		_diagnosticsButton.Content = $"Warnings ({count})";
		if (_runtimeDiagnosticsList is not null)
			_runtimeDiagnosticsList.ItemsSource =
				_runtimeDiagnosticMessages.ToArray();
	}

	private void ShowRuntimeDiagnostics()
	{
		if (_runtimeDiagnosticsWindow is not null)
		{
			_runtimeDiagnosticsWindow.Activate();
			return;
		}

		_runtimeDiagnosticsList = new ListBox
		{
			ItemsSource = _runtimeDiagnosticMessages.ToArray(),
		};
		Button clear = new() { Content = "Clear" };
		clear.Click += (_, _) =>
		{
			_runtimeDiagnosticMessages.Clear();
			UpdateRuntimeDiagnosticsView();
		};
		DockPanel layout = new();
		DockPanel.SetDock(clear, Dock.Bottom);
		layout.Children.Add(clear);
		layout.Children.Add(_runtimeDiagnosticsList);
		Window dialog = new SpokenTitleWindow()
		{
			Title = "Heresy — Runtime Diagnostics",
			Width = 850,
			Height = 380,
			MinWidth = 450,
			MinHeight = 230,
			Content = layout,
		};
		_runtimeDiagnosticsWindow = dialog;
		dialog.Closed += (_, _) =>
		{
			_runtimeDiagnosticsWindow = null;
			_runtimeDiagnosticsList = null;
		};
		dialog.Show(this);
	}

	private void SetStatus(string text)
	{
		_status.Text = text;
	}
}
