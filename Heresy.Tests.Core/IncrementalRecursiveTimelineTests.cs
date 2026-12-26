using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class IncrementalRecursiveTimelineTests
{
	[Test]
	public void RootVisitsRetainActualRowsBeforeSequenceStartRowAndDistinctRevisits()
	{
		DataPatternDefinition pattern = Pattern(1, 5);
		pattern.Grid.GetOrCreateCell(4, 0).Effects.Add(new TrackerOrderJumpPatternEffect(0));
		pattern.Grid.GetOrCreateCell(4, 1).Effects.Add(new TrackerPatternBreakPatternEffect(1));
		DataSequenceDefinition sequence = new((ObjectId)2U, "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 4));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(sequence, pattern));
		List<RootRowVisit> began = [];
		List<(RootRowVisit Visit, TimeSpan End, PatternFlowControl Flow)> ended = [];
		timeline.RootRowVisitBegan += began.Add;
		timeline.RootRowVisitEnded += (visit, end, flow) => ended.Add((visit, end, flow));
		int jumps = 0;
		long root = timeline.AddRoot(sequence.Id, shouldFollowOrderJump: _ => ++jumps == 1);
		Drain(timeline);

		Assert.That(began.Select(v => v.Row), Is.EqualTo(new[] { 4, 1, 2, 3, 4 }));
		Assert.That(began.Select(v => v.StartRow), Is.All.EqualTo(4));
		Assert.That(began.Select(v => v.SequenceId), Is.All.EqualTo(sequence.Id));
		Assert.That(began.Select(v => v.SequenceEntryIndex), Is.All.EqualTo(0));
		Assert.That(began.Select(v => v.PatternId), Is.All.EqualTo(pattern.Id));
		Assert.That(began.Select(v => v.RootInvocationId), Is.All.EqualTo(root));
		Assert.That(began.Select(v => v.RowCount), Is.All.EqualTo(5));
		Assert.That(began.Select(v => v.IsDataPattern), Is.All.True);
		Assert.That(began.Select(v => v.Ordinal).Distinct().Count(), Is.EqualTo(5));
		Assert.That(began[0].PatternCursorId, Is.Not.EqualTo(began[4].PatternCursorId));
		Assert.That(ended.Select(v => v.Visit), Is.EqualTo(began));
		Assert.That(began.Select(v => v.StartTime), Is.EqualTo(
			Enumerable.Range(0, 5).Select(i => TimeSpan.FromMilliseconds(120 * i))));
		Assert.That(ended.Select(v => v.End), Is.EqualTo(
			Enumerable.Range(1, 5).Select(i => TimeSpan.FromMilliseconds(120 * i))));
		PatternFlowControl jump = new(0, 1) { SourceRow = 4 };
		Assert.That(ended[0].Flow, Is.EqualTo(jump));
		Assert.That(ended[4].Flow, Is.EqualTo(jump));
		Assert.That(ended.Skip(1).Take(3).Select(v => v.Flow), Is.All.EqualTo(PatternFlowControl.None));
	}

	[Test]
	public void RootVisitEndsUseActualTempoAndExcludeFlattenedChild()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Effects.Add(new SetTempoPatternEffect(250));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		List<RootRowVisit> visits = [];
		List<TimeSpan> ends = [];
		timeline.RootRowVisitBegan += visits.Add;
		timeline.RootRowVisitEnded += (visit, end, flow) => ends.Add(end);
		long root = timeline.AddRoot(parent.Id);
		Drain(timeline);

		Assert.That(visits.Select(v => v.PatternId), Is.EqualTo(new[] { parent.Id, parent.Id }));
		Assert.That(visits.Select(v => v.RootInvocationId), Is.All.EqualTo(root));
		Assert.That(visits.Select(v => v.Row), Is.EqualTo(new[] { 0, 1 }));
		Assert.That(visits.Select(v => v.StartTime), Is.EqualTo(new[] {
			TimeSpan.Zero, TimeSpan.FromMilliseconds(60),
		}));
		Assert.That(ends, Is.EqualTo(new[] {
			TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(120),
		}));
	}

	[Test]
	public void ManualRootVisitEndRetainsOutgoingRevisionAtExactReplacementBoundary()
	{
		SongDocument song = new();
		DataPatternDefinition pattern = Pattern(1, 2);
		song.Add(pattern);
		var first = song.CaptureManualPatternRow(pattern.Id, 0);
		var resolver = new Resolver(first.Revision.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects.Values.ToArray());
		using IncrementalRecursiveTimeline timeline = new(new SequencingContext(), resolver);
		long root = timeline.AddManualRoot(pattern.Id, first.Revision);
		List<RootRowVisit> began = [];
		List<(RootRowVisit Visit, TimeSpan End)> ended = [];
		timeline.RootRowVisitBegan += began.Add;
		timeline.RootRowVisitEnded += (visit, end, flow) => ended.Add((visit, end));
		timeline.DeliverManualRow(root, 0, capture: first.Row, revision: first.Revision);
		while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(60), out _)) { }

		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		song.MarkPatternNoteFieldsChanged(pattern, 1, 0);
		var second = song.CaptureManualPatternRow(pattern.Id, 1);
		Assert.That(timeline.OfferManualRowAtBoundary(root, 1, TimeSpan.FromMilliseconds(119),
			TimeSpan.FromMilliseconds(120), capture: second.Row, revision: second.Revision), Is.True);
		while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(240), out _)) { }

		Assert.That(began.Select(v => v.Row), Is.EqualTo(new[] { 0, 1 }));
		Assert.That(began[0].Revision, Is.SameAs(first.Revision));
		Assert.That(began[1].Revision, Is.SameAs(second.Revision));
		Assert.That(ended.Select(v => v.Visit), Is.EqualTo(began));
		Assert.That(ended.Select(v => v.End), Is.EqualTo(new[] {
			TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(240),
		}));
	}

	[Test]
	public void FlattenedChildTempoWithinParentRowRetimesLaterParentEvent()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Effects.Add(new SetTempoPatternEffect(250));
		child.Grid.GetOrCreateCell(0, 1).Note = new PatternNoteOff();

		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);

		Assert.That(events.Select(e => e.Offset.TimeOffset),
			Is.EqualTo(new[] { TimeSpan.Zero, TimeSpan.Zero,
				TimeSpan.FromMilliseconds(60) }));
		Assert.That(events[0].Commands.Single(), Is.EqualTo(new SetTempoCommand(250)));
		Assert.That(events[1].Commands.Single(), Is.TypeOf<NoteOffCommand>());
		Assert.That(events[2].Commands.Single(),
			Is.EqualTo(new ControlFlattenedSourceCommand(
				1, NoteDisplacementAction.Cut)));
		Assert.That(events[1].Target, Is.EqualTo(ChannelTarget.Physical(1)));
		Assert.That(events[2].Target, Is.EqualTo(ChannelTarget.Physical(0)));
		Assert.That(context.State.Tempo, Is.EqualTo(250));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
		Assert.That(timeline.IsComplete, Is.True);
	}

	[TestCase(2.0, 60)]
	[TestCase(0.5, 240)]
	public void FlattenedChildRowsRunAtTheirOwnSpeedWithoutRetimingParent(
		double multiplier, int childSecondRowMilliseconds)
	{
		DataPatternDefinition parent = Pattern(1, 3);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U,
				playbackSpeedMultiplier: multiplier);
		// The unrelated parent host is only a timing marker.
		// Cutting the instigating channel would terminate the child.
		parent.Grid.GetOrCreateCell(1, 1).Note = new PatternNoteCut();
		DataPatternDefinition child = Pattern(2, 2);
		child.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteOff();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes, Has.Length.EqualTo(2));
		Assert.That(notes[0].Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(Math.Min(120,
				childSecondRowMilliseconds))));
		Assert.That(notes[1].Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(Math.Max(120,
				childSecondRowMilliseconds))));
		Assert.That(notes.Single(n => n.Commands.Single() is NoteCutCommand)
			.Offset.TimeOffset, Is.EqualTo(TimeSpan.FromMilliseconds(120)),
			"Parent's already captured row remains 120 ms.");
	}

	[Test]
	public void AcceleratedFlattenedChildTempoChangesRetimesAllSharedCursors()
	{
		DataPatternDefinition parent = Pattern(1, 3);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U, playbackSpeedMultiplier: 2.0);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		DataPatternDefinition child = Pattern(2, 2);
		child.Grid.GetOrCreateCell(1, 0).Effects.Add(
			new SetTempoPatternEffect(250));
		child.Grid.GetOrCreateCell(1, 1).Note = new PatternNoteOff();
		SequencingContext state = new();
		using IncrementalRecursiveTimeline timeline = new(
			state, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes.Select(x => x.Offset.TimeOffset),
			Is.EqualTo(new[] { TimeSpan.FromMilliseconds(60),
				TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(90) }));
		Assert.That(state.State.Tempo, Is.EqualTo(250));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(210)));
	}

	[Test]
	public void AcceleratedFlattenedTrackerTempoSlideUsesScaledSharedTickSpan()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U, playbackSpeedMultiplier: 2.0);
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Effects.Add(
			new TrackerTempoPatternEffect(0x11));

		SequencingContext root = new();
		using IncrementalRecursiveTimeline timeline = new(
			root, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		SetTempoRampCommand ramp = notes
			.SelectMany(e => e.Commands)
			.OfType<SetTempoRampCommand>().Single();
		Assert.That(ramp.TrackerTicks, Is.EqualTo(3.0),
			"A six-tick child row at 2x occupies three shared tracker ticks.");
		Assert.That(ramp.EndingTempo, Is.EqualTo(130.0),
			"The slide still applies five local T11 increments.");
		Assert.That(root.State.Tempo, Is.EqualTo(130.0));
	}

	[Test]
	public void AcceleratedPrivateClockCanAlsoContainIndependentlyScaledFlattenedChild()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U, playbackSpeedMultiplier: 1.5);
		DataPatternDefinition child = Pattern(2, 2);
		child.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();

		SequencingContext privateRoot = new(playbackSpeedMultiplier: 2.0);
		using IncrementalRecursiveTimeline timeline = new(
			privateRoot, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes.Single().Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(40)),
			"2x private clock times 1.5x flattened child gives a 3x row rate.");
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
	}

	[Test]
	public void FlattenedNestedSequenceComposesPlaybackSpeedMultipliers()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)10U, playbackSpeedMultiplier: 2.0);
		DataSequenceDefinition sequence = new((ObjectId)10U, "Orders");
		sequence.Entries.Add(new SequenceEntry((ObjectId)2U));
		DataPatternDefinition order = Pattern(2, 2);
		order.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)3U, playbackSpeedMultiplier: 2.0);
		DataPatternDefinition leaf = Pattern(3, 2);
		leaf.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, sequence, order, leaf));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes.Single().Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(30)),
			"2x Sequence times 2x Pattern composes to 4x leaf rows.");
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(240)));
	}

	[Test]
	public void DelayedChildNoteFixedWallOffsetIsNotScaledWithPlaybackSpeed()
	{
		DataPatternDefinition parent = Pattern(1, 1);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U, playbackSpeedMultiplier: 2.0);
		StreamingPattern child = new((ObjectId)2U, 2,
			new NoteEvent(new MusicalTime(TimeSpan.FromMilliseconds(35), 1.0),
				ChannelTarget.Physical(0), [new NoteOffCommand()]));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes.Single().Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(95)));
	}

	[Test]
	public void FlattenedInitialVolumeBecomesPerVoiceGainWithoutRewritingChildVolume()
	{
		DataPatternDefinition parent = Pattern(1, 3);
		PatternCell flattened = parent.Grid.GetOrCreateCell(0, 0);
		flattened.Note = new StartPatternNote((ObjectId)2U);
		flattened.Volume = 0.5;
		flattened.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)90U);
		DataPatternDefinition child = Pattern(2, 2);
		child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)91U);
		PatternCell explicitChild = child.Grid.GetOrCreateCell(1, 0);
		explicitChild.Note = new StartPatternNote((ObjectId)92U);
		explicitChild.Volume = 0.25;

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		StartNoteCommand[] starts = Drain(timeline)
			.SelectMany(n => n.Commands).OfType<StartNoteCommand>().ToArray();
		Assert.That(starts, Has.Length.EqualTo(3));
		StartNoteCommand inherited = starts.Single(n => n.SourceId == (ObjectId)91U);
		Assert.That(inherited.Volume, Is.Null);
		Assert.That(inherited.GainMultiplier, Is.EqualTo(1.0));
		Assert.That(inherited.ParentSourceScopes, Has.Count.EqualTo(1),
			"Child notes retain a live reference to their source-volume scope.");
		StartNoteCommand explicitVolume = starts.Single(n => n.SourceId == (ObjectId)92U);
		Assert.That(explicitVolume.Volume, Is.EqualTo(0.25),
			"Child tracker note volume is distinct from enclosing source gain.");
		Assert.That(explicitVolume.GainMultiplier, Is.EqualTo(1.0));
		Assert.That(explicitVolume.ParentSourceScopes,
			Is.EqualTo(inherited.ParentSourceScopes));
		StartNoteCommand parentNote = starts.Single(n => n.SourceId == (ObjectId)90U);
		Assert.That(parentNote.GainMultiplier, Is.EqualTo(1.0),
			"Flattened gain must never leak to an unrelated parent note.");
	}

	[Test]
	public void NestedFlattenedInitialSourceVolumesMultiplyAcrossInvocations()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		PatternCell parentCall = parent.Grid.GetOrCreateCell(0, 0);
		parentCall.Note = new StartPatternNote((ObjectId)2U);
		parentCall.Volume = 0.5;
		DataPatternDefinition middle = Pattern(2, 1);
		PatternCell middleCall = middle.Grid.GetOrCreateCell(0, 0);
		middleCall.Note = new StartPatternNote((ObjectId)3U);
		middleCall.Volume = 0.4;
		DataPatternDefinition leaf = Pattern(3, 1);
		leaf.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)90U);

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, middle, leaf));
		timeline.AddRoot(parent.Id);
		StartNoteCommand emitted = Drain(timeline)
			.SelectMany(n => n.Commands).OfType<StartNoteCommand>().Single();
		Assert.That(emitted.SourceId, Is.EqualTo((ObjectId)90U));
		Assert.That(emitted.GainMultiplier, Is.EqualTo(1.0));
		Assert.That(emitted.ParentSourceScopes, Has.Count.EqualTo(2));
		Assert.That(emitted.ParentSourceScopes![0],
			Is.LessThan(emitted.ParentSourceScopes[1]),
			"Each nested instigator contributes an independent live note-volume factor.");
	}

	[Test]
	public void FlattenedStartCommandsCarryUniqueControllerAndOriginalNoteVolume()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		PatternCell call = parent.Grid.GetOrCreateCell(0, 0);
		call.Note = new StartPatternNote((ObjectId)2U);
		call.Volume = 0.6;
		call.Effects.Add(new TrackerVolumeSlidePatternEffect(0x01));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote((ObjectId)90U);
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = DrainRaw(timeline);
		BeginFlattenedSourceVolumeCommand begin = events
			.SelectMany(e => e.Commands).OfType<BeginFlattenedSourceVolumeCommand>().Single();
		Assert.That(begin.ChildScopeId, Is.GreaterThan(0));
		Assert.That(begin.InitialVolume, Is.EqualTo(0.6));
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<SetNoteVolumeSlideCommand>(), Is.Not.Empty,
			"Dxx on an instigator must retain the source's volume slide.");
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.Zero);
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<StartNoteCommand>().Single().ParentSourceScopes,
			Is.EqualTo(new[] { begin.ChildScopeId }));
	}

	[Test]
	public void FlattenedChildGetsIndependentSourceAndEffectMemoryAtOverlappingHost()
	{
		DataPatternDefinition parent = Pattern(1, 3);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)92U);
		parent.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote();
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).SourceId = (ObjectId)93U;
		child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote();

		SequencingContext context = new();
		context.GetPhysicalChannelState(0).ResolveEffectParameter(
			EffectMemorySlot.Retrigger, 0x12);
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		StartNoteCommand[] starts = Drain(timeline)
			.SelectMany(e => e.Commands).OfType<StartNoteCommand>().ToArray();
		Assert.That(starts.Select(n => n.SourceId),
			Is.EqualTo(new[] { (ObjectId)93U, (ObjectId)92U, (ObjectId)92U }),
			"Child Source choice must not change the parent's remembered Source.");
		Assert.That(context.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo((ObjectId)92U));
		Assert.That(context.GetPhysicalChannelState(0)
			.ResolveEffectParameter(EffectMemorySlot.Retrigger, 0),
			Is.EqualTo(0x12));
	}

	[Test]
	public void TwoFlatInvocationsHaveDifferentLocalEffectMemoryDespiteSameHost()
	{
		SequencingContext root = new();
		SequencingContext first = root.FlattenedChild(physicalChannelOffset: 2);
		SequencingContext second = root.FlattenedChild(physicalChannelOffset: 2);
		first.GetPhysicalChannelState(0).CurrentSourceId = (ObjectId)80U;
		first.GetPhysicalChannelState(0).ResolveEffectParameter(
			EffectMemorySlot.Retrigger, 0x15);
		Assert.That(second.GetPhysicalChannelState(0).CurrentSourceId,
			Is.EqualTo(ObjectId.None));
		Assert.That(second.GetPhysicalChannelState(0)
			.ResolveEffectParameter(EffectMemorySlot.Retrigger, 0), Is.Zero);
		Assert.That(root.GetPhysicalChannelState(2).CurrentSourceId,
			Is.EqualTo(ObjectId.None));
		Assert.That(ReferenceEquals(first.State, root.State), Is.True,
			"Tempo and Speed still belong to one shared clock.");
	}

	[Test]
	public void ChildSequenceBxxRunsOnSameClockAndRetainsItsChannelMemory()
	{
		DataPatternDefinition parent = Pattern(1, 1);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)10U);
		DataSequenceDefinition childSequence = new((ObjectId)10U, "Child");
		childSequence.Entries.Add(new SequenceEntry((ObjectId)2U));
		childSequence.Entries.Add(new SequenceEntry((ObjectId)3U));
		DataPatternDefinition first = Pattern(2, 1);
		first.Grid.GetOrCreateCell(0, 0).SourceId = (ObjectId)90U;
		first.Grid.GetOrCreateCell(0, 0).Effects.Add(
			new TrackerOrderJumpPatternEffect(1));
		DataPatternDefinition second = Pattern(3, 1);
		second.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(ObjectId.None);

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(),
			new Resolver(parent, childSequence, first, second));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events, Has.Length.EqualTo(1));
		Assert.That(events[0].Commands.OfType<StartNoteCommand>().Single().SourceId,
			Is.EqualTo((ObjectId)90U));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(240)));
	}

	[Test]
	public void ChildCanOutliveParentWithoutBlockingParentCompletion()
	{
		DataPatternDefinition parent = Pattern(1, 1);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		DataPatternDefinition child = Pattern(2, 3);
		child.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		long id = timeline.AddRoot(parent.Id);
		List<NoteEvent> notes = [];
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
			if (step is IncrementalPatternTimelineStep.Emit e)
				notes.Add(e.Note);
		Assert.That(notes.Single(n => n.Commands.Any(c =>
			c is not BeginFlattenedSourceVolumeCommand))
			.Offset.TimeOffset, Is.EqualTo(TimeSpan.FromMilliseconds(240)));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(360)));
		Assert.That(timeline.IsInvocationActive(id), Is.False);
	}

	[Test]
	public void CancelReportsPatternCursorIdsNotRecursiveSequenceFrameIds()
	{
		DataPatternDefinition order = Pattern(1, 4);
		DataPatternDefinition independent = Pattern(2, 3);
		independent.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();
		independent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteOff();
		DataSequenceDefinition sequence = new((ObjectId)3U, "Sequence");
		sequence.Entries.Add(new SequenceEntry(order.Id));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(sequence, order, independent));
		long canceledRoot = timeline.AddRoot(sequence.Id);
		long survivingRoot = timeline.AddRoot(independent.Id);
		Assert.That(timeline.TryStep(out IncrementalPatternTimelineStep? first),
			Is.True);
		Assert.That(first, Is.TypeOf<IncrementalPatternTimelineStep.Emit>());

		List<long> removedFrames = [];
		List<long> removedCursors = [];
		Assert.That(timeline.Cancel(canceledRoot, removedFrames, removedCursors),
			Is.True);
		Assert.That(removedFrames, Is.EquivalentTo(new long[] { 0, 2 }),
			"The Sequence frame and its child order are recursive frame IDs.");
		Assert.That(removedCursors, Is.EqualTo(new long[] { 1 }),
			"The independent Pattern has cursor 0; only the Sequence's "
			+ "order cursor 1 may be marked canceled.");
		Assert.That(timeline.IsInvocationActive(survivingRoot), Is.True);
		Assert.That(Drain(timeline).Single().Commands.Single(),
			Is.TypeOf<NoteOffCommand>());
	}

	[Test]
	public void CancelParentCancelsDescendantsAndPendingWallNotes()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		DataPatternDefinition child = Pattern(2, 4);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();
		child.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteOff();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		long id = timeline.AddRoot(parent.Id);
		Assert.That(timeline.TryStep(out _), Is.True);
		Assert.That(timeline.Cancel(id), Is.True);
		Assert.That(timeline.TryStep(out _), Is.False);
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void ChildFixedWallDeadlineOutlivesFinishedParentAndChildRows()
	{
		DataPatternDefinition parent = Pattern(1, 1);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U);
		StreamingPattern child = new((ObjectId)2U, 1,
			new NoteEvent(
				new MusicalTime(TimeSpan.FromMilliseconds(170), 0),
				ChannelTarget.Physical(0), [new NoteOffCommand()]));

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		long id = timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes, Has.Length.EqualTo(1));
		Assert.That(notes[0].Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(170)));
		Assert.That(timeline.Elapsed,
			Is.EqualTo(TimeSpan.FromMilliseconds(170)));
		Assert.That(timeline.IsInvocationActive(id), Is.False);
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void CancelledSubtreeDiscardsItsDelayedChildWithoutAffectingSibling()
	{
		DataPatternDefinition first = Pattern(1, 1);
		first.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)3U);
		DataPatternDefinition sibling = Pattern(2, 1);
		sibling.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();
		StreamingPattern child = new((ObjectId)3U, 2,
			new NoteEvent(
				new MusicalTime(TimeSpan.FromMilliseconds(170), 0),
				ChannelTarget.Physical(0), [new NoteOffCommand()]));

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(first, sibling, child));
		long cancelled = timeline.AddRoot(first.Id);
		timeline.AddRoot(sibling.Id);
		Assert.That(timeline.Cancel(cancelled), Is.True);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes, Has.Length.EqualTo(1));
		Assert.That(notes[0].Commands.Single(), Is.TypeOf<NoteCutCommand>());
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
	}

	[Test]
	public void CyclicFlattenedSourcesFailBeforeCreatingTheRecursiveChild()
	{
		DataPatternDefinition first = Pattern(1, 1);
		first.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		DataPatternDefinition second = Pattern(2, 1);
		second.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)1U);

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(first, second));
		timeline.AddRoot(first.Id);
		var ex = Assert.Throws<InvalidOperationException>(() => Drain(timeline));
		Assert.That(ex!.Message, Does.Contain("cycle"));
	}

	[Test]
	public void UnknownAndMixdownSourcesPassThroughAsRendererOwnedStarts()
	{
		DataPatternDefinition root = Pattern(1, 1);
		root.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)77U);
		DataPatternDefinition child = Pattern(2, 1);

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(root, child));
		timeline.AddRoot(root.Id);
		NoteEvent[] actual = Drain(timeline);
		Assert.That(actual, Has.Length.EqualTo(1));
		Assert.That(actual[0].Commands.OfType<StartNoteCommand>().Single().SourceId,
			Is.EqualTo((ObjectId)77U));
	}

	[Test]
	public void FlattenedSiblingVirtualNotesRetainDistinctPatternInvocationScopes()
	{
		DataPatternDefinition parent = Pattern(1, 1);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U);
		parent.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote((ObjectId)2U);
		StreamingPattern child = new((ObjectId)2U, 1,
			new NoteEvent(new MusicalTime(TimeSpan.Zero, 0.5),
				ChannelTarget.Virtual(7),
				[new StartNoteCommand((ObjectId)90U)]),
			new NoteEvent(new MusicalTime(TimeSpan.Zero, 0.75),
				ChannelTarget.AllVirtualInScope, [new NoteOffCommand()]));

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		List<IncrementalPatternTimelineStep.Emit> actual = [];
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
			if (step is IncrementalPatternTimelineStep.Emit emit)
				actual.Add(emit);

		actual = actual.Where(x => x.Note.Commands.Any(c =>
			c is not BeginFlattenedSourceVolumeCommand)).ToList();
		Assert.That(actual, Has.Count.EqualTo(4));
		Assert.That(actual.Select(x => x.Note.Target),
			Is.EqualTo(new[] {
				ChannelTarget.Virtual(7), ChannelTarget.Virtual(7),
				ChannelTarget.AllVirtualInScope, ChannelTarget.AllVirtualInScope,
			}));
		Assert.That(actual[0].InvocationId,
			Is.Not.EqualTo(actual[1].InvocationId));
		Assert.That(actual[0].InvocationId,
			Is.EqualTo(actual[2].InvocationId));
		Assert.That(actual[1].InvocationId,
			Is.EqualTo(actual[3].InvocationId));
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void KnownNestedMixdownPatternRemainsOneRendererOwnedStart()
	{
		StreamingPattern parent = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Physical(0),
				[new StartNoteCommand((ObjectId)2U, Mixdown: true)]));
		StreamingPattern child = new((ObjectId)2U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Virtual(3),
				[new StartNoteCommand((ObjectId)90U)]));

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes, Has.Length.EqualTo(1));
		StartNoteCommand start = notes[0].Commands.OfType<StartNoteCommand>()
			.Single();
		Assert.That(start.Mixdown, Is.True);
		Assert.That(start.SourceId, Is.EqualTo(child.Id));
		Assert.That(notes[0].Target, Is.EqualTo(ChannelTarget.Physical(0)));
	}

	[Test]
	public void GeneratedVirtualStartsInferOnlyResolvedRecursiveSources()
	{
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();
		DataSequenceDefinition sequence = new((ObjectId)3U, "Nested order");
		sequence.Entries.Add(new SequenceEntry(child.Id));
		ChannelTarget target = ChannelTarget.Virtual(new VirtualChannelIdentity(7, 1));
		StreamingPattern parent = new((ObjectId)1U, 3,
			new NoteEvent(MusicalTime.Zero, target, [new StartNoteCommand(child.Id)]),
			new NoteEvent(new MusicalTime(TimeSpan.Zero, 1), target,
				[new StartNoteCommand(sequence.Id)]),
			new NoteEvent(new MusicalTime(TimeSpan.Zero, 2), target,
				[new StartNoteCommand((ObjectId)90U)]));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child, sequence));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = DrainRaw(timeline);
		Assert.That(notes, Has.Length.EqualTo(3));
		Assert.That(notes.Select(n => n.Target), Is.All.EqualTo(target));
		var starts = notes.Select(n => (StartNoteCommand)n.Commands.Single()).ToArray();
		Assert.That(starts.Select(s => s.SourceId),
			Is.EqualTo(new[] { child.Id, sequence.Id, (ObjectId)90U }));
		Assert.That(starts.Select(s => s.Mixdown), Is.EqualTo(new[] { true, true, false }));
	}

	[Test]
	public void LegacyNumericVirtualStartStillRequiresExplicitRecursiveMixdown()
	{
		DataPatternDefinition child = Pattern(2, 1);
		StreamingPattern parent = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Virtual(7),
				[new StartNoteCommand(child.Id)]));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		Assert.Throws<NotSupportedException>(() => DrainRaw(timeline));
	}

	[Test]
	public void ADataSequenceRootUsesOneSharedTimelineAndFollowsBxx()
	{
		DataSequenceDefinition root = new((ObjectId)10U, "Root");
		root.Entries.Add(new SequenceEntry((ObjectId)1U));
		root.Entries.Add(new SequenceEntry((ObjectId)2U));
		DataPatternDefinition first = Pattern(1, 1);
		first.Grid.GetOrCreateCell(0, 0).Effects.Add(
			new TrackerOrderJumpPatternEffect(1));
		DataPatternDefinition second = Pattern(2, 1);
		second.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(root, first, second));
		timeline.AddRoot(root.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.Single().Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(120)));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(240)));
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void TwoFlattenedSiblingsKeepDistinctMappedChannelTargets()
	{
		DataPatternDefinition parent = Pattern(1, 1);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		parent.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote((ObjectId)2U);
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] actual = Drain(timeline);
		Assert.That(actual.Select(e => e.Target),
			Is.EqualTo(new[] { ChannelTarget.Physical(0),
				ChannelTarget.Physical(1) }));
		Assert.That(actual.Select(e => e.Offset.TimeOffset),
			Is.All.EqualTo(TimeSpan.Zero));
	}

	[Test]
	public void GrandchildPatternBeginsInsideSequenceWithAdditiveChannelMapping()
	{
		DataPatternDefinition root = Pattern(1, 1);
		root.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote((ObjectId)10U);
		DataSequenceDefinition sequence = new((ObjectId)10U, "Nested");
		sequence.Entries.Add(new SequenceEntry((ObjectId)2U));
		DataPatternDefinition intermediate = Pattern(2, 1);
		intermediate.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote((ObjectId)3U);
		DataPatternDefinition grandchild = Pattern(3, 1);
		grandchild.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(
				root, sequence, intermediate, grandchild));
		timeline.AddRoot(root.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.Single().Target,
			Is.EqualTo(ChannelTarget.Physical(2)));
		Assert.That(events.Single().Offset.TimeOffset, Is.EqualTo(TimeSpan.Zero));
	}

	[Test]
	public void MixedParentCommandPreservesNonFlattenedActions()
	{
		StreamingPattern parent = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Physical(0),
				[new SetNoteVolumeCommand(0.5),
					new StartNoteCommand((ObjectId)2U)]));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events, Has.Length.EqualTo(2));
		Assert.That(events[0].Commands.Single(),
			Is.EqualTo(new SetNoteVolumeCommand(0.5)));
		Assert.That(events[1].Commands.Single(), Is.TypeOf<NoteCutCommand>());
	}

	[Test]
	public void MixdownChildStartPassesThroughWithoutFlattening()
	{
		StreamingPattern parent = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Physical(0),
				[new StartNoteCommand((ObjectId)2U, Mixdown: true)]));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] emitted = Drain(timeline);
		Assert.That(emitted, Has.Length.EqualTo(1));
		Assert.That(emitted[0].Commands.OfType<StartNoteCommand>().Single().Mixdown,
			Is.True);
	}

	[Test]
	public void TransposedFlattenedChildEmitsInheritedPitchAndSharesParentTempo()
	{
		StreamingPattern parent = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Physical(0),
				[new StartNoteCommand((ObjectId)2U,
					PitchMultiplier: 2.0)]));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Effects.Add(
			new SetTempoPatternEffect(250));
		child.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote((ObjectId)3U);
		SequencingContext root = new();
		using IncrementalRecursiveTimeline timeline = new(
			root, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		StartNoteCommand note = events
			.SelectMany(e => e.Commands)
			.OfType<StartNoteCommand>().Single();
		Assert.That(note.SourceId, Is.EqualTo((ObjectId)3U));
		Assert.That(note.PitchMultiplier, Is.EqualTo(2.0),
			"Child sound pitch inherits the recursive invocation transposition.");
		Assert.That(root.State.Tempo, Is.EqualTo(250),
			"Initial pitch must not isolate the flattened shared Tempo clock.");
	}

	[Test]
	public void AdvancingSequenceLoopCanRepeatedlyLaunchFlattenedChildren()
	{
		DataSequenceDefinition sequence = new((ObjectId)10U, "Repeat");
		sequence.Entries.Add(new SequenceEntry((ObjectId)1U));
		DataPatternDefinition parent = Pattern(1, 1);
		PatternCell instigator = parent.Grid.GetOrCreateCell(0, 0);
		instigator.Note = new StartPatternNote((ObjectId)2U);
		instigator.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(0, 1).Effects.Add(
			new TrackerOrderJumpPatternEffect(0));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();
		int encountered = 0;

		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(sequence, parent, child));
		timeline.AddRoot(sequence.Id, shouldFollowOrderJump: _ => ++encountered < 3);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes.Where(e => e.Commands.Any(c => c is NoteCutCommand))
			.Select(e => e.Offset.TimeOffset),
			Is.EqualTo(new[] { TimeSpan.Zero,
				TimeSpan.FromMilliseconds(120),
				TimeSpan.FromMilliseconds(240) }),
			"Scope control and NNA override commands are not musical child notes.");
		Assert.That(encountered, Is.EqualTo(3));
		Assert.That(timeline.Elapsed, Is.EqualTo(TimeSpan.FromMilliseconds(360)));
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void RepeatedNestedSourcesReclaimScopeMemoryWithoutReusingIds()
	{
		DataSequenceDefinition sequence = new((ObjectId)10U, "Loop");
		sequence.Entries.Add(new SequenceEntry((ObjectId)1U));
		DataPatternDefinition outer = Pattern(1, 1);
		outer.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		outer.Grid.GetOrCreateCell(0, 1).Effects.Add(
			new TrackerOrderJumpPatternEffect(0));
		DataPatternDefinition middle = Pattern(2, 1);
		middle.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)3U);
		DataPatternDefinition inner = Pattern(3, 1);
		inner.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteCut();
		SequencingContext root = new();
		int jumps = 0;
		using IncrementalRecursiveTimeline timeline = new(
			root, new Resolver(sequence, outer, middle, inner));
		timeline.AddRoot(sequence.Id,
			shouldFollowOrderJump: _ => ++jumps < 1024);
		HashSet<long> emittedScopes = [];
		int peak = 0;
		int emitted = 0;
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
		{
			peak = Math.Max(peak, root.ScopedMemory.ActiveScopeCount);
			if (step is IncrementalPatternTimelineStep.Emit e
				&& e.Note.Commands.Any(c => c is NoteCutCommand))
			{
				Assert.That(e.Note.PhysicalPlaybackOwner, Is.GreaterThan(0));
				emittedScopes.Add(e.Note.PhysicalPlaybackOwner);
				emitted++;
			}
		}
		Assert.That(jumps, Is.EqualTo(1024));
		Assert.That(emitted, Is.EqualTo(1024));
		Assert.That(emittedScopes.Count, Is.EqualTo(1024),
			"Every invocation must receive a fresh, non-reused scope ID.");
		Assert.That(peak, Is.LessThanOrEqualTo(4),
			"Scope memory growth must track active recursion, not loop iterations.");
		Assert.That(root.ScopedMemory.ActiveScopeCount, Is.Zero);
		Assert.That(root.ScopedMemory.MaterializedScopeCount, Is.Zero);
	}

	[Test]
	public void CancelNestedFlatteningReleasesOnlyThatSubtreeScopes()
	{
		DataPatternDefinition outer = Pattern(1, 3);
		outer.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		DataPatternDefinition middle = Pattern(2, 4);
		middle.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)3U);
		DataPatternDefinition leaf = Pattern(3, 4);
		SequencingContext root = new();
		using IncrementalRecursiveTimeline timeline = new(
			root, new Resolver(outer, middle, leaf));
		timeline.AddRoot(outer.Id);
		Assert.That(timeline.TryStep(out _), Is.True);
		Assert.That(root.ScopedMemory.ActiveScopeCount,
			Is.GreaterThanOrEqualTo(1));
		timeline.Dispose();
		Assert.That(root.ScopedMemory.ActiveScopeCount, Is.Zero);
		Assert.That(root.ScopedMemory.MaterializedScopeCount, Is.Zero);
	}

	[Test]
	public void RawFlatteningStartIgnoresVoiceEffectsWithoutContaminatingCallerMemory()
	{
		StreamingPattern root = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Physical(0),
			[
				new StartNoteCommand((ObjectId)2U, Volume: 0.6),
				new ApplyRetriggerCommand(0xA3),
				new ApplySampleOffsetCommand(0x17),
				new ApplyTrackerGlissandoControlCommand(1),
				new ApplyTrackerTempoCommand(0xC8),
			]));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteOff();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(root, child));
		timeline.AddRoot(root.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<NoteOffCommand>().Count(), Is.EqualTo(1));
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<RetriggerCurrentVoiceCommand>(), Is.Empty);
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<SetSourceFrameOffsetCommand>(), Is.Empty);
		Assert.That(context.State.Tempo, Is.EqualTo(200));
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.Retrigger, out _), Is.False);
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.SampleOffset, out _), Is.False);
		Assert.That(context.GetPhysicalChannelState(0).GlissandoEnabled, Is.False);
		Assert.That(context.GetPhysicalChannelState(0).NoteVolume,
			Is.EqualTo(0.6));
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.EqualTo(3));
		Assert.That(context.Diagnostics.Drain()
			.Count(d => d.Code == "HRSEQ003"), Is.EqualTo(3));
	}

	[Test]
	public void FirstFlattenedGxxStartsSourceAndRemembersItsPitchSpeed()
	{
		DataPatternDefinition root = Pattern(1, 1);
		PatternCell cell = root.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote((ObjectId)2U);
		cell.Effects.Add(new TonePortamentoPatternEffect(0x05));
		cell.Effects.Add(new RetriggerPatternEffect(0xA3));
		cell.Effects.Add(new TrackerTempoPatternEffect(0x80));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteOff();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(root, child));
		timeline.AddRoot(root.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<NoteOffCommand>().Count(), Is.EqualTo(1),
			"The Pattern still starts, even with Gxx in its stored cell.");
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.TonePortamento, out _),
			Is.True, "Gxx now retains meaningful pitch memory for a flattened source.");
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.Retrigger, out _),
			Is.False);
		Assert.That(context.State.Tempo, Is.EqualTo(128));
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.EqualTo(1),
			"Only the genuinely voice-only retrigger remains ignored.");
		Assert.That(cell.Effects, Has.Count.EqualTo(3),
			"Playback filtering must never mutate stored Pattern effects.");
	}

	[Test]
	public void FlattenedStartKeepsKVolumeOnlyAndSupportsFullLPortamentoAndVolume()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		PatternCell call = parent.Grid.GetOrCreateCell(0, 0);
		call.Note = new StartPatternNote((ObjectId)2U);
		call.Volume = 0.6;
		call.Effects.Add(new TrackerVolumeSlidePatternEffect(0x21));
		call.Effects.Add(new VibratoVolumeSlidePatternEffect(0x32));
		call.Effects.Add(new TonePortamentoVolumeSlidePatternEffect(0x43));
		call.Effects.Add(new TrackerVolumeColumnPatternEffect(
			TrackerVolumeColumnEffectKind.VolumeSlideUp, 5));
		call.Effects.Add(new TrackerChannelVolumePatternEffect(32));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteOff();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.SelectMany(e => e.Commands).OfType<NoteOffCommand>()
			.Count(), Is.EqualTo(1),
			"A first G/L target must still start a flattened source when none is active.");
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<SetNoteVolumeSlideCommand>(), Is.Not.Empty,
			"Dxx, Kxx, Lxx and volume-column slides control the instigating source.");
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<AdjustCurrentNoteVolumeCommand>(), Is.Empty);
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<SetOverallChannelVolumeCommand>().Select(v => v.Volume),
			Is.EqualTo(new[] { 0.5 }),
			"Mxx is a true channel-wide control and must survive filtering.");
		foreach (EffectMemorySlot slot in new[] {
			EffectMemorySlot.VolumeSlide, EffectMemorySlot.VolumeColumnSlide })
			Assert.That(context.GetPhysicalChannelState(0)
				.TryGetEffectParameter(slot, out _), Is.True,
				$"Source-volume effect must remember its {slot} parameter.");
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.Vibrato, out _), Is.False,
			"Kxx vibrato is still voice-only on a flattened instigator.");
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.TonePortamento, out _), Is.False,
			"Lxx recalls G speed but does not invent G memory.");
		Assert.That(context.GetPhysicalChannelState(0).NoteVolume,
			Is.EqualTo(0.6), "Caller still remembers the explicit start volume.");
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.EqualTo(1),
			"Only Kxx vibrato is ignored; Lxx portamento is now supported.");
		Assert.That(call.Effects, Has.Count.EqualTo(5));
	}

	[Test]
	public void LaterRowCombinedEffectsKeepKVolumeAndSupportLPortamento()
	{
		DataPatternDefinition parent = Pattern(1, 3);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U);
		parent.Grid.GetOrCreateCell(1, 0).Effects.Add(
			new VibratoVolumeSlidePatternEffect(0x01));
		parent.Grid.GetOrCreateCell(2, 0).Effects.Add(
			new TonePortamentoVolumeSlidePatternEffect(0x01));
		DataPatternDefinition child = Pattern(2, 3);
		child.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)90U);
		SequencingContext root = new();
		using IncrementalRecursiveTimeline timeline = new(
			root, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<SetNoteVolumeSlideCommand>().Count(),
			Is.EqualTo(2), "Both Kxx and Lxx preserve their source-volume slide.");
		Assert.That(root.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.VolumeSlide, out _),
			Is.True);
		Assert.That(root.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.Vibrato, out _),
			Is.False);
		Assert.That(root.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.TonePortamento, out _),
			Is.False);
		Assert.That(root.Diagnostics.IgnoredFlatteningEffects, Is.EqualTo(1));
	}

	[Test]
	public void OmittedSourceStartCanFlattenDespitePortamentoAndVolumeEffects()
	{
		DataPatternDefinition parent = Pattern(1, 2);
		parent.Grid.GetOrCreateCell(0, 0).SourceId = (ObjectId)2U;
		PatternCell call = parent.Grid.GetOrCreateCell(1, 0);
		call.Note = new StartPatternNote();
		call.Effects.Add(new TonePortamentoPatternEffect(0x05));
		call.Effects.Add(new TonePortamentoVolumeSlidePatternEffect(0x35));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteOff();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.SelectMany(e => e.Commands).OfType<NoteOffCommand>()
			.Count(), Is.EqualTo(1));
		Assert.That(events.Any(e => e.PhysicalPlaybackOwner > 0), Is.True);
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.Zero,
			"Gxx and Lxx are no longer forbidden on flattened source starts.");
	}

	[Test]
	public void RawScriptedFlatteningKeepsLPortamentoAndVolumeSlide()
	{
		StreamingPattern parent = new((ObjectId)1U, 1,
			new NoteEvent(MusicalTime.Zero, ChannelTarget.Physical(0),
			[
				new StartNoteCommand((ObjectId)2U),
				new ApplyVibratoVolumeSlideCommand(0x32),
				new ApplyTonePortamentoVolumeSlideCommand(0x43),
				new ApplyTrackerChannelVolumeCommand(32),
			]));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note = new PatternNoteOff();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] events = Drain(timeline);
		Assert.That(events.SelectMany(e => e.Commands).OfType<NoteOffCommand>()
			.Count(), Is.EqualTo(1));
		Assert.That(events.SelectMany(e => e.Commands)
			.OfType<SetOverallChannelVolumeCommand>().Select(v => v.Volume),
			Is.EqualTo(new[] { 0.5 }));
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.VolumeSlide, out _), Is.True);
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.ChannelVolumeSlide, out _), Is.False);
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.EqualTo(1),
			"Kxx still drops vibrato; Lxx is not an ignored operation.");
	}

	[Test]
	public void RawFilteringKeepsCommandOrderingAfterConsecutiveUnsupportedEffects()
	{
		SequencingContext context = new()
		{
			IsFlattenedSource = source => source == (ObjectId)2U,
		};
		NoteEvent raw = new(MusicalTime.Zero, ChannelTarget.Physical(0),
			[
				new SetNoteVolumeCommand(0.8),
				new ApplyVolumeSlideCommand(0x34),
				new ApplyVibratoVolumeSlideCommand(0x12),
				new SetOverallChannelVolumeCommand(0.5),
				new StartNoteCommand((ObjectId)2U),
				new ApplyTrackerChannelVolumeCommand(32),
			]);
		NoteEvent filtered = FlattenedSourceEffectPolicy.Filter(raw, context);
		Assert.That(filtered.Commands, Is.EqualTo(new NoteCommand[]
		{
			new SetNoteVolumeCommand(0.8),
			new ApplyVolumeSlideCommand(0x34),
			new ApplyVolumeSlideCommand(0x12),
			new SetOverallChannelVolumeCommand(0.5),
			new StartNoteCommand((ObjectId)2U),
			new ApplyTrackerChannelVolumeCommand(32),
		}));
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.EqualTo(1));
	}

	[Test]
	public void MixdownAndOrdinaryStartsDoNotTriggerFlattenedWarnings()
	{
		SequencingContext context = new();
		context.IsFlattenedSource = id => id == (ObjectId)2U;
		NoteEvent mixdown = new(MusicalTime.Zero, ChannelTarget.Physical(0),
			[new StartNoteCommand((ObjectId)2U, Mixdown: true),
				new ApplyRetriggerCommand(0xA3)]);
		NoteEvent ordinary = new(MusicalTime.Zero, ChannelTarget.Physical(0),
			[new StartNoteCommand((ObjectId)99U),
				new ApplySampleOffsetCommand(0x17)]);
		Assert.That(FlattenedSourceEffectPolicy.Filter(mixdown, context),
			Is.SameAs(mixdown));
		Assert.That(FlattenedSourceEffectPolicy.Filter(ordinary, context),
			Is.SameAs(ordinary));
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.Zero);
	}

	[Test]
	public void IgnoredFlattenedEffectsUseIndependentBoundedDiagnosticQueue()
	{
		SequencingContext context = new();
		const int excess = 1000;
		for (int i = 0;
			i < Heresy.Core.Diagnostics.SequencingDiagnosticLog.MaximumIndividualMessages
				+ excess; i++)
			context.Diagnostics.ReportIgnoredFlatteningEffect("Retrigger", 2);
		var messages = context.Diagnostics.Drain();
		Assert.That(messages.Count(x => x.Code == "HRSEQ003"),
			Is.EqualTo(Heresy.Core.Diagnostics.SequencingDiagnosticLog.MaximumIndividualMessages));
		Assert.That(messages.Count(x => x.Code == "HRSEQ004"), Is.EqualTo(1));
		Assert.That(context.Diagnostics.Drain(), Is.Empty);
	}

	[Test]
	public void DeferredSourcePortamentoReinterpretsPatternStartAtResolutionTime()
	{
		SequencingContext context = new()
		{
			ResolvePatternSourcesAtRowTime = true,
			IsFlattenedSource = source => source == (ObjectId)2U,
		};
		NoteEvent unresolved = new(
			MusicalTime.Zero, ChannelTarget.Physical(0),
			[new ApplyTonePortamentoCommand(5,
				new StartNoteCommand(ObjectId.None))]);
		NoteScheduleBuilder output = new();
		PatternNoteProcessor.GenerateNotes(
			new SourceChangingDeferredGenerator(unresolved, (ObjectId)2U),
			context, output, out _);
		NoteEvent[] resolved = output.Freeze().ToArray();
		Assert.That(resolved.SelectMany(e => e.Commands)
			.OfType<StartNoteCommand>().Select(e => e.SourceId),
			Is.EqualTo(new[] { (ObjectId)2U }),
			"An omitted Source is judged when it actually resolves, not at generator lookahead.");
		Assert.That(resolved.SelectMany(e => e.Commands)
			.OfType<SetTonePortamentoCommand>().Select(x => x.TargetNote),
			Is.EqualTo(new StartNoteCommand?[] { null }),
			"First Gxx starts the source and leaves no second note target.");
		Assert.That(context.GetPhysicalChannelState(0)
			.TryGetEffectParameter(EffectMemorySlot.TonePortamento, out _),
			Is.True);
		Assert.That(context.Diagnostics.IgnoredFlatteningEffects, Is.Zero);
	}

	private sealed class SourceChangingDeferredGenerator(
		NoteEvent eventBeforeSourceResolution, ObjectId resolvedSource)
		: IDeferredSourcePatternGenerator
	{
		public void GenerateRawNotes(SequencingContext context,
			INoteReceiver output, out double rowCount)
		{
			output.Append(eventBeforeSourceResolution);
			// Mimics source selection becoming authoritative only after
			// a different coroutine updates the shared logical context.
			context.GetPhysicalChannelState(0).CurrentSourceId = resolvedSource;
			rowCount = 1;
		}
	}

	[Test]
	public void InstigatorCutCancelsOnlyItsFlattenedSubtreeNotSiblingOrHost()
	{
		DataPatternDefinition parent = Pattern(1, 4);
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U);
		parent.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote((ObjectId)3U);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		DataPatternDefinition first = Pattern(2, 3);
		first.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteOff();
		DataPatternDefinition sibling = Pattern(3, 3);
		sibling.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteOff();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, first, sibling));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		ControlFlattenedSourceCommand[] controls = notes
			.SelectMany(n => n.Commands)
			.OfType<ControlFlattenedSourceCommand>().ToArray();
		Assert.That(controls, Has.Length.EqualTo(1));
		Assert.That(controls[0].Action, Is.EqualTo(NoteDisplacementAction.Cut));
		Assert.That(notes.SelectMany(n => n.Commands).OfType<NoteOffCommand>()
			.Count(), Is.EqualTo(1),
			"The terminated child cannot emit its later note-off, but the sibling still does.");
		Assert.That(notes.Single(n => n.Commands.Any(c =>
			c is NoteOffCommand)).Offset.TimeOffset,
			Is.EqualTo(TimeSpan.FromMilliseconds(240)));
		Assert.That(context.ScopedMemory.ActiveScopeCount, Is.Zero);
	}

	[TestCase(NoteDisplacementAction.Cut, false)]
	[TestCase(NoteDisplacementAction.Continue, true)]
	[TestCase(NoteDisplacementAction.Off, false)]
	[TestCase(NoteDisplacementAction.Fade, false)]
	public void NewNoteActionControlsOldFlattenedProducer(
		NoteDisplacementAction action, bool childContinues)
	{
		DataPatternDefinition parent = Pattern(1, 4);
		PatternCell initial = parent.Grid.GetOrCreateCell(0, 0);
		initial.Note = new StartPatternNote((ObjectId)2U);
		initial.Effects.Add(new TrackerNewNoteActionPatternEffect(action));
		parent.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote((ObjectId)90U);
		DataPatternDefinition child = Pattern(2, 3);
		child.Grid.GetOrCreateCell(2, 1).Note = new PatternNoteCut();
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(
			context, new Resolver(parent, child));
		timeline.AddRoot(parent.Id);
		NoteEvent[] notes = Drain(timeline);
		Assert.That(notes.SelectMany(n => n.Commands)
			.OfType<ControlFlattenedSourceCommand>().Single().Action,
			Is.EqualTo(action));
		Assert.That(notes.SelectMany(n => n.Commands)
			.OfType<NoteCutCommand>().Any(), Is.EqualTo(childContinues));
		Assert.That(context.ScopedMemory.ActiveScopeCount, Is.Zero);
	}

	[TestCase(TrackerPastNoteAction.Cut)]
	[TestCase(TrackerPastNoteAction.Off)]
	[TestCase(TrackerPastNoteAction.Fade)]
	public void PastStopsFormerFlattenedProducersOnlyInMatchingLogicalOwner(
		TrackerPastNoteAction action)
	{
		DataPatternDefinition root = Pattern(1, 6);
		root.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)2U);
		root.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote((ObjectId)3U);
		DataPatternDefinition first = Pattern(2, 6);
		DataPatternDefinition sibling = Pattern(3, 6);
		// Both instigating channels map to host 1, but have different
		// logical playback owners and independent current/past notes.
		PatternCell a = first.Grid.GetOrCreateCell(0, 1);
		a.Note = new StartPatternNote((ObjectId)4U);
		a.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		PatternCell b = sibling.Grid.GetOrCreateCell(0, 0);
		b.Note = new StartPatternNote((ObjectId)5U);
		b.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		first.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote((ObjectId)6U);
		sibling.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)91U);
		first.Grid.GetOrCreateCell(2, 1).Effects.Add(new TrackerPastNoteActionPatternEffect(action));
		DataPatternDefinition oldFirst = Pattern(4, 5);
		oldFirst.Grid.GetOrCreateCell(3, 0).Note = new StartPatternNote((ObjectId)92U);
		DataPatternDefinition oldSibling = Pattern(5, 5);
		oldSibling.Grid.GetOrCreateCell(3, 0).Note = new StartPatternNote((ObjectId)93U);
		DataPatternDefinition currentFirst = Pattern(6, 4);
		currentFirst.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote((ObjectId)94U);
		SequencingContext context = new();
		using IncrementalRecursiveTimeline timeline = new(context,
			new Resolver(root, first, sibling, oldFirst, oldSibling, currentFirst));
		timeline.AddRoot(root.Id);
		var starts = Drain(timeline).SelectMany(e => e.Commands)
			.OfType<StartNoteCommand>().Select(c => c.SourceId).ToArray();
		Assert.Multiple(() =>
		{
			Assert.That(starts, Does.Not.Contain((ObjectId)92U));
			Assert.That(starts, Does.Contain((ObjectId)93U));
			Assert.That(starts, Does.Contain((ObjectId)94U));
			Assert.That(timeline.RetainedDisplacedSourceProducerCount, Is.Zero);
			Assert.That(context.ScopedMemory.ActiveScopeCount, Is.Zero);
		});
	}

	[TestCase(0.5, 2.0, 1.0)]
	[TestCase(2.0, 2.0, 4.0)]
	[TestCase(0.5, 0.5, 0.25)]
	public void NestedFrequencyKeepsItsOwnFlattenedPitchContext(
		double outerPitch, double innerPitch, double composedPitch)
	{
		DataPatternDefinition root = Pattern(1, 1);
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U, pitchMultiplier: outerPitch);
		DataPatternDefinition middle = Pattern(2, 1);
		middle.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)3U, pitchMultiplier: innerPitch);
		DataPatternDefinition leaf = Pattern(3, 1);
		PatternCell cell = leaf.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote((ObjectId)99U, pitchMultiplier: 3.0);
		cell.Effects.Add(new SetPlaybackFrequencyPatternEffect(880.0));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(root, middle, leaf));
		timeline.AddRoot(root.Id);
		NoteEvent[] notes = Drain(timeline);
		StartNoteCommand start = notes.SelectMany(n => n.Commands)
			.OfType<StartNoteCommand>().Single();
		SetPlaybackFrequencyCommand frequency = notes.SelectMany(n => n.Commands)
			.OfType<SetPlaybackFrequencyCommand>().Single();
		Assert.Multiple(() =>
		{
			Assert.That(start.PitchMultiplier,
				Is.EqualTo(3.0 * composedPitch).Within(1e-12));
			Assert.That(frequency.Frequency, Is.EqualTo(880.0));
			Assert.That(frequency.LocalPitchContextMultiplier,
				Is.EqualTo(composedPitch).Within(1e-12));
		});
	}

	[Test]
	public void FlattenedSourceInstigatorIgnoresItsFrequencyEffect()
	{
		DataPatternDefinition root = Pattern(1, 1);
		PatternCell cell = root.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote((ObjectId)2U);
		cell.Effects.Add(new SetPlaybackFrequencyPatternEffect(880));
		DataPatternDefinition child = Pattern(2, 1);
		child.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)99U);
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(), new Resolver(root, child));
		timeline.AddRoot(root.Id);
		Assert.That(Drain(timeline).SelectMany(n => n.Commands)
			.OfType<SetPlaybackFrequencyCommand>(), Is.Empty);
	}


	[Test]
	public void ThreeLevelFlattenedFrequencyAndSiblingUseIndependentPitchScopes()
	{
		DataPatternDefinition root = Pattern(1, 1);
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)2U, pitchMultiplier: 2.0);
		root.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote((ObjectId)5U, pitchMultiplier: 0.25);
		DataPatternDefinition middle = Pattern(2, 1);
		middle.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)3U, pitchMultiplier: 0.5);
		DataPatternDefinition inner = Pattern(3, 1);
		inner.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote((ObjectId)4U, pitchMultiplier: 2.0);
		DataPatternDefinition leaf = Pattern(4, 1);
		PatternCell deepCell = leaf.Grid.GetOrCreateCell(0, 0);
		deepCell.Note = new StartPatternNote((ObjectId)99U, pitchMultiplier: 3.0);
		deepCell.Effects.Add(new SetPlaybackFrequencyPatternEffect(880));
		DataPatternDefinition sibling = Pattern(5, 1);
		PatternCell siblingCell = sibling.Grid.GetOrCreateCell(0, 0);
		siblingCell.Note = new StartPatternNote((ObjectId)98U);
		siblingCell.Effects.Add(new SetPlaybackFrequencyPatternEffect(440));
		using IncrementalRecursiveTimeline timeline = new(
			new SequencingContext(),
			new Resolver(root, middle, inner, leaf, sibling));
		timeline.AddRoot(root.Id);
		NoteEvent[] notes = Drain(timeline);
		NoteEvent[] frequencies = notes.Where(n => n.Commands.Any(c =>
			c is SetPlaybackFrequencyCommand)).ToArray();
		Assert.That(frequencies, Has.Length.EqualTo(2));
		NoteEvent deep = frequencies.Single(n => n.Target ==
			ChannelTarget.Physical(0));
		NoteEvent adjacent = frequencies.Single(n => n.Target ==
			ChannelTarget.Physical(1));
		Assert.Multiple(() =>
		{
			Assert.That(deep.Commands.OfType<StartNoteCommand>()
				.Single().PitchMultiplier, Is.EqualTo(6.0));
			Assert.That(deep.Commands.OfType<SetPlaybackFrequencyCommand>()
				.Single().LocalPitchContextMultiplier, Is.EqualTo(2.0));
			Assert.That(adjacent.Commands.OfType<StartNoteCommand>()
				.Single().PitchMultiplier, Is.EqualTo(0.25));
			Assert.That(adjacent.Commands.OfType<SetPlaybackFrequencyCommand>()
				.Single().LocalPitchContextMultiplier, Is.EqualTo(0.25));
		});
	}


	[Test]
	public void OverlappingRevisionRootsPinFutureFlattenedDescendants()
	{
		SongDocument song = new();
		DataPatternDefinition parentA = Pattern(1, 8);
		DataPatternDefinition parentB = Pattern(2, 8);
		DataPatternDefinition child = Pattern(3, 5);
		DataPatternDefinition leaf = Pattern(4, 2);
		foreach (DataPatternDefinition pattern in new[] { parentA, parentB, child, leaf })
			song.Add(pattern);
		parentA.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id);
		parentB.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(child.Id);
		child.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(leaf.Id);
		leaf.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)99U);
		leaf.Grid[1, 0]!.Volume = .5;

		var first = song.CaptureManualSongRevision();
		var resolver = new Resolver(first.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects.Values.ToArray());
		using IncrementalRecursiveTimeline timeline = new(new SequencingContext(), resolver);
		timeline.AddRoot(parentA.Id, revision: first);
		var events = new List<IncrementalPatternTimelineStep.Emit>();
		while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(60), out var step))
			if (step is IncrementalPatternTimelineStep.Emit emit)
				events.Add(emit);
		Assert.That(events.SelectMany(e => e.Note.Commands)
			.OfType<BeginFlattenedSourceVolumeCommand>().Count(), Is.EqualTo(1));
		Assert.That(events.SelectMany(e => e.Note.Commands)
			.OfType<StartNoteCommand>(), Is.Empty);

		// The old Child is running, but has not yet invoked its leaf.
		leaf.Grid[1, 0]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(leaf, 1, 0);
		var second = song.CaptureManualSongRevision();
		timeline.AddRoot(parentB.Id, revision: second);

		while (timeline.TryStep(out var step))
			if (step is IncrementalPatternTimelineStep.Emit emit)
				events.Add(emit);
		var starts = events.Where(e => e.Note.Commands.OfType<StartNoteCommand>().Any()).ToArray();
		Assert.That(starts.Length, Is.EqualTo(2));
		Assert.That(starts[0].Revision, Is.SameAs(first));
		Assert.That(starts[0].Note.Target, Is.EqualTo(ChannelTarget.Physical(0)));
		Assert.That(starts[0].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.5));
		Assert.That(starts[1].Revision, Is.SameAs(second));
		Assert.That(starts[1].Note.Target, Is.EqualTo(ChannelTarget.Physical(1)));
		Assert.That(starts[1].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.25));
		Assert.That(timeline.IsComplete, Is.True);
	}

	[Test]
	public void PinnedSequenceUsesOriginalDefinitionsForFutureOrders()
	{
		SongDocument song = new();
		DataPatternDefinition lead = Pattern(1, 2);
		DataPatternDefinition tail = Pattern(2, 2);
		DataSequenceDefinition sequence = new((ObjectId)3U, "Sequence");
		sequence.Entries.Add(new SequenceEntry(lead.Id));
		sequence.Entries.Add(new SequenceEntry(tail.Id));
		tail.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)99U);
		tail.Grid[0, 0]!.Volume = .5;
		song.Add(lead);
		song.Add(tail);
		song.Add(sequence);
		var first = song.CaptureManualSongRevision();
		var resolver = new Resolver(first.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects.Values.ToArray());
		using IncrementalRecursiveTimeline timeline = new(new SequencingContext(), resolver);
		timeline.AddRoot(sequence.Id, revision: first);
		while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(60), out _)) { }

		// Future orders have not been acquired yet. Both dimensions and
		// note content must come from the pinned revision, not the base.
		tail.RowCount = 4;
		tail.Grid[0, 0]!.Volume = .25;
		tail.Grid.GetOrCreateCell(3, 1).Note = new StartPatternNote((ObjectId)98U);
		song.MarkDataPatternChanged(tail);
		var second = song.CaptureManualSongRevision();
		timeline.AddRoot(sequence.Id, revision: second);
		List<IncrementalPatternTimelineStep.Emit> starts = [];
		while (timeline.TryStep(out var step))
			if (step is IncrementalPatternTimelineStep.Emit emit
				&& emit.Note.Commands.OfType<StartNoteCommand>().Any())
				starts.Add(emit);
		Assert.That(starts.Count, Is.EqualTo(3));
		Assert.That(starts[0].Revision, Is.SameAs(first));
		Assert.That(starts[0].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.5));
		Assert.That(starts[1].Revision, Is.SameAs(second));
		Assert.That(starts[1].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.25));
		Assert.That(starts[2].Revision, Is.SameAs(second));
		Assert.That(starts[2].Note.Commands.OfType<StartNoteCommand>().Single().SourceId, Is.EqualTo((ObjectId)98U));

		song.MarkChanged(true);
		var incompatible = song.CaptureManualSongRevision();
		Assert.Throws<ArgumentException>(() => timeline.AddRoot(sequence.Id, revision: incompatible));
	}

	[Test]
	public void CancelledRevisionSubtreeCannotEmitLaterNotes()
	{
		SongDocument song = new();
		DataPatternDefinition parentA = Pattern(1, 8);
		DataPatternDefinition parentB = Pattern(2, 8);
		DataPatternDefinition child = Pattern(3, 5);
		foreach (DataPatternDefinition pattern in new[] { parentA, parentB, child })
			song.Add(pattern);
		parentA.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id);
		parentB.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(child.Id);
		child.Grid.GetOrCreateCell(3, 0).Note = new StartPatternNote((ObjectId)99U);
		var first = song.CaptureManualSongRevision();
		var resolver = new Resolver(first.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects.Values.ToArray());
		using IncrementalRecursiveTimeline timeline = new(new SequencingContext(), resolver);
		long oldRoot = timeline.AddRoot(parentA.Id, revision: first);
		while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(60), out _)) { }
		child.Grid[3, 0]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(child, 3, 0);
		var second = song.CaptureManualSongRevision();
		timeline.AddRoot(parentB.Id, revision: second);
		Assert.That(timeline.Cancel(oldRoot), Is.True);
		var starts = new List<IncrementalPatternTimelineStep.Emit>();
		while (timeline.TryStep(out var step))
			if (step is IncrementalPatternTimelineStep.Emit emit
				&& emit.Note.Commands.OfType<StartNoteCommand>().Any())
				starts.Add(emit);
		Assert.That(starts.Count, Is.EqualTo(1));
		Assert.That(starts[0].Revision, Is.SameAs(second));
		Assert.That(starts[0].Note.Target, Is.EqualTo(ChannelTarget.Physical(1)));
		Assert.That(starts[0].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.25));
	}


	[TestCase(false)]
	[TestCase(true)]
	public void ManualRootPublishesIncomingRevisionWithoutChangingRunningChild(bool naturalBoundary)
	{
		SongDocument song = new();
		DataPatternDefinition parent = Pattern(1, 4);
		DataPatternDefinition child = Pattern(2, 5);
		song.Add(parent);
		song.Add(child);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id);
		parent.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(child.Id);
		child.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)99U);
		child.Grid[1, 0]!.Volume = .5;
		var first = song.CaptureManualPatternRow(parent.Id, 0);
		var resolver = new Resolver(first.Revision.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects.Values.ToArray());
		using IncrementalRecursiveTimeline timeline = new(new SequencingContext(), resolver);
		long root = timeline.AddManualRoot(parent.Id, first.Revision);
		timeline.DeliverManualRow(root, 0, capture: first.Row, revision: first.Revision);
		List<IncrementalPatternTimelineStep.Emit> events = [];
		void Through(int ms)
		{
			while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(ms), out var step))
				if (step is IncrementalPatternTimelineStep.Emit emit)
					events.Add(emit);
		}

		Through(60);
		child.Grid[1, 0]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(child, 1, 0);
		var second = song.CaptureManualPatternRow(parent.Id, 1);
		if (naturalBoundary)
		{
			Assert.That(timeline.OfferManualRowAtBoundary(root, 1, TimeSpan.FromMilliseconds(119),
				TimeSpan.FromMilliseconds(120), capture: second.Row, revision: second.Revision), Is.True);
			Through(120);
			Assert.That(timeline.WithdrawManualRowOffer(root), Is.False);
		}
		else
			timeline.DeliverManualRow(root, 1, capture: second.Row, revision: second.Revision);
		Through(600);
		var starts = events.Where(e => e.Note.Commands.OfType<StartNoteCommand>().Any()).ToArray();
		Assert.That(starts.Length, Is.EqualTo(2));
		Assert.That(starts[0].Revision, Is.SameAs(first.Revision));
		Assert.That(starts[0].Note.Target, Is.EqualTo(ChannelTarget.Physical(0)));
		Assert.That(starts[0].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.5));
		Assert.That(starts[1].Revision, Is.SameAs(second.Revision));
		Assert.That(starts[1].Note.Target, Is.EqualTo(ChannelTarget.Physical(1)));
		Assert.That(starts[1].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.25));
		Assert.That(timeline.Cancel(root), Is.True);
	}

	[Test]
	public void WithdrawnManualOfferDoesNotPublishItsRevision()
	{
		SongDocument song = new();
		DataPatternDefinition parent = Pattern(1, 4);
		song.Add(parent);
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)99U);
		parent.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote((ObjectId)98U);
		var first = song.CaptureManualPatternRow(parent.Id, 0);
		var resolver = new Resolver(first.Revision.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects.Values.ToArray());
		using IncrementalRecursiveTimeline timeline = new(new SequencingContext(), resolver);
		long root = timeline.AddManualRoot(parent.Id, first.Revision);
		timeline.DeliverManualRow(root, 0, capture: first.Row, revision: first.Revision);
		List<IncrementalPatternTimelineStep.Emit> events = [];
		void Through(int ms)
		{
			while (timeline.TryStepThrough(TimeSpan.FromMilliseconds(ms), out var step))
				if (step is IncrementalPatternTimelineStep.Emit emit)
					events.Add(emit);
		}
		Through(60);
		parent.Grid[1, 1]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(parent, 1, 1);
		var abandoned = song.CaptureManualPatternRow(parent.Id, 1);
		Assert.That(timeline.OfferManualRowAtBoundary(root, 1, TimeSpan.FromMilliseconds(119),
			TimeSpan.FromMilliseconds(120), capture: abandoned.Row, revision: abandoned.Revision), Is.True);
		Assert.That(timeline.WithdrawManualRowOffer(root), Is.True);
		Through(120);
		parent.Grid[1, 1]!.Volume = .75;
		song.MarkPatternNoteFieldsChanged(parent, 1, 1);
		var latest = song.CaptureManualPatternRow(parent.Id, 1);
		Assert.Throws<InvalidOperationException>(() =>
			timeline.DeliverManualRow(root, 1, capture: abandoned.Row, revision: latest.Revision));
		timeline.DeliverManualRow(root, 1, capture: latest.Row, revision: latest.Revision);
		Through(360);
		var starts = events.Where(e => e.Note.Commands.OfType<StartNoteCommand>().Any()).ToArray();
		Assert.That(starts.Length, Is.EqualTo(2));
		Assert.That(starts[0].Revision, Is.SameAs(first.Revision));
		Assert.That(starts[1].Revision, Is.SameAs(latest.Revision));
		Assert.That(starts[1].Note.Commands.OfType<StartNoteCommand>().Single().Volume, Is.EqualTo(.75));
		Assert.That(events.Any(e => ReferenceEquals(e.Revision, abandoned.Revision)), Is.False);
	}

	private static DataPatternDefinition Pattern(uint id, int rows)
		=> new((ObjectId)id, "Pattern")
		{
			RowCount = rows, ChannelCount = 2,
		};

	// Musical-output assertions deliberately exclude the private control
	// command which initializes a flattened source's live volume controller.
	private static NoteEvent[] Drain(IncrementalRecursiveTimeline timeline)
		=> DrainRaw(timeline)
			.Select(e => e with {
				Commands = e.Commands.Where(c =>
					c is not BeginFlattenedSourceVolumeCommand).ToArray(),
			})
			.Where(e => e.Commands.Count != 0).ToArray();

	private static NoteEvent[] DrainRaw(IncrementalRecursiveTimeline timeline)
	{
		List<NoteEvent> events = [];
		while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
			if (step is IncrementalPatternTimelineStep.Emit emit)
				events.Add(emit.Note);
		return events.ToArray();
	}

	private sealed class StreamingPattern : PatternDefinition,
		IIncrementalRawPatternNoteGenerator
	{
		private readonly NoteEvent[] _events;

		public StreamingPattern(ObjectId id, int rowCount,
			params NoteEvent[] events) : base(id, "Streaming")
		{
			RowCount = rowCount;
			_events = events;
		}

		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		{
			foreach (NoteEvent entry in _events)
				yield return new RawPatternStep.Emit(entry);
		}
	}

	private sealed class Resolver(params SongObject[] objects)
		: IIncrementalInvocationResolver
	{
		private readonly Dictionary<ObjectId, SongObject> _objects =
			objects.ToDictionary(o => o.Id);

		public bool TryResolve(ObjectId id, out SongObject? result)
			=> _objects.TryGetValue(id, out result);
	}
}
