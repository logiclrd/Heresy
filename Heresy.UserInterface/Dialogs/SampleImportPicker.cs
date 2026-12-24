using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Platform.Storage;

using Tmds.DBus.Protocol;

using Heresy.Core.Persistence;
using Heresy.UserInterface.Documents;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

internal sealed record SampleImportSelection(IReadOnlyList<string> Paths, SampleImportMode Mode);

// A native success may contain valid paths but no trustworthy action.
// Null selection, in contrast, means the user cancelled.
internal sealed record NativeSampleImportSelection(IReadOnlyList<string> Paths, SampleImportMode? Mode);
internal sealed record NativeSampleImportFilter(string Name, string Pattern);
internal sealed record NativeSampleImportOptions(string Title, bool AllowMultiple,
	IReadOnlyList<NativeSampleImportFilter> Filters, int SuggestedTypeIndex);

/// <summary>Common selection boundary. Native adapters can supply an
/// explicit mode; the portable provider asks only after a successful
/// audio selection in any workspace.</summary>
internal static class SampleImportPicker
{
	// One supported audio filter for Import, asset recovery and Relink.
	// AIFF-C is decoded by the same core path as AIFF, including files
	// bearing its conventional .aifc extension.
	internal static FilePickerFileType AudioFileType { get; } = new("Audio sample")
	{
		Patterns = new[] { "*.wav", "*.flac", "*.mp3", "*.ogg", "*.aif", "*.aiff", "*.aifc" },
	};

	internal static IReadOnlyList<(uint Id, string Label, SampleImportMode Mode)> NativeActions { get; } =
		Array.AsReadOnly(new (uint, string, SampleImportMode)[]
		{
			(1, "Add As Copy", SampleImportMode.Copy),
			(2, "Add As Link", SampleImportMode.Link),
		});

	internal static SampleImportMode? ModeForNativeAction(uint? id)
	{
		foreach (var action in NativeActions)
			if (action.Id == id) return action.Mode;
		return null;
	}

	internal static NativeSampleImportOptions CreateNativeOptions(FilePickerOpenOptions options)
	{
		var choices = options.FileTypeFilter ?? new[] { FilePickerFileTypes.All };
		int selected = Array.IndexOf(choices.ToArray(), options.SuggestedFileType!) + 1;
		return new(options.Title ?? "Import samples", options.AllowMultiple,
			choices.Select(choice => new NativeSampleImportFilter(choice.Name,
				choice.Patterns is { Count: > 0 } patterns ? string.Join(";", patterns) : "*.*")).ToArray(),
			selected > 0 ? selected : 1);
	}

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
		using var suspension = MidiPreviewWindowContext.Suspend(owner);
		Func<Task<NativeSampleImportSelection?>>? native = null;
		if (OperatingSystem.IsWindows())
		{
			var handle = owner.TryGetPlatformHandle();
			if (handle is not null && handle.Handle != IntPtr.Zero
				&& string.Equals(handle.HandleDescriptor, "HWND", StringComparison.Ordinal))
			{
				var nativeOptions = CreateNativeOptions(options);
				native = () =>
				{
					// The delegate executes later, outside the platform guard
					// that established it. Guard the actual interop call too.
					if (!OperatingSystem.IsWindows())
						throw new PlatformNotSupportedException("The native import dialog is Windows-only.");
					return WindowsNativeOpenDialog.ShowAsync(handle.Handle, nativeOptions);
				};
			}
		}
		else if (OperatingSystem.IsLinux() && LinuxPortalParentLease.CanAcquire(owner))
		{
			native = () => PickLinuxAsync(owner, options);
		}
		else if (OperatingSystem.IsMacOS())
		{
			var handle = owner.TryGetPlatformHandle();
			if (handle is not null && handle.Handle != IntPtr.Zero
				&& string.Equals(handle.HandleDescriptor, "NSWindow", StringComparison.Ordinal))
			{
				var nativeOptions = CreateNativeOptions(options);
				native = () =>
				{
					if (!OperatingSystem.IsMacOS())
						throw new PlatformNotSupportedException("The native import dialog is macOS-only.");
					return MacNativeFileDialog.ShowAsync(owner, handle.Handle, nativeOptions,
						options.SuggestedStartLocation?.TryGetLocalPath());
				};
			}
		}
		return await PickWithFallbackAsync(native, async () =>
		{
			var files = await owner.StorageProvider.OpenFilePickerAsync(options);
			string[] paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
			if (files.Count != 0 && paths.Length == 0)
				throw new InvalidOperationException("The selected files do not expose local filesystem paths.");
			return paths;
		}, () => new SampleImportModeDialog().ShowAuditionDialog<SampleImportMode?>(owner));
	}

	private static async Task<NativeSampleImportSelection?> PickLinuxAsync(Window owner, FilePickerOpenOptions options)
	{
		using var closed = new CancellationTokenSource();
		void OwnerClosed(object? sender, EventArgs args) => closed.Cancel();
		owner.Closed += OwnerClosed;
		try
		{
			return await LinuxPortalParentLease.UseAsync(
				() => LinuxPortalParentLease.AcquireAsync(owner, closed.Token),
				parent => LinuxPortalOpenDialog.ShowAsync(parent, options, closed.Token),
				closed.Token);
		}
		catch (Exception) when (closed.IsCancellationRequested)
		{
			// A closed owner must not cause a second picker to open,
			// even if export/transport fails concurrently with closure.
			return null;
		}
		finally { owner.Closed -= OwnerClosed; }
	}

	internal static async Task<SampleImportSelection?> PickWithFallbackAsync(
		Func<Task<NativeSampleImportSelection?>>? native,
		Func<Task<IReadOnlyList<string>>> portable,
		Func<Task<SampleImportMode?>> ask)
	{
		if (native is not null)
		{
			NativeSampleImportSelection? selection = null;
			bool nativeFailed = false;
			try
			{
				selection = await native();
				if (selection is { Paths.Count: 0 })
					throw new InvalidOperationException("The native import picker returned an empty success.");
			}
			catch (Exception error) when (error is COMException or InvalidCastException
				or InvalidOperationException or NotSupportedException or TypeLoadException
				or DBusExceptionBase or TimeoutException or System.IO.IOException
				or System.Net.Sockets.SocketException or DllNotFoundException or EntryPointNotFoundException)
			{
				nativeFailed = true;
				Console.Error.WriteLine($"Native import picker unavailable: {error}");
			}
			if (!nativeFailed)
			{
				if (selection is null)
					return null; // Native cancellation never opens another picker.
				// A known action applies only to audio; song-only import
				// always copies, including when the alternate action is chosen.
				var mode = await ChooseModeAsync(selection.Paths,
					() => selection.Mode is SampleImportMode.Copy or SampleImportMode.Link
						? Task.FromResult(selection.Mode) : ask());
				return mode is SampleImportMode selected ? new(selection.Paths, selected) : null;
			}
		}
		var paths = await portable();
		var fallbackMode = await ChooseModeAsync(paths, ask);
		return fallbackMode is SampleImportMode fallback ? new(paths, fallback) : null;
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
