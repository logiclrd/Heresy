using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternInputPolicyTests
{
	[Test]
	public void ModeTransitionsRememberRestingMode()
	{
		var state = new PatternInputModeState();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.Pause));
		state.Escape();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.Stop));
		state.ClickRecord();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.Record));
		state.ClickPlay();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.PlayRecord));
		state.ClickRecord();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.Stop));
		state.ClickPlay();
		state.Select(PatternInputMode.Record);
		state.Select(PatternInputMode.PlayRecord);
		state.Escape();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.Stop));
		state.Select(PatternInputMode.Pause);
		state.ClickPlay();
		state.ClickPlay();
		Assert.That(state.Mode, Is.EqualTo(PatternInputMode.Pause));
	}

	[Test]
	public void AllPositiveVelocitiesAndConnectionPolicy()
	{
		var velocity = new PatternVelocityState(false);
		Assert.That(velocity.Mode, Is.EqualTo(PatternVelocityMode.Channel));
		Assert.That(velocity.Resolve(.75, 1), Is.EqualTo(new PatternGestureVolume(.75, .75)));
		velocity.InputConnectionChanged(true);
		Assert.That(velocity.Mode, Is.EqualTo(PatternVelocityMode.MIDI));
		velocity.InputConnectionChanged(false);
		Assert.That(velocity.Mode, Is.EqualTo(PatternVelocityMode.MIDI));
		for (int v = 1; v <= 127; v++)
		{
			int expected = Math.Max(1, (int)Math.Round(64.0 * v / 127));
			Assert.That(PatternVelocityState.Quantize(v), Is.EqualTo(expected));
			Assert.That(velocity.Resolve(.25, v), Is.EqualTo(new PatternGestureVolume(expected / 64.0, expected / 64.0)));
		}
		Assert.That(velocity.Resolve(0), Is.EqualTo(new PatternGestureVolume(0, 0)));
		Assert.Throws<ArgumentOutOfRangeException>(() => PatternVelocityState.Quantize(0));
		velocity.Select(PatternVelocityMode.Channel);
		velocity.InputConnectionChanged(true);
		Assert.That(velocity.Mode, Is.EqualTo(PatternVelocityMode.Channel));
		velocity.Select(PatternVelocityMode.Off);
		Assert.That(velocity.Resolve(.75, 127), Is.EqualTo(new PatternGestureVolume(.75, null)));
		velocity.InputConnectionChanged(true);
		Assert.That(velocity.Mode, Is.EqualTo(PatternVelocityMode.Off));
		Assert.That(new PatternVelocityState(true).Mode, Is.EqualTo(PatternVelocityMode.MIDI));
	}

	[AvaloniaTest]
	public async Task RouterPatternEntryUsesLiveVolumeExactPitchAndIndependentPresses()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 8, 1);
		var source = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(source, "Source",
			new ExternalAssetReference(Path.GetFullPath("m4-test-not-loaded.wav"))));
		var earlier = pattern.Grid.GetOrCreateCell(0, 0);
		earlier.SourceId = source;
		earlier.Volume = .25; // not the live value
		workspace.Document.MarkDataPatternChanged(affectsAudio: true);
		var events = new List<LivePlaybackEvent>();
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { },
			inputAudition: new PatternInputAuditionActions((_, evt) =>
			{
				events.Add(evt);
				return evt.Commands[0] is StartDirectPreviewCommand ? gate.Task : Task.CompletedTask;
			}, (_, _) => .75));
		editor.SetInputSourceForTesting(source);
		editor.SetCursorPositionForTesting(1, 0, PatternCellField.Volume);
		using var router = new MidiPreviewRouter();
		var port = new MidiDevicePort(1, MidiPortDirection.Input, "Test", "", 0, false, new object());
		router.SetBaseTarget(editor);
		router.Connect(new(port, 1, "Connected"));
		Assert.That(editor.VelocityForTesting, Is.EqualTo(PatternVelocityMode.MIDI));
		editor.SelectVelocityForTesting(PatternVelocityMode.Channel);
		void Receive(MidiEventKind kind, int channel, int value, int velocity = 0)
			=> router.Receive(new(port, 1, 1, 100, channel, kind, value, velocity));
		try
		{
			Receive(MidiEventKind.PitchBend, 3, 12345);
			Receive(MidiEventKind.NoteOn, 3, 60, 1);
			double pitch = Math.Pow(2, (2.0 * (12345 - 8192) / 8192) / 12);
			Assert.That(((StartPatternNote)pattern.Grid[1, 0]!.Note!).PitchMultiplier, Is.EqualTo(pitch));
			Assert.That(pattern.Grid[1, 0]!.Volume, Is.EqualTo(.75));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(2));
			Assert.That(editor.CursorForTesting.Field, Is.EqualTo(PatternCellField.Note));
			var first = (StartDirectPreviewCommand)events[0].Commands.Single();
			Assert.That(first.Start.Volume, Is.EqualTo(.75));
			Assert.That(first.Start.PitchMultiplier * first.InitialPitch.Factor, Is.EqualTo(pitch).Within(1e-12));

			editor.SelectVelocityForTesting(PatternVelocityMode.Off);
			pattern.Grid.GetOrCreateCell(2, 0).Volume = .5;
			workspace.Document.MarkDataPatternChanged(affectsAudio: true);
			Receive(MidiEventKind.NoteOn, 4, 60, 127);
			Assert.That(pattern.Grid[2, 0]!.Volume, Is.Null);
			Assert.That(events[1].Target, Is.Not.EqualTo(events[0].Target));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(3));
			uint revision = workspace.Document.DocumentRevision;
			Receive(MidiEventKind.PitchBend, 3, 8192);
			Assert.That(events[2].Target, Is.EqualTo(events[0].Target));
			Assert.That(events[2].Commands.Single(), Is.TypeOf<SetExternalPreviewPitchCommand>());
			Receive(MidiEventKind.NoteOff, 3, 60);
			Assert.That(events[3].Target, Is.EqualTo(events[0].Target));
			Assert.That(events[3].Commands.Single(), Is.TypeOf<NoteOffCommand>());
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(3));

			await editor.OnCellKeyDownAsync(3, 0, new KeyEventArgs { Key = Key.Escape, PhysicalKey = PhysicalKey.Escape });
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Stop));
			Receive(MidiEventKind.NoteOn, 3, 64, 127);
			Assert.That(pattern.Grid[3, 0], Is.Null);
			Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(3));
			var stop = events[^1];
			router.Terminate(new(port, 1, "Disconnected"));
			Assert.That(stop.AdmissionCancellation.IsCancellationRequested, Is.True);
			Assert.That(events.Any(e => e.Target == stop.Target && e.Commands.Single() is NoteCutCommand), Is.True);
			Assert.That(editor.VelocityForTesting, Is.EqualTo(PatternVelocityMode.Off));
		}
		finally
		{
			gate.TrySetResult();
			await editor.StopMidiAsync();
		}
	}
	[AvaloniaTest]
	public async Task SharedChordEntryUsesMasksAndReleasesOnlyItsOwnGroup()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Chord", 4, 3);
		ObjectId AddSource(string name)
		{
			var id = workspace.Document.AllocateObjectId();
			workspace.Document.Add(new SampleDefinition(id, name,
				new ExternalAssetReference(Path.GetFullPath("m4-test-not-loaded.wav"))));
			return id;
		}
		var live = AddSource("Live");
		var adjacent = AddSource("Written but not delivered");
		for (int ch = 0; ch < 3; ch++)
		{
			pattern.Grid.GetOrCreateCell(0, ch).SourceId = adjacent;
			pattern.Grid.GetOrCreateCell(1, ch).Volume = .25;
		}
		workspace.Document.MarkDataPatternChanged(affectsAudio: true);
		var events = new List<LivePlaybackEvent>();
		var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { },
			inputAudition: new PatternInputAuditionActions((_, evt) =>
			{ events.Add(evt); return Task.CompletedTask; }, (_, _) => .75, (_, _) => live));
		editor.SetCursorPositionForTesting(1, 0, PatternCellField.Note);
		editor.SetInputSkipRowsForTesting(0);
		editor.SetInputSourceForTesting(adjacent);
		editor.SetInputEditMaskForTesting(PatternEditMask.Note);
		editor.SelectInputChordForTesting(PatternChordType.Major);
		const double pitch = 1.037;
		await editor.HandleAsync(new PianoPreviewNoteOn(7, 0, 1, false)
			{ MidiChannel = 2, MidiVelocity = 127, BendFactor = pitch, ExactOnsetPitch = pitch });
		Assert.That(events.Count, Is.EqualTo(3));
		int[] intervals = [0, 4, 7];
		for (int ch = 0; ch < 3; ch++)
		{
			var cell = pattern.Grid[1, ch]!;
			Assert.That(cell.SourceId, Is.EqualTo(ObjectId.None));
			Assert.That(cell.Volume, Is.EqualTo(.25));
			Assert.That(((StartPatternNote)cell.Note!).PitchMultiplier, Is.EqualTo(pitch * Math.Pow(2, intervals[ch] / 12.0)));
			var command = (StartDirectPreviewCommand)events[ch].Commands.Single();
			Assert.That(command.Start.SourceId, Is.EqualTo(live));
			Assert.That(command.Start.Volume, Is.EqualTo(.75));
		}
		Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1));
		var targets = events.Select(e => e.Target).ToArray();
		await editor.HandleAsync(new PianoPreviewNoteOff(7) { IsMidi = true });
		Assert.That(events.Skip(3).Select(e => e.Target), Is.EquivalentTo(targets));
		Assert.That(events.Skip(3).All(e => e.Commands.Single() is NoteOffCommand), Is.True);
		await editor.StopMidiAsync();
	}

}
