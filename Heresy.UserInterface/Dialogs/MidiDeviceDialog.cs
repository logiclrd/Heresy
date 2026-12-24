using System;
using System.Collections.Generic;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Session-only draft. Selecting a row is not a native open;
/// accepting explicitly chosen rows is the only selection-changing action.</summary>
internal sealed class MidiDeviceDialog : Window
{
	internal sealed record Choice(MidiDevicePort? Port, bool Keep, string Label)
	{
		public override string ToString() => Label;
	}
	internal sealed record Selection(Choice Input, Choice Output, double Sensitivity);

	private readonly MidiDeviceService _service;
	private readonly ComboBox _input = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly ComboBox _output = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly TextBlock _availability = new() { TextWrapping = TextWrapping.Wrap };
	private readonly TextBlock _inputStatus = new() { TextWrapping = TextWrapping.Wrap };
	private readonly TextBlock _outputStatus = new() { TextWrapping = TextWrapping.Wrap };

	internal MidiDeviceDialog(MidiDeviceService service, double sensitivity = 2)
	{
		_service = service;
		Title = "MIDI Devices";
		Width = 650;
		Height = 450;
		MinWidth = 440;
		MinHeight = 300;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button refresh = new() { Content = "_Refresh", HorizontalAlignment = HorizontalAlignment.Left };
		refresh.Click += async (_, _) =>
		{
			try { await _service.RefreshAsync(); }
			catch (OperationCanceledException) { }
		};
		var bend = new TextBox { Text = sensitivity.ToString(CultureInfo.CurrentCulture) };
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var main = new StackPanel
		{
			Spacing = 9,
			Children =
			{
				_availability, refresh,
				new TextBlock { Text = "MIDI input (all 16 channels)" }, _input, _inputStatus,
				new TextBlock { Text = "MIDI output (optional)" }, _output, _outputStatus,
                new TextBlock { Text = "Pitch bend sensitivity (semitones each direction)" }, bend, validation,
				new TextBlock {
					Text = "Selections are for this application session only. " +
						"Choose a current port again to reconnect. MIDI auditions Sample and Synth Test previews.",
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
            Close(new Selection((Choice)_input.SelectedItem!, (Choice)_output.SelectedItem!, range));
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

	internal static Choice[] Choices(MidiDeviceState state, MidiPortDirection direction, Choice? draft,
		out Choice selected)
	{
		var current = direction == MidiPortDirection.Input ? state.Input : state.Output;
		List<Choice> choices = [new(null, false, "None")];
		Choice keep = new(current.Port, true, current.Port is { } port
			? $"Keep current selection: {port}" : "Keep None");
		if (current.Port is not null) choices.Add(keep);
		selected = current.Port is null ? choices[0] : keep;
		if (draft is { Keep: false, Port: null }) selected = choices[0];
		if (draft is { Keep: false, Port: not null })
		{
			// Preserve the exact observation deliberately chosen, even
			// if provider history changes while the modal draft is open.
			selected = draft with { Label = $"Chosen observation: {draft.Port}" };
			choices.Add(selected);
		}
		foreach (var item in state.Ports)
		{
			if (item.Direction != direction || !state.Authoritative) continue;
			if (ReferenceEquals(item, draft?.Port)) continue;
			choices.Add(new(item, false, item.ToString()));
		}
		return choices.ToArray();
	}

	private static string SelectionStatus(MidiDeviceSelection selection)
		=> selection.Generation is ulong generation
			? $"{selection.Status} (generation {generation})" : selection.Status;

	private void Update()
	{
		var state = _service.State;
		_availability.Text = state.Status;
		_inputStatus.Text = $"Input: {SelectionStatus(state.Input)}";
		_outputStatus.Text = $"Output: {SelectionStatus(state.Output)}";
		_input.ItemsSource = Choices(state, MidiPortDirection.Input, _input.SelectedItem as Choice, out var input);
		_input.SelectedItem = input;
		_output.ItemsSource = Choices(state, MidiPortDirection.Output, _output.SelectedItem as Choice, out var output);
		_output.SelectedItem = output;
	}
}
