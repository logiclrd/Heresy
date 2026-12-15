using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Threading;

using static Heresy.UserInterface.Dialogs.MacOpenPanelInterop;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Native AppKit Open panel with independent format and import
/// mode controls. Presented as an asynchronous sheet on the owning window.</summary>
[SupportedOSPlatform("macos")]
internal static class MacNativeOpenDialog
{
	// AppKit callbacks and the dictionary are confined to its main thread.
	// Capture a monotonically increasing token, not a GCHandle in the
	// completion block, so an unexpectedly late callback cannot access a
	// freed managed object or a new session that reused a native address.
	private static readonly Dictionary<nint, Session> Sessions = new();
	private static readonly Dictionary<nint, Session> Targets = new();
	private static long _nextToken;
	private static nint _targetClass;
	private static readonly BlockInvoke CompletedCallback = OnCompleted;
	private static readonly ActionInvoke FilterCallback = OnFilterChanged;
	private static readonly EnableInvoke EnableCallback = OnShouldEnableUrl;

	internal static async Task<NativeSampleImportSelection?> ShowAsync(Window owner, nint window,
		NativeSampleImportOptions options, string? initialDirectory)
	{
		Dispatcher.UIThread.VerifyAccess();
		if (!IsTrue(Class("NSThread"), "isMainThread"))
			throw new NotSupportedException("AppKit import must run on the main thread.");
		if (window == 0 || options.Filters.Count == 0)
			throw new InvalidOperationException("No native import window or filters are available.");

		using var session = new Session(options, (nint)checked(++_nextToken));
		void OwnerClosed(object? sender, EventArgs args) => session.Cancel();
		owner.Closed += OwnerClosed;
		try
		{
			session.Begin(window, initialDirectory);
			return await session.Completion.Task;
		}
		finally { owner.Closed -= OwnerClosed; }
	}

	private static nint GetTargetClass()
	{
		if (_targetClass != 0) return _targetClass;
		nint cls = objc_allocateClassPair(Class("NSObject"), "HeresySampleImportPanelDelegate", 0);
		if (cls == 0)
			throw new NotSupportedException("Cannot create the AppKit import panel delegate.");
		try
		{
			nint protocol = objc_getProtocol("NSOpenSavePanelDelegate");
			if (protocol == 0 || class_addProtocol(cls, protocol) == 0
				|| class_addMethod(cls, Sel("heresyFilterChanged:"),
					Marshal.GetFunctionPointerForDelegate(FilterCallback), "v@:@") == 0
				|| class_addMethod(cls, Sel("panel:shouldEnableURL:"),
					Marshal.GetFunctionPointerForDelegate(EnableCallback),
					RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "B@:@@" : "c@:@@") == 0)
				throw new NotSupportedException("Cannot register AppKit import delegate methods.");
			objc_registerClassPair(cls);
			_targetClass = cls;
			return cls;
		}
		finally { if (_targetClass == 0) objc_disposeClassPair(cls); }
	}

	private static void OnCompleted(nint block, nint response)
	{
		// Never allow a managed exception to escape across an Objective-C callback.
		Session? session = null;
		try
		{
			nint token = Marshal.PtrToStructure<BlockLiteral>(block).Token;
			if (Sessions.TryGetValue(token, out session))
				session.Complete(response);
		}
		catch (Exception error) { session?.Fail(error); }
	}

	private static void OnFilterChanged(nint self, nint selector, nint sender)
	{
		Session? session = null;
		try
		{
			if (Targets.TryGetValue(self, out session))
				session.FilterChanged();
		}
		catch (Exception error) { session?.Fail(error); }
	}

	private static byte OnShouldEnableUrl(nint self, nint selector, nint panel, nint url)
	{
		Session? session = null;
		try
		{
			return Targets.TryGetValue(self, out session) && session.ShouldEnable(url) ? (byte)1 : (byte)0;
		}
		catch (Exception error)
		{
			session?.RecordFilterFailure(error);
			return 0;
		}
	}

	private sealed class Session(NativeSampleImportOptions options, nint token) : IDisposable
	{
		internal TaskCompletionSource<NativeSampleImportSelection?> Completion { get; } =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		private nint _window, _panel, _accessory, _format, _mode, _target;
		private bool _started;
		private Exception? _filterFailure;

		internal void Begin(nint window, string? initialDirectory)
		{
			nint pool = Get(Class("NSAutoreleasePool"), "new");
			try
			{
				_window = Get(window, "retain");
				_panel = Get(Get(Class("NSOpenPanel"), "openPanel"), "retain");
				if (_panel == 0 || !Responds(_panel, "beginSheetModalForWindow:completionHandler:")
					|| !Responds(_panel, "setAccessoryViewDisclosed:"))
					throw new NotSupportedException("AppKit open-panel customization is unavailable.");
				if (Get(window, "attachedSheet") != 0)
					throw new InvalidOperationException("The owner already has an attached sheet.");

				Send(_panel, "setTitle:", ToNSString(options.Title));
				Send(_panel, "setMessage:", ToNSString(options.Title));
				Send(_panel, "setPrompt:", ToNSString("Import"));
				Send(_panel, "setCanChooseFiles:", true);
				Send(_panel, "setCanChooseDirectories:", false);
				Send(_panel, "setAllowsMultipleSelection:", options.AllowMultiple);
				// A panel may retain settings from an earlier invocation.
				// Clear native content-type restrictions; the delegate is
				// responsible for the selected filename suffix filter.
				if (Responds(_panel, "setAllowedContentTypes:"))
					Send(_panel, "setAllowedContentTypes:", Get(Class("NSArray"), "array"));
				else
					Send(_panel, "setAllowedFileTypes:", (nint)0);
				if (initialDirectory is not null)
					Send(_panel, "setDirectoryURL:", Get(Class("NSURL"), "fileURLWithPath:", ToNSString(initialDirectory)));

				_accessory = NewView("NSView", new Rect(0, 0, 400, 64));
				_format = AddRow("File format:", 35);
				foreach (var filter in options.Filters)
					Send(_format, "addItemWithTitle:", ToNSString(filter.Name));
				Send(_format, "selectItemAtIndex:", (nint)MacImportFilter.InitialIndex(options));

				_mode = AddRow("Import mode:", 4);
				foreach (var action in SampleImportPicker.NativeActions)
					Send(_mode, "addItemWithTitle:", ToNSString(action.Label));
				Send(_mode, "selectItemAtIndex:", (nint)0);

				_target = Get(GetTargetClass(), "new");
				if (_accessory == 0 || _format == 0 || _mode == 0 || _target == 0)
					throw new InvalidOperationException("Cannot construct AppKit import controls.");
				Targets.Add(_target, this);
				Sessions.Add(token, this);
				Send(_format, "setTarget:", _target);
				Send(_format, "setAction:", Sel("heresyFilterChanged:"));
				Send(_panel, "setDelegate:", _target);
				Send(_panel, "setAccessoryView:", _accessory);
				Send(_panel, "setAccessoryViewDisclosed:", true);

				nint block = CreateCompletionBlock(token, CompletedCallback);
				try
				{
					_started = true;
					Send(_panel, "beginSheetModalForWindow:completionHandler:", window, block);
				}
				finally { ReleaseBlock(block); }
			}
			finally { Send(pool, "drain"); }
		}

		private nint AddRow(string title, double y)
		{
			nint label = Get(Class("NSTextField"), "labelWithString:", ToNSString(title));
			Send(label, "setFrame:", new Rect(12, y + 3, 105, 20));
			Send(_accessory, "addSubview:", label);
			nint popup = NewPopup(new Rect(122, y, 260, 26));
			Send(popup, "setAutoenablesItems:", false);
			Send(popup, "setAutoresizingMask:", (nint)2); // NSViewWidthSizable
			Send(_accessory, "addSubview:", popup);
			return popup;
		}

		internal bool ShouldEnable(nint url)
		{
			if (!IsTrue(url, "isFileURL")) return false;
			nint path = Get(url, "path");
			// Directories stay navigable regardless of the active filter.
			if (IsDirectory(path)) return true;
			string? value = ReadString(path);
			nint index = Get(_format, "indexOfSelectedItem");
			return value is not null && index >= 0 && index < options.Filters.Count
				&& MacImportFilter.Matches(options.Filters[(int)index], value);
		}

		internal void FilterChanged() => Send(_panel, "validateVisibleColumns");

		internal void RecordFilterFailure(Exception error) => _filterFailure ??= error;

		internal void Complete(nint response)
		{
			if (Completion.Task.IsCompleted) return;
			_started = false;
			if (response != 1) // NSModalResponseOK
			{
				Completion.TrySetResult(null);
				return;
			}
			if (_filterFailure is not null)
				throw new InvalidOperationException("The AppKit file filter failed.", _filterFailure);
			nint urls = Get(_panel, "URLs");
			nint count = Get(urls, "count");
			if (count <= 0 || count > int.MaxValue)
				throw new InvalidOperationException("AppKit returned no selected file URLs.");
			var paths = new string[(int)count];
			for (int i = 0; i < paths.Length; i++)
			{
				nint url = Get(urls, "objectAtIndex:", (nint)i);
				string? path = IsTrue(url, "isFileURL") ? ReadString(Get(url, "path")) : null;
				if (string.IsNullOrEmpty(path) || !System.IO.Path.IsPathFullyQualified(path))
					throw new InvalidOperationException("AppKit returned a non-local file URL.");
				paths[i] = path;
			}
			var mode = MacImportFilter.ModeAtIndex(Get(_mode, "indexOfSelectedItem"));
			Console.Error.WriteLine($"macOS import panel: files={paths.Length}, mode={mode}.");
			Completion.TrySetResult(new NativeSampleImportSelection(paths, mode));
		}

		internal void Fail(Exception error)
		{
			Completion.TrySetException(new InvalidOperationException("The AppKit import panel failed.", error));
			// If failure occurred inside an accessory callback, dismiss
			// before the managed fallback is allowed to open.
			if (_started)
			{
				_started = false;
				try { Send(_panel, "cancel:", _panel); }
				catch (Exception dismissError) { Console.Error.WriteLine(dismissError); }
			}
		}

		internal void Cancel()
		{
			if (Completion.Task.IsCompleted) return;
			Completion.TrySetResult(null);
			if (_started)
			{
				_started = false;
				try { Send(_panel, "cancel:", _panel); }
				catch (Exception error) { Console.Error.WriteLine(error); }
			}
		}

		public void Dispose()
		{
			Sessions.Remove(token);
			if (_target != 0) Targets.Remove(_target);
			if (_started)
			{
				_started = false;
				Send(_panel, "cancel:", _panel);
			}
			if (_panel != 0)
			{
				Send(_panel, "setDelegate:", (nint)0);
				Send(_panel, "setAccessoryView:", (nint)0);
			}
			if (_format != 0) Send(_format, "setTarget:", (nint)0);
			Release(_target);
			Release(_mode);
			Release(_format);
			Release(_accessory);
			Release(_panel);
			Release(_window);
		}
	}
}
