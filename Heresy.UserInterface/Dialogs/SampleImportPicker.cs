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
/// successful audio selection in any workspace.</summary>
internal static class SampleImportPicker
{
	// Derive the combined filter from the individual supported types,
	// so adding an audio or song extension cannot leave it out of sync.
	// Present filters in order of specificity; independently suggest
	// the combined filter as the initial selection.
	internal static FilePickerOpenOptions CreateOptions(FilePickerFileType audio, FilePickerFileType song)
	{
		var allSupported = new FilePickerFileType("All supported")
		{
			Patterns = (audio.Patterns ?? Array.Empty<string>())
				.Concat(song.Patterns ?? Array.Empty<string>())
				.Distinct(StringComparer.Ordinal).ToArray(),
		};
		return new FilePickerOpenOptions
		{
			Title = "Import samples",
			AllowMultiple = true,
			FileTypeFilter = new[] { audio, song, allSupported, FilePickerFileTypes.All },
			SuggestedFileType = allSupported,
		};
	}

	internal static async Task<SampleImportSelection?> PickAsync(Window owner,
		FilePickerOpenOptions options)
	{
		var files = await owner.StorageProvider.OpenFilePickerAsync(options);
		string[] paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
		if (files.Count != 0 && paths.Length == 0)
			throw new InvalidOperationException("The selected files do not expose local filesystem paths.");
		var mode = await ChooseModeAsync(paths,
			() => new SampleImportModeDialog().ShowDialog<SampleImportMode?>(owner));
		return mode is SampleImportMode selected ? new(paths, selected) : null;
	}

	internal static async Task<SampleImportMode?> ChooseModeAsync(IReadOnlyList<string?> paths, Func<Task<SampleImportMode?>> ask)
	{
		if (paths.Count == 0)
			return null;
		if (!paths.Any(path => path is not null
			&& !SongDocumentStorage.IsJsonPath(path) && !SongDocumentStorage.IsPackagePath(path)))
			return SampleImportMode.Copy;
		return await ask();
	}
}
