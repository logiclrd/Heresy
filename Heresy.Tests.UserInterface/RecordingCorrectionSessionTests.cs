using System;
using System.IO;
using System.Linq;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

using Session = Heresy.UserInterface.PatternEditing.RecordingCorrectionSession;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class RecordingCorrectionSessionTests
{
	private sealed class Fixture
	{
		internal readonly DocumentWorkspace Workspace = new();
		internal readonly DataPatternDefinition Pattern;
		internal readonly ObjectId A, B;
		internal readonly Session Session;
		internal readonly RootRowVisit[] Visits;

		internal Fixture()
		{
			Pattern = PatternDocumentEditor.CreateDataPattern(Workspace, "Pattern", 4, 2);
			A = Workspace.Document.AllocateObjectId();
			B = Workspace.Document.AllocateObjectId();
			Workspace.Document.Add(new SampleDefinition(A, "A",
				new ExternalAssetReference(Path.GetFullPath("a.wav"))));
			Workspace.Document.Add(new SampleDefinition(B, "B",
				new ExternalAssetReference(Path.GetFullPath("b.wav"))));
			Session = new(Workspace.Document);
			Visits = Enumerable.Range(0, 4).Select(row => new RootRowVisit(1, 2, 10 + row,
				Pattern.Id, null, null, row, 4, null, true, TimeSpan.FromTicks(row * 100), null)).ToArray();
		}

		internal RootRowVisit? Previous(RootRowVisit v) => v.Row > 0 ? Visits[v.Row - 1] : null;
		internal Session.Plan Prepare(int row, bool forward, params Session.Entry[] entries)
			=> Session.Prepare(new(RecordingTargetAvailability.Editable, 1, Visits[row], forward, false),
				entries, Previous)!;
		internal void Enter(int row, bool forward, params Session.Entry[] entries)
			=> Assert.That(Session.TryApply(Workspace, Prepare(row, forward, entries), out _), Is.True);
		internal void Seed(int row, ObjectId source, double volume)
		{
			var cell = Pattern.Grid.GetOrCreateCell(row, 0);
			cell.SourceId = source;
			cell.Volume = volume;
			cell.Effects.Add(new SetNoteVolumePatternEffect(volume));
		}
	}

	private static Session.Entry Note(double pitch, PatternEditMask mask = PatternEditMask.Note,
		ObjectId source = default, double? volume = null, int channel = 0)
		=> new(channel, mask, new(new StartPatternNote(pitchMultiplier: pitch), source, volume));

	[Test]
	public void ChainMovesOnlyIndividuallyOwnedFieldsAndRestoresVacatedFields()
	{
		var f = new Fixture();
		f.Seed(0, f.B, .25);
		f.Seed(1, f.B, .75);
		f.Seed(2, f.A, .2);
		var effects = Enumerable.Range(0, 3).Select(row => f.Pattern.Grid[row, 0]!.Effects.Single()).ToArray();
		f.Enter(1, true, Note(1.1, PatternEditMask.Note | PatternEditMask.Source, f.A));
		f.Enter(2, true, Note(1.2, PatternEditMask.Note | PatternEditMask.Volume, volume: .9));
		var plan = f.Prepare(2, false, Note(1.3));
		Assert.That(plan.Moves.Count, Is.EqualTo(2));
		Assert.That(plan.Changes.Count, Is.EqualTo(3));
		Assert.That(f.Session.TryApply(f.Workspace, plan, out var changed), Is.True);
		Assert.That(changed, Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(f.Pattern.Grid[0, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.1)));
			Assert.That(f.Pattern.Grid[0, 0]!.SourceId, Is.EqualTo(f.A));
			Assert.That(f.Pattern.Grid[0, 0]!.Volume, Is.EqualTo(.25));
			Assert.That(f.Pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.2)));
			Assert.That(f.Pattern.Grid[1, 0]!.SourceId, Is.EqualTo(f.B));
			Assert.That(f.Pattern.Grid[1, 0]!.Volume, Is.EqualTo(.9));
			Assert.That(f.Pattern.Grid[2, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.3)));
			Assert.That(f.Pattern.Grid[2, 0]!.SourceId, Is.EqualTo(f.A));
			Assert.That(f.Pattern.Grid[2, 0]!.Volume, Is.EqualTo(.2));
			for (int i = 0; i < effects.Length; i++)
				Assert.That(f.Pattern.Grid[i, 0]!.Effects.Single(), Is.SameAs(effects[i]));
			Assert.That(f.Prepare(1, true, Note(1.4)).Moves, Is.Empty);
		});
	}

	[Test]
	public void NoSpaceOrExternalOwnedEditBlocksEntireChainButAllowsIncomingEntry()
	{
		var f = new Fixture();
		PatternDocumentEditor.SetNote(f.Workspace, f.Pattern, 0, 0, new PatternNoteOff());
		f.Enter(1, true, Note(1.1, PatternEditMask.Default, f.A, .4));
		f.Enter(2, true, Note(1.2));
		var plan = f.Prepare(2, false, Note(1.3));
		Assert.That(plan.Moves, Is.Empty);
		Assert.That(plan.Changes.Count, Is.EqualTo(1));
		Assert.That(f.Session.TryApply(f.Workspace, plan, out _), Is.True);
		Assert.That(f.Pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.1)));
		PatternDocumentEditor.SetNote(f.Workspace, f.Pattern, 0, 0, null);
		PatternDocumentEditor.SetVolume(f.Workspace, f.Pattern, 1, 0, .8);
		Assert.That(f.Prepare(1, false, Note(1.4)).Moves, Is.Empty);
	}

	[Test]
	public void AliasedCellAndStaleMultichannelPlanDoNotPartiallyMove()
	{
		var f = new Fixture();
		f.Enter(1, true, Note(1.1), Note(1.5, channel: 1));
		var aliasedVisit = f.Visits[1] with { Ordinal = 90, PatternCursorId = 5 };
		var plan = f.Session.Prepare(new(RecordingTargetAvailability.Editable, 1, aliasedVisit, false, false),
			new[] { Note(1.2) }, _ => f.Visits[0])!;
		Assert.That(plan.Moves, Is.Empty);
		var chord = f.Prepare(1, false, Note(1.2), Note(1.6, channel: 1));
		Assert.That(chord.Moves.Count, Is.EqualTo(2));
		PatternDocumentEditor.SetNote(f.Workspace, f.Pattern, 0, 1, new PatternNoteCut());
		Assert.That(f.Session.TryApply(f.Workspace, chord, out _), Is.False);
		Assert.That(f.Pattern.Grid[0, 0], Is.Null);
		Assert.That(f.Pattern.Grid[1, 0]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.1)));
		Assert.That(f.Pattern.Grid[1, 1]!.Note, Is.EqualTo(new StartPatternNote(pitchMultiplier: 1.5)));
		f.Session.Invalidate();
		Assert.That(f.Prepare(1, false, Note(1.2)).Moves, Is.Empty);
	}
}
