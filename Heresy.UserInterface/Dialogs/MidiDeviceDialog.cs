using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Endpoint presentation and session-only draft. The service still
/// accepts exact per-group observations, never presentation identities.</summary>
internal sealed class MidiDeviceDialog : Window
{
	internal sealed record Choice(MidiDevicePort? Port, bool Keep);
	internal sealed record Selection(Choice Input, double Sensitivity);

	internal sealed record EndpointChoice(string Label, MidiDevicePort[] Groups, bool Pinned = false)
	{
		internal long? EndpointId => Groups.Length == 0 ? null : Groups[0].EndpointId;
		public override string ToString() => Label;
	}

	internal sealed record GroupChoice(MidiDevicePort Port)
	{
		public override string ToString() => $"Group {Port.Group}";
	}

	private readonly MidiDeviceService _service;
	private Choice _draft = new(null, true);
	private bool _updating;
	internal ComboBox EndpointSelector { get; } = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
	internal ComboBox GroupSelector { get; } = new() { Margin = new Thickness(8, 0, 0, 0) };
	internal Button RefreshButton { get; } = new() { Content = "_Refresh", HorizontalAlignment = HorizontalAlignment.Left };
	internal Button SelectAgain { get; } = new() { Content = "Select again / reconnect" };
	internal Button KeepCurrent { get; } = new() { Content = "Keep current" };
	private readonly TextBlock _availability = new() { TextWrapping = TextWrapping.Wrap };
	private readonly TextBlock _inputStatus = new() { TextWrapping = TextWrapping.Wrap };
	internal TextBlock DraftStatus { get; } = new() { TextWrapping = TextWrapping.Wrap };
	internal Choice Draft => _draft;

	internal MidiDeviceDialog(MidiDeviceService service, double sensitivity = 2)
	{
		_service = service;
		Title = "MIDI Devices";
		Width = 700;
		Height = 425;
		MinWidth = 440;
		MinHeight = 300;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		RefreshButton.Click += async (_, _) =>
		{
			try { await _service.RefreshAsync(); }
			catch (OperationCanceledException) { }
		};

		AutomationProperties.SetName(EndpointSelector, "MIDI input endpoint");
		AutomationProperties.SetName(GroupSelector, "MIDI input group");
		var selectors = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
		Grid.SetColumn(GroupSelector, 1);
		selectors.Children.Add(EndpointSelector);
		selectors.Children.Add(GroupSelector);
		EndpointSelector.SelectionChanged += (_, _) =>
		{
			if (_updating || EndpointSelector.SelectedItem is not EndpointChoice endpoint || endpoint.Pinned) return;
			// Carry over only the group number, never the previous route
			// observation. This is a deliberate choice of a new endpoint.
			// If the previous group is unavailable, use the lowest offered
			// group (0 when present). None has no group to carry over.
			int? previousGroup = Outstanding(_service.State)?.Group;
			_draft = new(endpoint.Groups.FirstOrDefault(p => p.Group == previousGroup)
				?? endpoint.Groups.FirstOrDefault(), false);
			// Avoid resetting a normal endpoint drop-down during its own
			// selection event. Only the exceptional pinned row needs removal.
			if (EndpointSelector.Items.Cast<EndpointChoice>().Any(e => e.Pinned))
				Update();
			else
			{
				_updating = true;
				try { ShowGroups(endpoint, _draft.Port); }
				finally { _updating = false; }
				UpdateStatus(_service.State);
			}
		};
		GroupSelector.SelectionChanged += (_, _) =>
		{
			if (_updating || GroupSelector.SelectedItem is not GroupChoice group) return;
			_draft = new(group.Port, false);
			UpdateStatus(_service.State);
		};
		SelectAgain.Click += (_, _) =>
		{
			if (GroupSelector.SelectedItem is not GroupChoice group) return;
			// This also works when the ComboBox already displays that group.
			_draft = new(group.Port, false);
			UpdateStatus(_service.State);
		};
		KeepCurrent.Click += (_, _) =>
		{
			_draft = new(null, true);
			Update();
		};
		ToolTip.SetTip(SelectAgain, "Choose the displayed available group again on OK, even if it is already selected.");
		ToolTip.SetTip(KeepCurrent, "Discard the draft and retain the application's current input selection.");

		var bend = new TextBox { Text = sensitivity.ToString(CultureInfo.CurrentCulture) };
		var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
		var main = new StackPanel
		{
			Spacing = 9,
			Children =
			{
				_availability,
				new TextBlock { Text = "MIDI input (all 16 channels)" }, selectors, _inputStatus, DraftStatus,
				new StackPanel
				{
					Orientation = Orientation.Horizontal, Spacing = 8,
					Children = { RefreshButton, SelectAgain, KeepCurrent },
				},
				new TextBlock { Text = "Pitch bend sensitivity (semitones each direction)" }, bend, validation,
				new TextBlock {
					Text = "Selections are for this application session only. " +
						"MIDI controls Pattern entry and Sample/Synth Test previews.",
					TextWrapping = TextWrapping.Wrap,
				},
			},
		};
		Button accept = new() { Content = "O_K", MinWidth = 85 };
		Button cancel = new() { Content = "Ca_ncel", MinWidth = 85 };
		accept.Click += (_, _) =>
		{
			if (!double.TryParse(bend.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double range)
				|| !(range >= 0 && range <= 96))
			{
				validation.Text = "Enter a finite sensitivity from 0 to 96 semitones.";
				bend.Focus();
				return;
			}
			Close(new Selection(_draft, range));
		};
		cancel.Click += (_, _) => Close((Selection?)null);
		DialogActionLayout.ConfigureButtons(accept, cancel);
		var buttons = DialogActionLayout.CreateButtons(8,
			(accept, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));
		Content = DialogActionLayout.Create(new ScrollViewer { Content = main }, buttons,
			new Thickness(16));
		Update();
		_service.StateChanged += Update;
		Closed += (_, _) => _service.StateChanged -= Update;
		Opened += (_, _) => cancel.Focus();
	}

	private static string EndpointLabel(MidiDevicePort port) => string.IsNullOrWhiteSpace(port.Detail)
		? port.Name : $"{port.Name} — {port.Detail}";

	internal static EndpointChoice[] Choices(MidiDeviceState state)
	{
		List<EndpointChoice> choices = [new("None", [])];
		if (!state.Available || !state.Authoritative) return choices.ToArray();
		var endpoints = state.Ports.Where(p => p.Direction == MidiPortDirection.Input)
			.GroupBy(p => p.EndpointId)
			.Select(g => new EndpointChoice(EndpointLabel(g.First()), g.OrderBy(p => p.Group).ToArray()))
			.ToArray();
		foreach (var endpoint in endpoints)
		{
			// Display text never determines equality; it only determines
			// whether extra disambiguation is necessary.
			choices.Add(endpoints.Count(e => e.Label == endpoint.Label) > 1 || endpoint.Label == "None"
				? endpoint with { Label = $"{endpoint.Label} [endpoint #{endpoint.EndpointId}]" }
				: endpoint);
		}
		return choices.ToArray();
	}

	private static string SelectionStatus(MidiDeviceSelection selection)
		=> selection.Generation is ulong generation
			? $"{selection.Status} (generation {generation})" : selection.Status;

	private static string GroupSupport(MidiDevicePort port) => port.UnknownSupport ? "support unknown" : "supported";

	private MidiDevicePort? Outstanding(MidiDeviceState state) => _draft.Keep ? state.Input.Port : _draft.Port;

	private void Update()
	{
		var state = _service.State;
		// Keep follows the latest application selection; an explicit draft
		// never replaces its stored descriptor with an inventory observation.
		var outstanding = Outstanding(state);
		var choices = Choices(state).ToList();
		var endpoint = outstanding is null ? choices[0] : choices.FirstOrDefault(e =>
			e.EndpointId == outstanding.EndpointId && e.Groups.Any(p => p.Id == outstanding.Id));
		if (endpoint is null)
		{
			// If even the selected group is absent, pin the outstanding
			// intent separately from all live endpoints. A remaining single
			// group on that endpoint can then be deliberately chosen.
			endpoint = new($"{(_draft.Keep ? "Keep" : "Chosen")}: {EndpointLabel(outstanding!)} — Group {outstanding!.Group} (not listed)",
				[], Pinned: true);
			choices.Add(endpoint);
		}

		_updating = true;
		try
		{
			EndpointSelector.ItemsSource = choices;
			EndpointSelector.SelectedItem = endpoint;
			ShowGroups(endpoint, outstanding);
		}
		finally { _updating = false; }
		UpdateStatus(state);
	}

	private void ShowGroups(EndpointChoice endpoint, MidiDevicePort? outstanding)
	{
		var groups = endpoint.Groups.Select(p => new GroupChoice(p)).ToArray();
		GroupSelector.ItemsSource = groups;
		GroupSelector.SelectedItem = groups.FirstOrDefault(g => g.Port.Id == outstanding?.Id);
		GroupSelector.IsVisible = groups.Length > 1;
	}

	private void UpdateStatus(MidiDeviceState state)
	{
		_availability.Text = state.Status;
		var current = state.Input;
		_inputStatus.Text = current.Port is { } port
			? $"Input: {port.Name}, Group {port.Group} — {SelectionStatus(current)}"
			: $"Input: {SelectionStatus(current)}";
		var outstanding = Outstanding(state);
		var shown = (GroupSelector.SelectedItem as GroupChoice)?.Port;
		SelectAgain.IsEnabled = shown is not null;
		KeepCurrent.IsEnabled = !_draft.Keep;
		if (outstanding is null)
			DraftStatus.Text = _draft.Keep ? "Keep current selection." : "On OK: clear input selection.";
		else if (shown is null)
			DraftStatus.Text = $"{(_draft.Keep ? "Keep" : "Chosen")}: Group {outstanding.Group} " +
				$"({GroupSupport(outstanding)} when observed), not in current inventory.";
		else if (_draft.Keep)
			DraftStatus.Text = $"Keep Group {outstanding.Group} (current inventory: {GroupSupport(shown)}).";
		else
			DraftStatus.Text = $"On OK: select Group {outstanding.Group} ({GroupSupport(outstanding)} when chosen)." +
				(ReferenceEquals(shown, outstanding) ? "" :
					$" Original observation retained; current inventory: {GroupSupport(shown)}. Availability validated on OK.");
	}
}
