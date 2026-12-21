using System;
using System.Collections.Generic;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Heresy.Core.Filters;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Views;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Nested Instrument Filter configuration transaction. All edits
/// affect an isolated copy until acceptance, including local replay. Never
/// publishes a partial draft or forwards a local shortcut to the parent.</summary>
public sealed class InstrumentFilterDialog : Window
{
    private readonly FilterInstance _original;
    private FilterInstance _working;
    private readonly Action _verify;
    private readonly Action<FilterInstance> _accept;
    internal readonly FilterInstanceEditorControl _editor;
    private readonly EditorHistorySession<Entry> _history;
    internal readonly MenuItem _undo = new() { Header = "_Undo", IsEnabled = false };
    internal readonly MenuItem _redo = new() { Header = "_Redo", IsEnabled = false };
    private bool _cancelled, _accepted, _closed;
    private int? _stage;
    private string? _field;

    private sealed record Entry(FilterInstance Configuration, int? Stage, string? Field);
    private sealed class Comparer : IEqualityComparer<Entry>
    {
        public bool Equals(Entry? a, Entry? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null
                && ReferenceEquals(a.Configuration.Definition, b.Configuration.Definition)
                && a.Configuration.HasSameHistoryOverrides(b.Configuration));
        public int GetHashCode(Entry value) => 0;
    }

    public InstrumentFilterDialog(string title, FilterInstance original,
        Action verify, Action<FilterInstance> accept)
        : this(title, original, verify, accept, DialogActionPolicy.Current)
    { }

    internal InstrumentFilterDialog(string title, FilterInstance original,
        Action verify, Action<FilterInstance> accept, DialogActionOrder policy)
    {
        ArgumentNullException.ThrowIfNull(original);
        _verify = verify ?? throw new ArgumentNullException(nameof(verify));
        _accept = accept ?? throw new ArgumentNullException(nameof(accept));
        _original = original.Clone();
        _working = original.Clone();
        Title = title;
        Width = 910;
        Height = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var session = new FilterInstanceEditSession(() => _working, PublishWorking);
        _editor = new FilterInstanceEditorControl(session, _ => UpdateActions());
        _stage = _editor.HistoryStageId;
        _history = new(Capture, Restore, DispatcherEditorHistoryScheduler.Schedule,
            _editor.ReportHistoryError, new Comparer());
        _editor.HistoryStateChanged += (_, _) => UpdateActions();

        MenuItem close = new() { Header = "_Close" };
        close.Click += (_, _) => Close();
        _undo.Click += (_, _) => ReplayHistory(false);
        _redo.Click += (_, _) => ReplayHistory(true);
        Menu menu = new()
        {
            ItemsSource = new[]
            {
                new MenuItem { Header = "_File", ItemsSource = new[] { close } },
                new MenuItem { Header = "_Edit", ItemsSource = new[] { _undo, _redo } },
            },
        };
        Button ok = new() { Content = "O_K", MinWidth = 90, IsDefault = true };
        _editor.SetFallbackDefaultButton(ok);
        ok.Click += (_, _) => Close();
        Button cancel = new() { Content = "Ca_ncel", MinWidth = 90 };
        cancel.Click += (_, _) => Cancel();
        StackPanel footer = DialogActionLayout.CreateButtons(policy, 8,
            (ok, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));
        footer.Margin = new Thickness(10);
        DockPanel root = new();
        DockPanel.SetDock(menu, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(menu);
        root.Children.Add(footer);
        root.Children.Add(_editor);
        Content = root;
        AddHandler(InputElement.KeyDownEvent, OnHistoryKeyDown, RoutingStrategies.Tunnel);
        // The stage ListBox consumes Enter during selection key handling,
        // before the Window's default button receives it. Route plain
        // Enter from that list through the same validated close as OK.
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None
                || !_editor.IsStageListFocused || !ok.IsDefault || !ok.IsEffectivelyEnabled)
                return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
        Closing += (_, e) =>
        {
            if (!_cancelled && !_accepted && !TryAccept()) e.Cancel = true;
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _history.Dispose();
            UpdateActions();
        };
        UpdateActions();
    }

    private Entry Capture() => new(_working.Clone(), _stage, _field);

    private void Restore(Entry entry)
    {
        _working = entry.Configuration.Clone();
        _stage = entry.Stage;
        _field = entry.Field;
    }

    private void PublishWorking(FilterInstance next)
    {
        _verify();
        _stage = _editor.HistoryStageId;
        _field = _editor.HistoryField;
        _history.Edit(EditorEditBoundary.Discrete, () =>
        {
            if (_working.HasSameHistoryOverrides(next)) return false;
            _working = next.Clone();
            return true;
        });
    }

    private void UpdateActions()
    {
        bool pending = !_closed && _editor.HasPendingHistoryDraft;
        _undo.IsEnabled = !_closed && (pending || _history.CanUndo);
        _redo.IsEnabled = !_closed && !pending && _history.CanRedo;
    }

    private void ReplayHistory(bool redo)
    {
        if (_closed) return;
        try
        {
            _verify();
            int? stage = _editor.HistoryStageId;
            string? field = _editor.HistoryField;
            string? previousText = (_editor.ResolveHistoryField(field) as TextBox)?.Text;
            if (_editor.HasPendingHistoryDraft)
            {
                if (redo || _editor.UndoFocusedDraft()) return;
                _editor.ProjectHistory(stage, field, stage, field, previousText,
                    "Unapplied Filter stage draft restored.");
                return;
            }
            _stage = stage;
            _field = field;
            if (!(redo ? _history.TryRedo() : _history.TryUndo())) return;
            string? target = stage == _stage && _editor.ResolveHistoryField(field) is not null
                ? field : _field;
            _editor.ProjectHistory(_stage, target, stage, field, previousText,
                redo ? "Redid Filter override edit." : "Undid Filter override edit.");
        }
        catch (Exception error) { _editor.ReportHistoryError(error); }
        finally { UpdateActions(); }
    }

    private bool TryAccept()
    {
        try
        {
            _verify();
            if (!_editor.TryCommitPendingChanges()) return false;
            if (!_original.HasSameHistoryOverrides(_working))
                _accept(_working.Clone());
            _accepted = true;
            return true;
        }
        catch (Exception error)
        {
            _editor.ReportHistoryError(error);
            return false;
        }
    }

    internal void Cancel()
    {
        _cancelled = true;
        Close();
    }

    private void OnHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        bool undo = ApplicationShortcutKeys.IsUndo(e);
        bool redo = ApplicationShortcutKeys.IsRedo(e);
        if (undo || redo)
        {
            e.Handled = true;
            ReplayHistory(redo);
        }
        else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            // An open native choice popup must consume its own Escape.
            if (_editor.ResolveHistoryField(_editor.HistoryField) is ComboBox { IsDropDownOpen: true })
                return;
            e.Handled = true;
            Cancel();
        }
    }
}
