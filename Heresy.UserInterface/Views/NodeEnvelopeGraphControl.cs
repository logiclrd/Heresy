using System;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;

using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

/// <summary>Shared envelope polyline, sustain guides and endpoint matching.</summary>
public sealed class NodeEnvelopeGraphControl : UserControl
{
	private readonly DocumentWorkspace _workspace;
	private readonly NodeEnvelopeDefinition _envelope;
	internal readonly NodeEnvelopeGraphSurface _surface;
	private readonly Grid _graphButtons;
	internal readonly Button _replaceInvalid = new()
	{
		Content = "Replace invalid node data",
		HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
		VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
		IsVisible = false,
	};
	internal readonly Button _fit = new()
	{
		Content = "↔",
		IsVisible = false,
		HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
		MinWidth = 35,
	};
	internal readonly Button _match = new()
	{
		Content = "Match",
		IsVisible = false,
		IsEnabled = false,
		HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
		MinWidth = 75,
	};

	public event EventHandler? EnvelopeChanged;
	public event EventHandler? SelectionChanged;
	public int SelectedNodeIndex => _surface.SelectedNodeIndex;
	internal Func<bool>? PrepareEdit { get => _surface.PrepareEdit; set => _surface.PrepareEdit = value; }
	internal Func<int, bool>? CanEditNode { get => _surface.CanEditNode; set => _surface.CanEditNode = value; }
	internal Func<NodeEnvelopeGraphEdit, bool>? CommitEdit { get; set; }
	internal bool IsKeyboardNudgeCommit => _surface.IsKeyboardNudgeCommit;
	internal event Action? KeyboardGestureEnded;
	internal void FinishKeyboardGesture() => _surface.FinishKeyboardGesture();
	internal bool HasPendingHistoryDrag => _surface.IsDragging;
	internal void CancelHistoryDrag() => _surface.CancelDrag();
	internal event Action? PointerGestureStateChanged;
	internal event Action? ReplaceInvalidRequested;
	internal void SelectNode(int index) => _surface.Select(index);
	internal void SetRecoveryState(bool desynchronized)
	{
		if (desynchronized) _surface.CancelDrag();
		_surface.IsEnabled = !desynchronized;
		_surface.Opacity = desynchronized ? 0.3 : 1;
		_graphButtons.IsEnabled = !desynchronized;
		_replaceInvalid.IsVisible = desynchronized;
	}

	internal void FocusNode(int index)
	{
		_surface.Select(index);
		_surface.Focus();
	}

	public NodeEnvelopeGraphControl(
		DocumentWorkspace workspace, NodeEnvelopeDefinition envelope)
	{
		_workspace = workspace
			?? throw new ArgumentNullException(nameof(workspace));
		_envelope = envelope
			?? throw new ArgumentNullException(nameof(envelope));
		if (!workspace.Document.TryGet(envelope.Id, out SongObject? stored)
			|| !ReferenceEquals(stored, envelope))
			throw new InvalidOperationException(
				"The envelope is not part of the active document.");

		_surface = new NodeEnvelopeGraphSurface(envelope);
		_surface.SelectionChanged += () =>
		{
			UpdateMatch();
			SelectionChanged?.Invoke(this, EventArgs.Empty);
		};
		_surface.CommitRequested += Commit;
		_surface.KeyboardGestureEnded += () => KeyboardGestureEnded?.Invoke();
		_surface.PointerGestureStateChanged += () => PointerGestureStateChanged?.Invoke();
		_surface.DomainChanged += UpdateFit;
		_match.Click += (_, _) => MatchSelected();
		_fit.Click += (_, _) => _surface.FitTimeDomain();
		Grid buttons = _graphButtons = new()
		{
			ColumnDefinitions = new ColumnDefinitions("*,Auto"),
		};
		buttons.Children.Add(_match);
		Grid.SetColumn(_fit, 1);
		buttons.Children.Add(_fit);
		StackPanel content = new() { Spacing = 5 };
		Grid overlay = new();
		overlay.Children.Add(_surface);
		overlay.Children.Add(_replaceInvalid);
		_replaceInvalid.Click += (_, _) => ReplaceInvalidRequested?.Invoke();
		content.Children.Add(overlay);
		content.Children.Add(buttons);
		Content = content;
		UpdateMatch();
		UpdateFit();
		AttachedToVisualTree += OnAttached;
		DetachedFromVisualTree += OnDetached;
	}

	public void RefreshFromEnvelope()
	{
		_surface.RefreshFromEnvelope();
		UpdateMatch();
		UpdateFit();
	}

	private void UpdateFit()
		=> _fit.IsVisible = _surface.HasUnusedTimeDomain;

	private void UpdateMatch()
	{
		int selected = SelectedNodeIndex;
		int start = _envelope.SustainStartIndex;
		int end = _envelope.SustainEndIndex;
		bool visible = _envelope.SustainLoopMode != EnvelopeSustainLoopMode.None
			&& start != end && (selected == start || selected == end);
		_match.IsVisible = visible;
		_match.IsEnabled = visible
			&& _envelope.Nodes[start].Value != _envelope.Nodes[end].Value;
	}

	internal void MatchSelected()
	{
		if (PrepareEdit?.Invoke() == false || !_match.IsEnabled || !_match.IsVisible)
			return;
		int selected = SelectedNodeIndex;
		if (CanEditNode?.Invoke(selected) == false) return;
		int opposite = selected == _envelope.SustainStartIndex
			? _envelope.SustainEndIndex : _envelope.SustainStartIndex;
		EnvelopeNode[] nodes = _envelope.Nodes.ToArray();
		nodes[selected] = nodes[selected] with
		{
			Value = nodes[opposite].Value,
		};
		Commit(new NodeEnvelopeGraphEdit(
			nodes, _envelope.SustainStartIndex, _envelope.SustainEndIndex,
			selected));
	}

	private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
	{
		_envelope.Changed += OnEnvelopeChanged;
		RefreshFromEnvelope();
	}

	private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
	{
		_envelope.Changed -= OnEnvelopeChanged;
		_surface.FinishKeyboardGesture();
		_surface.CancelDrag();
	}

	private void OnEnvelopeChanged(object? sender, EventArgs e)
	{
		// Unrelated song mutations no longer redraw this graph. A new,
		// accepted state in its own Envelope invalidates any old drag.
		if (_surface.IsDragging)
			_surface.CancelDrag();
		RefreshFromEnvelope();
	}

	internal void Commit(NodeEnvelopeGraphEdit edited)
	{
		try
		{
			int previous = SelectedNodeIndex;
			if (CommitEdit is { } commit)
			{
				if (!commit(edited))
				{
					RefreshFromEnvelope();
					return;
				}
			}
			else
				EnvelopeDocumentEditor.UpdateNodeEnvelope(
					_workspace, _envelope, edited.Nodes,
					edited.SustainStartIndex, edited.SustainEndIndex,
					_envelope.SustainLoopMode);
			_surface.Select(edited.SelectedNodeIndex < 0 && _surface.IsFocused
				? Math.Clamp(previous, 0, _envelope.Nodes.Count - 1)
				: edited.SelectedNodeIndex);
			RefreshFromEnvelope();
			EnvelopeChanged?.Invoke(this, EventArgs.Empty);
		}
		catch
		{
			RefreshFromEnvelope();
			throw;
		}
	}
}

/// <summary>All editing geometry is delegated to the pure geometry model,
/// keeping drawing and pointer hit/drag rules identical.</summary>
internal sealed class NodeEnvelopeGraphSurface : Control
{
	private static readonly IBrush DarkBackground =
		new SolidColorBrush(Color.FromRgb(23, 27, 34));
	private static readonly IBrush LightBackground =
		new SolidColorBrush(Color.FromRgb(246, 247, 248));
	private static readonly IBrush Axis =
		new SolidColorBrush(Color.FromRgb(110, 120, 140));
	// Every node (including sustain endpoints) gets a curve-coloured
	// vertical guide at 40% opacity; time-grid lines remain neutral grey.
	private static readonly IBrush NodeGuide =
		new SolidColorBrush(Color.FromArgb(102, 97, 207, 246));
	private static readonly IBrush DarkLabel =
		new SolidColorBrush(Color.FromRgb(190, 199, 210));
	private static readonly IBrush LightLabel =
		new SolidColorBrush(Color.FromRgb(69, 79, 90));
	private static readonly IBrush DarkHoverBackground =
		new SolidColorBrush(Color.FromArgb(240, 44, 51, 63));
	private static readonly IBrush LightHoverBackground =
		new SolidColorBrush(Color.FromArgb(242, 226, 231, 236));
	private const double AxisFontSize = 10;
	private const double HoverFontSize = 11;
	private const double TimeLabelArea = 54;
	// Keep the thin green lines legible on both the dark and light
	// graph backgrounds without making them compete with the blue curve.
	private static readonly IBrush DarkValueLimitGuide =
		new SolidColorBrush(Color.FromRgb(96, 224, 138));
	private static readonly IBrush LightValueLimitGuide =
		new SolidColorBrush(Color.FromRgb(33, 130, 70));
	private static readonly IBrush Curve =
		new SolidColorBrush(Color.FromRgb(97, 207, 246));
	private static readonly IBrush Dot =
		new SolidColorBrush(Color.FromRgb(242, 223, 159));
	private static readonly IBrush Bracket =
		new SolidColorBrush(Color.FromRgb(255, 255, 255));
	private static readonly IBrush Sustain =
		new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80));
	internal static readonly Cursor NormalCursor =
		new(StandardCursorType.Arrow);
	internal static readonly Cursor EndpointCursor =
		new(StandardCursorType.SizeWestEast);
	internal static readonly Cursor RangeCursor =
		new(StandardCursorType.Ibeam);

	private readonly NodeEnvelopeDefinition _envelope;
	private EnvelopeNode[] _previewNodes;
	private int _selected = -1;
	private int _dragNode = -1;
	private int _dragGuide = -1;
	private IPointer? _dragCapture;
	private int _originalSustainStart;
	private int _originalSustainEnd;
	private int _previewSustainStart;
	private int _previewSustainEnd;
	private bool _dragMoved;
	private bool _blockedDrag;
	private Point _press;
	private Point _dragPointer;
	private bool _dragPrimaryHeld;
	private Point? _hoverPointer;
	private NodeEnvelopeGraphGeometry? _fixedLayout;
	private long _timeDomainTicks;

	internal int PreviewSustainStartForTesting => _previewSustainStart;
	internal int PreviewSustainEndForTesting => _previewSustainEnd;
	internal Point? HoverPointerForTesting => _hoverPointer;
	internal long TimeDomainTicksForTesting => _timeDomainTicks;
	internal System.Collections.Generic.IReadOnlyList<EnvelopeNode> PreviewNodesForTesting
		=> Array.AsReadOnly(_previewNodes);

	// These fixture setup operations intentionally bypass the pointer event
	// path. Each changes only the state explicitly requested by the test.
	internal void SetDragGuideForTesting(int guide) => _dragGuide = guide;

	internal void SetSustainPreviewForTesting(int start, int end)
	{
		_previewSustainStart = start;
		_previewSustainEnd = end;
	}

	internal void SetSustainDragOriginForTesting(int guide, int start, int end,
		NodeEnvelopeGraphGeometry geometry, Point press)
	{
		_dragGuide = guide;
		_dragNode = -1;
		_originalSustainStart = start;
		_originalSustainEnd = end;
		_fixedLayout = geometry;
		_press = press;
		_dragMoved = false;
	}

	public Func<bool>? PrepareEdit { get; set; }
	public Func<int, bool>? CanEditNode { get; set; }
	public event Action<NodeEnvelopeGraphEdit>? CommitRequested;
	public event Action? KeyboardGestureEnded;
	public event Action? PointerGestureStateChanged;
	private (Key Key, PhysicalKey Physical, KeyModifiers Modifiers)? _nudgeKey;
	public bool IsKeyboardNudgeCommit { get; private set; }

	private static bool SameDirectionKey(Key key, PhysicalKey physical, Key otherKey, PhysicalKey otherPhysical)
		=> physical != PhysicalKey.None && otherPhysical != PhysicalKey.None
			? physical == otherPhysical : key == otherKey;

	public void FinishKeyboardGesture()
	{
		if (_nudgeKey is null) return;
		_nudgeKey = null;
		KeyboardGestureEnded?.Invoke();
	}
	public event Action? SelectionChanged;
	public event Action? DomainChanged;
	public bool HasUnusedTimeDomain =>
		Layout()?.UnusedRightPixels > 1.0;

	public void FitTimeDomain()
	{
		if (IsDragging || _previewNodes.Length < 2)
			return;
		_timeDomainTicks = Math.Max(1, _previewNodes[^1].Time.Ticks);
		InvalidateVisual();
		DomainChanged?.Invoke();
	}
	public int SelectedNodeIndex => _selected;
	public bool IsDragging => _dragNode >= 0 || _dragGuide >= 0;
	public NodeEnvelopeGraphSurface(NodeEnvelopeDefinition envelope)
	{
		LostFocus += (_, _) => FinishKeyboardGesture();
		_envelope = envelope;
		_previewNodes = envelope.Nodes.ToArray();
		_timeDomainTicks = Math.Max(1, envelope.Nodes[^1].Time.Ticks);
		_previewSustainStart = envelope.SustainStartIndex;
		_previewSustainEnd = envelope.SustainEndIndex;
		MinWidth = 260;
		MinHeight = 200;
		Height = 250;
		ClipToBounds = true;
		Focusable = true;
		IsTabStop = true;
		PointerExited += (_, _) =>
		{
			_hoverPointer = null;
			InvalidateVisual();
		};
	}

	public void RefreshFromEnvelope()
	{
		if (IsDragging)
			return;
		_previewNodes = _envelope.Nodes.ToArray();
		ExpandTimeDomainToFinalNode();
		_previewSustainStart = _envelope.SustainStartIndex;
		_previewSustainEnd = _envelope.SustainEndIndex;
		if (_selected >= _previewNodes.Length)
			Select(IsFocused ? _previewNodes.Length - 1 : -1);
		InvalidateVisual();
		DomainChanged?.Invoke();
	}

	private void ExpandTimeDomainToFinalNode()
		=> _timeDomainTicks = Math.Max(
			_timeDomainTicks, Math.Max(1, _previewNodes[^1].Time.Ticks));

	public void Select(int nodeIndex)
	{
		if (nodeIndex < -1 || nodeIndex >= _previewNodes.Length)
			nodeIndex = -1;
		if (_selected == nodeIndex)
			return;
		_selected = nodeIndex;
		SelectionChanged?.Invoke();
		InvalidateVisual();
	}

	public void CancelDrag()
	{
		if (!IsDragging)
			return;
		IPointer? capture = _dragCapture;
		_dragCapture = null;
		_dragNode = -1;
		_dragGuide = -1;
		_dragMoved = false;
		_dragPrimaryHeld = false;
		_fixedLayout = null;
		if (capture is not null && ReferenceEquals(capture.Captured, this))
			capture.Capture(null);
		Cursor = NormalCursor;
		_previewNodes = _envelope.Nodes.ToArray();
		ExpandTimeDomainToFinalNode();
		_previewSustainStart = _envelope.SustainStartIndex;
		_previewSustainEnd = _envelope.SustainEndIndex;
		InvalidateVisual();
		DomainChanged?.Invoke();
		PointerGestureStateChanged?.Invoke();
	}

	private static FormattedText Label(string content, IBrush foreground,
		double size = AxisFontSize)
		=> new(content, CultureInfo.InvariantCulture,
			FlowDirection.LeftToRight, new Typeface(FontFamily.Default),
			size, foreground);

	internal NodeEnvelopeGraphGeometry? Layout()
	{
		if (Bounds.Width <= 2 * NodeEnvelopeGraphGeometry.Padding
			|| Bounds.Height <= NodeEnvelopeGraphGeometry.Padding + TimeLabelArea)
			return null;
		if (_fixedLayout is not null)
			return _fixedLayout.WithNodes(_previewNodes);
		(string minText, string maxText) =
			NodeEnvelopeGraphScale.ValueLabels(_envelope.Vmin, _envelope.Vmax);
		IBrush foreground = ActualThemeVariant == ThemeVariant.Light
			? LightLabel : DarkLabel;
		double labelWidth = Math.Max(
			Label(minText, foreground).Width,
			Label(maxText, foreground).Width);
		double left = Math.Min(
			Bounds.Width - NodeEnvelopeGraphGeometry.Padding - 1,
			Math.Max(NodeEnvelopeGraphGeometry.Padding, labelWidth + 12));
		return new NodeEnvelopeGraphGeometry(_previewNodes,
			Bounds.Width, Bounds.Height, _envelope.Vmin, _envelope.Vmax,
			_timeDomainTicks, leftPadding: left,
			bottomPadding: TimeLabelArea);
	}

	public override void Render(DrawingContext context)
	{
		base.Render(context);
		bool light = ActualThemeVariant == ThemeVariant.Light;
		context.FillRectangle(light ? LightBackground : DarkBackground,
			new Rect(Bounds.Size));
		NodeEnvelopeGraphGeometry? graph = Layout();
		if (graph is null)
			return;
		IBrush labelBrush = light ? LightLabel : DarkLabel;
		Pen gray = new(Axis, 1);
		context.DrawLine(gray,
			new Point(graph.Left, graph.Top),
			new Point(graph.Left, graph.Bottom));

		int start = _previewSustainStart;
		int end = _previewSustainEnd;
		double sx = graph.Point(start).X;
		double ex = graph.Point(end).X;
		if (_envelope.SustainLoopMode != EnvelopeSustainLoopMode.None)
			context.FillRectangle(Sustain,
				new Rect(sx, graph.Top, Math.Max(0, ex - sx),
					graph.Bottom - graph.Top));

		// Gray time subdivisions are based on the LAST NODE, not on
		// the possibly expanded/frozen horizontal viewport domain.
		// Every vertical line has its own fixed-point time label.
		(double interval, int decimals) =
			NodeEnvelopeGraphScale.TimeStep(_previewNodes[^1].Time);
		if (interval > 0)
		{
			double tickSpacing = graph.X(interval * TimeSpan.TicksPerSecond)
				- graph.Left;
			FormattedText sample = Label(
				NodeEnvelopeGraphScale.TimeLabel(_previewNodes[^1].Time.TotalSeconds,
					decimals), labelBrush);
			int lanes = (int)Math.Clamp(
				Math.Ceiling((sample.Width + 3) / Math.Max(tickSpacing, 1)),
				1, 3);
			double domainSeconds = graph.DomainTicks
				/ (double)TimeSpan.TicksPerSecond;
			// An old expanded domain can outlive a much shorter
			// envelope. Bound drawing work for that extreme case.
			int maxTick = (int)Math.Min(512,
				Math.Floor(domainSeconds / interval + 1e-9));
			for (int index = 0; index <= maxTick; index++)
			{
				double seconds = index * interval;
				double x = graph.X(seconds * TimeSpan.TicksPerSecond);
				if (x > graph.Right + 0.01)
					break;
				context.DrawLine(gray, new Point(x, graph.Top),
					new Point(x, graph.Bottom));
				FormattedText text = Label(
					NodeEnvelopeGraphScale.TimeLabel(seconds, decimals),
					labelBrush);
				double labelX = Math.Clamp(x - text.Width / 2,
					0, Math.Max(0, Bounds.Width - text.Width));
				double labelY = graph.Bottom + 3
					+ (index % lanes) * (text.Height + 2);
				context.DrawText(text, new Point(labelX, labelY));
			}
		}

		// The former thick bottom baseline is removed. The only gray
		// horizontal axis denotes actual numeric zero, and is absent
		// when zero is beyond the displayed value range.
		if (graph.ZeroAxisY is double zeroY)
			context.DrawLine(gray, new Point(graph.Left, zeroY),
				new Point(graph.Right, zeroY));

		// Render green bounds AFTER zero so green wins if Vmin/Vmax=0.
		(double minY, double maxY) = graph.ValueLimitGuideYs;
		Pen valueGuide = new(light
			? LightValueLimitGuide : DarkValueLimitGuide, 1);
		context.DrawLine(valueGuide,
			new Point(graph.Left, minY), new Point(graph.Right, minY));
		context.DrawLine(valueGuide,
			new Point(graph.Left, maxY), new Point(graph.Right, maxY));

		(string minLabel, string maxLabel) =
			NodeEnvelopeGraphScale.ValueLabels(_envelope.Vmin, _envelope.Vmax);
		DrawValueLabel(context, graph, minLabel, minY, labelBrush);
		DrawValueLabel(context, graph, maxLabel, maxY, labelBrush);

		// Node guides use the same blue as the envelope polyline with
		// exactly 40% opacity. Sustain endpoints remain three pixels wide.
		for (int index = 0; index < graph.Count; index++)
		{
			(double x, _) = graph.Point(index);
			bool boundary = _envelope.SustainLoopMode
				!= EnvelopeSustainLoopMode.None
				&& (index == start || index == end);
			context.DrawLine(new Pen(NodeGuide, boundary ? 3 : 1),
				new Point(x, graph.Top), new Point(x, graph.Bottom));
		}

		for (int index = 0; index + 1 < graph.Count; index++)
		{
			(double x1, double y1) = graph.Point(index);
			(double x2, double y2) = graph.Point(index + 1);
			context.DrawLine(new Pen(Curve, 2),
				new Point(x1, y1), new Point(x2, y2));
			if (_envelope.SustainLoopMode != EnvelopeSustainLoopMode.None
				&& index >= start && index < end)
				context.DrawLine(new Pen(Sustain, 3),
					new Point(x1, y1), new Point(x2, y2));
		}

		for (int index = 0; index < graph.Count; index++)
		{
			(double x, double y) = graph.Point(index);
			context.DrawEllipse(Dot, null, new Point(x, y),
				NodeEnvelopeGraphGeometry.NodeRadius,
				NodeEnvelopeGraphGeometry.NodeRadius);
			if (index == _selected)
				DrawSelection(context, x, y, light);
		}
		DrawHoverCoordinates(context, graph, light);
	}

	private static void DrawValueLabel(DrawingContext context,
		NodeEnvelopeGraphGeometry graph, string value, double y, IBrush brush)
	{
		FormattedText label = Label(value, brush);
		context.DrawText(label, new Point(
			Math.Max(0, graph.Left - label.Width - 7),
			y - label.Height / 2));
	}

	/// <summary>Noninteractive coordinate cards follow the mouse, not a
	/// selected node. All overlapping drag-hit dots are reported and
	/// stacked with a 2-pixel gap, in node order.</summary>
	private void DrawHoverCoordinates(DrawingContext context,
		NodeEnvelopeGraphGeometry graph, bool light)
	{
		if (_hoverPointer is not Point pointer)
			return;
		int[] hits = graph.HitNodes(pointer.X, pointer.Y);
		if (hits.Length == 0)
			return;
		IBrush textBrush = light ? LightLabel : DarkLabel;
		IBrush fill = light ? LightHoverBackground : DarkHoverBackground;
		FormattedText[] labels = hits.Select(index =>
			Label(NodeEnvelopeGraphScale.NodeCoordinates(_previewNodes[index]),
				textBrush, HoverFontSize)).ToArray();
		double rowHeight = Math.Max(18, labels.Max(x => x.Height) + 5);
		double maxWidth = labels.Max(x => x.Width) + 10;
		double totalHeight = labels.Length * rowHeight
			+ (labels.Length - 1) * 2;
		double left = Math.Clamp(pointer.X + 9, 0,
			Math.Max(0, Bounds.Width - maxWidth));
		double top = pointer.Y + 14;
		if (top + totalHeight > Bounds.Height)
			top = pointer.Y - totalHeight - 9;
		top = Math.Clamp(top, 0, Math.Max(0, Bounds.Height - totalHeight));
		for (int i = 0; i < labels.Length; i++)
		{
			double y = top + i * (rowHeight + 2);
			context.FillRectangle(fill,
				new Rect(left, y, maxWidth, rowHeight), 3);
			context.DrawText(labels[i], new Point(left + 5,
				y + (rowHeight - labels[i].Height) / 2));
		}
	}

	private static void DrawSelection(DrawingContext context, double x, double y, bool light)
	{
		// A 6-pixel dot: brackets are 8 pixels tall and have a
		// 2-pixel clear gap to its nearest horizontal edge.
		Pen pen = new(light ? Brushes.Black : Bracket, 1);
		const double inner = 5;
		const double outer = 7;
		const double halfHeight = NodeEnvelopeGraphGeometry.NodeRadius + 1;
		foreach (double dir in new[] { -1.0, +1.0 })
		{
			double a = x + dir * inner;
			double b = x + dir * outer;
			context.DrawLine(pen, new Point(b, y - halfHeight),
				new Point(b, y + halfHeight));
			context.DrawLine(pen, new Point(a, y - halfHeight),
				new Point(b, y - halfHeight));
			context.DrawLine(pen, new Point(a, y + halfHeight),
				new Point(b, y + halfHeight));
		}
	}

	protected override void OnPointerPressed(PointerPressedEventArgs e)
	{
		base.OnPointerPressed(e);
		FinishKeyboardGesture();
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
			return;
		// A local invalid text draft must not be silently replaced by a
		// graphical edit. Commit valid text before deriving hit geometry.
		if (PrepareEdit?.Invoke() == false)
		{
			e.Handled = true;
			return;
		}
		NodeEnvelopeGraphGeometry? graph = Layout();
		if (graph is null)
			return;
		Point pointer = e.GetPosition(this);
		_hoverPointer = pointer;
		InvalidateVisual();
		int selected = graph.HitNode(pointer.X, pointer.Y);

		// The node dot takes precedence over the 5-pixel-wide guide.
		int guide = selected < 0
			&& _envelope.SustainLoopMode != EnvelopeSustainLoopMode.None
			? graph.HitGuide(pointer.X, pointer.Y) : -1;
		// Avalonia counts consecutive presses (1, 2, 3, 4, ...).
		// Pair them without overlap: press 3 begins a fresh single
		// click/drag, and only press 4 completes the next double-click.
		if (e.ClickCount >= 2 && (e.ClickCount & 1) == 0)
		{
			if (selected < 0)
				Select(-1);
			if (selected >= 0)
			{
				if (CanEditNode?.Invoke(selected) == false)
				{
					Select(selected);
					e.Handled = true;
					return;
				}
				NodeEnvelopeGraphEdit? edited = NodeEnvelopeGraphGeometry.Delete(
					_previewNodes, selected, _previewSustainStart,
					_previewSustainEnd);
				if (edited is not null)
					CommitRequested?.Invoke(edited);
			}
			else if (guide >= 0)
			{
				// Double-clicking any guide explicitly creates a
				// one-node sustain, unlike a self-drag.
				if (guide != _previewSustainStart
					|| guide != _previewSustainEnd)
					CommitRequested?.Invoke(new NodeEnvelopeGraphEdit(
						_previewNodes.ToArray(), guide, guide, _selected));
			}
			else
			{
				int segment = graph.HitSegment(
					pointer.X, pointer.Y, out EnvelopeNode? point);
				if (segment >= 0 && point is not null)
					CommitRequested?.Invoke(NodeEnvelopeGraphGeometry.Insert(
						_previewNodes, segment, point,
						_previewSustainStart, _previewSustainEnd));
			}
			e.Handled = true;
			return;
		}

		if (selected >= 0)
			Select(selected);
		else if (_selected < 0)
			Select(0);
		Focus();
		// Every non-endpoint guide is a fresh-range origin, including
		// guides between the current start and stop.
		if (selected >= 0 || guide >= 0)
		{
			_dragNode = selected;
			_dragGuide = selected >= 0 ? -1 : guide;
			_originalSustainStart = _previewSustainStart;
			_originalSustainEnd = _previewSustainEnd;
			_press = pointer;
			_dragPointer = pointer;
			_dragPrimaryHeld =
				(e.KeyModifiers & ApplicationShortcutKeys.PrimaryModifier) != 0;
			_dragMoved = false;
			_blockedDrag = false;
			_fixedLayout = graph;
			// Keep this image unchanged until capture is released.
			Cursor = guide < 0 ? NormalCursor
				: guide == _originalSustainStart
					|| guide == _originalSustainEnd
					? EndpointCursor : RangeCursor;
			_dragCapture = e.Pointer;
			e.Pointer.Capture(this);
			PointerGestureStateChanged?.Invoke();
		}
		e.Handled = true;
	}

	protected override void OnPointerMoved(PointerEventArgs e)
	{
		base.OnPointerMoved(e);
		Point pointer = e.GetPosition(this);
		_hoverPointer = pointer;
		InvalidateVisual();
		if (IsDragging)
		{
			_dragPointer = pointer;
			_dragPrimaryHeld =
				(e.KeyModifiers & ApplicationShortcutKeys.PrimaryModifier) != 0;
		}
		if (!IsDragging || _fixedLayout is null)
		{
			UpdateHoverCursor(pointer);
			return;
		}
		// Cursor is intentionally frozen at the image that was
		// displayed when pointer capture began.
		if (!_dragMoved && Math.Abs(pointer.X - _press.X) < 3
			&& Math.Abs(pointer.Y - _press.Y) < 3)
			return;
		UpdateDraggedPosition(pointer);
		e.Handled = true;
	}

	internal void UpdateHoverCursor(Point pointer)
	{
		if (IsDragging)
			return;
		NodeEnvelopeGraphGeometry? graph = Layout();
		if (graph is null
			|| graph.HitNode(pointer.X, pointer.Y) >= 0
			|| _envelope.SustainLoopMode == EnvelopeSustainLoopMode.None)
		{
			Cursor = NormalCursor;
			return;
		}
		int guide = graph.HitGuide(pointer.X, pointer.Y);
		Cursor = guide < 0 ? NormalCursor
			: guide == _previewSustainStart
				|| guide == _previewSustainEnd
				? EndpointCursor : RangeCursor;
	}

	internal void UpdateDraggedPosition(Point pointer)
	{
		if (!IsDragging || _fixedLayout is null)
			return;
		if (!_dragMoved && Math.Abs(pointer.X - _press.X) < 3
			&& Math.Abs(pointer.Y - _press.Y) < 3)
			return;
		if (_blockedDrag) return;
		if (_dragNode >= 0 && CanEditNode?.Invoke(_dragNode) == false)
		{
			_blockedDrag = true;
			return;
		}
		_dragMoved = true;
		if (_dragNode >= 0)
		{
			EnvelopeNode moved = NodeEnvelopeGraphGeometry.Move(
				_previewNodes, _dragNode, _fixedLayout,
				pointer.X, pointer.Y, bypassValueClamp: _dragPrimaryHeld);
			if (moved != _previewNodes[_dragNode])
			{
				_previewNodes[_dragNode] = moved;
				if (_dragNode == _previewNodes.Length - 1
					&& moved.Time.Ticks > _timeDomainTicks)
				{
					ExpandTimeDomainToFinalNode();
					_fixedLayout = new NodeEnvelopeGraphGeometry(
						_previewNodes, Bounds.Width, Bounds.Height,
						_envelope.Vmin, _envelope.Vmax, _timeDomainTicks,
					leftPadding: _fixedLayout.Left,
					bottomPadding: Bounds.Height - _fixedLayout.Bottom);
				}
				InvalidateVisual();
				DomainChanged?.Invoke();
			}
		}
		else if (_dragGuide >= 0)
		{
			int target = _fixedLayout.ClosestGuide(pointer.X);
			if (target >= 0)
			{
				(int start, int end) =
					_dragGuide == _originalSustainStart
						|| _dragGuide == _originalSustainEnd
					? NodeEnvelopeGraphGeometry.MoveSustainBoundary(
						_originalSustainStart, _originalSustainEnd,
						_dragGuide, target)
					: NodeEnvelopeGraphGeometry.SelectSustainRegion(
						_dragGuide, target,
						_originalSustainStart, _originalSustainEnd);
				if (start != _previewSustainStart
					|| end != _previewSustainEnd)
				{
					_previewSustainStart = start;
					_previewSustainEnd = end;
					InvalidateVisual();
				}
			}
		}
	}

	protected override void OnPointerReleased(PointerReleasedEventArgs e)
	{
		base.OnPointerReleased(e);
		if (!IsDragging)
			return;
		// Render the final pointer position even on platforms which
		// coalesce the last move directly into pointer release.
		Point pointer = e.GetPosition(this);
		_hoverPointer = pointer;
		_dragPointer = pointer;
		_dragPrimaryHeld =
			(e.KeyModifiers & ApplicationShortcutKeys.PrimaryModifier) != 0;
		UpdateDraggedPosition(pointer);
		int dragged = _dragNode;
		bool changed = _dragMoved
			&& (!_previewNodes.SequenceEqual(_envelope.Nodes)
				|| _previewSustainStart != _envelope.SustainStartIndex
				|| _previewSustainEnd != _envelope.SustainEndIndex);
		NodeEnvelopeGraphEdit result = new(_previewNodes.ToArray(),
			_previewSustainStart, _previewSustainEnd,
			dragged >= 0 ? dragged : _selected);
		_dragNode = -1;
		_dragGuide = -1;
		_dragMoved = false;
		_dragPrimaryHeld = false;
		_fixedLayout = null;
		_dragCapture = null;
		e.Pointer.Capture(null);
		PointerGestureStateChanged?.Invoke();
		UpdateHoverCursor(e.GetPosition(this));
		if (changed)
			CommitRequested?.Invoke(result);
		else
			RefreshFromEnvelope();
		e.Handled = true;
	}

	// Use physical keypad positions even when Num Lock changes the
	// logical key to Home/PgUp/End/PgDn or an arrow. Dedicated navigation keys
	// are not diagonal aliases.
	internal static (int X, int Y) Direction(Key key, PhysicalKey physical) =>
		physical switch
		{
			PhysicalKey.NumPad7 => (-1, -1),
			PhysicalKey.NumPad9 => (1, -1),
			PhysicalKey.NumPad1 => (-1, 1),
			PhysicalKey.NumPad3 => (1, 1),
			PhysicalKey.NumPad8 => (0, -1),
			PhysicalKey.NumPad2 => (0, 1),
			PhysicalKey.NumPad4 => (-1, 0),
			PhysicalKey.NumPad6 => (1, 0),
			_ => key switch
			{
				Key.NumPad7 => (-1, -1), Key.NumPad9 => (1, -1),
				Key.NumPad1 => (-1, 1), Key.NumPad3 => (1, 1),
				Key.NumPad8 => (0, -1), Key.NumPad2 => (0, 1),
				Key.NumPad4 => (-1, 0), Key.NumPad6 => (1, 0),
				Key.Left => (-1, 0), Key.Right => (1, 0),
				Key.Up => (0, -1), Key.Down => (0, 1),
				_ => (0, 0),
			},
		};

	private bool HandleGraphKey(Key key, KeyModifiers modifiers, PhysicalKey physical)
	{
		(int dx, int dy) = Direction(key, physical);
		bool nudge = (dx != 0 || dy != 0)
			&& modifiers is KeyModifiers.Alt or KeyModifiers.Shift;
		if (_nudgeKey is { } active && (!nudge
			|| active.Modifiers != modifiers
			|| !SameDirectionKey(key, physical, active.Key, active.Physical)))
			FinishKeyboardGesture();
		if (modifiers is not (KeyModifiers.None or KeyModifiers.Alt or KeyModifiers.Shift))
			return false;
		if (dx == 0 && dy == 0)
			return false;
		if (IsDragging) return true;
		if (_selected < 0)
		{
			Select(0);
			if (modifiers == KeyModifiers.None) return true;
		}
		if (modifiers != KeyModifiers.None && PrepareEdit?.Invoke() == false)
			return true;
		NodeEnvelopeGraphGeometry? graph = Layout();
		if (graph is null) return true;
		if (_selected < 0) Select(0);
		if (modifiers == KeyModifiers.None)
		{
			int next = graph.DirectionalNeighbor(_selected, dx, dy);
			if (next >= 0) Select(next);
			return true;
		}
		if (CanEditNode?.Invoke(_selected) == false) return true;
		EnvelopeNode updated = graph.NudgePixels(_selected, dx, dy,
			modifiers == KeyModifiers.Alt ? 1 : 25);
		if (updated != _previewNodes[_selected])
		{
			EnvelopeNode[] nodes = _previewNodes.ToArray();
			nodes[_selected] = updated;
			_nudgeKey ??= (key, physical, modifiers);
			IsKeyboardNudgeCommit = true;
			try
			{
				CommitRequested?.Invoke(new NodeEnvelopeGraphEdit(
					nodes, _previewSustainStart, _previewSustainEnd, _selected));
			}
			finally { IsKeyboardNudgeCommit = false; }
		}
		return true;
	}

	protected override void OnGotFocus(FocusChangedEventArgs e)
	{
		base.OnGotFocus(e);
		if (_selected < 0) Select(0);
		else SelectionChanged?.Invoke();
		InvalidateVisual();
	}

	private void UpdateDragPrimaryHeld(bool held)
	{
		if (_dragNode < 0 || _fixedLayout is null
			|| _dragPrimaryHeld == held)
			return;
		_dragPrimaryHeld = held;
		// Key transitions have no accompanying pointer event. Reproject the
		// last captured position immediately without starting a new edit.
		UpdateDraggedPosition(_dragPointer);
	}

	protected override void OnKeyDown(KeyEventArgs e)
	{
		if (ApplicationShortcutKeys.IsPrimaryModifierKey(e.Key, OperatingSystem.IsMacOS()))
			UpdateDragPrimaryHeld(true);
		if (HandleGraphKey(e.Key, e.KeyModifiers, e.PhysicalKey))
		{
			e.Handled = true;
			return;
		}
		base.OnKeyDown(e);
	}

	protected override void OnKeyUp(KeyEventArgs e)
	{
		if (ApplicationShortcutKeys.IsPrimaryModifierKey(e.Key, OperatingSystem.IsMacOS()))
			UpdateDragPrimaryHeld(false);
		if (_nudgeKey is { } active
			&& (SameDirectionKey(e.Key, e.PhysicalKey, active.Key, active.Physical)
				|| (e.KeyModifiers & active.Modifiers) == 0))
			FinishKeyboardGesture();
		base.OnKeyUp(e);
	}

	protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
	{
		base.OnPointerCaptureLost(e);
		CancelDrag();
		_hoverPointer = null;
		InvalidateVisual();
	}
}
