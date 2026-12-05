using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Heresy.Core.Assets;
using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.Filters;
using Heresy.Render.FmSynthesis;
using Heresy.Render.Instruments;
using Heresy.Render.Playback;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class FmSynthChildLifecycleTests
{
    private static readonly double C4 = 440 * Math.Pow(2, -9.0 / 12.0);
    private static readonly ObjectId SampleId = (ObjectId)50U;
    private static readonly ObjectId InstrumentId = (ObjectId)51U;
    private static readonly ObjectId EnvelopeId = (ObjectId)52U;

    [Test]
    public void ModulatedSampleNaturalEndBecomesFiniteOnlyAfterSourcePositionReachesEof()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 2, 3, 4], 8));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
        ]);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null,
            "the streaming pitch trajectory is not projectable before PCM reaches EOF");
        float[] pcm = new float[8];
        synth.Render(context, state, 0, 8, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 1, 2, 3, 4, 0, 0, 0, 0 }));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(4));
        Assert.That(registry.SoundLookups, Is.EqualTo(1));
    }

    [Test]
    public void BareLoopingSampleCutsAtNoteOffAndReportsFiniteEnd()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 8, loop: true));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
        ]);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null);
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(2));
        float[] pcm = new float[6];
        synth.Render(context, state, 0, 6, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 1, 1, 0, 0, 0, 0 }));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void IndefiniteNoteOffDoesNotCutUnsustainedSample(bool looping)
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 2, 3, 4], 8, loop: looping));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
        ]);
        SoundState state = synth.CreateState();
        state.NoteOffDisposition = NoteOffDisposition.Indefinite;
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        RenderContext context = Mono(8);
        Assert.That(synth.HasSustainRelease(state), Is.False);
        Assert.That(synth.GetEndFrameExclusive(context, state),
            Is.Null, "the Indefinite event itself cannot end the Source");
        float[] samples = new float[8];
        synth.Render(context, state, 0, samples.Length, samples);
        if (looping)
        {
            Assert.That(samples, Is.EqualTo(
                new float[] { 1, 2, 3, 4, 1, 2, 3, 4 }));
            Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null);
        }
        else
        {
            Assert.That(samples, Is.EqualTo(
                new float[] { 1, 2, 3, 4, 0, 0, 0, 0 }));
            Assert.That(synth.GetEndFrameExclusive(context, state),
                Is.EqualTo(4), "natural EOF still wins");
        }
    }

    [Test]
    public void InstrumentSampleSurvivesOffUntilItsVolumeEnvelopeFinishes()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 8, loop: true));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        registry.Add(InstrumentId, new InstrumentSound(
            _ => new ToneSpecification { SourceId = SampleId,
                VolumeEnvelopeId = EnvelopeId }, registry, registry));

        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, InstrumentId, C4),
        ]);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null);
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
        float[] pcm = new float[7];
        synth.Render(context, state, 0, pcm.Length, pcm);
        Assert.Multiple(() =>
        {
            Assert.That(pcm[0], Is.EqualTo(1).Within(1e-6));
            Assert.That(pcm[1], Is.EqualTo(1).Within(1e-6));
            Assert.That(pcm[2], Is.EqualTo(1).Within(1e-6),
                "Note Off begins release, it must not cut SampleSound");
            Assert.That(pcm[3], Is.EqualTo(2f / 3).Within(1e-6));
            Assert.That(pcm[4], Is.EqualTo(1f / 3).Within(1e-6));
            Assert.That(pcm[5], Is.Zero);
            Assert.That(pcm[6], Is.Zero);
        });
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
    }

    [TestCase(false, 2)]
    [TestCase(true, 2)]
    [TestCase(false, 4)]
    [TestCase(true, 4)]
    public void ReconstructedReleaseAgeReachesFmAndBoundInstrumentEnvelope(
        bool instrumentSource, int elapsed)
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 8, loop: true));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        registry.Add(InstrumentId, new InstrumentSound(
            _ => new ToneSpecification { SourceId = SampleId,
                VolumeEnvelopeId = EnvelopeId }, registry, registry));
        FmSynthSound synth = instrumentSource
            ? MakeSynth(registry, [new FmSoundSourceNode(0, InstrumentId, C4)])
            : MakeSynth(registry, [new FmEnvelopeNode(0, EnvelopeId)]);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        float[] prefix = new float[1];
        synth.Render(context, state, 0, 1, prefix);
        Assert.That(prefix[0], Is.EqualTo(1).Within(1e-6));
        state.NoteOffTime = TimeSpan.FromSeconds(1.0 / 8);
        state.ElapsedReleaseFrames = elapsed;
        Assert.That(synth.GetEndFrameExclusive(context, state),
            Is.EqualTo(1 + Math.Max(0, 3 - elapsed)));
        float[] pcm = new float[5];
        synth.Render(context, state, 1, pcm.Length, pcm);
        for (int i = 0; i < pcm.Length; i++)
            Assert.That(pcm[i], Is.EqualTo(Math.Max(0, 1 - (elapsed + i) / 3.0))
                .Within(1e-6), $"frame {i}");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReconstructedReleaseAgeReachesNestedMultiConstituents(bool nested)
    {
        Registry registry = new();
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        FmSynthNode[] nodes = nested
            ? [new FmEnvelopeNode(0, EnvelopeId),
               new FmMultiNode(1, 0, voiceCount: 2, detune: 0,
                   randomizePhase: false, gainCompensation: true),
               new FmMultiNode(2, 1, voiceCount: 2, detune: 0,
                   randomizePhase: false, gainCompensation: true)]
            : [new FmEnvelopeNode(0, EnvelopeId),
               new FmMultiNode(1, 0, voiceCount: 2, detune: 0,
                   randomizePhase: false, gainCompensation: true)];
        FmSynthSound synth = MakeSynth(registry, nodes, nested ? 2 : 1);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        float[] prefix = new float[1];
        synth.Render(context, state, 0, 1, prefix);
        Assert.That(prefix[0], Is.EqualTo(1).Within(1e-6));
        state.NoteOffTime = TimeSpan.FromSeconds(1.0 / 8);
        state.ElapsedReleaseFrames = 2;
        float[] pcm = new float[5];
        synth.Render(context, state, 1, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 1f / 3, 0, 0, 0, 0 }).Within(1e-6));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(2));
    }

    [TestCase(1, false, false, 0)]
    [TestCase(2, false, false, 0)]
    [TestCase(2, true, false, 0)]
    [TestCase(2, true, false, 2)]
    [TestCase(2, true, false, 7)]
    [TestCase(2, true, false, 11)]
    [TestCase(2, true, false, 14)]
    [TestCase(2, true, true, 0)]
    [TestCase(2, true, true, 2)]
    [TestCase(2, true, true, 7)]
    public void IndependentInstrumentFadeThroughMultiAndRecursiveSourceReplaysAtOriginalClock(
        int multiDepth, bool wrapInSource, bool zeroEndpoint, int elapsed)
    {
        const int rate = 1000, off = 8, release = 4, fade = 6, length = 25;
        Registry registry = new();
        // Nonconstant PCM makes a release-clock/native-readhead mixup
        // observable, unlike a constant waveform. Detune and phase offsets
        // are deliberately disabled: compensated Multi must be unity gain.
        float[] cycle = [0.25f, 0.5f, 0.75f, 1.0f];
        registry.Add(SampleId, MakeSample(cycle, rate, loop: true));
        double endpoint = zeroEndpoint ? 0.0 : 0.5;
        NodeEnvelopeDefinition definition = new(EnvelopeId, "Release");
        definition.ReplaceCurve([
            new(TimeSpan.Zero, 1.0),
            new(TimeSpan.FromMilliseconds(release), endpoint),
        ], 0, 0, EnvelopeSustainLoopMode.Forward);
        registry.AddEnvelope(EnvelopeId, new NodeEnvelopeCurve(definition));
        InstrumentDefinition instrument = new(InstrumentId, "Independent Fade")
            { NnaFadeDuration = TimeSpan.FromMilliseconds(fade) };
        instrument.ToneSpecifications.Add(new ToneSpecification
            { SourceId = SampleId, VolumeEnvelopeId = EnvelopeId });
        instrument.ToneTable.Add(0);
        registry.Add(InstrumentId, new InstrumentSound(instrument, registry, registry));

        List<FmSynthNode> nodes = [new FmSoundSourceNode(0, InstrumentId, C4)];
        for (int i = 1; i <= multiDepth; i++)
            nodes.Add(new FmMultiNode(i, i - 1, voiceCount: 2, detune: 0,
                randomizePhase: false, gainCompensation: true));
        FmSynthSound synth = MakeSynth(registry, nodes.ToArray(), multiDepth);
        if (wrapInSource)
        {
            ObjectId nestedId = (ObjectId)67U;
            registry.Add(nestedId, synth);
            synth = MakeSynth(registry, [new FmSoundSourceNode(0, nestedId, C4)]);
        }

        RenderContext context = Mono(rate);
        // The inclusive final node is followed by an exclusive completion
        // frame. Release age is reconstructed independently of PCM position.
        int completionAge = release + 1;
        int end = Math.Max(off,
            off + completionAge + (zeroEndpoint ? 0 : fade) - elapsed);
        float Expected(int frame)
        {
            if (frame < off)
                return cycle[frame % cycle.Length];
            if (frame >= end)
                return 0;
            int age = frame - off + elapsed;
            double volume = 1 + (endpoint - 1) * Math.Min(1.0, age / (double)release);
            double fadeGain = zeroEndpoint ? 1 :
                1 - Math.Clamp((age - completionAge) / (double)fade, 0, 1);
            return (float)(cycle[frame % cycle.Length] * volume * fadeGain);
        }

        void Check(float[] actual, int start, string scenario)
        {
            for (int i = 0; i < actual.Length; i++)
                Assert.That(actual[i], Is.EqualTo(Expected(start + i)).Within(1e-6),
                    $"{scenario}, absolute frame {start + i}");
        }

        foreach (int block in new[] { length, 1, 3, 7 })
        {
            SoundState state = synth.CreateState();
            float[] pcm = new float[length];
            synth.Render(context, state, 0, off, pcm.AsSpan(0, off));
            state.NoteOffTime = TimeSpan.FromMilliseconds(off);
            state.ElapsedReleaseFrames = elapsed;
            // A Multi child can publish its finite end on the first
            // released frame rather than at the parent's Off boundary.
            for (int pos = off; pos < length;)
            {
                int count = Math.Min(block, length - pos);
                synth.Render(context, state, pos, count, pcm.AsSpan(pos, count));
                pos += count;
            }
            Check(pcm, 0, $"live block {block}");
            Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(end));

            // Rebuild the same original note after it has already ended,
            // from held, releasing and (where applicable) secondary Fade
            // coordinates. Replay is explicitly an off-PCM operation.
            foreach (int target in new[] { 0, off - 1, off + 1, end - 1, end })
            {
                synth.PrepareReplay(context, state, targetFrame: target);
                float[] replay = new float[length - target];
                synth.Render(context, state, target, replay.Length, replay);
                Check(replay, target, $"replay block {block}, target {target}");
                Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(end));
            }
        }
    }

    [Test]
    public void ToneFilterDrainsExactlyItsPreparedTailAfterSampleNaturalEnd()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 1000));
        FilterDefinition definition = new((ObjectId)99U, "Lowpass");
        FilterInstance filter = new(definition);
        filter.SetStageParameter(1, "CutoffHz",
            FilterParameterValue.FromNumber(100));
        registry.Add(InstrumentId, new InstrumentSound(
            _ => new ToneSpecification
            {
                SourceId = SampleId, FilterConfiguration = filter,
            }, registry, registry));

        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, InstrumentId, C4),
        ]);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(1000);
        int tail = new StreamingFilterChain(new FilterChain([filter]),
            1000, 1).PreparedTailFrames;
        float[] output = new float[4 + tail + 5];
        synth.Render(context, state, 0, output.Length, output);
        Assert.Multiple(() =>
        {
            Assert.That(tail, Is.GreaterThan(0));
            Assert.That(output[3], Is.GreaterThan(0));
            Assert.That(output[4], Is.GreaterThan(0),
                "filter must drain zero-input history after sample EOF");
            Assert.That(output[4 + tail], Is.Zero);
            Assert.That(output[^1], Is.Zero);
        });
        Assert.That(synth.GetEndFrameExclusive(context, state),
            Is.EqualTo(4 + tail));

        int bindings = registry.SoundLookups;
        synth.PrepareReplay(context, state, targetFrame: 3);
        Assert.That(registry.SoundLookups, Is.EqualTo(bindings + 1),
            "the selected Instrument tone is rebound only at the control boundary");
        int afterPrepare = registry.SoundLookups;
        float[] replay = new float[output.Length - 3];
        synth.Render(context, state, 3, replay.Length, replay);
        Assert.Multiple(() =>
        {
            Assert.That(replay,
                Is.EqualTo(output.AsSpan(3).ToArray()).Within(1e-6f),
                "replayed Instrument tone Filter must drain the same impulse history");
            Assert.That(synth.GetEndFrameExclusive(context, state),
                Is.EqualTo(4 + tail));
            Assert.That(registry.SoundLookups, Is.EqualTo(afterPrepare),
                "tone Filter replay does not resolve an asset in PCM");
        });
    }

    [Test]
    public void AdditiveSourcePathsMustAllFinishBeforeParentGetsFiniteEnd()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1], 8));
        registry.Add(InstrumentId, MakeSample([2, 2, 2, 2, 2], 8));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmSoundSourceNode(1, InstrumentId, C4),
            new FmOperatorNode(2, FmOperatorKind.Add, [0, 1]),
        ], 2);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        float[] pcm = new float[6];
        synth.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 3, 3, 3, 2, 2, 0 }));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
    }

    [Test]
    public void NestedSynthInheritsReleaseAndTerminatesRatherThanLoopingForever()
    {
        Registry registry = new();
        ObjectId childId = (ObjectId)66U;
        FmSynthSound child = MakeSynth(registry, [
            new FmConstantNode(0, 0.5),
        ]);
        registry.Add(childId, child);
        FmSynthSound parent = MakeSynth(registry, [
            new FmSoundSourceNode(0, childId, C4),
        ]);
        SoundState state = parent.CreateState();
        RenderContext context = Mono(8);
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(parent.GetEndFrameExclusive(context, state), Is.EqualTo(3));
        float[] pcm = new float[6];
        parent.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 0.5f, 0.5f, 0.5f, 0, 0, 0 }));
    }

    [Test]
    public void CascadedAndParallelGraphFiltersUseMaximumAuthoredTailAllowance()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1], 1000));
        FilterDefinition definition = new((ObjectId)95U, "Graph filter");
        FilterInstance use = new(definition);
        use.SetStageParameter(1, "CutoffHz",
            FilterParameterValue.FromNumber(100));

        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmFilterNode(1, 0, use, tailSeconds: 0.002),
            new FmFilterNode(2, 1, use, tailSeconds: 0.003),
            new FmFilterNode(3, 0, use, tailSeconds: 0.004),
            new FmOperatorNode(4, FmOperatorKind.Add, [2, 3]),
        ], 4);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(1000);
        Assert.That(synth, Is.InstanceOf<IStreamingFiniteSound>());
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null);
        float[] audio = new float[12];
        synth.Render(context, state, 0, audio.Length, audio);
        // Source stops at 3, then the FM Filter authoring contract adds
        // max(2,3,4) = 4 frames, NOT the sum of serial stages. Their
        // physical Filter histories still process during this budget.
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(7));
        Assert.That(audio[3], Is.GreaterThan(0));
    }

    [TestCase(FmOperatorKind.Add, false)]
    [TestCase(FmOperatorKind.Minimum, false)]
    [TestCase(FmOperatorKind.Maximum, false)]
    [TestCase(FmOperatorKind.Multiply, true)]
    public void MixedFiniteSourceAndIndefiniteConstantAreConservative(
        FmOperatorKind operation, bool finitelyBounded)
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([0.25f, 0.5f, 0.75f], 8));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmConstantNode(1, 0.5),
            new FmOperatorNode(2, operation, [0, 1]),
        ], 2);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null);
        float[] pcm = new float[6];
        synth.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(synth.GetEndFrameExclusive(context, state),
            finitelyBounded ? Is.EqualTo(3) : Is.Null);
        if (operation == FmOperatorKind.Multiply)
        {
            Assert.That(pcm, Is.EqualTo(new float[]
                { 0.125f, 0.25f, 0.375f, 0, 0, 0 }));
        }
    }

    [Test]
    public void UnreleasedEnvelopeDoesNotInheritHypotheticalNoteOffZero()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1], 8));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmEnvelopeNode(1, EnvelopeId),
            new FmOperatorNode(2, FmOperatorKind.Add, [0, 1]),
        ], 2);
        SoundState state = synth.CreateState();
        RenderContext context = Mono(8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null,
            "without Note Off the envelope has no release deadline");
        float[] audio = new float[4];
        synth.Render(context, state, 0, 4, audio);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null,
            "a finite sample does not end an unreleased envelope branch");
        Assert.That(audio[3], Is.GreaterThan(0));
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5),
            "the actual Note Off, not a hypothetical zero, bounds the envelope");
    }

    [Test]
    public void NestedStreamingSourceReportsFiniteEndWithinFirstPcmBlock()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 2, 3], 8));
        ObjectId nestedId = (ObjectId)88U;
        FmSynthSound nested = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
        ]);
        registry.Add(nestedId, nested);
        FmSynthSound parent = MakeSynth(registry, [
            new FmSoundSourceNode(0, nestedId, C4),
        ]);
        SoundState state = parent.CreateState();
        RenderContext context = Mono(8);
        Assert.That(parent.GetEndFrameExclusive(context, state), Is.Null);
        float[] pcm = new float[10];
        parent.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[] { 1, 2, 3, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.That(parent.GetEndFrameExclusive(context, state), Is.EqualTo(3));
    }

    [Test]
    public void NestedIndefiniteSourceEndQueriesStayAllocationFreeDuringStreaming()
    {
        // A parent's child-end observer polls the nested Synth every
        // rendered PCM frame. Its graph-bound and tail analysis must not
        // allocate a fresh scratch array or HashSet for those queries.
        Registry registry = new();
        registry.Add(SampleId, MakeSample([0.5f, 0.5f, 0.5f, 0.5f],
            48000, loop: true));
        ObjectId nestedId = (ObjectId)89U;
        FmSynthSound child = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
        ]);
        registry.Add(nestedId, child);
        FmSynthSound parent = MakeSynth(registry, [
            new FmSoundSourceNode(0, nestedId, C4),
        ]);
        SoundState state = parent.CreateState();
        RenderContext context = Mono(48000);
        float[] pcm = new float[128];
        for (int block = 0; block < 4; block++)
            parent.Render(context, state, block * pcm.Length,
                pcm.Length, pcm);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 4; block < 20; block++)
            parent.Render(context, state, block * pcm.Length,
                pcm.Length, pcm);
        long managedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(managedBytes, Is.LessThanOrEqualTo(8192),
            "prepared nested source lifecycle queries must not allocate per PCM frame");
        Assert.That(parent.GetEndFrameExclusive(context, state), Is.Null);
    }

    [Test]
    public void ParentPitchChangesDuringPlaybackIntegrateChildSourcePositionAndEof()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample(
            [0, 1, 2, 3, 4, 5, 6, 7], 8));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
        ]);
        RenderContext context = Mono(8);
        SoundState changedLive = synth.CreateState();
        float[] split = new float[9];
        // Simulates a tracker pitch automation being committed at a
        // producer boundary, after PCM up to that frame was emitted.
        synth.Render(context, changedLive, 0, 3, split.AsSpan(0, 3));
        changedLive.PitchTrajectory.SetMultiplier(3, 2.0);
        synth.Render(context, changedLive, 3, 6, split.AsSpan(3, 6));

        SoundState predeclared = synth.CreateState();
        predeclared.PitchTrajectory.SetMultiplier(3, 2.0);
        float[] whole = new float[9];
        synth.Render(context, predeclared, 0, 9, whole);
        float[] expected = [0, 1, 2, 3, 5, 7, 0, 0, 0];
        Assert.Multiple(() =>
        {
            Assert.That(split, Is.EqualTo(expected));
            Assert.That(whole, Is.EqualTo(expected));
            Assert.That(synth.GetEndFrameExclusive(context, changedLive),
                Is.EqualTo(6));
            Assert.That(synth.GetEndFrameExclusive(context, predeclared),
                Is.EqualTo(6));
            Assert.That(registry.SoundLookups, Is.EqualTo(1),
                "a moving pitch trajectory must not re-resolve child source");
        });
    }

    [Test]
    public void MovingSourceWithDownstreamIirRespectsExclusiveGraphTailBoundary()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 1000));
        FilterDefinition definition = new((ObjectId)96U, "Tail IIR");
        FilterInstance filter = new(definition);
        filter.SetStageParameter(1, "CutoffHz",
            FilterParameterValue.FromNumber(100));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmFilterNode(1, 0, filter, tailSeconds: 0.004),
        ], 1);
        RenderContext context = Mono(1000);
        SoundState state = synth.CreateState();
        // First two frames are played at 1x; the remaining two source
        // frames are consumed at 2x, so EOF is first seen at output 3.
        float[] output = new float[12];
        synth.Render(context, state, 0, 2, output.AsSpan(0, 2));
        state.PitchTrajectory.SetMultiplier(2, 2.0);
        synth.Render(context, state, 2, 10, output.AsSpan(2, 10));
        Assert.Multiple(() =>
        {
            Assert.That(synth.GetEndFrameExclusive(context, state),
                Is.EqualTo(7), "3-frame source plus four authored tail frames");
            Assert.That(output[3], Is.GreaterThan(0),
                "the downstream IIR should be able to ring after source EOF");
            Assert.That(output[6], Is.GreaterThan(0));
            Assert.That(output.AsSpan(7).ToArray(), Is.All.EqualTo(0f),
                "direct Render must not exceed its declared exclusive end");
        });
        synth.PrepareReplay(context, state, targetFrame: 2);
        int compiledLookups = registry.SoundLookups;
        float[] reheated = new float[10];
        synth.Render(context, state, 2, reheated.Length, reheated);
        Assert.Multiple(() =>
        {
            Assert.That(reheated, Is.EqualTo(output.AsSpan(2).ToArray())
                .Within(1e-6f),
                "a replayed graph IIR must reproduce its pre-EOF and drained tail");
            Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(7));
            Assert.That(registry.SoundLookups, Is.EqualTo(compiledLookups));
        });
        synth.PrepareReplay(context, state, targetFrame: 0);
        float[] fromStart = new float[12];
        synth.Render(context, state, 0, fromStart.Length, fromStart);
        Assert.That(fromStart, Is.EqualTo(output).Within(1e-6f));
    }

    [Test]
    public void SourceGraphFirReplayReconstructsPublishedKernelAtControlBoundary()
    {
        const int rate = 48000;
        Registry registry = new();
        registry.Add(SampleId, MakeSample(
            Enumerable.Repeat(0.65f, 256).ToArray(), rate));
        FilterDefinition definition = new((ObjectId)10090U, "Minimum FIR", [
            new FilterStageDefinition(1, "low", FilterKind.FirLowPass),
        ]);
        FilterInstance fir = new(definition);
        fir.SetStageParameter(1, "TapCount",
            FilterParameterValue.FromNumber(31));
        fir.SetStageParameter(1, "CutoffHz",
            FilterParameterValue.FromNumber(3700));
        fir.SetStageParameter(1, "PhaseResponse",
            FilterParameterValue.FromChoice("Minimum"));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmConstantNode(1, 4900),
            new FmFilterNode(2, 0, fir, [
                new FmFilterParameterConnection(1, FilterKind.FirLowPass,
                    0, "CutoffHz", 1),
            ]),
        ], 2);
        RenderContext context = Mono(rate);
        SoundState state = synth.CreateState();
        float[] original = new float[142];
        synth.Render(context, state, 0, 21, original.AsSpan(0, 21));
        Assert.That(synth.PreparePendingFilterControls(context, state),
            Is.EqualTo(1), "kernel design belongs to the control boundary");
        synth.Render(context, state, 21, 121, original.AsSpan(21));

        synth.PrepareReplay(context, state, targetFrame: 53,
            firPreparationFrames: [21]);
        int lookupCount = registry.SoundLookups;
        float[] replay = new float[89];
        synth.Render(context, state, 53, replay.Length, replay);
        Assert.Multiple(() =>
        {
            Assert.That(replay, Is.EqualTo(original.AsSpan(53).ToArray())
                .Within(1e-6f),
                "reconstructed FIR publication retains the identical convolution history");
            Assert.That(registry.SoundLookups, Is.EqualTo(lookupCount));
        });
        Assert.That(() => synth.PrepareReplay(context, state, 53,
            firPreparationFrames: [21, 21]),
            Throws.TypeOf<ArgumentOutOfRangeException>(),
            "a duplicated preparation boundary cannot define deterministic replay");
    }

    [Test]
    public void FrequencyOnlyEnvelopeKeepsMixedOscillatorVoiceThroughRelease()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 8, loop: true));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmEnvelopeNode(1, EnvelopeId),
            new FmOscillatorNode(2, FmOscillatorWaveform.Square, 1,
                minimum: 1, maximum: 1, multiplierNodeId: 1,
                constant: true),
            new FmOperatorNode(3, FmOperatorKind.Add, [0, 2]),
        ], 3);
        RenderContext context = Mono(8);
        SoundState state = synth.CreateState();
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5),
            "the existing FM pitch-envelope contract retains oscillator audio until release completes");
        float[] pcm = new float[8];
        synth.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
            { 2, 2, 2, 2, 2, 0, 0, 0 }));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
    }

    [Test]
    public void AudibleAmplitudeEnvelopeRetainsOscillatorDuringRelease()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 8, loop: true));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmEnvelopeNode(1, EnvelopeId),
            new FmOscillatorNode(2, FmOscillatorWaveform.Square, 1,
                minimum: 1, maximum: 1, constant: true),
            new FmOperatorNode(3, FmOperatorKind.Multiply, [1, 2]),
            new FmOperatorNode(4, FmOperatorKind.Add, [0, 3]),
        ], 4);
        RenderContext context = Mono(8);
        SoundState state = synth.CreateState();
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5),
            "the Envelope is on the audible multiplication path");
        float[] pcm = new float[7];
        synth.Render(context, state, 0, pcm.Length, pcm);
        float[] expected = [2, 2, 2, 1f + 2f / 3, 1f + 1f / 3, 0, 0];
        for (int i = 0; i < pcm.Length; i++)
            Assert.That(pcm[i], Is.EqualTo(expected[i]).Within(1e-6),
                $"frame {i}");
    }

    [Test]
    public void ControlOscillatorModulatesFiniteSampleWithoutKeepingGraphAlive()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([0, 1, 2, 3, 4, 5, 6, 7], 8));
        FmSynthSound synth = MakeSynth(registry, [
            new FmOscillatorNode(0, FmOscillatorWaveform.Square, 2,
                minimum: 1, maximum: 2, constant: true),
            new FmSoundSourceNode(1, SampleId, C4, multiplierNodeId: 0),
        ], 1);
        RenderContext context = Mono(8);
        SoundState state = synth.CreateState();
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.Null);
        float[] pcm = new float[10];
        synth.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
            { 0, 2, 4, 5, 6, 0, 0, 0, 0, 0 }));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
        Assert.That(registry.SoundLookups, Is.EqualTo(1));
    }

    [Test]
    public void AdditiveOscillatorOutlivesShortSampleUntilItsOwnReleaseDeadline()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([0.5f, 0.5f, 0.5f, 0.5f], 8));
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmOscillatorNode(1, FmOscillatorWaveform.Square, 1,
                minimum: 1, maximum: 1, constant: true),
            new FmOperatorNode(2, FmOperatorKind.Add, [0, 1]),
        ], 2);
        RenderContext context = Mono(8);
        SoundState state = synth.CreateState();
        state.NoteOffTime = TimeSpan.FromSeconds(6.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(7),
            "the outer Note Off already bounds the Sample and oscillator even before streamed EOF");
        float[] pcm = new float[10];
        synth.Render(context, state, 0, pcm.Length, pcm);
        Assert.That(pcm, Is.EqualTo(new float[]
            { 1.5f, 1.5f, 1.5f, 1.5f, 1, 1, 1, 0, 0, 0 }));
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(7));
    }

    [Test]
    public void IndependentAdditiveEnvelopeKeepsAllAudioBranchesUntilRelease()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample([1, 1, 1, 1], 8, loop: true));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        FmSynthSound synth = MakeSynth(registry, [
            new FmSoundSourceNode(0, SampleId, C4),
            new FmEnvelopeNode(1, EnvelopeId),
            new FmOscillatorNode(2, FmOscillatorWaveform.Square, 1,
                minimum: 1, maximum: 1, constant: true),
            new FmOperatorNode(3, FmOperatorKind.Add, [0, 2]),
            new FmOperatorNode(4, FmOperatorKind.Add, [3, 1]),
        ], 4);
        RenderContext context = Mono(8);
        SoundState state = synth.CreateState();
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
        float[] whole = new float[8];
        synth.Render(context, state, 0, whole.Length, whole);
        float[] split = new float[8];
        SoundState second = synth.CreateState();
        second.NoteOffTime = state.NoteOffTime;
        synth.Render(context, second, 0, 3, split.AsSpan(0, 3));
        synth.Render(context, second, 3, 5, split.AsSpan(3, 5));
        float[] expected = [3, 3, 3, 2f + 2f / 3, 2f + 1f / 3, 0, 0, 0];
        for (int frame = 0; frame < expected.Length; frame++)
        {
            Assert.That(whole[frame], Is.EqualTo(expected[frame]).Within(1e-6),
                $"independent Envelope frame {frame}");
            Assert.That(split[frame], Is.EqualTo(whole[frame]).Within(1e-6),
                $"chunk parity frame {frame}");
        }
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
        Assert.That(registry.SoundLookups, Is.EqualTo(1),
            "the prepared Synth resolves the source once across both voices, never while rendering PCM");
    }

    [Test]
    public void SharedOscillatorKeepsSourcePitchAndAudioDuringRelease()
    {
        Registry registry = new();
        registry.Add(SampleId, MakeSample(
            Enumerable.Range(0, 32).Select(i => (float)i).ToArray(), 8,
            loop: true));
        registry.AddEnvelope(EnvelopeId, new ThreeFrameRelease());
        registry.Add(InstrumentId, new InstrumentSound(
            _ => new ToneSpecification { SourceId = SampleId,
                VolumeEnvelopeId = EnvelopeId }, registry, registry));
        FmSynthSound synth = MakeSynth(registry, [
            new FmOscillatorNode(0, FmOscillatorWaveform.Square, 1,
                minimum: 2, maximum: 2, constant: true),
            new FmSoundSourceNode(1, InstrumentId, C4, multiplierNodeId: 0),
            new FmOperatorNode(2, FmOperatorKind.Add, [0, 1]),
        ], 2);
        RenderContext context = Mono(8);
        SoundState state = synth.CreateState();
        state.NoteOffTime = TimeSpan.FromSeconds(2.0 / 8);
        Assert.That(synth.GetEndFrameExclusive(context, state), Is.EqualTo(5));
        float[] pcm = new float[7];
        synth.Render(context, state, 0, pcm.Length, pcm);
        float[] expected = [2, 4, 6, 6, 14f / 3, 0, 0];
        for (int frame = 0; frame < expected.Length; frame++)
            Assert.That(pcm[frame], Is.EqualTo(expected[frame]).Within(1e-5),
                $"shared oscillator frame {frame}");
        Assert.That(registry.SoundLookups, Is.EqualTo(2));
    }

    private static FmSynthSound MakeSynth(Registry registry,
        FmSynthNode[] nodes, int output = 0)
        => new(new FmSynthGraph(nodes, output),
            registry, soundResolver: registry);

    private static SampleSound MakeSample(float[] pcm, int rate, bool loop = false)
    {
        SampleDefinition definition = new(SampleId, "PCM",
            new ExternalAssetReference("sample.wav"));
        if (loop)
            definition.Loop = new SampleLoop(SampleLoopMode.Forward, 0,
                pcm.Length);
        return new SampleSound(definition,
            new MemorySampleData(rate, 1, pcm));
    }

    private static RenderContext Mono(int rate) => new(
        new RenderConfiguration(rate, [
            new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0),
        ]));

    private sealed class ThreeFrameRelease : IEnvelopeCurve
    {
        public bool HasSustainLoop => true;
        public bool IsZeroAfterCompletion => true;
        public double GetValue(long activeFrame, int rate, long? off) =>
            !off.HasValue ? 1 : Math.Max(0,
                1 - (activeFrame - off.Value) / 3.0);

        public long? GetEndActiveFrameExclusiveAfterNoteOff(
            long off, int rate) => checked(off + 3);
    }

    private sealed class Registry : ISoundResolver, IEnvelopeCurveResolver
    {
        private readonly Dictionary<ObjectId, ISound> _sounds = [];
        private readonly Dictionary<ObjectId, IEnvelopeCurve> _envelopes = [];
        public int SoundLookups { get; private set; }
        public void Add(ObjectId id, ISound sound) => _sounds.Add(id, sound);
        public void AddEnvelope(ObjectId id, IEnvelopeCurve curve) =>
            _envelopes.Add(id, curve);
        public bool TryResolve(ObjectId id, bool mixdown, out ISound? sound)
        {
            SoundLookups++;
            return _sounds.TryGetValue(id, out sound);
        }
        public bool TryResolve(ObjectId id, out IEnvelopeCurve? envelope) =>
            _envelopes.TryGetValue(id, out envelope);
    }
}
