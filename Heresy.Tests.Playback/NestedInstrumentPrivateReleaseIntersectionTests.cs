using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.Playback;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

/// <summary>
/// Two nested Instruments select either a terminal Sample or a private
/// Sequence/Pattern mixdown. Actual production source preparation, the
/// coroutine timeline and the renderer jointly own release, S7x and NNA.
/// </summary>
[TestFixture]
public sealed class NestedInstrumentPrivateReleaseIntersectionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void RepeatedOffDuringDelayedS77PauseAndS78ResumeKeepsReleaseOrigin(
        bool privateSequence)
    {
        SongDocument document = CreateSong(privateSequence,
            sourceFrames: 220, releaseMilliseconds: 40,
            out ObjectId instrumentId, out _);
        NoteSchedule notes = Schedule(
            At(0, new StartNoteCommand(instrumentId)),
            At(10, new NoteOffCommand()),
            At(20, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, false)),
            At(30, new NoteOffCommand()),
            At(50, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, true)));

        float[] big = Render(document, notes, 130, [130], out _);
        float[] split = Render(document, notes, 130,
            [1, 3, 7, 11, 2, 17], out bool quiescent);
        Assert.That(split, Is.EqualTo(big).Within(1e-6f));
        Assert.Multiple(() =>
        {
            Assert.That(big[0], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(big[10], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(big[19], Is.EqualTo(0.3875f).Within(1e-6f));
            Assert.That(big[20], Is.EqualTo(0.375f).Within(1e-6f));
            Assert.That(big[49], Is.EqualTo(0.375f).Within(1e-6f),
                "S77 holds the outer envelope; the private leaf remains held.");
            Assert.That(big[50], Is.EqualTo(0.375f).Within(1e-6f));
            Assert.That(big[51], Is.EqualTo(0.3625f).Within(1e-6f));
            Assert.That(big[79], Is.EqualTo(0.0125f).Within(1e-6f));
            Assert.That(big[80], Is.Zero.Within(1e-6f),
                "Resume must finish the original 40-ms release at frame 80.");
            Assert.That(big[110], Is.Zero.Within(1e-6f));
            Assert.That(quiescent, Is.True,
                "A completed private or direct Instrument release must not linger.");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FiniteChildPcmEndsBeforePausedVolumeReleaseCompletes(
        bool privateSequence)
    {
        SongDocument document = CreateSong(privateSequence,
            sourceFrames: 65, releaseMilliseconds: 40,
            out ObjectId instrumentId, out _);
        NoteSchedule notes = Schedule(
            At(0, new StartNoteCommand(instrumentId)),
            At(10, new NoteOffCommand()),
            At(20, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, false)),
            At(50, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, true)));

        float[] pcm = Render(document, notes, 120, [3, 1, 29, 7, 13],
            out bool quiescent);
        Assert.Multiple(() =>
        {
            Assert.That(pcm[60], Is.GreaterThan(0),
                "The release remains audible before PCM natural end.");
            Assert.That(pcm[64], Is.GreaterThan(0));
            Assert.That(pcm[65], Is.Zero.Within(1e-6f),
                "Natural PCM end must cap envelope release for either "
                + "a Sample tone or a private Sequence selected by Instrument.");
            Assert.That(pcm[80], Is.Zero.Within(1e-6f));
            Assert.That(quiescent, Is.True);
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void NnaOffReleasesOldNestedInstrumentAndDelaysSecondEnvelope(
        bool privateSequence, bool authoredNna)
    {
        SongDocument document = CreateSong(privateSequence,
            sourceFrames: 220, releaseMilliseconds: 40,
            out ObjectId instrumentId, out _);
        if (authoredNna)
            ((InstrumentDefinition)document.Objects[instrumentId]).NnaOverride =
                InstrumentNnaOverride.Off;
        NoteSchedule notes = Schedule(
            At(0, new StartNoteCommand(instrumentId)),
            At(20, authoredNna
                ? [new StartNoteCommand(instrumentId)]
                : [new SetCurrentVoiceDisplacementActionCommand(NoteDisplacementAction.Off),
                    new StartNoteCommand(instrumentId)]),
            At(30, new NoteOffCommand()),
            At(40, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, false)),
            At(70, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, true)));

        float[] whole = Render(document, notes, 160, [160],
            out bool quiescent);
        float[] chunks = Render(document, notes, 160,
            [1, 7, 13, 2, 31, 5], out _);
        Assert.That(chunks, Is.EqualTo(whole).Within(1e-6f));
        Assert.Multiple(() =>
        {
            Assert.That(whole[19], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(whole[20], Is.EqualTo(1f).Within(1e-6f),
                "NNA Off must begin releasing the old Instrument note.");
            Assert.That(whole[30], Is.EqualTo(0.875f).Within(1e-6f));
            Assert.That(whole[40], Is.EqualTo(0.625f).Within(1e-6f));
            Assert.That(whole[49], Is.EqualTo(0.5125f).Within(1e-6f));
            Assert.That(whole[60], Is.EqualTo(0.375f).Within(1e-6f),
                "The old NNA tail finishes without truncating the new one.");
            Assert.That(whole[70], Is.EqualTo(0.375f).Within(1e-6f));
            Assert.That(whole[99], Is.EqualTo(0.0125f).Within(1e-6f));
            Assert.That(whole[100], Is.Zero.Within(1e-6f));
            Assert.That(quiescent, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ShortestNodeReleaseRetiresNestedInstrumentAfterFinalSample(
        bool privateSequence)
    {
        SongDocument document = CreateSong(privateSequence,
            sourceFrames: 220, releaseMilliseconds: 0,
            out ObjectId instrumentId, out _);
        NoteSchedule notes = Schedule(
            At(0, new StartNoteCommand(instrumentId)),
            At(10, new NoteOffCommand()));
        using PreparedIncrementalPlaybackPlan plan =
            Factory().CreateAdHoc(SongDocumentSnapshot.Create(document), notes);
        float[] prefix = new float[10];
        plan.Source.Render(10, prefix);
        Assert.That(prefix, Is.All.EqualTo(0.5f).Within(1e-6f));
        float[] afterOff = new float[1];
        plan.Source.Render(1, afterOff);
        Assert.That(afterOff[0], Is.EqualTo(0.5f).Within(1e-6f),
            "The node cannot jump to zero: release starts at its current value.");
        float[] finalFrame = new float[1];
        plan.Source.Render(1, finalFrame);
        Assert.That(finalFrame[0], Is.Zero.Within(1e-6f));
        plan.Source.EndInput();
        Assert.That(plan.Session.IsQuiescent, Is.True,
            "The minimum strictly increasing node release must finish after "
            + "its final PCM frame, including private Sequence tones.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PrivateSequenceRetirementPreservesReleaseUnlessRootIsCanceled(
        bool cancelRoot)
    {
        SongDocument document = CreateSong(
            privateSequence: true, sourceFrames: 1200,
            releaseMilliseconds: 40,
            out ObjectId instrumentId, out _,
            leafReleaseMilliseconds: 600);
        DataPatternDefinition privatePattern = document.Objects.Values
            .OfType<DataPatternDefinition>()
            .Single(p => p.Name == "Private leaf");
        privatePattern.Grid.GetOrCreateCell(1, 0).Note =
            new PatternNoteOff();

        // The otherwise silent future root action keeps the root's
        // invocation live past the child's own 480-ms natural end.
        // No artificial post-root PCM stream or eager event journal.
        NoteSchedule notes = Schedule(
            At(0, new StartNoteCommand(instrumentId)),
            new NoteEvent(new MusicalTime(TimeSpan.Zero, 4),
                ChannelTarget.Physical(2),
                [new SetNoteVolumeCommand(1)]));
        using PreparedIncrementalPlaybackPlan plan =
            Factory().CreateAdHoc(SongDocumentSnapshot.Create(document), notes);

        float[] intro = new float[260];
        plan.Source.Render(intro.Length, intro);
        Assert.That(intro[259], Is.GreaterThan(0),
            "The private child is in a long release after row one's Note Off.");

        if (cancelRoot)
        {
            Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.True);
            Assert.That(plan.Source.Cancel(plan.RootInvocationId), Is.False);
        }

        float[] rest = new float[520];
        int[] blocks = [1, 7, 3, 19, 11, 89];
        for (int i = 0, block = 0; i < rest.Length; block++)
        {
            int count = Math.Min(blocks[block % blocks.Length],
                rest.Length - i);
            plan.Source.Render(count, rest.AsSpan(i, count));
            i += count;
        }
        Assert.Multiple(() =>
        {
            if (cancelRoot)
            {
                Assert.That(rest[100], Is.Zero.Within(1e-6f),
                    "Explicit cancellation cuts the private release.");
                Assert.That(rest[250], Is.Zero.Within(1e-6f),
                    "The canceled root's remaining 4th-row commands are inert.");
            }
            else
            {
                Assert.That(rest[240], Is.GreaterThan(0),
                    "Private Pattern/Sequence producer retirement at 480 ms " +
                    "must not prematurely cut the releasing child voice.");
                Assert.That(rest[459], Is.GreaterThan(0),
                    "The leaf release remains audible through frame 719.");
                Assert.That(rest[460], Is.Zero.Within(1e-6f),
                    "The leaf finishes its 600-ms release at frame 720.");
            }
            Assert.That(rest[^1], Is.Zero.Within(1e-6f));
        });
    }

    [Test]
    public void PrivateChildBareSampleIgnoresOuterNoteOff()
    {
        SongDocument document = CreateSong(
            privateSequence: true, sourceFrames: 220,
            releaseMilliseconds: 40,
            out ObjectId instrumentId, out ObjectId sampleId);
        DataPatternDefinition privatePattern = document.Objects.Values
            .OfType<DataPatternDefinition>()
            .Single(p => p.Name == "Private leaf");
        privatePattern.Grid.GetOrCreateCell(0, 0).Note =
            new StartPatternNote(sampleId);

        NoteSchedule notes = Schedule(
            At(0, new StartNoteCommand(instrumentId)),
            At(10, new NoteOffCommand()),
            At(20, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, false)),
            At(50, new ApplyTrackerEnvelopeControlCommand(
                TrackerEnvelopeControlTarget.Volume, true)));
        float[] output = Render(document, notes, 110, [1, 17, 3],
            out bool quiescent);
        Assert.Multiple(() =>
        {
            Assert.That(output[9], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(output[10], Is.EqualTo(.5f).Within(1e-6f));
            Assert.That(output[60], Is.EqualTo(.25f).Within(1e-6f),
                "The private Sample supplies PCM throughout the outer release.");
            Assert.That(output[80], Is.Zero.Within(1e-6f));
            Assert.That(quiescent, Is.True);
        });
    }

    [Test]
    public void AuthoredContinueKeepsOldPrivateProducerAndVoiceAlive()
    {
        SongDocument document = CreateSong(true, 220, 40,
            out ObjectId instrumentId, out _);
        ((InstrumentDefinition)document.Objects[instrumentId]).NnaOverride =
            InstrumentNnaOverride.Continue;
        var notes = Schedule(At(0, new StartNoteCommand(instrumentId)),
            At(20, new StartNoteCommand(instrumentId)),
            At(100, new SetNoteVolumeCommand(1)));
        // Check the original failing partition BEFORE any additional
        // rendering or pool activity, retaining the original assertions.
        AssertContinuePcm(Render(document, notes, 100, [7, 19, 1], out _),
            "original partition");
        AssertContinuePcm(Render(document, notes, 100, [100], out _), "whole");
        AssertContinuePcm(Render(document, notes, 100, [1], out _), "single");
    }

    private static void AssertContinuePcm(float[] pcm, string context)
    {
        // Independent numerical oracle: distinguish a PCM mismatch from
        // a collection-constraint failure. Reject NaN and Infinity.
        int mismatch = Array.FindIndex(pcm, 0, 20,
            v => !float.IsFinite(v) || Math.Abs(v - .5f) > 1e-6);
        if (mismatch < 0)
            mismatch = Array.FindIndex(pcm, 20, 80,
                v => !float.IsFinite(v) || Math.Abs(v - 1f) > 1e-6);
        if (mismatch >= 0)
            Assert.Fail($"{context}: PCM mismatch at frame {mismatch}, " +
                $"expected {(mismatch < 20 ? .5f : 1f):R}, actual {pcm[mismatch]:R}");
        for (int frame = 0; frame < pcm.Length; frame++)
            Assert.That(pcm[frame], Is.EqualTo(frame < 20 ? .5f : 1f).Within(1e-6),
                $"{context}: scalar frame {frame}");

        // These are precisely the original two collection constraints.
        // If they fail after both numerical checks pass, report the
        // complete slice, not NUnit's abbreviated first ten entries.
        Assert.That(pcm.Take(20), Is.All.EqualTo(.5f).Within(1e-6),
            $"{context}: prefix collection, scalar oracle passed: {string.Join(", ", pcm.Take(20).Select(v => v.ToString("R")))}");
        Assert.That(pcm.Skip(20), Is.All.EqualTo(1f).Within(1e-6),
            $"{context}: suffix collection, scalar oracle passed: {string.Join(", ", pcm.Skip(20).Select(v => v.ToString("R")))}");
    }

    [Test]
    public void AuthoredContinueCollectionConstraintControl()
    {
        // Same concrete array type and LINQ iterators as the regression,
        // without executing any production renderer.
        float[] pcm = Enumerable.Repeat(.5f, 20).Concat(Enumerable.Repeat(1f, 80)).ToArray();
        AssertContinuePcm(pcm, "synthetic control");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AuthoredContinueRepeatedRendersWithDirtyBuffers(bool reuseFixture)
    {
        int[][] partitions = [[7, 19, 1], [100], [1], [19, 1, 7], [20, 1, 79]];
        SongDocument? document = null;
        NoteSchedule? notes = null;
        for (int iteration = 0; iteration < 24; iteration++)
        {
            if (!reuseFixture || document is null)
            {
                document = CreateSong(true, 220, 40, out ObjectId instrumentId, out _);
                ((InstrumentDefinition)document.Objects[instrumentId]).NnaOverride =
                    InstrumentNnaOverride.Continue;
                notes = Schedule(At(0, new StartNoteCommand(instrumentId)),
                    At(20, new StartNoteCommand(instrumentId)),
                    At(100, new SetNoteVolumeCommand(1)));
            }

            // Interleave other real playback plans, including private
            // and terminal release paths, to vary predecessor state and
            // exercise disposal/registration cleanup in the same process.
            SongDocument preceding = CreateSong(iteration % 2 == 0,
                220, 40, out ObjectId precedingId, out _);
            var precedingNotes = Schedule(At(0, new StartNoteCommand(precedingId)),
                At(10, new NoteOffCommand()));
            Render(preceding, precedingNotes, 130, partitions[iteration % partitions.Length], out _);

            for (int variant = 0; variant < partitions.Length; variant++)
            {
                float sentinel = (iteration + variant) % 2 == 0 ? float.NaN : -12345.25f;
                PoisonPcmPool(sentinel);
                int[] blocks = partitions[(variant + iteration) % partitions.Length];
                float[] actual = Render(document, notes!, 100, blocks, out _, initialPcm: sentinel);
                AssertContinuePcm(actual, $"iteration {iteration}, reused fixture {reuseFixture}, " +
                    $"partition {string.Join("/", blocks)}, sentinel {sentinel:R}");
            }
        }
    }

    private static void PoisonPcmPool(float sentinel)
    {
        // Rent several buffers from each relevant size bucket BEFORE
        // returning any of them, then dirty their entire capacities.
        // ArrayPool does not promise a particular future rental; this is
        // deliberate pressure, not a claim that all rentals are poisoned.
        float[][] rented = new float[36][];
        for (int i = 0; i < rented.Length; i++)
            rented[i] = ArrayPool<float>.Shared.Rent(16 << (i / 6));
        for (int i = rented.Length - 1; i >= 0; i--)
        {
            Array.Fill(rented[i], sentinel);
            ArrayPool<float>.Shared.Return(rented[i], clearArray: false);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IndependentOuterFadeDoesNotReleasePrivateChild(bool privateSequence)
    {
        SongDocument document = CreateSong(privateSequence, 220, 20,
            out ObjectId instrumentId, out _, leafReleaseMilliseconds: 100);
        var outer = (InstrumentDefinition)document.Objects[instrumentId];
        outer.NnaFadeDuration = TimeSpan.FromMilliseconds(40);
        var envelope = (NodeEnvelopeDefinition)document.Objects[
            outer.ToneSpecifications[0].VolumeEnvelopeId!.Value];
        envelope.ReplaceCurve([new(TimeSpan.Zero, 1.0),
            new(TimeSpan.FromMilliseconds(20), .5)], 0, 0, EnvelopeSustainLoopMode.Forward);
        var notes = Schedule(At(0, new StartNoteCommand(instrumentId)),
            At(10, new NoteOffCommand()));
        float[] whole = Render(document, notes, 130, [130], out bool quiescent);
        float[] split = Render(document, notes, 130, [1, 5, 17], out _);
        Assert.That(split, Is.EqualTo(whole).Within(1e-6));
        for (int frame = 0; frame < whole.Length; frame++)
        {
            int age = Math.Max(0, frame - 10);
            double outerGain = 1 - Math.Min(age, 20) / 40.0;
            double fadeGain = Math.Clamp(1 - (frame - 31) / 40.0, 0, 1);
            double innerGain = 1;
            Assert.That(whole[frame], Is.EqualTo(.5 * outerGain * fadeGain * innerGain)
                .Within(1e-6), $"frame {frame}");
        }
        Assert.That(quiescent, Is.True);
    }

    [TestCase(InstrumentNnaOverride.Off)]
    [TestCase(InstrumentNnaOverride.Fade)]
    [TestCase(InstrumentNnaOverride.Continue)]
    public void DisplacedPrivatePatternStillProducesLaterAuthoredNote(
        InstrumentNnaOverride action)
    {
        SongDocument document = CreateSong(true, 400, 40,
            out ObjectId instrumentId, out ObjectId sampleId);
        var outer = (InstrumentDefinition)document.Objects[instrumentId];
        outer.NnaOverride = action;
        outer.NnaFadeDuration = TimeSpan.FromMilliseconds(300);
        outer.ToneSpecifications[0] = new ToneSpecification
        { SourceId = outer.ToneSpecifications[0].SourceId };
        var child = document.Objects.Values.OfType<DataPatternDefinition>()
            .Single(p => p.Name == "Private leaf");
        child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sampleId);
        ObjectId later = document.AllocateObjectId();
        document.Add(SampleDefinition.CreateImported(later, "Later marker", "marker.wav",
            Wave(8192, 400)));
        child.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(later);
        ObjectId silence = document.AllocateObjectId();
        document.Add(SampleDefinition.CreateImported(silence, "Silence", "silent.wav",
            Wave(0, 400)));
        var notes = Schedule(At(0, new StartNoteCommand(instrumentId)),
            At(10, new StartNoteCommand(silence)),
            At(350, new SetNoteVolumeCommand(1)));
        float[] pcm = Render(document, notes, 350, [1, 7, 17], out _);
        double Gain(int frame) => action == InstrumentNnaOverride.Continue
            ? 1 : Math.Clamp(1 - (frame - 10) / 300.0, 0, 1);
        Assert.That(pcm[100], Is.EqualTo(.5 * Gain(100)).Within(1e-6));
        // Row 1 of the private Pattern begins at frame 120. Allow its
        // normal anti-click tail to decay before checking the marker.
        Assert.That(pcm[130], Is.EqualTo(.25 * Gain(130)).Within(1e-6));
        Assert.That(pcm[320], Is.EqualTo(.25 * Gain(320)).Within(1e-6));
    }

    private static SongDocument CreateSong(
        bool privateSequence, int sourceFrames, int releaseMilliseconds,
        out ObjectId instrumentId, out ObjectId sampleId,
        int leafReleaseMilliseconds = 100)
    {
        SongDocument doc = new();
        sampleId = doc.AllocateObjectId();
        doc.Add(SampleDefinition.CreateImported(sampleId, "PCM",
            "pcm.wav", Wave(16384, sourceFrames)));

        ObjectId terminal = sampleId;
        if (privateSequence)
        {
            ObjectId patternId = doc.AllocateObjectId();
            DataPatternDefinition pattern = new(patternId, "Private leaf")
            {
                RowCount = 4, ChannelCount = 1,
            };
            // Only the private Pattern's own Off/natural input end
            // releases this leaf. The outer Instrument never injects Off.
            ObjectId leafEnvelopeId = doc.AllocateObjectId();
            doc.Add(ReleaseEnvelope(leafEnvelopeId,
                leafReleaseMilliseconds));
            ObjectId leafInstrumentId = doc.AllocateObjectId();
            InstrumentDefinition leafInstrument =
                new(leafInstrumentId, "Private leaf Instrument");
            leafInstrument.ToneSpecifications.Add(new ToneSpecification
            {
                SourceId = sampleId,
                VolumeEnvelopeId = leafEnvelopeId,
            });
            leafInstrument.ToneTable.Add(0);
            doc.Add(leafInstrument);
            pattern.Grid.GetOrCreateCell(0, 0).Note =
                new StartPatternNote(leafInstrumentId);
            doc.Add(pattern);

            ObjectId sequenceId = doc.AllocateObjectId();
            DataSequenceDefinition sequence = new(sequenceId, "Private Sequence");
            sequence.Entries.Add(new SequenceEntry(patternId));
            doc.Add(sequence);
            terminal = sequenceId;
        }

        ObjectId innerId = doc.AllocateObjectId();
        InstrumentDefinition inner = new(innerId, "Inner Instrument");
        inner.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = terminal,
        });
        inner.ToneTable.Add(0);
        doc.Add(inner);

        ObjectId envelopeId = doc.AllocateObjectId();
        doc.Add(ReleaseEnvelope(envelopeId, releaseMilliseconds));
        instrumentId = doc.AllocateObjectId();
        InstrumentDefinition outer = new(instrumentId, "Outer Instrument");
        outer.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = innerId,
            VolumeEnvelopeId = envelopeId,
        });
        outer.ToneTable.Add(0);
        doc.Add(outer);
        return doc;
    }

    private static NodeEnvelopeDefinition ReleaseEnvelope(ObjectId id, int milliseconds)
    {
        NodeEnvelopeDefinition envelope = new(id, "Release");
        envelope.ReplaceCurve(
            [
                new(TimeSpan.Zero, 1.0),
                // A zero-width ADSR release cannot be represented by two
                // nodes at the same time; use the shortest valid interval.
                new(milliseconds == 0 ? TimeSpan.FromTicks(1)
                    : TimeSpan.FromMilliseconds(milliseconds), 0.0),
            ],
            0, 0, EnvelopeSustainLoopMode.Forward);
        return envelope;
    }

    private static PreparedIncrementalPlaybackFactory Factory() =>
        new(new RenderConfiguration(1000,
            [new OutputChannelConfiguration(Vector3.Zero,
                positionalImportance: 0)]));

    private static float[] Render(SongDocument doc, NoteSchedule notes,
        int frames, int[] blocks, out bool quiescent, float? initialPcm = null)
    {
        using PreparedIncrementalPlaybackPlan plan =
            Factory().CreateAdHoc(SongDocumentSnapshot.Create(doc), notes);
        float[] pcm = new float[frames];
        if (initialPcm.HasValue)
            Array.Fill(pcm, initialPcm.Value);
        for (int frame = 0, n = 0; frame < frames; n++)
        {
            int count = Math.Min(blocks[n % blocks.Length], frames - frame);
            plan.Source.Render(count, pcm.AsSpan(frame, count));
            frame += count;
        }
        plan.Source.EndInput();
        quiescent = plan.Session.IsQuiescent;
        return pcm;
    }

    private static NoteEvent At(int frame, params NoteCommand[] commands)
        => new(new MusicalTime(TimeSpan.FromMilliseconds(frame), 0),
            ChannelTarget.Physical(0), commands);

    private static NoteSchedule Schedule(params NoteEvent[] events)
    {
        NoteScheduleBuilder builder = new();
        foreach (NoteEvent note in events)
            builder.Append(note);
        return builder.Freeze();
    }

    private static byte[] Wave(short amplitude, int frames)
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
                writer.Write(amplitude);
        }
        return stream.ToArray();
    }
}
