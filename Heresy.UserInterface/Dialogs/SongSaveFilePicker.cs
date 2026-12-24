using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Platform.Storage;

using Heresy.Core.Persistence;
using Heresy.UserInterface.Midi;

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

	// The two serialization variants have the same filename extension but
	// distinct media-type parameters. KDE compares glob and MIME lists, not
	// labels, when selecting the default. Avalonia 12.1.5 drops MIME types
	// when portal filters also contain globs (AvaloniaUI/Avalonia#23205).
	private static readonly FilePickerFileType Relative = new(RelativeName)
	{
		Patterns = new[] { "*.hm.json" },
		MimeTypes = new[] { "application/heresy+json;assetPathMode=relative" },
	};

	private static readonly FilePickerFileType Absolute = new(AbsoluteName)
	{
		Patterns = new[] { "*.hm.json" },
		MimeTypes = new[] { "application/heresy+json;assetPathMode=absolute" },
	};

	internal static FilePickerSaveOptions CreateOptions(string? currentPath, JsonAssetPathMode? currentMode)
	{
		bool json = currentPath is not null && SongDocumentStorage.IsJsonPath(currentPath);
		FilePickerFileType preferred = !json ? Package
			: currentMode == JsonAssetPathMode.Absolute ? Absolute : Relative;
		string extension = json ? "hm.json" : "hm";
		FilePickerFileType[] choices = [Package, Relative, Absolute];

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

	/// <summary>AppKit adds the final extension when configuring the save
	/// panel's content type. Avalonia's macOS adapter reduces *.hm.json to
	/// json, so retain the .hm component in the suggested JSON name.
	/// Do not supply DefaultExtension as an alternate selector: Avalonia
	/// otherwise considers both JSON filters default and chooses the last.</summary>
	internal static FilePickerSaveOptions CreateMacOptions(string? currentPath, JsonAssetPathMode? currentMode)
	{
		var options = CreateOptions(currentPath, currentMode);
		options.SuggestedFileName = Path.GetFileNameWithoutExtension(options.SuggestedFileName!);
		options.DefaultExtension = null;
		return options;
	}

	/// <summary>The custom AppKit sheet edits only the base name. The
	/// selected format supplies the full suffix at destination confirmation;
	/// never feed a compound suffix back into AppKit on format changes.</summary>
	internal static FilePickerSaveOptions CreateMacNativeOptions(string? currentPath, JsonAssetPathMode? currentMode)
	{
		var options = CreateOptions(currentPath, currentMode);
		options.SuggestedFileName = SongDocumentStorage.GetSongBaseName(currentPath);
		options.DefaultExtension = null;
		return options;
	}

	internal sealed record Selection(string Path, FilePickerFileType? SelectedFileType);

	internal static async Task<Selection?> PickAsync(Window owner, string? currentPath, JsonAssetPathMode? currentMode)
	{
		using var suspension = MidiPreviewWindowContext.Suspend(owner);
		var options = CreateOptions(currentPath, currentMode);
		if (OperatingSystem.IsWindows())
		{
			var handle = owner.TryGetPlatformHandle();
			if (handle is not null && handle.Handle != IntPtr.Zero
				&& string.Equals(handle.HandleDescriptor, "HWND", StringComparison.Ordinal))
			{
				var native = await WindowsNativeSaveDialog.ShowAsync(handle.Handle,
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

		if (OperatingSystem.IsMacOS())
		{
			var handle = owner.TryGetPlatformHandle();
			Console.Error.WriteLine($"macOS song picker: owner={owner.GetType().Name}, handle='{handle?.HandleDescriptor ?? "(none)"}', nonzero={handle is not null && handle.Handle != IntPtr.Zero}, current='{currentPath ?? "(untitled)"}'.");
			if (handle is not null && handle.Handle != IntPtr.Zero
				&& string.Equals(handle.HandleDescriptor, "NSWindow", StringComparison.Ordinal))
			{
				Console.Error.WriteLine("macOS song picker: using custom AppKit save sheet.");
				return await MacNativeFileDialog.ShowSaveAsync(owner, handle.Handle,
					CreateMacNativeOptions(currentPath, currentMode),
					currentPath is null ? null : Path.GetDirectoryName(currentPath));
			}

			Console.Error.WriteLine("macOS song picker: using portable Avalonia fallback (no usable NSWindow handle).");
			options = CreateMacOptions(currentPath, currentMode);
		}

		SaveFilePickerResult result = await owner.StorageProvider.SaveFilePickerWithResultAsync(options);
		if (result.File is null)
		{
			if (OperatingSystem.IsMacOS()) Console.Error.WriteLine("macOS song picker: portable picker cancelled.");
			return null;
		}
		string path = result.File.TryGetLocalPath()
			?? throw new InvalidOperationException("The selected destination does not expose a local filesystem path.");
		if (OperatingSystem.IsMacOS())
			Console.Error.WriteLine($"macOS song picker: portable returned path='{path}', filter='{result.SelectedFileType?.Name ?? "(unreported)"}'.");
		// A portable provider may also return the bare name. Never
		// reuse an overwrite approval for a different, corrected leaf.
		int typeIndex = result.SelectedFileType?.Name switch
		{
			PackageName => 1,
			RelativeName => 2,
			AbsoluteName => 3,
			_ => 0,
		};
		if (typeIndex != 0
			&& NativeSaveDialogSession.CorrectedPath(path, typeIndex, FileNameForTypeChange) is string corrected)
		{
			var observed = SaveDestinationObservation.Capture(corrected);
			if (observed.Exists && !await MessageBox.AskYesNo(owner,
				$"The file already exists:\n\n{corrected}\n\nDo you want to replace it?",
				"Replace existing file?"))
				return null;
			if (SaveDestinationObservation.Capture(corrected) != observed)
				throw new IOException("The corrected save destination changed during confirmation. Please retry.");
			path = corrected;
		}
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

	/// <summary>Return a proposed complete filename only if the selected
	/// format requires a change. Preserve case for already valid names.
	/// The caller must obtain approval for the proposal before saving.</summary>
	internal static string? RequiredFileNameCorrection(string name, int typeIndex)
	{
		string corrected = FileNameForTypeChange(name, typeIndex);
		return string.Equals(name, corrected, StringComparison.OrdinalIgnoreCase) ? null : corrected;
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
