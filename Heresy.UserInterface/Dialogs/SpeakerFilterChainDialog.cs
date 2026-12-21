using System;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.Core.Filters;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Standalone inline speaker Filter editor. Each serial stage is a
/// normal reusable FilterKind and typed parameter set, but the result is a
/// frozen audio preference independent of a SongDocument or its revisions.</summary>
public sealed class SpeakerFilterChainDialog : Window
{
    private readonly TextBox _editor;
    private readonly TextBlock _error = new()
    {
        Foreground = Brushes.IndianRed,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly int _sampleRate;
    private readonly int _speaker;

    public SpeakerFilterChainDialog(FilterInstance? initial, int sampleRate, int speaker)
        : this(initial, sampleRate, speaker, DialogActionPolicy.Current)
    { }

    internal SpeakerFilterChainDialog(FilterInstance? initial, int sampleRate, int speaker, DialogActionOrder policy)
    {
        _sampleRate = sampleRate;
        _speaker = speaker;
        Title = $"Speaker {speaker + 1} — reusable Filter chain";
        Width = 790;
        Height = 595;
        MinWidth = 600;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _editor = new TextBox
        {
            Text = initial is null ? SpeakerFilterChainText.Default
                : SpeakerFilterChainText.Format(initial),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        string kinds = string.Join(", ", FilterCatalogue.MenuItems
            .Where(item => item.IsSelectable)
            .Select(item => item.Kind!.Value.ToString()));
        TextBlock help = new()
        {
            Text = "One serial stage per line: Kind Parameter=Value ... "
                + "Numeric values are in invariant units (Hz, seconds, etc.). "
                + "Missing parameters use catalogue defaults. Lines beginning with # are comments. "
                + "Stage order is processing order. Example: OnePole CutoffHz=1000 Mode=LowPass "
                + "(TPT); SpeakerLegacyRc CutoffHz=1000 Mode=LowPass keeps old audio output behavior. "
                + "Available kinds: " + kinds,
            TextWrapping = TextWrapping.Wrap,
        };
        Button accept = new() { Content = "_Apply chain", MinWidth = 110 };
        Button cancel = new() { Content = "Ca_ncel", MinWidth = 100, IsCancel = true };
        accept.Click += (_, _) =>
        {
            try
            {
                FilterInstance choice = SpeakerFilterChainText.Parse(
                    _editor.Text ?? "", _sampleRate, _speaker);
                Close(choice);
            }
            catch (Exception ex) when (ex is ArgumentException
                or InvalidOperationException or OverflowException)
            {
                _error.Text = ex.Message;
            }
        };
        cancel.Click += (_, _) => Close((FilterInstance?)null);
        StackPanel actions = DialogActionLayout.CreateButtons(policy, 8,
            (accept, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));
        Grid layout = new()
        {
            Margin = new Thickness(15),
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            RowSpacing = 12,
        };
        var helpScroll = new ScrollViewer
        {
            Content = help,
            MaxHeight = 160,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        Grid.SetRow(helpScroll, 0);
        Grid.SetRow(_editor, 1);
        Grid.SetRow(_error, 2);
        Grid.SetRow(actions, 3);
        layout.Children.Add(helpScroll);
        layout.Children.Add(_editor);
        layout.Children.Add(_error);
        layout.Children.Add(actions);
        Content = layout;
    }
}
