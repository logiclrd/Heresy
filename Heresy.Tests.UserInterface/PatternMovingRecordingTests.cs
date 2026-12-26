using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternMovingRecordingTests
{
	// Admission/transport here is deliberately deterministic. The actual
	// renderer and buffered queue contract have separate production tests.
	private sealed class Transport(ObjectId pattern) : IRecordingHeadTransport
	{
		internal readonly List<string> Commands = [];
		internal readonly List<RecordingPerformedNote> Performed = [];
		internal readonly List<StartNoteCommand> Starts = [];
		internal RecordingHeadHandle Handle = new(1, 1, 8);
		internal RootRowVisit Visit(int row) => new(8, 9, row + 1, pattern,
			null, null, row, 8, null, true, TimeSpan.FromTicks(row * 100), null);
		internal int Presented, Acquired, Target;
		internal bool Forward, Active;

		public Task<RecordingHeadHandle?> StartRecordingAsync(SongDocument document, ObjectId patternId, int row,
			ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
			RecordingTraversal traversal = RecordingTraversal.PatternRepeat, bool backingAudible = true)
		{
			Commands.Add($"start:{row}:{traversal}:{backingAudible}");
			Active = true;
			Presented = Acquired = row;
			return Task.FromResult<RecordingHeadHandle?>(Handle);
		}

		public Task<RecordingPause?> PauseRecordingAsync(RecordingHeadHandle handle)
		{
			Commands.Add("pause");
			Active = false;
			return Task.FromResult<RecordingPause?>(new(Handle.Generation, Visit(Acquired),
				TimeSpan.Zero, null));
		}

		public Task InvalidateRecordingAsync(RecordingHeadHandle handle)
		{
			Commands.Add("invalidate");
			Active = false;
			return Task.CompletedTask;
		}

		public Task<bool> SetRecordingBackingAudibleAsync(RecordingHeadHandle handle, bool audible)
		{
			Commands.Add($"audible:{audible}");
			return Task.FromResult(true);
		}

		public Task<bool> SetRecordingTraversalAsync(RecordingHeadHandle handle, RecordingTraversal traversal)
		{
			Commands.Add($"traversal:{traversal}");
			return Task.FromResult(true);
		}

		public Task<bool> RequestRecordingJumpAsync(RecordingHeadHandle handle, ObjectId patternId, int row,
			int? sequenceEntryIndex = null)
		{
			Commands.Add($"jump:{row}");
			return Task.FromResult(true);
		}

		public Task<RecordingRevisionPublication> PublishRecordingRevisionAsync(RecordingHeadHandle handle,
			SongDocument document)
		{
			Commands.Add("publish");
			return Task.FromResult(RecordingRevisionPublication.Accepted);
		}

		public RecordingHeadSnapshot GetRecordingHeadSnapshot(RecordingHeadHandle handle)
			=> new(Active ? RecordingHeadAvailability.Active : RecordingHeadAvailability.Terminal,
				Visit(Acquired));
		public RecordingPresentationVisit LookupRecordingPosition(RecordingHeadHandle handle, long timestamp)
			=> GetLatestRecordingPosition(handle);
		public RecordingPresentationVisit GetLatestRecordingPosition(RecordingHeadHandle handle)
			=> new(RecordingHeadAvailability.Active, Visit(Presented));
		public RootRowVisit? GetNaturalRecordingPredecessor(RecordingHeadHandle handle, RootRowVisit destination)
			=> destination.Row > 0 ? Visit(destination.Row - 1) : null;
		public RecordingTarget LookupRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
			=> new(RecordingTargetAvailability.Editable, handle.Generation, Visit(Target), Forward, false);
		public RecordingTargetDecision AdmitRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
		{
			var captured = LookupRecordingTarget(handle, ingressTimestamp);
			return new(handle, ingressTimestamp, () => captured, () => true);
		}
		public RecordingPerformedNote? StartPerformedRecordingNote(RecordingTargetDecision decision,
			int channel, StartNoteCommand start, bool selectSource = true)
		{
			Commands.Add($"start-note:{Performed.Count}");
			Starts.Add(start);
			var press = new RecordingPerformedNote(decision, channel, start, selectSource,
				(p, action) => Commands.Add($"release:{Performed.IndexOf(p)}:{action}"),
				p => Commands.Add($"supplant:{Performed.IndexOf(p)}"),
				(p, visit) => Commands.Add($"move:{Performed.IndexOf(p)}:{visit.Row}"));
			press.SetStatus(RecordingPerformedNoteStatus.Started);
			Performed.Add(press);
			return press;
		}
	}

	[AvaloniaTest]
	public async Task MovingEditorUsesPresentedCursorAndCommitsCorrectionAsSingleUndo()
	{
		var workspace = new DocumentWorkspace();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Record", 8, 1);
		var sample = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(sample, "Source",
			new ExternalAssetReference(Path.GetFullPath("not-loaded.wav"))));
		var transport = new Transport(pattern.Id);
		Window window = new() { Width = 1800, Height = 800 };
		var editor = new PatternEditorControl(window, workspace, pattern, () => { }, _ => { },
			inputAudition: new((_, _) => Task.CompletedTask, (_, _) => .75),
			recordingTransport: transport);
		window.Content = editor;
		window.Show();
		try
		{
			editor.SetInputSourceForTesting(sample);
			editor.SetInputSkipRowsForTesting(7);
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Record);
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Record));
			transport.Acquired = 1;
			transport.Presented = 0;
			editor.ObserveRecordingForTesting();
			Assert.That(editor.CursorForTesting.Row, Is.Zero);
			transport.Target = 1;
			transport.Forward = true;
			await editor.HandleAsync(new PianoPreviewNoteOn(10, 0, 1, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1 });
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			Assert.That(pattern.Grid[1, 0]!.Volume, Is.EqualTo(.75));
			Assert.That(editor.CursorForTesting.Row, Is.Zero, "moving mode ignores Skip and quantized destination");
			transport.Forward = false;
			await editor.HandleAsync(new PianoPreviewNoteOn(11, 4, 1.25, false)
				{ MidiChannel = 0, MidiVelocity = 100, ExactOnsetPitch = 1.25 });
			Assert.That(pattern.Grid[0, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.25)));
			Assert.That(transport.Commands, Does.Contain("move:0:0"));
			Assert.That(transport.Commands, Does.Not.Contain("supplant:0"));
			Assert.That(transport.Commands.IndexOf("move:0:0"), Is.LessThan(transport.Commands.IndexOf("start-note:1")));
			await editor.HandleAsync(new PianoPreviewNoteOff(10) { IsMidi = true });
			Assert.That(transport.Commands, Does.Contain("release:0:Off"));
			editor.ReplayHistory(redo: false);
			Assert.That(pattern.Grid[0, 0], Is.Null);
			Assert.That(pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1)));
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.PlayRecord);
			await editor.SelectRecordingTraversalForTestingAsync(RecordingTraversal.SequenceOneShot);
			Assert.That(transport.Commands, Does.Contain("audible:True"));
			Assert.That(transport.Commands, Does.Contain("traversal:SequenceOneShot"));
			await editor.SelectRecordingModeForTestingAsync(PatternInputMode.Pause);
			Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1), "authoritative acquired pause, not presented row");
			Assert.That(editor.InputModeForTesting, Is.EqualTo(PatternInputMode.Pause));
			Assert.That(transport.Commands, Does.Contain("pause"));
		}
		finally { window.Close(); }
	}
}
