using System;

using Avalonia;
using Avalonia.Controls;

using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

/// <summary>
/// This prompt is about source text not yet applied to the song. The Save
/// action commits the script object; the document's Save/Save As remains
/// a separate persistence action.
/// </summary>
public sealed class UnsavedScriptSourceDialog : Window
{
    public UnsavedScriptSourceDialog(string sourceName, bool includesReleaseLimit = false)
        : this(sourceName, includesReleaseLimit, DialogActionPolicy.Current)
    { }

    internal UnsavedScriptSourceDialog(string sourceName, bool includesReleaseLimit, DialogActionOrder policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        Title = "Unsaved script source";
        Width = 540;
        Height = 220;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Button save = new() { Content = "S_ave", MinWidth = 95 };
        save.Click += (_, _) => Close(UnsavedChangesChoice.Save);
        Button discard = new() { Content = "_Discard", MinWidth = 95 };
        discard.Click += (_, _) => Close(UnsavedChangesChoice.Discard);
        Button cancel = new() { Content = "Ca_ncel", MinWidth = 95 };
        cancel.Click += (_, _) => Close(UnsavedChangesChoice.Cancel);
        DialogActionLayout.ConfigureButtons(save, cancel);
        Opened += (_, _) => save.Focus();

        StackPanel actions = DialogActionLayout.CreateButtons(policy, 8,
            (save, DialogActionRole.Accept), (discard, DialogActionRole.Discard), (cancel, DialogActionRole.Cancel));

        Content = DialogActionLayout.Create(
            new TextBlock
            {
                Text = includesReleaseLimit
                    ? $"Save unsaved expression or release-limit changes to {sourceName} before leaving? " +
                        "Save applies both to the song; Discard keeps the previously applied values."
                    : $"Save unsaved script source changes to {sourceName} before leaving? " +
                        "Save applies the source to the song; Discard keeps the previously applied source.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            },
            actions, new Thickness(18), spacing: 16);
    }
}
