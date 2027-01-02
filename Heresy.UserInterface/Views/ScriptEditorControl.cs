using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using AvaloniaEdit;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Playback;
using Heresy.Core.Sequences;
using Heresy.Scripting.Analysis;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Shared AvaloniaEdit source editor for scripted patterns and sequences.
/// The TextDocument always contains canonical restricted-C# source; semantic
/// object references are replaced only in the visual-line layer.
/// </summary>
public sealed partial class ScriptEditorControl : UserControl, IScriptSourceEditor, IScriptSourceShortcutTarget, IEditorHistoryCommands
{
	private readonly DocumentWorkspace _workspace;
	private readonly ScriptPatternDefinition? _pattern;
	private readonly ScriptSequenceDefinition? _sequence;
	private readonly Action _close;
	private readonly Action<string> _changed;
	private readonly string _backLabel;
	private readonly Action? _testRequested;
	private readonly Action? _documentSaveRequested;

	internal readonly TextEditor _source;
	internal readonly Control _sourceView;
	private readonly Grid _editorViews = new();
	private PatternGenerationTraceView? _generationTrace;
	internal PatternGenerationTraceView? GenerationTraceForTesting => _generationTrace;
	private long _generationTraceFocusVersion;
	private IReadOnlyList<ScriptSyntaxHighlightSpan> _sourceSyntaxSpans = [];
	private string _appliedSource = string.Empty;
	internal readonly Button _saveSource = new()
	{
		Content = "Save",
		MinWidth = 120,
		HorizontalAlignment = HorizontalAlignment.Left,
		IsEnabled = false,
	};
	private readonly ScriptObjectReferenceElementGenerator _referenceGenerator =
		new();
	private readonly ScriptSyntaxColorizer _syntaxColorizer =
		new();
	private readonly ScriptDiagnosticRenderer _diagnosticRenderer =
		new();
	private readonly ScriptSequencePlayCallsiteRenderer _playbackRenderer =
		new();
	private long? _editorTraceSession;
	private string? _editorTraceSource;
	private SequenceCallsite? _lastFollowedCallsite;
	internal SequenceCallsite? LastFollowedCallsiteForTesting => _lastFollowedCallsite;
	internal SequenceCallsite? ShownCallsiteForTesting => _playbackRenderer.ShownCallsiteForTesting;
	internal IReadOnlyList<SequenceCallsite> ShownCallsitesForTesting => _playbackRenderer.ShownCallsitesForTesting;
	internal IReadOnlyList<SequenceCallsite> ShownActiveNoteCallsitesForTesting => _playbackRenderer.ShownActiveNoteCallsitesForTesting;
	internal readonly CheckBox _followPlayback = new()
	{
		Content = "Follow F6 playback",
		IsChecked = false,
		VerticalAlignment = VerticalAlignment.Center,
	};
	internal readonly ComboBox _reference;
	internal readonly TextBlock _message = new()
	{
		TextWrapping = TextWrapping.Wrap,
	};

	internal readonly StackPanel _analysis = new()
	{
		Spacing = 4,
	};

	private IReadOnlyList<ScriptDiagnosticVisualMarker> _diagnosticMarkers = [];
	private IReadOnlyList<ScriptReferenceVisualToken> _referenceTokens = [];
	private string? _diagnosticHoverText;

	internal readonly TextBox? _rowCount;
	private readonly TextBox? _channelCount;

	private ScriptReferenceAnalysisSnapshot? _syntaxSnapshot;

	public ScriptEditorControl(
		DocumentWorkspace workspace,
		ScriptPatternDefinition pattern,
		Action close,
		Action<string> changed,
		string backLabel = "← Document",
		Action? testRequested = null,
		Action? documentSaveRequested = null)
		: this(
			workspace,
			pattern,
			null,
			close,
			changed,
			backLabel,
			testRequested,
			documentSaveRequested)
	{
	}

	public ScriptEditorControl(
		DocumentWorkspace workspace,
		ScriptSequenceDefinition sequence,
		Action close,
		Action<string> changed,
		string backLabel = "← Document",
		Action? testRequested = null,
		Action? documentSaveRequested = null)
		: this(
			workspace,
			null,
			sequence,
			close,
			changed,
			backLabel,
			testRequested,
			documentSaveRequested)
	{
	}

	private ScriptEditorControl(
		DocumentWorkspace workspace,
		ScriptPatternDefinition? pattern,
		ScriptSequenceDefinition? sequence,
		Action close,
		Action<string> changed,
		string backLabel,
		Action? testRequested,
		Action? documentSaveRequested)
	{
		_workspace = workspace
			?? throw new ArgumentNullException(nameof(workspace));
		if ((pattern is null) == (sequence is null))
		{
			throw new ArgumentException(
				"Exactly one scripted object must be supplied.");
		}

		_pattern = pattern;
		_sequence = sequence;
		_close = close
			?? throw new ArgumentNullException(nameof(close));
		_changed = changed
			?? throw new ArgumentNullException(nameof(changed));
		_backLabel = backLabel
			?? throw new ArgumentNullException(nameof(backLabel));
		_testRequested = testRequested;
		_documentSaveRequested = documentSaveRequested;

		string source =
			pattern?.Source
				?? sequence!.Source;
		_appliedSource = source;

		_source =
			new TextEditor
			{
				Text = source,
				WordWrap = false,
				ShowLineNumbers = true,
				Height = 420,
				MinWidth = 520,
			};
		ScriptEditorFonts.ApplyTo(_source);
		ScriptCuaClipboardShortcuts.Attach(_source);
		_source.TextArea.TextView.ElementGenerators.Add(
			_referenceGenerator);
		_source.TextArea.TextView.LineTransformers.Add(
			_syntaxColorizer);
		_source.TextArea.TextView.BackgroundRenderers.Add(
			_playbackRenderer);
		_source.TextArea.TextView.BackgroundRenderers.Add(
			_diagnosticRenderer);
		// Intercept token-edge deletion before AvaloniaEdit treats a whole
		// one-column visual reference as an indivisible character.
		_source.TextArea.AddHandler(
			InputElement.KeyDownEvent,
			OnScriptTokenKeyDown,
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		// AvaloniaEdit owns an internal TextArea. Its key events can be
		// consumed before the host sees a bubbling event. The window handles
		// shortcuts first when attached; this fallback covers the text area
		// itself without double-dispatching handled keys.
		_source.TextArea.AddHandler(
			InputElement.KeyDownEvent,
			OnSourceShortcutKeyDown,
			RoutingStrategies.Tunnel,
			handledEventsToo: true);
		_source.TextChanged += (_, _) =>
		{
			if (_editorTraceSource is not null
				&& !string.Equals(_editorTraceSource, _source.Text,
					StringComparison.Ordinal))
				SetPlaybackPosition(null);
			RefreshAnalysis();
			_saveSource.IsEnabled = HasUnsavedScriptSource;
		};
		_saveSource.Click += (_, _) => TrySaveScriptSource();
		_source.PointerMoved += OnSourcePointerMoved;
		_source.PointerExited += (_, _) =>
			ClearDiagnosticHover();
		ToolTip.SetPlacement(
			_source,
			PlacementMode.Pointer);

		_reference =
			new ComboBox
			{
				ItemsSource =
					ScriptDocumentEditor.GetObjectReferences(
						workspace.Document),
				MinWidth = 320,
			};

		if (pattern is not null)
		{
			_rowCount = NumberBox(pattern.RowCount);
			_channelCount = NumberBox(pattern.ChannelCount);
		}

		_sourceView = BuildContent();
		_editorViews.Children.Add(_sourceView);
		Content = _editorViews;
		InitializeScriptHistory();
		DetachedFromVisualTree += (_, _) =>
		{
			_generationTraceFocusVersion++;
			ReturnFromGenerationTrace(focusSource: false);
			EndHistorySession();
		};
		RefreshAnalysis();
	}

	private SongObject ScriptObject =>
		(SongObject?)_pattern
			?? _sequence!;

	public string ScriptSourceDisplayName => ScriptObject.Name;

	public ObjectId? ScriptPatternId => _pattern?.Id;
	public ObjectId? ScriptSequenceId => _sequence?.Id;
	public long? EditorCallsiteTraceSession => _editorTraceSession;

	/// <summary>Only an editor-F6 request can enable this visual trace.
	/// The source snapshot is captured separately from the mutable editor
	/// buffer, so an edit during playback cannot highlight stale offsets.</summary>
	public void BeginEditorSequenceTrace(long session)
	{
		if (_sequence is null || session <= 0)
			throw new InvalidOperationException(
				"Only a Script Sequence editor can trace F6 Play calls.");
		_editorTraceSession = session;
		_editorTraceSource = _source.Text ?? string.Empty;
		SetPlaybackPosition(null);
	}

	/// <summary>F6 traces one source snapshot and one fresh playback session.</summary>
	public void BeginEditorPatternTrace(long session)
	{
		if (_pattern is null || session <= 0)
			throw new InvalidOperationException(
				"Only a Script Pattern editor can trace F6 actions.");
		_editorTraceSession = session;
		_editorTraceSource = _source.Text ?? string.Empty;
		SetPlaybackPosition(null);
	}

	public void SetPlaybackPosition(PlaybackPatternPosition? position)
	{
		if (_historyEnded) return;
		IReadOnlyList<Heresy.Core.Sequences.SequenceCallsite> spans = [];
		IReadOnlyList<Heresy.Core.Sequences.SequenceCallsite> activeNotes = [];
		if (_sequence is not null
			&& _editorTraceSession is long session
			&& position?.EditorCallsiteSession == session
			&& position.SequenceId == _sequence.Id
			&& string.Equals(_editorTraceSource, _source.Text,
					StringComparison.Ordinal))
		{
			if (position.EditorPlayCallsite is { } play)
				spans = [play];
		}
		else if (_pattern is not null
			&& _editorTraceSession is long patternSession
			&& position?.EditorCallsiteSession == patternSession
			&& position.PatternId == _pattern.Id
			&& string.Equals(_editorTraceSource, _source.Text,
					StringComparison.Ordinal))
		{
			spans = position.EditorPatternCallsites
				?? (position.EditorPatternCallsite is { } action
					? [action] : []);
			activeNotes = position.EditorActiveNoteCallsites ?? [];
		}
		bool greenChanged = _playbackRenderer.SetSpans(
			spans, _source.Document.TextLength);
		bool blueChanged = _playbackRenderer.SetActiveNoteSpans(
			activeNotes, _source.Document.TextLength);
		// The playback transport polls positions more often than the visible
		// highlight membership changes. Avoid repainting unchanged overlays,
		// but continue to process follow requests on every notification.
		if (greenChanged || blueChanged)
			_source.TextArea.TextView.Redraw();
		FollowActivatedCallsite(spans);
	}

	/// <summary>Follow newly activated green calls only, never continuous
	/// blue voice-lifetime updates. Do not change the caret, selection, or
	/// authored source, and do not fight manual scrolling until the next
	/// distinct activation. Disabled by default.</summary>
	private void FollowActivatedCallsite(
		IReadOnlyList<SequenceCallsite> spans)
	{
		if (_followPlayback.IsChecked != true || spans.Count == 0)
		{
			_lastFollowedCallsite = null;
			return;
		}

		SequenceCallsite callsite = spans[^1];
		if (_lastFollowedCallsite == callsite)
			return;
		if (callsite.Start < 0
			|| callsite.Start >= _source.Document.TextLength)
			return;

		// TextView may not yet have valid visual lines (for example,
		// immediately after opening the editor). AvaloniaEdit's ScrollTo
		// handles that state and brings the requested location into view
		// without changing the caret or selection. The callsite guard above
		// prevents repeated PCM snapshots from fighting manual scrolling.
		_lastFollowedCallsite = callsite;
		var location = _source.Document.GetLocation(callsite.Start);
		_source.ScrollTo(location.Line, location.Column);
	}

	public ScriptSourceSaveShortcutRoute TryHandleSourceSaveShortcut(Visual? keySource)
	{
		if (!ScriptSourceShortcutRouting.IsWithin(keySource, _source)
			&& !ScriptSourceShortcutRouting.IsWithin(keySource, _saveSource))
			return ScriptSourceSaveShortcutRoute.NotApplicable;

		if (!HasUnsavedScriptSource)
			return ScriptSourceSaveShortcutRoute.SaveDocument;

		// The first press commits a dirty script locally, never to disk.
		TrySaveScriptSource();
		return ScriptSourceSaveShortcutRoute.SaveLocally;
	}

	public bool HasUnsavedScriptSource =>
		!string.Equals(_source.Text ?? string.Empty,
			_appliedSource, StringComparison.Ordinal);

	public void DiscardUnsavedScriptSource()
	{
		FlushScriptHistory();
		_source.Text = _appliedSource;
		FlushScriptHistory();
		_saveSource.IsEnabled = false;
	}

	private Control BuildContent()
	{
		Button back =
			new()
			{
				Content = _backLabel,
				MinWidth = 110,
			};
		EditorBackNavigation.Bind(this, back, _close, () =>
		{
			if (IsGenerationTraceVisible)
				ReturnFromGenerationTrace(focusSource: true);
			else
				_close();
		});

		TextBlock title =
			new()
			{
				Text =
					_pattern is not null
						? $"{_pattern.Name} — Script Pattern"
						: $"{_sequence!.Name} — Script Sequence",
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
		if (_sequence is not null)
		{
			Control rootControls = BuildSequenceControls();
			DockPanel.SetDock(rootControls, Dock.Right);
			header.Children.Add(rootControls);
		}
		header.Children.Add(title);

		StackPanel body =
			new()
			{
				Margin = new Thickness(16, 10),
				Spacing = 12,
			};

		if (_pattern is not null)
			body.Children.Add(BuildPatternLayout());

		body.Children.Add(BuildReferenceToolbar());

		DockPanel sourceHeader = new()
		{
			LastChildFill = true,
		};
		DockPanel.SetDock(_followPlayback, Dock.Right);
		ToolTip.SetTip(_followPlayback,
			"Scroll to newly activated F6 script calls when they are offscreen. "
			+ "Leaves the caret and selection unchanged.");
		sourceHeader.Children.Add(_followPlayback);
		sourceHeader.Children.Add(new TextBlock
		{
			Text = "Restricted C# source",
			FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center,
		});
		if (_pattern is not null)
		{
			Button trace = new() { Content = "_Generation Trace", Margin = new Thickness(8, 0) };
			trace.Click += async (_, _) => await StartGenerationTraceAsync();
			ToolTip.SetTip(trace, "Inspect generated events from the current draft without saving or playing audio.");
			DockPanel.SetDock(trace, Dock.Right);
			sourceHeader.Children.Insert(1, trace);
		}
		body.Children.Add(sourceHeader);
		body.Children.Add(_source);

		Border analysisBorder =
			new()
			{
				Padding = new Thickness(10, 8),
				Child = _analysis,
			};
		body.Children.Add(analysisBorder);

		// Keep the source commit action visible before the long reference pane.
		body.Children.Add(_saveSource);

		body.Children.Add(new TextBlock
		{
			Text = "Script API reference",
			FontWeight = FontWeight.SemiBold,
		});
		body.Children.Add(ScriptEditorHelp.CreateReferenceViewer(
			_pattern is not null
				? ScriptEditorHelp.PatternReference
				: ScriptEditorHelp.SequenceReference));

		Border messageBorder =
			new()
			{
				Padding = new Thickness(10, 5),
				Child = _message,
			};

		DockPanel root = new();
		DockPanel.SetDock(header, Dock.Top);
		DockPanel.SetDock(messageBorder, Dock.Bottom);
		root.Children.Add(header);
		root.Children.Add(messageBorder);
		root.Children.Add(
			new ScrollViewer
			{
				Content = body,
			});
		return root;
	}

	internal bool IsGenerationTraceVisible => _generationTrace?.IsVisible == true;

	internal async Task StartGenerationTraceAsync()
	{
		if (_pattern is null) return;
		FlushScriptHistory();
		_generationTraceFocusVersion++;
		// Copy only the applied layout and the current canonical draft, not
		// the live song or editable TextDocument. No save/transport call.
		var snapshot = new ScriptPatternDefinition(_pattern.Id, _pattern.Name)
		{
			Source = _source.Text ?? string.Empty,
			RowCount = _pattern.RowCount,
			ChannelCount = _pattern.ChannelCount,
		};
		if (_generationTrace is null)
		{
			_generationTrace = new PatternGenerationTraceView(
				() => ReturnFromGenerationTrace(focusSource: true), NavigateFromGenerationTrace);
			_editorViews.Children.Add(_generationTrace);
		}
		_sourceView.IsVisible = false;
		_generationTrace.IsVisible = true;
		await _generationTrace.RunAsync(snapshot, _referenceTokens, _sourceSyntaxSpans);
	}

	internal void ReturnFromGenerationTrace(bool focusSource)
	{
		if (_generationTrace is null || !_generationTrace.IsVisible) return;
		_generationTrace.Abandon();
		_generationTrace.IsVisible = false;
		_sourceView.IsVisible = true;
		if (focusSource)
		{
			// The actual keyboard target is AvaloniaEdit's inner TextArea.
			// The return can run in the snapshot's pointer tunnel, before
			// the restored source has completed layout. Transfer focus now
			// and once more after the current input dispatch/layout.
			long version = ++_generationTraceFocusVersion;
			_source.TextArea.Focus();
			Dispatcher.UIThread.Post(() =>
			{
				if (version == _generationTraceFocusVersion
					&& !IsGenerationTraceVisible && _sourceView.IsVisible
					&& TopLevel.GetTopLevel(_source) is not null)
					_source.TextArea.Focus();
			}, DispatcherPriority.Loaded);
		}
	}

	internal void NavigateFromGenerationTrace(int offset)
	{
		if (_generationTrace is not { } view) return;
		string live = _source.Text ?? string.Empty;
		PatternTraceNavigation? target = null;
		if (string.Equals(view.CapturedSource, live, StringComparison.Ordinal))
		{
			if (view.Model is { } model)
				target = model.Navigate(live, offset);
			else
			{
				// Navigation does not require successful compilation or capture.
				target = PatternGenerationTracePresentation.NavigateSource(
					live, Math.Clamp(offset, 0, live.Length));
			}
		}
		ReturnFromGenerationTrace(focusSource: true);
		if (target is null)
		{
			_message.Text = "Trace source is stale. Run Generation Trace again for the current draft.";
			return;
		}
		_source.Select(target.Start, target.Length);
		var location = _source.Document.GetLocation(target.Start);
		_source.ScrollTo(location.Line, location.Column);
	}

	private Control BuildPatternLayout()
	{
		Grid grid =
			new()
			{
				ColumnSpacing = 8,
				RowSpacing = 8,
				HorizontalAlignment = HorizontalAlignment.Left,
			};
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(GridLength.Auto));
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(90)));
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(GridLength.Auto));
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(90)));

		for (int row = 0; row < 2; row++)
			grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

		AddField(grid, "Rows", _rowCount!, 0, 0);
		AddField(grid, "Channels", _channelCount!, 0, 2);

		Button applyLayout =
			new()
			{
				Content = "Apply layout",
				MinWidth = 110,
			};
		applyLayout.Click += (_, _) => ApplyPatternLayout();
		FocusScopedDefaultButton.Bind(applyLayout, _rowCount!, _channelCount!);
		Grid.SetRow(applyLayout, 1);
		Grid.SetColumn(applyLayout, 0);
		Grid.SetColumnSpan(applyLayout, 4);
		grid.Children.Add(applyLayout);
		return grid;
	}

	private Control BuildSequenceControls()
	{
		Button root =
			new()
			{
				Content = "Set as Song Root",
				MinWidth = 150,
				HorizontalAlignment = HorizontalAlignment.Left,
			};
		_historyRootButton = root;
		root.Click += (_, _) =>
		{
			try
			{
				EditScriptAuthored(() => ScriptDocumentEditor.SetRootSequence(
					_workspace, _sequence!));
				_message.Text =
					_workspace.Document.RootSequenceId == _sequence!.Id
						? "This script sequence is the song root."
						: "Root sequence was not changed.";
				_changed(
					$"Root sequence set to {_sequence.Name}");
			}
			catch (Exception ex)
			{
				_message.Text = ex.Message;
			}
		};
		StackPanel controls = new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8,
			VerticalAlignment = VerticalAlignment.Center,
		};
		controls.Children.Add(_rootStatus);
		controls.Children.Add(root);
		RefreshScriptRootStatus();
		return controls;
	}

	private Control BuildReferenceToolbar()
	{
		Button insert =
			new()
			{
				Content = "Insert object",
				MinWidth = 110,
			};
		insert.Click += (_, _) => InsertReference();
		FocusScopedDefaultButton.Bind(insert, _reference);

		StackPanel panel =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 8,
				VerticalAlignment = VerticalAlignment.Center,
			};
		panel.Children.Add(
			new Label
			{
				Content = "Object _reference:",
				Target = _reference,
				VerticalAlignment = VerticalAlignment.Center,
			});
		panel.Children.Add(_reference);
		panel.Children.Add(insert);
		return panel;
	}

	private void InsertReference()
	{
		if (_reference.SelectedItem
			is not ScriptObjectReferenceOption option)
		{
			_message.Text =
				"Choose an object before inserting a reference.";
			return;
		}

		FlushScriptHistory();
		int start = _source.SelectionStart;
		int length = _source.SelectionLength;
		_source.Document.Replace(
			start,
			length,
			option.ReferenceText);
		int caret =
			start + option.ReferenceText.Length;
		_source.Select(caret, 0);
		FlushScriptHistory();
		_source.TextArea.Focus();
		_message.Text =
			$"Inserted {option.DisplayName} as {option.ReferenceText}.";
	}

	private void RefreshAnalysis()
	{
		try
		{
			ScriptSourceDocumentAnalysis analysis =
				AnalyzeSource(
					_source.Text
						?? string.Empty);
			IReadOnlyList<ScriptReferenceVisualToken> referenceTokens =
				ScriptReferenceVisualTokenCatalog.Create(
					analysis.References);
			_referenceTokens = referenceTokens;
			_referenceGenerator.SetTokens(
				referenceTokens);
			_sourceSyntaxSpans = ScriptSyntaxHighlightCatalog.Create(
				analysis.SyntaxSnapshot, referenceTokens);
			_syntaxColorizer.SetSpans(_sourceSyntaxSpans);
			_diagnosticMarkers =
				ScriptDiagnosticVisualMarkerCatalog.Create(
					_source.Document.TextLength,
					analysis.Diagnostics);
			_diagnosticRenderer.SetMarkers(
				_diagnosticMarkers);
			ClearDiagnosticHover();
			_source.TextArea.TextView.Redraw();
			RenderAnalysis(analysis);
		}
		catch (Exception ex)
		{
			_analysis.Children.Clear();
			_analysis.Children.Add(
				new TextBlock
				{
					Text =
						$"Script analysis failed: {ex.Message}",
					TextWrapping = TextWrapping.Wrap,
				});
		}
	}

	private void OnSourceShortcutKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled)
			return;

		if (ApplicationShortcutKeys.Matches(e, Key.S))
		{
			if (HasUnsavedScriptSource)
			{
				e.Handled = true;
				TrySaveScriptSource();
			}
			else if (_documentSaveRequested is not null)
			{
				e.Handled = true;
				_documentSaveRequested();
			}
		}
		else if (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.None
			&& _testRequested is not null)
		{
			e.Handled = true;
			_testRequested();
		}
	}

	private void OnScriptTokenKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled
			|| e.KeyModifiers != KeyModifiers.None
			|| _source.SelectionLength != 0
			|| e.Key is not (Key.Back or Key.Delete))
			return;

		if (!ScriptReferenceTokenEditing.TryPlan(
				_referenceTokens, _source.CaretOffset,
				backspace: e.Key == Key.Back,
				out ScriptReferenceTokenEditing.Deletion edit))
			return;

		_source.Document.Remove(edit.Offset, 1);
		_source.CaretOffset = edit.CaretAfter;
		e.Handled = true;
	}

	private void OnSourcePointerMoved(
		object? sender,
		PointerEventArgs e)
	{
		Point point =
			e.GetPosition(_source);
		TextViewPosition? position =
			_source.GetPositionFromPoint(point);
		if (position is null)
		{
			ClearDiagnosticHover();
			return;
		}

		int offset =
			_source.Document.GetOffset(
				position.Value.Location);
		ScriptDiagnosticHoverInfo? hover =
			ScriptDiagnosticHoverCatalog.FindAtOffset(
				_diagnosticMarkers,
				offset);
		ShowDiagnosticHover(hover);
	}

	private void ShowDiagnosticHover(
		ScriptDiagnosticHoverInfo? hover)
	{
		string? text = hover?.Text;
		if (string.Equals(
				text,
				_diagnosticHoverText,
				StringComparison.Ordinal))
		{
			return;
		}

		ToolTip.SetIsOpen(_source, false);
		_diagnosticHoverText = text;

		if (text is null)
		{
			ToolTip.SetTip(_source, null);
			return;
		}

		ToolTip.SetTip(
			_source,
			new TextBlock
			{
				Text = text,
				TextWrapping = TextWrapping.Wrap,
				MaxWidth = 560,
			});
		ToolTip.SetIsOpen(_source, true);
	}

	private void ClearDiagnosticHover()
		=> ShowDiagnosticHover(null);

	private ScriptSourceDocumentAnalysis AnalyzeSource(
		string source)
	{
		ScriptSourceDocumentAnalysis analysis =
			_pattern is not null
				? ScriptSourceDocumentAnalyzer.Analyze(
					_workspace,
					_pattern,
					source,
					_syntaxSnapshot)
				: ScriptSourceDocumentAnalyzer.Analyze(
					_workspace,
					_sequence!,
					source,
					_syntaxSnapshot);
		_syntaxSnapshot =
			analysis.SyntaxSnapshot;
		return analysis;
	}

	private void RenderAnalysis(
		ScriptSourceDocumentAnalysis analysis)
	{
		_analysis.Children.Clear();

		if (_diagnosticMarkers.Count == 0)
		{
			_analysis.Children.Add(
				new TextBlock
				{
					Text = "Analysis: no compiler diagnostics.",
				});
		}
		else
		{
			_analysis.Children.Add(
				new TextBlock
				{
					Text = "Diagnostics:",
					FontWeight = FontWeight.SemiBold,
				});

			foreach (ScriptDiagnosticVisualMarker marker
				in _diagnosticMarkers)
			{
				Button diagnostic =
					new()
					{
						// String Button.Content becomes AccessText and treats
						// underscores as Alt-key mnemonics. Script diagnostics
						// must display _O(137) literally, without accelerators.
						Content = new TextBlock
						{
							Text = $"{marker.Severity} {marker.Code} "
								+ $"at {marker.OriginalSpan.Start}: "
								+ marker.Message,
							TextWrapping = TextWrapping.Wrap,
						},
						HorizontalAlignment = HorizontalAlignment.Stretch,
						HorizontalContentAlignment = HorizontalAlignment.Left,
					};
				diagnostic.Click += (_, _) =>
					NavigateToDiagnostic(marker);
				_analysis.Children.Add(diagnostic);
			}
		}

		_analysis.Children.Add(
			new TextBlock
			{
				Text =
					analysis.References.Count == 0
						? "Object references: none."
						: "Object references:",
				FontWeight =
					analysis.References.Count == 0
						? FontWeight.Normal
						: FontWeight.SemiBold,
			});

		foreach (ProjectedScriptObjectReference reference
			in analysis.References)
		{
			_analysis.Children.Add(
				new TextBlock
				{
					Text =
						$"{reference.DisplayName} — {reference.Kind} "
							+ $"<{reference.Id.Value}> "
							+ $"[{reference.Resolution}]",
					TextWrapping = TextWrapping.Wrap,
				});
		}
	}

	private void NavigateToDiagnostic(
		ScriptDiagnosticVisualMarker marker)
	{
		ScriptDiagnosticNavigationTarget target =
			ScriptDiagnosticNavigation.GetTarget(
				_source.Document.TextLength,
				marker);

		_source.Select(
			target.SelectionStart,
			target.SelectionLength);
		_source.CaretOffset =
			target.CaretOffset;

		var location =
			_source.Document.GetLocation(
				target.CaretOffset);
		_source.ScrollTo(
			location.Line,
			location.Column);
		_source.Focus();
	}

	public bool TrySaveScriptSource()
	{
		try
		{
			if (!FlushScriptHistory() && HasUnsavedScriptSource)
				return false;
			if (!HasUnsavedScriptSource)
				return true;
			string source =
				_source.Text
					?? string.Empty;
			EditScriptAuthored(() =>
			{
				if (_pattern is not null)
					ScriptDocumentEditor.UpdateSource(_workspace, _pattern, source);
				else
					ScriptDocumentEditor.UpdateSource(_workspace, _sequence!, source);
				_appliedSource = source;
			});
			_saveSource.IsEnabled = false;
			_message.Text = "Script source saved to the song.";
			_changed(
				$"Updated script source for {ScriptObject.Name}");
			return true;
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
			return false;
		}
	}

	internal void ApplyPatternLayout()
	{
		try
		{
			int rows = ParseInt(_rowCount!, "Rows");
			int channels = ParseInt(_channelCount!, "Channels");
			int minor = _pattern!.MinorHighlightRows;
			int major = _pattern.MajorHighlightRows;

			EditScriptAuthored(() => ScriptDocumentEditor.UpdatePatternLayout(
				_workspace, _pattern!, rows, channels, minor, major));

			_rowCount!.Text =
				_pattern!.RowCount.ToString(
					CultureInfo.CurrentCulture);
			_channelCount!.Text =
				_pattern.ChannelCount.ToString(
					CultureInfo.CurrentCulture);

			NotifyScriptHistory();
			_message.Text = "Script-pattern layout updated.";
			_changed(
				$"Updated script-pattern layout for {_pattern.Name}");
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private static TextBox NumberBox(int value)
	{
		TextBox box = new()
		{
			Text = value.ToString(CultureInfo.CurrentCulture),
			Width = 80,
		};
		ScriptCuaClipboardShortcuts.Attach(box);
		return box;
	}

	private static int ParseInt(
		TextBox box,
		string label)
	{
		if (!int.TryParse(
			box.Text,
			NumberStyles.Integer,
			CultureInfo.CurrentCulture,
			out int value))
		{
			throw new ArgumentException(
				$"{label} must be an integer.");
		}
		return value;
	}

	private static void AddField(
		Grid grid,
		string label,
		Control control,
		int row,
		int column)
	{
		TextBlock text =
			new()
			{
				Text = label,
				VerticalAlignment = VerticalAlignment.Center,
			};
		Grid.SetRow(text, row);
		Grid.SetColumn(text, column);
		grid.Children.Add(text);

		Grid.SetRow(control, row);
		Grid.SetColumn(control, column + 1);
		grid.Children.Add(control);
	}
}
