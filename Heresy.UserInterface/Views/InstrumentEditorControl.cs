using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.InstrumentEditing;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Styling;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Eleven-column projected instrument table. The Core's shared specification
/// list remains an implementation detail of InstrumentToneGridModel.
/// </summary>
public sealed class InstrumentEditorControl : UserControl, IEditorHistoryCommands
{
	private static readonly int[] ColumnWidths =
		[66, 114, 196, 108, 140, 190, 145, 145, 145, 145, 250];
	private static readonly string[] Headings =
		["", "", "Source", "Pitch", "", "Fade (ms) / NNA", "Volume", "Pitch", "Panning", "Filter", "Tone Filter"];

	private readonly DocumentWorkspace _workspace;
	private readonly InstrumentDefinition _instrument;
	private readonly InstrumentToneGridModel _model;
	private readonly Action _close;
	private readonly Action<string> _changed;
	internal readonly TextBox _divisions;
	internal readonly TextBox _offset;
	internal readonly ComboBox _nnaOverride;
	internal readonly TextBox _nnaFadeMilliseconds;
	private InstrumentNnaOverride _loadedNnaOverride;
	private TimeSpan _loadedNnaFade;
	internal readonly ListBox _rows;
	private readonly InstrumentToneGridSelection _selection = new();
	private InstrumentToneGridRow[] _projectedRows = [];

	internal static IReadOnlyList<int> ColumnWidthsForTesting => Array.AsReadOnly(ColumnWidths);
	internal IReadOnlyList<InstrumentToneGridRow> ProjectedRowsForTesting => Array.AsReadOnly(_projectedRows);
	internal IReadOnlyList<InstrumentToneGridRow> ModelRowsForTesting => _model.Rows;
	internal int? EntryIndexForTesting => _model.EntryIndex;
	internal InstrumentToneGridCells EntryCellsForTesting => _model.EntryCells;
	internal (InstrumentToneGridSelection.Row? Anchor, InstrumentToneGridSelection.Row? Extent,
		InstrumentToneGridSelection.Cell? Focused) SelectionForTesting
		=> (_selection.Anchor, _selection.Extent, _selection.Focused);
	internal IReadOnlyDictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>> VisibleCellsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<InstrumentToneGridSelection.Cell, WeakReference<Border>>(_visibleCells);

	// Seed the underlying model or selection without the editor's surrounding
	// history, refresh and focus operations. Selection setup uses the actual
	// projected array, retaining the normal identity-based indexing.
	internal void SetModelRowForTesting(int index, InstrumentToneGridCells cells)
		=> _model.SetRow(index, cells);
	internal void SetEntryDraftForTesting(int? index, InstrumentToneGridCells cells)
		=> _model.SetEntryDraft(index, cells);
	internal void BeginSelectionForTesting(InstrumentToneGridSelection.Cell cell)
		=> _selection.BeginAt(cell, _projectedRows);
	internal void ExtendSelectionForTesting(InstrumentToneGridSelection.Cell cell)
		=> _selection.Extend(cell, _projectedRows);
	internal bool SelectionContainsForTesting(InstrumentToneGridSelection.Cell cell)
		=> _selection.Contains(cell, _projectedRows);
	internal bool SelectionContainsForTesting(InstrumentToneGridSelection.Cell cell,
		IReadOnlyList<InstrumentToneGridRow> rows) => _selection.Contains(cell, rows);
	private readonly Dictionary<InstrumentToneGridSelection.Cell,
		WeakReference<Border>> _visibleCells = [];
	private bool _movingGridFocus;
	private InstrumentToneGridSelection.Cell? _pendingGridCell;
	private ComboBox? _openGridDropDown;
	private int? _deferredBatchRefresh;
	private bool GridDropDownOpen => _openGridDropDown?.IsDropDownOpen == true;
	private InstrumentToneGridSelection.Row? _shiftPointerAnchor;
	private InstrumentToneGridSelection.Cell? _shiftPointerTarget;
	internal readonly TextBlock _message = new()
	{
		TextWrapping = TextWrapping.Wrap,
	};
	private PatternSourceOption[] _sources = [];
	private EnvelopeChoice[] _envelopes = [];
	private FilterChoice[] _filters = [];
	private readonly SongDocument _document;
	private EditorHistorySession<HistoryEntry>? _history;
	private bool _ended, _replaying;
	private InstrumentFilterDialog? _activeFilterDialog;
	internal InstrumentFilterDialog? ActiveFilterDialogForTesting => _activeFilterDialog;
	private bool _nestedFilterOpen => _activeFilterDialog is not null;
	private int _rowGeneration;
	private string? _headerTarget;
	private readonly ConditionalWeakTable<TextBox, Func<string?>> _textBaselines = new();
	private readonly ConditionalWeakTable<TextBox, Action> _commitOnClose = new();
	private readonly Dictionary<InstrumentToneGridSelection.Cell, (string Text, string Error)> _invalidRowDrafts = [];
	private bool _closingEditor;
	private sealed record HistoryEntry(InstrumentToneGridModel.HistoryState State,
		InstrumentToneGridSelection.Row? Anchor, InstrumentToneGridSelection.Row? Extent,
		InstrumentToneGridSelection.Cell? Cell, string? Header);
	private sealed class HistoryComparer : IEqualityComparer<HistoryEntry>
	{
		public bool Equals(HistoryEntry? a, HistoryEntry? b)
			=> ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
		public int GetHashCode(HistoryEntry entry) => 0;
	}
	public event EventHandler? HistoryStateChanged;
	private void NotifyHistory() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);
	private TextBox? FocusedText => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as TextBox;
	private string? HeaderTarget => _divisions.IsFocused ? "divisions" : _offset.IsFocused ? "offset"
		: _nnaFadeMilliseconds.IsFocused ? "fade" : _nnaOverride.IsKeyboardFocusWithin ? "nna" : null;
	private Control? HeaderControl(string? name) => name switch
	{
		"divisions" => _divisions, "offset" => _offset, "fade" => _nnaFadeMilliseconds,
		"nna" => _nnaOverride, _ => null,
	};
	private bool PendingFocusedText => FocusedText is TextBox text
		&& _textBaselines.TryGetValue(text, out var baseline) && text.Text != baseline();
	public bool CanUndo => !_ended && (PendingFocusedText || _history?.CanUndo == true);
	public bool CanRedo => !_ended && !PendingFocusedText && _history?.CanRedo == true;

	private void BindTextHistory(TextBox field, Func<string?> baseline)
	{
		_textBaselines.Add(field, baseline);
		field.TextChanged += (_, _) => NotifyHistory();
		field.GotFocus += (_, _) => NotifyHistory();
		field.LostFocus += (_, _) => NotifyHistory();
	}

	private void VerifyTarget()
	{
		if (_ended || !ReferenceEquals(_workspace.Document, _document)
			|| !_document.TryGet(_instrument.Id, out SongObject? live)
			|| !ReferenceEquals(live, _instrument))
			throw new InvalidOperationException("The Instrument history target is no longer current.");
	}

	private HistoryEntry Capture()
	{
		VerifyTarget();
		return new(_model.CaptureHistory(), _selection.Anchor, _selection.Extent, _selection.Focused, _headerTarget);
	}

	private void Restore(HistoryEntry entry)
	{
		VerifyTarget();
		_model.RestoreHistory(entry.State);
		_selection.Restore(entry.Anchor, entry.Extent, entry.Cell);
		_headerTarget = entry.Header;
	}

	private bool EditHistory(Action mutation, string? header = null)
	{
		VerifyTarget();
		_headerTarget = header;
		_history ??= new(Capture, Restore, DispatcherEditorHistoryScheduler.Schedule,
			error => _message.Text = error.Message, new HistoryComparer(),
			new EditorHistoryRevisionGuard<(SongDocument, uint)>(
				() => (_workspace.Document, _workspace.Document.DocumentRevision)));
		try
		{
			return _history.Edit(EditorEditBoundary.Discrete, () =>
			{
				var before = _model.CaptureHistory();
				mutation();
				return !before.SameContent(_model.CaptureHistory());
			});
		}
		finally { NotifyHistory(); }
	}

	public void ReplayHistory(bool redo)
	{
		if (_ended || _nestedFilterOpen) return;
		try
		{
			VerifyTarget();
			if (FocusedText is TextBox draft && _textBaselines.TryGetValue(draft, out var baseline)
				&& draft.Text != baseline())
			{
				if (redo) return;
				string? previous = draft.Text;
				draft.Text = baseline();
				HistoryTextBoxCaret.MoveToEndIfChanged(draft, previous);
				_message.Text = "Uncommitted Instrument field restored.";
				return;
			}
			if (_history is null) return;
			TextBox? previousTextBox = FocusedText;
			string? previousText = previousTextBox?.Text;
			var previousCell = _selection.Focused;
			string? previousHeader = HeaderTarget;
			bool previousNna = ToneNnaFocused;
			bool previousFade = previousTextBox is not null && previousCell?.Column == 5
				&& _rows.IsKeyboardFocusWithin;
			_headerTarget = previousHeader;
			_replaying = true;
			if (!(redo ? _history.TryRedo() : _history.TryUndo())) return;
			// An explicit history replay can replace authored values, but
			// must not silently discard a still-invalid draft in another row.
			_loadedNnaOverride = _instrument.NnaOverride;
			_loadedNnaFade = _instrument.NnaFadeDuration;
			_nnaOverride.SelectedItem = _loadedNnaOverride;
			_nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(_loadedNnaFade);
			RefreshRows(_selection.Focused?.ToneIndex);
			if (HeaderControl(_headerTarget) is Control header)
			{
				header.Focus();
				if (header is TextBox text)
					HistoryTextBoxCaret.MoveToEndIfChanged(text, previousHeader == _headerTarget ? previousText : null);
			}
			else if (_selection.Focused is { } cell)
			{
				_rows.Focus();
				int position = InstrumentToneGridSelection.RowPosition(_projectedRows, cell.ToneIndex);
				if (position >= 0)
				{
					_rows.SelectedIndex = position;
					_rows.ScrollIntoView(position);
					int generation = _rowGeneration;
					Dispatcher.UIThread.Post(() =>
					{
						if (_ended || generation != _rowGeneration || _selection.Focused != cell
							|| !_rows.IsKeyboardFocusWithin) return;
						FocusSelectedCell(cell, previousNna && previousCell == cell);
						if (previousFade && previousCell == cell
							&& _visibleCells.TryGetValue(cell, out var reference)
							&& reference.TryGetTarget(out Border? target) && target.Child is Panel panel
							&& panel.Children.OfType<TextBox>().FirstOrDefault(t => t.IsVisible) is TextBox fade)
							fade.Focus();
						if (FocusedText is TextBox text)
							HistoryTextBoxCaret.MoveToEndIfChanged(text, previousCell == cell ? previousText : null);
					}, DispatcherPriority.Loaded);
				}
			}
			_message.Text = redo ? "Redid Instrument edit" : "Undid Instrument edit";
			_changed(_message.Text);
		}
		catch (Exception error) { _message.Text = error.Message; }
		finally { _replaying = false; NotifyHistory(); }
	}

	private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled || GridDropDownOpen) return;
		bool undo = e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control;
		bool redo = (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control)
			|| (e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift));
		if (!undo && !redo) return;
		e.Handled = true;
		ReplayHistory(redo);
	}

	internal void EndHistorySession()
	{
		_ended = true;
		_history?.Dispose();
		_history = null;
	}

	public InstrumentEditorControl(DocumentWorkspace workspace,
		InstrumentDefinition instrument, Action close, Action<string> changed)
	{
		_workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
		_instrument = instrument ?? throw new ArgumentNullException(nameof(instrument));
		_document = workspace.Document;
		_close = close ?? throw new ArgumentNullException(nameof(close));
		_changed = changed ?? throw new ArgumentNullException(nameof(changed));
		_model = new InstrumentToneGridModel(workspace, instrument);
		_divisions = NumberBox(instrument.Divisions);
		_offset = NumberBox(instrument.Offset);
		_nnaOverride = new ComboBox { Width = 155, ItemsSource = Enum.GetValues<InstrumentNnaOverride>(), SelectedItem = instrument.NnaOverride };
		_nnaFadeMilliseconds = new TextBox { Width = 78, Text = InstrumentNnaEditorValues.FormatMilliseconds(instrument.NnaFadeDuration) };
		_loadedNnaOverride = instrument.NnaOverride;
		_loadedNnaFade = instrument.NnaFadeDuration;
		_nnaOverride.SelectionChanged += (_, _) =>
		{
			if (!_replaying && _nnaOverride.SelectedItem is InstrumentNnaOverride)
				ApplyNnaAction();
		};
		_nnaOverride.ItemTemplate = new FuncDataTemplate<InstrumentNnaOverride>(
			(action, _) => new TextBlock { Text = action == InstrumentNnaOverride.UseToneNna
				? "Use Tone NNA" : action.ToString() });
		_rows = new ListBox
		{
			Focusable = true,
			MinWidth = ColumnWidths.Sum(),
			// Avalonia may invoke the template with null while clearing or
			// recycling a virtualized ListBox item container.
			ItemTemplate = new FuncDataTemplate<InstrumentToneGridRow>(
				(row, _) => row is null ? null : BuildRow(row)),
		};
		// Tunnel before TextBox/ComboBox consume arrows, but leave
		// editing and open popups to their native handlers when appropriate.
		_rows.AddHandler(InputElement.KeyDownEvent, OnGridKeyDown,
			RoutingStrategies.Tunnel, handledEventsToo: true);
		// Selection is changed by explicit navigation and edit gestures,
		// not by transient ListBox focus/selection notifications. In
		// particular, Tab re-entry and virtualized row recycling must not
		// replace a previously selected range.
		// Capture a Shift-range's original anchor *before* Avalonia's
		// ListBoxItem selection/focus handlers can replace it.
		_rows.AddHandler(InputElement.PointerPressedEvent,
			OnGridPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
		_rows.AddHandler(InputElement.PointerReleasedEvent,
			OnGridPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
		BindTextHistory(_divisions, () => _instrument.Divisions.ToString(CultureInfo.CurrentCulture));
		BindTextHistory(_offset, () => _instrument.Offset.ToString(CultureInfo.CurrentCulture));
		BindTextHistory(_nnaFadeMilliseconds, () => InstrumentNnaEditorValues.FormatMilliseconds(_loadedNnaFade));
		AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, RoutingStrategies.Tunnel);
		Content = BuildContent();
		RefreshRows();
	}

	private Control BuildContent()
	{
		Button back = new() { Content = "← Document", MinWidth = 100 };
		EditorBackNavigation.Bind(this, back, RequestClose);
		TextBlock title = new()
		{
			Text = _instrument.Name,
			FontSize = 20,
			FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center,
		};
		DockPanel top = new() { Margin = new Thickness(10, 8) };
		DockPanel.SetDock(back, Dock.Left);
		top.Children.Add(back);
		top.Children.Add(title);

		Button apply = new() { Content = "Apply lookup" };
		apply.Click += (_, _) => ApplyLookup();
		FocusScopedDefaultButton.Bind(apply, _divisions, _offset);
		StackPanel lookup = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			Margin = new Thickness(10, 6),
		};
		lookup.Children.Add(Label("Divisions"));
		lookup.Children.Add(_divisions);
		lookup.Children.Add(Label("Offset"));
		lookup.Children.Add(_offset);
		lookup.Children.Add(apply);
		StackPanel nnaHeader = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 2) };
		nnaHeader.Children.Add(Label("Fade (ms)"));
		nnaHeader.Children.Add(_nnaFadeMilliseconds);
		_nnaFadeMilliseconds.LostFocus += (_, _) => ApplyNnaOverride();
		_nnaFadeMilliseconds.KeyDown += (_, e) =>
		{
			if (e.Key != Key.Enter) return;
			ApplyNnaOverride();
			e.Handled = true;
		};
		nnaHeader.Children.Add(Label("Instrument NNA"));
		nnaHeader.Children.Add(_nnaOverride);

		Grid headers = NewColumns();
		headers.Margin = new Thickness(6, 2);
		for (int i = 0; i < Headings.Length; i++)
		{
			TextBlock label = Label(Headings[i]);
			label.FontWeight = FontWeight.SemiBold;
			Grid.SetColumn(label, i);
			headers.Children.Add(label);
		}

		Grid table = new();
		table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
		table.RowDefinitions.Add(
			new RowDefinition(new GridLength(1, GridUnitType.Star)));
		Grid.SetRow(headers, 0);
		Grid.SetRow(_rows, 1);
		table.Children.Add(headers);
		table.Children.Add(_rows);

		ScrollViewer horizontal = new()
		{
			Content = table,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
		};

		TextBlock hint = new()
		{
			Text = "One grid, highest note first. Source-less rows stay as editor-only drafts. "
				+ "Pitch is the offset in Instrument divisions (Divisions × log₂(multiplier)). "
				+ "Instrument NNA changes immediately; Fade commits on focus loss or Enter. Blank tone Fade inherits the Instrument duration. "
				+ "A selected range covers complete rows; editing any field applies it to all selected tones. "
				+ "The nearby-note dropdown snaps Pitch only when selected. "
				+ "Shift+Up/Down or Shift+click extends selected rows; click a row label to select just that row. Tab or edit controls inside a range preserve it. "
				+ "Ctrl+A selects all tone rows (not the insertion draft). "
				+ "Up/Down navigate cells, Left/Right leave text at the caret boundary. "
				+ "Focus a tone cell and press Delete to remove its row.",
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(10, 2),
		};

		DockPanel root = new();
		DockPanel.SetDock(top, Dock.Top);
		DockPanel.SetDock(lookup, Dock.Top);
		DockPanel.SetDock(nnaHeader, Dock.Top);
		DockPanel.SetDock(hint, Dock.Top);
		Border status = new()
		{
			Padding = new Thickness(10, 5),
			Child = _message,
		};
		DockPanel.SetDock(status, Dock.Bottom);
		root.Children.Add(top);
		root.Children.Add(lookup);
		root.Children.Add(nnaHeader);
		root.Children.Add(hint);
		root.Children.Add(status);
		root.Children.Add(horizontal);
		return root;
	}

	internal static Grid NewColumns()
	{
		// Let controls determine the needed height; the previous 32px floor
		// needlessly expanded even the shortest row.
		Grid grid = new();
		foreach (int width in ColumnWidths)
			grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(width)));
		return grid;
	}

	private Control BuildRow(InstrumentToneGridRow projected)
	{
		int rowGeneration = _rowGeneration;
		bool CurrentRow() => !_ended && !_replaying && !_nestedFilterOpen && rowGeneration == _rowGeneration;
		InstrumentToneGridCells cells = projected.IsEntry
			? _model.EntryCells : projected.Cells;
		int? index = projected.Index;
		Grid grid = NewColumns();
		// Horizontal inset aligns data with headers; vertical breathing room
		// belongs inside each selectable cell, not as row-level margins.
		grid.Margin = new Thickness(6, 0);

		TextBox? entryIndex = null;
		if (projected.IsEntry)
		{
			entryIndex = new TextBox
			{
				Text = _model.EntryIndex?.ToString(CultureInfo.CurrentCulture) ?? "",
				PlaceholderText = "Index",
				Width = 60,
			};
			CompactRowTextBox(entryIndex);
			At(grid, entryIndex, 0);
		}
		else
		{
			At(grid, Label(index!.Value.ToString(CultureInfo.CurrentCulture)), 0);
			At(grid, Label(InstrumentToneNoteNotation.Format(index.Value,
				_instrument.Divisions, _instrument.Offset)), 1);
		}

		ComboBox source = BuildSourceBox(cells.SourceId);
		At(grid, source, 2);

		double initialLog = cells.PitchMultiplier > 0 && double.IsFinite(
			cells.PitchMultiplier)
			? InstrumentToneNoteNotation.LogarithmicOffset(cells.PitchMultiplier)
			: 0;
		TextBox pitch = new()
		{
			Text = cells.PitchMultiplier > 0 && double.IsFinite(cells.PitchMultiplier)
				? InstrumentToneNoteNotation.FormatDisplayPitch(
					cells.PitchMultiplier, _instrument.Divisions, CultureInfo.CurrentCulture)
				: "0",
			Width = 100,
		};
		CompactRowTextBox(pitch);
		string? lastCommittedPitchText = pitch.Text;
		At(grid, pitch, 3);

		ComboBox nearby = CompactRowComboBox(new ComboBox { Width = 135 });
		if (!projected.IsEntry)
			At(grid, nearby, 4);

		ComboBox volume = BuildEnvelopeBox(cells.VolumeEnvelopeId);
		ComboBox pitchEnvelope = BuildEnvelopeBox(cells.PitchEnvelopeId);
		ComboBox panning = BuildEnvelopeBox(cells.PanningEnvelopeId);
		ComboBox filter = BuildEnvelopeBox(cells.FilterEnvelopeId);
		At(grid, volume, 6);
		At(grid, pitchEnvelope, 7);
		At(grid, panning, 8);
		At(grid, filter, 9);

		ComboBox toneFilter = BuildFilterBox(cells.FilterConfiguration?.DefinitionId);
		Button editFilter = new()
		{
			Content = "...", Width = 38,
			IsEnabled = cells.FilterConfiguration is not null,
		};
		StackPanel toneFilterCell = new()
		{
			Orientation = Orientation.Horizontal, Spacing = 3,
			Children = { toneFilter, editFilter },
		};
		CompactRowComboBox(toneFilter);
		CompactRowButton(editFilter);
		At(grid, toneFilterCell, 10);

		ComboBox toneNna = new()
		{
			Width = 96,
			ItemsSource = Enum.GetValues<InstrumentNnaAction>(),
			SelectedItem = cells.Nna.Action,
		};
		TextBox toneFade = new()
		{
			Width = 81,
			Text = InstrumentNnaEditorValues.FormatOptionalFadeMilliseconds(cells.Nna.FadeDuration),
			PlaceholderText = "Default",
		};
		CompactRowComboBox(toneNna);
		CompactRowTextBox(toneFade);
		StackPanel toneNnaCell = new()
		{
			Orientation = Orientation.Horizontal, Spacing = 3,
			Children = { toneFade, toneNna },
		};
		At(grid, toneNnaCell, 5);

		bool changingNearest = false;

		void UpdateEntry()
		{
			if (!CurrentRow()) return;
			int? entered = int.TryParse(entryIndex?.Text,
				NumberStyles.Integer, CultureInfo.CurrentCulture,
				out int i) ? i : null;
			_model.SetEntryDraft(entered, cells);
		}

		bool CommitField(
			int column,
			Func<InstrumentToneGridCells, InstrumentToneGridCells> update,
			bool preserveDraftOnFailure = false)
		{
			try
			{
				if (!CurrentRow()) return false;
				if (projected.IsEntry)
				{
					cells = update(_model.EntryCells);
					UpdateEntry();
					return true;
				}
				var edited = new InstrumentToneGridSelection.Cell(index!.Value, column);
				if (!_selection.Contains(edited, _projectedRows))
				{
					_selection.PrepareEdit(edited, _projectedRows);
					RefreshSelectionVisuals();
				}
				IReadOnlyList<int> targets = _selection.EditTargetRows(edited, _projectedRows);
				if (targets.Count == 0)
					targets = [index.Value];
				bool changed = EditHistory(() => _model.EditRows(targets,
					(_, old) => update(old)));
				cells = _model.Rows.Single(row => row.Index == index).Cells;
				if (changed)
				{
					_message.Text = targets.Count == 1
						? $"Updated tone {index.Value}."
						: $"Updated field {column} across {targets.Count} selected tones.";
					_changed($"Updated {targets.Count} tone(s) in {_instrument.Name}");
				}
				if (targets.Count > 1 && changed)
				{
					// Rebuild edited rows after the active control event
					// finishes, preserving the semantic row range and
					// avoiding transient ComboBox re-entrancy.
					if (GridDropDownOpen)
						_deferredBatchRefresh = index;
					else
						Dispatcher.UIThread.Post(
							() => { if (CurrentRow()) RefreshRows(index); }, DispatcherPriority.Loaded);
				}
				return true;
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				// A numeric draft must remain available for correction.
				// Other failed batch edits still reproject the authored state.
				if (!preserveDraftOnFailure) RefreshRows(index);
				return false;
			}
		}

		void RefreshNearest(double logOffset)
		{
			if (projected.IsEntry)
				return;
			try
			{
				var options = InstrumentToneNoteNotation.Options(
					index!.Value, _instrument.Divisions,
					_instrument.Offset, logOffset);
				InstrumentToneNoteChoice? nearest =
					InstrumentToneNoteNotation.Nearest(options, logOffset);
				changingNearest = true;
				nearby.ItemsSource = options;
				nearby.SelectedItem = nearest;
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				changingNearest = true;
				nearby.ItemsSource = Array.Empty<InstrumentToneNoteChoice>();
			}
			finally
			{
				changingNearest = false;
			}
		}

		void CommitPitch()
		{
			if (!CurrentRow()) return;
			var draftCell = new InstrumentToneGridSelection.Cell(index, 3);
			if (pitch.Text == lastCommittedPitchText)
			{
				_invalidRowDrafts.Remove(draftCell);
				return;
			}
			if (!double.TryParse(pitch.Text, NumberStyles.Float,
				CultureInfo.CurrentCulture, out double displayOffset)
				|| !double.IsFinite(displayOffset))
			{
				const string error = "Pitch must be a finite offset in instrument divisions.";
				_invalidRowDrafts[draftCell] = (pitch.Text ?? "", error);
				_message.Text = error;
				return;
			}
			try
			{
				// A *single constant* transposition across all selected
				// rows; never a ramp based on tone index or prior pitch.
				double multiplier =
					InstrumentToneNoteNotation.MultiplierFromDisplayPitch(
						displayOffset, _instrument.Divisions);
				if (!CommitField(3, old =>
					old with { PitchMultiplier = multiplier }, preserveDraftOnFailure: true))
				{
					_invalidRowDrafts[draftCell] = (pitch.Text ?? "", _message.Text ?? "Pitch could not be committed.");
					return;
				}
				lastCommittedPitchText = pitch.Text;
				_invalidRowDrafts.Remove(draftCell);
				RefreshNearest(displayOffset / _instrument.Divisions);
				NotifyHistory();
			}
			catch (Exception ex)
			{
				_invalidRowDrafts[draftCell] = (pitch.Text ?? "", ex.Message);
				_message.Text = ex.Message;
			}
		}

		string? lastCommittedFadeText = toneFade.Text;
		BindTextHistory(pitch, () => lastCommittedPitchText);
		BindTextHistory(toneFade, () => lastCommittedFadeText);

		// Keep invalid numeric text independently of recycled row controls.
		// A later attempt to leave the editor can realize and focus it again.
		void TrackNumericDraft(TextBox field, int column, Action validate)
		{
			var cell = new InstrumentToneGridSelection.Cell(index, column);
			if (_invalidRowDrafts.TryGetValue(cell, out var invalid))
				field.Text = invalid.Text;
			field.PropertyChanged += (_, change) =>
			{
				if (change.Property != TextBox.TextProperty || !CurrentRow()) return;
				try
				{
					validate();
					_invalidRowDrafts.Remove(cell);
				}
				catch (Exception error)
				{
					_invalidRowDrafts[cell] = (field.Text ?? "", error.Message);
				}
			};
		}
		TrackNumericDraft(pitch, 3, () =>
		{
			if (!double.TryParse(pitch.Text, NumberStyles.Float,
				CultureInfo.CurrentCulture, out double value) || !double.IsFinite(value))
				throw new ArgumentException("Pitch must be a finite offset in instrument divisions.");
			InstrumentToneNoteNotation.MultiplierFromDisplayPitch(value, _instrument.Divisions);
		});
		TrackNumericDraft(toneFade, 5, () => InstrumentNnaEditorValues.ParseOptionalFadeMilliseconds(toneFade.Text));
		if (entryIndex is not null)
		{
			TextBox entry = entryIndex;
			TrackNumericDraft(entry, 0, () =>
			{
				if (!string.IsNullOrWhiteSpace(entry.Text) &&
					(!int.TryParse(entry.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value) || value < 0))
					throw new ArgumentException("Tone index must be a nonnegative integer.");
			});
		}
		_commitOnClose.Add(pitch, CommitPitch);
		_commitOnClose.Add(toneFade, CommitToneFade);
		void CommitToneFade()
		{
			if (!CurrentRow()) return;
			var draftCell = new InstrumentToneGridSelection.Cell(index, 5);
			if (toneFade.Text == lastCommittedFadeText)
			{
				_invalidRowDrafts.Remove(draftCell);
				return;
			}
			try
			{
				TimeSpan? duration = InstrumentNnaEditorValues.ParseOptionalFadeMilliseconds(toneFade.Text);
				if (CommitField(5, old => old with { Nna = old.Nna with { FadeDuration = duration } }, preserveDraftOnFailure: true))
				{
					lastCommittedFadeText = toneFade.Text;
					_invalidRowDrafts.Remove(draftCell);
				}
				else
					_invalidRowDrafts[draftCell] = (toneFade.Text ?? "", _message.Text ?? "Fade could not be committed.");
				NotifyHistory();
			}
			catch (Exception ex)
			{
				_invalidRowDrafts[draftCell] = (toneFade.Text ?? "", ex.Message);
				_message.Text = ex.Message;
			}
		}

		toneNna.SelectionChanged += (_, _) =>
		{
			if (toneNna.SelectedItem is InstrumentNnaAction action)
			{
				CommitField(5, old => old with { Nna = old.Nna with { Action = action } });
				NotifyHistory();
			}
		};
		toneFade.LostFocus += (_, _) => CommitToneFade();
		toneFade.KeyDown += (_, e) =>
		{
			if (e.Key != Key.Enter) return;
			CommitToneFade();
			e.Handled = true;
		};

		if (entryIndex is not null)
			entryIndex.TextChanged += (_, _) => UpdateEntry();
		source.SelectionChanged += (_, _) =>
		{
			ObjectId? id = (source.SelectedItem as SourceChoice)?.Id;
			CommitField(2, old => old with { SourceId = id });
		};
		void BindEnvelope(ComboBox box, int column,
			Func<InstrumentToneGridCells, ObjectId?, InstrumentToneGridCells> update)
			=> box.SelectionChanged += (_, _) =>
			{
				ObjectId? id = (box.SelectedItem as EnvelopeChoice)?.Id;
				CommitField(column, old => update(old, id));
			};
		BindEnvelope(volume, 6, (old, id) => old with { VolumeEnvelopeId = id });
		BindEnvelope(pitchEnvelope, 7, (old, id) => old with { PitchEnvelopeId = id });
		BindEnvelope(panning, 8, (old, id) => old with { PanningEnvelopeId = id });
		BindEnvelope(filter, 9, (old, id) => old with { FilterEnvelopeId = id });
		toneFilter.SelectionChanged += (_, _) =>
		{
			ObjectId? definitionId = (toneFilter.SelectedItem as FilterChoice)?.Id;
			if (definitionId == cells.FilterConfiguration?.DefinitionId)
				return;
			FilterInstance? instance = definitionId is ObjectId id
				? new FilterInstance((FilterDefinition)_workspace.Document.Objects[id])
				: null;
			editFilter.IsEnabled = instance is not null;
			CommitField(10, old => old with { FilterConfiguration = instance });
		};
		editFilter.Click += async (_, _) =>
		{
			if (_nestedFilterOpen || !CurrentRow()) return;
			try
			{
				if (TopLevel.GetTopLevel(this) is not Window owner)
					throw new InvalidOperationException(
						"Open the Instrument editor in a window to edit a tone Filter.");
				VerifyTarget();
				InstrumentToneGridCells CurrentCells()
					=> projected.IsEntry ? _model.EntryCells
						: _model.Rows.Single(row => row.Index == index).Cells;
				FilterInstance? original = CurrentCells().FilterConfiguration;
				if (original is null) return;
				var edited = new InstrumentToneGridSelection.Cell(index, 10);
				_selection.PrepareEdit(edited, _projectedRows);
				RefreshSelectionVisuals();
				int[] targets = projected.IsEntry ? []
					: _selection.EditTargetRows(edited, _projectedRows).ToArray();
				uint revision = _document.DocumentRevision;
				var definition = FilterDefinitionHistoryState.Capture(original.Definition);
				var openedState = _model.CaptureHistory();
				int? entryIndexAtOpen = _model.EntryIndex;
				void Verify()
				{
					VerifyTarget();
					if (_document.DocumentRevision != revision
						|| !openedState.SameContent(_model.CaptureHistory())
						|| (projected.IsEntry && (_model.EntryIndex != entryIndexAtOpen
							|| CurrentCells().FilterConfiguration is not FilterInstance entryFilter
							|| !ReferenceEquals(entryFilter.Definition, original.Definition)
							|| !entryFilter.HasSameHistoryOverrides(original)))
						|| !definition.SameContent(FilterDefinitionHistoryState.Capture(original.Definition))
						|| !_document.TryGet(original.DefinitionId, out SongObject? filterObject)
						|| !ReferenceEquals(filterObject, original.Definition))
						throw new InvalidOperationException(
							"The Instrument or shared Filter changed while the dialog was open. Cancel and reopen.");
				}
				bool changed = false;
				var dialog = new InstrumentFilterDialog("Tone Filter — " + _instrument.Name,
					original, Verify, next =>
					{
						Verify();
						if (projected.IsEntry)
						{
							// The insertion tool remains outside parent history.
							_model.SetEntryDraft(_model.EntryIndex,
								_model.EntryCells with { FilterConfiguration = next.Clone() });
							changed = true;
						}
						else
						{
							changed = EditHistory(() => _model.EditRows(targets,
								(_, old) => old with { FilterConfiguration = next }));
						}
					});
				_activeFilterDialog = dialog;
				try { await dialog.ShowDialog(owner); }
				finally { _activeFilterDialog = null; }
				if (_ended || !ReferenceEquals(_workspace.Document, _document)) return;
				if (changed)
				{
					RefreshRows(index);
					_message.Text = "Updated tone Filter configuration.";
					_changed($"Updated tone Filter in {_instrument.Name}");
				}
				// The entry template is not committed by modal navigation.
				// Restore the initiating cell after layout; only a later
				// deliberate departure from the entry row can insert it.
				int generation = _rowGeneration;
				Dispatcher.UIThread.Post(() =>
				{
					if (!_ended && generation == _rowGeneration
						&& _selection.Focused == edited)
						FocusSelectedCell(edited);
				}, DispatcherPriority.Loaded);
			}
			catch (Exception ex) { _message.Text = ex.Message; }
		};
		pitch.LostFocus += (_, _) => CommitPitch();
		pitch.KeyDown += (_, e) =>
		{
			if (e.Key != Key.Enter)
				return;
			CommitPitch();
			e.Handled = true;
		};
		nearby.SelectionChanged += (_, _) =>
		{
			if (changingNearest
				|| nearby.SelectedItem is not InstrumentToneNoteChoice selected)
				return;
			pitch.Text = InstrumentToneNoteNotation.FormatDisplayPitch(
				selected.Multiplier, _instrument.Divisions, CultureInfo.CurrentCulture);
			// Keep the choice's exact multiplier, not its rounded label.
			// Other selected rows receive precisely the same offset.
			if (!CommitField(3, old => old with
				{ PitchMultiplier = selected.Multiplier }))
				return;
			lastCommittedPitchText = pitch.Text;
			RefreshNearest(selected.LogarithmicOffset);
			NotifyHistory();
		};
		RefreshNearest(initialLog);

		WrapRowCells(grid, projected);
		Border border = new()
		{
			Tag = projected,
			Child = grid,
			BorderThickness = new Thickness(0, 0, 0, 1),
			BorderBrush = Brushes.Gray,
			Background = projected.IsOutOfRange
				? new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0, 0))
				: null,
		};
		// The ListBox may use a selected row for scrolling, but the
		// whole-row selection lives independently in _selection.
		if (projected.IsEntry)
		{
			// Only commit when focus leaves the *entire row*.
			// Tab between index/source/pitch/envelopes must not move it.
			border.AddHandler(InputElement.LostFocusEvent, (_, _) =>
			{
				if (_nestedFilterOpen) return;
				Dispatcher.UIThread.Post(() =>
				{
					// ComboBox popups live in a separate visual tree,
					// so opening one can temporarily move keyboard focus
					// outside this row. It must not commit an insertion.
					if (!CurrentRow() || _nestedFilterOpen || border.IsKeyboardFocusWithin
						|| source.IsDropDownOpen
						|| volume.IsDropDownOpen
						|| pitchEnvelope.IsDropDownOpen
						|| panning.IsDropDownOpen
						|| filter.IsDropDownOpen
						|| toneFilter.IsDropDownOpen
						|| toneNna.IsDropDownOpen)
						return;
					int? enteredIndex = _model.EntryIndex;
					if (enteredIndex is null || _invalidRowDrafts.Keys.Any(cell => cell.ToneIndex is null))
						return;
					try
					{
						bool changed = EditHistory(() => _model.CommitEntry());
						if (!changed && _model.EntryIndex is not null)
							return;
						_message.Text = "Inserted/overwrote tone table row.";
						RefreshRows(enteredIndex);
						_changed($"Inserted/overwrote tone {enteredIndex.Value} in {_instrument.Name}");
					}
					catch (Exception ex)
					{
						_message.Text = ex.Message;
					}
				}, DispatcherPriority.Loaded);
			}, RoutingStrategies.Bubble, handledEventsToo: true);
		}
		return border;
	}

	internal void RequestClose()
	{
		if (_ended || _closingEditor || _nestedFilterOpen) return;
		_closingEditor = true;
		try
		{
			// Escape does not move focus, so explicitly commit the current
			// valid auto-commit draft before ending the history session.
			if (_nnaFadeMilliseconds.Text != InstrumentNnaEditorValues.FormatMilliseconds(_loadedNnaFade))
			{
				if (!ApplyNnaFields(applyFade: true))
				{
					string? error = _message.Text;
					_nnaFadeMilliseconds.Focus();
					_message.Text = error;
					return;
				}
			}
			if (FocusedText is TextBox field && _commitOnClose.TryGetValue(field, out Action? commit))
				commit();
			if (_invalidRowDrafts.Count != 0)
			{
				var invalid = _invalidRowDrafts.First();
				int position = InstrumentToneGridSelection.RowPosition(_projectedRows, invalid.Key.ToneIndex);
				_message.Text = invalid.Value.Error;
				if (position < 0)
				{
					// Structural edits can remove a formerly projected row.
					// Focus the lookup rather than silently close the editor.
					_divisions.Focus();
					_message.Text = "Restore the previous grid lookup to correct the invalid tone draft.";
					return;
				}
				_selection.BeginAt(invalid.Key, _projectedRows);
				_rows.SelectedIndex = position;
				_rows.ScrollIntoView(position);
				RefreshSelectionVisuals();
				void FocusInvalid()
				{
					if (_ended) return;
					FocusSelectedCell(invalid.Key);
					_message.Text = invalid.Value.Error;
				}
				if (_visibleCells.TryGetValue(invalid.Key, out var reference) && reference.TryGetTarget(out _))
					FocusInvalid();
				else
					Dispatcher.UIThread.Post(FocusInvalid, DispatcherPriority.Loaded);
				return;
			}
			// Lookup still has an explicit Apply button; validate bad drafts
			// on dismissal without publishing a valid unapplied lookup edit.
			try
			{
				if (!double.TryParse(_divisions.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double divisions)
					|| !double.IsFinite(divisions) || divisions <= 0)
				{
					_divisions.Focus();
					_message.Text = "Divisions must be a positive finite number.";
					return;
				}
				if (!int.TryParse(_offset.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int offset))
				{
					_offset.Focus();
					_message.Text = "Offset must be an integer.";
					return;
				}
				if (InstrumentToneGridProjection.RegularExclusiveEnd(divisions, offset) > InstrumentToneGridProjection.MaxRegularRows)
					throw new InvalidOperationException("The tone-grid range is too large.");
			}
			catch (Exception error)
			{
				_divisions.Focus();
				_message.Text = error.Message;
				return;
			}
			_close();
		}
		finally { _closingEditor = false; }
	}

	private void ApplyNnaOverride()
	{
		if (_ended || _replaying || _nestedFilterOpen) return;
		ApplyNnaFields(applyFade: true);
	}
	private void ApplyNnaAction() => ApplyNnaFields(applyFade: false);

	private bool ApplyNnaFields(bool applyFade)
	{
		try
		{
			if (_instrument.NnaOverride != _loadedNnaOverride
				|| _instrument.NnaFadeDuration != _loadedNnaFade)
				throw new InvalidOperationException(
					"Instrument NNA changed elsewhere. Reopen this editor to reload before applying.");
			InstrumentNnaOverride action = applyFade ? _loadedNnaOverride
				: (InstrumentNnaOverride)_nnaOverride.SelectedItem!;
			TimeSpan duration = applyFade
				? InstrumentNnaEditorValues.ParseFadeMilliseconds(_nnaFadeMilliseconds.Text)
				: _loadedNnaFade;
			if (action == _loadedNnaOverride && duration == _loadedNnaFade)
			{
				if (applyFade) _nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(duration);
				return true;
			}
			EditHistory(() => InstrumentDocumentEditor.SetNnaOverride(
				_workspace, _instrument, action, duration),
				applyFade ? "fade" : "nna");
			_loadedNnaOverride = _instrument.NnaOverride;
			_loadedNnaFade = _instrument.NnaFadeDuration;
			if (applyFade)
				_nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(_loadedNnaFade);
			NotifyHistory();
			_message.Text = "Instrument NNA updated.";
			_changed("Updated Instrument NNA in " + _instrument.Name);
			return true;
		}
		catch (Exception ex) { _message.Text = ex.Message; return false; }
	}

	internal void ApplyLookup()
	{
		try
		{
			double divisions = double.Parse(_divisions.Text ?? "",
				CultureInfo.CurrentCulture);
			int offset = int.Parse(_offset.Text ?? "",
				CultureInfo.CurrentCulture);
			// Refuse a projection too large to render before touching Core.
			int range = InstrumentToneGridProjection.RegularExclusiveEnd(
				divisions, offset);
			if (range > InstrumentToneGridProjection.MaxRegularRows)
				throw new InvalidOperationException("The tone-grid range is too large.");

			bool reconfigured = _instrument.Divisions != divisions
				|| _instrument.Offset != offset;
			EditHistory(() =>
			{
				InstrumentDocumentEditor.UpdateLookup(_workspace, _instrument, divisions, offset);
				if (reconfigured) _model.OnDivisionsChanged();
			}, HeaderTarget ?? "divisions");
			RefreshRows();
			_changed($"Updated lookup for {_instrument.Name}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	// Resolve the actual visual hit once in the ListBox's tunnel handler,
	// before native ListBoxItem/ComboBox focus handling. Popups have a
	// logical event route through the list but are not grid row hits.
	private (InstrumentToneGridSelection.Cell Cell, bool Editing)? PointerCell(object? source)
	{
		if (source is not Visual visual) return null;
		Visual[] route = new[] { visual }.Concat(visual.GetVisualAncestors()).ToArray();
		if (!route.Contains(_rows)) return null;
		bool editing = false;
		foreach (Visual part in route)
		{
			if (part is TextBox or ComboBox or Button) editing = true;
			if (part is Border { Tag: InstrumentToneGridSelection.Cell cell })
				return (cell, editing);
			// The row has padding/margins outside its cell surfaces; the
			// native item container also has selectable chrome.
			if (part is Border { Tag: InstrumentToneGridRow row })
				return (new(row.Index, 0), false);
			if (part is ListBoxItem item)
			{
				if ((item.Content as InstrumentToneGridRow
					?? item.DataContext as InstrumentToneGridRow) is { } projected)
					return (new(projected.Index, 0), false);
				return null;
			}
		}
		return null;
	}

	private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (_ended || _replaying || GridDropDownOpen
			|| e.GetCurrentPoint(_rows).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
			return;
		_shiftPointerAnchor = null;
		_shiftPointerTarget = null;
		if (PointerCell(e.Source) is not { } hit
			|| InstrumentToneGridSelection.RowPosition(_projectedRows, hit.Cell.ToneIndex) < 0)
			return;
		var cell = hit.Cell;
		if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
		{
			var anchor = _selection.Anchor ?? new InstrumentToneGridSelection.Row(
				(_selection.Focused ?? cell).ToneIndex);
			if (InstrumentToneGridSelection.RowPosition(_projectedRows, anchor.ToneIndex) < 0)
				anchor = new(cell.ToneIndex);
			_shiftPointerAnchor = anchor;
			_shiftPointerTarget = cell;
			_selection.ExtendFrom(anchor, cell, _projectedRows);
		}
		else if (hit.Editing)
		{
			// An edit control within the selected rows must retain the
			// batch; outside the range it starts a single-row edit.
			_selection.PrepareEdit(cell, _projectedRows);
		}
		else
			_selection.BeginAt(cell, _projectedRows);
		RefreshSelectionVisuals();
	}

	private void OnGridPointerReleased(object? sender, PointerReleasedEventArgs e)
	{
		if (e.InitialPressMouseButton != MouseButton.Left) return;
		var anchor = _shiftPointerAnchor;
		var target = _shiftPointerTarget;
		_shiftPointerAnchor = null;
		_shiftPointerTarget = null;
		if (anchor is not { } original || target is not { } cell
			|| InstrumentToneGridSelection.RowPosition(_projectedRows, original.ToneIndex) < 0
			|| InstrumentToneGridSelection.RowPosition(_projectedRows, cell.ToneIndex) < 0)
			return;
		_selection.ExtendFrom(original, cell, _projectedRows);
		RefreshSelectionVisuals();
	}

	private void OnGridKeyDown(object? sender, KeyEventArgs e)
	{
		// A popup item's visual ancestors do not include its ComboBox.
		// Its logical event route can still pass through this ListBox.
		// Never interpret popup keys as tone-grid navigation.
		if (e.Handled || GridDropDownOpen)
			return;
		if (e.Key == Key.A
			&& e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
		{
			_selection.SelectAll(_projectedRows);
			RefreshSelectionVisuals();
			e.Handled = true;
			return;
		}
		if (HandleGridNavigation(e))
		{
			e.Handled = true;
			return;
		}

		// Delete still acts on a tone row only when no editable child is
		// consuming it. Never delete the reserved entry row.
		if (e.Key != Key.Delete
			|| e.Source is TextBox or ComboBox
			|| _selection.Focused?.ToneIndex is not int index)
			return;
		try
		{
			EditHistory(() => _model.DeleteRow(index));
			RefreshRows();
			_changed($"Removed tone {index} from {_instrument.Name}");
			e.Handled = true;
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	internal void RefreshRows(int? selectedIndex = null)
	{
		try
		{
			_sources = PatternSourceCatalog.GetSources(_workspace.Document);
			_filters = _workspace.Document.Objects.Values
				.OfType<FilterDefinition>()
				.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(x => x.Id.Value)
				.Select(x => new FilterChoice(x.Id,
					$"{x.Name} <{x.Id.Value}>")).ToArray();
			_envelopes = _workspace.Document.Objects.Values
				.OfType<EnvelopeDefinition>()
				.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(x => x.Id.Value)
				.Select(x => new EnvelopeChoice(x.Id,
					$"{x.Name} <{x.Id.Value}>"))
				.ToArray();
			_divisions.Text = _instrument.Divisions.ToString(
				CultureInfo.CurrentCulture);
			_offset.Text = _instrument.Offset.ToString(
				CultureInfo.CurrentCulture);
			InstrumentToneGridRow[] projected = _model.Rows.ToArray();
			// An explicit lookup/history edit can remove an empty row from
			// the projection. Only still-existing rows retain their drafts.
			foreach (var key in _invalidRowDrafts.Keys.ToArray())
				if (InstrumentToneGridSelection.RowPosition(projected, key.ToneIndex) < 0)
					_invalidRowDrafts.Remove(key);
			_projectedRows = projected;
			_selection.Reconcile(projected);
			bool restoreFocus = _rows.IsKeyboardFocusWithin;
			bool restoreNna = ToneNnaFocused;
			var focusedCell = _selection.Focused;
			bool previousMove = _movingGridFocus;
			_movingGridFocus = true;
			try
			{
				if (restoreFocus) _rows.Focus();
				_rowGeneration++;
				_visibleCells.Clear();
				_rows.ItemsSource = projected;
				if (selectedIndex.HasValue)
					_rows.SelectedItem = projected.FirstOrDefault(
						r => r.Index == selectedIndex);
				if (restoreFocus && focusedCell is { } cell)
				{
					int position = InstrumentToneGridSelection.RowPosition(projected, cell.ToneIndex);
					if (position >= 0)
					{
						_rows.SelectedIndex = position;
						_rows.ScrollIntoView(position);
						Dispatcher.UIThread.Post(() =>
						{
							if (!_ended && _rows.IsKeyboardFocusWithin && _selection.Focused == cell)
								FocusSelectedCell(cell, restoreNna);
						}, DispatcherPriority.Loaded);
					}
				}
				RefreshSelectionVisuals();
			}
			finally { _movingGridFocus = previousMove; }
			NotifyHistory();
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	/// <summary>Wrap each projected visual column in a selection surface.
	/// The wrapper is created by the item template, but selection identity
	/// is the tone index and column: recycled controls never own the range.</summary>
	private void WrapRowCells(Grid grid, InstrumentToneGridRow projected)
	{
		Control[] contents = grid.Children.ToArray();
		grid.Children.Clear();
		for (int column = 0; column < InstrumentToneGridSelection.ColumnCount; column++)
		{
			Control? content = contents.FirstOrDefault(
				control => Grid.GetColumn(control) == column);
			var cell = new InstrumentToneGridSelection.Cell(projected.Index, column);
			Border surface = new()
			{
				Child = content,
				Focusable = true,
				BorderThickness = new Thickness(1),
				// The 1px top/bottom padding preserves a visible gap
				// around the entire *actual* control template, including
				// dropdowns and keyboard focus decorations.
				Padding = new Thickness(0, 1),
				BorderBrush = Brushes.Transparent,
			};
			Grid.SetColumn(surface, column);
			grid.Children.Add(surface);
			// The event source can be a nested TextBox or ComboBox. Handling
			// the bubbled GotFocus captures Tab and mouse focus traversal
			// without relying on the ListBox.SelectedItem.
			surface.Tag = cell;
			surface.AddHandler(InputElement.GotFocusEvent, (_, _) =>
			{
				if (_ended || _replaying || _movingGridFocus || _shiftPointerAnchor.HasValue || GridDropDownOpen)
					return;
				if (InstrumentToneGridSelection.RowPosition(
					_projectedRows, projected.Index) < 0)
					return;
				if (_selection.Anchor is null)
					_selection.BeginAt(cell, _projectedRows);
				else
					_selection.FocusOnly(cell, _projectedRows);
				RefreshSelectionVisuals();
			}, RoutingStrategies.Bubble, handledEventsToo: true);
			surface.AttachedToVisualTree += (_, _) =>
			{
				_visibleCells[cell] = new WeakReference<Border>(surface);
				PaintSelection(surface, cell);
			};
			surface.DetachedFromVisualTree += (_, _) =>
			{
				if (_visibleCells.TryGetValue(cell, out var reference)
					&& reference.TryGetTarget(out Border? active)
					&& ReferenceEquals(active, surface))
					_visibleCells.Remove(cell);
			};
			if (content is ComboBox directBox)
				BindGridDropDown(directBox, cell);
			else if (content is Panel panel)
				foreach (ComboBox box in panel.Children.OfType<ComboBox>())
					BindGridDropDown(box, cell);
			// Templates built in unit tests (or prior to layout) must
			// already reflect the semantic selection state.
			PaintSelection(surface, cell);
		}
	}

	private void RefreshSelectionVisuals()
	{
		foreach (var pair in _visibleCells.ToArray())
		{
			if (!pair.Value.TryGetTarget(out Border? surface))
			{
				_visibleCells.Remove(pair.Key);
				continue;
			}
			PaintSelection(surface, pair.Key);
		}
	}

	private void PaintSelection(Border surface,
		InstrumentToneGridSelection.Cell cell)
	{
		bool selected = _selection.Contains(cell, _projectedRows);
		bool focused = _selection.Focused == cell;
		surface.Background = selected
			? new SolidColorBrush(Color.FromArgb(78, 45, 131, 245))
			: Brushes.Transparent;
		surface.BorderBrush = focused ? Brushes.DeepSkyBlue
			: selected ? Brushes.SteelBlue : Brushes.Transparent;
	}

	// Native ComboBox owns its popup keyboard semantics. Track the open
	// popup explicitly because its visual root is separate from the grid.
	private void BindGridDropDown(ComboBox box, InstrumentToneGridSelection.Cell cell)
	{
		box.DropDownOpened += (_, _) =>
		{
			if (_ended || _replaying
				|| InstrumentToneGridSelection.RowPosition(_projectedRows, cell.ToneIndex) < 0)
				return;
			_openGridDropDown = box;
			// Opening via mouse, keyboard or a popup focus transition is
			// edit activation, never a fresh ordinary row selection.
			_selection.PrepareEdit(cell, _projectedRows);
			_shiftPointerAnchor = null;
			_shiftPointerTarget = null;
			RefreshSelectionVisuals();
			// Avalonia attempts item focus during Popup.Opened, sometimes
			// before its selected container has been realized. Retry after
			// layout; do not substitute grid arrow handling for popup input.
			Dispatcher.UIThread.Post(() =>
			{
				if (!ReferenceEquals(_openGridDropDown, box) || !box.IsDropDownOpen)
					return;
				int index = box.SelectedIndex >= 0 ? box.SelectedIndex : 0;
				if (index >= box.ItemCount) return;
				box.ScrollIntoView(index);
				if (box.ContainerFromIndex(index) is Control item)
					item.Focus(NavigationMethod.Directional);
				else
					box.Focus();
			}, DispatcherPriority.Loaded);
		};
		box.DropDownClosed += (_, _) =>
		{
			if (!ReferenceEquals(_openGridDropDown, box)) return;
			_openGridDropDown = null;
			int? refresh = _deferredBatchRefresh;
			_deferredBatchRefresh = null;
			Dispatcher.UIThread.Post(() =>
			{
				if (GridDropDownOpen || TopLevel.GetTopLevel(box) is not { } top)
					return;
				var focused = top.FocusManager?.GetFocusedElement();
				// Do not steal focus from an outside control clicked to
				// dismiss the popup.
				if (_selection.Focused == cell && (focused is null
					|| _rows.IsKeyboardFocusWithin || focused is ComboBoxItem))
				{
					// Return to the actual popup owner, not the first
					// control in its shared cell (Fade precedes NNA).
					if (!box.Focus()) FocusSelectedCell(cell, cell.Column == 5);
				}
				if (refresh.HasValue)
					RefreshRows(refresh);
			}, DispatcherPriority.Loaded);
		};
		box.DetachedFromVisualTree += (_, _) =>
		{
			if (ReferenceEquals(_openGridDropDown, box))
			{
				_openGridDropDown = null;
				_deferredBatchRefresh = null;
			}
		};
	}

	private bool ToneNnaFocused => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual visual
		&& new[] { visual }.Concat(visual.GetVisualAncestors()).OfType<ComboBox>().Any(box =>
			box.GetVisualAncestors().OfType<Border>().Any(border =>
				border.Tag is InstrumentToneGridSelection.Cell { Column: 5 }));

	private static Control PreferredFocusControl(Border cell, bool preferNna = false)
	{
		if (preferNna && cell.Tag is InstrumentToneGridSelection.Cell { Column: 5 }
			&& cell.Child is StackPanel nnaPanel
			&& nnaPanel.Children.OfType<ComboBox>().FirstOrDefault() is ComboBox nna)
			return nna;
		if (cell.Child is TextBox or ComboBox or Button)
			return (Control)cell.Child;
		if (cell.Child is StackPanel panel)
			return panel.Children.OfType<Control>()
				.FirstOrDefault(control => control.Focusable && control.IsVisible)
				?? cell;
		return cell;
	}

	private bool FocusSelectedCell(InstrumentToneGridSelection.Cell cell, bool preferNna = false)
	{
		if (_visibleCells.TryGetValue(cell, out var reference)
			&& reference.TryGetTarget(out Border? target))
		{
			if (TopLevel.GetTopLevel(target) is null) return false;
			bool wasMoving = _movingGridFocus;
			_movingGridFocus = true;
			try
			{
				return PreferredFocusControl(target, preferNna).Focus() || target.Focus();
			}
			finally { _movingGridFocus = wasMoving; }
		}
		return false;
	}

	internal bool HandleGridNavigation(KeyEventArgs e)
	{
		bool rowBoundary = e.Key is Key.Home or Key.End
			&& (e.KeyModifiers & KeyModifiers.Control) != 0;
		bool focusOnly = e.KeyModifiers == KeyModifiers.Control
			&& e.Key is Key.Up or Key.Down or Key.Left or Key.Right;
		if (GridDropDownOpen
			|| (e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) != 0
			|| ((e.KeyModifiers & KeyModifiers.Control) != 0 && !rowBoundary && !focusOnly)
			|| _projectedRows.Length == 0)
			return false;

		var source = e.Source as Visual;
		var route = source is null ? Array.Empty<Visual>()
			: new[] { source }.Concat(source.GetVisualAncestors()).ToArray();
		if (route.OfType<ComboBox>().Any(box => box.IsDropDownOpen))
			return false;
		var input = route.OfType<TextBox>().FirstOrDefault();
		var cellSurface = route.OfType<Border>()
			.FirstOrDefault(border => border.Tag is InstrumentToneGridSelection.Cell);
		// Native list selection is authoritative when focus is on the list
		// or row container, not on a cell. A prior cell is not current focus.
		bool rowOnly = route.Contains(_rows) && cellSurface is null
			&& _pendingGridCell is null;
		InstrumentToneGridSelection.Cell? current =
			cellSurface?.Tag is InstrumentToneGridSelection.Cell actual ? actual
			: rowOnly ? null : _pendingGridCell ?? _selection.Focused;
		int position = current is { } cell
			? InstrumentToneGridSelection.RowPosition(_projectedRows, cell.ToneIndex)
			: _rows.SelectedIndex;
		if (position < 0 || position >= _projectedRows.Length)
			position = 0;
		int column = current?.Column ?? 0;
		bool rowOnlyVertical = rowOnly && !focusOnly && e.Key is Key.Up or Key.Down;
		int rowDelta = 0, columnDelta = 0;
		if (rowBoundary)
		{
			int boundary = e.Key == Key.Home ? 0 : _projectedRows.Length - 1;
			if (rowOnly || current is null)
			{
				// A virtualized container may disappear during ScrollIntoView.
				// Keep focus on the stable list, never on a recycled row.
				if (_rows.IsKeyboardFocusWithin)
					_rows.Focus();
				_selection.BeginAt(new(_projectedRows[boundary].Index, 0), _projectedRows);
				_rows.SelectedIndex = boundary;
				_rows.ScrollIntoView(boundary);
				RefreshSelectionVisuals();
				Dispatcher.UIThread.Post(() =>
				{
					if (_rows.IsKeyboardFocusWithin && _rows.SelectedIndex == boundary)
						(_rows.ContainerFromIndex(boundary) as Control ?? _rows)
							.Focus(NavigationMethod.Directional);
				}, DispatcherPriority.Loaded);
				return true;
			}
			rowDelta = boundary - position;
		}
		else
		{
			switch (e.Key)
			{
				case Key.Home: columnDelta = -column; break;
				case Key.End: columnDelta = InstrumentToneGridSelection.ColumnCount - 1 - column; break;
				case Key.Left: columnDelta = current is null ? -column : -1; break;
				case Key.Right: columnDelta = current is null
					? InstrumentToneGridSelection.ColumnCount - 1 - column : 1; break;
				case Key.Up: rowDelta = -1; break;
				case Key.Down: rowDelta = 1; break;
				default: return false;
			}
		}
		// Only ordinary horizontal arrows respect caret boundaries. Home/End
		// are explicitly reserved for grid navigation in this editor.
		if (!focusOnly && input is not null && e.Key is Key.Left or Key.Right
			&& !InstrumentToneGridSelection.CanTransferTextBoundary(
				input.CaretIndex, input.Text?.Length ?? 0,
				input.SelectionStart != input.SelectionEnd, columnDelta))
			return false;
		// Fade and NNA share the row-selection identity of column 5,
		// but are separate focus stops. Respect text caret boundaries above.
		bool onNna = column == 5 && route.OfType<ComboBox>().Any();
		bool preferNna = column == 5 && rowDelta != 0 && onNna;
		if (current is not null && column == 5 && e.Key is Key.Left or Key.Right)
		{
			if (columnDelta == 1 && !onNna)
			{
				columnDelta = 0;
				preferNna = true;
			}
			else if (columnDelta == -1 && onNna)
				columnDelta = 0;
		}
		else if (e.Key == Key.Left && column + columnDelta == 5)
			preferNna = true;
		int nextRow = position + rowDelta, nextColumn = column + columnDelta;
		if ((uint)nextRow >= (uint)_projectedRows.Length
			|| (uint)nextColumn >= InstrumentToneGridSelection.ColumnCount)
			return false;
		var next = new InstrumentToneGridSelection.Cell(
			_projectedRows[nextRow].Index, nextColumn);

		_movingGridFocus = true;
		try
		{
			// Park focus before changing the selection/scroll position:
			// Ctrl+Home/End can recycle the focused row synchronously.
			// A deferred focus request alone is too late in that case.
			if (rowDelta != 0 && _rows.IsKeyboardFocusWithin)
				_rows.Focus();
			if (focusOnly)
				_selection.FocusOnly(next, _projectedRows);
			else if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
			{
				if (rowDelta != 0)
				{
					if (_selection.Anchor is null)
						_selection.BeginAt(new(_projectedRows[position].Index, column), _projectedRows);
					_selection.Extend(next, _projectedRows);
				}
				else
					// Shift+Left/Right moves keyboard focus within the row;
					// selection is row-only, so it must not collapse the
					// existing multi-row range or create a column range.
					_selection.Focus(next, _projectedRows);
			}
			else
				_selection.BeginAt(next, _projectedRows);
			int destination = InstrumentToneGridSelection.RowPosition(
				_projectedRows, next.ToneIndex);
			// Selecting the projected item requests its realization in the
			// virtualizing ListBox. If not realized yet, focus after layout.
			_rows.SelectedItem = _projectedRows[destination];
			_rows.ScrollIntoView(destination);
			RefreshSelectionVisuals();
			if (rowOnlyVertical)
			{
				// Stay in native row-only mode. The semantic range is
				// nevertheless updated by the same arrow gesture.
				_pendingGridCell = null;
				if (_rows.ContainerFromIndex(destination) is Control row)
					row.Focus(NavigationMethod.Directional);
				else
					_rows.Focus();
			}
			else
			{
				// Nearby cells are usually already realized; avoid a
				// dispatcher round trip. If realization is pending, a
				// repeated key must still act on the pending logical cell.
				_pendingGridCell = next;
				if (FocusSelectedCell(next, preferNna))
					_pendingGridCell = null;
				else
					Dispatcher.UIThread.Post(() =>
					{
						if (_pendingGridCell != next) return;
						_pendingGridCell = null;
						if (_selection.Focused == next && _rows.IsKeyboardFocusWithin)
							FocusSelectedCell(next, preferNna);
					}, DispatcherPriority.Loaded);
			}
		}
		finally
		{
			_movingGridFocus = false;
		}
		return true;
	}

	internal ComboBox BuildSourceBox(ObjectId? selectedId)
	{
		List<SourceChoice> options =
			[new SourceChoice(null, "")];
		options.AddRange(_sources.Select(x =>
			new SourceChoice(x.Id, x.DisplayName)));
		if (selectedId is ObjectId id && !id.IsNone
			&& !options.Any(x => x.Id == id))
		{
			options.Insert(1, new SourceChoice(id, $"⚠ Missing <{id.Value}>"));
		}
		return CompactRowComboBox(new ComboBox
		{
			Width = 186,
			ItemsSource = options,
			SelectedItem = options.FirstOrDefault(x => x.Id == selectedId)
				?? options[0],
			// ItemTemplate is used both in the popup and for the selected
			// item when the dropdown is closed. Never colour the whole row.
			ItemTemplate = new FuncDataTemplate<SourceChoice>((choice, _) =>
			{
				if (choice is null)
					return null;
				Color? colour = null;
				if (choice.Id is ObjectId objectId
					&& _workspace.Document.TryGet(
						objectId, out SongObject? songObject))
					colour = SongObjectTypePalette.ForObject(songObject);
				return SongObjectTypeNameLabel.Create(
					choice.Name, colour, compact: true);
			}),
		});
	}

	private ComboBox BuildEnvelopeBox(ObjectId? selectedId)
	{
		List<EnvelopeChoice> options = [new EnvelopeChoice(null, "")];
		options.AddRange(_envelopes);
		if (selectedId is ObjectId id && !id.IsNone
			&& !options.Any(x => x.Id == id))
			options.Insert(1, new EnvelopeChoice(id,
				$"⚠ Missing <{id.Value}>"));
		return CompactRowComboBox(new ComboBox
		{
			Width = 135,
			ItemsSource = options,
			SelectedItem = options.FirstOrDefault(x => x.Id == selectedId)
				?? options[0],
		});
	}

	private ComboBox BuildFilterBox(ObjectId? selectedId)
	{
		List<FilterChoice> options = [new FilterChoice(null, "(None)")];
		options.AddRange(_filters);
		if (selectedId is ObjectId id && !id.IsNone
			&& !options.Any(x => x.Id == id))
			options.Insert(1, new FilterChoice(id, $"⚠ Missing <{id.Value}>"));
		return CompactRowComboBox(new ComboBox
		{
			Width = 196,
			ItemsSource = options,
			SelectedItem = options.FirstOrDefault(x => x.Id == selectedId)
				?? options[0],
		});
	}

	/// <summary>
	/// Compact only the projected tone-row editors. These are minimum-free,
	/// content-sized controls with reduced *internal* vertical padding;
	/// they never use a forced Height, so localized text, focus rings and
	/// native templates retain their requested size.
	/// </summary>
	private static TextBox CompactRowTextBox(TextBox control)
	{
		control.MinHeight = 0;
		control.Padding = new Thickness(4, 1);
		return control;
	}

	private static ComboBox CompactRowComboBox(ComboBox control)
	{
		control.MinHeight = 0;
		control.Padding = new Thickness(4, 1);
		return control;
	}

	private static Button CompactRowButton(Button control)
	{
		control.MinHeight = 0;
		control.Padding = new Thickness(4, 1);
		return control;
	}

	private static TextBox NumberBox(double x) => new()
	{
		Text = x.ToString(CultureInfo.CurrentCulture),
		Width = 88,
	};
	private static TextBox NumberBox(int x) => new()
	{
		Text = x.ToString(CultureInfo.CurrentCulture),
		Width = 70,
	};
	private static TextBlock Label(string text) => new()
	{
		Text = text,
		Margin = new Thickness(4, 0),
		VerticalAlignment = VerticalAlignment.Center,
	};

	private static void At(Grid grid, Control control, int column)
	{
		Grid.SetColumn(control, column);
		grid.Children.Add(control);
	}

	internal sealed record SourceChoice(ObjectId? Id, string Name)
	{
		public override string ToString() => Name;
	}
	internal sealed record FilterChoice(ObjectId? Id, string Name)
	{
		public override string ToString() => Name;
	}
	internal sealed record EnvelopeChoice(ObjectId? Id, string Name)
	{
		public override string ToString() => Name;
	}
}
