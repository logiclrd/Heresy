using System;
using System.Linq;
using System.Numerics;
using System.Threading;

using Heresy.Core.Assets;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.FmSynthesis;
using Heresy.Render.Filters;
using Heresy.Render.Playback;
using Heresy.Render.Realtime;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class ExternalPreviewPitchTests
{
	private static readonly ObjectId SampleId = (ObjectId)51U;
	private static readonly ObjectId SynthId = (ObjectId)52U;
	private static readonly ChannelTarget First = ChannelTarget.Virtual(42);
	private static readonly ChannelTarget Second = ChannelTarget.Virtual(43);

	[Test]
	public void FactorValidationAndAbsoluteMidiEquivalent()
	{
		var token = new PreviewPitchControl();
		foreach (double invalid in new[] { 0, -1, double.NaN, double.NegativeInfinity,
			double.PositiveInfinity, double.Epsilon, double.MaxValue, 1.0/512, 512 })
			Assert.Throws<ArgumentOutOfRangeException>(() =>
				new SetExternalPreviewPitchCommand(token, invalid));
		foreach (int wheel in new[] { 0, 7142, 8192, 9203, 16383 })
		{
			double ratio = Math.Pow(2, 2.0 * (wheel - 8192) / (12 * 8192));
			Assert.That(new SetExternalPreviewPitchCommand(token, ratio).Factor, Is.EqualTo(ratio));
		}
	}

    [TestCase(false)]
    [TestCase(true)]
    public void InitialPreviewVolumeScalesEarliestFramesWithoutChangingPitch(bool resolverBacked)
    {
        var sample = Ramp(64, 8);
        var resolver = new Resolver((SampleId, sample));
        var full = Session(8, resolver);
        var quiet = Session(8, resolver);
        NoteCommand Start(double volume) => resolverBacked
            ? new StartDirectPreviewCommand(SampleId, 1, new(new PreviewPitchControl(), 1.5), initialVolume: volume)
            : new StartSamplePreviewCommand(sample, 1) { InitialPitch = new(new PreviewPitchControl(), 1.5), InitialVolume = volume };
        full.ApplyLiveEvent(First, [Start(1)]);
        quiet.ApplyLiveEvent(First, [Start(64 / 127.0)]);
        var reference = Render(full, 8);
        var actual = Render(quiet, 8);
        Assert.That(reference[0], Is.Not.Zero);
        for (int i = 0; i < actual.Length; i++)
            Assert.That(actual[i], Is.EqualTo(reference[i] * 64 / 127.0).Within(2e-6));
    }

    [Test]
    public void SynthOnsetVolumeAndExternalBendComposeWithoutChangingAuthoredGraph()
    {
        var sourceResolver = new Resolver();
        var graph = new FmSynthGraph([
            new FmOscillatorNode(1, FmOscillatorWaveform.Sine, 440, -0.5, 0.5),
        ], 1);
        var synth = new FmSynthSound(graph, sourceResolver, soundResolver: sourceResolver);
        var resolver = new Resolver((SynthId, synth));
        var full = Session(48000, resolver);
        var quiet = Session(48000, resolver);
        var fullToken = new PreviewPitchControl();
        var quietToken = new PreviewPitchControl();
        full.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SynthId, 1, new(fullToken, 1.2))]);
        quiet.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SynthId, 1, new(quietToken, 1.2), initialVolume: 0.25)]);
        var reference = Render(full, 64);
        var actual = Render(quiet, 64);
        Assert.That(reference.Any(x => Math.Abs(x) > 0.01), Is.True);
        for (int i = 0; i < actual.Length; i++)
            Assert.That(actual[i], Is.EqualTo(reference[i] * 0.25).Within(2e-6));
        full.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(fullToken, 0.8)]);
        quiet.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(quietToken, 0.8)]);
        reference = Render(full, 64);
        actual = Render(quiet, 64);
        for (int i = 0; i < actual.Length; i++)
            Assert.That(actual[i], Is.EqualTo(reference[i] * 0.25).Within(2e-6));
    }

	[Test]
	public void PerformedRootDirectBendPreservesPhaseAndExactDisplacedOwnership()
	{
		var sample = Ramp(64, 8);
		var resolver = new Resolver((SampleId, sample));
		var performed = Session(64, resolver);
		var reference = Session(64, resolver);
		var control = new PreviewPitchControl();
		performed.ApplyLiveEvent(ChannelTarget.Physical(0),
			[new StartNoteCommand(SampleId, 1.25) { IsPerformed = true }]);
		var original = performed.CaptureRootArticulation(0)!.Value;
		Assert.That(performed.EnableRootArticulationPitch(original), Is.True);
		reference.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SampleId, 1.25, new(control, 1))]);
		Assert.That(Render(performed, 3), Is.EqualTo(Render(reference, 3)).Within(2e-6));
		Assert.That(performed.SetRootArticulationPitch(original, .75), Is.True);
		reference.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(control, .75)]);
		Assert.That(Render(performed, 5), Is.EqualTo(Render(reference, 5)).Within(2e-6));
		var oldVoice = performed.GetChannelState(0).CurrentVoice!;
		performed.ApplyLiveEvent(ChannelTarget.Physical(0),
			[new SetCurrentVoiceDisplacementActionCommand(NoteDisplacementAction.Continue),
				new StartNoteCommand(SampleId)]);
		Assert.That(performed.GetChannelState(0).CurrentVoice, Is.Not.SameAs(oldVoice));
		Assert.That(performed.SetRootArticulationPitch(original, 1.5), Is.True);
		Assert.That(oldVoice.SoundState.ExternalPreviewPitchFactor, Is.EqualTo(1.5));
		Assert.That(performed.GetChannelState(0).CurrentVoice!.SoundState.HasExternalPreviewPitch, Is.False);
		performed.ApplyRootArticulationAction(original, NoteDisplacementAction.Cut);
		Assert.That(performed.SetRootArticulationPitch(original, 1), Is.False);
	}

	[TestCase(1)]
	[TestCase(4)]
	[TestCase(64)]
	public void SampleIntegratesAbsoluteFactorsProspectivelyAndRetiresAtEof(int block)
	{
		var sample = Ramp(16, 8);
		var session = Session(16, new Resolver((SampleId, sample)));
		var token = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartSamplePreviewCommand(sample, 1.25)
			{ InitialPitch = new(token, 1.5) }]);
		double[] factors = [1.5, 0.75, 0.75, 1.125, 1.0];
		int[] deadlines = [0, 3, 7, 8, 12, 40];
		double position = 0;
		float[] actual = new float[40], expected = new float[40];
		for (int interval = 0; interval < factors.Length; interval++)
		{
			if (interval != 0)
				session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, factors[interval])]);
			for (int at = deadlines[interval]; at < deadlines[interval + 1];)
			{
				int count = Math.Min(block, deadlines[interval + 1] - at);
				session.Render(at, count, actual.AsSpan(at, count));
				at += count;
			}
			for (int i = deadlines[interval]; i < deadlines[interval + 1]; i++)
			{
				expected[i] = position < 16 ? (float)(1 + Math.Min(15, position)) : 0;
				position += 8.0 / 16 * 1.25 * factors[interval];
			}
		}
		Assert.That(actual, Is.EqualTo(expected));
		Assert.That(session.GetCollectionCounts().TargetedVirtualChannels, Is.Zero);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 2)]);
		Assert.That(Render(session, 2), Is.EqualTo(new float[2]));
		Assert.That(session.GetCollectionCounts().TargetedVirtualChannels, Is.Zero);
	}

	[Test]
	public void ControlledSampleComposesMicrotonalTargetsWithChangingMusicalCurveAndSpeed()
	{
		var sample = Ramp(128, 8);
		var session = Session(16, new Resolver((SampleId, sample)));
		// Exercise shared engine modulation explicitly: the normal
		// direct audition session does not itself install this inherited
		// musical-pitch provider. Its existing OperatorPitchCurve is used.
		session.InheritedPitchAtFrame = frame => 1.0 + frame / 100.0;
		var token = new PreviewPitchControl();
		double high = Math.Pow(2, 2.0 * (16383 - 8192) / (12 * 8192));
		double low = Math.Pow(2, -2.0 / 12);
		session.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SampleId, 1.2, new(token, high), 0.75)]);
		var first = Render(session, 8);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, low)]);
		var second = Render(session, 7);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 1)]);
		var third = Render(session, 12);
		float[] pcm = [..first, ..second, ..third];
		double position = 0;
		for (int i = 0; i < pcm.Length; i++)
		{
			Assert.That(pcm[i], Is.EqualTo(1 + position).Within(3e-6));
			double factor = i < 8 ? high : i < 15 ? low : 1;
			position += 8.0 / 16 * 1.2 * 0.75 * (1.0 + i / 100.0) * factor;
		}
	}

	[Test]
	public void EqualOnsetPitchesRetuneIndependentlyAndOldTokenCannotControlReplacement()
	{
		var sample = Ramp(64, 8);
		var session = Session(8, new Resolver((SampleId, sample)));
		var a = new PreviewPitchControl();
		var b = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartSamplePreviewCommand(sample, 1) { InitialPitch = new(a, 2) }]);
		session.ApplyLiveEvent(Second, [new StartDirectPreviewCommand(SampleId, 1, new(b, 0.5))]);
		Assert.That(Render(session, 3), Is.EqualTo(new float[] { 2, 4.5f, 7 }));
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(b, 8)]); // wrong owner
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(a, 1)]);
		session.ApplyLiveEvent(ChannelTarget.Virtual(99), [new SetExternalPreviewPitchCommand(a, 4)]);
		Assert.That(Render(session, 2), Is.EqualTo(new float[] { 9.5f, 11 }));
		Assert.That(session.GetCollectionCounts().TargetedVirtualChannels, Is.EqualTo(2));
		session.ApplyLiveEvent(First, [new NoteCutCommand()]);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(a, 4)]);
		Render(session, 16); // drain the existing anti-click tail
		var restarted = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SampleId, 1, new(restarted, 1.5))]);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(a, 8)]);
		// The same already-claimed token cannot start another articulation.
		session.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SampleId, 1, new(a, 8))]);
		Assert.That(Render(session, 3), Is.EqualTo(new float[] {12.5f, 14.5f, 16.5f}));
	}

	[Test]
	public void PingPongPcmReplacementAndRegionReanchorRetainBentFractionalPosition()
	{
		var definition = Definition();
		definition.Loop = new SampleLoop(SampleLoopMode.PingPong, 1, 5);
		var data = new MemorySampleData(8, 1, Enumerable.Range(1, 12).Select(i => (float)i).ToArray());
		var old = new SampleSound(definition, data);
		var converted = new SampleSound(definition,
			new MemorySampleData(8, 1, Enumerable.Range(101, 12).Select(i => (float)i).ToArray()));
		var session = Session(8, new Resolver((SampleId, old)));
		var token = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartSamplePreviewCommand(old, 1) { InitialPitch = new(token, 1.5) }]);
		Assert.That(Render(session, 4), Is.EqualTo(new float[] {1, 2.5f, 4, 4.5f}));
		// Unwrapped 6, backward leg actual 2 (PCM value 3).
		session.ApplyLiveEvent(ChannelTarget.AllVirtual, [new ReplaceSamplePreviewPcmCommand(converted, new uint[] {42})]);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 0.5)]);
		Assert.That(Render(session, 2), Is.EqualTo(new float[] {103, 102.5f}));
		session.ApplyLiveEvent(ChannelTarget.AllVirtual, [new ReplaceSamplePreviewPcmCommand(old, new uint[] {42})]);
		// Unwrapped 7, actual 1, now forward. Region remains compatible,
		// and Forward loop must continue from the same fractional source.
		definition.Loop = new SampleLoop(SampleLoopMode.Forward, 1, 5);
		session.ApplyLiveEvent(First, [new UpdateSamplePreviewCommand(new SampleSound(definition, data))]);
		Assert.That(Render(session, 3), Is.EqualTo(new float[] {2, 2.5f, 3}));
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 1)]);
		Assert.That(Render(session, 2), Is.EqualTo(new float[] {3.5f, 4.5f}));
	}

	[Test]
	public void IntentionalRegionRestartPreservesAbsoluteFactorAndNoteOrigin()
	{
		var definition = Definition();
		definition.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 4);
		var data = new MemorySampleData(8, 1, Enumerable.Range(1, 16).Select(i => (float)i).ToArray());
		var sample = new SampleSound(definition, data);
		var session = Session(8, new Resolver((SampleId, sample)));
		var token = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartSamplePreviewCommand(sample, 1) { InitialPitch = new(token, 1.25) }]);
		Render(session, 4);
		var voice = session.GetTargetedVoiceForTesting(First.VirtualIdentity)!;
		var state = (SampleSoundState)voice.SoundState;
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 0.5)]);
		definition.Region = new SampleRegion(8, 16);
		definition.Loop = new SampleLoop(SampleLoopMode.None, 0, 0);
		session.ApplyLiveEvent(First, [new UpdateSamplePreviewCommand(new SampleSound(definition, data))]);
		var restarted = Render(session, 4);
		// The first frame has the existing anti-click residue. By the
		// next frame (8-Hz fixture) it is gone; rate must still be 0.5.
		Assert.That(restarted.AsSpan(1).ToArray(), Is.EqualTo(new float[] { 9.5f, 10, 10.5f }));
		Assert.That(session.GetTargetedVoiceForTesting(First.VirtualIdentity), Is.SameAs(voice));
		Assert.That(voice.StartFrame, Is.Zero);
		Assert.That(state.GetPlaybackPitchPosition(8), Is.EqualTo(7));
		Assert.That(state.ExternalPreviewPitchFactor, Is.EqualTo(0.5));
		// Restoring neutral, then a relative source seek, keeps the note
		// clock and anchors at the actual bent coordinate, not unbent history.
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 1)]);
		session.ApplyLiveEvent(First, [new SeekSourceFrameCommand(1, true)]);
		Assert.That(Render(session, 2), Is.EqualTo(new float[] {12, 13}));
	}

	[Test]
	public void PreparedMixedMultiOnsetPublicationTransfersBentSamplePosition()
	{
		const int rate = 48000;
		var sample = Ramp(8192, rate);
		var resolver = new Resolver((SampleId, sample));
		FmSynthSound Make(bool random) => new(new FmSynthGraph([
			// Retain an actual oscillator in the mixed graph to require
			// worker-prepared onset histories. Its tiny, bounded amplitude
			// permits a separate, accurate reference for the Sample term.
			new FmOscillatorNode(1, FmOscillatorWaveform.Sine, 1270, -0.00001, 0.00001),
			new FmSoundSourceNode(2, SampleId, FmMultiNode.NeutralFrequencyHz),
			new FmOperatorNode(3, FmOperatorKind.Add, [1,2]),
			new FmMultiNode(4, 3, voiceCount: 2, detune: 0, randomizePhase: random,
				cycleLength: 100, gainCompensation: true),
		], 4), resolver, soundResolver: resolver, enableLiveMultiExpansion: true);
		var original = Make(false);
		var revised = Make(true);
		var session = Session(rate, new Resolver((SynthId, original)));
		var token = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SynthId, 1, new(token, 1.25))]);
		Render(session, 80);
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 0.75)]);
		Render(session, 48);
		var voice = session.GetTargetedVoiceForTesting(First.VirtualIdentity)!;
		session.AdoptLiveSynthParameters(SynthId, original, revised);
		using FirPreparationScheduler worker = new();
		session.QueuePendingFirControls(worker);
		Assert.That(SpinWait.SpinUntil(() => worker.CompletedMultiExpansionCount >= 1,
			TimeSpan.FromSeconds(5)), Is.True);
		// Another bend while the worker result is pending is the current
		// target at adoption, not the value at preparation request time.
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 1.5)]);
		session.AdoptPreparedFirControls();
		Assert.That(voice.Sound, Is.SameAs(revised));
		Assert.That(voice.SoundState.ExternalPreviewPitchFactor, Is.EqualTo(1.5));
		var output = Render(session, 180);
		for (int i = 0; i < output.Length; i++)
			Assert.That(output[i], Is.EqualTo(1 + 80 * 1.25 + 48 * 0.75 + i * 1.5).Within(0.0002),
				"Sample integral must survive the actual prepared onset transition");
		Assert.That(worker.Fault, Is.Null);
	}

	[Test]
	public void ThousandsOfRetunesKeepOneAuthoredTrajectorySegmentAndOnePositionBoundary()
	{
		var definition = Definition();
		definition.Loop = new SampleLoop(SampleLoopMode.Forward, 0, 16);
		var sample = new SampleSound(definition, new MemorySampleData(48000, 1,
			Enumerable.Range(1, 16).Select(i => i / 16f).ToArray()));
		var session = Session(48000, new Resolver((SampleId, sample)));
		var token = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartSamplePreviewCommand(sample, 1)
			{ InitialPitch = new(token, 1) }]);
		var voice = session.GetTargetedVoiceForTesting(First.VirtualIdentity)!;
		var state = (SampleSoundState)voice.SoundState;
		float[] pcm = new float[4];
		double expectedPosition = 0;
		for (int i = 0; i < 16384; i++)
		{
			double factor = i % 2 == 0 ? 1.25 : 0.75;
			session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, factor)]);
			session.Render(session.NextFrame, 4, pcm);
			expectedPosition += 4 * factor;
		}
		Assert.That(session.GetTargetedVoiceForTesting(First.VirtualIdentity), Is.SameAs(voice));
		Assert.That(state.PitchTrajectory.RetainedSegmentCount, Is.EqualTo(1));
		Assert.That(state.GetPlaybackPitchPosition(session.NextFrame), Is.EqualTo(expectedPosition));
		Assert.That(state.ExternalPreviewPitchFactor, Is.EqualTo(0.75));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void EmbeddedSampleAndMultiComposeExternalPitchDuringCompatiblePublication(bool multi)
	{
		const int rate = 1000;
		var sample = Ramp(2000, rate);
		var resolver = new Resolver((SampleId, sample));
		FmSynthSound Make(double scale)
		{
			FmSynthNode[] nodes = multi
				? [new FmSoundSourceNode(0, SampleId, FmMultiNode.NeutralFrequencyHz),
					new FmMultiNode(1, 0, voiceCount: 2, detune: 0,
						randomizePhase: false, gainCompensation: true),
					new FmConstantNode(2, scale), new FmOperatorNode(3, FmOperatorKind.Multiply, [1,2])]
				: [new FmSoundSourceNode(0, SampleId, FmMultiNode.NeutralFrequencyHz),
					new FmConstantNode(2, scale), new FmOperatorNode(3, FmOperatorKind.Multiply, [0,2])];
			return new(new FmSynthGraph(nodes, 3), resolver, soundResolver: resolver, enableLiveMultiExpansion: true);
		}
		var original = Make(0.01);
		var revised = Make(0.02);
		var session = Session(rate, new Resolver((SynthId, original)));
		var token = new PreviewPitchControl();
		session.ApplyLiveEvent(First, [new StartDirectPreviewCommand(SynthId, 1, new(token, 1.25))]);
		var first = Render(session, 128);
		for (int i = 0; i < first.Length; i++)
			Assert.That(first[i], Is.EqualTo((1 + i * 1.25) * 0.01).Within(2e-6));
		session.ApplyLiveEvent(First, [new SetExternalPreviewPitchCommand(token, 0.5)]);
		session.AdoptLiveSynthParameters(SynthId, original, revised);
		var second = Render(session, 160);
		Assert.That(session.CountOlderAudioVoices(), Is.Zero);
		// After the existing live output transition has completed, the
		// child has advanced at the new absolute rate without restarting.
		for (int i = 110; i < second.Length; i++)
			Assert.That(second[i], Is.EqualTo((1 + 128 * 1.25 + i * 0.5) * 0.02).Within(2e-5));
	}

	private static float[] Render(PlaybackSession session, int count)
	{
		var pcm = new float[count];
		session.Render(session.NextFrame, count, pcm);
		return pcm;
	}

	private static SampleDefinition Definition()
		=> new(SampleId, "Ramp", new ExternalAssetReference("ramp.wav"));

	private static SampleSound Ramp(int frames, int rate)
		=> new(Definition(), new MemorySampleData(rate, 1,
			Enumerable.Range(1, frames).Select(i => (float)i).ToArray()));

	private static PlaybackSession Session(int rate, Resolver resolver)
		=> new(new RenderContext(new RenderConfiguration(rate,
			[new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0)])),
			new NoteScheduleBuilder().Freeze(), resolver);

	private sealed class Resolver(params (ObjectId Id, ISound Sound)[] sounds)
		: ISoundResolver, IEnvelopeCurveResolver
	{
		public bool TryResolve(ObjectId id, bool mixdown, out ISound? sound)
		{
			foreach (var entry in sounds)
				if (!mixdown && entry.Id == id) { sound = entry.Sound; return true; }
			sound = null;
			return false;
		}
		public bool TryResolve(ObjectId id, out IEnvelopeCurve? curve)
		{
			curve = null;
			return false;
		}
	}
}
