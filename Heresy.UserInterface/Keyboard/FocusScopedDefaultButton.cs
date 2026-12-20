using System;
using System.Linq;
using System.Runtime.CompilerServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Heresy.UserInterface.Keyboard;

/// <summary>Give one group of fields a contextual Enter action. The
/// field set may be replaced when a dynamic parameter editor is rebuilt.
/// Open ComboBoxes and multiline input retain native key handling.</summary>
internal sealed class FocusScopedDefaultButton
{
    // Popup items have their own visual root. Handle the modified key
    // at the item itself, before native toggle-selection processing.
    private static readonly ConditionalWeakTable<ComboBox, FocusScopedDefaultButton> ScopedBoxes = new();

    static FocusScopedDefaultButton()
    {
        InputElement.KeyDownEvent.AddClassHandler<ComboBoxItem>((item, e) =>
        {
            if (item.Parent is ComboBox box && box.IsDropDownOpen
                && ScopedBoxes.TryGetValue(box, out _)
                && IsPrimaryEnter(e))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private static bool IsPrimaryEnter(KeyEventArgs e)
        => e.Key == Key.Enter && (e.KeyModifiers & ApplicationShortcutKeys.PrimaryModifier) != 0;

    private readonly Button _button;
    private Button? _fallback;
    private Control[] _fields = [];

    private FocusScopedDefaultButton(Button button)
    {
        _button = button;
        button.IsDefault = false;
        button.AttachedToVisualTree += (_, _) => Refresh();
        button.DetachedFromVisualTree += (_, _) => SetDefault(false);
        button.PropertyChanged += OnStateChanged;
    }

    internal static FocusScopedDefaultButton Bind(Button button, params Control[] fields)
    {
        var scope = new FocusScopedDefaultButton(button);
        scope.SetFields(fields);
        return scope;
    }

    /// <summary>Optional enclosing-dialog default. The local editing
    /// action takes precedence only while its field scope is eligible;
    /// never advertise two default actions in one top-level window.</summary>
    internal void SetFallback(Button fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        if (ReferenceEquals(fallback, _button))
            throw new ArgumentException("Fallback must be a separate button.", nameof(fallback));
        if (_fallback is not null && !ReferenceEquals(_fallback, fallback))
            _fallback.IsDefault = false;
        _fallback = fallback;
        Refresh();
    }

    internal void SetFields(params Control[] fields)
    {
        foreach (Control field in _fields)
        {
            if (field is ComboBox oldBox) ScopedBoxes.Remove(oldBox);
            field.PropertyChanged -= OnStateChanged;
            field.RemoveHandler(InputElement.KeyDownEvent, OnFieldKeyDown);
        }
        _fields = fields.Distinct().ToArray();
        foreach (Control field in _fields)
        {
            if (field is ComboBox box) ScopedBoxes.AddOrUpdate(box, this);
            field.PropertyChanged += OnStateChanged;
            field.AddHandler(InputElement.KeyDownEvent, OnFieldKeyDown,
                RoutingStrategies.Tunnel);
        }
        Refresh();
    }

    private static bool Eligible(Control field)
        => field.IsKeyboardFocusWithin && field.IsEffectivelyVisible
            && field.IsEffectivelyEnabled
            && field is not ComboBox { IsDropDownOpen: true }
            && field is not TextBox { AcceptsReturn: true };

    private void Refresh()
        => SetDefault(TopLevel.GetTopLevel(_button) is not null
            && _button.IsEffectivelyVisible && _button.IsEffectivelyEnabled
            && !_fields.OfType<ComboBox>().Any(box => box.IsDropDownOpen)
            && _fields.Any(Eligible));

    private void SetDefault(bool scoped)
    {
        // Disarm the prior default before enabling the next.
        if (scoped)
        {
            if (_fallback is not null) _fallback.IsDefault = false;
            _button.IsDefault = true;
        }
        else
        {
            _button.IsDefault = false;
            if (_fallback is not null) _fallback.IsDefault = true;
        }
    }

    private void OnStateChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == InputElement.IsKeyboardFocusWithinProperty
            || e.Property == ComboBox.IsDropDownOpenProperty
            || e.Property == TextBox.AcceptsReturnProperty
            || e.Property == InputElement.IsEffectivelyEnabledProperty
            || e.Property == Visual.IsVisibleProperty)
            Refresh();
    }

    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Enter || sender is not Control field)
            return;
        if (field is ComboBox { IsDropDownOpen: true } && IsPrimaryEnter(e))
        {
            e.Handled = true;
            return;
        }
        if (!Eligible(field) || !_button.IsEffectivelyEnabled
            || !_button.IsEffectivelyVisible
            || _fields.OfType<ComboBox>().Any(box => box.IsDropDownOpen))
            return;
        if (e.KeyModifiers != KeyModifiers.None)
        {
            // The route already captured the root's default handler;
            // disarming IsDefault mid-route cannot remove that invocation.
            // Consume modified Enter here (window preview shortcuts have
            // already had their opportunity to handle it).
            e.Handled = true;
            return;
        }
        e.Handled = true;
        _button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
