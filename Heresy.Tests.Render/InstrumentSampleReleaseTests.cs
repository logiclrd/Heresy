using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;

using Heresy.Core.Assets;
using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.Instruments;
using Heresy.Render.Playback;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class InstrumentSampleReleaseTests
{
    private static readonly ObjectId SampleId = (ObjectId)10U;
    private static readonly ObjectId InnerId = (ObjectId)11U;
    private static readonly ObjectId OuterId = (ObjectId)12U;
    private static readonly ObjectId EnvelopeId = (ObjectId)13U;

    [Test]
    public void OuterInstrumentVolumeReleaseSustainsSampleChosenByInnerInstrument()
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        InstrumentSound inner = Instrument(InnerId, SampleId, null, sounds);
        sounds.Add(InnerId, inner);
        InstrumentSound outer = Instrument(OuterId, InnerId,
            TimeSpan.FromMilliseconds(4), sounds);
        sounds.Add(OuterId, outer);

        PlaybackSession session = Session(
            Schedule(
                Event(0, 0, new StartNoteCommand(OuterId)),
                Event(2, 0, new NoteOffCommand())),
            sounds);
        float[] pcm = new float[9];

        session.Render(0, 9, pcm);

        Assert.That(pcm,
            Is.EqualTo(new float[] { 1f, 1f, 1f, 0.75f, 0.5f,
                0.25f, 0f, 0f, 0f }).Within(1e-6f));
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null,
            "The Instrument's release must retire its terminal sample at frame 6.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DirectSampleCutsButUnenvelopedInstrumentFadesAtNoteOff(
        bool useInstrument)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        if (useInstrument)
            sounds.Add(InnerId, Instrument(InnerId, SampleId, null, sounds));

        PlaybackSession session = Session(
            Schedule(
                Event(0, 0, new StartNoteCommand(
                    useInstrument ? InnerId : SampleId)),
                Event(2, 0, new NoteOffCommand())),
            sounds);
        float[] pcm = new float[104];

        session.Render(0, pcm.Length, pcm);

        for (int i = 0; i < pcm.Length; i++)
        {
            double expected = i < 2 ? 1 : useInstrument ? Math.Max(0, 1 - (i - 2) / 100.0) : 0;
            Assert.That(pcm[i], Is.EqualTo(expected).Within(1e-6), "frame " + i);
        }
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    [Test]
    public void DirectAndInstrumentInvocationsOfSameSampleHaveIndependentNoteOffPolicies()
    {
        TestSoundResolver sounds = new();
        SampleSound commonSample = LoopingSample();
        sounds.Add(SampleId, commonSample);
        sounds.Add(OuterId, Instrument(OuterId, SampleId,
            TimeSpan.FromMilliseconds(4), sounds));

        PlaybackSession session = Session(
            Schedule(
                Event(0, 0, new StartNoteCommand(SampleId)),
                Event(0, 1, new StartNoteCommand(OuterId)),
                Event(2, 0, new NoteOffCommand()),
                Event(2, 1, new NoteOffCommand())),
            sounds);
        float[] pcm = new float[8];

        session.Render(0, pcm.Length, pcm);

        Assert.That(pcm,
            Is.EqualTo(new float[] { 2f, 2f, 1f, 0.75f,
                0.5f, 0.25f, 0f, 0f }).Within(1e-6f),
            "The direct sample must cut on Note Off while the same " +
            "SampleSound object's Instrument invocation still releases.");
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
        Assert.That(session.GetChannelState(1).CurrentVoice, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ZeroReleaseInstrumentSampleOffRetiresAtExactFrame(
        bool virtualTarget)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, Instrument(OuterId, SampleId,
            TimeSpan.Zero, sounds));
        PlaybackSession session = Session(Schedule(), sounds);
        ChannelTarget target = virtualTarget
            ? ChannelTarget.Virtual(7)
            : ChannelTarget.Physical(0);

        session.ApplyLiveEvent(target, [new StartNoteCommand(OuterId)]);
        float[] beforeOff = new float[2];
        session.Render(0, 2, beforeOff);
        Assert.That(beforeOff, Is.EqualTo(new float[] { 1f, 1f }));

        session.ApplyLiveEvent(target, [new NoteOffCommand()]);
        if (!virtualTarget)
            Assert.That(session.GetChannelState(0).CurrentVoice,
                Is.Null, "A zero-release voice must retire at the Off frame.");

        session.EndInput();
        Assert.That(session.IsQuiescent, Is.True,
            "The finished physical/virtual sample must not linger until a later render call.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ZeroReleaseInstrumentSampleRetiresAtEndInputWithoutExtraRender(
        bool virtualTarget)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, Instrument(OuterId, SampleId,
            TimeSpan.Zero, sounds));
        PlaybackSession session = Session(Schedule(), sounds);
        ChannelTarget target = virtualTarget
            ? ChannelTarget.Virtual(7)
            : ChannelTarget.Physical(0);

        session.ApplyLiveEvent(target, [new StartNoteCommand(OuterId)]);
        session.Render(0, 2, new float[2]);
        session.EndInput();

        Assert.That(session.IsQuiescent, Is.True,
            "EndInput must synchronously retire a zero-release Instrument sample.");
        if (!virtualTarget)
            Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    [Test]
    public void NnaOffMigratedInstrumentSampleFinishesVolumeReleaseAlongsideReplacement()
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample(NewNotePolicy.Off));
        sounds.Add(OuterId, Instrument(OuterId, SampleId,
            TimeSpan.FromMilliseconds(4), sounds));

        PlaybackSession session = Session(
            Schedule(
                Event(0, 0, new StartNoteCommand(OuterId)),
                Event(2, 0, new StartNoteCommand(OuterId))),
            sounds);
        float[] pcm = new float[9];

        session.Render(0, 4, pcm.AsSpan(0, 4));
        Assert.That(session.VirtualVoices, Has.Count.EqualTo(1),
            "The first sample must migrate and release when displaced.");
        session.Render(4, 5, pcm.AsSpan(4, 5));

        Assert.That(pcm, Is.EqualTo(new float[]
        {
            1f, 1f, 2f, 1.75f, 1.5f, 1.25f, 1f, 1f, 1f,
        }).Within(1e-6f));
        Assert.That(session.VirtualVoices, Is.Empty,
            "The migrated old sample retires at its own node-envelope release end.");
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Not.Null,
            "The replacement remains playing after the old release ends.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NonzeroVolumeEndpointFinishesBeforeSecondaryFade(bool splitBlocks)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        var definition = new InstrumentDefinition(OuterId, "Instrument")
        { NnaFadeDuration = TimeSpan.FromMilliseconds(4) };
        var curve = new NodeEnvelopeDefinition(EnvelopeId, "Volume");
        curve.ReplaceCurve([new(TimeSpan.Zero, 1), new(TimeSpan.FromMilliseconds(4), 0.5)],
            0, 0, EnvelopeSustainLoopMode.Forward);
        var envelopes = new TestEnvelopeResolver();
        envelopes.Add(EnvelopeId, new NodeEnvelopeCurve(curve));
        definition.ToneSpecifications.Add(new ToneSpecification
        { SourceId = SampleId, VolumeEnvelopeId = EnvelopeId });
        definition.ToneTable.Add(0);
        sounds.Add(OuterId, new InstrumentSound(definition, sounds, envelopes));
        var session = Session(Schedule(
            Event(0, 0, new StartNoteCommand(OuterId)),
            Event(2, 0, new NoteOffCommand()),
            Event(4, 0, new NoteOffCommand())), sounds);
        float[] pcm = new float[13];
        if (splitBlocks)
        {
            for (int i = 0; i < pcm.Length; i++)
                session.Render(i, 1, pcm.AsSpan(i, 1));
        }
        else session.Render(0, pcm.Length, pcm);
        // The exact final node sample (frame 6) belongs to Release.
        // Fade begins at its exclusive boundary (7) with unit gain.
        Assert.That(pcm, Is.EqualTo(new float[]
        { 1, 1, 1, .875f, .75f, .625f, .5f, .5f, .375f, .25f, .125f, 0, 0 }).Within(1e-6));
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    private static InstrumentSound WithVolumeCurve(TestSoundResolver sounds, IEnvelopeCurve? curve)
    {
        var definition = new InstrumentDefinition(OuterId, "Independent Fade")
        { NnaFadeDuration = TimeSpan.FromMilliseconds(4) };
        var envelopes = new TestEnvelopeResolver();
        if (curve is not null) envelopes.Add(EnvelopeId, curve);
        definition.ToneSpecifications.Add(new ToneSpecification
        { SourceId = SampleId, VolumeEnvelopeId = curve is null ? null : EnvelopeId });
        definition.ToneTable.Add(0);
        return new InstrumentSound(definition, sounds, envelopes);
    }

    private static NodeEnvelopeCurve HalfVolumeCurve(EnvelopeSustainLoopMode mode)
    {
        var curve = new NodeEnvelopeDefinition(EnvelopeId, "Half volume");
        curve.ReplaceCurve([new(TimeSpan.Zero, 1), new(TimeSpan.FromMilliseconds(4), 0.5)],
            0, 0, mode);
        return new NodeEnvelopeCurve(curve);
    }

    [Test]
    public void PausingReleaseDefersSecondaryFadeUntilEnvelopeCompletes()
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, WithVolumeCurve(sounds, HalfVolumeCurve(EnvelopeSustainLoopMode.Forward)));
        var session = Session(Schedule(
            Event(0, 0, new StartNoteCommand(OuterId)),
            Event(2, 0, new NoteOffCommand()),
            Event(4, 0, new SetEnvelopeEnabledCommand(EnvelopeTarget.Volume, false)),
            Event(8, 0, new SetEnvelopeEnabledCommand(EnvelopeTarget.Volume, true)),
            Event(12, 0, new SetEnvelopeEnabledCommand(EnvelopeTarget.Volume, false))), sounds);
        float[] pcm = new float[17];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
        { 1, 1, 1, .875f, .75f, .75f, .75f, .75f, .75f, .625f,
            .5f, .5f, .375f, .25f, .125f, 0, 0 }).Within(1e-6));
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    [TestCase(2, false)]
    [TestCase(7, true)]
    public void ReconstructedOffConsumesElapsedReleaseAndFade(int elapsed, bool withEnvelope)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, WithVolumeCurve(sounds,
            withEnvelope ? HalfVolumeCurve(EnvelopeSustainLoopMode.Forward) : null));
        var session = Session(Schedule(Event(0, 0, new StartNoteCommand(OuterId))), sounds);
        session.Render(0, 2, new float[2]);
        // Exercise the voice-local elapsed release projection directly,
        // not the removed private PCM inherited lifecycle API. Keep this
        // test-only access until the friend-assembly cleanup (#86).
        PlaybackVoice voice = session.GetChannelState(0).CurrentVoice!;
        var applyOff = typeof(PlaybackVoice).GetMethod("ApplyNoteOff",
            BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
            types: [typeof(long), typeof(int), typeof(long)], modifiers: null)!;
        applyOff.Invoke(voice, [session.NextFrame, session.SampleRate, (long)elapsed]);
        Assert.That(session.InputEnded, Is.False);
        session.EndInput(); // A second Off must not restart the projected release.
        Assert.That(session.InputEnded, Is.True);
        Assert.That(session.IsQuiescent, Is.False);
        float[] pcm = new float[4];
        session.Render(2, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(withEnvelope
            ? new float[] { .25f, .125f, 0, 0 }
            : new float[] { .5f, .25f, 0, 0 }).Within(1e-6));
        Assert.That(session.IsQuiescent, Is.True);
    }

    [Test]
    public void FinishedNonSustainingEnvelopeFadesImmediatelyOnOff()
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, WithVolumeCurve(sounds, HalfVolumeCurve(EnvelopeSustainLoopMode.None)));
        var session = Session(Schedule(
            Event(0, 0, new StartNoteCommand(OuterId)),
            Event(6, 0, new NoteOffCommand())), sounds);
        float[] pcm = new float[12];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
        { 1, .875f, .75f, .625f, .5f, .5f, .5f, .375f, .25f, .125f, 0, 0 }).Within(1e-6));
    }

    [Test]
    public void UnboundedScriptReleaseDoesNotInventSecondaryFadeDeadline()
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, WithVolumeCurve(sounds,
            new ScriptEnvelopeCurve((_, off) => off < 0 ? 1 : .5, null)));
        var session = Session(Schedule(
            Event(0, 0, new StartNoteCommand(OuterId)),
            Event(2, 0, new NoteOffCommand())), sounds);
        float[] pcm = new float[12];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
        { 1, 1, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f }).Within(1e-6));
        session.EndInput();
        session.CutIndefiniteActiveVoicesAfterEndInput();
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    [Test]
    public void NaturalSampleExhaustionCanEndFadeEarly()
    {
        TestSoundResolver sounds = new();
        SampleDefinition sample = new(SampleId, "Finite PCM", new ExternalAssetReference("pcm.raw"));
        sounds.Add(SampleId, new SampleSound(sample, new MemorySampleData(1000, 1, [1f, 1f, 1f, 1f])));
        sounds.Add(OuterId, WithVolumeCurve(sounds, null));
        var session = Session(Schedule(
            Event(0, 0, new StartNoteCommand(OuterId)),
            Event(2, 0, new NoteOffCommand())), sounds);
        float[] pcm = new float[8];
        session.Render(0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 1, 1, 1, .75f, 0, 0, 0, 0 }).Within(1e-6));
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    [Test]
    public void RetriggerClearsIndependentFadeAndStartsFreshRelease()
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        sounds.Add(OuterId, WithVolumeCurve(sounds, null));
        var session = Session(Schedule(
            Event(0, 0, new StartNoteCommand(OuterId)),
            Event(2, 0, new NoteOffCommand()),
            Event(4, 0, new RetriggerCurrentVoiceCommand(0)),
            Event(6, 0, new NoteOffCommand())), sounds);
        float[] pcm = new float[12];
        session.Render(0, pcm.Length, pcm);
        float[] expected = [1, 1, 1, .75f, 1, 1, 1, .75f, .5f, .25f, 0, 0];
        // Retrigger preserves the renderer's ordinary cut anti-click tail:
        // the outgoing release waveform's final two frames were 1 and .75.
        var tail = new AntiClickTail(1, 1000);
        tail.AddCut([1f], [.75f], havePrevious: true);
        for (int i = 4; i < expected.Length; i++)
            tail.RenderFrame(expected.AsSpan(i, 1));
        Assert.That(pcm, Is.EqualTo(expected).Within(1e-6));
    }

    [TestCase(false, InstrumentNnaAction.Off, false)]
    [TestCase(true, InstrumentNnaAction.Off, false)]
    [TestCase(false, InstrumentNnaAction.Fade, false)]
    [TestCase(true, InstrumentNnaAction.Fade, false)]
    [TestCase(false, InstrumentNnaAction.Continue, true)]
    [TestCase(true, InstrumentNnaAction.Continue, true)]
    public void DisplacementUsesIndependentFadeButOnlyOffReleasesEnvelope(
        bool scripted, InstrumentNnaAction action, bool s76)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        var silent = new SampleDefinition(InnerId, "Silent", new ExternalAssetReference("silent.raw"))
        { Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4) };
        sounds.Add(InnerId, new SampleSound(silent, new MemorySampleData(1000, 1, [0f, 0f, 0f, 0f])));

        var node = new NodeEnvelopeDefinition(EnvelopeId, "Varying sustain");
        node.ReplaceCurve([new(TimeSpan.Zero, .25), new(TimeSpan.FromMilliseconds(4), 1),
            new(TimeSpan.FromMilliseconds(8), .5)], 0, 1, EnvelopeSustainLoopMode.PingPong);
        var envelopes = new TestEnvelopeResolver();
        envelopes.Add(EnvelopeId, new NodeEnvelopeCurve(node));
        var tone = new ToneSpecification
        {
            SourceId = SampleId, VolumeEnvelopeId = EnvelopeId,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Continue, TimeSpan.FromMilliseconds(4)),
        };
        InstrumentSound instrument;
        if (scripted)
        {
            var definition = new ScriptInstrumentDefinition(OuterId, "Script")
            { NnaFadeDuration = TimeSpan.FromMilliseconds(40) };
            definition.ToneSpecifications.Add(tone);
            instrument = new InstrumentSound(_ => tone, sounds, envelopes,
                (pitch, selected) => definition.ResolveNna(pitch, selected, _ => action),
                selected => definition.ResolveReleaseFadeDuration(selected));
        }
        else
        {
            var definition = new InstrumentDefinition(OuterId, "Data")
            { NnaFadeDuration = TimeSpan.FromMilliseconds(40), NnaOverride = (InstrumentNnaOverride)action };
            definition.ToneSpecifications.Add(tone);
            definition.ToneTable.Add(0);
            instrument = new InstrumentSound(definition, sounds, envelopes);
        }
        sounds.Add(OuterId, instrument);

        PlaybackSession session = Session(Schedule(), sounds);
        var target = ChannelTarget.Physical(0);
        session.ApplyLiveEvent(target, [new StartNoteCommand(OuterId)]);
        float[] pcm = new float[15];
        session.Render(0, 2, pcm.AsSpan(0, 2));
        if (s76)
            session.ApplyLiveEvent(target, [new SetCurrentVoiceDisplacementActionCommand(NoteDisplacementAction.Fade)]);
        session.ApplyLiveEvent(target, [new StartNoteCommand(InnerId)]);
        Assert.That(session.VirtualVoices, Has.Count.EqualTo(1));
        var old = session.VirtualVoices[0];
        bool off = action == InstrumentNnaAction.Off;
        Assert.That(old.SoundState.NoteOffTime.HasValue, Is.EqualTo(off));
        if (!off)
            Assert.That(old.FadeEndFrameExclusive, Is.EqualTo(6));
        session.Render(2, pcm.Length - 2, pcm.AsSpan(2));

        float[] expected = off
            ? [.25f, .4375f, .625f, .8125f, 1, .875f, .75f, .625f, .5f, .5f, .375f, .25f, .125f, 0, 0]
            : [.25f, .4375f, .625f, .8125f * .75f, .5f, .8125f * .25f, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.That(pcm, Is.EqualTo(expected).Within(1e-6));
        Assert.That(session.VirtualVoices, Is.Empty);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ExplicitZeroFadeOffRetiresAfterVolumeReleaseOnly(bool scripted, bool envelope)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        var tone = new ToneSpecification { SourceId = SampleId,
            VolumeEnvelopeId = envelope ? EnvelopeId : null,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Off, TimeSpan.Zero) };
        var envelopes = new TestEnvelopeResolver();
        var node = new NodeEnvelopeDefinition(EnvelopeId, "Residual gain");
        node.ReplaceCurve([new(TimeSpan.Zero, 1),
            new(TimeSpan.FromMilliseconds(4), .5)], 0, 0, EnvelopeSustainLoopMode.Forward);
        envelopes.Add(EnvelopeId, new NodeEnvelopeCurve(node));
        InstrumentSound sound;
        if (scripted)
        {
            var definition = new ScriptInstrumentDefinition(OuterId, "Script");
            definition.ToneSpecifications.Add(tone);
            sound = new InstrumentSound(_ => tone, sounds, envelopes,
                (pitch, selected) => definition.ResolveNna(pitch, selected),
                selected => definition.ResolveReleaseFadeDuration(selected));
        }
        else
        {
            var definition = new InstrumentDefinition(OuterId, "Data");
            definition.ToneSpecifications.Add(tone);
            definition.ToneTable.Add(0);
            sound = new InstrumentSound(definition, sounds, envelopes);
        }
        sounds.Add(OuterId, sound);
        Assert.That(sound.CreateInvocation(1, 1)!.Configuration.ReleaseFadeDuration,
            Is.EqualTo(TimeSpan.Zero), "An explicit zero overrides the default 100 ms.");
        PlaybackSession session = Session(Schedule(), sounds);
        var target = ChannelTarget.Physical(0);
        session.ApplyLiveEvent(target, [new StartNoteCommand(OuterId)]);
        float[] pcm = new float[10];
        session.Render(0, 2, pcm.AsSpan(0, 2));
        session.ApplyLiveEvent(target, [new NoteOffCommand()]);
        if (!envelope)
            Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
        session.Render(2, 8, pcm.AsSpan(2));
        float[] expected = envelope
            ? [1, 1, 1, .875f, .75f, .625f, .5f, 0, 0, 0]
            : [1, 1, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.That(pcm, Is.EqualTo(expected).Within(1e-6));
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ZeroNnaFadeUsesCutWithoutStartingRelease(bool s76)
    {
        TestSoundResolver sounds = new();
        sounds.Add(SampleId, LoopingSample());
        var definition = new InstrumentDefinition(OuterId, "Zero Fade")
        {
            NnaFadeDuration = TimeSpan.Zero,
            NnaOverride = s76 ? InstrumentNnaOverride.Continue : InstrumentNnaOverride.Fade,
        };
        definition.ToneSpecifications.Add(new ToneSpecification { SourceId = SampleId });
        definition.ToneTable.Add(0);
        sounds.Add(OuterId, new InstrumentSound(definition, sounds, new TestEnvelopeResolver()));
        var session = Session(Schedule(), sounds);
        var target = ChannelTarget.Physical(0);
        session.ApplyLiveEvent(target, [new StartNoteCommand(OuterId)]);
        session.Render(0, 2, new float[2]);
        var old = session.GetChannelState(0).CurrentVoice!;
        if (s76)
            session.ApplyLiveEvent(target, [new SetCurrentVoiceDisplacementActionCommand(NoteDisplacementAction.Fade)]);
        session.ApplyLiveEvent(target, [new StartNoteCommand(OuterId)]);
        Assert.That(session.VirtualVoices, Is.Empty);
        Assert.That(old.SoundState.NoteOffTime, Is.Null);
        Assert.That(session.GetChannelState(0).CurrentVoice, Is.Not.SameAs(old));
    }

    private static SampleSound LoopingSample(NewNotePolicy? policy = null)
    {
        SampleDefinition definition = new(
            SampleId, "PCM", new ExternalAssetReference("pcm.raw"))
        {
            Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4),
        };
        return new SampleSound(
            definition, new MemorySampleData(1000, 1, [1f, 1f, 1f, 1f]),
            policy);
    }

    private static InstrumentSound Instrument(
        ObjectId id, ObjectId selected, TimeSpan? release,
        TestSoundResolver sounds)
    {
        InstrumentDefinition definition = new(id, "Instrument");
        ToneSpecification tone;
        TestEnvelopeResolver envelopes = new();
        // A genuinely instantaneous zero-volume release uses a finite
        // script curve with a zero release duration, not a missing envelope
        // (the latter now invokes the independent Instrument fade).
        if (release == TimeSpan.Zero)
        {
            envelopes.Add(EnvelopeId, new ScriptEnvelopeCurve((_, off) => off < 0 ? 1 : 0, TimeSpan.Zero));
            tone = new ToneSpecification { SourceId = selected, VolumeEnvelopeId = EnvelopeId };
        }
        else if (release.HasValue && release.Value > TimeSpan.Zero)
        {
            NodeEnvelopeDefinition node = new(EnvelopeId, "Volume");
            node.ReplaceCurve(
                [
                    new EnvelopeNode(TimeSpan.Zero, 1),
                    new EnvelopeNode(release.Value, 0),
                ],
                0, 0, EnvelopeSustainLoopMode.Forward);
            envelopes.Add(EnvelopeId, new NodeEnvelopeCurve(node));
            tone = new ToneSpecification
            {
                SourceId = selected,
                VolumeEnvelopeId = EnvelopeId,
            };
        }
        else
            tone = new ToneSpecification { SourceId = selected };

        definition.ToneSpecifications.Add(tone);
        definition.ToneTable.Add(0);
        return new InstrumentSound(definition, sounds, envelopes);
    }

    private static PlaybackSession Session(
        NoteSchedule schedule, ISoundResolver sounds)
        => new(
            new RenderContext(new RenderConfiguration(
                1000, [new OutputChannelConfiguration(
                    Vector3.Zero, positionalImportance: 0)])),
            schedule, sounds);

    private static NoteSchedule Schedule(params NoteEvent[] events)
    {
        NoteScheduleBuilder builder = new();
        foreach (NoteEvent e in events)
            builder.Append(e);
        return builder.Freeze();
    }

    private static NoteEvent Event(
        int milliseconds, int channel, params NoteCommand[] commands)
        => new(new MusicalTime(TimeSpan.FromMilliseconds(milliseconds), 0),
            ChannelTarget.Physical(channel), commands);

    private sealed class TestSoundResolver : ISoundResolver
    {
        private readonly Dictionary<ObjectId, ISound> _sounds = [];

        public void Add(ObjectId id, ISound sound) => _sounds.Add(id, sound);

        public bool TryResolve(ObjectId id, bool mixdown, out ISound? sound)
        {
            sound = !mixdown && _sounds.TryGetValue(id, out ISound? resolved)
                ? resolved : null;
            return sound is not null;
        }
    }

    private sealed class TestEnvelopeResolver : IEnvelopeCurveResolver
    {
        private readonly Dictionary<ObjectId, IEnvelopeCurve> _curves = [];

        public void Add(ObjectId id, IEnvelopeCurve curve)
            => _curves.Add(id, curve);

        public bool TryResolve(ObjectId id, out IEnvelopeCurve? curve)
            => _curves.TryGetValue(id, out curve);
    }
}
