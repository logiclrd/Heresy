using System;

using Avalonia.Controls;

namespace Heresy.UserInterface.Keyboard;

/// <summary>
/// Ordinary TextBox fields affected by domain Undo/Redo use the end of the
/// restored value, not a caret or selection inherited from the former text.
/// Call after projecting the restored value and establishing replay focus.
/// This is deliberately not an ordinary TextChanged handler.
/// </summary>
public static class HistoryTextBoxCaret
{
    public static void MoveToEndIfChanged(TextBox field, string? previousText)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!field.IsFocused || string.Equals(previousText, field.Text, StringComparison.Ordinal))
            return;

        int end = field.Text?.Length ?? 0;
        field.CaretIndex = end;
        field.SelectionStart = end;
        field.SelectionEnd = end;
    }
}
