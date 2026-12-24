using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.UserInterface.Documents;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

/// <summary>
/// Editable graph-aware import plan. The normal selection-dialog preview is
/// still strictly noncommitting; a separately enabled commit mode connects
/// this same plan to the atomic transaction for acceptance testing before
/// the legacy command is replaced.
/// </summary>
public sealed class FmSynthImportPlanPreviewDialog : Window
{
    private readonly SongDocument _destination;
    private readonly SongTreeFolder? _destinationFolder;
    private readonly IReadOnlyList<FmImportExactMatchSource> _sources;
    private readonly bool _commitEnabled;
    private bool _committed;
    private readonly FmSynthImportPlan _plan;
    private readonly FmSynthImportTreeProjection _projection;
    private readonly TreeDataGrid _grid;
    private readonly FmSynthImportGridAdapter _adapter;
    private readonly TextBlock _summary;
    private readonly TextBlock _validation;
    private readonly Button _importButton;

    public FmSynthImportPlanPreviewDialog(SongFmSynthImportSource source,
        IReadOnlyList<ObjectId> selectedSynths, SongDocument destination,
        bool enableCommit = false,
        SongTreeFolder? destinationFolder = null)
        : this(source, selectedSynths, destination, enableCommit, destinationFolder, DialogActionPolicy.Current)
    { }

    internal FmSynthImportPlanPreviewDialog(SongFmSynthImportSource source,
        IReadOnlyList<ObjectId> selectedSynths, SongDocument destination,
        bool enableCommit, SongTreeFolder? destinationFolder, DialogActionOrder policy)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selectedSynths);
        _destination = destination ?? throw new ArgumentNullException(nameof(destination));
        _destinationFolder = _destination.ResolveObjectDestination(
            SongTreeSection.Samples, destinationFolder);
        _commitEnabled = enableCommit;
        if (selectedSynths.Count == 0)
            throw new ArgumentException("Select at least one Synth.", nameof(selectedSynths));

        FmImportDiscoveredGraph discovery =
            FmSynthImportGraphDiscovery.Discover(source, selectedSynths);
        _sources = [new FmImportExactMatchSource(source, discovery)];
        _plan = FmSynthImportExactMatcher.CreatePlan(_sources, destination);
        _projection = new FmSynthImportTreeProjection(_plan);

        Title = enableCommit ? "Import Synths — graph-aware plan" :
            "Import Synths — graph-aware plan preview";
        Width = 1170;
        Height = 790;
        MinWidth = 690;
        MinHeight = 470;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowState = WindowState.Maximized;

        TextBlock introduction = new()
        {
            Text = enableCommit
                ? "Review and edit the dependency plan. Import applies all selected " +
                    "copies as one atomic transaction; errors return to this plan."
                : "Preview only — edit the proposed dependency plan below. " +
                    "No changes in this window are imported or applied to the song. " +
                    "The new atomic import command will be connected in a later slice.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.DarkOrange,
        };

        _grid = new TreeDataGrid
        {
            CanUserSortColumns = false,
            CanUserResizeColumns = true,
            ShowColumnHeaders = true,
            MinHeight = 220,
        };
        // The fork's Generic text-cell template does not specify Foreground,
        // and the grid's nested template presenter need not inherit Window's
        // foreground. Give all regular cell templates a theme-aware default.
        _grid.Bind(TemplatedControl.ForegroundProperty,
            new DynamicResourceExtension("SystemControlForegroundBaseHighBrush"));
        _adapter = new FmSynthImportGridAdapter(_projection, _grid,
            CreateDependencyCell, CreateActionCell, CreateNotesCell);

        _summary = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
        };
        _validation = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
        };

        StackPanel summaryContents = new() { Spacing = 5 };
        summaryContents.Children.Add(new TextBlock
        {
            Text = "Proposed import summary",
            FontWeight = FontWeight.Bold,
        });
        summaryContents.Children.Add(_summary);
        summaryContents.Children.Add(_validation);
        Border summaryBorder = new()
        {
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(9),
            Child = new ScrollViewer
            {
                Content = summaryContents,
                MaxHeight = 175,
                VerticalScrollBarVisibility =
                    Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            },
        };

        Button reset = new()
        {
            Content = "_Reset to defaults",
            MinWidth = 125,
        };
        reset.Click += (_, _) => _projection.Reset();

        Button close = new()
        {
            Content = enableCommit ? "Ca_ncel" : "C_lose preview",
            MinWidth = 112,
        };
        close.Click += (_, _) => Close();

        _importButton = new Button
        {
            Content = enableCommit ? "_Import" : "_Import (not available yet)",
            IsEnabled = false,
            MinWidth = enableCommit ? 90 : 178,
        };
        // Import is the acceptance action, not the legacy importer.
        // Escape always cancels/returns; Enter applies only when Stage A
        // enables Import. Name editors consume Enter for name acceptance.
        DialogActionLayout.ConfigureButtons(_importButton, close);
        if (enableCommit)
            _importButton.Click += async (_, _) => await AcceptImportAsync();
        else
            ToolTip.SetTip(_importButton,
                "This preview does not apply any changes.");

        StackPanel actions = DialogActionLayout.CreateButtons(policy, 8,
            (reset, DialogActionRole.Reset), (_importButton, DialogActionRole.Accept), (close, DialogActionRole.Cancel));

        Grid layout = new()
        {
            Margin = new Thickness(13),
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            RowSpacing = 9,
        };
        Grid.SetRow(introduction, 0);
        Grid.SetRow(_grid, 1);
        Grid.SetRow(summaryBorder, 2);
        Grid.SetRow(actions, 3);
        layout.Children.Add(introduction);
        layout.Children.Add(_grid);
        layout.Children.Add(summaryBorder);
        layout.Children.Add(actions);

        Content = layout;
        RefreshSummary();
        _projection.Changed += OnProjectionChanged;
        Closed += (_, _) =>
        {
            _projection.Changed -= OnProjectionChanged;
            _adapter.Dispose();
        };
    }

    public FmSynthImportTreeProjection Projection => _projection;
    public FmSynthImportPlan Plan => _plan;
    public TreeDataGrid GridControl => _grid;
    public FmSynthImportGridAdapter GridAdapter => _adapter;
    public string SummaryText => _summary.Text ?? string.Empty;
    public bool CanCommit => _commitEnabled && !_committed
        && _projection.Summary.CanImport == true;
    public FmImportCommitResult? CommittedResult { get; private set; }
    public FmImportCommitResult? LastCommitAttempt { get; private set; }

    /// <summary>
    /// The very same guarded transaction invoked by the Import button. A
    /// preview, invalid Stage-A plan, or already accepted plan cannot commit.
    /// A failure leaves this plan, grid, and all decisions available for retry.
    /// </summary>
    public FmImportCommitResult? AttemptCommit()
    {
        if (!CanCommit)
            return null;
        FmImportCommitResult result =
            FmSynthImportTransactionCommitter.Commit(
                _plan, _sources, _destination, _destinationFolder);
        LastCommitAttempt = result;
        if (result.IsCommitted)
        {
            _committed = true;
            CommittedResult = result;
        }
        _importButton.IsEnabled = CanCommit;
        return result;
    }

    private async Task AcceptImportAsync()
    {
        if (!CanCommit)
            return;
        // Synchronous Stage B and publication are on the editor thread, so
        // there is no gap during which the user can accept twice.
        FmImportCommitResult? result;
        try
        {
            result = AttemptCommit();
        }
        catch (Exception error)
        {
            await ShowImportErrorAsync($"The import was not applied: {error.Message}");
            return;
        }
        if (result?.IsCommitted == true)
        {
            Close(result);
            return;
        }
        if (result is not null)
            await ShowImportErrorAsync(result.Error ??
                "The import could not be applied. Review the plan and try again.");
    }

    private async Task ShowImportErrorAsync(string message)
    {
        // A modal child does not destroy or recreate the plan: checked
        // choices, stable grid rows, expansion, selection and scroll survive.
        Window failure = new()
        {
            Title = "Synth import could not be applied",
            Width = 650,
            Height = 330,
            MinWidth = 440,
            MinHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        Button back = new()
        {
            Content = "_Return to plan",
            MinWidth = 115,
            IsDefault = true,
            IsCancel = true,
        };
        back.Click += (_, _) => failure.Close();
        // This is an acknowledgement, not a second import decision.
        // All conventional dismissal keys return to the existing plan.
        failure.Opened += (_, _) => back.Focus();
        StackPanel actions = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        actions.Children.Add(back);
        failure.Content = DialogActionLayout.Create(
            new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                },
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
            actions,
            new Thickness(16), spacing: 12);
        await failure.ShowAuditionDialog(this);
        RefreshSummary();
    }

    private void OnProjectionChanged(object? sender, EventArgs args)
        => RefreshSummary();

    private void RefreshSummary()
    {
        FmImportTreeSummary summary = _projection.Summary;
        StringBuilder text = new();
        text.Append($"{summary.NewObjectCount} new objects");
        text.Append($" · {summary.AutomaticallyReusedObjectCount} automatic exact matches");
        text.Append($" · {summary.ManuallyReusedObjectCount} manually reused definitions");
        text.Append($" · {summary.ReusedUseCount} reused references");
        text.Append($" · {summary.ExplicitlyRemappedUseCount} explicit use decisions");
        text.Append($" · {summary.DisconnectedInputCount} disconnected inputs");
        text.Append($" · {summary.ExplicitlyExcludedNodeCount} excluded nodes");
        text.AppendLine();

        if (summary.NewObjects.Count != 0)
            text.AppendLine("Copies: " + string.Join(", ", summary.NewObjects));
        if (summary.ReusedObjects.Count != 0)
            text.AppendLine("Reuse: " + string.Join(", ", summary.ReusedObjects));
        if (summary.ManualMappings.Count != 0)
            text.AppendLine("Manual choices: " + string.Join("; ", summary.ManualMappings));
        if (summary.DisconnectedInputs.Count != 0)
            text.AppendLine("Disconnected: " + string.Join("; ", summary.DisconnectedInputs));
        _summary.Text = text.ToString().TrimEnd();

        _validation.Text = summary.CanImport switch
        {
            true => $"Stage A valid · {summary.WarningCount} warning(s). " +
                (_commitEnabled ? "Stage B runs when you click Import." :
                    "Stage B will run on the future Import action."),
            false => $"Stage A invalid · {summary.ErrorCount} error(s), " +
                $"{summary.WarningCount} warning(s):\n" +
                string.Join("\n", summary.Issues
                    .Where(x => x.Severity == FmImportStageAIssueSeverity.Error)
                    .Select(x => "• " + x.Message)),
            null => "Stage A has not been attached: import validity is unknown.",
        };
        _validation.Foreground = summary.CanImport == false ?
            Brushes.IndianRed : Brushes.Gray;
        _importButton.IsEnabled = CanCommit;
    }

    private Control CreateDependencyCell(FmSynthImportGridRow row)
    {
        TextBlock text = new()
        {
            Text = row.Label,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 2),
        };
        BindGridTextForeground(text, row.Snapshot.IsDimmed);
        if (!row.Snapshot.IsAutomaticExactMatch)
            return text;
        // Orange conveys provenance, never validation. The label explicitly
        // says "Automatic exact match" in the adjacent action column.
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(75, 255, 160, 25)),
            CornerRadius = new CornerRadius(3),
            Child = text,
        };
    }

    private Control CreateNotesCell(FmSynthImportGridRow row)
    {
        TextBlock text = new()
        {
            Text = row.Notes,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 2),
        };
        BindGridTextForeground(text, row.Snapshot.IsDimmed);
        return text;
    }

    internal Control CreateActionCell(FmSynthImportGridRow model)
    {
        FmImportTreeRow row = model.Snapshot;
        FmImportTreeEdit editable = row.AvailableEdits;
        // Dock all fixed-width actions to the left; the last (name) text box
        // fills whatever width remains in the TreeDataGrid Plan cell.
        // A horizontal StackPanel measures its children at infinite width
        // and could never stretch the name field to the column's right edge.
        DockPanel actions = new()
        {
            // Other rows end in a button or ComboBox, which should not
            // expand into a giant right-aligned action.
            LastChildFill = editable.HasFlag(FmImportTreeEdit.RenameCopy),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        TextBlock actionText = new()
        {
            Text = row.Action,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 185,
            TextWrapping = TextWrapping.Wrap,
        };
        BindGridTextForeground(actionText, row.IsDimmed);
        actionText.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(actionText, Dock.Left);
        actions.Children.Add(actionText);

        if (editable.HasFlag(FmImportTreeEdit.NavigateToCanonical))
            AddButton(actions, "Go to", () =>
                _adapter.NavigateToCanonical(row.Key));

        if (editable.HasFlag(FmImportTreeEdit.MapDefinition) &&
            row.Object is FmImportObjectKey definition)
            AddMappingPicker(actions, definition, null);

        if (editable.HasFlag(FmImportTreeEdit.OverrideUse) &&
            row.Reference is FmImportReferenceKey use)
            AddMappingPicker(actions, row.Object, use);

        if (editable.HasFlag(FmImportTreeEdit.RenameCopy) &&
            row.Object is FmImportObjectKey named)
        {
            string initialName = _plan.GetProposedName(named).Name;
            TextBox name = new()
            {
                Text = initialName,
                PlaceholderText = "Copy name",
                MinWidth = 100,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            void CommitName()
            {
                string next = name.Text ?? "";
                // A template recycled because some *other* decision was
                // edited must not write a stale unchanged name back into the
                // authoritative import plan on LostFocus.
                if (next != initialName)
                {
                    initialName = next;
                    _projection.SetName(named, next);
                }
            }
            name.LostFocus += (_, _) => CommitName();
            name.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter)
                {
                    CommitName();
                    args.Handled = true;
                }
            };
            actions.Children.Add(name);
        }

        if (row.Input is FmImportGraphInputKey input)
        {
            if (editable.HasFlag(FmImportTreeEdit.DisconnectInput))
                AddButton(actions, "Disconnect", () =>
                    _projection.SetConnection(input, false));
            if (editable.HasFlag(FmImportTreeEdit.ReconnectInput))
                AddButton(actions, "Reconnect", () =>
                    _projection.SetConnection(input, true));
        }

        if (row.Node is FmImportNodeKey node)
        {
            if (editable.HasFlag(FmImportTreeEdit.ExcludeNode))
                AddButton(actions, "Exclude", () =>
                    _projection.SetNodeExcluded(node, true));
            if (editable.HasFlag(FmImportTreeEdit.IncludeNode))
                AddButton(actions, "Include", () =>
                    _projection.SetNodeExcluded(node, false));
            if (editable.HasFlag(FmImportTreeEdit.PreserveDisconnected))
            {
                bool preserved = _plan.PreservedDisconnectedNodes.Contains(node);
                AddButton(actions, preserved ? "Unpreserve" : "Preserve",
                    () => _projection.PreserveNode(node, !preserved));
            }
        }

        return actions;
    }

    /// <summary>
    /// The fork's template-column content does not reliably inherit the
    /// host Window's Foreground (in Dark Mode it was black on black).
    /// Bind a Fluent theme resource, not a fixed color: light/dark switches
    /// and inactive aliases remain legible in either mode.
    /// </summary>
    internal static void BindGridTextForeground(TextBlock label, bool isDimmed)
    {
        ArgumentNullException.ThrowIfNull(label);
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(
            isDimmed ? "SystemControlForegroundBaseMediumBrush"
                     : "SystemControlForegroundBaseHighBrush"));
    }

    private static void AddButton(DockPanel panel, string caption, Action click)
    {
        Button button = new()
        {
            Content = caption,
            MinWidth = 65,
            Padding = new Thickness(6, 3),
            Margin = new Thickness(0, 0, 6, 0),
        };
        button.Click += (_, _) => click();
        DockPanel.SetDock(button, Dock.Left);
        panel.Children.Add(button);
    }

    private sealed record MappingChoice(
        string Label, FmImportMappingKind Kind, ObjectId? ExistingId,
        bool ClearUseOverride = false)
    {
        public override string ToString() => Label;
    }

    private void AddMappingPicker(DockPanel parent,
        FmImportObjectKey? objectKey, FmImportReferenceKey? use)
    {
        if (objectKey is null && use is null)
            return;
        if (use is null && objectKey is not FmImportObjectKey)
            return;

        FmImportReferenceKind expected = use is FmImportReferenceKey reference
            ? _plan.DiscoveredReferences[reference].Kind
            : KindFor(_plan.DiscoveredObjects[objectKey!.Value].Kind);
        bool canCopy = use is not FmImportReferenceKey copiedUse
            || (_plan.DiscoveredReferences[copiedUse].Target is FmImportObjectKey target
                && _plan.DiscoveredObjects.ContainsKey(target));
        bool allowNone = use is FmImportReferenceKey maybeUse &&
            (expected != FmImportReferenceKind.SoundSource ||
                maybeUse.ToneIndex is null);

        List<MappingChoice> choices = [];
        if (use is FmImportReferenceKey)
            choices.Add(new("Inherit definition", FmImportMappingKind.ImportCopy,
                null, ClearUseOverride: true));
        if (canCopy)
            choices.Add(new("Import separate copy",
                FmImportMappingKind.ImportCopy, null));
        if (allowNone)
            choices.Add(new("None / disconnect", FmImportMappingKind.None, null));
        foreach (SongObject local in _destination.Objects.Values
            .Where(candidate => Compatible(expected, candidate))
            .OrderBy(candidate => candidate.Name)
            .ThenBy(candidate => candidate.Id.Value))
            choices.Add(new($"Reuse {local.Name} ({local.GetType().Name} #{local.Id.Value})",
                FmImportMappingKind.ReuseExisting, local.Id));

        FmImportMapping current = use is FmImportReferenceKey assigned
            ? _plan.GetReferenceMapping(assigned)
            : _plan.GetDefinitionMapping(objectKey!.Value);
        bool inherited = use is FmImportReferenceKey u
            && !_plan.HasReferenceOverride(u);
        MappingChoice? selected = choices.FirstOrDefault(choice =>
            choice.ClearUseOverride == inherited && (!inherited &&
                choice.Kind == current.Kind && choice.ExistingId == current.ExistingId
                || inherited));
        if (selected is null && current.Kind == FmImportMappingKind.ReuseExisting)
        {
            // Still show the stale, missing choice so a user can repair it.
            selected = new($"Unavailable local #{current.ExistingId?.Value}",
                current.Kind, current.ExistingId);
            choices.Insert(0, selected);
        }

        ComboBox picker = new()
        {
            ItemsSource = choices,
            SelectedItem = selected,
            MinWidth = 145,
            MaxWidth = 265,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 6, 0),
        };
        ToolTip.SetTip(picker, use is null ?
            "Change this shared definition for all uses" :
            "Override this particular reference; other uses are unchanged");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not MappingChoice chosen ||
                ReferenceEquals(chosen, selected))
                return;
            if (use is FmImportReferenceKey selectedUse)
            {
                if (chosen.ClearUseOverride)
                    _projection.ClearUse(selectedUse);
                else
                    _projection.ApplyUse(selectedUse, chosen.Kind, chosen.ExistingId);
            }
            else if (objectKey is FmImportObjectKey selectedObject)
                _projection.ApplyDefinition(selectedObject,
                    chosen.Kind, chosen.ExistingId);
        };
        DockPanel.SetDock(picker, Dock.Left);
        parent.Children.Add(picker);
    }

    private static FmImportReferenceKind KindFor(SongObjectKind kind)
        => kind switch
        {
            SongObjectKind.Envelope => FmImportReferenceKind.Envelope,
            SongObjectKind.Filter => FmImportReferenceKind.Filter,
            _ => FmImportReferenceKind.SoundSource,
        };

    private static bool Compatible(FmImportReferenceKind expected, SongObject local)
        => expected switch
        {
            FmImportReferenceKind.SoundSource => local is
                FmSynthDefinition or SampleDefinition or InstrumentDefinition
                or ScriptInstrumentDefinition,
            FmImportReferenceKind.Envelope => local is
                NodeEnvelopeDefinition or ScriptEnvelopeDefinition,
            FmImportReferenceKind.Filter => local is FilterDefinition,
            _ => false,
        };
}
