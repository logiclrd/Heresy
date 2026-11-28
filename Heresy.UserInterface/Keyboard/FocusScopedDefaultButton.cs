using System;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Heresy.UserInterface.Keyboard;

/// <summary>Give a group of fields an Enter action only while one of those
/// fields has focus. A closed ComboBox uses the action; an open one retains
/// its own Enter/selection behavior. Never intercept multiline input.</summary>
internal static class FocusScopedDefaultButton
{
    internal static void Bind(Button button, params Control[] fields)
    {
        void Refresh()
            => button.IsDefault = button.IsVisible && fields.Any(field => field.IsKeyboardFocusWithin
                && (field is not ComboBox box || !box.IsDropDownOpen));

        button.IsDefault = false;
        button.DetachedFromVisualTree += (_, _) => button.IsDefault = false;
        foreach (Control field in fields)
        {
            field.PropertyChanged += (_, e) =>
            {
                if (e.Property == InputElement.IsKeyboardFocusWithinProperty
                    || e.Property == ComboBox.IsDropDownOpenProperty)
                    Refresh();
            };
            field.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Handled || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None
                    || !field.IsKeyboardFocusWithin
                    || field is ComboBox { IsDropDownOpen: true }
                    || field is TextBox { AcceptsReturn: true }
                    || !button.IsEnabled || !button.IsVisible)
                    return;
                e.Handled = true;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, RoutingStrategies.Tunnel);
        }
    }
}
