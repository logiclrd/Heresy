using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

using Heresy.Core.Filters;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Standalone editor of one reusable Filter definition. Stage edits are
/// draft-first; applying name, type and parameters is atomic, and changes
/// originating in another editor never overwrite a dirty draft.
/// </summary>
public sealed class FilterEditorControl : UserControl, IEditorHistoryCommands
{
	private readonly DocumentWorkspace _workspace;
	private readonly FilterDefinition _filter;
	private readonly Action _close;
	private readonly Action<string> _changed;
	internal readonly ListBox _stages = new() { MinWidth = 245, MinHeight = 220 };
	internal readonly TextBox _name = new() { MinWidth = 185 };
	internal readonly ComboBox _kind = new() { MinWidth = 275 };
	private readonly StackPanel _parameters = new() { Spacing = 6 };
	internal readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
	private readonly TextBlock _title;
	private readonly Dictionary<string, Control> _editors =
		new(StringComparer.OrdinalIgnoreCase);
	internal IReadOnlyDictionary<string, Control> EditorsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<string, Control>(_editors);
	private readonly Dictionary<string, string> _loadedTexts =
		new(StringComparer.OrdinalIgnoreCase);
	private FilterStageDefinition? _baseline;
	private FilterStageDefinition[] _loadedStages = [];
	private FilterKind _loadedKind;
	private string _loadedName = "";
	private bool _loading;
	private bool _checkingDocumentChange;
	private FocusScopedDefaultButton? _applyScope;
	private readonly SongDocument _document;
	private EditorHistorySession<HistoryEntry>? _history;
	private bool _ended, _ownMutation;
	private uint _ownedRevision;
	private int? _historyStage;
	private string? _historyField;
	private sealed record HistoryEntry(FilterDefinitionHistoryState State, int? Stage, string? Field);
	private sealed class HistoryComparer : IEqualityComparer<HistoryEntry>
	{
		public bool Equals(HistoryEntry? a, HistoryEntry? b)
			=> ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
		public int GetHashCode(HistoryEntry entry) => 0;
	}
	// A hosted editor has no independent cursor. The parent wraps the
	// actual mutation and supplies shared command availability.
	internal Func<int?, string?, Func<bool>, Func<int?>, bool>? HostedHistoryEdit { get; set; }
	internal Action<bool>? HostedHistoryReplay { get; set; }
	internal Func<bool>? HostedCanUndo { get; set; }
	internal Func<bool>? HostedCanRedo { get; set; }
	internal bool HasPendingHostedDraft => !_ended && HasUnsavedDraft();
	internal (int? Stage, string? Field, string? Text) CaptureHostedFocus()
	{
		string? field = FocusedField();
		return (_baseline?.StageId, field, (ResolveField(field) as TextBox)?.Text);
	}
	internal bool UndoHostedDraft()
	{
		if (!HasPendingHostedDraft) return false;
		ReplayLocalHistory(false);
		return true;
	}
	internal void ProjectHostedHistory(int? stage, string? field,
		(int? Stage, string? Field, string? Text) previous, bool redo)
	{
		RefreshStageList(stage);
		TopLevel.GetTopLevel(this)?.UpdateLayout();
		Control target = ResolveField(field) ?? _stages;
		target.Focus();
		if (target is TextBox box)
			HistoryTextBoxCaret.MoveToEndIfChanged(box,
				previous.Stage == _baseline?.StageId && previous.Field == field
					? previous.Text : null);
		_message.Text = redo ? "Redid Filter edit" : "Undid Filter edit";
		NotifyHistory();
	}

	public bool CanUndo => !_ended && (HostedCanUndo?.Invoke()
		?? (HasUnsavedDraft() || _history?.CanUndo == true));
	public bool CanRedo => !_ended && (HostedCanRedo?.Invoke()
		?? (!HasUnsavedDraft() && _history?.CanRedo == true));
	public event EventHandler? HistoryStateChanged;
	private void NotifyHistory() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

	private void VerifyTarget()
	{
		if (_ended || !ReferenceEquals(_workspace.Document, _document))
			throw new InvalidOperationException("The Filter history session is no longer current.");
		FilterDocumentEditor.ValidateAttached(_workspace, _filter);
	}

	private HistoryEntry Capture()
	{
		VerifyTarget();
		return new(FilterDefinitionHistoryState.Capture(_filter), _historyStage, _historyField);
	}

	private void Restore(HistoryEntry entry)
	{
		VerifyTarget();
		entry.State.Restore(_workspace, _filter);
		_ownedRevision = _document.DocumentRevision;
		_historyStage = entry.Stage;
		_historyField = entry.Field;
	}

	private string? FocusedField()
		=> _name.IsKeyboardFocusWithin ? "name"
			: _kind.IsKeyboardFocusWithin ? "kind"
			: _editors.FirstOrDefault(pair => pair.Value.IsKeyboardFocusWithin).Key is string key
				? "parameter:" + key : null;

	private Control? ResolveField(string? field)
		=> field == "name" ? _name : field == "kind" ? _kind
			: field is not null && field.StartsWith("parameter:", StringComparison.Ordinal)
				&& _editors.TryGetValue(field[10..], out Control? editor) ? editor : null;

	private bool EditHistory(Func<bool> mutation, Func<int?> selectedAfter,
		string? hostedChangedField = null)
	{
		VerifyTarget();
		_historyStage = _baseline?.StageId;
		_historyField = FocusedField();
		_ownMutation = true;
		try
		{
			if (HostedHistoryEdit is { } hosted)
				return hosted(_historyStage, hostedChangedField, mutation, selectedAfter);
			_history ??= new(Capture, Restore, DispatcherEditorHistoryScheduler.Schedule,
				error => _message.Text = error.Message, new HistoryComparer(),
				new EditorHistoryRevisionGuard<(SongDocument, uint)>(
					() => (_workspace.Document, _workspace.Document.DocumentRevision)));
			return _history.Edit(EditorEditBoundary.Discrete, () =>
			{
				bool changed = mutation();
				if (changed)
				{
					_historyStage = selectedAfter();
					_ownedRevision = _document.DocumentRevision;
				}
				return changed;
			});
		}
		finally { _ownMutation = false; NotifyHistory(); }
	}

	// A type selection rebuilds the parameter inputs and establishes
	// their draft defaults, but does not Apply the stage. Undo of a
	// changed focused textbox takes precedence over discarding the
	// enclosing draft, so the type and other draft fields survive.
	private bool TryUndoFocusedTextDraft(string? focused)
	{
		if (ResolveField(focused) is not TextBox text)
			return false;
		string loaded;
		if (focused == "name")
			loaded = _loadedName;
		else if (focused is not null && focused.StartsWith("parameter:", StringComparison.Ordinal)
			&& _loadedTexts.TryGetValue(focused[10..], out string? value))
			loaded = value;
		else
			return false;
		string? previous = text.Text;
		if (previous == loaded) return false;
		text.Text = loaded;
		text.Focus();
		HistoryTextBoxCaret.MoveToEndIfChanged(text, previous);
		_message.Text = "Unapplied Filter field restored.";
		return true;
	}

	public void ReplayHistory(bool redo)
	{
		if (_ended) return;
		if (HostedHistoryReplay is { } hosted) hosted(redo);
		else ReplayLocalHistory(redo);
	}

	private void ReplayLocalHistory(bool redo)
	{
		if (_ended) return;
		int? previousStage = _baseline?.StageId;
		string? focused = FocusedField();
		Dictionary<string, string?> previous = new(StringComparer.OrdinalIgnoreCase)
		{
			["name"] = _name.Text,
		};
		foreach (var pair in _editors)
			if (pair.Value is TextBox box) previous["parameter:" + pair.Key] = box.Text;
		try
		{
			VerifyTarget();
			if (HasUnsavedDraft())
			{
				if (redo) return;
				if (TryUndoFocusedTextDraft(focused)) return;
				// With no changed focused textbox, discard the remaining
				// unapplied stage draft without consuming authored history.
				RefreshStageList(previousStage);
				_message.Text = "Unapplied Filter stage draft restored.";
			}
			else
			{
				if (_history is null) return;
				_historyStage = previousStage;
				_historyField = focused;
				_ownMutation = true;
				if (!(redo ? _history.TryRedo() : _history.TryUndo())) return;
				RefreshStageList(_historyStage);
				_message.Text = redo ? "Redid Filter edit" : "Undid Filter edit";
				_changed(_message.Text);
			}
			string? target = previousStage == _baseline?.StageId && ResolveField(focused) is not null
				? focused : _historyField;
			Control? control = ResolveField(target);
			if (control is null) _stages.Focus();
			else
			{
				control.Focus();
				if (control is TextBox text)
				{
					string? old = null;
					if (previousStage == _baseline?.StageId && target is not null)
						previous.TryGetValue(target, out old);
					HistoryTextBoxCaret.MoveToEndIfChanged(text, old);
				}
			}
		}
		catch (Exception error) { _message.Text = error.Message; }
		finally { _ownMutation = false; NotifyHistory(); }
	}

	private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled) return;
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

	// Preserve explicit stage Apply; do not implicitly publish a partial
	// kind/parameter draft when saving or navigating away.
	internal bool CanLeaveWithCommittedStage()
	{
		if (!HasUnsavedDraft()) return true;
		_message.Text = "Apply or reload the unsaved Filter stage draft first.";
		return false;
	}

	public FilterEditorControl(
		DocumentWorkspace workspace, FilterDefinition filter,
		Action close, Action<string> changed)
	{
		_workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
		_filter = filter ?? throw new ArgumentNullException(nameof(filter));
		_close = close ?? throw new ArgumentNullException(nameof(close));
		_changed = changed ?? throw new ArgumentNullException(nameof(changed));
		FilterDocumentEditor.ValidateAttached(workspace, filter);
		_document = workspace.Document;
		_ownedRevision = _document.DocumentRevision;
		_name.PropertyChanged += (_, change) =>
		{
			if (change.Property == TextBox.TextProperty) NotifyHistory();
		};
		AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, RoutingStrategies.Tunnel);

		_title = new TextBlock
		{
			Text = filter.Name,
			FontSize = 20,
			FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center,
		};

		BuildFilterTypeMenu();
		_kind.SelectionChanged += (_, _) => OnKindChanged();
		_stages.SelectionChanged += (_, _) => OnStageSelected();
		AttachedToVisualTree += OnAttached;
		DetachedFromVisualTree += OnDetached;

		Content = BuildView();
		RefreshStageList(_filter.Stages[0].StageId);
	}

	private Control BuildView()
	{
		Button back = new() { Content = "← Document", MinWidth = 100 };
		EditorBackNavigation.Bind(this, back, () =>
		{
			if (CanLeaveWithCommittedStage()) _close();
		});
		DockPanel header = new() { Margin = new Thickness(12, 8) };
		DockPanel.SetDock(back, Dock.Left);
		header.Children.Add(back);
		header.Children.Add(_title);

		Button add = new() { Content = "+ Stage" };
		add.Click += (_, _) => AddStage();
		Button remove = new() { Content = "Remove stage" };
		remove.Click += (_, _) => RemoveStage();
		Button up = new() { Content = "↑" };
		up.Click += (_, _) => MoveStage(-1);
		Button down = new() { Content = "↓" };
		down.Click += (_, _) => MoveStage(1);
		StackPanel stageActions = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
		};
		stageActions.Children.Add(add);
		stageActions.Children.Add(remove);
		stageActions.Children.Add(up);
		stageActions.Children.Add(down);

		StackPanel left = new() { Spacing = 8, Margin = new Thickness(10) };
		left.Children.Add(new TextBlock
		{
			Text = "Serial stages (top to bottom)",
			FontWeight = FontWeight.SemiBold,
		});
		left.Children.Add(_stages);
		left.Children.Add(stageActions);
		left.Children.Add(new TextBlock
		{
			Text = "Stages are evaluated in this order. At least one stage is required.",
			TextWrapping = TextWrapping.Wrap,
		});

		StackPanel right = new() { Spacing = 9, Margin = new Thickness(14) };
		right.Children.Add(new TextBlock
		{
			Text = "Selected stage",
			FontWeight = FontWeight.SemiBold,
		});
		right.Children.Add(new TextBlock { Text = "Stage name" });
		right.Children.Add(_name);
		right.Children.Add(new TextBlock { Text = "Filter type" });
		right.Children.Add(_kind);
		right.Children.Add(new TextBlock
		{
			Text = "Stage defaults",
			FontWeight = FontWeight.SemiBold,
		});
		right.Children.Add(new TextBlock
		{
			Text = "Parameters here belong to the shared definition. "
				+ "Individual uses may override them independently. "
				+ "Structural settings are applied at configuration boundaries.",
			TextWrapping = TextWrapping.Wrap,
		});
		right.Children.Add(_parameters);

		Button apply = new() { Content = "Apply stage", MinWidth = 130 };
		apply.Click += (_, _) => ApplyDraft();
		_applyScope = FocusScopedDefaultButton.Bind(apply, _name, _kind);
		Button reload = new() { Content = "Reload shared stage" };
		reload.Click += (_, _) => ReloadStage();
		StackPanel actions = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8,
		};
		actions.Children.Add(apply);
		actions.Children.Add(reload);
		right.Children.Add(actions);

		Grid columns = new()
		{
			ColumnDefinitions = new ColumnDefinitions("Auto,*"),
		};
		Grid.SetColumn(left, 0);
		Grid.SetColumn(right, 1);
		columns.Children.Add(left);
		columns.Children.Add(right);

		ScrollViewer body = new()
		{
			Content = columns,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
		};
		DockPanel root = new();
		DockPanel.SetDock(header, Dock.Top);
		root.Children.Add(header);
		Border status = new()
		{
			Padding = new Thickness(10, 6),
			Child = _message,
		};
		DockPanel.SetDock(status, Dock.Bottom);
		root.Children.Add(status);
		root.Children.Add(body);
		return root;
	}

	private void BuildFilterTypeMenu()
	{
		foreach (FilterMenuItem descriptor in FilterCatalogue.MenuItems)
		{
			ComboBoxItem option = new()
			{
				Tag = descriptor.Kind,
				IsEnabled = descriptor.IsSelectable,
				Content = new TextBlock
				{
					Text = descriptor.Label,
					Margin = new Thickness(descriptor.Depth * 14, 0, 0, 0),
					FontWeight = descriptor.IsSelectable
						? FontWeight.Normal
						: FontWeight.SemiBold,
				},
			};
			_kind.Items.Add(option);
		}
	}

	private FilterKind? SelectedKind
		=> (_kind.SelectedItem as ComboBoxItem)?.Tag is FilterKind kind
			? kind
			: null;

	private void SelectKind(FilterKind kind)
	{
		foreach (ComboBoxItem option in _kind.Items.OfType<ComboBoxItem>())
			if (option.Tag is FilterKind candidate && candidate == kind)
			{
				_kind.SelectedItem = option;
				return;
			}
		throw new ArgumentOutOfRangeException(nameof(kind));
	}

	private void RefreshStageList(int? selectId)
	{
		_loading = true;
		try
		{
			ListBoxItem[] items = _filter.Stages
				.Select(stage => new ListBoxItem
				{
					Tag = stage.StageId,
					Content = $"{stage.Name} — {stage.Kind}",
				}).ToArray();
			_stages.ItemsSource = items;
			_stages.SelectedItem = items.FirstOrDefault(item =>
				item.Tag is int id && id == selectId) ?? items.FirstOrDefault();
		}
		finally { _loading = false; }
		LoadSelected();
	}

	private void OnStageSelected()
	{
		if (_loading)
			return;
		int? selectedId = (_stages.SelectedItem as ListBoxItem)?.Tag as int?;
		if (selectedId == _baseline?.StageId)
			return;
		if (HasUnsavedDraft())
		{
			_message.Text = "Apply or reload the unsaved stage draft before switching stages.";
			_loading = true;
			try
			{
				_stages.SelectedItem = _stages.Items
					.OfType<ListBoxItem>()
					.FirstOrDefault(item => item.Tag is int id
						&& id == _baseline!.StageId);
			}
			finally { _loading = false; }
			return;
		}
		LoadSelected();
	}

	private void LoadSelected()
	{
		int? id = (_stages.SelectedItem as ListBoxItem)?.Tag as int?;
		FilterStageDefinition? stage = id.HasValue
			? _filter.Stages.FirstOrDefault(item => item.StageId == id.Value)
			: null;
		_loading = true;
		try
		{
			_baseline = stage;
			_loadedStages = _filter.Stages.ToArray();
			_loadedName = stage?.Name ?? "";
			_name.Text = _loadedName;
			_loadedKind = stage?.Kind ?? FilterKind.OnePole;
			SelectKind(_loadedKind);
			BuildParameterFields(_loadedKind,
				stage?.DefaultParameters);
			_message.Text = "";
		}
		finally { _loading = false; NotifyHistory(); }
	}

	private void OnKindChanged()
	{
		if (_loading || SelectedKind is not FilterKind kind)
			return;
		BuildParameterFields(kind, null);
		NotifyHistory();
	}

	private void BuildParameterFields(
		FilterKind kind,
		IReadOnlyDictionary<string, FilterParameterValue>? values)
	{
		_applyScope?.SetFields(_name, _kind);
		_parameters.Children.Clear();
		_editors.Clear();
		_loadedTexts.Clear();
		foreach (FilterParameterDescriptor descriptor in
			FilterCatalogue.GetParameters(kind))
		{
			FilterParameterValue value = values is not null
				&& values.TryGetValue(descriptor.Name, out FilterParameterValue? configured)
				? configured
				: descriptor.DefaultValue;
			TextBlock label = new()
			{
				Text = descriptor.Name + (string.IsNullOrEmpty(descriptor.Units)
					? "" : $" ({descriptor.Units})")
					+ (descriptor.IsStructural ? " [structural]" : ""),
				MinWidth = 180,
				VerticalAlignment = VerticalAlignment.Center,
			};
			Control control;
			if (descriptor.Kind == FilterParameterValueKind.Choice)
			{
				ComboBox choices = new()
				{
					ItemsSource = descriptor.Choices,
					SelectedItem = value.ChoiceValue,
					MinWidth = 150,
				};
				control = choices;
				_loadedTexts[descriptor.Name] = value.ChoiceValue ?? "";
			}
			else
			{
				TextBox numeric = new()
				{
					Text = value.NumericValue.ToString("G17",
						CultureInfo.InvariantCulture),
					Width = 155,
				};
				ToolTip.SetTip(numeric,
					$"Range: {descriptor.Minimum:G17}–{descriptor.Maximum:G17}"
					+ (descriptor.IsInteger ? " (integer)" : "")
					+ (descriptor.IsOddOnly ? " (odd)" : ""));
				control = numeric;
				_loadedTexts[descriptor.Name] = numeric.Text ?? "";
			}
			if (control is TextBox input)
				input.PropertyChanged += (_, change) =>
				{
					if (change.Property == TextBox.TextProperty) NotifyHistory();
				};
			else if (control is ComboBox choice) choice.SelectionChanged += (_, _) => NotifyHistory();
			_editors.Add(descriptor.Name, control);
			StackPanel field = new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 6,
			};
			field.Children.Add(label);
			field.Children.Add(control);
			_parameters.Children.Add(field);
		}
		_applyScope?.SetFields(new Control[] { _name, _kind }.Concat(_editors.Values).ToArray());
	}

	private bool HasUnsavedDraft()
	{
		if (_baseline is null)
			return false;
		if (_name.Text != _loadedName || SelectedKind != _loadedKind)
			return true;
		foreach ((string name, Control editor) in _editors)
		{
			string current = editor switch
			{
				TextBox input => input.Text ?? "",
				ComboBox box => box.SelectedItem as string ?? "",
				_ => "",
			};
			if (!_loadedTexts.TryGetValue(name, out string? loaded)
				|| current != loaded)
				return true;
		}
		return false;
	}

	internal void ReloadStage()
	{
		try
		{
			FilterDocumentEditor.ValidateAttached(_workspace, _filter);
			// Explicit Reload can establish a new local baseline after a
			// conflict. Never silently rebase an old cursor across changes.
			if (_history is not null && (!IsBaselineCurrent() || _ownedRevision != _document.DocumentRevision))
			{
				_history.Dispose();
				_history = null;
				_ownedRevision = _document.DocumentRevision;
			}
			RefreshStageList(_baseline?.StageId);
			_message.Text = "Shared Filter stage reloaded.";
		}
		catch (Exception error) { _message.Text = error.Message; }
	}

	internal void ApplyDraft()
	{
		try
		{
			if (_baseline is null || SelectedKind is not FilterKind kind)
				throw new InvalidOperationException("Select a Filter stage and type.");
			int stageId = _baseline.StageId;
			if (!IsBaselineCurrent())
				throw new InvalidOperationException(
					"The shared Filter definition changed in another editor. Reload before applying.");
			// Parse all fields before changing the definition. An invalid field
			// must never commit any earlier fields from this draft.
			List<KeyValuePair<string, FilterParameterValue>> defaults = [];
			foreach (FilterParameterDescriptor descriptor in
				FilterCatalogue.GetParameters(kind))
			{
				Control editor = _editors[descriptor.Name];
				FilterParameterValue value;
				if (descriptor.Kind == FilterParameterValueKind.Choice)
				{
					string choice = (editor as ComboBox)?.SelectedItem as string
						?? throw new ArgumentException(
							$"Select a value for {descriptor.Name}.");
					value = FilterParameterValue.FromChoice(choice);
				}
				else
				{
					string text = (editor as TextBox)?.Text ?? "";
					if (!double.TryParse(text, NumberStyles.Float,
							CultureInfo.InvariantCulture, out double number)
						|| !double.IsFinite(number))
						throw new ArgumentException(
							$"{descriptor.Name} must be a finite number.");
					value = FilterParameterValue.FromNumber(number);
				}
				defaults.Add(new(descriptor.Name, descriptor.Normalize(value)));
			}

			// One Apply may change several fields; identify the first
			// authored difference in the same order as the form, not
			// the button or control that happened to invoke Apply.
			string? changedField = (_name.Text ?? "").Trim() != _baseline.Name ? "name"
				: kind != _baseline.Kind ? "kind"
				: defaults.Where(pair => !_baseline.DefaultParameters.TryGetValue(
					pair.Key, out var old) || !Equals(old, pair.Value))
					.Select(pair => "parameter:" + pair.Key).FirstOrDefault();
			bool changed = EditHistory(() => FilterDocumentEditor.ApplyStage(
				_workspace, _filter, stageId, _baseline,
				_name.Text ?? "", kind, defaults), () => stageId, changedField);
			string? focusedParameter = _editors.FirstOrDefault(pair => pair.Value.IsKeyboardFocusWithin).Key;
			RefreshStageList(stageId);
			if (focusedParameter is not null && _editors.TryGetValue(focusedParameter, out Control? next))
				next.Focus();
			_message.Text = changed ? "Shared Filter stage updated." : "No changes.";
			if (changed)
				_changed($"Updated Filter {_filter.Name}");
		}
		catch (Exception error) { _message.Text = error.Message; }
	}

	internal void AddStage()
	{
		try
		{
			if (HasUnsavedDraft())
				throw new InvalidOperationException(
					"Apply or reload the current draft before adding a stage.");
			int stageId = _filter.NextStageIdForPersistence;
			EditHistory(() =>
			{
				FilterDocumentEditor.AddStage(_workspace, _filter);
				return true;
			}, () => stageId);
			RefreshStageList(stageId);
			_changed($"Added stage to Filter {_filter.Name}");
		}
		catch (Exception error) { _message.Text = error.Message; }
	}

	internal void RemoveStage()
	{
		try
		{
			if (_baseline is null)
				return;
			if (HasUnsavedDraft())
				throw new InvalidOperationException(
					"Apply or reload the current draft before removing a stage.");
			int oldIndex = _filter.Stages.ToList()
				.FindIndex(stage => stage.StageId == _baseline.StageId);
			int nextId = 0;
			EditHistory(() => FilterDocumentEditor.RemoveStage(_workspace, _filter,
				_baseline.StageId, _baseline), () => nextId = _filter.Stages[Math.Min(oldIndex,
				_filter.Stages.Count - 1)].StageId);
			RefreshStageList(nextId);
			_changed($"Removed stage from Filter {_filter.Name}");
		}
		catch (Exception error) { _message.Text = error.Message; }
	}

	internal void MoveStage(int direction)
	{
		try
		{
			if (_baseline is null)
				return;
			if (HasUnsavedDraft())
				throw new InvalidOperationException(
					"Apply or reload the current draft before moving a stage.");
			int index = _filter.Stages.ToList()
				.FindIndex(stage => stage.StageId == _baseline.StageId);
			int target = index + direction;
			if (target < 0 || target >= _filter.Stages.Count)
				return;
			if (EditHistory(() => FilterDocumentEditor.MoveStage(_workspace, _filter,
				_baseline.StageId, target, _baseline), () => _baseline.StageId))
			{
				int id = _baseline.StageId;
				RefreshStageList(id);
				_changed($"Reordered stages in Filter {_filter.Name}");
			}
		}
		catch (Exception error) { _message.Text = error.Message; }
	}

	private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
	{
		_document.Changed += OnDocumentChanged;
		if (_baseline is not null && !IsBaselineCurrent())
			HandleExternalEdit();
	}

	private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
		=> _document.Changed -= OnDocumentChanged;

	private bool IsBaselineCurrent()
		=> _baseline is null
			|| (_filter.Stages.SequenceEqual(_loadedStages)
				&& _filter.Stages.Any(stage =>
					stage.StageId == _baseline.StageId
						&& ReferenceEquals(stage, _baseline)));

	private void OnDocumentChanged(object? sender, SongDocumentChangedEventArgs e)
	{
		if (_checkingDocumentChange || _ownMutation || _ended)
			return;
		if (!IsBaselineCurrent())
			HandleExternalEdit();
	}

	private void HandleExternalEdit()
	{
		if (_checkingDocumentChange)
			return;
		_checkingDocumentChange = true;
		try
		{
			if (HasUnsavedDraft())
				_message.Text = "The shared Filter stage changed in another editor. "
					+ "Your draft is preserved; reload before applying.";
			else
			{
				RefreshStageList(_baseline?.StageId);
				_message.Text = "Shared Filter definition refreshed.";
			}
		}
		finally { _checkingDocumentChange = false; }
	}
}
