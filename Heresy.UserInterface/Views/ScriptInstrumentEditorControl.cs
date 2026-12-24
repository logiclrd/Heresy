using System;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.InstrumentEditing;
using Heresy.UserInterface.PatternEditing;

using HistoryField = Heresy.UserInterface.Documents.ScriptInstrumentHistoryState.EditorField;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Views;

/// <summary>
/// One deterministic expression chooses from an explicit, ordered list
/// of source/pitch/Envelope tone definitions. Referenced song objects remain
/// discoverable even when the expression does not select them.
/// </summary>
public sealed partial class ScriptInstrumentEditorControl : UserControl, IScriptSourceEditor, IScriptSourceShortcutTarget, IEditorHistoryCommands
{
    internal sealed record Choice(ObjectId? Id, string Text)
    {
        public override string ToString() => Text;
    }
    private sealed record ToneRow(int Index, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly DocumentWorkspace _workspace;
    private readonly ScriptInstrumentDefinition _definition;
    private readonly Action _close;
    private readonly Action<string> _changed;
    internal readonly TextBox _expression;
    internal readonly TextBox _pitchExpression;
    internal readonly TextBox _nnaExpression;
    internal readonly TextBox _nnaFadeMilliseconds;
    private string _appliedExpression = string.Empty;
    private string _appliedPitchExpression = string.Empty;
    internal readonly Button _saveExpressions = new() { Content = "Save", IsEnabled = false };
    internal readonly Button _saveNnaExpression = new() { Content = "Save NNA expression", IsEnabled = false };
    private string _loadedNnaExpression;
    private TimeSpan _loadedNnaFade;
    internal readonly ComboBox _toneNna;
    internal readonly TextBox _toneNnaFade;
    private InstrumentNnaSetting _loadedToneNna;
    internal readonly TextBox _ratio;
    internal readonly ComboBox _sound;
    private readonly ComboBox[] _envelopes;
    internal readonly ComboBox _filter;
    internal readonly Button _editFilter;
    private FilterInstance? _toneFilter;
    internal double GetToneFilterNumericParameterForTesting(int stageId, string parameter)
        => _toneFilter!.GetStageParameters(stageId).GetParameter(parameter).NumericValue;
    private bool _loadingFilter;
    private bool _refreshingFilterRows;
    private bool _closingEditor;
    private UnsavedToneChangesDialog? _toneCloseDialog;
    internal UnsavedToneChangesDialog? ToneCloseDialogForTesting => _toneCloseDialog;
    internal readonly ListBox _tones;
    internal readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };

    public ScriptInstrumentEditorControl(
        DocumentWorkspace workspace, ScriptInstrumentDefinition definition,
        Action close, Action<string> changed)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _close = close ?? throw new ArgumentNullException(nameof(close));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _appliedExpression = definition.Source;
        _appliedPitchExpression = definition.PitchExpression;
        _expression = new TextBox
        {
            Text = definition.Source, MinWidth = 420, MinHeight = 75,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        };
        _pitchExpression = new TextBox
        {
            Text = definition.PitchExpression,
            MinWidth = 420,
        };
        _nnaExpression = new TextBox
        {
            Text = definition.NnaExpression, MinWidth = 420,
        };
        ScriptEditorFonts.ApplyTo(_expression);
        ScriptEditorFonts.ApplyTo(_pitchExpression);
        ScriptEditorFonts.ApplyTo(_nnaExpression);
        ScriptCuaClipboardShortcuts.Attach(_expression);
        ScriptCuaClipboardShortcuts.Attach(_pitchExpression);
        ScriptCuaClipboardShortcuts.Attach(_nnaExpression);
        _nnaFadeMilliseconds = new TextBox
        {
            Text = InstrumentNnaEditorValues.FormatMilliseconds(definition.NnaFadeDuration),
            Width = 115,
        };
        ScriptCuaClipboardShortcuts.Attach(_nnaFadeMilliseconds);
        _loadedNnaExpression = definition.NnaExpression;
        _loadedNnaFade = definition.NnaFadeDuration;
        _expression.PropertyChanged += OnSourceTextPropertyChanged;
        _pitchExpression.PropertyChanged += OnSourceTextPropertyChanged;
        _nnaExpression.PropertyChanged += OnSourceTextPropertyChanged;
        _saveExpressions.Click += (_, _) => TrySaveExpressions();
        _saveNnaExpression.Click += (_, _) => TrySaveNnaExpression();
        _toneNna = new ComboBox
        {
            MinWidth = 175,
            ItemsSource = Enum.GetValues<InstrumentNnaAction>(),
            SelectedItem = InstrumentNnaAction.Inherit,
        };
        _toneNnaFade = new TextBox { Width = 115, Text = "", PlaceholderText = "Default" };
        _ratio = new TextBox { Text = "1", MinWidth = 115 };
        ScriptCuaClipboardShortcuts.Attach(_toneNnaFade);
        ScriptCuaClipboardShortcuts.Attach(_ratio);
        _sound = new ComboBox { MinWidth = 260 };
        _envelopes = Enumerable.Range(0, 4)
            .Select(_ => new ComboBox { MinWidth = 260 })
            .ToArray();
        _filter = new ComboBox { MinWidth = 260 };
        _editFilter = new Button { Content = "Edit Filter...", IsEnabled = false };
        _filter.SelectionChanged += (_, _) =>
        {
            if (_loadingFilter)
                return;
            ObjectId? id = (_filter.SelectedItem as Choice)?.Id;
            if (id == _toneFilter?.DefinitionId)
                return;
            _toneFilter = id.HasValue
                ? new FilterInstance((FilterDefinition)_workspace.Document.Objects[id.Value])
                : null;
            _editFilter.IsEnabled = _toneFilter is not null;
        };
        _editFilter.Click += (_, _) => EditToneFilter();
        _tones = new ListBox { MinWidth = 420, MinHeight = 145 };
        _tones.SelectionChanged += (_, _) =>
        {
            if (_refreshingFilterRows) return;
            if (_historyReady && !_historyProjecting && !_historyMutating)
                FlushInstrumentHistory();
            PopulateSelection();
            if (_historyReady)
            {
                RememberToneBaseline();
                NotifyInstrumentHistory();
            }
        };
        Content = BuildContent();
        RefreshChoices();
        RefreshRows();
        InitializeInstrumentHistory();
    }

    public string ScriptSourceDisplayName => _definition.Name;

    public ScriptSourceSaveShortcutRoute TryHandleSourceSaveShortcut(Visual? keySource)
    {
        if (ScriptSourceShortcutRouting.IsWithin(keySource, _expression)
            || ScriptSourceShortcutRouting.IsWithin(keySource, _pitchExpression)
            || ScriptSourceShortcutRouting.IsWithin(keySource, _saveExpressions))
        {
            if (ExpressionsDirty)
            {
                TrySaveExpressions();
                return ScriptSourceSaveShortcutRoute.SaveLocally;
            }
            // Another source group may still have unsaved content. Never
            // send that incomplete instrument to disk from a clean group.
            return HasUnsavedScriptSource
                ? ScriptSourceSaveShortcutRoute.SaveLocally
                : ScriptSourceSaveShortcutRoute.SaveDocument;
        }

        if (ScriptSourceShortcutRouting.IsWithin(keySource, _nnaExpression)
            || ScriptSourceShortcutRouting.IsWithin(keySource, _saveNnaExpression))
        {
            if (NnaExpressionDirty)
            {
                TrySaveNnaExpression();
                return ScriptSourceSaveShortcutRoute.SaveLocally;
            }
            return HasUnsavedScriptSource
                ? ScriptSourceSaveShortcutRoute.SaveLocally
                : ScriptSourceSaveShortcutRoute.SaveDocument;
        }

        return ScriptSourceSaveShortcutRoute.NotApplicable;
    }

    private bool ExpressionsDirty =>
        !string.Equals(_expression.Text ?? string.Empty, _appliedExpression,
            StringComparison.Ordinal)
        || !string.Equals(_pitchExpression.Text ?? string.Empty,
            _appliedPitchExpression, StringComparison.Ordinal);

    private bool NnaExpressionDirty =>
        !string.Equals(_nnaExpression.Text ?? string.Empty,
            _loadedNnaExpression, StringComparison.Ordinal);

    public bool HasUnsavedScriptSource => ExpressionsDirty || NnaExpressionDirty;

    private void OnSourceTextPropertyChanged(
        object? sender, Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == TextBox.TextProperty)
            UpdateSaveButtons();
    }

    private void UpdateSaveButtons()
    {
        _saveExpressions.IsEnabled = ExpressionsDirty;
        _saveNnaExpression.IsEnabled = NnaExpressionDirty;
    }

    public void DiscardUnsavedScriptSource()
    {
        DiscardExpressionDrafts();
    }

    public bool TrySaveScriptSource()
    {
        if (!PrepareInstrumentHistoryEdit()) return false;
        if (!HasUnsavedScriptSource)
            return true;
        try
        {
            if (_definition.NnaExpression != _loadedNnaExpression
                || _definition.NnaFadeDuration != _loadedNnaFade)
                throw new InvalidOperationException(
                    "Script Instrument NNA changed elsewhere. Reopen this editor to reload.");

            string expression = _expression.Text ?? string.Empty;
            string pitch = _pitchExpression.Text ?? string.Empty;
            string nna = _nnaExpression.Text ?? string.Empty;
            bool applyFade = NnaExpressionDirty;
            TimeSpan fade = applyFade
                ? InstrumentNnaEditorValues.ParseFadeMilliseconds(
                    _nnaFadeMilliseconds.Text)
                : _definition.NnaFadeDuration;
            EditInstrumentAuthored(HistoryExpressionField(), () =>
            {
                ScriptInstrumentDocumentEditor.SetAllExpressions(
                    _workspace, _definition, expression, pitch, nna, fade);
                SyncAppliedExpressions();
                if (applyFade)
                    _nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(fade);
            });
            UpdateSaveButtons();
            _message.Text = "Script Instrument expressions saved to the song.";
            _changed("Updated script Instrument " + _definition.Name);
            return true;
        }
        catch (Exception error)
        {
            _message.Text = error.Message;
            return false;
        }
    }

    private bool TrySaveExpressions()
    {
        if (!PrepareInstrumentHistoryEdit()) return false;
        if (!ExpressionsDirty)
            return true;
        try
        {
            string expression = _expression.Text ?? string.Empty;
            string pitch = _pitchExpression.Text ?? string.Empty;
            EditInstrumentAuthored(HistoryExpressionField(nna: false), () =>
            {
                ScriptInstrumentDocumentEditor.SetExpressions(
                    _workspace, _definition, expression, pitch);
                SyncAppliedExpressions();
            });
            UpdateSaveButtons();
            _message.Text = "Script Instrument expressions saved to the song.";
            _changed("Updated script Instrument " + _definition.Name);
            return true;
        }
        catch (Exception error)
        {
            _message.Text = error.Message;
            return false;
        }
    }

    private Control BuildContent()
    {
        StackPanel panel = new()
        {
            Margin = new Thickness(18, 14),
            Spacing = 8,
            MaxWidth = 800,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Button back = new() { Content = "← Document" };
        EditorBackNavigation.Bind(this, back, RequestClose);
        panel.Children.Add(back);
        panel.Children.Add(new TextBlock
        {
            Text = _definition.Name + " — Script Instrument",
            FontSize = 20, FontWeight = FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = ScriptEditorHelp.InstrumentIntroduction,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(_expression);
        panel.Children.Add(new TextBlock
        {
            Text = "Optional pitch scaling expression of pitchMultiplier; " +
                "multiplied by the selected tone's fixed ratio.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(_pitchExpression);
        panel.Children.Add(_saveExpressions);
        StackPanel nnaDuration = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        nnaDuration.Children.Add(new TextBlock { Text = "Fade (ms)", VerticalAlignment = VerticalAlignment.Center });
        nnaDuration.Children.Add(_nnaFadeMilliseconds);
        _nnaFadeMilliseconds.LostFocus += (_, _) => CommitNnaFade();
        _nnaFadeMilliseconds.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitNnaFade();
            e.Handled = true;
        };
        panel.Children.Add(nnaDuration);
        panel.Children.Add(new TextBlock
        {
            Text = "Note-start NNA expression of the original incoming pitchMultiplier. Return InstrumentNnaAction.Inherit, Cut, Continue, Off or Fade. Example: pitchMultiplier < 1.5 ? InstrumentNnaAction.Continue : InstrumentNnaAction.Inherit",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(_nnaExpression);
        panel.Children.Add(_saveNnaExpression);
        panel.Children.Add(new TextBlock
        {
            Text = "Script Instrument reference",
            FontWeight = FontWeight.SemiBold,
        });
        panel.Children.Add(ScriptEditorHelp.CreateReferenceViewer(
            ScriptEditorHelp.InstrumentReference));
        panel.Children.Add(new TextBlock
        {
            Text = "Declared tones (the index is returned by the selector)",
            FontWeight = FontWeight.SemiBold,
        });
        panel.Children.Add(_tones);
        panel.Children.Add(new TextBlock { Text = "Sound source" });
        panel.Children.Add(_sound);
        panel.Children.Add(new TextBlock { Text = "Pitch multiplier" });
        panel.Children.Add(_ratio);
        StackPanel toneNnaRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        toneNnaRow.Children.Add(new TextBlock { Text = "Fade (ms; blank = Instrument default)", VerticalAlignment = VerticalAlignment.Center });
        toneNnaRow.Children.Add(_toneNnaFade);
        panel.Children.Add(toneNnaRow);
        panel.Children.Add(new TextBlock { Text = "Selected tone NNA (Inherit delegates to child)" });
        panel.Children.Add(_toneNna);
        string[] names = ["Volume Envelope", "Pitch Envelope",
            "Panning Envelope", "Filter Envelope"];
        for (int i = 0; i < _envelopes.Length; i++)
        {
            panel.Children.Add(new TextBlock { Text = names[i] });
            panel.Children.Add(_envelopes[i]);
        }
        panel.Children.Add(new TextBlock
        {
            Text = "Tone Filter (distinct from Filter Envelope)",
        });
        panel.Children.Add(_filter);
        panel.Children.Add(_editFilter);
        StackPanel actions = new()
        { Orientation = Orientation.Horizontal, Spacing = 10 };
        Button add = new() { Content = "Add tone" };
        add.Click += (_, _) => Execute(() => EditToneHistory(() =>
        {
            AddTone();
            return _definition.ToneSpecifications.Count - 1;
        }));
        Button update = new() { Content = "Update selected" };
        update.Click += (_, _) => TryUpdateSelectedTone();
        Button remove = new() { Content = "Remove selected" };
        remove.Click += (_, _) => Execute(() => EditToneHistory(() =>
        {
            int index = SelectedIndex();
            ScriptInstrumentDocumentEditor.RemoveTone(
                _workspace, _definition, index);
            return _definition.ToneSpecifications.Count == 0 ? null
                : Math.Min(index, _definition.ToneSpecifications.Count - 1);
        }));
        actions.Children.Add(add);
        actions.Children.Add(update);
        actions.Children.Add(remove);
        panel.Children.Add(actions);
        // Validation messages remain visible when the offending field is
        // above the scroll viewport's previous position.
        var status = new Border { Child = _message, Padding = new Thickness(18, 6) };
        DockPanel.SetDock(status, Dock.Bottom);
        return new DockPanel
        {
            Children = { status, new ScrollViewer { Content = panel } },
        };
    }

    private void RefreshChoices()
    {
        Choice[] sources = _workspace.Document.Objects.Values
            .Where(o => PatternSourceCatalog.IsSoundSource(o.Kind))
            .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Id.Value)
            .Select(o => new Choice(o.Id, $"{o.Name} [{o.Id.Value}]"))
            .ToArray();
        _sound.ItemsSource = sources;
        _sound.SelectedItem = sources.FirstOrDefault();
        Choice[] envelopeChoices =
        [
            new Choice(null, "(None)"),
            .. _workspace.Document.Objects.Values
                .OfType<EnvelopeDefinition>()
                .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(o => o.Id.Value)
                .Select(o => new Choice(o.Id, $"{o.Name} [{o.Id.Value}]")),
        ];
        foreach (ComboBox box in _envelopes)
        {
            box.ItemsSource = envelopeChoices;
            box.SelectedItem = envelopeChoices[0];
        }
        Choice[] filters = [
            new Choice(null, "(None)"),
            .. _workspace.Document.Objects.Values
                .OfType<FilterDefinition>()
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Id.Value)
                .Select(x => new Choice(x.Id, $"{x.Name} [{x.Id.Value}]")),
        ];
        _loadingFilter = true;
        try
        {
            _filter.ItemsSource = filters;
            _filter.SelectedItem = filters[0];
            _toneFilter = null;
            _editFilter.IsEnabled = false;
        }
        finally { _loadingFilter = false; }
    }

    internal void RefreshRows()
    {
        ToneRow[] rows = _definition.ToneSpecifications
            .Select((tone, index) => new ToneRow(index,
                $"{index}: source {tone.SourceId.Value}, pitch {tone.PitchMultiplier:R}" +
                $" | V:{Label(tone.VolumeEnvelopeId)}" +
                $" P:{Label(tone.PitchEnvelopeId)}" +
                $" Pan:{Label(tone.PanningEnvelopeId)}" +
                $" F:{Label(tone.FilterEnvelopeId)}" +
                $" Filter:{Label(tone.FilterConfiguration?.DefinitionId)}" +
                " Fade:" + (tone.Nna.FadeDuration is TimeSpan fade ? InstrumentNnaEditorValues.FormatMilliseconds(fade) + " ms" : "Default") +
                " NNA:" + tone.Nna.Action.ToString()))
            .ToArray();
        _tones.ItemsSource = rows;
    }

    private static string Label(ObjectId? id) =>
        id.HasValue ? id.Value.Value.ToString(CultureInfo.InvariantCulture) : "—";

    private void PopulateSelection()
    {
        if (_tones.SelectedItem is not ToneRow row
            || (uint)row.Index >= (uint)_definition.ToneSpecifications.Count)
            return;
        ToneSpecification tone = _definition.ToneSpecifications[row.Index];
        _sound.SelectedItem = (_sound.ItemsSource as Choice[])?
            .FirstOrDefault(x => x.Id == tone.SourceId);
        _ratio.Text = tone.PitchMultiplier.ToString("R", CultureInfo.InvariantCulture);
        _loadedToneNna = tone.Nna;
        _toneNna.SelectedItem = tone.Nna.Action;
        _toneNnaFade.Text = InstrumentNnaEditorValues.FormatOptionalFadeMilliseconds(tone.Nna.FadeDuration);
        ObjectId?[] ids = [tone.VolumeEnvelopeId, tone.PitchEnvelopeId,
            tone.PanningEnvelopeId, tone.FilterEnvelopeId];
        for (int i = 0; i < 4; i++)
            _envelopes[i].SelectedItem = (_envelopes[i].ItemsSource as Choice[])?
                .FirstOrDefault(c => c.Id == ids[i]);
        _loadingFilter = true;
        try
        {
            _toneFilter = tone.FilterConfiguration?.Clone();
            _filter.SelectedItem = (_filter.ItemsSource as Choice[])?
                .FirstOrDefault(c => c.Id == _toneFilter?.DefinitionId);
            _editFilter.IsEnabled = _toneFilter is not null;
        }
        finally { _loadingFilter = false; }
    }

    private int SelectedIndex() =>
        _tones.SelectedItem is ToneRow row ? row.Index
        : throw new InvalidOperationException("Select a tone first.");

    private ObjectId SelectedSource() =>
        (_sound.SelectedItem as Choice)?.Id
        ?? throw new InvalidOperationException("Choose a sound source.");

    private ObjectId? Envelope(int index) =>
        (_envelopes[index].SelectedItem as Choice)?.Id;

    private double Pitch() =>
        double.Parse(_ratio.Text ?? string.Empty, CultureInfo.InvariantCulture);

    private InstrumentNnaSetting SelectedToneNna()
        => InstrumentNnaEditorValues.ToneSetting(
            (InstrumentNnaAction)_toneNna.SelectedItem!, _toneNnaFade.Text);

    internal void AddTone() =>
        ScriptInstrumentDocumentEditor.AddTone(_workspace, _definition,
            SelectedSource(), Pitch(), Envelope(0), Envelope(1), Envelope(2), Envelope(3),
            _toneFilter, SelectedToneNna());

    internal void UpdateTone()
    {
        int index = SelectedIndex();
        if (_definition.ToneSpecifications[index].Nna != _loadedToneNna)
            throw new InvalidOperationException(
                "Selected tone NNA changed elsewhere. Reselect the tone before updating.");
        ScriptInstrumentDocumentEditor.UpdateTone(_workspace, _definition,
            index, SelectedSource(), Pitch(),
            Envelope(0), Envelope(1), Envelope(2), Envelope(3),
            _toneFilter, SelectedToneNna());
    }

    private InstrumentFilterDialog? _activeFilterDialog;
    internal InstrumentFilterDialog? ActiveFilterDialogForTesting => _activeFilterDialog;

    private async void EditToneFilter()
    {
        try
        {
            if (_activeFilterDialog is not null || _toneFilter is not FilterInstance original)
                return;
            Window? owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is null)
                throw new InvalidOperationException(
                    "Open the Script Instrument editor in a window to edit a tone Filter.");
            if (!PrepareInstrumentHistoryEdit()) return;
            _clipboardGeneration++;
            int? index = SelectedToneIndex;
            ToneSpecification? target = index is int row && (uint)row < (uint)_definition.ToneSpecifications.Count
                ? _definition.ToneSpecifications[row] : null;
            if (index.HasValue && target is null)
                throw new InvalidOperationException("The selected tone no longer exists.");
            // Accepting actual override changes edits the selected authored
            // tone, including a newly chosen/replacement Filter definition.
            // Only the insertion form has no authored target to edit.
            var parent = CaptureInstrument().State;
            var form = CaptureToneForm(clone: true);
            string? fadeDraft = _nnaFadeMilliseconds.Text;
            uint revision = _historyDocument.DocumentRevision;
            var filterState = FilterDefinitionHistoryState.Capture(original.Definition);
            void Verify()
            {
                VerifyInstrument();
                if (!ReferenceEquals(TopLevel.GetTopLevel(this), owner)
                    || _historyDocument.DocumentRevision != revision
                    || SelectedToneIndex != index
                    || (index is int i && ((uint)i >= (uint)_definition.ToneSpecifications.Count
                        || !ReferenceEquals(target, _definition.ToneSpecifications[i])))
                    || !parent.SameContent(CaptureInstrument().State)
                    || !SameToneForm(form, CaptureToneForm())
                    || fadeDraft != _nnaFadeMilliseconds.Text
                    || !_historyDocument.TryGet(original.DefinitionId, out SongObject? live)
                    || !ReferenceEquals(live, original.Definition)
                    || !filterState.SameContent(FilterDefinitionHistoryState.Capture(original.Definition)))
                    throw new InvalidOperationException(
                        "The tone or shared Filter changed while the dialog was open. Cancel and reopen.");
            }

            var dialog = new InstrumentFilterDialog("Tone Filter — " + _definition.Name,
                original, Verify, next =>
                {
                    Verify();
                    if (index is not int selectedRow)
                    {
                        _toneFilter = next.Clone();
                        _message.Text = "Filter configuration staged. Add tone to commit it.";
                        return;
                    }
                    EditInstrumentAuthored(HistoryField.ToneFilter, () =>
                    {
                        ScriptInstrumentDocumentEditor.SetToneFilterConfiguration(
                            _workspace, _definition, selectedRow, next);
                        _toneFilter = next.Clone();
                        // Preserve unrelated staged row inputs. Only the Filter
                        // baseline changed in this authored operation.
                        if (_toneBaseline is { } baseline)
                            _toneBaseline = baseline with { Filter = _toneFilter.Clone() };
                        // Refresh the authored row caption without reloading
                        // other staged fields from the committed tone.
                        _refreshingFilterRows = true;
                        try
                        {
                            RefreshRows();
                            _tones.SelectedIndex = selectedRow;
                        }
                        finally { _refreshingFilterRows = false; }
                    });
                    _message.Text = "Tone Filter updated.";
                    _changed($"Updated tone Filter in {_definition.Name}");
                });
            _activeFilterDialog = dialog;
            NotifyInstrumentHistory();
            try { await dialog.ShowAuditionDialog(owner); }
            finally
            {
                _activeFilterDialog = null;
                NotifyInstrumentHistory();
            }
            if (!_historyEnded && ReferenceEquals(_workspace.Document, _historyDocument))
                _editFilter.Focus();
        }
        catch (Exception error) { _message.Text = error.Message; }
    }

    internal bool TrySaveNnaExpression()
    {
        if (!PrepareInstrumentHistoryEdit()) return false;
        return !NnaExpressionDirty
            || TryApplyNna(_nnaExpression.Text ?? string.Empty, saveSource: true);
    }

    private void RejectToneInput(Control field, string? diagnostic)
    {
        field.Focus();
        _message.Text = diagnostic;
    }

    private bool TryUpdateSelectedTone()
    {
        // Validate only when Update is explicitly requested, and focus
        // the particular failing field rather than the first changed one.
        if (_tones.SelectedItem is not ToneRow)
        {
            RejectToneInput(_tones, "Select a tone first.");
            return false;
        }
        if ((_sound.SelectedItem as Choice)?.Id is not ObjectId source
            || !_workspace.Document.TryGet(source, out SongObject? sound)
            || !PatternSourceCatalog.IsSoundSource(sound!.Kind))
        {
            RejectToneInput(_sound, "Choose a valid sound source.");
            return false;
        }
        if (!double.TryParse(_ratio.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double ratio)
            || !double.IsFinite(ratio) || ratio <= 0)
        {
            RejectToneInput(_ratio, "Pitch multiplier must be a positive finite number.");
            return false;
        }
        try { InstrumentNnaEditorValues.ParseOptionalFadeMilliseconds(_toneNnaFade.Text); }
        catch (Exception error)
        {
            RejectToneInput(_toneNnaFade, error.Message);
            return false;
        }
        for (int i = 0; i < _envelopes.Length; i++)
        {
            if (Envelope(i) is ObjectId id &&
                (!_workspace.Document.TryGet(id, out SongObject? envelope) || envelope is not EnvelopeDefinition))
            {
                RejectToneInput(_envelopes[i], "Choose a valid envelope.");
                return false;
            }
        }
        if (_toneFilter is { } filter &&
            (!_workspace.Document.TryGet(filter.DefinitionId, out SongObject? definition)
                || !ReferenceEquals(definition, filter.Definition)))
        {
            RejectToneInput(_filter, "Choose a valid tone Filter.");
            return false;
        }
        try { SelectedToneNna().Validate(); }
        catch (Exception error)
        {
            RejectToneInput(_toneNna, error.Message);
            return false;
        }

        Control target = ControlFor(ChangedToneField() ?? HistoryField.ToneList);
        try
        {
            EditToneHistory(() =>
            {
                int index = SelectedIndex();
                UpdateTone();
                return index;
            }, update: true);
            _message.Text = "Script Instrument updated.";
            _changed("Updated script Instrument " + _definition.Name);
            return true;
        }
        catch (Exception error)
        {
            RejectToneInput(target, error.Message);
            return false;
        }
    }

    private async void RequestClose()
    {
        if (_historyEnded || _closingEditor || _toneCloseDialog is not null || _activeFilterDialog is not null) return;
        _closingEditor = true;
        try
        {
            if (ChangedToneField() is not null && SelectedToneIndex is int index)
            {
                if (TopLevel.GetTopLevel(this) is not Window owner)
                    throw new InvalidOperationException("Open the Script Instrument editor in a window to resolve tone changes.");
                VerifyInstrument();
                if ((uint)index >= (uint)_definition.ToneSpecifications.Count)
                    throw new InvalidOperationException("The selected tone no longer exists.");
                ToneSpecification tone = _definition.ToneSpecifications[index];
                var form = CaptureToneForm(clone: true);
                uint revision = _historyDocument.DocumentRevision;
                var focused = owner.FocusManager?.GetFocusedElement() as Control;
                var dialog = new UnsavedToneChangesDialog(index);
                _toneCloseDialog = dialog;
                UnsavedChangesChoice? choice;
                try { choice = await dialog.ShowAuditionDialog<UnsavedChangesChoice?>(owner); }
                finally { _toneCloseDialog = null; }
                if (_historyEnded) return;
                if (choice is not (UnsavedChangesChoice.Save or UnsavedChangesChoice.Discard))
                {
                    focused?.Focus();
                    return;
                }

                VerifyInstrument();
                if (!ReferenceEquals(TopLevel.GetTopLevel(this), owner)
                    || _historyDocument.DocumentRevision != revision
                    || SelectedToneIndex != index
                    || (uint)index >= (uint)_definition.ToneSpecifications.Count
                    || !ReferenceEquals(tone, _definition.ToneSpecifications[index])
                    || !SameToneForm(form, CaptureToneForm()))
                    throw new InvalidOperationException(
                        "The selected tone changed while the dialog was open. Review it before leaving.");

                if (choice == UnsavedChangesChoice.Discard)
                {
                    // Discard only the selected-tone form, not expression
                    // drafts. This is not an authored/history mutation.
                    _historyProjecting = true;
                    try
                    {
                        PopulateSelection();
                        RememberToneBaseline();
                    }
                    finally { _historyProjecting = false; }
                    NotifyInstrumentHistory();
                }
                else if (!TryUpdateSelectedTone())
                    return;
            }

            // The independent instrument-wide auto-commit Fade is not
            // part of the selected-tone discard decision.
            if (HasNnaFadeDraft && !TryApplyNna(_definition.NnaExpression, saveSource: false))
            {
                RejectToneInput(_nnaFadeMilliseconds, _message.Text);
                return;
            }
            // No selected tone: the insertion form is not an authored
            // tone. It is abandoned without implicitly adding a tone.
            _close();
        }
        catch (Exception error) { _message.Text = error.Message; }
        finally { _closingEditor = false; }
    }

    private void CommitNnaFade()
    {
        // Focus loss caused by history projection or teardown is not an edit.
        if (!_historyReady || _historyEnded || _historyProjecting || _historyMutating
            || _closingEditor || _activeFilterDialog is not null || !HasNnaFadeDraft) return;
        TryApplyNna(_definition.NnaExpression, saveSource: false);
    }

    private bool TryApplyNna(string source, bool saveSource)
    {
        try
        {
            if (_definition.NnaExpression != _loadedNnaExpression
                || _definition.NnaFadeDuration != _loadedNnaFade)
                throw new InvalidOperationException(
                    "Script Instrument NNA changed elsewhere. Reopen this editor to reload.");
            TimeSpan fade = InstrumentNnaEditorValues.ParseFadeMilliseconds(
                _nnaFadeMilliseconds.Text);
            if (!saveSource && fade == _loadedNnaFade)
            {
                _nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(fade);
                NotifyInstrumentHistory();
                return true;
            }
            EditInstrumentAuthored(saveSource ? HistoryField.Nna : HistoryField.NnaFade, () =>
            {
                ScriptInstrumentDocumentEditor.SetNnaExpression(
                    _workspace, _definition, source, fade);
                SyncAppliedExpressions();
                _nnaFadeMilliseconds.Text = InstrumentNnaEditorValues.FormatMilliseconds(fade);
            });
            if (saveSource)
                UpdateSaveButtons();
            _message.Text = "Script Instrument NNA updated.";
            _changed("Updated script Instrument NNA " + _definition.Name);
            return true;
        }
        catch (Exception error)
        {
            _message.Text = error.Message;
            return false;
        }
    }

    private void Execute(Action action)
    {
        try
        {
            action();
            _message.Text = "Script Instrument updated.";
            _changed("Updated script Instrument " + _definition.Name);
        }
        catch (Exception error)
        {
            _message.Text = error.Message;
        }
    }
}
