using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class DataPatternDefinitionTests
{
	[Test]
	public void ExplicitRowAcquisitionDoesNotReadEarlierOrLaterRows()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Delivered row")
		{
			RowCount = 4,
			ChannelCount = 2,
		};
		ObjectId before = (ObjectId)10U, after = (ObjectId)20U;
		pattern.Grid.GetOrCreateCell(0, 0).SourceId = before;
		pattern.Grid.GetOrCreateCell(3, 0).SourceId = after;
		pattern.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote();
		var cell = pattern.Grid.GetOrCreateCell(2, 1);
		cell.Note = new PatternNoteCut();
		cell.Effects.Add(new SetTempoPatternEffect(150));
		SequencingContext context = new();
		ObjectId selected = (ObjectId)30U;
		context.GetPhysicalChannelState(0).CurrentSourceId = selected;

		RawPatternStep[] empty = pattern.EnumerateRawRow(context, 1).ToArray();
		Assert.That(empty, Is.EqualTo(new RawPatternStep[] { new RawPatternStep.Advance(2) }));
		RawPatternStep[] steps = pattern.EnumerateRawRow(context, 2).ToArray();
		Assert.That(steps.Select(s => s.Row), Is.EqualTo(new[] { 2.0, 2.0, 2.0, 3.0 }));
		var notes = steps.OfType<RawPatternStep.Emit>().Select(s => s.Note).ToArray();
		Assert.That(notes[0].Target, Is.EqualTo(ChannelTarget.Physical(0)));
		Assert.That(notes[0].Commands.Single(), Is.EqualTo(new StartNoteCommand(selected)));
		Assert.That(notes[1].Target, Is.EqualTo(ChannelTarget.Global));
		Assert.That(notes[1].Commands.Single(), Is.EqualTo(new SetTempoCommand(150)));
		Assert.That(notes[2].Target, Is.EqualTo(ChannelTarget.Physical(1)));
		Assert.That(notes[2].Commands.Single(), Is.TypeOf<NoteCutCommand>());
		Assert.That(context.GetPhysicalChannelState(0).CurrentSourceId, Is.EqualTo(selected));
		Assert.Throws<ArgumentOutOfRangeException>(() => pattern.EnumerateRawRow(context, -1));
		Assert.Throws<ArgumentOutOfRangeException>(() => pattern.EnumerateRawRow(context, 4));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void CapturedRowIsIndependentOfLaterEditsAndUsesDeliveryContext(bool selected)
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Edited input")
		{ RowCount = 8, ChannelCount = 3 };
		var cell = pattern.Grid.GetOrCreateCell(6, 2);
		cell.Note = new StartPatternNote(pitchMultiplier: 1.5);
		cell.Volume = 0.5;
		cell.Effects.Add(new RetriggerPatternEffect(0x22));
		cell.Effects.Add(new SetTempoPatternEffect(200));
		pattern.Grid.GetOrCreateCell(6, 0).Note = new PatternNoteCut();
		var captured = pattern.CaptureRow(6, selected ? 2 : null);

		cell.Note = new StartPatternNote(pitchMultiplier: 2);
		cell.Volume = 0.25;
		cell.Effects.Clear();
		cell.Effects.Add(new RetriggerPatternEffect(0x04));
		var edited = pattern.CaptureRow(6, selected ? 2 : null);
		pattern.RowCount = 1;
		pattern.ChannelCount = 1;

		SequencingContext context = new();
		context.GetPhysicalChannelState(2).CurrentSourceId = (ObjectId)42U;
		var first = captured.EnumerateRawSteps(context).OfType<RawPatternStep.Emit>()
			.Select(e => e.Note).ToArray();
		var start = first.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single();
		Assert.That(start.SourceId, Is.EqualTo((ObjectId)42U));
		Assert.That(start.PitchMultiplier, Is.EqualTo(1.5));
		Assert.That(start.Volume, Is.EqualTo(0.5));
		Assert.That(first.SelectMany(n => n.Commands).OfType<ApplyRetriggerCommand>().Count(), Is.EqualTo(1));
		Assert.That(first.SelectMany(n => n.Commands).OfType<SetTempoCommand>().Single(),
			Is.EqualTo(new SetTempoCommand(200)));
		Assert.That(first.SelectMany(n => n.Commands).OfType<NoteCutCommand>().Count(), Is.EqualTo(selected ? 0 : 1));
		Assert.That(first.All(n => n.Offset.RowOffset == 6), Is.True);
		Assert.That(captured.RowCount, Is.EqualTo(8));
		Assert.That(captured.ChannelCount, Is.EqualTo(3));

		context.GetPhysicalChannelState(2).CurrentSourceId = (ObjectId)43U;
		var second = edited.EnumerateRawSteps(context).OfType<RawPatternStep.Emit>()
			.Select(e => e.Note).ToArray();
		var updated = second.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single();
		Assert.That(updated.SourceId, Is.EqualTo((ObjectId)43U));
		Assert.That(updated.PitchMultiplier, Is.EqualTo(2));
		Assert.That(updated.Volume, Is.EqualTo(0.25));
		Assert.That(second.SelectMany(n => n.Commands).OfType<SetTempoCommand>(), Is.Empty);
		Assert.Throws<ArgumentOutOfRangeException>(() => pattern.CaptureRow(6));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SelectedChannelAcquisitionMatchesFullRowWithOtherCellsAbsent(bool deferred)
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Projection")
		{ RowCount = 2, ChannelCount = 2 };
		var ignored = pattern.Grid.GetOrCreateCell(0, 0);
		ignored.SourceId = (ObjectId)11U;
		ignored.Note = new PatternNoteCut();
		ignored.Effects.Add(new SetSpeedPatternEffect(3));
		var chosen = pattern.Grid.GetOrCreateCell(0, 1);
		chosen.SourceId = (ObjectId)42U;
		chosen.Note = new StartPatternNote(pitchMultiplier: 1.5);
		chosen.Volume = 0.5;
		chosen.Effects.Add(new TonePortamentoPatternEffect(0x12));
		chosen.Effects.Add(new TrackerNoteDelayPatternEffect(3));
		chosen.Effects.Add(new SetTempoPatternEffect(200));
		var blank = pattern.Grid.GetOrCreateCell(1, 1);
		blank.SourceId = (ObjectId)99U;
		blank.Volume = 0.25;
		blank.Effects.Add(new RetriggerPatternEffect(0x22));
		var reference = new DataPatternDefinition((ObjectId)2U, "Filtered reference")
		{ RowCount = 2, ChannelCount = 2 };
		for (int row = 0; row < 2; row++)
		{
			var source = pattern.Grid[row, 1]!;
			var target = reference.Grid.GetOrCreateCell(row, 1);
			target.SourceId = source.SourceId;
			target.Note = source.Note;
			target.Volume = source.Volume;
			target.Effects.AddRange(source.Effects);
		}
		SequencingContext context = new() { ResolvePatternSourcesAtRowTime = deferred };
		SequencingContext expectedContext = new() { ResolvePatternSourcesAtRowTime = deferred };
		for (int row = 0; row < 2; row++)
		{
			var actual = pattern.EnumerateRawChannel(context, row, 1)
				.OfType<RawPatternStep.Emit>().Select(e => e.Note).ToArray();
			var expected = reference.EnumerateRawRow(expectedContext, row)
				.OfType<RawPatternStep.Emit>().Select(e => e.Note).ToArray();
			Assert.That(actual, Is.EqualTo(expected).Using<NoteEvent>(
				(left, right) => left.Offset == right.Offset
					&& left.Target == right.Target
					&& left.Commands.SequenceEqual(right.Commands)));
			Assert.That(actual, Is.Not.Empty);
		}
		Assert.That(context.GetPhysicalChannelState(0).CurrentSourceId, Is.EqualTo(ObjectId.None));
		Assert.That(context.GetPhysicalChannelState(1).CurrentSourceId,
			Is.EqualTo(deferred ? ObjectId.None : (ObjectId)99U));
		Assert.Throws<ArgumentOutOfRangeException>(() => pattern.EnumerateRawChannel(context, 0, 2));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void DeliveredRowsUseSameTranslationAsSequentialEnumeration(bool deferred)
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Same raw commands")
		{ RowCount = 5, ChannelCount = 2 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = (ObjectId)17U;
		first.Note = new StartPatternNote();
		first.Effects.Add(new SetSpeedPatternEffect(3));
		var second = pattern.Grid.GetOrCreateCell(2, 0);
		second.Note = new StartPatternNote(pitchMultiplier: 1.5);
		second.Effects.Add(new TonePortamentoPatternEffect(0x12));
		pattern.Grid.GetOrCreateCell(4, 1).Note = new PatternNoteOff();

		SequencingContext sequential = new() { ResolvePatternSourcesAtRowTime = deferred };
		SequencingContext delivered = new() { ResolvePatternSourcesAtRowTime = deferred };
		NoteEvent[] expected = pattern.EnumerateRawSteps(sequential)
			.OfType<RawPatternStep.Emit>().Select(e => e.Note).ToArray();
		NoteEvent[] actual = Enumerable.Range(0, pattern.RowCount)
			.SelectMany(row => pattern.EnumerateRawRow(delivered, row))
			.OfType<RawPatternStep.Emit>().Select(e => e.Note).ToArray();
		Assert.That(actual, Is.EqualTo(expected).Using<NoteEvent>(
			(left, right) => left.Offset == right.Offset
				&& left.Target == right.Target
				&& left.Commands.SequenceEqual(right.Commands)));
		Assert.That(delivered.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo(sequential.GetPhysicalChannelState(0).CurrentSourceId));
	}

	[Test]
	public void IncrementalEmptyDataPatternCooperatesAfterHundredSilentRows()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Silent")
		{
			RowCount = 250,
			ChannelCount = 1,
		};

		using IEnumerator<RawPatternStep> cursor =
			pattern.EnumerateRawSteps(new SequencingContext()).GetEnumerator();

		List<double> advances = [];
		while (cursor.MoveNext())
		{
			Assert.That(cursor.Current, Is.TypeOf<RawPatternStep.Advance>());
			advances.Add(cursor.Current.Row);
		}

		Assert.That(advances, Is.EqualTo(new[] { 100.0, 200.0, 250.0 }));
	}

	[Test]
	public void IncrementalDataPatternPreservesGlobalAndChannelEventOrdering()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Steps")
		{
			RowCount = 300,
			ChannelCount = 2,
		};
		pattern.Grid.GetOrCreateCell(50, 1).Note = new PatternNoteCut();
		PatternCell later = pattern.Grid.GetOrCreateCell(175, 0);
		later.Note = new PatternNoteOff();
		later.Effects.Add(new SetTempoPatternEffect(200));

		RawPatternStep[] steps =
			pattern.EnumerateRawSteps(new SequencingContext()).ToArray();
		Assert.That(steps.Select(s => s.Row),
			Is.EqualTo(new[] { 50.0, 150.0, 175.0, 175.0, 275.0, 300.0 }));
		Assert.That(steps.Select(s => s is RawPatternStep.Advance),
			Is.EqualTo(new[] { false, true, false, false, true, true }));
		Assert.That(((RawPatternStep.Emit)steps[2]).Note.Target,
			Is.EqualTo(ChannelTarget.Global));
		Assert.That(((RawPatternStep.Emit)steps[3]).Note.Target,
			Is.EqualTo(ChannelTarget.Physical(0)));
	}

	[Test]
	public void IncrementalDataPatternDoesNotExecuteFutureSourceSelectionBeforeYield()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Lazy")
		{
			RowCount = 210,
			ChannelCount = 1,
		};
		ObjectId laterSource = (ObjectId)42U;
		PatternCell future = pattern.Grid.GetOrCreateCell(175, 0);
		future.SourceId = laterSource;
		future.Note = new StartPatternNote();
		SequencingContext context = new();
		using IEnumerator<RawPatternStep> cursor =
			pattern.EnumerateRawSteps(context).GetEnumerator();

		Assert.That(context.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo(ObjectId.None));
		Assert.That(cursor.MoveNext(), Is.True);
		Assert.That(cursor.Current, Is.TypeOf<RawPatternStep.Advance>());
		Assert.That(cursor.Current.Row, Is.EqualTo(100));
		Assert.That(context.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo(ObjectId.None));
		Assert.That(cursor.MoveNext(), Is.True);
		Assert.That(cursor.Current, Is.TypeOf<RawPatternStep.Emit>());
		Assert.That(((RawPatternStep.Emit)cursor.Current).Note.Offset.RowOffset,
			Is.EqualTo(175));
		Assert.That(context.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo(laterSource));
	}

	[Test]
	public void IncrementalRawEventsMatchLegacyGenerateRawNotes()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Same translation")
		{
			RowCount = 250,
			ChannelCount = 2,
		};
		pattern.Grid.GetOrCreateCell(40, 0).Note = new PatternNoteCut();
		PatternCell cell = pattern.Grid.GetOrCreateCell(209, 1);
		cell.Note = new PatternNoteOff();
		cell.Effects.Add(new SetSpeedPatternEffect(3));

		NoteScheduleBuilder legacy = new();
		pattern.GenerateRawNotes(new SequencingContext(), legacy, out double rowCount);
		NoteEvent[] emitted = pattern.EnumerateRawSteps(new SequencingContext())
			.OfType<RawPatternStep.Emit>().Select(x => x.Note).ToArray();

		Assert.That(rowCount, Is.EqualTo(250));
		Assert.That(emitted, Is.EqualTo(legacy.Freeze().ToArray()).Using<NoteEvent>(
			(left, right) => left.Offset == right.Offset
				&& left.Target == right.Target
				&& left.Commands.SequenceEqual(right.Commands)));
	}

	[Test]
	public void EmptyPatternGeneratesNoEventsAndReportsConfiguredRowCount()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Empty")
		{
			RowCount = 32,
			ChannelCount = 4,
		};
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out double rowCount);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(0));
		Assert.That(rowCount, Is.EqualTo(32.0));
	}

	[Test]
	public void StartNoteTranslatesToStartNoteCommandOnPhysicalChannel()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		pattern.Grid.GetOrCreateCell(3, 2).Note = new StartPatternNote(
			(ObjectId)17U,
			pitchMultiplier: 1.5,
			playbackSpeedMultiplier: 0.5,
			mixdown: true);
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(schedule[0].Offset.RowOffset, Is.EqualTo(3.0));
		Assert.That(schedule[0].Target, Is.EqualTo(ChannelTarget.Physical(2)));
		Assert.That(schedule[0].Commands.Count, Is.EqualTo(1));

		StartNoteCommand command = (StartNoteCommand)schedule[0].Commands[0];
		Assert.That(command.SourceId, Is.EqualTo((ObjectId)17U));
		Assert.That(command.PitchMultiplier, Is.EqualTo(1.5));
		Assert.That(command.PlaybackSpeedMultiplier, Is.EqualTo(0.5));
		Assert.That(command.Mixdown, Is.True);
	}

	[Test]
	public void NoteOffAndCutTranslateFromNoteColumn()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteOff();
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(2));
		Assert.That(schedule[0].Commands[0], Is.TypeOf<NoteOffCommand>());
		Assert.That(schedule[1].Commands[0], Is.TypeOf<NoteCutCommand>());
	}

	[Test]
	public void TimingEffectsBecomeSeparateGlobalEvent()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(5, 3);
		cell.Note = new PatternNoteCut();
		cell.Effects.Add(new SetTempoPatternEffect(150.0));
		cell.Effects.Add(new SetSpeedPatternEffect(4));
		cell.Effects.Add(new SetNoteVolumePatternEffect(0.75));
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(2));

		NoteEvent global = schedule[0];
		Assert.That(global.Target, Is.EqualTo(ChannelTarget.Global));
		Assert.That(global.Offset.RowOffset, Is.EqualTo(5.0));
		Assert.That(global.Commands.Count, Is.EqualTo(2));
		Assert.That(global.Commands[0], Is.EqualTo(new SetTempoCommand(150.0)));
		Assert.That(global.Commands[1], Is.EqualTo(new SetSpeedCommand(4)));

		NoteEvent channel = schedule[1];
		Assert.That(channel.Target, Is.EqualTo(ChannelTarget.Physical(3)));
		Assert.That(channel.Commands.Count, Is.EqualTo(2));
		Assert.That(channel.Commands[0], Is.TypeOf<NoteCutCommand>());
		Assert.That(channel.Commands[1], Is.EqualTo(new SetNoteVolumeCommand(0.75)));
	}

	[Test]
	public void ChannelEffectsTranslateInStoredOrder()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 1);
		cell.Effects.Add(new SetNoteVolumePatternEffect(0.5));
		cell.Effects.Add(new SetOverallChannelVolumePatternEffect(0.25));
		cell.Effects.Add(new SetPlaybackFrequencyPatternEffect(440.0));
		cell.Effects.Add(new SetPlaybackOffsetPatternEffect(TimeSpan.FromMilliseconds(125)));
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(schedule[0].Commands[0], Is.EqualTo(new SetNoteVolumeCommand(0.5)));
		Assert.That(schedule[0].Commands[1], Is.EqualTo(new SetOverallChannelVolumeCommand(0.25)));
		Assert.That(schedule[0].Commands[2], Is.EqualTo(new SetPlaybackFrequencyCommand(440.0)));
		Assert.That(schedule[0].Commands[3], Is.EqualTo(new SetPlaybackOffsetCommand(TimeSpan.FromMilliseconds(125))));
	}

	[Test]
	public void GridEnumeratesCellsInRowMajorOrder()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern")
		{
			RowCount = 8,
			ChannelCount = 4,
		};
		pattern.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(1, 3).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(1, 1).Note = new PatternNoteCut();
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(3));
		Assert.That(schedule[0].Offset.RowOffset, Is.EqualTo(1.0));
		Assert.That(schedule[0].Target, Is.EqualTo(ChannelTarget.Physical(1)));
		Assert.That(schedule[1].Offset.RowOffset, Is.EqualTo(1.0));
		Assert.That(schedule[1].Target, Is.EqualTo(ChannelTarget.Physical(3)));
		Assert.That(schedule[2].Offset.RowOffset, Is.EqualTo(3.0));
		Assert.That(schedule[2].Target, Is.EqualTo(ChannelTarget.Physical(0)));
	}

	[Test]
	public void ResizingPatternPreservesOverlapAndDropsCellsOutsideNewDimensions()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell retained = pattern.Grid.GetOrCreateCell(2, 1);
		retained.Note = new PatternNoteCut();
		PatternCell dropped = pattern.Grid.GetOrCreateCell(20, 6);
		dropped.Note = new PatternNoteOff();

		pattern.RowCount = 8;
		pattern.ChannelCount = 2;

		Assert.That(pattern.Grid.RowCount, Is.EqualTo(8));
		Assert.That(pattern.Grid.ChannelCount, Is.EqualTo(2));
		Assert.That(pattern.Grid[2, 1], Is.SameAs(retained));
		Assert.Throws<ArgumentOutOfRangeException>(() => _ = pattern.Grid[20, 1]);
		Assert.Throws<ArgumentOutOfRangeException>(() => _ = pattern.Grid[2, 6]);
	}
	[Test]
	public void EmptyTrackerEffectIsPersistableEditorSlotAndGeneratesNoCommand()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Effects.Add(new EmptyTrackerPatternEffect());
		cell.Effects.Add(new SetNoteVolumePatternEffect(0.5));
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(schedule[0].Commands, Has.Count.EqualTo(1));
		Assert.That(
			schedule[0].Commands[0],
			Is.EqualTo(new SetNoteVolumeCommand(0.5)));
	}

	[Test]
	public void PatternVolumeMakesOtherwiseEmptyCellNonEmpty()
	{
		PatternCell cell = new()
		{
			Volume = 0.5,
		};

		Assert.That(cell.IsEmpty, Is.False);
	}

	[TestCase(-0.01)]
	[TestCase(1.01)]
	[TestCase(double.NaN)]
	[TestCase(double.PositiveInfinity)]
	public void PatternVolumeRejectsValuesOutsideNormalizedRange(double volume)
	{
		PatternCell cell = new();

		Assert.Throws<ArgumentOutOfRangeException>(
			() => cell.Volume = volume);
	}

	[Test]
	public void StartNoteFoldsPatternVolumeIntoStartCommand()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote((ObjectId)17U);
		cell.Volume = 0.75;
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(schedule[0].Commands, Has.Count.EqualTo(1));
		Assert.That(
			schedule[0].Commands[0],
			Is.EqualTo(
				new StartNoteCommand(
					(ObjectId)17U,
					Volume: 0.75)));
	}

	[Test]
	public void VolumeOnlyRowBecomesSetNoteVolumeCommand()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		pattern.Grid.GetOrCreateCell(3, 2).Volume = 0.5;
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(schedule[0].Offset.RowOffset, Is.EqualTo(3.0));
		Assert.That(schedule[0].Target, Is.EqualTo(ChannelTarget.Physical(2)));
		Assert.That(
			schedule[0].Commands,
			Is.EqualTo(
				new NoteCommand[]
				{
					new SetNoteVolumeCommand(0.5),
				}));
	}

	[Test]
	public void TonePortamentoTargetUsesVolumeAsCurrentNoteCommand()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote((ObjectId)17U, 2.0);
		cell.Volume = 0.25;
		cell.Effects.Add(new TonePortamentoPatternEffect(0x10));
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(schedule[0].Commands, Has.Count.EqualTo(2));
		Assert.That(
			schedule[0].Commands[0],
			Is.EqualTo(new SetNoteVolumeCommand(0.25)));
		ApplyTonePortamentoCommand portamento =
			(ApplyTonePortamentoCommand)schedule[0].Commands[1];
		Assert.That(portamento.TargetNote, Is.Not.Null);
		Assert.That(portamento.TargetNote!.Volume, Is.Null);
	}

	[Test]
	public void NoteCutIgnoresPatternVolumeDuringTranslation()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new PatternNoteCut();
		cell.Volume = 0.25;
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(
			schedule[0].Commands,
			Is.EqualTo(
				new NoteCommand[]
				{
					new NoteCutCommand(),
				}));
		Assert.That(cell.Volume, Is.EqualTo(0.25));
	}

	[Test]
	public void NoteOffKeepsPatternVolumeAsCurrentNoteVolumeCommand()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new PatternNoteOff();
		cell.Volume = 0.5;
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(schedule.Count, Is.EqualTo(1));
		Assert.That(
			schedule[0].Commands,
			Is.EqualTo(
				new NoteCommand[]
				{
					new NoteOffCommand(),
					new SetNoteVolumeCommand(0.5),
				}));
	}

	[Test]
	public void PatternSourceMakesOtherwiseEmptyCellNonEmpty()
	{
		PatternCell cell = new()
		{
			SourceId = (ObjectId)17U,
		};

		Assert.That(cell.IsEmpty, Is.False);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void LifecycleRowsNeverSelectTheirStoredSource(bool deferred)
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Lifecycle")
		{ RowCount = 4, ChannelCount = 1 };
		ObjectId original = (ObjectId)17U, hidden = (ObjectId)23U;
		pattern.Grid.GetOrCreateCell(0, 0).SourceId = original;
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote();
		var off = pattern.Grid.GetOrCreateCell(1, 0);
		off.Note = new PatternNoteOff();
		off.SourceId = hidden;
		var cut = pattern.Grid.GetOrCreateCell(2, 0);
		cut.Note = new PatternNoteCut();
		cut.SourceId = hidden;
		pattern.Grid.GetOrCreateCell(3, 0).Note = new StartPatternNote();

		SequencingContext context = new() { ResolvePatternSourcesAtRowTime = deferred };
		var commands = pattern.EnumerateRawSteps(context).OfType<RawPatternStep.Emit>()
			.SelectMany(e => e.Note.Commands).ToArray();
		Assert.That(commands.OfType<NoteOffCommand>().Count(), Is.EqualTo(1));
		Assert.That(commands.OfType<NoteCutCommand>().Count(), Is.EqualTo(1));
		Assert.That(commands.OfType<SelectPatternSourceCommand>().Select(c => c.SourceId),
			Is.EqualTo(deferred ? new[] { original } : Array.Empty<ObjectId>()));
		Assert.That(commands.OfType<StartNoteCommand>().Last().SourceId,
			Is.EqualTo(deferred ? ObjectId.None : original));
		Assert.That(off.SourceId, Is.EqualTo(hidden));
		Assert.That(cut.SourceId, Is.EqualTo(hidden));

		// The same translation is used by manually captured rows.
		var captured = pattern.CaptureRow(1);
		var capturedCommands = captured.EnumerateRawSteps(context).OfType<RawPatternStep.Emit>()
			.SelectMany(e => e.Note.Commands).ToArray();
		Assert.That(capturedCommands, Is.EqualTo(new NoteCommand[] { new NoteOffCommand() }));
	}

	[Test]
	public void SourceOnlyRowRemembersSourceWithoutEmittingEvent()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		pattern.Grid.GetOrCreateCell(0, 2).SourceId = (ObjectId)17U;
		SequencingContext context = new();
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(context, output, out _);

		Assert.That(output.Freeze().Count, Is.EqualTo(0));
		Assert.That(
			context.GetPhysicalChannelState(2).CurrentSourceId,
			Is.EqualTo((ObjectId)17U));
	}

	[Test]
	public void NoteUsesSourceStoredOnSameRowAndRemembersIt()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 1);
		cell.SourceId = (ObjectId)17U;
		cell.Note = new StartPatternNote(1.5);
		SequencingContext context = new();
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(context, output, out _);

		StartNoteCommand command =
			(StartNoteCommand)output.Freeze()[0].Commands[0];
		Assert.That(command.SourceId, Is.EqualTo((ObjectId)17U));
		Assert.That(command.PitchMultiplier, Is.EqualTo(1.5));
		Assert.That(
			context.GetPhysicalChannelState(1).CurrentSourceId,
			Is.EqualTo((ObjectId)17U));
	}

	[Test]
	public void NoteWithoutSourceUsesRememberedSourceOnItsChannel()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell first = pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = (ObjectId)17U;
		first.Note = new StartPatternNote();
		pattern.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(2.0);
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(
			((StartNoteCommand)schedule[0].Commands[0]).SourceId,
			Is.EqualTo((ObjectId)17U));
		Assert.That(
			((StartNoteCommand)schedule[1].Commands[0]).SourceId,
			Is.EqualTo((ObjectId)17U));
		Assert.That(
			((StartNoteCommand)schedule[1].Commands[0]).PitchMultiplier,
			Is.EqualTo(2.0));
	}

	[Test]
	public void NoteWithoutAnyRememberedSourceIsPlaybackNoOp()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		pattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote();
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		Assert.That(output.Freeze().Count, Is.EqualTo(0));
		Assert.That(pattern.Grid[0, 0]!.Note, Is.Not.Null);
	}

	[Test]
	public void RememberedSourceIsIndependentPerPhysicalChannel()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Pattern");
		PatternCell a = pattern.Grid.GetOrCreateCell(0, 0);
		a.SourceId = (ObjectId)17U;
		a.Note = new StartPatternNote();
		PatternCell b = pattern.Grid.GetOrCreateCell(0, 1);
		b.SourceId = (ObjectId)23U;
		b.Note = new StartPatternNote();
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote();
		pattern.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote();
		NoteScheduleBuilder output = new();

		pattern.GenerateRawNotes(new SequencingContext(), output, out _);

		NoteSchedule schedule = output.Freeze();
		Assert.That(
			((StartNoteCommand)schedule[2].Commands[0]).SourceId,
			Is.EqualTo((ObjectId)17U));
		Assert.That(
			((StartNoteCommand)schedule[3].Commands[0]).SourceId,
			Is.EqualTo((ObjectId)23U));
	}

	[Test]
	public void RememberedSourceSurvivesLaterPatternInvocation()
	{
		SequencingContext context = new();

		DataPatternDefinition first = new((ObjectId)1U, "First");
		first.Grid.GetOrCreateCell(0, 0).SourceId = (ObjectId)17U;
		first.GenerateRawNotes(
			context,
			new NoteScheduleBuilder(),
			out _);

		DataPatternDefinition second = new((ObjectId)2U, "Second");
		second.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote();
		NoteScheduleBuilder output = new();

		second.GenerateRawNotes(context, output, out _);

		StartNoteCommand command =
			(StartNoteCommand)output.Freeze()[0].Commands[0];
		Assert.That(command.SourceId, Is.EqualTo((ObjectId)17U));
	}

}
