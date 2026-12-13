using System;

using Avalonia.Platform.Storage;

using Heresy.Core.Persistence;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Keep filename and filter selection separate from persistence.
/// A provider's returned filter name, not its glob, identifies JSON mode.</summary>
internal static class SongSaveFilePicker
{
	internal const string PackageName = "Heresy module";
	internal const string RelativeName = "Heresy JSON (relative paths)";
	internal const string AbsoluteName = "Heresy JSON (absolute paths)";

	private static readonly FilePickerFileType Package = new(PackageName)
	{
		Patterns = new[] { "*.hm" },
	};

	private static readonly FilePickerFileType Relative = new(RelativeName)
	{
		Patterns = new[] { "*.hm.json" },
	};

	private static readonly FilePickerFileType Absolute = new(AbsoluteName)
	{
		Patterns = new[] { "*.hm.json" },
	};

	internal static FilePickerSaveOptions CreateOptions(string? currentPath, JsonAssetPathMode? currentMode)
	{
		bool json = currentPath is not null && SongDocumentStorage.IsJsonPath(currentPath);
		FilePickerFileType preferred = !json ? Package
			: currentMode == JsonAssetPathMode.Absolute ? Absolute : Relative;
		string extension = json ? "hm.json" : "hm";

		// Put the preferred type first as well as explicitly requesting it:
		// some native dialogs initialize to the first filter before applying
		// the suggestion, potentially rewriting a compound filename suffix.
		FilePickerFileType[] choices = preferred == Absolute ? new[] { Absolute, Package, Relative }
			: preferred == Relative ? new[] { Relative, Package, Absolute }
			: new[] { Package, Relative, Absolute };

		return new FilePickerSaveOptions
		{
			Title = "Save Heresy song",
			SuggestedFileName = SongDocumentStorage.GetSongBaseName(currentPath) + "." + extension,
			DefaultExtension = extension,
			SuggestedFileType = preferred,
			FileTypeChoices = choices,
			ShowOverwritePrompt = true,
		};
	}

	/// <summary>Validate the actual path returned by the picker. An unknown
	/// filter with a JSON destination requires an explicit mode choice.
	/// Never silently rewrite a path after the native overwrite prompt.</summary>
	internal static JsonAssetPathMode? GetSelectedJsonMode(string path, FilePickerFileType? selected)
	{
		bool json = SongDocumentStorage.IsJsonPath(path);
		bool package = SongDocumentStorage.IsPackagePath(path);
		if (!json && !package)
			throw new InvalidOperationException("Heresy songs must use the .hm or .hm.json extension.");

		JsonAssetPathMode? mode = selected?.Name switch
		{
			RelativeName => JsonAssetPathMode.Relative,
			AbsoluteName => JsonAssetPathMode.Absolute,
			_ => null,
		};

		if (package && mode is not null || json && selected?.Name == PackageName)
			throw new InvalidOperationException("The selected file type does not match the filename. "
				+ "Please use .hm for a Heresy module or .hm.json for Heresy JSON.");

		return json ? mode : null;
	}
}
