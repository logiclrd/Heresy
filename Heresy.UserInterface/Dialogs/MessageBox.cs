using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Threading;

namespace Heresy.UserInterface.Dialogs;

/// <summary>
/// Owned, OK-only error acknowledgement. The public call shape is independent
/// of platform presentation. Keep the Avalonia owner on platforms without a
/// suitable native HWND message box; do not create a second windowing backend
/// or pass a foreign window handle to an SDL_Window API.
/// </summary>
public static class MessageBox
{
	/// <summary>Show on the owner's UI thread and complete when dismissed.</summary>
	public static Task Show(Window owner, string message, string caption)
	{
		ArgumentNullException.ThrowIfNull(owner);
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(caption);
		Dispatcher.UIThread.VerifyAccess();

		if (OperatingSystem.IsWindows())
		{
			var platform = owner.TryGetPlatformHandle();
			if (platform is not null && platform.Handle != IntPtr.Zero
				&& string.Equals(platform.HandleDescriptor, "HWND", StringComparison.Ordinal)
				&& TryShowWindows(platform.Handle, message, caption))
				return Task.CompletedTask;
		}

		return new ErrorMessageDialog(caption, message).ShowDialog(owner);
	}

	// Also used by native Common Item Dialog callbacks, whose owner is the
	// actual shell dialog HWND rather than an Avalonia Window.
	[SupportedOSPlatform("windows")]
	internal static bool TryShowWindows(IntPtr owner, string message, string caption)
		=> MessageBoxW(owner, message, caption, 0x10) != 0; // MB_OK | MB_ICONERROR

	[DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
