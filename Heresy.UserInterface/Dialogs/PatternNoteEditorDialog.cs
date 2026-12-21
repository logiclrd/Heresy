using System;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;

namespace Heresy.UserInterface.Dialogs;

public sealed record PatternNoteEditResult(PatternNoteEntry? Note);

public sealed class PatternNoteEditorDialog : Window
{
	private enum NoteKind
	{
		Empty,
		Start,
		Off,
		Cut,
	}


	private readonly ComboBox _kind;
	internal readonly TextBox _pitch;
	private readonly TextBox _speed;
	internal readonly CheckBox _mixdown;
	internal readonly TextBlock _message;

	public PatternNoteEditorDialog(
		SongDocument document,
		int row,
		int channel,
		PatternNoteEntry? note)
	: this(document, row, channel, note, DialogActionPolicy.Current)
	{ }

	internal PatternNoteEditorDialog(SongDocument document, int row, int channel, PatternNoteEntry? note, DialogActionOrder policy)
	{
		ArgumentNullException.ThrowIfNull(document);

		Title = $"Pattern cell — row {row}, channel {channel + 1}";
		Width = 500;
		Height = 390;
		CanResize = false;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		_kind =
			new ComboBox
			{
				ItemsSource = Enum.GetValues<NoteKind>(),
				SelectedItem = GetKind(note),
			};

		_pitch =
			new TextBox
			{
				Text = (note as StartPatternNote)?.PitchMultiplier.ToString(
					"G17",
					CultureInfo.CurrentCulture)
					?? "1",
			};
		_speed =
			new TextBox
			{
				Text = (note as StartPatternNote)?.PlaybackSpeedMultiplier.ToString(
					"G17",
					CultureInfo.CurrentCulture)
					?? "1",
			};
		_mixdown =
			new CheckBox
			{
				Content = "Mix down nested source",
				IsChecked = (note as StartPatternNote)?.Mixdown ?? false,
			};
		_message = new TextBlock();

		// Avalonia's CheckBox handles Enter as a toggle before the default
		// Apply button sees it. Reserve Space for toggling and route plain
		// Enter through the dialog's normal validation/Apply behavior.
		_mixdown.AddHandler(
			InputElement.KeyDownEvent, OnMixdownKeyDown,
			RoutingStrategies.Tunnel);

		_kind.SelectionChanged += (_, _) => UpdateStartFields();
		UpdateStartFields();

		Content = BuildContent(policy);
	}

	private Control BuildContent(DialogActionOrder policy)
	{
		Grid form = new();
		form.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
		form.ColumnDefinitions.Add(
			new ColumnDefinition(new GridLength(1, GridUnitType.Star)));

		int row = 0;
		AddField(form, ref row, "Note", _kind);
		AddField(form, ref row, "Pitch multiplier", _pitch);
		AddField(form, ref row, "Playback-speed multiplier", _speed);
		AddField(form, ref row, string.Empty, _mixdown);

		Button cancel = new() { Content = "Ca_ncel", MinWidth = 90 };
		cancel.Click += (_, _) => Close(null);

		Button apply = new() { Content = "_Apply", MinWidth = 90 };
		apply.Click += (_, _) => Apply();
		DialogActionLayout.ConfigureButtons(apply, cancel);

		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(apply, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));

		StackPanel content =
			new()
			{
				Spacing = 12,
			};
		content.Children.Add(form);
		content.Children.Add(_message);
		return DialogActionLayout.Create(
			content,
			buttons,
			new Thickness(18));
	}

	private void OnMixdownKeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Handled
			|| e.Key != Key.Enter
			|| e.KeyModifiers != KeyModifiers.None)
			return;

		e.Handled = true;
		Apply();
	}

	private void Apply()
	{
		try
		{
			NoteKind kind =
				_kind.SelectedItem is NoteKind selected
					? selected
					: NoteKind.Empty;

			PatternNoteEntry? note = kind switch
			{
				NoteKind.Empty => null,
				NoteKind.Off => new PatternNoteOff(),
				NoteKind.Cut => new PatternNoteCut(),
				NoteKind.Start => BuildStartNote(),
				_ => throw new InvalidOperationException(),
			};

			Close(new PatternNoteEditResult(note));
		}
		catch (Exception ex)
		{
			_message.Text = ex.Message;
		}
	}

	private StartPatternNote BuildStartNote()
	{
		if (!double.TryParse(
			_pitch.Text,
			NumberStyles.Float,
			CultureInfo.CurrentCulture,
			out double pitch))
		{
			throw new ArgumentException("Pitch multiplier is not a valid number.");
		}

		if (!double.TryParse(
			_speed.Text,
			NumberStyles.Float,
			CultureInfo.CurrentCulture,
			out double speed))
		{
			throw new ArgumentException(
				"Playback-speed multiplier is not a valid number.");
		}

		return new StartPatternNote(
			pitch,
			speed,
			_mixdown.IsChecked == true);
	}

	private void UpdateStartFields()
	{
		bool enabled =
			_kind.SelectedItem is NoteKind kind
				&& kind == NoteKind.Start;
		_pitch.IsEnabled = enabled;
		_speed.IsEnabled = enabled;
		_mixdown.IsEnabled = enabled;
	}

	private static NoteKind GetKind(PatternNoteEntry? note)
		=> note switch
		{
			StartPatternNote => NoteKind.Start,
			PatternNoteOff => NoteKind.Off,
			PatternNoteCut => NoteKind.Cut,
			_ => NoteKind.Empty,
		};

	private static void AddField(
		Grid grid,
		ref int row,
		string label,
		Control control)
	{
		grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

		TextBlock labelBlock =
			new()
			{
				Text = label,
				Margin = new Thickness(0, 5, 12, 5),
				VerticalAlignment = VerticalAlignment.Center,
			};
		Grid.SetRow(labelBlock, row);
		Grid.SetColumn(labelBlock, 0);
		grid.Children.Add(labelBlock);

		control.Margin = new Thickness(0, 3);
		Grid.SetRow(control, row);
		Grid.SetColumn(control, 1);
		grid.Children.Add(control);
		row++;
	}
}
