using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;

[assembly: AvaloniaTestApplication(typeof(Heresy.Tests.UserInterface.PatternToolbarTestAppBuilder))]

namespace Heresy.Tests.UserInterface;

/// <summary>
/// Dedicated real-window headless host for toolbar layout, focus, and
/// keyboard tests. Other model-only NUnit tests remain plain tests.
/// </summary>
public sealed class PatternToolbarTestAppBuilder
{
	public static AppBuilder BuildAvaloniaApp()
		=> AppBuilder.Configure<PatternToolbarTestApplication>()
			.UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class PatternToolbarTestApplication : Application
{
	// Match the actual desktop application, including AvaloniaEdit's
	// application-level control themes.
	public override void Initialize() => Heresy.App.RegisterStyles(Styles);
}
