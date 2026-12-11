using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

/// <summary>
/// The same live, shared node Envelope can be edited in the standalone
/// document view, Synth inspector, or an independent Instrument Volume
/// window. Each accepted edit notifies every mounted view. The latest
/// committed state replaces any older unfinished draft in other views.
/// </summary>
public sealed class NodeEnvelopeEditorControl : UserControl
{
	private readonly DocumentWorkspace _workspace;
	private readonly NodeEnvelopeDefinition _envelope;
	private readonly Action<string> _changed;
	internal readonly NodeEnvelopeGraphControl _graph;
	private bool _loadingFields;
	private bool _publishing;
	private bool _syncingNodeSelection;
	private NodeEnvelopeTextState _lineState;
	private readonly SolidColorBrush _invalidSelectionBrush = new(Colors.Red);
	private readonly DispatcherTimer _invalidFlashTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
	private readonly Stopwatch _invalidFlashClock = new();
	private int _flashingNode = -1;
	private bool _flashFocused;
	private Color _flashTarget = Colors.Gray;
	private string? _loadedNodesText;
	private string? _loadedStartText;
	private string? _loadedEndText;
	private string? _loadedVminText;
	private string? _loadedVmaxText;
	private EnvelopeSustainLoopMode _loadedMode;

	internal readonly TextBox _nodesInput = new()
	{
		AcceptsReturn = true,
		IsInactiveSelectionHighlightEnabled = true,
		TextWrapping = TextWrapping.NoWrap,
		MinHeight = 125,
		MinWidth = 245,
		FontFamily = FontFamily.Default,
	};
	internal readonly TextBox _sustainStart = new() { Width = 90 };
	internal readonly TextBox _sustainEnd = new() { Width = 90 };
	internal readonly TextBox _vmin = new() { Width = 90 };
	internal readonly TextBox _vmax = new() { Width = 90 };
	internal readonly ValueRangeLinkToggle _rangeLink = new(false);
	internal readonly TextBox _scaleTime = new() { Width = 90, Text = "1" };
	internal readonly TextBox _scaleValue = new() { Width = 90, Text = "1" };
	internal readonly ComboBox _scaleMode = new()
	{
		ItemsSource = new[] { "Multiply", "Multiply (%)", "Translate", "Normalize (start)", "Normalize (end)" },
		SelectedIndex = 0,
		MinWidth = 145,
	};
	internal readonly Button _scaleButton = new() { Content = "Scale" };
	private NodeEnvelopeScaleMode _acceptedScaleMode;
	private bool _changingScaleMode;
	internal readonly ComboBox _loopMode = new()
	{
		ItemsSource = Enum.GetValues<EnvelopeSustainLoopMode>(),
		MinWidth = 140,
	};
	internal readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };

	// Hosting view owns the cursor. In particular a Synth inspector must
	// never acquire a private stack when it mounts/replaces this control.
	// The callback wraps the actual synchronous domain mutation, not Changed.
	internal Action<Control, int, EditorEditBoundary, Action>? HistoryEdit { get; set; }
	internal Action? HistoryFlush { get; set; }
	internal event EventHandler? HistoryStateChanged;
	internal bool HasPendingHistoryInput => HasPendingChanges();
	internal int HistorySelectedNode => _graph.SelectedNodeIndex;
	internal ObjectId HistoryObjectId => _envelope.Id;
	internal bool HasPendingHistoryDrag => _graph.HasPendingHistoryDrag;
	internal void CancelHistoryDrag() => _graph.CancelHistoryDrag();

	internal enum HistoryField { Graph, Nodes, SustainStart, SustainEnd, LoopMode, Vmin, Vmax, RangeLink, Scale }

	private Control ResolveHistoryField(HistoryField field) => field switch
	{
		HistoryField.Graph => _graph, HistoryField.Nodes => _nodesInput,
		HistoryField.SustainStart => _sustainStart, HistoryField.SustainEnd => _sustainEnd,
		HistoryField.LoopMode => _loopMode, HistoryField.Vmin => _vmin,
		HistoryField.Vmax => _vmax, HistoryField.RangeLink => _rangeLink,
		HistoryField.Scale => _scaleButton,
		_ => throw new ArgumentOutOfRangeException(nameof(field)),
	};

	internal HistoryField GetHistoryField(Control target)
		=> Enum.GetValues<HistoryField>().Single(field => ReferenceEquals(ResolveHistoryField(field), target));

	internal (HistoryField Field, string? Text)? FocusedHistoryText()
	{
		foreach (HistoryField field in Enum.GetValues<HistoryField>())
			if (ResolveHistoryField(field) is TextBox box && box.IsFocused)
				return (field, box.Text);
		return null;
	}

	internal void FocusHistoryField(HistoryField field, int node, string? previousText)
	{
		_graph.SelectNode(node);
		Control target = ResolveHistoryField(field);
		if (ReferenceEquals(target, _graph)) _graph.FocusNode(node);
		else target.Focus();
		if (target is TextBox box) HistoryTextBoxCaret.MoveToEndIfChanged(box, previousText);
	}

	// The parent cursor may replay a different Synth node. Finalize a valid
	// draft before replay, or discard only the unresolved draft and stop.
	internal bool PrepareHistoryReplay()
	{
		_graph.FinishKeyboardGesture();
		if (!HasPendingChanges()) return true;
		var previous = FocusedHistoryText();
		if (CommitPendingFields(showError: false)) return true;
		RefreshFromEnvelope();
		_message.Text = "Invalid Envelope draft restored to accepted values.";
		if (previous is { } prior && ResolveHistoryField(prior.Field) is TextBox box)
		{
			box.Focus();
			HistoryTextBoxCaret.MoveToEndIfChanged(box, prior.Text);
		}
		return false;
	}

	private void CommitDomainEdit(Control target, int selectedNode, Action mutation,
		EditorEditBoundary boundary = EditorEditBoundary.Discrete)
	{
		if (HistoryEdit is { } edit) edit(target, selectedNode, boundary, mutation);
		else mutation();
	}

	private void FlushKeyboardHistory()
	{
		try { HistoryFlush?.Invoke(); }
		catch (Exception error) { ReportHistoryError(error); }
		finally { NotifyHistoryStateChanged(); }
	}

	private void NotifyHistoryStateChanged() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

	internal void ReportHistoryError(Exception error) => _message.Text = error.Message;


	public NodeEnvelopeEditorControl(
		DocumentWorkspace workspace,
		NodeEnvelopeDefinition envelope,
		Action<string> changed)
	{
		_workspace = workspace
			?? throw new ArgumentNullException(nameof(workspace));
		_envelope = envelope
			?? throw new ArgumentNullException(nameof(envelope));
		_changed = changed
			?? throw new ArgumentNullException(nameof(changed));
		if (!workspace.Document.TryGet(envelope.Id, out SongObject? stored)
			|| !ReferenceEquals(stored, envelope))
			throw new InvalidOperationException(
				"The envelope is not part of the current song document.");

		_lineState = NodeEnvelopeTextState.FromNodes(envelope.Nodes);
		_graph = new NodeEnvelopeGraphControl(workspace, envelope);
		_graph.PrepareEdit = PrepareGraphEdit;
		_graph.CanEditNode = CanEditGraphNode;
		_graph.CommitEdit = CommitGraphEdit;
		_graph.KeyboardGestureEnded += FlushKeyboardHistory;
		_graph.PointerGestureStateChanged += NotifyHistoryStateChanged;
		_graph.ReplaceInvalidRequested += ReplaceInvalidNodeData;
		_invalidFlashTimer.Tick += (_, _) => AdvanceInvalidFlash();
		_nodesInput.Classes.Add("envelope-node-list");
		// Let the TextBox's own scroll presenter reveal a highlighted line,
		// but never let inactive graph-to-text selection scroll the enclosing
		// editor (which would move the graph under a captured pointer).
		// Test focus rather than the synchronous selection guard: a presenter
		// can request BringIntoView later during layout.
		_nodesInput.AddHandler(Control.RequestBringIntoViewEvent, (_, e) =>
		{
			if (!_nodesInput.IsFocused) e.Handled = true;
		}, RoutingStrategies.Bubble, handledEventsToo: true);
		// Override only the inactive brush. The normal focused brush
		// continues to come from the active Avalonia theme.
		Styles.Add(new Style(x => x.OfType<TextBox>()
			.Class("envelope-node-list").Not(y => y.Class(":focus")))
		{
			Setters = { new Setter(TextBox.SelectionBrushProperty, Brushes.Gray) },
		});
		Styles.Add(new Style(x => x.OfType<TextBox>()
			.Class("envelope-node-list").Class("envelope-invalid-flash")
			.Not(y => y.Class(":focus")))
		{
			Setters = { new Setter(TextBox.SelectionBrushProperty, _invalidSelectionBrush) },
		});
		Styles.Add(new Style(x => x.OfType<TextBox>()
			.Class("envelope-node-list").Class("envelope-invalid-flash")
			.Class(":focus"))
		{
			Setters = { new Setter(TextBox.SelectionBrushProperty, _invalidSelectionBrush) },
		});
		_graph.SelectionChanged += (_, _) =>
		{
			if (!_flashFocused && _flashingNode != _graph.SelectedNodeIndex) StopInvalidFlash();
			HighlightSelectedNodeLine();
		};
		_nodesInput.PropertyChanged += (_, e) =>
		{
			if (!_syncingNodeSelection && (e.Property == TextBox.SelectionStartProperty
				|| e.Property == TextBox.SelectionEndProperty || e.Property == TextBox.TextProperty))
				StopInvalidFlash();
			if (e.Property == TextBox.CaretIndexProperty
				|| e.Property == TextBox.TextProperty)
				SyncGraphSelectionFromCaret();
		};
		_nodesInput.GotFocus += (_, _) =>
		{
			StopInvalidFlash();
			SyncGraphSelectionFromCaret();
		};
		_graph.EnvelopeChanged += (_, _) =>
		{
			HighlightSelectedNodeLine();
			_message.Text = _lineState.HasErrors
				? "Envelope updated from graph. Correct invalid node text before saving."
				: "Envelope updated from graph.";
			_changed($"Updated envelope {_envelope.Name}");
		};

		// The complete node text is one atomic field, independent of
		// the adjacent parameter fields. Accept it on focus loss.
		_nodesInput.LostFocus += (_, _) =>
		{
			StopInvalidFlash();
			TryCommitNodes();
			HighlightSelectedNodeLine();
		};
		_nodesInput.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
		{
			int index = NodeIndexAtCaret();
			if (index < 0)
				return;
			e.Handled = true;
			// Commit maps this input ordinal to its sorted node identity.
			// A valid target is usable even if another line is invalid.
			bool changedText = _nodesInput.Text != _loadedNodesText || _lineState.IsDesynchronized;
			TryCommitNodes();
			int target = changedText ? _graph.SelectedNodeIndex : index;
			if (!_lineState.IsDesynchronized && target >= 0 && !_lineState.IsInvalid(target))
				_graph.FocusNode(target);
		}, RoutingStrategies.Bubble, handledEventsToo: true);
		foreach (TextBox input in new[] { _nodesInput, _sustainStart, _sustainEnd, _vmin, _vmax })
			input.TextChanged += (_, _) => NotifyHistoryStateChanged();
		_loopMode.SelectionChanged += (_, _) => NotifyHistoryStateChanged();
		_sustainStart.LostFocus += (_, _) => CommitSustainOnFocusLoss(_sustainStart);
		_sustainEnd.LostFocus += (_, _) => CommitSustainOnFocusLoss(_sustainEnd);
		_loopMode.LostFocus += (_, _) => TryCommitField(_loopMode);
		_vmin.LostFocus += (_, _) => TryCommitField(_vmin);
		_vmax.LostFocus += (_, _) => TryCommitField(_vmax);
		_rangeLink.PropertyChanged += (_, e) =>
		{
			if (e.Property == ToggleButton.IsCheckedProperty
				&& _rangeLink.IsChecked == true
				&& !_loadingFields && !_publishing)
				EnableSymmetricRange();
		};
		AttachedToVisualTree += OnAttached;
		DetachedFromVisualTree += OnDetached;

		StackPanel form = new() { Spacing = 8, Margin = new Thickness(14) };
		form.Children.Add(new TextBlock
		{
			Text = "Envelope graph",
			FontWeight = FontWeight.SemiBold,
		});
		form.Children.Add(new Border
		{
			BorderBrush = Brushes.Gray,
			BorderThickness = new Thickness(1),
			Child = _graph,
		});
		form.Children.Add(new TextBlock
		{
			Text = "Click a node to select it, drag the dot to move it, "
				+ "double-click a dot to delete it, or double-click a segment "
				+ "to add a node. Drag a sustain endpoint's vertical guide "
				+ "to move that boundary; drag any guide outside the sustain "
				+ "region to select a new range (either direction). "
				+ "Double-click a guide away from its dot to sustain one node. "
				+ "A loop mode of None plays straight through the curve. "
				+ "Arrows select nodes; Alt+arrows nudge 1 pixel, "
				+ "Shift+arrows nudge 25 pixels. Keypad 1–4/6–9 provide eight directions. "
				+ "Tab/Shift-Tab leave the graph. "
				+ "Select a sustain endpoint to use Match below the graph. "
				+ "Node zero remains at time 0.",
			TextWrapping = TextWrapping.Wrap,
		});
		form.Children.Add(new TextBlock
		{
			Text = "Envelope nodes (time in seconds, value)",
			FontWeight = FontWeight.SemiBold,
		});
		form.Children.Add(new TextBlock
		{
			Text = "One time,value pair per line; times are sorted on commit, "
				+ "must include zero, and must be unique. Blank lines and # comments are allowed. "
				+ "Values may be negative or greater than 1.",
			TextWrapping = TextWrapping.Wrap,
		});
		form.Children.Add(_nodesInput);
		WrapPanel scale = new() { Name = "EnvelopeScale", Orientation = Orientation.Horizontal };
		void AddScaleField(string label, Control control)
		{
			StackPanel column = new() { Spacing = 3, Margin = new Thickness(0, 0, 8, 4) };
			column.Children.Add(new TextBlock { Text = label });
			column.Children.Add(control);
			scale.Children.Add(column);
		}
		AddScaleField("Time", _scaleTime);
		AddScaleField("Value", _scaleValue);
		AddScaleField("Mode", _scaleMode);
		_scaleButton.VerticalAlignment = VerticalAlignment.Bottom;
		_scaleButton.Margin = new Thickness(0, 0, 0, 4);
		scale.Children.Add(_scaleButton);
		_scaleMode.SelectionChanged += (_, _) => ChangeScaleMode();
		_scaleButton.Click += (_, _) => ScaleEnvelope();
		form.Children.Add(scale);
		form.Children.Add(new TextBlock
		{
			Text = "Node text is applied when it loses focus. Double-click a node line to edit that node in the graph.",
			FontStyle = FontStyle.Italic,
			TextWrapping = TextWrapping.Wrap,
			Foreground = Brushes.Gray,
		});
		Grid controls = new()
		{
			ColumnSpacing = 10,
			RowSpacing = 6,
			MaxWidth = 800,
			HorizontalAlignment = HorizontalAlignment.Left,
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,*"),
			RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
		};
		AddField(controls, "Loop mode", _loopMode, 0, 0);
		AddField(controls, "Sustain start index", _sustainStart, 1, 0);
		AddField(controls, "Sustain end index", _sustainEnd, 1, 2);
		// The range is one horizontal row with labels above the editors.
		// Keep the authored four-column Sustain/Loop grid unchanged.
		StackPanel minColumn = new() { Spacing = 3 };
		minColumn.Children.Add(new TextBlock { Text = "Vmin" });
		minColumn.Children.Add(_vmin);
		StackPanel maxColumn = new() { Spacing = 3 };
		maxColumn.Children.Add(new TextBlock { Text = "Vmax" });
		maxColumn.Children.Add(_vmax);
		StackPanel range = new()
		{
			Name = "EnvelopeValueRange",
			Orientation = Orientation.Horizontal,
			Spacing = 8,
		};
		range.Children.Add(minColumn);
		range.Children.Add(_rangeLink);
		range.Children.Add(maxColumn);
		Grid.SetRow(range, 2);
		Grid.SetColumn(range, 0);
		Grid.SetColumnSpan(range, 4);
		controls.Children.Add(range);
		form.Children.Add(controls);
		form.Children.Add(_message);
		Content = form;
		RefreshFromEnvelope();
	}

	// A horizontally scrollable host measures us with infinite width.
	// When it specifies a minimum form width, use that width for the
	// intrinsic measurement instead of letting unwrapped help text (or
	// a long node-data line) determine the horizontal scroll extent.
	// The host remains free to arrange us wider; no resize callbacks,
	// Width assignments or additional layout invalidations are needed.
	protected override Size MeasureOverride(Size availableSize)
	{
		if (double.IsPositiveInfinity(availableSize.Width) && MinWidth > 0
			&& double.IsFinite(MinWidth))
			availableSize = new Size(MinWidth, availableSize.Height);
		return base.MeasureOverride(availableSize);
	}

	private static void AddField(
		Grid grid, string label, Control editor, int row, int col)
	{
		TextBlock text = new()
		{
			Text = label,
			VerticalAlignment = VerticalAlignment.Center,
		};
		Grid.SetRow(text, row);
		Grid.SetColumn(text, col);
		grid.Children.Add(text);
		Grid.SetRow(editor, row);
		Grid.SetColumn(editor, col + 1);
		grid.Children.Add(editor);
	}

	private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
	{
		_envelope.Changed += OnEnvelopeChanged;
		// Reattachment must always see the latest accepted shared state.
		RefreshFromEnvelope();
	}

	private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
	{
		// Commit independent fields before a view is removed, whether
		// or not the focus system sent each field LostFocus.
		CommitPendingFields(showError: false);
		StopInvalidFlash();
		_envelope.Changed -= OnEnvelopeChanged;
	}

	private void OnEnvelopeChanged(object? sender, EventArgs e)
	{
		if (_publishing)
			return; // This editor updates only its own committed field.
		bool discarded = HasPendingChanges();
		RefreshFromEnvelope();
		_message.Text = discarded
			? "The shared envelope changed. Uncommitted edits in this view "
				+ "were replaced by the newly accepted state."
			: "Shared envelope updated.";
	}

	private bool HasPendingChanges()
		=> _nodesInput.Text != _loadedNodesText || _lineState.HasErrors
			|| _sustainStart.Text != _loadedStartText
			|| _sustainEnd.Text != _loadedEndText
			|| _vmin.Text != _loadedVminText
			|| _vmax.Text != _loadedVmaxText
			|| _loopMode.SelectedItem is not EnvelopeSustainLoopMode mode
			|| mode != _loadedMode;

	/// <summary>Commit the node batch and focus-loss parameters independently
	/// before a view transition or song Save. A second pass permits related
	/// valid bounds or sustain indices to be entered in either order.</summary>
	public bool TryCommitPendingFields()
	{
		_graph.FinishKeyboardGesture();
		return CommitPendingFields(showError: true);
	}

	private bool CommitPendingFields(bool showError)
	{
		bool valid = TryCommitNodes();
		Control[] fields = [_sustainStart, _sustainEnd, _loopMode, _vmin, _vmax];
		foreach (Control field in fields)
			valid = TryCommitField(field) && valid;
		if (!valid)
		{
			valid = TryCommitNodes();
			foreach (Control field in fields)
				valid = TryCommitField(field) && valid;
		}
		if (_lineState.HasErrors)
		{
			_message.Text = "Invalid node data. Correct it before saving or leaving."
				+ (_lineState.StructuralError is string reason ? " " + reason : "");
			if (showError && TopLevel.GetTopLevel(_nodesInput) is not null)
				FocusFirstInvalidLine();
		}
		else if (!valid && showError && TopLevel.GetTopLevel(this) is not null)
		{
			// Save/leave can be requested before LostFocus. Direct focus
			// restoration is safe here and gives the same correction UX.
			foreach (var (field, label) in new[]
			{
				(_sustainStart, "Sustain start"), (_sustainEnd, "Sustain end"),
			})
			{
				try { ParseSustainIndex(field, label); }
				catch (ArgumentException error)
				{
					FocusRejectedText(field, error.Message);
					return false;
				}
			}
			FocusRejectedDisplayRange();
		}
		return valid && !_lineState.HasErrors;
	}

	/// <summary>Only explicit Save/leave validation restores range focus.
	/// Ordinary focus loss must let the user reach the companion bound.
	/// Prefer a malformed dirty value; for a relational failure select the
	/// sole dirty bound, or the first (Vmin) when both remain dirty.</summary>
	private void FocusRejectedDisplayRange()
	{
		bool dirtyMin = _vmin.Text != _loadedVminText;
		bool dirtyMax = _vmax.Text != _loadedVmaxText;
		if (!dirtyMin && !dirtyMax) return;

		double min = _envelope.Vmin;
		double max = _envelope.Vmax;
		if (dirtyMin)
		{
			try { min = ParseDisplayBound(_vmin, "Vmin"); }
			catch (ArgumentException error)
			{
				FocusRejectedText(_vmin, error.Message);
				return;
			}
		}
		if (dirtyMax)
		{
			try { max = ParseDisplayBound(_vmax, "Vmax"); }
			catch (ArgumentException error)
			{
				FocusRejectedText(_vmax, error.Message);
				return;
			}
		}

		TextBox target = dirtyMin ? _vmin : _vmax;
		if (_rangeLink.IsChecked == true)
		{
			if (dirtyMin) max = -min;
			else min = -max;
		}
		string? diagnostic = _message.Text;
		try { NodeEnvelopeDefinition.ValidateDisplayRange(min, max); }
		catch (ArgumentException error) { diagnostic = error.Message; }
		FocusRejectedText(target, diagnostic);
	}

	private void CommitSustainOnFocusLoss(TextBox field)
	{
		if (TryCommitField(field)) return;
		string? rejected = field.Text;
		string? diagnostic = _message.Text;
		TopLevel? host = TopLevel.GetTopLevel(field);
		if (host is null) return;
		// LostFocus is raised in the course of a focus transition. Restore
		// focus after that transition, rather than reentering the focus
		// manager. A corrected/replayed value or removed view cancels this
		// queued request.
		Dispatcher.UIThread.Post(() =>
		{
			if (!ReferenceEquals(TopLevel.GetTopLevel(field), host)
				|| !host.IsVisible || !field.IsEffectivelyEnabled
				|| field.Text != rejected
				|| field.Text == (ReferenceEquals(field, _sustainStart)
					? _loadedStartText : _loadedEndText))
				return;
			FocusRejectedText(field, diagnostic);
		}, DispatcherPriority.Input);
	}

	private void FocusRejectedText(TextBox field, string? diagnostic)
	{
		field.Focus();
		field.CaretIndex = field.Text?.Length ?? 0;
		field.SelectionStart = 0;
		field.SelectionEnd = field.Text?.Length ?? 0;
		_message.Text = diagnostic;
	}

	private int ParseSustainIndex(TextBox field, string label)
	{
		int index = ParseIndex(field, label);
		if ((uint)index >= (uint)_envelope.Nodes.Count)
			throw new ArgumentException(
				$"{label} must be a node index from 0 to {_envelope.Nodes.Count - 1}.");
		return index;
	}

	/// <summary>Commit against the currently accepted shared Envelope,
	/// without applying unrelated drafts. The two display bounds are
	/// one validation domain: when unlinked, a pending companion bound
	/// participates in the same atomic edit.</summary>
	private bool TryCommitField(Control field)
	{
		if (_loadingFields || _publishing)
			return true;
		bool changedText = field switch
		{
			_ when ReferenceEquals(field, _sustainStart) =>
				_sustainStart.Text != _loadedStartText,
			_ when ReferenceEquals(field, _sustainEnd) =>
				_sustainEnd.Text != _loadedEndText,
			_ when ReferenceEquals(field, _vmin) =>
				_vmin.Text != _loadedVminText,
			_ when ReferenceEquals(field, _vmax) =>
				_vmax.Text != _loadedVmaxText,
			_ when ReferenceEquals(field, _loopMode) =>
				_loopMode.SelectedItem is not EnvelopeSustainLoopMode selected
				|| selected != _loadedMode,
			_ => false,
		};
		if (!changedText)
			return true;

		try
		{
			int start = ReferenceEquals(field, _sustainStart)
				? ParseSustainIndex(_sustainStart, "Sustain start")
				: _envelope.SustainStartIndex;
			int end = ReferenceEquals(field, _sustainEnd)
				? ParseSustainIndex(_sustainEnd, "Sustain end")
				: _envelope.SustainEndIndex;
			// Sustain references are inclusive node indices. Preserve the
			// explicitly edited index, pushing the opposite boundary only
			// if necessary. Validate the edited index before either moves.
			bool pushedStart = ReferenceEquals(field, _sustainEnd) && end < start;
			bool pushedEnd = ReferenceEquals(field, _sustainStart) && start > end;
			if (pushedStart) start = end;
			if (pushedEnd) end = start;
			EnvelopeSustainLoopMode mode = ReferenceEquals(field, _loopMode)
				? _loopMode.SelectedItem is EnvelopeSustainLoopMode selected
					? selected
					: throw new ArgumentException("Select a sustain loop mode.")
				: _envelope.SustainLoopMode;
			bool editingMin = ReferenceEquals(field, _vmin);
			bool editingMax = ReferenceEquals(field, _vmax);
			bool editingRange = editingMin || editingMax;
			bool linked = _rangeLink.IsChecked == true;
			// The text/accepted-baseline difference already retains any
			// rejected draft. Read both dirty bounds when either is committed
			// in independent mode; never publish a partial invalid pair.
			bool acceptMin = editingMin || (editingMax && !linked && _vmin.Text != _loadedVminText);
			bool acceptMax = editingMax || (editingMin && !linked && _vmax.Text != _loadedVmaxText);
			double vmin = acceptMin ? ParseDisplayBound(_vmin, "Vmin") : _envelope.Vmin;
			double vmax = acceptMax ? ParseDisplayBound(_vmax, "Vmax") : _envelope.Vmax;
			if (linked && editingMin)
				vmax = -vmin;
			else if (linked && editingMax)
				vmin = -vmax;

			uint before = _workspace.Document.DocumentRevision;
			_publishing = true;
			try
			{
				CommitDomainEdit(field, _graph.SelectedNodeIndex, () =>
					EnvelopeDocumentEditor.UpdateNodeEnvelope(
						_workspace, _envelope, _envelope.Nodes, start, end,
						mode, vmin, vmax));
			}
			finally { _publishing = false; }
			SyncFieldFromEnvelope(field);
			if (pushedStart) SyncFieldFromEnvelope(_sustainStart);
			if (pushedEnd) SyncFieldFromEnvelope(_sustainEnd);
			if (editingRange)
			{
				// Rebase both fields only after successful validation and
				// publication; no second edit on later focus loss.
				if (editingMax && (linked || acceptMin)) SyncFieldFromEnvelope(_vmin);
				if (editingMin && (linked || acceptMax)) SyncFieldFromEnvelope(_vmax);
				_graph.RefreshFromEnvelope();
			}
			_message.Text = "Envelope parameter updated.";
			if (_workspace.Document.DocumentRevision != before)
				_changed($"Updated envelope {_envelope.Name}");
			return true;
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
			return false;
		}
		finally { NotifyHistoryStateChanged(); }
	}

	/// <summary>Turning the link on recenters the *accepted* range in one
	/// document update. Turning it off is deliberately UI-only. Pending
	/// raw node text and unrelated Sustain/Loop drafts are never accepted.</summary>
	private void EnableSymmetricRange()
	{
		try
		{
			var centered = ValueRangeSymmetry.Center(
				_envelope.Vmin, _envelope.Vmax);
			uint before = _workspace.Document.DocumentRevision;
			_publishing = true;
			try
			{
				CommitDomainEdit(_rangeLink, _graph.SelectedNodeIndex, () =>
					EnvelopeDocumentEditor.UpdateNodeEnvelope(_workspace, _envelope,
						_envelope.Nodes, _envelope.SustainStartIndex,
						_envelope.SustainEndIndex, _envelope.SustainLoopMode,
						centered.Minimum, centered.Maximum));
			}
			finally { _publishing = false; }
			SyncFieldFromEnvelope(_vmin);
			SyncFieldFromEnvelope(_vmax);
			_graph.RefreshFromEnvelope();
			_message.Text = "Envelope value range linked.";
			if (_workspace.Document.DocumentRevision != before)
				_changed($"Updated envelope {_envelope.Name}");
		}
		catch (Exception ex)
		{
			_loadingFields = true;
			try { _rangeLink.IsChecked = false; }
			finally { _loadingFields = false; }
			_message.Text = ex.Message;
		}
		finally { NotifyHistoryStateChanged(); }
	}

	private void SyncFieldFromEnvelope(Control field)
	{
		_loadingFields = true;
		try
		{
			if (ReferenceEquals(field, _sustainStart))
				_loadedStartText = _sustainStart.Text =
					_envelope.SustainStartIndex.ToString(CultureInfo.InvariantCulture);
			else if (ReferenceEquals(field, _sustainEnd))
				_loadedEndText = _sustainEnd.Text =
					_envelope.SustainEndIndex.ToString(CultureInfo.InvariantCulture);
			else if (ReferenceEquals(field, _vmin))
				_loadedVminText = _vmin.Text =
					_envelope.Vmin.ToString("G17", CultureInfo.InvariantCulture);
			else if (ReferenceEquals(field, _vmax))
				_loadedVmaxText = _vmax.Text =
					_envelope.Vmax.ToString("G17", CultureInfo.InvariantCulture);
			else if (ReferenceEquals(field, _loopMode))
			{
				_loadedMode = _envelope.SustainLoopMode;
				_loopMode.SelectedItem = _loadedMode;
			}
		}
		finally { _loadingFields = false; }
	}

	public void RefreshFromEnvelope()
	{
		_loadingFields = true;
		try
		{
			_lineState = _lineState.ReplaceAccepted(_envelope.Nodes);
			_loadedNodesText = _nodesInput.Text = _lineState.Text;
			_graph.SetRecoveryState(false);
			_graph.RefreshFromEnvelope();
			_loadedStartText = _sustainStart.Text =
				_envelope.SustainStartIndex.ToString(CultureInfo.InvariantCulture);
			_loadedEndText = _sustainEnd.Text =
				_envelope.SustainEndIndex.ToString(CultureInfo.InvariantCulture);
			_loadedMode = _envelope.SustainLoopMode;
			_loopMode.SelectedItem = _loadedMode;
			_loadedVminText = _vmin.Text =
				_envelope.Vmin.ToString("G17", CultureInfo.InvariantCulture);
			_loadedVmaxText = _vmax.Text =
				_envelope.Vmax.ToString("G17", CultureInfo.InvariantCulture);
			_rangeLink.IsChecked = ValueRangeSymmetry.IsSymmetric(
				_envelope.Vmin, _envelope.Vmax);
		}
		finally { _loadingFields = false; }
		HighlightSelectedNodeLine();
		NotifyHistoryStateChanged();
	}

	// Within a synchronized list, non-inert slots retain ordinal identity
	// even when the user has typed invalid coordinates. Structural changes
	// acquire a new mapping only after acceptance.
	private bool HasNodeLineMapping() => !_lineState.IsDesynchronized
		&& NodeEnvelopeTextState.EntryCount(_nodesInput.Text) == _lineState.Count;

	private void SyncGraphSelectionFromCaret()
	{
		if (_loadingFields || _publishing || _syncingNodeSelection || !_nodesInput.IsFocused)
			return;
		_syncingNodeSelection = true;
		try { _graph.SelectNode(HasNodeLineMapping() ? NodeIndexAtCaret() : -1); }
		finally { _syncingNodeSelection = false; }
	}

	private void HighlightSelectedNodeLine()
	{
		if (_loadingFields || _publishing || _syncingNodeSelection
			|| _nodesInput.IsFocused || !HasNodeLineMapping())
			return;
		SelectTextLine(_graph.SelectedNodeIndex);
	}

	private void SelectTextLine(int index)
	{
		_syncingNodeSelection = true;
		try
		{
			int offset = 0, ordinal = 0;
			foreach (string line in (_nodesInput.Text ?? "").Split('\n'))
			{
				if (!NodeEnvelopeTextState.IsInert(line) && ordinal++ == index)
				{
					int length = line.TrimEnd('\r').Length;
					_nodesInput.CaretIndex = offset + length;
					_nodesInput.SelectionStart = offset;
					_nodesInput.SelectionEnd = offset + length;
					// Updating CaretIndex preserves native internal text scrolling.
					// The inactive TextBox handler stops the request before it
					// can move the enclosing editor.
					return;
				}
				offset += line.Length + 1;
 			}
			_nodesInput.SelectionStart = _nodesInput.SelectionEnd = _nodesInput.CaretIndex;
		}
		finally { _syncingNodeSelection = false; }
	}

	private int NodeIndexAtCaret()
	{
		string text = _nodesInput.Text ?? "";
		int caret = Math.Clamp(_nodesInput.CaretIndex, 0, text.Length);
		int offset = 0, node = 0;
		foreach (string line in text.Split('\n'))
		{
			bool entry = !NodeEnvelopeTextState.IsInert(line);
			if (caret <= offset + line.Length)
				return entry ? node : -1;
			if (entry) node++;
			offset += line.Length + 1;
		}
		return -1;
	}

	private void ShowLineState(NodeEnvelopeTextState state)
	{
		StopInvalidFlash();
		_lineState = state;
		_loadingFields = true;
		try
		{
			_loadedNodesText = state.Text;
			if (_nodesInput.Text != _loadedNodesText)
				_nodesInput.Text = _loadedNodesText;
			_graph.SetRecoveryState(state.IsDesynchronized);
		}
		finally { _loadingFields = false; }
	}

	// Sorting moves endpoint identities. Refresh accepted index labels
	// without accepting or destroying an adjacent uncommitted draft.
	private void SyncSustainAfterCurveEdit()
	{
		bool cleanStart = _sustainStart.Text == _loadedStartText;
		bool cleanEnd = _sustainEnd.Text == _loadedEndText;
		_loadedStartText = _envelope.SustainStartIndex.ToString(CultureInfo.InvariantCulture);
		_loadedEndText = _envelope.SustainEndIndex.ToString(CultureInfo.InvariantCulture);
		_loadingFields = true;
		try
		{
			if (cleanStart) _sustainStart.Text = _loadedStartText;
			if (cleanEnd) _sustainEnd.Text = _loadedEndText;
		}
		finally { _loadingFields = false; }
	}

	/// <summary>Publish one validated curve, preserving invalid lines
	/// independently from the accepted live Envelope.</summary>
	private bool TryCommitNodes()
	{
		if (_loadingFields || _publishing) return true;
		if (_nodesInput.Text == _loadedNodesText && !_lineState.IsDesynchronized)
			return !_lineState.HasErrors;
		try
		{
			var result = _lineState.Accept(_nodesInput.Text,
				_envelope.SustainStartIndex, _envelope.SustainEndIndex,
				_envelope.SustainLoopMode, NodeIndexAtCaret());
			if (result.State.IsDesynchronized)
			{
				ShowLineState(result.State);
				_graph.SelectNode(-1);
				_message.Text = "Invalid node data: " + result.State.StructuralError
					+ " Correct the text or replace it with the graph.";
				return false;
			}
			uint before = _workspace.Document.DocumentRevision;
			_publishing = true;
			try
			{
				CommitDomainEdit(_nodesInput, result.Selected, () =>
					EnvelopeDocumentEditor.UpdateNodeEnvelope(_workspace, _envelope,
						result.Nodes, result.SustainStart, result.SustainEnd, _envelope.SustainLoopMode));
			}
			finally { _publishing = false; }
			ShowLineState(result.State);
			SyncSustainAfterCurveEdit();
			_graph.RefreshFromEnvelope();
			_graph.SelectNode(result.Selected);
			HighlightSelectedNodeLine();
			_message.Text = _lineState.HasErrors
				? "Invalid node data: valid edits applied; invalid lines retained."
				: "Envelope nodes updated.";
			if (_workspace.Document.DocumentRevision != before)
				_changed($"Updated envelope {_envelope.Name}");
			return !_lineState.HasErrors;
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
			return false;
		}
		finally { NotifyHistoryStateChanged(); }
	}

	// The host supplies the replay operation and restored focus metadata.
	// The control only handles its own pending fields and UI projection.
	internal void ReplayHostedHistory(bool redo, Func<bool> replay,
		Func<(Control? Target, int Node)> restoredFocus)
	{
		TextBox[] fields = [_nodesInput, _sustainStart, _sustainEnd, _vmin, _vmax];
		var previous = fields.ToDictionary(field => field, field => field.Text);
		TextBox? focused = fields.FirstOrDefault(field => field.IsFocused);
		try
		{
			_graph.FinishKeyboardGesture();
			if (HasPendingChanges() && !CommitPendingFields(showError: false))
			{
				// Existing node-list semantics may have accepted independent
				// valid lines. Keep those authored edits in history, discard
				// only the unresolved draft, and do not move the cursor yet.
				RefreshFromEnvelope();
				_message.Text = "Invalid Envelope draft restored to accepted values.";
				return;
			}
			if (!replay()) return;
			RefreshFromEnvelope();
			var (target, node) = restoredFocus();
			_graph.SelectNode(node);
			if (focused is not null && previous[focused] != focused.Text)
				focused.Focus();
			else if (ReferenceEquals(target, _graph))
				_graph.FocusNode(node);
			else
				target?.Focus();
			_message.Text = redo ? "Redid Envelope edit" : "Undid Envelope edit";
			_changed(_message.Text);
		}
		catch (Exception error) { ReportHistoryError(error); }
		finally
		{
			foreach (TextBox field in fields)
				HistoryTextBoxCaret.MoveToEndIfChanged(field, previous[field]);
			NotifyHistoryStateChanged();
		}
	}

	// Tool state belongs to the view session, not the authored Envelope
	// or its history snapshots. Preserve even unfinished numeric text.
	internal sealed record ScaleToolState(NodeEnvelopeScaleMode Mode, string? Time, string? Value);

	internal ScaleToolState CaptureScaleToolState()
		=> new(_acceptedScaleMode, _scaleTime.Text, _scaleValue.Text);

	internal void RestoreScaleToolState(ScaleToolState state)
	{
		_changingScaleMode = true;
		try
		{
			_acceptedScaleMode = state.Mode;
			_scaleMode.SelectedIndex = (int)state.Mode;
			// These are already in the selected mode's units. Restoring a
			// percentage selection must not convert the numbers again.
			_scaleTime.Text = state.Time;
			_scaleValue.Text = state.Value;
		}
		finally { _changingScaleMode = false; }
	}

	private void ChangeScaleMode()
	{
		if (_changingScaleMode || _scaleMode.SelectedIndex < 0) return;
		var next = (NodeEnvelopeScaleMode)_scaleMode.SelectedIndex;
		bool wasPercent = _acceptedScaleMode == NodeEnvelopeScaleMode.MultiplyPercent;
		bool isPercent = next == NodeEnvelopeScaleMode.MultiplyPercent;
		if (wasPercent == isPercent)
		{
			_acceptedScaleMode = next;
			return;
		}
		TextBox field = _scaleTime;
		try
		{
			double Convert(TextBox box, string label)
			{
				field = box;
				double original = ParseDisplayBound(box, label);
				double converted = isPercent ? original * 100 : original / 100;
				if (!double.IsFinite(converted) || (original != 0 && converted == 0))
					throw new ArgumentException($"{label} is outside the representable conversion range.");
				return converted;
			}
			double time = Convert(_scaleTime, "Scale Time");
			double value = Convert(_scaleValue, "Scale Value");
			_scaleTime.Text = time.ToString("R", CultureInfo.InvariantCulture);
			_scaleValue.Text = value.ToString("R", CultureInfo.InvariantCulture);
			_acceptedScaleMode = next;
		}
		catch (ArgumentException error)
		{
			_changingScaleMode = true;
			try { _scaleMode.SelectedIndex = (int)_acceptedScaleMode; }
			finally { _changingScaleMode = false; }
			FocusRejectedText(field, error.Message);
		}
	}

	private void ScaleEnvelope()
	{
		if (_loadingFields || _publishing) return;
		double time, value;
		try { time = ParseDisplayBound(_scaleTime, "Scale Time"); }
		catch (ArgumentException error) { FocusRejectedText(_scaleTime, error.Message); return; }
		try { value = ParseDisplayBound(_scaleValue, "Scale Value"); }
		catch (ArgumentException error) { FocusRejectedText(_scaleValue, error.Message); return; }
		_graph.FinishKeyboardGesture();
		if (!TryCommitNodes())
		{
			_message.Text = "Correct invalid node data before scaling the Envelope.";
			if (TopLevel.GetTopLevel(this) is not null) FocusFirstInvalidLine();
			return;
		}
		try
		{
			var result = NodeEnvelopeScale.Transform(_envelope, _acceptedScaleMode, time, value,
				_graph.SelectedNodeIndex);
			if (_envelope.Nodes.SequenceEqual(result.Nodes)
				&& _envelope.SustainStartIndex == result.SustainStart
				&& _envelope.SustainEndIndex == result.SustainEnd)
			{
				_message.Text = "Scale leaves the Envelope unchanged.";
				return;
			}
			var state = _lineState.ReplaceTransformed(result.Nodes, result.FirstRetainedIndex, result.InsertedZero);
			_publishing = true;
			try
			{
				CommitDomainEdit(_scaleButton, result.Selected, () =>
					EnvelopeDocumentEditor.UpdateNodeEnvelope(_workspace, _envelope, result.Nodes,
						result.SustainStart, result.SustainEnd, _envelope.SustainLoopMode));
			}
			finally { _publishing = false; }
			ShowLineState(state);
			SyncSustainAfterCurveEdit();
			_graph.RefreshFromEnvelope();
			_graph.SelectNode(result.Selected);
			HighlightSelectedNodeLine();
			_message.Text = "Envelope scaled.";
			_changed($"Updated envelope {_envelope.Name}");
		}
		catch (Exception error) { _message.Text = error.Message; }
		finally { NotifyHistoryStateChanged(); }
	}

	private bool PrepareGraphEdit()
	{
		TryCommitNodes();
		return !_lineState.IsDesynchronized
			&& _nodesInput.Text == _loadedNodesText;
	}

	private bool CanEditGraphNode(int index)
	{
		if (_lineState.IsDesynchronized) return false;
		if (!_lineState.IsInvalid(index)) return true;
		FlashInvalidNode(index);
		return false;
	}

	private bool CommitGraphEdit(NodeEnvelopeGraphEdit edit)
	{
		if (_lineState.IsDesynchronized) return false;
		// Deleting zero rebases every remaining node. Do not indirectly
		// change an invalid node's time while its raw line is unresolved.
		if (edit.DeletedIndex == 0 && _lineState.HasErrors)
		{
			int invalid = Enumerable.Range(0, _lineState.Count).First(_lineState.IsInvalid);
			FlashInvalidNode(invalid);
			_message.Text = "Correct invalid node data before deleting the zero-time node.";
			return false;
		}
		if (edit.DeletedIndex is int deleted && !CanEditGraphNode(deleted))
			return false;
		if (edit.Nodes.Count == _envelope.Nodes.Count)
			for (int i = 0; i < edit.Nodes.Count; i++)
				if (edit.Nodes[i] != _envelope.Nodes[i] && !CanEditGraphNode(i))
					return false;
		var state = _lineState.ApplyGraphEdit(edit);
		_publishing = true;
		try
		{
			CommitDomainEdit(_graph, edit.SelectedNodeIndex, () =>
				EnvelopeDocumentEditor.UpdateNodeEnvelope(_workspace, _envelope, edit.Nodes,
					edit.SustainStartIndex, edit.SustainEndIndex, _envelope.SustainLoopMode),
				_graph.IsKeyboardNudgeCommit ? EditorEditBoundary.Gesture : EditorEditBoundary.Discrete);
		}
		catch (Exception error)
		{
			ReportHistoryError(error);
			return false;
		}
		finally { _publishing = false; }
		ShowLineState(state);
		SyncSustainAfterCurveEdit();
		NotifyHistoryStateChanged();
		return true;
	}

	private void ReplaceInvalidNodeData()
	{
		ShowLineState(NodeEnvelopeTextState.FromNodes(_envelope.Nodes));
		_graph.RefreshFromEnvelope();
		_graph.FocusNode(Math.Max(0, _graph.SelectedNodeIndex));
		_message.Text = "Node text replaced from the accepted graph.";
		NotifyHistoryStateChanged();
	}

	private void FocusFirstInvalidLine()
	{
		int ordinal = _lineState.FirstErrorOrdinal;
		StopInvalidFlash();
		// Focus first, so :focus has resolved the theme's normal brush.
		// A structural error has no corresponding graph node.
		_nodesInput.Focus();
		if (!_lineState.IsDesynchronized && ordinal >= 0)
			_graph.SelectNode(ordinal);
		if (ordinal < 0)
		{
			// An empty/comment-only list has no offending node line.
			_nodesInput.CaretIndex = 0;
			return;
		}
		SelectTextLine(ordinal);
		StartInvalidFlash(ordinal, _nodesInput.IsFocused);
	}

	private void FlashInvalidNode(int index)
	{
		StopInvalidFlash();
		_graph.SelectNode(index);
		if (!_nodesInput.IsFocused)
		{
			SelectTextLine(index);
			StartInvalidFlash(index, focused: false);
		}
		_message.Text = "Invalid node data: correct the highlighted line first.";
	}

	private void StartInvalidFlash(int ordinal, bool focused)
	{
		_flashingNode = ordinal;
		_flashFocused = focused;
		// Capture the ordinary effective brush, not an assumed accent.
		// The normal theme brush is restored by removing the style class.
		_flashTarget = _nodesInput.SelectionBrush is ISolidColorBrush brush
			? brush.Color : Colors.Gray;
		_invalidSelectionBrush.Color = Colors.Red;
		_nodesInput.Classes.Add("envelope-invalid-flash");
		_invalidFlashClock.Restart();
		_invalidFlashTimer.Start();
	}

	private void AdvanceInvalidFlash()
		=> AdvanceInvalidFlashAt(_invalidFlashClock.Elapsed.TotalSeconds);

	internal void AdvanceInvalidFlashAt(double seconds)
	{
		if (_flashingNode < 0 || seconds >= 2 || _nodesInput.IsFocused != _flashFocused)
		{
			StopInvalidFlash();
			return;
		}
		double t = Math.Clamp(seconds - 1, 0, 1);
		byte Mix(byte from, byte to) => (byte)Math.Round(from + (to - from) * t);
		_invalidSelectionBrush.Color = Color.FromArgb(
			Mix(255, _flashTarget.A), Mix(255, _flashTarget.R),
			Mix(0, _flashTarget.G), Mix(0, _flashTarget.B));
	}

	private void StopInvalidFlash()
	{
		_invalidFlashTimer.Stop();
		_invalidFlashClock.Reset();
		_flashingNode = -1;
		_flashFocused = false;
		_nodesInput.Classes.Remove("envelope-invalid-flash");
	}

	private static double ParseDisplayBound(TextBox box, string label)
	{
		if (!double.TryParse(box.Text, NumberStyles.Float,
			CultureInfo.InvariantCulture, out double number)
			|| !double.IsFinite(number))
			throw new ArgumentException($"{label} must be finite.");
		return number;
	}

	private static int ParseIndex(TextBox box, string label)
	{
		if (!int.TryParse(box.Text, NumberStyles.Integer,
			CultureInfo.InvariantCulture, out int index))
			throw new ArgumentException($"{label} must be a node index.");
		return index;
	}

}
