using System;

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Heresy.UserInterface.Views;

/// <summary>Normal TreeView, with native mnemonic activation routed to its
/// selected row (or the empty list itself). Inherit the ordinary TreeView
/// theme; the access-key state machine remains entirely Avalonia-owned.</summary>
internal sealed class SongObjectTree : TreeView
{
    protected override Type StyleKeyOverride => typeof(TreeView);

    internal Action? AccessKeyAction { get; set; }

    protected override void OnAccessKey(RoutedEventArgs e)
    {
        if (AccessKeyAction is not { } activate)
        {
            base.OnAccessKey(e);
            return;
        }
        e.Handled = true;
        activate();
    }
}
