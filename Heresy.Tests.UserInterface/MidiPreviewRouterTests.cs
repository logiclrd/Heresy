using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MidiPreviewRouterTests
{
    private static MidiDevicePort Port() => new(1, 1, MidiPortDirection.Input, "Test", "", 0, false, new object());

    private static PianoPreviewPlaybackController Target(List<LivePlaybackEvent> events)
        => new(new ObjectId(1), PianoPreviewPlaybackController.SynthVoiceIdBase,
            new PatternLiveAuditionActions(e => { events.Add(e); return Task.CompletedTask; }));

    [Test]
    public async Task SameNoteRetriggerChannelBendAndPcLatchRemainIndependent()
    {
        List<LivePlaybackEvent> events = [];
        using var router = new MidiPreviewRouter();
        var port = Port();
        var target = Target(events);
        void Receive(MidiEventKind kind, int channel, int value, int velocity = 0, long timestamp = 100)
            => router.Receive(new(port, 1, 1, timestamp, channel, kind, value, velocity));

        router.Connect(new(port, 1, "Connected"));
        Receive(MidiEventKind.PitchBend, 2, 8193); // no target yet
        router.SetBaseTarget(target);
        await target.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, true));
        Receive(MidiEventKind.NoteOn, 2, 60, 64);
        Receive(MidiEventKind.NoteOn, 3, 60, 127);
        var first = (StartDirectPreviewCommand)events[1].Commands.Single();
        var second = (StartDirectPreviewCommand)events[2].Commands.Single();
        Assert.That(first.Start.Volume, Is.EqualTo(64 / 127.0));
        Assert.That(first.Start.PitchMultiplier, Is.EqualTo(1));
        Assert.That(first.InitialPitch.Factor, Is.EqualTo(MidiPreviewRouter.BendFactor(8193, 2)));
        Assert.That(second.InitialPitch.Factor, Is.EqualTo(1));
        Assert.That(events[1].InputTimestamp, Is.EqualTo(100));
        Assert.That(events.Select(e => e.Target).Distinct().Count(), Is.EqualTo(3));
        Receive(MidiEventKind.NoteOn, 2, 60, 1, 101);
        var retrigger = (StartDirectPreviewCommand)events[4].Commands.Single();
        Assert.That(events[3].Commands.Single(), Is.TypeOf<NoteOffCommand>());
        Assert.That(events[3].Target, Is.EqualTo(events[1].Target));
        Assert.That(events[4].Target, Is.Not.EqualTo(events[1].Target));
        Assert.That(retrigger.InitialPitch.Control, Is.Not.SameAs(first.InitialPitch.Control));
        Assert.That(retrigger.Start.Volume, Is.EqualTo(1 / 127.0));
        Assert.That(events[3].InputTimestamp, Is.EqualTo(events[4].InputTimestamp));
        Receive(MidiEventKind.PitchBend, 2, 0, timestamp: 102);
        Assert.That(events.Skip(5).Select(e => e.Target), Is.EquivalentTo(new[] { events[1].Target, events[4].Target }));
        Assert.That(events.Skip(5).All(e => ((SetExternalPreviewPitchCommand)e.Commands.Single()).Factor
            == MidiPreviewRouter.BendFactor(0, 2) && e.InputTimestamp == 102), Is.True);
        Receive(MidiEventKind.NoteOff, 2, 60);
        Assert.That(events[^1].Target, Is.EqualTo(events[4].Target));
        int count = events.Count;
        Receive(MidiEventKind.NoteOff, 2, 60);
        Assert.That(events.Count, Is.EqualTo(count));
        await target.HandleAsync(new PianoPreviewNoteOn(2, 1, 1.05, true));
        Assert.That(events[count].Target, Is.EqualTo(events[0].Target));
        Assert.That(events[count].Commands.Single(), Is.TypeOf<NoteCutCommand>());

        await router.PanicAsync();
        Assert.That(target.SoundingNotes, Is.Empty);
        router.UseVelocity = false;
        router.Sensitivity = 12;
        Receive(MidiEventKind.NoteOn, 2, 69, 1);
        var after = (StartDirectPreviewCommand)events[^1].Commands.Single();
        Assert.That(after.Start.Volume, Is.EqualTo(1));
        Assert.That(after.Start.PitchMultiplier, Is.EqualTo(Math.Pow(2, 9 / 12.0)));
        Assert.That(after.InitialPitch.Factor, Is.EqualTo(0.5));
    }

    [Test]
    public void ModalRoutingAndGenerationNeverReplayHeldNotes()
    {
        using var router = new MidiPreviewRouter();
        var port = Port();
        List<LivePlaybackEvent> parent = [], child = [];
        var synth = Target(parent);
        var convert = Target(child);
        router.Connect(new(port, 1, "Connected"));
        router.SetBaseTarget(synth);
        void Send(MidiEventKind kind, int value, ulong generation = 1)
            => router.Receive(new(port, generation, 1, 100, 0, kind, value, 127));
        Send(MidiEventKind.NoteOn, 60);
        Send(MidiEventKind.ProgramChange, 60);
        Assert.That(parent.Count, Is.EqualTo(1), "a preview target ignores Program Change even at a held pitch");
        using (router.PushModal(null))
        {
            Assert.That(parent[^1].Commands.Single(), Is.TypeOf<NoteCutCommand>());
            Send(MidiEventKind.NoteOn, 60);
            Send(MidiEventKind.PitchBend, 0);
            Assert.That(parent.Count, Is.EqualTo(2));
        }
        Assert.That(parent.Count, Is.EqualTo(2), "modal close does not replay");
        using (router.PushModal(convert))
        {
            Send(MidiEventKind.NoteOn, 60);
            Send(MidiEventKind.ProgramChange, 60);
            Assert.That(child.Count, Is.EqualTo(1));
            Assert.That(((StartDirectPreviewCommand)child[0].Commands.Single()).InitialPitch.Factor,
                Is.EqualTo(MidiPreviewRouter.BendFactor(0, 2)));
        }
        Assert.That(child[^1].Commands.Single(), Is.TypeOf<NoteCutCommand>());
        router.Terminate(new(port, 1, "disconnected"));
        router.Connect(new(port, 2, "Connected"));
        Send(MidiEventKind.NoteOn, 60, 1);
        Assert.That(parent.Count, Is.EqualTo(2));
        Send(MidiEventKind.NoteOn, 60, 2);
        Assert.That(((StartDirectPreviewCommand)parent[^1].Commands.Single()).InitialPitch.Factor, Is.EqualTo(1));
        router.Terminate(new(port, 1, "late"));
        Assert.That(parent.Count, Is.EqualTo(3));
    }

    [Test]
    public async Task PendingOnsetIsCancelledBeforeContextCleanupAndCannotMigrate()
    {
        List<LivePlaybackEvent> events = [];
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var router = new MidiPreviewRouter();
        var port = Port();
        var target = new PianoPreviewPlaybackController(new ObjectId(1),
            PianoPreviewPlaybackController.SynthVoiceIdBase, new PatternLiveAuditionActions(async e =>
            {
                events.Add(e);
                if (events.Count == 1) await gate.Task;
            }));
        router.Connect(new(port, 1, "Connected"));
        router.SetBaseTarget(target);
        router.Receive(new(port, 1, 1, 100, 0, MidiEventKind.NoteOn, 60, 127));
        router.Receive(new(port, 1, 2, 101, 0, MidiEventKind.NoteOn, 64, 127));
        router.SetBaseTarget(null);
        Assert.That(events[0].AdmissionCancellation.IsCancellationRequested, Is.True);
        gate.TrySetResult();
        await target.StopMidiAsync();
        Assert.That(events.SelectMany(e => e.Commands).OfType<StartDirectPreviewCommand>().Count(), Is.EqualTo(1));
        Assert.That(events[^1].Commands.Single(), Is.TypeOf<NoteCutCommand>());
    }

    [AvaloniaTest]
    public async Task ModelessSynthChildFocusDoesNotChangeTargetAndF8StopsIt()
    {
        using var router = new MidiPreviewRouter();
        List<LivePlaybackEvent> events = [];
        var target = Target(events);
        var piano = new PianoTestControl(target.HandleAsync, () => target.HasVoices, target.StopOwnVoicesAsync);
        piano.BindMidi(router);
        var owner = new Window { Content = piano };
        MidiPreviewWindowContext.Register(owner, router);
        owner.Show();
        var child = new Window { Content = new TextBox() };
        MidiPreviewWindowContext.RegisterSynthChild(child, owner);
        try
        {
            var port = Port();
            router.SetBaseTarget(target);
            Assert.That(piano.MidiVelocityForTesting.IsVisible, Is.False);
            router.Connect(new(port, 1, "Connected"));
            Assert.That(piano.MidiVelocityForTesting.IsVisible, Is.True);
            Assert.That(piano.MidiVelocityForTesting.IsChecked, Is.True);
            piano.MidiVelocityForTesting.IsChecked = false;
            child.Show(owner);
            ((TextBox)child.Content!).Focus();
            router.Receive(new(port, 1, 1, 100, 0, MidiEventKind.NoteOn, 60, 1));
            Assert.That(((StartDirectPreviewCommand)events.Single().Commands.Single()).Start.Volume, Is.EqualTo(1));
            Assert.That(events.Count, Is.EqualTo(1), "focus did not interrupt the audition target");
            ManagedDialogActionOrderTests.Press(child, Key.F8, PhysicalKey.F8);
            Assert.That(events[^1].Commands.Single(), Is.TypeOf<NoteCutCommand>());
            router.Terminate(new(port, 1, "disconnected"));
            Assert.That(piano.MidiVelocityForTesting.IsVisible, Is.False);
            router.Connect(new(port, 2, "Connected"));
            Assert.That(piano.MidiVelocityForTesting.IsChecked, Is.False);
        }
        finally
        {
            child.Close();
            owner.Close();
            await target.StopOwnVoicesAsync();
        }
    }

    [TestCase(0)]
    [TestCase(60)]
    [TestCase(69)]
    [TestCase(127)]
    public void NoteAndBendArithmetic(int note)
    {
        Assert.That(MidiPreviewRouter.NotePitch(note), Is.EqualTo(Math.Pow(2, (note - 60) / 12.0)));
        foreach (int raw in new[] { 0, 8191, 8192, 8193, 16383 })
        {
            Assert.That(MidiPreviewRouter.BendFactor(raw, 0), Is.EqualTo(1));
            Assert.That(MidiPreviewRouter.BendFactor(raw, 2), Is.EqualTo(Math.Pow(2, 2 * (raw - 8192) / (8192.0 * 12))));
        }
        using var router = new MidiPreviewRouter();
        Assert.That(router.Sensitivity, Is.EqualTo(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => router.Sensitivity = double.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => router.Sensitivity = 97);
    }
}
