using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class IncrementalPatternTimelineTests
{
	private static NoteEvent[] Through(IncrementalPatternTimeline timeline, double milliseconds)
	{
		List<NoteEvent> result = [];
		while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(milliseconds), out var step))
			if (step is IncrementalPatternTimelineStep.Emit emit)
				result.Add(emit.Note);
		return result.ToArray();
	}

	[Test]
	public void BoundedTimelineDoesNotCommitFutureCommandsAndAdvancesIdleClock()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0.5, 0, new NoteCutCommand()),
			At(1, ChannelTarget.Global, new SetTempoCommand(250))), 2, root);
		Assert.That(Through(timeline, 40), Is.Empty);
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(40)));
		Assert.That(timeline.Tick, Is.EqualTo(2).Within(1e-9));
		Assert.That(Through(timeline, 60).Single().Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(60)));
		Assert.That(Through(timeline, 119), Is.Empty);
		Assert.That(root.State.Tempo, Is.EqualTo(125));
		Assert.That(Through(timeline, 120).Single().Commands.Single(),
			Is.EqualTo(new SetTempoCommand(250)));
		Assert.That(Through(timeline, 250), Is.Empty);
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void ManualRowNaturallyExpiresAndWaitsWithoutLosingContext()
	{
		DataPatternDefinition pattern = new((ObjectId)1U, "Delivered")
		{ RowCount = 3, ChannelCount = 1 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = (ObjectId)42U;
		first.Note = new StartPatternNote();
		first.Effects.Add(new SetSpeedPatternEffect(4));
		first.Effects.Add(new SetTempoPatternEffect(250));
		first.Effects.Add(new RetriggerPatternEffect(0x01));
		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote();
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		List<int> began = [];
		int ended = 0;
		timeline.RowBegan += (_, row, _) => began.Add(row);
		timeline.RowsEnded += (_, _) => ended++;
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
		Assert.That(Through(timeline, 20), Is.Empty);
		timeline.DeliverManualRow(manual, 0);
		var active = Through(timeline, 59);
		Assert.That(active.SelectMany(n => n.Commands).OfType<RetriggerCurrentVoiceCommand>().Count(),
			Is.EqualTo(3));
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.False);
		Assert.That(Through(timeline, 60), Is.Empty);
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
		Assert.That(timeline.IsComplete, Is.False);
		Assert.That(timeline.HasOutstandingWork(manual), Is.True);
		Assert.That(Through(timeline, 300), Is.Empty);
		Assert.That(root.State.Speed, Is.EqualTo(4));
		Assert.That(root.State.Tempo, Is.EqualTo(250));
		Assert.That(began, Is.EqualTo(new[] { 0 }));
		Assert.That(ended, Is.Zero);
		timeline.DeliverManualRow(manual, 2);
		var resumed = Through(timeline, 300);
		Assert.That(resumed.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single().SourceId,
			Is.EqualTo((ObjectId)42U));
		Assert.That(resumed.All(n => n.Offset.TimeOffset == TimeSpan.FromMilliseconds(300)), Is.True);
		Through(timeline, 340);
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True,
			"even the last authored row does not finish the manual cursor");
		Assert.That(began, Is.EqualTo(new[] { 0, 2 }));
		Assert.That(ended, Is.Zero);
		Assert.That(timeline.Cancel(manual), Is.True);
		Assert.That(timeline.IsComplete, Is.True);
	}

	[TestCase(45)]
	[TestCase(120)]
	[TestCase(200)]
	public void MixedManualRowAndChannelDeliveryKeepsContextAndSelectedEffects(int delivery)
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Mixed delivery")
		{ RowCount = 4, ChannelCount = 2 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote((ObjectId)42U);
		first.Effects.Add(new RetriggerPatternEffect(0x01));
		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		var chosen = pattern.Grid.GetOrCreateCell(1, 1);
		chosen.Note = new StartPatternNote((ObjectId)43U);
		chosen.Effects.Add(new TrackerNoteDelayPatternEffect(2));
		chosen.Effects.Add(new SetSpeedPatternEffect(4));
		chosen.Effects.Add(new SetTempoPatternEffect(250));
		pattern.Grid.GetOrCreateCell(2, 0).Effects.Add(new RetriggerPatternEffect(0));
		pattern.Grid.GetOrCreateCell(2, 1).Note = new StartPatternNote();
		pattern.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();

		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		timeline.DeliverManualRow(manual, 0);
		if (delivery == 120)
		{
			Through(timeline, 119);
			Assert.That(timeline.OfferManualRowAtBoundary(manual, 1,
				TimeSpan.FromMilliseconds(119), TimeSpan.FromMilliseconds(120), 1), Is.True);
		}
		else
		{
			Through(timeline, delivery);
			timeline.DeliverManualRow(manual, 1, 1);
		}
		var selected = Through(timeline, delivery);
		Assert.That(selected.SelectMany(n => n.Commands).OfType<StartNoteCommand>(), Is.Empty);
		Assert.That(selected.SelectMany(n => n.Commands).OfType<NoteCutCommand>(), Is.Empty);
		Assert.That(root.State.Speed, Is.EqualTo(4));
		Assert.That(root.State.Tempo, Is.EqualTo(250));
		Assert.That(Through(timeline, delivery + 19), Is.Empty);
		var delayed = Through(timeline, delivery + 20);
		Assert.That(delayed.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single(),
			Is.EqualTo(new StartNoteCommand((ObjectId)43U)));
		Assert.That(delayed.All(n => n.Target == ChannelTarget.Physical(1)), Is.True);
		Assert.That(Through(timeline, delivery + 40), Is.Empty);
		// Blank selected cell: other channel's Cut must not execute.
		timeline.DeliverManualRow(manual, 3, 1);
		Assert.That(Through(timeline, delivery + 80), Is.Empty);
		timeline.DeliverManualRow(manual, 2);
		var resumed = Through(timeline, delivery + 80);
		Assert.That(resumed.SelectMany(n => n.Commands).OfType<RetriggerCurrentVoiceCommand>().Count(), Is.EqualTo(1));
		Assert.That(resumed.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single().SourceId,
			Is.EqualTo((ObjectId)43U));
	}

	[TestCase(45)]
	[TestCase(120)]
	[TestCase(200)]
	public void ManualCursorPreservesWideChannelMemoryAcrossNarrowPatternAndWidening(int delivery)
	{
		var wide = new DataPatternDefinition((ObjectId)1U, "Wide")
		{ RowCount = 2, ChannelCount = 4 };
		var start = wide.Grid.GetOrCreateCell(0, 3);
		start.Note = new StartPatternNote((ObjectId)42U);
		start.Effects.Add(new RetriggerPatternEffect(0x05));
		start.Effects.Add(new TrackerNoteCutPatternEffect(5));
		wide.Grid.GetOrCreateCell(1, 3).Note = new PatternNoteCut();
		var narrow = new DataPatternDefinition((ObjectId)2U, "Narrow")
		{ RowCount = 5, ChannelCount = 1 };
		narrow.Grid.GetOrCreateCell(4, 0).Note = new StartPatternNote((ObjectId)43U);
		var wider = new DataPatternDefinition((ObjectId)3U, "Wider")
		{ RowCount = 3, ChannelCount = 4 };
		wider.Grid.GetOrCreateCell(2, 3).Effects.Add(new RetriggerPatternEffect(0));
		wider.Grid.GetOrCreateCell(1, 3).Note = new StartPatternNote();

		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(wide, root);
		var began = new List<int>();
		timeline.RowBegan += (_, row, _) => began.Add(row);
		timeline.DeliverManualRow(manual, 0);
		Assert.That(Through(timeline, 0).SelectMany(n => n.Commands)
			.OfType<StartNoteCommand>().Single().SourceId, Is.EqualTo((ObjectId)42U));
		// Reject using the old width or an out-of-range incoming row before
		// interrupting or offering anything to the outgoing row.
		Assert.Throws<ArgumentOutOfRangeException>(() =>
			timeline.DeliverManualRow(manual, 4, 3, narrow));
		Assert.Throws<ArgumentOutOfRangeException>(() =>
			timeline.DeliverManualRow(manual, 5, null, narrow));
		if (delivery == 120)
		{
			Through(timeline, 119);
			Assert.That(timeline.OfferManualRowAtBoundary(manual, 4,
				TimeSpan.FromMilliseconds(119), TimeSpan.FromMilliseconds(120), 0, narrow), Is.True);
		}
		else
		{
			Through(timeline, delivery);
			timeline.DeliverManualRow(manual, 4, 0, narrow);
		}
		var switched = Through(timeline, delivery);
		Assert.That(switched.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single().SourceId,
			Is.EqualTo((ObjectId)43U));
		Assert.That(switched.SelectMany(n => n.Commands).OfType<NoteCutCommand>(), Is.Empty);
		Assert.That(Through(timeline, delivery + 120), Is.Empty);
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
		timeline.DeliverManualRow(manual, 2, 3, wider);
		var recalled = Through(timeline, delivery + 120);
		Assert.That(recalled.Single().Target, Is.EqualTo(ChannelTarget.Physical(3)));
		Assert.That(recalled.SelectMany(n => n.Commands).OfType<RetriggerCurrentVoiceCommand>().Single().VolumeTransform,
			Is.Zero);
		Assert.That(Through(timeline, delivery + 219), Is.Empty);
		Assert.That(Through(timeline, delivery + 220).SelectMany(n => n.Commands)
			.OfType<RetriggerCurrentVoiceCommand>().Count(), Is.EqualTo(1));
		Through(timeline, delivery + 240);
		timeline.DeliverManualRow(manual, 1, 3, wider);
		Assert.That(Through(timeline, delivery + 240).SelectMany(n => n.Commands)
			.OfType<StartNoteCommand>().Single().SourceId, Is.EqualTo((ObjectId)42U));
		Assert.That(began, Is.EqualTo(new[] { 0, 4, 2, 1 }));
		Assert.That(timeline.IsComplete, Is.False);
	}

	[Test]
	public void EarlyManualDeliveryCancelsPendingTickWorkAndCleansUpBeforeNewRow()
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Manual")
		{ RowCount = 2, ChannelCount = 3 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote((ObjectId)42U);
		first.Effects.Add(new RetriggerPatternEffect(0x01));
		first.Effects.Add(new TrackerNoteCutPatternEffect(5));
		first.Effects.Add(new VibratoPatternEffect(0x34));
		var delayed = pattern.Grid.GetOrCreateCell(0, 1);
		delayed.Note = new StartPatternNote((ObjectId)43U);
		delayed.Effects.Add(new TrackerNoteDelayPatternEffect(4));
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote();
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		timeline.DeliverManualRow(manual, 0);
		var before = Through(timeline, 45);
		Assert.That(before.SelectMany(n => n.Commands).OfType<RetriggerCurrentVoiceCommand>().Count(),
			Is.EqualTo(2));
		Assert.That(before.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Count(), Is.EqualTo(1));
		timeline.DeliverManualRow(manual, 1);
		var boundary = Through(timeline, 45);
		var commands = boundary.SelectMany(n => n.Commands).ToArray();
		Assert.That(commands.OfType<ClearPitchModulationCommand>().Count(), Is.EqualTo(1));
		Assert.That(commands.OfType<StartNoteCommand>().Single().SourceId, Is.EqualTo((ObjectId)42U));
		Assert.That(Array.FindIndex(commands, c => c is ClearPitchModulationCommand),
			Is.LessThan(Array.FindIndex(commands, c => c is StartNoteCommand)));
		Assert.That(boundary.All(n => n.Offset.TimeOffset == TimeSpan.FromMilliseconds(45)), Is.True);
		Assert.That(Through(timeline, 300), Is.Empty);
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
	}

	[TestCase(125.0, (byte)0x13, 140.0)]
	[TestCase(125.0, (byte)0x03, 110.0)]
	[TestCase(250.0, (byte)0x13, 255.0)]
	[TestCase(35.0, (byte)0x03, 32.0)]
	public void EarlyManualDeliveryCommitsProjectedTempoEndpoint(double initial, byte parameter, double target)
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Tempo")
		{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Effects.Add(new TrackerTempoPatternEffect(parameter));
		SequencingContext root = new();
		root.State.Tempo = initial;
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		timeline.DeliverManualRow(manual, 0);
		var first = Through(timeline, 40);
		Assert.That(first.SelectMany(n => n.Commands).OfType<SetTempoRampCommand>()
			.Single().EndingTempo, Is.EqualTo(target));
		Assert.That(root.State.Tempo, Is.Not.EqualTo(target));
		timeline.DeliverManualRow(manual, 1);
		var boundary = Through(timeline, 40);
		Assert.That(boundary.SelectMany(n => n.Commands).OfType<SetTempoCommand>()
			.Single().TicksPerDiachron, Is.EqualTo(target).Within(1e-9));
		Through(timeline, 1000);
		Assert.That(root.State.Tempo, Is.EqualTo(target).Within(1e-9));
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
	}

	[Test]
	public void EarlyDeliveryCommitsDelayedRowTempoBeforeNextRowsRememberedSlide()
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Tempo")
		{ RowCount = 2, ChannelCount = 1 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Effects.Add(new TrackerTempoPatternEffect(0x12));
		first.Effects.Add(new TrackerPatternDelayPatternEffect(1));
		pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerTempoPatternEffect(0));
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		timeline.DeliverManualRow(manual, 0);
		Through(timeline, 40);
		timeline.DeliverManualRow(manual, 1);
		var commands = Through(timeline, 40).SelectMany(n => n.Commands).ToArray();
		Assert.That(commands.OfType<SetTempoCommand>().Single().TicksPerDiachron,
			Is.EqualTo(145.0));
		Assert.That(commands.OfType<SetTempoRampCommand>().Single().EndingTempo,
			Is.EqualTo(155.0));
		Through(timeline, 500);
		Assert.That(root.State.Tempo, Is.EqualTo(155.0));
	}

	[Test]
	public void EarlyManualTempoInterruptionPreservesConcurrentChildContribution()
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Manual")
		{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Effects.Add(new TrackerTempoPatternEffect(0x13));
		var child = new DataPatternDefinition((ObjectId)2U, "Automatic")
		{ RowCount = 1, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(0, 0).Effects.Add(new TrackerTempoPatternEffect(0x12));
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		timeline.AddFlattenedChild(child, 1, root, physicalChannelOffset: 2);
		timeline.DeliverManualRow(manual, 0);
		Through(timeline, 40);
		double reached = root.State.Tempo;
		double tick = timeline.Tick;
		double committed = reached + (6 - tick) * 15.0 / 6;
		double expectedEnd = committed + (6 - tick) * 10.0 / 6;
		timeline.DeliverManualRow(manual, 1);
		var boundary = Through(timeline, 40);
		var commands = boundary.SelectMany(n => n.Commands).ToArray();
		Assert.That(commands.OfType<SetTempoCommand>().Single().TicksPerDiachron,
			Is.EqualTo(committed).Within(1e-9));
		Assert.That(commands.OfType<SetTempoRampCommand>().Single().EndingTempo,
			Is.EqualTo(expectedEnd).Within(1e-9));
		Through(timeline, 500);
		Assert.That(root.State.Tempo, Is.EqualTo(expectedEnd).Within(1e-9));
	}

	[TestCase(120)]
	[TestCase(200)]
	public void NaturalCleanupIsNotRepeatedByOnTimeOrLateDelivery(int delivery)
	{
		var pattern = new DataPatternDefinition((ObjectId)1U, "Cleanup")
		{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Effects.Add(new VibratoPatternEffect(0x34));
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long manual = timeline.AddManual(pattern, root);
		timeline.DeliverManualRow(manual, 0);
		var old = Through(timeline, delivery);
		var cleanup = old.Single(n => n.Commands.Any(c => c is ClearPitchModulationCommand));
		Assert.That(cleanup.Offset.TimeOffset, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
		timeline.DeliverManualRow(manual, 1);
		Assert.That(Through(timeline, delivery + 200), Is.Empty);
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
	}

	[Test]
	public void ParkedManualCursorDoesNotPreventOtherCursorsFromAdvancing()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		var manualPattern = new DataPatternDefinition((ObjectId)1U, "Manual")
		{ RowCount = 1, ChannelCount = 1 };
		long manual = timeline.AddManual(manualPattern, root);
		long child = timeline.AddFlattenedChild(new RawSource(
			At(0.5, 0, new NoteCutCommand()),
			At(1.5, 0, new NoteOffCommand())), 2, root, physicalChannelOffset: 2);
		timeline.DeliverManualRow(manual, 0);
		var notes = Through(timeline, 200);
		Assert.That(notes.Select(n => n.Offset.TimeOffset),
			Is.EqualTo(new[] { TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(180) }));
		Assert.That(notes.All(n => n.Target == ChannelTarget.Physical(2)), Is.True);
		Assert.That(timeline.IsAwaitingManualRow(manual), Is.True);
		Assert.That(timeline.HasOutstandingWork(child), Is.True);
		Through(timeline, 300);
		Assert.That(timeline.HasOutstandingWork(child), Is.False);
		Assert.That(timeline.HasOutstandingWork(manual), Is.True);
	}

	[Test]
	public void FractionalParentAndChildEventsInterleaveOnSharedTickClock()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0.5, 0, new NoteCutCommand()),
			At(1.0, 0, new NoteOffCommand())), 2, root);
		timeline.Add(new RawSource(
			At(0.25, 0, new NoteOffCommand()),
			At(1.5, 0, new NoteCutCommand())), 2,
			root.FlattenedChild(physicalChannelOffset: 2));

		NoteEvent[] notes = DrainNotes(timeline);
		Assert.That(notes.Select(n => n.Offset.TimeOffset),
			Is.EqualTo(new[]
			{
				TimeSpan.FromMilliseconds(30),
				TimeSpan.FromMilliseconds(60),
				TimeSpan.FromMilliseconds(120),
				TimeSpan.FromMilliseconds(180),
			}));
		Assert.That(notes.Select(n => n.Target),
			Is.EqualTo(new[]
			{
				ChannelTarget.Physical(2),
				ChannelTarget.Physical(0),
				ChannelTarget.Physical(0),
				ChannelTarget.Physical(2),
			}));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(240)));
	}

	[Test]
	public void ExplicitFlattenedChildUsesMappedChannelsAndSharedClock()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0.5, 0, new NoteCutCommand())), 2, root);
		long child = timeline.AddFlattenedChild(new RawSource(
			At(0.25, 1, new NoteOffCommand())), 2, root,
			physicalChannelOffset: 4);

		Assert.That(timeline.HasUnfinishedRows(child), Is.True);
		NoteEvent[] notes = DrainNotes(timeline);
		Assert.That(notes.Select(n => n.Target),
			Is.EqualTo(new[] {
				ChannelTarget.Physical(5),
				ChannelTarget.Physical(0),
			}));
		Assert.That(notes.Select(n => n.Offset.TimeOffset),
			Is.EqualTo(new[] {
				TimeSpan.FromMilliseconds(30),
				TimeSpan.FromMilliseconds(60),
			}));
		Assert.That(timeline.HasOutstandingWork(child), Is.False);
	}

	[Test]
	public void ExplicitFlattenedChildRejectsParentFromDifferentTimeline()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		Assert.Throws<ArgumentException>(() =>
			timeline.AddFlattenedChild(
				new RawSource(At(0, 0, new NoteCutCommand())),
				1, new SequencingContext()));
	}

	[Test]
	public void ChildTempoSetAtFractionalTickMovesParentAndChildLaterEvents()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0.5, 0, new NoteCutCommand()),
			At(1.5, 0, new NoteOffCommand())), 2, root);
		timeline.Add(new RawSource(
			At(0.25, ChannelTarget.Global, new SetTempoCommand(250)),
			At(1.5, 1, new NoteCutCommand())), 2,
			root.FlattenedChild(physicalChannelOffset: 3));

		NoteEvent[] notes = DrainNotes(timeline);
		// Tempo(0.25) follows established tracker timing semantics:
		// timing commands execute at the beginning of the specified row.
		Assert.That(notes.Select(n => n.Offset.TimeOffset),
			Is.EqualTo(new[]
			{
				TimeSpan.Zero,
				TimeSpan.FromMilliseconds(30),
				TimeSpan.FromMilliseconds(90),
				TimeSpan.FromMilliseconds(90),
			}));
		Assert.That(root.State.Tempo, Is.EqualTo(250));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
	}

	[Test]
	public void SpeedChangeAtLaterChildRowDoesNotResizeActiveParentRow()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(At(1.0, 0, new NoteCutCommand())), 2, root);
		timeline.Add(new RawSource(
			At(0.0, ChannelTarget.Global, new SetSpeedCommand(3)),
			At(1.0, 1, new NoteOffCommand())), 2,
			root.FlattenedChild(physicalChannelOffset: 2));

		NoteEvent[] notes = DrainNotes(timeline);
		Assert.That(notes.Select(n => n.Offset.TimeOffset),
			Is.EqualTo(new[] {
				TimeSpan.Zero,
				TimeSpan.FromMilliseconds(60),
				TimeSpan.FromMilliseconds(120),
			}));
		Assert.That(notes.Last().Target, Is.EqualTo(ChannelTarget.Physical(0)));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(180)));
	}

	[Test]
	public void FutureSourceAndTempoStayUnmodifiedUntilTheirActualEvents()
	{
		DataPatternDefinition parent = new((ObjectId)1U, "Tracker")
		{
			RowCount = 3,
			ChannelCount = 1,
		};
		PatternCell future = parent.Grid.GetOrCreateCell(2, 0);
		future.SourceId = (ObjectId)42U;
		future.Effects.Add(new SetTempoPatternEffect(250));
		future.Note = new StartPatternNote();
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(parent, parent.RowCount, root);

		Assert.That(timeline.TryStep(out IncrementalPatternTimelineStep? first), Is.True);
		Assert.That(first, Is.TypeOf<IncrementalPatternTimelineStep.Advance>());
		Assert.That(root.State.Tempo, Is.EqualTo(125));
		Assert.That(root.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo(ObjectId.None));
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
		{
			// The global Tempo event precedes the physical-channel event
			// on the same row. Source selection executes with the latter.
			if (step is IncrementalPatternTimelineStep.Emit emit
				&& emit.Note.Commands.Any(c => c is StartNoteCommand))
				break;
		}
		Assert.That(root.State.Tempo, Is.EqualTo(250));
		Assert.That(root.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo((ObjectId)42U));
	}

	[Test]
	public void SameTimeCommandsHaveDeterministicCursorAndChannelOrder()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(At(0, 1, new NoteCutCommand())), 1,
			root.FlattenedChild(physicalChannelOffset: 2));
		timeline.Add(new RawSource(At(0, 0, new NoteOffCommand())), 1, root);
		timeline.Add(new RawSource(At(0, 0, new NoteCutCommand())), 1, root);

		NoteEvent[] notes = DrainNotes(timeline);
		Assert.That(notes.Select(n => n.Commands.Single().GetType()),
			Is.EqualTo(new[] {
				typeof(NoteOffCommand),
				typeof(NoteCutCommand),
				typeof(NoteCutCommand),
			}));
		Assert.That(notes.Select(n => n.Target.PhysicalChannel),
			Is.EqualTo(new[] { 0, 0, 3 }));
	}

	[Test]
	public void SilentLargePatternReturnsControlBeforeItsEnd()
	{
		DataPatternDefinition silent = new((ObjectId)1U, "Silence")
		{
			RowCount = 10000,
			ChannelCount = 1,
		};
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		timeline.Add(silent, silent.RowCount, context);

		Assert.That(timeline.TryStep(out IncrementalPatternTimelineStep? step), Is.True);
		Assert.That(step, Is.TypeOf<IncrementalPatternTimelineStep.Advance>());
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
	}

	[Test]
	public void ChildStartedAtFractionalNoteCanChangeTempoWithinParentRow()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0.5, 0, new StartNoteCommand((ObjectId)42U)),
			At(1.0, 0, new NoteCutCommand())), 2, root);

		List<NoteEvent> notes = [];
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
		{
			if (step is not IncrementalPatternTimelineStep.Emit emit)
				continue;
			notes.Add(emit.Note);
			if (emit.Note.Commands.Any(c => c is StartNoteCommand))
			{
				timeline.Add(new RawSource(
					At(0, ChannelTarget.Global, new SetTempoCommand(250))),
					1, root.FlattenedChild(physicalChannelOffset: 0));
			}
		}

		Assert.That(notes.Select(e => e.Offset.TimeOffset),
			Is.EqualTo(new[]
			{
				TimeSpan.FromMilliseconds(60),
				TimeSpan.FromMilliseconds(60),
				TimeSpan.FromMilliseconds(90),
			}));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(150)));
	}

	[Test]
	public void CancelledInvocationDisposesItsCursorAndDoesNotEmitLaterNotes()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		long id = timeline.Add(new RawSource(
			At(0.5, 0, new NoteCutCommand()),
			At(1.5, 0, new NoteOffCommand())), 2, root);
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
		{
			if (step is IncrementalPatternTimelineStep.Emit)
				break;
		}
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(60)));
		Assert.That(timeline.Cancel(id), Is.True);
		Assert.That(timeline.Cancel(id), Is.False);
		Assert.That(timeline.IsComplete, Is.True);
		Assert.That(timeline.TryStep(out _), Is.False);
	}

	[Test]
	public void DecreasingRawRowPositionsAreSilentlyDroppedBeforeResolvingLaterCommand()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(1.0, 0, new NoteOffCommand()),
			At(0.5, 0, new NoteCutCommand())), 2, root);

		NoteEvent[] notes = DrainNotes(timeline);
		Assert.That(notes, Has.Length.EqualTo(1));
		Assert.That(notes[0].Commands.Single(), Is.TypeOf<NoteOffCommand>());
		Assert.That(notes[0].Offset.TimeOffset, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(240)));
	}

	[Test]
	public void SkippedRowsDoNotExecuteGlobalSpeedOrChannelCommands()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0, ChannelTarget.Global, new SetSpeedCommand(3)),
			At(1, 0, new NoteOffCommand()),
			At(2, 0, new NoteCutCommand())), 3, root, startRow: 2);

		NoteEvent[] notes = DrainNotes(timeline);
		Assert.That(notes, Has.Length.EqualTo(1));
		Assert.That(notes[0].Commands.Single(), Is.TypeOf<NoteCutCommand>());
		Assert.That(notes[0].Offset.TimeOffset, Is.EqualTo(TimeSpan.Zero));
		Assert.That(root.State.Speed, Is.EqualTo(6));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
	}

	[Test]
	public void UnsupportedAdvancedCommandFailsInsteadOfSilentlyChangingSemantics()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RawSource(
			At(0, 0, new SetGlobalVolumeCommand(0.5))), 1, root);
		Assert.Throws<NotSupportedException>(
			() => timeline.TryStep(out _));
	}

	[Test]
	public void UnboundedSameRowEmissionIsStoppedByCooperationBudget()
	{
		SequencingContext root = new();
		using IncrementalPatternTimeline timeline = new(root);
		timeline.Add(new RepeatingSameRowSource(), 1, root);
		Assert.Throws<InvalidOperationException>(
			() => timeline.TryStep(out _));
	}

	[Test]
	public void CpuCooperationSuspendsPartiallyBufferedRowBeforeCommittingTempo()
	{
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		long id = timeline.Add(new CooperativeRawSource(
			new RawPatternStep.Emit(At(0, ChannelTarget.Global,
				new SetTempoCommand(250))),
			new RawPatternStep.Cooperate(0),
			new RawPatternStep.Emit(At(0.5, 0, new NoteCutCommand())),
			new RawPatternStep.Advance(1)), 1, context);

		Assert.That(timeline.TryStep(out IncrementalPatternTimelineStep? step),
			Is.True);
		Assert.That(step, Is.TypeOf<IncrementalPatternTimelineStep.Cooperate>());
		var checkpoint = (IncrementalPatternTimelineStep.Cooperate)step!;
		Assert.That(checkpoint.InvocationId, Is.EqualTo(id));
		Assert.That(checkpoint.Tick, Is.Zero);
		Assert.That(checkpoint.Time, Is.EqualTo(TimeSpan.Zero));
		Assert.That(timeline.Tick, Is.Zero);
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.Zero));
		Assert.That(context.State.Tempo, Is.EqualTo(125));

		Assert.That(timeline.TryStep(out step), Is.True);
		Assert.That(step, Is.TypeOf<IncrementalPatternTimelineStep.Emit>());
		Assert.That(((IncrementalPatternTimelineStep.Emit)step!).Note
			.Commands.Single(), Is.EqualTo(new SetTempoCommand(250)));
		Assert.That(context.State.Tempo, Is.EqualTo(250));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.Zero));

		Assert.That(timeline.TryStep(out step), Is.True);
		Assert.That(step, Is.TypeOf<IncrementalPatternTimelineStep.Emit>());
		Assert.That(((IncrementalPatternTimelineStep.Emit)step!).Note
			.Commands.Single(), Is.TypeOf<NoteCutCommand>());
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(30)));
		DrainNotes(timeline);
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(60)));
	}

	[Test]
	public void RawTimelineSilentlyDropsEarlierEventsButKeepsEqualRowOrder()
	{
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		timeline.Add(new RawSource(
			At(4, 0, new NoteCutCommand()),
			At(2, 0, new NoteOffCommand()),
			At(3, 0, new NoteOffCommand()),
			At(4, 0, new NoteOffCommand()),
			At(5, 0, new NoteCutCommand())), 6, context);

		NoteEvent[] events = DrainNotes(timeline);
		Assert.That(events.Select(e => e.Offset.TimeOffset), Is.EqualTo(
			new[] { TimeSpan.FromMilliseconds(480),
				TimeSpan.FromMilliseconds(480),
				TimeSpan.FromMilliseconds(600) }));
		Assert.That(events.Select(e => e.Commands.Single().GetType()), Is.EqualTo(
			new[] { typeof(NoteCutCommand), typeof(NoteOffCommand),
				typeof(NoteCutCommand) }));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(720)));
	}

	[Test]
	public void LateRawTempoCommandDoesNotMutateSharedTempoOrRetiming()
	{
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		timeline.Add(new RawSource(
			At(2, 0, new NoteCutCommand()),
			At(1, ChannelTarget.Global, new SetTempoCommand(250)),
			At(3, 0, new NoteOffCommand())), 4, context);

		NoteEvent[] events = DrainNotes(timeline);
		Assert.That(events.Select(e => e.Offset.TimeOffset), Is.EqualTo(
			new[] { TimeSpan.FromMilliseconds(240),
				TimeSpan.FromMilliseconds(360) }));
		Assert.That(context.State.Tempo, Is.EqualTo(125));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(480)));
	}

	[Test]
	public void CpuCheckpointAtFractionalPositionDoesNotMoveMusicalClock()
	{
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		timeline.Add(new CooperativeRawSource(
			new RawPatternStep.Emit(At(0.75, 0, new NoteOffCommand())),
			new RawPatternStep.Cooperate(0.75),
			new RawPatternStep.Emit(At(0.9, 0, new NoteCutCommand()))),
			1, context);

		Assert.That(timeline.TryStep(out IncrementalPatternTimelineStep? step),
			Is.True);
		Assert.That(step, Is.TypeOf<IncrementalPatternTimelineStep.Cooperate>());
		Assert.That(timeline.Tick, Is.Zero);
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.Zero));
		NoteEvent[] events = DrainNotes(timeline);
		Assert.That(events.Select(e => e.Offset.TimeOffset),
			Is.EqualTo(new[]
			{
				TimeSpan.FromMilliseconds(90),
				TimeSpan.FromMilliseconds(108),
			}));
	}

	[Test]
	public void EndlessCpuCooperationReturnsControlAndCancellationDisposesSource()
	{
		SequencingContext context = new();
		InfiniteCooperationRawSource source = new();
		using IncrementalPatternTimeline timeline = new(context);
		long id = timeline.Add(source, 1, context);

		for (int i = 0; i < 3; i++)
		{
			Assert.That(timeline.TryStep(out IncrementalPatternTimelineStep? step),
				Is.True);
			Assert.That(step, Is.TypeOf<IncrementalPatternTimelineStep.Cooperate>());
			Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.Zero));
			Assert.That(timeline.HasUnfinishedRows(id), Is.True);
		}

		Assert.That(timeline.Cancel(id), Is.True);
		Assert.That(source.Disposed, Is.True);
		Assert.That(timeline.IsComplete, Is.True);
	}

	private sealed class CooperativeRawSource(params RawPatternStep[] steps)
		: IIncrementalRawPatternNoteGenerator
	{
		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		{
			foreach (RawPatternStep step in steps)
				yield return step;
		}
	}

	private sealed class InfiniteCooperationRawSource
		: IIncrementalRawPatternNoteGenerator
	{
		public bool Disposed { get; private set; }

		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		{
			try
			{
				while (true)
					yield return new RawPatternStep.Cooperate(0);
			}
			finally
			{
				Disposed = true;
			}
		}
	}


	[Test]
	public void PositiveFixedWallFrequencyCommandExecutesAtItsActualDeadline()
	{
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		timeline.Add(new RawSource(new NoteEvent(
			new MusicalTime(TimeSpan.FromMilliseconds(35), 0),
			ChannelTarget.Physical(0),
			[new SetPlaybackFrequencyCommand(440)])), 1, context);
		NoteEvent[] events = DrainNotes(timeline);
		Assert.That(events, Has.Length.EqualTo(1));
		Assert.That(events[0].Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(35)),
			"The delayed command must not execute during raw-note preparation.");
		Assert.That(events[0].Commands.Single(),
			Is.EqualTo(new SetPlaybackFrequencyCommand(440)));
	}

	private static NoteEvent At(double row, int channel, NoteCommand command)
		=> At(row, ChannelTarget.Physical(channel), command);

	private static NoteEvent At(double row, ChannelTarget target, NoteCommand command)
		=> new(new MusicalTime(TimeSpan.Zero, row), target, [command]);

	private static NoteEvent[] DrainNotes(IncrementalPatternTimeline timeline)
	{
		List<NoteEvent> notes = [];
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
		{
			if (step is IncrementalPatternTimelineStep.Emit emit)
				notes.Add(emit.Note);
		}
		return notes.ToArray();
	}

	private sealed class RawSource(params NoteEvent[] events)
		: IIncrementalRawPatternNoteGenerator
	{
		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		{
			foreach (NoteEvent e in events)
				yield return new RawPatternStep.Emit(e);
		}
	}

	private sealed class RepeatingSameRowSource : IIncrementalRawPatternNoteGenerator
	{
		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		{
			while (true)
				yield return new RawPatternStep.Emit(
					At(0, 0, new NoteCutCommand()));
		}
	}
}
