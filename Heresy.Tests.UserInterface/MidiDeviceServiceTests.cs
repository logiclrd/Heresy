using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;

using Heresy.Core.Assets;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MidiDeviceServiceTests
{
	private static MidiDevicePort Port(long id, MidiPortDirection direction = MidiPortDirection.Input)
		=> new(id, direction, "Duplicate name", "", 0, false, new object());

	[TestCase(0)]
	[TestCase(15)]
	public void NormalizeChannelFamiliesAndBounds(int channel)
	{
		var port = Port(1);
		MidiDeviceEvent N(int family, int a, int b, int length = 3) =>
			new RawMidiReception((byte)(family | channel), (byte)a, (byte)b, length, 123, 42)
				.Normalize(port, 9)!.Value;
		Assert.Multiple(() =>
		{
			Assert.That(N(0x90, 0, 127), Is.EqualTo(new MidiDeviceEvent(port, 9, 42, 123,
				channel, MidiEventKind.NoteOn, 0, 127)));
			Assert.That(N(0x80, 127, 127).Velocity, Is.EqualTo(127));
			Assert.That(N(0x80, 127, 0).Kind, Is.EqualTo(MidiEventKind.NoteOff));
			Assert.That(N(0x90, 127, 0).Kind, Is.EqualTo(MidiEventKind.NoteOff));
			Assert.That(N(0xe0, 0, 0).Value, Is.Zero);
			Assert.That(N(0xe0, 0, 64).Value, Is.EqualTo(8192));
			Assert.That(N(0xe0, 127, 127).Value, Is.EqualTo(16383));
			Assert.That(N(0xe0, 17, 83).Value, Is.EqualTo(10641));
			Assert.That(N(0xc0, 0, 0, 2).Kind, Is.EqualTo(MidiEventKind.ProgramChange));
			Assert.That(N(0xc0, 127, 0, 2).Value, Is.EqualTo(127));
		});
	}

	[TestCase(0x90, 1, 1, 2)]
	[TestCase(0x90, 128, 1, 3)]
	[TestCase(0x80, 1, 128, 3)]
	[TestCase(0xc0, 1, 0, 3)]
	[TestCase(0xc0, 1, 1, 2)]
	[TestCase(0xe0, 1, 1, 4)]
	[TestCase(0x40, 1, 1, 3)]
	[TestCase(0xa0, 1, 1, 3)]
	[TestCase(0xb0, 1, 1, 3)]
	[TestCase(0xd0, 1, 0, 2)]
	[TestCase(0xf0, 1, 1, 3)]
	[TestCase(0xf8, 0, 0, 1)]
	public void MalformedOrUnsupportedMessagesDoNotNormalize(int status, int a, int b, int length)
		=> Assert.That(new RawMidiReception((byte)status, (byte)a, (byte)b, length, 1, 1)
			.Normalize(Port(1), 1), Is.Null);

	[Test]
	public void OrderedEqualTimestampMessagesAreNotCoalescedAndOnlyDeliverOnDispatcher()
	{
		var port = Port(1);
		using var fixture = new Fixture(port);
		var midi = fixture.Service;
		var messages = new List<MidiDeviceEvent>();
		int testThread = Environment.CurrentManagedThreadId;
		midi.MessageReceived += message =>
		{
			Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(testThread));
			messages.Add(message);
		};
		Await(midi.SelectInputAsync(port));
		var route = fixture.Backend.LastInput!;
		route.Receive(0x90, 60, 100, 3, 123, 0);
		route.Receive(0xe0, 17, 83, 3, 123, 1);
		route.Receive(0xe0, 17, 83, 3, 123, 2);
		route.Receive(0x80, 60, 7, 3, 123, 3);
		Wait(() => route.ReadCount == 4);
		Assert.That(messages, Is.Empty);
		fixture.PumpUntil(() => messages.Count == 4);
		Assert.Multiple(() =>
		{
			Assert.That(messages.Select(m => m.Sequence), Is.EqualTo(new ulong[] { 0, 1, 2, 3 }));
			Assert.That(messages.Select(m => m.Timestamp), Is.All.EqualTo(123));
			Assert.That(messages.Select(m => m.Kind), Is.EqualTo(new[] {
				MidiEventKind.NoteOn, MidiEventKind.PitchBend, MidiEventKind.PitchBend, MidiEventKind.NoteOff }));
			Assert.That(messages[3].Velocity, Is.EqualTo(7));
		});
	}

	[Test]
	public void DuplicateNamesAndReorderingNeverRetargetLostSelection()
	{
		var first = Port(1);
		var second = Port(2);
		var output = Port(3, MidiPortDirection.Output);
		using var fixture = new Fixture(first, second, output);
		var midi = fixture.Service;
		Assert.That(midi.State.Input.Port, Is.Null);
		Await(midi.SelectInputAsync(second));
		Await(midi.SelectOutputAsync(output));
		var oldGeneration = midi.State.Input.Generation;
		var route = fixture.Backend.LastInput!;
		fixture.Backend.SetInventory(second, output, first);
		Wait(() => midi.State.Ports[0] == second);
		Assert.That(midi.State.Input.Generation, Is.EqualTo(oldGeneration));
		fixture.Backend.SetInventory(first, output);
		Wait(() => !midi.State.Input.IsConnected);
		Assert.Multiple(() =>
		{
			Assert.That(midi.State.Input.Port, Is.SameAs(second));
			Assert.That(midi.State.Output.IsConnected, Is.True);
			Assert.That(route.DisposeCount, Is.EqualTo(1));
		});
		var replacement = Port(4);
		fixture.Backend.SetInventory(first, replacement, output);
		Wait(() => midi.State.Ports.Contains(replacement));
		Await(midi.SelectInputAsync(second)); // stale exact observation
		Assert.That(midi.State.Input.IsConnected, Is.False);
		Await(midi.SelectInputAsync(replacement));
		Assert.That(midi.State.Input.Generation, Is.Not.EqualTo(oldGeneration));
		Assert.That(midi.State.Input.Port, Is.SameAs(replacement));
		Await(midi.SelectInputAsync(null));
		Assert.That(midi.State.Input.Port, Is.Null);
	}

	[Test]
	public void QueuedOldGenerationIsFencedAndTerminalIsExactlyOnce()
	{
		var port = Port(1);
		using var fixture = new Fixture(port);
		var midi = fixture.Service;
		List<MidiDeviceEvent> messages = [];
		List<MidiInputTermination> terminals = [];
		List<ulong> connected = [];
		midi.MessageReceived += messages.Add;
		midi.InputTerminated += terminals.Add;
		midi.InputConnected += selection => connected.Add(selection.Generation!.Value);
		Await(midi.SelectInputAsync(port));
		var original = midi.State.Input.Generation!.Value;
		var oldRoute = fixture.Backend.LastInput!;
		oldRoute.Receive(0x90, 60, 1, 3, 10, 0);
		Wait(() => oldRoute.ReadCount == 1);
		Await(midi.SelectInputAsync(port));
		var reopened = midi.State.Input.Generation!.Value;
		var newRoute = fixture.Backend.LastInput!;
		oldRoute.Receive(0x80, 60, 0, 3, 20, 1);
		newRoute.Receive(0x90, 61, 1, 3, 20, 0);
		fixture.PumpUntil(() => messages.Count == 1);
		Assert.Multiple(() =>
		{
			Assert.That(messages[0].Generation, Is.EqualTo(reopened));
			Assert.That(connected, Is.EqualTo(new[] { original, reopened }));
			Assert.That(terminals.Select(t => t.Generation), Is.EqualTo(new[] { original }));
			Assert.That(oldRoute.DisposeCount, Is.EqualTo(1));
		});
		newRoute.Lose("Unexpected test removal");
		Wait(() => !midi.State.Input.IsConnected);
		fixture.PumpUntil(() => terminals.Count == 2);
		Await(midi.SelectInputAsync(null));
		fixture.Pump();
		Assert.That(terminals.Count, Is.EqualTo(2));
		Assert.That(newRoute.DisposeCount, Is.EqualTo(1));
	}

	[Test]
	public void ProgramChangeRequiresCurrentIndependentOutputAndValidValues()
	{
		var input = Port(1);
		var output = Port(2, MidiPortDirection.Output);
		using var fixture = new Fixture(input, output);
		var midi = fixture.Service;
		Await(midi.SelectInputAsync(input));
		Await(midi.SelectOutputAsync(output));
		var generation = midi.State.Output.Generation!.Value;
		var route = fixture.Backend.LastOutput!;
		fixture.Backend.LastInput!.Receive(0xc0, 100, 0, 2, 10, 1);
		Wait(() => fixture.Backend.LastInput!.ReadCount == 1);
		Assert.That(route.Sent, Is.Empty);
		Assert.That(Await(midi.SendProgramChangeAsync(generation, 0, 0)), Is.Null);
		Assert.That(Await(midi.SendProgramChangeAsync(generation, 15, 127)), Is.Null);
		Assert.That(Await(midi.SendProgramChangeAsync(generation, 16, 1)), Is.Not.Null);
		Assert.That(Await(midi.SendProgramChangeAsync(generation, 0, -1)), Is.Not.Null);
		Assert.That(route.Sent.ToArray(), Is.EqualTo(new (byte, byte)[] { (0xc0, 0), (0xcf, 127) }));
		Await(midi.SelectOutputAsync(output));
		var replacement = fixture.Backend.LastOutput!;
		Assert.That(Await(midi.SendProgramChangeAsync(generation, 1, 100)), Is.Not.Null);
		Assert.That(replacement.Sent, Is.Empty);
		replacement.FailSend = true;
		Assert.That(Await(midi.SendProgramChangeAsync(midi.State.Output.Generation!.Value, 2, 42)), Is.Not.Null);
		Assert.That(midi.State.Input.IsConnected, Is.True);
		Assert.That(midi.State.Output.IsConnected, Is.False);
		Await(midi.SelectOutputAsync(output));
		var removedGeneration = midi.State.Output.Generation!.Value;
		fixture.Backend.SetInventory(input);
		Wait(() => !midi.State.Output.IsConnected);
		Assert.That(midi.State.Input.IsConnected, Is.True);
		Assert.That(Await(midi.SendProgramChangeAsync(removedGeneration, 0, 42)), Is.Not.Null);
	}

	[Test]
	public void DispatcherOverloadInvalidatesRatherThanSilentlyLosingAnOff()
	{
		var input = Port(1);
		using var fixture = new Fixture(input);
		var midi = fixture.Service;
		int delivered = 0, terminalCount = 0;
		midi.MessageReceived += _ => delivered++;
		midi.InputTerminated += terminal =>
		{
			Assert.That(terminal.Reason, Does.Contain("overload"));
			terminalCount++;
		};
		Await(midi.SelectInputAsync(input));
		var route = fixture.Backend.LastInput!;
		for (ulong i = 0; i < 4100; i++)
			route.Receive(0x90, 60, 1, 3, 10, i);
		Wait(() => !midi.State.Input.IsConnected);
		fixture.PumpUntil(() => terminalCount == 1);
		Assert.That(delivered, Is.Zero);
		Assert.That(route.DisposeCount, Is.EqualTo(1));
	}

	[Test]
	public void UnavailableEmptyAndOpenFailureAreDistinctAndDialogDraftDoesNotSelect()
	{
		using var unavailable = new Fixture(fail: true);
		Assert.That(unavailable.Service.State.Available, Is.False);
		Assert.That(unavailable.Service.State.Status, Does.Contain("fake unavailable"));
		using var empty = new Fixture();
		Assert.That(empty.Service.State.Available, Is.True);
		Assert.That(empty.Service.State.Authoritative, Is.True);
		Assert.That(empty.Service.State.Ports, Is.Empty);
		var port = Port(1);
		using var fixture = new Fixture(port);
		fixture.Backend.FailOpen = true;
		var choices = MidiDeviceDialog.Choices(fixture.Service.State, null, out var initial);
		Assert.That(initial.Port, Is.Null);
		Assert.That(choices.Any(c => c.Port == port), Is.True);
		Assert.That(fixture.Backend.LastInput, Is.Null);
		Await(fixture.Service.SelectInputAsync(port));
		Assert.That(fixture.Service.State.Input.IsConnected, Is.False);
		Assert.That(fixture.Service.State.Input.Status, Does.Contain("open failed"));
	}

	[AvaloniaTest]
	public async Task DialogCancelDoesNotApplyDraftAndExplicitAcceptReturnsExactObservation()
	{
		var input = Port(1);
		using var fixture = new Fixture(input);
		var owner = new Window();
		owner.Show();
		try
		{
			foreach (bool accept in new[] { false, true })
			{
				var dialog = new MidiDeviceDialog(fixture.Service);
				var result = dialog.ShowDialog<MidiDeviceDialog.Selection?>(owner);
				Dispatcher.UIThread.RunJobs();
				var layout = (Grid)dialog.Content!;
				var body = (StackPanel)((ScrollViewer)layout.Children[0]).Content!;
				var combo = body.Children.OfType<ComboBox>().First();
				var choice = combo.Items.Cast<MidiDeviceDialog.Choice>().Single(c => c.Port == input);
				combo.SelectedItem = choice;
				Assert.That(fixture.Backend.LastInput, Is.Null, "Draft never opens a port");
				var buttons = ((StackPanel)layout.Children[1]).Children.OfType<Button>().ToArray();
				var button = buttons.Single(b => accept ? b.IsDefault : b.IsCancel);
				button.Focus();
				ManagedDialogActionOrderTests.Press(dialog, accept ? Key.Enter : Key.Escape,
					accept ? PhysicalKey.Enter : PhysicalKey.Escape);
				// If a ComboBox retained focus, exercise the actual footer
				// role via focused Enter (not a synthetic selection command).
				if (!result.IsCompleted)
				{
					button.Focus();
					ManagedDialogActionOrderTests.Press(dialog, Key.Enter, PhysicalKey.Enter);
				}
				var selection = await result.WaitAsync(TimeSpan.FromSeconds(5));
				if (!accept)
					Assert.That(selection, Is.Null);
				else
					Assert.That(selection!.Input.Port, Is.SameAs(input));
				Assert.That(fixture.Backend.LastInput, Is.Null);
			}
		}
		finally { owner.Close(); }
	}

	[AvaloniaTest]
	public async Task RawProgramChangeAndNotesShareOrderedDispatcherAndExactPressOwnership()
	{
		var port = Port(1);
		var output = Port(2, MidiPortDirection.Output);
		using var fixture = new Fixture(port, output);
		var work = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 1);
		var a = work.Document.AllocateObjectId();
		var b = work.Document.AllocateObjectId();
		work.Document.Add(new SampleDefinition(a, "A", new ExternalAssetReference(Path.GetFullPath("a.wav"))));
		work.Document.Add(new SampleDefinition(b, "B", new ExternalAssetReference(Path.GetFullPath("b.wav"))));
		List<LivePlaybackEvent> events = [];
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var editor = new PatternEditorControl(new Window(), work, pattern, () => { }, _ => { },
			inputAudition: new((_, e) =>
			{
				events.Add(e);
				return e.Commands.Single() is StartDirectPreviewCommand ? gate.Task : Task.CompletedTask;
			}, (_, _) => 1));
		using var router = new MidiPreviewRouter(fixture.Service);
		router.SetBaseTarget(editor);
		Await(fixture.Service.SelectInputAsync(port));
		fixture.Pump();
		var route = fixture.Backend.LastInput!;
		try
		{
			// Program equals a held pitch: it cannot become a synthetic Off.
			route.Receive(0xc0, 0, 0, 2, 100, 1);
			route.Receive(0x90, 60, 127, 3, 100, 2);
			route.Receive(0xc0, 60, 0, 2, 100, 3);
			route.Receive(0xc0, 1, 0, 2, 100, 4);
			route.Receive(0x90, 64, 100, 3, 100, 5);
			route.Receive(0x80, 60, 0, 3, 100, 6);
			fixture.PumpUntil(() => events.Count >= 3);
			Assert.That(events.Count, Is.EqualTo(3));
			Assert.That(pattern.Grid[0, 0]!.SourceId, Is.EqualTo(a));
			Assert.That(pattern.Grid[1, 0]!.SourceId, Is.EqualTo(b));
			Assert.That(((StartDirectPreviewCommand)events[0].Commands.Single()).Start.SourceId, Is.EqualTo(a));
			Assert.That(((StartDirectPreviewCommand)events[1].Commands.Single()).Start.SourceId, Is.EqualTo(b));
			Assert.That(events[2].Target, Is.EqualTo(events[0].Target));
			Assert.That(events[2].Commands.Single(), Is.TypeOf<NoteOffCommand>());

			editor._midiControl.IsChecked = false;
			var refresh = fixture.Service.RefreshAsync();
			fixture.PumpUntil(() => refresh.IsCompleted);
			Await(refresh);
			fixture.Pump();
			Assert.That(editor._midiControl.IsChecked, Is.False, "StateChanged must not reset deliberate preference");
			route.Receive(0xc0, 0, 0, 2, 101, 7);
			route.Receive(0xe0, 0, 0, 3, 101, 8);
			route.Receive(0x90, 67, 127, 3, 101, 9);
			fixture.PumpUntil(() => events.Count >= 6);
			Assert.That(pattern.Grid[2, 0]!.SourceId, Is.EqualTo(b));
			Assert.That(events.Any(e => e.Commands.Single() is SetExternalPreviewPitchCommand), Is.True);
			Assert.That(fixture.Backend.LastOutput, Is.Null);
		}
		finally
		{
			gate.TrySetResult();
			await editor.StopMidiAsync();
		}
	}

	[AvaloniaTest]
	public async Task MainWindowMidiDialogAppliesInputOnlyAndKeepsIndependentOutput()
	{
		var input = new MidiDevicePort(1, MidiPortDirection.Input, "Duplicate name", "", 9, false, new object());
		var otherGroup = Port(3);
		var output = Port(2, MidiPortDirection.Output);
		using var fixture = new Fixture(input, otherGroup, output);
		var window = new MainWindow(new DocumentWorkspace(), null, null, midi: fixture.Service);
		window.Show();
		try
		{
			Dispatcher.UIThread.RunJobs();
			var menu = window.GetVisualDescendants().OfType<Menu>().First();
			var options = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "_Options"));
			var command = options.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "_MIDI Devices..."));
			MidiDeviceDialog Open()
			{
				command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
				Dispatcher.UIThread.RunJobs();
				return window.OwnedWindows.OfType<MidiDeviceDialog>().Single();
			}
			StackPanel Body(MidiDeviceDialog d) => (StackPanel)((ScrollViewer)((Grid)d.Content!).Children[0]).Content!;
			void Close(MidiDeviceDialog d, bool accept)
			{
				var buttons = ((StackPanel)((Grid)d.Content!).Children[1]).Children.OfType<Button>();
				buttons.Single(b => accept ? b.IsDefault : b.IsCancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				Dispatcher.UIThread.RunJobs();
			}
			var dialog = Open();
			var body = Body(dialog);
			var combo = body.Children.OfType<ComboBox>().Single();
			Assert.That(body.Children.OfType<TextBlock>().Any(t => t.Text?.Contains("output", StringComparison.OrdinalIgnoreCase) == true), Is.False);
			Assert.That(combo.Items.Cast<MidiDeviceDialog.Choice>().Any(c => c.Port == output), Is.False);
			combo.SelectedItem = combo.Items.Cast<MidiDeviceDialog.Choice>().Single(c => c.Port == input);
			Close(dialog, false);
			Assert.That(fixture.Backend.LastInput, Is.Null);
			dialog = Open();
			combo = Body(dialog).Children.OfType<ComboBox>().Single();
			combo.SelectedItem = combo.Items.Cast<MidiDeviceDialog.Choice>().Single(c => c.Port == input);
			var bend = Body(dialog).Children.OfType<TextBox>().Single();
			bend.Text = "97";
			Close(dialog, true);
			Assert.That(dialog.IsVisible, Is.True);
			bend.Text = "12";
			Close(dialog, true);
			await Task.Run(() => Wait(() => fixture.Service.State.Input.IsConnected));
			fixture.Pump();
			Assert.That(fixture.Service.State.Input.Port, Is.SameAs(input), "exact group observation");
			Assert.That(fixture.Backend.LastOutput, Is.Null);

			Await(fixture.Service.SelectOutputAsync(output));
			var independent = fixture.Service.State.Output;
			var path = fixture.Backend.LastOutput!;
			dialog = Open();
			combo = Body(dialog).Children.OfType<ComboBox>().Single();
			Assert.That(((MidiDeviceDialog.Choice)combo.SelectedItem!).Keep, Is.True);
			Assert.That(Body(dialog).Children.OfType<TextBox>().Single().Text, Is.EqualTo("12"));
			var inputGeneration = fixture.Service.State.Input.Generation;
			Close(dialog, true);
			Dispatcher.UIThread.RunJobs();
			Assert.That(fixture.Service.State.Input.Generation, Is.EqualTo(inputGeneration));
			dialog = Open();
			combo = Body(dialog).Children.OfType<ComboBox>().Single();
			combo.SelectedItem = combo.Items.Cast<MidiDeviceDialog.Choice>().Single(c => c.Port is null);
			Close(dialog, true);
			await Task.Run(() => Wait(() => !fixture.Service.State.Input.IsConnected));
			fixture.Pump();
			Assert.That(fixture.Service.State.Output, Is.EqualTo(independent));
			Assert.That(path.DisposeCount, Is.Zero);
			Assert.That(path.Sent, Is.Empty);
		}
		finally
		{
			foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
			window.Close();
		}
	}

	[Test]
	public void ShutdownCancelsPendingOpenAndDoesNotPublishAConnection()
	{
		var port = Port(1);
		using var fixture = new Fixture(port);
		fixture.Backend.BlockOpen = true;
		int connected = 0;
		fixture.Service.InputConnected += _ => connected++;
		var pending = fixture.Service.SelectInputAsync(port);
		Wait(() => fixture.Backend.OpenEntered);
		var stopped = fixture.Service.StopAsync();
		fixture.PumpUntil(() => stopped.IsCompleted);
		Assert.That(pending.IsCanceled, Is.True);
		Assert.That(connected, Is.Zero);
		Assert.That(fixture.Backend.DisposeCount, Is.EqualTo(1));
	}

	[Test]
	public void NonAuthoritativeHistoryFencesRoutesAndRefreshNeverReconnects()
	{
		var port = Port(1);
		using var fixture = new Fixture(port);
		Await(fixture.Service.SelectInputAsync(port));
		fixture.Backend.InvalidateInventory();
		Wait(() => !fixture.Service.State.Input.IsConnected);
		Assert.That(fixture.Service.State.Authoritative, Is.False);
		Assert.That(fixture.Service.State.Available, Is.True);
		fixture.Backend.SetInventory(port);
		var refresh = fixture.Service.RefreshAsync();
		fixture.PumpUntil(() => refresh.IsCompleted);
		Await(refresh);
		Assert.That(fixture.Service.State.Authoritative, Is.True);
		Assert.That(fixture.Service.State.Input.Generation, Is.Null);
		Assert.That(fixture.Service.State.Input.Port, Is.SameAs(port));
	}

	[Test]
	public void RepeatedOpenAndStopDisposeAllRoutesAndPublishTermination()
	{
		var port = Port(1);
		using var fixture = new Fixture(port);
		List<FakeRoute> routes = [];
		List<ulong> terminals = [];
		fixture.Service.InputTerminated += e => terminals.Add(e.Generation);
		for (int i = 0; i < 50; i++)
		{
			Await(fixture.Service.SelectInputAsync(port));
			routes.Add(fixture.Backend.LastInput!);
			fixture.Pump();
		}
		var stopped = fixture.Service.StopAsync();
		fixture.PumpUntil(() => stopped.IsCompleted);
		Assert.That(routes.Select(r => r.DisposeCount), Is.All.EqualTo(1));
		Assert.That(terminals.Distinct().Count(), Is.EqualTo(50));
		Assert.That(fixture.Backend.DisposeCount, Is.EqualTo(1));
	}

	private static void Wait(Func<bool> condition)
		=> Assert.That(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)), Is.True, "Worker timed out");

	private static void Await(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
	private static T Await<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

	private sealed class Fixture : IDisposable
	{
		private readonly ConcurrentQueue<Action> _dispatcher = new();
		internal FakeBackend Backend { get; }
		internal MidiDeviceService Service { get; }
		internal Fixture(params MidiDevicePort[] ports) : this(false, ports) { }
		internal Fixture(bool fail, params MidiDevicePort[] ports)
		{
			Backend = new(ports);
			Service = new(() => fail ? throw new MidiBackendException("fake unavailable") : Backend,
				_dispatcher.Enqueue);
			Await(Service.Started);
		}
		internal void Pump()
		{
			while (_dispatcher.TryDequeue(out var action)) action();
		}
		internal void PumpUntil(Func<bool> condition) => Wait(() => { Pump(); return condition(); });
		public void Dispose()
		{
			var stop = Service.StopAsync();
			PumpUntil(() => stop.IsCompleted);
			Await(stop);
		}
	}

	private sealed class FakeBackend : IMidiBackend
	{
		private MidiInventorySnapshot _inventory;
		private int _changed;
		internal FakeRoute? LastInput, LastOutput;
		internal bool FailOpen, BlockOpen;
		internal volatile bool OpenEntered;
		internal int DisposeCount;
		internal FakeBackend(MidiDevicePort[] ports) =>
			_inventory = new(true, ports.ToImmutableArray(), "Fake available.");
		internal void SetInventory(params MidiDevicePort[] ports)
		{
			Volatile.Write(ref _inventory, new(true, ports.ToImmutableArray(), "Fake available."));
			Interlocked.Exchange(ref _changed, 1);
		}
		internal void InvalidateInventory()
		{
			Volatile.Write(ref _inventory, new(false, [], "History lost."));
			Interlocked.Exchange(ref _changed, 1);
		}
		public MidiInventorySnapshot GetInventory() => Volatile.Read(ref _inventory);
		public bool DrainTopology() => Interlocked.Exchange(ref _changed, 0) == 1;
		public void Refresh() => Interlocked.Exchange(ref _changed, 1);
		public IMidiRoute Open(MidiDevicePort port, CancellationToken stop)
		{
			if (BlockOpen)
			{
				OpenEntered = true;
				stop.WaitHandle.WaitOne();
				stop.ThrowIfCancellationRequested();
			}
			if (FailOpen || !GetInventory().Ports.Contains(port)) throw new MidiBackendException("open failed");
			var route = new FakeRoute();
			if (port.Direction == MidiPortDirection.Input) LastInput = route;
			else LastOutput = route;
			return route;
		}
		public void Dispose() => Interlocked.Increment(ref DisposeCount);
	}

	private sealed class FakeRoute : IMidiRoute
	{
		private readonly ConcurrentQueue<RawMidiReception> _queue = new();
		private string? _terminal;
		internal readonly ConcurrentQueue<(byte, byte)> Sent = new();
		internal int ReadCount, DisposeCount;
		internal bool FailSend;
		internal void Receive(byte status, byte a, byte b, int length, long timestamp, ulong sequence)
			=> _queue.Enqueue(new(status, a, b, length, timestamp, sequence));
		internal void Lose(string reason) => Volatile.Write(ref _terminal, reason);
		public string? Terminal => Volatile.Read(ref _terminal);
		public RawMidiReception? TryRead()
		{
			if (!_queue.TryDequeue(out var raw)) return null;
			Interlocked.Increment(ref ReadCount);
			return raw;
		}
		public void SendProgramChange(byte channel, byte program)
		{
			if (FailSend) throw new MidiBackendException("send failed");
			Sent.Enqueue(((byte)(0xc0 | channel), program));
		}
		public void Dispose() => Interlocked.Increment(ref DisposeCount);
	}
}
