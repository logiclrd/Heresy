using System;
using System.Runtime.CompilerServices;

using Avalonia.Controls;

namespace Heresy.UserInterface.Views;

/// <summary>
/// One back action per top-level editor. The window uses this only for
/// unhandled Escape, after child controls have had their usual input route.
/// A weak key prevents departed editors from being retained by registration.
/// </summary>
internal static class EditorBackNavigation
{
    private static readonly ConditionalWeakTable<Control, Action> Actions = new();

    internal static void Bind(Control editor, Button button, Action back,
        Action? keyboardBack = null)
    {
        button.Click += (_, _) => back();
        Actions.Add(editor, keyboardBack ?? back);
    }

    internal static bool TryNavigate(Control editor)
    {
        if (!Actions.TryGetValue(editor, out Action? back))
            return false;
        back();
        return true;
    }
}
