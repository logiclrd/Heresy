using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Shared Common Item Dialog ABI and apartment/lifetime helpers.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsCommonItemDialog
{
	internal const int Cancelled = unchecked((int)0x800704c7);
	internal const uint NoChangeDirectory = 0x8;
	internal const uint ForceFileSystem = 0x40;
	internal const uint AllowMultiSelect = 0x200;
	internal const uint PathMustExist = 0x800;
	internal const uint FileMustExist = 0x1000;
	private const uint FileSystemPath = 0x80058000;
	internal static readonly Guid ShellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

	internal static Task<T> RunOnStaAsync<T>(string name, Func<T> work)
	{
		var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
		Thread thread = new(() =>
		{
			try { completion.SetResult(work()); }
			catch (Exception error) { completion.SetException(error); }
		}) { IsBackground = true, Name = name };
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return completion.Task;
	}

	internal static string ItemPath(IShellItem item)
	{
		item.GetDisplayName(FileSystemPath, out IntPtr text);
		try
		{
			return Marshal.PtrToStringUni(text)
				?? throw new InvalidOperationException("The selected item has no local filesystem path.");
		}
		finally { Marshal.FreeCoTaskMem(text); }
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	internal readonly struct FilterSpec(string name, string pattern)
	{
		[MarshalAs(UnmanagedType.LPWStr)] public readonly string Name = name;
		[MarshalAs(UnmanagedType.LPWStr)] public readonly string Pattern = pattern;
	}

	// IFileDialog includes IModalWindow::Show as its first slot. Only
	// the base IFileDialog interface is needed on CLSID_FileSaveDialog;
	// keep every slot in native order, including unused methods.
	[ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IFileDialog
	{
		[PreserveSig] int Show(IntPtr owner);
		void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] filters);
		void SetFileTypeIndex(uint index);
		void GetFileTypeIndex(out uint index);
		void Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents events, out uint cookie);
		void Unadvise(uint cookie);
		void SetOptions(uint options);
		void GetOptions(out uint options);
		void SetDefaultFolder(IShellItem folder);
		void SetFolder(IShellItem folder);
		void GetFolder(out IShellItem folder);
		void GetCurrentSelection(out IShellItem item);
		void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
		void GetFileName(out IntPtr name);
		void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
		void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
		void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
		void GetResult(out IShellItem item);
		void AddPlace(IShellItem item, uint alignment);
		void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
		void Close(int hr);
		void SetClientGuid(ref Guid guid);
		void ClearClientData();
		void SetFilter(IntPtr filter);
	}

	[ComImport, Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IFileDialogEvents
	{
		[PreserveSig] int OnFileOk(IFileDialog dialog);
		[PreserveSig] int OnFolderChanging(IFileDialog dialog, IShellItem folder);
		[PreserveSig] int OnFolderChange(IFileDialog dialog);
		[PreserveSig] int OnSelectionChange(IFileDialog dialog);
		[PreserveSig] int OnShareViolation(IFileDialog dialog, IShellItem item, out uint response);
		[PreserveSig] int OnTypeChange(IFileDialog dialog);
		[PreserveSig] int OnOverwrite(IFileDialog dialog, IShellItem item, out NativeSaveOverwriteResponse response);
	}

	[ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IShellItem
	{
		void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
		void GetParent(out IShellItem parent);
		void GetDisplayName(uint nameType, out IntPtr name);
		void GetAttributes(uint mask, out uint attributes);
		void Compare(IShellItem other, uint hint, out int order);
	}

	[ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IOleWindow
	{
		[PreserveSig] int GetWindow(out IntPtr hwnd);
		[PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	internal static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext,
		ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);


	// Classic ComImport interfaces explicitly repeat the inherited slots.
	// IFileOpenDialog adds GetResults and GetSelectedItems after SetFilter.
	[ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IFileOpenDialog
	{
		[PreserveSig] int Show(IntPtr owner);
		void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] filters);
		void SetFileTypeIndex(uint index);
		void GetFileTypeIndex(out uint index);
		void Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents events, out uint cookie);
		void Unadvise(uint cookie);
		void SetOptions(uint options);
		void GetOptions(out uint options);
		void SetDefaultFolder(IShellItem folder);
		void SetFolder(IShellItem folder);
		void GetFolder(out IShellItem folder);
		void GetCurrentSelection(out IShellItem item);
		void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
		void GetFileName(out IntPtr name);
		void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
		void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
		void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
		void GetResult(out IShellItem item);
		void AddPlace(IShellItem item, uint alignment);
		void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
		void Close(int hr);
		void SetClientGuid(ref Guid guid);
		void ClearClientData();
		void SetFilter(IntPtr filter);
		void GetResults(out IShellItemArray items);
		void GetSelectedItems(out IShellItemArray items);
	}

	[ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IShellItemArray
	{
		void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
		void GetPropertyStore(int flags, ref Guid iid, out IntPtr result);
		void GetPropertyDescriptionList(IntPtr key, ref Guid iid, out IntPtr result);
		void GetAttributes(uint flags, uint mask, out uint attributes);
		void GetCount(out uint count);
		void GetItemAt(uint index, out IShellItem item);
		void EnumItems(out IntPtr enumerator);
	}

	[ComImport, Guid("E6FDD21A-163F-4975-9C8C-A69F1BA37034"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	internal interface IFileDialogCustomize
	{
		void EnableOpenDropDown(uint control);
		void AddMenu(uint control, [MarshalAs(UnmanagedType.LPWStr)] string label);
		void AddPushButton(uint control, [MarshalAs(UnmanagedType.LPWStr)] string label);
		void AddComboBox(uint control);
		void AddRadioButtonList(uint control);
		void AddCheckButton(uint control, [MarshalAs(UnmanagedType.LPWStr)] string label, [MarshalAs(UnmanagedType.Bool)] bool check);
		void AddEditBox(uint control, [MarshalAs(UnmanagedType.LPWStr)] string text);
		void AddSeparator(uint control);
		void AddText(uint control, [MarshalAs(UnmanagedType.LPWStr)] string text);
		void SetControlLabel(uint control, [MarshalAs(UnmanagedType.LPWStr)] string label);
		void GetControlState(uint control, out uint state);
		void SetControlState(uint control, uint state);
		void GetEditBoxText(uint control, out IntPtr text);
		void SetEditBoxText(uint control, [MarshalAs(UnmanagedType.LPWStr)] string text);
		void GetCheckButtonState(uint control, [MarshalAs(UnmanagedType.Bool)] out bool check);
		void SetCheckButtonState(uint control, [MarshalAs(UnmanagedType.Bool)] bool check);
		void AddControlItem(uint control, uint item, [MarshalAs(UnmanagedType.LPWStr)] string label);
		void RemoveControlItem(uint control, uint item);
		void RemoveAllControlItems(uint control);
		void GetControlItemState(uint control, uint item, out uint state);
		void SetControlItemState(uint control, uint item, uint state);
		void GetSelectedControlItem(uint control, out uint item);
		void SetSelectedControlItem(uint control, uint item);
		void StartVisualGroup(uint control, [MarshalAs(UnmanagedType.LPWStr)] string label);
		void EndVisualGroup();
		void MakeProminent(uint control);
		void SetControlItemText(uint control, uint item, [MarshalAs(UnmanagedType.LPWStr)] string label);
	}
}
