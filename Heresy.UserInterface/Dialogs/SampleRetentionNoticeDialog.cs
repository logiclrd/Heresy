using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.Core.Persistence;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Actual postcommit source retention, independent of the confirmation.</summary>
internal sealed class SampleRetentionNoticeDialog : Window
{
    internal SampleRetentionNoticeDialog(Window owner, SampleReplacementResult result)
    {
        string path = result.RetainedOriginalPath ?? throw new ArgumentException("Missing retained source.");
        Title = "Original Sample data retained";
        Width = 560;
        double available = (owner.Screens.ScreenFromWindow(owner)?.WorkingArea.Height ?? 720) / owner.RenderScaling;
        MaxHeight = Math.Max(240, Math.Min(640, available - 64));
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var content = new StackPanel { Spacing = 10 };
        var references = result.References ?? Array.Empty<SampleRetainedReference>();
        var local = references.Where(r => r.SongPath is null).GroupBy(r => r.SampleId)
            .Select(g => g.First()).ToArray();
        var songs = references.Where(r => r.SongPath is not null).Select(r => r.SongPath!)
            .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        content.Children.Add(Wrapped("The original sample data has not been deleted."));
        var list = new StackPanel { Spacing = 4 };
        if (local.Length > 0)
        {
            list.Children.Add(Wrapped("It is also used by other Samples in this song:"));
            foreach (var reference in local)
                list.Children.Add(Wrapped(reference.SampleName is null ? reference.SampleId.ToString()
                    : $"{reference.SampleId} — {reference.SampleName}"));
        }
        if (songs.Length > 0)
        {
            list.Children.Add(Wrapped("It is also used by other songs:"));
            foreach (string song in songs) list.Children.Add(Wrapped(song));
        }
        if (list.Children.Count > 0)
            content.Children.Add(new ScrollViewer
            {
                Content = list, MaxHeight = Math.Max(56, MaxHeight - 300),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        if (result.Linked)
            content.Children.Add(Wrapped("The original is a linked file and is not owned by this song."));
        else if (result.Uncertain)
            content.Children.Add(Wrapped("Heresy could not determine that it is not in use by other songs, or could not safely retire it."));
        else if (local.Length == 0 && songs.Length == 0)
            content.Children.Add(Wrapped("The original is not an exclusively owned, eligible asset."));
        if (!string.IsNullOrWhiteSpace(result.Diagnostic) && (result.Uncertain || local.Length + songs.Length == 0))
            content.Children.Add(new ScrollViewer
            {
                Content = Wrapped(result.Diagnostic), MaxHeight = 84,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        var link = new Button
        {
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new Avalonia.Controls.Primitives.AccessText { Text = "_Reveal " + path.Replace("_", "__"), TextWrapping = TextWrapping.Wrap, TextDecorations = TextDecorations.Underline },
        };
        content.Children.Add(Wrapped("Old file:"));
        content.Children.Add(link);
        link.Click += async (_, _) =>
        {
            try { await RevealAsync(path); }
            catch (Exception ex) { await MessageBox.Show(this, ex.Message, "Cannot reveal original file"); }
        };
        var ok = new Button { Content = "O_K", IsDefault = true, IsCancel = true, MinWidth = 90 };
        Opened += (_, _) => ok.Focus();
        ok.Click += (_, _) => Close();
        Content = DialogActionLayout.Create(new ScrollViewer
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        }, ok, new Thickness(18), spacing: 12);
    }

    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static Process Start(string executable, params string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {executable}.");
    }

    private static async Task RevealAsync(string path)
    {
        string directory = Path.GetDirectoryName(path) ?? throw new IOException("Original file has no containing directory.");
        if (OperatingSystem.IsWindows())
        {
            using var process = Start("explorer.exe", "/select," + path);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            using var process = Start("open", "-R", path);
            await process.WaitForExitAsync();
            if (process.ExitCode == 0) return;
            using var fallback = Start("open", directory);
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                using var process = Start("dbus-send", "--session", "--print-reply", "--reply-timeout=3000",
                    "--dest=org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                    "org.freedesktop.FileManager1.ShowItems", "array:string:" + new Uri(path).AbsoluteUri, "string:");
                await process.WaitForExitAsync();
                if (process.ExitCode == 0) return;
            }
            catch (Win32Exception) { }
            using var fallback = Start("xdg-open", directory);
            return;
        }
        using var shell = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }
}
