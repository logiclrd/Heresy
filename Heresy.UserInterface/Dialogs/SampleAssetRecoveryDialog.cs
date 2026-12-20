using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using Heresy.Core.Persistence;

namespace Heresy.UserInterface.Dialogs;

public enum SampleAssetRecoveryChoice
{
	Cancel,
	ChooseFile,
	SearchFolder,
}

/// <summary>
/// One unresolved asset at a time. No replacement is accepted by this dialog:
/// the loader validates bytes, manifest hash and decoder before continuing.
/// </summary>
public sealed class SampleAssetRecoveryDialog : Window
{
	public SampleAssetRecoveryDialog(SampleAssetRecoveryRequest request)
	: this(request, DialogActionPolicy.Current)
	{ }

	internal SampleAssetRecoveryDialog(SampleAssetRecoveryRequest request, DialogActionOrder policy)
	{
		ArgumentNullException.ThrowIfNull(request);
		Title = "Locate missing sample asset";
		Width = 650;
		Height = 310;
		MinWidth = 480;
		CanResize = true;
		WindowStartupLocation = WindowStartupLocation.CenterOwner;

		Button chooseFile = new() { Content = "Choose _File...", MinWidth = 115 };
		chooseFile.Click += (_, _) => Close(SampleAssetRecoveryChoice.ChooseFile);
		Button searchFolder = new() { Content = "_Search Folder...", MinWidth = 125 };
		searchFolder.Click += (_, _) => Close(SampleAssetRecoveryChoice.SearchFolder);
		Button cancel = new() { Content = "Ca_ncel", MinWidth = 90, IsCancel = true };
		cancel.Click += (_, _) => Close(SampleAssetRecoveryChoice.Cancel);
		// Neither lookup method is intrinsically the default. Initial
		// Enter takes the safe focused action, not a global default.
		Opened += (_, _) => cancel.Focus();

		StackPanel buttons = DialogActionLayout.CreateButtons(policy, 8,
			(chooseFile, DialogActionRole.Alternate), (searchFolder, DialogActionRole.Alternate), (cancel, DialogActionRole.Cancel));

		StackPanel details = new() { Spacing = 9 };
		details.Children.Add(new TextBlock
		{
			Text = $"Sample: {request.SampleName} ({request.SampleId})",
			TextWrapping = TextWrapping.Wrap,
		});
		details.Children.Add(new TextBlock
		{
			Text = request.IsLinked
				? $"Original linked file: {request.OriginalFullPath}"
				: $"Original location: {request.OriginalFullPath}",
			TextWrapping = TextWrapping.Wrap,
		});
		details.Children.Add(new TextBlock
		{
			Text = $"Problem: {request.FailureMessage}",
			TextWrapping = TextWrapping.Wrap,
		});
		details.Children.Add(new TextBlock
		{
			Text = "Choose the original encoded audio file or search a folder for the same filename and SHA-256. The replacement must decode successfully. "
				+ (request.IsLinked ? "The replacement remains an external linked file. " : "")
				+ "Cancel keeps your current song unchanged.",
			TextWrapping = TextWrapping.Wrap,
		});

		Content = DialogActionLayout.Create(
			new ScrollViewer { Content = details },
			buttons,
			new Thickness(18));
	}
}
