using System;
using System.Collections.Generic;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

public sealed partial class ScriptEnvelopeEditorControl
{
    private readonly record struct SourceSelection(int Caret, int Start, int End);
    private sealed record EnvelopeCheckpoint(string Buffer, string Applied, TimeSpan? Release,
        SourceSelection Selection);
    private sealed class ContentComparer : IEqualityComparer<EnvelopeCheckpoint>
    {
        public bool Equals(EnvelopeCheckpoint? a, EnvelopeCheckpoint? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null
                && a.Buffer == b.Buffer && a.Applied == b.Applied && a.Release == b.Release);
        public int GetHashCode(EnvelopeCheckpoint state)
            => HashCode.Combine(state.Buffer, state.Applied, state.Release);
    }

    private SongDocument _historyDocument = null!;
    private EditorHistorySession<EnvelopeCheckpoint>? _history;
    private bool _localHistoryEnabled, _historyEnded, _projectingHistory, _historyFaulted;
    private string _buffer = string.Empty;
    private SourceSelection _lastSelection;
    private long _clipboardGeneration;
    private uint _historyRevision;

    public bool CanUndo => _localHistoryEnabled && !_historyEnded &&
        (HasReleaseDraft || (!_historyFaulted && _history?.CanUndo == true));
    public bool CanRedo => _localHistoryEnabled && !_historyEnded &&
        !HasReleaseDraft && !_historyFaulted && _history?.CanRedo == true;
    public event EventHandler? HistoryStateChanged;
    private void NotifyEnvelopeHistory() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

    private static string FormatRelease(TimeSpan? release)
        => release?.TotalSeconds.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;
    private bool HasReleaseDraft => _release.Text != FormatRelease(_envelope.ReleaseDuration);
    private SourceSelection ReadSelection() => new(_source.CaretIndex, _source.SelectionStart, _source.SelectionEnd);

    private void InitializeEnvelopeHistory()
    {
        _localHistoryEnabled = true;
        _historyDocument = _workspace.Document;
        _historyRevision = _historyDocument.DocumentRevision;
        _buffer = _source.Text ?? string.Empty;
        _lastSelection = ReadSelection();
        _source.IsUndoEnabled = false;
        _release.IsUndoEnabled = false;
        _source.PropertyChanged += OnSourceHistoryPropertyChanged;
        _source.LostFocus += (_, _) => FlushEnvelopeHistory();
        _release.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_projectingHistory)
            {
                FlushEnvelopeHistory();
                NotifyEnvelopeHistory();
            }
        };
        _source.CuttingToClipboard += (_, e) => HandleClipboard(e, cut: true);
        _source.PastingFromClipboard += (_, e) => HandleClipboard(e, cut: false);
        AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!ScriptSourceShortcutRouting.IsWithin(e.Source as Visual, _source))
                FlushEnvelopeHistory();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.KeyDownEvent, OnEnvelopeHistoryKeyDown,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) => EndHistorySession();
    }

    private void VerifyEnvelope()
    {
        if (_historyEnded || !ReferenceEquals(_historyDocument, _workspace.Document)
            || !_historyDocument.TryGet(_envelope.Id, out SongObject? live)
            || !ReferenceEquals(live, _envelope))
            throw new InvalidOperationException("The Script Envelope editing session is no longer current.");
        if (_envelope.Source != _appliedSource)
            throw new InvalidOperationException("Envelope source changed elsewhere. Reopen this editor to reload.");
    }

    private EnvelopeCheckpoint CaptureEnvelope()
    {
        VerifyEnvelope();
        // The TextBox coerces selection on Text changes before sending
        // its property notification. Keep metadata for the previous buffer.
        var selection = (_source.Text ?? string.Empty) == _buffer ? ReadSelection() : _lastSelection;
        return new(_buffer, _envelope.Source, _envelope.ReleaseDuration, selection);
    }

    private EditorHistorySession<EnvelopeCheckpoint> NewEnvelopeHistory()
        => new(CaptureEnvelope, RestoreEnvelope,
            (delay, callback) => DispatcherEditorHistoryScheduler.Schedule(delay, () =>
            {
                callback();
                NotifyEnvelopeHistory();
            }), error => _message.Text = error.Message, new ContentComparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (_workspace.Document, _workspace.Document.DocumentRevision)));

    private void OnSourceHistoryPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_historyEnded || _projectingHistory) return;
        string next = _source.Text ?? string.Empty;
        if (e.Property != TextBox.TextProperty)
        {
            if (next == _buffer && (e.Property == TextBox.CaretIndexProperty ||
                e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty))
                _lastSelection = ReadSelection();
            return;
        }
        if (next == _buffer) return;
        _clipboardGeneration++;
        EditorHistorySession<EnvelopeCheckpoint>? replacement = null;
        try
        {
            VerifyEnvelope();
            bool stale = _historyFaulted || (_history is not null &&
                _historyRevision != _historyDocument.DocumentRevision);
            var session = _history;
            if (session is null || stale)
                replacement = session = NewEnvelopeHistory();
            // Clipboard changes are flushed AFTER the native selection
            // replacement has completed, so post-edit caret is accurate.
            session.Edit(EditorEditBoundary.Inactivity, () =>
            {
                _buffer = next;
                return true;
            });
            if (replacement is not null)
            {
                _history?.Dispose();
                _history = replacement;
                replacement = null;
            }
            _historyRevision = _historyDocument.DocumentRevision;
            _historyFaulted = false;
            if (stale)
                _message.Text = "The song changed outside this Envelope history; started a new local history.";
        }
        catch (Exception error)
        {
            replacement?.Dispose();
            _buffer = next;
            _historyFaulted = true;
            _message.Text = error.Message;
        }
        _lastSelection = ReadSelection();
        NotifyEnvelopeHistory();
    }

    // TextBox exposes pre-clipboard routed events but its native Cut/Paste
    // awaits the OS clipboard with no completion/failure event. Take
    // ownership of just that round-trip, then let SelectedText perform
    // the native, sanitized selection replacement synchronously.
    private async void HandleClipboard(RoutedEventArgs e, bool cut)
    {
        if (e.Handled) return;
        e.Handled = true;
        if (_historyEnded || _source.IsReadOnly) return;
        var clipboard = TopLevel.GetTopLevel(_source)?.Clipboard;
        if (clipboard is null) return;
        string before = _source.Text ?? string.Empty;
        var selection = ReadSelection();
        string selected = _source.SelectedText;
        if (cut && selected.Length == 0) return;
        long generation = ++_clipboardGeneration;
        try
        {
            string? replacement;
            if (cut)
            {
                await clipboard.SetTextAsync(selected);
                replacement = string.Empty;
            }
            else
            {
                replacement = await clipboard.TryGetTextAsync();
                if (string.IsNullOrEmpty(replacement)) return;
            }
            if (_historyEnded || generation != _clipboardGeneration ||
                before != (_source.Text ?? string.Empty) || selection != ReadSelection())
                return;
            VerifyEnvelope();
            if (!FlushEnvelopeHistory()) return;
            _source.SelectedText = replacement;
            FlushEnvelopeHistory();
        }
        catch (Exception error) { _message.Text = "Clipboard operation failed: " + error.Message; }
    }

    internal bool FlushEnvelopeHistory()
    {
        if (!_localHistoryEnabled || _historyEnded || _projectingHistory) return true;
        try
        {
            if (_historyFaulted) return false;
            _history?.Flush();
            return true;
        }
        catch (Exception error) { _message.Text = error.Message; return false; }
        finally { NotifyEnvelopeHistory(); }
    }

    private void EditEnvelopeAuthored(string source, TimeSpan? release)
    {
        if (!_localHistoryEnabled)
        {
            EnvelopeDocumentEditor.UpdateScriptEnvelope(_workspace, _envelope, source, release);
            _appliedSource = source;
            return;
        }
        if (!FlushEnvelopeHistory()) throw new InvalidOperationException("Cannot complete pending history.");
        VerifyEnvelope();
        _clipboardGeneration++;
        _history ??= NewEnvelopeHistory();
        _history.Edit(EditorEditBoundary.Discrete, () =>
        {
            uint before = _historyDocument.DocumentRevision;
            EnvelopeDocumentEditor.UpdateScriptEnvelope(_workspace, _envelope, source, release);
            _appliedSource = source;
            return before != _historyDocument.DocumentRevision;
        });
        _historyRevision = _historyDocument.DocumentRevision;
        NotifyEnvelopeHistory();
    }

    private void OnEnvelopeHistoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        bool undo = e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control;
        bool redo = (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control)
            || (e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift));
        if (undo || redo)
        {
            e.Handled = true;
            ReplayHistory(redo);
        }
        else if (!ScriptSourceShortcutRouting.IsWithin(e.Source as Visual, _source))
            FlushEnvelopeHistory();
    }

    public void ReplayHistory(bool redo)
    {
        if (!_localHistoryEnabled || _historyEnded) return;
        try
        {
            _clipboardGeneration++;
            if (!FlushEnvelopeHistory()) return;
            if (HasReleaseDraft)
            {
                if (!redo)
                {
                    string? before = _release.Text;
                    _release.Text = FormatRelease(_envelope.ReleaseDuration);
                    _release.Focus();
                    HistoryTextBoxCaret.MoveToEndIfChanged(_release, before);
                    _message.Text = "Unapplied release input restored.";
                }
                return;
            }
            if (_history is null) return;
            VerifyEnvelope();
            _projectingHistory = true;
            bool changed = redo ? _history.TryRedo() : _history.TryUndo();
            if (changed)
            {
                _historyRevision = _historyDocument.DocumentRevision;
                _message.Text = redo ? "Script Envelope edit redone." : "Script Envelope edit undone.";
            }
        }
        catch (Exception error) { _message.Text = error.Message; }
        finally
        {
            _projectingHistory = false;
            NotifyEnvelopeHistory();
        }
    }

    private void RestoreEnvelope(EnvelopeCheckpoint state)
    {
        VerifyEnvelope();
        bool releaseChanged = _envelope.ReleaseDuration != state.Release;
        bool authored = _envelope.Source != state.Applied || releaseChanged;
        if (authored)
            EnvelopeDocumentEditor.UpdateScriptEnvelope(_workspace, _envelope, state.Applied, state.Release);
        _appliedSource = state.Applied;
        _buffer = state.Buffer;
        if ((_source.Text ?? string.Empty) != state.Buffer)
            _source.Text = state.Buffer;
        _source.CaretIndex = Math.Clamp(state.Selection.Caret, 0, state.Buffer.Length);
        _source.SelectionStart = Math.Clamp(state.Selection.Start, 0, state.Buffer.Length);
        _source.SelectionEnd = Math.Clamp(state.Selection.End, 0, state.Buffer.Length);
        _lastSelection = ReadSelection();
        _saveSource.IsEnabled = HasUnsavedScriptSource;
        if (releaseChanged)
        {
            string? before = _release.Text;
            _release.Text = FormatRelease(state.Release);
            _release.Focus();
            HistoryTextBoxCaret.MoveToEndIfChanged(_release, before);
        }
        else
            _source.Focus();
        if (authored) _changed("Restored script Envelope " + _envelope.Name);
    }

    internal void EndHistorySession()
    {
        if (!_localHistoryEnabled || _historyEnded) return;
        _historyEnded = true;
        _clipboardGeneration++;
        _history?.Dispose();
        _history = null;
    }
}
