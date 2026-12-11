using System;
using System.Collections.Generic;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Views;

/// <summary>Standalone node-envelope editor. The shared, functional
/// node-list editor is temporary until the graphical editor is rebuilt.</summary>
public sealed class EnvelopeEditorControl : UserControl, IEditorHistoryCommands
{
	internal readonly NodeEnvelopeEditorControl _editor;
	private readonly DocumentWorkspace _workspace;
	private readonly SongDocument _document;
	private readonly NodeEnvelopeDefinition _envelope;
	private EditorHistorySession<HistoryEntry>? _history;
	private bool _ended;
	private Control? _target;
	private int _node = -1;
	private sealed record HistoryEntry(NodeEnvelopeHistoryState State, Control? Target, int Node);
	private sealed class HistoryComparer : IEqualityComparer<HistoryEntry>
	{
		public bool Equals(HistoryEntry? a, HistoryEntry? b)
			=> ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
		public int GetHashCode(HistoryEntry entry) => 0;
	}

	public bool CanUndo => !_ended && (_editor.HasPendingHistoryInput || _history?.CanUndo == true);
	public bool CanRedo => !_ended && !_editor.HasPendingHistoryInput && _history?.CanRedo == true;
	public event EventHandler? HistoryStateChanged;

	private void VerifyTarget()
	{
		if (_ended || !ReferenceEquals(_document, _workspace.Document)
			|| !_document.TryGet(_envelope.Id, out SongObject? current)
			|| !ReferenceEquals(current, _envelope))
			throw new InvalidOperationException("The Envelope editor's target is no longer current.");
	}

	private HistoryEntry Capture()
	{
		VerifyTarget();
		return new(NodeEnvelopeHistoryState.Capture(_envelope), _target, _node);
	}

	private void Restore(HistoryEntry entry)
	{
		VerifyTarget();
		entry.State.Restore(_workspace, _envelope);
		_target = entry.Target;
		_node = entry.Node;
	}

	private void Edit(Control target, int selectedNode, EditorEditBoundary boundary, Action mutation)
	{
		VerifyTarget();
		_target = target;
		_node = _editor.HistorySelectedNode;
		_history ??= new(Capture, Restore, DispatcherEditorHistoryScheduler.Schedule,
			_editor.ReportHistoryError, new HistoryComparer(),
			new EditorHistoryRevisionGuard<(SongDocument, uint)>(
				() => (_workspace.Document, _workspace.Document.DocumentRevision)));
		// Pointer movement is preview-only until release. Keyboard
		// repeats publish live, but share a Gesture until key release.
		_history.Edit(boundary, () =>
		{
			uint revision = _document.DocumentRevision;
			mutation();
			_node = selectedNode;
			return revision != _document.DocumentRevision;
		});
		HistoryStateChanged?.Invoke(this, EventArgs.Empty);
	}

	private void FlushHistory()
	{
		if (_ended) return;
		_history?.Flush();
		HistoryStateChanged?.Invoke(this, EventArgs.Empty);
	}

	public void ReplayHistory(bool redo)
	{
		if (_ended) return;
		_editor.ReplayHostedHistory(redo,
			() =>
			{
				if (_history is null) return false;
				_node = _editor.HistorySelectedNode;
				return redo ? _history.TryRedo() : _history.TryUndo();
			},
			() => (_target, _node));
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

	/// <summary>Commit node text and independent parameter drafts before
	/// Save or leaving the document view.</summary>
	public bool TryCommitPendingFields() => _editor.TryCommitPendingFields();

	public EnvelopeEditorControl(
		DocumentWorkspace workspace,
		NodeEnvelopeDefinition envelope,
		Action close,
		Action<string> changed)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentNullException.ThrowIfNull(envelope);
		ArgumentNullException.ThrowIfNull(close);
		ArgumentNullException.ThrowIfNull(changed);
		_workspace = workspace;
		_document = workspace.Document;
		_envelope = envelope;

		Button back = new() { Content = "← Document", MinWidth = 100 };
		EditorBackNavigation.Bind(this, back, () =>
		{
			if (TryCommitPendingFields()) close();
		});
		TextBlock title = new()
		{
			Text = envelope.Name,
			FontSize = 20,
			FontWeight = Avalonia.Media.FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center,
		};
		DockPanel header = new()
		{
			Margin = new Thickness(10, 8),
		};
		DockPanel.SetDock(back, Dock.Left);
		header.Children.Add(back);
		header.Children.Add(title);

		_editor = new NodeEnvelopeEditorControl(workspace, envelope, changed);
		_editor.HistoryEdit = Edit;
		_editor.HistoryFlush = FlushHistory;
		_editor.HistoryStateChanged += (_, _) => HistoryStateChanged?.Invoke(this, EventArgs.Empty);
		AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, RoutingStrategies.Tunnel);
		DockPanel root = new();
		DockPanel.SetDock(header, Dock.Top);
		root.Children.Add(header);
		root.Children.Add(new ScrollViewer { Content = _editor });
		Content = root;
	}
}
