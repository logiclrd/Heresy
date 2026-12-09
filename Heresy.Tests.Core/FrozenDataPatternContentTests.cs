using System;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class FrozenDataPatternContentTests
{
	private static DataPatternDefinition Create()
	{
		var pattern = new DataPatternDefinition(new ObjectId(1), "Original")
		{ RowCount = 205, ChannelCount = 3, MinorHighlightRows = 3, MajorHighlightRows = 12 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = new ObjectId(42);
		first.Note = new StartPatternNote(pitchMultiplier: 1.5);
		first.Volume = 0.5;
		first.Effects.Add(new SetSpeedPatternEffect(3));
		first.Effects.Add(new RetriggerPatternEffect(0x22));
		var second = pattern.Grid.GetOrCreateCell(2, 0);
		second.Note = new StartPatternNote(pitchMultiplier: 2.0);
		second.Effects.Add(new TonePortamentoPatternEffect(0x12));
		pattern.Grid.GetOrCreateCell(4, 1).Note = new PatternNoteOff();
		pattern.Grid.GetOrCreateCell(204, 2).Note = new PatternNoteCut();
		return pattern;
	}

	private static RawPatternStep[] Generate(IIncrementalRawPatternNoteGenerator source, bool deferred)
		=> source.EnumerateRawSteps(new SequencingContext { ResolvePatternSourcesAtRowTime = deferred }).ToArray();

	private static bool SameStep(RawPatternStep left, RawPatternStep right)
		=> left is RawPatternStep.Emit a && right is RawPatternStep.Emit b
			? a.Note.Offset == b.Note.Offset && a.Note.Target == b.Note.Target
				&& a.Note.Commands.SequenceEqual(b.Note.Commands)
			: Equals(left, right);

	[TestCase(false)]
	[TestCase(true)]
	public void FrozenContentUsesSameTranslatorAndSurvivesAuthoringMutation(bool deferred)
	{
		DataPatternDefinition pattern = Create();
		RawPatternStep[] original = Generate(pattern, deferred);
		var frozen = pattern.CaptureFrozenContent();
		Assert.That(Generate(frozen, deferred), Is.EqualTo(original).Using<RawPatternStep>(SameStep));
		Assert.That(pattern.CaptureFrozenContent(frozen), Is.SameAs(frozen));

		var first = pattern.Grid[0, 0]!;
		first.Note = new StartPatternNote(pitchMultiplier: 4);
		first.SourceId = new ObjectId(99);
		first.Volume = 0;
		first.Effects.Reverse();
		first.Effects.Add(new SetTempoPatternEffect(180));
		pattern.Name = "Changed";
		pattern.MinorHighlightRows = 4;
		pattern.RowCount = 6;
		pattern.ChannelCount = 2;
		var updated = pattern.CaptureFrozenContent(frozen);

		Assert.That(updated, Is.Not.SameAs(frozen));
		Assert.That(updated.Name, Is.EqualTo("Changed"));
		Assert.That(updated.RowCount, Is.EqualTo(6));
		Assert.That(updated.ChannelCount, Is.EqualTo(2));
		Assert.That(updated.MinorHighlightRows, Is.EqualTo(4));
		Assert.That(updated.SourceColourArgb, Is.EqualTo(frozen.SourceColourArgb));
		Assert.That(Generate(updated, deferred), Is.EqualTo(Generate(pattern, deferred))
			.Using<RawPatternStep>(SameStep));
		Assert.That(Generate(frozen, deferred), Is.EqualTo(original).Using<RawPatternStep>(SameStep));
		Assert.That(frozen.Name, Is.EqualTo("Original"));
		Assert.That(frozen.RowCount, Is.EqualTo(205));
		Assert.That(frozen.ChannelCount, Is.EqualTo(3));
		Assert.That(frozen.MinorHighlightRows, Is.EqualTo(3));
	}

	[Test]
	public void WithCellPublishesDetachedValueAndRetainsPriorVersion()
	{
		DataPatternDefinition pattern = Create();
		var original = pattern.CaptureFrozenContent();
		var revision = new ObjectRevision<DataPatternDefinition.FrozenContent>(original);
		PatternCell edit = new()
		{
			SourceId = new ObjectId(43),
			Note = new StartPatternNote(pitchMultiplier: 3),
			Volume = 0.25,
		};
		edit.Effects.Add(new RetriggerPatternEffect(0x04));
		var changed = original.WithCell(0, 0, edit);
		var successor = revision.Supersede(changed);
		Assert.That(changed.WithCell(0, 0, edit), Is.SameAs(changed));
		Assert.That(revision.AdvanceToHead(), Is.SameAs(successor));
		pattern.Grid[0, 0] = edit;
		var expected = Generate(pattern, false);
		edit.Volume = 1;
		edit.Effects.Clear();
		Assert.That(Generate(changed, false), Is.EqualTo(expected).Using<RawPatternStep>(SameStep));
		Assert.That(Generate(original, false).OfType<RawPatternStep.Emit>()
			.SelectMany(e => e.Note.Commands).OfType<StartNoteCommand>().First().Volume,
			Is.EqualTo(0.5));
		var cleared = changed.WithCell(0, 0, null);
		Assert.That(cleared.WithCell(0, 0, new PatternCell()), Is.SameAs(cleared));
		pattern.Grid.ClearCell(0, 0);
		Assert.That(Generate(cleared, false), Is.EqualTo(Generate(pattern, false))
			.Using<RawPatternStep>(SameStep));
		Assert.Throws<ArgumentOutOfRangeException>(() => original.WithCell(-1, 0, edit));
		Assert.Throws<ArgumentOutOfRangeException>(() => original.WithCell(0, 3, edit));
	}

	[Test]
	public void CaptureHandlesSameWidthResizeEmptyRowsAndMetadataOnlyEdits()
	{
		DataPatternDefinition pattern = Create();
		var first = pattern.CaptureFrozenContent();
		pattern.RowCount = 300;
		var grown = pattern.CaptureFrozenContent(first);
		Assert.That(Generate(grown, true), Is.EqualTo(Generate(pattern, true)).Using<RawPatternStep>(SameStep));
		pattern.Grid.ClearCell(204, 2);
		pattern.Name = "Renamed";
		var edited = pattern.CaptureFrozenContent(grown);
		Assert.That(Generate(edited, true), Is.EqualTo(Generate(pattern, true)).Using<RawPatternStep>(SameStep));
		Assert.That(Generate(grown, true).OfType<RawPatternStep.Emit>()
			.Any(e => e.Note.Commands.OfType<NoteCutCommand>().Any()), Is.True);
		pattern.RowCount = 0;
		var empty = pattern.CaptureFrozenContent(edited);
		Assert.That(Generate(empty, true), Is.EqualTo(Generate(pattern, true)).Using<RawPatternStep>(SameStep));
		Assert.That(pattern.CaptureFrozenContent(empty), Is.SameAs(empty));
		pattern.Name = "Empty";
		var renamed = pattern.CaptureFrozenContent(empty);
		Assert.That(renamed, Is.Not.SameAs(empty));
		Assert.That(renamed.Name, Is.EqualTo("Empty"));
		Assert.That(Generate(renamed, true), Is.EqualTo(Generate(empty, true)));
		Assert.Throws<ArgumentException>(() => new DataPatternDefinition(new ObjectId(2), "Other")
			.CaptureFrozenContent(first));
	}

	[Test]
	public void UnchangedCaptureAllocatesNothing()
	{
		DataPatternDefinition pattern = Create();
		var first = pattern.CaptureFrozenContent();
		for (int i = 0; i < 256; i++)
			_ = pattern.CaptureFrozenContent(first);
		long before = GC.GetAllocatedBytesForCurrentThread();
		var current = first;
		for (int i = 0; i < 512; i++)
			current = pattern.CaptureFrozenContent(current);
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(current, Is.SameAs(first));
		Assert.That(allocated, Is.Zero);
	}
}
