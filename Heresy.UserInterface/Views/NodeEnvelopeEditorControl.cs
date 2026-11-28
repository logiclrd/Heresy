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
using Avalonia.Styling;
using Avalonia.VisualTree;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;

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
	private readonly NodeEnvelopeGraphControl _graph;
	private bool _loadingFields;
	private bool _publishing;
	private bool _syncingNodeSelection;
	private string? _loadedNodesText;
	private string? _loadedStartText;
	private string? _loadedEndText;
	private string? _loadedVminText;
	private string? _loadedVmaxText;
	private EnvelopeSustainLoopMode _loadedMode;

	private readonly TextBox _nodesInput = new()
	{
		AcceptsReturn = true,
		IsInactiveSelectionHighlightEnabled = true,
		TextWrapping = TextWrapping.NoWrap,
		MinHeight = 125,
		MinWidth = 245,
		FontFamily = FontFamily.Default,
	};
	private readonly TextBox _sustainStart = new() { Width = 90 };
	private readonly TextBox _sustainEnd = new() { Width = 90 };
	private readonly TextBox _vmin = new() { Width = 90 };
	private readonly TextBox _vmax = new() { Width = 90 };
	private readonly ValueRangeLinkToggle _rangeLink = new(false);
	private readonly ComboBox _loopMode = new()
	{
		ItemsSource = Enum.GetValues<EnvelopeSustainLoopMode>(),
		MinWidth = 140,
	};
	private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };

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

		_graph = new NodeEnvelopeGraphControl(workspace, envelope);
		_graph.PrepareEdit = TryCommitNodes;
		_nodesInput.Classes.Add("envelope-node-list");
		// Override only the inactive brush. The normal focused brush
		// continues to come from the active Avalonia theme.
		Styles.Add(new Style(x => x.OfType<TextBox>()
			.Class("envelope-node-list").Not(y => y.Class(":focus")))
		{
			Setters = { new Setter(TextBox.SelectionBrushProperty, Brushes.Gray) },
		});
		_graph.SelectionChanged += (_, _) => HighlightSelectedNodeLine();
		_nodesInput.PropertyChanged += (_, e) =>
		{
			if (e.Property == TextBox.CaretIndexProperty
				|| e.Property == TextBox.TextProperty)
				SyncGraphSelectionFromCaret();
		};
		_nodesInput.GotFocus += (_, _) => SyncGraphSelectionFromCaret();
		_graph.EnvelopeChanged += (_, _) =>
		{
			RefreshFromEnvelope();
			_message.Text = "Envelope updated from graph.";
			_changed($"Updated envelope {_envelope.Name}");
		};

		// The complete node text is one atomic field, independent of
		// the adjacent parameter fields. Accept it on focus loss.
		_nodesInput.LostFocus += (_, _) =>
		{
			if (TryCommitNodes()) HighlightSelectedNodeLine();
		};
		_nodesInput.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
		{
			int index = NodeIndexAtCaret();
			if (index < 0)
				return;
			e.Handled = true;
			// Save the ordinal before canonical formatting removes blank
			// lines or changes the length of the numeric strings.
			if (TryCommitNodes())
				_graph.FocusNode(index);
		}, RoutingStrategies.Bubble, handledEventsToo: true);
		_sustainStart.LostFocus += (_, _) => TryCommitField(_sustainStart);
		_sustainEnd.LostFocus += (_, _) => TryCommitField(_sustainEnd);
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
			Text = "One time,value pair per line; start at time 0, with strictly "
				+ "increasing times. Values may be negative or greater than 1.",
			TextWrapping = TextWrapping.Wrap,
		});
		form.Children.Add(_nodesInput);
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
		AddField(controls, "Sustain start index", _sustainStart, 0, 0);
		AddField(controls, "Sustain end index", _sustainEnd, 0, 2);
		AddField(controls, "Loop mode", _loopMode, 1, 0);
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
		TryCommitPendingFields();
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
		=> _nodesInput.Text != _loadedNodesText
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
		return valid;
	}

	/// <summary>Each field commits against the currently accepted shared
	/// Envelope, without reparsing raw node text or applying unrelated
	/// pending inputs from this editor.</summary>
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
				? ParseIndex(_sustainStart, "Sustain start")
				: _envelope.SustainStartIndex;
			int end = ReferenceEquals(field, _sustainEnd)
				? ParseIndex(_sustainEnd, "Sustain end")
				: _envelope.SustainEndIndex;
			EnvelopeSustainLoopMode mode = ReferenceEquals(field, _loopMode)
				? _loopMode.SelectedItem is EnvelopeSustainLoopMode selected
					? selected
					: throw new ArgumentException("Select a sustain loop mode.")
				: _envelope.SustainLoopMode;
			double vmin = ReferenceEquals(field, _vmin)
				? ParseDisplayBound(_vmin, "Vmin")
				: _envelope.Vmin;
			double vmax = ReferenceEquals(field, _vmax)
				? ParseDisplayBound(_vmax, "Vmax")
				: _envelope.Vmax;
			bool linked = _rangeLink.IsChecked == true;
			if (linked && ReferenceEquals(field, _vmin))
				vmax = -vmin;
			else if (linked && ReferenceEquals(field, _vmax))
				vmin = -vmax;

			uint before = _workspace.Document.DocumentRevision;
			_publishing = true;
			try
			{
				EnvelopeDocumentEditor.UpdateNodeEnvelope(
					_workspace, _envelope, _envelope.Nodes, start, end,
					mode, vmin, vmax);
			}
			finally { _publishing = false; }
			SyncFieldFromEnvelope(field);
			if (linked && ReferenceEquals(field, _vmin))
				SyncFieldFromEnvelope(_vmax);
			else if (linked && ReferenceEquals(field, _vmax))
				SyncFieldFromEnvelope(_vmin);
			if (ReferenceEquals(field, _vmin) || ReferenceEquals(field, _vmax))
				_graph.RefreshFromEnvelope();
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
				EnvelopeDocumentEditor.UpdateNodeEnvelope(_workspace, _envelope,
					_envelope.Nodes, _envelope.SustainStartIndex,
					_envelope.SustainEndIndex, _envelope.SustainLoopMode,
					centered.Minimum, centered.Maximum);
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
			_graph.RefreshFromEnvelope();
			_loadedNodesText = _nodesInput.Text = string.Join("\n",
				_envelope.Nodes.Select(node =>
					node.Time.TotalSeconds.ToString("G17",
						CultureInfo.InvariantCulture)
					+ ", "
					+ node.Value.ToString("G17", CultureInfo.InvariantCulture)));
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
	}

	// A draft maps to the accepted graph only when its complete parsed
	// list still has the same ordered time identities. New/moved/deleted
	// nodes acquire their graph identity only on successful acceptance.
	private bool HasNodeLineMapping()
	{
		if (_nodesInput.Text == _loadedNodesText) return true;
		try
		{
			var draft = ParseNodes(_nodesInput.Text);
			return draft.Count == _envelope.Nodes.Count
				&& draft.Select(n => n.Time).SequenceEqual(_envelope.Nodes.Select(n => n.Time));
		}
		catch (ArgumentException) { return false; }
	}

	private void SyncGraphSelectionFromCaret()
	{
		if (_loadingFields || _publishing || _syncingNodeSelection || !_nodesInput.IsFocused)
			return;
		_syncingNodeSelection = true;
		try
		{
			_graph.SelectNode(HasNodeLineMapping() ? NodeIndexAtCaret() : -1);
		}
		finally { _syncingNodeSelection = false; }
	}

	private void HighlightSelectedNodeLine()
	{
		if (_loadingFields || _publishing || _syncingNodeSelection
			|| _nodesInput.IsFocused || !HasNodeLineMapping())
			return;
		_syncingNodeSelection = true;
		try
		{
			int index = _graph.SelectedNodeIndex;
			int offset = 0, ordinal = 0;
			foreach (string line in (_nodesInput.Text ?? "").Split('\n'))
			{
				if (!string.IsNullOrWhiteSpace(line) && ordinal++ == index)
				{
					int length = line.TrimEnd('\r').Length;
					_nodesInput.CaretIndex = offset + length;
					_nodesInput.SelectionStart = offset;
					_nodesInput.SelectionEnd = offset + length;
					return;
				}
				offset += line.Length + 1;
			}
			_nodesInput.SelectionStart = _nodesInput.SelectionEnd = _nodesInput.CaretIndex;
		}
		finally { _syncingNodeSelection = false; }
	}

	// Blank lines are not nodes. Count nonblank lines before the caret
	// using the same convention as ParseNodes (including CRLF input).
	private int NodeIndexAtCaret()
	{
		string text = _nodesInput.Text ?? "";
		int caret = Math.Clamp(_nodesInput.CaretIndex, 0, text.Length);
		int offset = 0, node = 0;
		foreach (string line in text.Split('\n'))
		{
			bool nonblank = !string.IsNullOrWhiteSpace(line);
			if (caret <= offset + line.Length)
				return nonblank ? node : -1;
			if (nonblank) node++;
			offset += line.Length + 1;
		}
		return -1;
	}

	/// <summary>Accept only the raw node list; never the adjacent drafts.
	/// Invalid text remains editable and never modifies the accepted graph.</summary>
	private bool TryCommitNodes()
	{
		if (_loadingFields || _publishing || _nodesInput.Text == _loadedNodesText)
			return true;
		try
		{
			int selected = NodeIndexAtCaret();
			List<EnvelopeNode> nodes = ParseNodes(_nodesInput.Text);
			uint before = _workspace.Document.DocumentRevision;
			_publishing = true;
			try
			{
				EnvelopeDocumentEditor.UpdateNodeEnvelope(
					_workspace, _envelope, nodes,
					_envelope.SustainStartIndex, _envelope.SustainEndIndex,
					_envelope.SustainLoopMode);
			}
			finally { _publishing = false; }
			_loadingFields = true;
			try
			{
				_loadedNodesText = _nodesInput.Text = string.Join("\n",
					_envelope.Nodes.Select(node =>
						node.Time.TotalSeconds.ToString("G17",
							CultureInfo.InvariantCulture)
						+ ", "
						+ node.Value.ToString("G17", CultureInfo.InvariantCulture)));
			}
			finally { _loadingFields = false; }
			_graph.RefreshFromEnvelope();
			_graph.SelectNode(selected);
			HighlightSelectedNodeLine();
			_message.Text = "Envelope nodes updated.";
			if (_workspace.Document.DocumentRevision != before)
				_changed($"Updated envelope {_envelope.Name}");
			return true;
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
			return false;
		}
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

	private static List<EnvelopeNode> ParseNodes(string? input)
	{
		List<EnvelopeNode> nodes = [];
		foreach (string line in (input ?? "").Split('\n'))
		{
			if (string.IsNullOrWhiteSpace(line))
				continue;
			string[] parts = line.Trim().Split(',');
			if (parts.Length != 2
				|| !double.TryParse(parts[0].Trim(), NumberStyles.Float,
					CultureInfo.InvariantCulture, out double seconds)
				|| !double.IsFinite(seconds)
				|| seconds < 0
				|| !double.TryParse(parts[1].Trim(), NumberStyles.Float,
					CultureInfo.InvariantCulture, out double value)
				|| !double.IsFinite(value))
				throw new ArgumentException(
					$"Invalid node {nodes.Count}: expected finite time,value pair.");
			TimeSpan time;
			try { time = TimeSpan.FromSeconds(seconds); }
			catch (OverflowException ex)
			{
				throw new ArgumentException(
					$"Node {nodes.Count} time is out of range.", ex);
			}
			nodes.Add(new EnvelopeNode(time, value));
		}
		return nodes;
	}
}
