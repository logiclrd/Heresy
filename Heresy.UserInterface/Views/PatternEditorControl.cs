using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Objects;
using Heresy.Render.Realtime;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Styling;
using Heresy.UserInterface.ViewModels;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl : UserControl, IEditorHistoryCommands, IMidiPreviewTarget, IMidiProgramChangeTarget
{
	// 10% wider than the original 280-DIP cell. All 28 extra DIPs are
	// allocated to Source, not the Note/Octave or Volume/Effect stops.
	private const double CellWidth = PatternGridGeometry.CellWidth;
	private const double RowHeaderWidth = PatternGridGeometry.RowHeaderWidth;
	private const double RowHeight = PatternGridGeometry.RowHeight;
	// Source consumes whatever remains after Note, Octave and the
	// content-sized indicator. Keep room for its coloured name badge
	// even if a combined speed/status suffix is unusually long.
	private const double MinimumSourceWidth = PatternGridCellGeometry.MinimumSourceWidth;
	private const double VolumeWidth = PatternGridCellGeometry.VolumeWidth;
	private const double EffectWidth = PatternGridCellGeometry.EffectWidth;
	private const double NoteNameWidth = PatternGridCellGeometry.NoteNameWidth;
	private const double NoteOctaveWidth = PatternGridCellGeometry.NoteOctaveWidth;
	private const double PitchedNoteNameWidth = PatternGridCellGeometry.PitchedNoteNameWidth;
	private const double PitchedNoteOctaveWidth = PatternGridCellGeometry.PitchedNoteOctaveWidth;

	// The input stops remain Grid columns; the cursor is an overlay fitted
	// after the labels are arranged. No cursor measurement changes the text.
	private sealed class PitchCellGrid(
		TextBlock note, TextBlock octave, Border noteCursor, Border octaveCursor) : Grid
	{
		public Border CellCursor { get; } = new()
		{
			BorderThickness = new Thickness(1),
			BorderBrush = Brushes.Transparent,
			IsHitTestVisible = false,
		};

		protected override Size ArrangeOverride(Size arrangeSize)
		{
			Size result = base.ArrangeOverride(arrangeSize);
			if (!string.IsNullOrEmpty(octave.Text))
			{
				// Keep the old left edge and mirror its clearance at the
				// right. For a very wide pitch, stay inside its allocation.
				double limit = ColumnDefinitions[0].ActualWidth
					+ ColumnDefinitions[1].ActualWidth;
				double pad = Math.Max(0, Math.Min(note.Bounds.Left,
					limit - octave.Bounds.Right));
				double left = Math.Max(0, note.Bounds.Left - pad);
				double right = octave.Bounds.Right + pad;
				noteCursor.Arrange(new Rect(left, 0, Math.Max(0, right - left), arrangeSize.Height));
				double width = octave.Bounds.Width * 1.2;
				octaveCursor.Arrange(new Rect(octave.Bounds.Center.X - width / 2,
					0, width, arrangeSize.Height));
			}
			return result;
		}
	}

	private readonly Window _owner;
	internal readonly DocumentWorkspace _workspace;
	private readonly PatternEditorContext _context;
	private readonly Action _close;
	private readonly Action<string> _changed;
	private readonly Func<NoteSchedule, Task>? _audition;
	private readonly Func<PatternEditorPlaybackCursor, long, int?, DataPatternDefinition.CapturedRow?, Task>? _manualRowAudition;
	private readonly Func<bool>? _isSchedulingAutomaticRows;
	private readonly PatternLiveAuditionActions? _liveAudition;
	private readonly Action<PatternEditorSwitchRequest>? _switchPattern;
	private readonly HeldNotePreviewKeyState _heldPreviewKeys = new();
	private readonly HeldPhysicalKeyRepeatFilter _previewRepeatKeys;
	private readonly HeldPhysicalKeyRepeatFilter _followRepeatKeys;
	private readonly string _backLabel;
	private readonly UserInterfaceConfiguration _configuration;
	internal readonly TextBox _rowCount;
	private readonly TextBox _channelCount;
	private readonly TextBox _minorHighlight;
	private readonly TextBox _majorHighlight;
	private readonly PatternSourceOption[] _noteSources;
	internal readonly ComboBox _noteSource;
	internal readonly ComboBox _noteOctave;
	internal readonly NumericUpDown _skipEditor = new()
	{
		Minimum = 0,
		Maximum = 128,
		Increment = 1,
		FormatString = "0",
		ParsingNumberStyle = NumberStyles.None,
		HorizontalAlignment = HorizontalAlignment.Stretch,
		VerticalAlignment = VerticalAlignment.Center,
	};
	internal readonly PatternEditMaskStatusCell _editMaskDisplay = new();
	private readonly TextBlock _editVolumeDisplay =
		new()
		{
			VerticalAlignment = VerticalAlignment.Center,
		};
	private readonly PatternNoteInputState _noteInputState;
	private readonly PatternChordInputState _chordInputState = new();
	private readonly StackPanel _chordStatus =
		new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8,
			Margin = new Thickness(10, 2),
			VerticalAlignment = VerticalAlignment.Center,
		};
	internal readonly ScrollViewer _scroll;
	internal readonly CheckBox _followCheckbox = new()
	{
		Content = "Follow",
		IsChecked = true,
		VerticalAlignment = VerticalAlignment.Center,
	};
	private bool _followPlayback = true;
	private bool _followScrollPosted;
	private double _resizeViewportHeight, _resizeViewportOffset;
	private int? _lastFollowedDisplayRow;
	private static long _nextF7StartId;
	private long? _f7StartId;
	private bool _f7StartVerified, _initialF7Follow, _reenableFollowReveal, _initialFollowLayoutObserved;
	private long _presentationTimelineId, _presentationPositionVersion;
	private Action? _invalidateOrdinaryPresentation;
	private Func<long, long, long?, bool>? _isCurrentF7Presentation;

	internal void BindPlaybackPresentation(Action invalidate,
		Func<long, long, long?, bool> isCurrentF7Presentation)
	{
		_invalidateOrdinaryPresentation = invalidate;
		_isCurrentF7Presentation = isCurrentF7Presentation;
	}
	internal readonly TextBlock _message;
	internal readonly ScrollViewer _statusScroll = new()
	{
		Focusable = true,
		IsTabStop = true,
		HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
		VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
		// The bar itself should not disappear while overflowing content
		// remains; Auto controls whether a bar is required at all.
		AllowAutoHide = false,
	};
	private const double StatusViewportTextRows = 2.25;
	private const double StatusPanePadding = 6;
	private const double StatusSplitterHeight = 5;
	private const double MinimumGridHeight = 56;
	private readonly RowDefinition _statusRow = new() { MinHeight = 24 };
	private Grid? _gridAndStatus;
	private bool _statusResized;
	private bool _settingStatusHeight;
	private double _statusLineHeight = 16;
	// Context guidance is independent of the diagnostic/status message:
	// cursor movement and mouse hover must never erase actual failures.
	internal readonly TextBlock _effectHint = new()
	{
		TextWrapping = TextWrapping.Wrap,
		Foreground = Brushes.Gray,
		IsVisible = false,
	};
	internal readonly TextBlock _title =
		new()
		{
			FontSize = 20,
			FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center,
		};
	internal readonly TextBox _titleEditor = new()
	{
		FontSize = 20,
		FontWeight = FontWeight.SemiBold,
		MinWidth = 160,
		VerticalAlignment = VerticalAlignment.Center,
		IsVisible = false,
	};
	private readonly ScrollViewer _toolbarScroll = new()
	{
		HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
		VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
		// Keep room for a horizontal scrollbar in every window width.
		// Its visibility must not change the header's measured height.
		MinHeight = 60,
	};
	private DataPatternDefinition? _editingTitlePattern;
	private readonly Dictionary<(int Row, int Channel), Border> _cellBorders = [];
	// Translucent source colour belongs to the whole cell content layer,
	// above row/selection/playback shading and below independent effect tabs.
	private readonly Dictionary<(int Row, int Channel), Grid> _cellTintLayers = [];
	private readonly Dictionary<(int Row, int Channel), Grid> _rangeOverlayLayers = [];
	private FlattenedSourceRangeProjection? _flattenedRanges;
	private readonly Dictionary<int, Border> _rowHeaders = [];
	private readonly HashSet<int> _playbackDisplayRows = [];
	private IReadOnlyDictionary<(int Row, int Channel),
		FlattenedSourceEditorIndication> _flattenedIndications =
			new Dictionary<(int Row, int Channel), FlattenedSourceEditorIndication>();
	private IReadOnlyDictionary<(int Row, int Channel),
		ReplayRequiredSeekIndication> _seekIndications =
			new Dictionary<(int Row, int Channel), ReplayRequiredSeekIndication>();
	private readonly Dictionary<(int Row, int Channel), Border> _noteFields = [];
	private IReadOnlyDictionary<(int Row, int Channel), uint> _sourceTints =
		new Dictionary<(int Row, int Channel), uint>();
	private readonly Dictionary<uint, IBrush> _sourceTintBrushes = [];
	private readonly Dictionary<(int Row, int Channel), TextBlock> _noteTexts = [];
	private readonly Dictionary<(int Row, int Channel), Border> _octaveFields = [];
	private readonly Dictionary<(int Row, int Channel), TextBlock> _octaveTexts = [];
	private readonly Dictionary<(int Row, int Channel), TextBlock> _noteSuffixTexts = [];
	private readonly Dictionary<(int Row, int Channel), Border> _sourceFields = [];
	private readonly Dictionary<(int Row, int Channel), TextBlock> _sourceTexts = [];
	private readonly Dictionary<(int Row, int Channel), Border> _sourceNameBadges = [];
	private readonly Dictionary<(int Row, int Channel), Border> _volumeFields = [];
	private readonly Dictionary<(int Row, int Channel), TextBlock> _volumeTexts = [];
	private readonly Dictionary<(int Row, int Channel), PatternEffectStripControl> _effectStrips = [];
	private readonly PatternVolumeInputState _volumeInput = new();
	private bool _suppressHandledTrackerKeyTextInput;
	// Display-row identity of an uncommitted two-digit Volume preview.
	private (int Row, int Channel)? _volumePreviewAddress;
	private readonly PatternSelectionState _selection = new();

	private PatternEffectCursor _cursor =
		new(0, 0, PatternCellField.Note);
	private Grid? _patternGrid;

	// Fixture observations must follow the live grid and cursor without
	// permitting replacement of editor-owned state or mutation of its maps.
	internal Grid? PatternGridForTesting => _patternGrid;
	internal IReadOnlyDictionary<(int Row, int Channel), Border> CellBordersForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Border>(_cellBorders);
	internal IReadOnlyDictionary<int, Border> RowHeadersForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<int, Border>(_rowHeaders);
	internal (int Row, int Channel, PatternCellField Field, bool IsExpanded,
		int ExpandedEffectIndex, ExpandedEffectField ExpandedField) CursorForTesting
		=> (_cursor.Row, _cursor.Channel, _cursor.Field, _cursor.IsExpanded,
			_cursor.ExpandedEffectIndex, _cursor.ExpandedField);
	internal PatternSelectionRegion? SelectionRegionForTesting => _selection.Region;
	internal int SkipRowsForTesting => _noteInputState.SkipRows;
	internal Grid? GridAndStatusForTesting => _gridAndStatus;
	internal IReadOnlyDictionary<(int Row, int Channel), Border> NoteFieldsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Border>(_noteFields);
	internal IReadOnlyDictionary<(int Row, int Channel), Border> OctaveFieldsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Border>(_octaveFields);
	internal PatternEditMask EditMaskForTesting => _noteInputState.EditMask;
	internal IReadOnlyDictionary<(int Row, int Channel), TextBlock> VolumeTextsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), TextBlock>(_volumeTexts);
	internal IReadOnlyDictionary<(int Row, int Channel), Border> VolumeFieldsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Border>(_volumeFields);
	internal IReadOnlyDictionary<(int Row, int Channel), PatternEffectStripControl> EffectStripsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), PatternEffectStripControl>(_effectStrips);
	internal IReadOnlyDictionary<(int Row, int Channel), Border> SourceFieldsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Border>(_sourceFields);
	internal IReadOnlyDictionary<(int Row, int Channel), TextBlock> SourceTextsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), TextBlock>(_sourceTexts);
	internal IReadOnlyDictionary<(int Row, int Channel), Border> SourceNameBadgesForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Border>(_sourceNameBadges);
	internal IReadOnlyDictionary<(int Row, int Channel), Grid> CellTintLayersForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Grid>(_cellTintLayers);
	internal IReadOnlyDictionary<(int Row, int Channel), Grid> RangeOverlayLayersForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), Grid>(_rangeOverlayLayers);
	internal IReadOnlyDictionary<(int Row, int Channel), TextBlock> NoteTextsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), TextBlock>(_noteTexts);
	internal IReadOnlyDictionary<(int Row, int Channel), TextBlock> OctaveTextsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), TextBlock>(_octaveTexts);
	internal IReadOnlyDictionary<(int Row, int Channel), TextBlock> NoteSuffixTextsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<(int Row, int Channel), TextBlock>(_noteSuffixTexts);
	internal IReadOnlyList<PatternSourceOption> NoteSourcesForTesting => Array.AsReadOnly(_noteSources);
	internal Flyout? SourceFlyoutForTesting => _sourceFlyout;
	internal ListBox BuildSourcePopupListForTesting() => BuildSourcePopupList(_noteSources);

	// Deliberately change only the model state, not the toolbar projection.
	internal void SetInputSkipRowsForTesting(int rows) => _noteInputState.SkipRows = rows;
	internal void SetInputSourceForTesting(ObjectId source) => _noteInputState.SourceId = source;
	internal void SetInputEditMaskForTesting(PatternEditMask mask) => _noteInputState.EditMask = mask;
	internal void SelectInputChordForTesting(PatternChordType chord) => _chordInputState.Select(chord);
	internal void SetExpandedCursorSelectionForTesting(PatternCell cell, int index,
		ExpandedEffectField field) => _cursor.SetExpandedSelection(cell, index, field);

	// Position the cursor without the editor's surrounding focus, scroll
	// and visual updates, for tests that exercise those paths separately.
	internal void SetCursorPositionForTesting(int row, int channel, PatternCellField field)
		=> _cursor.SetPosition(row, channel, field);
	// Keep the active Source selector owned by Avalonia's flyout lifecycle.
	private Flyout? _sourceFlyout;
	// Last completed row-shift profile, deliberately independent of the
	// persistent song and its audio revision.
	private PatternRowMutationTiming? _lastRowMutationTiming;
	internal PatternRowMutationTiming? LastRowMutationTimingForTesting => _lastRowMutationTiming;
	private (int Row, int Channel)? _expandedCell;
	// Editor coordinates survive tab rebuilds, cursor changes and scrolling.
	// A new visual under an unmoved pointer is not a new hover gesture.
	private Point? _lastEffectPointerPosition;
	private PlaybackPatternPosition? _playbackPosition;
	internal PlaybackPatternPosition? PlaybackPositionForTesting => _playbackPosition;

	public PatternEditorControl(
		Window owner,
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		Action close,
		Action<string> changed,
		string backLabel = "← Document",
		UserInterfaceConfiguration? configuration = null,
		Func<NoteSchedule, Task>? audition = null,
		PatternLiveAuditionActions? liveAudition = null,
		Action<PatternEditorSwitchRequest>? switchPattern = null,
		PatternEditorOpenState? initialState = null,
		Func<PatternEditorPlaybackCursor, long, int?, DataPatternDefinition.CapturedRow?, Task>? manualRowAudition = null,
		PatternInputAuditionActions? inputAudition = null, bool midiConnected = false,
		IRecordingHeadTransport? recordingTransport = null,
		Func<bool>? isSchedulingAutomaticRows = null, Func<Task>? startOrdinaryPlayback = null,
		Func<Task>? stopOrdinaryPlayback = null, Func<Task>? panicPlayback = null)
		: this(
			owner,
			workspace,
			PatternEditorContext.ForPattern(workspace.Document, pattern),
			close,
			changed,
			backLabel,
			configuration,
			audition,
			liveAudition,
			switchPattern,
			initialState,
			manualRowAudition, inputAudition, midiConnected, recordingTransport, isSchedulingAutomaticRows, startOrdinaryPlayback, stopOrdinaryPlayback, panicPlayback)
	{
	}

	public PatternEditorControl(
		Window owner,
		DocumentWorkspace workspace,
		PatternEditorContext context,
		Action close,
		Action<string> changed,
		string backLabel = "← Document",
		UserInterfaceConfiguration? configuration = null,
		Func<NoteSchedule, Task>? audition = null,
		PatternLiveAuditionActions? liveAudition = null,
		Action<PatternEditorSwitchRequest>? switchPattern = null,
		PatternEditorOpenState? initialState = null,
		Func<PatternEditorPlaybackCursor, long, int?, DataPatternDefinition.CapturedRow?, Task>? manualRowAudition = null,
		PatternInputAuditionActions? inputAudition = null, bool midiConnected = false,
		IRecordingHeadTransport? recordingTransport = null,
		Func<bool>? isSchedulingAutomaticRows = null, Func<Task>? startOrdinaryPlayback = null,
		Func<Task>? stopOrdinaryPlayback = null, Func<Task>? panicPlayback = null)
		: this(false, owner, workspace, context, close, changed, backLabel, configuration, audition,
			liveAudition, switchPattern, initialState, manualRowAudition, inputAudition, midiConnected,
			recordingTransport, isSchedulingAutomaticRows, startOrdinaryPlayback, stopOrdinaryPlayback, panicPlayback)
	{
	}

	internal PatternEditorControl(
		bool useDrawingSurface,
		Window owner,
		DocumentWorkspace workspace,
		PatternEditorContext context,
		Action close,
		Action<string> changed,
		string backLabel = "← Document",
		UserInterfaceConfiguration? configuration = null,
		Func<NoteSchedule, Task>? audition = null,
		PatternLiveAuditionActions? liveAudition = null,
		Action<PatternEditorSwitchRequest>? switchPattern = null,
		PatternEditorOpenState? initialState = null,
		Func<PatternEditorPlaybackCursor, long, int?, DataPatternDefinition.CapturedRow?, Task>? manualRowAudition = null,
		PatternInputAuditionActions? inputAudition = null, bool midiConnected = false,
		IRecordingHeadTransport? recordingTransport = null,
		Func<bool>? isSchedulingAutomaticRows = null, Func<Task>? startOrdinaryPlayback = null,
		Func<Task>? stopOrdinaryPlayback = null, Func<Task>? panicPlayback = null)
	{
		using var diagnosticConstruct = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Construct);
		Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.Constructing, context?.DiagnosticId ?? 0);
		_useDrawingSurface = useDrawingSurface;
		_owner = owner ?? throw new ArgumentNullException(nameof(owner));
		_workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
		_context = context ?? throw new ArgumentNullException(nameof(context));
		_close = close ?? throw new ArgumentNullException(nameof(close));
		_changed = changed ?? throw new ArgumentNullException(nameof(changed));
		_audition = audition;
		_manualRowAudition = manualRowAudition;
		_isSchedulingAutomaticRows = isSchedulingAutomaticRows;
		_startOrdinaryPlayback = startOrdinaryPlayback;
		_stopOrdinaryPlayback = stopOrdinaryPlayback;
		_panicPlayback = panicPlayback;
		_inputAudition = inputAudition;
		_recordingTransport = recordingTransport;
		_inputMode.Select(initialState?.InputMode == PatternInputMode.Stop ? PatternInputMode.Stop : PatternInputMode.Pause);
		InitializeRecordingControls();
		_velocity = new(midiConnected, initialState?.Velocity, initialState?.VelocityExplicit ?? false);
		_midiControl.IsChecked = initialState?.MidiControl ?? true;
		_midiControl.IsVisible = midiConnected;
		_midiControl.Click += (_, _) => FocusCursorCell();
		ToolTip.SetTip(_midiControl, "Select Source by MIDI Program Change.");
		_liveAudition = liveAudition;
		_previewRepeatKeys = new HeldPhysicalKeyRepeatFilter(
			key => _ = OnConfirmedPreviewKeyUpAsync(key));
		_followRepeatKeys = new HeldPhysicalKeyRepeatFilter(_ => { });
		_switchPattern = switchPattern;
		_backLabel = backLabel ?? throw new ArgumentNullException(nameof(backLabel));
		_configuration = configuration ?? new UserInterfaceConfiguration();

		DataPatternDefinition pattern = GetInitialPattern(context);
		int initialDisplayRow =
			context.Rows.Count == 0
				? 0
				: context.InitialDisplayRow;
		int initialChannel = 0;
		PatternCellField initialField = PatternCellField.Note;
		if (initialState is not null
			&& !context.IsSequence
			&& context.Rows.Count != 0)
		{
			initialDisplayRow =
				Math.Clamp(
					initialState.PatternRow,
					0,
					context.Rows.Count - 1);
			DataPatternDefinition initialPattern =
				context.GetRow(initialDisplayRow).Pattern;
			initialChannel =
				Math.Clamp(
					initialState.Channel,
					0,
					initialPattern.ChannelCount - 1);
			initialField = initialState.Field;
		}
		_cursor.SetPosition(
			initialDisplayRow,
			initialChannel,
			initialField);

		_rowCount = NumberBox(pattern.RowCount);
		_channelCount = NumberBox(pattern.ChannelCount);
		_minorHighlight = NumberBox(pattern.MinorHighlightRows);
		_majorHighlight = NumberBox(pattern.MajorHighlightRows);

		_noteSources =
			PatternSourceCatalog.GetSources(workspace.Document);
		PatternSourceOption? defaultSource = null;
		if (initialState is not null)
		{
			foreach (PatternSourceOption source in _noteSources)
			{
				if (source.Id == initialState.SourceId)
				{
					defaultSource = source;
					break;
				}
			}
		}
		else
		{
			defaultSource = PatternSourceSelection.FindInitialSource(pattern, _noteSources);
			foreach (PatternSourceOption source in _noteSources)
			{
				if (defaultSource is not null) break;
				if (source.Id != pattern.Id)
				{
					defaultSource = source;
					break;
				}
			}
		}

		int baseOctave =
			initialState?.BaseOctave ?? 4;
		_noteInputState =
			new(
				defaultSource?.Id ?? Heresy.Core.Objects.ObjectId.None,
				baseOctave)
			{
				EditMask =
					initialState?.EditMask
						?? PatternEditMask.Default,
				CurrentVolume =
					initialState?.CurrentVolume,
				SkipRows =
					Math.Min(initialState?.SkipRows ?? 1, 128),
			};
		UpdateSkipValueDisplay();
		_skipEditor.ValueChanged += (_, _) =>
		{
			decimal? candidate = _skipEditor.Value;
			if (candidate is decimal value
				&& value >= 0 && value <= int.MaxValue
				&& value == decimal.Truncate(value))
			{
				if (_noteInputState.SkipRows != (int)value) InterruptPatternHistory();
				_noteInputState.SkipRows = (int)value;
			}
			else if (candidate.HasValue)
			{
				// Reject invalid values without changing the active Skip.
				UpdateSkipValueDisplay();
			}
		};
		_skipEditor.LostFocus += (_, _) => UpdateSkipValueDisplay();
		if (initialState?.Chord is PatternChordInputSnapshot chord)
			_chordInputState.Restore(chord);
		UpdateEditStateDisplay();
		_noteSource =
			new ComboBox
			{
				ItemsSource = _noteSources,
				SelectedItem = defaultSource,
				Width = 180,
				// The selected value and dropdown rows use the same two
				// independent colours, without replacing Source IDs.
				ItemTemplate = PatternSourceItemTemplate(),
			};
		_noteSource.SelectionChanged += (_, _) =>
		{
			if (!_selectingMidiSource) InterruptPatternHistory();
			_noteInputState.SourceId =
				_noteSource.SelectedItem is PatternSourceOption option
					? option.Id
					: Heresy.Core.Objects.ObjectId.None;
			if (!_selectingMidiSource) FocusCursorCell();
		};

		_noteOctave =
			new ComboBox
			{
				ItemsSource = new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 },
				SelectedItem = baseOctave,
				Width = 58,
			};
		_noteOctave.SelectionChanged += (_, _) =>
		{
			if (_noteOctave.SelectedItem is int octave)
			{
				InterruptPatternHistory();
				_noteInputState.BaseOctave = octave;
			}
			FocusCursorCell();
		};

		_scroll =
			new ScrollViewer
			{
				HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			};
		// ScrollChanged is raised after layout settles. Remember offset
		// changes immediately while the previous viewport is still valid:
		// F7 can reveal its initial row just before the preparation bar
		// shrinks the viewport, in the same layout cycle.
		_scroll.PropertyChanged += (_, e) =>
		{
			if (e.Property == ScrollViewer.OffsetProperty
				&& _scroll.Viewport.Height == _resizeViewportHeight)
				_resizeViewportOffset = _scroll.Offset.Y;
		};
		_scroll.ScrollChanged += OnGridScrollChanged;
		_message =
			new SelectableTextBlock
			{
				Text =
					$"Arrow keys move the tracker cursor. Shift+Arrow extends the marked block; Alt+B/Alt+E set its corners, Alt+D marks/expands by the major highlight, Alt+L marks the channel then pattern, and Alt+U unmarks. {ApplicationShortcutKeys.PrimaryLabel}+C/{ApplicationShortcutKeys.PrimaryLabel}+X copy or cut the marked block, {ApplicationShortcutKeys.PrimaryLabel}+V merge-pastes it, Shift+{ApplicationShortcutKeys.PrimaryLabel}+V overwrite-pastes it, and {ApplicationShortcutKeys.PrimaryLabel}+Delete clears it. {ApplicationShortcutKeys.PrimaryLabel}+Alt+Z/X/C/V/B/N/M chooses a chord; {ApplicationShortcutKeys.PrimaryLabel}+Alt+-/+ rotates it, {ApplicationShortcutKeys.PrimaryLabel}+Alt+Numpad */ changes its tone count, {ApplicationShortcutKeys.PrimaryLabel}+Alt+1..9 toggles tones, {ApplicationShortcutKeys.PrimaryLabel}+Alt+= enables all, and {ApplicationShortcutKeys.PrimaryLabel}+Alt+0 exits chord mode. Follow keeps the highlighted playback row in view without overriding manual positioning (NumPad Period, {ApplicationShortcutKeys.PrimaryLabel}+F, Scroll Lock); main Period and backtick retain their tracker edits. Type notes directly in the note field; the edit mask controls which Note/Source/Volume fields are stamped, and comma toggles the mask bit for the current field. Hold Shift while pressing tracker piano keys in the Note column to preview without editing; repeats are ignored and key release sends Note Off. Alt+0–9 selects the note-entry skip (default 1; 0 stays on the row); ordinary held-key repeats enter notes at successive skipped rows. Top-row 4 auditions the current note and 8 auditions the current row, advancing one row. Enter opens detailed note editing or expands a stacked effect strip.",
				TextWrapping = TextWrapping.Wrap,
			};

		// Effective typography may be supplied by a theme after attachment,
		// or change at runtime. Keep the two-and-a-quarter-line viewport
		// measured from the actual status font in both situations.
		_message.PropertyChanged += (_, args) =>
		{
			if (args.Property == TextBlock.FontSizeProperty || args.Property == TextBlock.FontFamilyProperty
				|| args.Property == TextBlock.FontStyleProperty || args.Property == TextBlock.FontStretchProperty
				|| args.Property == TextBlock.ForegroundProperty)
				RefreshDrawingTypography();
			if (args.Property == TextBlock.FontSizeProperty
				|| args.Property == TextBlock.FontFamilyProperty
				|| args.Property == TextBlock.FontWeightProperty
				|| args.Property == TextBlock.FontStyleProperty
				|| args.Property == TextBlock.LineHeightProperty
				|| args.Property == TextBlock.LineSpacingProperty)
			{
				UpdateStatusViewportHeight();
			}
		};

		_followCheckbox.PropertyChanged += (_, args) =>
		{
			if (args.Property == ToggleButton.IsCheckedProperty)
				SetFollowPlayback(_followCheckbox.IsChecked == true);
		};
		_title.PointerPressed += OnTitlePointerPressed;
		_titleEditor.KeyDown += OnTitleEditorKeyDown;
		_titleEditor.LostFocus += (_, _) => CloseTitleEdit(commit: true);

		Content = BuildContent();
		_owner.ScalingChanged += OnDrawingScaleChanged;
		UpdateStatusViewportHeight();
		AttachedToVisualTree += (_, _) =>
		{
			using var diagnosticAttach = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Attached);
			Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.Attached, _diagnosticGridRevision);
			UpdateStatusViewportHeight();
			RefreshDrawingTypography();
			RequestPlaybackFollow();
			// The constructor's grid is not attached when it first asks
			// for focus. Give the real cursor cell focus after attachment.
			FocusCursorCell();
			var initialFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
			Dispatcher.UIThread.Post(() =>
			{
				using var diagnosticLoaded = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.LoadedFocus);
				if (TopLevel.GetTopLevel(this) is { } top
					&& !GridHasKeyboardFocus
					&& (top.FocusManager?.GetFocusedElement() is null
						|| ReferenceEquals(top.FocusManager.GetFocusedElement(), initialFocus)))
					FocusCursorCell();
				RefreshCursorVisuals();
				if (DiagnosticId != 0 && Ui1Diagnostics.EditorEnabled
					&& !_historyEnded && TopLevel.GetTopLevel(this) is not null)
				{
					Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.Loaded, _diagnosticGridRevision);
					ObserveViewport();
					Ui1Diagnostics.EditorMemory(DiagnosticId, Ui1Diagnostics.EditorLife.Loaded);
				}
			}, DispatcherPriority.Loaded);
		};
		UpdateChordStatus();
		_owner.Deactivated += OnOwnerDeactivated;
		_historyDocument = workspace.Document;
		_cursor.ChannelChanging += OnHistoryChannelChanging;
		AddHandler(InputElement.KeyDownEvent, OnPatternHistoryKeyDown, RoutingStrategies.Tunnel);
		// Handle recording commands at the editor boundary, including
		// when the editor itself (rather than a child of its grid) owns
		// focus. The title editor retains its own Escape semantics.
		AddHandler(InputElement.KeyDownEvent, (_, e) =>
		{
			if (!e.Handled && _editingTitlePattern is null)
				HandleRecordingShortcut(e);
		}, RoutingStrategies.Tunnel);
		RefreshGrid();
		Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.Constructed, _context.DiagnosticId);
	}

	// F7 is explicit request intent, not a coordinate or ordered clear.
	// The transport echoes this unique ID only on that installed timeline.
	internal long BeginF7Follow()
	{
		CancelInitialPlaybackFollow();
		long id = Interlocked.Increment(ref _nextF7StartId);
		_f7StartId = id;
		return id;
	}

	internal void CancelInitialPlaybackFollow(long? generation = null)
	{
		if (generation.HasValue && generation != _f7StartId) return;
		_f7StartId = null;
		_f7StartVerified = false;
		_initialF7Follow = false;
		_reenableFollowReveal = false;
		StopObservingInitialFollowLayout();
	}

	internal void CompleteF7Start(long id, bool installed)
	{
		if (_f7StartId != id) return;
		if (installed) _f7StartVerified = true;
		else CancelInitialPlaybackFollow(id);
	}

	internal void SetPlaybackPresentation(PlaybackPresentationState state, bool compatible)
	{
		if (_historyEnded || !ReferenceEquals(_historyDocument, _workspace.Document)) return;
		var position = compatible ? state.Position : null;
		using var ui1Apply = Ui1Diagnostics.BeginApply(position);
		SynchronizeOrdinaryPlayback();
		if (_recordingHandle.HasValue)
		{
			CancelInitialPlaybackFollow();
			return; // The moving editor owns its actual presented recording visit.
		}

		bool changedTimeline = _presentationTimelineId != state.TimelineId;
		_presentationTimelineId = state.TimelineId;
		_presentationPositionVersion = state.PositionVersion;
		if (changedTimeline)
		{
			_lastFollowedDisplayRow = null;
			_initialF7Follow = false;
			_reenableFollowReveal = false;
		}
		if (_f7StartId is long id)
		{
			if (compatible && state.CursorStartId == id)
			{
				_f7StartVerified = true;
				// Policy A: first CURRENT displayable position of this exact
				// F7 request receives the minimum-distance reveal. The earlier
				// start row may have been superseded before UI service.
				if (position is not null && !_followPlayback)
					CancelInitialPlaybackFollow(id);
				else
					_initialF7Follow = position is not null;
			}
			else if (_f7StartVerified || state.CursorStartId == id)
				CancelInitialPlaybackFollow(id);
			// Otherwise the command may still be preparing, with former
			// playback visible. Its completion will settle the pending ID.
		}
		ApplyPlaybackPosition(position, changedTimeline, ui1Apply.Id);
	}

	// Direct recording projection and standalone editor tests do not
	// consume MainWindow's ordinary F7 intent.
	public void SetPlaybackPosition(PlaybackPatternPosition? position)
	{
		if (_historyEnded || !ReferenceEquals(_historyDocument, _workspace.Document)) return;
		using var ui1Apply = Ui1Diagnostics.BeginApply(position);
		SynchronizeOrdinaryPlayback();
		if (_recordingHandle.HasValue && !_projectingRecording)
			return;
		if (_f7StartId.HasValue) CancelInitialPlaybackFollow();
		ApplyPlaybackPosition(position, changedTimeline: false, ui1Apply.Id);
	}

	private void ApplyPlaybackPosition(PlaybackPatternPosition? position, bool changedTimeline, long diagnosticId)
	{
		if (position is null)
		{
			_lastFollowedDisplayRow = null;
			_initialF7Follow = false;
			_reenableFollowReveal = false;
			StopObservingInitialFollowLayout();
		}
		if (_playbackPosition != position || changedTimeline && position is not null)
		{
			_playbackPosition = position;
			Ui1Diagnostics.Changed(diagnosticId);
			RefreshScriptRecordingDisplays();
			if (position is not null)
				RevealRecordingPrefix(position.PatternId, position.PatternRow, position.SequenceId, position.SequenceEntryIndex);
			RemapPlaybackDisplayRows();
			RefreshCursorVisuals();
		}
		else if (!_initialF7Follow && !_reenableFollowReveal)
			return;

		if (_playbackDisplayRows.Count == 0)
		{
			_lastFollowedDisplayRow = null;
			_reenableFollowReveal = false;
			// A valid row outside this editor is not a pending layout
			// reveal. Do not carry its exception to some later alias.
			if (position is not null && _initialF7Follow)
				CancelInitialPlaybackFollow();
		}
		// Keep the matching intent until geometry is actually available.
		// A later position updates the target, not the historical paint.
		if ((_initialF7Follow || _reenableFollowReveal) && _followPlayback)
		{
			if (ScrollPlaybackRowIntoView()) return;
			if (_initialF7Follow && !_initialFollowLayoutObserved)
			{
				_initialFollowLayoutObserved = true;
				LayoutUpdated += OnInitialFollowLayoutUpdated;
			}
		}
		RequestPlaybackFollow();
	}

	private void SetFollowPlayback(bool enabled)
	{
		if (_inputMode.IsRecording)
		{
			if (_followCheckbox.IsChecked != true) _followCheckbox.IsChecked = true;
			return;
		}
		SetEffectiveFollowPlayback(enabled);
	}

	private void SetEffectiveFollowPlayback(bool enabled)
	{
		if (_followPlayback == enabled) return;
		InterruptPatternHistory();
		_lastFollowedDisplayRow = null;
		if (!enabled) CancelInitialPlaybackFollow();
		// Rejoining an existing highlight is like F7: reveal only as
		// much as necessary, then use ordinary row-transition tracking.
		// With no mapped highlight, retain ordinary first-highlight policy.
		_reenableFollowReveal = enabled && _playbackDisplayRows.Count != 0;
		_followPlayback = enabled;
		if (_followCheckbox.IsChecked != enabled)
			_followCheckbox.IsChecked = enabled;
		if (enabled && (!_reenableFollowReveal || !ScrollPlaybackRowIntoView()))
			RequestPlaybackFollow();
	}

	private void RequestPlaybackFollow()
	{
		if (!_followPlayback || _playbackDisplayRows.Count == 0 || _followScrollPosted)
			return;

		// Coalesce ordinary rapid updates and measure the actual laid-out
		// geometry after layout, never infer row positions from row numbers.
		_followScrollPosted = true;
		Dispatcher.UIThread.Post(() =>
		{
			_followScrollPosted = false;
			if (_followPlayback && !_historyEnded)
			{
				// A deferred F7 reveal must not use already superseded
				// geometry. Leave the one-shot armed for the next current pass.
				if (_initialF7Follow && _isCurrentF7Presentation?.Invoke(
					_presentationTimelineId, _presentationPositionVersion, _f7StartId) == false)
					return;
				ScrollPlaybackRowIntoView();
			}
		}, DispatcherPriority.Loaded);
	}

	private void StopObservingInitialFollowLayout()
	{
		if (!_initialFollowLayoutObserved) return;
		_initialFollowLayoutObserved = false;
		LayoutUpdated -= OnInitialFollowLayoutUpdated;
	}

	private void OnInitialFollowLayoutUpdated(object? sender, EventArgs e)
	{
		if (!_initialF7Follow || !_followPlayback || _historyEnded)
		{
			StopObservingInitialFollowLayout();
			return;
		}
		if (_isCurrentF7Presentation?.Invoke(_presentationTimelineId,
			_presentationPositionVersion, _f7StartId) != false)
			ScrollPlaybackRowIntoView();
	}

	private PatternPlaybackFollowScroll.RowBounds? PlaybackRowBounds(int displayRow)
	{
		if (IsDrawingSurfaceInstalled && _drawingSurface!.Geometry.TryGetRowBounds(displayRow, out Rect logical))
			return new PatternPlaybackFollowScroll.RowBounds(logical.Top, logical.Bottom);
		if (_patternGrid is not Grid grid
			|| !_rowHeaders.TryGetValue(displayRow, out Border? header)
			|| header.Bounds.Height <= 0)
			return null;
		Point? top = header.TranslatePoint(new Point(0, 0), grid);
		Point? bottom = header.TranslatePoint(new Point(0, header.Bounds.Height), grid);
		if (top is not Point t || bottom is not Point b) return null;
		var bounds = new PatternPlaybackFollowScroll.RowBounds(t.Y, b.Y);
		return bounds.IsValid ? bounds : null;
	}

	private bool ScrollPlaybackRowIntoView()
	{
		if ((!IsDrawingSurfaceInstalled && _patternGrid is null) || _playbackDisplayRows.Count == 0
			|| _scroll.Viewport.Height <= 0 || _scroll.Extent.Height <= 0)
			return false;

		List<(int DisplayRow, double CenterY)> rows = [];
		foreach (int displayRow in _playbackDisplayRows)
			if (PlaybackRowBounds(displayRow) is { } bounds)
				rows.Add((displayRow, bounds.Center));

		double viewportCenter = _scroll.Offset.Y + _scroll.Viewport.Height / 2;
		int? nearest = PatternPlaybackFollowScroll.NearestDisplayRow(rows, viewportCenter);
		if (nearest is not int nearestRow || PlaybackRowBounds(nearestRow) is not { } next)
			return false;

		bool initial = _initialF7Follow || _reenableFollowReveal;
		if (_initialF7Follow)
		{
			_f7StartId = null;
			_f7StartVerified = false;
		}
		_initialF7Follow = false;
		_reenableFollowReveal = false;
		StopObservingInitialFollowLayout();
		// Metadata-only updates or an already-followed row must not undo
		// manual scrolling; only a new highlighted row moves the viewport.
		if (!initial && _lastFollowedDisplayRow == nearestRow) return true;
		var previousBounds = _lastFollowedDisplayRow is int previous
			? PlaybackRowBounds(previous) : null;
		double offset = PatternPlaybackFollowScroll.FollowOffset(next, previousBounds?.Center,
			_scroll.Offset.Y, _scroll.Viewport.Height, _scroll.Extent.Height, initial,
			immediatePredecessor: _lastFollowedDisplayRow == nearestRow - 1
				? previousBounds : null);
		_lastFollowedDisplayRow = nearestRow;
		if (_scroll.Offset.Y != offset)
			_scroll.Offset = new Vector(_scroll.Offset.X, offset);
		return true;
	}

	// This is independent of playback position updates. In particular
	// the progress bar may appear and disappear within one long row.
	private void OnGridScrollChanged(object? sender, ScrollChangedEventArgs e)
	{
		if (!ReferenceEquals(e.Source, _scroll) || _historyEnded) return;
		using var diagnosticScroll = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Scroll);
		ObserveViewport();
		OnDrawingViewportChanged();
		double height = _scroll.Viewport.Height;
		double oldHeight = _resizeViewportHeight;
		double oldOffset = _resizeViewportOffset;
		_resizeViewportHeight = height;
		_resizeViewportOffset = _scroll.Offset.Y;
		if (oldHeight <= 0 || height <= 0 || oldHeight == height
			|| _scroll.Extent.Height <= 0)
			return;

		// Playback-follow moves the highlight independently of the edit
		// cursor. Anchor the actual followed occurrence when applicable;
		// otherwise use the ordinary edit cursor. An offscreen row does
		// not drag a manually positioned viewport back into view.
		int anchor = _followPlayback && _lastFollowedDisplayRow is int followed
			? followed : _cursor.Row;
		double offset = PatternPlaybackFollowScroll.ResizeOffset(
			PlaybackRowBounds(anchor)?.Center, oldOffset, oldHeight, height,
			_scroll.Extent.Height);
		if (Math.Abs(_scroll.Offset.Y - offset) > 1e-6)
			_scroll.Offset = new Vector(_scroll.Offset.X, offset);
	}

	private void OnFollowKeyDown(object? sender, KeyEventArgs e)
	{
		if (!PatternPlaybackFollowKeyboard.IsToggle(
			e.PhysicalKey, e.KeyModifiers))
		{
			return;
		}

		// Consume repeats rather than oscillating the flag every frame.
		// Use PhysicalKey so NumPad Decimal never aliases main Period.
		if (_followRepeatKeys.KeyDown(e.PhysicalKey))
			SetFollowPlayback(!_followPlayback);
		e.Handled = true;
	}

	private void OnFollowKeyUp(object? sender, KeyEventArgs e)
	{
		if (_followRepeatKeys.KeyUp(e.PhysicalKey))
			e.Handled = true;
	}

	private void OnFollowTextInput(object? sender, TextInputEventArgs e)
	{
		// On some platforms a handled physical KeyDown can still emit
		// text. The *keypad* shortcut must not also clear a Source or
		// edit an effect/volume, even in decimal-comma locales.
		if (PatternPlaybackFollowKeyboard.IsNumpadDecimalText(
			_followRepeatKeys.IsHeld(PhysicalKey.NumPadDecimal),
			e.Text))
		{
			e.Handled = true;
		}
	}

	private void UpdateSkipValueDisplay()
	{
		_skipEditor.Value = _noteInputState.SkipRows;
		_skipEditor.Text = _noteInputState.SkipRows.ToString(
			CultureInfo.InvariantCulture);
	}

	class ToolbarBuilder
	{
		Grid _container;
		Control _measurementPrototype;
		double _spacing;

		public Control ToolbarContainer => _container;
		public Control MeasurementPrototype => _measurementPrototype;

		public ToolbarBuilder(double spacing)
		{
			_container = new Grid() { VerticalAlignment = VerticalAlignment.Center };

			var subRow = new RowDefinition() { Height = GridLength.Auto };

			_container.RowDefinitions.Add(new());
			_container.RowDefinitions.Add(subRow);

			_spacing = spacing;

			_measurementPrototype = new Control() { Width = 1, VerticalAlignment = VerticalAlignment.Stretch };

			Grid.SetColumn(_measurementPrototype, 0);
			Grid.SetRow(_measurementPrototype, 0);

			_container.Children.Add(_measurementPrototype);
		}

		public void AddControl(Control control, Control? subControl = null)
		{
			int columnIndex = _container.ColumnDefinitions.Count();

			_container.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

			Grid.SetColumn(control, columnIndex);
			Grid.SetRow(control, 0);

			_container.Children.Add(control);

			control.VerticalAlignment = VerticalAlignment.Center;

			if (subControl != null)
			{
				Grid.SetColumn(subControl, columnIndex);
				Grid.SetRow(subControl, 1);

				_container.Children.Add(subControl);
			}

			if (_spacing > 0)
				_container.ColumnDefinitions.Add(new ColumnDefinition(_spacing, GridUnitType.Pixel));
		}

		public void AddDivider()
		{
			if (_container.ColumnDefinitions.Count == 0)
				return;

			var divider =
				new Rectangle()
				{
					Width = 1,
					Fill = Brushes.Gray,
					VerticalAlignment = VerticalAlignment.Stretch,
					Margin = new Thickness(horizontal: 0, vertical: 7),
				};

			int dividerColumn = _container.ColumnDefinitions.Count;

			_container.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

			Grid.SetColumn(divider, dividerColumn);
			Grid.SetRow(divider, 0);

			_container.Children.Add(divider);

			_container.ColumnDefinitions.Add(new ColumnDefinition(_spacing, GridUnitType.Pixel));
		}
	}

	private Control BuildContent()
	{
		Button back = new() { Content = _backLabel, MinWidth = 100 };
		EditorBackNavigation.Bind(this, back, _close);

		UpdateCurrentPatternControls();

		Button applyLayout = new() { Content = "Apply layout" };
		applyLayout.Click += async (_, _) => await ApplyLayoutAsync();
		FocusScopedDefaultButton.Bind(applyLayout, _rowCount, _channelCount, _minorHighlight, _majorHighlight);

		var skipEditorSizer =
			new NumericUpDown()
			{
				Value = 128,
				FormatString = "0",
				Opacity = 0,
				IsTabStop = false,
				IsHitTestVisible = false,
				HorizontalAlignment = HorizontalAlignment.Stretch,
			};

		_skipEditor.Bind(
			NumericUpDown.WidthProperty,
			new Binding()
			{
				Source = skipEditorSizer,
				Path = "Bounds.Width",
			});

		var skipEditorSizerGroup = new Grid();

		skipEditorSizerGroup.Children.Add(_skipEditor);
		skipEditorSizerGroup.Children.Add(skipEditorSizer);

		var toolbarBuilder = new ToolbarBuilder(spacing: 6);

		AddInputModeControls(toolbarBuilder);
		toolbarBuilder.AddControl(_noteSource, subControl: _midiControl);
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Octave",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_noteOctave);
		toolbarBuilder.AddDivider();
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Skip",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(skipEditorSizerGroup);
		toolbarBuilder.AddDivider();
		toolbarBuilder.AddControl(_followCheckbox);
		toolbarBuilder.AddDivider();
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Mask",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_editMaskDisplay);
		_editMaskDisplay.FieldClicked += ToggleInputMask;
		toolbarBuilder.AddDivider();
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Edit Vol",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_editVolumeDisplay);
		toolbarBuilder.AddDivider();
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Rows",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_rowCount);
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Channels",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_channelCount);
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Minor",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_minorHighlight);
		toolbarBuilder.AddControl(new TextBlock
		{
			Text = "Major",
			VerticalAlignment = VerticalAlignment.Center,
		});
		toolbarBuilder.AddControl(_majorHighlight);
		toolbarBuilder.AddControl(applyLayout);

		// The Back action is always visible. Everything from the title
		// through Apply layout scrolls together on narrow windows; Auto
		// leaves no toolbar scrollbar visible when all controls fit.
		Grid titleSlot = new() { VerticalAlignment = VerticalAlignment.Top };
		titleSlot.Bind(
			Grid.HeightProperty,
			new Binding()
			{
				Source = toolbarBuilder.MeasurementPrototype,
				Path = "Bounds.Height",
			});
		titleSlot.Children.Add(_title);
		titleSlot.Children.Add(_titleEditor);
		StackPanel toolbar = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			VerticalAlignment = VerticalAlignment.Top,
			// Fluent's horizontal scrollbar can overlay the viewport.
			// This permanently measured gutter keeps it below the inputs,
			// even while Auto hides the scrollbar at larger window widths.
			Margin = new Thickness(0, 0, 0, 20),
		};
		toolbar.Children.Add(titleSlot);
		toolbar.Children.Add(toolbarBuilder.ToolbarContainer);
		_toolbarScroll.Content = toolbar;

		DockPanel header = new() { Margin = new Thickness(10, 8) };
		back.Margin = new Thickness(0, 0, 10, 0);
		back.VerticalAlignment = VerticalAlignment.Top;
		DockPanel.SetDock(back, Dock.Left);
		header.Children.Add(back);
		header.Children.Add(_toolbarScroll);

		DockPanel root = new();
		DockPanel.SetDock(header, Dock.Top);
		root.Children.Add(header);

		Border chordBorder =
			new()
			{
				Padding = new Thickness(0, 2),
				Child = _chordStatus,
			};
		DockPanel.SetDock(chordBorder, Dock.Top);
		root.Children.Add(chordBorder);

		StackPanel statusLines = new()
		{
			Orientation = Orientation.Vertical,
			Spacing = 2,
		};
		statusLines.Children.Add(_message);
		statusLines.Children.Add(_effectHint);
		_statusScroll.Content = statusLines;
		Border messageBorder = new()
		{
			Padding = new Thickness(10, 3),
			Child = _statusScroll,
		};
		Grid body = new();
		_gridAndStatus = body;
		body.RowDefinitions.Add(new RowDefinition(GridLength.Star) { MinHeight = MinimumGridHeight });
		body.RowDefinitions.Add(new RowDefinition(new GridLength(StatusSplitterHeight)));
		body.RowDefinitions.Add(_statusRow);
		body.Children.Add(_scroll);
		GridSplitter splitter = new()
		{
			Name = "PatternStatusSplitter",
			ResizeDirection = GridResizeDirection.Rows,
			ResizeBehavior = GridResizeBehavior.PreviousAndNext,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			Background = Brushes.Gray,
			Focusable = false,
			IsTabStop = false,
		};
		Grid.SetRow(splitter, 1);
		body.Children.Add(splitter);
		Grid.SetRow(messageBorder, 2);
		body.Children.Add(messageBorder);
		root.Children.Add(body);

		_statusRow.PropertyChanged += (_, e) =>
		{
			if (e.Property == RowDefinition.HeightProperty && !_settingStatusHeight)
				_statusResized = true;
		};
		body.SizeChanged += (_, _) =>
		{
			if (_statusRow.Height.IsAbsolute)
				SetStatusPaneHeight(_statusRow.Height.Value);
		};
		// Ctrl+Tab crosses the whole grid as one region, rather than
		// traversing each focusable cell. Ordinary field navigation is
		// unchanged. The immediate preceding toolbar control is Apply.
		root.AddHandler(InputElement.KeyDownEvent, (_, e) =>
		{
			if (!e.Handled && GridHasKeyboardFocus && e.Key == Key.Tab
				&& e.KeyModifiers is KeyModifiers.Control
					or (KeyModifiers.Control | KeyModifiers.Shift))
			{
				e.Handled = true;
				if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
					applyLayout.Focus(NavigationMethod.Tab);
				else
					_statusScroll.Focus(NavigationMethod.Tab);
			}
		}, RoutingStrategies.Tunnel);
		_statusScroll.AddHandler(InputElement.KeyDownEvent, OnStatusKeyDown,
			RoutingStrategies.Tunnel);
		// A selectable diagnostic supports copying error text. Use one
		// tab stop for the pane; clicking the text may still focus it.
		if (_message is SelectableTextBlock selectable)
			selectable.IsTabStop = false;

		root.PointerMoved += OnRootPointerMoved;
		root.PointerExited += (_, _) => _lastEffectPointerPosition = null;
		root.AddHandler(
			InputElement.PointerPressedEvent,
			OnRootPointerPressed,
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		// Pattern-wide shortcuts are routed before focused cell editing,
		// without consuming the physical Backquote or main Period key.
		root.AddHandler(
			InputElement.KeyDownEvent,
			OnFollowKeyDown,
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		root.AddHandler(
			InputElement.KeyUpEvent,
			OnFollowKeyUp,
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		// Release a physically held preview even if focus moved to a
		// toolbar control between the press and release. Unrelated text
		// keys never enter this repeat filter.
		root.AddHandler(InputElement.KeyUpEvent, (_, e) =>
		{
			if (_previewRepeatKeys.IsHeld(e.PhysicalKey))
				OnCellKeyUp(e);
		}, RoutingStrategies.Tunnel, handledEventsToo: true);
		root.AddHandler(
			InputElement.TextInputEvent,
			OnFollowTextInput,
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		return root;
	}

	/// <summary>
	/// Default the bottom status content viewport to 2.25 actual font lines.
	/// After manual resizing, retain the chosen height. A separate unwrapped
	/// probe measures the themed TextBlock line metrics:
	/// the diagnostic itself can contain arbitrary wrapped/multiline text.
	/// The surrounding border's padding is intentionally outside this
	/// content-height contract.
	/// </summary>
	private void UpdateStatusViewportHeight()
	{
		TextBlock probe = new()
		{
			Text = "Ag",
			TextWrapping = TextWrapping.NoWrap,
			FontFamily = _message.FontFamily,
			FontSize = _message.FontSize,
			FontStyle = _message.FontStyle,
			FontWeight = _message.FontWeight,
			LineHeight = _message.LineHeight,
			LineSpacing = _message.LineSpacing,
		};
		probe.Measure(new Size(
			double.PositiveInfinity, double.PositiveInfinity));
		double lineHeight = probe.DesiredSize.Height;
		if (double.IsFinite(lineHeight) && lineHeight > 0)
		{
			_statusLineHeight = lineHeight;
			if (!_statusResized)
				SetStatusPaneHeight(lineHeight * StatusViewportTextRows + StatusPanePadding);
		}
	}

	private void SetStatusPaneHeight(double height)
	{
		double maximum = _gridAndStatus is { Bounds.Height: > 0 } body
			? Math.Max(_statusRow.MinHeight,
				body.Bounds.Height - MinimumGridHeight - StatusSplitterHeight)
			: double.PositiveInfinity;
		height = Math.Clamp(height, _statusRow.MinHeight, maximum);
		if (_statusRow.Height.IsAbsolute && Math.Abs(_statusRow.Height.Value - height) < 0.01)
			return;
		_settingStatusHeight = true;
		try { _statusRow.Height = new GridLength(height); }
		finally { _settingStatusHeight = false; }
	}

	private void OnStatusKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled || e.Key is not (Key.Up or Key.Down))
			return;
		double direction = e.Key == Key.Up ? -1 : 1;
		if (e.KeyModifiers == KeyModifiers.None)
		{
			e.Handled = true;
			_statusScroll.Offset = new Vector(_statusScroll.Offset.X,
				Math.Clamp(_statusScroll.Offset.Y + direction * _statusLineHeight,
					0, _statusScroll.ScrollBarMaximum.Y));
		}
		else if (e.KeyModifiers == KeyModifiers.Alt)
		{
			e.Handled = true;
			_statusResized = true;
			// Up moves the top edge upward; Down moves it downward.
			SetStatusPaneHeight(_statusRow.ActualHeight - direction * _statusLineHeight);
		}
	}

	private void OnTitlePointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (e.ClickCount != 2)
			return;
		BeginTitleEdit();
		e.Handled = true;
	}

	internal void BeginTitleEdit()
	{
		if (_editingTitlePattern is not null)
			return;
		InterruptPatternHistory();
		_editingTitlePattern = GetCurrentPattern();
		_titleEditor.Text = _editingTitlePattern.Name;
		_titleEditor.Width = Math.Max(160, _title.Bounds.Width + 24);
		// Preserve the label's layout slot while the textbox covers it.
		_title.Opacity = 0;
		_titleEditor.IsVisible = true;
		_titleEditor.Focus();
		_titleEditor.SelectAll();
	}

	internal void OnTitleEditorKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Key == Key.Escape)
		{
			CloseTitleEdit(commit: false);
			e.Handled = true;
			FocusCursorCell();
		}
		else if (e.Key == Key.Enter)
		{
			CloseTitleEdit(commit: true);
			e.Handled = true;
			FocusCursorCell();
		}
	}

	internal void CloseTitleEdit(bool commit)
	{
		DataPatternDefinition? pattern = _editingTitlePattern;
		if (pattern is null)
			return;

		// Clear this before hiding the focused control; its LostFocus
		// handler must not re-commit a cancelled Esc edit.
		_editingTitlePattern = null;
		string proposed = _titleEditor.Text?.Trim() ?? string.Empty;
		_titleEditor.IsVisible = false;
		_title.Opacity = 1;

		bool renamed = false;
		if (commit)
		{
			if (proposed.Length == 0)
				_message.Text = "Pattern name cannot be empty.";
			else if (!string.Equals(pattern.Name, proposed, StringComparison.Ordinal))
			{
				try
				{
					// Rename every tree placement without changing audio state.
					EditPatternAction(() => SongTreeEditor.RenameObject(_workspace.Document, pattern.Id, proposed), EditorEditBoundary.Discrete);
					renamed = true;
				}
				catch (Exception ex)
				{
					_message.Text = ex.Message;
				}
			}
		}

		UpdateCurrentPatternControls();
		if (renamed)
			_changed($"Renamed pattern to {proposed}.");
	}

	internal async Task ApplyLayoutAsync()
	{
		try
		{
			CommitPendingVolumeOnFocusLoss();
			FlushPatternHistory();
			DataPatternDefinition pattern = GetCurrentPattern();
			PatternEditorRow? preferred =
				_context.Rows.Count == 0
					? null
					: _context.GetRow(_cursor.Row);
			PatternCellField field = _cursor.Field;
			int channel = _cursor.Channel;

			int rows = ParseInt(_rowCount, "Rows");
			int channels = ParseInt(_channelCount, "Channels");
			int minor = ParseInt(_minorHighlight, "Minor highlight");
			int major = ParseInt(_majorHighlight, "Major highlight");

			if (PatternDocumentEditor.WouldDiscardCells(
				pattern,
				rows,
				channels))
			{
				ConfirmDialog confirm =
					new(
						"Shrink pattern",
						"Shrinking this pattern will discard one or more populated cells outside the new dimensions. Continue?",
						"Shrink");
				if (!await confirm.ShowAuditionDialog<bool>(_owner))
					return;
			}

			LayoutHistoryField? changedField = rows != pattern.RowCount ? LayoutHistoryField.Rows
				: channels != pattern.ChannelCount ? LayoutHistoryField.Channels
				: minor != pattern.MinorHighlightRows ? LayoutHistoryField.Minor
				: major != pattern.MajorHighlightRows ? LayoutHistoryField.Major : null;
			EditPatternAction(() => PatternDocumentEditor.UpdateLayout(
				_workspace,
				pattern,
				rows,
				channels,
				minor,
				major), EditorEditBoundary.Discrete,
				CurrentHistoryLocation() with { Layout = changedField });

			int displayRow = _context.Refresh(preferred);
			if (_context.Rows.Count != 0)
			{
				DataPatternDefinition focusedPattern =
					_context.GetRow(displayRow).Pattern;
				channel =
					Math.Min(channel, focusedPattern.ChannelCount - 1);
			}
			else
			{
				channel = 0;
			}
			_cursor.SetPosition(displayRow, channel, field);
			_selection.Clear();
			RefreshGrid();
			_changed($"Pattern layout updated: {pattern.Name}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	internal void RefreshGrid()
	{
		RetireDrawingSurface();
		_logicalTargetGeneration++;
		using var diagnosticGrid = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Grid);
		if (DiagnosticId != 0 && Ui1Diagnostics.EditorEnabled)
		{
			if (_patternGrid is not null)
				Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.GridReplacement,
					_diagnosticGridRevision, _cellBorders.Count, _rowHeaders.Count);
			_diagnosticGridRevision++;
			LayoutUpdated -= ObserveFirstLayout;
			LayoutUpdated += ObserveFirstLayout;
		}
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.RetireGrid))
		{
			// Display indices can change when the context is rebuilt.
			_lastFollowedDisplayRow = null;
			_volumeInput.Reset();
			_volumePreviewAddress = null;
			CollapseVisualEffects(collapseCursor: true);
			RetireEffectMenus();
			InvalidateVisualBaseline();
			_cellBorders.Clear();
			_unavailableCells.Clear();
			_cellTintLayers.Clear();
			_rangeOverlayLayers.Clear();
			_rowHeaders.Clear();
			_noteFields.Clear();
			_noteTexts.Clear();
			_octaveFields.Clear();
			_octaveTexts.Clear();
			_noteSuffixTexts.Clear();
			_sourceFields.Clear();
			_sourceTexts.Clear();
			_sourceNameBadges.Clear();
			_volumeFields.Clear();
			_volumeTexts.Clear();
			_effectStrips.Clear();
			_scriptRecordingDisplays.Clear();
			_realizedRows.Clear();
			_prefixLayouts.Clear();
			_nextHiddenRow = 0;
		}

		// Analyze displayed Sequence occurrences once per grid rebuild.
		// Repeated Patterns can carry different inherited Sources.
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Warnings))
			_flattenedIndications = FlattenedSourceEffectWarnings.Analyze(
				_workspace.Document, _context);
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Seek))
			_seekIndications = ReplayRequiredSeekWarnings.Analyze(
				_workspace.Document, _context);
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Ranges))
			_flattenedRanges = FlattenedSourceRangeProjection.Analyze(
				_workspace.Document, _context);
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Tints))
			_sourceTints = _flattenedRanges.ApplyConflictTints(
				PatternSourceTintResolver.Analyze(_workspace.Document, _context));
		RemapPlaybackDisplayRows();

		if (_useDrawingSurface)
		{
			InstallDrawingSurface();
			return;
		}

		Grid grid;
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Realize))
		{
			grid = new();
			_patternGrid = grid;
			grid.PropertyChanged += (_, e) =>
			{
				if (e.Property == InputElement.IsKeyboardFocusWithinProperty
					&& ReferenceEquals(_patternGrid, grid))
				{
					if (!grid.IsKeyboardFocusWithin) InterruptPatternHistory();
					RefreshCursorVisuals();
				}
			};
			int channelCount = _context.MaxChannelCount;
			_realizedChannelCount = channelCount;
			grid.ColumnDefinitions.Add(
				new ColumnDefinition(new GridLength(RowHeaderWidth)));
			for (int channel = 0; channel < channelCount; channel++)
				grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(CellWidth)));

			grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			AddText(grid, "Row", 0, 0, FontWeight.SemiBold);
			for (int channel = 0; channel < channelCount; channel++)
			{
				AddText(
					grid,
					$"Channel {channel + 1}",
					0,
					channel + 1,
					FontWeight.SemiBold);
			}

			int gridRow = 1;
			foreach (PatternEditorSegment segment in _context.Segments)
			{
				if (_context.IsSequence)
				{
					grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
					if (!AddScriptRecordingHeader(grid, segment, gridRow, channelCount + 1))
						AddSegmentHeader(grid, segment, gridRow, channelCount + 1);
					gridRow++;
				}

				if (segment.Pattern is not null && segment.DisplayRowCount > 0
					&& segment.StartRow > 0 && segment.SequenceEntryIndex is int order)
				{
					AddPrefixAndSuffix(grid, segment, order, channelCount, ref gridRow);
				}
				else
				{
					for (int offset = 0; offset < segment.DisplayRowCount; offset++)
					{
						int displayRow = segment.FirstDisplayRow + offset;
						AddRealizedRow(grid, gridRow++, channelCount, displayRow, _context.GetRow(displayRow));
					}
				}
			}
		}
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.GridAttach))
			_scroll.Content = grid;
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.InitialPresentation))
		{
			RefreshScriptRecordingDisplays();
			UpdateCurrentPatternControls();
			InvalidateVisualBaseline();
			RefreshCursorVisuals();
		}
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.InitialFocus))
		{
			FocusCursorCell();
			if (!_historyReplaying) RequestPlaybackFollow();
		}
		ObserveRealization();
	}

	/// <summary>
	/// Fixed-length row shifts do not change the context projection, grid
	/// dimensions or controls' display-row coordinates. Mutate the document
	/// once and redraw the affected row/channel cells in place, preserving
	/// all existing UI controls, focus, selection and scroll offsets.
	/// </summary>
	internal bool ApplyRowMutation(PatternRowMutationKind kind, bool allChannels)
	{
		using var diagnosticMutation = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.RowMutation);
		long started = Stopwatch.GetTimestamp();
		PatternEditorRow current = _context.GetRow(_cursor.Row);
		int? affectedChannel = allChannels ? null : _cursor.Channel;
		bool changed = EditPattern(() => PatternEditorRowMutation.Apply(
			_workspace, _context, _cursor, kind, allChannels));
		long mutated = Stopwatch.GetTimestamp();
		_volumeInput.Reset();
		_volumePreviewAddress = null;
		if (!changed)
		{
			_lastRowMutationTiming = new(
				Stopwatch.GetElapsedTime(started, mutated),
				TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
				Stopwatch.GetElapsedTime(started),
				0, _cellBorders.Count);
			_message.Text = "No populated row data was shifted.";
			RefreshCursorVisuals();
			FocusCursorCell();
			return false;
		}

		_logicalTargetGeneration++;
		// An expanded effect cursor can reference a cell shifted to another
		// row or discarded by Insert/Delete. Collapse it before repainting.
		CollapseVisualEffects(collapseCursor: true);
		int repainted = 0;
		for (int display = 0; display < _context.Rows.Count; display++)
		{
			PatternEditorRow row = _context.GetRow(display);
			if (!ReferenceEquals(row.Pattern, current.Pattern)
				|| row.PatternRow < current.PatternRow)
				continue;
			int from = affectedChannel ?? 0;
			int through = affectedChannel ?? row.Pattern.ChannelCount - 1;
			for (int channel = from; channel <= through; channel++)
			{
				RefreshCell(display, channel);
				repainted++;
			}
		}
		long painted = Stopwatch.GetTimestamp();

		// Source inheritance, flow control and flattened ranges can affect
		// subsequent rows and repeated Pattern occurrences. Re-analyze those
		// projections once, not once per cell. Their controls stay in place.
		RefreshFlattenedIndications();
		RefreshFlattenedRanges();
		long decorated = Stopwatch.GetTimestamp();
		// Focus did not move. Refreshing borders for every cell would
		// reintroduce the old full-grid cost; affected effect visuals
		// were already repainted by RefreshCell.
		RefreshEffectHint();
		FocusCursorCell();
		long finished = Stopwatch.GetTimestamp();
		_lastRowMutationTiming = new(
			Stopwatch.GetElapsedTime(started, mutated),
			Stopwatch.GetElapsedTime(mutated, painted),
			Stopwatch.GetElapsedTime(painted, decorated),
			Stopwatch.GetElapsedTime(decorated, finished),
			Stopwatch.GetElapsedTime(started, finished),
			repainted, _cellBorders.Count);
		_changed(
			$"{(kind == PatternRowMutationKind.Insert ? "Inserted" : "Deleted")} row data in {current.Pattern.Name} row {current.PatternRow}"
				+ (allChannels ? " across all channels" : $", channel {_cursor.Channel + 1}"));
		return true;
	}

	private Border BuildCell(
		RealizedRowAddress address,
		PatternEditorRow row,
		int channel,
		IBrush? rowBackground)
	{
		int displayRow = address.DisplayRow;
		Ui1Diagnostics.EditorDescriptor();
		PatternCellViewModel view =
			PatternCellViewModel.Create(
				_workspace.Document,
				row.Pattern,
				row.PatternRow,
				channel);

		TextBlock note = new()
		{
			FontWeight = FontWeight.Normal,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(2, 0),
			TextTrimming = TextTrimming.CharacterEllipsis,
		};
		Border noteField = new()
		{
			UseLayoutRounding = false,
			Height = RowHeight - 4,
			VerticalAlignment = VerticalAlignment.Center,
			BorderBrush = Brushes.Transparent,
			BorderThickness = new Thickness(2),
			Background = Brushes.Transparent,
		};
		TextBlock octaveText = new()
		{
			FontWeight = FontWeight.Normal,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center,
		};
		Border octaveField = new()
		{
			UseLayoutRounding = false,
			Height = RowHeight - 4,
			VerticalAlignment = VerticalAlignment.Center,
			BorderBrush = Brushes.Transparent,
			BorderThickness = new Thickness(2),
			Background = Brushes.Transparent,
		};
		// Both text labels share the same installed fixed-width family.
		// Their layout is independent of the cursor overlays.
		ScriptEditorFonts.ApplyTo(note);
		ScriptEditorFonts.ApplyTo(octaveText);
		note.UseLayoutRounding = false;
		octaveText.UseLayoutRounding = false;
		TextBlock noteSuffix = new()
		{
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
			IsHitTestVisible = false,
		};
		// The optional indicator takes only its natural text width, plus
		// 3 DIPs to separate it from Source. Cap very long combinations
		// so they ellipsize instead of consuming the whole Source field.
		Border indicatorArea = new()
		{
			Padding = new Thickness(0, 0, 3, 0),
			ClipToBounds = true,
			IsHitTestVisible = false,
			IsVisible = false,
			Child = noteSuffix,
		};
		noteSuffix.MaxWidth = CellWidth - VolumeWidth - EffectWidth
			- NoteNameWidth - NoteOctaveWidth
			- MinimumSourceWidth - indicatorArea.Padding.Right;
		// Note, Octave, indicator and Source become direct siblings
		// in one Grid. A nested spanning Grid would measure its indicator
		// wider than the parent Auto column and let Source overlap it.

		TextBlock sourceText =
			new()
			{
				Text = view.SourceText,
				FontWeight = FontWeight.Normal,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
			};
		// The Source badge fills the remaining width automatically.
		// "[mix]" stays beside Note/Octave, never inside this badge.
		Border sourceNameBadge = new()
		{
			Background = Brushes.Transparent,
			CornerRadius = new CornerRadius(2),
			Padding = new Thickness(3, 0),
			Margin = new Thickness(2, 0),
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			IsHitTestVisible = false,
			Child = sourceText,
		};
		UpdateSourceNameBadge(sourceNameBadge, sourceText,
			row.Pattern.Grid[row.PatternRow, channel]?.EffectiveSourceColumnId
				?? ObjectId.None,
			view.SourceText);
		Border sourceField =
			new()
			{
				Height = RowHeight - 4,
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				BorderBrush = Brushes.Transparent,
				BorderThickness = new Thickness(1),
				Background = Brushes.Transparent,
				Child = sourceNameBadge,
			};
		ToolTip.SetTip(sourceField, view.SourceText);
		MenuItem clearSource = new() { Header = "Clear" };
		clearSource.Click += (_, _) =>
			ClearSource(address.DisplayRow, channel);
		sourceField.ContextMenu =
			new ContextMenu
			{
				ItemsSource = new object[] { clearSource },
			};

		TextBlock volumeText =
			new()
			{
				Text = view.VolumeText,
				FontWeight = FontWeight.Normal,
				VerticalAlignment = VerticalAlignment.Center,
				HorizontalAlignment = HorizontalAlignment.Center,
			};
		Border volumeField =
			new()
			{
				Width = VolumeWidth,
				Height = RowHeight - 4,
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				BorderBrush = Brushes.Transparent,
				BorderThickness = new Thickness(1),
				Background = Brushes.Transparent,
				Child = volumeText,
			};

		PatternEffectStripControl effects =
			new(
				CellWidth - 2,
				EffectWidth,
				RowHeight - 2,
				() => ExpandVisualEffects(address.DisplayRow, channel),
				(effectIndex, field) =>
					SelectExpandedEffect(
						address.DisplayRow,
						channel,
						effectIndex,
						field),
				effectIndex =>
					_ = EditNativeEffectAtAsync(
						address.DisplayRow,
						channel,
						effectIndex),
				(effectIndex, after) =>
					_ = InsertNativeEffectAtAsync(
						address.DisplayRow,
						channel,
						effectIndex,
						after),
				() =>
					_ = InsertNativeEffectAtAsync(
						address.DisplayRow,
						channel,
						effectIndex: null,
						after: false),
				() =>
					_ = CopyEffectStackAsync(
						address.DisplayRow,
						channel),
				() =>
					_ = PasteEffectStackAsync(
						address.DisplayRow,
						channel),
				effectIndex =>
					DeleteEffectAt(
						address.DisplayRow,
						channel,
						effectIndex),
				(effectIndex, after) =>
					InsertEffectAt(
						address.DisplayRow,
						channel,
						effectIndex,
						after),
				(sourceIndex, targetIndex) =>
					ReorderEffectByDrag(
						address.DisplayRow,
						channel,
						sourceIndex,
						targetIndex),
				(effectIndex, after, command) =>
					InsertTrackerEffectAt(
						address.DisplayRow,
						channel,
						effectIndex,
						after,
						command),
				stack => IsCurrentEffectMenuTarget(address, channel, stack));
		effects.SetEffects(view.Effects);
		_flattenedIndications.TryGetValue(
			(displayRow, channel), out FlattenedSourceEditorIndication? indication);
		_seekIndications.TryGetValue(
			(displayRow, channel), out ReplayRequiredSeekIndication? seek);
		// The cell parent retains the theme/row/selection shade. Its child
		// provides the source tint across Note, Source, Volume and the effect
		// edge, while the effect tabs remain opaque independently coloured
		// children painted on top.
		PitchCellGrid content = new(note, octaveText, noteField, octaveField)
		{
			Background = GetSourceTintBrush(displayRow, channel),
			ClipToBounds = true,
		};
		// Fixed combined Note/Octave area followed by an Auto-sized optional
		// indicator and a star-sized Source; Volume/Effect stay at right.
		content.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(NoteNameWidth)));
		content.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(NoteOctaveWidth)));
		content.ColumnDefinitions.Add(
			new ColumnDefinition(GridLength.Auto));
		content.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
		content.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(VolumeWidth)));
		content.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(EffectWidth)));
		// Per-cell pieces of finite flattened rectangles form a continuous
		// outlined host range. They paint above the base source/row tint,
		// but beneath editable fields, independently coloured effect stickers
		// and all cursor/focus borders. No overlay receives pointer input.
		Grid rangeLayer = new() { IsHitTestVisible = false };
		Grid.SetColumnSpan(rangeLayer, 6);
		PopulateRangeOverlays(rangeLayer, _flattenedRanges!,
			(displayRow, channel));
		Grid.SetColumn(note, 0);
		Grid.SetColumn(octaveText, 1);
		Grid.SetColumn(noteField, 0);
		Grid.SetColumn(octaveField, 1);
		Grid.SetColumn(indicatorArea, 2);
		Grid.SetColumn(sourceField, 3);
		Grid.SetColumn(volumeField, 4);
		Grid.SetColumn(effects, 0);
		Grid.SetColumnSpan(effects, 6);
		content.Children.Add(rangeLayer);
		content.Children.Add(note);
		content.Children.Add(octaveText);
		// Draw independent cursor overlays above the labels. A Note
		// cursor spans both pitch components; the Octave cursor spans
		// only its own region. Neither border contributes text padding.
		content.Children.Add(noteField);
		content.Children.Add(octaveField);
		content.Children.Add(indicatorArea);
		content.Children.Add(sourceField);
		content.Children.Add(volumeField);
		// The extra active-cell stroke is painted inside the fixed 1-DIP
		// outer border, rather than changing its content inset on focus.
		// Keep opaque effect stickers above this stroke and all tint layers.
		Grid.SetColumnSpan(content.CellCursor, 6);
		content.Children.Add(content.CellCursor);
		content.Children.Add(effects);
		ApplyEditorIndications(note, octaveText, noteSuffix,
			noteField, octaveField, volumeField,
			effects, view.NoteText, indication, seek, view.PitchDetail);

		Border cell =
			new()
			{
				Width = CellWidth,
				Height = RowHeight,
				BorderBrush = Brushes.Gray,
				BorderThickness = new Thickness(1),
				Background = rowBackground ?? Brushes.Transparent,
				ClipToBounds = true,
				Focusable = true,
				Child = content,
			};

		cell.LostFocus += (_, _) =>
			CommitPendingVolumeOnFocusLoss(address.DisplayRow, channel);
		cell.PointerPressed += (_, e) =>
			OnCellPointerPressed(address.DisplayRow, channel, cell, e);
		cell.KeyDown += async (_, e) =>
			await OnCellKeyDownAsync(address.DisplayRow, channel, e);
		cell.KeyUp += (_, e) => OnCellKeyUp(e);
		cell.ContextRequested += (sender, e) =>
		{
			if (!e.Handled && ReferenceEquals(e.Source, cell) && !e.TryGetPosition(null, out _)
				&& CanAcceptCellInput && _cursor.Row == address.DisplayRow && _cursor.Channel == channel
				&& _cursor.Field is PatternCellField.EffectCommand or PatternCellField.EffectParameter
				&& effects.OpenKeyboardMenu(_cursor.IsExpanded ? _cursor.ExpandedEffectIndex : 0))
				e.Handled = true;
		};
		cell.TextInput += (_, e) =>
			OnCellTextInput(address.DisplayRow, channel, e);

		_cellBorders[(displayRow, channel)] = cell;
		_cellTintLayers[(displayRow, channel)] = content;
		_rangeOverlayLayers[(displayRow, channel)] = rangeLayer;
		_noteFields[(displayRow, channel)] = noteField;
		_noteTexts[(displayRow, channel)] = note;
		_octaveFields[(displayRow, channel)] = octaveField;
		_octaveTexts[(displayRow, channel)] = octaveText;
		_noteSuffixTexts[(displayRow, channel)] = noteSuffix;
		_sourceFields[(displayRow, channel)] = sourceField;
		_sourceTexts[(displayRow, channel)] = sourceText;
		_sourceNameBadges[(displayRow, channel)] = sourceNameBadge;
		_volumeFields[(displayRow, channel)] = volumeField;
		_volumeTexts[(displayRow, channel)] = volumeText;
		_effectStrips[(displayRow, channel)] = effects;
		return cell;
	}

	// A routed input event can outlive the editor it originally targeted
	// (including during window teardown). Do not interpret such an event
	// against a closed history or a replacement document. Keep EditPattern's
	// invariant check: callers that actually try stale mutations are bugs.
	private bool CanAcceptCellInput => !_historyEnded && !_historyReplaying
		&& ReferenceEquals(_historyDocument, _workspace.Document);

	private bool IgnoreCellInput(Avalonia.Interactivity.RoutedEventArgs e)
	{
		if (e.Handled) return true;
		if (CanAcceptCellInput) return false;
		e.Handled = true;
		return true;
	}

	private void OnCellPointerPressed(
		int row,
		int channel,
		Border cell,
		PointerPressedEventArgs e)
	{
		if (IgnoreCellInput(e)) return;
		// The strip's context request belongs to the hit tab, not the
		// outer cell's left-click navigation/expand/collapse path.
		if (e.GetCurrentPoint(cell).Properties.IsRightButtonPressed
			&& e.Source is Visual hit
			&& (hit is PatternEffectStripControl
				|| hit.GetVisualAncestors().Any(ancestor => ancestor is PatternEffectStripControl)))
			return;
		if (_recordingHandle.HasValue)
		{
			e.Handled = true;
			_ = RequestMouseRecordingJumpAsync(row, channel);
			return;
		}

		PatternEditorRow editorRow = _context.GetRow(row);
		Point point = e.GetPosition(cell);
		PatternCell? patternCell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		int effectCount = patternCell?.Effects.Count ?? 0;
		bool singleTrackerStyle =
			effectCount != 1
				|| PatternEffectCodec.IsTrackerStyle(
					patternCell!.Effects[0]);
		// Read the *arranged* Source boundary, not a guessed text width:
		// the Auto column varies with the indicator, font and DPI.
		double sourceLeft =
			_sourceFields.TryGetValue((row, channel), out Border? arrangedSource)
				? arrangedSource.Bounds.Left + cell.BorderThickness.Left
				: NoteNameWidth + NoteOctaveWidth;
		// Hit testing follows the input columns, never the fitted outline.
		// This retains the empty part of the Octave column as a hit target.
		Grid? pitchGrid = cell.Child as Grid;
		double octaveLeft = cell.BorderThickness.Left
			+ (pitchGrid is null ? NoteNameWidth :
				pitchGrid.ColumnDefinitions[0].ActualWidth > 0
					? pitchGrid.ColumnDefinitions[0].ActualWidth
					: pitchGrid.ColumnDefinitions[0].Width.Value);
		double octaveWidth = pitchGrid is null ? NoteOctaveWidth :
			pitchGrid.ColumnDefinitions[1].ActualWidth > 0
				? pitchGrid.ColumnDefinitions[1].ActualWidth
				: pitchGrid.ColumnDefinitions[1].Width.Value;
		PatternCellField field =
			PatternCellFieldGeometry.HitTest(
				point.X,
				CellWidth,
				CellWidth - VolumeWidth - EffectWidth - sourceLeft,
				VolumeWidth,
				EffectWidth,
				effectCount,
				singleTrackerStyle,
				octaveLeft: octaveLeft,
				octaveWidth: octaveWidth);

		NavigatePointerCell(row, channel, field, e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed);
		e.Handled = true;
	}

	internal async Task OnCellKeyDownAsync(
		int row,
		int channel,
		KeyEventArgs e)
	{
		using var ui1Cursor = Ui1Diagnostics.BeginCursor((int)e.Key, row, channel);
		if (IgnoreCellInput(e)) return;
		if (HandleRecordingShortcut(e)) return;
		// Playback commands bubble to MainWindow before the moving Note
		// field consumes arbitrary non-note keys. This includes continuous
		// F5/F7 handoffs and explicit restarts, not just F8 panic.
		if ((e.KeyModifiers == KeyModifiers.None && e.Key is Key.F5 or Key.F6 or Key.F7 or Key.F8)
			|| (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.Shift)
			|| ApplicationShortcutKeys.Matches(e, Key.F5))
			return;
		if (_recordingHandle.HasValue)
		{
			row = _cursor.Row;
			channel = _cursor.Channel;
			// Primary Up/Down changes the selected Source, not the row.
			if (PatternSourceNavigationKeyboard.TryGetDelta(e.Key, e.KeyModifiers, out int movingSourceDelta))
			{
				MoveCurrentSource(movingSourceDelta);
				e.Handled = true;
				FocusCursorCell();
				return;
			}
			if (e.Key is Key.Left or Key.Right
				|| e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
			{
				if (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift or KeyModifiers.Alt)
				{
					int delta = e.Key == Key.Left || e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.Shift ? -1 : 1;
					int next = Math.Clamp(channel + delta, 0, _context.GetRow(row).Pattern.ChannelCount - 1);
					_cursor.SetPosition(row, next, PatternCellField.Note);
					if (e.Key != Key.Tab && e.KeyModifiers == KeyModifiers.Shift)
						_selection.Extend(row, channel, row, next);
					RefreshCursorVisuals();
					FocusCursorCell();
				}
				e.Handled = true;
				return;
			}
			if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
			{
				e.Handled = true; // Only producer-authorized navigation can change the row.
				return;
			}
		}
		long inputTimestamp = Stopwatch.GetTimestamp();
		// Each new key event expires any unmatched suppressed TextInput
		// from the preceding physically handled punctuation key.
		_suppressHandledTrackerKeyTextInput = false;
		// The grid owns F2 while a tracker cell is focused; the title's
		// existing inline editor owns all rename validation, Enter/Escape
		// and persistence. Toolbar TextBoxes do not route through this cell.
		if (RenameKeyboardShortcut.IsRequested(
			e.Key, e.KeyModifiers, e.Handled))
		{
			BeginTitleEdit();
			e.Handled = true;
			return;
		}
		// Explicit row stepping is stationary-only. Consume the physical
		// key and its TextInput before even reanchoring a stale cell event.
		// The transport's producer state is independent of displayed position.
		if ((_cursor.Field == PatternCellField.Note || _cursor.Row != row || _cursor.Channel != channel)
			&& (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0
			&& PatternAuditionKeyboard.TryGetKind(e.PhysicalKey, out _)
			&& _isSchedulingAutomaticRows?.Invoke() == true)
		{
			e.Handled = true;
			_suppressHandledTrackerKeyTextInput = true;
			return;
		}
		if (_cursor.Row != row || _cursor.Channel != channel)
			_cursor.SetPosition(row, channel, PatternCellField.Note);

		// Backspace on a partially typed Volume cancels the first digit.
		// This must run before any navigation or focus-loss commit can
		// reinterpret the provisional two-digit preview as a real edit.
		if (_cursor.Field == PatternCellField.Volume
			&& e.Key == Key.Back
			&& e.KeyModifiers == KeyModifiers.None
			&& _volumePreviewAddress == (row, channel)
			&& _volumeInput.PendingTensDigit.HasValue)
		{
			_volumeInput.Reset();
			RefreshVolumePreview();
			NotifyPatternHistory();
			e.Handled = true;
			return;
		}

		PatternEditorRow editorRow = _context.GetRow(row);

		if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
		{
			if (_volumeInput.PendingTensDigit.HasValue)
			{
				_volumeInput.Reset();
				RefreshVolumePreview();
				NotifyPatternHistory();
			}
			else if (_expandedCell is not null)
				CollapseVisualEffects(collapseCursor: true);
			else
				return; // MainWindow's ordinary editor-back routing owns plain Escape.
			e.Handled = true;
			return;
		}

		if (PatternSkipKeyboard.TryGetValue(
			e.PhysicalKey, e.KeyModifiers, out int skipRows))
		{
			InterruptPatternHistory();
			_noteInputState.SkipRows = skipRows;
			UpdateSkipValueDisplay();
			_message.Text = $"Tracker note skip set to {skipRows}.";
			e.Handled = true;
			return;
		}

		// A lifecycle event has no octave to edit. Allow the physical piano
		// keys (including its number-row sharps) to replace it, without
		// changing logical focus merely because we navigated onto this row.
		bool lifecyclePitchEntry = _cursor.Field == PatternCellField.Octave
			&& editorRow.Pattern.Grid[editorRow.PatternRow, channel]?.Note
				is PatternNoteOff or PatternNoteCut
			&& PatternNoteKeyboard.TryGetSemitoneOffset(e.PhysicalKey, out _)
			&& (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;
		// Otherwise the existing octave digit and suppression rules apply.
		if (_cursor.Field == PatternCellField.Octave && !lifecyclePitchEntry)
		{
			if (PatternOctaveKeyboardEditor.TryGetDigit(
				e.PhysicalKey, e.KeyModifiers, out int enteredOctave))
			{
				int editedRow = _cursor.Row;
				int editedChannel = _cursor.Channel;
				PatternEditorRow edited = _context.GetRow(editedRow);
				bool changed = EditCurrentPattern(
					_context, _cursor, mapped =>
						PatternOctaveKeyboardEditor.Type(
							_workspace, mapped.Pattern, _cursor,
							enteredOctave, _noteInputState.SkipRows));
				if (changed)
				{
					RefreshUnderlyingCell(edited.Pattern, edited.PatternRow,
						editedChannel);
					_changed(
						$"Changed tracker octave in {edited.Pattern.Name} row {edited.PatternRow}, channel {editedChannel + 1}");
				}
				_suppressHandledTrackerKeyTextInput = true;
				e.Handled = true;
				UpdateCurrentPatternControls();
				RefreshCursorVisuals();
				FocusCursorCell();
				return;
			}
			if (e.PhysicalKey is PhysicalKey.Comma or PhysicalKey.Period
				|| PatternNoteKeyboard.TryGetTrackerCharacter(
					e.PhysicalKey, out _))
			{
				// Also suppress TextInput from physically handled keys.
				// In particular comma and period must never edit/advance.
				_suppressHandledTrackerKeyTextInput = true;
				e.Handled = true;
				return;
			}
		}

		bool stopPiano = _inputMode.EditingMode == PatternInputMode.Stop
			&& PatternNoteKeyboard.TryGetSemitoneOffset(e.PhysicalKey, out _)
			&& (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;
		if ((_cursor.Field == PatternCellField.Note || lifecyclePitchEntry)
			&& (stopPiano || PatternPreviewKeyRouting.IsPreviewOnly(
				_heldPreviewKeys, e.PhysicalKey, e.KeyModifiers)))
		{
			// Shift+piano previews; an already previewing key remains
			// preview-only until its own release, even if Shift goes up.
			// Ignore Xephyr's synthetic release/press repeat pairs.
			bool firstPress = _previewRepeatKeys.KeyDown(e.PhysicalKey);
			e.Handled = true;
			_suppressHandledTrackerKeyTextInput = true;
			if (!firstPress)
				return;
			HeldNotePreviewAction? action = _heldPreviewKeys.KeyDown(
				e.PhysicalKey, _noteInputState.BaseOctave, e.KeyModifiers, forcePreview: stopPiano);
			if (action is StartHeldNotePreviewAction preview)
				await StartHeldPreviewAsync(editorRow, channel, preview, inputTimestamp);
			return;
		}

		// Tracker punctuation is identified ONLY by the physical
		// QWERTY comma/period key positions, like the physical piano.
		// Effect editing is deliberately excluded: its TextInput is
		// layout-sensitive (e.g. Dvorak QWERTY-period gives effect V).
		if ((_cursor.Field is PatternCellField.Note
			or PatternCellField.Source
			or PatternCellField.Volume)
			&& PatternPunctuationKeyboard.TryGetCommand(
				e.PhysicalKey, e.KeyModifiers,
				out PatternPunctuationCommand punctuation))
		{
			_suppressHandledTrackerKeyTextInput = true;
			_volumeInput.Reset();
			RefreshVolumePreview();
			switch (punctuation)
			{
				case PatternPunctuationCommand.ToggleEditMask:
					ToggleInputMask(_cursor.Field);
					break;

				case PatternPunctuationCommand.ClearField:
					if (_cursor.Field == PatternCellField.Note)
					{
						// Note and every effect clear unconditionally. Source
						// and Volume clear only when their edit-mask bits are
						// enabled. Unlike clipboard-region Clear, disabled
						// columns retain their exact existing values.
						bool changed = EditPattern(() => PatternDocumentEditor.ClearNoteSubfield(
							_workspace, editorRow.Pattern, editorRow.PatternRow,
							channel, _noteInputState.EditMask));
						if (changed)
						{
							RefreshUnderlyingCell(
								editorRow.Pattern, editorRow.PatternRow, channel);
							_changed(
								$"Cleared tracker Note and enabled fields in {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
						}
						_message.Text = changed
							? "Cleared Note, effects, and enabled Source/Volume fields."
							: "No enabled fields or effects needed clearing.";
						AdvanceAfterTrackerClear();
					}
					else if (_cursor.Field == PatternCellField.Source)
					{
						ClearSource(row, channel);
						_message.Text = "Cleared Source field.";
						AdvanceAfterTrackerClear();
					}
					else
					{
						// Retain the Volume keyboard's established clear/advance
						// semantics and only reset this field, not the Note/FX.
						PatternVolumeInputResult result =
							EditCurrentPattern(
								_context, _cursor,
								mapped => PatternVolumeKeyboardEditor.Type(
									_workspace, mapped.Pattern, _cursor,
									_volumeInput, '.',
									clearSkipRows: _noteInputState.SkipRows));
						_noteInputState.CurrentVolume =
							editorRow.Pattern.Grid[
								editorRow.PatternRow, channel]?.Volume;
						UpdateEditStateDisplay();
						if (result.Changed)
						{
							RefreshUnderlyingCell(
								editorRow.Pattern, editorRow.PatternRow, channel);
							_changed(
									$"Cleared volume in {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
						}
						_message.Text = "Cleared Volume field.";
					}
					break;

				default:
					throw new ArgumentOutOfRangeException(nameof(punctuation));
			}

			e.Handled = true;
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		PatternCell? cell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		(int Row, int Channel)? previouslyExpanded = _expandedCell;

		if (PatternChordKeyboard.TryGetCommand(
			e.PhysicalKey,
			e.KeyModifiers,
			out PatternChordCommand chordCommand))
		{
			InterruptPatternHistory();
			HandleChordCommand(chordCommand);
			UpdateChordStatus();
			e.Handled = true;
			FocusCursorCell();
			return;
		}

		if (PatternOctaveKeyboard.TryAdjust(
			e.PhysicalKey,
			e.KeyModifiers,
			_noteInputState.BaseOctave,
			out int octave))
		{
			InterruptPatternHistory();
			_noteInputState.BaseOctave = octave;
			_noteOctave.SelectedItem = octave;
			_message.Text = $"Tracker octave set to {octave}.";
			e.Handled = true;
			FocusCursorCell();
			return;
		}

		if (PatternSourceNavigationKeyboard.TryGetDelta(
			e.Key,
			e.KeyModifiers,
			out int sourceDelta))
		{
			MoveCurrentSource(sourceDelta);
			e.Handled = true;
			FocusCursorCell();
			return;
		}

		if (PatternSelectionKeyboard.TryGetCommand(
			e.Key,
			e.KeyModifiers,
			out PatternSelectionCommand selectionCommand))
		{
			int originalRow = _cursor.Row;
			int originalChannel = _cursor.Channel;

			switch (selectionCommand)
			{
				case PatternSelectionCommand.SetStart:
					_selection.SetStart(
						_cursor.Row,
						_cursor.Channel);
					break;

				case PatternSelectionCommand.SetEnd:
					_selection.SetEnd(
						_cursor.Row,
						_cursor.Channel);
					break;

				case PatternSelectionCommand.SelectMajorBlock:
					PatternSelectionEditor.SelectMajorBlock(
						_context,
						_cursor,
						_selection);
					break;

				case PatternSelectionCommand.SelectColumnOrPattern:
					PatternSelectionEditor.SelectColumnOrPattern(
						_context,
						_cursor,
						_selection);
					break;

				case PatternSelectionCommand.Clear:
					_selection.Clear();
					break;

				case PatternSelectionCommand.ExtendLeft:
					PatternEditorContextCursor.MoveLeft(
						_context,
						_cursor);
					_selection.Extend(
						originalRow,
						originalChannel,
						_cursor.Row,
						_cursor.Channel);
					break;

				case PatternSelectionCommand.ExtendRight:
					PatternEditorContextCursor.MoveRight(
						_context,
						_cursor);
					_selection.Extend(
						originalRow,
						originalChannel,
						_cursor.Row,
						_cursor.Channel);
					break;

				case PatternSelectionCommand.ExtendUp:
					PatternEditorContextCursor.MoveUp(
						_context,
						_cursor);
					_selection.Extend(
						originalRow,
						originalChannel,
						_cursor.Row,
						_cursor.Channel);
					break;

				case PatternSelectionCommand.ExtendDown:
					PatternEditorContextCursor.MoveDown(
						_context,
						_cursor);
					_selection.Extend(
						originalRow,
						originalChannel,
						_cursor.Row,
						_cursor.Channel);
					break;

				default:
					throw new ArgumentOutOfRangeException(
						nameof(selectionCommand));
			}

			_volumeInput.Reset();
			e.Handled = true;
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		bool effectField =
			_cursor.Field is
				PatternCellField.EffectCommand
				or PatternCellField.EffectParameter;
		if (PatternRegionClipboardKeyboard.TryGetCommand(
			e.Key,
			e.KeyModifiers,
			out PatternRegionClipboardCommand clipboardCommand))
		{
			await HandlePatternRegionClipboardAsync(
				row,
				channel,
				effectField,
				clipboardCommand);
			e.Handled = true;
			return;
		}

		if ((e.KeyModifiers & KeyModifiers.Alt) != 0
			&& e.Key == Key.N
			&& _cursor.Field is
				PatternCellField.EffectCommand
				or PatternCellField.EffectParameter)
		{
			int? effectIndex =
				cell is null || cell.Effects.Count == 0
					? null
					: _cursor.IsExpanded
						? _cursor.ExpandedEffectIndex
						: 0;
			bool after =
				(e.KeyModifiers & KeyModifiers.Shift) != 0;
			await InsertNativeEffectAtAsync(
				row,
				channel,
				effectIndex,
				after);
			e.Handled = true;
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		KeyModifiers channelNavigationBlockers =
			KeyModifiers.Control
				| KeyModifiers.Meta
				| KeyModifiers.Shift;
		if (!_cursor.IsExpanded
			&& (e.KeyModifiers & KeyModifiers.Alt) != 0
			&& (e.KeyModifiers & channelNavigationBlockers) == 0
			&& e.Key is Key.Left or Key.Right)
		{
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			PatternEditorContextCursor.MoveChannel(
				_context,
				_cursor,
				e.Key == Key.Left ? -1 : 1);
			e.Handled = true;
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		if ((e.KeyModifiers & KeyModifiers.Alt) != 0
			&& HandleAltEffectKey(row, channel, cell, e))
		{
			e.Handled = true;
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		if (PatternRowMutationKeyboard.TryGet(
			e.Key, e.KeyModifiers, effectField,
			out PatternRowMutationKind rowMutation,
			out bool allChannels))
		{
			ApplyRowMutation(rowMutation, allChannels);
			e.Handled = true;
			return;
		}

		if (_cursor.Field == PatternCellField.Source)
		{
			if (e.Key == Key.Enter)
			{
				PatternSourceOption? selected =
					PatternSourceSelection.FindExplicitSource(
						cell,
						_noteSources);
				if (selected is null)
				{
					_message.Text =
						cell is null || cell.EffectiveSourceColumnId.IsNone
							? "This Source field is empty."
							: "This Source is no longer available.";
				}
				else
				{
					_noteSource.SelectedItem = selected;
					_message.Text =
						$"Current Source set to {selected.DisplayName}.";
				}

				e.Handled = true;
				FocusCursorCell();
				return;
			}

			if ((e.KeyModifiers & KeyModifiers.Alt) != 0
				&& e.Key == Key.Down
				&& OpenSourceAt(row, channel))
			{
				e.Handled = true;
				return;
			}

			if (e.Key == Key.Space)
			{
				if (_noteSource.SelectedItem is PatternSourceOption option)
				{
					SetSource(row, channel, option.Id);
					_message.Text =
						$"Source set to {option.DisplayName}.";
				}
				else
				{
					_message.Text =
						"Choose a Source in the pattern toolbar before using Space.";
				}
				e.Handled = true;
				return;
			}
		}

		KeyModifiers noteBlockingModifiers =
			KeyModifiers.Control
				| KeyModifiers.Alt
				| KeyModifiers.Meta;
		if (_cursor.Field == PatternCellField.Note
			&& (e.KeyModifiers & noteBlockingModifiers) == 0
			&& PatternAuditionKeyboard.TryGetKind(
				e.PhysicalKey,
				out PatternAuditionKind auditionKind))
		{
			e.Handled = true;
			_suppressHandledTrackerKeyTextInput = true;
			if (_manualRowAudition is not null)
			{
				// Capture occurrence, local row and channel before changing the
				// cursor. The next keydown must target the next displayed
				// row even while cold preparation of this row is pending.
				var playbackCursor = _context.GetPlaybackCursor(row);
				await AuditionManualRowAsync(playbackCursor, inputTimestamp,
					auditionKind == PatternAuditionKind.Note ? channel : null);
			}
			else
			{
				await AuditionCurrentAsync(auditionKind, editorRow, channel);
			}
			return;
		}
		if ((_cursor.Field == PatternCellField.Note || lifecyclePitchEntry)
			&& (e.KeyModifiers & noteBlockingModifiers) == 0)
		{
			int editedRow = _cursor.Row;
			int editedChannel = _cursor.Channel;
			PatternEditorRow edited = _context.GetRow(editedRow);
			var entryCursor = _context.GetPlaybackCursor(editedRow);
			// Use the existing Note editor, including its mask, chord and Skip
			// semantics. Restore the Octave field unless a pitch was applied.
			if (lifecyclePitchEntry)
				_cursor.SetPosition(editedRow, editedChannel, PatternCellField.Note);

			if (PatternNoteKeyboard.TryGetSemitoneOffset(e.PhysicalKey, out int offset))
			{
				int relative = (_noteInputState.BaseOctave - 4) * 12 + offset;
				_suppressHandledTrackerKeyTextInput = true;
				e.Handled = true;
				await EnterPitchedGestureAsync(new(relative, Math.Pow(2.0, relative / 12.0),
					null, inputTimestamp), lifecyclePitchEntry);
				return;
			}
			if (_recordingHandle.HasValue)
			{
				e.Handled = true;
				if (PatternNoteKeyboard.TryGetTrackerCharacter(e.PhysicalKey, out char lifecycleKey)
					&& lifecycleKey is '1' or '`' or '~')
				{
					_suppressHandledTrackerKeyTextInput = true;
					await EnterMovingGestureAsync(new(0, 1, null, inputTimestamp), null,
						lifecycleKey == '1' ? NoteDisplacementAction.Cut : NoteDisplacementAction.Off);
				}
				return;
			}
			if (_inputMode.EditingMode == PatternInputMode.Stop
				&& PatternNoteKeyboard.TryGetTrackerCharacter(e.PhysicalKey, out char trackerKey)
				&& trackerKey is '1' or '`' or '~')
			{
				_suppressHandledTrackerKeyTextInput = true;
				e.Handled = true;
				return;
			}

			PatternNoteInputResult noteResult =
				EditCurrentPattern(
					_context,
					_cursor,
					mapped =>
						PatternNoteKeyboardEditor.TypePhysical(
							_workspace,
							mapped.Pattern,
							_cursor,
							_noteInputState,
							e.PhysicalKey));

			if (lifecyclePitchEntry && edited.Pattern.Grid[edited.PatternRow, editedChannel]?.Note is not StartPatternNote)
				_cursor.SetPosition(_cursor.Row, _cursor.Channel, PatternCellField.Octave);
			if (noteResult.Handled)
			{
				// KeyDown can produce TextInput from the previously focused
				// row before an asynchronous live audition finishes. Suppress
				// it immediately, not after awaiting the audio callback.
				_suppressHandledTrackerKeyTextInput = true;
				e.Handled = true;
				if (noteResult.Rejected)
				{
					_message.Text =
						"Choose a current sound source before entering pitched notes.";
				}
				else
				{
					if (noteResult.Changed)
					{
						RefreshUnderlyingCell(
							edited.Pattern,
							edited.PatternRow,
							editedChannel);
						_changed(
							$"Edited tracker entry in {edited.Pattern.Name} row {edited.PatternRow}, channel {editedChannel + 1}");
					}
				}
				UpdateCurrentPatternControls();
				RefreshCursorVisuals();
				FocusCursorCell();

				if (!noteResult.Rejected && noteResult.NoteApplied)
				{
					await PlayEnteredNotesAsync(edited, entryCursor, [editedChannel], inputTimestamp);
				}
				return;
			}
		}

		if (PatternNoteColumnNavigationKeyboard.TryGetDelta(
			e.Key,
			e.KeyModifiers,
			out int noteColumnDelta))
		{
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			bool moved =
				PatternEditorContextCursor.MoveToAdjacentNote(
					_context,
					_cursor,
					noteColumnDelta);
			if (moved && _expandedCell is not null)
				CollapseVisualEffects(collapseCursor: false);

			e.Handled = true;
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		if (PatternRowBoundaryNavigationKeyboard.TryGetFirst(
			e.Key,
			e.KeyModifiers,
			out bool firstRow))
		{
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			if (_expandedCell is not null)
				CollapseVisualEffects(collapseCursor: true);

			bool moved =
				firstRow
					? PatternEditorContextCursor.MoveToFirstRow(_context, _cursor)
					: PatternEditorContextCursor.MoveToLastRow(_context, _cursor);
			bool switched =
				!moved
					&& !_context.IsSequence
					&& SwitchStandalonePatternBoundary(firstRow);

			e.Handled = true;
			if (switched)
				return;

			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		if (PatternCornerNavigationKeyboard.TryGetTopLeft(
			e.Key,
			e.KeyModifiers,
			out bool topLeft))
		{
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			if (_expandedCell is not null)
				CollapseVisualEffects(collapseCursor: true);

			if (topLeft)
				PatternEditorContextCursor.MoveToTopLeft(_context, _cursor);
			else
				PatternEditorContextCursor.MoveToBottomRight(_context, _cursor);

			e.Handled = true;
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		KeyModifiers homeEndBlockers =
			KeyModifiers.Control
				| KeyModifiers.Alt
				| KeyModifiers.Meta
				| KeyModifiers.Shift;
		if ((e.KeyModifiers & homeEndBlockers) == 0
			&& e.Key is Key.Home or Key.End)
		{
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			if (_expandedCell is not null)
				CollapseVisualEffects(collapseCursor: true);

			if (e.Key == Key.Home)
				PatternEditorContextCursor.MoveHome(_context, _cursor);
			else
				PatternEditorContextCursor.MoveEnd(_context, _cursor);

			e.Handled = true;
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			return;
		}

		// Page keys move the tracker cursor (including intermediate Sequence
		// channel clamps) first. The ScrollViewer only corrects visibility
		// afterward; it must never page independently of keyboard focus.
		// Shift+Page repeats Shift+Up/Down's rectangular selection extension.
		if ((e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
			&& e.Key is Key.PageUp or Key.PageDown)
		{
			int fromRow = _cursor.Row;
			int fromChannel = _cursor.Channel;
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			int movedRows = PatternPageNavigation.Move(
				_context, _cursor, _scroll.Viewport.Height, RowHeight,
				down: e.Key == Key.PageDown);
			if (previouslyExpanded is not null)
				CollapseVisualEffects(collapseCursor: false);
			if (e.KeyModifiers == KeyModifiers.Shift && movedRows > 0)
				_selection.Extend(fromRow, fromChannel,
					_cursor.Row, _cursor.Channel);

			e.Handled = true;
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			ScrollCursorIntoView();
			return;
		}

		switch (e.Key)
		{
			case Key.Left:
				CommitPendingVolumeOnFocusLoss();
				_volumeInput.Reset();
				PatternEditorContextCursor.MoveLeft(_context, _cursor);
				e.Handled = true;
				break;

			case Key.Right:
				CommitPendingVolumeOnFocusLoss();
				_volumeInput.Reset();
				PatternEditorContextCursor.MoveRight(_context, _cursor);
				e.Handled = true;
				break;

			case Key.Up:
				CommitPendingVolumeOnFocusLoss();
				_volumeInput.Reset();
				PatternEditorContextCursor.MoveUp(_context, _cursor);
				if (previouslyExpanded is not null)
					CollapseVisualEffects(collapseCursor: false);
				e.Handled = true;
				break;

			case Key.Down:
				CommitPendingVolumeOnFocusLoss();
				_volumeInput.Reset();
				PatternEditorContextCursor.MoveDown(_context, _cursor);
				if (previouslyExpanded is not null)
					CollapseVisualEffects(collapseCursor: false);
				e.Handled = true;
				break;

			case Key.Enter:
				if (_cursor.Field == PatternCellField.Note)
				{
					await EditCellAsync(row, channel);
					e.Handled = true;
					return;
				}

				if (_cursor.IsExpanded
					&& _cursor.ExpandedField == ExpandedEffectField.Native)
				{
					await EditNativeEffectAtAsync(
						row,
						channel,
						_cursor.ExpandedEffectIndex);
					e.Handled = true;
					return;
				}

				if (_cursor.IsExpanded)
				{
					_cursor.HandleEnter(cell);
					CollapseVisualEffects(collapseCursor: false);
				}
				else if (cell is not null && cell.Effects.Count > 1)
				{
					_cursor.HandleEnter(cell);
					ExpandVisualEffects(row, channel);
				}
				else if (cell is not null
					&& cell.Effects.Count == 1
					&& !PatternEffectCodec.IsTrackerStyle(
						cell.Effects[0]))
				{
					await EditNativeEffectAtAsync(
						row,
						channel,
						0);
					e.Handled = true;
					return;
				}
				e.Handled = true;
				break;

			default:
				return;
		}

		UpdateCurrentPatternControls();
		RefreshCursorVisuals();
		FocusCursorCell();
	}

	private async Task PlayEnteredNotesAsync(PatternEditorRow editorRow,
		PatternEditorPlaybackCursor playbackCursor, IReadOnlyList<int> channels, long inputTimestamp, double? auditionVolume = null)
	{
		if (channels.Count == 0)
			return;
		if (_manualRowAudition is not null)
		{
			try
			{
				// Skip and focus have already been applied by note entry.
				int? selectedChannel = channels.Count == 1 ? channels[0] : null;
				var capture = selectedChannel is int channel
					? editorRow.Pattern.CaptureRow(editorRow.PatternRow, channel)
					: editorRow.Pattern.CaptureChannels(editorRow.PatternRow, channels);
				if (auditionVolume.HasValue)
					capture = capture.WithAuditionNoteVolume(auditionVolume.Value);
				await _manualRowAudition(playbackCursor, inputTimestamp, selectedChannel, capture);
			}
			catch (Exception ex)
			{
				_message.Text = $"Entered-note playback failed: {ex.Message}";
			}
			return;
		}

		// Compatibility for hosts that do not supply manual row delivery.
		foreach (int channel in channels)
			await PlayEnteredNoteAsync(editorRow, channel, inputTimestamp);
	}

	private async Task PlayEnteredNoteAsync(
		PatternEditorRow editorRow,
		int channel, long inputTimestamp)
	{
		if (_liveAudition is null)
			return;

		try
		{
			var liveEvent =
				PatternLiveEventCompiler.CompileEnteredNote(
					editorRow.Pattern,
					editorRow.PatternRow,
					channel);
			if (liveEvent is not null)
				await _liveAudition.SendEventAsync(liveEvent with { InputTimestamp = inputTimestamp });
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Entered-note playback failed: {ex.Message}";
		}
	}

	private async Task AuditionManualRowAsync(
		PatternEditorPlaybackCursor playbackCursor, long inputTimestamp, int? selectedChannel)
	{
		// Like note entry, navigation belongs to the physical keydown,
		// not to its asynchronous playback acknowledgement. Never move
		// or restore focus from a late continuation.
		PatternEditorContextCursor.MoveDown(_context, _cursor);
		UpdateCurrentPatternControls();
		RefreshCursorVisuals();
		FocusCursorCell();
		try
		{
			await _manualRowAudition!(playbackCursor, inputTimestamp, selectedChannel, null);
			_message.Text = selectedChannel.HasValue
				? "Auditioned current channel."
				: "Auditioned current row.";
		}
		catch (Exception ex)
		{
			_message.Text = $"Audition failed: {ex.Message}";
		}
	}

	private async Task AuditionCurrentAsync(
		PatternAuditionKind kind,
		PatternEditorRow editorRow,
		int channel)
	{
		NoteSchedule schedule =
			kind switch
			{
				PatternAuditionKind.Note =>
					PatternAuditionCompiler.CompileNote(
						editorRow.Pattern,
						editorRow.PatternRow,
						channel),
				PatternAuditionKind.Row =>
					PatternAuditionCompiler.CompileRow(
						editorRow.Pattern,
						editorRow.PatternRow),
				_ =>
					throw new ArgumentOutOfRangeException(
						nameof(kind)),
			};

		try
		{
			if (_audition is null)
			{
				_message.Text =
					"Realtime audition is not configured in this host.";
			}
			else
			{
				await _audition(schedule);
				_message.Text =
					kind == PatternAuditionKind.Note
						? "Auditioned current note."
						: "Auditioned current row.";
			}
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Audition failed: {ex.Message}";
		}
		finally
		{
			PatternEditorContextCursor.MoveDown(
				_context,
				_cursor);
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
		}
	}

	internal async void OnOwnerDeactivated(
		object? sender,
		EventArgs e)
	{
		_ = sender;
		_ = e;
		_followRepeatKeys.Clear();
		_previewRepeatKeys.Clear();
		if (_volumePreviewAddress is (int row, int channel))
			CommitPendingVolumeOnFocusLoss(row, channel);
		_volumeInput.Reset();
		RefreshVolumePreview();
		await ReleaseAllHeldPreviewsAsync();
	}

	protected override void OnDetachedFromVisualTree(
		Avalonia.VisualTreeAttachmentEventArgs e)
	{
		RetireRecordingEditor();
		CommitPendingVolumeOnLeavingEditor();
		EndHistorySession();
		_owner.Deactivated -= OnOwnerDeactivated;
		_owner.ScalingChanged -= OnDrawingScaleChanged;
		_cursor.ChannelChanging -= OnHistoryChannelChanging;
		_followRepeatKeys.Clear();
		_previewRepeatKeys.Clear();
		if (_inputAudition is not null)
		{
			_heldPreviewKeys.ReleaseAll();
			_ = CutPatternVoicesAsync(false);
		}
		else _ = ReleaseAllHeldPreviewsAsync();
		_ = StopMidiAsync();
		if (DiagnosticId != 0) LayoutUpdated -= ObserveFirstLayout;
		base.OnDetachedFromVisualTree(e);
		Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.Detached, _diagnosticGridRevision);
		Ui1Diagnostics.EditorMemory(DiagnosticId, Ui1Diagnostics.EditorLife.Detached);
	}

	private async Task ReleaseAllHeldPreviewsAsync()
	{
		IReadOnlyList<ReleaseHeldNotePreviewAction> releases =
			_heldPreviewKeys.ReleaseAll();

		if (_inputAudition is not null)
		{
			await Task.WhenAll(releases.Select(release =>
				ReleasePatternPressAsync(false, (uint)release.VoiceId, Stopwatch.GetTimestamp())));
			return;
		}
		if (_liveAudition is null)
			return;

		foreach (ReleaseHeldNotePreviewAction release in releases)
		{
			try
			{
				await _liveAudition.SendEventAsync(
					PatternLiveEventCompiler.CompileHeldPreviewRelease(
						(uint)release.VoiceId));
			}
			catch (Exception ex)
			{
				_message.Text =
					$"Preview release failed: {ex.Message}";
			}
		}
	}

	private void OnCellKeyUp(KeyEventArgs e)
	{
		// Xephyr can send a fake key-up before its next repeat keydown.
		// Only a confirmed release should disarm Shift+piano preview or
		// send Note Off for a held tracker piano key.
		if (_previewRepeatKeys.KeyUp(e.PhysicalKey))
			e.Handled = true;
	}

	private async Task OnConfirmedPreviewKeyUpAsync(PhysicalKey key)
	{
		// Preserve the established repeat-filter confirmation semantics.
		long inputTimestamp = Stopwatch.GetTimestamp();
		HeldNotePreviewAction? action = _heldPreviewKeys.KeyUp(key);
		if (action is not ReleaseHeldNotePreviewAction release)
			return;
		if (_inputAudition is not null)
		{
			await ReleasePatternPressAsync(false, (uint)release.VoiceId, inputTimestamp);
			return;
		}
		if (_liveAudition is null)
			return;
		try
		{
			await _liveAudition.SendEventAsync(
				PatternLiveEventCompiler.CompileHeldPreviewRelease(
					(uint)release.VoiceId) with { InputTimestamp = inputTimestamp });
			_message.Text = "Released preview note.";
		}
		catch (Exception ex)
		{
			_message.Text = $"Preview release failed: {ex.Message}";
		}
	}

	private async Task StartHeldPreviewAsync(
		PatternEditorRow editorRow,
		int channel,
		StartHeldNotePreviewAction preview, long inputTimestamp)
	{
		if (_inputAudition is not null)
		{
			try
			{
				if (_inputMode.EditingMode == PatternInputMode.Stop)
				{
					await EnterPitchedGestureAsync(new(
						(_noteInputState.BaseOctave - 4) * 12 + preview.VoiceId,
						preview.PitchMultiplier, null, inputTimestamp),
						pcHoldPress: (uint)preview.VoiceId);
					return;
				}
				var cursor = _context.GetPlaybackCursor(_cursor.Row);
				double volume = _inputAudition.ReadChannelVolume(cursor, channel);
				StartNoteCommand? start = PatternAuditionCompiler.CompileHeldNoteStart(
					editorRow.Pattern, editorRow.PatternRow, channel, preview.PitchMultiplier);
				if (start is not null)
					await StartPatternVoiceAsync(false, (uint)preview.VoiceId, null, cursor,
						start with { Volume = volume }, 1.0, inputTimestamp);
			}
			catch (Exception ex) { _message.Text = $"Preview failed: {ex.Message}"; }
			return;
		}
		if (_liveAudition is null)
			return;

		try
		{
			var liveEvent = _inputMode.EditingMode == PatternInputMode.Stop
				? SelectedSourceStart(preview.PitchMultiplier) is { } selected
					? new LivePlaybackEvent(ChannelTarget.Virtual((uint)preview.VoiceId), [selected])
					: null
				: PatternLiveEventCompiler.CompileHeldPreviewStart(
					editorRow.Pattern,
					editorRow.PatternRow,
					channel,
					(uint)preview.VoiceId,
					preview.PitchMultiplier);

			if (liveEvent is null)
			{
				_message.Text =
					"Preview note has no resolved Source.";
				return;
			}

			await _liveAudition.SendEventAsync(liveEvent with { InputTimestamp = inputTimestamp });
			_message.Text =
				"Previewing tracker note; release the key for Note Off.";
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Preview failed: {ex.Message}";
		}
	}

	internal void OnCellTextInput(
		int row,
		int channel,
		TextInputEventArgs e)
	{
		if (IgnoreCellInput(e)) return;
		if (string.IsNullOrEmpty(e.Text))
			return;

		// A handled physical Note/punctuation KeyDown may have already
		// advanced to a different row. Ignore the follow-up TextInput
		// BEFORE any cursor re-mapping, regardless of its layout glyph.
		if (_suppressHandledTrackerKeyTextInput)
		{
			_suppressHandledTrackerKeyTextInput = false;
			e.Handled = true;
			return;
		}

		// The octave digit edits only through the physical numeric KeyDown
		// path. Do not interpret any trailing layout-aware TextInput.
		if (_cursor.Field == PatternCellField.Octave)
		{
			e.Handled = true;
			return;
		}

		if (!_recordingHandle.HasValue && (_cursor.Row != row || _cursor.Channel != channel))
			_cursor.SetPosition(row, channel, PatternCellField.Note);

		char value = e.Text[0];
		// This is still a tracker field, so punctuation commands are
		// physical-only: Dvorak W/E text ','/'.' must NOT toggle/clear
		// Note, Source, or Volume. Effect text stays layout-sensitive.
		if ((_cursor.Field is PatternCellField.Note
			or PatternCellField.Source
			or PatternCellField.Volume)
			&& value is ',' or '.')
		{
			e.Handled = true;
			return;
		}

		if (PatternPatternNavigationKeyboard.TryGetDelta(
			value,
			out int patternDelta))
		{
			CommitPendingVolumeOnFocusLoss();
			_volumeInput.Reset();
			RefreshVolumePreview();
			if (!_recordingHandle.HasValue) SwitchPattern(patternDelta);
			e.Handled = true;
			return;
		}

		if (PatternSourceNavigationKeyboard.TryGetDelta(
			value,
			out int sourceDelta))
		{
			_volumeInput.Reset();
			RefreshVolumePreview();
			MoveCurrentSource(sourceDelta);
			e.Handled = true;
			FocusCursorCell();
			return;
		}

		int editedRow = _cursor.Row;
		int editedChannel = _cursor.Channel;
		PatternEditorRow edited = _context.GetRow(editedRow);

		if (_cursor.Field == PatternCellField.Note)
		{
			// Tracker notes are driven by KeyDown/PhysicalKey so their piano
			// geometry is independent of the active keyboard layout. Consuming
			// TextInput here also prevents a handled physical key from entering
			// the same note a second time through its produced text symbol.
			e.Handled = true;
			return;
		}

		if (_cursor.Field == PatternCellField.Source)
		{
			if (value == '.')
			{
				ClearSource(row, channel);
				AdvanceAfterTrackerClear();
				e.Handled = true;
			}
			return;
		}

		if (_cursor.Field == PatternCellField.Volume)
		{
			if (_volumePreviewAddress is (int previousRow, int previousChannel)
				&& (previousRow != editedRow || previousChannel != editedChannel))
			{
				// Never interpret a second digit as belonging to another
				// displayed Sequence occurrence or another focused cell.
				_volumeInput.Reset();
				RefreshVolumePreview();
			}
			PatternVolumeInputResult volumeResult =
				EditCurrentPattern(
					_context,
					_cursor,
					mapped =>
						PatternVolumeKeyboardEditor.Type(
							_workspace,
							mapped.Pattern,
							_cursor,
							_volumeInput,
							value,
							clearSkipRows: _noteInputState.SkipRows));

			if (!volumeResult.Handled)
				return;

			if (!volumeResult.Completed && !volumeResult.Rejected
				&& _volumeInput.PendingTensDigit.HasValue)
				_volumePreviewAddress = (editedRow, editedChannel);
			NotifyPatternHistory();

			if (volumeResult.Rejected)
			{
				_message.Text =
					"Volume must be entered as a decimal tracker value from 00 through 64.";
			}
			else if (volumeResult.Completed)
			{
				_noteInputState.CurrentVolume =
					edited.Pattern.Grid[
						edited.PatternRow,
						editedChannel]?.Volume;
				UpdateEditStateDisplay();
			}

			if (!volumeResult.Rejected && volumeResult.Changed)
			{
				RefreshUnderlyingCell(
					edited.Pattern,
					edited.PatternRow,
					editedChannel);
				_changed(
					$"Edited volume in {edited.Pattern.Name} row {edited.PatternRow}, channel {editedChannel + 1}");
			}

			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			e.Handled = true;
			return;
		}

		PatternEffectInputResult result =
			EditCurrentPattern(
				_context,
				_cursor,
				mapped =>
					PatternEffectKeyboardEditor.Type(
						_workspace,
						mapped.Pattern,
						_cursor,
						value,
						clearSkipRows: _noteInputState.SkipRows));

		if (result.Rejected)
		{
			// This is an actual rejected edit, so keep it on the diagnostic
			// line. The selection hint remains independently visible.
			_message.Text = PatternEffectStatusHints.RejectedInput(
				_cursor,
				edited.Pattern.Grid[edited.PatternRow, editedChannel]);
			e.Handled = true;
			return;
		}

		if (result.Changed)
		{
			RefreshUnderlyingCell(
				edited.Pattern,
				edited.PatternRow,
				editedChannel);
			_changed(
				$"Edited effect in {edited.Pattern.Name} row {edited.PatternRow}, channel {editedChannel + 1}");
		}

		UpdateCurrentPatternControls();
		RefreshCursorVisuals();
		FocusCursorCell();
		e.Handled = true;
	}

	private bool SwitchStandalonePatternBoundary(
		bool firstRow)
	{
		if (_switchPattern is null
			|| _context.Rows.Count == 0)
		{
			return false;
		}

		_switchPattern(
			new PatternEditorSwitchRequest(
				firstRow ? -1 : 1,
				new PatternEditorOpenState(
					_noteInputState.SourceId,
					_noteInputState.BaseOctave,
					firstRow ? 0 : int.MaxValue,
					_cursor.Channel,
					_cursor.Field,
					_noteInputState.EditMask,
					_noteInputState.CurrentVolume,
					_chordInputState.IsActive
						? _chordInputState.CreateSnapshot()
						: null,
					_noteInputState.SkipRows, _inputMode.RestingMode, _velocity.Mode, _velocity.ExplicitChoice, _midiControl.IsChecked == true)));
		return true;
	}

	private void SwitchPattern(
		int delta)
	{
		if (_context.IsSequence)
		{
			if (_context.Rows.Count == 0)
			{
				_message.Text =
					"This sequence view has no editable pattern rows.";
				return;
			}

			int? targetDisplayRow =
				_context.FindAdjacentPatternDisplayRow(
					_cursor.Row,
					delta);
			if (targetDisplayRow is not int target)
			{
				_message.Text =
					delta > 0
						? "There is no next editable pattern in this sequence."
						: "There is no previous editable pattern in this sequence.";
				return;
			}

			PatternCellField field = _cursor.Field;
			CollapseVisualEffects(collapseCursor: true);
			PatternEditorRow targetRow = _context.GetRow(target);
			int channel =
				Math.Min(
					_cursor.Channel,
					targetRow.Pattern.ChannelCount - 1);
			_cursor.SetPosition(
				target,
				channel,
				field);
			_volumeInput.Reset();
			UpdateCurrentPatternControls();
			RefreshCursorVisuals();
			FocusCursorCell();
			_message.Text =
				$"Switched to {targetRow.Pattern.Name}.";
			return;
		}

		if (_switchPattern is null)
		{
			_message.Text =
				"Pattern switching is not available in this editor context.";
			return;
		}

		PatternEditorRow currentRow =
			_context.GetRow(_cursor.Row);
		_switchPattern(
			new PatternEditorSwitchRequest(
				delta,
				new PatternEditorOpenState(
					_noteInputState.SourceId,
					_noteInputState.BaseOctave,
					currentRow.PatternRow,
					_cursor.Channel,
					_cursor.Field,
					_noteInputState.EditMask,
					_noteInputState.CurrentVolume,
					_chordInputState.IsActive
						? _chordInputState.CreateSnapshot()
						: null,
					_noteInputState.SkipRows, _inputMode.RestingMode, _velocity.Mode, _velocity.ExplicitChoice, _midiControl.IsChecked == true)));
	}

	private void HandleChordCommand(
		PatternChordCommand command)
	{
		switch (command.Kind)
		{
			case PatternChordCommandKind.Exit:
				_chordInputState.Exit();
				_message.Text =
					"Exited chord mode; single-note entry is active.";
				break;

			case PatternChordCommandKind.Select:
				_chordInputState.Select(
					command.ChordType
						?? throw new InvalidOperationException(
							"Chord-selection command has no chord type."));
				_message.Text =
					$"Chord set to {FormatChordType(_chordInputState.Type!.Value)}.";
				break;

			case PatternChordCommandKind.RotateFirstToEnd:
				if (!RequireActiveChord())
					return;
				_chordInputState.RotateFirstToEnd();
				_message.Text =
					"Rotated first chord tone to the end.";
				break;

			case PatternChordCommandKind.RotateLastToBeginning:
				if (!RequireActiveChord())
					return;
				_chordInputState.RotateLastToBeginning();
				_message.Text =
					"Rotated last chord tone to the beginning.";
				break;

			case PatternChordCommandKind.AddTone:
				if (!RequireActiveChord())
					return;
				_chordInputState.AddTone();
				_message.Text =
					"Added one repeated chord tone.";
				break;

			case PatternChordCommandKind.RemoveTone:
				if (!RequireActiveChord())
					return;
				_chordInputState.RemoveTone();
				_message.Text =
					"Removed one chord tone.";
				break;

			case PatternChordCommandKind.ToggleTone:
				if (!RequireActiveChord())
					return;
				if (!_chordInputState.ToggleTone(
					command.ToneIndex))
				{
					_message.Text =
						$"Chord tone {command.ToneIndex + 1} does not currently exist.";
				}
				else
				{
					_message.Text =
						$"Toggled chord tone {command.ToneIndex + 1}.";
				}
				break;

			case PatternChordCommandKind.EnableAll:
				if (!RequireActiveChord())
					return;
				_chordInputState.EnableAll();
				_message.Text =
					"Enabled all current chord tones.";
				break;

			default:
				throw new ArgumentOutOfRangeException(
					nameof(command));
		}
	}

	private bool RequireActiveChord()
	{
		if (_chordInputState.IsActive)
			return true;

		_message.Text =
			$"Choose a chord type first with {ApplicationShortcutKeys.PrimaryLabel}+Alt+Z/X/C/V/B/N/M.";
		return false;
	}

	private void UpdateChordStatus()
	{
		_chordStatus.Children.Clear();
		_chordStatus.Children.Add(
			new TextBlock
			{
				Text = "Chord:",
				FontWeight = FontWeight.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
			});

		if (!_chordInputState.IsActive)
		{
			_chordStatus.Children.Add(
				new TextBlock
				{
					Text = "—",
					VerticalAlignment = VerticalAlignment.Center,
				});
			return;
		}

		_chordStatus.Children.Add(
			new TextBlock
			{
				Text =
					FormatChordType(
						_chordInputState.Type!.Value),
				FontWeight = FontWeight.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
			});

		IReadOnlyList<PatternChordStatusTone> tones =
			_chordInputState.GetStatusTones();
		if (tones.Count == 0)
		{
			_chordStatus.Children.Add(
				new TextBlock
				{
					Text = "— press a tracker note for root —",
					Opacity = 0.65,
					VerticalAlignment = VerticalAlignment.Center,
				});
			return;
		}

		foreach (PatternChordStatusTone tone in tones)
		{
			_chordStatus.Children.Add(
				new TextBlock
				{
					Text = tone.NoteText,
					// Do not set Foreground locally: the TextBlock must inherit
					// the current theme/dialog foreground in both light and dark
					// modes. Disabled tones are distinguished by opacity only.
					Opacity =
						tone.Enabled
							? 1.0
							: 0.55,
					VerticalAlignment = VerticalAlignment.Center,
				});
		}
	}

	private static string FormatChordType(
		PatternChordType type)
		=> type switch
		{
			PatternChordType.Major =>
				"Major",
			PatternChordType.Minor =>
				"Minor",
			PatternChordType.DominantSeventh =>
				"Dominant 7",
			PatternChordType.MajorSeventh =>
				"Major 7",
			PatternChordType.MinorSeventh =>
				"Minor 7",
			PatternChordType.HalfDiminishedSeventh =>
				"Half-diminished 7",
			PatternChordType.DiminishedSeventh =>
				"Diminished 7",
			_ =>
				throw new ArgumentOutOfRangeException(
					nameof(type)),
		};

	private void ToggleInputMask(PatternCellField field)
	{
		InterruptPatternHistory();
		_noteInputState.EditMask = PatternEditMaskEditor.Toggle(_noteInputState.EditMask, field);
		UpdateEditStateDisplay();
		_message.Text = $"Edit mask: {PatternEditMaskEditor.Describe(_noteInputState.EditMask)}.";
	}

	private void UpdateEditStateDisplay()
	{
		_editMaskDisplay.SetMask(_noteInputState.EditMask);
		_editVolumeDisplay.Text =
			_noteInputState.CurrentVolume is double volume
				? Math.Round(
					volume * 64.0,
					MidpointRounding.AwayFromZero)
					.ToString(
						"00",
						CultureInfo.InvariantCulture)
				: "..";
	}

	private void MoveCurrentSource(
		int delta)
	{
		PatternSourceOption? current =
			_noteSource.SelectedItem as PatternSourceOption;
		PatternSourceOption? selected =
			PatternSourceNavigation.Move(
				_noteSources,
				current,
				delta);

		if (selected is null)
		{
			_message.Text =
				"No sound sources are available.";
			return;
		}

		_noteSource.SelectedItem = selected;
		_message.Text =
			$"Current Source set to {selected.DisplayName}.";
	}

	private bool HandleAltEffectKey(
		int row,
		int channel,
		PatternCell? cell,
		KeyEventArgs e)
	{
		bool shift =
			(e.KeyModifiers & KeyModifiers.Shift) != 0;

		switch (e.Key)
		{
			case Key.Left:
				if (_cursor.IsExpanded)
				{
					bool changed =
						EditCurrentPattern(
							_context,
							_cursor,
							mapped =>
								PatternEffectStackEditor.MoveSelected(
									_workspace,
									mapped.Pattern,
									_cursor,
									delta: -1));
					FinishStackMutation(
						row,
						channel,
						changed,
						"Moved effect left");
				}
				return true;

			case Key.Right:
				if (_cursor.IsExpanded)
				{
					bool changed =
						EditCurrentPattern(
							_context,
							_cursor,
							mapped =>
								PatternEffectStackEditor.MoveSelected(
									_workspace,
									mapped.Pattern,
									_cursor,
									delta: 1));
					FinishStackMutation(
						row,
						channel,
						changed,
						"Moved effect right");
				}
				return true;

			case Key.Delete:
				if (_cursor.Field is not (
					PatternCellField.EffectCommand
						or PatternCellField.EffectParameter))
				{
					return false;
				}
				bool deleted =
					EditCurrentPattern(
						_context,
						_cursor,
						mapped =>
							PatternEffectStackEditor.Delete(
								_workspace,
								mapped.Pattern,
								_cursor));
				FinishStackMutation(
					row,
					channel,
					deleted,
					"Deleted effect");
				return true;

			case Key.Insert:
				if (_cursor.Field is not (
					PatternCellField.EffectCommand
						or PatternCellField.EffectParameter))
				{
					return false;
				}
				bool inserted =
					EditCurrentPattern(
						_context,
						_cursor,
						mapped =>
							shift
								? PatternEffectStackEditor.InsertAfter(
									_workspace,
									mapped.Pattern,
									_cursor)
								: PatternEffectStackEditor.InsertBefore(
									_workspace,
									mapped.Pattern,
									_cursor));
				FinishStackMutation(
					row,
					channel,
					inserted,
					shift
						? "Inserted effect after"
						: "Inserted effect before");
				return true;

			case Key.Home:
				if (_cursor.IsExpanded && cell is not null)
				{
					_cursor.MoveToFirstEffect(cell);
					_expandedCell = (row, channel);
				}
				return true;

			case Key.End:
				if (_cursor.IsExpanded && cell is not null)
				{
					_cursor.MoveToLastEffect(cell);
					_expandedCell = (row, channel);
				}
				return true;

			default:
				return false;
		}
	}

	private async Task HandlePatternRegionClipboardAsync(
		int row,
		int channel,
		bool effectField,
		PatternRegionClipboardCommand command)
	{
		switch (command)
		{
			case PatternRegionClipboardCommand.Copy:
				if (_selection.Region is PatternSelectionRegion copyRegion)
				{
					await CopyPatternRegionAsync(
						copyRegion,
						cut: false);
				}
				else if (effectField)
				{
					await CopyEffectStackAsync(
						row,
						channel);
				}
				else
				{
					_message.Text =
						"No pattern region is marked.";
					FocusCursorCell();
				}
				break;

			case PatternRegionClipboardCommand.Cut:
				if (_selection.Region is PatternSelectionRegion cutRegion)
				{
					await CopyPatternRegionAsync(
						cutRegion,
						cut: true);
				}
				else
				{
					_message.Text =
						"No pattern region is marked.";
					FocusCursorCell();
				}
				break;

			case PatternRegionClipboardCommand.PasteMerge:
				await PastePatternRegionAsync(
					row,
					channel,
					PatternRegionPasteMode.Merge,
					fallbackToEffectStack: effectField);
				break;

			case PatternRegionClipboardCommand.PasteOverwrite:
				await PastePatternRegionAsync(
					row,
					channel,
					PatternRegionPasteMode.Overwrite,
					fallbackToEffectStack: false);
				break;

			case PatternRegionClipboardCommand.Clear:
				ClearPatternRegion();
				break;

			default:
				throw new ArgumentOutOfRangeException(
					nameof(command));
		}
	}

	private async Task CopyPatternRegionAsync(
		PatternSelectionRegion region,
		bool cut)
	{
		try
		{
			if (_owner.Clipboard is null)
			{
				_message.Text =
					"The system clipboard is not available.";
				return;
			}

			PatternRegionClipboardData data =
				PatternRegionClipboardEditor.Capture(
					_context,
					region);
			string text =
				PatternRegionClipboardCodec.Serialize(data);
			await _owner.Clipboard.SetTextAsync(text);

			bool changed = false;
			if (cut)
			{
				changed =
					EditPattern(() => PatternRegionClipboardEditor.Clear(
						_workspace,
						_context,
						region));
				if (changed)
				{
					_changed(
						"Cut marked pattern region");
					RefreshGrid();
				}
			}

			_message.Text =
				cut
					? changed
						? $"Cut {data.RowCount}×{data.ChannelCount} pattern region."
						: $"Copied {data.RowCount}×{data.ChannelCount} empty pattern region; nothing needed clearing."
					: $"Copied {data.RowCount}×{data.ChannelCount} pattern region.";
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Could not {(cut ? "cut" : "copy")} pattern region: {ex.Message}";
		}
		finally
		{
			FocusCursorCell();
		}
	}

	private async Task PastePatternRegionAsync(
		int row,
		int channel,
		PatternRegionPasteMode mode,
		bool fallbackToEffectStack)
	{
		try
		{
			string? text =
				_owner.Clipboard is null
					? null
					: await _owner.Clipboard.TryGetTextAsync();
			if (text is null)
			{
				_message.Text =
					"The clipboard does not contain text.";
				return;
			}

			if (!PatternRegionClipboardCodec.TryDeserialize(
				text,
				out PatternRegionClipboardData? data))
			{
				if (fallbackToEffectStack)
				{
					await PasteEffectStackAsync(
						row,
						channel);
					return;
				}

				_message.Text =
					"The clipboard does not contain a Heresy pattern region.";
				return;
			}

			bool changed =
				EditPattern(() => PatternRegionClipboardEditor.Paste(
					_workspace,
					_context,
					_cursor,
					data!,
					mode));
			if (changed)
			{
				_changed(
					mode == PatternRegionPasteMode.Merge
						? "Merged pattern region"
						: "Overwrote pattern region");
				RefreshGrid();
			}
			else
			{
				RefreshCursorVisuals();
			}

			_message.Text =
				changed
					? mode == PatternRegionPasteMode.Merge
						? "Merged clipboard region at the tracker cursor."
						: "Overwrote from clipboard region at the tracker cursor."
					: "Clipboard region produced no changes at this position.";
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Could not paste pattern region: {ex.Message}";
		}
		finally
		{
			FocusCursorCell();
		}
	}

	private void ClearPatternRegion()
	{
		if (_selection.Region is not PatternSelectionRegion region)
		{
			_message.Text =
				"No pattern region is marked.";
			FocusCursorCell();
			return;
		}

		try
		{
			bool changed =
				EditPattern(() => PatternRegionClipboardEditor.Clear(
					_workspace,
					_context,
					region));
			if (changed)
			{
				_changed(
					"Cleared marked pattern region");
				RefreshGrid();
				_message.Text =
					"Cleared marked pattern region.";
			}
			else
			{
				_message.Text =
					"The marked pattern region is already empty.";
				RefreshCursorVisuals();
				FocusCursorCell();
			}
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Could not clear pattern region: {ex.Message}";
			FocusCursorCell();
		}
	}

	private async Task CopyEffectStackAsync(
		int row,
		int channel)
	{
		try
		{
			PatternEditorRow editorRow = _context.GetRow(row);
			PatternCell? cell =
				editorRow.Pattern.Grid[editorRow.PatternRow, channel];
			IEnumerable<PatternEffect> effects =
				cell is null
					? Array.Empty<PatternEffect>()
					: cell.Effects;
			string text =
				PatternEffectClipboardCodec.Serialize(effects);

			if (_owner.Clipboard != null)
				await _owner.Clipboard.SetTextAsync(text);
			_message.Text =
				$"Copied {cell?.Effects.Count ?? 0} effect(s) from {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}.";
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Could not copy effect stack: {ex.Message}";
		}
		finally
		{
			FocusCursorCell();
		}
	}

	private async Task PasteEffectStackAsync(
		int row,
		int channel)
	{
		var targetCurrent = CaptureEffectActionTarget(row, channel);
		if (!targetCurrent()) return;
		try
		{
			string? text =
				_owner.Clipboard == null
				? null
				: await _owner.Clipboard.TryGetTextAsync();

			if (!targetCurrent()) return;
			if (text is null)
			{
				_message.Text =
					"The clipboard does not contain text.";
				return;
			}

			PatternEffect[] effects =
				PatternEffectClipboardCodec.Deserialize(text);
			_cursor.SetPosition(
				row,
				channel,
				PatternCellField.EffectCommand);
			PatternEditorRow editorRow = _context.GetRow(row);
			bool changed =
				EditCurrentPattern(
					_context,
					_cursor,
					mapped =>
						PatternEffectStackEditor.ReplaceAll(
							_workspace,
							mapped.Pattern,
							_cursor,
							effects));

			_expandedCell =
				_cursor.IsExpanded
					? (row, channel)
					: null;

			if (changed)
			{
				RefreshUnderlyingCell(
					editorRow.Pattern,
					editorRow.PatternRow,
					channel);
				_changed(
					$"Pasted effect stack into {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
			}

			_message.Text =
				changed
					? $"Pasted {effects.Length} effect(s)."
					: "The destination already has that effect stack.";
			RefreshCursorVisuals();
		}
		catch (Exception ex)
		{
			_message.Text =
				$"Could not paste effect stack: {ex.Message}";
		}
		finally
		{
			FocusCursorCell();
		}
	}

	private async Task InsertNativeEffectAtAsync(
		int row,
		int channel,
		int? effectIndex,
		bool after)
	{
		var targetCurrent = CaptureEffectActionTarget(row, channel);
		if (!targetCurrent()) return;
		if (effectIndex.HasValue)
		{
			if (!SelectEffectForStackCommand(
				row,
				channel,
				effectIndex.Value))
			{
				return;
			}
		}
		else
		{
			_cursor.SetPosition(
				row,
				channel,
				PatternCellField.EffectCommand);
		}

		NativePatternEffectEditorDialog dialog = new(_workspace.Document);
		NativePatternEffectEditResult? result =
			await dialog.ShowAuditionDialog<NativePatternEffectEditResult?>(
				_owner);
		if (result is null || !targetCurrent()
			|| _cursor.Row != row || _cursor.Channel != channel
			|| effectIndex.HasValue && (!_cursor.IsExpanded || _cursor.ExpandedEffectIndex != effectIndex.Value))
		{
			FocusCursorCell();
			return;
		}

		PatternEditorRow editorRow = _context.GetRow(row);
		bool changed =
			EditCurrentPattern(
				_context,
				_cursor,
				mapped =>
					after && effectIndex.HasValue
						? PatternEffectStackEditor.InsertAfter(
							_workspace,
							mapped.Pattern,
							_cursor,
							result.Effect)
						: PatternEffectStackEditor.InsertBefore(
							_workspace,
							mapped.Pattern,
							_cursor,
							result.Effect));

		if (changed)
		{
			RefreshUnderlyingCell(
				editorRow.Pattern,
				editorRow.PatternRow,
				channel);
			_changed(
				$"Inserted native effect in {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
		}

		RefreshCursorVisuals();
		FocusCursorCell();
	}

	private async Task EditNativeEffectAtAsync(
		int row,
		int channel,
		int effectIndex)
	{
		var targetCurrent = CaptureEffectActionTarget(row, channel);
		if (!targetCurrent()) return;
		PatternEditorRow editorRow = _context.GetRow(row);
		PatternCell? cell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		if (cell is null
			|| (uint)effectIndex >= (uint)cell.Effects.Count)
		{
			return;
		}

		PatternEffect effect = cell.Effects[effectIndex];
		if (!NativePatternEffectEditor.CanEdit(effect))
			return;

		_cursor.SetPosition(
			row,
			channel,
			PatternCellField.EffectCommand);
		_cursor.SetExpandedSelection(
			cell,
			effectIndex,
			ExpandedEffectField.Native);
		ExpandVisualEffects(row, channel);
		RefreshCursorVisuals();

		NativePatternEffectEditorDialog dialog =
			new(effect, _workspace.Document);
		NativePatternEffectEditResult? result =
			await dialog.ShowAuditionDialog<NativePatternEffectEditResult?>(
				_owner);
		if (result is null || !targetCurrent()
			|| _cursor.Row != row || _cursor.Channel != channel
			|| !_cursor.IsExpanded || _cursor.ExpandedEffectIndex != effectIndex)
		{
			FocusCursorCell();
			return;
		}

		bool changed =
			EditCurrentPattern(
				_context,
				_cursor,
				mapped =>
					PatternEffectStackEditor.ReplaceSelected(
						_workspace,
						mapped.Pattern,
						_cursor,
						result.Effect));
		if (changed)
		{
			RefreshUnderlyingCell(
				editorRow.Pattern,
				editorRow.PatternRow,
				channel);
			_changed(
				$"Edited native effect in {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
		}

		RefreshCursorVisuals();
		FocusCursorCell();
	}

	private void DeleteEffectAt(
		int row,
		int channel,
		int effectIndex)
	{
		if (!SelectEffectForStackCommand(
			row,
			channel,
			effectIndex))
		{
			return;
		}

		bool changed =
			EditCurrentPattern(
				_context,
				_cursor,
				mapped =>
					PatternEffectStackEditor.Delete(
						_workspace,
						mapped.Pattern,
						_cursor));
		FinishStackMutation(
			row,
			channel,
			changed,
			"Deleted effect");
	}

	private void InsertEffectAt(
		int row,
		int channel,
		int effectIndex,
		bool after)
	{
		if (!SelectEffectForStackCommand(
			row,
			channel,
			effectIndex))
		{
			return;
		}

		bool changed =
			EditCurrentPattern(
				_context,
				_cursor,
				mapped =>
					after
						? PatternEffectStackEditor.InsertAfter(
							_workspace,
							mapped.Pattern,
							_cursor)
						: PatternEffectStackEditor.InsertBefore(
							_workspace,
							mapped.Pattern,
							_cursor));
		FinishStackMutation(
			row,
			channel,
			changed,
			after
				? "Inserted effect after"
				: "Inserted effect before");
	}

	/// <summary>
	/// An explicit menu choice adds a real IT command with 00 parameter
	/// immediately. In a stack it is inserted before/after the clicked
	/// item; the same cursor-selection/sequence-mapping route handles
	/// native and tracker stack edits.
	/// </summary>
	internal void InsertTrackerEffectAt(
		int row, int channel, int? effectIndex, bool after, char command)
	{
		if (!PatternEffectCodec.TryCreateTracker(
			command, 0, out PatternEffect? effect) || effect is null)
			throw new ArgumentOutOfRangeException(nameof(command));

		if (effectIndex.HasValue)
		{
			if (!SelectEffectForStackCommand(
				row, channel, effectIndex.Value))
				return;
		}
		else
		{
			_cursor.SetPosition(
				row, channel, PatternCellField.EffectCommand);
		}

		bool changed =
			EditCurrentPattern(
				_context, _cursor,
				mapped => effectIndex.HasValue && after
					? PatternEffectStackEditor.InsertAfter(
						_workspace, mapped.Pattern, _cursor, effect)
					: PatternEffectStackEditor.InsertBefore(
						_workspace, mapped.Pattern, _cursor, effect));
		FinishStackMutation(
			row, channel, changed, $"Inserted tracker effect {command}");
	}

	internal void ReorderEffectByDrag(
		int row,
		int channel,
		int sourceIndex,
		int targetIndex)
	{
		if (!SelectEffectForStackCommand(
			row,
			channel,
			sourceIndex))
		{
			return;
		}

		bool changed =
			EditCurrentPattern(
				_context,
				_cursor,
				mapped =>
					PatternEffectStackEditor.MoveSelectedTo(
						_workspace,
						mapped.Pattern,
						_cursor,
						targetIndex));
		FinishStackMutation(
			row,
			channel,
			changed,
			"Reordered effect");
	}

	private bool SelectEffectForStackCommand(
		int row,
		int channel,
		int effectIndex)
	{
		PatternEditorRow editorRow = _context.GetRow(row);
		PatternCell? cell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		if (cell is null
			|| (uint)effectIndex >= (uint)cell.Effects.Count)
		{
			return false;
		}

		PatternEffect effect = cell.Effects[effectIndex];
		ExpandedEffectField field =
			PatternEffectCodec.IsTrackerStyle(effect)
				? ExpandedEffectField.Command
				: ExpandedEffectField.Native;
		_cursor.SetPosition(
			row,
			channel,
			PatternCellField.EffectCommand);
		_cursor.SetExpandedSelection(
			cell,
			effectIndex,
			field);
		ExpandVisualEffects(row, channel);
		FocusCursorCell();
		RefreshCursorVisuals();
		return true;
	}

	private void FinishStackMutation(
		int row,
		int channel,
		bool changed,
		string message)
	{
		if (!changed)
			return;

		PatternEditorRow editorRow = _context.GetRow(row);
		if (_cursor.IsExpanded)
			_expandedCell = (row, channel);
		else if (_expandedCell == (row, channel))
			CollapseVisualEffects(collapseCursor: false);

		RefreshUnderlyingCell(
			editorRow.Pattern,
			editorRow.PatternRow,
			channel);
		RefreshCursorVisuals();
		FocusCursorCell();
		_changed(
			$"{message} in {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
	}

	internal void SelectExpandedEffect(
		int row,
		int channel,
		int effectIndex,
		ExpandedEffectField field)
	{
		PatternEditorRow editorRow = _context.GetRow(row);
		PatternCell? cell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		if (cell is null)
			return;

		_cursor.SetPosition(
			row,
			channel,
			field == ExpandedEffectField.Parameter
				? PatternCellField.EffectParameter
				: PatternCellField.EffectCommand);
		_cursor.SetExpandedSelection(
			cell,
			effectIndex,
			field);
		ExpandVisualEffects(row, channel);
		FocusCursorCell();
		RefreshCursorVisuals();
	}

	private void ExpandVisualEffects(int row, int channel)
	{
		PatternEditorRow editorRow = _context.GetRow(row);
		PatternCell? cell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		if (cell is null || cell.Effects.Count == 0)
			return;

		var previous = _expandedCell;
		if (previous != (row, channel)) ResetSurfaceExpansion();
		_expandedCell = (row, channel);
		if (previous is (int oldRow, int oldChannel) && previous != _expandedCell)
			RefreshCellEffectState(oldRow, oldChannel);
		if (_cursor.Row == row
			&& _cursor.Channel == channel
			&& _cursor.Field is
				PatternCellField.EffectCommand
				or PatternCellField.EffectParameter
			&& !_cursor.IsExpanded)
		{
			_cursor.Expand(cell);
		}
		RefreshCellEffectState(row, channel);
	}

	private void CollapseVisualEffects(bool collapseCursor)
	{
		if (_expandedCell is not (int row, int channel))
			return;

		_expandedCell = null;
		ResetSurfaceExpansion();
		if (collapseCursor
			&& _cursor.IsExpanded
			&& _cursor.Row == row
			&& _cursor.Channel == channel)
		{
			_cursor.Collapse();
		}

		RefreshCellEffectState(row, channel);
	}

	private void OnRootPointerPressed(
		object? sender,
		PointerPressedEventArgs e)
	{
		if (IsDrawingSurfaceInstalled && _drawingSurface is { } surface)
		{
			if (e.Source is not Visual visual || !ReferenceEquals(visual, surface)
				&& !visual.GetVisualAncestors().Any(a => ReferenceEquals(a, surface)))
				InterruptPatternHistory();
			if (_expandedCell is { } address
				&& surface.Geometry.TryGetCellBounds(address.Row, address.Channel, out Rect surfaceBounds)
				&& !PatternGridEffectPainter.Bounds(surfaceBounds, true).Contains(e.GetPosition(surface)))
				CollapseVisualEffects(collapseCursor: true);
			return;
		}
		if (_patternGrid is not Grid grid || e.Source is not Visual source
			|| (!ReferenceEquals(source, grid)
				&& !source.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, grid))))
			InterruptPatternHistory();
		if (_expandedCell is not (int row, int channel)
			|| !_effectStrips.TryGetValue(
				(row, channel),
				out PatternEffectStripControl? strip))
		{
			return;
		}

		Point? origin =
			strip.TranslatePoint(
				new Point(0, 0),
				this);
		if (origin is null)
			return;

		Point point = e.GetPosition(this);
		Rect bounds =
			new(
				origin.Value,
				strip.Bounds.Size);
		if (!bounds.Contains(point))
			CollapseVisualEffects(collapseCursor: true);
	}

	private void OnRootPointerMoved(
		object? sender,
		PointerEventArgs e)
	{
		if (IsDrawingSurfaceInstalled && _drawingSurface is { } surface)
		{
			// Inside the root surface, its own route already handled hover.
			if (!ReferenceEquals(e.Source, surface) && _surfaceDragPointer is null)
				CollapseSurfaceForDistance(e.GetPosition(surface));
			return;
		}
		Point pointer = e.GetPosition(this);
		if (_lastEffectPointerPosition == pointer)
			return;
		_lastEffectPointerPosition = pointer;
		// A captured stack owns the gesture until release/cancellation.
		// Hover-distance collapse must not interrupt a drag in progress.
		if (e.Pointer.Captured is PatternEffectStripControl)
			return;

		// Hover is driven by a moved pointer on the stable editor route,
		// not PointerEntered on tabs that SetVisualState recreates. Hit the
		// actual tab (including its text descendants), not empty strip space.
		if (e.Source is Visual hit)
		{
			for (Visual? visual = hit; visual is not null && visual != this;
				visual = visual.GetVisualParent())
			{
				if (visual is PatternEffectStripControl hovered)
				{
					hovered.TryExpandFromPointer(hit);
					break;
				}
			}
		}

		if (_expandedCell is not (int row, int channel)
			|| _patternGrid is null
			|| !_cellBorders.TryGetValue(
				(row, channel),
				out Border? cell))
		{
			return;
		}

		Point? cellOrigin =
			cell.TranslatePoint(
				new Point(0, 0),
				this);
		Point? gridOrigin =
			_patternGrid.TranslatePoint(
				new Point(0, 0),
				this);
		if (cellOrigin is null || gridOrigin is null)
			return;

		EffectStripRect rowBounds =
			new(
				gridOrigin.Value.X,
				cellOrigin.Value.Y,
				_patternGrid.Bounds.Width,
				RowHeight);
		if (EffectStripLayout.ShouldCollapseForPointer(
			rowBounds,
			new EffectStripPoint(pointer.X, pointer.Y),
			RowHeight,
			distanceInRowHeights: 5))
		{
			CollapseVisualEffects(collapseCursor: true);
			RefreshCursorVisuals();
		}
	}

	private async Task EditCellAsync(int row, int channel)
	{
		PatternEditorRow editorRow = _context.GetRow(row);
		PatternCell? cell =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel];
		PatternNoteEditorDialog dialog =
			new(
				_workspace.Document,
				editorRow.PatternRow,
				channel,
				cell?.Note);
		PatternNoteEditResult? result =
			await dialog.ShowAuditionDialog<PatternNoteEditResult?>(_owner);
		if (result is null)
			return;

		EditPatternAction(() => PatternDocumentEditor.SetNote(
			_workspace,
			editorRow.Pattern,
			editorRow.PatternRow,
			channel,
			result.Note), location: HistoryLocationAt(row, channel, PatternCellField.Note));
		RefreshUnderlyingCell(
			editorRow.Pattern,
			editorRow.PatternRow,
			channel);
		RefreshCursorVisuals();
		_changed(
			$"Edited {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
	}

	private void SetSource(
		int row,
		int channel,
		Heresy.Core.Objects.ObjectId sourceId)
	{
		PatternEditorRow editorRow = _context.GetRow(row);
		Heresy.Core.Objects.ObjectId previous =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel]?.SourceId
				?? Heresy.Core.Objects.ObjectId.None;
		if (previous == sourceId)
		{
			FocusCursorCell();
			return;
		}

		EditPatternAction(() => PatternDocumentEditor.SetSource(
			_workspace,
			editorRow.Pattern,
			editorRow.PatternRow,
			channel,
			sourceId), location: HistoryLocationAt(row, channel, PatternCellField.Source));
		RefreshUnderlyingCell(
			editorRow.Pattern,
			editorRow.PatternRow,
			channel);
		RefreshCursorVisuals();
		_changed(
			$"Edited source in {editorRow.Pattern.Name} row {editorRow.PatternRow}, channel {channel + 1}");
		FocusCursorCell();
	}

	/// <summary>Clear is a completed tracker entry even for an empty field.
	/// Follow the same flattened display-row path as keyboard note entry,
	/// including Sequence boundaries and a zero-row Skip.</summary>
	private void AdvanceAfterTrackerClear()
	{
		if (_recordingHandle.HasValue) return;
		// Extra Down presses after the last display row are inert.
		int available = Math.Max(0, _context.Rows.Count - 1 - _cursor.Row);
		int steps = Math.Min(_noteInputState.SkipRows, available);
		for (int step = 0; step < steps; step++)
			PatternEditorContextCursor.MoveDown(_context, _cursor);
	}

	private void ClearSource(int row, int channel)
	{
		SetSource(
			row,
			channel,
			Heresy.Core.Objects.ObjectId.None);
	}

	/// <summary>Use the source's own translucent ARGB tint for the full
	/// dropdown row, then inset the object's *type* background behind its
	/// actual name. The same template paints the toolbar ComboBox's closed
	/// selected value; neither dimension adds vertical row padding.</summary>
	private IDataTemplate PatternSourceItemTemplate()
		=> new FuncDataTemplate<PatternSourceOption>((choice, _) =>
			choice is null ? null : BuildSourceOptionVisual(choice));

	private Control BuildSourceOptionVisual(PatternSourceOption choice)
	{
		Color? typeColour = null;
		IBrush rowTint = Brushes.Transparent;
		string displayName = choice.Name;
		if (_workspace.Document.TryGet(
			choice.Id, out SongObject? songObject) && songObject is not null)
		{
			displayName = songObject.Name;
			typeColour = SongObjectTypePalette.ForObject(songObject);
			if (songObject.SourceColourArgb is uint tint)
				rowTint = TintBrush(tint);
		}
		Control name = SongObjectTypeNameLabel.Create(
			displayName, typeColour, compact: true);
		ToolTip.SetTip(name, $"{displayName} <{choice.Id.Value}>");
		return new Border
		{
			Background = rowTint,
			Padding = new Thickness(2, 0),
			HorizontalAlignment = HorizontalAlignment.Stretch,
			Child = name,
		};
	}

	/// <summary>Separate factory allows the popup and its row-size/colour
	/// contract to be tested without opening a transient OS popup.</summary>
	private ListBox BuildSourcePopupList(PatternSourceOption[] options)
		=> new()
		{
			ItemsSource = options,
			ItemTemplate = PatternSourceItemTemplate(),
			Width = 300,
			MaxHeight = 320,
		};

	/// <summary>Refresh only the Source label, leaving the row's existing
	/// independent source-tint grid, cursor borders and height unchanged.
	/// Only a resolvable explicit Source receives an object-type inset.</summary>
	private void UpdateSourceNameBadge(
		Border badge, TextBlock label,
		ObjectId sourceId, string fallback)
	{
		if (!sourceId.IsNone
			&& _workspace.Document.TryGet(
				sourceId, out SongObject? songObject)
			&& songObject is not null
			&& SongObjectTypePalette.ForObject(songObject) is Color typeColour)
		{
			label.Text = songObject.Name;
			label.Foreground = Brushes.Black;
			badge.Background = new SolidColorBrush(typeColour);
			return;
		}
		label.Text = fallback;
		label.Foreground = null;
		badge.Background = Brushes.Transparent;
	}

	internal void OpenSourcePopup(
		int row,
		int channel,
		Border placementTarget, Func<bool>? valid = null, Action? closed = null)
	{
		PatternEditorRow editorRow = _context.GetRow(row);
		PatternSourceOption[] options =
			PatternSourceCatalog.GetSources(_workspace.Document);
		ListBox list = BuildSourcePopupList(options);

		Heresy.Core.Objects.ObjectId current =
			editorRow.Pattern.Grid[editorRow.PatternRow, channel]?.EffectiveSourceColumnId
				?? Heresy.Core.Objects.ObjectId.None;
		foreach (PatternSourceOption option in options)
		{
			if (option.Id == current)
			{
				list.SelectedItem = option;
				break;
			}
		}

		// A standalone Popup has an explicit placement target but no
		// logical/visual owner. On desktop platforms this can leave its
		// content unstyled or clipped to a sliver below the cell. Flyout
		// supplies the popup host, theme inheritance and light-dismiss
		// lifecycle while retaining the same Source anchor and list.
		Flyout flyout = new()
		{
			Placement = PlacementMode.Bottom,
			ShowMode = FlyoutShowMode.Standard,
			Content = new Border
			{
				Padding = new Thickness(4),
				Child = list,
			},
		};
		list.SelectionChanged += (_, _) =>
		{
			if (list.SelectedItem is not PatternSourceOption selected)
				return;

			if (valid?.Invoke() != false)
				SetSource(row, channel, selected.Id);
			flyout.Hide();
		};
		flyout.Closed += (_, _) =>
		{
			closed?.Invoke();
			if (!ReferenceEquals(_sourceFlyout, flyout))
				return;
			_sourceFlyout = null;
			if (!_retiringSurfacePopup) FocusCursorCell();
		};
		_sourceFlyout?.Hide();
		_sourceFlyout = flyout;
		flyout.ShowAt(placementTarget);
		list.Focus();
	}

	internal void RefreshCell(int row, int channel)
	{
		_drawingPainter?.InvalidateCell(row, channel);
		if (_surfaceDragPointer is not null && _surfaceDragAddress == (row, channel)) CancelSurfaceDrag();
		if (IsDrawingSurfaceInstalled && _expandedCell == (row, channel)) ScrollSurfaceEffects(0);
		if (_surfaceTooltipTarget is { } tooltip && (tooltip.Row, tooltip.Channel) == (row, channel))
			SetSurfaceTooltip(null, null);
		InvalidateDrawingPresentation(force: true);
		if (!_noteTexts.TryGetValue(
			(row, channel),
			out TextBlock? note)
			|| !_sourceTexts.TryGetValue(
				(row, channel),
				out TextBlock? source)
			|| !_volumeTexts.TryGetValue(
				(row, channel),
				out TextBlock? volume)
			|| !_effectStrips.TryGetValue(
				(row, channel),
				out PatternEffectStripControl? effects))
		{
			return;
		}

		Ui1Diagnostics.EditorRepaint();
		PatternEditorRow editorRow = _context.GetRow(row);
		Ui1Diagnostics.EditorDescriptor();
		PatternCellViewModel view =
			PatternCellViewModel.Create(
				_workspace.Document,
				editorRow.Pattern,
				editorRow.PatternRow,
				channel);
		if (_octaveTexts.TryGetValue((row, channel), out TextBlock? octave)
			&& _noteSuffixTexts.TryGetValue((row, channel), out TextBlock? suffix)
			&& _noteFields.TryGetValue((row, channel), out Border? noteField)
			&& _octaveFields.TryGetValue((row, channel), out Border? octaveField)
			&& _volumeFields.TryGetValue((row, channel), out Border? volumeField))
		{
			_flattenedIndications.TryGetValue((row, channel), out var indication);
			_seekIndications.TryGetValue((row, channel), out var seek);
			ApplyEditorIndications(note, octave, suffix, noteField, octaveField, volumeField,
				effects, view.NoteText, indication, seek, view.PitchDetail);
		}
		if (_sourceNameBadges.TryGetValue(
			(row, channel), out Border? badge))
			UpdateSourceNameBadge(badge, source,
				editorRow.Pattern.Grid[editorRow.PatternRow, channel]?.EffectiveSourceColumnId
					?? ObjectId.None,
				view.SourceText);
		if (_sourceFields.TryGetValue((row, channel), out Border? sourceField))
			ToolTip.SetTip(sourceField, view.SourceText);
		volume.Text = view.VolumeText;
		// Even equal stickers can denote replacement effect instances. Always
		// reconcile content/identity; the strip decides whether geometry changes.
		effects.SetEffects(view.Effects);
		PaintCellVisual(row, channel);
	}

	private void ApplyEditorIndications(
		TextBlock note, TextBlock octave, TextBlock suffix,
		Border noteField, Border octaveField, Border volumeField,
		PatternEffectStripControl effects, string noteText,
		FlattenedSourceEditorIndication? indication,
		ReplayRequiredSeekIndication? seek, string? pitchDetail)
	{
		Ui1Diagnostics.EditorIndication();
		var labels = PatternGridIndicationLabels.Create(indication, seek, pitchDetail,
			_configuration.ShowReplayRequiredSeekHints);
		ToolTip.SetTip(noteField, labels.PitchTooltip);
		ToolTip.SetTip(octaveField, labels.PitchTooltip);
		ToolTip.SetTip(volumeField, labels.WarningTooltip);
		ToolTip.SetTip(effects, labels.WarningTooltip);
		SetNoteParts(note, octave, suffix, noteText, labels.Prefix);
	}

	/// <summary>Keep the combined Note/Octave width fixed and place indicators,
	/// Mixdown and musical suffixes directly after the pitch or CUT/OFF.
	/// The Auto-sized indicator yields all unused space to Source. Long
	/// combinations can ellipsize, with complete text in the tooltip.</summary>
	internal static void SetNoteParts(
		TextBlock note, TextBlock octave, TextBlock suffix,
		string noteText, string prefix)
	{
		PatternNoteLabelParts parts = PatternNoteLabelParts.Split(noteText, prefix);
		ToolTip.SetTip(suffix, parts.Tooltip);
		note.Text = parts.Note;
		octave.Text = parts.Octave;
		suffix.Text = parts.Indicator;
		bool pitched = parts.Pitched;
		// Align the glyph advances at their shared boundary with no
		// artificial inter-field margin. The separate cursor overlays
		// never change the measured glyph positions as focus moves.
		note.HorizontalAlignment = pitched ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
		note.Margin = pitched ? new Thickness(0) : new Thickness(3, 0);
		octave.HorizontalAlignment = pitched ? HorizontalAlignment.Left : HorizontalAlignment.Center;
		if (note.Parent is Grid pitchGrid)
		{
			double nameWidth = pitched ? PitchedNoteNameWidth : NoteNameWidth;
			double octaveWidth = pitched ? PitchedNoteOctaveWidth : NoteOctaveWidth;
			// Ordinary warning refreshes do not invalidate the whole cell
			// if the geometry has not changed.
			if (pitchGrid.ColumnDefinitions[0].Width.Value != nameWidth)
			{
				pitchGrid.ColumnDefinitions[0].Width = new GridLength(nameWidth);
				pitchGrid.ColumnDefinitions[1].Width = new GridLength(octaveWidth);
				pitchGrid.InvalidateMeasure();
			}
			// Lifecycle labels have no separate octave value: both logical
			// focus stops use the full combined 66-DIP pitch region. Update
			// span even when a blank and lifecycle row share the same stops.
			Border noteCursor = pitchGrid.Children.OfType<Border>()
				.First(field => Grid.GetColumn(field) == 0);
			int span = pitched || note.Text is "OFF" or "CUT" ? 2 : 1;
			if (Grid.GetColumnSpan(noteCursor) != span)
			{
				Grid.SetColumnSpan(noteCursor, span);
				pitchGrid.InvalidateMeasure();
			}
		}
		// Collapsing the wrapper is essential: its 3-DIP padding must
		// disappear when there is no text to show.
		bool hasSuffix = !string.IsNullOrEmpty(suffix.Text);
		suffix.IsVisible = hasSuffix;
		if (suffix.Parent is Border indicatorArea
			&& indicatorArea.IsVisible != hasSuffix)
		{
			indicatorArea.IsVisible = hasSuffix;
			// A headless/unattached editor can retain its previous Grid
			// measure when a child collapses. Explicitly invalidate the
			// owning Auto column to make Source reclaim the width immediately.
			if (indicatorArea.Parent is Grid grid)
				grid.InvalidateMeasure();
		}
	}

	/// <summary>Reapply the session preference without rebuilding cells.</summary>
	public void RefreshSeekHints()
	{
		_drawingPainter?.InvalidateLabels();
		RefreshFlattenedIndications();
	}

	private void RefreshFlattenedIndications(HashSet<(int Row, int Channel)>? changedCells = null)
	{
		using var diagnosticIndications = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.IndicationsRefresh);
		var previousIndications = _flattenedIndications;
		var previousSeek = _seekIndications;
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Warnings))
			_flattenedIndications = FlattenedSourceEffectWarnings.Analyze(
			_workspace.Document, _context);
		using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Seek))
			_seekIndications = ReplayRequiredSeekWarnings.Analyze(
			_workspace.Document, _context);
		_drawingPainter?.InvalidateLabelsWhere(address =>
		{
			if (changedCells?.Contains(address) == true) return true;
			previousIndications.TryGetValue(address, out var oldIndication);
			_flattenedIndications.TryGetValue(address, out var newIndication);
			previousSeek.TryGetValue(address, out var oldSeek);
			_seekIndications.TryGetValue(address, out var newSeek);
			bool changed = !Equals(oldIndication, newIndication) || !Equals(oldSeek, newSeek);
			if (changed && _surfaceTooltipTarget is { } tooltip && (tooltip.Row, tooltip.Channel) == address)
				SetSurfaceTooltip(null, null);
			return changed;
		});
		InvalidateDrawingPresentation(force: true);
		foreach (((int row, int channel), TextBlock note) in _noteTexts)
		{
			if (row < 0) continue;
			if (changedCells is not null && !changedCells.Contains((row, channel)))
			{
				previousIndications.TryGetValue((row, channel), out var oldIndication);
				_flattenedIndications.TryGetValue((row, channel), out var newIndication);
				previousSeek.TryGetValue((row, channel), out var oldSeek);
				_seekIndications.TryGetValue((row, channel), out var newSeek);
				if (Equals(oldIndication, newIndication) && Equals(oldSeek, newSeek))
					continue;
			}
			if (!_noteFields.TryGetValue((row, channel), out Border? noteField)
				|| !_volumeFields.TryGetValue((row, channel), out Border? volumeField)
				|| !_effectStrips.TryGetValue((row, channel),
					out PatternEffectStripControl? effects))
				continue;
			PatternEditorRow editorRow = _context.GetRow(row);
			Ui1Diagnostics.EditorDescriptor();
			PatternCellViewModel view = PatternCellViewModel.Create(
				_workspace.Document, editorRow.Pattern,
				editorRow.PatternRow, channel);
			_flattenedIndications.TryGetValue(
				(row, channel), out FlattenedSourceEditorIndication? indication);
			_seekIndications.TryGetValue(
				(row, channel), out ReplayRequiredSeekIndication? seek);
			if (!_octaveTexts.TryGetValue((row, channel), out TextBlock? octave)
				|| !_noteSuffixTexts.TryGetValue((row, channel), out TextBlock? suffix)
				|| !_octaveFields.TryGetValue((row, channel), out Border? octaveField))
				continue;
			ApplyEditorIndications(note, octave, suffix,
				noteField, octaveField, volumeField,
				effects, view.NoteText, indication, seek, view.PitchDetail);
		}
	}

	internal void RefreshUnderlyingCell(
		DataPatternDefinition pattern,
		int patternRow,
		int channel)
	{
		using var diagnosticEdit = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.UnderlyingEdit);
		foreach (int displayRow in
			_context.FindDisplayRows(pattern, patternRow))
		{
			RefreshCell(displayRow, channel);
		}
		// Source selection, Off/Cut or flow edits can change the meaning
		// of effects in *later* rows, including another occurrence of
		// the same Pattern in a Sequence. Refresh all warning decorations.
		RefreshFlattenedIndications();
		RefreshFlattenedRanges();
	}

	/// <summary>Recalculate known Source memory, then override the tint of
	/// each *later* authored Note start inside an earlier flattened range with
	/// exactly 0x80FF0000. The range fragments/strong outlines remain on top,
	/// while row/selection shades, focus borders and effect tabs stay independent.
	/// Changes only the affected full-cell backgrounds in place.</summary>
	private void RefreshSourceTints(FlattenedSourceRangeProjection projection)
	{
		IReadOnlyDictionary<(int Row, int Channel), uint> updated =
			projection.ApplyConflictTints(
				PatternSourceTintResolver.Analyze(_workspace.Document, _context));
		foreach (((int row, int channel), Grid tintLayer) in _cellTintLayers)
		{
			bool previously = _sourceTints.TryGetValue((row, channel), out uint oldTint);
			bool now = updated.TryGetValue((row, channel), out uint newTint);
			if (previously != now || (now && oldTint != newTint))
			{
				tintLayer.Background = now ? TintBrush(newTint) : Brushes.Transparent;
				Ui1Diagnostics.EditorTintWrite();
			}
		}
		_sourceTints = updated;
	}

	/// <summary>Rebuild only changed flattened-range cell fragments after edits.
	/// A rectangle's projection (including Sequence clipping and reused Source
	/// memory) is derived once; no individual cell searches other Patterns.</summary>
	private void RefreshFlattenedRanges()
	{
		using var diagnosticRanges = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.RangesRefresh);
		FlattenedSourceRangeProjection updated =
			FlattenedSourceRangeProjection.Analyze(_workspace.Document, _context);
		// Conflict detection uses these exact new rectangles. Repaint their
		// red Note-start backgrounds before replacing any changed range pieces.
		RefreshSourceTints(updated);
		foreach (var (address, layer) in _rangeOverlayLayers)
		{
			_flattenedRanges!.Cells.TryGetValue(
				address, out IReadOnlyList<FlattenedSourceRangeCell>? previous);
			updated.Cells.TryGetValue(
				address, out IReadOnlyList<FlattenedSourceRangeCell>? current);
			if (!SameRangePieces(previous, current))
				PopulateRangeOverlays(layer, updated, address);
		}
		_flattenedRanges = updated;
		InvalidateDrawingPresentation(force: true);
	}

	private static bool SameRangePieces(
		IReadOnlyList<FlattenedSourceRangeCell>? left,
		IReadOnlyList<FlattenedSourceRangeCell>? right)
	{
		if (ReferenceEquals(left, right))
			return true;
		int count = left?.Count ?? 0;
		if (count != (right?.Count ?? 0))
			return false;
		for (int index = 0; index < count; index++)
		{
			if (left![index] != right![index])
				return false;
		}
		return true;
	}

	private void PopulateRangeOverlays(
		Grid layer, FlattenedSourceRangeProjection projection,
		(int Row, int Channel) address)
	{
		Ui1Diagnostics.EditorRangeLayer();
		layer.Children.Clear();
		if (!projection.Cells.TryGetValue(address, out var pieces))
			return;
		foreach (FlattenedSourceRangeCell piece in pieces)
		{
			layer.Children.Add(new Border
			{
				// The originating cell already has its 20%-alpha source tint;
				// do not double its fill. It still receives the 40% outline.
				Background = piece.IsOrigin
					? Brushes.Transparent : TintBrush(piece.FillArgb),
				BorderBrush = TintBrush(piece.OutlineArgb),
				BorderThickness = new Thickness(
					piece.LeftEdge ? 2 : 0,
					piece.TopEdge ? 2 : 0,
					piece.RightEdge ? 2 : 0,
					piece.BottomEdge ? 2 : 0),
				IsHitTestVisible = false,
			});
		}
	}

	private IBrush GetSourceTintBrush(int row, int channel)
		=> _sourceTints.TryGetValue((row, channel), out uint tint)
			? TintBrush(tint) : Brushes.Transparent;

	private IBrush TintBrush(uint argb)
	{
		if (_sourceTintBrushes.TryGetValue(argb, out IBrush? cached))
			return cached;
		IBrush brush = new SolidColorBrush(Color.FromArgb(
			(byte)(argb >> 24), (byte)(argb >> 16),
			(byte)(argb >> 8), (byte)argb));
		_sourceTintBrushes.Add(argb, brush);
		return brush;
	}

	private bool GridHasKeyboardFocus => IsDrawingSurfaceInstalled
		? _drawingSurface!.IsKeyboardFocusWithin : _patternGrid?.IsKeyboardFocusWithin == true;

	private void PaintCellVisual(int row, int channel)
	{
		if ((uint)row >= (uint)_context.Rows.Count)
			return;
		if (!_cellBorders.TryGetValue((row, channel), out Border? border))
		{
			if (_unavailableCells.TryGetValue((row, channel), out Border? ghost))
			{
				Ui1Diagnostics.VisitCell();
				PatternEditorRow mapped = _context.GetRow(row);
				SetBackground(ghost, GetDisplayRowBackground(row, mapped.Pattern, mapped.PatternRow)
					?? Brushes.Transparent);
			}
			return;
		}
		Ui1Diagnostics.VisitCell();
		bool focused = GridHasKeyboardFocus;
		IBrush cursorBrush = focused ? Brushes.DeepSkyBlue : Brushes.Gray;
		bool active =
			_context.Rows.Count > 0
				&& row == _cursor.Row
				&& channel == _cursor.Channel;
		bool selected =
			_selection.Region is PatternSelectionRegion selection
				&& selection.Contains(row, channel);
		PatternEditorRow editorRow = _context.GetRow(row);
		SetBackground(border,
			_playbackDisplayRows.Contains(row) ? PlaybackRowBrush
				: selected ? SelectionBrush(focused)
				: GetRowBackground(editorRow.Pattern, editorRow.PatternRow) ?? Brushes.Transparent);
		SetBorderBrush(border, active ? cursorBrush : Brushes.Gray);
		if (border.Child is PitchCellGrid pitchGrid)
			SetBorderBrush(pitchGrid.CellCursor, active ? cursorBrush : Brushes.Transparent);
		bool lifecycle = _noteTexts.TryGetValue((row, channel), out TextBlock? noteText)
			&& noteText.Text is "OFF" or "CUT";
		if (_noteFields.TryGetValue(
			(row, channel),
			out Border? noteField))
		{
			bool noteActive =
				active && (_cursor.Field == PatternCellField.Note
					|| lifecycle && _cursor.Field == PatternCellField.Octave);
			SetBorderBrush(noteField, noteActive ? cursorBrush : Brushes.Transparent);
		}
		if (_octaveFields.TryGetValue(
			(row, channel), out Border? octaveField))
		{
			bool octaveActive =
				active && !lifecycle && _cursor.Field == PatternCellField.Octave;
			SetBorderBrush(octaveField, octaveActive ? cursorBrush : Brushes.Transparent);
		}
		if (_sourceFields.TryGetValue(
			(row, channel),
			out Border? sourceField))
		{
			bool sourceActive =
				active && _cursor.Field == PatternCellField.Source;
			SetBorderBrush(sourceField, sourceActive ? cursorBrush : Brushes.Transparent);
			SetBorderThickness(sourceField, sourceActive ? new Thickness(2) : new Thickness(1));
		}
		if (_volumeFields.TryGetValue(
			(row, channel),
			out Border? volumeField))
		{
			bool volumeActive =
				active && _cursor.Field == PatternCellField.Volume;
			SetBorderBrush(volumeField, volumeActive ? cursorBrush : Brushes.Transparent);
			SetBorderThickness(volumeField, volumeActive ? new Thickness(2) : new Thickness(1));
		}
		RefreshCellEffectState(row, channel);
	}

	/// <summary>Finish a provisional tracker Volume when its logical
	/// field or physical cell loses focus. The low digit comes from the
	/// *exact* provisional two-digit display (previous committed units,
	/// or zero for an empty cell); no unseen second digit is invented.
	/// Unlike normal two-key entry this does not advance the cursor.</summary>
	/// <summary>Host preflight before saving, replacing the song or
	/// closing the application: a still-focused first digit must become a
	/// real document edit before the unsaved-changes guard is evaluated.</summary>
	public void CommitPendingVolumeOnLeavingEditor()
	{
		if (_historyEnded || !ReferenceEquals(_workspace.Document, _historyDocument)) return;
		CommitPendingVolumeOnFocusLoss();
		if (_editingTitlePattern is not null) CloseTitleEdit(commit: true);
		FlushPatternHistory();
	}

	private void CommitPendingVolumeOnFocusLoss()
	{
		if (_volumePreviewAddress is (int row, int channel))
			CommitPendingVolumeOnFocusLoss(row, channel);
	}

	private void CommitPendingVolumeOnFocusLoss(int displayRow, int channel)
	{
		// Normal editor departure commits before ending history. A later
		// LostFocus from the old visual must not commit into another song.
		if (_historyEnded || !ReferenceEquals(_historyDocument, _workspace.Document))
			return;
		if (_volumePreviewAddress != (displayRow, channel)
			|| _volumeInput.PendingTensDigit is not int tensDigit)
			return;

		PatternEditorRow mapped = _context.GetRow(displayRow);
		string committed = PatternCellViewModel.Create(
			_workspace.Document, mapped.Pattern, mapped.PatternRow, channel).VolumeText;
		string visible = PatternVolumePreviewRenderer.PendingText(
			tensDigit, committed);
		// Clear the draft *before* any document callback can rebuild the
		// displayed cell and generate another LostFocus.
		_volumeInput.Reset();

		if (!int.TryParse(visible, NumberStyles.None,
			CultureInfo.InvariantCulture, out int level))
		{
			_message.Text = $"Could not parse volume {visible}. "
				+ "The previous volume was kept.";
			RefreshVolumePreview();
			return;
		}

		// Display the originally typed pair until commitment, then clamp
		// its numeric value to the valid 00–64 tracker range.
		double next = Math.Min(level, 64) / 64.0;
		bool changed = mapped.Pattern.Grid[mapped.PatternRow, channel]?.Volume != next;
		try
		{
			if (changed)
				EditPatternAction(() => PatternDocumentEditor.SetVolume(
					_workspace, mapped.Pattern, mapped.PatternRow, channel, next), location: HistoryLocationAt(displayRow, channel, PatternCellField.Volume));
			_noteInputState.CurrentVolume = next;
			UpdateEditStateDisplay();
			RefreshVolumePreview();
			if (changed)
			{
				RefreshUnderlyingCell(mapped.Pattern, mapped.PatternRow, channel);
				_changed($"Edited volume in {mapped.Pattern.Name} row "
					+ $"{mapped.PatternRow}, channel {channel + 1}");
			}
		}
		catch (Exception error)
		{
			RefreshVolumePreview();
			_message.Text = $"Could not apply partial volume {visible}: {error.Message}";
		}
	}

	/// <summary>Repaint only the pending Volume display. Its first digit
	/// uses the already-painted focus outline; the second digit inherits the
	/// normal theme foreground. Changes to focus, channel, row or entry mode
	/// restore the committed value without creating a song edit.</summary>
	private void RefreshVolumePreview()
	{
		(int Row, int Channel)? address = _volumePreviewAddress;
		bool stillFocused = address is (int row, int channel)
			&& _cursor.Row == row
			&& _cursor.Channel == channel
			&& _cursor.Field == PatternCellField.Volume
			&& _volumeInput.PendingTensDigit is not null;
		if (address is (int priorRow, int priorChannel)
			&& _volumeTexts.TryGetValue((priorRow, priorChannel), out TextBlock? display))
		{
			PatternEditorRow editorRow = _context.GetRow(priorRow);
			string committed = PatternCellViewModel.Create(
				_workspace.Document, editorRow.Pattern,
				editorRow.PatternRow, priorChannel).VolumeText;
			if (stillFocused
				&& _volumeInput.PendingTensDigit is int digit
				&& _volumeFields.TryGetValue((priorRow, priorChannel), out Border? field))
			{
				string digits = PatternVolumePreviewRenderer.PendingText(digit, committed);
				if (display.Inlines is not { Count: 2 } inlines
					|| inlines[0] is not Avalonia.Controls.Documents.Run first
					|| inlines[1] is not Avalonia.Controls.Documents.Run second
					|| first.Text != digits[..1] || second.Text != digits[1..]
					|| !ReferenceEquals(first.Foreground, field.BorderBrush))
					PatternVolumePreviewRenderer.ShowPending(display, digit, committed, field.BorderBrush!);
				InvalidateDrawingPresentation();
				return;
			}
			PatternVolumePreviewRenderer.Restore(display, committed);
		}
		if (!stillFocused)
		{
			_volumeInput.Reset();
			_volumePreviewAddress = null;
		}
		InvalidateDrawingPresentation();
	}

	private void RefreshEffectHint()
	{
		PatternCell? cell = null;
		if (_context.Rows.Count > 0
			&& (uint)_cursor.Row < (uint)_context.Rows.Count)
		{
			PatternEditorRow row = _context.GetRow(_cursor.Row);
			if ((uint)_cursor.Channel < (uint)row.Pattern.ChannelCount)
			{
				cell = row.Pattern.Grid[row.PatternRow, _cursor.Channel];
			}
		}

		string? hint = _context.Rows.Count > 0
			? PatternEffectStatusHints.ForSelection(_cursor, cell)
			: null;
		string text = hint ?? string.Empty;
		if (_effectHint.Text != text) _effectHint.Text = text;
		if (_effectHint.IsVisible != (hint is not null)) _effectHint.IsVisible = hint is not null;
	}

	private void RefreshCellEffectState(int row, int channel)
	{
		InvalidateDrawingPresentation();
		if (!_effectStrips.TryGetValue(
			(row, channel),
			out PatternEffectStripControl? strip))
		{
			return;
		}

		bool keyboardActive =
			_context.Rows.Count > 0
				&& _cursor.Row == row
				&& _cursor.Channel == channel
				&& _cursor.Field is
					PatternCellField.EffectCommand
					or PatternCellField.EffectParameter;
		bool expanded =
			_expandedCell == (row, channel);

		strip.SetVisualState(
			expanded,
			keyboardActive,
			_cursor.Field,
			keyboardActive && _cursor.IsExpanded
				? _cursor.ExpandedEffectIndex
				: -1,
			keyboardActive && _cursor.IsExpanded
				? _cursor.ExpandedField
				: default,
			GridHasKeyboardFocus);
	}

	private void FocusCursorCell()
	{
		using var diagnosticFocus = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Focus);
		if (_context.Rows.Count == 0)
			return;

		if (IsDrawingSurfaceInstalled)
		{
			FocusDrawingCursor();
			return;
		}
		if (_cellBorders.TryGetValue(
			(_cursor.Row, _cursor.Channel),
			out Border? border))
		{
			border.Focus();
		}
	}

	/// <summary>Page navigation has already moved the cursor. Scroll the
	/// least distance needed to expose the focused row, not a separate page
	/// offset. Row geometry is in the actual scroll content coordinates,
	/// including Auto-height Sequence headers between Patterns.</summary>
	private void ScrollCursorIntoView()
	{
		using var diagnosticReveal = Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.CursorReveal);
		if (IsDrawingSurfaceInstalled)
		{
			RevealDrawingCursor(horizontal: false);
			return;
		}
		if (_patternGrid is not Grid grid
			|| !_cellBorders.TryGetValue(
				(_cursor.Row, _cursor.Channel), out Border? border)
			|| _scroll.Viewport.Height <= 0)
			return;

		Point? top = border.TranslatePoint(new Point(0, 0), grid);
		if (top is null)
			return;
		double desired = PatternPageNavigation.OffsetToKeepVisible(
			top.Value.Y, border.Bounds.Height,
			_scroll.Offset.Y, _scroll.Viewport.Height, _scroll.Extent.Height);
		if (Math.Abs(desired - _scroll.Offset.Y) > 0.001)
			_scroll.Offset = new Vector(_scroll.Offset.X, desired);
	}

	internal ObjectId? PlaybackSequenceId => _context.SequenceId;

	internal PatternEditorPlaybackCursor GetPlaybackCursor()
	{
		if (_context.Rows.Count == 0)
		{
			throw new InvalidOperationException(
				"The current pattern view has no playable row.");
		}

		return _context.GetPlaybackCursor(_cursor.Row);
	}

	private DataPatternDefinition GetCurrentPattern()
	{
		if (_context.Rows.Count != 0
			&& (uint)_cursor.Row < (uint)_context.Rows.Count)
		{
			return _context.GetRow(_cursor.Row).Pattern;
		}

		return GetInitialPattern(_context);
	}

	private static DataPatternDefinition GetInitialPattern(
		PatternEditorContext context)
	{
		if (context.Rows.Count != 0)
			return context.GetRow(context.InitialDisplayRow).Pattern;

		foreach (PatternEditorSegment segment in context.Segments)
		{
			if (segment.Pattern is not null)
				return segment.Pattern;
		}

		throw new InvalidOperationException(
			"The pattern editor context contains no data pattern to edit.");
	}

	private void UpdateCurrentPatternControls()
	{
		DataPatternDefinition pattern = GetCurrentPattern();
		if (_context.IsSequence
			&& _context.Rows.Count != 0
			&& _context.GetRow(_cursor.Row).SequenceEntryIndex is int order)
		{
			_title.Text =
				$"{_context.DisplayName} — {pattern.Name} (order {order:D2})";
		}
		else
		{
			_title.Text = pattern.Name;
		}

		_rowCount.Text =
			pattern.RowCount.ToString(CultureInfo.CurrentCulture);
		_channelCount.Text =
			pattern.ChannelCount.ToString(CultureInfo.CurrentCulture);
		_minorHighlight.Text =
			pattern.MinorHighlightRows.ToString(CultureInfo.CurrentCulture);
		_majorHighlight.Text =
			pattern.MajorHighlightRows.ToString(CultureInfo.CurrentCulture);
	}

	private void RemapPlaybackDisplayRows()
	{
		_playbackDisplayRows.Clear();
		if (_playbackPosition is not PlaybackPatternPosition position)
			return;

		foreach (int displayRow in
			_context.FindPlaybackDisplayRows(
				position.PatternId,
				position.PatternRow,
				position.SequenceId,
				position.SequenceEntryIndex))
		{
			_playbackDisplayRows.Add(displayRow);
		}
	}

	private IBrush? GetDisplayRowBackground(
		int displayRow,
		DataPatternDefinition pattern,
		int row)
	{
		if (_playbackDisplayRows.Contains(displayRow))
		{
			return PlaybackRowBrush;
		}

		return GetRowBackground(
			pattern,
			row);
	}

	private IBrush? GetRowBackground(
		DataPatternDefinition pattern,
		int row)
	{
		if (pattern.MajorHighlightRows > 0
			&& row % pattern.MajorHighlightRows == 0)
		{
			return CachedRowBrush(ref _majorRowBrush, _configuration.MajorPatternRowHighlight);
		}

		if (pattern.MinorHighlightRows > 0
			&& row % pattern.MinorHighlightRows == 0)
		{
			return CachedRowBrush(ref _minorRowBrush, _configuration.MinorPatternRowHighlight);
		}

		return null;
	}

	private void AddPlaybackRowHeader(
		Grid grid,
		int displayRow,
		int patternRow,
		int gridRow,
		IBrush? background)
	{
		Border header =
			new()
			{
				Background =
					background
						?? Brushes.Transparent,
				Child =
					new TextBlock
					{
						Text =
							patternRow.ToString(
								"X2",
								CultureInfo.InvariantCulture),
						FontWeight = FontWeight.Normal,
						Margin = new Thickness(5, 4),
						VerticalAlignment =
							VerticalAlignment.Center,
					},
			};
		Grid.SetRow(
			header,
			gridRow);
		Grid.SetColumn(
			header,
			0);
		grid.Children.Add(header);
		_rowHeaders[displayRow] = header;
	}

	private static Border BuildUnavailableCell(
		IBrush? rowBackground)
		=> new()
		{
			Width = CellWidth,
			Height = RowHeight,
			BorderBrush = Brushes.Gray,
			BorderThickness = new Thickness(1),
			Background = rowBackground ?? Brushes.Transparent,
			Opacity = 0.25,
		};

	private static string SegmentHeaderText(PatternEditorSegment segment)
		=> PatternGridSegmentHeaders.Format(segment);

	private static void AddSegmentHeader(
		Grid grid,
		PatternEditorSegment segment,
		int row,
		int columnSpan)
	{
		string text = SegmentHeaderText(segment);

		Border border =
			new()
			{
				BorderBrush = Brushes.Gray,
				BorderThickness = new Thickness(0, 1, 0, 1),
				Padding = new Thickness(6, 4),
				Child = new TextBlock
				{
					Text = text,
					FontWeight = FontWeight.SemiBold,
					TextWrapping = TextWrapping.Wrap,
				},
			};
		Grid.SetRow(border, row);
		Grid.SetColumn(border, 0);
		Grid.SetColumnSpan(border, columnSpan);
		grid.Children.Add(border);
	}

	private static TextBox NumberBox(int value)
		=> new()
		{
			Text = value.ToString(CultureInfo.CurrentCulture),
			Width = 60,
		};

	private static int ParseInt(TextBox box, string label)
	{
		if (!int.TryParse(
			box.Text,
			NumberStyles.Integer,
			CultureInfo.CurrentCulture,
			out int value))
		{
			throw new ArgumentException($"{label} is not a valid integer.");
		}

		return value;
	}

	private static void AddText(
		Grid grid,
		string text,
		int row,
		int column,
		FontWeight weight,
		IBrush? background = null)
	{
		TextBlock block =
			new()
			{
				Text = text,
				FontWeight = weight,
				Margin = new Thickness(5, 4),
				VerticalAlignment = VerticalAlignment.Center,
			};
		Control visual =
			background is null
				? block
				: new Border
				{
					Background = background,
					Child = block,
				};
		Grid.SetRow(visual, row);
		Grid.SetColumn(visual, column);
		grid.Children.Add(visual);
	}
}
