using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Small Objective-C ABI boundary for the AppKit import sheet.
/// All object ownership and callback lifetime policy lives in the caller.</summary>
[SupportedOSPlatform("macos")]
internal static class MacOpenPanelInterop
{
	private const string ObjC = "/usr/lib/libobjc.A.dylib";
	private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";

	[StructLayout(LayoutKind.Sequential)]
	internal readonly struct Rect(double x, double y, double width, double height)
	{
		internal readonly double X = x, Y = y, Width = width, Height = height;
	}

	// Apple Blocks ABI: a plain captured integer token, no copy/dispose
	// helpers. The descriptor and its signature live for the process.
	[StructLayout(LayoutKind.Sequential)]
	internal struct BlockLiteral
	{
		internal nint Isa;
		internal int Flags, Reserved;
		internal nint Invoke, Descriptor, Token;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BlockDescriptor
	{
		internal nuint Reserved, Size;
		internal nint Signature, Layout;
	}

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void BlockInvoke(nint block, nint response);
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void ActionInvoke(nint self, nint selector, nint sender);
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate byte EnableInvoke(nint self, nint selector, nint panel, nint url);
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint FilenameInvoke(nint self, nint selector, nint panel, nint filename, byte confirmed);

	[DllImport(ObjC)]
	internal static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
	[DllImport(ObjC)]
	internal static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
	[DllImport(ObjC)]
	internal static extern nint objc_allocateClassPair(nint superclass,
		[MarshalAs(UnmanagedType.LPUTF8Str)] string name, nuint extraBytes);
	[DllImport(ObjC)]
	internal static extern void objc_registerClassPair(nint cls);
	[DllImport(ObjC)]
	internal static extern void objc_disposeClassPair(nint cls);
	[DllImport(ObjC)]
	internal static extern nint objc_getProtocol([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
	[DllImport(ObjC)]
	internal static extern byte class_addProtocol(nint cls, nint protocol);
	[DllImport(ObjC)]
	internal static extern byte class_addMethod(nint cls, nint selector, nint implementation,
		[MarshalAs(UnmanagedType.LPUTF8Str)] string types);

	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern nint Msg(nint target, nint selector);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern nint MsgArg(nint target, nint selector, nint argument);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern nint MsgUtf8(nint target, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern nint MsgRect(nint target, nint selector, Rect rect);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern nint MsgPopup(nint target, nint selector, Rect rect, byte pullsDown);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern void VoidMsg(nint target, nint selector);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern void VoidArg(nint target, nint selector, nint argument);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern void VoidBool(nint target, nint selector, byte argument);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern void VoidRect(nint target, nint selector, Rect rect);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern void VoidTwo(nint target, nint selector, nint first, nint second);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern byte BoolMsg(nint target, nint selector);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern byte BoolArg(nint target, nint selector, nint argument);
	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern byte FileExists(nint target, nint selector, nint path, out byte isDirectory);
	[DllImport(SystemLibrary, EntryPoint = "_Block_copy")]
	private static extern nint CopyBlock(nint block);
	[DllImport(SystemLibrary, EntryPoint = "_Block_release")]
	internal static extern void ReleaseBlock(nint block);

	internal static nint Class(string name)
	{
		nint result = objc_getClass(name);
		return result != 0 ? result : throw new NotSupportedException($"AppKit class '{name}' is unavailable.");
	}

	internal static nint Sel(string name) => sel_registerName(name);
	internal static nint Get(nint target, string selector) => Msg(target, Sel(selector));
	internal static nint Get(nint target, string selector, nint argument) => MsgArg(target, Sel(selector), argument);
	internal static void Send(nint target, string selector) => VoidMsg(target, Sel(selector));
	internal static void Send(nint target, string selector, nint argument) => VoidArg(target, Sel(selector), argument);
	internal static void Send(nint target, string selector, bool argument) => VoidBool(target, Sel(selector), argument ? (byte)1 : (byte)0);
	internal static void Send(nint target, string selector, Rect rect) => VoidRect(target, Sel(selector), rect);
	internal static void Send(nint target, string selector, nint first, nint second) => VoidTwo(target, Sel(selector), first, second);
	internal static bool IsTrue(nint target, string selector) => BoolMsg(target, Sel(selector)) != 0;
	internal static bool Responds(nint target, string selector) => BoolArg(target, Sel("respondsToSelector:"), Sel(selector)) != 0;
	internal static bool MakeFirstResponder(nint window, nint responder)
		=> BoolArg(window, Sel("makeFirstResponder:"), responder) != 0;
	internal static nint ToNSString(string value) => MsgUtf8(Class("NSString"), Sel("stringWithUTF8String:"), value);
	internal static string? ReadString(nint value) => value == 0 ? null : Marshal.PtrToStringUTF8(Get(value, "UTF8String"));
	internal static nint NewView(string cls, Rect rect) => MsgRect(Get(Class(cls), "alloc"), Sel("initWithFrame:"), rect);
	internal static nint NewPopup(Rect rect) => MsgPopup(Get(Class("NSPopUpButton"), "alloc"), Sel("initWithFrame:pullsDown:"), rect, pullsDown: 0);
	internal static bool IsDirectory(nint path) => FileExists(Get(Class("NSFileManager"), "defaultManager"),
		Sel("fileExistsAtPath:isDirectory:"), path, out byte directory) != 0 && directory != 0;
	internal static void Release(nint value) { if (value != 0) Send(value, "release"); }

	private static nint _descriptor;
	private static nint _stackBlockClass;

	// All calls are on the AppKit main thread. Copy the literal before
	// freeing its temporary unmanaged storage; AppKit retains its own
	// completion block for the duration of the sheet.
	internal static nint CreateCompletionBlock(nint token, BlockInvoke callback)
	{
		if (IntPtr.Size != 8 || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
			throw new NotSupportedException("Unsupported macOS block ABI.");
		if (_descriptor == 0)
		{
			nint library = NativeLibrary.Load(SystemLibrary);
			_stackBlockClass = NativeLibrary.GetExport(library, "_NSConcreteStackBlock");
			var descriptor = new BlockDescriptor
			{
				Reserved = 0,
				Size = (nuint)Marshal.SizeOf<BlockLiteral>(),
				Signature = Marshal.StringToCoTaskMemUTF8("v16@?0q8"),
				Layout = 0,
			};
			_descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<BlockDescriptor>());
			Marshal.StructureToPtr(descriptor, _descriptor, false);
		}
		var literal = new BlockLiteral
		{
			Isa = _stackBlockClass,
			Flags = 1 << 30, // BLOCK_HAS_SIGNATURE
			Reserved = 0,
			Invoke = Marshal.GetFunctionPointerForDelegate(callback),
			Descriptor = _descriptor,
			Token = token,
		};
		nint temporary = Marshal.AllocHGlobal(Marshal.SizeOf<BlockLiteral>());
		try
		{
			Marshal.StructureToPtr(literal, temporary, false);
			nint copy = CopyBlock(temporary);
			return copy != 0 ? copy : throw new InvalidOperationException("Cannot copy AppKit completion block.");
		}
		finally { Marshal.FreeHGlobal(temporary); }
	}
}
