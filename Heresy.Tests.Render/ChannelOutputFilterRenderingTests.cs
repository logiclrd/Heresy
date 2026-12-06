using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Heresy.Core.Filters;
using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;
using Heresy.Render.Configuration;
using Heresy.Render.Filters;
using Heresy.Render.Envelopes;
using Heresy.Render.Playback;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class ChannelOutputFilterRenderingTests
{
    private const int Rate = 1000;
    private static readonly ObjectId PulseId = (ObjectId)880U;

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(8)]
    public void ReusedHostBusesRetainNoPriorSegmentPcm(int block)
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(871, 0.001));
        session.ConfigureVirtualChannelOutputFilter(7, Echo(872, 0.002));
        session.ConfigureVirtualChannelOutputFilter(7, Echo(873, 0.003),
            scopedOwner: 12);
        float[] pcm = new float[8];
        for (int pass = 0; pass < 4; pass++)
        {
            Array.Clear(pcm);
            session.ApplyLiveEvent(ChannelTarget.Physical(0), [new StartNoteCommand(PulseId)]);
            session.ApplyLiveEvent(ChannelTarget.Virtual(7), [new StartNoteCommand(PulseId)]);
            session.ApplyScopedEvent(12, ChannelTarget.Virtual(7), [new StartNoteCommand(PulseId)]);
            for (int i = 0; i < pcm.Length; i += block)
                session.Render(session.NextFrame, block, pcm.AsSpan(i, block));
            Assert.That(pcm, Is.EqualTo(new float[] { 3, 1, 1, 1, 0, 0, 0, 0 }));
        }
    }

    [Test]
    public void SamePhysicalHostUsesOneOutputFilterAcrossDifferentFlattenedOwners()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(881, 0.001));
        // Two simultaneous logical source owners share the same physical host.
        session.ApplyScopedEvent(12, ChannelTarget.Physical(0),
            [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 12);
        session.ApplyScopedEvent(13, ChannelTarget.Physical(0),
            [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 13);
        // Identical host index but a separate real host: should not be filtered.
        session.ApplyScopedEvent(13, ChannelTarget.Physical(1),
            [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 13);

        float[] pcm = new float[5];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 3, 2, 0, 0, 0 }));
        Assert.That(session.GetChannelState(0, 12).CurrentVoice, Is.Null);
        Assert.That(session.GetChannelState(0, 13).CurrentVoice, Is.Null);
    }

    [Test]
    public void ChannelHistorySurvivesNoteReplacementNnaAndSilence()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound(continueOnDisplacement: true));
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0, new StartNoteCommand(PulseId)),
            Event(1, 0, new StartNoteCommand(PulseId)),
            Event(5, 0, new StartNoteCommand(PulseId))));
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(891, 0.002));
        float[] pcm = new float[9];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
        {
            1, 1, 1, 1, 0, 1, 0, 1, 0,
        }), "channel histories persist between notes and process displaced " +
            "NNA voices on the original output host");
    }

    [Test]
    public void ChannelFilterRunsAfterNoteEventFilterAndBeforeMasterSpeakerSum()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0, new StartNoteCommand(PulseId)
            {
                EventFilterConfiguration = Echo(901, 0.001),
            })));
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(902, 0.002));
        float[] pcm = new float[6];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 1, 1, 1, 1, 0, 0 }));
    }

    [Test]
    public void ChannelFilterTailKeepsSessionNonquiescentAfterSourceEnds()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0, new StartNoteCommand(PulseId))));
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(911, 0.002));
        float[] first = new float[1];
        session.Render(0, 1, first);
        session.EndInput();
        Assert.That(first, Is.EqualTo(new float[] { 1 }));
        Assert.That(session.IsQuiescent, Is.False,
            "the host Filter owns a tail after the source and note retire");

        float[] rest = new float[2];
        session.Render(1, 2, rest);
        Assert.That(rest, Is.EqualTo(new float[] { 0, 1 }));
        Assert.That(session.IsQuiescent, Is.True);
    }

    [TestCase(2)]
    [TestCase(8)]
    public void NnaForkPreservesItsOwnResponseAfterOriginalPhysicalHostIsCleared(
        int sourceFrames)
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new LingeringPulseSound(sourceFrames));
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0, new StartNoteCommand(PulseId)),
            Event(1, 0, new StartNoteCommand(PulseId))));
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(915, 0.002));

        float[] first = new float[2];
        session.Render(0, 2, first);
        Assert.That(first, Is.EqualTo(new float[] { 1, 1 }));
        Assert.That(session.VirtualVoices,
            Has.Count.EqualTo(sourceFrames == 2 ? 0 : 1),
            "a finished virtual voice must preserve its Filter tail even " +
            "after removal from the active displaced-voice collection");
        // A displaced voice has its own copy of the output Filter history.
        // Clearing the *physical* host must not clear the virtual host's
        // pending echo from the first note.
        session.ConfigurePhysicalChannelOutputFilter(0, null);
        float[] later = new float[5];
        session.Render(2, 5, later);
        Assert.That(later, Is.EqualTo(new float[] { 1, 0, 0, 0, 0 }),
            "the dynamic NNA host must emit its cloned echo independently");
    }

    [Test]
    public void ScopedAndUnscopedVirtualOutputHostsDoNotShareHistories()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ConfigureVirtualChannelOutputFilter(7, Echo(921, 0.001),
            scopedOwner: 12);
        session.ConfigureVirtualChannelOutputFilter(7, Echo(922, 0.002));
        session.ApplyScopedEvent(12, ChannelTarget.Virtual(7),
            [new StartNoteCommand(PulseId)]);
        session.ApplyScopedEvent(13, ChannelTarget.Virtual(7),
            [new StartNoteCommand(PulseId)]);
        session.ApplyLiveEvent(ChannelTarget.Virtual(7),
            [new StartNoteCommand(PulseId)]);
        float[] pcm = new float[5];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 3, 1, 1, 0, 0 }));
    }

    [Test]
    public void WholeAndChunkedBlocksPreserveMultiOwnerHostOutputAndFiniteTail()
    {
        PlaybackSession Create()
        {
            TestResolver sounds = new();
            sounds.Add(PulseId, new PulseSound(continueOnDisplacement: true));
            PlaybackSession session = Session(sounds, Schedule(
                Event(0, 0, new StartNoteCommand(PulseId)),
                Event(3, 0, new StartNoteCommand(PulseId))));
            session.ConfigurePhysicalChannelOutputFilter(0, Echo(931, 0.002));
            session.ConfigurePhysicalChannelOutputFilter(1, Echo(932, 0.001));
            session.ApplyScopedEvent(42, ChannelTarget.Physical(0),
                [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 42);
            session.ApplyScopedEvent(42, ChannelTarget.Physical(1),
                [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 42);
            return session;
        }

        float[] whole = new float[11], chunked = new float[11];
        Create().Render(0, whole.Length, whole);
        PlaybackSession partitioned = Create();
        partitioned.Render(0, 1, chunked.AsSpan(0, 1));
        partitioned.Render(1, 2, chunked.AsSpan(1, 2));
        partitioned.Render(3, 3, chunked.AsSpan(3, 3));
        partitioned.Render(6, 5, chunked.AsSpan(6, 5));
        Assert.That(chunked, Is.EqualTo(whole));
    }

    [Test]
    public void ClearingConfiguredHostDoesNotAlterUnrelatedHostAndBypassesFutureNotes()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0, new StartNoteCommand(PulseId)),
            Event(0, 1, new StartNoteCommand(PulseId)),
            Event(2, 0, new StartNoteCommand(PulseId)),
            Event(2, 1, new StartNoteCommand(PulseId))));
        session.ConfigurePhysicalChannelOutputFilter(0, Echo(941, 0.001));
        session.ConfigurePhysicalChannelOutputFilter(1, Echo(942, 0.002));
        float[] first = new float[2];
        session.Render(0, 2, first);
        Assert.That(first, Is.EqualTo(new float[] { 2, 1 }));
        session.ConfigurePhysicalChannelOutputFilter(0, null);
        float[] second = new float[4];
        session.Render(2, 4, second);
        Assert.That(second, Is.EqualTo(new float[] { 3, 0, 1, 0 }),
            "other host retains its prior two-frame delay while host zero bypasses");
    }

    [Test]
    public void SaturatedFilterObservesSummedHostPcmNotTwoSeparateVoiceResponses()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        FilterDefinition definition = new((ObjectId)951U, "Saturated", [
            new FilterStageDefinition(1, "ladder", FilterKind.LadderSaturated),
        ]);
        FilterInstance instance = new(definition);
        instance.SetStageParameters(1, [
            new("CutoffHz", FilterParameterValue.FromNumber(100)),
            new("Resonance", FilterParameterValue.FromNumber(0)),
            new("Drive", FilterParameterValue.FromNumber(10)),
            new("Oversampling", FilterParameterValue.FromChoice("1x")),
        ]);

        PlaybackSession session = Session(sounds);
        session.ConfigurePhysicalChannelOutputFilter(0, instance);
        session.ApplyScopedEvent(12, ChannelTarget.Physical(0),
            [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 12);
        session.ApplyScopedEvent(13, ChannelTarget.Physical(0),
            [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 13);
        float[] pcm = new float[12];
        session.Render(0, pcm.Length, pcm);

        StreamingFilterChain combined = new(new FilterChain([instance]), Rate, 1);
        float[] expected = new float[pcm.Length];
        expected[0] = 2;
        combined.ProcessInterleaved(expected);
        Assert.That(pcm, Is.EqualTo(expected).Within(1e-6f));

        StreamingFilterChain individual = new(new FilterChain([instance]), Rate, 1);
        float[] isolated = new float[pcm.Length];
        isolated[0] = 1;
        individual.ProcessInterleaved(isolated);
        Assert.That(Math.Abs(pcm[0] - 2 * isolated[0]), Is.GreaterThan(1e-4f),
            "nonlinearity must see the single summed host signal");
    }

    [Test]
    public void FlattenedChildCutAntiClickAndSiblingShareOnePersistentHostFilter()
    {
        float[] Render(bool filter)
        {
            TestResolver sounds = new();
            sounds.Add(PulseId, new PulseSound());
            sounds.Add((ObjectId)999U, new HeldSound());
            PlaybackSession session = Session(sounds);
            if (filter)
                session.ConfigurePhysicalChannelOutputFilter(0, Echo(961, 0.002));
            session.ApplyScopedEvent(0, ChannelTarget.Physical(0),
                [new BeginFlattenedSourceVolumeCommand(1, 1)]);
            session.ApplyScopedEvent(21, ChannelTarget.Physical(0),
                [new StartNoteCommand((ObjectId)999U)
                {
                    ParentSourceScopes = new long[] { 1 },
                }], physicalPlaybackOwner: 21);
            float[] pcm = new float[10];
            session.Render(0, 1, pcm.AsSpan(0, 1));
            session.ApplyFlattenedScopeAction(1, NoteDisplacementAction.Cut);
            session.ApplyScopedEvent(0, ChannelTarget.Physical(0),
                [new StartNoteCommand(PulseId)]);
            session.Render(1, 9, pcm.AsSpan(1));
            return pcm;
        }

        float[] dryHost = Render(false);
        float[] wetHost = Render(true);
        StreamingFilterChain reference = new(
            new FilterChain([Echo(961, 0.002)]), Rate, 1);
        reference.ProcessInterleaved(dryHost);
        Assert.That(wetHost, Is.EqualTo(dryHost).Within(1e-6f),
            "the single host Filter processes canceled child anti-click " +
            "samples and a new sibling without scope-owned replacement");
    }

    [Test]
    public void NativeHostSelectClearAndReplacementAreOrderedAndPersistAcrossNotes()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0,
                new SetChannelFilterCommand
                {
                    Configuration = Echo(1001, 0.001),
                },
                new StartNoteCommand(PulseId)),
            Event(3, 0, new StartNoteCommand(PulseId)),
            Event(5, 0, new SetChannelFilterCommand(),
                new StartNoteCommand(PulseId))));
        float[] pcm = new float[8];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
        {
            1, 1, 0, 1, 1, 1, 0, 0,
        }));
    }

    [Test]
    public void CompatibleHostParameterUpdateKeepsHistoryAndSmoothedGain()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ApplyScopedEvent(9, ChannelTarget.Physical(0),
        [
            new SetChannelFilterCommand
            {
                Configuration = Echo(1002, 0.002),
            },
            new StartNoteCommand(PulseId),
        ], physicalPlaybackOwner: 9);
        float[] first = new float[1];
        session.Render(0, 1, first);
        session.ApplyScopedEvent(10, ChannelTarget.Physical(0),
        [
            new SetChannelFilterParametersCommand(1, [
                new("Feedforward", FilterParameterValue.FromNumber(0.5)),
            ]),
        ], physicalPlaybackOwner: 10);
        float[] rest = new float[4];
        session.Render(1, 4, rest);
        Assert.That(first, Is.EqualTo(new float[] { 1 }));
        Assert.That(rest, Is.EqualTo(new float[] { 0, 0.96875f, 0, 0 }),
            "the actual physical host shares one smoothed history across owners");
    }

    [Test]
    public void StructuralHostUpdateResetsOnlyItsOwnIncompatibleHistory()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds, Schedule(
            Event(0, 0, new StartNoteCommand(PulseId)),
            Event(0, 1, new StartNoteCommand(PulseId))));
        session.ApplyLiveEvent(ChannelTarget.Physical(0),
        [
            new SetChannelFilterCommand { Configuration = Echo(1003, 0.002) },
        ]);
        session.ApplyLiveEvent(ChannelTarget.Physical(1),
        [
            new SetChannelFilterCommand { Configuration = Echo(1004, 0.002) },
        ]);
        session.Render(0, 1, new float[1]);
        session.ApplyLiveEvent(ChannelTarget.Physical(0),
        [
            new SetChannelFilterParametersCommand(1, [
                new("DelaySeconds", FilterParameterValue.FromNumber(0.001)),
            ]),
        ]);
        float[] pcm = new float[3];
        session.Render(1, 3, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 0, 1, 0 }),
            "host 1 retains its delay while host 0 discards obsolete topology");
    }

    [Test]
    public void InvalidHostParameterBatchLeavesEveryFieldAndHistoryUntouched()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        List<string> warnings = [];
        session.ChannelFilterCommandRejected = warnings.Add;
        session.ApplyLiveEvent(ChannelTarget.Physical(0),
        [
            new SetChannelFilterParametersCommand(1, [
                new("Feedforward", FilterParameterValue.FromNumber(0.5)),
            ]),
            new SetChannelFilterCommand { Configuration = Echo(1005, 0.002) },
            new StartNoteCommand(PulseId),
        ]);
        session.Render(0, 1, new float[1]);
        session.ApplyLiveEvent(ChannelTarget.Physical(0),
        [
            new SetChannelFilterParametersCommand(1, [
                new("Feedforward", FilterParameterValue.FromNumber(0.5)),
                new("NotARealParameter", FilterParameterValue.FromNumber(1)),
            ]),
            new SetChannelFilterCommand((ObjectId)1005U),
        ]);
        float[] later = new float[4];
        session.Render(1, 4, later);
        Assert.That(later, Is.EqualTo(new float[] { 0, 1, 0, 0 }));
        Assert.That(warnings, Has.Count.EqualTo(3),
            "absent stage, invalid partial batch and unbound ID must each diagnose");
    }

    [Test]
    public void FlattenedChildCommandTargetsRealPhysicalHostNotChildOwnerMemory()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ApplyScopedEvent(20, ChannelTarget.Physical(0),
        [
            new BeginFlattenedSourceVolumeCommand(90, 1),
            new SetChannelFilterCommand { Configuration = Echo(1006, 0.002) },
            new StartNoteCommand(PulseId)
            {
                ParentSourceScopes = new long[] { 90 },
            },
        ], physicalPlaybackOwner: 20);
        float[] first = new float[1];
        session.Render(0, 1, first);
        session.ApplyFlattenedScopeAction(90, NoteDisplacementAction.Cut);
        session.ApplyScopedEvent(21, ChannelTarget.Physical(0),
        [
            new StartNoteCommand(PulseId),
        ], physicalPlaybackOwner: 21);
        float[] rest = new float[4];
        session.Render(1, 4, rest);
        Assert.That(first[0], Is.EqualTo(1));
        Assert.That(rest[0], Is.GreaterThanOrEqualTo(1));
        Assert.That(rest[1], Is.GreaterThanOrEqualTo(1),
            "the child-selected host filter persists into unrelated owner 21");
    }

    [Test]
    public void ScopedVirtualNativeControlsDoNotCrossInvocationNamespaces()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ApplyScopedEvent(11, ChannelTarget.Virtual(7),
        [
            new SetChannelFilterCommand { Configuration = Echo(1007, 0.001) },
            new StartNoteCommand(PulseId),
        ]);
        session.ApplyScopedEvent(12, ChannelTarget.Virtual(7),
        [
            new SetChannelFilterCommand { Configuration = Echo(1008, 0.002) },
            new StartNoteCommand(PulseId),
        ]);
        session.ApplyLiveEvent(ChannelTarget.Virtual(7),
        [
            new StartNoteCommand(PulseId),
        ]);
        float[] pcm = new float[5];
        session.Render(0, 5, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 3, 1, 1, 0, 0 }));
    }

    [Test]
    public void ReplacingHostFilterStartsFreshDspAndDoesNotLeakOldDelay()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession session = Session(sounds);
        session.ApplyLiveEvent(ChannelTarget.Physical(0),
        [
            new SetChannelFilterCommand { Configuration = Echo(1009, 0.002) },
            new StartNoteCommand(PulseId),
        ]);
        session.Render(0, 1, new float[1]);
        session.ApplyLiveEvent(ChannelTarget.Physical(0),
        [
            new SetChannelFilterCommand { Configuration = Echo(1010, 0.001) },
        ]);
        float[] pcm = new float[4];
        session.Render(1, 4, pcm);
        Assert.That(pcm, Is.All.Zero);
    }

    [Test]
    public void StructuralChoiceRetuneResetsSaturatedStageWhileInvalidChoiceBatchDoesNot()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        FilterDefinition definition = new((ObjectId)1011U, "Ladder", [
            new FilterStageDefinition(1, "nonlinear", FilterKind.LadderSaturated),
        ]);
        FilterInstance instance = new(definition);
        instance.SetStageParameters(1, [
            new("CutoffHz", FilterParameterValue.FromNumber(100)),
            new("Resonance", FilterParameterValue.FromNumber(0.25)),
            new("Drive", FilterParameterValue.FromNumber(5)),
            new("Oversampling", FilterParameterValue.FromChoice("1x")),
        ]);

        PlaybackSession Create()
        {
            PlaybackSession playback = Session(sounds);
            playback.ApplyLiveEvent(ChannelTarget.Physical(0), [
                new SetChannelFilterCommand { Configuration = instance },
                new StartNoteCommand(PulseId),
            ]);
            return playback;
        }

        PlaybackSession baseline = Create();
        PlaybackSession changed = Create();
        float[] first = new float[1], comparison = new float[1];
        baseline.Render(0, 1, first);
        changed.Render(0, 1, comparison);
        Assert.That(first, Is.EqualTo(comparison));

        List<string> errors = [];
        changed.ChannelFilterCommandRejected = errors.Add;
        changed.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterParametersCommand(1, [
                new("Oversampling", FilterParameterValue.FromChoice("4x")),
                new("NoSuchParameter", FilterParameterValue.FromNumber(1)),
            ]),
        ]);
        float[] unchanged = new float[6], reference = new float[6];
        changed.Render(1, 6, unchanged);
        baseline.Render(1, 6, reference);
        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(unchanged, Is.EqualTo(reference).Within(1e-6f),
            "the invalid batch may not partially switch oversampling");

        PlaybackSession switched = Create();
        switched.Render(0, 1, new float[1]);
        switched.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterParametersCommand(1, [
                new("Oversampling", FilterParameterValue.FromChoice("4x")),
            ]),
        ]);
        float[] drained = new float[6];
        switched.Render(1, 6, drained);
        Assert.That(drained, Is.All.Zero,
            "valid structural choice invalidates the old ladder integrators");
    }

    [Test]
    public void SameFramePhysicalHostReplacementDoesNotReconfigureDisplacedNnaFork()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new LingeringPulseSound(8));
        PlaybackSession session = Session(sounds);
        session.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterCommand { Configuration = Echo(1012, 0.002) },
            new StartNoteCommand(PulseId),
        ]);
        float[] before = new float[1];
        session.Render(0, 1, before);
        session.ApplyLiveEvent(ChannelTarget.Physical(0), [
            // The first voice forks delay-two at this exact boundary.
            new StartNoteCommand(PulseId),
            // This new selection belongs to the continuing physical host.
            new SetChannelFilterCommand { Configuration = Echo(1013, 0.001) },
        ]);
        float[] after = new float[5];
        session.Render(1, 5, after);
        Assert.That(before, Is.EqualTo(new float[] { 1 }));
        Assert.That(after, Is.EqualTo(new float[] { 1, 2, 0, 0, 0 }),
            "virtual NNA retains the old delay-two history; the physical " +
            "host now independently applies its newly selected delay-one");
    }

    [Test]
    public void MultistageHostTextUpdatesPreserveHistoryAndIgnoreInvalidField()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        FilterDefinition definition = new((ObjectId)2001U, "Two-stage comb", [
            new FilterStageDefinition(2, "stage2", FilterKind.CombFeedforward),
            new FilterStageDefinition(20, "stage20", FilterKind.CombFeedforward),
        ]);
        FilterInstance initial = new(definition);
        initial.SetStageParameters(2, [
            new("DelaySeconds", FilterParameterValue.FromNumber(0.001)),
            new("Feedforward", FilterParameterValue.FromNumber(1)),
            new("Mix", FilterParameterValue.FromNumber(1)),
        ]);
        initial.SetStageParameters(20, [
            new("DelaySeconds", FilterParameterValue.FromNumber(0.002)),
            new("Feedforward", FilterParameterValue.FromNumber(1)),
            new("Mix", FilterParameterValue.FromNumber(1)),
        ]);
        PlaybackSession baseline = Session(sounds);
        PlaybackSession changed = Session(sounds);
        foreach (var session in new[] { baseline, changed })
        {
            session.ApplyLiveEvent(ChannelTarget.Physical(0), [
                new SetChannelFilterCommand { Configuration = initial },
                new StartNoteCommand(PulseId),
            ]);
        }
        baseline.Render(0, 1, new float[1]);
        changed.Render(0, 1, new float[1]);
        List<string> errors = [];
        changed.ChannelFilterCommandRejected = errors.Add;
        changed.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterAssignmentsCommand("""
                stage2.Feedforward = 0.5
                stage20.Mix = 1
                stage20.Nonexistent = 3
                """),
        ]);
        float[] unchanged = new float[7], reference = new float[7];
        changed.Render(1, 7, unchanged);
        baseline.Render(1, 7, reference);
        Assert.That(errors, Is.Empty,
            "invalid individual lines are not runtime diagnostics");
        Assert.That(unchanged, Is.Not.EqualTo(reference),
            "valid fields must commit even with another malformed stage property");

        PlaybackSession valid = Session(sounds);
        valid.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterCommand { Configuration = initial },
            new StartNoteCommand(PulseId),
        ]);
        valid.Render(0, 1, new float[1]);
        valid.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterAssignmentsCommand("""
                # selectively update a structural-free parameter
                stage2.Feedforward = 0.5
                stage20.Mix = 1
                """),
        ]);
        float[] edited = new float[7];
        valid.Render(1, 7, edited);
        Assert.Multiple(() =>
        {
            Assert.That(edited, Is.Not.EqualTo(reference),
                "valid multi-stage text produces an audible filter change");
            Assert.That(unchanged, Is.EqualTo(edited).Within(1e-6f),
                "the extra invalid stage parameter cannot suppress valid settings");
        });
    }

    [Test]
    public void EntirelyInvalidHostTextPreservesSelectedFilterAndExactHistory()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        PlaybackSession Make()
        {
            PlaybackSession session = Session(sounds);
            session.ApplyLiveEvent(ChannelTarget.Physical(0), [
                new SetChannelFilterCommand { Configuration = Echo(22211, 0.002) },
                new StartNoteCommand(PulseId),
            ]);
            session.Render(0, 1, new float[1]);
            return session;
        }
        PlaybackSession mixed = Make(), baseline = Make();
        List<string> warnings = [];
        mixed.ChannelFilterCommandRejected = warnings.Add;
        mixed.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterAssignmentsCommand("""
                echo.Unknown = 9
                echo.DelaySeconds = NaN
                echo.Feedforward = nonsense
                other.Mix = 0
                """),
        ]);
        float[] actual = new float[8], expected = new float[8];
        mixed.Render(1, actual.Length, actual);
        baseline.Render(1, expected.Length, expected);
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Is.Empty);
            Assert.That(actual, Is.EqualTo(expected),
                "an all-invalid command must preserve the very same DSP history");
        });
    }

    [Test]
    public void UnsupportedNyquistTextValueDoesNotSuppressSupportedHostMode()
    {
        TestResolver sounds = new();
        sounds.Add(PulseId, new PulseSound());
        FilterDefinition definition = new((ObjectId)81117U, "One pole", [
            new FilterStageDefinition(1, "pole", FilterKind.OnePole),
        ]);
        FilterInstance initial = new(definition);
        initial.SetStageParameter(1, "CutoffHz",
            FilterParameterValue.FromNumber(100));

        PlaybackSession Make()
        {
            PlaybackSession session = Session(sounds);
            session.ApplyLiveEvent(ChannelTarget.Physical(0), [
                new SetChannelFilterCommand { Configuration = initial },
                new StartNoteCommand(PulseId),
            ]);
            session.Render(0, 1, new float[1]);
            return session;
        }
        PlaybackSession mixed = Make(), typed = Make(), baseline = Make();
        List<string> warnings = [];
        mixed.ChannelFilterCommandRejected = warnings.Add;
        mixed.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterAssignmentsCommand("""
                pole.CutoffHz = 700
                pole.Mode = HighPass
                pole.CutoffHz = not-a-number
                nonexistent.CutoffHz = 300
                """),
        ]);
        typed.ApplyLiveEvent(ChannelTarget.Physical(0), [
            new SetChannelFilterParametersCommand(1, [
                new("Mode", FilterParameterValue.FromChoice("HighPass")),
            ]),
        ]);
        float[] actual = new float[8], expected = new float[8],
            unchanged = new float[8];
        mixed.Render(1, 8, actual);
        typed.Render(1, 8, expected);
        baseline.Render(1, 8, unchanged);
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Is.Empty);
            Assert.That(actual, Is.EqualTo(expected).Within(1e-6f),
                "the unsupported cutoff above Nyquist is dropped at DSP preflight");
            Assert.That(actual, Is.Not.EqualTo(unchanged),
                "the independent valid choice still changes audible DSP");
        });
    }

    [Test]
    public void PersistentHostEnvelopeMatchesFramewiseChannelParametersAcrossNoteOffAndNewNote()
    {
        static NoteSchedule Make(bool useEnvelope)
        {
            List<NoteEvent> events = [
                Event(0, 0, new SetChannelFilterCommand
                {
                    Configuration = Echo(3100, 0.001),
                }, new StartNoteCommand(PulseId)),
                Event(1, 0, new NoteOffCommand()),
                Event(3, 0, new StartNoteCommand(PulseId)),
                Event(6, 0, new StartNoteCommand(PulseId)),
            ];
            if (useEnvelope)
                events.Add(Event(0, 0,
                    new SetChannelFilterParameterEnvelopeCommand(
                        1, "Feedforward", (ObjectId)3101U)));
            else
                for (int frame = 0; frame < 9; frame++)
                    events.Add(Event(frame, 0,
                        new SetChannelFilterParametersCommand(1, [
                            new("Feedforward", FilterParameterValue.FromNumber(
                                0.2 + frame * 0.1)),
                        ])));
            return Schedule([.. events]);
        }

        PlaybackSession MakeSession(bool binding)
        {
            TestResolver resolver = new();
            resolver.Add(PulseId, new PulseSound());
            resolver.AddCurve((ObjectId)3101U, new RampCurve());
            return Session(resolver, Make(binding));
        }

        PlaybackSession automated = MakeSession(true);
        PlaybackSession typed = MakeSession(false);
        PlaybackSession partitioned = MakeSession(true);
        float[] actual = new float[9], reference = new float[9],
            chunks = new float[9];
        automated.Render(0, 9, actual);
        typed.Render(0, 9, reference);
        partitioned.Render(0, 2, chunks.AsSpan(0, 2));
        partitioned.Render(2, 3, chunks.AsSpan(2, 3));
        partitioned.Render(5, 4, chunks.AsSpan(5));
        Assert.That(chunks, Is.EqualTo(actual).Within(1e-6f));
        Assert.That(actual, Is.EqualTo(reference).Within(1e-6f),
            "host envelope keeps its absolute clock across Note Off and notes");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ChannelEnvelopeDetachmentRestoresLatestAuthoredBase(bool textAssignment)
    {
        TestResolver resolver = new();
        resolver.Add(PulseId, new PulseSound());
        resolver.AddCurve((ObjectId)3101U, new FixedCurve(0.5));
        PlaybackSession bound = Session(resolver, Schedule(
            Event(0, 0, new SetChannelFilterCommand
            {
                Configuration = Echo(3102, 0.001),
            }, new SetChannelFilterParameterEnvelopeCommand(
                1, "Feedforward", (ObjectId)3101U),
                new StartNoteCommand(PulseId)),
            Event(3, 0, textAssignment
                ? new SetChannelFilterAssignmentsCommand("delay.Feedforward = 0.8")
                : new SetChannelFilterParametersCommand(1, [
                    new("Feedforward", FilterParameterValue.FromNumber(0.8)),
                ])),
            Event(5, 0, new SetChannelFilterParameterEnvelopeCommand(
                1, "Feedforward"), new StartNoteCommand(PulseId))));
        float[] first = new float[5], after = new float[5];
        bound.Render(0, 5, first);
        bound.Render(5, 5, after);
        // A clean comparison at the exact detach boundary: a deliberate
        // channel-output typed retune to the authored value must match.
        PlaybackSession reference = Session(resolver, Schedule(
            Event(0, 0, new SetChannelFilterCommand
            {
                Configuration = Echo(3103, 0.001),
            }, new SetChannelFilterParametersCommand(1, [
                new("Feedforward", FilterParameterValue.FromNumber(0.5)),
            ]), new StartNoteCommand(PulseId)),
            Event(5, 0, new SetChannelFilterParametersCommand(1, [
                new("Feedforward", FilterParameterValue.FromNumber(0.8)),
            ]), new StartNoteCommand(PulseId))));
        float[] baseline = new float[10];
        reference.Render(0, 10, baseline);
        Assert.That(after, Is.EqualTo(baseline.AsSpan(5).ToArray()).Within(1e-5f));
    }

    [Test]
    public void InvalidChannelEnvelopeIsAtomicAndFutureInvalidSamplesWarnOnce()
    {
        TestResolver resolver = new();
        resolver.Add(PulseId, new PulseSound());
        resolver.AddCurve((ObjectId)3101U, new FixedCurve(0.5));
        resolver.AddCurve((ObjectId)3104U, new OverflowCurve());
        PlaybackSession session = Session(resolver, Schedule(
            Event(0, 0, new SetChannelFilterParameterEnvelopeCommand(
                1, "Feedforward", (ObjectId)3101U),
                new SetChannelFilterCommand
                {
                    Configuration = Echo(3105, 0.001),
                },
                new SetChannelFilterParameterEnvelopeCommand(
                    1, "DelaySeconds", (ObjectId)3101U),
                new SetChannelFilterParameterEnvelopeCommand(
                    999, "Feedforward", (ObjectId)3101U),
                new SetChannelFilterParameterEnvelopeCommand(
                    1, "Feedforward", (ObjectId)3104U),
                new StartNoteCommand(PulseId))));
        List<string> warnings = [];
        session.ChannelFilterCommandRejected = warnings.Add;
        float[] pcm = new float[15];
        session.Render(0, pcm.Length, pcm);
        Assert.That(warnings, Has.Count.EqualTo(4),
            "missing host, structural and missing stage bind, and one invalid sample");
        Assert.That(pcm.All(float.IsFinite), Is.True);
    }

    [Test]
    public void FirChannelEnvelopeBindingAndDetachmentRequireExplicitOffPcmPreparation()
    {
        FilterDefinition definition = new((ObjectId)3200U, "Fir", [
            new FilterStageDefinition(1, "low", FilterKind.FirLowPass),
        ]);
        FilterInstance authored = new(definition);
        authored.SetStageParameters(1, [
            new("TapCount", FilterParameterValue.FromNumber(31)),
            new("TransitionWidthHz", FilterParameterValue.FromNumber(25)),
            new("CutoffHz", FilterParameterValue.FromNumber(100)),
            new("PhaseResponse", FilterParameterValue.FromChoice("Linear")),
        ]);

        ChannelOutputFilterState plain = new(authored, Rate, 1);
        ChannelOutputFilterState bound = new ChannelOutputFilterState(
            authored, Rate, 1).PrepareParameterEnvelopeUpdate(
                1, "CutoffHz", new FixedCurve(210), 0);
        float[] a = new float[7], b = new float[7];
        a[0] = b[0] = 1;
        bound.ProcessInterleaved(a, 0, null);
        plain.ProcessInterleaved(b, 0, null);
        Assert.That(a, Is.EqualTo(b).Within(1e-7f),
            "binding cannot publish an FIR kernel before off-PCM preparation");
        Assert.That(bound.TryPreparePendingFirs(), Is.True);

        ChannelOutputFilterState preparedReference = plain.PrepareParameterUpdate(
            1, [new("CutoffHz", FilterParameterValue.FromNumber(210))], 7);
        float[] after = new float[10], expected = new float[10];
        after[0] = expected[0] = 0.5f;
        bound.ProcessInterleaved(after, 7, null);
        preparedReference.ProcessInterleaved(expected, 7, null);
        Assert.That(after, Is.EqualTo(expected).Within(1e-6f));

        ChannelOutputFilterState detached = bound.PrepareParameterEnvelopeUpdate(
            1, "CutoffHz", null, 17);
        float[] beforeReprepare = new float[7], stillAccepted = new float[7];
        beforeReprepare[0] = stillAccepted[0] = 1;
        detached.ProcessInterleaved(beforeReprepare, 17, null);
        bound.ProcessInterleaved(stillAccepted, 17, null);
        Assert.That(beforeReprepare, Is.EqualTo(stillAccepted).Within(1e-6f),
            "detaching FIR must hold the accepted kernel until its base is prepared");
        Assert.That(detached.TryPreparePendingFirs(), Is.True);
    }

    [Test]
    public void ScopedVirtualEnvelopesAndUnscopedHostStayIndependent()
    {
        PlaybackSession Make(bool useEnvelopes)
        {
            TestResolver resolver = new();
            resolver.Add(PulseId, new PulseSound());
            resolver.AddCurve((ObjectId)3110U, new FixedCurve(0.2));
            resolver.AddCurve((ObjectId)3111U, new FixedCurve(0.8));
            PlaybackSession session = Session(resolver);
            session.ApplyScopedEvent(11, ChannelTarget.Virtual(7),
            [
                new SetChannelFilterCommand { Configuration = Echo(3112, 0.001) },
                useEnvelopes
                    ? new SetChannelFilterParameterEnvelopeCommand(1,
                        "Feedforward", (ObjectId)3110U)
                    : new SetChannelFilterParametersCommand(1, [
                        new("Feedforward", FilterParameterValue.FromNumber(0.2)),
                    ]),
                new StartNoteCommand(PulseId),
            ]);
            session.ApplyScopedEvent(12, ChannelTarget.Virtual(7),
            [
                new SetChannelFilterCommand { Configuration = Echo(3113, 0.001) },
                useEnvelopes
                    ? new SetChannelFilterParameterEnvelopeCommand(1,
                        "Feedforward", (ObjectId)3111U)
                    : new SetChannelFilterParametersCommand(1, [
                        new("Feedforward", FilterParameterValue.FromNumber(0.8)),
                    ]),
                new StartNoteCommand(PulseId),
            ]);
            session.ApplyLiveEvent(ChannelTarget.Virtual(7),
                [new StartNoteCommand(PulseId)]);
            return session;
        }
        float[] actual = new float[4], expected = new float[4];
        Make(true).Render(0, 4, actual);
        Make(false).Render(0, 4, expected);
        Assert.That(actual, Is.EqualTo(expected).Within(1e-6f));
        Assert.That(actual[0], Is.EqualTo(3));
    }

    [Test]
    public void FlattenedChildCancellationDoesNotRemovePhysicalHostEnvelope()
    {
        PlaybackSession Make(bool envelope)
        {
            TestResolver resolver = new();
            resolver.Add(PulseId, new PulseSound());
            resolver.AddCurve((ObjectId)3115U, new FixedCurve(0.4));
            PlaybackSession session = Session(resolver);
            session.ApplyScopedEvent(21, ChannelTarget.Physical(0),
            [
                new BeginFlattenedSourceVolumeCommand(90, 1),
                new SetChannelFilterCommand { Configuration = Echo(3116, 0.001) },
                envelope
                    ? new SetChannelFilterParameterEnvelopeCommand(
                        1, "Feedforward", (ObjectId)3115U)
                    : new SetChannelFilterParametersCommand(1, [
                        new("Feedforward", FilterParameterValue.FromNumber(0.4)),
                    ]),
                new StartNoteCommand(PulseId) {
                    ParentSourceScopes = new long[] { 90 },
                },
            ], physicalPlaybackOwner: 21);
            session.Render(0, 1, new float[1]);
            session.ApplyFlattenedScopeAction(90, NoteDisplacementAction.Cut);
            session.ApplyScopedEvent(22, ChannelTarget.Physical(0),
                [new StartNoteCommand(PulseId)], physicalPlaybackOwner: 22);
            return session;
        }
        float[] a = new float[4], b = new float[4];
        Make(true).Render(1, 4, a);
        Make(false).Render(1, 4, b);
        Assert.That(a, Is.EqualTo(b).Within(1e-6f));
    }

    private sealed class FixedCurve(double value) : IEnvelopeCurve
    {
        public double GetValue(long frame, int sampleRate, long? off) => value;
    }
    private sealed class RampCurve : IEnvelopeCurve
    {
        public double GetValue(long frame, int sampleRate, long? off)
            => 0.2 + frame * 0.1;
    }
    private sealed class OverflowCurve : IEnvelopeCurve
    {
        public double GetValue(long frame, int sampleRate, long? off)
            => frame <= 0 ? 0.5 : double.NaN;
    }

    private static FilterInstance Echo(uint id, double seconds)
    {
        FilterDefinition definition = new((ObjectId)id, "Echo", [
            new FilterStageDefinition(1, "delay", FilterKind.CombFeedforward),
        ]);
        FilterInstance result = new(definition);
        result.SetStageParameters(1, [
            new("DelaySeconds", FilterParameterValue.FromNumber(seconds)),
            new("Feedforward", FilterParameterValue.FromNumber(1)),
            new("Mix", FilterParameterValue.FromNumber(1)),
        ]);
        return result;
    }

    private static PlaybackSession Session(
        TestResolver resolver, NoteSchedule? schedule = null)
        => new(new RenderContext(new RenderConfiguration(
                Rate, [new OutputChannelConfiguration(Vector3.Zero,
                    positionalImportance: 0)])),
            schedule ?? Schedule(), resolver)
        { NoteFilterEnvelopeResolver = resolver };

    private static NoteSchedule Schedule(params NoteEvent[] events)
    {
        NoteScheduleBuilder builder = new();
        foreach (NoteEvent note in events) builder.Append(note);
        return builder.Freeze();
    }

    private static NoteEvent Event(int ms, int channel, params NoteCommand[] cmds)
        => new(new MusicalTime(TimeSpan.FromMilliseconds(ms), 0),
            ChannelTarget.Physical(channel), cmds);

    private sealed class ProbeState : SoundState { }

    private sealed class PulseSound : ISound
    {
        private readonly bool _continue;
        public PulseSound(bool continueOnDisplacement = false)
            => _continue = continueOnDisplacement;
        public NoteConfigurationSnapshot SnapshotNoteConfiguration()
            => new(_continue ? NewNotePolicy.Continue : NewNotePolicy.Cut);
        public SoundState CreateState() => new ProbeState();
        public long? GetEndFrameExclusive(RenderContext context, SoundState state) => 1;
        public void Render(RenderContext context, SoundState state,
            long startFrame, int frameCount, Span<float> destination)
        {
            if (startFrame == 0 && frameCount > 0) destination[0] += 1;
        }
    }

    private sealed class LingeringPulseSound : ISound
    {
        private readonly int _sourceFrames;
        public LingeringPulseSound(int sourceFrames) => _sourceFrames = sourceFrames;
        public NoteConfigurationSnapshot SnapshotNoteConfiguration()
            => new(NewNotePolicy.Continue);
        public SoundState CreateState() => new ProbeState();
        public long? GetEndFrameExclusive(RenderContext context, SoundState state)
            => _sourceFrames;
        public void Render(RenderContext context, SoundState state,
            long startFrame, int frameCount, Span<float> destination)
        {
            if (startFrame == 0 && frameCount > 0)
                destination[0] += 1;
        }
    }

    private sealed class HeldSound : ISound
    {
        public NoteConfigurationSnapshot SnapshotNoteConfiguration()
            => new(NewNotePolicy.Continue);
        public SoundState CreateState() => new ProbeState();
        public long? GetEndFrameExclusive(RenderContext context, SoundState state) => 6;
        public void Render(RenderContext context, SoundState state,
            long startFrame, int frameCount, Span<float> destination)
            => destination.Fill(1f);
    }

    private sealed class TestResolver : ISoundResolver, IEnvelopeCurveResolver
    {
        private readonly Dictionary<ObjectId, ISound> _sounds = [];
        private readonly Dictionary<ObjectId, IEnvelopeCurve> _curves = [];
        public void Add(ObjectId id, ISound sound) => _sounds[id] = sound;
        public void AddCurve(ObjectId id, IEnvelopeCurve curve) => _curves[id] = curve;
        public bool TryResolve(ObjectId id, out IEnvelopeCurve? curve)
            => _curves.TryGetValue(id, out curve);
        public bool TryResolve(ObjectId id, bool mixdown, out ISound? sound)
            => _sounds.TryGetValue(id, out sound);
    }
}
