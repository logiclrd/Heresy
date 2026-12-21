using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Resolve the selected tone's staged Add/Update form before
/// leaving the Script Instrument. Closing the prompt is cancellation.</summary>
public sealed class UnsavedToneChangesDialog : Window
{
    public UnsavedToneChangesDialog(int toneIndex)
        : this(toneIndex, DialogActionPolicy.Current)
    { }

    internal UnsavedToneChangesDialog(int toneIndex, DialogActionOrder policy)
    {
        Title = "Unsaved tone changes";
        Width = 560;
        Height = 220;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Button update = new() { Content = "_Update Tone", MinWidth = 120 };
        update.Click += (_, _) => Close(UnsavedChangesChoice.Save);
        Button discard = new() { Content = "_Discard Changes", MinWidth = 145 };
        discard.Click += (_, _) => Close(UnsavedChangesChoice.Discard);
        Button cancel = new() { Content = "Ca_ncel", MinWidth = 95 };
        cancel.Click += (_, _) => Close(UnsavedChangesChoice.Cancel);
        DialogActionLayout.ConfigureButtons(update, cancel);
        Opened += (_, _) => update.Focus();

        StackPanel actions = DialogActionLayout.CreateButtons(policy, 8,
            (update, DialogActionRole.Accept), (discard, DialogActionRole.Discard), (cancel, DialogActionRole.Cancel));
        Content = DialogActionLayout.Create(new TextBlock
        {
            Text = $"Tone {toneIndex} has unapplied changes. Update the tone before returning to the document?",
            TextWrapping = TextWrapping.Wrap,
        }, actions, new Thickness(18), spacing: 16);
    }
}
