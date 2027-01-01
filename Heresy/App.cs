using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.SDL;
using Heresy.Render.Realtime;
using Heresy.UserInterface;
using Heresy.UserInterface.Startup;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;

namespace Heresy;

public sealed class App : Application
{
	public App()
	{
		this.Name = "Heresy";
	}

	public override void Initialize()
		=> RegisterStyles(Styles);

	/// <summary>
	/// Configures desktop control styles independently of the platform asset
	/// loader so the actual registration can be verified in headless tests.
	/// </summary>
	public static void RegisterStyles(Avalonia.Styling.Styles styles)
	{
		ArgumentNullException.ThrowIfNull(styles);
		styles.Add(new FluentTheme());

		// Match TextBox focus treatment on the ComboBox body, not its popup.
		foreach (string part in new[] { "Background", "HighlightBackground" })
		{
			styles.Add(new Style(x => x.OfType<ComboBox>().Class(":focus-within")
				.Not(y => y.Class(":disabled")).Template().OfType<Border>().Name(part))
			{
				Setters =
				{
					new Setter(Border.BorderBrushProperty,
						new DynamicResourceExtension("TextControlBorderBrushFocused")),
					new Setter(Border.BorderThicknessProperty,
						new DynamicResourceExtension("TextControlBorderThemeThicknessFocused")),
				},
			});
		}

		// AvaloniaEdit requires its own Fluent control templates. Without
		// these styles the scripted Pattern/Sequence editor takes up layout
		// space but its text surface is not rendered.
		Uri editorStyles = new(
			"avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml");
		styles.Add(new StyleInclude(editorStyles)
		{
			Source = editorStyles,
		});

		// Wieslaw Soltes's MIT TreeDataGrid has separate Avalonia templates.
		// Register the control theme with the desktop host before showing an
		// import-plan dialog, just like the AvaloniaEdit styles above.
		Uri treeDataGridStyles = new(
			"avares://TreeDataGrid.Avalonia/Themes/Fluent.axaml");
		styles.Add(new StyleInclude(treeDataGridStyles)
		{
			Source = treeDataGridStyles,
		});
	}

	public override void OnFrameworkInitializationCompleted()
	{
		if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			var keyboardTrace = KeyboardDiagnosticTrace.StartIfEnabled();
			if (keyboardTrace is not null)
				desktop.Exit += (_, _) => keyboardTrace.Dispose();

			// Realtime and export both capture immutable configuration from
			// the same UI-owned selection when a new render starts.
			AudioOutputSettings settings = new(
				AudioOutputPreference.ForCurrentUser());
			AudioOutputWaveformCapture scopeCapture = new();
			// Framework initialization is on the actual native main thread.
			// Prepare before any audio/editor dependency can use MIDI.
			MidiDeviceService midi = MidiDeviceService.Start(action => Dispatcher.UIThread.Post(action));
			MainWindow mainWindow =
				new(
					new LazySongPlaybackTransport(
						() => CreatePlaybackTransport(settings, scopeCapture)),
					settings,
					scopeCapture, midi);
			desktop.MainWindow = mainWindow;
			// The document guard is installed by MainWindow first. Only an
			// approved close starts MIDI teardown, with the main event loop
			// still serviced; never wait synchronously for the native worker.
			bool stoppingMidi = false, midiStopped = false;
			mainWindow.Closing += async (_, e) =>
			{
				if (e.Cancel || midiStopped) return;
				e.Cancel = true;
				if (stoppingMidi) return;
				stoppingMidi = true;
				mainWindow.IsEnabled = false;
				await midi.StopAsync();
				midiStopped = true;
				mainWindow.Close();
			};
			desktop.Exit += (_, _) => { _ = midi.StopAsync(); };

			// The persisted maximization preference is local desktop UI
			// state, never song data. The platform may ignore pre-Show
			// requests, so reaffirm it on Opened before showing the splash.
			MainWindowStatePreference windowPreference =
				MainWindowStatePreference.ForCurrentUser();
			bool? restoredMaximized = windowPreference.Read();
			MainWindowMaximizedTracker maximizedTracker =
				new(restoredMaximized ?? false);
			if (restoredMaximized == true)
				mainWindow.WindowState = WindowState.Maximized;
			mainWindow.Opened += (_, _) =>
			{
				if (restoredMaximized is bool persisted)
				{
					WindowState desired = persisted
						? WindowState.Maximized : WindowState.Normal;
					if (mainWindow.WindowState != desired)
						mainWindow.WindowState = desired;
				}

				// Observe actual window-manager transitions, not the
				// initial restoration or transient minimized/fullscreen
				// states. A maximization toggle is written immediately.
				mainWindow.PropertyChanged += (_, change) =>
				{
					if (change.Property != Window.WindowStateProperty)
						return;
					bool? value = mainWindow.WindowState switch
					{
						WindowState.Maximized => true,
						WindowState.Normal => false,
						_ => null,
					};
					bool? update = maximizedTracker.Record(value);
					if (update is bool maximized)
						windowPreference.TrySave(maximized);
				};
			};

			// The main window remains the application's actual main window;
			// only open the owned, chromeless splash after it has appeared.
			// Dispatcher-posting avoids reentering the initial Show sequence.
			bool splashScheduled = false;
			mainWindow.Opened += (_, _) =>
			{
				if (splashScheduled)
					return;
				splashScheduled = true;
				Dispatcher.UIThread.Post(() =>
				{
					if (mainWindow.IsVisible)
						new StartupSplashWindow(mainWindow).Show(mainWindow);
				}, DispatcherPriority.Loaded);
			};
		}

		base.OnFrameworkInitializationCompleted();
	}

	private static ISongPlaybackTransport CreatePlaybackTransport(
		AudioOutputSettings settings,
		AudioOutputWaveformCapture scopeCapture)
	{
		PlaybackRequestAudioSourceFactory sourceFactory =
			new(() => settings.Current);
		SdlAudioOutputBackend backend = new(scopeCapture);

		return new SongPlaybackTransport(
			backend,
			sourceFactory);
	}
}
