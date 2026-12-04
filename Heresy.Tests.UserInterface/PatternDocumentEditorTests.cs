using System;
using System.Linq;

using AwesomeAssertions;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternDocumentEditorTests
{
	[Test]
	public void CreatePatternAddsCanonicalPatternPlacementAndMarksAudio()
	{
		DocumentWorkspace workspace = new();
		uint documentRevision = workspace.Document.DocumentRevision;
		uint audioRevision = workspace.Document.AudioRevision;

		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(
				workspace,
				"Verse",
				rowCount: 32,
				channelCount: 4);

		pattern.Name.Should().Be("Verse");
		pattern.RowCount.Should().Be(32);
		pattern.ChannelCount.Should().Be(4);
		workspace.Document.DocumentRevision.Should().Be(documentRevision + 1);
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);

		SongTreeObject node =
			workspace.Document.GetSectionRoot(SongTreeSection.Patterns)
				.Children.Cast<SongTreeObject>()
				.Single();
		node.ObjectId.Should().Be(pattern.Id);
	}

	[Test]
	public void ExistingPatternEditsKeepManualPreparationRevisionButNotAudioRevision()
	{
		DocumentWorkspace workspace = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Edit", 8, 2);
		var document = workspace.Document;
		uint manual = document.ManualPreparationRevision;
		uint audio = document.AudioRevision;
		uint legacy = document.AuditionPreparationRevision;
		PatternDocumentEditor.SetNote(workspace, pattern, 0, 0, new PatternNoteCut());
		document.AudioRevision.Should().Be(audio + 1);
		document.AuditionPreparationRevision.Should().Be(legacy);
		PatternDocumentEditor.InsertRow(workspace, pattern, 0, null).Should().BeTrue();
		document.AudioRevision.Should().Be(audio + 2);
		document.AuditionPreparationRevision.Should().Be(legacy + 1);
		document.ManualPreparationRevision.Should().Be(manual);
		SongDocumentSnapshot.Create(document).ManualPreparationRevision.Should().Be(manual);
		PatternDocumentEditor.CreateDataPattern(workspace, "New object");
		document.ManualPreparationRevision.Should().Be(manual + 1);
	}

	[Test]
	public void SetNoteCreatesSparseCellAndMarksOneAudioRevision()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		ObjectId sourceId = workspace.Document.AllocateObjectId();
		workspace.Document.Add(
			new SampleDefinition(
				sourceId,
				"Kick",
				new Heresy.Core.Assets.ExternalAssetReference(
					System.IO.Path.GetFullPath("kick.wav"))));
		uint documentRevision = workspace.Document.DocumentRevision;
		uint audioRevision = workspace.Document.AudioRevision;
		StartPatternNote note =
			new(
				sourceId,
				pitchMultiplier: 1.5,
				playbackSpeedMultiplier: 0.75,
				mixdown: true);

		PatternDocumentEditor.SetNote(workspace, pattern, 7, 2, note);

		pattern.Grid[7, 2]!.Note.Should().Be(note);
		workspace.Document.DocumentRevision.Should().Be(documentRevision + 1);
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);
	}

	[Test]
	public void NoteFieldChangesDoNotInvalidatePreparedAuditionButStillChangeFullAudioRevision()
	{
		DocumentWorkspace workspace = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		ObjectId id = workspace.Document.AllocateObjectId();
		workspace.Document.Add(new SampleDefinition(id, "Sample",
			new Heresy.Core.Assets.ExternalAssetReference("audition.wav")));
		uint preparation = workspace.Document.AuditionPreparationRevision;
		uint audio = workspace.Document.AudioRevision;
		PatternDocumentEditor.SetMaskedEntry(workspace, pattern, 0, 0,
			PatternEditMask.Note | PatternEditMask.Source | PatternEditMask.Volume,
			new StartPatternNote(id), id, 0.5);
		PatternDocumentEditor.SetNote(workspace, pattern, 1, 0, new StartPatternNote(id));
		PatternDocumentEditor.SetSource(workspace, pattern, 1, 0, id);
		PatternDocumentEditor.SetVolume(workspace, pattern, 1, 0, 0.75);
		workspace.Document.AudioRevision.Should().Be(audio + 4);
		workspace.Document.AuditionPreparationRevision.Should().Be(preparation);
		var snapshot = SongDocumentSnapshot.Create(workspace.Document);
		snapshot.AuditionPreparationRevision.Should().Be(preparation);
		snapshot.AudioRevision.Should().Be(audio + 4);
		PatternDocumentEditor.UpdateLayout(workspace, pattern, 32, 4, 4, 16);
		workspace.Document.AuditionPreparationRevision.Should().Be(preparation + 1);
	}

	[Test]
	public void SettingSameNoteIsNoOp()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		PatternNoteOff note = new();
		PatternDocumentEditor.SetNote(workspace, pattern, 1, 0, note);
		uint documentRevision = workspace.Document.DocumentRevision;
		uint audioRevision = workspace.Document.AudioRevision;

		PatternDocumentEditor.SetNote(workspace, pattern, 1, 0, note);

		workspace.Document.DocumentRevision.Should().Be(documentRevision);
		workspace.Document.AudioRevision.Should().Be(audioRevision);
	}

	[Test]
	public void ClearingLastValueRemovesSparseCell()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		PatternDocumentEditor.SetNote(
			workspace,
			pattern,
			3,
			1,
			new PatternNoteCut());

		PatternDocumentEditor.SetNote(workspace, pattern, 3, 1, null);

		pattern.Grid[3, 1].Should().BeNull();
	}

	[Test]
	public void ClearingNotePreservesEffectsAndAllocatedCell()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(3, 1);
		cell.Note = new PatternNoteCut();
		cell.Effects.Add(new SetNoteVolumePatternEffect(0.5));

		PatternDocumentEditor.SetNote(workspace, pattern, 3, 1, null);

		pattern.Grid[3, 1].Should().BeSameAs(cell);
		cell.Note.Should().BeNull();
		cell.Effects.Should().ContainSingle();
	}

	[Test]
	public void InsertRowInOneChannelShiftsDownAndDropsBottomCell()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(
				workspace,
				"Pattern",
				rowCount: 4,
				channelCount: 2);
		PatternCell moved = pattern.Grid.GetOrCreateCell(1, 0);
		moved.Note = new PatternNoteOff();
		PatternCell dropped = pattern.Grid.GetOrCreateCell(3, 0);
		dropped.Note = new PatternNoteCut();
		PatternCell untouched = pattern.Grid.GetOrCreateCell(1, 1);
		untouched.Note = new PatternNoteCut();
		uint audioRevision = workspace.Document.AudioRevision;

		PatternDocumentEditor.InsertRow(
			workspace,
			pattern,
			row: 1,
			channel: 0);

		pattern.Grid[1, 0].Should().BeNull();
		pattern.Grid[2, 0].Should().BeSameAs(moved);
		pattern.Grid[3, 0].Should().BeNull();
		pattern.Grid[1, 1].Should().BeSameAs(untouched);
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);
	}

	[Test]
	public void DeleteRowInOneChannelShiftsUpAndClearsBottomCell()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(
				workspace,
				"Pattern",
				rowCount: 4,
				channelCount: 2);
		PatternCell deleted = pattern.Grid.GetOrCreateCell(1, 0);
		deleted.Note = new PatternNoteOff();
		PatternCell moved = pattern.Grid.GetOrCreateCell(2, 0);
		moved.Note = new PatternNoteCut();
		PatternCell untouched = pattern.Grid.GetOrCreateCell(2, 1);
		untouched.Note = new PatternNoteOff();

		PatternDocumentEditor.DeleteRow(
			workspace,
			pattern,
			row: 1,
			channel: 0);

		pattern.Grid[1, 0].Should().BeSameAs(moved);
		pattern.Grid[2, 0].Should().BeNull();
		pattern.Grid[3, 0].Should().BeNull();
		pattern.Grid[2, 1].Should().BeSameAs(untouched);
	}

	[Test]
	public void FullWidthInsertAndDeleteShiftEveryChannelTogether()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(
				workspace,
				"Pattern",
				rowCount: 4,
				channelCount: 3);
		PatternCell[] row =
		[
			pattern.Grid.GetOrCreateCell(1, 0),
			pattern.Grid.GetOrCreateCell(1, 1),
			pattern.Grid.GetOrCreateCell(1, 2),
		];
		for (int channel = 0; channel < row.Length; channel++)
			row[channel].Note = new PatternNoteOff();

		PatternDocumentEditor.InsertRow(
			workspace,
			pattern,
			row: 1,
			channel: null);

		for (int channel = 0; channel < row.Length; channel++)
		{
			pattern.Grid[1, channel].Should().BeNull();
			pattern.Grid[2, channel].Should().BeSameAs(row[channel]);
		}

		PatternDocumentEditor.DeleteRow(
			workspace,
			pattern,
			row: 1,
			channel: null);

		for (int channel = 0; channel < row.Length; channel++)
			pattern.Grid[1, channel].Should().BeSameAs(row[channel]);
	}

	[Test]
	public void RowShiftWithNoPopulatedCellsIsNoOp()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(
				workspace,
				"Pattern",
				rowCount: 4,
				channelCount: 2);
		uint documentRevision = workspace.Document.DocumentRevision;
		uint audioRevision = workspace.Document.AudioRevision;

		PatternDocumentEditor.InsertRow(
			workspace,
			pattern,
			row: 2,
			channel: 1);

		workspace.Document.DocumentRevision.Should().Be(documentRevision);
		workspace.Document.AudioRevision.Should().Be(audioRevision);
	}

	[Test]
	public void LayoutChangeMarksOneAudioRevision()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		uint documentRevision = workspace.Document.DocumentRevision;
		uint audioRevision = workspace.Document.AudioRevision;

		PatternDocumentEditor.UpdateLayout(
			workspace,
			pattern,
			rowCount: 96,
			channelCount: 12,
			minorHighlightRows: 3,
			majorHighlightRows: 12);

		pattern.RowCount.Should().Be(96);
		pattern.ChannelCount.Should().Be(12);
		pattern.MinorHighlightRows.Should().Be(3);
		pattern.MajorHighlightRows.Should().Be(12);
		workspace.Document.DocumentRevision.Should().Be(documentRevision + 1);
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);
	}

	[Test]
	public void ShrinkReportsWhetherPopulatedCellsWouldBeDiscarded()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		pattern.Grid.GetOrCreateCell(20, 6).Note = new PatternNoteOff();

		PatternDocumentEditor.WouldDiscardCells(
			pattern,
			rowCount: 16,
			channelCount: 8).Should().BeTrue();
		PatternDocumentEditor.WouldDiscardCells(
			pattern,
			rowCount: 64,
			channelCount: 6).Should().BeTrue();
		PatternDocumentEditor.WouldDiscardCells(
			pattern,
			rowCount: 64,
			channelCount: 8).Should().BeFalse();
	}

	[Test]
	public void CellProjectionResolvesLiveSourceNameAndShowsEffectCount()
	{
		DocumentWorkspace workspace = new();
		ObjectId sourceId = workspace.Document.AllocateObjectId();
		workspace.Document.Add(
			new SampleDefinition(
				sourceId,
				"Snare",
				new Heresy.Core.Assets.ExternalAssetReference(
					System.IO.Path.GetFullPath("snare.wav"))));
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = sourceId;
		cell.Note = new StartPatternNote();
		cell.Effects.Add(new SetNoteVolumePatternEffect(0.5));
		cell.Effects.Add(new PatternNoteDelayPatternEffectForTest());

		PatternCellViewModel view =
			PatternCellViewModel.Create(workspace.Document, pattern, 0, 0);

		view.NoteText.Should().Be("C-4");
		view.SourceText.Should().Contain("Snare");
		view.SourceText.Should().Contain($"<{sourceId.Value}>");
		view.EffectCount.Should().Be(2);
		view.DisplayText.Should().Contain("+2 fx");
	}

	private sealed record PatternNoteDelayPatternEffectForTest : PatternEffect;
	[Test]
	public void SetSourceCreatesSparseCellAndClearingLastValueRemovesIt()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		ObjectId sourceId = workspace.Document.AllocateObjectId();
		workspace.Document.Add(
			new SampleDefinition(
				sourceId,
				"Kick",
				new Heresy.Core.Assets.ExternalAssetReference(
					System.IO.Path.GetFullPath("kick.wav"))));
		uint audioRevision = workspace.Document.AudioRevision;

		PatternDocumentEditor.SetSource(
			workspace,
			pattern,
			3,
			1,
			sourceId);

		pattern.Grid[3, 1]!.SourceId.Should().Be(sourceId);
		workspace.Document.AudioRevision.Should().Be(audioRevision + 1);

		PatternDocumentEditor.SetSource(
			workspace,
			pattern,
			3,
			1,
			ObjectId.None);

		pattern.Grid[3, 1].Should().BeNull();
	}

	[Test]
	public void SetSourceRejectsNonSoundObject()
	{
		DocumentWorkspace workspace = new();
		DataPatternDefinition pattern =
			PatternDocumentEditor.CreateDataPattern(workspace, "Pattern");
		ObjectId envelopeId = workspace.Document.AllocateObjectId();
		workspace.Document.Add(
			new Heresy.Core.Envelopes.NodeEnvelopeDefinition(
				envelopeId,
				"Envelope"));

		var action = () =>
			PatternDocumentEditor.SetSource(
				workspace,
				pattern,
				0,
				0,
				envelopeId);

		action.Should().Throw<InvalidOperationException>();
		pattern.Grid[0, 0].Should().BeNull();
	}

}
