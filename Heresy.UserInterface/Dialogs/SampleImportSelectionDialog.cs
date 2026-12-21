using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

public sealed class SampleImportSelectionDialog : Window
{
	private readonly List<(SampleDefinition Sample, CheckBox CheckBox)> _choices = [];

	public SampleImportSelectionDialog(
		SongSampleImportSource source)
	: this(source, DialogActionPolicy.Current)
	{ }

	internal SampleImportSelectionDialog(SongSampleImportSource source, DialogActionOrder policy)
	{
		ArgumentNullException.ThrowIfNull(source);

		Title = "Import samples from Heresy song";
		Width = 520;
		Height = 460;
		MinWidth = 360;
		MinHeight = 280;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		TextBlock sourceLabel =
			new()
			{
				Text =
					$"Choose samples to import from {System.IO.Path.GetFileName(source.Path)}:",
				TextWrapping = Avalonia.Media.TextWrapping.Wrap,
			};

		StackPanel choices =
			new()
			{
				Spacing = 4,
			};
		foreach (SampleDefinition sample in source.Samples)
		{
			CheckBox checkBox =
				new()
				{
					Content = $"{sample.Name}  (Object {sample.Id.Value})",
					IsChecked = true,
				};
			_choices.Add((sample, checkBox));
			choices.Children.Add(checkBox);
		}

		ScrollViewer scroll =
			new()
			{
				Content = choices,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			};

		Button selectAll = new() { Content = "Select _all" };
		selectAll.Click += (_, _) =>
		{
			foreach (var choice in _choices)
				choice.CheckBox.IsChecked = true;
		};

		Button selectNone = new() { Content = "Select n_one" };
		selectNone.Click += (_, _) =>
		{
			foreach (var choice in _choices)
				choice.CheckBox.IsChecked = false;
		};

		Button cancel = new() { Content = "Ca_ncel", MinWidth = 84 };
		cancel.Click += (_, _) => Close(null);

		Button import = new() { Content = "_Import selected", MinWidth = 112 };
		import.Click += (_, _) =>
		{
			ObjectId[] selected =
				_choices
					.Where(choice => choice.CheckBox.IsChecked == true)
					.Select(choice => choice.Sample.Id)
					.ToArray();
			Close(selected);
		};

		DialogActionLayout.ConfigureButtons(import, cancel);

		StackPanel selectionActions =
			new()
			{
				Orientation = Orientation.Horizontal,
				Spacing = 6,
			};
		selectionActions.Children.Add(selectAll);
		selectionActions.Children.Add(selectNone);

		StackPanel dialogActions = DialogActionLayout.CreateButtons(policy, 8,
			(import, DialogActionRole.Accept), (cancel, DialogActionRole.Cancel));
		dialogActions.VerticalAlignment = VerticalAlignment.Bottom;

		Grid root = new()
			{
				Margin = new Thickness(14),
				RowDefinitions =
				new RowDefinitions("Auto,Auto,*,Auto"),
				RowSpacing = 10,
			};
		Grid.SetRow(sourceLabel, 0);
		Grid.SetRow(selectionActions, 1);
		Grid.SetRow(scroll, 2);
		Grid.SetRow(dialogActions, 3);
		root.Children.Add(sourceLabel);
		root.Children.Add(selectionActions);
		root.Children.Add(scroll);
		root.Children.Add(dialogActions);

		Content = root;
	}
}
