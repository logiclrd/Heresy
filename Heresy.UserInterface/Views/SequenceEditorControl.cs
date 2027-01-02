using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

using Heresy.Playback;
using Heresy.Core.Objects;
using Heresy.Core.Sequences;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Main-workspace editor for a data-driven sequence. Sequence entries remain
/// stable ObjectId references; this view only projects names and editing controls.
/// </summary>
public sealed class SequenceEditorControl : UserControl, IEditorHistoryCommands
{
	private readonly DocumentWorkspace _workspace;
	private readonly DataSequenceDefinition _sequence;
	private readonly Action _close;
	private readonly Action<string> _changed;
	private readonly Action<int, ObjectId> _openPattern;
	internal readonly StackPanel _rows = new() { Spacing = 4 };
	internal readonly ScrollViewer _scroll = new()
	{
		HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
		VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
		Margin = new Thickness(10, 0),
	};
	private readonly Dictionary<int, Border> _entryRows = [];
	internal IReadOnlyDictionary<int, Border> EntryRowsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<int, Border>(_entryRows);
	private sealed record EntryFields(ComboBox Replacement, TextBox StartRow,
		TextBlock Current, Button Open, Button Apply);
	private readonly Dictionary<int, EntryFields> _entryFields = [];
	internal readonly Button _applyAll = new() { Content = "Apply All", IsEnabled = false,
		HorizontalAlignment = HorizontalAlignment.Left };
	private bool _refreshingRows;
	private readonly IBrush _playbackHighlightBrush;
	private int? _playingOrder;
	private bool _followScrollPosted;
	private readonly TextBlock _rootStatus = new();
	internal readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
	private readonly ComboBox _addPattern;
	internal readonly TextBox _addStartRow =
		new()
		{
			Text = "0",
			Width = 70,
		};

	private SequencePatternOption[] _patterns;
	private readonly SongDocument _sessionDocument;
	private EditorHistorySession<SequenceHistoryState>? _history;
	private bool _historyEnded;
	private int _historyOrder = -1;
	internal readonly Button _setRoot = new() { Content = "Set as Song Root" };

	private sealed record SequenceHistoryState(ObjectId Root, SequenceEntry[] Entries, int Order);
	private sealed class SequenceHistoryComparer : IEqualityComparer<SequenceHistoryState>
	{
		public bool Equals(SequenceHistoryState? a, SequenceHistoryState? b)
			=> ReferenceEquals(a, b) || (a is not null && b is not null
				&& a.Root == b.Root && a.Entries.SequenceEqual(b.Entries));
		public int GetHashCode(SequenceHistoryState state) => state.Root.GetHashCode();
	}

	public SequenceEditorControl(
		DocumentWorkspace workspace,
		DataSequenceDefinition sequence,
		Action close,
		Action<string> changed,
		Action<int, ObjectId> openPattern,
		UserInterfaceConfiguration? configuration = null)
	{
		_workspace = workspace
			?? throw new ArgumentNullException(nameof(workspace));
		_sessionDocument = _workspace.Document;
		_sequence = sequence
			?? throw new ArgumentNullException(nameof(sequence));
		_close = close
			?? throw new ArgumentNullException(nameof(close));
		_changed = changed
			?? throw new ArgumentNullException(nameof(changed));
		_openPattern = openPattern
			?? throw new ArgumentNullException(nameof(openPattern));
		_playbackHighlightBrush = new SolidColorBrush(
			(configuration ?? new UserInterfaceConfiguration())
				.PatternPlaybackRowHighlight);

		_patterns = SequencePatternCatalog.GetPatterns(_workspace.Document);
		_addPattern =
			new ComboBox
			{
				ItemsSource = _patterns,
				SelectedIndex = _patterns.Length == 0 ? -1 : 0,
				Width = 260,
			};

		_applyAll.Click += (_, _) => ApplyAll();
		Content = BuildContent();
		RefreshRows();
		AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, RoutingStrategies.Tunnel);
	}

	// Initialize when first used, after any preceding editor's leave/commit
	// guard has run. A newly opened control always has an independent cursor.
	private EditorHistorySession<SequenceHistoryState> History
	{
		get
		{
			if (_historyEnded) throw new InvalidOperationException("This Sequence editor session has ended.");
			VerifyTarget();
			return _history ??= new(CaptureHistory, RestoreHistory,
				DispatcherEditorHistoryScheduler.Schedule, error => _message.Text = error.Message,
				new SequenceHistoryComparer(),
				new EditorHistoryRevisionGuard<(SongDocument Document, uint Revision)>(
					() => (_workspace.Document, _workspace.Document.DocumentRevision)));
		}
	}

	private void VerifyTarget()
	{
		if (!ReferenceEquals(_workspace.Document, _sessionDocument)
			|| !_sessionDocument.TryGet(_sequence.Id, out SongObject? current)
			|| !ReferenceEquals(current, _sequence))
			throw new InvalidOperationException("The Sequence editor's target is no longer current.");
	}

	private SequenceHistoryState CaptureHistory()
	{
		VerifyTarget();
		return new(_sessionDocument.RootSequenceId, _sequence.Entries.ToArray(), _historyOrder);
	}

	private void RestoreHistory(SequenceHistoryState state)
	{
		VerifyTarget();
		// Historical entries may refer to missing Patterns: preserve them
		// verbatim rather than re-running the insert/replace validator.
		_sequence.Entries.EnsureCapacity(state.Entries.Length);
		_sequence.Entries.Clear();
		_sequence.Entries.AddRange(state.Entries);
		_sessionDocument.RootSequenceId = state.Root;
		_historyOrder = state.Order;
		_sessionDocument.MarkChanged(affectsAudio: true);
	}

	private bool EditHistory(int beforeOrder, int afterOrder, Action edit)
	{
		try
		{
			_historyOrder = beforeOrder;
			return History.Edit(EditorEditBoundary.Discrete, () =>
			{
				uint before = _sessionDocument.DocumentRevision;
				edit();
				_historyOrder = afterOrder;
				return _sessionDocument.DocumentRevision != before;
			});
		}
		catch (Exception error) { _message.Text = error.Message; return false; }
	}

	public event EventHandler? HistoryStateChanged;
	public bool CanUndo => !_historyEnded && !_applyAll.IsEnabled && _history?.CanUndo == true;
	public bool CanRedo => !_historyEnded && !_applyAll.IsEnabled && _history?.CanRedo == true;

	private void NotifyHistoryStateChanged() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

	// Rebuilding a row removes the focused control. Give keyboard input a
	// surviving target rather than leaving it on a detached row or menu.
	internal void FocusHistoryTarget() => FocusHistoryTarget(null);

	private void FocusHistoryTarget(IReadOnlyDictionary<int, string?>? previousText)
	{
		if (_historyOrder >= 0 && _entryFields.Count != 0)
		{
			int order = Math.Min(_historyOrder, _entryFields.Count - 1);
			TextBox field = _entryFields[order].StartRow;
			field.Focus();
			_entryRows[order].BringIntoView();
			if (previousText is not null)
			{
				previousText.TryGetValue(order, out string? oldText);
				HistoryTextBoxCaret.MoveToEndIfChanged(field, oldText);
			}
		}
		else if (_historyOrder == -1 && _setRoot.IsEnabled)
			_setRoot.Focus();
		else
			_addPattern.Focus();
	}

	private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled) return;
		bool undo = ApplicationShortcutKeys.IsUndo(e);
		bool redo = ApplicationShortcutKeys.IsRedo(e);
		if (!undo && !redo) return;
		// Consume even at the local history boundary: no TextBox or song-level fallback.
		e.Handled = true;
		ReplayHistory(redo);
	}

	public void ReplayHistory(bool redo)
	{
		try
		{
			if (_historyEnded || _history is null) return;
			// Do not silently destroy staged row inputs when rebuilding the rows.
			if (_entryFields.Any(pair => IsDirty(pair.Key, pair.Value)))
			{
				_message.Text = "Apply or revert pending row inputs before using Sequence Undo/Redo.";
				return;
			}
			// Rows are rebuilt on replay; compare text by logical order,
			// not by the identity of the discarded TextBox instances.
			var previousText = _entryFields.ToDictionary(pair => pair.Key, pair => pair.Value.StartRow.Text);
			if (!(redo ? History.TryRedo() : History.TryUndo())) return;
			_playingOrder = null;
			RefreshRows();
			RefreshRootStatus(_setRoot);
			FocusHistoryTarget(previousText);
			string message = redo ? "Redid Sequence edit" : "Undid Sequence edit";
			_message.Text = message;
			_changed(message);
		}
		catch (Exception error) { _message.Text = error.Message; }
		finally { NotifyHistoryStateChanged(); }
	}

	internal void EndHistorySession()
	{
		_historyEnded = true;
		_history?.Dispose();
		_history = null;
	}

	public ObjectId SequenceId => _sequence.Id;
	public string SequenceName => _sequence.Name;

	/// <summary>
	/// The transport reports the actual playing Sequence order, not just
	/// the Pattern ID (which can occur in several orders). A standalone
	/// Pattern audition or a different Sequence clears this indicator.
	/// </summary>
	private long _presentationTimelineId;

	internal void SetPlaybackPresentation(PlaybackPatternPosition? position, long timelineId)
	{
		bool changedTimeline = _presentationTimelineId != timelineId;
		_presentationTimelineId = timelineId;
		SetPlaybackPositionCore(position, changedTimeline);
	}

	public void SetPlaybackPosition(PlaybackPatternPosition? position)
		=> SetPlaybackPositionCore(position, changedTimeline: false);

	private void SetPlaybackPositionCore(PlaybackPatternPosition? position, bool changedTimeline)
	{
		if (_historyEnded) return;
		int? order = null;
		if (position is not null
			&& position.SequenceId == _sequence.Id
			&& position.SequenceEntryIndex is int index
			&& (uint)index < (uint)_sequence.Entries.Count
			&& _sequence.Entries[index].PatternId == position.PatternId)
			order = index;

		if (_playingOrder == order && !changedTimeline)
			return;
		_playingOrder = order;
		UpdatePlaybackHighlight();
		RequestPlaybackFollow();
	}

	private void UpdatePlaybackHighlight()
	{
		foreach ((int index, Border row) in _entryRows)
			row.Background = _playingOrder == index
				? _playbackHighlightBrush : Brushes.Transparent;
	}

	private void RequestPlaybackFollow()
	{
		if (_playingOrder is null || _followScrollPosted)
			return;

		// Wait for resized/rebuilt rows to be measured, coalescing fast
		// position events. Keep horizontal scroll and editor focus intact.
		_followScrollPosted = true;
		Dispatcher.UIThread.Post(() =>
		{
			_followScrollPosted = false;
			if (_historyEnded || _playingOrder is not int order
				|| !_entryRows.TryGetValue(order, out Border? row)
				|| _scroll.Viewport.Height <= 0)
				return;

			Point? location = row.TranslatePoint(
				new Point(row.Bounds.Width / 2, row.Bounds.Height / 2),
				_rows);
			if (location is null)
				return;

			double maxOffset = Math.Max(0,
				_scroll.Extent.Height - _scroll.Viewport.Height);
			double target = Math.Clamp(
				location.Value.Y - _scroll.Viewport.Height / 2,
				0, maxOffset);
			if (Math.Abs(target - _scroll.Offset.Y) > 0.5)
				_scroll.Offset = new Vector(_scroll.Offset.X, target);
		}, DispatcherPriority.Loaded);
	}

	private Control BuildContent()
	{
		Button back =
			new()
			{
				Content = "← Document",
				MinWidth = 100,
			};
		EditorBackNavigation.Bind(this, back, _close);

		TextBlock title =
			new()
			{
				Text = _sequence.Name,
				FontSize = 20,
				FontWeight = FontWeight.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
			};

		Button setRoot = _setRoot;
		setRoot.Click += (_, _) =>
		{
			if (!EditHistory(-1, -1, () => SequenceDocumentEditor.SetRootSequence(_workspace, _sequence)))
				return;
			RefreshRootStatus(setRoot);
			FocusHistoryTarget();
			NotifyHistoryStateChanged();
			_changed($"Set {_sequence.Name} as song root sequence");
		};

		StackPanel rootControls =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 8,
				VerticalAlignment = VerticalAlignment.Center,
			};
		rootControls.Children.Add(_rootStatus);
		rootControls.Children.Add(setRoot);

		DockPanel header =
			new()
			{
				Margin = new Thickness(10, 8),
			};
		DockPanel.SetDock(back, Dock.Left);
		DockPanel.SetDock(rootControls, Dock.Right);
		header.Children.Add(back);
		header.Children.Add(rootControls);
		header.Children.Add(title);

		Button add =
			new()
			{
				Content = "Add Pattern",
			};
		add.Click += (_, _) => AddEntry();

		StackPanel addControls =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 6,
				Margin = new Thickness(10, 4),
				VerticalAlignment = VerticalAlignment.Center,
			};
		addControls.Children.Add(new TextBlock
		{
			Text = "Pattern",
			VerticalAlignment = VerticalAlignment.Center,
		});
		addControls.Children.Add(_addPattern);
		addControls.Children.Add(new TextBlock
		{
			Text = "Start row",
			VerticalAlignment = VerticalAlignment.Center,
		});
		addControls.Children.Add(_addStartRow);
		addControls.Children.Add(add);

		Grid headings = new()
		{
			Margin = new Thickness(10, 6, 10, 2),
		};
		ConfigureColumns(headings);
		AddHeading(headings, "Order", 0);
		AddHeading(headings, "Pattern", 1);
		AddHeading(headings, "Replace with", 2);
		AddHeading(headings, "Start row", 3);
		AddHeading(headings, "Actions", 4);

		_scroll.Content = _rows;

		Border messageBorder =
			new()
			{
				Padding = new Thickness(10, 5),
				Child = _message,
			};

		DockPanel root = new();
		DockPanel.SetDock(header, Dock.Top);
		DockPanel.SetDock(addControls, Dock.Top);
		DockPanel.SetDock(headings, Dock.Top);
		DockPanel.SetDock(messageBorder, Dock.Bottom);
		root.Children.Add(header);
		root.Children.Add(addControls);
		root.Children.Add(headings);
		root.Children.Add(messageBorder);
		root.Children.Add(_scroll);

		RefreshRootStatus(setRoot);
		return root;
	}

	internal void RefreshRows()
	{
		_patterns = SequencePatternCatalog.GetPatterns(_workspace.Document);
		_addPattern.ItemsSource = _patterns;
		if (_addPattern.SelectedItem is SequencePatternOption selected
			&& !_patterns.Any(option => option.Id == selected.Id))
		{
			_addPattern.SelectedIndex = _patterns.Length == 0 ? -1 : 0;
		}
		else if (_addPattern.SelectedIndex < 0 && _patterns.Length != 0)
		{
			_addPattern.SelectedIndex = 0;
		}

		_refreshingRows = true;
		if (_applyAll.Parent is Grid previousFooter)
			previousFooter.Children.Remove(_applyAll);
		_rows.Children.Clear();
		_entryRows.Clear();
		_entryFields.Clear();
		for (int index = 0; index < _sequence.Entries.Count; index++)
			_rows.Children.Add(BuildEntryRow(index));
		UpdatePlaybackHighlight();
		RequestPlaybackFollow();

		if (_sequence.Entries.Count == 0)
		{
			_rows.Children.Add(
				new TextBlock
				{
					Text = "This sequence has no pattern entries yet.",
					Margin = new Thickness(5, 10),
				});
		}

		// This is a real trailing layout row, not a docked footer.
		// It never consumes a sequence order or receives playback highlighting.
		Grid footer = new() { MinHeight = 36 };
		ConfigureColumns(footer);
		AddAt(footer, _applyAll, 4);
		_rows.Children.Add(footer);
		_refreshingRows = false;
		RefreshApplyAll();
	}

	private Control BuildEntryRow(int index)
	{
		SequenceEntryViewModel view =
			SequenceEntryViewModel.Create(
				_workspace.Document,
				_sequence,
				index);

		TextBlock order =
			new()
			{
				Text = index.ToString("D2", CultureInfo.InvariantCulture),
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(4),
			};

		TextBlock current =
			new()
			{
				Text = view.PatternText,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
				Margin = new Thickness(4),
			};

		ComboBox replacement =
			new()
			{
				ItemsSource = _patterns,
				Width = 230,
			};
		replacement.SelectedItem =
			_patterns.FirstOrDefault(option => option.Id == view.PatternId);

		TextBox startRow =
			new()
			{
				Text = view.StartRow.ToString(CultureInfo.CurrentCulture),
				Width = 70,
			};

		Button apply = new() { Content = "Apply", IsEnabled = false };
		FocusScopedDefaultButton.Bind(apply, replacement, startRow);

		Button open = new()
		{
			Content = "Open",
			IsEnabled = !view.IsMissing,
		};
		open.Click += (_, _) => _openPattern(index, _sequence.Entries[index].PatternId);
		EntryFields fields = new(replacement, startRow, current, open, apply);
		_entryFields[index] = fields;
		apply.Click += (_, _) => ApplyEntries([index]);
		replacement.SelectionChanged += (_, _) => RefreshDirty(index, fields);
		startRow.PropertyChanged += (_, e) =>
		{
			if (e.Property == TextBox.TextProperty) RefreshDirty(index, fields);
		};

		Button up = new()
		{
			Content = "↑",
			IsEnabled = index > 0,
			MinWidth = 36,
		};
		up.Click += (_, _) =>
			MoveEntry(index, index - 1);

		Button down = new()
		{
			Content = "↓",
			IsEnabled = index + 1 < _sequence.Entries.Count,
			MinWidth = 36,
		};
		down.Click += (_, _) =>
			MoveEntry(index, index + 1);

		Button remove = new() { Content = "Remove" };
		remove.Click += (_, _) =>
		{
			if (!EditHistory(index, index, () => SequenceDocumentEditor.RemoveEntry(_workspace, _sequence, index)))
				return;
			RefreshRows();
			FocusHistoryTarget();
			_changed($"Removed sequence order {index}");
		};

		StackPanel actions =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 4,
			};
		actions.Children.Add(apply);
		actions.Children.Add(open);
		actions.Children.Add(up);
		actions.Children.Add(down);
		actions.Children.Add(remove);

		Grid row = new()
		{
			MinHeight = 36,
		};
		ConfigureColumns(row);
		AddAt(row, order, 0);
		AddAt(row, current, 1);
		AddAt(row, replacement, 2);
		AddAt(row, startRow, 3);
		AddAt(row, actions, 4);

		Border wrapper = new()
		{
			BorderBrush = Brushes.Gray,
			BorderThickness = new Thickness(0, 0, 0, 1),
			Background = _playingOrder == index
				? _playbackHighlightBrush : Brushes.Transparent,
			Child = row,
		};
		_entryRows[index] = wrapper;
		return wrapper;
	}

	private void AddEntry()
	{
		if (_addPattern.SelectedItem is not SequencePatternOption pattern)
		{
			_message.Text =
				"Create a pattern before adding sequence entries.";
			return;
		}

		if (!TryParseStartRow(_addStartRow, out int startRow))
			return;

		int index = _sequence.Entries.Count;
		if (!EditHistory(-2, index, () => SequenceDocumentEditor.InsertEntry(
			_workspace, _sequence, index, pattern.Id, startRow))) return;
		RefreshRows();
		FocusHistoryTarget();
		_changed($"Added {pattern.Name} to {_sequence.Name}");
	}

	private ObjectId PendingPattern(int index, EntryFields fields)
		=> fields.Replacement.SelectedItem is SequencePatternOption option
			? option.Id : _sequence.Entries[index].PatternId;

	private bool IsDirty(int index, EntryFields fields)
	{
		SequenceEntry accepted = _sequence.Entries[index];
		return PendingPattern(index, fields) != accepted.PatternId
			|| fields.StartRow.Text != accepted.StartRow.ToString(CultureInfo.CurrentCulture);
	}

	private void RefreshDirty(int index, EntryFields fields)
	{
		if (_refreshingRows || !_entryFields.TryGetValue(index, out var live)
			|| !ReferenceEquals(live, fields)) return;
		fields.Apply.IsEnabled = IsDirty(index, fields);
		RefreshApplyAll();
	}

	private void RefreshApplyAll()
	{
		_applyAll.IsEnabled = _entryFields.Values.Any(row => row.Apply.IsEnabled);
		NotifyHistoryStateChanged();
	}

	private void ApplyAll()
		=> ApplyEntries(_entryFields.Where(pair => pair.Value.Apply.IsEnabled)
			.Select(pair => pair.Key).OrderBy(index => index).ToArray());

	private void ApplyEntries(IReadOnlyList<int> indices)
	{
		List<(int Index, SequenceEntry Entry)> requested = [];
		foreach (int index in indices)
		{
			EntryFields fields = _entryFields[index];
			if (!IsDirty(index, fields)) continue;
			if (!TryParseStartRow(fields.StartRow, out int startRow))
			{
				_message.Text = $"Order {index:D2}: Start row must be a non-negative integer.";
				fields.StartRow.Focus();
				return;
			}
			requested.Add((index, new SequenceEntry(PendingPattern(index, fields), startRow)));
		}
		if (requested.Count == 0) return;

		try
		{
			// Apply All is one atomic local step. A formatting-only normalization
			// is allowed to refresh inputs but creates no history entry.
			if (!EditHistory(requested[0].Index, requested[0].Index,
				() => SequenceDocumentEditor.UpdateEntries(_workspace, _sequence, requested))
				&& requested.Any(item => _sequence.Entries[item.Index] != item.Entry)) return;
			foreach (var (index, _) in requested)
			{
				EntryFields fields = _entryFields[index];
				var view = SequenceEntryViewModel.Create(_workspace.Document, _sequence, index);
				fields.Current.Text = view.PatternText;
				fields.Open.IsEnabled = !view.IsMissing;
				TextBox input = fields.StartRow;
				string normalized = view.StartRow.ToString(CultureInfo.CurrentCulture);
				if (input.Text != normalized)
				{
					int caret = input.CaretIndex, start = input.SelectionStart, end = input.SelectionEnd;
					input.Text = normalized;
					input.CaretIndex = Math.Min(caret, normalized.Length);
					input.SelectionStart = Math.Min(start, normalized.Length);
					input.SelectionEnd = Math.Min(end, normalized.Length);
				}
				RefreshDirty(index, fields);
			}
			string message = requested.Count == 1
				? $"Updated sequence order {requested[0].Index}"
				: $"Updated {requested.Count} sequence orders";
			_message.Text = message;
			_changed(message);
		}
		catch (Exception ex) { _message.Text = ex.Message; }
	}

	private void MoveEntry(int fromIndex, int toIndex)
	{
		if (!EditHistory(fromIndex, toIndex, () => SequenceDocumentEditor.MoveEntry(
			_workspace, _sequence, fromIndex, toIndex))) return;
		RefreshRows();
		FocusHistoryTarget();
		_changed($"Moved sequence order {fromIndex} to {toIndex}");
	}

	private bool TryParseStartRow(TextBox box, out int startRow)
	{
		if (!int.TryParse(
			box.Text,
			NumberStyles.Integer,
			CultureInfo.CurrentCulture,
			out startRow)
			|| startRow < 0)
		{
			_message.Text =
				"Start row must be a non-negative integer.";
			return false;
		}

		return true;
	}

	private void RefreshRootStatus(Button setRoot)
	{
		bool isRoot =
			_workspace.Document.RootSequenceId == _sequence.Id;
		_rootStatus.Text =
			isRoot ? "● Song root" : "○ Not song root";
		setRoot.IsEnabled = !isRoot;
	}

	private static void ConfigureColumns(Grid grid)
	{
		grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(58)));
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
		grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(240)));
		grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(90)));
		grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(260)));
	}

	private static void AddHeading(
		Grid grid,
		string text,
		int column)
	{
		AddAt(
			grid,
			new TextBlock
			{
				Text = text,
				FontWeight = FontWeight.SemiBold,
				Margin = new Thickness(4),
			},
			column);
	}

	private static void AddAt(
		Grid grid,
		Control control,
		int column)
	{
		Grid.SetColumn(control, column);
		grid.Children.Add(control);
	}
}
