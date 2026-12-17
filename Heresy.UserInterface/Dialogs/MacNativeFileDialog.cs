using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Threading;

using static Heresy.UserInterface.Dialogs.MacOpenPanelInterop;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Native AppKit file panels with application-owned format controls.
/// Presented as asynchronous sheets on the owning window.</summary>
[SupportedOSPlatform("macos")]
internal static class MacNativeFileDialog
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
	private static readonly FilenameInvoke FilenameCallback = OnUserEnteredFilename;

	private sealed record PanelSelection(string[] Paths, Heresy.UserInterface.Documents.SampleImportMode? Mode, int FilterIndex);

	internal static async Task<NativeSampleImportSelection?> ShowAsync(Window owner, nint window,
		NativeSampleImportOptions options, string? initialDirectory)
	{
		var result = await ShowCoreAsync(owner, window, options, initialDirectory, null);
		return result is null ? null : new NativeSampleImportSelection(result.Paths, result.Mode);
	}

	internal static async Task<SongSaveFilePicker.Selection?> ShowSaveAsync(Window owner, nint window,
		Avalonia.Platform.Storage.FilePickerSaveOptions options, string? initialDirectory)
	{
		var choices = options.FileTypeChoices ?? throw new InvalidOperationException("No save formats.");
		var filters = new List<NativeSampleImportFilter>();
		int selected = 0;
		for (int i = 0; i < choices.Count; i++)
		{
			var choice = choices[i];
			filters.Add(new(choice.Name, string.Join(";", choice.Patterns ?? Array.Empty<string>())));
			if (ReferenceEquals(choice, options.SuggestedFileType)) selected = i;
		}
		bool ownerClosed = false;
		void OwnerClosed(object? sender, EventArgs args) => ownerClosed = true;
		owner.Closed += OwnerClosed;
		try
		{
			var result = await ShowCoreAsync(owner, window, new NativeSampleImportOptions(
				options.Title ?? "Save Heresy song", false, filters, selected + 1), initialDirectory,
				options.SuggestedFileName ?? "song.hm");
			if (result is null || ownerClosed) return null;
			string path = result.Paths[0];
			if (SongSaveFilePicker.RequiredFileNameCorrection(Path.GetFileName(path), result.FilterIndex + 1) is not null)
				throw new InvalidOperationException("AppKit accepted an incomplete filename without a confirmed Heresy destination.");
			SongSaveFilePicker.GetSelectedJsonMode(path, choices[result.FilterIndex]);
			Console.Error.WriteLine($"macOS save panel: accepted path='{path}', format={result.FilterIndex + 1}.");
			return new SongSaveFilePicker.Selection(path, choices[result.FilterIndex]);
		}
		finally { owner.Closed -= OwnerClosed; }
	}

	private static async Task<PanelSelection?> ShowCoreAsync(Window owner, nint window,
		NativeSampleImportOptions options, string? initialDirectory, string? saveName)
	{
		Dispatcher.UIThread.VerifyAccess();
		if (!IsTrue(Class("NSThread"), "isMainThread"))
			throw new NotSupportedException("AppKit file dialogs must run on the main thread.");
		if (window == 0 || options.Filters.Count == 0)
			throw new InvalidOperationException("No native file dialog window or filters are available.");

		using var session = new Session(options, (nint)checked(++_nextToken), saveName);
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
					RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "B@:@@" : "c@:@@") == 0
				|| class_addMethod(cls, Sel("panel:userEnteredFilename:confirmed:"),
					Marshal.GetFunctionPointerForDelegate(FilenameCallback),
					RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "@@:@@B" : "@@:@@c") == 0)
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
			else
				Console.Error.WriteLine("macOS file panel: received filter action for no active target.");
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

	private static nint OnUserEnteredFilename(nint self, nint selector, nint panel, nint filename, byte confirmed)
	{
		Session? session = null;
		try
		{
			if (Targets.TryGetValue(self, out session))
			{
				if (confirmed != 0) return session.ConfirmedFilename(filename);
				session.TraceUnconfirmedFilename(filename);
			}
		}
		catch (Exception error)
		{
			// A rejected attempt must not fail silently. Unwind the
			// native callback before dismissing and reporting the error.
			if (session is not null)
				session.ReportFilenameFailure(error);
			return 0;
		}
		return filename;
	}

	private sealed class Session(NativeSampleImportOptions options, nint token, string? saveName) : IDisposable
	{
		private bool IsSave => saveName is not null;
		internal TaskCompletionSource<PanelSelection?> Completion { get; } =
			new(TaskCreationOptions.RunContinuationsAsynchronously);
		private nint _window, _panel, _accessory, _format, _mode, _target;
		private bool _started;
		private Exception? _filterFailure;
		private bool _correctionPending;
		private int _lastFormatIndex;
		private long _formatChangeSerial;
		private MacSaveCorrection? _approvedDismissal;

		internal void Begin(nint window, string? initialDirectory)
		{
			nint pool = Get(Class("NSAutoreleasePool"), "new");
			try
			{
				_window = Get(window, "retain");
				_panel = Get(IsSave ? Get(Class("NSSavePanel"), "savePanel") : Get(Class("NSOpenPanel"), "openPanel"), "retain");
				if (_panel == 0 || !Responds(_panel, "beginSheetModalForWindow:completionHandler:")
					|| (!IsSave && !Responds(_panel, "setAccessoryViewDisclosed:")))
					throw new NotSupportedException("AppKit panel customization is unavailable.");
				if (Get(window, "attachedSheet") != 0)
					throw new InvalidOperationException("The owner already has an attached sheet.");

				Send(_panel, "setTitle:", ToNSString(options.Title));
				Send(_panel, "setMessage:", ToNSString(options.Title));
				Send(_panel, "setPrompt:", ToNSString(IsSave ? "Save" : "Import"));
				if (IsSave)
				{
					Send(_panel, "setAllowsOtherFileTypes:", true);
					Send(_panel, "setCanSelectHiddenExtension:", false);
					Send(_panel, "setExtensionHidden:", false);
					Send(_panel, "setCanCreateDirectories:", true);
				}
				else
				{
					Send(_panel, "setCanChooseFiles:", true);
					Send(_panel, "setCanChooseDirectories:", false);
					Send(_panel, "setAllowsMultipleSelection:", options.AllowMultiple);
				}
				// A panel may retain settings from an earlier invocation.
				// Clear native content-type restrictions; the delegate is
				// responsible for the selected filename suffix filter.
				if (Responds(_panel, "setAllowedContentTypes:"))
					Send(_panel, "setAllowedContentTypes:", Get(Class("NSArray"), "array"));
				else
					Send(_panel, "setAllowedFileTypes:", (nint)0);
				if (initialDirectory is not null)
					Send(_panel, "setDirectoryURL:", Get(Class("NSURL"), "fileURLWithPath:", ToNSString(initialDirectory)));

				_accessory = NewView("NSView", new Rect(0, 0, 400, IsSave ? 33 : 64));
				_format = AddRow("File format:", IsSave ? 4 : 35);
				foreach (var filter in options.Filters)
					Send(_format, "addItemWithTitle:", ToNSString(filter.Name));
				Send(_format, "selectItemAtIndex:", (nint)MacImportFilter.InitialIndex(options));
				_lastFormatIndex = SelectedIndex();

				if (!IsSave)
				{
					_mode = AddRow("Import mode:", 4);
					foreach (var action in SampleImportPicker.NativeActions)
						Send(_mode, "addItemWithTitle:", ToNSString(action.Label));
					Send(_mode, "selectItemAtIndex:", (nint)0);
				}

				_target = Get(GetTargetClass(), "new");
				if (_accessory == 0 || _format == 0 || (!IsSave && _mode == 0) || _target == 0)
					throw new InvalidOperationException("Cannot construct AppKit import controls.");
				Targets.Add(_target, this);
				Sessions.Add(token, this);
				Send(_format, "setTarget:", _target);
				Send(_format, "setAction:", Sel("heresyFilterChanged:"));
				Send(_panel, "setDelegate:", _target);
				Send(_panel, "setAccessoryView:", _accessory);
				// NSOpenPanel-only API. NSSavePanel can advertise the selector
				// through its compatibility implementation but raise NSException
				// when called. Selector presence is not a supported API contract.
				if (!IsSave)
					Send(_panel, "setAccessoryViewDisclosed:", true);
				if (IsSave)
				{
					Send(_panel, "setNameFieldStringValue:", ToNSString(saveName!));
					Console.Error.WriteLine($"macOS save panel: initial name='{saveName}', "
						+ $"field='{ReadString(Get(_panel, "nameFieldStringValue"))}', "
						+ $"format={_lastFormatIndex + 1}, extension hidden={IsTrue(_panel, "isExtensionHidden")}, "
						+ $"allows other types={IsTrue(_panel, "allowsOtherFileTypes")}.");
				}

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

		internal void FilterChanged()
		{
			if (IsSave)
			{
				int index = SelectedIndex();
				long serial = ++_formatChangeSerial;
				int previous = _lastFormatIndex;
				_lastFormatIndex = index;
				string? name = ReadString(Get(_panel, "nameFieldStringValue"));
				Console.Error.WriteLine($"macOS save panel: format change #{serial}, {previous + 1} -> {index + 1}, "
					+ $"field='{name ?? "(null)"}', hidden={IsTrue(_panel, "isExtensionHidden")}.");
				// The native action can run while the name field's editor
				// is still active. Commit any editor normally and perform
				// the filename assignment after leaving the popup callback.
				Dispatcher.UIThread.Post(() => ApplyFormatChange(serial, index, name));
				return;
			}
			Send(_panel, "validateVisibleColumns");
		}

		private void ApplyFormatChange(long serial, int index, string? observedName)
		{
			if (!_started || Completion.Task.IsCompleted || _correctionPending || _approvedDismissal is not null
				|| serial != _formatChangeSerial) return;
			try
			{
				if (SelectedIndex() != index) return;
				string? currentName = ReadString(Get(_panel, "nameFieldStringValue"));
				if (!string.Equals(observedName, currentName, StringComparison.Ordinal))
				{
					// Never overwrite a newer edit or native selection
					// made while the format-action dispatch was pending.
					Console.Error.WriteLine($"macOS save panel: format change #{serial}, intervening field change "
						+ $"from '{observedName ?? "(null)"}' to '{currentName ?? "(null)"}'; leaving name unchanged.");
					Send(_panel, "validateVisibleColumns");
					return;
				}

				nint responder = Get(_panel, "firstResponder");
				bool editing = responder != 0 && Responds(responder, "isFieldEditor")
					&& IsTrue(responder, "isFieldEditor");
				if (editing)
				{
					// Apple's documented normal field-editor resignation.
					// Do not force an invalid value out of an active editor.
					bool ended = MakeFirstResponder(_panel, _panel);
					Console.Error.WriteLine($"macOS save panel: format change #{serial}, active field editor resignation={ended}.");
					if (!ended)
					{
						Send(_panel, "validateVisibleColumns");
						return;
					}
				}
				else
					Console.Error.WriteLine($"macOS save panel: format change #{serial}, no active AppKit field editor.");

				// Use the committed name, not the before-resignation
				// property or a guessed interpretation of .json.
				currentName = ReadString(Get(_panel, "nameFieldStringValue"));
				string? requested = currentName is null ? null
					: SongSaveFilePicker.FileNameForTypeChange(currentName, index + 1);
				Console.Error.WriteLine($"macOS save panel: format change #{serial}, committed field='{currentName ?? "(null)"}', requested='{requested ?? "(null)"}'.");
				Send(_panel, "validateVisibleColumns");
				TraceFormatField(serial, "after validateVisibleColumns");
				string? afterValidation = ReadString(Get(_panel, "nameFieldStringValue"));
				if (requested is not null && !string.Equals(afterValidation, requested, StringComparison.Ordinal))
					Send(_panel, "setNameFieldStringValue:", ToNSString(requested));
				TraceFormatField(serial, "after deferred setter");
				Dispatcher.UIThread.Post(() =>
				{
					if (!_started || Completion.Task.IsCompleted || serial != _formatChangeSerial) return;
					try { TraceFormatField(serial, "later readback"); }
					catch (Exception error) { Console.Error.WriteLine($"macOS save panel: later readback failed: {error.Message}"); }
				});
			}
			catch (Exception error) { Fail(error); }
		}

		internal void TraceUnconfirmedFilename(nint filename)
		{
			if (!IsSave) return;
			// Diagnostic only: this callback may report either user edits
			// or native changes; don't assume it distinguishes the two.
			try
			{
				Console.Error.WriteLine($"macOS save panel: unconfirmed filename callback='{ReadString(filename) ?? "(null)"}'.");
			}
			catch (Exception error) { Console.Error.WriteLine($"macOS save panel: unconfirmed filename trace failed: {error.Message}"); }
		}

		private void TraceFormatField(long serial, string stage)
		{
			Console.Error.WriteLine($"macOS save panel: format change #{serial}, {stage}, current format={SelectedIndex() + 1}, "
				+ $"field='{ReadString(Get(_panel, "nameFieldStringValue")) ?? "(null)"}', hidden={IsTrue(_panel, "isExtensionHidden")}.");
		}

		private int SelectedIndex()
		{
			nint index = Get(_format, "indexOfSelectedItem");
			if (index < 0 || index >= options.Filters.Count)
				throw new InvalidOperationException("AppKit returned an invalid format selection.");
			return (int)index;
		}

		private string CurrentDirectory()
		{
			nint url = Get(_panel, "directoryURL");
			string? path = IsTrue(url, "isFileURL") ? ReadString(Get(url, "path")) : null;
			if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
				throw new InvalidOperationException("AppKit did not supply a local save directory.");
			return path;
		}

		internal nint ConfirmedFilename(nint filename)
		{
			if (!IsSave) return filename;
			if (_correctionPending || _approvedDismissal is not null) return 0;
			string? name = ReadString(filename);
			string? field = ReadString(Get(_panel, "nameFieldStringValue"));
			bool hidden = IsTrue(_panel, "isExtensionHidden");
			Console.Error.WriteLine($"macOS save panel: confirmed callback='{name ?? "(null)"}', name field='{field ?? "(null)"}', extension hidden={hidden}.");
			// AppKit can synthesize a hidden extension even when we did
			// not request one. Derive the intended complete filename from
			// the editable field, not the callback's interpreted filename.
			// Delegate to native overwrite handling only if both agree
			// on the actual destination leaf.
			if (string.IsNullOrWhiteSpace(field))
				throw new InvalidOperationException("The save panel did not supply an editable filename.");
			int index = SelectedIndex();
			var proposal = MacSaveCorrection.ForConfirmation(CurrentDirectory(), field, name, index);
			if (proposal is null) return filename;

			// Veto the original save before AppKit performs an overwrite
			// check on the wrong name. Work outside this callback,
			// including the modal alert and deliberate cancellation.
			_correctionPending = true;
			Console.Error.WriteLine($"macOS save panel: vetoing '{name}', field='{field}', proposed '{proposal.Path}'.");
			Dispatcher.UIThread.Post(() => ConfirmCorrectedDestination(proposal));
			return 0;
		}

		private bool IsCurrent(MacSaveCorrection proposal)
		{
			if (!_started || Completion.Task.IsCompleted)
			{
				Console.Error.WriteLine("macOS save panel: session is no longer active.");
				return false;
			}
			int index = SelectedIndex();
			string directory = CurrentDirectory();
			string? field = ReadString(Get(_panel, "nameFieldStringValue"));
			bool hidden = IsTrue(_panel, "isExtensionHidden");
			bool matches = index == proposal.FilterIndex
				&& string.Equals(directory, proposal.Directory, StringComparison.Ordinal)
				&& string.Equals(field, proposal.EnteredName, StringComparison.Ordinal);
			Console.Error.WriteLine($"macOS save panel: recheck field='{field ?? "(null)"}', expected='{proposal.EnteredName}', "
				+ $"extension hidden={hidden}, format={index + 1}/{proposal.FilterIndex + 1}, "
				+ $"directory='{directory}', expected='{proposal.Directory}', matches={matches}.");
			return matches;
		}

		private void ConfirmCorrectedDestination(MacSaveCorrection proposal)
		{
			try
			{
				if (!IsCurrent(proposal))
				{
					Console.Error.WriteLine("macOS save panel: corrected selection no longer matches the visible panel.");
					return;
				}
				var observed = MacSaveCorrection.Observe(proposal.Path);
				if (observed.Exists && !ConfirmReplacement(proposal.Path)) return;
				// A native modal alert runs a nested event loop. Do not
				// authorize a stale directory, filename or format, and
				// don't accept a newly occupied or changed destination.
				if (!IsCurrent(proposal)) return;
				if (MacSaveCorrection.Observe(proposal.Path) != observed)
					throw new IOException("The corrected save destination changed during confirmation. Please retry.");

				_approvedDismissal = proposal with { Observation = observed };
				Console.Error.WriteLine($"macOS save panel: deliberately dismissing for '{proposal.Path}', format={proposal.FilterIndex + 1}.");
				Send(_panel, "cancel:", _panel);
			}
			catch (Exception error) { Fail(error); }
			finally { _correctionPending = false; }
		}

		private static bool ConfirmReplacement(string path)
		{
			nint pool = Get(Class("NSAutoreleasePool"), "new");
			nint alert = 0;
			try
			{
				alert = Get(Class("NSAlert"), "new");
				if (alert == 0)
					throw new InvalidOperationException("Cannot create the native overwrite confirmation.");
				Send(alert, "setAlertStyle:", (nint)0); // NSAlertStyleWarning
				Send(alert, "setMessageText:", ToNSString("Replace existing file?"));
				Send(alert, "setInformativeText:", ToNSString($"The file already exists:\n\n{path}\n\nDo you want to replace it?"));
				// First button is the safe default. Escape explicitly
				// selects Cancel, and Replace has no default key.
				nint cancel = Get(alert, "addButtonWithTitle:", ToNSString("Cancel"));
				nint replace = Get(alert, "addButtonWithTitle:", ToNSString("Replace"));
				Send(cancel, "setKeyEquivalent:", ToNSString("\u001b"));
				Send(replace, "setKeyEquivalent:", ToNSString(""));
				return Get(alert, "runModal") == 1001; // NSAlertSecondButtonReturn
			}
			finally
			{
				Release(alert);
				Send(pool, "drain");
			}
		}

		internal void ReportFilenameFailure(Exception error)
		{
			RecordFilterFailure(error);
			Dispatcher.UIThread.Post(() =>
			{
				if (_started && !Completion.Task.IsCompleted) Fail(error);
			});
		}

		internal void RecordFilterFailure(Exception error) => _filterFailure ??= error;

		internal void Complete(nint response)
		{
			if (Completion.Task.IsCompleted) return;
			_started = false;
			var approved = _approvedDismissal;
			_approvedDismissal = null;
			if (response != 1) // NSModalResponseOK
			{
				if (response == 0 && approved is not null) // NSModalResponseCancel
				{
					if (_filterFailure is not null)
						throw new InvalidOperationException("The AppKit file panel failed.", _filterFailure);
					if (MacSaveCorrection.Observe(approved.Path) != approved.Observation)
						throw new IOException("The corrected save destination changed before the dialog closed. Please retry.");
					Completion.TrySetResult(new PanelSelection([approved.Path], null, approved.FilterIndex));
				}
				else
					Completion.TrySetResult(null);
				return;
			}
			if (_filterFailure is not null)
				throw new InvalidOperationException("The AppKit file filter failed.", _filterFailure);
			if (IsSave)
			{
				int index = SelectedIndex();
				nint url = Get(_panel, "URL");
				string? path = IsTrue(url, "isFileURL") ? ReadString(Get(url, "path")) : null;
				if (string.IsNullOrEmpty(path) || !System.IO.Path.IsPathFullyQualified(path))
					throw new InvalidOperationException("AppKit returned a non-local save URL.");
				// Only an unmodified native approval is accepted here;
				// a corrected path requires our deliberate dismissal.
				Console.Error.WriteLine($"macOS save panel: returned path='{path}', format={index + 1}.");
				Completion.TrySetResult(new PanelSelection([path], null, index));
				return;
			}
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
			Completion.TrySetResult(new PanelSelection(paths, mode, SelectedIndex()));
		}

		internal void Fail(Exception error)
		{
			_approvedDismissal = null;
			Console.Error.WriteLine($"AppKit file panel failed: {error}");
			Completion.TrySetException(new InvalidOperationException($"The AppKit file panel failed: {error.Message}", error));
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
			_approvedDismissal = null; // Owner closure is always genuine cancellation.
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
