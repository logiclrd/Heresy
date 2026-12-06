using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.Realtime;
using Heresy.Render.Playback;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class RecursiveSynthProducerProfileTests
{
    private const int Rate = 48000;
    private const int Block = 256;
    private const int DefaultWarmup = 256;

    // Opt-in longer runs / per-shape sampling use the same fixture as CI.
    // Timing is an observation, not a correctness budget or a device test.
    // Allocation-free warmed, event-free rendering is a correctness invariant.
    [Test]
    public void ProfileRecursiveSourceLayers()
    {
        string[] shapes =
        [
            "multi", "instrument", "synth-source",
            "instrument-source", "multiply",
        ];
        string? selected = Environment.GetEnvironmentVariable(
            "HERESY_RECURSIVE_PROFILE_CASE");
        if (!string.IsNullOrWhiteSpace(selected) && !shapes.Contains(selected))
            throw new ArgumentException("Unknown recursive profile case: " + selected);
        int notes = ReadInt("HERESY_RECURSIVE_PROFILE_NOTES", 0, 0, 8);
        int blocks = ReadInt("HERESY_RECURSIVE_PROFILE_BLOCKS", 12, 1, 512);
        int warmup = ReadInt("HERESY_RECURSIVE_PROFILE_WARMUP", DefaultWarmup, 16, 2048);
        int releaseWarmup = ReadInt("HERESY_RECURSIVE_PROFILE_RELEASE_WARMUP", 0, 0, 1024);
        bool randomPhase = ReadInt("HERESY_RECURSIVE_PROFILE_RANDOM_PHASE", 0, 0, 1) == 1;
        string? phase = Environment.GetEnvironmentVariable("HERESY_RECURSIVE_PROFILE_PHASE");
        if (!string.IsNullOrEmpty(phase) && phase != "held" && phase != "release")
            throw new ArgumentException("Profile phase must be held or release.");
        if (phase == "release" && selected is "multi" or "synth-source")
            throw new ArgumentException("The bare Synth controls have no release tail.");

        TestContext.Progress.WriteLine(
            $"Recursive Synth profile: {RuntimeInformation.FrameworkDescription}, " +
            $"{RuntimeInformation.OSDescription}, logical CPUs={Environment.ProcessorCount}, " +
            $"rate={Rate}, mono, block={Block}, warmup={warmup}, release warmup={releaseWarmup}, measured={blocks}, " +
            $"random phase={randomPhase}, DOTNET_TieredCompilation=" +
            (Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(default)"));
        // Empty live session measures shared transport/producer overhead.
        if (string.IsNullOrWhiteSpace(selected) && phase != "release")
            Profile("multi", 0, blocks, "held", false, warmup, releaseWarmup, randomPhase);
        foreach (int count in notes == 0 ? new[] { 1, 2, 3 } : new[] { notes })
        {
            // Reverse traversal on the middle count to reduce a consistent
            // shape-order bias; timings still include host scheduling noise.
            foreach (string shape in count == 2 ? shapes.Reverse() : shapes)
            {
                if (!string.IsNullOrWhiteSpace(selected) && shape != selected)
                    continue;
                bool releases = shape is "instrument" or "instrument-source" or "multiply";
                if (phase == "release" && !releases)
                    continue;
                Profile(shape, count, blocks, phase, releases, warmup, releaseWarmup, randomPhase);
            }
        }
    }

    private static int ReadInt(string name, int fallback, int minimum, int maximum)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(raw))
            return fallback;
        if (!int.TryParse(raw, out int parsed) || parsed < minimum || parsed > maximum)
            throw new ArgumentException($"{name} must be in {minimum}..{maximum}.");
        return parsed;
    }

    private static void Profile(string shape, int noteCount, int blocks,
        string? phase, bool releases, int warmup, int releaseWarmup, bool randomPhase)
    {
        SongDocument document = new();
        ObjectId multi = document.AllocateObjectId();
        document.Add(new FmSynthDefinition(multi, "Seven saws",
            new FmSynthGraph([
                new FmOscillatorNode(0, FmOscillatorWaveform.Sawtooth, 220,
                    minimum: -0.2, maximum: 0.2),
                new FmMultiNode(1, 0, voiceCount: 7, detune: 12,
                    randomizePhase: randomPhase, gainCompensation: true),
            ], 1)));

        ObjectId volume = document.AllocateObjectId();
        var curve = new NodeEnvelopeDefinition(volume, "Long volume release");
        curve.ReplaceCurve([
            new(TimeSpan.Zero, 0.0),
            new(TimeSpan.FromMilliseconds(5), 1.0),
            new(TimeSpan.FromMilliseconds(37), 0.92),
            new(TimeSpan.FromSeconds(12.05), 0.0),
        ], 2, 2, EnvelopeSustainLoopMode.Forward);
        document.Add(curve);
        ObjectId instrument = document.AllocateObjectId();
        var script = new ScriptInstrumentDefinition(instrument, "Selected Multi")
        { Source = "0", NnaFadeDuration = TimeSpan.FromMilliseconds(100) };
        script.ToneSpecifications.Add(new ToneSpecification
        { SourceId = multi, VolumeEnvelopeId = volume });
        document.Add(script);

        ObjectId modulation = document.AllocateObjectId();
        var triangle = new NodeEnvelopeDefinition(modulation, "PingPong multiplier");
        triangle.ReplaceCurve([
            new(TimeSpan.Zero, 0.0),
            new(TimeSpan.FromMilliseconds(5), 1.0),
            new(TimeSpan.FromMilliseconds(155), 0.25),
            new(TimeSpan.FromSeconds(12.155), 0.0),
        ], 1, 2, EnvelopeSustainLoopMode.PingPong);
        document.Add(triangle);

        ObjectId source = shape == "multi" ? multi : instrument;
        if (shape is "synth-source" or "instrument-source" or "multiply")
        {
            source = document.AllocateObjectId();
            var input = new FmSoundSourceNode(0,
                shape == "synth-source" ? multi : instrument,
                FmMultiNode.NeutralFrequencyHz);
            FmSynthGraph graph = shape == "multiply"
                ? new FmSynthGraph([input,
                    new FmEnvelopeNode(1, modulation),
                    new FmOperatorNode(2, FmOperatorKind.Multiply, [0, 1])], 2)
                : new FmSynthGraph([input], 0);
            document.Add(new FmSynthDefinition(source, shape, graph));
        }

        PlaybackRequestAudioSourceFactory factory = new(
            new RenderConfiguration(Rate,
            [
                new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0),
            ]));
        IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
            document, new NoteScheduleBuilder().Freeze(), reserveSynthMultiHeadroom: true));
        try
        {
            ILiveAudioOutputSource live = (ILiveAudioOutputSource)output;
            for (int i = 0; i < noteCount; i++)
                live.EnqueueLiveEvent(ChannelTarget.Virtual(300 + (uint)i),
                    [new StartNoteCommand(source)]);
            float[] buffer = new float[Block];
            for (int i = 0; i < warmup; i++)
                output.Render(Block, buffer);
            if (phase != "release")
                Measure(output, buffer, noteCount == 0 ? "idle" : shape, noteCount, "held", blocks);
            else
                // Align the release origin to the same held age as an ordinary run.
                for (int i = 0; i < blocks; i++)
                    output.Render(Block, buffer);
            if (releases && phase != "held")
            {
                for (int i = 0; i < noteCount; i++)
                    live.EnqueueLiveEvent(ChannelTarget.Virtual(300 + (uint)i),
                        [new NoteOffCommand()]);
                // Report the actual transition separately from continuing release.
                Measure(output, buffer, shape, noteCount, "off-boundary", 1);
                Measure(output, buffer, shape, noteCount, "release", blocks);
                if (releaseWarmup > 0)
                {
                    for (int i = 0; i < releaseWarmup; i++)
                        output.Render(Block, buffer);
                    Measure(output, buffer, shape, noteCount, "release-steady", blocks);
                }
            }
        }
        finally
        {
            (output as IDisposable)?.Dispose();
        }
    }

    private static void Measure(IAudioOutputSource output, float[] buffer,
        string shape, int notes, string phase, int blocks)
    {
        double[] elapsed = new double[blocks];
        long allocated = 0;
        double peak = 0;
        PlaybackCollectionCounts peakCounts = default;
        var diagnostics = (IPlaybackCollectionDiagnostics)output;
        for (int block = 0; block < blocks; block++)
        {
            Array.Clear(buffer);
            long beforeAllocation = GC.GetAllocatedBytesForCurrentThread();
            long before = Stopwatch.GetTimestamp();
            output.Render(Block, buffer);
            long after = Stopwatch.GetTimestamp();
            allocated += GC.GetAllocatedBytesForCurrentThread() - beforeAllocation;
            elapsed[block] = Stopwatch.GetElapsedTime(before, after).TotalMilliseconds;
            peakCounts = peakCounts.Max(diagnostics.GetCollectionCounts());
            // Keep the scan outside measurement without allocating an NUnit
            // constraint and formatted message for every successful sample.
            foreach (float value in buffer)
            {
                if (!float.IsFinite(value))
                    Assert.Fail($"{shape}, {phase}, block {block}: non-finite PCM");
                peak = Math.Max(peak, Math.Abs(value));
            }
        }
        if (notes == 0)
            Assert.That(peak, Is.Zero, "Idle control must not sound.");
        else
            Assert.That(peak, Is.GreaterThan(1e-5), "Silence is not a throughput baseline.");
        double budget = 1000.0 * Block / Rate;
        double firstHalf = elapsed.Take(Math.Max(1, blocks / 2)).Average();
        double lastHalf = elapsed.Skip(blocks / 2).Average();
        Array.Sort(elapsed);
        double median = (elapsed[(blocks - 1) / 2] + elapsed[blocks / 2]) / 2;
        double p95 = elapsed[(int)Math.Ceiling(blocks * 0.95) - 1];
        TestContext.Progress.WriteLine(
            $"Recursive Synth producer: shape={shape}, notes={notes}, phase={phase}, " +
            $"constituents/note=7, blocks={blocks}, budget ms={budget:F3}, " +
            $"median ms={median:F3}, p95 ms={p95:F3}, max ms={elapsed[^1]:F3}, " +
            $"mean us/output frame={elapsed.Sum() * 1000 / (blocks * Block):F3}, " +
            $"over budget={elapsed.Count(ms => ms > budget)}/{blocks}, " +
            $"first half mean ms={firstHalf:F3}, last half mean ms={lastHalf:F3}, "+
            $"render-thread allocated bytes={allocated}, bytes/block={(double)allocated / blocks:F1}, peak={peak:R}, " +
            $"sampled collection peaks={peakCounts}");
        // Event delivery has a different allocation contract. This block
        // includes actual Note Off commands, not just release advancement.
        // No timing assertions and no retries that could hide allocations.
        if (phase != "off-boundary")
            Assert.That(allocated, Is.Zero,
                $"{shape}, {notes} notes, {phase}: warmed steady producer allocated managed memory.");
    }
}
