using AwesomeAssertions;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternSourceSelectionTests
{
	[Test]
	public void InitialSourceUsesFirstNoteInRowMajorOrderWithColumnPrecedence()
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Pattern");
		ObjectId first = (ObjectId)17U, later = (ObjectId)9U;
		PatternSourceOption[] sources = [new(later, "Other", SongObjectKind.Sample), new(first, "First", SongObjectKind.Instrument)];
		pattern.Grid.GetOrCreateCell(0, 0).SourceId = later;
		var cell = pattern.Grid.GetOrCreateCell(3, 2);
		cell.Note = new StartPatternNote(later);
		cell.SourceId = first;
		pattern.Grid.GetOrCreateCell(3, 3).Note = new StartPatternNote(later);
		pattern.Grid.GetOrCreateCell(4, 0).Note = new StartPatternNote(later);
		PatternSourceSelection.FindInitialSource(pattern, sources).Should().BeSameAs(sources[1]);
		cell.SourceId.Should().Be(first);
		cell.SourceId = ObjectId.None;
		PatternSourceSelection.FindInitialSource(pattern, sources).Should().BeSameAs(sources[0]);
	}

	[Test]
	public void InitialSourceSkipsUnresolvedNotesAndFallsBackOnlyWhenNoneResolve()
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Pattern");
		ObjectId id = (ObjectId)17U;
		PatternSourceOption[] sources = [new(id, "First", SongObjectKind.Instrument)];
		PatternSourceSelection.FindInitialSource(pattern, sources).Should().BeNull();
		var later = pattern.Grid.GetOrCreateCell(2, 1);
		var cell = pattern.Grid.GetOrCreateCell(1, 0);
		foreach (PatternNoteEntry note in new PatternNoteEntry[] { new PatternNoteCut(), new PatternNoteOff(), new StartPatternNote(), new StartPatternNote((ObjectId)99U) })
		{
			cell.Note = note;
			later.Note = null;
			PatternSourceSelection.FindInitialSource(pattern, sources).Should().BeNull();
			later.Note = new StartPatternNote(id);
			PatternSourceSelection.FindInitialSource(pattern, sources).Should().BeSameAs(sources[0]);
		}
	}

	[Test]
	public void ExplicitCellSourceSelectsMatchingToolbarOption()
	{
		ObjectId sourceId = (ObjectId)17U;
		PatternCell cell = new() { SourceId = sourceId };
		PatternSourceOption[] sources =
		[
			new((ObjectId)9U, "Other", SongObjectKind.Sample),
			new(sourceId, "Piano", SongObjectKind.Instrument),
		];

		PatternSourceOption? selected =
			PatternSourceSelection.FindExplicitSource(
				cell,
				sources);

		selected.Should().BeSameAs(sources[1]);
	}

	[Test]
	public void BlankCellSourceDoesNotResolveRememberedSource()
	{
		PatternCell cell = new();
		PatternSourceOption[] sources =
		[
			new((ObjectId)17U, "Piano", SongObjectKind.Instrument),
		];

		PatternSourceSelection.FindExplicitSource(
				cell,
				sources)
			.Should().BeNull();
	}

	[Test]
	public void MissingCellSourceCannotBecomeToolbarSelection()
	{
		PatternCell cell =
			new()
			{
				SourceId = (ObjectId)99U,
			};
		PatternSourceOption[] sources =
		[
			new((ObjectId)17U, "Piano", SongObjectKind.Instrument),
		];

		PatternSourceSelection.FindExplicitSource(
				cell,
				sources)
			.Should().BeNull();
	}

	[Test]
	public void EmptyCellHasNoExplicitSource()
	{
		PatternSourceOption[] sources =
		[
			new((ObjectId)17U, "Piano", SongObjectKind.Instrument),
		];

		PatternSourceSelection.FindExplicitSource(
				cell: null,
				sources)
			.Should().BeNull();
	}
}
