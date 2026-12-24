using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Common Test area for Synth and Sample editors. This control owns Test
/// piano and octave gestures plus window-wide Caps Lock and F8 observation.
/// An optional additional focus target shares the same physical-key state.
/// Its consumers receive only musical preview events, not keyboard state.
/// </summary>
public sealed class PianoTestControl : UserControl
{
    private readonly PianoPreviewKeyboard _keyboard = new();
    private readonly HeldPhysicalKeyRepeatFilter _repeats;
    private readonly HeldPhysicalKeyRepeatFilter _capsRepeats;
    private readonly PianoPreviewCapsLockMode _capsMode;
    private readonly Func<PianoPreviewEvent, Task> _onEvent;
    private readonly Func<bool> _hasVoices;
    private readonly Func<Task> _stopOwnVoices;
    private readonly InputElement? _additionalAuditionTarget;
    internal readonly Border _testArea;
    private readonly TextBlock _octave = new();
    internal readonly TextBlock _mode = new();
    private Window? _owner;
    private MidiPreviewRouter? _midiRouter;
    private readonly CheckBox _midiVelocity = new() { Content = "MIDI Velocity", IsChecked = true, IsVisible = false };
    private bool _updatingMidi;
    internal CheckBox MidiVelocityForTesting => _midiVelocity;

    internal void BindMidi(MidiPreviewRouter router)
    {
        if (ReferenceEquals(_midiRouter, router)) return;
        if (_midiRouter is not null) _midiRouter.PreferencesChanged -= UpdateMidi;
        _midiRouter = router;
        router.PreferencesChanged += UpdateMidi;
        UpdateMidi();
    }

    private void UpdateMidi()
    {
        _updatingMidi = true;
        try
        {
            _midiVelocity.IsVisible = _midiRouter?.InputConnected == true;
            _midiVelocity.IsChecked = _midiRouter?.UseVelocity ?? true;
        }
        finally { _updatingMidi = false; }
    }
    public PianoTestControl(
        Func<PianoPreviewEvent, Task> onEvent,
        Func<bool> hasVoices,
        Func<Task> stopOwnVoices,
        ICapsLockQuery? capsLockQuery = null,
        InputElement? additionalAuditionTarget = null)
    {
        _onEvent = onEvent ?? throw new ArgumentNullException(nameof(onEvent));
        _hasVoices = hasVoices ?? throw new ArgumentNullException(nameof(hasVoices));
        _stopOwnVoices = stopOwnVoices ?? throw new ArgumentNullException(nameof(stopOwnVoices));
        _additionalAuditionTarget = additionalAuditionTarget;
        _capsMode = new PianoPreviewCapsLockMode(
            capsLockQuery ?? new PlatformCapsLockQuery());
        _repeats = new HeldPhysicalKeyRepeatFilter(
            key => DispatchConfirmedRelease(key));
        // Caps Lock is observed even when Test is not focused; do not clear
        // its repeat history when the Test area loses focus.
        _capsRepeats = new HeldPhysicalKeyRepeatFilter(_ => { });

        _testArea = new Border
        {
            Focusable = true,
            IsTabStop = true,
            Background = Brushes.DimGray,
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(22, 9),
        };
        _testArea.Child = new Label
        {
            Content = "_Test",
            Target = _testArea,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            Padding = new Thickness(0),
        };
        _testArea.PointerPressed += (_, e) =>
        {
            _testArea.Focus();
            e.Handled = true;
        };
        _testArea.KeyDown += OnTestKeyDown;
        _testArea.KeyUp += OnTestKeyUp;
        _testArea.GotFocus += (_, _) =>
        {
            _testArea.BorderBrush = Brushes.LightSkyBlue;
            UpdateLabels();
        };
        _testArea.LostFocus += (_, _) =>
        {
            _testArea.BorderBrush = Brushes.Gray;
            ReleaseHeldKeys();
        };

        StackPanel description = new()
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        description.Children.Add(_octave);
        description.Children.Add(_mode);
        description.Children.Add(_midiVelocity);
        _midiVelocity.IsCheckedChanged += (_, _) =>
        {
            if (!_updatingMidi && _midiRouter is not null)
                _midiRouter.UseVelocity = _midiVelocity.IsChecked == true;
        };
        description.Children.Add(new TextBlock
        {
            Text = (additionalAuditionTarget is null
                ? "Click Test, then use "
                : "With Test or the selection list focused, use ")
                + "tracker piano keys (Z S X D C ...). "
                + "Keypad * / changes octave. Caps Lock switches Hold/Latch: "
                + "Hold releases keys; Latch keeps notes and suppresses close "
                + "neighbours. F8 stops all preview voices.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        });
        StackPanel row = new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(10, 6, 10, 10),
        };
        row.Children.Add(_testArea);
        row.Children.Add(description);
        Content = row;
        UpdateLabels();
    }

    public int BaseOctave => _keyboard.BaseOctave;

    internal void ClearCapsLockRepeatStateForTesting() => _capsRepeats.Clear();

    private void UpdateLabels()
    {
        _octave.Text = $"Audition octave: {_keyboard.BaseOctave}";
        _mode.Text = $"Mode: {(_capsMode.IsLatch ? "Latch" : "Hold")}"
            + (_capsMode.IsNativeStateAvailable ? "" : " (locally tracked)");
    }

    private void OnTestKeyDown(object? sender, KeyEventArgs e)
    {
        if (!PianoPreviewKeyboard.IsApplicable(e.PhysicalKey, e.KeyModifiers))
            return;
        e.Handled = true;
        // An explicitly disabled host cannot begin new notes. Conversion
        // Test now stays enabled and lets its controller track placeholders.
        if (!_repeats.KeyDown(e.PhysicalKey) || !IsEnabled)
            return;
        // Refresh authoritative OS state for each newly started note.
        // When unavailable, Refresh preserves the in-application mode.
        _capsMode.Refresh();
        PianoPreviewEvent? preview = _keyboard.KeyDown(
            e.PhysicalKey, e.KeyModifiers, _capsMode.IsLatch);
        if (preview is not null)
            Emit(preview);
        UpdateLabels();
    }

    private void OnTestKeyUp(object? sender, KeyEventArgs e)
    {
        if (_repeats.KeyUp(e.PhysicalKey))
            e.Handled = true;
    }

    private void DispatchConfirmedRelease(PhysicalKey key)
    {
        PianoPreviewEvent? preview = _keyboard.KeyUp(key);
        if (preview is not null)
            Emit(preview);
    }

    private void Emit(PianoPreviewEvent evt) => _ = _onEvent(evt);

    private void ReleaseHeldKeys()
    {
        _repeats.Clear();
        IReadOnlyList<PianoPreviewEvent> events = _keyboard.ReleaseHeld();
        foreach (PianoPreviewEvent evt in events)
            Emit(evt);
    }

    private bool AdditionalTargetFocused => _additionalAuditionTarget?.IsKeyboardFocusWithin == true;

    private void OnAdditionalTargetChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == InputElement.IsKeyboardFocusWithinProperty && !AdditionalTargetFocused)
            ReleaseHeldKeys();
    }

    private void OnOwnerActivated(object? sender, EventArgs e)
    {
        // Resynchronize if the user toggled Caps Lock while another window
        // was active. An unavailable query leaves the local mode unchanged.
        _capsMode.Refresh();
        UpdateLabels();
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e)
    {
        ReleaseHeldKeys();
        _capsRepeats.Clear();
    }

    private void OnOwnerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.PhysicalKey == PhysicalKey.CapsLock)
        {
            // Tunnel from the containing window, even for controls that
            // handle their own keyboard events. We observe without handling.
            if (_capsRepeats.KeyDown(e.PhysicalKey))
            {
                _capsMode.OnCapsLockPressed();
                UpdateLabels();
            }
            return;
        }

        if (e.Key == Key.F8)
        {
            if (!_hasVoices() && !_testArea.IsFocused && !AdditionalTargetFocused)
                return;
            e.Handled = true;
            // F8 still stops retained voices while new note input is disabled.
            if (_repeats.KeyDown(e.PhysicalKey))
                Emit(new PianoPreviewStopAll());
            return;
        }

        // The window tunnel runs before ListBoxItem/ListBox keyboard
        // navigation. Only consume the existing Test keyboard gestures.
        if (AdditionalTargetFocused && !e.Handled)
            OnTestKeyDown(sender, e);
    }

    private void OnOwnerKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.PhysicalKey == PhysicalKey.CapsLock)
        {
            _capsRepeats.KeyUp(e.PhysicalKey);
            // X11 may report the old locked state at KeyDown, but the
            // updated state by KeyUp. Always requery: an unavailable native
            // provider preserves the locally tracked mode unchanged.
            _capsMode.Refresh();
            UpdateLabels();
            return;
        }

        if (e.Key == Key.F8)
        {
            if (_repeats.KeyUp(e.PhysicalKey))
                e.Handled = true;
        }
        else if (AdditionalTargetFocused)
            OnTestKeyUp(sender, e);
    }

    protected override void OnAttachedToVisualTree(
        VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _owner = TopLevel.GetTopLevel(this) as Window;
        if (_owner is not null)
        {
            _owner.Activated += OnOwnerActivated;
            _owner.Deactivated += OnOwnerDeactivated;
            _owner.AddHandler(InputElement.KeyDownEvent,
                OnOwnerKeyDown, RoutingStrategies.Tunnel,
                handledEventsToo: true);
            _owner.AddHandler(InputElement.KeyUpEvent,
                OnOwnerKeyUp, RoutingStrategies.Tunnel,
                handledEventsToo: true);
        }
        if (_additionalAuditionTarget is not null)
            _additionalAuditionTarget.PropertyChanged += OnAdditionalTargetChanged;
        _capsMode.Refresh();
        UpdateLabels();
    }

    protected override void OnDetachedFromVisualTree(
        VisualTreeAttachmentEventArgs e)
    {
        if (_additionalAuditionTarget is not null)
            _additionalAuditionTarget.PropertyChanged -= OnAdditionalTargetChanged;
        if (_owner is not null)
        {
            _owner.Activated -= OnOwnerActivated;
            _owner.Deactivated -= OnOwnerDeactivated;
            _owner.RemoveHandler(InputElement.KeyDownEvent, OnOwnerKeyDown);
            _owner.RemoveHandler(InputElement.KeyUpEvent, OnOwnerKeyUp);
            _owner = null;
        }
        if (_midiRouter is not null)
        {
            _midiRouter.PreferencesChanged -= UpdateMidi;
            _midiRouter = null;
        }
        ReleaseHeldKeys();
        _capsRepeats.Clear();
        _ = _stopOwnVoices();
        base.OnDetachedFromVisualTree(e);
    }
}
