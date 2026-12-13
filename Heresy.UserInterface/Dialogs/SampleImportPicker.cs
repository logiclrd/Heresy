using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Platform.Storage;

using Heresy.Core.Persistence;
using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

internal sealed record SampleImportSelection(IReadOnlyList<string> Paths, SampleImportMode Mode);

/// <summary>Common selection boundary. Native adapters can supply a mode
/// directly in future slices; the portable provider asks only after a
/// successful eligible audio selection.</summary>
internal static class SampleImportPicker
{
	internal static async Task<SampleImportSelection?> PickAsync(Window owner,
		SampleImportContext context, FilePickerOpenOptions options)
	{
		var files = await owner.StorageProvider.OpenFilePickerAsync(options);
		string[] paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
		if (files.Count != 0 && paths.Length == 0)
			throw new InvalidOperationException("The selected files do not expose local filesystem paths.");
		var mode = await ChooseModeAsync(context.CanLink, paths,
			() => new SampleImportModeDialog().ShowDialog<SampleImportMode?>(owner));
		return mode is SampleImportMode selected ? new(paths, selected) : null;
	}

	internal static async Task<SampleImportMode?> ChooseModeAsync(bool canLink,
		IReadOnlyList<string?> paths, Func<Task<SampleImportMode?>> ask)
	{
		if (paths.Count == 0)
			return null;
		if (!canLink || !paths.Any(path => path is not null
			&& !SongDocumentStorage.IsJsonPath(path) && !SongDocumentStorage.IsPackagePath(path)))
			return SampleImportMode.Copy;
		return await ask();
	}
}
