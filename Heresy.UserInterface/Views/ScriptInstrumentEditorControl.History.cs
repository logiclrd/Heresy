using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.InstrumentEditing;
using Heresy.UserInterface.Keyboard;

using State = Heresy.UserInterface.Documents.ScriptInstrumentHistoryState;
using HistoryField = Heresy.UserInterface.Documents.ScriptInstrumentHistoryState.EditorField;

namespace Heresy.UserInterface.Views;

public sealed partial class ScriptInstrumentEditorControl
{
    private sealed record HistoryEntry(State State, State.Location Incoming, State.Location Outgoing);
    private sealed class HistoryComparer : IEqualityComparer<HistoryEntry>
    {
        public bool Equals(HistoryEntry? a, HistoryEntry? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.State.SameContent(b.State));
        public int GetHashCode(HistoryEntry state) => 0;
    }

    private SongDocument _historyDocument = null!;
    private EditorHistorySession<HistoryEntry>? _history;
    private readonly Dictionary<TextBox, State.ExpressionDraft> _expressionMirrors = [];
    private bool _historyReady, _historyEnded, _historyProjecting, _historyMutating, _historyFaulted, _historyRedo;
    private uint _historyRevision;
    private long _clipboardGeneration;
    private State.Location _historyLocation = new(HistoryField.Selector);
    private HistoryField? _typingField;
    private ToneForm? _toneBaseline;
    private sealed record ToneForm(ObjectId? Sound, string Ratio, InstrumentNnaAction Nna,
        string Fade, ObjectId? Volume, ObjectId? Pitch, ObjectId? Panning, ObjectId? FilterEnvelope,
        FilterInstance? Filter);

    public event EventHandler? HistoryStateChanged;
    public bool CanUndo => _historyReady && !_historyEnded && _activeFilterDialog is null &&
        (HasNnaFadeDraft || ChangedToneField() is not null || (!_historyFaulted && _history?.CanUndo == true));
    public bool CanRedo => _historyReady && !_historyEnded && _activeFilterDialog is null && !HasNnaFadeDraft &&
        ChangedToneField() is null && !_historyFaulted && _history?.CanRedo == true;
    private void NotifyInstrumentHistory() => HistoryStateChanged?.Invoke(this, EventArgs.Empty);

    private bool HasNnaFadeDraft => (_nnaFadeMilliseconds.Text ?? string.Empty)
        != InstrumentNnaEditorValues.FormatMilliseconds(_definition.NnaFadeDuration);
    private int? SelectedToneIndex => (_tones.SelectedItem as ToneRow)?.Index;

    private void InitializeInstrumentHistory()
    {
        _historyDocument = _workspace.Document;
        _historyRevision = _historyDocument.DocumentRevision;
        foreach (TextBox field in new[] { _expression, _pitchExpression, _nnaExpression })
        {
            _expressionMirrors.Add(field, ReadExpression(field));
            field.IsUndoEnabled = false;
            field.PropertyChanged += OnExpressionHistoryChanged;
            field.LostFocus += (_, _) => FlushInstrumentHistory();
            field.CuttingToClipboard += (_, e) => EditExpressionClipboard(field, e, cut: true);
            field.PastingFromClipboard += (_, e) => EditExpressionClipboard(field, e, cut: false);
        }
        foreach (TextBox field in new[] { _nnaFadeMilliseconds, _ratio, _toneNnaFade })
        {
            field.IsUndoEnabled = false;
            field.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty) OnOrdinaryDraftChanged();
            };
        }
        foreach (ComboBox box in new[] { _sound, _toneNna, _filter }.Concat(_envelopes))
            box.SelectionChanged += (_, _) => OnOrdinaryDraftChanged();
        _historyReady = true;
        RememberToneBaseline();
        AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!IsExpressionOrigin(e.Source as Visual)) FlushInstrumentHistory();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.KeyDownEvent, OnInstrumentHistoryKeyDown,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) => EndHistorySession();
    }

    private bool IsExpressionOrigin(Visual? origin)
        => _expressionMirrors.Keys.Any(box => ScriptSourceShortcutRouting.IsWithin(origin, box));

    private static State.ExpressionDraft ReadExpression(TextBox box)
    {
        string text = box.Text ?? string.Empty;
        return new(text, Math.Clamp(box.CaretIndex, 0, text.Length),
            Math.Clamp(box.SelectionStart, 0, text.Length), Math.Clamp(box.SelectionEnd, 0, text.Length));
    }

    private State.ExpressionDraft CaptureExpression(TextBox box)
    {
        var saved = _expressionMirrors[box];
        return saved.Text == (box.Text ?? string.Empty) ? ReadExpression(box) : saved;
    }

    private HistoryField ExpressionField(TextBox box)
        => ReferenceEquals(box, _expression) ? HistoryField.Selector
            : ReferenceEquals(box, _pitchExpression) ? HistoryField.Pitch : HistoryField.Nna;

    private HistoryField HistoryExpressionField(bool? nna = null)
    {
        if (nna != false && _nnaExpression.IsFocused) return HistoryField.Nna;
        if (_pitchExpression.IsFocused) return HistoryField.Pitch;
        if (_expression.IsFocused) return HistoryField.Selector;
        if (nna != false && NnaExpressionDirty && !ExpressionsDirty) return HistoryField.Nna;
        return _historyLocation.Field == HistoryField.Pitch ? HistoryField.Pitch : HistoryField.Selector;
    }

    private Control ControlFor(HistoryField field) => field switch
    {
        HistoryField.Selector => _expression,
        HistoryField.Pitch => _pitchExpression,
        HistoryField.Nna => _nnaExpression,
        HistoryField.NnaFade => _nnaFadeMilliseconds,
        HistoryField.ToneSource => _sound,
        HistoryField.ToneRatio => _ratio,
        HistoryField.ToneNna => _toneNna,
        HistoryField.ToneNnaFade => _toneNnaFade,
        HistoryField.ToneVolumeEnvelope => _envelopes[0],
        HistoryField.TonePitchEnvelope => _envelopes[1],
        HistoryField.TonePanningEnvelope => _envelopes[2],
        HistoryField.ToneFilterEnvelope => _envelopes[3],
        HistoryField.ToneFilter => _editFilter.IsEnabled ? _editFilter : _filter,
        _ => _tones,
    };

    private void VerifyInstrument()
    {
        if (_historyEnded || !ReferenceEquals(_workspace.Document, _historyDocument)
            || !_historyDocument.TryGet(_definition.Id, out SongObject? live)
            || !ReferenceEquals(live, _definition))
            throw new InvalidOperationException("The Script Instrument editing session is no longer current.");
        if (_definition.Source != _appliedExpression || _definition.PitchExpression != _appliedPitchExpression
            || _definition.NnaExpression != _loadedNnaExpression || _definition.NnaFadeDuration != _loadedNnaFade)
            throw new InvalidOperationException("Script Instrument expressions changed elsewhere. Reopen this editor.");
    }

    private void SyncAppliedExpressions()
    {
        _appliedExpression = _definition.Source;
        _appliedPitchExpression = _definition.PitchExpression;
        _loadedNnaExpression = _definition.NnaExpression;
        _loadedNnaFade = _definition.NnaFadeDuration;
    }

    private HistoryEntry CaptureInstrument()
    {
        VerifyInstrument();
        var state = State.Capture(_workspace, _definition, new(CaptureExpression(_expression),
            CaptureExpression(_pitchExpression), CaptureExpression(_nnaExpression)), _historyLocation);
        return new(state, _historyLocation, _historyLocation);
    }

    private EditorHistorySession<HistoryEntry> NewInstrumentHistory()
        => new(CaptureInstrument, RestoreInstrument,
            (delay, action) => DispatcherEditorHistoryScheduler.Schedule(delay, () =>
            {
                action();
                NotifyInstrumentHistory();
            }), error => _message.Text = error.Message, new HistoryComparer(),
            new EditorHistoryRevisionGuard<(SongDocument, uint)>(
                () => (_workspace.Document, _workspace.Document.DocumentRevision)),
            mergeMetadata: (old, current) => current with
            {
                Incoming = old.Incoming,
                Outgoing = _historyProjecting ? old.Outgoing : current.Outgoing,
            });

    private void OnExpressionHistoryChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_historyEnded || _historyProjecting || sender is not TextBox box) return;
        var old = _expressionMirrors[box];
        var current = ReadExpression(box);
        if (e.Property != TextBox.TextProperty)
        {
            if (old.Text == current.Text && (e.Property == TextBox.CaretIndexProperty
                || e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty))
                _expressionMirrors[box] = current;
            return;
        }
        if (old.Text == current.Text) return;
        _clipboardGeneration++;
        try
        {
            HistoryField field = ExpressionField(box);
            if (_typingField != field && !PrepareInstrumentHistoryEdit())
                throw new InvalidOperationException("Cannot finish the preceding expression history batch.");
            EditInstrument(EditorEditBoundary.Inactivity, new(field, SelectedToneIndex), () =>
            {
                _expressionMirrors[box] = current;
                return true;
            });
            _typingField = field;
        }
        catch (Exception error)
        {
            _expressionMirrors[box] = current;
            _historyFaulted = true;
            _message.Text = error.Message;
        }
        finally { NotifyInstrumentHistory(); }
    }

    private void EditInstrument(EditorEditBoundary boundary, State.Location location, Func<bool> mutation,
        Func<State.Location>? after = null)
    {
        VerifyInstrument();
        bool stale = InstrumentHistoryStale;
        _historyLocation = location;
        var previous = _history;
        var session = stale || previous is null ? NewInstrumentHistory() : previous;
        bool fresh = !ReferenceEquals(previous, session);
        _historyMutating = true;
        try
        {
            bool changed = session.Edit(boundary, () =>
            {
                bool edited = mutation();
                if (after is not null) _historyLocation = after();
                return edited;
            });
            if (changed)
            {
                if (fresh)
                {
                    previous?.Dispose();
                    _history = session;
                }
                _historyRevision = _historyDocument.DocumentRevision;
                _historyFaulted = false;
                if (stale) _message.Text = "The song changed outside this Script Instrument history; started a new local history.";
            }
            else if (fresh) session.Dispose();
        }
        catch
        {
            if (fresh) session.Dispose();
            throw;
        }
        finally
        {
            _historyMutating = false;
            NotifyInstrumentHistory();
        }
    }

    private bool InstrumentHistoryStale => _historyFaulted ||
        (_history is not null && _historyRevision != _historyDocument.DocumentRevision);

    // A new edit may establish a fresh baseline after a foreign revision.
    // Never flush or replay the stale cursor, and retain it until an actual
    // successful mutation. Normal source validation and identity still apply.
    private bool PrepareInstrumentHistoryEdit()
    {
        try
        {
            VerifyInstrument();
            return InstrumentHistoryStale || FlushInstrumentHistory();
        }
        catch (Exception error) { _message.Text = error.Message; return false; }
    }

    internal bool FlushInstrumentHistory()
    {
        if (!_historyReady || _historyEnded || _historyProjecting || _historyMutating) return true;
        try
        {
            if (InstrumentHistoryStale)
                throw new InvalidOperationException("The song changed outside this Script Instrument history. Make a new edit or reopen the editor.");
            _history?.Flush();
            _typingField = null;
            return true;
        }
        catch (Exception error) { _message.Text = error.Message; return false; }
        finally { NotifyInstrumentHistory(); }
    }

    private void EditInstrumentAuthored(HistoryField field, Action mutation)
    {
        if (!PrepareInstrumentHistoryEdit()) throw new InvalidOperationException("Cannot finish pending expression history.");
        _clipboardGeneration++;
        EditInstrument(EditorEditBoundary.Discrete, new(field, SelectedToneIndex), () =>
        {
            uint before = _historyDocument.DocumentRevision;
            mutation();
            return before != _historyDocument.DocumentRevision;
        });
    }

    private void DiscardExpressionDrafts()
    {
        if (!HasUnsavedScriptSource || !PrepareInstrumentHistoryEdit()) return;
        try
        {
            _clipboardGeneration++;
            EditInstrument(EditorEditBoundary.Discrete, new(HistoryExpressionField(), SelectedToneIndex), () =>
            {
                _historyProjecting = true;
                try
                {
                    _expression.Text = _appliedExpression;
                    _pitchExpression.Text = _appliedPitchExpression;
                    _nnaExpression.Text = _loadedNnaExpression;
                    foreach (var box in _expressionMirrors.Keys.ToArray())
                        _expressionMirrors[box] = ReadExpression(box);
                    UpdateSaveButtons();
                }
                finally { _historyProjecting = false; }
                return true;
            });
        }
        catch (Exception error) { _message.Text = error.Message; }
    }

    private async void EditExpressionClipboard(TextBox box, RoutedEventArgs e, bool cut)
    {
        if (e.Handled) return;
        e.Handled = true;
        if (_historyEnded || box.IsReadOnly) return;
        var clipboard = TopLevel.GetTopLevel(box)?.Clipboard;
        if (clipboard is null) return;
        var before = ReadExpression(box);
        string selection = box.SelectedText;
        if (cut && selection.Length == 0) return;
        long generation = ++_clipboardGeneration;
        try
        {
            string? replacement;
            if (cut)
            {
                await clipboard.SetTextAsync(selection);
                replacement = string.Empty;
            }
            else
            {
                replacement = await clipboard.TryGetTextAsync();
                if (string.IsNullOrEmpty(replacement)) return;
            }
            if (_historyEnded || generation != _clipboardGeneration || before != ReadExpression(box)) return;
            VerifyInstrument();
            if (!PrepareInstrumentHistoryEdit()) return;
            box.SelectedText = replacement;
            FlushInstrumentHistory();
        }
        catch (Exception error) { _message.Text = "Clipboard operation failed: " + error.Message; }
    }

    private ToneForm CaptureToneForm(bool clone = false)
        => new((_sound.SelectedItem as Choice)?.Id, _ratio.Text ?? string.Empty,
            _toneNna.SelectedItem is InstrumentNnaAction action ? action : InstrumentNnaAction.Inherit,
            _toneNnaFade.Text ?? string.Empty, Envelope(0), Envelope(1), Envelope(2), Envelope(3),
            clone ? _toneFilter?.Clone() : _toneFilter);

    private static bool SameToneForm(ToneForm a, ToneForm b)
        => (a with { Filter = null }) == (b with { Filter = null })
            && (a.Filter is null ? b.Filter is null : b.Filter is not null
                && ReferenceEquals(a.Filter.Definition, b.Filter.Definition)
                && a.Filter.HasSameHistoryOverrides(b.Filter));

    private void RememberToneBaseline()
        => _toneBaseline = SelectedToneIndex.HasValue ? CaptureToneForm(clone: true) : null;

    private HistoryField? ChangedToneField()
    {
        if (_toneBaseline is not { } old || !SelectedToneIndex.HasValue) return null;
        var current = CaptureToneForm();
        if (old.Sound != current.Sound) return HistoryField.ToneSource;
        if (old.Ratio != current.Ratio) return HistoryField.ToneRatio;
        if (old.Nna != current.Nna) return HistoryField.ToneNna;
        if (old.Fade != current.Fade) return HistoryField.ToneNnaFade;
        if (old.Volume != current.Volume) return HistoryField.ToneVolumeEnvelope;
        if (old.Pitch != current.Pitch) return HistoryField.TonePitchEnvelope;
        if (old.Panning != current.Panning) return HistoryField.TonePanningEnvelope;
        if (old.FilterEnvelope != current.FilterEnvelope) return HistoryField.ToneFilterEnvelope;
        if (old.Filter is null ? current.Filter is not null : current.Filter is null
            || !ReferenceEquals(old.Filter.Definition, current.Filter.Definition)
            || !old.Filter.HasSameHistoryOverrides(current.Filter)) return HistoryField.ToneFilter;
        return null;
    }

    private void OnOrdinaryDraftChanged()
    {
        if (!_historyReady || _historyEnded || _historyProjecting || _historyMutating) return;
        FlushInstrumentHistory();
        NotifyInstrumentHistory();
    }

    private void SelectHistoryTone(int? index, bool refreshRows, bool resetEmpty)
    {
        if (refreshRows) RefreshRows();
        _tones.SelectedIndex = index is int row && row >= 0 && row < _definition.ToneSpecifications.Count ? row : -1;
        if (_tones.SelectedIndex >= 0) PopulateSelection();
        else if (resetEmpty)
        {
            RefreshChoices();
            _ratio.Text = "1";
            _toneNna.SelectedItem = InstrumentNnaAction.Inherit;
            _toneNnaFade.Text = "100";
            _loadedToneNna = default;
        }
        RememberToneBaseline();
    }

    private void EditToneHistory(Func<int?> mutation, bool update = false)
    {
        if (!PrepareInstrumentHistoryEdit()) throw new InvalidOperationException("Cannot finish pending expression history.");
        _clipboardGeneration++;
        HistoryField field = update ? ChangedToneField() ?? HistoryField.ToneList : HistoryField.ToneList;
        var before = new State.Location(field, SelectedToneIndex);
        EditInstrument(EditorEditBoundary.Discrete, before, () =>
        {
            uint revision = _historyDocument.DocumentRevision;
            int? row = mutation();
            SelectHistoryTone(row, refreshRows: revision != _historyDocument.DocumentRevision, resetEmpty: true);
            return revision != _historyDocument.DocumentRevision;
        }, () => new(field, SelectedToneIndex));
    }

    private void RollBackOrdinaryDraft(HistoryField field)
    {
        Control control = ControlFor(field);
        if (field != HistoryField.NnaFade)
        {
            // Prefer the focused ordinary tone field if it survives the rollback.
            var focused = Enum.GetValues<HistoryField>().Where(f => (int)f >= (int)HistoryField.ToneSource)
                .Select(ControlFor).FirstOrDefault(c => c.IsFocused);
            control = focused ?? control;
        }
        string? old = (control as TextBox)?.Text;
        _historyProjecting = true;
        try
        {
            if (field == HistoryField.NnaFade)
                _nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(_definition.NnaFadeDuration);
            else
            {
                PopulateSelection();
                RememberToneBaseline();
            }
            if (ReferenceEquals(control, _editFilter) && !_editFilter.IsEnabled) control = _filter;
            if (!control.IsVisible) control = _toneNna;
            control.Focus();
            if (control is TextBox text) HistoryTextBoxCaret.MoveToEndIfChanged(text, old);
            _message.Text = "Unapplied Script Instrument input restored.";
        }
        finally { _historyProjecting = false; }
    }

    public void ReplayHistory(bool redo)
    {
        if (_historyEnded || _historyProjecting || _activeFilterDialog is not null) return;
        try
        {
            _clipboardGeneration++;
            if (!FlushInstrumentHistory()) return;
            VerifyInstrument();
            var toneDraft = ChangedToneField();
            HistoryField? draft = HasNnaFadeDraft && (_nnaFadeMilliseconds.IsFocused || toneDraft is null)
                ? HistoryField.NnaFade : toneDraft;
            if (draft.HasValue)
            {
                if (!redo) RollBackOrdinaryDraft(draft.Value);
                return;
            }
            if (_history is null) return;
            _historyRedo = redo;
            _historyProjecting = true;
            bool replayed = redo ? _history.TryRedo() : _history.TryUndo();
            if (replayed)
            {
                _historyRevision = _historyDocument.DocumentRevision;
                _message.Text = redo ? "Script Instrument edit redone." : "Script Instrument edit undone.";
            }
        }
        catch (Exception error) { _message.Text = error.Message; }
        finally
        {
            _historyProjecting = false;
            NotifyInstrumentHistory();
        }
    }

    private void ProjectExpression(TextBox box, State.ExpressionDraft draft)
    {
        if ((box.Text ?? string.Empty) != draft.Text) box.Text = draft.Text;
        box.CaretIndex = draft.Caret;
        box.SelectionStart = draft.Start;
        box.SelectionEnd = draft.End;
        _expressionMirrors[box] = ReadExpression(box);
    }

    private void RestoreInstrument(HistoryEntry entry)
    {
        VerifyInstrument();
        State state = entry.State;
        var focus = _historyRedo ? entry.Incoming : entry.Outgoing;
        Control control = ControlFor(focus.Field);
        string? oldText = (control as TextBox)?.Text;
        int? oldRow = SelectedToneIndex;
        var oldTones = _definition.ToneSpecifications.ToArray();
        TimeSpan oldFade = _definition.NnaFadeDuration;
        bool authored = state.RestoreAuthored(_workspace, _definition);
        SyncAppliedExpressions();
        ProjectExpression(_expression, state.Buffers.Selector);
        ProjectExpression(_pitchExpression, state.Buffers.Pitch);
        ProjectExpression(_nnaExpression, state.Buffers.Nna);
        if (oldFade != _definition.NnaFadeDuration)
            _nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(_definition.NnaFadeDuration);
        bool tonesChanged = !oldTones.SequenceEqual(_definition.ToneSpecifications);
        if (tonesChanged || oldRow != focus.SelectedTone)
            SelectHistoryTone(focus.SelectedTone, refreshRows: tonesChanged, resetEmpty: tonesChanged);
        _historyLocation = focus;
        if (focus.Field == HistoryField.ToneFilter) control = ControlFor(focus.Field);
        UpdateSaveButtons();
        TopLevel.GetTopLevel(this)?.UpdateLayout();
        if (!control.IsVisible) control = _toneNna;
        control.Focus();
        if (control is TextBox text && !_expressionMirrors.ContainsKey(text))
            HistoryTextBoxCaret.MoveToEndIfChanged(text, oldText);
        if (authored) _changed("Restored script Instrument " + _definition.Name);
    }

    private void OnInstrumentHistoryKeyDown(object? sender, KeyEventArgs e)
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
        else if (!IsExpressionOrigin(e.Source as Visual)) FlushInstrumentHistory();
    }

    internal void EndHistorySession()
    {
        if (_historyEnded) return;
        _historyEnded = true;
        _clipboardGeneration++;
        if (_activeFilterDialog is { IsVisible: true } dialog) dialog.Cancel();
        _history?.Dispose();
        _history = null;
    }
}
