using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Realtime;
using Heresy.UserInterface;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PlaybackActivityMenuTests
{
	[AvaloniaTest]
	public void IndicatorUsesPhysicalActivityThemeAndSharedCommands()
	{
		var transport = new ProbeTransport();
		var window = new MainWindow(transport)
		{
			RequestedThemeVariant = ThemeVariant.Light,
		};
		window.Show();
		try
		{
			Dispatcher.UIThread.RunJobs();
			var menu = window.GetVisualDescendants().OfType<Menu>().First();
			var items = menu.Items.OfType<MenuItem>().ToArray();
			Assert.That(items, Has.Length.EqualTo(5));
			var playback = items[4];
			Assert.That(DockPanel.GetDock(playback), Is.EqualTo(Dock.Right));
			var dot = (Ellipse)playback.Header!;
			Assert.That(dot.Width, Is.EqualTo(playback.FontSize / 2));
			Assert.That(dot.Height, Is.EqualTo(dot.Width));
			Assert.That(dot.Stroke, Is.Null);
			Assert.That(((ISolidColorBrush)dot.Fill!).Color, Is.EqualTo(Color.FromRgb(128, 128, 128)));
			transport.SetActive(true);
			Dispatcher.UIThread.RunJobs();
			Assert.That(((ISolidColorBrush)dot.Fill!).Color, Is.EqualTo(Color.FromRgb(0, 128, 0)));
			window.RequestedThemeVariant = ThemeVariant.Dark;
			Dispatcher.UIThread.RunJobs();
			Assert.That(((ISolidColorBrush)dot.Fill!).Color, Is.EqualTo(Color.FromRgb(0, 192, 0)));
			transport.SetActive(false);
			Dispatcher.UIThread.RunJobs();
			Assert.That(((ISolidColorBrush)dot.Fill!).Color, Is.EqualTo(Color.FromRgb(128, 128, 128)));
			var commands = playback.Items.OfType<MenuItem>().ToArray();
			Assert.That(commands, Has.Length.EqualTo(3));
			Assert.That(commands[0].Header, Is.EqualTo("_Play song"));
			Assert.That(commands[1].Header, Is.EqualTo("_Restart song"));
			Assert.That(commands[2].Header, Is.EqualTo("_Stop all"));
			Assert.That(commands[0].InputGesture, Is.EqualTo(new KeyGesture(Key.F5)));
			Assert.That(commands[1].InputGesture, Is.EqualTo(Heresy.UserInterface.Keyboard.ApplicationShortcutKeys.Gesture(Key.F5)));
			Assert.That(commands[2].InputGesture, Is.EqualTo(new KeyGesture(Key.F8)));
			Assert.That(commands[0].HotKey, Is.Null);
			Assert.That(commands[1].HotKey, Is.Null);
			Assert.That(commands[2].HotKey, Is.Null);
			commands[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			commands[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			commands[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(transport.Plays, Is.EqualTo(2));
			Assert.That(transport.Stops, Is.EqualTo(1));
		}
		finally { window.Close(); }
	}

	[AvaloniaTest]
	public void PlaybackAcceleratorDoesNotReusePatternsPaneMnemonic()
	{
		var window = new MainWindow(new ProbeTransport());
		window.Show();
		try
		{
			window.UpdateLayout();
			var playback = window.GetVisualDescendants().OfType<Menu>().Single()
				.Items.OfType<MenuItem>().Last();
			var key = new KeyEventArgs
			{
				RoutedEvent = InputElement.KeyDownEvent,
				Key = Key.L,
				KeyModifiers = KeyModifiers.Alt,
				KeySymbol = "l",
			};
			window.RaiseEvent(key);
			Assert.That(key.Handled, Is.True);
			Assert.That(playback.IsSubMenuOpen, Is.True);
		}
		finally { window.Close(); }
	}

	private sealed class ProbeTransport : ISongPlaybackTransport, IAudioOutputActivity
	{
		public bool IsActive { get; private set; }
		public event EventHandler? IsActiveChanged;
		public int Plays { get; private set; }
		public int Stops { get; private set; }
		public void SetActive(bool value)
		{
			IsActive = value;
			IsActiveChanged?.Invoke(this, EventArgs.Empty);
		}
		public Task PlaySongAsync(SongDocument document)
		{
			Plays++;
			return Task.CompletedTask;
		}
		public Task StopAsync()
		{
			Stops++;
			return Task.CompletedTask;
		}
		public Task PlaySequenceAsync(SongDocument document, ObjectId sequenceId,
			SequencePlaybackPosition? startPosition = null) => Task.CompletedTask;
		public Task PlayPatternAsync(SongDocument document, ObjectId patternId,
			int startRow = 0, bool repeat = false) => Task.CompletedTask;
		public Task PlayAdHocAsync(SongDocument document, NoteSchedule schedule) => Task.CompletedTask;
		public Task SendLiveEventAsync(SongDocument document, ChannelTarget target,
			IReadOnlyList<NoteCommand> commands) => Task.CompletedTask;
		public void Dispose() { }
	}
}
