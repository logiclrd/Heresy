using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Threading;

using Heresy.UserInterface.Midi;

namespace Heresy.UserInterface.Dialogs;

public enum MessageBoxIcon
{
	Error,
	Warning,
	Information,
}

/// <summary>
/// Owned acknowledgement and Yes/No confirmation. The public call shape is independent
/// of platform presentation. Keep the Avalonia owner on platforms without a
/// suitable native HWND message box; do not create a second windowing backend
/// or pass a foreign window handle to an SDL_Window API.
/// </summary>
public static class MessageBox
{
	/// <summary>Show on the owner's UI thread and complete when dismissed.</summary>
	public static Task Show(Window owner, string message, string caption)
		=> Show(owner, message, caption, MessageBoxIcon.Error);

	public static async Task Show(Window owner, string message, string caption, MessageBoxIcon icon)
	{
		ArgumentNullException.ThrowIfNull(owner);
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(caption);
		Dispatcher.UIThread.VerifyAccess();
        using var suspension = MidiPreviewWindowContext.Suspend(owner);

		if (OperatingSystem.IsWindows())
		{
			var platform = owner.TryGetPlatformHandle();
			if (platform is not null && platform.Handle != IntPtr.Zero
				&& string.Equals(platform.HandleDescriptor, "HWND", StringComparison.Ordinal)
				&& TryShowWindows(platform.Handle, message, caption, icon))
				return;
		}

		await new ErrorMessageDialog(caption, message).ShowAuditionDialog(owner);
	}

	/// <summary>Ask an explicit Yes/No question; No is the safe default.</summary>
	public static async Task<bool> AskYesNo(Window owner, string message, string caption)
	{
		ArgumentNullException.ThrowIfNull(owner);
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(caption);
		Dispatcher.UIThread.VerifyAccess();
        using var suspension = MidiPreviewWindowContext.Suspend(owner);
		if (OperatingSystem.IsWindows())
		{
			var platform = owner.TryGetPlatformHandle();
			if (platform is not null && platform.Handle != IntPtr.Zero
				&& string.Equals(platform.HandleDescriptor, "HWND", StringComparison.Ordinal))
			{
				bool? result = AskYesNoWindows(platform.Handle, message, caption);
				if (result.HasValue)
					return result.Value;
			}
		}
		return await new ErrorMessageDialog(caption, message, confirm: true).ShowAuditionDialog<bool>(owner);
	}

	/// <summary>Confirm a risky operation with OK/Cancel and Cancel as default.</summary>
	public static async Task<bool> AskOkCancel(Window owner, string message, string caption)
	{
		ArgumentNullException.ThrowIfNull(owner);
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(caption);
		Dispatcher.UIThread.VerifyAccess();
        using var suspension = MidiPreviewWindowContext.Suspend(owner);
		if (OperatingSystem.IsWindows())
		{
			var platform = owner.TryGetPlatformHandle();
			if (platform is not null && platform.Handle != IntPtr.Zero
				&& string.Equals(platform.HandleDescriptor, "HWND", StringComparison.Ordinal))
			{
				int result = MessageBoxW(platform.Handle, message, caption, 0x131); // MB_OKCANCEL | MB_ICONWARNING | MB_DEFBUTTON2
				if (result != 0) return result == 1; // IDOK
			}
		}
		return await new ErrorMessageDialog(caption, message, confirm: true, okCancel: true).ShowAuditionDialog<bool>(owner);
	}

	// Also used by native Common Item Dialog callbacks, whose owner is the
	// actual shell dialog HWND rather than an Avalonia Window.
	[SupportedOSPlatform("windows")]
	internal static bool TryShowWindows(IntPtr owner, string message, string caption,
		MessageBoxIcon icon = MessageBoxIcon.Error)
		=> MessageBoxW(owner, message, caption, WindowsAcknowledgementFlags(icon)) != 0;

	// Native dialog event sinks need confirmation owned by the active HWND,
	// rather than by a disabled Avalonia parent.
	[SupportedOSPlatform("windows")]
	internal static bool? AskYesNoWindows(IntPtr owner, string message, string caption)
	{
		// MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2
		int result = MessageBoxW(owner, message, caption, 0x124);
		return result == 0 ? null : result == 6; // IDYES
	}

	// MB_OK is zero; only the icon bits differ for acknowledgements.
	internal static uint WindowsAcknowledgementFlags(MessageBoxIcon icon) => icon switch
	{
		MessageBoxIcon.Error => 0x10,
		MessageBoxIcon.Warning => 0x30,
		MessageBoxIcon.Information => 0x40,
		_ => throw new ArgumentOutOfRangeException(nameof(icon)),
	};

	[DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
