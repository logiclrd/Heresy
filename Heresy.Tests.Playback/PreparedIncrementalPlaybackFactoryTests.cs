using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;

using Heresy.Core.Sequencing;
using Heresy.Render.Playback;
using System.Text;

using Heresy.Core.Objects;
using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Envelopes;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class PreparedIncrementalPlaybackFactoryTests
{


    [Test]
    public void PrivateSourceFrameSeekAndRewindReconstructTextFilterEnvelopeClock()
    {
        SongDocument document = new();
        ObjectId envelopeId = document.AllocateObjectId();
        NodeEnvelopeDefinition sweep = new(envelopeId, "Sweep");
        sweep.ReplaceCurve([
            new EnvelopeNode(TimeSpan.Zero, 0.2),
            new EnvelopeNode(TimeSpan.FromMilliseconds(60), 0.8),
        ], 0, 0, EnvelopeSustainLoopMode.Forward);
        document.Add(sweep);
        ObjectId filterId = document.AllocateObjectId();
        document.Add(new FilterDefinition(filterId, "Echo", [
            new FilterStageDefinition(1, "echo", FilterKind.CombFeedforward),
        ]));
        ObjectId sampleId = document.AllocateObjectId();
        document.Add(SampleDefinition.CreateImported(sampleId,
            "Sustain", "sample.wav", LongWave(16384)));

        ObjectId childId = document.AllocateObjectId();
        DataPatternDefinition child = new(childId, "Child") {
            RowCount = 4, ChannelCount = 1,
        };
        PatternCell note = child.Grid.GetOrCreateCell(0, 0);
        note.Note = new StartPatternNote(sampleId);
        note.Effects.Add(new SetNoteFilterPatternEffect(filterId));
        note.Effects.Add(new SetNoteFilterAssignmentsPatternEffect(
            "echo.DelaySeconds = 0.002\necho.Mix = 1\necho.Feedforward = @\"Sweep\""));
        document.Add(child);
        ObjectId parentId = document.AllocateObjectId();
        DataPatternDefinition parent = new(parentId, "Parent") {
            RowCount = 4, ChannelCount = 1,
        };
        parent.Grid.GetOrCreateCell(0, 0).Note =
            new StartPatternNote(childId, mixdown: true);
        document.Add(parent);

        // A separate unautomated reference with otherwise identical DSP
        // proves that the text-bound Envelope actually reaches audible PCM.
        ObjectId constantId = document.AllocateObjectId();
        DataPatternDefinition constant = new(constantId, "Constant") {
            RowCount = 4, ChannelCount = 1,
        };
        PatternCell constantNote = constant.Grid.GetOrCreateCell(0, 0);
        constantNote.Note = new StartPatternNote(sampleId);
        constantNote.Effects.Add(new SetNoteFilterPatternEffect(filterId));
        constantNote.Effects.Add(new SetNoteFilterAssignmentsPatternEffect(
            "echo.DelaySeconds = 0.002\\necho.Mix = 1\\necho.Feedforward = 0.2"));
        document.Add(constant);

        PreparedIncrementalPlaybackFactory factory = new(Mono(1000));
        using PreparedIncrementalPlaybackPlan direct =
            factory.Create(document, childId);
        using PreparedIncrementalPlaybackPlan nested =
            factory.Create(document, parentId);
        float[] reference = new float[45];
        direct.Source.Render(reference.Length, reference);
        using PreparedIncrementalPlaybackPlan baseline =
            factory.Create(document, constantId);
        float[] basePcm = new float[45];
        baseline.Source.Render(basePcm.Length, basePcm);
        Assert.That(Enumerable.Range(4, 25).Any(frame =>
                MathF.Abs(reference[frame] - basePcm[frame]) > 0.001f),
            Is.True, "the authored Envelope must audibly differ from constant-parameter PCM");

        float[] first = new float[1];
        nested.Source.Render(1, first);
        Assert.That(first[0], Is.EqualTo(reference[0]).Within(1e-6f));
        PlaybackVoice voice = nested.Session.GetChannelState(0).CurrentVoice!;
        ISourceFrameSeekableSound seekable = (ISourceFrameSeekableSound)voice.Sound;
        seekable.SetSourceFrameOffset(voice.SoundState, 10);
        float[] sought = new float[1];
        nested.Source.Render(1, sought);
        Assert.That(sought[0], Is.EqualTo(reference[11]).Within(1e-6f),
            "forward seek must replay the curve at the correct child-local origin");

        seekable.SetSourceFrameOffset(voice.SoundState, 0);
        float[] rewound = new float[1];
        nested.Source.Render(1, rewound);
        Assert.That(rewound[0], Is.EqualTo(reference[2]).Within(1e-6f),
            "backward reconstruction must restore the same text-selected Envelope");
    }

    [TestCase("THEN OFF")]
    [TestCase("THEN CUT")]
    public void PrivateForwardAndBackwardSourceSeekReconstructsCompletedNoteFilterAction(
        string completion)
    {
        SongDocument song = new();
        ObjectId envelopeId = song.AllocateObjectId();
        NodeEnvelopeDefinition envelope = new(envelopeId, "Finish");
        envelope.ReplaceCurve([
            new EnvelopeNode(TimeSpan.Zero, 0.4),
            new EnvelopeNode(TimeSpan.FromMilliseconds(40), 0.4),
        ], 0, 0, EnvelopeSustainLoopMode.None);
        song.Add(envelope);
        ObjectId filterId = song.AllocateObjectId();
        song.Add(new FilterDefinition(filterId, "Echo", [
            new FilterStageDefinition(1, "echo", FilterKind.CombFeedforward),
        ]));
        ObjectId sampleId = song.AllocateObjectId();
        song.Add(SampleDefinition.CreateImported(sampleId,
            "Long", "long.wav", LongWave(8192)));
        ObjectId childId = song.AllocateObjectId();
        DataPatternDefinition child = new(childId, "Private")
        {
            RowCount = 4, ChannelCount = 1,
        };
        PatternCell note = child.Grid.GetOrCreateCell(0, 0);
        note.Note = new StartPatternNote(sampleId);
        note.Effects.Add(new SetNoteFilterPatternEffect(filterId));
        note.Effects.Add(new SetNoteFilterAssignmentsPatternEffect(
            "echo.DelaySeconds = 0.002\necho.Mix = 1\necho.Feedforward = @\"Finish\" "
            + completion));
        song.Add(child);
        ObjectId rootId = song.AllocateObjectId();
        DataPatternDefinition root = new(rootId, "Root")
        {
            RowCount = 4, ChannelCount = 1,
        };
        root.Grid.GetOrCreateCell(0, 0).Note =
            new StartPatternNote(childId, mixdown: true);
        song.Add(root);

        PreparedIncrementalPlaybackFactory factory = new(Mono(1000));
        using PreparedIncrementalPlaybackPlan direct = factory.Create(song, childId);
        using PreparedIncrementalPlaybackPlan nested = factory.Create(song, rootId);
        float[] reference = new float[90];
        direct.Source.Render(reference.Length, reference);
        Assert.That(reference.Take(12).Any(x => Math.Abs(x) > 0.01f),
            Is.True, "a seek fixture must include audible original notes");
        Assert.That(reference[70], Is.Zero.Within(1e-5f),
            "the original voice must have finished before this seek");

        float[] first = new float[1];
        nested.Source.Render(1, first);
        Assert.That(first[0], Is.EqualTo(reference[0]).Within(1e-6f));
        PlaybackVoice originalVoice = nested.Session.GetChannelState(0).CurrentVoice!;
        ISourceFrameSeekableSound seekable = (ISourceFrameSeekableSound)originalVoice.Sound;
        PropertyInfo sessionProperty = originalVoice.Sound.GetType().GetProperty(
            "Session", BindingFlags.Public | BindingFlags.Instance)!;
        PlaybackSession before = (PlaybackSession)sessionProperty.GetValue(
            originalVoice.Sound)!;

        seekable.SetSourceFrameOffset(originalVoice.SoundState, 49);
        float[] beyondCompletion = new float[1];
        nested.Source.Render(1, beyondCompletion);
        Assert.That(beyondCompletion[0], Is.EqualTo(reference[50]).Within(1e-6f),
            "forward seek must replay the completion frame and its tail");

        seekable.SetSourceFrameOffset(originalVoice.SoundState, 0);
        float[] backBeforeCompletion = new float[1];
        nested.Source.Render(1, backBeforeCompletion);
        Assert.That(backBeforeCompletion[0], Is.EqualTo(reference[2]).Within(1e-6f),
            "backward seek must reconstruct the still-active note and action");
        PlaybackSession rebuilt = (PlaybackSession)sessionProperty.GetValue(
            originalVoice.Sound)!;
        Assert.That(rebuilt, Is.Not.SameAs(before),
            "private rewind must create a fresh controller and completion clock");

        seekable.SetSourceFrameOffset(originalVoice.SoundState, 65);
        float[] forwardAgain = new float[1];
        nested.Source.Render(1, forwardAgain);
        Assert.That(forwardAgain[0], Is.EqualTo(reference[68]).Within(1e-6f),
            "a second forward seek must fire the reconstructed action exactly once");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ShiftedTextEnvelopeInPreparedSongRestartsAtEventFrameAndMatchesBlocks(
        bool privateMixdown)
    {
        SongDocument document = new();
        ObjectId curveId = document.AllocateObjectId();
        NodeEnvelopeDefinition sweep = new(curveId, "Sweep");
        sweep.ReplaceCurve([
            new EnvelopeNode(TimeSpan.Zero, 0.2),
            new EnvelopeNode(TimeSpan.FromMilliseconds(60), 0.8),
        ], 0, 0, EnvelopeSustainLoopMode.Forward);
        document.Add(sweep);

        ObjectId filterId = document.AllocateObjectId();
        document.Add(new FilterDefinition(filterId, "Echo", [
            new FilterStageDefinition(1, "echo", FilterKind.CombFeedforward),
        ]));
        ObjectId sampleId = document.AllocateObjectId();
        document.Add(SampleDefinition.CreateImported(sampleId,
            "Sustain", "sustain.wav", LongWave(16000)));

        ObjectId playedId = sampleId;
        if (privateMixdown)
        {
            ObjectId childId = document.AllocateObjectId();
            DataPatternDefinition child = new(childId, "Private") {
                RowCount = 3, ChannelCount = 1,
            };
            PatternCell childCell = child.Grid.GetOrCreateCell(0, 0);
            childCell.Note = new StartPatternNote(sampleId);
            childCell.Effects.Add(new SetNoteFilterPatternEffect(filterId));
            childCell.Effects.Add(new SetNoteFilterAssignmentsPatternEffect(
                "echo.DelaySeconds = 0.002\necho.Mix = 1\necho.Feedforward = @\"Sweep\""));
            document.Add(child);
            playedId = childId;
        }

        ObjectId earlyId = document.AllocateObjectId();
        ObjectId lateId = document.AllocateObjectId();
        foreach ((ObjectId id, int row) in new[] {
            (earlyId, 0), (lateId, 2),
        })
        {
            DataPatternDefinition root = new(id, "Root") {
                RowCount = 4, ChannelCount = 1,
            };
            PatternCell cell = root.Grid.GetOrCreateCell(row, 0);
            cell.Note = new StartPatternNote(playedId, mixdown: privateMixdown);
            if (!privateMixdown)
            {
                cell.Effects.Add(new SetNoteFilterPatternEffect(filterId));
                cell.Effects.Add(new SetNoteFilterAssignmentsPatternEffect(
                    "echo.DelaySeconds = 0.002\necho.Mix = 1\necho.Feedforward = @\"Sweep\""));
            }
            document.Add(root);
        }

        float[] early = RenderPrepared(earlyId);
        float[] late = RenderPrepared(lateId);
        int earlyStart = Array.FindIndex(early, value => MathF.Abs(value) > 0.00001f);
        int lateStart = Array.FindIndex(late, value => MathF.Abs(value) > 0.00001f);
        Assert.That(earlyStart, Is.GreaterThanOrEqualTo(0));
        Assert.That(lateStart, Is.GreaterThan(earlyStart + 100),
            "the second note is started two Pattern rows later");
        Assert.That(late.AsSpan(lateStart, 90).ToArray(),
            Is.EqualTo(early.AsSpan(earlyStart, 90).ToArray()).Within(1e-5f),
            "a shifted event must restart the Envelope at its own song position");

        using PreparedIncrementalPlaybackPlan partitioned =
            new PreparedIncrementalPlaybackFactory(Mono(1000))
                .Create(document, lateId);
        float[] split = new float[late.Length];
        int offset = 0;
        foreach (int size in new[] { 7, 37, 109, 81, 193, 53 })
        {
            if (offset == split.Length) break;
            int count = Math.Min(size, split.Length - offset);
            partitioned.Source.Render(count, split.AsSpan(offset, count));
            offset += count;
        }
        if (offset < split.Length)
            partitioned.Source.Render(split.Length - offset, split.AsSpan(offset));
        Assert.That(split, Is.EqualTo(late).Within(1e-6f),
            "realtime-sized chunks and offline output must share event origins");

        float[] RenderPrepared(ObjectId id)
        {
            using PreparedIncrementalPlaybackPlan plan =
                new PreparedIncrementalPlaybackFactory(Mono(1000))
                    .Create(document, id);
            float[] pcm = new float[480];
            plan.Source.Render(pcm.Length, pcm);
            return pcm;
        }
    }

    [Test]
    public void PreparedRootSessionCapturesEnvelopeNamesFromItsFrozenSongNotLiveEditor()
    {
        SongDocument song = new();
        ObjectId envelopeId = song.AllocateObjectId();
        NodeEnvelopeDefinition envelope = new(envelopeId, "Filter Sweep");
        envelope.ReplaceCurve([new EnvelopeNode(TimeSpan.Zero, 0.5)],
            0, 0, EnvelopeSustainLoopMode.Forward);
        song.Add(envelope);

        ObjectId sampleId = song.AllocateObjectId();
        song.Add(SampleDefinition.CreateImported(sampleId,
            "Tone", "tone.wav", LongWave(16384)));
        ObjectId rootId = song.AllocateObjectId();
        DataPatternDefinition root = new(rootId, "Root") {
            RowCount = 2, ChannelCount = 1,
        };
        root.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sampleId);
        song.Add(root);

        using PreparedIncrementalPlaybackPlan plan =
            new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(song, rootId);
        Assert.That(plan.Session.FilterAssignmentNames, Is.Not.Null);
        Assert.That(plan.Session.FilterAssignmentNames!.Resolve("FILTER SWEEP"),
            Is.EqualTo(envelopeId));
        // This edit touches the live authoring objects, never the song that
        // the already-prepared producer and playback session captured.
        envelope.Name = "Renamed By Editor";
        song.Add(new ScriptEnvelopeDefinition(song.AllocateObjectId(), "Filter Sweep"));
        Assert.That(plan.Session.FilterAssignmentNames.Resolve("Filter Sweep"),
            Is.EqualTo(envelopeId));
        Assert.That(() => plan.Session.FilterAssignmentNames.Resolve("Renamed By Editor"),
            Throws.ArgumentException);
        float[] rendered = new float[8];
        plan.Source.Render(rendered.Length, rendered);
        Assert.That(rendered[0], Is.GreaterThan(0));
    }

	[Test]
	public void RecursiveOxxReportsActualReplayRequiredCapabilityThroughPlanDiagnostics()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sample, "Sample", "sample.wav", Wave(8192)));
		ObjectId privateId = document.AllocateObjectId();
		DataPatternDefinition child = new(privateId, "Private")
			{ RowCount = 1, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		document.Add(child);
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Root")
			{ RowCount = 1, ChannelCount = 1 };
		PatternCell start = root.Grid.GetOrCreateCell(0, 0);
		start.Note = new StartPatternNote(privateId, mixdown: true);
		start.Effects.Add(new SampleOffsetPatternEffect(1));
		document.Add(root);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, rootId);
		plan.Source.Render(1, new float[1]);
		var warnings = plan.SequencingContext.Diagnostics.Drain();
		Assert.That(warnings, Has.Length.EqualTo(1));
		Assert.That(warnings[0].Code,
			Is.EqualTo(Heresy.Core.Diagnostics.SequencingDiagnosticLog.ExpensiveSourceSeekCode));
		Assert.That(warnings[0].Message, Does.Contain("Oxx"));
		Assert.That(warnings[0].Message, Does.Contain("256"));
	}

	[Test]
	public void NestedPrivateMixdownOxxUsesSharedRootDiagnosticLog()
	{
		SongDocument doc = new();
		ObjectId sampleId = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(
			sampleId, "Sample", "sample.wav", Wave(8192)));
		ObjectId leafId = doc.AllocateObjectId();
		DataPatternDefinition leaf = new(leafId, "Leaf")
			{ RowCount = 1, ChannelCount = 1 };
		leaf.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sampleId);
		doc.Add(leaf);
		ObjectId middleId = doc.AllocateObjectId();
		DataPatternDefinition middle = new(middleId, "Middle")
			{ RowCount = 1, ChannelCount = 1 };
		PatternCell middleNote = middle.Grid.GetOrCreateCell(0, 0);
		middleNote.Note = new StartPatternNote(leafId, mixdown: true);
		middleNote.Effects.Add(new SampleOffsetPatternEffect(1));
		doc.Add(middle);
		ObjectId rootId = doc.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Root")
			{ RowCount = 1, ChannelCount = 1 };
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(middleId, mixdown: true);
		doc.Add(root);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(doc, rootId);
		plan.Source.Render(1, new float[1]);
		Assert.That(plan.SequencingContext.Diagnostics.Drain()
			.Any(d => d.Code ==
				Heresy.Core.Diagnostics.SequencingDiagnosticLog.ExpensiveSourceSeekCode),
			Is.True, "Nested private contexts must share their root reporting sink.");
	}

	[Test]
	public void PrivateRecursiveMixdownIsFilteredOnlyOnceAtFinalSpeakerOutput()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sample, "Impulse", "impulse.wav", Wave(16384)));
		ObjectId privateId = document.AllocateObjectId();
		DataPatternDefinition privatePattern = new(privateId, "Private")
		{
			RowCount = 2, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		document.Add(privatePattern);
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Root")
		{
			RowCount = 2, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(privateId, mixdown: true);
		document.Add(root);

		double halfAlphaCutoff =
			1000.0 * Math.Log(2.0) / (2.0 * Math.PI);
		RenderConfiguration config = new(1000,
		[
			new OutputChannelConfiguration(Vector3.Zero,
				positionalImportance: 0,
				filterType: OutputFilterType.LowPass,
				cutoffHz: halfAlphaCutoff),
		]);
		using PreparedIncrementalPlaybackPlan whole =
			new PreparedIncrementalPlaybackFactory(config)
				.Create(document, rootId);
		float[] pcm = new float[8];
		whole.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(0.25f).Within(1e-6f),
			"The private child supplies unfiltered 0.5 PCM; "
			+ "the parent applies the 0.5-alpha filter exactly once.");
		Assert.That(pcm[1], Is.EqualTo(0.375f).Within(1e-6f));
		Assert.That(pcm[2], Is.EqualTo(0.4375f).Within(1e-6f));

		using PreparedIncrementalPlaybackPlan split =
			new PreparedIncrementalPlaybackFactory(config)
				.Create(document, rootId);
		float[] output = new float[8];
		split.Source.Render(1, output.AsSpan(0, 1));
		split.Source.Render(2, output.AsSpan(1, 2));
		split.Source.Render(5, output.AsSpan(3, 5));
		Assert.That(output, Is.EqualTo(pcm),
			"Nested mixdowns must not reset or double-apply output filters.");
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SameEventFlattenedStartThenCutOrOffDoesNotRetainControllerOrStartChildPcm(
		bool release)
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "Sustain", "sustain.wav", LongWave(16384)));
		ObjectId childId = document.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Deferred child")
		{
			RowCount = 3, ChannelCount = 2,
		};
		child.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(sampleId);
		child.Grid.GetOrCreateCell(1, 1).Note =
			new StartPatternNote(sampleId);
		document.Add(child);

		// An incremental raw event may carry multiple ordered commands
		// at one timestamp. The same-frame Cut stops generation before
		// the child gets an opportunity to emit its first note.
		NoteScheduleBuilder builder = new();
		builder.Append(new NoteEvent(
			Heresy.Core.Timing.MusicalTime.Zero,
			ChannelTarget.Physical(0),
			[new StartNoteCommand(childId),
				release ? new NoteOffCommand() : new NoteCutCommand()]));
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.CreateAdHoc(SongDocumentSnapshot.Create(document), builder.Freeze());

		float[] pcm = new float[250];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm, Is.All.Zero.Within(1e-6f),
			"Cut in the start's own event must cancel the producer before child PCM begins.");
		Assert.That(plan.SequencingContext.ScopedMemory.ActiveScopeCount, Is.Zero);
		Assert.That(plan.Session.RetainedFlattenedSourceControllerCount, Is.Zero,
			"Scope retirement can precede playback of the enclosing event; "
			+ "the retired controller must not be registered afterward.");
	}

	[TestCase(false, 0.5f)]
	[TestCase(true, 1.0f)]
	public void SameFrameNnaContinuePreservesChildStartWithoutDuplicatingHostVoice(
		bool continueOld, float expectedAtFrameZero)
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sampleId,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId childId = document.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Child")
		{
			RowCount = 2, ChannelCount = 2,
		};
		child.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sampleId);
		document.Add(child);

		// A single raw event starts the source, optionally installs S74
		// Continue, and immediately replaces it with a direct sample.
		// Both child and replacement map to the same shared PCM frame,
		// but only Continue permits the child producer to survive.
		List<NoteCommand> commands = [new StartNoteCommand(childId)];
		if (continueOld)
			commands.Add(new SetCurrentVoiceDisplacementActionCommand(
				NoteDisplacementAction.Continue));
		commands.Add(new StartNoteCommand(sampleId));
		NoteScheduleBuilder builder = new();
		builder.Append(new NoteEvent(
			Heresy.Core.Timing.MusicalTime.Zero,
			ChannelTarget.Physical(0), commands));
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.CreateAdHoc(SongDocumentSnapshot.Create(document), builder.Freeze());

		float[] frame0 = new float[1];
		plan.Source.Render(1, frame0);
		Assert.That(frame0[0], Is.EqualTo(expectedAtFrameZero).Within(1e-6f),
			"At the same frame, Continue preserves the child's first voice "
			+ "while Cut removes its producer before child generation.");
		float[] next = new float[150];
		plan.Source.Render(next.Length, next);
		Assert.That(next[0], Is.EqualTo(expectedAtFrameZero).Within(1e-6f));
		plan.Source.Render(400, new float[400]);
		Assert.That(plan.Session.RetainedFlattenedSourceControllerCount, Is.Zero);
	}

	[Test]
	public void CancelingSequenceDoesNotSuppressOtherRootPendingCursorEvent()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sampleId,
			"Independent", "independent.wav", LongWave(16384)));

		ObjectId silentId = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(silentId, "Long silent order")
		{
			RowCount = 4, ChannelCount = 1,
		});
		ObjectId sequenceId = document.AllocateObjectId();
		DataSequenceDefinition sequence = new(sequenceId, "Cancelled sequence");
		sequence.Entries.Add(new SequenceEntry(silentId));
		document.Add(sequence);

		ObjectId otherId = document.AllocateObjectId();
		DataPatternDefinition other = new(otherId, "Independent root")
		{
			RowCount = 3, ChannelCount = 1,
		};
		other.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sampleId);
		document.Add(other);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, sequenceId);
		plan.Timeline.AddRoot(otherId);

		// Precisely exercise the existing one-event lookahead: the
		// independent root's row-1 event is ready for frame 120, but
		// the PCM render head is still on frame zero. Sequence order
		// frames and Pattern cursors have different identity spaces.
		MethodInfo prime = typeof(PreparedIncrementalAudioSource).GetMethod(
			"FindNextEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
		prime.Invoke(plan.Source, [1000L]);
		FieldInfo pending = typeof(PreparedIncrementalAudioSource).GetField(
			"_pendingEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
		Assert.That(pending.GetValue(plan.Source), Is.Not.Null);
		Assert.That(plan.Source.NextFrame, Is.Zero);
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);

		float[] pcm = new float[135];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[119], Is.Zero.Within(1e-6f));
		Assert.That(pcm[120], Is.EqualTo(0.5f).Within(1e-6f),
			"Cancelling a Sequence must not cancel an independent cursor "
			+ "whose numeric ID matches a removed recursive frame.");
		Assert.That(pcm[134], Is.EqualTo(0.5f).Within(1e-6f));
	}

	[Test]
	public void CanceledPrefetchedEventCannotBlockNewIndependentStartAtSameFrame()
	{
		SongDocument document = new();
		ObjectId canceledSample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(canceledSample,
			"Canceled", "canceled.wav", LongWave(8192)));
		ObjectId survivingSample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(survivingSample,
			"Survives", "survives.wav", LongWave(16384)));
		ObjectId orderId = document.AllocateObjectId();
		DataPatternDefinition order = new(orderId, "Order")
		{
			RowCount = 4, ChannelCount = 1,
		};
		order.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(canceledSample);
		document.Add(order);
		ObjectId sequenceId = document.AllocateObjectId();
		DataSequenceDefinition sequence = new(sequenceId, "Sequence");
		sequence.Entries.Add(new SequenceEntry(orderId));
		document.Add(sequence);
		ObjectId otherId = document.AllocateObjectId();
		DataPatternDefinition other = new(otherId, "New root")
		{
			RowCount = 2, ChannelCount = 1,
		};
		other.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(survivingSample);
		document.Add(other);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, sequenceId);
		MethodInfo prime = typeof(PreparedIncrementalAudioSource).GetMethod(
			"FindNextEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
		prime.Invoke(plan.Source, [1000L]);
		Assert.That(plan.Source.NextFrame, Is.Zero);
		Assert.That(plan.Timeline.Elapsed,
			Is.EqualTo(TimeSpan.FromMilliseconds(120)));

		// The Sequence's raw event has already been prefetched, but its
		// PCM remains unrendered. Start a separate root on the shared
		// tick boundary, then cancel the Sequence before frame 120.
		// The canceled old event must disappear; the new root starts at
		// that exact output frame, without inheriting the old owner ID.
		plan.Timeline.AddRoot(otherId);
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);
		float[] pcm = new float[140];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[119], Is.Zero.Within(1e-6f));
		Assert.That(pcm[120], Is.EqualTo(0.5f).Within(1e-6f),
			"The canceled prefetched event must not block or replace the "
			+ "independent producer starting on its same PCM frame.");
		Assert.That(pcm[139], Is.EqualTo(0.5f).Within(1e-6f));
	}

	[Test]
	public void DeepFlattenedInstrumentSequenceHasChunkInvariantPcmAndRetiresEverySource()
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384, frames: 512)));
		ObjectId privatePatternId = doc.AllocateObjectId();
		DataPatternDefinition privatePattern = new(privatePatternId, "Private")
		{
			RowCount = 4, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		privatePattern.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(sample);
		doc.Add(privatePattern);
		ObjectId privateSequenceId = doc.AllocateObjectId();
		DataSequenceDefinition privateSequence = new(privateSequenceId, "Private sequence");
		privateSequence.Entries.Add(new SequenceEntry(privatePatternId));
		doc.Add(privateSequence);
		ObjectId innerInstrumentId = doc.AllocateObjectId();
		InstrumentDefinition innerInstrument = new(innerInstrumentId, "Inner");
		innerInstrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = privateSequenceId,
		});
		innerInstrument.ToneTable.Add(0);
		doc.Add(innerInstrument);
		ObjectId outerInstrumentId = doc.AllocateObjectId();
		InstrumentDefinition outerInstrument = new(outerInstrumentId, "Outer");
		outerInstrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = innerInstrumentId,
		});
		outerInstrument.ToneTable.Add(0);
		doc.Add(outerInstrument);

		ObjectId leafId = doc.AllocateObjectId();
		DataPatternDefinition leaf = new(leafId, "Flattened leaf")
		{
			RowCount = 4, ChannelCount = 2,
		};
		leaf.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(outerInstrumentId);
		doc.Add(leaf);
		ObjectId middleId = doc.AllocateObjectId();
		DataPatternDefinition middle = new(middleId, "Flattened middle")
		{
			RowCount = 4, ChannelCount = 2,
		};
		PatternCell nested = middle.Grid.GetOrCreateCell(0, 0);
		nested.Note = new StartPatternNote(leafId);
		nested.Volume = 0.8;
		middle.Grid.GetOrCreateCell(1, 0).Effects.Add(
			new SetNoteVolumePatternEffect(0.5));
		doc.Add(middle);
		ObjectId rootId = doc.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Root")
		{
			RowCount = 5, ChannelCount = 3,
		};
		PatternCell instigator = root.Grid.GetOrCreateCell(0, 0);
		instigator.Note = new StartPatternNote(middleId);
		instigator.Volume = 0.75;
		root.Grid.GetOrCreateCell(0, 2).Note =
			new StartPatternNote(sample);
		root.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteOff();
		PatternCell replacement = root.Grid.GetOrCreateCell(3, 0);
		replacement.Note = new StartPatternNote(sample);
		replacement.Volume = 1.0;
		doc.Add(root);

		const int frames = 900;
		float[] whole = new float[frames];
		using (PreparedIncrementalPlaybackPlan uninterrupted =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(doc, rootId))
		{
			uninterrupted.Source.Render(frames, whole);
			Assert.That(whole[0], Is.EqualTo(0.8f).Within(1e-5f));
			// Both private notes remain sounding after the second row-1 start:
			// 0.5 sibling + 2 * (0.5 PCM * 0.75 * 0.5) = 0.875.
			// The source-volume update applies live to both voices.
			Assert.That(whole[120], Is.EqualTo(0.875f).Within(1e-5f));
			Assert.That(whole[899], Is.Zero.Within(1e-5f));
			Assert.That(PreparedRegistrationCount(uninterrupted), Is.Zero);
			Assert.That(uninterrupted.SequencingContext.ScopedMemory.ActiveScopeCount,
				Is.Zero);
			Assert.That(uninterrupted.Session.RetainedFlattenedSourceControllerCount,
				Is.Zero);
			Assert.That(uninterrupted.Session.RetainedScopedPhysicalChannelCount,
				Is.Zero);
		}

		using PreparedIncrementalPlaybackPlan chunked =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(doc, rootId);
		float[] pieces = new float[frames];
		int[] sizes = [1, 7, 13, 119, 1, 3, 89, 34, 2, 211, 17];
		int cursor = 0;
		int chunk = 0;
		while (cursor < frames)
		{
			int size = Math.Min(frames - cursor, sizes[chunk++ % sizes.Length]);
			chunked.Source.Render(size, pieces.AsSpan(cursor, size));
			cursor += size;
		}
		Assert.That(pieces, Is.EqualTo(whole),
			"Changing PCM block sizes must not move nested coroutine "
			+ "events, fade/release boundaries or private mixdown notes.");
		Assert.That(PreparedRegistrationCount(chunked), Is.Zero);
		Assert.That(chunked.SequencingContext.ScopedMemory.ActiveScopeCount,
			Is.Zero);
		Assert.That(chunked.Session.RetainedScopedPhysicalChannelCount, Is.Zero);
	}

	[Test]
	public void IndefiniteScriptOrdersReuseNestedScopesAndCancelWithoutResurrection()
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample,
			"Short", "short.wav", Wave(16384)));
		ObjectId leafId = doc.AllocateObjectId();
		DataPatternDefinition leaf = new(leafId, "Child")
		{
			RowCount = 1, ChannelCount = 2,
		};
		leaf.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		doc.Add(leaf);
		ObjectId orderId = doc.AllocateObjectId();
		DataPatternDefinition order = new(orderId, "Repeated order")
		{
			RowCount = 1, ChannelCount = 1,
		};
		order.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(leafId);
		doc.Add(order);
		ObjectId sequenceId = doc.AllocateObjectId();
		doc.Add(new ScriptSequenceDefinition(sequenceId, "Indefinite")
		{
			Source = $"return Play(_O({orderId.Value}));",
		});

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(doc, sequenceId);
		int peakProducer = 0;
		int peakRender = 0;
		for (int orderIndex = 0; orderIndex < 160; orderIndex++)
		{
			float[] block = new float[120];
			plan.Source.Render(block.Length, block);
			Assert.That(block[0], Is.EqualTo(0.5f).Within(1e-6f),
				$"Indefinite scripted order {orderIndex} lost its first note.");
			peakProducer = Math.Max(peakProducer,
				plan.SequencingContext.ScopedMemory.ActiveScopeCount);
			peakRender = Math.Max(peakRender,
				plan.Session.RetainedScopedPhysicalChannelCount);
		}
		Assert.That(peakProducer, Is.LessThanOrEqualTo(3));
		Assert.That(peakRender, Is.LessThanOrEqualTo(4));
		Assert.That(plan.Timeline.IsInvocationActive(plan.RootInvocationId),
			Is.True);
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.False);
		float[] tail = new float[240];
		plan.Source.Render(tail.Length, tail);
		Assert.That(tail[80], Is.Zero.Within(1e-6f));
		Assert.That(plan.SequencingContext.ScopedMemory.ActiveScopeCount, Is.Zero);
		Assert.That(plan.SequencingContext.ScopedMemory.MaterializedScopeCount,
			Is.Zero);
		Assert.That(plan.Session.RetainedScopedPhysicalChannelCount, Is.Zero);
		Assert.That(plan.Session.RetainedFlattenedSourceControllerCount, Is.Zero);
	}

	[Test]
	public void CancelingDeepPrivateSubtreePreservesIndependentProducerWithPendingEvent()
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Voice",
			"voice.wav", LongWave(16384, frames: 512)));
		ObjectId privateId = doc.AllocateObjectId();
		DataPatternDefinition privatePattern = new(privateId, "Private")
		{
			RowCount = 4, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		privatePattern.Grid.GetOrCreateCell(2, 0).Note =
			new StartPatternNote(sample);
		doc.Add(privatePattern);
		ObjectId instrumentId = doc.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Recursive tone");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = privateId,
		});
		instrument.ToneTable.Add(0);
		doc.Add(instrument);
		ObjectId flattenedId = doc.AllocateObjectId();
		DataPatternDefinition flattened = new(flattenedId, "Deep leaf")
		{
			RowCount = 4, ChannelCount = 2,
		};
		flattened.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(instrumentId);
		doc.Add(flattened);
		ObjectId middleId = doc.AllocateObjectId();
		DataPatternDefinition middle = new(middleId, "Nested")
		{
			RowCount = 4, ChannelCount = 2,
		};
		middle.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(flattenedId);
		middle.Grid.GetOrCreateCell(1, 1).Note =
			new StartPatternNote(sample);
		doc.Add(middle);
		ObjectId canceledRoot = doc.AllocateObjectId();
		DataPatternDefinition root = new(canceledRoot, "Cancelable")
		{
			RowCount = 4, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(middleId);
		doc.Add(root);
		ObjectId siblingId = doc.AllocateObjectId();
		DataPatternDefinition sibling = new(siblingId, "Independent")
		{
			RowCount = 4, ChannelCount = 4,
		};
		sibling.Grid.GetOrCreateCell(0, 3).Note =
			new StartPatternNote(sample);
		doc.Add(sibling);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(doc, canceledRoot);
		long unrelatedRoot = plan.Timeline.AddRoot(siblingId);
		float[] intro = new float[1];
		plan.Source.Render(1, intro);
		Assert.That(intro[0], Is.EqualTo(1f).Within(1e-5f));
		MethodInfo prime = typeof(PreparedIncrementalAudioSource).GetMethod(
			"FindNextEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;
		prime.Invoke(plan.Source, [1000L]);
		FieldInfo pendingField = typeof(PreparedIncrementalAudioSource).GetField(
			"_pendingEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;
		Assert.That(pendingField.GetValue(plan.Source), Is.Not.Null,
			"The canceled middle Pattern has a future row-one note prefetched.");
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);
		Assert.That(plan.Timeline.IsInvocationActive(unrelatedRoot), Is.True);
		float[] after = new float[650];
		plan.Source.Render(after.Length, after);
		Assert.That(after[50], Is.EqualTo(0.5f).Within(1e-5f),
			"The unrelated root voice must continue while the canceled "
			+ "private subtree and its prefetched starts are silenced.");
		Assert.That(after[640], Is.Zero.Within(1e-6f));
		Assert.That(plan.SequencingContext.ScopedMemory.ActiveScopeCount, Is.Zero);
		Assert.That(plan.SequencingContext.ScopedMemory.MaterializedScopeCount,
			Is.Zero);
		Assert.That(plan.Session.RetainedFlattenedSourceControllerCount, Is.Zero);
		Assert.That(plan.Session.RetainedScopedPhysicalChannelCount, Is.Zero);
		Assert.That(PreparedRegistrationCount(plan), Is.Zero,
			"Indirect private-mixdown registrations must be released after cancellation.");
	}

	[Test]
	public void NnaContinuedIndirectPrivateTailsHaveBoundedRegistrationsAndFullyReclaim()
	{
		SongDocument doc = new();
		ObjectId sampleId = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sampleId,
			"Four hundred frames", "medium.wav", LongWave(16384, frames: 400)));
		ObjectId privateId = doc.AllocateObjectId();
		DataPatternDefinition privatePattern = new(privateId, "Private note")
		{
			RowCount = 5, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sampleId);
		doc.Add(privatePattern);
		ObjectId instrumentId = doc.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Indirect source");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = privateId,
		});
		instrument.ToneTable.Add(0);
		doc.Add(instrument);
		ObjectId parentId = doc.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Many NNA tails")
		{
			RowCount = 25, ChannelCount = 1,
		};
		for (int row = 0; row < 24; row++)
		{
			PatternCell start = parent.Grid.GetOrCreateCell(row, 0);
			start.Note = new StartPatternNote(instrumentId);
			start.Effects.Add(new TrackerNewNoteActionPatternEffect(
				NoteDisplacementAction.Continue));
		}
		parent.Grid.GetOrCreateCell(24, 0).Note = new PatternNoteCut();
		doc.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(doc, parentId);
		int peakRegistered = 0;
		int peakNnaVoices = 0;
		for (int row = 0; row < 24; row++)
		{
			float[] block = new float[120];
			plan.Source.Render(120, block);
			Assert.That(block[0], Is.GreaterThan(0));
			int registered = PreparedRegistrationCount(plan);
			peakRegistered = Math.Max(peakRegistered, registered);
			peakNnaVoices = Math.Max(peakNnaVoices,
				plan.Session.VirtualVoices.Count);
			Assert.That(registered, Is.LessThanOrEqualTo(6),
				$"After row {row}, private registrations must track only "
				+ "live and not-yet-detached NNA voices.");
		}
		Assert.That(peakNnaVoices, Is.GreaterThan(1),
			"NNA Continue must actually overlap more than one private voice.");
		Assert.That(peakRegistered, Is.GreaterThan(1));
		plan.Source.Render(1200, new float[1200]);
		Assert.That(PreparedRegistrationCount(plan), Is.Zero);
		Assert.That(plan.Session.VirtualVoices, Is.Empty);
		Assert.That(plan.Session.RetainedFlattenedSourceControllerCount, Is.Zero);
		Assert.That(plan.Session.RetainedScopedPhysicalChannelCount, Is.Zero);
		Assert.That(plan.SequencingContext.ScopedMemory.ActiveScopeCount, Is.Zero);
	}

	[Test]
	public void HundredsOfFlatInvocationsReclaimRendererMemoryAfterTheirVoicesEnd()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Short", "short.wav",
			Wave(16384)));
		ObjectId leaf = document.AllocateObjectId();
		DataPatternDefinition child = new(leaf, "Short note")
		{
			RowCount = 1, ChannelCount = 2,
		};
		child.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(child);
		ObjectId riff = document.AllocateObjectId();
		DataPatternDefinition parent = new(riff, "Repeat")
		{
			RowCount = 1, ChannelCount = 2,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(leaf);
		parent.Grid.GetOrCreateCell(0, 1).Effects.Add(
			new TrackerOrderJumpPatternEffect(0));
		document.Add(parent);
		ObjectId root = document.AllocateObjectId();
		DataSequenceDefinition song = new(root, "Loop");
		song.Entries.Add(new SequenceEntry(riff));
		document.Add(song);
		int jumps = 0;
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(SongDocumentSnapshot.Create(document), root,
					shouldFollowOrderJump: _ => ++jumps < 256);
		float[] block = new float[120];
		int peakRenderingChannels = 0;
		int peakProducerScopes = 0;
		for (int i = 0; i < 256; i++)
		{
			plan.Source.Render(120, block);
			Assert.That(block[0], Is.EqualTo(0.5f).Within(1e-6f));
			peakRenderingChannels = Math.Max(peakRenderingChannels,
				plan.Session.RetainedScopedPhysicalChannelCount);
			peakProducerScopes = Math.Max(peakProducerScopes,
				plan.SequencingContext.ScopedMemory.ActiveScopeCount);
		}
		plan.Source.Render(240, new float[240]);
		Assert.That(jumps, Is.EqualTo(256));
		Assert.That(peakProducerScopes, Is.LessThanOrEqualTo(2));
		Assert.That(peakRenderingChannels, Is.LessThanOrEqualTo(3));
		Assert.That(plan.SequencingContext.ScopedMemory.ActiveScopeCount, Is.Zero);
		Assert.That(plan.SequencingContext.ScopedMemory.MaterializedScopeCount, Is.Zero);
		Assert.That(plan.Session.RetainedScopedPhysicalChannelCount, Is.Zero,
			"Finished and silent playback hosts must not accumulate indefinitely.");
		Assert.That(plan.Session.RetainedFlattenedSourceControllerCount, Is.Zero,
			"Finished invocations must also release live volume-controller registrations.");
	}

	[Test]
	public void PreparedScriptSequenceAndNestedDataAndScriptPatternsRenderDecodedPcm()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "PCM", "memory.wav", Wave(16384));
		document.Add(sample);

		ObjectId scriptPatternId = document.AllocateObjectId();
		ScriptPatternDefinition scripted = new(scriptPatternId, "Scripted")
		{
			RowCount = 1,
			ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		};
		document.Add(scripted);

		ObjectId dataPatternId = document.AllocateObjectId();
		DataPatternDefinition parent = new(dataPatternId, "Parent")
		{
			RowCount = 1,
			ChannelCount = 1,
		};
		PatternCell cell = parent.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = scriptPatternId;
		cell.Note = new StartPatternNote();
		document.Add(parent);

		ObjectId sequenceId = document.AllocateObjectId();
		document.Add(new ScriptSequenceDefinition(sequenceId, "Script order")
		{
			Source = $"return sequenceIndex == 0 ? Play(_O({dataPatternId.Value})) : null;",
		});
		document.RootSequenceId = sequenceId;

		PreparedIncrementalPlaybackFactory factory = new(Mono(1000));
		using PreparedIncrementalPlaybackPlan plan = factory.Create(document);
		Assert.That(plan.Snapshot.Document, Is.Not.SameAs(document));
		SampleDefinition snapshotSample =
			(SampleDefinition)plan.Snapshot.Document.Objects[sampleId];
		Assert.That(snapshotSample.PcmData, Is.SameAs(sample.PcmData));

		// Authoring changes must not rewrite an already prepared program.
		scripted.Source = "Cut(0, 0);";
		((ScriptSequenceDefinition)document.Objects[sequenceId]).Source = "return null;";
		((ScriptSequenceDefinition)plan.Snapshot.Document.Objects[sequenceId]).Source = "return null;";
		((ScriptPatternDefinition)plan.Snapshot.Document.Objects[scriptPatternId]).Source = "Cut(0, 0);";
		float[] output = new float[2];
		plan.Source.Render(2, output);
		Assert.That(output, Is.All.EqualTo(0.5f).Within(1e-6f));
	}

	[Test]
	public void ResolvesSampleDataBeforeTheAudioCallback()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		// This definition has no decoded PCM: the injected provider supplies it.
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "memory.wav", Wave(8192)));
		ObjectId patternId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(patternId, "Root")
		{
			RowCount = 1,
			ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		CountingProvider provider = new();
		PreparedIncrementalPlaybackFactory factory = new(Mono(1000), provider);
		using PreparedIncrementalPlaybackPlan plan =
			factory.Create(SongDocumentSnapshot.Create(document), patternId);
		Assert.That(provider.Calls, Is.EqualTo(1),
			"Sample-data providers must run during preparation, never Render.");
		plan.Source.Render(1, new float[1]);
		Assert.That(provider.Calls, Is.EqualTo(1));
	}

	[Test]
	public void NestedPatternMixdownRendersSilenceWithoutIntermediatePcm()
	{
		SongDocument document = new();
		ObjectId childId = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(childId, "Mixdown child")
		{
			RowCount = 1,
			ChannelCount = 1,
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Parent")
		{
			RowCount = 1,
			ChannelCount = 1,
		};
		PatternCell cell = parent.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = childId;
		cell.Note = new StartPatternNote(mixdown: true);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		Assert.DoesNotThrow(() => plan.Source.Render(1, new float[1]));
		float[] silence = new float[12];
		plan.Source.Render(12, silence);
		Assert.That(silence, Is.All.Zero);
	}

	[Test]
	public void NestedScriptPatternMixdownUsesPrivateClockWithoutShiftingParentTempo()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "sample.wav", Wave(16384)));
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Nested script")
		{
			RowCount = 1, ChannelCount = 1,
			Source = $"Tempo(0, 250); Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Parent")
		{
			RowCount = 2, ChannelCount = 2,
		};
		PatternCell nested = parent.Grid.GetOrCreateCell(0, 0);
		nested.SourceId = childId;
		nested.Note = new StartPatternNote(mixdown: true);
		PatternCell direct = parent.Grid.GetOrCreateCell(1, 1);
		direct.SourceId = sampleId;
		direct.Note = new StartPatternNote();
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		float[] result = new float[121];
		plan.Source.Render(result.Length, result);
		Assert.That(result[0], Is.EqualTo(0.5f).Within(1e-5f));
		Assert.That(result[10], Is.Zero);
		Assert.That(result[119], Is.Zero);
		Assert.That(result[120], Is.EqualTo(0.5f).Within(1e-5f),
			"Child private Tempo must not retime the parent row.");
	}

	[Test]
	public void FlattenedInitialSourceVolumeAlsoUpdatesCallerRememberedNoteVolume()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"pcm.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition inner = new(child, "Child")
		{
			RowCount = 1, ChannelCount = 1,
		};
		inner.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(inner);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		PatternCell nested = parent.Grid.GetOrCreateCell(0, 0);
		nested.Note = new StartPatternNote(child);
		nested.Volume = 0.25;
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[122];
		plan.Source.Render(2, pcm.AsSpan(0, 2));
		plan.Source.Render(120, pcm.AsSpan(2));
		Assert.That(pcm[0], Is.EqualTo(0.125f).Within(1e-6f));
		Assert.That(pcm[1], Is.EqualTo(0.125f).Within(1e-6f));
		Assert.That(pcm[120], Is.EqualTo(0.125f).Within(1e-6f),
			"The instigating note's volume must be recalled by later parent notes.");
	}

	[Test]
	public void FlattenedSourceVolumeComposesWithChildExplicitVolumeAndPrivateMixdown()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"pcm.wav", Wave(16384)));
		ObjectId privateId = document.AllocateObjectId();
		DataPatternDefinition inner = new(privateId, "Private")
		{
			RowCount = 1, ChannelCount = 1,
		};
		inner.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(inner);
		ObjectId flattenedId = document.AllocateObjectId();
		DataPatternDefinition middle = new(flattenedId, "Flattened")
		{
			RowCount = 1, ChannelCount = 1,
		};
		PatternCell privateStart = middle.Grid.GetOrCreateCell(0, 0);
		privateStart.Note = new StartPatternNote(privateId, mixdown: true);
		privateStart.Volume = 0.25;
		document.Add(middle);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 2, ChannelCount = 1,
		};
		PatternCell call = parent.Grid.GetOrCreateCell(0, 0);
		call.Note = new StartPatternNote(flattenedId);
		call.Volume = 0.5;
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[2];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm, Is.All.EqualTo(0.0625f).Within(1e-6f),
			"Inherited 0.5 gain * mixdown's 0.25 note volume * 0.5 PCM.");
	}

	[Test]
	public void FlattenedSourceWithoutExplicitVolumeRecallsCallerNoteVolume()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"pcm.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Child")
		{
			RowCount = 1, ChannelCount = 2,
		};
		notes.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		PatternCell first = parent.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Volume = 0.4;
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(child);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[122];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(0.2f).Within(1e-6f));
		Assert.That(pcm[120], Is.EqualTo(0.2f).Within(1e-6f),
			"Flattening without volume must recall 0.4, not use unity.");
	}

	[Test]
	public void FlattenedGuestAndUnrelatedParentVoiceMaySharePhysicalHost()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"pcm.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Child")
		{
			RowCount = 1, ChannelCount = 2,
		};
		notes.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 1, ChannelCount = 2,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child);
		parent.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[2];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm, Is.All.EqualTo(1.0f).Within(1e-6f),
			"The flattened channel and the unrelated host voice must both sound.");
	}

	[Test]
	public void FlattenedSourceUsesLiveInstigatorOverallVolumeNotHostVolume()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"pcm.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Child")
		{
			RowCount = 1, ChannelCount = 2,
		};
		notes.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 1, ChannelCount = 2,
		};
		PatternCell instigator = parent.Grid.GetOrCreateCell(0, 0);
		instigator.Note = new StartPatternNote(child);
		instigator.Volume = 0.5;
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		plan.Source.ApplyLiveEvent(ChannelTarget.Physical(0),
			[new SetOverallChannelVolumeCommand(0.5)]);
		plan.Source.ApplyLiveEvent(ChannelTarget.Physical(1),
			[new SetOverallChannelVolumeCommand(0.2)]);
		float[] pcm = new float[2];
		plan.Source.Render(1, pcm.AsSpan(0, 1));
		Assert.That(pcm[0], Is.EqualTo(0.125f).Within(1e-6f),
			"Child uses its instigating channel volume, not the host volume.");
		plan.Source.ApplyLiveEvent(ChannelTarget.Physical(0),
			[new SetOverallChannelVolumeCommand(0.8)]);
		plan.Source.Render(1, pcm.AsSpan(1, 1));
		Assert.That(pcm[1], Is.EqualTo(0.2f).Within(1e-6f),
			"Instigator's overall-volume changes must affect the child's running voice live.");
	}

	[Test]
	public void TrackerChannelVolumeOnFlattenedStartControlsSplayedVoiceButHostVolumeDoesNot()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"pcm.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Child")
		{
			RowCount = 1, ChannelCount = 2,
		};
		notes.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 1, ChannelCount = 2,
		};
		PatternCell instigator = parent.Grid.GetOrCreateCell(0, 0);
		instigator.Note = new StartPatternNote(child);
		instigator.Volume = 0.5;
		instigator.Effects.Add(new TrackerChannelVolumePatternEffect(32));
		instigator.Effects.Add(new TonePortamentoVolumeSlidePatternEffect(0x34));
		parent.Grid.GetOrCreateCell(0, 1).Effects.Add(
			new TrackerChannelVolumePatternEffect(16));
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[2];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm, Is.All.EqualTo(0.125f).Within(1e-6f),
			"0.5 PCM * captured source gain 0.5 * instigator M32/64; "
			+ "the host's M16/64 must not affect the flattened child.");
		Assert.That(plan.SequencingContext.Diagnostics.IgnoredFlatteningEffects,
			Is.Zero, "Lxx is a supported logical-source pitch and volume effect.");
	}

	[TestCase(false)]
	[TestCase(true)]
	public void LaterRowVolumeSlideModulatesAlreadySoundingFlattenedChild(
		bool combinedVibratoSlide)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition nested = new(child, "Child")
			{ RowCount = 3, ChannelCount = 2 };
		nested.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(nested);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
			{ RowCount = 3, ChannelCount = 1 };
		PatternCell call = parent.Grid.GetOrCreateCell(0, 0);
		call.Note = new StartPatternNote(child);
		call.Volume = 0.75;
		parent.Grid.GetOrCreateCell(1, 0).Effects.Add(
			combinedVibratoSlide
				? new VibratoVolumeSlidePatternEffect(0x01)
				: new TrackerVolumeSlidePatternEffect(0x01));
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[244];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(0.375f).Within(1e-6f));
		Assert.That(pcm[120], Is.EqualTo(0.375f).Within(1e-6f));
		Assert.That(pcm[140], Is.EqualTo((float)(0.5 * (0.75 - 5.0 / (6.0 * 64.0))))
			.Within(1e-5f));
		Assert.That(pcm[240], Is.EqualTo((float)(0.5 * (0.75 - 5.0 / 64.0)))
			.Within(1e-5f));
		Assert.That(plan.SequencingContext.Diagnostics.IgnoredFlatteningEffects,
			Is.EqualTo(combinedVibratoSlide ? 1 : 0),
			"The source-volume component is audible while only the vibrato component is warned.");
	}

	[Test]
	public void NestedFlattenedSourcesMultiplyIndependentLiveVolumeSlides()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId leaf = document.AllocateObjectId();
		DataPatternDefinition riff = new(leaf, "Riff")
			{ RowCount = 3, ChannelCount = 1 };
		riff.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(riff);
		ObjectId middle = document.AllocateObjectId();
		DataPatternDefinition drums = new(middle, "Drums")
			{ RowCount = 3, ChannelCount = 1 };
		PatternCell drumsCall = drums.Grid.GetOrCreateCell(0, 0);
		drumsCall.Note = new StartPatternNote(leaf);
		drumsCall.Volume = 0.8;
		drums.Grid.GetOrCreateCell(1, 0).Effects.Add(
			new TrackerVolumeSlidePatternEffect(0x01));
		document.Add(drums);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition verse = new(root, "Verse")
			{ RowCount = 3, ChannelCount = 1 };
		PatternCell verseCall = verse.Grid.GetOrCreateCell(0, 0);
		verseCall.Note = new StartPatternNote(middle);
		verseCall.Volume = 0.75;
		verse.Grid.GetOrCreateCell(1, 0).Effects.Add(
			new TrackerVolumeSlidePatternEffect(0x01));
		document.Add(verse);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[141];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(0.3f).Within(1e-6f));
		Assert.That(pcm[140],
			Is.EqualTo((float)(0.5 * (0.75 - 5.0 / (6.0 * 64.0))
				* (0.8 - 5.0 / (6.0 * 64.0)))).Within(1e-5f));
	}

	[Test]
	public void ZeroVolumeFlattenedSourceCanBecomeAudibleFromLaterVolumeCommand()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition nested = new(child, "Child")
			{ RowCount = 3, ChannelCount = 2 };
		nested.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(nested);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
			{ RowCount = 3, ChannelCount = 1 };
		PatternCell call = parent.Grid.GetOrCreateCell(0, 0);
		call.Note = new StartPatternNote(child);
		call.Volume = 0;
		parent.Grid.GetOrCreateCell(1, 0).Effects.Add(
			new SetNoteVolumePatternEffect(0.5));
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[122];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.Zero);
		Assert.That(pcm[120], Is.EqualTo(0.25f).Within(1e-6f));
	}

	[TestCase(2.0, 60)]
	[TestCase(0.5, 240)]
	public void FlattenedRecursiveSpeedChangesChildRowsButNotSiblingTiming(
		double rate, int childNoteFrame)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Pulse",
			"pulse.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition childPattern = new(child, "Child")
		{
			RowCount = 2, ChannelCount = 2,
		};
		childPattern.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(sample);
		document.Add(childPattern);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 2,
		};
		PatternCell instigator = parent.Grid.GetOrCreateCell(0, 0);
		instigator.Note =
			new StartPatternNote(child, playbackSpeedMultiplier: rate);
		// This test isolates source scheduling from NNA displacement:
		// the child must keep producing even after another parent note starts.
		instigator.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[Math.Max(childNoteFrame, 120) + 6];
		plan.Source.Render(5, pcm.AsSpan(0, 5));
		plan.Source.Render(pcm.Length - 5, pcm.AsSpan(5));
		Assert.That(pcm[119], Is.Zero);
		Assert.That(pcm[120], Is.EqualTo(0.5f).Within(1e-6f),
			"Parent source row remains at its original 120 ms.");
		Assert.That(pcm[childNoteFrame], Is.EqualTo(0.5f).Within(1e-6f),
			"The flattened child source row must follow its own speed.");
		Assert.That(pcm[childNoteFrame + 1], Is.EqualTo(0.5f).Within(1e-6f),
			"Playback speed changes scheduling, not source PCM frequency.");
	}

	[TestCase(2.0, 60)]
	[TestCase(0.5, 240)]
	public void PrivateMixdownSpeedScalesMusicalRowsWithoutResamplingNotes(
		double rate, int nextNoteFrame)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Ramp",
			"ramp.wav", RampWave()));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Two rows")
		{
			RowCount = 2, ChannelCount = 1,
		};
		notes.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		notes.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(child, playbackSpeedMultiplier: rate, mixdown: true);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[nextNoteFrame + 3];
		plan.Source.Render(3, pcm.AsSpan(0, 3));
		plan.Source.Render(pcm.Length - 3, pcm.AsSpan(3));
		Assert.That(pcm[1], Is.EqualTo(512f / 32768f).Within(1e-6f),
			"Playback speed may not implicitly change the note's pitch.");
		Assert.That(pcm[34], Is.Zero);
		Assert.That(pcm[nextNoteFrame + 1],
			Is.EqualTo(512f / 32768f).Within(1e-6f),
			"Second child row must execute at its speed-scaled deadline.");
	}

	[Test]
	public void PrivateMixdownSpeedRespectsChildTempoChangesButNotParentClock()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"tone.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Private tempo")
		{
			RowCount = 3, ChannelCount = 1,
		};
		notes.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		notes.Grid.GetOrCreateCell(1, 0).Effects.Add(new SetTempoPatternEffect(250));
		notes.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent clock")
		{
			RowCount = 3, ChannelCount = 2,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(child, playbackSpeedMultiplier: 2.0, mixdown: true);
		parent.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(sample);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		plan.Source.Render(1, new float[1]);
		PlaybackVoice privateVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		PropertyInfo childSessionProperty = privateVoice.Sound.GetType().GetProperty(
			"Session", BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession childSession =
			(PlaybackSession)childSessionProperty.GetValue(privateVoice.Sound)!;
		Assert.That(childSession.BaselineTempo, Is.EqualTo(250.0));
		float[] pcm = new float[140];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[88], Is.Zero);
		Assert.That(pcm[89], Is.EqualTo(0.5f).Within(1e-5f),
			"Child's second-row Tempo change accelerates its third row.");
		Assert.That(pcm[118], Is.Zero);
		Assert.That(pcm[119], Is.EqualTo(0.5f).Within(1e-5f),
			"Private tempo must not retime the parent's next row.");
	}

	[Test]
	public void InstrumentSelectedPrivateSpeedTransformsChildClockNotPitch()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Ramp",
			"ramp.wav", RampWave()));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Child")
		{
			RowCount = 2, ChannelCount = 1,
		};
		notes.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		notes.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Selected");
		instrument.ToneSpecifications.Add(new ToneSpecification { SourceId = child });
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 2, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(instrumentId, playbackSpeedMultiplier: 2.0);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[65];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[1], Is.EqualTo(512f / 32768f).Within(1e-6f));
		Assert.That(pcm[61], Is.EqualTo(512f / 32768f).Within(1e-6f));
	}

	[Test]
	public void NestedPrivateMixdownSpeedFactorsComposeWithoutResampling()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Ramp",
			"ramp.wav", RampWave()));
		ObjectId leaf = document.AllocateObjectId();
		DataPatternDefinition inner = new(leaf, "Leaf")
		{
			RowCount = 2, ChannelCount = 1,
		};
		inner.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(inner);
		ObjectId middleId = document.AllocateObjectId();
		DataPatternDefinition middle = new(middleId, "Middle")
		{
			RowCount = 3, ChannelCount = 1,
		};
		middle.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(leaf, playbackSpeedMultiplier: 1.5, mixdown: true);
		document.Add(middle);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(middleId, playbackSpeedMultiplier: 2.0, mixdown: true);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		float[] pcm = new float[45];
		plan.Source.Render(10, pcm.AsSpan(0, 10));
		plan.Source.Render(35, pcm.AsSpan(10));
		Assert.That(pcm[39], Is.Zero);
		Assert.That(pcm[41], Is.EqualTo(512f / 32768f).Within(1e-6f),
			"Outer 2x and inner 1.5x should compose to a 3x leaf clock.");
	}

	[Test]
	public void PrivateMixdownSpeedSurvivesDeterministicNativeFrameRewind()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Ramp",
			"ramp.wav", RampWave()));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition notes = new(child, "Later")
		{
			RowCount = 2, ChannelCount = 1,
		};
		notes.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(notes);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(child, playbackSpeedMultiplier: 3.0, mixdown: true);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(document, root);
		plan.Source.Render(1, new float[1]);
		PlaybackVoice voice = plan.Session.GetChannelState(0).CurrentVoice!;
		ISourceFrameSeekableSound seekable = (ISourceFrameSeekableSound)voice.Sound;
		PropertyInfo sessionProperty = voice.Sound.GetType().GetProperty(
			"Session", BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession firstSession =
			(PlaybackSession)sessionProperty.GetValue(voice.Sound)!;
		seekable.SetSourceFrameOffset(voice.SoundState, 40);
		float[] forward = new float[1];
		plan.Source.Render(1, forward);
		Assert.That(forward[0], Is.EqualTo(512f / 32768f).Within(1e-6f),
			"A native source-frame seek must advance the accelerated child timeline.");
		seekable.SetSourceFrameOffset(voice.SoundState, 0);
		float[] backward = new float[1];
		plan.Source.Render(1, backward);
		PlaybackSession rebuilt =
			(PlaybackSession)sessionProperty.GetValue(voice.Sound)!;
		Assert.That(backward[0], Is.Zero);
		Assert.That(rebuilt, Is.Not.SameAs(firstSession));
		Assert.That(rebuilt.BaselineTempo, Is.EqualTo(375.0),
			"Reconstruction must retain the threefold tracker-clock rate.");
	}

	[Test]
	public void RepeatedNestedMixdownStartsCreateIndependentPrivateSources()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "sample.wav", Wave(8192)));
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Child")
		{
			RowCount = 1, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Parallel")
		{
			RowCount = 1, ChannelCount = 2,
		};
		for (int channel = 0; channel < 2; channel++)
		{
			PatternCell cell = parent.Grid.GetOrCreateCell(0, channel);
			cell.SourceId = childId;
			cell.Note = new StartPatternNote(mixdown: true);
		}
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		float[] output = new float[2];
		plan.Source.Render(2, output);
		Assert.That(output, Is.All.EqualTo(0.5f).Within(1e-5f));
	}

	[Test]
	public void RecursiveTwoLevelMixdownUsesNestedPrivateClocks()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "test.wav", Wave(16384)));
		ObjectId scriptId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(scriptId, "Script")
		{
			RowCount = 1, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId intermediateId = document.AllocateObjectId();
		DataPatternDefinition intermediate = new(intermediateId, "Middle")
		{
			RowCount = 1, ChannelCount = 1,
		};
		intermediate.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(scriptId, mixdown: true);
		document.Add(intermediate);
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Root")
		{
			RowCount = 1, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(intermediateId, mixdown: true);
		document.Add(root);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, rootId);
		float[] actual = new float[4];
		plan.Source.Render(4, actual);
		Assert.That(actual, Is.All.EqualTo(0.5f).Within(1e-5f));
	}

	[Test]
	public void RecursiveMixdownPreservesNativeStereoSpeakerFeedsAcrossHorizons()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "Stereo", "stereo.wav", StereoWave()));
		ObjectId scriptId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(scriptId, "Child")
		{
			RowCount = 1, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Mixdown")
		{
			RowCount = 1, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(scriptId, mixdown: true);
		document.Add(parent);
		RenderConfiguration stereo = RenderConfiguration.Stereo(sampleRate: 1000);
		PreparedIncrementalPlaybackFactory factory = new(stereo);
		using PreparedIncrementalPlaybackPlan direct =
			factory.Create(document, scriptId);
		using PreparedIncrementalPlaybackPlan nested =
			factory.Create(document, parentId);

		float[] directPcm = new float[16];
		float[] mixedPcm = new float[16];
		direct.Source.Render(3, directPcm.AsSpan(0, 6));
		nested.Source.Render(3, mixedPcm.AsSpan(0, 6));

		direct.Source.Render(5, directPcm.AsSpan(6, 10));
		nested.Source.Render(5, mixedPcm.AsSpan(6, 10));
		for (int i = 0; i < directPcm.Length; i++)
			Assert.That(mixedPcm[i],
				Is.EqualTo(directPcm[i]).Within(1e-6f),
				$"Speaker sample {i} should match native direct rendering.");
		Assert.That(directPcm[0], Is.Not.EqualTo(directPcm[1]));
	}

	[Test]
	public void RecursiveMixdownSourceCycleFailsBeforeAudioRendering()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		DataPatternDefinition root = new(id, "Cycle")
		{
			RowCount = 1, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(id, mixdown: true);
		document.Add(root);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, id);
		Assert.That(() => plan.Source.Render(20, new float[20]),
			Throws.InvalidOperationException.With.Message.Contains("cycle"));
	}

	[Test]
	public void ParentNoteOffDoesNotTerminatePrivatePcmInput()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "Loop", "memory.wav", Wave(16384));
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(sample);
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Long child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Off parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(childId, mixdown: true);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteOff();
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		float[] prefix = new float[1];
		plan.Source.Render(1, prefix);
		Assert.That(prefix[0], Is.GreaterThan(0));
		object mixdown = plan.Session.GetChannelState(0).CurrentSound!;
		PropertyInfo sessionField = mixdown.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession childSession =
			(PlaybackSession)sessionField.GetValue(mixdown)!;
		Assert.That(childSession.InputEnded, Is.False,
			"The live private input must not be released before the parent Off frame.");
		Assert.That(childSession.NextFrame, Is.EqualTo(1L),
			"A one-frame parent render must advance its child by one frame.");
		float[] remaining = new float[120];
		plan.Source.Render(remaining.Length, remaining);
		Assert.That(childSession.InputEnded, Is.False,
			"Parent Off has no meaning to a PCM Pattern source.");
		Assert.That(childSession.NextFrame, Is.EqualTo(121L));
		Assert.That(remaining[^1], Is.EqualTo(.5f).Within(1e-6));
	}

	[Test]
	public void ContinueNewNoteActionPreservesPrivateMixdownAfterReplacement()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "Loop", "memory.wav", Wave(16384));
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(sample);
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Continued child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Continue parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		PatternCell first = parent.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(childId, mixdown: true);
		first.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(sampleId);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		float[] pcm = new float[150];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[110], Is.EqualTo(0.5f).Within(1e-5f));
		Assert.That(pcm[120], Is.EqualTo(1f).Within(1e-5f));
		Assert.That(pcm[140], Is.EqualTo(1f).Within(1e-5f),
			"Continued private mixdown and replacement sample must both stay audible.");
	}

	[Test]
	public void PastNoteCutTerminatesOnlyTheDisplacedMixdown()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "Loop", "memory.wav", Wave(16384));
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(sample);
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Long child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "NNA and past cut")
		{
			RowCount = 4, ChannelCount = 1,
		};
		PatternCell start = parent.Grid.GetOrCreateCell(0, 0);
		start.Note = new StartPatternNote(childId, mixdown: true);
		start.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(sampleId);
		parent.Grid.GetOrCreateCell(2, 0).Effects.Add(
			new TrackerPastNoteActionPatternEffect(TrackerPastNoteAction.Cut));
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		float[] pcm = new float[300];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[200], Is.EqualTo(1f).Within(1e-5f));
		Assert.That(pcm[280], Is.EqualTo(0.5f).Within(1e-5f));
	}

	[Test]
	public void NnaNoteOffDoesNotReleaseDirectPrivatePcm()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "Loop", "memory.wav", Wave(16384));
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(sample);
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Long child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "NNA off")
		{
			RowCount = 3, ChannelCount = 1,
		};
		PatternCell start = parent.Grid.GetOrCreateCell(0, 0);
		start.Note = new StartPatternNote(childId, mixdown: true);
		start.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Off));
		parent.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(sampleId);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		float[] output = new float[130];
		plan.Source.Render(output.Length, output);
		Assert.That(output[110], Is.EqualTo(0.5f).Within(1e-5f));
		Assert.That(output[125], Is.EqualTo(1f).Within(1e-5f));
		// The displaced direct mixdown continues naturally; Off has
		// no source-internal meaning.
		Assert.That(plan.Session.VirtualVoices
			.Where(voice => voice.Sound.GetType().Name == "PreparedRecursiveMixdownSound")
			.All(voice => voice.SoundState.NoteOffTime.HasValue), Is.True);
	}

	[Test]
	public void NnaFadeDoesNotRequestFadeOnPrivateChildVoices()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "Loop", "memory.wav", Wave(16384));
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(sample);
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Long child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "NNA fade")
		{
			RowCount = 3, ChannelCount = 1,
		};
		PatternCell first = parent.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(childId, mixdown: true);
		first.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Fade));
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sampleId);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		plan.Source.Render(121, new float[121]);
		object privateSound = plan.Session.VirtualVoices
			.Single(voice => voice.Sound.GetType().Name == "PreparedRecursiveMixdownSound")
			.Sound;
		PropertyInfo privateSession = privateSound.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession childSession =
			(PlaybackSession)privateSession.GetValue(privateSound)!;
		Assert.That(childSession.GetChannelState(0).CurrentVoice?
			.IsNoteFadeRequested, Is.False);
		Assert.That(childSession.InputEnded, Is.False);
	}

	[Test]
	public void ParentNoteCutEndsPrivateMixdownAtExactOutputFrame()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		SampleDefinition sample = SampleDefinition.CreateImported(
			sampleId, "Loop", "memory.wav", Wave(16384));
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(sample);
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Long child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Cut parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(childId, mixdown: true);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, parentId);
		plan.Source.Render(1, new float[1]);
		var voice = plan.Session.GetChannelState(0).CurrentVoice!;
		plan.Source.Render(120, new float[120]);
		long? privateEnd = voice.Sound.GetEndFrameExclusive(
			new RenderContext(Mono(1000)), voice.SoundState);
		Assert.That(privateEnd, Is.EqualTo(120L),
			"Parent Cut must stop future child PCM generation, not only mute its parent voice.");
	}

	[Test]
	public void ParentRenderAdvancesNestedChildByExactlyRequestedFrames()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "memory.wav", Wave(16384)));
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(childId, mixdown: true);
		document.Add(root);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, rootId);
		float[] first = new float[1];
		plan.Source.Render(1, first);
		object sound = plan.Session.GetChannelState(0).CurrentSound!;
		PropertyInfo sessionField = sound.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession childSession = (PlaybackSession)sessionField.GetValue(sound)!;
		Assert.That(childSession.NextFrame, Is.EqualTo(1L),
			"Child PlaybackSession must render only the frame requested by its parent.");
		Assert.That(sound.GetType().GetField("_blocks",
			BindingFlags.NonPublic | BindingFlags.Instance), Is.Null,
			"Pre-rendered PCM chunk storage must be removed.");
		Assert.That(first[0], Is.EqualTo(0.5f).Within(1e-5f));
		float[] next = new float[3];
		plan.Source.Render(3, next);
		Assert.That(childSession.NextFrame, Is.EqualTo(4L));
	}

	[Test]
	public void PrivateMixdownForwardSeekAdvancesLiveRendererWithoutPcmHistory()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "Ramp", "memory.wav", RampWave()));
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Child")
		{
			RowCount = 4, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Parent")
		{
			RowCount = 4, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(childId, mixdown: true);
		document.Add(root);
		PreparedIncrementalPlaybackFactory factory = new(Mono(1000));
		using PreparedIncrementalPlaybackPlan nested = factory.Create(document, rootId);
		using PreparedIncrementalPlaybackPlan direct = factory.Create(document, childId);

		float[] reference = new float[12];
		direct.Source.Render(reference.Length, reference);
		nested.Source.Render(1, new float[1]);
		PlaybackVoice voice = nested.Session.GetChannelState(0).CurrentVoice!;
		((ISourceFrameSeekableSound)voice.Sound).SetSourceFrameOffset(
			voice.SoundState, 10);
		float[] sought = new float[1];
		nested.Source.Render(1, sought);
		Assert.That(sought[0], Is.EqualTo(reference[11]).Within(1e-6f));
		PropertyInfo sessionField = voice.Sound.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession child = (PlaybackSession)sessionField.GetValue(voice.Sound)!;
		Assert.That(child.NextFrame, Is.EqualTo(12L),
			"Forward seek must advance the actual child renderer, discarding samples.");

		((ISourceFrameSeekableSound)voice.Sound).SetSourceFrameOffset(
			voice.SoundState, 0);
		float[] rewound = new float[1];
		nested.Source.Render(1, rewound);
		Assert.That(rewound[0], Is.EqualTo(reference[2]).Within(1e-6f),
			"Backward source-frame offset must replay the child state rather than PCM history.");
		PlaybackSession reconstructed = (PlaybackSession)sessionField.GetValue(voice.Sound)!;
		Assert.That(reconstructed, Is.Not.SameAs(child),
			"A backward seek must replace the live child playback session.");
		Assert.That(reconstructed.NextFrame, Is.EqualTo(3L));
	}

	[Test]
	public void PrivateMixdownRetriggerReconstructsChildPlaybackState()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "memory.wav", Wave(16384)));
		ObjectId childId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(childId, "Child")
		{
			RowCount = 4, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Parent")
		{
			RowCount = 4, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(childId, mixdown: true);
		document.Add(root);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, rootId);
		float[] before = new float[3];
		plan.Source.Render(3, before);
		Assert.That(before[0], Is.EqualTo(0.5f).Within(1e-6f));
		PlaybackVoice voice = plan.Session.GetChannelState(0).CurrentVoice!;
		PropertyInfo sessionField = voice.Sound.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession original = (PlaybackSession)sessionField.GetValue(voice.Sound)!;
		Assert.That(original.NextFrame, Is.EqualTo(3L));
		plan.Session.ApplyLiveEvent(ChannelTarget.Physical(0),
			[new RetriggerCurrentVoiceCommand(0)]);
		float[] after = new float[3];
		plan.Source.Render(3, after);
		PlaybackSession replayed = (PlaybackSession)sessionField.GetValue(voice.Sound)!;
		Assert.That(replayed, Is.Not.SameAs(original));
		Assert.That(replayed.NextFrame, Is.EqualTo(3L),
			"Retrigger must restart the private renderer at frame zero.");
		Assert.That(replayed.GetChannelState(0).CurrentVoice?.StartFrame,
			Is.EqualTo(0L), "The child source's initial event must be replayed.");
		Assert.That(after[0], Is.GreaterThan(before[0]),
			"Normal parent retrigger anti-click PCM should overlap the restarted child.");
	}

	[Test]
	public void RewindingOuterMixdownRecursivelyReconstructsGrandchildPlayback()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(
			sampleId, "PCM", "test.wav", Wave(16384)));
		ObjectId leafId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(leafId, "Leaf")
		{
			RowCount = 2, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sampleId.Value}));",
		});
		ObjectId middleId = document.AllocateObjectId();
		DataPatternDefinition middle = new(middleId, "Middle")
		{
			RowCount = 2, ChannelCount = 1,
		};
		middle.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(leafId, mixdown: true);
		document.Add(middle);
		ObjectId rootId = document.AllocateObjectId();
		DataPatternDefinition root = new(rootId, "Root")
		{
			RowCount = 2, ChannelCount = 1,
		};
		root.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(middleId, mixdown: true);
		document.Add(root);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, rootId);
		plan.Source.Render(1, new float[1]);
		PlaybackVoice outer = plan.Session.GetChannelState(0).CurrentVoice!;
		ISourceFrameSeekableSound seekable = (ISourceFrameSeekableSound)outer.Sound;
		PropertyInfo sessionField = outer.Sound.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession oldMiddle = (PlaybackSession)sessionField.GetValue(outer.Sound)!;
		PlaybackVoice inner = oldMiddle.GetChannelState(0).CurrentVoice!;
		PlaybackSession oldLeaf = (PlaybackSession)sessionField.GetValue(inner.Sound)!;
		seekable.SetSourceFrameOffset(outer.SoundState, 15);
		plan.Source.Render(1, new float[1]);
		Assert.That(oldMiddle.NextFrame, Is.EqualTo(17L));
		Assert.That(oldLeaf.NextFrame, Is.EqualTo(17L));
		seekable.SetSourceFrameOffset(outer.SoundState, 0);
		float[] again = new float[1];
		plan.Source.Render(1, again);
		Assert.That(again[0], Is.EqualTo(0.5f).Within(1e-6f));
		PlaybackSession newMiddle = (PlaybackSession)sessionField.GetValue(outer.Sound)!;
		PlaybackVoice newInner = newMiddle.GetChannelState(0).CurrentVoice!;
		PlaybackSession newLeaf = (PlaybackSession)sessionField.GetValue(newInner.Sound)!;
		Assert.That(newMiddle, Is.Not.SameAs(oldMiddle));
		Assert.That(newLeaf, Is.Not.SameAs(oldLeaf));
		Assert.That(newMiddle.NextFrame, Is.EqualTo(3L));
		Assert.That(newLeaf.NextFrame, Is.EqualTo(3L));
	}

	[Test]
	public void InstrumentToneRunsScriptedPatternAndPreservesToneVolumeEnvelope()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"sample.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(child, "Child")
		{
			RowCount = 3, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value}));",
		});
		ObjectId envelopeId = document.AllocateObjectId();
		document.Add(QuarterEnvelope(envelopeId));
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Instrument");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = child,
			VolumeEnvelopeId = envelopeId,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition pattern = new(root, "Root")
		{
			RowCount = 1, ChannelCount = 1,
		};
		pattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(instrumentId);
		document.Add(pattern);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] output = new float[3];
		plan.Source.Render(output.Length, output);
		Assert.That(output, Is.All.EqualTo(0.125f).Within(1e-6f));
		Assert.That(plan.Session.GetChannelState(0).CurrentVoice!.Sound
			.GetType().Name, Is.EqualTo("PreparedRecursiveMixdownSound"));
	}

	[Test]
	public void NestedInstrumentsCanSelectSequenceAndInheritEnvelopeChain()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"sample.wav", Wave(16384)));
		ObjectId leaf = document.AllocateObjectId();
		DataPatternDefinition leafPattern = new(leaf, "Leaf")
		{
			RowCount = 2, ChannelCount = 1,
		};
		leafPattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		document.Add(leafPattern);
		ObjectId child = document.AllocateObjectId();
		DataSequenceDefinition sequence = new(child, "Child Sequence");
		sequence.Entries.Add(new SequenceEntry(leaf));
		document.Add(sequence);
		ObjectId quarter = document.AllocateObjectId();
		document.Add(QuarterEnvelope(quarter));
		ObjectId inner = document.AllocateObjectId();
		InstrumentDefinition innerInstrument = new(inner, "Inner");
		innerInstrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = child, VolumeEnvelopeId = quarter,
		});
		innerInstrument.ToneTable.Add(0);
		document.Add(innerInstrument);
		ObjectId outer = document.AllocateObjectId();
		InstrumentDefinition outerInstrument = new(outer, "Outer");
		outerInstrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = inner,
		});
		outerInstrument.ToneTable.Add(0);
		document.Add(outerInstrument);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition rootPattern = new(root, "Root")
		{
			RowCount = 1, ChannelCount = 1,
		};
		rootPattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(outer);
		document.Add(rootPattern);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] output = new float[2];
		plan.Source.Render(output.Length, output);
		Assert.That(output, Is.All.EqualTo(0.125f).Within(1e-6f));
	}

	[Test]
	public void DirectToneDoesNotAllocateRecursiveVoiceForUnselectedPatternTone()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"sample.wav", Wave(16384)));
		ObjectId unusedPattern = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(unusedPattern, "Unused")
		{
			RowCount = 1, ChannelCount = 1,
		});
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Mixed tones");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sample,
		});
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = unusedPattern,
		});
		instrument.ToneTable.Add(0); // Default pitch selects ordinary sample.
		instrument.ToneTable.Add(1);
		document.Add(instrument);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition pattern = new(root, "Parent")
		{
			RowCount = 1, ChannelCount = 1,
		};
		pattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(instrumentId);
		document.Add(pattern);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] output = new float[1];
		plan.Source.Render(1, output);
		Assert.That(output[0], Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(plan.Session.GetChannelState(0).CurrentVoice!.Sound
			.GetType().Name, Is.EqualTo("SampleSound"),
			"Only selected recursive tone paths need invocation-unique sounds.");
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FlattenedInstigatorOffRespectsPrivatePcmBoundary(
		bool instrumentSelected)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		SampleDefinition looping = SampleDefinition.CreateImported(
			sample, "Sustain", "sustain.wav", Wave(16384));
		looping.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(looping);

		ObjectId privatePatternId = document.AllocateObjectId();
		DataPatternDefinition privatePattern = new(privatePatternId, "Private notes")
		{
			RowCount = 4, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		privatePattern.Grid.GetOrCreateCell(2, 0).Note =
			new StartPatternNote(sample);
		document.Add(privatePattern);
		ObjectId privateSequenceId = document.AllocateObjectId();
		DataSequenceDefinition privateSequence = new(privateSequenceId, "Private sequence");
		privateSequence.Entries.Add(new SequenceEntry(privatePatternId));
		document.Add(privateSequence);

		ObjectId selectedSource = privateSequenceId;
		if (instrumentSelected)
		{
			ObjectId innerId = document.AllocateObjectId();
			InstrumentDefinition inner = new(innerId, "Inner Instrument");
			inner.ToneSpecifications.Add(new ToneSpecification
			{
				SourceId = privateSequenceId,
			});
			inner.ToneTable.Add(0);
			document.Add(inner);
			ObjectId outerId = document.AllocateObjectId();
			InstrumentDefinition outer = new(outerId, "Outer Instrument");
			outer.ToneSpecifications.Add(new ToneSpecification
			{
				SourceId = innerId,
			});
			outer.ToneTable.Add(0);
			document.Add(outer);
			selectedSource = outerId;
		}

		ObjectId flattenedId = document.AllocateObjectId();
		DataPatternDefinition flattened = new(flattenedId, "Flattened")
		{
			RowCount = 4, ChannelCount = 2,
		};
		flattened.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(selectedSource, mixdown: !instrumentSelected);
		document.Add(flattened);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Root")
		{
			RowCount = 4, ChannelCount = 2,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(flattenedId);
		// Unrelated voice shares the physical host index (1) but has
		// independent root ownership, and must not be released.
		parent.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(sample);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteOff();
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] intro = new float[1];
		plan.Source.Render(1, intro);
		Assert.That(intro[0], Is.EqualTo(1f).Within(1e-6f));
		PlaybackVoice privateVoice =
			plan.Session.GetChannelState(1, 1).CurrentVoice!;
		Assert.That(privateVoice.Sound.GetType().Name,
			Is.EqualTo("PreparedRecursiveMixdownSound"));
		PropertyInfo childSessionProperty = privateVoice.Sound.GetType()
			.GetProperty("Session", BindingFlags.Instance | BindingFlags.Public)!;
		PlaybackSession childSession =
			(PlaybackSession)childSessionProperty.GetValue(privateVoice.Sound)!;
		Assert.That(childSession.InputEnded, Is.False);

		float[] beforeOff = new float[119];
		plan.Source.Render(beforeOff.Length, beforeOff);
		Assert.That(childSession.InputEnded, Is.False);
		float[] afterOff = new float[70];
		plan.Source.Render(afterOff.Length, afterOff);
		Assert.That(childSession.InputEnded, Is.False,
			"Flattened Off reaches the private PCM voice, not its child session.");
		Assert.That(afterOff[40], Is.EqualTo(instrumentSelected ? .8f : 1f).Within(1e-5f),
			"The unrelated host continues; only the outer Instrument fades.");
	}

	[Test]
	public void IndirectPrivateVirtualPastNoteOffFadesOuterVoiceOnly()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		SampleDefinition looping = SampleDefinition.CreateImported(
			sample, "Loop", "loop.wav", Wave(16384));
		looping.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(looping);
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition privatePattern = new(child, "Private")
		{
			RowCount = 5, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		document.Add(privatePattern);
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Indirect");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = child,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		NoteScheduleBuilder schedule = new();
		schedule.Append(new NoteEvent(
			Heresy.Core.Timing.MusicalTime.Zero,
			ChannelTarget.Virtual(7),
			[new StartNoteCommand(instrumentId),
				new SetCurrentVoiceDisplacementActionCommand(
					NoteDisplacementAction.Continue)]));
		schedule.Append(new NoteEvent(
			new Heresy.Core.Timing.MusicalTime(TimeSpan.Zero, 1),
			ChannelTarget.Virtual(7),
			[new StartNoteCommand(sample)]));
		schedule.Append(new NoteEvent(
			new Heresy.Core.Timing.MusicalTime(TimeSpan.Zero, 2),
			ChannelTarget.Virtual(7),
			[new ApplyPastNoteActionCommand(TrackerPastNoteAction.Off)]));

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.CreateAdHoc(SongDocumentSnapshot.Create(document),
					schedule.Freeze());
		float[] intro = new float[121];
		plan.Source.Render(intro.Length, intro);
		Assert.That(intro[110], Is.EqualTo(0.5f).Within(1e-5f));
		Assert.That(intro[120], Is.EqualTo(1f).Within(1e-5f));
		PlaybackVoice previous = plan.Session.VirtualVoices.Single();
		Assert.That(previous.Sound.GetType().Name,
			Is.EqualTo("PreparedRecursiveMixdownSound"));
		PropertyInfo sessionProperty = previous.Sound.GetType()
			.GetProperty("Session", BindingFlags.Instance | BindingFlags.Public)!;
		PlaybackSession privateSession =
			(PlaybackSession)sessionProperty.GetValue(previous.Sound)!;
		Assert.That(privateSession.InputEnded, Is.False);

		float[] after = new float[140];
		plan.Source.Render(after.Length, after);
		Assert.That(privateSession.InputEnded, Is.False,
			"Virtual S71 acts on the displaced outer Instrument only.");
		Assert.That(after[130], Is.EqualTo(.945f).Within(1e-5f),
			"The newer virtual note remains at .5 while the old fades.");
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FlattenedInstigatorCutOrFadeControlsNestedInstrumentMixdownAtBoundary(
		bool fade)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		SampleDefinition looping = SampleDefinition.CreateImported(sample,
			"Loop", "loop.wav", Wave(16384));
		looping.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(looping);
		ObjectId privateId = document.AllocateObjectId();
		DataPatternDefinition privatePattern = new(privateId, "Nested notes")
		{
			RowCount = 4, ChannelCount = 1,
		};
		privatePattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		privatePattern.Grid.GetOrCreateCell(2, 0).Note =
			new StartPatternNote(sample);
		document.Add(privatePattern);
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Recursive tone");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = privateId,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId flattenedId = document.AllocateObjectId();
		DataPatternDefinition flattened = new(flattenedId, "Flattened")
		{
			RowCount = 4, ChannelCount = 2,
		};
		flattened.Grid.GetOrCreateCell(0, 1).Note =
			new StartPatternNote(instrumentId);
		document.Add(flattened);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 4, ChannelCount = 1,
		};
		PatternCell instigator = parent.Grid.GetOrCreateCell(0, 0);
		instigator.Note = new StartPatternNote(flattenedId);
		if (fade)
		{
			instigator.Effects.Add(new TrackerNewNoteActionPatternEffect(
				NoteDisplacementAction.Fade));
			parent.Grid.GetOrCreateCell(1, 0).Note =
				new StartPatternNote(sample);
		}
		else
			parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		plan.Source.Render(1, new float[1]);
		PlaybackVoice privateVoice =
			plan.Session.GetChannelState(1, 1).CurrentVoice!;
		PropertyInfo sessionProperty = privateVoice.Sound.GetType()
			.GetProperty("Session", BindingFlags.Instance | BindingFlags.Public)!;
		PlaybackSession childSession =
			(PlaybackSession)sessionProperty.GetValue(privateVoice.Sound)!;
		plan.Source.Render(120, new float[120]);
		if (fade)
		{
			Assert.That(childSession.GetChannelState(0).CurrentVoice?
				.IsNoteFadeRequested, Is.False,
				"S76 attenuates the Instrument voice, not the private child.");
			// The PCM source is still generating its own events.
			object privatePlayback = privateVoice.Sound.GetType().GetField(
				"_playback", BindingFlags.NonPublic | BindingFlags.Instance)!
				.GetValue(privateVoice.Sound)!;
			var stream = (PreparedIncrementalAudioSource)privatePlayback
				.GetType().GetProperty("Source")!.GetValue(privatePlayback)!;
			Assert.That(stream.IsComplete, Is.False,
				"An outer Fade must not stop the private producer.");
			Assert.That(childSession.InputEnded, Is.False,
				"Fade must not impose Note Off or Cut on the already fading voices.");
		}
		else
		{
			long? end = privateVoice.Sound.GetEndFrameExclusive(
				new RenderContext(Mono(1000)), privateVoice.SoundState);
			Assert.That(end, Is.EqualTo(120L),
				"The nested private sound must end at the exact source Cut frame.");
			float[] tail = new float[65];
			plan.Source.Render(tail.Length, tail);
			Assert.That(tail[64], Is.Zero.Within(1e-5f));
		}
	}

	[Test]
	public void ParentCutPropagatesIntoInstrumentSelectedRecursiveChild()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		SampleDefinition looping = SampleDefinition.CreateImported(
			sample, "Loop", "loop.wav", Wave(16384));
		looping.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		document.Add(looping);
		ObjectId child = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(child, "Child")
		{
			RowCount = 8, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value}));",
		});
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Recursive");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = child,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(instrumentId);
		parent.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		plan.Source.Render(1, new float[1]);
		PlaybackVoice voice = plan.Session.GetChannelState(0).CurrentVoice!;
		Assert.That(voice.Sound.GetType().Name,
			Is.EqualTo("PreparedRecursiveMixdownSound"));
		plan.Source.Render(120, new float[120]);
		long? exclusiveEnd = voice.Sound.GetEndFrameExclusive(
			new RenderContext(Mono(1000)), voice.SoundState);
		Assert.That(exclusiveEnd, Is.EqualTo(120L));
	}

	[Test]
	public void IndirectInstrumentCyclesAreRejectedBeforeRecursiveNoteRendering()
	{
		SongDocument document = new();
		ObjectId first = document.AllocateObjectId();
		ObjectId second = document.AllocateObjectId();
		InstrumentDefinition a = new(first, "A");
		a.ToneSpecifications.Add(new ToneSpecification { SourceId = second });
		a.ToneTable.Add(0);
		document.Add(a);
		InstrumentDefinition b = new(second, "B");
		b.ToneSpecifications.Add(new ToneSpecification { SourceId = first });
		b.ToneTable.Add(0);
		document.Add(b);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition pattern = new(root, "Root")
		{
			RowCount = 1, ChannelCount = 1,
		};
		pattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(first);
		document.Add(pattern);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		Assert.That(() => plan.Source.Render(1, new float[1]),
			Throws.InvalidOperationException.With.Message.Contains("cycle"));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RetiredRecursiveVoicesDoNotAccumulateInInfiniteStylePlayback(
		bool instrumentSelected)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "PCM",
			"sample.wav", Wave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition childPattern = new(child, "Short child")
		{
			RowCount = 1, ChannelCount = 1,
		};
		childPattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		document.Add(childPattern);

		ObjectId selected = child;
		if (instrumentSelected)
		{
			selected = document.AllocateObjectId();
			InstrumentDefinition instrument = new(selected, "Recursive tone");
			instrument.ToneSpecifications.Add(new ToneSpecification
			{
				SourceId = child,
			});
			instrument.ToneTable.Add(0);
			document.Add(instrument);
		}

		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Repeated source")
		{
			RowCount = 49, ChannelCount = 1,
		};
		for (int row = 0; row < 48; row++)
			parent.Grid.GetOrCreateCell(row, 0).Note =
				new StartPatternNote(selected, mixdown: !instrumentSelected);
		// Terminate the last live voice explicitly, rather than assuming an
		// otherwise unbounded child is safe to evict after an elapsed timeout.
		parent.Grid.GetOrCreateCell(48, 0).Note = new PatternNoteCut();
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		for (int row = 0; row < 48; row++)
		{
			plan.Source.Render(120, new float[120]);
			Assert.That(PreparedRegistrationCount(plan), Is.LessThanOrEqualTo(2),
				$"Retired voices accumulated by row {row}.");
		}
		plan.Source.Render(400, new float[400]);
		Assert.That(PreparedRegistrationCount(plan), Is.Zero,
			"Finite recursive voices must release their transient IDs after finishing.");
	}

	private static int PreparedRegistrationCount(PreparedIncrementalPlaybackPlan plan)
	{
		FieldInfo resolverField = typeof(PlaybackSession).GetField(
			"_soundResolver", BindingFlags.NonPublic | BindingFlags.Instance)!;
		object resolver = resolverField.GetValue(plan.Session)!;
		FieldInfo registrationsField = resolver.GetType().GetField(
			"_preparedMixdowns", BindingFlags.NonPublic | BindingFlags.Instance)!;
		object registrations = registrationsField.GetValue(resolver)!;
		return (int)registrations.GetType().GetProperty("Count")!
			.GetValue(registrations)!;
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RecursivePatternPitchTransposesChildNotesWithoutChangingTheirTiming(bool mixdown)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Ramp",
			"ramp.wav", RampWave()));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition childPattern = new(child, "Notes")
		{
			RowCount = 2, ChannelCount = 1,
		};
		childPattern.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sample);
		document.Add(childPattern);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 3, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(child, pitchMultiplier: 2.0, mixdown: mixdown);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] first = new float[3];
		float[] remaining = new float[5];
		plan.Source.Render(first.Length, first);
		plan.Source.Render(remaining.Length, remaining);
		float[] pcm = [.. first, .. remaining];
		for (int frame = 0; frame < pcm.Length; frame++)
			Assert.That(pcm[frame],
				Is.EqualTo(frame * 2 * 512f / 32768f).Within(1e-6f),
				$"Pitch transposition must sample child source at twice its normal frequency (frame {frame}).");
		Assert.That(plan.Session.NextFrame, Is.EqualTo(8L));
	}

	[Test]
	public void InstrumentSelectedRecursivePatternComposesTonePitchWithNotePitch()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample, "Ramp",
			"ramp.wav", RampWave()));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition childPattern = new(child, "Child")
		{
			RowCount = 2, ChannelCount = 1,
		};
		childPattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(childPattern);
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Selected");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = child,
			PitchMultiplier = 2.0,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 2, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(instrumentId);
		document.Add(parent);

		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[6];
		plan.Source.Render(pcm.Length, pcm);
		for (int frame = 0; frame < pcm.Length; frame++)
			Assert.That(pcm[frame],
				Is.EqualTo(frame * 2 * 512f / 32768f).Within(1e-6f));
	}

	[Test]
	public void FlattenedRecursivePlaybackSpeedSupportsEmptyChild()
	{
		SongDocument document = new();
		ObjectId child = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(child, "Child")
		{
			RowCount = 1, ChannelCount = 1,
		});
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
		{
			RowCount = 1, ChannelCount = 1,
		};
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(child, playbackSpeedMultiplier: 2.0, mixdown: false);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		Assert.DoesNotThrow(() => plan.Source.Render(1, new float[1]),
			"A transformed empty child must be schedulable without special cases.");
	}

	[Test]
	public void RequiresRootAndRejectsInvalidRoslynDuringPreparation()
	{
		SongDocument document = new();
		PreparedIncrementalPlaybackFactory factory = new(Mono(1000));
		Assert.Throws<InvalidOperationException>(() => factory.Create(document));
		ObjectId badId = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(badId, "Unsafe")
		{
			Source = "System.IO.File.ReadAllText(\"nope\");",
		});
		Assert.Throws<NotSupportedException>(() => factory.Create(
			SongDocumentSnapshot.Create(document), badId));
	}

    [TestCase("THEN OFF")]
    [TestCase("THEN CUT")]
    public void FlattenedCompletionCancelsConfirmedPrefetchedFutureChildAndPreservesTails(
        string suffix)
    {
        (SongDocument song, ObjectId root, ObjectId laterSource) =
            CreateFlattenedCompletionPrefetchFixture(suffix, laterChild: true);
        PreparedIncrementalPlaybackFactory factory = new(Mono(1000));
        using PreparedIncrementalPlaybackPlan uninterrupted =
            factory.Create(song, root);
        using PreparedIncrementalPlaybackPlan partitioned =
            factory.Create(song, root);
        const int frames = 320;
        float[] full = new float[frames], chunks = new float[frames];
        uninterrupted.Source.Render(frames, full);

        // Begin both child and unrelated sibling. Then look ahead *before*
        // completion, exactly as the production single-event producer does.
        partitioned.Source.Render(1, chunks.AsSpan(0, 1));
        Assert.That(partitioned.Source.NextFrame, Is.EqualTo(1));
        MethodInfo prime = typeof(PreparedIncrementalAudioSource).GetMethod(
            "FindNextEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;
        FieldInfo pendingField = typeof(PreparedIncrementalAudioSource).GetField(
            "_pendingEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;
        prime.Invoke(partitioned.Source, [500L]);
        object pending = pendingField.GetValue(partitioned.Source)
            ?? throw new AssertionException(
                "A future child event must actually be prefetched before completion.");
        Type pendingType = pending.GetType();
        long frame = (long)pendingType.GetProperty("Frame")!.GetValue(pending)!;
        long cursor = (long)pendingType.GetProperty("Owner")!.GetValue(pending)!;
        NoteEvent note = (NoteEvent)pendingType.GetProperty("Note")!
            .GetValue(pending)!;
        Assert.Multiple(() =>
        {
            Assert.That(frame, Is.EqualTo(240L),
                "row two's event must be prefetched 199 frames after completion");
            Assert.That(cursor, Is.GreaterThan(0L),
                "the pending event must retain the actual child Pattern cursor");
            Assert.That(note.Commands.OfType<StartNoteCommand>()
                .Any(command => command.SourceId == laterSource), Is.True,
                "the pending event must be the *later child note*, not an unrelated step");
            Assert.That(note.Target.Kind, Is.EqualTo(ChannelTargetKind.Physical));
        });

        // This block crosses the exact exclusive completion frame 41.
        // The callback must remove the existing pending child event by its
        // *cursor* identity, without affecting an unrelated sibling voice.
        partitioned.Source.Render(41, chunks.AsSpan(1, 41));
        Assert.That(partitioned.Source.NextFrame, Is.EqualTo(42L));
        Assert.That(pendingField.GetValue(partitioned.Source), Is.Null,
            "the specific already-prefetched event must be invalidated at completion");
        int written = 42;
        int[] sizes = [1, 13, 3, 59, 2, 7, 31];
        for (int block = 0; written < frames; block++)
        {
            int count = Math.Min(sizes[block % sizes.Length], frames - written);
            partitioned.Source.Render(count, chunks.AsSpan(written, count));
            written += count;
        }
        Assert.That(chunks, Is.EqualTo(full).Within(1e-6f),
            "a prefetched note cancelled by completion must be identical "
            + "for one large block and irregular, explicitly primed blocks");

        (SongDocument withoutLate, ObjectId noLateRoot, _) =
            CreateFlattenedCompletionPrefetchFixture(suffix, laterChild: false);
        using PreparedIncrementalPlaybackPlan noLate =
            factory.Create(withoutLate, noLateRoot);
        float[] expectedWithoutLate = new float[frames];
        noLate.Source.Render(frames, expectedWithoutLate);
        Assert.That(full, Is.EqualTo(expectedWithoutLate).Within(1e-6f),
            "the entire audible result must equal a song where that "
            + "prefetched child was never authored, not merely sound quiet at one frame");

        (SongDocument controlSong, ObjectId controlRoot, _) =
            CreateFlattenedCompletionPrefetchFixture("", laterChild: true);
        using PreparedIncrementalPlaybackPlan noCompletion =
            factory.Create(controlSong, controlRoot);
        float[] controlPcm = new float[frames];
        noCompletion.Source.Render(frames, controlPcm);
        Assert.Multiple(() =>
        {
            Assert.That(Math.Abs(controlPcm[270] - full[270]),
                Is.GreaterThan(0.2f),
                "without completion, the future child must actually start and be audible");
            Assert.That(Math.Abs(full[200]), Is.GreaterThan(0.01f),
                "the independent sibling must remain audible after this scope stops");
        });

        if (suffix == "THEN OFF")
        {
            (SongDocument cutSong, ObjectId cutRoot, _) =
                CreateFlattenedCompletionPrefetchFixture("THEN CUT",
                    laterChild: true);
            using PreparedIncrementalPlaybackPlan cut =
                factory.Create(cutSong, cutRoot);
            float[] cutPcm = new float[frames];
            cut.Source.Render(frames, cutPcm);
            Assert.That(Math.Abs(full[70]) - Math.Abs(cutPcm[70]),
                Is.GreaterThan(0.1f),
                "THEN OFF must retain the original instrument's audible "
                + "volume-envelope release tail, unlike THEN CUT");
            Assert.That(full[155], Is.EqualTo(expectedWithoutLate[155])
                .Within(1e-6f), "the old child's release tail must eventually end");
        }
    }

    private static (SongDocument Song, ObjectId Root, ObjectId LaterSource)
        CreateFlattenedCompletionPrefetchFixture(string suffix, bool laterChild)
    {
        SongDocument song = new();
        ObjectId completionId = song.AllocateObjectId();
        NodeEnvelopeDefinition completion = new(completionId, "Done");
        completion.ReplaceCurve([
            new EnvelopeNode(TimeSpan.Zero, 0.5),
            new EnvelopeNode(TimeSpan.FromMilliseconds(40), 0.5),
        ], 0, 0, EnvelopeSustainLoopMode.None);
        song.Add(completion);

        ObjectId releaseId = song.AllocateObjectId();
        NodeEnvelopeDefinition release = new(releaseId, "Release");
        release.ReplaceCurve([
            new EnvelopeNode(TimeSpan.Zero, 1.0),
            new EnvelopeNode(TimeSpan.FromMilliseconds(10), 1.0),
            new EnvelopeNode(TimeSpan.FromMilliseconds(95), 0.0),
        ], 1, 1, EnvelopeSustainLoopMode.Forward);
        song.Add(release);

        ObjectId filterId = song.AllocateObjectId();
        song.Add(new FilterDefinition(filterId, "Echo", [
            new FilterStageDefinition(1, "echo", FilterKind.CombFeedforward),
        ]));

        ObjectId heldSampleId = song.AllocateObjectId();
        SampleDefinition held = SampleDefinition.CreateImported(
            heldSampleId, "Sustained", "held.wav", LongWave(16384));
        held.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 512);
        song.Add(held);
        ObjectId instrumentId = song.AllocateObjectId();
        InstrumentDefinition instrument = new(instrumentId, "Release instrument");
        instrument.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = heldSampleId,
            VolumeEnvelopeId = releaseId,
        });
        instrument.ToneTable.Add(0);
        song.Add(instrument);

        ObjectId lateSampleId = song.AllocateObjectId();
        song.Add(SampleDefinition.CreateImported(lateSampleId,
            "Future child", "later.wav", LongWave(16384)));
        ObjectId siblingSampleId = song.AllocateObjectId();
        song.Add(SampleDefinition.CreateImported(siblingSampleId,
            "Independent", "sibling.wav", LongWave(4096)));

        ObjectId childId = song.AllocateObjectId();
        DataPatternDefinition child = new(childId, "Flattened child")
        {
            RowCount = 3, ChannelCount = 3,
        };
        child.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(instrumentId);
        if (laterChild)
            child.Grid.GetOrCreateCell(2, 2).Note =
                new StartPatternNote(lateSampleId);
        song.Add(child);

        ObjectId rootId = song.AllocateObjectId();
        DataPatternDefinition root = new(rootId, "Parent")
        {
            RowCount = 3, ChannelCount = 2,
        };
        PatternCell origin = root.Grid.GetOrCreateCell(0, 0);
        origin.Note = new StartPatternNote(childId);
        origin.Effects.Add(new SetNoteFilterPatternEffect(filterId));
        origin.Effects.Add(new SetNoteFilterAssignmentsPatternEffect(
            "echo.DelaySeconds = 0.002\necho.Mix = 0\necho.Feedforward = @\"Done\""
            + (suffix.Length == 0 ? "" : " " + suffix)));
        root.Grid.GetOrCreateCell(0, 1).Note =
            new StartPatternNote(siblingSampleId);
        song.Add(root);
        return (song, rootId, lateSampleId);
    }

	[TestCase(false)]
	[TestCase(true)]
	public void FlattenedInstigatorCutOrOffHaltsFutureNotesWithoutCuttingHost(
		bool release)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition nested = new(child, "Child")
			{ RowCount = 3, ChannelCount = 3 };
		nested.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		nested.Grid.GetOrCreateCell(2, 2).Note = new StartPatternNote(sample);
		document.Add(nested);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
			{ RowCount = 3, ChannelCount = 2 };
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child);
		parent.Grid.GetOrCreateCell(1, 0).Note =
			release ? new PatternNoteOff() : new PatternNoteCut();
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[300];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(pcm[110], Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(pcm[260], Is.Zero.Within(1e-5f),
			"The second child note must not start after either Cut or Off.");
		// This PCM-only sample ends immediately on Note Off. The Core
		// lifecycle test separately verifies that Off is emitted instead
		// of Cut, preserving release semantics for instruments with tails.
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SourceNnaContinueKeepsOldProducerWhileDefaultCutStopsIt(
		bool continueOld)
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition nested = new(child, "Child")
			{ RowCount = 3, ChannelCount = 3 };
		nested.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		nested.Grid.GetOrCreateCell(2, 2).Note = new StartPatternNote(sample);
		document.Add(nested);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
			{ RowCount = 3, ChannelCount = 2 };
		PatternCell start = parent.Grid.GetOrCreateCell(0, 0);
		start.Note = new StartPatternNote(child);
		if (continueOld)
			start.Effects.Add(new TrackerNewNoteActionPatternEffect(
				NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(1, 0).Note =
			new StartPatternNote(sample);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] pcm = new float[280];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(pcm[260],
			Is.EqualTo(continueOld ? 1.5f : 0.5f).Within(1e-5f),
			"Continue must preserve the old collection's future events as "
			+ "well as its currently playing voices.");
	}

	[Test]
	public void ExplicitCancellationCutsNestedPhysicalVoicesAtCurrentFrame()
	{
		SongDocument document = new();
		ObjectId sample = document.AllocateObjectId();
		document.Add(SampleDefinition.CreateImported(sample,
			"Sustain", "sustain.wav", LongWave(16384)));
		ObjectId child = document.AllocateObjectId();
		DataPatternDefinition nested = new(child, "Child")
			{ RowCount = 4, ChannelCount = 2 };
		nested.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(nested);
		ObjectId root = document.AllocateObjectId();
		DataPatternDefinition parent = new(root, "Parent")
			{ RowCount = 4, ChannelCount = 1 };
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child);
		document.Add(parent);
		using PreparedIncrementalPlaybackPlan plan =
			new PreparedIncrementalPlaybackFactory(Mono(1000))
				.Create(document, root);
		float[] intro = new float[10];
		plan.Source.Render(10, intro);
		Assert.That(intro[0], Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);
		float[] after = new float[60];
		plan.Source.Render(60, after);
		Assert.That(after[50], Is.Zero.Within(1e-6f),
			"Explicit subtree cancellation must not leave its physical-host voice sounding.");
		Assert.That(plan.SequencingContext.ScopedMemory.ActiveScopeCount, Is.Zero);
	}

	[TestCase(false, TrackerPastNoteAction.Cut)]
	[TestCase(true, TrackerPastNoteAction.Cut)]
	[TestCase(false, TrackerPastNoteAction.Off)]
	[TestCase(true, TrackerPastNoteAction.Off)]
	public void DeferredPastControlsFormerFlattenedLogicalNotesNotCurrentOrSibling(
		bool relaxed, TrackerPastNoteAction action)
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav",
			LongWave(16384, frames: 1200)));
		string prefix = relaxed ? "#order relaxed\n" : "";
		ObjectId shortChild = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(shortChild, "Finished producer")
		{
			RowCount = 1, ChannelCount = 2,
			Source = prefix + $"Note(0, 1, _O({sample.Value}));",
		});
		ObjectId privateChild = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(privateChild, "Private descendant")
		{
			RowCount = 6, ChannelCount = 2,
			Source = prefix + $"Note(0, 0, _O({sample.Value})); Note(3, 1, _O({sample.Value}));",
		});
		ObjectId activeChild = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(activeChild, "Continuing producer")
		{
			RowCount = 6, ChannelCount = 2, Source = prefix + $$"""
				Note(0, 0, _O({{sample.Value}}));
				using var nested = NoteVirtual(0, _O({{privateChild.Value}}));
				Displacement(0, 0, NoteDisplacementAction.Continue);
				Note(0.25, 0, _O({{sample.Value}}));
				Note(3, 1, _O({{sample.Value}}));
				""",
		});
		ObjectId root = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(root, "Logical Past")
		{
			RowCount = 6, ChannelCount = 2, Source = prefix + $$"""
				Note(0, 0, _O({{shortChild.Value}}));
				Note(0, 1, _O({{sample.Value}}));
				Displacement(0.5, 0, NoteDisplacementAction.Continue);
				Note(1, 0, _O({{activeChild.Value}}));
				Displacement(1.5, 0, NoteDisplacementAction.Continue);
				Past(1.75, 0, TrackerPastNoteAction.{{action}}, timeOffsetSeconds: 0.09);
				Note(2, 0, _O({{shortChild.Value}}));
				""",
		});
		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var whole = factory.Create(doc, root);
		using var chunked = factory.Create(doc, root);
		float[] pcm = new float[1600], chunks = new float[1600];
		whole.Source.Render(290, pcm.AsSpan(0, 290));
		Assert.That(whole.Timeline.RetainedDisplacedSourceProducerCount, Is.LessThanOrEqualTo(1),
			"The short producer retired; one-step lookahead may already have stopped the continuing producer.");
		Assert.That(whole.Session.RetainedDisplacedFlattenedSourceCount, Is.EqualTo(2),
			"Both former logical notes still have audible descendants.");
		whole.Source.Render(490, pcm.AsSpan(290, 490));
		Assert.That(whole.Timeline.RetainedDisplacedSourceProducerCount, Is.Zero);
		// Cut retires the private PCM note immediately. Off stops the
		// flattened event producer and its bare direct notes, but the
		// private Pattern still has its own 6-row timeline (120..840).
		bool off = action == TrackerPastNoteAction.Off;
		Assert.That(whole.Session.RetainedDisplacedFlattenedSourceCount,
			Is.EqualTo(off ? 1 : 0));
		Assert.That(PreparedRegistrationCount(whole), Is.EqualTo(off ? 1 : 0));
		whole.Source.Render(820, pcm.AsSpan(780));
		for (int pos = 0; pos < chunks.Length;)
		{
			int count = Math.Min(17, chunks.Length - pos);
			chunked.Source.Render(count, chunks.AsSpan(pos, count));
			pos += count;
		}
		Assert.Multiple(() =>
		{
			Assert.That(chunks, Is.EqualTo(pcm).Within(1e-6f));
			Assert.That(pcm[285], Is.EqualTo(3f).Within(1e-5f),
				"Both old logical notes, migrated voice, current note and sibling sound.");
			Assert.That(pcm[340], Is.EqualTo(off ? 1.5f : 1f).Within(1e-5f),
				"Only Off preserves the old private PCM voice.");
			Assert.That(pcm[510], Is.EqualTo(off ? 2f : 1f).Within(1e-5f),
				"The flattened producer cannot start a later note, but an Off-passive private descendant can.");
			Assert.That(pcm[839], Is.EqualTo(off ? 2f : 1f).Within(1e-5f));
			Assert.That(pcm[840], Is.EqualTo(1f).Within(1e-5f),
				"The private Pattern reaches its own natural end at frame 840.");
			Assert.That(pcm[^1], Is.Zero.Within(1e-6f));
			Assert.That(whole.Session.RetainedDisplacedFlattenedSourceCount, Is.Zero);
			Assert.That(PreparedRegistrationCount(whole), Is.Zero);
			Assert.That(chunked.Session.RetainedDisplacedFlattenedSourceCount, Is.Zero);
			Assert.That(PreparedRegistrationCount(chunked), Is.Zero);
			Assert.That(chunked.Timeline.RetainedDisplacedSourceProducerCount, Is.Zero);
		});
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RepeatedFlattenedDisplacementsReclaimPastRecordsAfterNaturalVoiceEnd(bool relaxed)
	{
		const int cycles = 256;
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Finite voice", "finite.wav",
			LongWave(8192, frames: 300)));
		ObjectId child = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(child, "Short producer")
		{
			RowCount = 1, ChannelCount = 1, Source = $"Note(0, 0, _O({sample.Value}));",
		});
		ObjectId root = doc.AllocateObjectId();
		string source = $$"""
			for (int row = 0; row < {{cycles}}; row++)
			{
				Note(row, 0, _O({{child.Value}}));
				Displacement(row, 0, NoteDisplacementAction.Continue);
			}
			""";
		doc.Add(new ScriptPatternDefinition(root, "Bounded displacement history")
		{
			RowCount = cycles + 4, ChannelCount = 1,
			Source = relaxed ? "#order relaxed\n" + source : source,
		});
		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var whole = factory.Create(doc, root);
		using var chunked = factory.Create(doc, root);
		float[] expected = new float[(cycles + 4) * 120], pcm = new float[expected.Length];
		whole.Source.Render(expected.Length, expected);
		int peak = 0, peakProducers = 0;
		for (int pos = 0; pos < pcm.Length;)
		{
			int count = Math.Min(37, pcm.Length - pos);
			chunked.Source.Render(count, pcm.AsSpan(pos, count));
			pos += count;
			peak = Math.Max(peak, chunked.Session.RetainedDisplacedFlattenedSourceCount);
			peakProducers = Math.Max(peakProducers, chunked.Timeline.RetainedDisplacedSourceProducerCount);
		}
		TestContext.Out.WriteLine($"Peak flattened Past records={peak}, producers={peakProducers}");
		Assert.Multiple(() =>
		{
			Assert.That(pcm, Is.EqualTo(expected).Within(1e-6f));
			Assert.That(pcm[270], Is.EqualTo(0.75f).Within(1e-6f));
			Assert.That(peak, Is.InRange(1, 3));
			Assert.That(peakProducers, Is.LessThanOrEqualTo(2));
			Assert.That(chunked.Session.RetainedDisplacedFlattenedSourceCount, Is.Zero);
			Assert.That(chunked.Timeline.RetainedDisplacedSourceProducerCount, Is.Zero);
			Assert.That(chunked.Session.RetainedFlattenedSourceControllerCount, Is.Zero);
			Assert.That(chunked.Session.RetainedScopedPhysicalChannelCount, Is.Zero);
			Assert.That(pcm[^1], Is.Zero.Within(1e-6f));
		});
	}

	[Test]
	public void FlattenedReplacementDisplacesPrivateMixdownForLaterPast()
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav",
			LongWave(16384, frames: 1200)));
		ObjectId child = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(child, "Recursive child")
		{
			RowCount = 5, ChannelCount = 2,
			Source = $"Note(0, 0, _O({sample.Value})); Note(3, 1, _O({sample.Value}));",
		});
		ObjectId root = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(root, "Mixed replacement")
		{
			RowCount = 7, ChannelCount = 1, Source = $$"""
				Note(0, 0, _O({{child.Value}}), mixdown: true);
				Displacement(0.5, 0, NoteDisplacementAction.Continue);
				Note(1, 0, _O({{child.Value}}));
				Past(2, 0, TrackerPastNoteAction.Cut);
				""",
		});
		using var plan = new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(doc, root);
		float[] pcm = new float[700];
		plan.Source.Render(200, pcm.AsSpan(0, 200));
		Assert.That(plan.Session.VirtualVoices.Count, Is.EqualTo(1));
		Assert.That(PreparedRegistrationCount(plan), Is.EqualTo(1));
		plan.Source.Render(500, pcm.AsSpan(200));
		Assert.Multiple(() =>
		{
			Assert.That(pcm[180], Is.EqualTo(1f).Within(1e-6f));
			Assert.That(pcm[300], Is.EqualTo(0.5f).Within(1e-6f));
			Assert.That(pcm[400], Is.EqualTo(0.5f).Within(1e-6f),
				"The old private producer cannot start its later note.");
			Assert.That(pcm[520], Is.EqualTo(1f).Within(1e-6f),
				"The replacement flattened producer still starts its later note.");
			Assert.That(PreparedRegistrationCount(plan), Is.Zero);
			Assert.That(plan.Session.VirtualVoices, Is.Empty);
		});
	}

	[Test]
	public void DataPatternS70CutsFormerFlattenedSourceButNotCurrentFlattenedSource()
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav", LongWave(16384)));
		ObjectId child = doc.AllocateObjectId();
		DataPatternDefinition nested = new(child, "Flattened") { RowCount = 3, ChannelCount = 2 };
		nested.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		nested.Grid.GetOrCreateCell(2, 1).Note = new StartPatternNote(sample);
		doc.Add(nested);
		ObjectId root = doc.AllocateObjectId();
		DataPatternDefinition parent = new(root, "S70") { RowCount = 5, ChannelCount = 2 };
		PatternCell first = parent.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(child);
		first.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		parent.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(child);
		parent.Grid.GetOrCreateCell(2, 0).Effects.Add(
			new TrackerPastNoteActionPatternEffect(TrackerPastNoteAction.Cut));
		doc.Add(parent);
		using var plan = new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(doc, root);
		float[] pcm = new float[500];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[200], Is.EqualTo(1.5f).Within(1e-5f));
		Assert.That(pcm[280], Is.EqualTo(1f).Within(1e-5f));
		Assert.That(pcm[400], Is.EqualTo(1f).Within(1e-5f));
		Assert.That(plan.Timeline.RetainedDisplacedSourceProducerCount, Is.Zero);
		Assert.That(plan.Session.RetainedDisplacedFlattenedSourceCount, Is.Zero);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void VirtualHandleRetriggersPrivatePatternMixdown(bool relaxed)
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav", LongWave(8192)));
		ObjectId child = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(child, "Private source")
		{
			Source = $"Note(0, 0, _O({sample.Value}));",
			RowCount = 4, ChannelCount = 1,
		});
		ObjectId parent = doc.AllocateObjectId();
		string source = $"using var note = NoteVirtual(0, _O({child.Value})); "
			+ $"note.Cut(1); note.Note(2, _O({child.Value})); note.Cut(3);";
		doc.Add(new ScriptPatternDefinition(parent, "Virtual parent")
		{
			Source = relaxed ? "#order relaxed\n" + source : source,
			RowCount = 4, ChannelCount = 1,
		});
		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var whole = factory.Create(doc, parent);
		using var chunked = factory.Create(doc, parent);
		float[] expected = new float[480], actual = new float[480];
		whole.Source.Render(expected.Length, expected);
		for (int pos = 0; pos < actual.Length;)
		{
			int count = Math.Min(37, actual.Length - pos);
			chunked.Source.Render(count, actual.AsSpan(pos, count));
			pos += count;
		}
		Assert.Multiple(() =>
		{
			Assert.That(actual, Is.EqualTo(expected).Within(1e-6f));
			Assert.That(expected[10], Is.GreaterThan(.1f));
			Assert.That(expected[180], Is.Zero.Within(1e-6f));
			Assert.That(expected[250], Is.GreaterThan(.1f));
			Assert.That(expected[420], Is.Zero.Within(1e-6f));
			Assert.That(whole.SequencingContext.Diagnostics.VirtualOwnershipWarnings, Is.Zero);
		});
	}

	[TestCase(false, false, false)]
	[TestCase(false, true, false)]
	[TestCase(true, false, false)]
	[TestCase(true, true, false)]
	[TestCase(false, false, true)]
	[TestCase(false, true, true)]
	[TestCase(true, false, true)]
	[TestCase(true, true, true)]
	public void RewoundPrivateSequenceReplaysRecycledGenerationsWithoutTouchingSibling(
		bool relaxedMiddle, bool relaxedLeaf, bool absoluteSeek)
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav",
			LongWave(8192, 1200)));
		ObjectId filter = doc.AllocateObjectId();
		doc.Add(new FilterDefinition(filter, "Finite echo", [
			new FilterStageDefinition(1, "echo", FilterKind.CombFeedforward),
		]));
		ObjectId AddPattern(string code, bool relaxed, int channels = 1)
		{
			ObjectId id = doc.AllocateObjectId();
			doc.Add(new ScriptPatternDefinition(id, "Private generation fixture")
			{
				Source = relaxed ? "#order relaxed\n" + code : code,
				RowCount = 6, ChannelCount = channels,
			});
			return id;
		}
		ObjectId AddSequence(ObjectId pattern)
		{
			ObjectId id = doc.AllocateObjectId();
			DataSequenceDefinition sequence = new(id, "Private sequence");
			sequence.Entries.Add(new SequenceEntry(pattern));
			doc.Add(sequence);
			return id;
		}
		ObjectId leaf = AddPattern($"""
			using var group = NewNoteGroup();
			group += NoteVirtual(0, _O({sample.Value}));
			group.Volume(0.5, 0.75);
			group.Cut(4);
			""", relaxedLeaf);
		// The reference keeps the first lease until after the second start,
		// so its two identities cannot share a slot. Only the disposal
		// position differs, and disposal is deliberately non-musical.
		string Middle(bool recycle) => $"""
			using var old = NewNoteGroup();
			using var lead = NoteVirtual(0, _O({leaf.Value}));
			lead.Displacement(0, NoteDisplacementAction.Continue);
			lead.Note(0.25, _O({leaf.Value}));
			old += lead;
			old.ChannelFilter(0.25, _O({filter.Value}));
			old.Past(0.75, TrackerPastNoteAction.Cut, timeOffsetSeconds: 0.09);
			old.Cut(0.75, timeOffsetSeconds: 0.09);
			{(recycle ? "old.Dispose();" : "")}
			using var replacement = NewNoteGroup();
			replacement += NoteVirtual(1, _O({leaf.Value}));
			{(recycle ? "" : "old.Dispose();")}
			replacement.Cut(2.5);
			""";
		ObjectId middle = AddPattern(Middle(true), relaxedMiddle);
		ObjectId sequenceId = AddSequence(middle);
		ObjectId referenceId = AddSequence(AddPattern(Middle(false), relaxedMiddle));
		ObjectId root = AddPattern($"""
			Note(0, 0, _O({sequenceId.Value}), mixdown: true);
			Note(0, 1, _O({sequenceId.Value}), mixdown: true);
			""", false, channels: 2);

		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var baseline = factory.Create(doc, referenceId);
		using var plan = factory.Create(SongDocumentSnapshot.Create(doc), root,
			instrumentedPatternId: middle);
		float[] reference = new float[900];
		baseline.Source.Render(reference.Length, reference);
		Assert.That(reference[150], Is.GreaterThan(0.3f),
			"Both old private voices and the recycled replacement must overlap.");
		Assert.That(reference[230], Is.GreaterThan(0.1f),
			"The replacement must survive the old generation's delayed Past/Cut.");
		Assert.That(reference[650], Is.Zero.Within(1e-6f));

		float[] initial = new float[1];
		plan.Source.Render(1, initial);
		PlaybackVoice outer = plan.Session.GetChannelState(0).CurrentVoice!;
		PlaybackVoice sibling = plan.Session.GetChannelState(1).CurrentVoice!;
		PropertyInfo sessionProperty = outer.Sound.GetType().GetProperty("Session",
			BindingFlags.Public | BindingFlags.Instance)!;
		PlaybackSession PrivateSession(PlaybackVoice voice)
			=> (PlaybackSession)sessionProperty.GetValue(voice.Sound)!;
		PlaybackSession abandoned = PrivateSession(outer);
		PlaybackSession independent = PrivateSession(sibling);
		int initialRegistrations = PreparedRegistrationCount(plan);
		Assert.That(initialRegistrations, Is.GreaterThan(2));
		Assert.That(initial[0], Is.EqualTo(2 * reference[0]).Within(1e-6f));

		ISourceFrameSeekableSound seekable = (ISourceFrameSeekableSound)outer.Sound;
		// Frame 150 lies after the recycled start but before the old
		// generation's delayed Cut/Past at frame 180.
		if (absoluteSeek)
		{
			plan.Source.ApplyLiveEvent(ChannelTarget.Physical(0), [new SeekSourceFrameCommand(150)]);
			Assert.That(abandoned.NextFrame, Is.EqualTo(1L), "Forward absolute seek rebuilds rather than mutating the old child.");
			abandoned = PrivateSession(outer);
		}
		else seekable.SetSourceFrameOffset(outer.SoundState, 149);
		float[] ahead = new float[1];
		plan.Source.Render(1, ahead);
		Assert.That(ahead[0], Is.EqualTo(reference[150] + reference[1]).Within(1e-6f));
		Assert.That(abandoned.NextFrame, Is.EqualTo(151L));
		Assert.That(abandoned.RetainedScopedVirtualChannelCount, Is.EqualTo(2));
		Assert.That(abandoned.RetainedScopedVirtualFilterCount, Is.GreaterThan(0));
		Assert.That(abandoned.VirtualVoices.Count, Is.EqualTo(1));
		Assert.That(PreparedRegistrationCount(plan), Is.GreaterThan(initialRegistrations));
		Assert.That(independent.NextFrame, Is.EqualTo(2L));

		// Rewind just one outer sound while its child has deferred
		// controls, an output filter and a displaced private sound.
		if (absoluteSeek)
			plan.Source.ApplyLiveEvent(ChannelTarget.Physical(0), [new SeekSourceFrameCommand(0)]);
		else seekable.SetSourceFrameOffset(outer.SoundState, 0);
		float[] actual = new float[reference.Length - 2];
		plan.Source.Render(1, actual.AsSpan(0, 1));
		PlaybackSession rebuilt = PrivateSession(outer);
		Assert.That(rebuilt, Is.Not.SameAs(abandoned));
		Assert.That(PrivateSession(sibling), Is.SameAs(independent));
		Assert.That(rebuilt.NextFrame, Is.EqualTo(absoluteSeek ? 1L : 3L));
		Assert.That(independent.NextFrame, Is.EqualTo(3L));
		Assert.That(PreparedRegistrationCount(plan), Is.EqualTo(initialRegistrations),
			"Reconstruction must unregister all abandoned descendant mixdowns.");

		int[] chunks = [1, 37, 83, 19, 113];
		for (int pos = 1, i = 0; pos < actual.Length;)
		{
			int count = Math.Min(chunks[i++ % chunks.Length], actual.Length - pos);
			plan.Source.Render(count, actual.AsSpan(pos, count));
			pos += count;
		}
		Assert.Multiple(() =>
		{
			Assert.That(actual, Is.EqualTo(absoluteSeek
				? reference.Take(actual.Length).Zip(reference.Skip(2), (left, right) => left + right).ToArray()
				: reference.Skip(2).Select(v => 2 * v).ToArray())
				.Within(1e-6f));
			Assert.That(abandoned.NextFrame, Is.EqualTo(151L),
				"The abandoned private renderer must never advance again.");
			Assert.That(rebuilt.RetainedScopedVirtualChannelCount, Is.Zero);
			Assert.That(rebuilt.RetainedScopedVirtualFilterCount, Is.Zero);
			Assert.That(rebuilt.RetiringVirtualFilterCount, Is.Zero);
			Assert.That(rebuilt.VirtualVoices, Is.Empty);
			Assert.That(independent.RetainedScopedVirtualChannelCount, Is.Zero);
			Assert.That(independent.RetainedScopedVirtualFilterCount, Is.Zero);
			Assert.That(PreparedRegistrationCount(plan), Is.Zero);
			Assert.That(plan.SequencingContext.Diagnostics.VirtualOwnershipWarnings, Is.Zero);
			Assert.That(plan.SequencingContext.Diagnostics.RejectedChannelFilterCommands, Is.Zero);
		});
	}

	[TestCase(false)]
	[TestCase(true)]
	public void CancelingPrivateVirtualRootDiscardsRecycledGenerationsButNotSibling(bool relaxed)
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav",
			LongWave(8192, 1200)));
		ObjectId filter = doc.AllocateObjectId();
		doc.Add(new FilterDefinition(filter, "Finite echo", [
			new FilterStageDefinition(1, "echo", FilterKind.CombFeedforward),
		]));
		ObjectId child = doc.AllocateObjectId();
		string source = $"""
			using var old = NewNoteGroup();
			using var lead = NoteVirtual(0, _O({sample.Value}));
			lead.Displacement(0, NoteDisplacementAction.Continue);
			lead.Note(0.25, _O({sample.Value}));
			old += lead;
			old.ChannelFilter(0.25, _O({filter.Value}));
			old.Past(0.75, TrackerPastNoteAction.Cut, timeOffsetSeconds: 0.09);
			old.Cut(0.75, timeOffsetSeconds: 0.09);
			old.Dispose();
			using var next = NewNoteGroup();
			next += NoteVirtual(1, _O({sample.Value}));
			next.Cut(3);
			""";
		doc.Add(new ScriptPatternDefinition(child, "Private generations")
		{
			Source = relaxed ? "#order relaxed\n" + source : source,
			RowCount = 6, ChannelCount = 1,
		});
		ObjectId root = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(root, "Virtual private root")
		{
			Source = $"""
				using var group = NewNoteGroup();
				group += NoteVirtual(0, _O({child.Value}));
				group.Cut(5);
				""",
			RowCount = 6, ChannelCount = 1,
		});

		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var baseline = factory.Create(doc, root);
		using var plan = factory.Create(doc, root);
		long sibling = plan.Timeline.AddRoot(root);
		float[] expected = new float[900];
		baseline.Source.Render(expected.Length, expected);
		float[] before = new float[150];
		plan.Source.Render(before.Length, before);
		Assert.That(before, Is.EqualTo(expected.Take(150).Select(v => 2 * v).ToArray())
			.Within(1e-6f));
		Assert.That(PreparedRegistrationCount(plan), Is.EqualTo(2));
		Assert.That(expected[220], Is.GreaterThan(0.1f));

		// Both private children have sounding and displaced voices,
		// a recycled slot, and delayed controls due at frame 180.
		Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);
		Assert.That(plan.Timeline.IsInvocationActive(sibling), Is.True);
		float[] after = new float[expected.Length - before.Length];
		plan.Source.Render(70, after.AsSpan(0, 70));
		Assert.That(PreparedRegistrationCount(plan), Is.EqualTo(1),
			"Only the canceled private subtree may be unregistered.");
		for (int pos = 70; pos < after.Length;)
		{
			int count = Math.Min(37, after.Length - pos);
			plan.Source.Render(count, after.AsSpan(pos, count));
			pos += count;
		}
		Assert.Multiple(() =>
		{
			// Ignore only the canceled voice's normal short anti-click
			// residue. The sibling, including its own delayed controls,
			// must match an independently rendered single invocation.
			Assert.That(after.Skip(70).ToArray(), Is.EqualTo(expected.Skip(220).ToArray())
				.Within(1e-6f));
			Assert.That(PreparedRegistrationCount(plan), Is.Zero);
			Assert.That(plan.Session.RetainedScopedVirtualChannelCount, Is.Zero);
			Assert.That(plan.Session.RetainedScopedVirtualFilterCount, Is.Zero);
			Assert.That(plan.Session.VirtualVoices, Is.Empty);
			Assert.That(plan.SequencingContext.Diagnostics.VirtualOwnershipWarnings, Is.Zero);
		});
	}

	[TestCase(false, true, false)]
	[TestCase(true, false, false)]
	[TestCase(true, true, false)]
	[TestCase(false, true, true)]
	[TestCase(true, false, true)]
	[TestCase(true, true, true)]
	public void NestedRelaxedAndStrictPatternsMatchChronologicalPcm(
		bool relaxedParent, bool relaxedChild, bool mixdown)
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav", LongWave(8192)));
		ObjectId Add(string source, int rows, int channels)
		{
			ObjectId id = doc.AllocateObjectId();
			doc.Add(new ScriptPatternDefinition(id, "Pattern")
			{ Source = source, RowCount = rows, ChannelCount = channels });
			return id;
		}
		ObjectId strictChild = Add($"Note(0, 0, _O({sample.Value})); Cut(1, 0);", 2, 1);
		ObjectId child = relaxedChild
			? Add($"#order relaxed\nCut(1, 0); Note(0, 0, _O({sample.Value}));", 2, 1)
			: strictChild;
		string Start(ObjectId id) =>
			$"Note(0, 0, _O({id.Value}), mixdown: {(mixdown ? "true" : "false")});";
		string later = $"Note(2, 1, _O({sample.Value})); Cut(3, 1);";
		ObjectId baseline = Add(Start(strictChild) + later, 4, 2);
		ObjectId candidate = Add(relaxedParent ? "#order relaxed\n" + later + Start(child)
			: Start(child) + later, 4, 2);
		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var strict = factory.Create(doc, baseline);
		using var relaxed = factory.Create(doc, candidate);
		float[] expected = new float[480], actual = new float[480];
		strict.Source.Render(expected.Length, expected);
		for (int pos = 0; pos < actual.Length;)
		{
			int count = Math.Min(37, actual.Length - pos);
			relaxed.Source.Render(count, actual.AsSpan(pos, count));
			pos += count;
		}
		Assert.Multiple(() =>
		{
			Assert.That(actual, Is.EqualTo(expected).Within(1e-6f));
			Assert.That(expected[10], Is.GreaterThan(.1f));
			Assert.That(expected[180], Is.Zero.Within(1e-6f));
			Assert.That(expected[250], Is.GreaterThan(.1f));
			Assert.That(relaxed.SequencingContext.Diagnostics.DroppedOutOfOrderNotes, Is.Zero);
		});
	}

	[Test]
	public void RelaxedStartingRowAndRepeatedOrdersRegenerateWithoutPlayingSkippedEvents()
	{
		SongDocument doc = new();
		ObjectId sample = doc.AllocateObjectId();
		doc.Add(SampleDefinition.CreateImported(sample, "Sustain", "sustain.wav", LongWave(8192)));
		ObjectId pattern = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(pattern, "Start row")
		{
			RowCount = 4, ChannelCount = 1,
			Source = $"#order relaxed\nCut(3, 0); Note(2, 0, _O({sample.Value}), volume: .5 + Random() * .25); Note(0, 0, _O({sample.Value}));"
		});
		ObjectId sequence = doc.AllocateObjectId();
		doc.Add(new ScriptSequenceDefinition(sequence, "Repeat from row one")
		{
			Source = $"return sequenceIndex < 2 ? Play(_O({pattern.Value}), 1) : default;"
		});
		var factory = new PreparedIncrementalPlaybackFactory(Mono(1000));
		using var whole = factory.Create(doc, sequence);
		using var chunks = factory.Create(doc, sequence);
		float[] a = new float[720], b = new float[720];
		whole.Source.Render(a.Length, a);
		for (int pos = 0; pos < b.Length;)
		{
			int count = Math.Min(43, b.Length - pos);
			chunks.Source.Render(count, b.AsSpan(pos, count));
			pos += count;
		}
		Assert.Multiple(() =>
		{
			Assert.That(b, Is.EqualTo(a).Within(1e-6f));
			Assert.That(a[50], Is.Zero.Within(1e-6f), "Row zero was skipped.");
			Assert.That(a[130], Is.GreaterThan(.1f));
			Assert.That(a[410], Is.Zero.Within(1e-6f), "Second visit also skips row zero.");
			Assert.That(a[490], Is.GreaterThan(.1f));
			Assert.That(a[130], Is.Not.EqualTo(a[490]).Within(1e-6f),
				"Each invocation consumes a new deterministic random draw.");
		});
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RootStopSignalReachesNestedRelaxedCollection(bool mixdown)
	{
		SongDocument doc = new();
		ObjectId child = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(child, "Relaxed child")
		{ RowCount = 1, ChannelCount = 1, Source = "#order relaxed\nwhile (true) { }" });
		ObjectId parent = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(parent, "Strict parent")
		{
			RowCount = 2, ChannelCount = 1,
			Source = $"Note(0, 0, _O({child.Value}), mixdown: {(mixdown ? "true" : "false")});"
		});
		using var plan = new PreparedIncrementalPlaybackFactory(Mono(1000)).Create(doc, parent);
		plan.Source.RequestStop();
		Assert.Throws<OperationCanceledException>(() => plan.Source.Render(1, new float[1]));
	}

	[Test]
	public void OfflinePlanPropagatesExternalCancellationIntoRelaxedCollection()
	{
		SongDocument doc = new();
		ObjectId pattern = doc.AllocateObjectId();
		doc.Add(new ScriptPatternDefinition(pattern, "Relaxed")
		{ RowCount = 1, ChannelCount = 1, Source = "#order relaxed\nwhile (true) { }" });
		ObjectId root = doc.AllocateObjectId();
		DataSequenceDefinition sequence = new(root, "Song");
		sequence.Entries.Add(new SequenceEntry(pattern));
		doc.Add(sequence);
		doc.RootSequenceId = root;
		using var cancellation = new System.Threading.CancellationTokenSource();
		using var plan = new OfflineSongRenderPlanFactory(Mono(1000)).Create(doc, cancellation.Token);
		cancellation.Cancel();
		Assert.Throws<OperationCanceledException>(() => plan.Source.Render(1, new float[1]));
	}


	[TestCase(false, false)]
	[TestCase(true, false)]
	[TestCase(false, true)]
	[TestCase(true, true)]
	public void PrivateMixdownAndInstrumentReplayPinOriginalRevision(bool useInstrument, bool parametric)
	{
		SongDocument song = new();
		ObjectId sample = song.AllocateObjectId();
		song.Add(SampleDefinition.CreateImported(sample, "Constant", "constant.wav", LongWave(16384)));
		ObjectId childId = song.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Child")
		{ RowCount = 8, ChannelCount = 1 };
		PatternCell later = child.Grid.GetOrCreateCell(1, 0);
		later.Note = new StartPatternNote(sample);
		if (parametric)
			later.Effects.Add(new ParametricPatternEffect(ParametricEffectParameter.GlobalVolume,
				TimeSpan.FromSeconds(1), "-0.5"));
		else
			later.Volume = .5;
		song.Add(child);

		ObjectId sourceId = childId;
		if (useInstrument)
		{
			InstrumentDefinition instrument = new(song.AllocateObjectId(), "Instrument");
			instrument.ToneSpecifications.Add(new ToneSpecification { SourceId = childId });
			instrument.ToneTable.Add(0);
			song.Add(instrument);
			sourceId = instrument.Id;
		}

		DataPatternDefinition parent = new(song.AllocateObjectId(), "Parent")
		{ RowCount = 8, ChannelCount = 2 };
		parent.Grid.GetOrCreateCell(0, 0).Note =
			new StartPatternNote(sourceId, mixdown: !useInstrument);
		parent.Grid.GetOrCreateCell(1, 1).Note =
			new StartPatternNote(sourceId, mixdown: !useInstrument);
		song.Add(parent);

		var first = song.CaptureManualPatternRow(parent.Id, 0);
		using var plan = new PreparedIncrementalPlaybackFactory(Mono(1000))
			.CreateRevisionAware(first.Revision, parent.Id);
		plan.Source.DeliverManualRow(0, capture: first.Row, revision: first.Revision);
		float[] initial = new float[60];
		plan.Source.Render(initial.Length, initial);
		Assert.That(initial.All(value => MathF.Abs(value) < 1e-6f), Is.True);
		PlaybackVoice old = plan.Session.GetChannelState(0).CurrentVoice!;

		// The old private timeline is already running, but its future
		// note has not sounded. The new voice must use the changed data.
		if (parametric)
		{
			later.Effects.Clear();
			later.Effects.Add(new ParametricPatternEffect(ParametricEffectParameter.GlobalVolume,
				TimeSpan.FromSeconds(1), "-0.75"));
			song.MarkDataPatternChanged(child, 1, 0);
		}
		else
		{
			later.Volume = .25;
			song.MarkPatternNoteFieldsChanged(child, 1, 0);
		}
		var second = song.CaptureManualPatternRow(parent.Id, 1);
		_ = PreparedManualSongRevision.Prepare(second.Revision,
			PreparedManualSongRevision.Prepare(first.Revision));
		plan.Source.DeliverManualRow(1, capture: second.Row, revision: second.Revision);
		float[] overlapping = new float[150];
		plan.Source.Render(overlapping.Length, overlapping);
		Assert.That(overlapping[59], Is.Zero.Within(1e-6f));
		Assert.That(overlapping[70], Is.EqualTo(.25f).Within(1e-6f));
		Assert.That(overlapping[130], Is.EqualTo(.375f).Within(1e-6f));
		Assert.That(plan.Session.GetChannelState(0).CurrentVoice, Is.SameAs(old));

		// Reconstruct the old private stream from its original revision.
		// The independent new voice remains audible throughout the rewind.
		// SetSourceFrameOffset(0) leaves the running playhead at its
		// current elapsed time. Use the actual absolute seek operation.
		var seekable = (IPlaybackSeekableSound)old.Sound;
		seekable.SeekFrame(new RenderContext(Mono(1000)), old.SoundState,
			plan.Source.NextFrame, 0, relative: false);
		float[] replay = new float[140];
		plan.Source.Render(replay.Length, replay);
		Assert.That(replay[10], Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(replay[130], Is.EqualTo(.375f).Within(1e-6f),
			"Replaying the old child must not adopt the new .25 note volume.");
	}


	[Test]
	public void RevisionAwareColdPreparationIgnoresObsoleteBaseExpressions()
	{
		SongDocument song = new();
		ObjectId sample = song.AllocateObjectId();
		song.Add(SampleDefinition.CreateImported(sample, "Constant", "constant.wav", LongWave(16384)));
		var parent = new DataPatternDefinition(song.AllocateObjectId(), "Parent")
		{ RowCount = 4, ChannelCount = 1 };
		var cell = parent.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote(sample);
		cell.Effects.Add(new ParametricPatternEffect(ParametricEffectParameter.GlobalVolume,
			TimeSpan.FromSeconds(1), "rowTime + missing"));
		song.Add(parent);
		var obsolete = song.CaptureManualSongRevision();
		cell.Effects.Clear();
		cell.Effects.Add(new ParametricPatternEffect(ParametricEffectParameter.GlobalVolume,
			TimeSpan.FromSeconds(1), "-0.5"));
		song.MarkDataPatternChanged(parent, 0, 0);
		var row = song.CaptureManualPatternRow(parent.Id, 0);
		Assert.That(row.Revision.Metadata, Is.SameAs(obsolete.Metadata));
		using var plan = new PreparedIncrementalPlaybackFactory(Mono(1000))
			.CreateRevisionAware(row.Revision, parent.Id);
		plan.Source.DeliverManualRow(0, capture: row.Row, revision: row.Revision);
		float[] pcm = new float[30];
		plan.Source.Render(pcm.Length, pcm);
		Assert.That(pcm[10], Is.EqualTo(.25f).Within(1e-6f));
	}

	private static RenderConfiguration Mono(int rate)
		=> new(rate, [new OutputChannelConfiguration(
			Vector3.Zero, positionalImportance: 0.0)]);

	private static byte[] RampWave()
	{
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
		{
			writer.Write(Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(36 + 64);
			writer.Write(Encoding.ASCII.GetBytes("WAVE"));
			writer.Write(Encoding.ASCII.GetBytes("fmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(1000);
			writer.Write(2000);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write(Encoding.ASCII.GetBytes("data"));
			writer.Write(64);
			for (short frame = 0; frame < 32; frame++)
				writer.Write((short)(frame * 512));
		}
		return stream.ToArray();
	}

	private static byte[] StereoWave()
	{
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
		{
			writer.Write(Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(36 + 32);
			writer.Write(Encoding.ASCII.GetBytes("WAVE"));
			writer.Write(Encoding.ASCII.GetBytes("fmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)2);
			writer.Write(1000);
			writer.Write(4000);
			writer.Write((ushort)4);
			writer.Write((ushort)16);
			writer.Write(Encoding.ASCII.GetBytes("data"));
			writer.Write(32);
			for (int frame = 0; frame < 8; frame++)
			{
				writer.Write((short)16384);
				writer.Write((short)8192);
			}
		}
		return stream.ToArray();
	}

	/// <summary>Constant PCM long enough to exercise row-spanning
	/// live source-gain curves; Wave() intentionally has only 4 frames.</summary>
	private static byte[] LongWave(short sample, int frames = 512)
	{
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
		{
			writer.Write(Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(36 + frames * 2);
			writer.Write(Encoding.ASCII.GetBytes("WAVE"));
			writer.Write(Encoding.ASCII.GetBytes("fmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(1000);
			writer.Write(2000);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write(Encoding.ASCII.GetBytes("data"));
			writer.Write(frames * 2);
			for (int i = 0; i < frames; i++)
				writer.Write(sample);
		}
		return stream.ToArray();
	}

	private static byte[] Wave(short sample)
	{
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, Encoding.ASCII, leaveOpen: true))
		{
			writer.Write(Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(36 + 8);
			writer.Write(Encoding.ASCII.GetBytes("WAVE"));
			writer.Write(Encoding.ASCII.GetBytes("fmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(1000);
			writer.Write(2000);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write(Encoding.ASCII.GetBytes("data"));
			writer.Write(8);
			for (int i = 0; i < 4; i++)
				writer.Write(sample);
		}
		return stream.ToArray();
	}

	private sealed class CountingProvider : ISampleDataProvider
	{
		public int Calls { get; private set; }
		public ISampleData GetSampleData(SampleDefinition sample)
		{
			Calls++;
			return new MemorySampleData(1000, 1, [0.25f, 0.25f]);
		}
	}
	private static NodeEnvelopeDefinition QuarterEnvelope(ObjectId id)
	{
		NodeEnvelopeDefinition envelope = new(id, "Quarter");
		envelope.ReplaceCurve([new EnvelopeNode(TimeSpan.Zero, 0.25)],
			0, 0, EnvelopeSustainLoopMode.Forward);
		return envelope;
	}

}
