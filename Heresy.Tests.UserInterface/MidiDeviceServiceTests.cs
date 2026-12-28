using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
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
	private static MidiDevicePort Port(long id, MidiPortDirection direction = MidiPortDirection.Input,
		long? endpoint = null, int group = 0, bool unknown = false, string name = "Duplicate name",
		object? token = null)
		=> new(id, endpoint ?? id, direction, name, "", group, unknown, token ?? new object());

	private static void ChooseEndpoint(MidiDeviceDialog dialog, long? endpointId)
		=> dialog.EndpointSelector.SelectedItem = dialog.EndpointSelector.Items.Cast<MidiDeviceDialog.EndpointChoice>()
			.Single(c => !c.Pinned && c.EndpointId == endpointId);

	private static void ChooseGroup(MidiDeviceDialog dialog, int group)
		=> dialog.GroupSelector.SelectedItem = dialog.GroupSelector.Items.Cast<MidiDeviceDialog.GroupChoice>()
			.Single(c => c.Port.Group == group);

	private static MidiDevicePort? ShownGroup(MidiDeviceDialog dialog)
		=> (dialog.GroupSelector.SelectedItem as MidiDeviceDialog.GroupChoice)?.Port;

	private static void Accept(MidiDeviceDialog dialog)
		=> ((StackPanel)((Grid)dialog.Content!).Children[1]).Children.OfType<Button>().Single(b => b.IsDefault)
			.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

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
		var port = Port(1, group: 9);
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
			Assert.That(messages[0].Port, Is.SameAs(port));
			Assert.That(messages[0].Port.Group, Is.EqualTo(9));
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
		var choices = MidiDeviceDialog.Choices(fixture.Service.State);
		Assert.That(choices[0].Groups, Is.Empty);
		Assert.That(choices.Any(c => c.Groups.Contains(port)), Is.True);
		Assert.That(fixture.Backend.LastInput, Is.Null);
		Await(fixture.Service.SelectInputAsync(port));
		Assert.That(fixture.Service.State.Input.IsConnected, Is.False);
		Assert.That(fixture.Service.State.Input.Status, Does.Contain("open failed"));
	}

	[Test]
	public void EndpointProjectionPreservesEligibleGroupsAndDuplicatePresences()
	{
		var many = Enumerable.Range(0, 16).Reverse()
			.Select(g => Port(100 + g, endpoint: 10, group: g, unknown: true)).ToArray();
		var sparse = new[] { Port(202, endpoint: 20, group: 2), Port(211, endpoint: 20, group: 11, unknown: true) };
		var single = Port(300, endpoint: 30);
		var nonzero = Port(407, endpoint: 40, group: 7);
		var output = Port(500, MidiPortDirection.Output, endpoint: 10);
		using var fixture = new Fixture([.. many, .. sparse.Reverse(), nonzero, output, single]);
		var state = fixture.Service.State;
		var choices = MidiDeviceDialog.Choices(state);
		Assert.That(choices.Length, Is.EqualTo(5));
		Assert.That(choices[0].Label, Is.EqualTo("None"));
		Assert.That(choices.Select(c => c.Label).Distinct().Count(), Is.EqualTo(choices.Length));
		Assert.That(choices.SelectMany(c => c.Groups), Is.EquivalentTo(state.Ports.Where(p => p != output)));
		Assert.That(choices.Single(c => c.EndpointId == 10).Groups.Select(p => p.Group),
			Is.EqualTo(Enumerable.Range(0, 16)));
		Assert.That(choices.Single(c => c.EndpointId == 10).Groups.Select(p => p.UnknownSupport), Is.All.True);
		Assert.That(choices.Single(c => c.EndpointId == 20).Groups, Is.EqualTo(sparse));
		Assert.That(choices.Single(c => c.EndpointId == 30).Groups, Is.EqualTo(new[] { single }));
		Assert.That(choices.Single(c => c.EndpointId == 40).Groups, Is.EqualTo(new[] { nonzero }));
		Assert.That(state.Ports.Length, Is.EqualTo(21), "Raw per-group inventory and independent output");
		Assert.That(nonzero.ToString(), Does.Contain("group 7").And.Contain("[#407]"));
		Assert.That(many[0].ToString(), Does.Contain("support unknown"));

		// The actual adapter uses this mask filter, not an OS-specific range.
		ushort addressable = (1 << 2) | (1 << 7) | (1 << 11);
		ushort unsupported = (1 << 7) | (1 << 14);
		Assert.That(Enumerable.Range(0, 16).Where(g => DqdMidiBackend.IsEligibleGroup(addressable, unsupported, g)),
			Is.EqualTo(new[] { 2, 11 }));

		// Same fake provider presence despite rename/reorder; new presence
		// with the old name remains independent. Keep raw descriptors.
		var renamed = sparse.Select(p => Port(p.Id, endpoint: p.EndpointId, group: p.Group,
			name: "Renamed", unknown: p.UnknownSupport, token: p.Token)).ToArray();
		var replacement = Port(600, endpoint: 60);
		fixture.Backend.SetInventory([replacement, .. renamed.Reverse(), .. many, output, single]);
		Wait(() => fixture.Service.State.Ports.Contains(replacement));
		choices = MidiDeviceDialog.Choices(fixture.Service.State);
		Assert.That(choices.Single(c => c.EndpointId == 20).Label, Is.EqualTo("Renamed"));
		Assert.That(choices.Single(c => c.EndpointId == 20).Groups, Is.EqualTo(renamed));
		Assert.That(choices.Any(c => c.EndpointId == 40), Is.False);
		Assert.That(choices.Single(c => c.EndpointId == 60).Groups, Is.EqualTo(new[] { replacement }));
	}

	[AvaloniaTest]
	public async Task DialogLayoutShowsOnlyActualGroupChoicesAndIndependentKeyboardControls()
	{
		var many = Enumerable.Range(0, 16).Reverse()
			.Select(g => Port(100 + g, endpoint: 10, group: g, unknown: true)).ToArray();
		var sparse = new[] { Port(211, endpoint: 20, group: 11), Port(202, endpoint: 20, group: 2) };
		var single = Port(300, endpoint: 30);
		var nonzero = Port(407, endpoint: 40, group: 7);
		using var fixture = new Fixture([.. many, .. sparse, single, nonzero]);
		var owner = new Window { Width = 800, Height = 600 };
		owner.Show();
		var dialog = new MidiDeviceDialog(fixture.Service);
		try
		{
			var result = dialog.ShowDialog<MidiDeviceDialog.Selection?>(owner);
			void Settle()
			{
				Dispatcher.UIThread.RunJobs();
				dialog.UpdateLayout();
			}
			Settle();
			var endpoint = dialog.EndpointSelector;
			var group = dialog.GroupSelector;
			var grid = (Grid)endpoint.Parent!;
			Assert.That(grid.ColumnDefinitions[0].Width.IsStar, Is.True);
			Assert.That(grid.ColumnDefinitions[1].Width.IsAuto, Is.True);
			Assert.That(AutomationProperties.GetName(endpoint), Is.EqualTo("MIDI input endpoint"));
			Assert.That(AutomationProperties.GetName(group), Is.EqualTo("MIDI input group"));
			void AssertHidden()
			{
				Settle();
				Assert.That(group.IsVisible, Is.False);
				Assert.That(endpoint.Bounds.Width, Is.EqualTo(grid.Bounds.Width).Within(1));
			}
			void AssertSplit()
			{
				Settle();
				Assert.That(group.IsVisible, Is.True);
				Assert.That(endpoint.Bounds.Width, Is.GreaterThan(0));
				Assert.That(group.Bounds.Width, Is.GreaterThan(0));
				Assert.That(group.Bounds.Left, Is.GreaterThanOrEqualTo(endpoint.Bounds.Right));
				Assert.That(group.Bounds.Right, Is.EqualTo(grid.Bounds.Width).Within(1));
			}
			AssertHidden();
			ChooseEndpoint(dialog, single.EndpointId);
			AssertHidden();
			Assert.That(ShownGroup(dialog), Is.SameAs(single));
			ChooseEndpoint(dialog, nonzero.EndpointId);
			AssertHidden();
			Assert.That(ShownGroup(dialog), Is.SameAs(nonzero));
			ChooseEndpoint(dialog, 10);
			AssertSplit();
			Assert.That(group.Items.Cast<MidiDeviceDialog.GroupChoice>().Select(c => c.ToString()), Is.EqualTo(Enumerable.Range(0, 16).Select(g => $"Group {g}")));
			Assert.That(ShownGroup(dialog)!.Group, Is.EqualTo(7), "Carry over the implicit nonzero group");
			Assert.That(dialog.Draft.Port, Is.SameAs(many.Single(p => p.Group == 7)));
			Assert.That(dialog.DraftStatus.Text, Does.Contain("support unknown"));
			var point = group.TranslatePoint(new Point(group.Bounds.Width / 2, group.Bounds.Height / 2), dialog)!.Value;
			dialog.MouseDown(point, MouseButton.Left);
			dialog.MouseUp(point, MouseButton.Left);
			Assert.That(group.IsDropDownOpen, Is.True);
			Assert.That(endpoint.IsDropDownOpen, Is.False);
			group.IsDropDownOpen = false;
			Settle();
			Assert.That(endpoint.Focus(), Is.True);
			ManagedDialogActionOrderTests.Press(dialog, Key.Tab, PhysicalKey.Tab);
			Assert.That(dialog.FocusManager!.GetFocusedElement(), Is.SameAs(group));
			ManagedDialogActionOrderTests.Press(dialog, Key.Down, PhysicalKey.ArrowDown);
			Assert.That(ShownGroup(dialog)!.Group, Is.EqualTo(8));
			Assert.That(dialog.Draft.Port, Is.SameAs(ShownGroup(dialog)));
			ChooseEndpoint(dialog, 20);
			AssertSplit();
			Assert.That(group.Items.Cast<MidiDeviceDialog.GroupChoice>().Select(c => c.ToString()), Is.EqualTo(new[] { "Group 2", "Group 11" }));
			Assert.That(ShownGroup(dialog)!.Group, Is.EqualTo(2), "Group 8 is not available; use the lowest offered group");
			ChooseGroup(dialog, 11);
			ChooseEndpoint(dialog, 10);
			Assert.That(dialog.Draft.Port, Is.SameAs(many.Single(p => p.Group == 11)));
			ChooseEndpoint(dialog, 20);
			Assert.That(dialog.Draft.Port, Is.SameAs(sparse.Single(p => p.Group == 11)));
			dialog.Width = dialog.MinWidth;
			dialog.Height = dialog.MinHeight;
			AssertSplit();
			ChooseEndpoint(dialog, null);
			AssertHidden();
			Assert.That(ShownGroup(dialog), Is.Null);
			ChooseEndpoint(dialog, 10);
			Assert.That(ShownGroup(dialog)!.Group, Is.Zero, "None has no previous group to retain");
			ChooseEndpoint(dialog, null);
			AssertHidden();
			Assert.That(fixture.Backend.OpenAttempts, Is.Empty);
			var cancel = ((StackPanel)((Grid)dialog.Content!).Children[1]).Children.OfType<Button>().Single(b => b.IsCancel);
			cancel.Focus();
			ManagedDialogActionOrderTests.Press(dialog, Key.Escape, PhysicalKey.Escape);
			Assert.That(await result.WaitAsync(TimeSpan.FromSeconds(5)), Is.Null);
		}
		finally { dialog.Close(); owner.Close(); }
	}

	[AvaloniaTest]
	public async Task DialogKeepAndExactDraftSurviveTopologyAndNativeGroupIncarnationChanges()
	{
		var zero = Port(1, endpoint: 10);
		var nine = Port(2, endpoint: 10, group: 9, unknown: true);
		var output = Port(3, MidiPortDirection.Output);
		using var fixture = new Fixture(zero, nine, output);
		var midi = fixture.Service;
		Await(midi.SelectInputAsync(nine));
		Await(midi.SelectOutputAsync(output));
		var independent = midi.State.Output;
		var originalGeneration = midi.State.Input.Generation;
		var originalRoute = fixture.Backend.LastInput!;
		var owner = new Window();
		owner.Show();
		var dialog = new MidiDeviceDialog(midi);
		try
		{
			var result = dialog.ShowDialog<MidiDeviceDialog.Selection?>(owner);
			Dispatcher.UIThread.RunJobs();
			Assert.That(ShownGroup(dialog), Is.SameAs(nine));
			Assert.That(dialog.Draft.Keep, Is.True);

			var renamed = Port(nine.Id, endpoint: nine.EndpointId, group: 9, name: "Renamed", token: nine.Token);
			var renamedZero = Port(zero.Id, endpoint: zero.EndpointId, name: "Renamed", token: zero.Token);
			fixture.Backend.SetInventory(renamed, output, renamedZero);
			fixture.PumpUntil(() => ReferenceEquals(ShownGroup(dialog), renamed));
			Assert.That(dialog.Draft.Keep, Is.True);
			Assert.That(midi.State.Input.Port, Is.SameAs(nine));
			Assert.That(midi.State.Input.Generation, Is.EqualTo(originalGeneration));
			Assert.That(dialog.EndpointSelector.SelectedItem!.ToString(), Is.EqualTo("Renamed"));

			// Explicit re-choice is a draft even when the displayed value
			// is unchanged. A new group incarnation may retain its route ID.
			dialog.SelectAgain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(dialog.Draft.Port, Is.SameAs(renamed));
			Assert.That(dialog.Draft.Keep, Is.False);
			var replacement = Port(nine.Id, endpoint: nine.EndpointId, group: 9, name: "Renamed");
			originalRoute.Lose("Group incarnation retired.");
			fixture.Backend.SetInventory(renamedZero, replacement, output);
			fixture.PumpUntil(() => !midi.State.Input.IsConnected && ReferenceEquals(ShownGroup(dialog), replacement));
			Assert.That(dialog.Draft.Port, Is.SameAs(renamed));
			Assert.That(dialog.DraftStatus.Text, Does.Contain("Original observation retained"));
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));

			fixture.Backend.SetInventory(renamedZero, output);
			fixture.PumpUntil(() => dialog.EndpointSelector.SelectedItem is MidiDeviceDialog.EndpointChoice { Pinned: true });
			Assert.That(dialog.GroupSelector.IsVisible, Is.False);
			Assert.That(dialog.DraftStatus.Text, Does.Contain("not in current inventory"));
			Assert.That(dialog.EndpointSelector.Items.Cast<MidiDeviceDialog.EndpointChoice>()
				.Single(c => c.EndpointId == zero.EndpointId).Groups, Is.EqualTo(new[] { renamedZero }));
			ChooseEndpoint(dialog, zero.EndpointId);
			Assert.That(dialog.GroupSelector.IsVisible, Is.False);
			Assert.That(dialog.Draft.Port, Is.SameAs(renamedZero));
			dialog.KeepCurrent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(dialog.Draft.Keep, Is.True);
			Assert.That(dialog.EndpointSelector.SelectedItem, Is.TypeOf<MidiDeviceDialog.EndpointChoice>());
			Assert.That(((MidiDeviceDialog.EndpointChoice)dialog.EndpointSelector.SelectedItem!).Pinned, Is.True);
			Assert.That(midi.State.Input.Port, Is.SameAs(nine));

			// Deliberately choose the returned group. New descriptor retained
			// through nonauthoritative, empty and distinct-presence snapshots.
			var returned = Port(12, endpoint: 10, group: 9, name: "Renamed");
			fixture.Backend.SetInventory(renamedZero, returned, output);
			fixture.PumpUntil(() => dialog.EndpointSelector.Items.Cast<MidiDeviceDialog.EndpointChoice>()
				.Any(c => c.Groups.Contains(returned)));
			Assert.That(((MidiDeviceDialog.EndpointChoice)dialog.EndpointSelector.SelectedItem!).Pinned, Is.True);
			ChooseEndpoint(dialog, returned.EndpointId);
			Assert.That(dialog.Draft.Port, Is.SameAs(returned),
				"Deliberate choice carries the pinned group number, not its old route observation");

			fixture.Backend.InvalidateInventory();
			fixture.PumpUntil(() => !midi.State.Authoritative
				&& dialog.EndpointSelector.SelectedItem is MidiDeviceDialog.EndpointChoice { Pinned: true });
			Assert.That(dialog.EndpointSelector.Items.Count, Is.EqualTo(2));
			Assert.That(dialog.Draft.Port, Is.SameAs(returned));
			Assert.That(dialog.GroupSelector.IsVisible, Is.False);
			Assert.That(dialog.SelectAgain.IsEnabled, Is.False);
			fixture.Backend.SetInventory();
			fixture.PumpUntil(() => midi.State.Authoritative && midi.State.Ports.IsEmpty);
			Assert.That(dialog.Draft.Port, Is.SameAs(returned));
			var newPresence = Port(20, endpoint: 20, group: 9, name: "Renamed");
			fixture.Backend.SetInventory(newPresence);
			fixture.PumpUntil(() => dialog.EndpointSelector.Items.Cast<MidiDeviceDialog.EndpointChoice>().Any(c => c.EndpointId == 20));
			Assert.That(dialog.Draft.Port, Is.SameAs(returned));
			Assert.That(((MidiDeviceDialog.EndpointChoice)dialog.EndpointSelector.SelectedItem!).Pinned, Is.True);
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));

			// The old route is absent, so the service rejects its exact ID
			// without even asking the backend to open the new presence.
			Accept(dialog);
			var selection = await result.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.That(selection!.Input.Keep, Is.False);
			Assert.That(selection.Input.Port, Is.SameAs(returned));
			Await(midi.SelectInputAsync(selection.Input.Port));
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));
			Assert.That(midi.State.Input.Port, Is.SameAs(returned));
			Assert.That(midi.State.Input.IsConnected, Is.False);
			Assert.That(midi.State.Input.Status, Does.Contain("no longer available"));

			// Nonauthoritative history intentionally fences output too, and
			// restoration never implicitly reopens it.
			Assert.That(midi.State.Output.Port, Is.SameAs(independent.Port));
			Assert.That(midi.State.Output.IsConnected, Is.False);

		}
		finally { dialog.Close(); owner.Close(); }
	}

	[AvaloniaTest]
	public async Task SameRouteIdNewGroupEpochRequiresExactFreshChoiceAfterStaleOpen()
	{
		var input = Port(1, endpoint: 10, group: 9);
		var output = Port(2, MidiPortDirection.Output);
		using var fixture = new Fixture(input, output);
		var midi = fixture.Service;
		Await(midi.SelectInputAsync(input));
		Await(midi.SelectOutputAsync(output));
		var outputSelection = midi.State.Output;
		var generation = midi.State.Input.Generation;
		var owner = new Window();
		owner.Show();
		var dialog = new MidiDeviceDialog(midi);
		try
		{
			var result = dialog.ShowDialog<MidiDeviceDialog.Selection?>(owner);
			Dispatcher.UIThread.RunJobs();
			dialog.SelectAgain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			var newer = Port(input.Id, endpoint: input.EndpointId, group: input.Group);
			fixture.Backend.LastInput!.Lose("Group incarnation retired.");
			fixture.Backend.SetInventory(newer, output);
			fixture.PumpUntil(() => !midi.State.Input.IsConnected && ReferenceEquals(ShownGroup(dialog), newer));
			Assert.That(dialog.Draft.Port, Is.SameAs(input));
			Assert.That(dialog.DraftStatus.Text, Does.Contain("Original observation retained"));
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));
			Accept(dialog);
			var selection = await result.WaitAsync(TimeSpan.FromSeconds(5));
			Await(midi.SelectInputAsync(selection!.Input.Port));
			Assert.That(fixture.Backend.OpenAttempts.Last(), Is.SameAs(input));
			Assert.That(midi.State.Input.Port, Is.SameAs(input));
			Assert.That(midi.State.Input.IsConnected, Is.False);
			Assert.That(midi.State.Input.Status, Does.Contain("open failed"));

			var reconnect = new MidiDeviceDialog(midi);
			try
			{
				var reselected = reconnect.ShowDialog<MidiDeviceDialog.Selection?>(owner);
				Dispatcher.UIThread.RunJobs();
				Assert.That(reconnect.Draft.Keep, Is.True);
				Assert.That(ShownGroup(reconnect), Is.SameAs(newer));
				Assert.That(reconnect.GroupSelector.IsVisible, Is.False);
				reconnect.SelectAgain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(3));
				Accept(reconnect);
				var chosen = await reselected.WaitAsync(TimeSpan.FromSeconds(5));
				Assert.That(chosen!.Input.Port, Is.SameAs(newer));
				Await(midi.SelectInputAsync(chosen.Input.Port));
				Assert.That(midi.State.Input.Port, Is.SameAs(newer));
				Assert.That(midi.State.Input.IsConnected, Is.True);
				Assert.That(midi.State.Input.Generation, Is.Not.EqualTo(generation));
				Assert.That(midi.State.Output, Is.EqualTo(outputSelection));
				List<MidiDeviceEvent> events = [];
				midi.MessageReceived += events.Add;
				fixture.Backend.LastInput!.Receive(0x90, 60, 100, 3, 42, 1);
				fixture.PumpUntil(() => events.Count == 1);
				Assert.That(events[0].Port, Is.SameAs(newer));
				Assert.That(events[0].Port.Group, Is.EqualTo(9));
				Assert.That(events[0].Generation, Is.EqualTo(midi.State.Input.Generation));
			}
			finally { reconnect.Close(); }
		}
		finally { dialog.Close(); owner.Close(); }
	}

	[AvaloniaTest]
	public async Task KeepFollowsLatestCurrentSelectionButExplicitNoneAndRefreshDoNotSelect()
	{
		var first = Port(1, group: 9);
		var second = Port(2);
		using var fixture = new Fixture(first, second);
		var midi = fixture.Service;
		var owner = new Window();
		owner.Show();
		var dialog = new MidiDeviceDialog(midi);
		try
		{
			var result = dialog.ShowDialog<MidiDeviceDialog.Selection?>(owner);
			Dispatcher.UIThread.RunJobs();
			Assert.That(dialog.Draft.Keep, Is.True);
			Assert.That(ShownGroup(dialog), Is.Null);
			Await(midi.SelectInputAsync(first));
			fixture.PumpUntil(() => ReferenceEquals(ShownGroup(dialog), first));
			Assert.That(dialog.Draft.Keep, Is.True);
			ChooseEndpoint(dialog, null);
			Assert.That(dialog.Draft.Keep, Is.False);
			Await(midi.SelectInputAsync(second));
			fixture.Pump();
			Assert.That(ShownGroup(dialog), Is.Null);
			dialog.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			fixture.PumpUntil(() => Volatile.Read(ref fixture.Backend.RefreshCount) > 0);
			Assert.That(dialog.Draft.Keep, Is.False);
			Assert.That(dialog.Draft.Port, Is.Null);
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));
			dialog.KeepCurrent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(dialog.Draft.Keep, Is.True);
			Assert.That(ShownGroup(dialog), Is.SameAs(second));
			Accept(dialog);
			var selection = await result.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.That(selection!.Input.Keep, Is.True);
			Assert.That(midi.State.Input.Port, Is.SameAs(second));
			Assert.That(midi.State.Input.IsConnected, Is.True);
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));
		}
		finally { dialog.Close(); owner.Close(); }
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
				ChooseEndpoint(dialog, input.EndpointId);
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
		var input = new MidiDevicePort(1, 1, MidiPortDirection.Input, "Duplicate name", "", 9, false, new object());
		var otherGroup = Port(3, endpoint: input.EndpointId);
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
			Assert.That(body.Children.OfType<TextBlock>().Any(t => t.Text?.Contains("output", StringComparison.OrdinalIgnoreCase) == true), Is.False);
			Assert.That(dialog.GetVisualDescendants().OfType<ComboBox>(), Is.EquivalentTo(new[] { dialog.EndpointSelector, dialog.GroupSelector }));
			Assert.That(dialog.EndpointSelector.Items.Cast<MidiDeviceDialog.EndpointChoice>()
				.SelectMany(c => c.Groups).Contains(output), Is.False);
			ChooseEndpoint(dialog, input.EndpointId);
			Assert.That(ShownGroup(dialog), Is.SameAs(otherGroup));
			ChooseGroup(dialog, input.Group);
			Close(dialog, false);
			Assert.That(fixture.Backend.LastInput, Is.Null);
			dialog = Open();
			ChooseEndpoint(dialog, input.EndpointId);
			ChooseGroup(dialog, input.Group);
			Assert.That(fixture.Backend.LastInput, Is.Null);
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
			Assert.That(dialog.Draft.Keep, Is.True);
			Assert.That(ShownGroup(dialog), Is.SameAs(input));
			Assert.That(Body(dialog).Children.OfType<TextBox>().Single().Text, Is.EqualTo("12"));
			var refresh = fixture.Service.RefreshAsync();
			fixture.PumpUntil(() => refresh.IsCompleted);
			Await(refresh);
			fixture.Pump();
			Assert.That(dialog.Draft.Keep, Is.True);
			Assert.That(ShownGroup(dialog), Is.SameAs(input));
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));
			var inputGeneration = fixture.Service.State.Input.Generation;
			var inputRoute = fixture.Backend.LastInput!;
			Body(dialog).Children.OfType<TextBox>().Single().Text = "24";
			Close(dialog, true);
			Dispatcher.UIThread.RunJobs();
			Assert.That(fixture.Service.State.Input.Generation, Is.EqualTo(inputGeneration));
			dialog = Open();
			Assert.That(fixture.Backend.LastInput, Is.SameAs(inputRoute));
			Assert.That(Body(dialog).Children.OfType<TextBox>().Single().Text, Is.EqualTo("24"));
			inputRoute.Lose("Route lost while modal open.");
			fixture.PumpUntil(() => !fixture.Service.State.Input.IsConnected);
			Assert.That(dialog.Draft.Keep, Is.True);
			dialog.SelectAgain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(dialog.Draft.Port, Is.SameAs(input));
			Assert.That(fixture.Backend.OpenAttempts.Count, Is.EqualTo(2));
			Close(dialog, true);
			await Task.Run(() => Wait(() => fixture.Service.State.Input.IsConnected));
			fixture.Pump();
			Assert.That(fixture.Service.State.Input.Generation, Is.Not.EqualTo(inputGeneration));
			Assert.That(fixture.Service.State.Input.Port, Is.SameAs(input));
			dialog = Open();
			ChooseEndpoint(dialog, null);
			Close(dialog, true);
			await Task.Run(() => Wait(() => fixture.Service.State.Input.Port is null));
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
		internal readonly ConcurrentQueue<MidiDevicePort> OpenAttempts = new();
		internal bool FailOpen, BlockOpen;
		internal volatile bool OpenEntered;
		internal int DisposeCount, RefreshCount;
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
		public void Refresh()
		{
			Interlocked.Increment(ref RefreshCount);
			Interlocked.Exchange(ref _changed, 1);
		}
		public IMidiRoute Open(MidiDevicePort port, CancellationToken stop)
		{
			if (BlockOpen)
			{
				OpenEntered = true;
				stop.WaitHandle.WaitOne();
				stop.ThrowIfCancellationRequested();
			}
			OpenAttempts.Enqueue(port);
			if (FailOpen || !GetInventory().Ports.Any(p => p.Id == port.Id && p.Group == port.Group
				&& p.Direction == port.Direction && p.EndpointId == port.EndpointId && ReferenceEquals(p.Token, port.Token)))
				throw new MidiBackendException("open failed");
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
