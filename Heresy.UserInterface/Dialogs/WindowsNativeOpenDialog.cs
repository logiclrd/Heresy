using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using static Heresy.UserInterface.Dialogs.WindowsCommonItemDialog;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Windows file selection with an explicit audio-import action.
/// No song state is accessed on the dialog's STA thread.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNativeOpenDialog
{
	private static readonly Guid OpenDialogClass = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
	private const uint ImportActionControl = 100;

	internal static Task<NativeSampleImportSelection?> ShowAsync(IntPtr owner, NativeSampleImportOptions options)
		=> RunOnStaAsync("Heresy native import dialog", () => WithDialog(owner, options, show: true));

	// Exercise actual COM creation, filter configuration and customization
	// without displaying a window. Choice readback requires acceptance.
	internal static Task VerifyConfigurationForTestingAsync(NativeSampleImportOptions options)
		=> RunOnStaAsync("Heresy native import dialog test", () => WithDialog(IntPtr.Zero, options, show: false));

	private static NativeSampleImportSelection? WithDialog(IntPtr owner, NativeSampleImportOptions options, bool show)
	{
		if (show && owner == IntPtr.Zero)
			throw new ArgumentException("The native import dialog requires a parent HWND.", nameof(owner));
		Type type = Type.GetTypeFromCLSID(OpenDialogClass, throwOnError: true)!;
		object instance = Activator.CreateInstance(type)
			?? throw new InvalidOperationException("Cannot create the Windows file open dialog.");
		try
		{
			var dialog = (IFileDialog)instance;
			var open = (IFileOpenDialog)instance;
			var customize = (IFileDialogCustomize)instance;
			dialog.GetOptions(out uint flags);
			uint required = ForceFileSystem | NoChangeDirectory | PathMustExist | FileMustExist;
			if (options.AllowMultiple) required |= AllowMultiSelect;
			else flags &= ~AllowMultiSelect;
			dialog.SetOptions(flags | required);
			dialog.GetOptions(out uint actualFlags);
			if ((actualFlags & required) != required)
				throw new InvalidOperationException("The Windows Open dialog did not configure the requested options.");
			dialog.SetTitle(options.Title);
			dialog.SetFileTypes((uint)options.Filters.Count,
				options.Filters.Select(filter => new FilterSpec(filter.Name, filter.Pattern)).ToArray());
			dialog.SetFileTypeIndex((uint)options.SuggestedTypeIndex);
			dialog.GetFileTypeIndex(out uint selectedIndex);
			if (selectedIndex != (uint)options.SuggestedTypeIndex)
				throw new InvalidOperationException("The Windows Open dialog did not configure the requested file type.");

			// The first item determines the main button action. Do not
			// SetSelectedControlItem on a split button (radio/combo only).
			customize.EnableOpenDropDown(ImportActionControl);
			foreach (var action in SampleImportPicker.NativeActions)
				customize.AddControlItem(ImportActionControl, action.Id, action.Label);
			if (!show)
			{
				foreach (var action in SampleImportPicker.NativeActions)
				{
					customize.GetControlItemState(ImportActionControl, action.Id, out uint state);
					if ((state & 3) != 3)
						throw new InvalidOperationException("The native import action is not enabled and visible.");
				}
				return null;
			}

			int hr = dialog.Show(owner);
			if (hr == Cancelled)
				return null;
			Marshal.ThrowExceptionForHR(hr);
			open.GetResults(out IShellItemArray items);
			string[] paths;
			try
			{
				items.GetCount(out uint count);
				if (count == 0)
					throw new InvalidOperationException("The native Open dialog returned no files.");
				paths = new string[checked((int)count)];
				for (uint i = 0; i < count; i++)
				{
					items.GetItemAt(i, out IShellItem item);
					try { paths[i] = ItemPath(item); }
					finally { Marshal.ReleaseComObject(item); }
				}
			}
			finally { Marshal.ReleaseComObject(items); }

			// The documented readback for an Open-button drop-down is
			// after Show. Keep valid paths if an implementation cannot
			// report the action; the UI then asks explicitly.
			uint? selectedAction = null;
			try
			{
				customize.GetSelectedControlItem(ImportActionControl, out uint action);
				selectedAction = action;
			}
			catch (COMException error)
			{
				Console.Error.WriteLine($"Native import action readback failed: {error.Message}");
			}
			var mode = SampleImportPicker.ModeForNativeAction(selectedAction);
			Console.Error.WriteLine($"Native import dialog: {paths.Length} file(s), action={selectedAction}, mode={mode}.");
			return new(paths, mode);
		}
		finally { Marshal.ReleaseComObject(instance); }
	}
}
