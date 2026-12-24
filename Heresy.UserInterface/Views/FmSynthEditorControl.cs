using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Filters;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Instruments;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.FmEditing;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Styling;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Main-workspace editor for persistent FM-synthesized sound sources. Semantic
/// graph mutations flow through FmSynthDocumentEditor; the canvas owns only
/// transient drag state.
/// </summary>
public sealed partial class FmSynthEditorControl : UserControl, IEditorHistoryCommands
{
	private readonly DocumentWorkspace _workspace;
	private readonly FmSynthDefinition _synth;
	private readonly Action _close;
	private readonly Action<string> _changed;
	private readonly Func<Task>? _publishSynthEditAsync;
	private uint _lastNotifiedAudioRevision;
	internal readonly FmSynthGraphCanvas _canvas;
	private readonly PianoPreviewPlaybackController _previewPlayback;
	private readonly PianoTestControl _pianoTest;
    internal PianoPreviewPlaybackController PreviewPlayback => _previewPlayback;
    internal PianoTestControl PianoTest => _pianoTest;
	private readonly Dictionary<ObjectId, Window> _sharedVolumeEditors = [];
	internal IReadOnlyDictionary<ObjectId, Window> SharedVolumeEditorsForTesting
		=> new System.Collections.ObjectModel.ReadOnlyDictionary<ObjectId, Window>(_sharedVolumeEditors);
	private bool _embeddedScriptPromptInProgress;
	public IScriptSourceEditor? ActiveScriptSourceEditor =>
		_inspector.Children.OfType<ScriptEnvelopeEditorControl>().FirstOrDefault();

	internal readonly StackPanel _inspector =
		new()
		{
			Spacing = 8,
			Margin = new Thickness(10),
		};
	internal readonly TextBlock _message =
		new()
		{
			TextWrapping = TextWrapping.Wrap,
		};

	private int? _selectedNodeId;
	internal int? SelectedNodeIdForTesting => _selectedNodeId;

	// Override only the selection identity, without rebuilding the inspector.
	internal void SetSelectedNodeIdForTesting(int? id) => _selectedNodeId = id;
	private FmSynthConnectionCandidate? _selectedConnection;
	internal FmSynthConnectionCandidate? SelectedConnectionForTesting => _selectedConnection;
	// The selected Filter's embedded inspector survives shared-definition
	// commits: replacing it would silently discard an unsaved per-use draft.
	private int? _activeFilterInspectorNodeId;
	private FilterInstanceEditorControl? _activeFilterInstanceEditor;
	private StackPanel? _activeFilterStageSummary;

	public FmSynthEditorControl(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		Action close,
		Action<string> changed,
		PatternLiveAuditionActions? liveAudition = null,
		Func<Task>? publishSynthEditAsync = null)
	{
		_workspace =
			workspace
				?? throw new ArgumentNullException(nameof(workspace));
		_synth =
			synth
				?? throw new ArgumentNullException(nameof(synth));
		_close =
			close
				?? throw new ArgumentNullException(nameof(close));
		ArgumentNullException.ThrowIfNull(changed);
		_historyDocument = workspace.Document;
		_publishSynthEditAsync = publishSynthEditAsync;
		_lastNotifiedAudioRevision = workspace.Document.AudioRevision;
		_changed = message =>
		{
			changed(message);
			if (_historyRestartNotice)
			{
				_historyRestartNotice = false;
				_message.Text = "Earlier Synth history was invalidated by an external song edit. A new history starts with this edit.";
			}
			uint revision = _workspace.Document.AudioRevision;
			if (revision == _lastNotifiedAudioRevision)
				return; // presentation-only changes must not publish
			_lastNotifiedAudioRevision = revision;
			if (_publishSynthEditAsync is not null)
				_ = PublishCommittedEditAsync();
		};
		_previewPlayback = new PianoPreviewPlaybackController(
			synth.Id, PianoPreviewPlaybackController.SynthVoiceIdBase,
			liveAudition, onError: error => _message.Text = error);
		_pianoTest = new PianoTestControl(
			_previewPlayback.HandleAsync,
			() => _previewPlayback.HasVoices,
			_previewPlayback.StopOwnVoicesAsync);

		_canvas =
			new FmSynthGraphCanvas(
				synth,
				SelectNode,
				MoveNode,
				ConnectNodes,
				EditConnectionWaypoints,
				SelectConnection,
				document: _workspace.Document);
		_canvas.SelectionDeferred = () => _embeddedScriptPromptInProgress;
		_selectedNodeId =
			synth.Graph.OutputNodeId;
		ApplyGraphSelection();
		// Only graph focus should delete graph nodes. Inspector TextBoxes
		// retain their normal Delete-key text editing behavior.
		_canvas.KeyDown += OnGraphKeyDown;
		_canvas.PointerGestureStateChanged += (_, _) => NotifyHistory();
		// A modeless shared-envelope editor must not outlive the Synth
		// preview's view; leaving this view still stops its voices.
		DetachedFromVisualTree += (_, _) =>
		{
			_ = _previewPlayback.CloseAsync();
			// Parent navigation normally preflights this; retain a final
			// best-effort commit if another host detaches us unexpectedly.
			if (!_historyEnded)
			{
				TryCommitPendingFilterChanges();
				TryCommitPendingEnvelopeFields();
				EndHistorySession();
			}
			foreach (Window editor in _sharedVolumeEditors.Values.ToArray())
				editor.Close();
			_sharedVolumeEditors.Clear();
			foreach (var host in _sharedFilterEditors.Values.ToArray())
				host.Window.Close();
			_sharedFilterEditors.Clear();
		};
		AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
		Content = BuildContent();
		RebuildInspector();
	}

	private Control BuildContent()
	{
		Button back =
			new()
			{
				Content = "← Document",
				MinWidth = 100,
			};
		EditorBackNavigation.Bind(this, back, () =>
		{
			if (TryDeferScriptSourceNavigation(() =>
			{
				if (TryCommitPendingFilterChanges())
					_close();
			}))
				return;
			if (TryCommitPendingFilterChanges())
				_close();
		});

		TextBlock title =
			new()
			{
				Text = _synth.Name,
				FontSize = 20,
				FontWeight = FontWeight.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
			};

		DockPanel header =
			new()
			{
				Margin = new Thickness(10, 8),
			};
		DockPanel.SetDock(back, Dock.Left);
		header.Children.Add(back);
		header.Children.Add(title);

		StackPanel addButtons =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 6,
				Margin = new Thickness(10, 4, 10, 8),
			};
		addButtons.Children.Add(
			Button(
				"+ Constant",
				AddConstant));
		addButtons.Children.Add(
			Button(
				"+ Oscillator",
				AddOscillator));
		addButtons.Children.Add(Button("+ Noise", AddNoise));
		addButtons.Children.Add(Button("+ Source", AddSoundSource));
		addButtons.Children.Add(
			Button(
				"+ Envelope",
				AddEnvelope));
		addButtons.Children.Add(
			Button(
				"+ Operator",
				AddOperator));
		addButtons.Children.Add(Button("+ Filter", AddFilter));
		addButtons.Children.Add(Button("+ Multi", AddMulti));

		StackPanel top = new();
		top.Children.Add(header);
		top.Children.Add(addButtons);
		top.Children.Add(BuildAuditionArea());

		ScrollViewer graphScroll =
			new()
			{
				Content = _canvas,
				HorizontalScrollBarVisibility =
					ScrollBarVisibility.Auto,
				VerticalScrollBarVisibility =
					ScrollBarVisibility.Auto,
			};

		// Geometry (node bodies + fully routed edges + four 20-DIP
		// margins) determines the graph's scrollable content size.
		_canvas.AttachScrollViewer(graphScroll);

		ScrollViewer inspectorScroll =
			new()
			{
				Content = _inspector,
				Width = 470,
				HorizontalScrollBarVisibility =
					ScrollBarVisibility.Disabled,
				VerticalScrollBarVisibility =
					ScrollBarVisibility.Auto,
			};

		Border inspectorBorder =
			new()
			{
				BorderBrush = Brushes.Gray,
				BorderThickness =
					new Thickness(
						1,
						0,
						0,
						0),
				Child = inspectorScroll,
			};

		Grid body = new();
		body.ColumnDefinitions.Add(
			new ColumnDefinition(
				new GridLength(
					1,
					GridUnitType.Star)));
		body.ColumnDefinitions.Add(
			new ColumnDefinition(
				GridLength.Auto));
		Grid.SetColumn(
			graphScroll,
			0);
		Grid.SetColumn(
			inspectorBorder,
			1);
		body.Children.Add(graphScroll);
		body.Children.Add(inspectorBorder);

		Border messageBorder =
			new()
			{
				Padding =
					new Thickness(
						10,
						5),
				Child = _message,
			};

		DockPanel root = new();
		DockPanel.SetDock(
			top,
			Dock.Top);
		DockPanel.SetDock(
			messageBorder,
			Dock.Bottom);
		root.Children.Add(top);
		root.Children.Add(messageBorder);
		root.Children.Add(body);
		return root;
	}

	private Control BuildAuditionArea() => _pianoTest;

	internal void AddConstant()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			(double X, double Y) =
				NextSpawnPosition();
			int id =
				EditGraphResult(() => FmSynthDocumentEditor.AddConstantNode(
					_workspace,
					_synth,
					value: 0.0,
					X,
					Y), _selectedNodeId, added => added);
			AfterAddedNode(
				id,
				$"Added FM constant node #{id}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private void AddOscillator()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			(double X, double Y) =
				NextSpawnPosition();
			int id =
				EditGraphResult(() => FmSynthDocumentEditor.AddOscillatorNode(
					_workspace,
					_synth,
					FmOscillatorWaveform.Sine,
					frequencyHz: 440.0,
					x: X,
					y: Y), _selectedNodeId, added => added);
			AfterAddedNode(
				id,
				$"Added FM oscillator node #{id}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	internal void AddNoise()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			(double x, double y) = NextSpawnPosition();
			int id = EditGraphResult(() => FmSynthDocumentEditor.AddNoiseNode(_workspace, _synth, x, y), _selectedNodeId, added => added);
			AfterAddedNode(id, $"Added FM white-noise node #{id}");
		}
		catch (Exception ex) { _message.Text = ex.Message; }
	}

	private void AddSoundSource()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			(double x, double y) = NextSpawnPosition();
			int id = EditGraphResult(() => FmSynthDocumentEditor.AddSoundSourceNode(
				_workspace, _synth, x, y), _selectedNodeId, added => added);
			AfterAddedNode(id, $"Added unassigned FM source node #{id}");
		}
		catch (Exception ex) { _message.Text = ex.Message; }
	}

	private void AddEnvelope()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			// New envelope nodes intentionally begin unassigned, even if
			// this song already contains reusable envelope definitions.
			(double X, double Y) = NextSpawnPosition();
			int id = EditGraphResult(() => FmSynthDocumentEditor.AddEnvelopeNode(
				_workspace, _synth, ObjectId.None, X, Y), _selectedNodeId, added => added);
			AfterAddedNode(id,
				$"Added unassigned FM envelope node #{id}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	internal void AddMulti()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			(double x, double y) = NextSpawnPosition();
			int id = EditGraphResult(() => FmSynthDocumentEditor.AddMultiNode(
				_workspace, _synth, x, y), _selectedNodeId, added => added);
			AfterAddedNode(id, $"Added FM Multi node #{id}");
		}
		catch (Exception ex) { _message.Text = ex.Message; }
	}

	private void AddFilter()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			(double x, double y) = NextSpawnPosition();
			int id = EditGraphResult(() => FmSynthDocumentEditor.AddFilterNode(
				_workspace, _synth, x, y), _selectedNodeId, added => added);
			AfterAddedNode(id, $"Added unassigned FM Filter node #{id}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	internal void AddOperator()
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			int input =
				_selectedNodeId
					?? _synth.Graph.OutputNodeId;
			(double X, double Y) =
				NextSpawnPosition();
			int id =
				EditGraphResult(() => FmSynthDocumentEditor.AddOperatorNode(
					_workspace,
					_synth,
					FmOperatorKind.Add,
					[input],
					X,
					Y), _selectedNodeId, added => added);
			AfterAddedNode(
				id,
				$"Added FM operator node #{id}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	/// <summary>Validate and publish the outgoing Filter's pending overrides
	/// before switching editors, nodes, or closing the owning window.</summary>
	public bool TryCommitPendingFilterChanges() => TryCommitPendingFilterChangesCore(allowScriptDraft: false);

	private bool TryCommitPendingFilterChangesCore(bool allowScriptDraft)
	{
		if (_embeddedHistoryScript is { } script && !script.FlushEnvelopeHistory()) return false;
		if (!TryCommitHistoryFields() || !TryCommitInspectorEnvelopeFields())
			return false;
		if (!allowScriptDraft && ActiveScriptSourceEditor is { HasUnsavedScriptSource: true })
		{
			_message.Text = "The embedded Script Envelope has unsaved source. "
				+ "Save it or use its Back button to discard before changing the graph.";
			return false;
		}
		if (_activeFilterInstanceEditor is not FilterInstanceEditorControl editor
			|| editor.TryCommitPendingChanges())
			return true;
		_message.Text = "Cannot leave this Filter node: its unapplied overrides "
			+ "could not be committed. Correct the invalid or stale draft, "
			+ "then Apply or Reload the configuration.";
		return false;
	}

	private bool TryDeferScriptSourceNavigation(Action continueNavigation)
	{
		IScriptSourceEditor? editor = ActiveScriptSourceEditor;
		if (editor is null || !editor.HasUnsavedScriptSource)
			return false;
		if (_embeddedScriptPromptInProgress)
			return true;
		if (TopLevel.GetTopLevel(this) is not Window owner)
		{
			_message.Text = "Save this Script Envelope before changing nodes.";
			return true;
		}
		// Mark the selection deferred before returning to the graph's
		// PointerPressed handler. It must not acquire a new drag capture.
		_embeddedScriptPromptInProgress = true;
		Dispatcher.UIThread.Post(() =>
			_ = ConfirmEmbeddedSourceThenContinueAsync(editor, owner, continueNavigation));
		return true;
	}

	private async Task ConfirmEmbeddedSourceThenContinueAsync(
		IScriptSourceEditor editor, Window owner, Action continueNavigation)
	{
		try
		{
			if (_historyEnded || !ReferenceEquals(ActiveScriptSourceEditor, editor)
				|| !ReferenceEquals(TopLevel.GetTopLevel(this), owner))
				return;
			// The original pointer event has unwound. Cancel any prior
			// gesture and restore the authoritative selection before modal show.
			_canvas.CancelPointerGesture();
			ApplyGraphSelection();
			bool canLeave = await ScriptSourceLeaveGuard.CanProceedAsync(
				editor,
				async () =>
				{
					UnsavedScriptSourceDialog dialog =
						new(editor.ScriptSourceDisplayName, includesReleaseLimit: true);
					return await dialog.ShowAuditionDialog<UnsavedChangesChoice?>(owner)
						?? UnsavedChangesChoice.Cancel;
				});
			if (canLeave && ReferenceEquals(ActiveScriptSourceEditor, editor))
			{
				_embeddedScriptPromptInProgress = false;
				continueNavigation();
			}
		}
		finally
		{
			_embeddedScriptPromptInProgress = false;
		}
	}

	internal void SelectNode(
		int nodeId)
	{
		if (TryDeferScriptSourceNavigation(() => SelectNode(nodeId)))
			return;
		if (!TryCommitPendingFilterChanges())
		{
			ApplyGraphSelection();
			return;
		}
		_selectedNodeId = nodeId;
		_selectedConnection = null;
		ApplyGraphSelection();
		RebuildInspector();
	}

	internal void SelectConnection(FmSynthConnectionCandidate connection)
	{
		if (TryDeferScriptSourceNavigation(() => SelectConnection(connection)))
			return;
		if (!TryCommitPendingFilterChanges())
		{
			ApplyGraphSelection();
			return;
		}
		_selectedNodeId = null;
		_selectedConnection = connection;
		ApplyGraphSelection();
		RebuildInspector();
	}

	/// <summary>Reconcile the exclusive editor selection with the current
	/// graph after any rewire or parameter update. A stale wire must never
	/// permit Delete to affect a new occupant of its former input slot.</summary>
	private void ApplyGraphSelection()
	{
		if (_selectedConnection is FmSynthConnectionCandidate connection)
		{
			FmSynthNode? target = _synth.Graph.Nodes.FirstOrDefault(
				node => node.Id == connection.TargetNodeId);
			if (target is not null
				&& FmSynthConnectionPorts.GetConnectedInputs(target).Any(
					input => input.Index == connection.TargetInputIndex
						&& input.SourceId == connection.SourceNodeId))
			{
				_canvas.SetSelectedConnection(connection);
				return;
			}
			_selectedConnection = null;
		}
		_canvas.SetSelectedNode(_selectedNodeId);
	}

	internal void MoveNode(
		int nodeId,
		double x,
		double y)
	{
		try
		{
			EditGraph(() => FmSynthDocumentEditor.MoveNode(_workspace, _synth, nodeId, x, y), nodeId);
			_changed(
				$"Moved FM node #{nodeId}");
			_canvas.Refresh();
			ApplyGraphSelection();
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
			_canvas.Refresh();
			ApplyGraphSelection();
		}
	}

	internal void ConnectNodes(
		int sourceNodeId,
		int targetNodeId,
		int targetInputIndex)
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			uint previousRevision = _workspace.Document.AudioRevision;
			EditGraph(() => FmSynthDocumentEditor.ConnectNodes(_workspace, _synth, sourceNodeId, targetNodeId, targetInputIndex), targetNodeId);
			if (_workspace.Document.AudioRevision != previousRevision)
			{
				AfterGraphChange(
					targetNodeId,
					$"Connected FM node #{sourceNodeId} to #{targetNodeId}, input {targetInputIndex + 1}");
			}
		}
		catch (Exception ex)
		{
			_message.Text = $"Cannot connect FM nodes: {ex.Message}";
			_canvas.Refresh();
			ApplyGraphSelection();
		}
	}

	private void EditConnectionWaypoints(
		int sourceNodeId,
		int targetNodeId,
		int targetInputIndex,
		IReadOnlyList<FmSynthRoutePoint> waypoints)
	{
		try
		{
			if (waypoints.Count == 0)
			{
				EditGraph(() => FmSynthDocumentEditor.ClearRoutingHint(_workspace, _synth, targetNodeId, targetInputIndex), targetNodeId);
			}
			else
			{
				EditGraph(() => FmSynthDocumentEditor.SetRoutingHint(_workspace, _synth, sourceNodeId, targetNodeId, targetInputIndex, waypoints), targetNodeId);
			}

			_canvas.Refresh();
			ApplyGraphSelection();
			_changed($"Updated waypoints into FM node #{targetNodeId}");
		}
		catch (Exception ex)
		{
			_message.Text = $"Could not edit FM connection: {ex.Message}";
			_canvas.Refresh();
			ApplyGraphSelection();
		}
	}

	// An inspector rebuild replaces controls, not the user's tool session.
	// Key by shared Envelope identity, independent of graph node/history.
	private readonly Dictionary<ObjectId, NodeEnvelopeEditorControl.ScaleToolState> _envelopeScaleTools = [];

	private void RebuildInspector()
	{
		// Other graph updates may rebuild this panel without a selection
		// transition. Preserve an unfinished shared Script Envelope buffer.
		if (!_historyReplaying && ActiveScriptSourceEditor is { HasUnsavedScriptSource: true })
		{
			_message.Text = "Save or discard the embedded Script Envelope "
				+ "source before rebuilding its inspector.";
			return;
		}
		if (!_historyReplaying && !TryCommitInspectorEnvelopeFields())
			return;
		_historyControls.Clear();
		_historyTexts.Clear();
		if (_embeddedHistoryEnvelope is { } outgoingEnvelope)
			_envelopeScaleTools[outgoingEnvelope.HistoryObjectId] = outgoingEnvelope.CaptureScaleToolState();
		_embeddedHistoryEnvelope = null;
		_embeddedHistoryScript?.EndHistorySession();
		_embeddedHistoryScript = null;
		_embeddedScriptDefinition = null;
		_activeFilterInspectorNodeId = null;
		_activeFilterInstanceEditor = null;
		_activeFilterStageSummary = null;
		_inspector.Children.Clear();

		FmSynthNode? node =
			_selectedNodeId.HasValue
				? _synth.Graph.Nodes
					.FirstOrDefault(candidate =>
						candidate.Id == _selectedNodeId.Value)
				: null;
		if (node is null)
		{
			_inspector.Children.Add(
				new TextBlock
				{
					Text = "Select an FM node to edit its parameters.",
					TextWrapping = TextWrapping.Wrap,
				});
			return;
		}

		_inspector.Children.Add(
			new TextBlock
			{
				Text =
					$"Node #{node.Id}: {NodeName(node)}",
				FontSize = 17,
				FontWeight = FontWeight.SemiBold,
			});

		if (node.Id == _synth.Graph.OutputNodeId)
		{
			_inspector.Children.Add(
				new TextBlock
				{
					Text = "Current graph output",
					FontWeight = FontWeight.SemiBold,
				});
		}
		else
		{
			_inspector.Children.Add(
				Button(
					"Make output",
					() =>
					{
						if (!TryCommitPendingFilterChanges())
							return;
						try
						{
							EditGraph(() => FmSynthDocumentEditor.SetOutputNode(_workspace, _synth, node.Id), node.Id);
							AfterGraphChange(
								node.Id,
								$"Set FM output to node #{node.Id}");
						}
						catch (Exception ex)
						{
							_message.Text = ex.Message;
						}
					}));
		}

		switch (node)
		{
			case FmNoiseNode noise:
				AddNoiseInspector(noise);
				break;

			case FmConstantNode constant:
				AddConstantInspector(
					constant);
				break;

			case FmOscillatorNode oscillator:
				AddOscillatorInspector(
					oscillator);
				break;

			case FmSoundSourceNode source:
				AddSoundSourceInspector(source);
				break;

			case FmEnvelopeNode envelope:
				AddEnvelopeInspector(
					envelope);
				break;

			case FmFilterNode filter:
				AddFilterInspector(filter);
				break;

			case FmMultiNode multi:
				AddMultiInspector(multi);
				break;

			case FmOperatorNode op:
				AddOperatorInspector(
					op);
				break;
		}

		Button remove =
			Button(
				"Remove node",
				() => RemoveNode(node.Id));
		_inspector.Children.Add(
			new Separator());
		_inspector.Children.Add(remove);
	}

	/// <summary>
	/// The graph holds keyboard focus after node selection. Never subscribe
	/// at the entire editor level: Delete in an inspector TextBox must edit
	/// its text rather than remove a selected graph node.
	/// </summary>
	private void OnGraphKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled || e.Key != Key.Delete
			|| e.KeyModifiers != KeyModifiers.None)
			return;

		if (_selectedConnection is FmSynthConnectionCandidate connection)
		{
			e.Handled = true;
			RemoveConnection(connection);
			return;
		}
		if (_selectedNodeId is not int nodeId
			|| !_synth.Graph.Nodes.Any(node => node.Id == nodeId))
			return;

		e.Handled = true;
		RemoveNode(nodeId);
	}

	private void RemoveConnection(FmSynthConnectionCandidate connection)
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			EditGraph(() => FmSynthDocumentEditor.DisconnectConnection(_workspace, _synth, connection.SourceNodeId, connection.TargetNodeId, connection.TargetInputIndex), connection.TargetNodeId);
			AfterGraphChange(null,
				$"Disconnected FM connection #{connection.SourceNodeId} to "
				+ $"#{connection.TargetNodeId}, input {connection.TargetInputIndex + 1}");
		}
		catch (Exception ex)
		{
			_message.Text = $"Cannot disconnect FM connection: {ex.Message}";
			ApplyGraphSelection();
		}
	}

	/// <summary>The button and Delete key share identical graph mutation,
	/// selection, notification and failure semantics.</summary>
	internal void RemoveNode(int nodeId)
	{
		if (!TryCommitPendingFilterChanges())
			return;
		try
		{
			EditGraph(() => FmSynthDocumentEditor.RemoveNode(_workspace, _synth, nodeId), nodeId, () => _synth.Graph.OutputNodeId);
			AfterGraphChange(
				_synth.Graph.OutputNodeId,
				$"Removed FM node #{nodeId}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private void AddNoiseInspector(FmNoiseNode node)
	{
		_inspector.Children.Add(new TextBlock
		{
			Text = "White noise at the native output sample rate (no Frequency Hz). Use graph Filter nodes to shape the spectrum.",
			TextWrapping = TextWrapping.Wrap,
		});
		TextBox minimum = NumberBox(node.Minimum);
		TextBox maximum = NumberBox(node.Maximum);
		AddValueRangeFields(minimum, maximum, node.Minimum, node.Maximum,
			() =>
			{
				FmNoiseNode live = (FmNoiseNode)CurrentNode(node.Id);
				return (live.Minimum, live.Maximum);
			},
			(min, max) => UpdateNoise(node.Id, min, max));
	}

	/// <summary>Both bound fields commit through one existing Synth node
	/// replacement. A linked edit rewrites the opposite textbox's accepted
	/// baseline too, so its later focus loss/Escape cannot restore stale data.
	/// The link is UI-only; reopening reconstructs it from authored bounds.</summary>
	private void AddValueRangeFields(
		TextBox minimum, TextBox maximum,
		double initialMinimum, double initialMaximum,
		Func<(double Minimum, double Maximum)> current,
		Action<double, double> update)
	{
		minimum.Width = 170;
		maximum.Width = 170;
		ValueRangeLinkToggle link = new(
			ValueRangeSymmetry.IsSymmetric(initialMinimum, initialMaximum));
		StackPanel minColumn = new() { Spacing = 3 };
		minColumn.Children.Add(new TextBlock
		{
			Text = "Vmin", FontWeight = FontWeight.SemiBold,
		});
		minColumn.Children.Add(minimum);
		StackPanel maxColumn = new() { Spacing = 3 };
		maxColumn.Children.Add(new TextBlock
		{
			Text = "Vmax", FontWeight = FontWeight.SemiBold,
		});
		maxColumn.Children.Add(maximum);
		StackPanel row = new()
		{
			Name = "ValueRangeFields",
			Orientation = Orientation.Horizontal,
			Spacing = 8,
		};
		row.Children.Add(minColumn);
		row.Children.Add(link);
		row.Children.Add(maxColumn);
		_inspector.Children.Add(row);

		FmSynthParameterTextField? minimumState = null;
		FmSynthParameterTextField? maximumState = null;
		void SyncBoth()
		{
			var (min, max) = current();
			string minText = min.ToString("R", CultureInfo.InvariantCulture);
			string maxText = max.ToString("R", CultureInfo.InvariantCulture);
			minimum.Text = minText;
			maximum.Text = maxText;
			minimumState?.AcceptCommittedText(minText);
			maximumState?.AcceptCommittedText(maxText);
		}

		minimumState = BindParameterText(minimum, text =>
		{
			var (_, max) = current();
			var revised = ValueRangeSymmetry.SetMinimum(
				ParseDouble(text, "Vmin"), max, link.IsChecked == true);
			update(revised.Minimum, revised.Maximum);
			if (link.IsChecked == true)
			{
				string updated = revised.Maximum.ToString(
					"R", CultureInfo.InvariantCulture);
				maximum.Text = updated;
				maximumState?.AcceptCommittedText(updated);
			}
		});
		maximumState = BindParameterText(maximum, text =>
		{
			var (min, _) = current();
			var revised = ValueRangeSymmetry.SetMaximum(
				min, ParseDouble(text, "Vmax"), link.IsChecked == true);
			update(revised.Minimum, revised.Maximum);
			if (link.IsChecked == true)
			{
				string updated = revised.Minimum.ToString(
					"R", CultureInfo.InvariantCulture);
				minimum.Text = updated;
				minimumState?.AcceptCommittedText(updated);
			}
		});

		RegisterHistoryControl(link);
		bool reverting = false;
		link.PropertyChanged += (_, e) =>
		{
			if (reverting || !IsCurrentHistoryControl(link)
				|| e.Property != ToggleButton.IsCheckedProperty || link.IsChecked != true)
				return;
			try
			{
				var (min, max) = current();
				var centered = ValueRangeSymmetry.Center(min, max);
				RunHistoryField(link, () => update(centered.Minimum, centered.Maximum));
				SyncBoth();
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				reverting = true;
				try { link.IsChecked = false; }
				finally { reverting = false; }
			}
		};
	}

	private void AddConstantInspector(FmConstantNode node)
	{
		TextBox value = NumberBox(node.Value);
		AddField("Value", value);
		BindParameterText(
			value,
			text =>
			{
				double parsed = ParseDouble(text, "Value");
				UpdateParameter(
					node.Id,
					current =>
					{
						FmConstantNode constant = (FmConstantNode)current;
						return constant.Value == parsed
							? null
							: new FmConstantNode(node.Id, parsed);
					});
			});
	}

	private void AddOscillatorInspector(FmOscillatorNode node)
	{
		ComboBox waveform =
			new()
			{
				ItemsSource = Enum.GetValues<FmOscillatorWaveform>(),
				SelectedItem = node.Waveform,
			};
		TextBox frequency = NumberBox(node.FrequencyHz);
		TextBox curvature = NumberBox(node.Curvature);
		CheckBox constant = new()
		{
			Content = "Constant",
			IsChecked = node.Constant,
		};
		TextBox minimum = NumberBox(node.Minimum);
		TextBox maximum = NumberBox(node.Maximum);

		NodeChoice[] multiplierChoices =
			new[] { new NodeChoice(null, "— none") }
			.Concat(
				_synth.Graph.Nodes
					.Where(candidate => candidate.Id != node.Id)
					.Select(candidate =>
						new NodeChoice(
							candidate.Id,
							$"#{candidate.Id} {NodeName(candidate)}")))
			.ToArray();
		ComboBox multiplier =
			new()
			{
				ItemsSource = multiplierChoices,
				SelectedItem =
					multiplierChoices.FirstOrDefault(choice =>
						choice.NodeId == node.MultiplierNodeId)
					?? multiplierChoices[0],
			};
		CheckBox exponential =
			new()
			{
				Content = "Exponential multiplier (semitones)",
				IsChecked = node.ExponentialMultiplier,
			};

		// Waveform and Curvature share the left cell; their live three-cycle
		// preview fills the right cell without rebuilding the inspector.
		FmSynthWaveformPreview preview =
			new(node.Waveform, node.Curvature);
		StackPanel waveformControls = new()
		{
			Spacing = 6,
			Margin = new Thickness(0, 0, 6, 0),
		};
		waveformControls.Children.Add(new TextBlock
		{
			Text = "Waveform",
			FontWeight = FontWeight.SemiBold,
		});
		waveformControls.Children.Add(waveform);
		waveformControls.Children.Add(new TextBlock
		{
			Text = "Curvature",
			FontWeight = FontWeight.SemiBold,
		});
		waveformControls.Children.Add(curvature);

		Grid waveformRow = new();
		waveformRow.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
		waveformRow.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
		waveformRow.Children.Add(waveformControls);
		Border previewBorder = new()
		{
			BorderBrush = Brushes.Gray,
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(4),
			Background = Brushes.Black,
			Margin = new Thickness(6, 0, 0, 0),
			Child = preview,
		};
		Grid.SetColumn(previewBorder, 1);
		waveformRow.Children.Add(previewBorder);
		_inspector.Children.Add(waveformRow);
		AddField("Frequency Hz", frequency);
		_inspector.Children.Add(constant);
		AddValueRangeFields(minimum, maximum, node.Minimum, node.Maximum,
			() =>
			{
				FmOscillatorNode live = (FmOscillatorNode)CurrentNode(node.Id);
				return (live.Minimum, live.Maximum);
			},
			(min, max) => UpdateOscillator(node.Id,
				minimum: min, maximum: max));
		AddField("Multiplier input", multiplier);
		_inspector.Children.Add(exponential);

		void RefreshPreview()
		{
			FmOscillatorNode current = (FmOscillatorNode)CurrentNode(node.Id);
			preview.SetParameters(current.Waveform, current.Curvature);
		}
		BindParameterSelection(
			waveform,
			() => ((FmOscillatorNode)CurrentNode(node.Id)).Waveform,
			item =>
			{
				UpdateOscillator(node.Id,
					waveform: (FmOscillatorWaveform)item);
				RefreshPreview();
			});
		BindParameterText(curvature, text =>
		{
			UpdateOscillator(node.Id,
				curvature: ParseDouble(text, "Curvature"));
			RefreshPreview();
		});

		BindParameterText(
			frequency,
			text => UpdateOscillator(
				node.Id,
				frequency: ParsePositiveDouble(text, "Frequency")));
		BindParameterToggle(
			constant,
			() => ((FmOscillatorNode)CurrentNode(node.Id)).Constant,
			value => UpdateOscillator(node.Id, constant: value));
		BindParameterSelection(
			multiplier,
			() =>
			{
				int? id = ((FmOscillatorNode)CurrentNode(node.Id))
					.MultiplierNodeId;
				return multiplierChoices.First(choice => choice.NodeId == id);
			},
			item => UpdateOscillator(
				node.Id,
				multiplierId: ((NodeChoice)item).NodeId,
				replaceMultiplier: true));

		BindParameterToggle(
			exponential,
			() => ((FmOscillatorNode)CurrentNode(node.Id)).ExponentialMultiplier,
			value => UpdateOscillator(node.Id, exponential: value));
	}

	private void AddSoundSourceInspector(FmSoundSourceNode node)
	{
		SourceChoice[] choices = _workspace.Document.Objects.Values
			.Where(obj => obj is SampleDefinition or InstrumentDefinition
				or ScriptInstrumentDefinition or FmSynthDefinition)
			.OrderBy(obj => obj.Name, StringComparer.OrdinalIgnoreCase)
			.ThenBy(obj => obj.Id.Value)
			.Select(obj => new SourceChoice(obj.Id,
				$"{obj.Name} <{obj.Id.Value}> ({obj.Kind})"))
			.ToArray();
		SourceChoice unassigned = new(ObjectId.None, "(None)");
		SourceChoice? missing = node.SourceId.IsNone || choices.Any(c => c.Id == node.SourceId)
			? null : new(node.SourceId,
				$"Missing source <{node.SourceId.Value}> — select a valid source");
		SourceChoice[] options = missing is null
			? [unassigned, .. choices] : [unassigned, missing, .. choices];
		ComboBox source = new()
		{
			ItemsSource = options,
			SelectedItem = options.First(c => c.Id == node.SourceId),
			ItemTemplate = new FuncDataTemplate<SourceChoice>((choice, _) =>
			{
				if (choice is null)
					return null;
				Color? colour = _workspace.Document.TryGet(
					choice.Id, out SongObject? songObject)
					? SongObjectTypePalette.ForObject(songObject)
					: null;
				return SongObjectTypeNameLabel.Create(
					choice.DisplayName, colour);
			}),
		};
		AddField("Source (Sample / Instrument / Synth)", source);
		if (missing is not null)
			_inspector.Children.Add(new TextBlock
			{
				Text = $"Source object #{node.SourceId.Value} does not exist in this song. Select a live source to play it.",
				TextWrapping = TextWrapping.Wrap,
			});
		TextBox frequency = NumberBox(node.FrequencyHz);
		CheckBox constant = new()
		{
			Content = "Constant",
			IsChecked = node.Constant,
		};
		AddField("Frequency Hz", frequency);
		_inspector.Children.Add(constant);
		NodeChoice[] multipliers =
			[new NodeChoice(null, "— none"),
			 .. _synth.Graph.Nodes.Where(n => n.Id != node.Id)
				.Select(n => new NodeChoice(n.Id, $"#{n.Id} {NodeName(n)}"))];
		ComboBox multiplier = new()
		{
			ItemsSource = multipliers,
			SelectedItem = multipliers.FirstOrDefault(c => c.NodeId == node.MultiplierNodeId)
				?? multipliers[0],
		};
		CheckBox exponential = new()
		{
			Content = "Exponential multiplier (semitones)",
			IsChecked = node.ExponentialMultiplier,
		};
		AddField("Multiplier input", multiplier);
		_inspector.Children.Add(exponential);
		// Editing an Instrument tone's shared Volume Envelope must be possible
		// without navigating away from this Synth preview. A modal dialog
		// would prevent audition interaction, so expose a modeless editor.
		// Only direct Sample tones currently support live held-voice Volume
		// migration; the editor is useful for other tones too, but their
		// existing voices retain their original DSP generation.
		if (_workspace.Document.TryGet(node.SourceId, out SongObject? linked)
			&& linked is InstrumentDefinition instrument)
		{
			NodeEnvelopeDefinition[] volumes = instrument.ToneSpecifications
				.Where(tone => tone.VolumeEnvelopeId.HasValue)
				.Select(tone => tone.VolumeEnvelopeId!.Value)
				.Distinct()
				.Select(id => _workspace.Document.TryGet(id,
					out SongObject? obj) ? obj as NodeEnvelopeDefinition : null)
				.OfType<NodeEnvelopeDefinition>()
				.OrderBy(envelope => envelope.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(envelope => envelope.Id.Value)
				.ToArray();
			if (volumes.Length != 0)
			{
				EnvelopeChoice[] volumeOptions = volumes
					.Select(env => new EnvelopeChoice(env.Id,
						$"{env.Name} <{env.Id.Value}>")).ToArray();
				ComboBox volumeChoice = new()
				{
					ItemsSource = volumeOptions,
					SelectedItem = volumeOptions[0],
				};
				AddField("Instrument tone Volume", volumeChoice);
				Button editVolume = Button("Edit shared Volume envelope…", () =>
				{
					try
					{
						if (volumeChoice.SelectedItem is EnvelopeChoice selected)
							OpenSharedInstrumentVolumeEditor(volumes.Single(x =>
								x.Id == selected.Id));
					}
					catch (Exception ex) { _message.Text = ex.Message; }
				});
				_inspector.Children.Add(editVolume);
				_inspector.Children.Add(new TextBlock
				{
					Text = "Latch a preview note, then edit this envelope in the "
						+ "separate window. Only a direct Sample-backed Instrument tone "
						+ "currently updates existing Synth preview voices.",
					TextWrapping = TextWrapping.Wrap,
				});
			}
		}
		BindParameterSelection(source,
			() => options.FirstOrDefault(c => c.Id ==
				((FmSoundSourceNode)CurrentNode(node.Id)).SourceId) ?? unassigned,
			item => UpdateSoundSource(node.Id, sourceId: ((SourceChoice)item).Id));
		BindParameterText(frequency,
			text => UpdateSoundSource(node.Id,
				frequency: ParsePositiveDouble(text, "Frequency")));
		BindParameterToggle(constant,
			() => ((FmSoundSourceNode)CurrentNode(node.Id)).Constant,
			value => UpdateSoundSource(node.Id, constant: value));
		BindParameterSelection(multiplier,
			() => multipliers.FirstOrDefault(c => c.NodeId ==
				((FmSoundSourceNode)CurrentNode(node.Id)).MultiplierNodeId)
					?? multipliers[0],
			item => UpdateSoundSource(node.Id,
				multiplierId: ((NodeChoice)item).NodeId,
				replaceMultiplier: true));
		BindParameterToggle(exponential,
			() => ((FmSoundSourceNode)CurrentNode(node.Id)).ExponentialMultiplier,
			value => UpdateSoundSource(node.Id, exponential: value));
	}

	internal void OpenSharedInstrumentVolumeEditor(NodeEnvelopeDefinition envelope)
	{
		if (_sharedVolumeEditors.TryGetValue(envelope.Id, out Window? existing))
		{
			existing.Activate();
			return;
		}
		Window? owner = TopLevel.GetTopLevel(this) as Window;
		if (owner is null)
			throw new InvalidOperationException(
				"Open the Synth editor in a window to edit a shared Instrument envelope.");
		Window editor = new()
		{
			Title = $"Instrument Volume envelope — {envelope.Name}",
			// The 1000-DIP form should fit on first open, even when
			// a vertical scrollbar consumes part of the client width.
			Width = 1040,
			Height = 760,
		};
		NodeEnvelopeEditorControl nodes = new(_workspace, envelope, message =>
		{
			_message.Text = message;
			_changed(message);
		});
		MenuItem close = new() { Header = "_Close" };
		MenuItem undo = new() { Header = "_Undo" };
		MenuItem redo = new() { Header = "_Redo" };
		close.Click += (_, _) => editor.Close();
		undo.Click += (_, _) => ReplayHistoryCore(false, editor);
		redo.Click += (_, _) => ReplayHistoryCore(true, editor);
		Menu menu = new()
		{
			ItemsSource = new[]
			{
				new MenuItem { Header = "_File", ItemsSource = new[] { close } },
				new MenuItem { Header = "_Edit", ItemsSource = new[] { undo, redo } },
			},
		};
		DockPanel root = new();
		DockPanel.SetDock(menu, Dock.Top);
		root.Children.Add(menu);
		ScrollViewer scroll = new()
		{
			Content = nodes,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
		};
		// Leave sizing to layout: the scroller arranges the content to
		// its viewport or the minimum desired width, whichever is larger.
		nodes.MinWidth = 1000;
		nodes.HorizontalAlignment = HorizontalAlignment.Stretch;
		nodes.HorizontalContentAlignment = HorizontalAlignment.Stretch;
		scroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
		root.Children.Add(scroll);
		editor.Content = root;
		_sharedVolumeEditors.Add(envelope.Id, editor);
		BindHostedEnvelopeHistory(nodes, envelope, _selectedNodeId, modeless: true,
			() => _sharedVolumeEditors.TryGetValue(envelope.Id, out Window? current)
				&& ReferenceEquals(current, editor));
		void UpdateActions(object? sender, EventArgs args)
		{
			undo.IsEnabled = CanUndo;
			redo.IsEnabled = CanRedo;
		}
		HistoryStateChanged += UpdateActions;
		editor.AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown,
			Avalonia.Interactivity.RoutingStrategies.Tunnel);
		editor.Closing += (_, e) =>
		{
			if (!_historyEnded && !_historyReplaying && !nodes.TryCommitPendingFields())
				e.Cancel = true;
		};
		editor.Closed += (_, _) =>
		{
			HistoryStateChanged -= UpdateActions;
			_sharedVolumeEditors.Remove(envelope.Id);
			NotifyHistory();
		};
		UpdateActions(null, EventArgs.Empty);
		MidiPreviewWindowContext.RegisterSynthChild(editor, owner);
		editor.Show(owner);
	}

	private bool TryCommitInspectorEnvelopeFields()
	{
		foreach (NodeEnvelopeEditorControl editor in
			_inspector.Children.OfType<NodeEnvelopeEditorControl>().ToArray())
		{
			if (!editor.TryCommitPendingFields())
			{
				_message.Text = "Correct invalid Envelope data before leaving the node.";
				return false;
			}
		}
		return true;
	}

	/// <summary>Embedded and owned modeless editors participate in
	/// document Save/leave validation.</summary>
	public bool TryCommitPendingEnvelopeFields()
	{
		if (!TryCommitInspectorEnvelopeFields()) return false;
		foreach (Window window in _sharedVolumeEditors.Values.ToArray())
			if (VolumeHistoryEditor(window) is { } editor
				&& !editor.TryCommitPendingFields())
			{
				window.Activate();
				_message.Text = "Correct invalid Envelope data in the shared Volume editor.";
				return false;
			}
		return TryLeaveHostedFilters();
	}

	private void AddEnvelopeInspector(FmEnvelopeNode node)
	{
		// The New... option is first and italic; (None) can clear an
		// assignment later. An unassigned node initially has *no selected
		// ComboBox value*, rather than implicitly selecting a catalogue
		// envelope or even the (None) choice.
		ComboBoxItem newEnvelopeItem = new()
		{
			Content = new TextBlock
			{
				Text = "New...",
				FontStyle = FontStyle.Italic,
			},
		};
		ComboBoxItem clearEnvelopeItem = new()
		{
			Content = "(None)",
		};
		EnvelopeChoice[] envelopes =
			_workspace.Document.Objects.Values
				.OfType<EnvelopeDefinition>()
				.OrderBy(envelope => envelope.Name,
					StringComparer.OrdinalIgnoreCase)
				.ThenBy(envelope => envelope.Id.Value)
				.Select(envelope => new EnvelopeChoice(
					envelope.Id,
					$"{envelope.Name} <{envelope.Id.Value}>"))
				.ToArray();
		List<object> options = [newEnvelopeItem, clearEnvelopeItem];
		options.AddRange(envelopes);
		ComboBox envelopeBox = new()
		{
			ItemsSource = options,
			SelectedItem = node.EnvelopeId.IsNone
				? null
				: envelopes.FirstOrDefault(choice =>
					choice.Id == node.EnvelopeId),
		};
		AddField("Envelope", envelopeBox);
		RegisterHistoryControl(envelopeBox);

		bool choosing = false;
		envelopeBox.SelectionChanged += async (_, _) =>
		{
			if (choosing || !IsCurrentHistoryControl(envelopeBox) || envelopeBox.SelectedItem is not object selection)
				return;
			choosing = true;
			try
			{
				if (!TryCommitInspectorEnvelopeFields())
					throw new InvalidOperationException("Correct invalid Envelope data before changing its assignment.");
				if (ReferenceEquals(selection, newEnvelopeItem))
				{
					Window? owner = TopLevel.GetTopLevel(this) as Window;
					if (owner is null)
						throw new InvalidOperationException(
							"An open FM editor window is required to create an envelope.");

					TextPromptDialog prompt = new(
						"New envelope", "Envelope name:", "New Envelope");
					string? name = await prompt.ShowAuditionDialog<string?>(owner);
					if (name is not null && IsCurrentHistoryControl(envelopeBox))
					{
						RunHistoryField(envelopeBox, () =>
						{
							SongObject created = CreateAndAssignSharedObject(node.Id, name, filter: false);
							// Project only after the single owned transaction completed.
							AfterGraphChange(node.Id, $"Created and assigned envelope {created.Name}");
						});
						return;
					}
				}
				else
				{
					ObjectId selectedId =
						ReferenceEquals(selection, clearEnvelopeItem)
							? ObjectId.None
							: ((EnvelopeChoice)selection).Id;
					RunHistoryField(envelopeBox, () => AssignEnvelope(node.Id, selectedId));
					AfterGraphChange(node.Id,
						selectedId.IsNone
							? $"Cleared FM envelope node #{node.Id}"
							: $"Assigned envelope to FM node #{node.Id}");
					return;
				}
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
			}
			finally
			{
				choosing = false;
			}

			// A canceled/failed New... action restores the previous
			// selection, including null for an unassigned FM node. Guard
			// this programmatic restoration: selecting an existing option
			// must not accidentally fire an additional user edit.
			choosing = true;
			try
			{
				ObjectId committedId =
					((FmEnvelopeNode)CurrentNode(node.Id)).EnvelopeId;
				envelopeBox.SelectedItem = committedId.IsNone
					? null
					: envelopes.FirstOrDefault(choice =>
						choice.Id == committedId);
			}
			finally
			{
				choosing = false;
			}
		};

		if (node.EnvelopeId.IsNone)
		{
			_inspector.Children.Add(new TextBlock
			{
				Text = "No envelope selected. Choose an existing envelope or New... to create one in this song.",
				TextWrapping = TextWrapping.Wrap,
			});
			return;
		}

		if (_workspace.Document.TryGet(
			node.EnvelopeId, out SongObject? scriptObject)
			&& scriptObject is ScriptEnvelopeDefinition scripted)
		{
			_inspector.Children.Add(new TextBlock
			{
				Text = "Script Envelope (shared object)",
				FontWeight = FontWeight.SemiBold,
			});
			ScriptEnvelopeEditorControl scriptEditor = new(
				_workspace, scripted,
				() => SelectNode(node.Id),
				message =>
				{
					_message.Text = message;
					_changed(message);
				}, enableLocalHistory: false);
			BindEmbeddedScriptHistory(scriptEditor, scripted, node.Id);
			_inspector.Children.Add(scriptEditor);
			return;
		}

		if (!_workspace.Document.TryGet(
			node.EnvelopeId, out SongObject? selected)
			|| selected is not NodeEnvelopeDefinition nodes)
		{
			_inspector.Children.Add(new TextBlock
			{
				Text = $"Envelope <{node.EnvelopeId.Value}> is missing or is not a supported Envelope type.",
				TextWrapping = TextWrapping.Wrap,
			});
			return;
		}

		_inspector.Children.Add(new TextBlock
		{
			Text = "Node envelope (shared object)",
			FontWeight = FontWeight.SemiBold,
		});
		NodeEnvelopeEditorControl editor = new(
			_workspace, nodes, message =>
			{
				_message.Text = message;
				_changed(message);
			});
		if (_envelopeScaleTools.TryGetValue(nodes.Id, out var scaleTool))
			editor.RestoreScaleToolState(scaleTool);
		BindEmbeddedEnvelopeHistory(editor, nodes, node.Id);
		_inspector.Children.Add(editor);
	}

	private void AssignEnvelope(int nodeId, ObjectId envelopeId)
	{
		UpdateParameter(nodeId, current =>
		{
			FmEnvelopeNode envelope = (FmEnvelopeNode)current;
			return envelope.EnvelopeId == envelopeId
				? null
				: new FmEnvelopeNode(nodeId, envelopeId);
		});
	}

	private void AddMultiInspector(FmMultiNode node)
	{
		// Preset actions are unconditional, even if the mode does not change.
		// The inspector owns transient cycle-length drafts, while document
		// state contains only an enabled, validated override.
		ComboBox presets = new()
		{
			ItemsSource = (new[] { "Presets" }).Concat(FmMultiNode.Presets).ToArray(),
			SelectedIndex = 0,
		};
		AddField("Presets", presets);
		ComboBox distribution = new()
		{
			ItemsSource = Enum.GetValues<FmMultiDistribution>(),
			SelectedItem = node.Distribution,
		};
		AddField("Distribution", distribution);
		TextBox detune = NumberBox(node.Detune);
		TextBox voiceCount = new()
		{
			Text = node.VoiceCount.ToString(CultureInfo.InvariantCulture),
		};
		TextBlock detuneLabel = new() { Text = "Detune (total cents)" };
		TextBlock voicesLabel = new() { Text = "Voice Count" };
		_inspector.Children.Add(detuneLabel);
		_inspector.Children.Add(detune);
		_inspector.Children.Add(voicesLabel);
		_inspector.Children.Add(voiceCount);
		TextBlock componentsLabel = new() { Text = "Components" };
		TextBox components = new()
		{
			Text = node.Components,
			AcceptsReturn = false,
		};
		_inspector.Children.Add(componentsLabel);
		_inspector.Children.Add(components);
		CheckBox randomize = new()
		{
			Content = "Randomize Phase",
			IsChecked = node.RandomizePhase,
		};
		CheckBox gain = new()
		{
			Content = "Gain Compensation",
			IsChecked = node.GainCompensation,
		};
		_inspector.Children.Add(randomize);
		_inspector.Children.Add(gain);
		CheckBox overrideCycle = new()
		{
			Content = "Override cycle",
			IsChecked = node.CycleLength.HasValue,
		};
		_inspector.Children.Add(overrideCycle);
		TextBlock cycleLabel = new() { Text = "Cycle Length (samples at C4 / 48 kHz)" };
		// An unchecked override keeps this draft for the selected inspector
		// only; leaving and reselecting constructs a new draft.
		TextBox cycleLength = NumberBox(node.CycleLength
			?? FmMultiNode.ReferenceSampleRate / FmMultiNode.NeutralFrequencyHz);
		_inspector.Children.Add(cycleLabel);
		_inspector.Children.Add(cycleLength);
		bool syncing = false;
		FmMultiNode Current() => (FmMultiNode)CurrentNode(node.Id);

		void RefreshFields(bool updateCycleDraft = false)
		{
			FmMultiNode live = Current();
			syncing = true;
			try
			{
				distribution.SelectedItem = live.Distribution;
				detune.Text = live.Detune.ToString("R", CultureInfo.InvariantCulture);
				voiceCount.Text = live.VoiceCount.ToString(CultureInfo.InvariantCulture);
				components.Text = live.Components;
				randomize.IsChecked = live.RandomizePhase;
				gain.IsChecked = live.GainCompensation;
				overrideCycle.IsChecked = live.CycleLength.HasValue;
				if (updateCycleDraft)
					cycleLength.Text = (live.CycleLength
						?? FmMultiNode.ReferenceSampleRate / FmMultiNode.NeutralFrequencyHz)
						.ToString("R", CultureInfo.InvariantCulture);
				bool spread = live.Distribution == FmMultiDistribution.Spread;
				detuneLabel.IsVisible = detune.IsVisible = spread;
				voicesLabel.IsVisible = voiceCount.IsVisible = spread;
				componentsLabel.IsVisible = components.IsVisible = !spread;
				cycleLabel.IsVisible = cycleLength.IsVisible = live.CycleLength.HasValue;
			}
			finally { syncing = false; }
		}

		bool Apply(Control field, Func<FmMultiNode, FmMultiNode> change, bool cycle = false)
		{
			if (!IsCurrentHistoryControl(field)) return true;
			try
			{
				RunHistoryField(field, () => UpdateParameter(node.Id, current =>
				{
					FmMultiNode previous = (FmMultiNode)current;
					FmMultiNode proposed = change(previous);
					// Every Multi text commit constructs a fresh immutable node,
					// even when the semantic content is unchanged. Avoid a
					// spurious audio revision/live publication (and worker onset).
					return previous.InputNodeId == proposed.InputNodeId
						&& previous.Distribution == proposed.Distribution
						&& previous.Detune == proposed.Detune
						&& previous.VoiceCount == proposed.VoiceCount
						&& previous.HarmonicComponents == proposed.HarmonicComponents
						&& previous.ChordComponents == proposed.ChordComponents
						&& previous.RandomizePhase == proposed.RandomizePhase
						&& previous.GainCompensation == proposed.GainCompensation
						&& previous.CycleLength == proposed.CycleLength
						? null : proposed;
				}));
				RefreshFields(cycle);
				NotifyHistory();
				return true;
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				RefreshFields(updateCycleDraft: cycle);
				NotifyHistory();
				return false;
			}
		}

		void BindText(TextBox box, Func<string> baseline, Func<FmMultiNode, string, FmMultiNode> change)
		{
			bool Commit()
			{
				if (syncing || !IsCurrentHistoryControl(box) || box.Text is not string text)
					return true;
				return Apply(box, current => change(current, text));
			}
			RegisterHistoryText(box, baseline, Commit);
			box.KeyDown += (_, e) =>
			{
				if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
				else if (e.Key == Key.Escape)
				{
					RefreshFields();
					e.Handled = true;
				}
			};
			box.LostFocus += (_, _) => Commit();
		}

		BindText(detune, () => Current().Detune.ToString("R", CultureInfo.InvariantCulture), (m, value) => m.With(m.InputNodeId, m.Distribution,
			ParseDouble(value, "Detune"), m.VoiceCount,
			m.HarmonicComponents, m.ChordComponents, m.RandomizePhase,
			m.GainCompensation, m.CycleLength));
		BindText(voiceCount, () => Current().VoiceCount.ToString(CultureInfo.InvariantCulture), (m, value) => m.With(m.InputNodeId, m.Distribution,
			m.Detune, int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
			m.HarmonicComponents, m.ChordComponents, m.RandomizePhase,
			m.GainCompensation, m.CycleLength));
		BindText(components, () => Current().Components, (m, value) => m.With(m.InputNodeId, m.Distribution,
			m.Detune, m.VoiceCount,
			m.Distribution == FmMultiDistribution.Harmonic ? value : m.HarmonicComponents,
			m.Distribution == FmMultiDistribution.Chord ? value : m.ChordComponents,
			m.RandomizePhase, m.GainCompensation, m.CycleLength));
		bool CommitCycle()
		{
			if (syncing || !IsCurrentHistoryControl(cycleLength) || !Current().CycleLength.HasValue) return true;
			return Apply(cycleLength, m => m.With(m.InputNodeId, m.Distribution, m.Detune,
				m.VoiceCount, m.HarmonicComponents, m.ChordComponents,
				m.RandomizePhase, m.GainCompensation,
				ParseDouble(cycleLength.Text, "Cycle Length")), cycle: true);
		}
		RegisterHistoryText(cycleLength, () => (Current().CycleLength
			?? FmMultiNode.ReferenceSampleRate / FmMultiNode.NeutralFrequencyHz)
			.ToString("R", CultureInfo.InvariantCulture), CommitCycle);
		RegisterHistoryControl(distribution);
		RegisterHistoryControl(presets);
		RegisterHistoryControl(randomize);
		RegisterHistoryControl(gain);
		RegisterHistoryControl(overrideCycle);
		cycleLength.KeyDown += (_, e) =>
		{
			if (e.Key == Key.Enter) { CommitCycle(); e.Handled = true; }
			else if (e.Key == Key.Escape)
			{
				RefreshFields(updateCycleDraft: true);
				e.Handled = true;
			}
		};
		cycleLength.LostFocus += (_, _) => CommitCycle();
		distribution.SelectionChanged += (_, _) =>
		{
			if (syncing || distribution.SelectedItem is not FmMultiDistribution choice)
				return;
			Apply(distribution, m => m.WithDistribution(choice));
		};
		presets.SelectionChanged += (_, _) =>
		{
			if (syncing || presets.SelectedIndex <= 0
				|| presets.SelectedItem is not string name)
				return;
			Apply(presets, m => m.WithPreset(name));
			syncing = true;
			try { presets.SelectedIndex = 0; }
			finally { syncing = false; }
		};
		randomize.PropertyChanged += (_, args) =>
		{
			if (syncing || args.Property != ToggleButton.IsCheckedProperty)
				return;
			Apply(randomize, m => m.With(m.InputNodeId, m.Distribution, m.Detune,
				m.VoiceCount, m.HarmonicComponents, m.ChordComponents,
				randomize.IsChecked == true, m.GainCompensation, m.CycleLength));
		};
		gain.PropertyChanged += (_, args) =>
		{
			if (syncing || args.Property != ToggleButton.IsCheckedProperty)
				return;
			Apply(gain, m => m.With(m.InputNodeId, m.Distribution, m.Detune,
				m.VoiceCount, m.HarmonicComponents, m.ChordComponents,
				m.RandomizePhase, gain.IsChecked == true, m.CycleLength));
		};
		overrideCycle.PropertyChanged += (_, args) =>
		{
			if (syncing || args.Property != ToggleButton.IsCheckedProperty)
				return;
			bool enabled = overrideCycle.IsChecked == true;
			Apply(overrideCycle, m => m.With(m.InputNodeId, m.Distribution, m.Detune,
				m.VoiceCount, m.HarmonicComponents, m.ChordComponents,
				m.RandomizePhase, m.GainCompensation,
				enabled ? ParseDouble(cycleLength.Text, "Cycle Length") : null),
				cycle: enabled);
		};
		RefreshFields();
	}

	private void AddFilterInspector(FmFilterNode node)
	{
		if (node.Configuration is { } seen)
			_lastSeenFilterNodes[seen.DefinitionId] = node.Id;
		ComboBoxItem newItem = new()
		{
			Content = new TextBlock
			{
				Text = "New...",
				FontStyle = FontStyle.Italic,
			},
		};
		ComboBoxItem noneItem = new() { Content = "(None)" };
		FilterChoice[] definitions = _workspace.Document.Objects.Values
			.OfType<FilterDefinition>()
			.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
			.ThenBy(item => item.Id.Value)
			.Select(item => new FilterChoice(
				item.Id, $"{item.Name} <{item.Id.Value}>"))
			.ToArray();
		List<object> options = [newItem, noneItem];
		options.AddRange(definitions);
		ComboBox selected = new()
		{
			ItemsSource = options,
			SelectedItem = node.Configuration is FilterInstance current
				? definitions.FirstOrDefault(x => x.Id == current.DefinitionId)
				: null,
			MinWidth = 235,
		};
		Button editDefinition = Button("Edit Definition...", () =>
		{
			try
			{
				FmFilterNode active = (FmFilterNode)CurrentNode(node.Id);
				if (active.Configuration is not FilterInstance configuration)
					return;
				OpenSharedFilterEditor(configuration.Definition, node.Id);
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
			}
		});
		editDefinition.IsEnabled = node.Configuration is not null;

		StackPanel selector = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
		};
		selector.Children.Add(selected);
		selector.Children.Add(editDefinition);
		AddField("Shared Filter definition", selector);
		RegisterHistoryControl(selected);
		bool choosing = false;
		selected.SelectionChanged += async (_, _) =>
		{
			if (choosing || !IsCurrentHistoryControl(selected) || selected.SelectedItem is not object selection)
				return;
			// A changed Filter definition selection replaces the configured use.
			// Commit the old node's draft first, or restore the old selector
			// when an invalid/stale draft prevents safe replacement.
			if (!TryCommitPendingFilterChanges())
			{
				choosing = true;
				try
				{
					FilterInstance? unchanged =
						((FmFilterNode)CurrentNode(node.Id)).Configuration;
					selected.SelectedItem = unchanged is null ? noneItem
						: definitions.FirstOrDefault(x =>
							x.Id == unchanged.DefinitionId);
				}
				finally { choosing = false; }
				return;
			}
			choosing = true;
			try
			{
				if (ReferenceEquals(selection, newItem))
				{
					Window? owner = TopLevel.GetTopLevel(this) as Window;
					if (owner is null)
						throw new InvalidOperationException(
							"Open the FM editor in a window to create a Filter.");
					TextPromptDialog prompt = new(
						"New Filter", "Filter name:", "New Filter");
					string? name = await prompt.ShowAuditionDialog<string?>(owner);
					if (name is not null && IsCurrentHistoryControl(selected))
					{
						RunHistoryField(selected, () =>
						{
							SongObject created = CreateAndAssignSharedObject(node.Id, name, filter: true);
							AfterGraphChange(node.Id, $"Created and assigned Filter {created.Name}");
						});
						return;
					}
				}
				else
				{
					FilterInstance? proposed = ReferenceEquals(selection, noneItem)
						? null
						: new FilterInstance(
							(FilterDefinition)_workspace.Document.Objects[
								((FilterChoice)selection).Id]);
					RunHistoryField(selected, () => EditGraph(() => FmSynthDocumentEditor.SetFilterConfiguration(_workspace, _synth, node.Id, proposed), node.Id));
					AfterGraphChange(node.Id, "Updated FM Filter selection");
					return;
				}
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
			}
			finally { choosing = false; }

			choosing = true;
			try
			{
				FilterInstance? committed =
					((FmFilterNode)CurrentNode(node.Id)).Configuration;
				selected.SelectedItem = committed is null ? null
					: definitions.FirstOrDefault(x =>
						x.Id == committed.DefinitionId);
			}
			finally { choosing = false; }
		};

		TextBox tail = NumberBox(node.TailSeconds);
		AddField("Tail (seconds, nonnegative)", tail);
		BindParameterText(tail, value =>
		{
			double seconds = ParseDouble(value, "Tail");
			UpdateParameter(node.Id, live =>
			{
				FmFilterNode filter = (FmFilterNode)live;
				return filter.TailSeconds == seconds ? null
					: filter.WithTail(seconds);
			});
		});
		_inspector.Children.Add(new TextBlock
		{
			Text = "Audio enters the Input port. Nonstructural numeric "
				+ "stage parameters expose modulation ports; disconnected ports "
				+ "use the per-use static configuration. Filters process audio "
				+ "during playback, and Tail can preserve residual Filter output "
				+ "after the input ends. Rewiring ports or changing the effective "
				+ "stage topology may leave existing notes on an older graph.",
			TextWrapping = TextWrapping.Wrap,
		});
		if (node.StaleConnections.Count > 0)
			_inspector.Children.Add(new TextBlock
			{
				Text = $"{node.StaleConnections.Count} modulation connection(s) "
					+ "no longer match the shared Filter stage kind/generation. "
					+ "They are inactive and cannot silently move to another parameter; "
					+ "reconnect the intended port explicitly.",
				TextWrapping = TextWrapping.Wrap,
				Foreground = Brushes.Orange,
			});
		if (node.Configuration is not FilterInstance configured)
			return;

		StackPanel stageSummary = new()
		{
			Name = "SharedFilterStageSummary",
			Spacing = 4,
		};
		PopulateFilterStageSummary(stageSummary, configured);
		_inspector.Children.Add(stageSummary);
		_inspector.Children.Add(new Separator());
		_inspector.Children.Add(new TextBlock
		{
			Text = "This node's independent Filter parameter overrides",
			FontWeight = FontWeight.SemiBold,
		});
		FilterInstanceEditSession session = new(
			() => ((FmFilterNode)CurrentNode(node.Id)).Configuration
				?? throw new InvalidOperationException(
					"FM Filter configuration has been cleared."),
			proposed =>
			{
				if (!IsCurrentConfiguredUse(node.Id, configured.DefinitionId))
					throw new InvalidOperationException("The configured Filter editor is no longer current.");
				var focus = ConfiguredUseFocus(node.Id, configured.DefinitionId,
					_activeFilterInstanceEditor!.PublishingHistoryField);
				EditOwned(() =>
				{
					FmSynthDocumentEditor.UpdateNode(_workspace, _synth,
						((FmFilterNode)CurrentNode(node.Id)).WithConfiguration(proposed));
					return true;
				}, focus, _ => focus);
				_canvas.Refresh();
				ApplyGraphSelection();
				_message.Text = string.Empty;
				_changed($"Updated FM node #{node.Id}");
			});
		FilterInstanceEditorControl instanceEditor = new(
			session, message =>
			{
				_message.Text = message;
				_changed(message);
			},
			synthBatchMode: true,
			initialBatchChanges:
				_synth.FilterBatchChangesNodeIds.Contains(node.Id),
			batchChangesChanged: value =>
			{
				try
				{
					if (!IsCurrentConfiguredUse(node.Id, configured.DefinitionId))
						return;
					var focus = ConfiguredUseFocus(node.Id, configured.DefinitionId, "batch");
					if (EditOwned(() => FmSynthDocumentEditor.SetFilterBatchChanges(
						_workspace, _synth, node.Id, value), focus, _ => focus))
						_changed($"Updated Filter node #{node.Id} Batch changes");
				}
				catch (Exception error)
				{
					_message.Text = error.Message;
				}
			});
		_inspector.Children.Add(instanceEditor);
		_activeFilterInspectorNodeId = node.Id;
		_activeFilterInstanceEditor = instanceEditor;
		instanceEditor.HistoryStateChanged += (_, _) => { if (ReferenceEquals(_activeFilterInstanceEditor, instanceEditor)) NotifyHistory(); };
		_activeFilterStageSummary = stageSummary;
	}

	private static void PopulateFilterStageSummary(
		StackPanel summary, FilterInstance configuration)
	{
		summary.Children.Clear();
		foreach (ConfiguredFilterStage stage in configuration.GetStages())
		{
			FilterParameterDescriptor[] inputs = stage.Parameters.Parameters
				.Where(descriptor => descriptor.IsModulatable).ToArray();
			if (inputs.Length > 0)
				summary.Children.Add(new TextBlock
				{
					Text = $"{stage.Name} (stage #{stage.StageId}): "
						+ string.Join(", ", inputs.Select(x => x.Name)),
					TextWrapping = TextWrapping.Wrap,
				});
		}
	}

	/// <summary>
	/// Refresh the *existing* selected per-use editor on a shared Filter
	/// commit or on return from its modeless definition window. Never
	/// rebuild the inspector here: an unapplied override draft must survive.
	/// If the popup outlives this selection, do not touch another node's UI.
	/// </summary>
	private void OpenSharedFilterEditor(FilterDefinition definition, int nodeId)
	{
		if (_sharedFilterEditors.TryGetValue(definition.Id, out var existing))
		{
			existing.Window.Activate();
			return;
		}
		if (TopLevel.GetTopLevel(this) is not Window owner)
			throw new InvalidOperationException("Open the FM editor in a window to edit a definition.");
		Window popup = new()
		{
			Title = $"Edit Filter — {definition.Name}", Width = 950, Height = 690,
		};
		FilterEditorControl editor = new(_workspace, definition, () => popup.Close(), message =>
		{
			_message.Text = message;
			_changed(message);
			RefreshSharedFilterDefinition(definition.Id);
		});
		HostedFilter host = new(popup, editor);
		_sharedFilterEditors.Add(definition.Id, host);
		BindSharedFilterHistory(host, definition, nodeId);
		MenuItem close = new() { Header = "_Close" };
		MenuItem undo = new() { Header = "_Undo" };
		MenuItem redo = new() { Header = "_Redo" };
		close.Click += (_, _) => popup.Close();
		undo.Click += (_, _) => ReplayHistoryCore(false, popup);
		redo.Click += (_, _) => ReplayHistoryCore(true, popup);
		Menu menu = new()
		{
			ItemsSource = new[]
			{
				new MenuItem { Header = "_File", ItemsSource = new[] { close } },
				new MenuItem { Header = "_Edit", ItemsSource = new[] { undo, redo } },
			},
		};
		DockPanel root = new();
		DockPanel.SetDock(menu, Dock.Top);
		root.Children.Add(menu);
		root.Children.Add(editor);
		popup.Content = root;
		void UpdateActions(object? sender, EventArgs args)
		{
			undo.IsEnabled = CanUndo;
			redo.IsEnabled = CanRedo;
		}
		HistoryStateChanged += UpdateActions;
		popup.AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown,
			Avalonia.Interactivity.RoutingStrategies.Tunnel);
		popup.Closing += (_, args) =>
		{
			if (!_historyEnded && !_historyReplaying && !editor.CanLeaveWithCommittedStage())
				args.Cancel = true;
		};
		popup.Closed += (_, _) =>
		{
			HistoryStateChanged -= UpdateActions;
			_sharedFilterEditors.Remove(definition.Id);
			editor.EndHistorySession();
			if (!_historyEnded && !_historyReplaying) RefreshSharedFilterDefinition(definition.Id);
			NotifyHistory();
		};
		UpdateActions(null, EventArgs.Empty);
		MidiPreviewWindowContext.RegisterSynthChild(popup, owner);
		popup.Show(owner);
	}

	private void RefreshSharedFilterDefinition(ObjectId definitionId)
	{
		// A different node can use the same definition. Refresh the
		// currently visible use without replacing a pending override draft.
		if (_selectedNodeId is int selected
			&& _synth.Graph.Nodes.FirstOrDefault(n => n.Id == selected) is FmFilterNode current
			&& current.Configuration?.DefinitionId == definitionId)
			OnSharedFilterDefinitionCommitted(selected);
		else
		{
			_canvas.Refresh();
			ApplyGraphSelection();
		}
	}

	internal void OnSharedFilterDefinitionCommitted(int filterNodeId)
	{
		_canvas.Refresh();
		ApplyGraphSelection();
		if (_selectedNodeId != filterNodeId
			|| _activeFilterInspectorNodeId != filterNodeId
			|| _activeFilterInstanceEditor is not FilterInstanceEditorControl instance
			|| _activeFilterStageSummary is not StackPanel summary
			|| !_inspector.Children.Contains(instance))
			return;
		if (CurrentNode(filterNodeId) is not FmFilterNode current
			|| current.Configuration is not FilterInstance configuration)
			return;
		PopulateFilterStageSummary(summary, configuration);
		instance.NotifyConfigurationChanged();
	}

	private void AddOperatorInspector(FmOperatorNode node)
	{
		ComboBox operation =
			new()
			{
				ItemsSource = Enum.GetValues<FmOperatorKind>(),
				SelectedItem = node.Operation,
			};
		TextBox inputs =
			new()
			{
				Text = string.Join(", ", node.InputNodeIds),
			};
		AddField("Operation", operation);
		AddField("Input node IDs", inputs);

		BindParameterSelection(
			operation,
			() => ((FmOperatorNode)CurrentNode(node.Id)).Operation,
			item =>
				UpdateParameter(
					node.Id,
					current =>
					{
						FmOperatorNode live = (FmOperatorNode)current;
						FmOperatorKind selected = (FmOperatorKind)item;
						return live.Operation == selected
							? null
							: new FmOperatorNode(
								live.Id, selected, live.InputNodeIds);
					}));

		FmSynthParameterTextField inputField = BindParameterText(
			inputs,
			text =>
			{
				int[] parsed = ParseNodeIds(text);
				UpdateParameter(
					node.Id,
					current =>
					{
						FmOperatorNode live = (FmOperatorNode)current;
						return live.InputNodeIds.SequenceEqual(parsed)
							? null
							: new FmOperatorNode(
								live.Id, live.Operation, parsed);
					});
			});
		_inspector.Children.Add(Button("Untangle", () =>
		{
			if (!IsCurrentHistoryControl(inputs) || !TryCommitPendingFilterChanges())
				return;
			try
			{
				var live = (FmOperatorNode)CurrentNode(node.Id);
				int[] order = _canvas.GetUntangledInputOrder(live);
				if (order.Select((oldIndex, index) => oldIndex == index).All(same => same))
					return;
				if (!EditGraphResult(() => FmSynthDocumentEditor.ReorderOperatorInputs(
					_workspace, _synth, node.Id, order), node.Id))
					return;
				string accepted = string.Join(", ", ((FmOperatorNode)CurrentNode(node.Id)).InputNodeIds);
				inputField.AcceptCommittedText(accepted);
				inputs.Text = accepted;
				_canvas.Refresh();
				ApplyGraphSelection();
				_message.Text = string.Empty;
				_changed($"Untangled FM operator node #{node.Id}");
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
			}
		}));
	}

	/// <summary>
	/// Enter/focus loss commit just this field. Escape resets the current
	/// draft to the last successful commit. Rebuilding the inspector while
	/// another field gains focus would steal that focus, so model commits only
	/// refresh the graph canvas; the existing controls remain mounted.
	/// </summary>
	private FmSynthParameterTextField BindParameterText(TextBox box, Action<string> apply)
	{
		FmSynthParameterTextField field = new(box.Text ?? string.Empty);

		bool Commit(bool focusLost)
		{
			if (!IsCurrentHistoryControl(box)) return true;
			try
			{
				RunHistoryField(box, () => field.Commit(box.Text, apply));
				return true;
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				if (focusLost)
					box.Text = field.Revert();
				return false;
			}
		}
		RegisterHistoryText(box, () => field.CommittedText, () => Commit(focusLost: true));

		box.KeyDown += (_, e) =>
		{
			if (e.Key == Key.Escape)
			{
				box.Text = field.Revert();
				e.Handled = true;
			}
			else if (e.Key == Key.Enter)
			{
				Commit(focusLost: false);
				e.Handled = true;
			}
		};
		box.LostFocus += (_, _) => Commit(focusLost: true);
		return field;
	}

	private void BindParameterSelection(
		ComboBox box,
		Func<object?> committedSelection,
		Action<object> apply)
	{
		RegisterHistoryControl(box);
		bool reverting = false;
		box.SelectionChanged += (_, _) =>
		{
			if (reverting || !IsCurrentHistoryControl(box) || box.SelectedItem is not object item)
				return;

			try
			{
				RunHistoryField(box, () => apply(item));
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				reverting = true;
				try
				{
					box.SelectedItem = committedSelection();
				}
				finally
				{
					reverting = false;
				}
			}
		};
	}

	private void BindParameterToggle(
		CheckBox box,
		Func<bool> committedValue,
		Action<bool> apply)
	{
		RegisterHistoryControl(box);
		bool reverting = false;
		void Changed()
		{
			if (reverting || !IsCurrentHistoryControl(box))
				return;
			try
			{
				RunHistoryField(box, () => apply(box.IsChecked == true));
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
				reverting = true;
				try
				{
					box.IsChecked = committedValue();
				}
				finally
				{
					reverting = false;
				}
			}
		}

		box.PropertyChanged += (_, args) =>
		{
			if (args.Property == ToggleButton.IsCheckedProperty)
				Changed();
		};
	}

	private FmSynthNode CurrentNode(int nodeId)
		=> _synth.Graph.Nodes.FirstOrDefault(node => node.Id == nodeId)
			?? throw new InvalidOperationException(
					$"FM node #{nodeId} no longer exists.");

	private void UpdateSoundSource(int nodeId,
		ObjectId? sourceId = null, double? frequency = null,
		int? multiplierId = null, bool replaceMultiplier = false,
		bool? exponential = null, bool? constant = null)
	{
		// The Source inspector has object-family-specific controls (e.g.
		// a data Instrument's shared Volume editor). A SourceId edit must
		// refresh those controls immediately; merely refreshing the canvas
		// leaves stale Sample/Instrument actions until the user reselects
		// the graph node. Do not rebuild for ordinary numeric edits.
		ObjectId previousSourceId =
			((FmSoundSourceNode)CurrentNode(nodeId)).SourceId;
		UpdateParameter(nodeId, current =>
		{
			FmSoundSourceNode live = (FmSoundSourceNode)current;
			ObjectId id = sourceId ?? live.SourceId;
			double freq = frequency ?? live.FrequencyHz;
			int? input = replaceMultiplier ? multiplierId : live.MultiplierNodeId;
			bool exp = exponential ?? live.ExponentialMultiplier;
			bool fixedPitch = constant ?? live.Constant;
			return id == live.SourceId && freq == live.FrequencyHz
				&& input == live.MultiplierNodeId
				&& exp == live.ExponentialMultiplier && fixedPitch == live.Constant
				? null : new FmSoundSourceNode(nodeId, id, freq, input, exp, fixedPitch);
		});
		if (sourceId is ObjectId selectedId
			&& selectedId != previousSourceId
			&& ((FmSoundSourceNode)CurrentNode(nodeId)).SourceId == selectedId)
			RebuildInspector();
	}

	private void UpdateNoise(int nodeId,
		double? minimum = null, double? maximum = null)
	{
		UpdateParameter(nodeId, current =>
		{
			FmNoiseNode live = (FmNoiseNode)current;
			double min = minimum ?? live.Minimum;
			double max = maximum ?? live.Maximum;
			return min == live.Minimum && max == live.Maximum
				? null : new FmNoiseNode(nodeId, min, max);
		});
	}

	private void UpdateOscillator(
		int nodeId,
		FmOscillatorWaveform? waveform = null,
		double? frequency = null,
		double? minimum = null,
		double? maximum = null,
		int? multiplierId = null,
		bool replaceMultiplier = false,
		bool? exponential = null,
		bool? constant = null,
		double? curvature = null)
	{
		UpdateParameter(
			nodeId,
			current =>
			{
				FmOscillatorNode live = (FmOscillatorNode)current;
				FmOscillatorWaveform wave = waveform ?? live.Waveform;
				double freq = frequency ?? live.FrequencyHz;
				double curve = curvature ?? live.Curvature;
				double min = minimum ?? live.Minimum;
				double max = maximum ?? live.Maximum;
				int? multiplier = replaceMultiplier
					? multiplierId : live.MultiplierNodeId;
				bool exp = exponential ?? live.ExponentialMultiplier;
				bool fixedFrequency = constant ?? live.Constant;
				if (wave == live.Waveform
					&& curve == live.Curvature
					&& freq == live.FrequencyHz
					&& min == live.Minimum
					&& max == live.Maximum
					&& multiplier == live.MultiplierNodeId
					&& exp == live.ExponentialMultiplier
					&& fixedFrequency == live.Constant)
				{
					return null;
				}
				return new FmOscillatorNode(
					live.Id, wave, freq, min, max, multiplier, exp, fixedFrequency,
					curve);
			});
	}

	private async Task PublishCommittedEditAsync()
	{
		try
		{
			await _publishSynthEditAsync!();
		}
		catch (Exception error)
		{
			_message.Text = $"Could not apply live Synth edit: {error.Message}";
		}
	}

	private void UpdateParameter(
		int nodeId,
		Func<FmSynthNode, FmSynthNode?> createReplacement)
	{
		FmSynthNode current = CurrentNode(nodeId);
		FmSynthNode? replacement = createReplacement(current);
		if (replacement is null)
			return;

		EditGraph(() => FmSynthDocumentEditor.UpdateNode(_workspace, _synth, replacement), nodeId);
		_canvas.Refresh();
		ApplyGraphSelection();
		_message.Text = string.Empty;
		_changed($"Updated FM node #{nodeId}");
	}

	/// <summary>New-node insertion alone is permitted to scroll the graph.
	/// Placement is chosen before the document edit; the added node is then
	/// revealed after its real height and routes have been laid out.</summary>
	private void AfterAddedNode(int nodeId, string message)
	{
		AfterGraphChange(nodeId, message);
		_canvas.RevealNewNode(nodeId);
	}

	internal void AfterGraphChange(
		int? selectedNodeId,
		string message)
	{
		if (!TryCommitPendingFilterChanges())
			return;
		_selectedNodeId = selectedNodeId;
		_selectedConnection = null;
		_canvas.Refresh();
		ApplyGraphSelection();
		RebuildInspector();
		_message.Text = string.Empty;
		_changed(message);
	}

	private (double X, double Y) NextSpawnPosition()
	{
		FmSynthRoutePoint position = _canvas.FindUnobstructedSpawnPosition();
		return (position.X, position.Y);
	}

	private void AddField(
		string label,
		Control control)
	{
		_inspector.Children.Add(
			new TextBlock
			{
				Text = label,
				FontWeight = FontWeight.SemiBold,
			});
		_inspector.Children.Add(control);
	}

	private static Button Button(
		string label,
		Action action)
	{
		Button button =
			new()
			{
				Content = label,
			};
		button.Click += (_, _) => action();
		return button;
	}

	private static TextBox NumberBox(
		double value)
		=> new()
		{
			Text =
				value.ToString(
					"R",
					CultureInfo.InvariantCulture),
		};

	private static double ParseDouble(
		string? text,
		string label)
	{
		if (!double.TryParse(
			text,
			NumberStyles.Float,
			CultureInfo.InvariantCulture,
			out double value)
			|| !double.IsFinite(value))
		{
			throw new ArgumentException(
				$"{label} must be a finite invariant-culture number.");
		}
		return value;
	}

	private static double ParsePositiveDouble(
		string? text,
		string label)
	{
		double value =
			ParseDouble(
				text,
				label);
		if (!(value > 0.0))
		{
			throw new ArgumentException(
				$"{label} must be greater than zero.");
		}
		return value;
	}

	private static int[] ParseNodeIds(
		string? text)
	{
		string[] components =
			(text ?? string.Empty)
				.Split(
					[',', ';', ' ', '\t', '\r', '\n'],
					StringSplitOptions.RemoveEmptyEntries
						| StringSplitOptions.TrimEntries);
		if (components.Length == 0)
		{
			throw new ArgumentException(
				"An operator must have at least one input node ID.");
		}

		int[] result =
			new int[components.Length];
		for (int index = 0;
			index < components.Length;
			index++)
		{
			if (!int.TryParse(
				components[index],
				NumberStyles.None,
				CultureInfo.InvariantCulture,
				out result[index])
				|| result[index] < 0)
			{
				throw new ArgumentException(
					$"'{components[index]}' is not a valid non-negative node ID.");
			}
		}
		return result;
	}

	private static string NodeName(
		FmSynthNode node)
		=> node switch
		{
			FmConstantNode => "Constant",
			FmNoiseNode => "White Noise",
			FmOscillatorNode => "Oscillator",
			FmSoundSourceNode => "Source",
			FmEnvelopeNode => "Envelope",
			FmFilterNode => "Filter",
			FmOperatorNode => "Operator",
			_ => node.GetType().Name,
		};

	private sealed record NodeChoice(
		int? NodeId,
		string DisplayName)
	{
		public override string ToString()
			=> DisplayName;
	}

	private sealed record SourceChoice(ObjectId Id, string DisplayName)
	{
		public override string ToString() => DisplayName;
	}

	private sealed record FilterChoice(ObjectId Id, string DisplayName)
	{
		public override string ToString() => DisplayName;
	}

	internal sealed record EnvelopeChoice(
		ObjectId Id,
		string DisplayName)
	{
		public override string ToString()
			=> DisplayName;
	}
}
