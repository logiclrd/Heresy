using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Shared precommit confirmation for physical Trim and Conversion.</summary>
internal sealed class IrreversibleSampleOperationDialog : Window
{
    internal static Task<bool> AskAsync(Window owner, string title, string affirmative, string details, bool songWillBeSaved)
        => new IrreversibleSampleOperationDialog(title, affirmative, details, songWillBeSaved).ShowAuditionDialog<bool>(owner);

    internal IrreversibleSampleOperationDialog(string title, string affirmative, string details, bool songWillBeSaved)
        : this(title, affirmative, details, songWillBeSaved, DialogActionPolicy.Current)
    { }

    internal IrreversibleSampleOperationDialog(string title, string affirmative, string details, bool songWillBeSaved, DialogActionOrder policy)
    {
        Title = title;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var confirm = new Button { Content = DialogActionLayout.WithConfirmationMnemonic(affirmative), MinWidth = 90 };
        var cancel = new Button { Content = "Ca_ncel", MinWidth = 90, IsDefault = true, IsCancel = true };
        confirm.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        Opened += (_, _) => cancel.Focus();
        var buttons = DialogActionLayout.CreateButtons(policy, 8,
            (confirm, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));
        var text = new StackPanel { Spacing = 12 };
        text.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = songWillBeSaved
            ? "The entire song will be saved, and all existing Undo/Redo history will be cleared."
            : "The song will not be saved. All existing Undo/Redo history will be cleared.",
            TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = "This operation cannot be undone.", FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap });
        Content = DialogActionLayout.Create(new ScrollViewer
        {
            Content = text, MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        }, buttons, new Thickness(18), spacing: 16);
    }
}
