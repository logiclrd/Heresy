using System;
using System.Linq;

using Avalonia;

namespace Heresy;

internal static class Program
{
	[STAThread]
	public static int Main(string[] args)
		=> args.FirstOrDefault() == "--midi-diagnostic"
			? MidiDeviceDiagnostic.Run(args[1..])
			: BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

	public static AppBuilder BuildAvaloniaApp()
	{
		var builder = AppBuilder.Configure<App>().UsePlatformDetect();
		// Native Wayland is explicit opt-in while its desktop behaviour
		// is being qualified. Do not silently switch existing X11 users
		// to the native backend, or silently fall back during a test.
		if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("HERESY_WAYLAND") == "1")
			builder.UseWayland();
		return builder;
	}
}
