using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

using static Heresy.UserInterface.Dialogs.WindowsCommonItemDialog;

namespace Heresy.UserInterface.Dialogs;

/// <summary>
/// A narrow Win32 Common Item Dialog adapter for callers that need to
/// control overwrite confirmation and reject a destination without
/// dismissing the picker. It knows nothing about song or asset models.
/// Show runs on the calling STA; ShowAsync uses a dedicated STA for
/// callers whose inspection is independent of the UI dispatcher.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNativeSaveDialog
{
	private const int S_OK = 0;
	private const int S_FALSE = 1;
	private const uint OverwritePrompt = 0x2;
	private const uint NoTestFileCreate = 0x10000;
	private const uint NoDereferenceLinks = 0x100000;
	private static readonly Guid SaveDialogClass = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");

	internal sealed record TypeChoice(string Name, string Pattern, string DefaultExtension);

	internal sealed record Options(string Title, string? InitialDirectory, string SuggestedFileName,
		IReadOnlyList<TypeChoice> FileTypes, int SuggestedTypeIndex = 1, string AcceptLabel = "Save",
		Func<string, int, string>? FileNameForTypeChange = null)
	{
		// Experimental: documented for Shell shortcuts, not a guarantee
		// that directory symbolic-link navigation preserves its spelling.
		internal bool PreserveShellLinks { get; init; }

		// The single-type callers (Sample Move) retain their existing API
		// and native default-extension behaviour.
		public Options(string Title, string InitialDirectory, string SuggestedFileName,
			string DefaultExtension, string FilterName, string FilterPattern, string AcceptLabel = "Save")
			: this(Title, InitialDirectory, SuggestedFileName,
				new[] { new TypeChoice(FilterName, FilterPattern, DefaultExtension) }, 1, AcceptLabel)
		{
		}
	}

	public static NativeSaveDialogSelection? Show(IntPtr owner, Options options,
		Func<string, NativeSaveDestinationDecision> inspect)
		=> WithDialog(owner, options, inspect, show: true);

	// Song Save As inspects only filesystem state, not UI-owned models.
	// Keep Avalonia's dispatcher running while the shell owns the modal HWND,
	// just as Avalonia's own Win32 picker does.
	internal static Task<NativeSaveDialogSelection?> ShowAsync(IntPtr owner, Options options,
		Func<string, NativeSaveDestinationDecision> inspect)
		=> RunOnStaAsync("Heresy native save dialog", () => Show(owner, options, inspect));

	// Real COM creation/configuration and event registration smoke test.
	// No native window is displayed and no destination is inspected.
	internal static void VerifyRegistrationForTesting(Options options)
		=> WithDialog(IntPtr.Zero, options, _ => throw new InvalidOperationException("Unexpected inspection."), show: false);

	private static NativeSaveDialogSelection? WithDialog(IntPtr owner, Options options,
		Func<string, NativeSaveDestinationDecision> inspect, bool show)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(inspect);
		if (!OperatingSystem.IsWindows())
			throw new PlatformNotSupportedException("The Common Item Dialog is Windows-only.");
		if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
			throw new InvalidOperationException("The native save dialog requires an STA caller.");
		if (show && owner == IntPtr.Zero)
			throw new ArgumentException("The native save dialog requires a parent HWND.", nameof(owner));

		if (show) Console.Error.WriteLine($"Native save dialog '{options.Title}': creating, owner=0x{owner.ToInt64():X}, thread={Environment.CurrentManagedThreadId}, initial='{options.InitialDirectory}'.");
		Type type = Type.GetTypeFromCLSID(SaveDialogClass, throwOnError: true)!;
		object instance = Activator.CreateInstance(type)
			?? throw new InvalidOperationException("Cannot create the Windows file save dialog.");
		try
		{
			var dialog = (IFileDialog)instance;
			dialog.GetOptions(out uint flags);
			// Keep the standard overwrite machinery enabled. The event
			// sink can bypass it only for an explicitly validated choice.
			// Suppress the shell's speculative writable-file test: the
			// caller, not the picker, owns any destination creation.
			uint requestedFlags = flags | OverwritePrompt | NoChangeDirectory
				| ForceFileSystem | PathMustExist | NoTestFileCreate;
			if (options.PreserveShellLinks) requestedFlags |= NoDereferenceLinks;
			dialog.SetOptions(requestedFlags);
			dialog.GetOptions(out uint actualFlags);
			if (show) Console.Error.WriteLine($"Native save dialog '{options.Title}': options requested=0x{requestedFlags:X8}, actual=0x{actualFlags:X8}.");
			if (!show && options.PreserveShellLinks && (actualFlags & NoDereferenceLinks) == 0)
				throw new InvalidOperationException("The native no-dereference-links option was not configured.");
			dialog.SetTitle(options.Title);
			dialog.SetOkButtonLabel(options.AcceptLabel);
			if (options.SuggestedTypeIndex < 1 || options.SuggestedTypeIndex > options.FileTypes.Count)
				throw new ArgumentOutOfRangeException(nameof(options.SuggestedTypeIndex));
			dialog.SetFileTypes((uint)options.FileTypes.Count,
				options.FileTypes.Select(type => new FilterSpec(type.Name, type.Pattern)).ToArray());
			dialog.SetFileTypeIndex((uint)options.SuggestedTypeIndex);
			// Single-type callers rely on the shell's default extension.
			// Compound-suffix callers must never opt into the shell's
			// default-extension mechanism, even from OnTypeChange. The
			// shell was observed rewriting .hm.json before our callback.
			if (options.FileNameForTypeChange is null)
				dialog.SetDefaultExtension(options.FileTypes[options.SuggestedTypeIndex - 1].DefaultExtension.TrimStart('.'));
			dialog.SetFileName(options.SuggestedFileName);
			if (options.InitialDirectory is string initialDirectory)
			{
				var iid = ShellItemId;
				Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(initialDirectory,
					IntPtr.Zero, ref iid, out IShellItem folder));
				try { dialog.SetFolder(folder); }
				finally { Marshal.ReleaseComObject(folder); }
			}

			var session = new NativeSaveDialogSession(inspect);
			var events = new DialogEvents(session, owner, options);
			dialog.Advise(events, out uint cookie);
			try
			{
				if (!show)
				{
					dialog.GetFileTypeIndex(out uint configuredIndex);
					if (configuredIndex != (uint)options.SuggestedTypeIndex)
						throw new InvalidOperationException("The native file type index was not configured.");
					return null;
				}
				if (options.FileNameForTypeChange is not null)
					Console.Error.WriteLine($"Native Save As: showing, initial type={options.SuggestedTypeIndex}, name='{options.SuggestedFileName}'.");
				Console.Error.WriteLine($"Native save dialog '{options.Title}': entering Show.");
				int hr = dialog.Show(owner);
				Console.Error.WriteLine($"Native save dialog '{options.Title}': Show returned 0x{hr:X8}.");
				if (options.FileNameForTypeChange is not null)
					Console.Error.WriteLine($"Native Save As: Show returned 0x{hr:X8}.");
				if (hr == Cancelled)
					return events.CorrectedSelection?.Complete(); // Deliberate dismissal or ordinary cancellation.
				Marshal.ThrowExceptionForHR(hr);
				dialog.GetFileTypeIndex(out uint selectedIndex);
				string path = ResultPath(dialog);
				Console.Error.WriteLine($"Native save dialog '{options.Title}': final result='{path}', type={selectedIndex}.");
				return session.Complete(path) with { FileTypeIndex = checked((int)selectedIndex) };
			}
			finally
			{
				if (show) Console.Error.WriteLine($"Native save dialog '{options.Title}': unadvising.");
				dialog.Unadvise(cookie);
				GC.KeepAlive(events);
			}
		}
		finally
		{
			Marshal.ReleaseComObject(instance);
			if (show) Console.Error.WriteLine($"Native save dialog '{options.Title}': released.");
		}
	}

	private static string ResultPath(IFileDialog dialog)
	{
		dialog.GetResult(out IShellItem result);
		try { return ItemPath(result); }
		finally { Marshal.ReleaseComObject(result); }
	}

	private static string FileName(IFileDialog dialog)
	{
		dialog.GetFileName(out IntPtr text);
		try { return Marshal.PtrToStringUni(text) ?? string.Empty; }
		finally { Marshal.FreeCoTaskMem(text); }
	}


	// Do not let a managed exception escape across the COM callback.
	// Report refusal while the native picker still owns the modal window.
	[ComVisible(true)]
	[ClassInterface(ClassInterfaceType.None)]
	private sealed class DialogEvents(NativeSaveDialogSession session, IntPtr owner, Options options)
		: IFileDialogEvents
	{
		private int _typeIndex = options.SuggestedTypeIndex;
		private bool _handlingTypeChange;
		private bool _handlingCorrection;
		internal NativeCorrectedSaveSelection? CorrectedSelection { get; private set; }

		// Explicit suffix handling is necessary for multipart extensions.
		// OnTypeChange alone cannot catch typing a new filename after
		// selecting the format. Veto the native, uncorrected acceptance.
		private bool HandleCorrection(IFileDialog dialog, string path)
		{
			if (options.FileNameForTypeChange is null) return false;
			if (_handlingCorrection || CorrectedSelection is not null) return true;
			dialog.GetFileTypeIndex(out uint rawIndex);
			int index = checked((int)rawIndex);
			if (index < 1 || index > options.FileTypes.Count)
				throw new InvalidOperationException("Invalid native file type index.");
			string? corrected = NativeSaveDialogSession.CorrectedPath(path, index, options.FileNameForTypeChange);
			if (corrected is null) return false;

			_handlingCorrection = true;
			try
			{
				string visibleName = FileName(dialog);
				var approved = session.ConfirmCorrected(corrected, destination =>
					MessageBox.AskYesNoWindows(DialogOwner(dialog),
						$"The file already exists:\n\n{destination}\n\nDo you want to replace it?",
						"Replace existing file?") ?? throw new InvalidOperationException("Could not show overwrite confirmation."));
				dialog.GetFileTypeIndex(out uint confirmedIndex);
				if (confirmedIndex != rawIndex || !string.Equals(FileName(dialog), visibleName, StringComparison.Ordinal))
					throw new IOException("The save selection changed during confirmation. Please retry.");
				if (approved is null)
				{
					// Leave the corrected name visible for a deliberate retry.
					dialog.SetFileName(Path.GetFileName(corrected));
					return true;
				}
				CorrectedSelection = approved with { Selection = approved.Selection with { FileTypeIndex = index } };
				// GetResult is authoritative only for a normal native
				// success. Deliberately dismiss and use the separately
				// validated corrected selection instead.
				dialog.Close(Cancelled);
				return true;
			}
			catch
			{
				CorrectedSelection = null;
				throw;
			}
			finally { _handlingCorrection = false; }
		}

		public int OnFileOk(IFileDialog dialog)
		{
			try
			{
				string path = ResultPath(dialog);
				Console.Error.WriteLine($"Native save dialog '{options.Title}': OnFileOk result='{path}'.");
				if (HandleCorrection(dialog, path)) return S_FALSE;
				session.OnFileOk(path);
				return S_OK;
			}
			catch (Exception error)
			{
				Reject(dialog, error);
				return S_FALSE;
			}
		}

		public int OnOverwrite(IFileDialog dialog, IShellItem item, out NativeSaveOverwriteResponse response)
		{
			response = NativeSaveOverwriteResponse.Refuse;
			try
			{
				string path = ItemPath(item);
				Console.Error.WriteLine($"Native save dialog '{options.Title}': OnOverwrite item='{path}'.");
				// OnOverwrite may precede OnFileOk. Never allow the
				// shell to confirm replacement of the uncorrected file.
				if (HandleCorrection(dialog, path)) return S_OK;
				response = session.OnOverwrite(path);
			}
			catch (Exception error) { Reject(dialog, error); }
			return S_OK;
		}

		private IntPtr DialogOwner(IFileDialog dialog)
		{
			IntPtr parent = owner;
			try
			{
				// The documented owner for a validation diagnostic is
				// IOleWindow on the file dialog, not the disabled editor.
				if (dialog is IOleWindow window && window.GetWindow(out IntPtr hwnd) >= 0
					&& hwnd != IntPtr.Zero)
					parent = hwnd;
			}
			catch (Exception) { /* Parent fallback still displays the diagnostic. */ }
			return parent;
		}

		private void Reject(IFileDialog dialog, Exception error)
		{
			session.Reset();
			CorrectedSelection = null;
			IntPtr parent = DialogOwner(dialog);
			Console.Error.WriteLine($"Native save dialog '{options.Title}': rejecting, parent=0x{parent.ToInt64():X}: {error}");
			bool shown = MessageBox.TryShowWindows(parent, error.Message, options.Title);
			Console.Error.WriteLine($"Native save dialog '{options.Title}': rejection message returned, shown={shown}.");
		}

		public int OnFolderChanging(IFileDialog dialog, IShellItem folder) { session.Reset(); return S_OK; }
		public int OnFolderChange(IFileDialog dialog) { session.Reset(); return S_OK; }
		public int OnSelectionChange(IFileDialog dialog) { session.Reset(); return S_OK; }
		public int OnTypeChange(IFileDialog dialog)
		{
			if (_handlingTypeChange)
				return S_OK;
			session.Reset();
			if (options.FileNameForTypeChange is null)
				return S_OK;
			_handlingTypeChange = true;
			try
			{
				dialog.GetFileTypeIndex(out uint rawIndex);
				int index = checked((int)rawIndex);
				if (index < 1 || index > options.FileTypes.Count)
					throw new InvalidOperationException("Invalid native file type index.");
				int previousIndex = _typeIndex;
				_typeIndex = index; // Publish state before calling back into COM.
				string oldName = FileName(dialog);
				if (index != previousIndex)
				{
					string newName = options.FileNameForTypeChange(oldName, index);
					if (!string.Equals(oldName, newName, StringComparison.Ordinal))
						dialog.SetFileName(newName);
					Console.Error.WriteLine($"Native Save As type change: {previousIndex} -> {index}, '{oldName}' -> '{newName}', readback='{FileName(dialog)}'.");
				}
				else
					Console.Error.WriteLine($"Native Save As: type {index} unchanged, name='{oldName}'.");
				return S_OK;
			}
			catch (Exception error)
			{
				Reject(dialog, error);
				return S_FALSE;
			}
			finally { _handlingTypeChange = false; }
		}
		public int OnShareViolation(IFileDialog dialog, IShellItem item, out uint response)
		{
			session.Reset();
			response = 0; // FDESVR_DEFAULT
			return S_OK;
		}
	}


}
