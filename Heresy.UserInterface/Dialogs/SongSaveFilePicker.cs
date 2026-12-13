using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia.Controls;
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

	// KFileFilter equality ignores its label. Add a redundant subset of
	// the normal glob on Linux: the union matches exactly the same files,
	// but KDE can distinguish the two filters when selecting a default.
	// Keep the canonical glob first for automatic suffix selection.
	private static readonly FilePickerFileType LinuxAbsolute = new(AbsoluteName)
	{
		Patterns = new[] { "*.hm.json", "?*.hm.json" },
	};

	internal static FilePickerSaveOptions CreateOptions(string? currentPath, JsonAssetPathMode? currentMode,
		bool distinguishLinuxFilters = false)
	{
		bool json = currentPath is not null && SongDocumentStorage.IsJsonPath(currentPath);
		FilePickerFileType absolute = distinguishLinuxFilters ? LinuxAbsolute : Absolute;
		FilePickerFileType preferred = !json ? Package
			: currentMode == JsonAssetPathMode.Absolute ? absolute : Relative;
		string extension = json ? "hm.json" : "hm";
		FilePickerFileType[] choices = [Package, Relative, absolute];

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

	internal sealed record Selection(string Path, FilePickerFileType? SelectedFileType);

	internal static async Task<Selection?> PickAsync(Window owner, string? currentPath, JsonAssetPathMode? currentMode)
	{
		var options = CreateOptions(currentPath, currentMode, OperatingSystem.IsLinux());
		if (OperatingSystem.IsWindows())
		{
			var handle = owner.TryGetPlatformHandle();
			if (handle is not null && handle.Handle != IntPtr.Zero
				&& string.Equals(handle.HandleDescriptor, "HWND", StringComparison.Ordinal))
			{
				var native = WindowsNativeSaveDialog.Show(handle.Handle,
					CreateWindowsOptions(currentPath, currentMode),
					path => new NativeSaveDestinationDecision(File.Exists(path)));
				if (native is null)
					return null; // Native cancellation is final.
				int index = native.FileTypeIndex;
				var filters = options.FileTypeChoices!;
				if (index < 1 || index > filters.Count)
					throw new InvalidOperationException("The native dialog returned an invalid file type index.");
				return new(native.Path, filters[index - 1]);
			}
		}

		SaveFilePickerResult result = await owner.StorageProvider.SaveFilePickerWithResultAsync(options);
		if (result.File is null)
			return null;
		string path = result.File.TryGetLocalPath()
			?? throw new InvalidOperationException("The selected destination does not expose a local filesystem path.");
		return new(path, result.SelectedFileType);
	}

	[SupportedOSPlatform("windows")]
	internal static WindowsNativeSaveDialog.Options CreateWindowsOptions(string? currentPath, JsonAssetPathMode? currentMode)
	{
		var options = CreateOptions(currentPath, currentMode);
		var filters = options.FileTypeChoices!;
		int selected = Array.IndexOf(filters.ToArray(), options.SuggestedFileType!) + 1;
		return new WindowsNativeSaveDialog.Options(options.Title!,
			currentPath is null ? null : Path.GetDirectoryName(currentPath),
			options.SuggestedFileName!,
			filters.Select(type => new WindowsNativeSaveDialog.TypeChoice(type.Name,
				type.Patterns![0], type == Package ? "hm" : "hm.json")).ToArray(),
			selected, FileNameForTypeChange: FileNameForTypeChange);
	}

	/// <summary>Change the entire Heresy suffix, not just the final dot
	/// component. Other dots are part of the user's logical basename.</summary>
	internal static string FileNameForTypeChange(string name, int newTypeIndex)
	{
		string suffix = newTypeIndex switch
		{
			1 => ".hm",
			2 or 3 => ".hm.json",
			_ => throw new ArgumentOutOfRangeException(nameof(newTypeIndex)),
		};
		if (string.IsNullOrWhiteSpace(name))
			return name;
		if (SongDocumentStorage.IsJsonPath(name))
			name = name[..^".hm.json".Length];
		else if (SongDocumentStorage.IsPackagePath(name))
			name = name[..^".hm".Length];
		return name + suffix;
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
