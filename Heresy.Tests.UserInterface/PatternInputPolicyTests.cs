using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Instruments;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Sequences;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using Heresy.Render.Configuration;
using Heresy.Render.Samples;
using Heresy.Playback;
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

		foreach (var rest in new[] { PatternInputMode.Stop, PatternInputMode.Pause })
		{
			var cases = new[]
			{
				(rest, PatternInputMode.PlayOnly, PatternInputMode.Record, PatternInputMode.PlayRecord),
				(PatternInputMode.PlayOnly, rest, PatternInputMode.PlayRecord, PatternInputMode.PlayRecord),
				(PatternInputMode.Record, PatternInputMode.PlayRecord, rest, PatternInputMode.PlayRecord),
				(PatternInputMode.PlayRecord, PatternInputMode.Record, PatternInputMode.PlayOnly, rest),
			};
			foreach (var (mode, play, record, bridge) in cases)
			{
				state.Select(rest);
				state.Select(mode);
				Assert.That(state.PlayClickMode, Is.EqualTo(play));
				Assert.That(state.RecordClickMode, Is.EqualTo(record));
				Assert.That(state.BridgeClickMode, Is.EqualTo(bridge));
				Assert.That(state.Mode, Is.EqualTo(mode), "destination lookup cannot commit a transition");
				state.ClickPlay();
				Assert.That(state.Mode, Is.EqualTo(play));
				state.Select(mode);
				state.ClickRecord();
				Assert.That(state.Mode, Is.EqualTo(record));
				state.Select(mode);
				state.ClickBridge();
				Assert.That(state.Mode, Is.EqualTo(bridge));
				Assert.That(state.RestingMode, Is.EqualTo(rest));
			}
			state.Select(PatternInputMode.PlayOnly);
			Assert.That(state.EditingMode, Is.EqualTo(rest));
			state.Select(PatternInputMode.PlayRecord);
			state.Escape();
			Assert.That(state.Mode, Is.EqualTo(rest));
		}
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
		var port = new MidiDevicePort(1, 1, MidiPortDirection.Input, "Test", "", 0, false, new object());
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

			var plainEscape = new KeyEventArgs { Key = Key.Escape, PhysicalKey = PhysicalKey.Escape };
			await editor.OnCellKeyDownAsync(3, 0, plainEscape);
			Assert.That(plainEscape.Handled, Is.False);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			await editor.OnCellKeyDownAsync(3, 0, new KeyEventArgs { Key = Key.Escape, PhysicalKey = PhysicalKey.Escape, KeyModifiers = KeyModifiers.Shift });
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

	[AvaloniaTest]
	public async Task StopUsesToolbarRegardlessOfMaskAndKeepsPhysicalAndMidiHoldSeparate()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Stop", 4, 1);
		var old = workspace.Document.AllocateObjectId();
		var selected = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(old, "Cell", new ExternalAssetReference(Path.GetFullPath("cell.wav"))));
		workspace.Document.Add(new SampleDefinition(selected, "Toolbar", new ExternalAssetReference(Path.GetFullPath("toolbar.wav"))));
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = old;
		cell.Note = new StartPatternNote();
		workspace.Document.MarkDataPatternChanged(affectsAudio: true);
		var events = new List<LivePlaybackEvent>();
		var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { },
			initialState: new PatternEditorOpenState(selected, 7, 0, 0, PatternCellField.Note,
				EditMask: PatternEditMask.None, InputMode: PatternInputMode.Stop),
			inputAudition: new PatternInputAuditionActions((_, evt) =>
				{ events.Add(evt); return Task.CompletedTask; }, (_, _) => .75));
		var initialRevision = workspace.Document.DocumentRevision;
		await editor.OnCellKeyDownAsync(0, 0, new KeyEventArgs { Key = Key.Z, PhysicalKey = PhysicalKey.Z });
		var pc = (StartNoteCommand)events.Single().Commands.Single();
		Assert.That(pc.SourceId, Is.EqualTo(selected));
		Assert.That(pc.PitchMultiplier, Is.EqualTo(8));
		Assert.That(pc.Volume, Is.EqualTo(.75));
		await editor.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, false)
			{ MidiChannel = 0, MidiVelocity = 127 });
		Assert.That(((StartDirectPreviewCommand)events[1].Commands.Single()).Start.SourceId, Is.EqualTo(selected));
		Assert.That(events[1].Target, Is.Not.EqualTo(events[0].Target));
		await editor.StopMidiAsync();
		Assert.That(events.Count, Is.EqualTo(3));
		Assert.That(events[2].Commands.Single(), Is.TypeOf<NoteCutCommand>());
		Assert.That(events[2].Target, Is.EqualTo(events[1].Target));
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initialRevision));
		Assert.That(editor.CursorForTesting.Row, Is.Zero);
		Assert.That(editor.CanUndo, Is.False);
		editor.Invalidate(); // transport panic; physical key is still down
		await editor.OnCellKeyDownAsync(0, 0, new KeyEventArgs { Key = Key.Z, PhysicalKey = PhysicalKey.Z });
		Assert.That(events.Count, Is.EqualTo(3), "autorepeat must not resurrect the voice after panic");
		await editor.OnCellKeyDownAsync(0, 0, new KeyEventArgs { Key = Key.D1, PhysicalKey = PhysicalKey.Digit1 });
		Assert.That(cell.Note, Is.TypeOf<StartPatternNote>(), "Stop lifecycle keys must not author Cut/Off");
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initialRevision));
	}

	[AvaloniaTest]
	public async Task RapidMidiGesturesCaptureDistinctSequenceOccurrencesAndPersistExactPitch()
	{
		var workspace = new DocumentWorkspace();
		var wide = PatternDocumentEditor.CreateDataPattern(workspace, "Wide", 2, 2);
		var narrow = PatternDocumentEditor.CreateDataPattern(workspace, "Narrow", 1, 1);
		var sample = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new InstrumentDefinition(sample, "Source"));
		var sequence = new DataSequenceDefinition(workspace.Document.AllocateObjectId(), "Sequence");
		sequence.Entries.AddRange([new(wide.Id), new(narrow.Id), new(wide.Id)]);
		workspace.Document.Add(sequence);
		var context = PatternEditorContext.ForSequence(workspace.Document, sequence, 0);
		var gates = new List<PatternEditorPlaybackCursor>();
		var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var editor = new PatternEditorControl(new Window(), workspace, context, () => { }, _ => { },
			inputAudition: new PatternInputAuditionActions((cursor, _) =>
			{ gates.Add(cursor); return playback.Task; }, (_, _) => .5));
		editor.SetInputSourceForTesting(sample);
		editor.SetInputSkipRowsForTesting(2);
		editor.SetCursorPositionForTesting(1, 1, PatternCellField.Volume);
		double first = Math.Pow(2, (67 - 60 + 2.0 * (12345 - 8192) / 8192) / 12);
		double second = Math.Pow(2, -60 / 12.0);
		Task a = editor.HandleAsync(new PianoPreviewNoteOn(1, 7, Math.Pow(2, 7 / 12.0), false)
			{ MidiChannel = 0, MidiVelocity = 96, ExactOnsetPitch = first });
		Task b = Task.CompletedTask;
		try
		{
			Assert.That(a.IsCompleted, Is.False);
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(3));
			Assert.That(editor.CursorForTesting.Channel, Is.Zero);
			b = editor.HandleAsync(new PianoPreviewNoteOn(2, -60, second, false)
				{ MidiChannel = 0, MidiVelocity = 32, ExactOnsetPitch = second });
			Assert.That(b.IsCompleted, Is.False);
			Assert.That(gates, Is.EqualTo(new[]
			{
				new PatternEditorPlaybackCursor(wide.Id, 1, sequence.Id, 0),
				new PatternEditorPlaybackCursor(wide.Id, 0, sequence.Id, 2)
			}));
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(4));
			Assert.That(((StartPatternNote)wide.Grid[1, 1]!.Note!).PitchMultiplier, Is.EqualTo(first));
			Assert.That(((StartPatternNote)wide.Grid[0, 0]!.Note!).PitchMultiplier, Is.EqualTo(second));
			string path = Path.GetFullPath("m4-exact.hm.json");
			var restored = SongDocumentJson.Deserialize(SongDocumentJson.Serialize(workspace.Document, path), path);
			var restoredPattern = (DataPatternDefinition)restored.Objects[wide.Id];
			Assert.That(((StartPatternNote)restoredPattern.Grid[1, 1]!.Note!).PitchMultiplier, Is.EqualTo(first));
			Assert.That(((StartPatternNote)restoredPattern.Grid[0, 0]!.Note!).PitchMultiplier, Is.EqualTo(second));
		}
		finally
		{
			playback.TrySetResult();
			await Task.WhenAll(a, b);
			await editor.StopMidiAsync();
		}
		Assert.That(editor.CursorForTesting.Row, Is.EqualTo(4));
	}

	[AvaloniaTest]
	public async Task RealProducerVolumeDrivesEntryAndAuditionRatherThanUndeliveredNotation()
	{
		const int rate = 1000;
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Volume", 5, 1);
		var sample = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(sample, "Source", new ExternalAssetReference(Path.GetFullPath("volume.wav"))));
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Volume = .75;
		pattern.Grid.GetOrCreateCell(1, 0).Volume = .25;
		pattern.Grid.GetOrCreateCell(3, 0).Volume = .25;
		pattern.Grid.GetOrCreateCell(4, 0).Volume = .25;
		workspace.Document.MarkDataPatternChanged(affectsAudio: true);
		var gesture = workspace.Document.CaptureManualPatternRow(pattern.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(gesture) with { IndependentHold = true };
		var factory = new PlaybackRequestAudioSourceFactory(new RenderConfiguration(rate,
			[new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0)]),
			new ConstantSamples(new MemorySampleData(rate, 1, Enumerable.Repeat(.25f, 2000).ToArray())));
		var output = factory.Create(request);
		using var cleanup = (IDisposable)output;
		var hold = (IPatternHoldAudioOutputSource)output;
		var manual = (IRevisionManualPatternAudioOutputSource)output;
		float[] pcm = new float[64];
		void RenderLevel(double expected)
		{
			output.Render(pcm.Length, pcm);
			Assert.That(pcm[^1], Is.EqualTo(expected).Within(1e-6));
		}
		ManualPatternRowCapture Pin(PatternEditorPlaybackCursor cursor, int? channel = null,
			DataPatternDefinition.CapturedRow? row = null)
		{
			var pinned = workspace.Document.CaptureManualPatternRow(cursor.PatternId, cursor.PatternRow,
				channel, cursor.SequenceId, cursor.SequenceEntryIndex, row);
			PreparedManualSongRevision.Prepare(pinned.Revision);
			return pinned;
		}
		var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { },
			manualRowAudition: (cursor, _, channel, row) =>
			{ manual.EnqueueRevisionRow(Pin(cursor, channel, row)); return Task.CompletedTask; },
			inputAudition: new PatternInputAuditionActions((cursor, evt) =>
			{
				bool onset = evt.Commands[0] is StartNoteCommand or StartDirectPreviewCommand;
				hold.EnqueuePatternHold(evt.Target, evt.Commands, onset ? Pin(cursor) : null, patternEntryChannel: evt.PatternEntryChannel);
				return Task.CompletedTask;
			}, (_, channel) =>
			{
				Assert.That(factory.TryReadManualChannelVolume(request, channel, out double actual), Is.True);
				return actual;
			}));
		RenderLevel(.1875);
		editor.SetInputSourceForTesting(sample);
		editor.SetCursorPositionForTesting(2, 0, PatternCellField.Note);
		await editor.HandleAsync(new PianoPreviewNoteOn(1, 0, 1, false)
			{ MidiChannel = 0, MidiVelocity = 1 });
		Assert.That(pattern.Grid[2, 0]!.Volume, Is.EqualTo(.75));
		RenderLevel(.1875); // ordinary Cut NNA on the prior root articulation
		await editor.StopMidiAsync();
		RenderLevel(0);

		editor.SelectVelocityForTesting(PatternVelocityMode.Off);
		editor.SetInputEditMaskForTesting(PatternEditMask.Note | PatternEditMask.Source);
		await editor.OnCellKeyDownAsync(3, 0, new KeyEventArgs { Key = Key.Z, PhysicalKey = PhysicalKey.Z });
		Assert.That(pattern.Grid[3, 0]!.Volume, Is.EqualTo(.25));
		RenderLevel(.1875); // masked written Volume does not change gesture volume
		editor.SetInputEditMaskForTesting(PatternEditMask.Default);
		await editor.OnCellKeyDownAsync(4, 0, new KeyEventArgs { Key = Key.X, PhysicalKey = PhysicalKey.X });
		Assert.That(pattern.Grid[4, 0]!.Volume, Is.Null);
		RenderLevel(.1875); // Off does not mean silence

		// Owner's T8d example: perform a real MIDI-velocity onset after a
		// 48-volume manual note, then use the PC keyboard in MIDI mode.
		editor.SelectVelocityForTesting(PatternVelocityMode.MIDI);
		editor.SetCursorPositionForTesting(2, 0, PatternCellField.Note);
		await editor.HandleAsync(new PianoPreviewNoteOn(2, 0, 1, false)
			{ MidiChannel = 0, MidiVelocity = 119 });
		Assert.That(pattern.Grid[2, 0]!.Volume, Is.EqualTo(60 / 64.0));
		RenderLevel(.234375);
		await editor.StopMidiAsync();
		RenderLevel(0);
		editor.SetCursorPositionForTesting(3, 0, PatternCellField.Note);
		await editor.OnCellKeyDownAsync(3, 0, new KeyEventArgs { Key = Key.C, PhysicalKey = PhysicalKey.C });
		Assert.That(pattern.Grid[3, 0]!.Volume, Is.EqualTo(60 / 64.0));
		RenderLevel(.234375);
	}

	private sealed class ConstantSamples(ISampleData data) : ISampleDataProvider
	{
		public ISampleData GetSampleData(SampleDefinition sample) => data;
	}

}
