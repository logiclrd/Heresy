using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

using AwesomeAssertions;
using Heresy.Core.Assets;
using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.FmSynthesis;
using Heresy.Render.Filters;
using Heresy.Render.Playback;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;
using Heresy.Render.Spatial;
using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class FmSynthMultiSourceLiveVolumeTests
{
    [Test]
    public void SharedVolumeEditAdoptsAtomicallyAcrossTwoInstrumentSourcesUnderAnOperator()
    {
        // Both source invocations are already sounding when a shared node
        // Volume curve is replaced. A graph-level edit must affect BOTH,
        // not merely the first branch or the definition of future notes.
        ObjectId sampleId = (ObjectId)8100U;
        ObjectId instrumentId = (ObjectId)8101U;
        ObjectId envelopeId = (ObjectId)8102U;
        float[] pcm = Enumerable.Range(0, 4096)
            .Select(i => (float)(0.39 + 0.15 * Math.Sin(i * 0.17)))
            .ToArray();
        SampleSound sample = new(
            new SampleDefinition(sampleId, "Two source PCM",
                new ExternalAssetReference("two-source-pcm.wav")),
            new MemorySampleData(48000, 1, pcm));
        OneSourceResolver samples = new(sampleId, sample);

        NodeEnvelopeCurve Curve(double level)
        {
            NodeEnvelopeDefinition definition = new(envelopeId, "Shared Volume");
            definition.ReplaceCurve([
                new(TimeSpan.Zero, level),
                new(TimeSpan.FromTicks(208), level),
                new(TimeSpan.FromTicks(2291), 0.0),
            ], 1, 1, EnvelopeSustainLoopMode.Forward);
            return new NodeEnvelopeCurve(definition);
        }
        Heresy.Core.Instruments.InstrumentDefinition Instrument()
        {
            Heresy.Core.Instruments.InstrumentDefinition definition =
                new(instrumentId, "Two source Instrument");
            definition.ToneSpecifications.Add(
                new Heresy.Core.Instruments.ToneSpecification
                {
                    SourceId = sampleId, VolumeEnvelopeId = envelopeId,
                });
            definition.ToneTable.Add(0);
            return definition;
        }

        OneEnvelopeResolver oldCurves = new(envelopeId, Curve(1.0));
        OneEnvelopeResolver newCurves = new(envelopeId, Curve(0.25));
        Heresy.Render.Instruments.InstrumentSound oldInstrument =
            new(Instrument(), samples, oldCurves);
        Heresy.Render.Instruments.InstrumentSound newInstrument =
            new(Instrument(), samples, newCurves);
        FmSynthGraph graph = new([
            new FmSoundSourceNode(1, instrumentId,
                FmMultiNode.NeutralFrequencyHz),
            new FmSoundSourceNode(2, instrumentId,
                FmMultiNode.NeutralFrequencyHz),
            new FmOperatorNode(3, FmOperatorKind.Add, [1, 2]),
        ], 3);
        FmSynthSound before = new(graph, oldCurves,
            soundResolver: new OneSourceResolver(instrumentId, oldInstrument),
            enableLiveMultiExpansion: true);
        FmSynthSound after = new(graph, newCurves,
            soundResolver: new OneSourceResolver(instrumentId, newInstrument),
            enableLiveMultiExpansion: true);
        RenderContext context = new(new RenderConfiguration(48000, [
            new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0),
        ]));
        SoundState held = before.CreateState(), oldReference = before.CreateState();
        before.Render(context, held, 0, 128, new float[128]);
        before.Render(context, oldReference, 0, 128, new float[128]);

        before.TryPrepareRunningState(after, held).Should().BeTrue();
        before.CommitPreparedRunningState(after, held);
        float[] actual = new float[160], reference = new float[160];
        long allocations = GC.GetAllocatedBytesForCurrentThread();
        after.Render(context, held, 128, actual.Length, actual);
        (GC.GetAllocatedBytesForCurrentThread() - allocations).Should().Be(0L);
        before.Render(context, oldReference, 128, reference.Length, reference);
        for (int i = 0; i < actual.Length; i++)
        {
            double t = Math.Clamp(i / 4800.0, 0.0, 1.0);
            double w = t * t * (3.0 - 2.0 * t);
            actual[i].Should().BeApproximately(
                (float)(reference[i] * (1.0 - 0.75 * w)), 2e-5f,
                "both already-sounding Instrument Sources must adopt the new curve");
        }
        actual[0].Should().Be(reference[0]);
        // Per-frame assertions above cover this 100 ms envelope.
        // At 100 samples it is not yet near the destination gain.

        held.NoteOffTime = TimeSpan.FromSeconds(320.0 / 48000);
        after.GetEndFrameExclusive(context, held).Should().Be(330,
            "the existing shared release clock remains intact under the Operator");
        float[] released = new float[56];
        after.Render(context, held, 288, released.Length, released);
        released[32].Should().NotBe(0);
        released.Skip(42).Should().OnlyContain(v => v == 0.0f);
    }


    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    public void SharedInstrumentVolumeRetuneThroughTwoSourcesAndParentFilterKeepsIirHistory(
        bool insideMulti, bool oscillatorSibling, bool changeOnset)
    {
        const int start = 128, fade = 4800, continuation = fade + 96;
        ObjectId sampleId = (ObjectId)8120U;
        ObjectId instrumentId = (ObjectId)8121U;
        ObjectId envelopeId = (ObjectId)8122U;
        ObjectId oracleId = (ObjectId)8123U;
        SampleSound sample = new(new SampleDefinition(sampleId,
            "Two filtered Instrument voices",
            new ExternalAssetReference("filtered-instrument.wav")),
            new MemorySampleData(48000, 1,
                Enumerable.Repeat(0.3f, 15000).ToArray()));
        OneSourceResolver samples = new(sampleId, sample);

        NodeEnvelopeCurve Curve(double volume)
        {
            NodeEnvelopeDefinition definition = new(envelopeId, "Instrument gain");
            definition.ReplaceCurve([
                new(TimeSpan.Zero, volume),
                new(TimeSpan.FromMilliseconds(1), volume),
                new(TimeSpan.FromMilliseconds(20), 0.0),
            ], 1, 1, EnvelopeSustainLoopMode.Forward);
            return new(definition);
        }

        Heresy.Core.Instruments.InstrumentDefinition Instrument()
        {
            Heresy.Core.Instruments.InstrumentDefinition definition =
                new(instrumentId, "Filtered Instrument");
            definition.ToneSpecifications.Add(
                new Heresy.Core.Instruments.ToneSpecification
                {
                    SourceId = sampleId, VolumeEnvelopeId = envelopeId,
                });
            definition.ToneTable.Add(0);
            return definition;
        }

        FilterInstance Filter()
        {
            FilterInstance filter = new(new FilterDefinition(
                (ObjectId)8124U, "Continuing parent OnePole"));
            filter.SetStageParameter(1, "CutoffHz",
                FilterParameterValue.FromNumber(1200));
            return filter;
        }
        FmSynthGraph Graph(bool randomized)
        {
            List<FmSynthNode> nodes = [
                new FmSoundSourceNode(1, instrumentId,
                    FmMultiNode.NeutralFrequencyHz),
                new FmSoundSourceNode(2, instrumentId,
                    FmMultiNode.NeutralFrequencyHz),
                new FmOperatorNode(3, FmOperatorKind.Add, [1, 2]),
                new FmFilterNode(4, 3, Filter(), tailSeconds: 0.003),
            ];
            int audible = 4;
            if (oscillatorSibling)
            {
                nodes.Add(new FmOscillatorNode(5, FmOscillatorWaveform.Sine,
                    367, minimum: -0.09, maximum: 0.09));
                nodes.Add(new FmOperatorNode(6, FmOperatorKind.Add, [4, 5]));
                audible = 6;
            }
            if (insideMulti)
            {
                nodes.Add(new FmMultiNode(7, audible, voiceCount: 3,
                    detune: 0, randomizePhase: randomized,
                    gainCompensation: true));
                audible = 7;
            }
            return new(nodes, audible);
        }

        OneEnvelopeResolver previousCurves = new(envelopeId, Curve(1.0));
        OneEnvelopeResolver nextCurves = new(envelopeId, Curve(0.25));
        Heresy.Render.Instruments.InstrumentSound previousInstrument =
            new(Instrument(), samples, previousCurves);
        Heresy.Render.Instruments.InstrumentSound nextInstrument =
            new(Instrument(), samples, nextCurves);
        FmSynthSound before = new(Graph(randomized: false), previousCurves,
            soundResolver: new OneSourceResolver(instrumentId, previousInstrument),
            enableLiveMultiExpansion: true);
        FmSynthSound after = new(Graph(randomized: changeOnset), nextCurves,
            soundResolver: new OneSourceResolver(instrumentId, nextInstrument),
            enableLiveMultiExpansion: true);
        RenderContext context = new(new RenderConfiguration(48000, [
            new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0),
        ]));
        SoundState held = before.CreateState();
        before.Render(context, held, 0, start, new float[start]);
        if (changeOnset)
        {
            // A Randomize Phase change normally requests an off-PCM
            // oscillator-onset replacement. A changed Instrument Volume
            // curve makes that replacement's selected-tone configuration
            // incompatible with the old captured curve; it must not
            // take the new onset or lose the independent Volume edit.
            before.CanAdoptRunningState(after, held).Should().BeFalse(
                "an eligible but unprepared phase change must await its worker");
            before.RequestMultiExpansionPreparation(after, held).Should().BeTrue();
            using FirPreparationScheduler worker = new();
            before.QueuePendingFirControls(held, worker);
            SpinWait.SpinUntil(
                () => worker.CompletedMultiExpansionCount >= 1,
                TimeSpan.FromSeconds(5)).Should().BeTrue();
            before.AdoptPreparedFirControls(held);
            worker.Fault.Should().BeNull();
        }
        before.CanAdoptRunningState(after, held).Should().BeTrue();
        before.TryPrepareRunningState(after, held).Should().BeTrue();
        before.CommitPreparedRunningState(after, held);

        // Both Instrument Sources in every active constituent fade their
        // Volume BEFORE their sum reaches each continuing OnePole. An
        // oscillator sibling must retain its independently integrated phase.
        // A changed Randomize Phase setting cannot rephase this bound
        // Instrument child under the existing onset state-transfer contract;
        // the held voice still adopts the compatible Volume edit. The
        // unchanged-phase oracle uses the same normalized Multi layout.
        float[] baked = new float[start + continuation];
        for (int frame = 0; frame < baked.Length; frame++)
        {
            double t = Math.Clamp((double)(frame - start) / fade, 0, 1);
            double w = t * t * (3 - 2 * t);
            baked[frame] = (float)(0.6 * (1 - 0.75 * w));
        }
        SampleSound referenceSample = new(new SampleDefinition(oracleId,
            "Filtered Instrument oracle",
            new ExternalAssetReference("filtered-instrument-oracle.wav")),
            new MemorySampleData(48000, 1, baked));
        List<FmSynthNode> oracleNodes = [
            new FmSoundSourceNode(1, oracleId,
                FmMultiNode.NeutralFrequencyHz),
            new FmFilterNode(2, 1, Filter(), tailSeconds: 0.003),
        ];
        int oracleOutput = 2;
        if (oscillatorSibling)
        {
            oracleNodes.Add(new FmOscillatorNode(3,
                FmOscillatorWaveform.Sine, 367,
                minimum: -0.09, maximum: 0.09));
            oracleNodes.Add(new FmOperatorNode(4,
                FmOperatorKind.Add, [2, 3]));
            oracleOutput = 4;
        }
        if (insideMulti)
        {
            oracleNodes.Add(new FmMultiNode(5, oracleOutput,
                voiceCount: 3, detune: 0, randomizePhase: false,
                gainCompensation: true));
            oracleOutput = 5;
        }
        FmSynthSound oracle = new(new FmSynthGraph(oracleNodes, oracleOutput),
            previousCurves,
            soundResolver: new OneSourceResolver(oracleId, referenceSample),
            enableLiveMultiExpansion: true);
        float[] expected = new float[baked.Length];
        oracle.Render(context, oracle.CreateState(), 0, expected.Length, expected);
        float[] actual = new float[continuation];
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        after.Render(context, held, start, actual.Length, actual);
        (GC.GetAllocatedBytesForCurrentThread() - allocated).Should().Be(0L,
            "both Instrument Volume edits must preserve parent IIR without PCM allocations");
        for (int i = 0; i < actual.Length; i++)
            actual[i].Should().BeApproximately(expected[start + i], 5e-5f,
                $"Instrument Volume must be source-local and the parent Filter continuous at {start + i}");
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void IncompatibleSecondSampleRejectsEveryVolumeEditButNotIndependentScalarChanges(
        bool insideMulti, bool oscillatorSibling)
    {
        // Two different Instrument Sources share the same output graph.
        // The first selected PCM is unchanged; the second one has been
        // replaced behind its unchanged authored SourceId. Volume adoption
        // must be all-or-none, without blocking a compatible Constant edit.
        ObjectId sampleA = (ObjectId)8110U, sampleB = (ObjectId)8111U;
        ObjectId instrumentA = (ObjectId)8112U, instrumentB = (ObjectId)8113U;
        ObjectId envelopeA = (ObjectId)8114U, envelopeB = (ObjectId)8115U;

        SampleSound Sample(ObjectId id, float value) => new(
            new SampleDefinition(id, "Atomic PCM",
                new ExternalAssetReference("atomic-pcm.wav")),
            new MemorySampleData(48000, 1,
                Enumerable.Repeat(value, 4096).ToArray()));
        SampleSound unchanged = Sample(sampleA, 0.2f);
        SampleSound previousB = Sample(sampleB, 0.12f);
        SampleSound incompatibleB = Sample(sampleB, 0.07f);

        NodeEnvelopeCurve Curve(ObjectId id, double level)
        {
            NodeEnvelopeDefinition definition = new(id, "Atomic Volume");
            definition.ReplaceCurve([
                new(TimeSpan.Zero, level),
                new(TimeSpan.FromTicks(208), level),
                new(TimeSpan.FromTicks(2291), 0.0),
            ], 1, 1, EnvelopeSustainLoopMode.Forward);
            return new NodeEnvelopeCurve(definition);
        }

        Heresy.Core.Instruments.InstrumentDefinition Instrument(
            ObjectId id, ObjectId sampleId, ObjectId envelopeId)
        {
            Heresy.Core.Instruments.InstrumentDefinition definition =
                new(id, "Atomic Instrument");
            definition.ToneSpecifications.Add(
                new Heresy.Core.Instruments.ToneSpecification
                {
                    SourceId = sampleId, VolumeEnvelopeId = envelopeId,
                });
            definition.ToneTable.Add(0);
            return definition;
        }

        TwoEnvelopeResolver oldCurves = new(envelopeA, Curve(envelopeA, 1.0),
            envelopeB, Curve(envelopeB, 1.0));
        TwoEnvelopeResolver newCurves = new(envelopeA, Curve(envelopeA, 0.25),
            envelopeB, Curve(envelopeB, 0.5));
        TwoSourceResolver oldSamples = new(sampleA, unchanged, sampleB, previousB);
        TwoSourceResolver newSamples = new(sampleA, unchanged, sampleB, incompatibleB);
        TwoSourceResolver oldInstruments = new(
            instrumentA,
            new Heresy.Render.Instruments.InstrumentSound(
                Instrument(instrumentA, sampleA, envelopeA), oldSamples, oldCurves),
            instrumentB,
            new Heresy.Render.Instruments.InstrumentSound(
                Instrument(instrumentB, sampleB, envelopeB), oldSamples, oldCurves));
        TwoSourceResolver newInstruments = new(
            instrumentA,
            new Heresy.Render.Instruments.InstrumentSound(
                Instrument(instrumentA, sampleA, envelopeA), newSamples, newCurves),
            instrumentB,
            new Heresy.Render.Instruments.InstrumentSound(
                Instrument(instrumentB, sampleB, envelopeB), newSamples, newCurves));

        FmSynthGraph Graph(double scalar)
        {
            List<FmSynthNode> nodes = [
                new FmSoundSourceNode(1, instrumentA,
                    FmMultiNode.NeutralFrequencyHz),
                new FmSoundSourceNode(2, instrumentB,
                    FmMultiNode.NeutralFrequencyHz),
                new FmOperatorNode(3, FmOperatorKind.Add, [1, 2]),
                new FmConstantNode(4, scalar),
            ];
            int signal = 3;
            if (oscillatorSibling)
            {
                nodes.Add(new FmOscillatorNode(6, FmOscillatorWaveform.Sine,
                    313, minimum: -0.09, maximum: 0.09));
                nodes.Add(new FmOperatorNode(7, FmOperatorKind.Add, [3, 6]));
                signal = 7;
            }
            nodes.Add(new FmOperatorNode(5,
                FmOperatorKind.Multiply, [signal, 4]));
            if (insideMulti)
                nodes.Add(new FmMultiNode(8, 5, voiceCount: 3,
                    detune: 0, randomizePhase: false,
                    gainCompensation: true));
            return new(nodes, insideMulti ? 8 : 5);
        }
        FmSynthSound before = new(Graph(1.0), oldCurves,
            soundResolver: oldInstruments, enableLiveMultiExpansion: true);
        FmSynthSound after = new(Graph(0.5), newCurves,
            soundResolver: newInstruments, enableLiveMultiExpansion: true);
        RenderContext context = new(new RenderConfiguration(48000, [
            new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0),
        ]));
        SoundState held = before.CreateState(), reference = before.CreateState();
        before.Render(context, held, 0, 128, new float[128]);
        before.Render(context, reference, 0, 128, new float[128]);

        before.TryPrepareRunningState(after, held).Should().BeTrue();
        before.CommitPreparedRunningState(after, held);
        float[] actual = new float[160], original = new float[160];
        long allocations = GC.GetAllocatedBytesForCurrentThread();
        after.Render(context, held, 128, actual.Length, actual);
        (GC.GetAllocatedBytesForCurrentThread() - allocations).Should().Be(0L);
        before.Render(context, reference, 128, original.Length, original);
        for (int i = 0; i < actual.Length; i++)
            actual[i].Should().BeApproximately(original[i] * 0.5f, 2e-5f,
                "an incompatible selected Sample must reject both Volume changes while the independent Constant edit still adopts");
    }

    // edit at frame 20, Off at 30; 100 ms live transition ends at 120.
    // Release includes the endpoint frame; the independent 40 ms fade
    // starts only when the revised release and outgoing contribution end.
    [TestCase(0.25, 0.5, 40, 120, 160)]
    [TestCase(0.0, 0.5, 40, 71, 111)]
    [TestCase(0.25, 0.0, 40, 120, 120)]
    [TestCase(0.0, 0.0, 40, 71, 71)]
    [TestCase(0.25, 0.5, 130, 161, 201)]
    public void IndependentInstrumentReleaseKeepsProjectedBoundaryAfterVolumeTransition(
        double oldEnd, double newEnd, int revisedRelease, int fadeStart, int end)
    {
        const int rate = 1000, edit = 20, off = 30, oldRelease = 20, fade = 40;
        ObjectId sampleId = (ObjectId)8130U, instrumentId = (ObjectId)8131U,
            envelopeId = (ObjectId)8132U;
        SampleDefinition sampleDefinition = new(sampleId, "Constant PCM",
            new ExternalAssetReference("release-transition.wav"))
        {
            Loop = new SampleLoop(SampleLoopMode.Forward, 0, 400),
        };
        SampleSound sample = new(sampleDefinition,
            new MemorySampleData(rate, 1, Enumerable.Repeat(0.5f, 400).ToArray()));
        OneSourceResolver samples = new(sampleId, sample);

        FmSynthSound Build(double held, double endpoint, int release)
        {
            NodeEnvelopeDefinition curve = new(envelopeId, "Volume");
            curve.ReplaceCurve([
                new(TimeSpan.Zero, held),
                new(TimeSpan.FromMilliseconds(release), endpoint),
            ], 0, 0, EnvelopeSustainLoopMode.Forward);
            OneEnvelopeResolver envelopes = new(envelopeId, new NodeEnvelopeCurve(curve));
            Heresy.Core.Instruments.InstrumentDefinition definition =
                new(instrumentId, "Release Instrument")
                { NnaFadeDuration = TimeSpan.FromMilliseconds(fade) };
            definition.ToneSpecifications.Add(new Heresy.Core.Instruments.ToneSpecification
                { SourceId = sampleId, VolumeEnvelopeId = envelopeId });
            definition.ToneTable.Add(0);
            var instrument = new Heresy.Render.Instruments.InstrumentSound(
                definition, samples, envelopes);
            return new(new FmSynthGraph([
                new FmSoundSourceNode(1, instrumentId, FmMultiNode.NeutralFrequencyHz),
            ], 1), envelopes, soundResolver: new OneSourceResolver(instrumentId, instrument),
                enableLiveMultiExpansion: true);
        }

        RenderContext context = new(new RenderConfiguration(rate, [
            new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0),
        ]));
        // The analytic oracle is independent of the renderer's lifetime
        // projection and asserts every PCM sample, not just a reference mix.
        double Gain(double held, double endpoint, int duration, int frame)
            => held + (endpoint - held) * Math.Clamp((frame - off) / (double)duration, 0, 1);

        foreach (int block in new[] { 256, 1, 7, 31 })
        {
            FmSynthSound before = Build(0.8, oldEnd, oldRelease);
            FmSynthSound after = Build(0.6, newEnd, revisedRelease);
            SoundState state = before.CreateState();
            before.Render(context, state, 0, edit, new float[edit]);
            before.TryPrepareRunningState(after, state).Should().BeTrue();
            before.CommitPreparedRunningState(after, state);
            after.Render(context, state, edit, off - edit, new float[off - edit]);
            state.NoteOffTime = TimeSpan.FromMilliseconds(off);
            after.GetEndFrameExclusive(context, state).Should().Be(end);

            float[] actual = new float[end + 8 - off];
            for (int offset = 0; offset < actual.Length;)
            {
                int count = Math.Min(block, actual.Length - offset);
                after.Render(context, state, off + offset, count,
                    actual.AsSpan(offset, count));
                offset += count;
                // Repeated boundary queries and block preparations may not
                // forget the old curve's contribution after it is discarded.
                after.GetEndFrameExclusive(context, state).Should().Be(end);
            }
            for (int i = 0; i < actual.Length; i++)
            {
                int frame = off + i;
                double t = Math.Clamp((frame - edit) / 100.0, 0, 1);
                double w = t * t * (3 - 2 * t);
                double gain = Gain(0.8, oldEnd, oldRelease, frame) * (1 - w)
                    + Gain(0.6, newEnd, revisedRelease, frame) * w;
                double releaseGain = newEnd == 0 ? 1 :
                    1 - Math.Clamp((frame - fadeStart) / (double)fade, 0, 1);
                float expected = frame >= end ? 0 : (float)(0.5 * gain * releaseGain);
                actual[i].Should().BeApproximately(expected, 2e-6f,
                    $"frame {frame}, render block size {block}, exclusive end {end}");
            }
        }
    }

    private sealed class TwoSourceResolver(
        ObjectId firstId, ISound first, ObjectId secondId, ISound second)
        : ISoundResolver
    {
        public bool TryResolve(ObjectId sourceId, bool mixdown, out ISound? sound)
        {
            sound = sourceId == firstId ? first :
                sourceId == secondId ? second : null;
            return sound is not null;
        }
    }

    private sealed class TwoEnvelopeResolver(
        ObjectId firstId, IEnvelopeCurve first,
        ObjectId secondId, IEnvelopeCurve second)
        : IEnvelopeCurveResolver
    {
        public bool TryResolve(ObjectId requested, out IEnvelopeCurve? curve)
        {
            curve = requested == firstId ? first :
                requested == secondId ? second : null;
            return curve is not null;
        }
    }

    private sealed class OneSourceResolver(ObjectId id, ISound resolved) : ISoundResolver
    {
        public bool TryResolve(ObjectId sourceId, bool mixdown, out ISound? sound)
        {
            sound = sourceId == id ? resolved : null;
            return sound is not null;
        }
    }

    private sealed class OneEnvelopeResolver(ObjectId id, IEnvelopeCurve selected)
        : IEnvelopeCurveResolver
    {
        public bool TryResolve(ObjectId requested, out IEnvelopeCurve? curve)
        {
            curve = requested == id ? selected : null;
            return curve is not null;
        }
    }
}
