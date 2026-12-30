using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.Views;

public sealed class PatternEffectStripControl : UserControl
{
	private const double TabWidth = 52;
	private const double RevealWidth = 5;
	private const double EdgeWidth = 16;
	private const double ScrollStep = 12;
	private const double DragThreshold = 4;

	private static readonly Color[] Palette =
	[
		Color.FromRgb(73, 91, 171),
		Color.FromRgb(0, 121, 107),
		Color.FromRgb(123, 31, 162),
		Color.FromRgb(216, 67, 21),
		Color.FromRgb(57, 73, 171),
		Color.FromRgb(93, 64, 55),
		Color.FromRgb(69, 90, 100),
		Color.FromRgb(85, 139, 47),
		Color.FromRgb(158, 157, 36),
		Color.FromRgb(0, 105, 92),
		Color.FromRgb(94, 53, 177),
		Color.FromRgb(198, 40, 40),
	];

	internal static System.Collections.Generic.IReadOnlyList<Color> PaletteForTesting => Array.AsReadOnly(Palette);

	internal readonly Canvas _canvas = new();
	private readonly double _viewportWidth;
	private readonly double _collapsedWidth;
	private readonly double _rowHeight;
	private readonly Action _requestExpansion;
	private readonly Action<int, ExpandedEffectField> _requestSelection;
	private readonly Action<int> _requestEditNative;
	private readonly Action<int, bool> _requestInsertNative;
	private readonly Action _requestInsertNativeEmpty;
	private readonly Action _requestCopyStack;
	private readonly Action _requestPasteStack;
	private readonly Action<int> _requestDelete;
	private readonly Action<int, bool> _requestInsert;
	private readonly Action<int?, bool, char> _requestInsertTracker;
	private readonly Action<int, int> _requestReorder;
	private readonly DispatcherTimer _scrollTimer;
	private readonly Func<IReadOnlyList<PatternEffectViewModel>, bool>? _isCurrentTarget;
	private readonly List<ContextMenu> _menus = [];
	private long _menuGeneration;
	private bool _effectsInitialized;
	private bool _rebuilding;
	private bool _rebuildAgain;
	private Border? _emptyPlaceholder;
	private static readonly IBrush UnselectedTabBrush = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
	private static readonly IBrush[] PaletteBrushes = Palette.Select(color => (IBrush)new SolidColorBrush(color)).ToArray();

	private IReadOnlyList<PatternEffectViewModel> _effects =
		Array.Empty<PatternEffectViewModel>();
	private bool _expanded;
	private bool _keyboardActive;
	private bool _gridFocused = true;
	private IBrush CursorBrush => _gridFocused ? Brushes.White : Brushes.Gray;
	private PatternCellField _collapsedField;
	private int _selectedEffectIndex = -1;
	private ExpandedEffectField _selectedExpandedField;
	private double _scrollOffset;
	private int _scrollDirection;
	private int _dragSourceIndex = -1;
	private IPointer? _dragPointer;
	private Point _dragStart;
	private bool _dragActive;
	private Rectangle? _dragOutline;
	internal Rectangle? DragOutlineForTesting => _dragOutline;

	// Exercise the ordinary capture-loss path without synthesizing another
	// pointer gesture or exposing the captured pointer for arbitrary writes.
	internal void ReleaseDragCaptureForTesting() => _dragPointer!.Capture(null);

	public PatternEffectStripControl(
		double viewportWidth,
		double collapsedWidth,
		double rowHeight,
		Action requestExpansion,
		Action<int, ExpandedEffectField> requestSelection,
		Action<int> requestEditNative,
		Action<int, bool> requestInsertNative,
		Action requestInsertNativeEmpty,
		Action requestCopyStack,
		Action requestPasteStack,
		Action<int> requestDelete,
		Action<int, bool> requestInsert,
		Action<int, int> requestReorder,
		Action<int?, bool, char> requestInsertTracker,
		Func<IReadOnlyList<PatternEffectViewModel>, bool>? isCurrentTarget = null)
	{
		if (!(viewportWidth > 0))
			throw new ArgumentOutOfRangeException(nameof(viewportWidth));
		if (!(collapsedWidth > 0) || collapsedWidth > viewportWidth)
			throw new ArgumentOutOfRangeException(nameof(collapsedWidth));
		if (!(rowHeight > 0))
			throw new ArgumentOutOfRangeException(nameof(rowHeight));

		_viewportWidth = viewportWidth;
		_collapsedWidth = collapsedWidth;
		_rowHeight = rowHeight;
		_requestExpansion =
			requestExpansion ?? throw new ArgumentNullException(nameof(requestExpansion));
		_requestSelection =
			requestSelection ?? throw new ArgumentNullException(nameof(requestSelection));
		_requestEditNative =
			requestEditNative ?? throw new ArgumentNullException(nameof(requestEditNative));
		_requestInsertNative =
			requestInsertNative ?? throw new ArgumentNullException(nameof(requestInsertNative));
		_requestInsertNativeEmpty =
			requestInsertNativeEmpty ?? throw new ArgumentNullException(nameof(requestInsertNativeEmpty));
		_requestCopyStack =
			requestCopyStack ?? throw new ArgumentNullException(nameof(requestCopyStack));
		_requestPasteStack =
			requestPasteStack ?? throw new ArgumentNullException(nameof(requestPasteStack));
		_requestDelete =
			requestDelete ?? throw new ArgumentNullException(nameof(requestDelete));
		_requestInsert =
			requestInsert ?? throw new ArgumentNullException(nameof(requestInsert));
		_requestReorder =
			requestReorder ?? throw new ArgumentNullException(nameof(requestReorder));
		_requestInsertTracker =
			requestInsertTracker ?? throw new ArgumentNullException(nameof(requestInsertTracker));

		_isCurrentTarget = isCurrentTarget;
		Width = collapsedWidth;
		Height = rowHeight;
		HorizontalAlignment = HorizontalAlignment.Right;
		Background = Brushes.Transparent;
		VerticalAlignment = VerticalAlignment.Center;
		ClipToBounds = true;
		Content = _canvas;
		PointerMoved += OnDragMoved;
		PointerReleased += OnDragReleased;
		PointerCaptureLost += (_, e) =>
		{
			// Capture transfer can raise a bubbled loss from a former
			// child. Only loss of the stable strip's capture cancels.
			if (ReferenceEquals(e.Source, this))
				CancelDrag();
		};

		_scrollTimer =
			new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(80),
			};
		DetachedFromVisualTree += (_, _) =>
		{
			RetireMenus();
			StopScrolling();
			CancelDrag();
		};
		_scrollTimer.Tick += (_, _) =>
		{
			if (_scrollDirection != 0)
				ScrollBy(_scrollDirection * ScrollStep);
		};
	}

	public bool IsExpanded => _expanded;

	/// <summary>Called only for a moved pointer by the owning editor.
	/// Layout-generated enter events on newly rebuilt tabs are not hover
	/// gestures. An already-expanded strip needs no further hover rebuild.</summary>
	internal void TryExpandFromPointer(Visual hit)
	{
		if (_expanded || _effects.Count == 0)
			return;

		// In compact mode the canvas's Border children are the actual
		// effect tabs. Do not expand merely for the transparent viewport.
		for (Visual? visual = hit; visual is not null && visual != this;
			visual = visual.GetVisualParent())
		{
			if (visual is Border && ReferenceEquals(visual.GetVisualParent(), _canvas))
			{
				_requestExpansion();
				return;
			}
		}
	}

	internal bool HasSameEffects(IReadOnlyList<PatternEffectViewModel> effects)
	{
		if (_effects.Count != effects.Count) return false;
		for (int i = 0; i < effects.Count; i++)
		{
			var a = _effects[i];
			var b = effects[i];
			if (!Equals(a.Effect, b.Effect) || a.IsTrackerStyle != b.IsTrackerStyle
				|| a.Command != b.Command || a.Parameter != b.Parameter
				|| a.CompactText != b.CompactText || a.ColorKey != b.ColorKey)
				return false;
		}
		return true;
	}

	public void SetEffects(IReadOnlyList<PatternEffectViewModel> effects)
	{
		ArgumentNullException.ThrowIfNull(effects);
		bool same = _effectsInitialized && HasSameEffects(effects);
		if (same)
		{
			bool sameTargets = true;
			for (int i = 0; i < effects.Count; i++)
				sameTargets &= ReferenceEquals(_effects[i].Effect, effects[i].Effect);
			if (sameTargets) return;
			// Equal authored values can still have different identities (undo,
			// reorder of equal slots). Retire actions, not identical stickers.
			RetireMenus();
			CancelDrag();
			_effects = effects.ToArray();
			return;
		}

		CancelDrag();
		_effectsInitialized = true;
		_effects = effects.ToArray();
		_scrollOffset = ClampScroll(_scrollOffset);
		Rebuild();
	}

	private readonly record struct Decoration(bool Active, PatternCellField Field,
		int Index, ExpandedEffectField ExpandedField, bool Focused);

	private Decoration EffectiveDecoration()
	{
		if (!_keyboardActive) return default;
		if (_expanded && _effects.Count != 0)
		{
			if ((uint)_selectedEffectIndex >= (uint)_effects.Count) return default;
			return new(true, default, _selectedEffectIndex, _selectedExpandedField, _gridFocused);
		}
		if (_collapsedField is not (PatternCellField.EffectCommand or PatternCellField.EffectParameter))
			return default;
		// In a collapsed multi-effect stack or native single tab, both
		// logical fields paint the same whole-tab outline.
		PatternCellField field = _effects.Count > 1 || _effects.Count == 1 && !_effects[0].IsTrackerStyle
			? PatternCellField.EffectCommand : _collapsedField;
		return new(true, field, -1, default, _gridFocused);
	}

	public void SetVisualState(
		bool expanded,
		bool keyboardActive,
		PatternCellField collapsedField,
		int selectedEffectIndex,
		ExpandedEffectField selectedExpandedField,
		bool gridFocused = true)
	{
		Ui1Diagnostics.VisualState();
		Decoration before = EffectiveDecoration();
		bool geometryChanged = _expanded != expanded;
		if (_expanded && !expanded)
		{
			_scrollOffset = 0;
			StopScrolling();
			CancelDrag();
		}

		_expanded = expanded;
		_keyboardActive = keyboardActive;
		_gridFocused = gridFocused;
		_collapsedField = collapsedField;
		_selectedEffectIndex = selectedEffectIndex;
		_selectedExpandedField = selectedExpandedField;
		if (geometryChanged)
		{
			double width = _expanded ? _viewportWidth : _collapsedWidth;
			if (Width != width)
			{
				Width = width;
				Ui1Diagnostics.PropertyWrite();
			}
			_scrollOffset = ClampScroll(_scrollOffset);
			Rebuild();
		}
		else if (before != EffectiveDecoration())
		{
			if (!_rebuilding) UpdateDecoration();
		}
		else
			Ui1Diagnostics.NoOpVisualState();
	}

	private void UpdateDecoration()
	{
		if (_effects.Count == 0)
		{
			bool visible = _keyboardActive && _collapsedField is
				PatternCellField.EffectCommand or PatternCellField.EffectParameter;
			if (!visible)
			{
				if (_emptyPlaceholder is not null)
					_canvas.Children.Remove(_emptyPlaceholder);
				return;
			}
			if (_emptyPlaceholder is null)
				AddEmptyCursorPlaceholder();
			else if (!_canvas.Children.Contains(_emptyPlaceholder))
				_canvas.Children.Add(_emptyPlaceholder);
			Border placeholder = _emptyPlaceholder!;
			SetBrush(placeholder, CursorBrush);
			Grid segments = (Grid)placeholder.Child!;
			SetSegment((Border)segments.Children[0], _collapsedField == PatternCellField.EffectCommand);
			SetSegment((Border)segments.Children[1], _collapsedField == PatternCellField.EffectParameter);
			return;
		}

		for (int i = 0; i < _effects.Count; i++)
		{
			Border tab = (Border)_canvas.Children[i];
			bool whole = IsWholeTabSelected(i, _effects[i]);
			SetThickness(tab, whole ? 2 : 1);
			SetBrush(tab, whole ? CursorBrush : UnselectedTabBrush);
			if (_effects[i].IsTrackerStyle && tab.Child is Grid segments)
			{
				SetSegment((Border)segments.Children[0], IsTrackerSegmentSelected(i, ExpandedEffectField.Command));
				SetSegment((Border)segments.Children[1], IsTrackerSegmentSelected(i, ExpandedEffectField.Parameter));
			}
		}
	}

	private void SetSegment(Border border, bool selected)
	{
		SetThickness(border, selected ? 2 : 0);
		// Clear segments need not depend on the grid's focus palette.
		SetBrush(border, selected ? CursorBrush : Brushes.Transparent);
	}

	private static void SetBrush(Border border, IBrush brush)
	{
		if (ReferenceEquals(border.BorderBrush, brush)) return;
		border.BorderBrush = brush;
		Ui1Diagnostics.PropertyWrite();
	}

	private static void SetThickness(Border border, double thickness)
	{
		Thickness value = new(thickness);
		if (border.BorderThickness == value) return;
		border.BorderThickness = value;
		Ui1Diagnostics.PropertyWrite();
	}

	public void ScrollBy(double delta)
	{
		if (!_expanded)
			return;

		double next = ClampScroll(_scrollOffset + delta);
		if (Math.Abs(next - _scrollOffset) < 0.01)
			return;

		_scrollOffset = next;
		Rebuild();
	}

	private void Rebuild()
	{
		if (_rebuilding) { _rebuildAgain = true; return; }
		_rebuilding = true;
		try
		{
			do
			{
				_rebuildAgain = false;
				RebuildGeometry();
				UpdateDecoration();
			}
			while (_rebuildAgain);
		}
		finally { _rebuilding = false; }
	}

	private void RebuildGeometry()
	{
		using var ui1Rebuild = Ui1Diagnostics.BeginRebuild();
		RetireMenus();
		_menus.Clear();
		ContextMenu = null;
		_canvas.Children.Clear();
		_emptyPlaceholder = null;
		_dragOutline = null;

		if (_effects.Count == 0)
		{
			ContextMenu = CreateDeferredMenu(this, null);
			return;
		}

		double layoutWidth =
			_expanded ? _viewportWidth : _collapsedWidth;
		EffectStripLayoutItem[] layout =
			_expanded
				? EffectStripLayout.Expanded(
					_effects.Count,
					layoutWidth,
					TabWidth,
					EdgeWidth,
					_scrollOffset)
				: EffectStripLayout.Compact(
					_effects.Count,
					layoutWidth,
					TabWidth,
					RevealWidth);

		foreach (EffectStripLayoutItem item in layout)
		{
			Control tab = BuildTab(item.Index, item.Width);
			Canvas.SetLeft(tab, item.X);
			Canvas.SetTop(tab, 1);
			_canvas.Children.Add(tab);
		}

		UpdateDragOutline();

		if (_expanded
			&& EffectStripLayout.GetMaximumExpandedScroll(
				_effects.Count,
				_viewportWidth,
				TabWidth,
				EdgeWidth) > 0)
		{
			AddScrollEdge(isLeft: true);
			AddScrollEdge(isLeft: false);
		}
	}

	private Control BuildTab(int index, double width)
	{
		Ui1Diagnostics.Tab();
		PatternEffectViewModel effect = _effects[index];
		Border outer =
			new()
			{
				Width = width,
				Height = Math.Max(1, _rowHeight - 2),
				CornerRadius = new CornerRadius(3),
				Background = BrushFor(effect.ColorKey),
				BorderThickness = new Thickness(
					IsWholeTabSelected(index, effect) ? 2 : 1),
				BorderBrush =
					IsWholeTabSelected(index, effect)
						? CursorBrush
						: UnselectedTabBrush,
				ClipToBounds = true,
			};

		outer.Child =
			effect.IsTrackerStyle
				? BuildTrackerContent(index, effect, width)
				: BuildNativeContent(effect);
		outer.ContextMenu = CreateDeferredMenu(outer, index);

		outer.PointerPressed += (_, e) =>
		{
			PointerPointProperties properties =
				e.GetCurrentPoint(outer).Properties;
			if (properties.IsRightButtonPressed)
				return;

			if (!effect.IsTrackerStyle
				&& properties.IsLeftButtonPressed
				&& e.ClickCount >= 2)
			{
				_requestSelection(index, ExpandedEffectField.Native);
				_requestEditNative(index);
				e.Handled = true;
				return;
			}

			if (!_expanded)
			{
				ExpandedEffectField collapsedField;
				if (!effect.IsTrackerStyle)
				{
					collapsedField = ExpandedEffectField.Native;
				}
				else
				{
					Point point = e.GetPosition(outer);
					collapsedField =
						point.X < Math.Min(20, width * 0.4)
							? ExpandedEffectField.Command
							: ExpandedEffectField.Parameter;
				}

				_requestSelection(index, collapsedField);
				e.Handled = true;
				return;
			}

			ExpandedEffectField field;
			if (!effect.IsTrackerStyle)
			{
				field = ExpandedEffectField.Native;
			}
			else
			{
				Point point = e.GetPosition(outer);
				field = point.X < Math.Min(20, width * 0.4)
					? ExpandedEffectField.Command
					: ExpandedEffectField.Parameter;
			}

			// Selecting a field may expand/rebuild the tabs. Record coordinates
			// in the stable strip, and capture that strip, not the tab
			// which the selection callback may already have removed.
			Point start = e.GetPosition(this);
			_requestSelection(index, field);

			if (properties.IsLeftButtonPressed && _expanded)
			{
				CancelDrag();
				_dragSourceIndex = index;
				_dragStart = start;
				_dragPointer = e.Pointer;
				e.Pointer.Capture(this);
			}
			e.Handled = true;
		};

		ToolTip.SetTip(outer, effect.CompactText);
		return outer;
	}

	// A drag is latched once the pointer has moved four DIPs radially
	// from MouseDown. Returning to the starting point does not cancel it.
	private bool HasDragDisplacement(Point point)
	{
		Vector delta = point - _dragStart;
		return delta.X * delta.X + delta.Y * delta.Y >= DragThreshold * DragThreshold;
	}

	private void OnDragMoved(object? sender, PointerEventArgs e)
	{
		if (_dragActive || !_expanded || !ReferenceEquals(_dragPointer, e.Pointer)
			|| !HasDragDisplacement(e.GetPosition(this)))
			return;

		_dragActive = true;
		UpdateDragOutline();
	}

	private void UpdateDragOutline()
	{
		if (_dragOutline is not null)
		{
			_canvas.Children.Remove(_dragOutline);
			_dragOutline = null;
		}

		if (!_dragActive || !_expanded || (uint)_dragSourceIndex >= (uint)_effects.Count)
			return;

		// The first N children are the tabs in effect order. Insert the
		// noninteractive outline above them but below the scroll edges.
		Control tab = _canvas.Children[_dragSourceIndex];
		_dragOutline = new Rectangle
		{
			Width = tab.Width,
			Height = tab.Height,
			Stroke = Brushes.White,
			StrokeThickness = 2,
			StrokeDashArray = new() { 1, 2 },
			IsHitTestVisible = false,
		};
		Canvas.SetLeft(_dragOutline, Canvas.GetLeft(tab));
		Canvas.SetTop(_dragOutline, Canvas.GetTop(tab));
		_canvas.Children.Insert(_effects.Count, _dragOutline);
	}

	private void OnDragReleased(object? sender, PointerReleasedEventArgs e)
	{
		if (!ReferenceEquals(_dragPointer, e.Pointer)
			|| e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
			return;

		int source = _dragSourceIndex;
		bool moved = _dragActive || HasDragDisplacement(e.GetPosition(this));
		int target = GetDragTargetIndex(e.GetPosition(_canvas).X);
		CancelDrag();
		if (_expanded && moved && source >= 0 && target != source)
			_requestReorder(source, target);
		e.Handled = true;
	}

	private void CancelDrag()
	{
		IPointer? pointer = _dragPointer;
		_dragPointer = null;
		_dragSourceIndex = -1;
		_dragActive = false;
		UpdateDragOutline();
		// Clear state first: releasing capture can synchronously raise
		// PointerCaptureLost.
		if (pointer is not null && ReferenceEquals(pointer.Captured, this))
			pointer.Capture(null);
	}

	internal bool OpenKeyboardMenu(int index)
	{
		Control target = _effects.Count == 0 ? this
			: _canvas.Children[Math.Clamp(index, 0, _effects.Count - 1)];
		if (target.ContextMenu is null || (_isCurrentTarget?.Invoke(_effects) == false))
			return false;
		// Use Avalonia's normal non-pointer context request, including its
		// pre-open event and placement/focus policy.
		var request = new ContextRequestedEventArgs { RoutedEvent = ContextRequestedEvent };
		target.RaiseEvent(request);
		return request.Handled;
	}

	// Each placement target keeps its own inexpensive Avalonia menu shell.
	// Actual MenuItems, submenus and swatches are created only when opening,
	// not even when expanding or scrolling a densely populated strip.
	private ContextMenu CreateDeferredMenu(Control target, int? index)
	{
		ContextMenu menu = new();
		_menus.Add(menu);
		Ui1Diagnostics.MenuShell();
		long session = 0;
		bool populated = false;
		bool IsTargetCurrent()
			=> ReferenceEquals(target.ContextMenu, menu)
				&& (index is int tab
					? (uint)tab < (uint)_effects.Count && _canvas.Children.Contains(target)
					: _effects.Count == 0)
				&& (_isCurrentTarget?.Invoke(_effects) ?? true);

		void Populate()
		{
			using var scope = Ui1Diagnostics.BeginMenuOpen();
			long opened = ++session;
			populated = true;
			long generation = _menuGeneration;
			bool Valid() => session == opened && generation == _menuGeneration && IsTargetCurrent();
			menu.ItemsSource = index is int i
				? BuildContextMenuItems(i, _effects[i], Valid)
				: BuildEmptyContextMenuItems(Valid);
		}

		menu.Opening += (_, args) =>
		{
			if (!IsTargetCurrent()) { args.Cancel = true; return; }
			if (!menu.IsOpen) Populate();
		};
		// Avalonia's explicit Open(Control) route may not raise Opening.
		menu.Opened += (_, args) =>
		{
			if (!ReferenceEquals(args.Source, menu)) return;
			if (!IsTargetCurrent()) { menu.Close(); return; }
			if (!populated) Populate();
		};
		menu.Closed += (_, args) =>
		{
			if (!ReferenceEquals(args.Source, menu)) return;
			long closed = ++session;
			populated = false;
			// The menu's interaction handler may still be unwinding a routed
			// click. Don't mutate its ItemsSource within the closing event.
			Dispatcher.UIThread.Post(() =>
			{
				if (session == closed && !menu.IsOpen) menu.ItemsSource = null;
			}, DispatcherPriority.Background);
		};
		return menu;
	}

	internal (int Tabs, int Shells, int Populated) DiagnosticCounts()
	{
		int tabs = 0, populated = 0;
		foreach (Control child in _canvas.Children)
			if (child.ContextMenu is not null) tabs++;
		foreach (ContextMenu menu in _menus)
			if (menu.ItemsSource is not null) populated++;
		return (tabs, _menus.Count, populated);
	}

	internal void RetireMenus()
	{
		_menuGeneration++;
		foreach (ContextMenu menu in _menus.ToArray())
			if (menu.IsOpen) menu.Close();
	}

	private object[] BuildContextMenuItems(
		int index,
		PatternEffectViewModel effect, Func<bool> valid)
	{
		Ui1Diagnostics.Menu();
		MenuItem insertTrackerBefore =
			new() { Header = "Insert Tracker Slot Before" };
		insertTrackerBefore.Click += (_, _) => { if (valid()) _requestInsert(index, false); };

		MenuItem insertTrackerAfter =
			new() { Header = "Insert Tracker Slot After" };
		insertTrackerAfter.Click += (_, _) => { if (valid()) _requestInsert(index, true); };

		MenuItem insertNativeBefore =
			new() { Header = "Insert Native Effect Before..." };
		insertNativeBefore.Click += (_, _) => { if (valid()) _requestInsertNative(index, false); };

		MenuItem insertNativeAfter =
			new() { Header = "Insert Native Effect After..." };
		insertNativeAfter.Click += (_, _) => { if (valid()) _requestInsertNative(index, true); };

		MenuItem copyStack = new() { Header = "Copy Effect Stack" };
		copyStack.Click += (_, _) => { if (valid()) _requestCopyStack(); };

		MenuItem pasteStack = new() { Header = "Paste Effect Stack" };
		pasteStack.Click += (_, _) => { if (valid()) _requestPasteStack(); };

		MenuItem delete = new() { Header = "Delete" };
		delete.Click += (_, _) => { if (valid()) _requestDelete(index); };

		List<object> items = [];
		if (!effect.IsTrackerStyle)
		{
			MenuItem edit =
				new()
				{
					Header = "Edit Parameters...",
				};
			edit.Click += (_, _) =>
			{
				if (!valid()) return;
				_requestSelection(index, ExpandedEffectField.Native);
				_requestEditNative(index);
			};
			items.Add(edit);
			items.Add(new Separator());
		}
		items.Add(copyStack);
		items.Add(pasteStack);
		items.Add(new Separator());
		items.Add(BuildPopulatedTrackerPicker(index, valid));
		items.Add(insertTrackerBefore);
		items.Add(insertTrackerAfter);
		items.Add(insertNativeBefore);
		items.Add(insertNativeAfter);
		items.Add(new Separator());
		items.Add(delete);

		return items.ToArray();
	}

	private object[] BuildEmptyContextMenuItems(Func<bool> valid)
	{
		Ui1Diagnostics.Menu();
		MenuItem pasteStack = new() { Header = "Paste Effect Stack" };
		pasteStack.Click += (_, _) => { if (valid()) _requestPasteStack(); };
		MenuItem insertNative = new() { Header = "Insert Native Effect..." };
		insertNative.Click += (_, _) => { if (valid()) _requestInsertNativeEmpty(); };
		return
		[
			pasteStack,
			new Separator(),
			BuildTrackerPicker(command => { if (valid()) _requestInsertTracker(null, false, command); }),
			insertNative,
		];
	}

	/// <summary>
	/// In a populated stack, menu placement is relative to the *clicked*
	/// sticker, never whichever item last held the keyboard cursor. Keep
	/// the existing blank-slot and native-effect actions alongside it.
	/// </summary>
	private MenuItem BuildPopulatedTrackerPicker(int effectIndex, Func<bool> valid)
		=> new()
		{
			Header = "Insert Tracker Effect...",
			ItemsSource = new[]
			{
				BuildTrackerPicker(
					command => { if (valid()) _requestInsertTracker(effectIndex, false, command); },
					"Before selected"),
				BuildTrackerPicker(
					command => { if (valid()) _requestInsertTracker(effectIndex, true, command); },
					"After selected"),
			},
		};

	private static MenuItem BuildTrackerCommandChoice(
		TrackerEffectCommand descriptor, Action<char> onChosen)
	{
		Ui1Diagnostics.Choice();
		MenuItem item = new()
		{
			Header = descriptor.DisplayName,
			// The swatch uses exactly the same palette and key as the
			// effect sticker, without compromising menu text contrast.
			Icon = new Border
			{
				Width = 12,
				Height = 12,
				CornerRadius = new CornerRadius(2),
				Background = BrushFor(PatternEffectCodec.TrackerColorKey(
					descriptor.Letter)),
			},
		};
		item.Click += (_, _) => onChosen(descriptor.Letter);
		return item;
	}

	private static MenuItem BuildTrackerPicker(
		Action<char> onChosen, string header = "Insert Tracker Effect...")
		=> new()
		{
			Header = header,
			ItemsSource = PatternEffectCodec.TrackerCommands
				.Select(descriptor => BuildTrackerCommandChoice(descriptor, onChosen))
				.ToArray(),
		};

	private int GetDragTargetIndex(double canvasX)
	{
		if (_effects.Count == 0)
			return 0;

		double maxScroll =
			EffectStripLayout.GetMaximumExpandedScroll(
				_effects.Count,
				_viewportWidth,
				TabWidth,
				EdgeWidth);
		double edge = maxScroll > 0
			? Math.Min(EdgeWidth, _viewportWidth / 2)
			: 0;
		double contentWidth = _effects.Count * TabWidth;
		double firstX = maxScroll > 0
			? edge
			: Math.Max(0, _viewportWidth - contentWidth);
		double contentX =
			canvasX + _scrollOffset - firstX;
		// The destination is the tab containing the drop point, not
		// the next tab when the pointer is in a tab's right half.
		int index = (int)Math.Floor(contentX / TabWidth);
		return Math.Clamp(index, 0, _effects.Count - 1);
	}

	private Control BuildTrackerContent(
		int index,
		PatternEffectViewModel effect,
		double width)
	{
		Grid grid = new();
		double commandWidth = Math.Min(20, width * 0.4);
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(commandWidth)));
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));

		Border command =
			BuildTextSegment(
				effect.Command?.ToString() ?? string.Empty,
				IsTrackerSegmentSelected(
					index,
					ExpandedEffectField.Command));
		Border parameter =
			BuildTextSegment(
				effect.Parameter?.ToString("X2") ?? string.Empty,
				IsTrackerSegmentSelected(
					index,
					ExpandedEffectField.Parameter));

		Grid.SetColumn(command, 0);
		Grid.SetColumn(parameter, 1);
		grid.Children.Add(command);
		grid.Children.Add(parameter);
		return grid;
	}

	private Control BuildNativeContent(PatternEffectViewModel effect)
		=> new TextBlock
		{
			Text = effect.CompactText,
			Foreground = Brushes.White,
			FontSize = 11,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
			Margin = new Thickness(3, 0),
		};

	private Border BuildTextSegment(string text, bool selected)
		=> new()
		{
			BorderThickness = selected
				? new Thickness(2)
				: new Thickness(0),
			BorderBrush = selected ? CursorBrush : Brushes.Transparent,
			Child = new TextBlock
			{
				Text = text,
				Foreground = Brushes.White,
				FontSize = 11,
				VerticalAlignment = VerticalAlignment.Center,
				HorizontalAlignment = HorizontalAlignment.Center,
			},
		};

	private void AddEmptyCursorPlaceholder()
	{
		double width = _expanded ? _viewportWidth : _collapsedWidth;
		double x = Math.Max(0, width - TabWidth);
		Border placeholder =
			new()
			{
				Width = Math.Min(TabWidth, width),
				Height = Math.Max(1, _rowHeight - 2),
				BorderBrush = CursorBrush,
				BorderThickness = new Thickness(1),
				CornerRadius = new CornerRadius(3),
				Opacity = 0.65,
			};

		Grid grid = new();
		grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(20)));
		grid.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
		Border command =
			new()
			{
				BorderBrush = CursorBrush,
				BorderThickness =
					_collapsedField == PatternCellField.EffectCommand
						? new Thickness(2)
						: new Thickness(0),
			};
		Border parameter =
			new()
			{
				BorderBrush = CursorBrush,
				BorderThickness =
					_collapsedField == PatternCellField.EffectParameter
						? new Thickness(2)
						: new Thickness(0),
			};
		Grid.SetColumn(parameter, 1);
		grid.Children.Add(command);
		grid.Children.Add(parameter);
		placeholder.Child = grid;

		Canvas.SetLeft(placeholder, x);
		Canvas.SetTop(placeholder, 1);
		_emptyPlaceholder = placeholder;
		_canvas.Children.Add(placeholder);
	}

	private bool IsWholeTabSelected(
		int index,
		PatternEffectViewModel effect)
	{
		if (!_keyboardActive)
			return false;

		if (_expanded)
		{
			return index == _selectedEffectIndex
				&& _selectedExpandedField == ExpandedEffectField.Native;
		}

		if (_effects.Count > 1)
			return _collapsedField is
				PatternCellField.EffectCommand
				or PatternCellField.EffectParameter;

		return !effect.IsTrackerStyle
			&& _collapsedField is
				PatternCellField.EffectCommand
					or PatternCellField.EffectParameter;
	}

	private bool IsTrackerSegmentSelected(
		int index,
		ExpandedEffectField field)
	{
		if (!_keyboardActive)
			return false;

		if (_expanded)
		{
			return index == _selectedEffectIndex
				&& _selectedExpandedField == field;
		}

		if (_effects.Count != 1)
			return false;

		return (_collapsedField == PatternCellField.EffectCommand
				&& field == ExpandedEffectField.Command)
			|| (_collapsedField == PatternCellField.EffectParameter
				&& field == ExpandedEffectField.Parameter);
	}

	private void AddScrollEdge(bool isLeft)
	{
		int direction = isLeft ? -1 : 1;
		Border edge =
			new()
			{
				Width = EdgeWidth,
				Height = _rowHeight,
				Background =
					new SolidColorBrush(Color.FromArgb(210, 35, 35, 35)),
				Child = new TextBlock
				{
					Text = isLeft ? "‹" : "›",
					Foreground = Brushes.White,
					FontWeight = FontWeight.Bold,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center,
				},
			};

		edge.PointerEntered += (_, _) =>
		{
			_scrollDirection = direction;
			ScrollBy(direction * ScrollStep);
			_scrollTimer.Start();
		};
		edge.PointerExited += (_, _) => StopScrolling();
		edge.PointerPressed += (_, e) =>
		{
			ScrollBy(direction * ScrollStep);
			e.Handled = true;
		};

		Canvas.SetLeft(
			edge,
			isLeft ? 0 : Math.Max(0, _viewportWidth - EdgeWidth));
		Canvas.SetTop(edge, 0);
		_canvas.Children.Add(edge);
	}

	private void StopScrolling()
	{
		_scrollDirection = 0;
		_scrollTimer.Stop();
	}

	private double ClampScroll(double value)
	{
		double max =
			EffectStripLayout.GetMaximumExpandedScroll(
				_effects.Count,
				_viewportWidth,
				TabWidth,
				EdgeWidth);
		return Math.Clamp(value, 0, max);
	}

	private static IBrush BrushFor(int key)
		=> PaletteBrushes[Math.Abs(key % Palette.Length)];
}
