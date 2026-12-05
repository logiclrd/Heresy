using System;
using System.Collections.Generic;
using System.Numerics;

using Heresy.Core.Assets;
using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.Playback;
using Heresy.Render.Sounds;
using Heresy.Render.Timing;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class EnvelopePlaybackTests
{
	[Test]
	public void NodeCurveRendersAttackDecaySustainAndRelease()
	{
		NodeEnvelopeCurve curve = Curve(
			[(0, 0), (1, 1), (2, 0.25), (4, 0)], 2);

		Assert.That(curve.GetValue(0, 4, null), Is.EqualTo(0.0));
		Assert.That(curve.GetValue(2, 4, null), Is.EqualTo(0.5));
		Assert.That(curve.GetValue(4, 4, null), Is.EqualTo(1.0));
		Assert.That(curve.GetValue(6, 4, null), Is.EqualTo(0.625));
		Assert.That(curve.GetValue(8, 4, null), Is.EqualTo(0.25));

		Assert.That(
			curve.GetValue(12, 4, noteOffActiveFrame: 8),
			Is.EqualTo(0.125).Within(1e-12));
		Assert.That(
			curve.GetValue(16, 4, noteOffActiveFrame: 8),
			Is.EqualTo(0.0));
	}

	[Test]
	public void NodeCurveDoesNotClampNegativeEnvelopeValues()
	{
		NodeEnvelopeCurve curve = Curve([(0, -0.5), (1, 0)], 0);

		Assert.That(curve.GetValue(0, 4, null), Is.EqualTo(-0.5));
		Assert.That(
			curve.GetValue(2, 4, noteOffActiveFrame: 0),
			Is.EqualTo(-0.25).Within(1e-12));
	}

	[Test]
	public void DisabledEnvelopeHoldsItsPositionAndResumes()
	{
		EnvelopePlaybackState state = new(
			new ActiveFrameEnvelopeCurve(),
			startFrame: 10,
			sampleRate: 100);

		Assert.That(state.GetValue(20), Is.EqualTo(10.0));

		state.SetEnabled(20, false);
		Assert.That(state.GetValue(30), Is.EqualTo(10.0));
		Assert.That(state.ActiveFrame, Is.EqualTo(10));

		state.SetEnabled(30, true);
		Assert.That(state.GetValue(35), Is.EqualTo(15.0));
		Assert.That(state.ActiveFrame, Is.EqualTo(15));
	}

	[Test]
	public void NoteOffWhileDisabledStartsReleaseFromHeldEnvelopePosition()
	{
		EnvelopePlaybackState state = new(
			new ReleaseProbeEnvelopeCurve(),
			startFrame: 0,
			sampleRate: 100);

		state.GetValue(20);
		state.SetEnabled(20, false);
		state.NoteOff(50);

		Assert.That(state.NoteOffActiveFrame, Is.EqualTo(20));
		Assert.That(state.GetValue(80), Is.EqualTo(20_020.0));

		state.SetEnabled(80, true);
		Assert.That(state.GetValue(85), Is.EqualTo(20_025.0));
	}

	[Test]
	public void HistoricalEnvelopeQueriesRemainStableAfterPauseResume()
	{
		EnvelopePlaybackState state = new(
			new ActiveFrameEnvelopeCurve(),
			startFrame: 0,
			sampleRate: 100);

		Assert.That(state.GetValue(10), Is.EqualTo(10.0));
		state.SetEnabled(10, false);
		state.SetEnabled(20, true);
		Assert.That(state.GetValue(30), Is.EqualTo(20.0));

		Assert.That(state.GetValue(5), Is.EqualTo(5.0));
		Assert.That(state.ActiveFrame, Is.EqualTo(20));
	}

	[TestCase(0L)]
	[TestCase(3L)]
	[TestCase(12L)]
	public void ReconstructedReleaseKeepsHeldOriginAndConsumesElapsedAge(long elapsed)
	{
		EnvelopePlaybackState state = new(
			new ScriptEnvelopeCurve((t, release) => release < 0 ? t : 1.0 - release,
				TimeSpan.FromSeconds(1)),
			startFrame: 100, sampleRate: 10);
		Assert.That(state.GetValue(101), Is.EqualTo(0.1).Within(1e-12));
		state.NoteOff(102, elapsed);
		Assert.Multiple(() =>
		{
			Assert.That(state.NoteOffActiveFrame, Is.EqualTo(2));
			Assert.That(state.GetValue(102), Is.EqualTo(Math.Max(0, 1.0 - elapsed / 10.0)).Within(1e-12));
			Assert.That(state.ActiveFrame, Is.EqualTo(2 + elapsed));
			Assert.That(state.GetCompletionFrameExclusive(102),
				Is.EqualTo(102 + Math.Max(0, 10 - elapsed)));
			Assert.That(state.GetValue(101), Is.EqualTo(0.1).Within(1e-12));
			Assert.That(state.ActiveFrame, Is.EqualTo(2 + elapsed));
		});
		state.NoteOff(103, 50); // Cannot restart or accelerate an existing release.
		Assert.That(state.NoteOffActiveFrame, Is.EqualTo(2));
		Assert.That(state.GetValue(103),
			Is.EqualTo(Math.Max(0, 1.0 - (elapsed + 1) / 10.0)).Within(1e-12));
	}

	[Test]
	public void ReconstructedNodeReleaseRespectsPauseAndOriginalHistoricalValues()
	{
		EnvelopePlaybackState state = new(Curve([(0, 1), (1, 0)], 0),
			startFrame: 100, sampleRate: 10);
		state.NoteOff(101, 4);
		Assert.That(state.GetValue(101), Is.EqualTo(0.6).Within(1e-12));
		state.SetEnabled(103, false);
		Assert.That(state.GetValue(120), Is.EqualTo(0.4).Within(1e-12));
		Assert.That(state.GetCompletionFrameExclusive(120), Is.Null);
		state.SetEnabled(120, true);
		Assert.That(state.GetValue(122), Is.EqualTo(0.2).Within(1e-12));
		Assert.That(state.GetCompletionFrameExclusive(122), Is.EqualTo(125));
		Assert.That(state.GetValue(100), Is.EqualTo(1.0));
		Assert.That(state.GetValue(125), Is.Zero);
	}

	[Test]
	public void ReconstructedReleaseRejectsInvalidAgeBeforeChangingState()
	{
		EnvelopePlaybackState state = new(new ActiveFrameEnvelopeCurve(),
			startFrame: 0, sampleRate: 10);
		Assert.Throws<ArgumentOutOfRangeException>(() => state.NoteOff(2, -1));
		Assert.Throws<OverflowException>(() => state.NoteOff(2, long.MaxValue));
		Assert.That(state.NoteOffActiveFrame, Is.Null);
		Assert.That(state.GetValue(1), Is.EqualTo(1.0));
		state.NoteOff(2, 3);
		Assert.That(state.GetValue(2), Is.EqualTo(5.0));
	}

	[Test]
	public void RestartPreservesHistoricalReleaseAndDisabledState()
	{
		EnvelopePlaybackState state = new(new ReleaseProbeEnvelopeCurve(), 0, 100);
		state.NoteOff(10);
		Assert.That(state.GetValue(15), Is.EqualTo(10015));
		state.SetEnabled(20, false);
		state.Restart(25);
		Assert.That(state.Enabled, Is.False);
		Assert.That(state.NoteOffActiveFrame, Is.Null);
		Assert.That(state.GetValue(30), Is.Zero);
		Assert.That(state.GetValue(15), Is.EqualTo(10015));
		state.SetEnabled(30, true);
		Assert.That(state.GetValue(35), Is.EqualTo(5));
		state.NoteOff(35);
		Assert.That(state.GetValue(36), Is.EqualTo(5006));
		Assert.That(state.GetValue(15), Is.EqualTo(10015));
	}

	[Test]
	public void RetriggerRestartsReleasedVoiceEnvelopesAndKeepsPitchHistory()
	{
		ObjectId sourceId = (ObjectId)10U;
		var volume = Curve([(0, 1), (0.01, 0.5), (0.2, 0)], 1);
		var pitch = Curve([(0, 0), (0.01, 1), (0.2, 0)], 1);
		var pan = Curve([(0, 0), (0.01, 0.5), (0.2, 0)], 1);
		var filter = Curve([(0, 1), (0.01, 0.5), (0.2, 0)], 1);
		PlaybackSession session = Session(1000, Schedule(
			Event(TimeSpan.Zero, new StartNoteCommand(sourceId)),
			Event(Frame(20, 1000), new NoteOffCommand()),
			Event(Frame(40, 1000), new RetriggerCurrentVoiceCommand(0)),
			Event(Frame(70, 1000), new NoteOffCommand())),
			new TestResolver((sourceId, new ConstantSound(1,
				new EnvelopeConfigurationSnapshot(Volume: volume, Pitch: pitch,
					Panning: pan, Filter: filter)))));
		session.Render(0, 39, new float[39]);
		PlaybackVoice voice = session.GetChannelState(0).CurrentVoice!;
		Assert.That(voice.SoundState.NoteOffTime, Is.Not.Null);
		double oldPitch = voice.SoundState.PitchTrajectory.GetMultiplier(30);
		double oldPosition = voice.SoundState.PitchTrajectory.GetPosition(30);
		// Render through the event frame, not merely up to its exclusive boundary.
		session.Render(39, 2, new float[2]);
		Assert.That(session.GetChannelState(0).CurrentVoice, Is.SameAs(voice));
		Assert.That(voice.SoundState.NoteOffTime, Is.Null);
		Assert.That(voice.GetVolumeEnvelopeValue(40), Is.EqualTo(1));
		Assert.That(voice.SoundState.PitchTrajectory.GetMultiplier(40), Is.EqualTo(1).Within(1e-12));
		Assert.That(voice.SoundState.PitchTrajectory.GetMultiplier(30), Is.EqualTo(oldPitch));
		Assert.That(voice.SoundState.PitchTrajectory.GetPosition(30), Is.EqualTo(oldPosition).Within(1e-12));
		voice.SynchronizePanningEnvelope(40);
		Assert.That(voice.SoundState.Position.X, Is.Zero);
		session.Render(41, 30, new float[30]);
		Assert.That(voice.SoundState.NoteOffTime, Is.EqualTo(Frame(70, 1000)));
	}

	[Test]
	public void VolumeEnvelopeMultipliesVoiceOutput()
	{
		ObjectId sourceId = (ObjectId)10U;
		NodeEnvelopeCurve volumeEnvelope =
			Curve([(0, 0), (1, 1)], 1);

		PlaybackSession session = Session(
			4,
			Schedule(
				Event(
					Frame(0, 4),
					new StartNoteCommand(sourceId))),
			new TestResolver(
				(sourceId,
					new ConstantSound(
						1.0f,
						new EnvelopeConfigurationSnapshot(
							Volume: volumeEnvelope)))));

		float[] output = new float[4];
		session.Render(0, 4, output);

		Assert.That(
			output,
			Is.EqualTo(new[] { 0.0f, 0.25f, 0.5f, 0.75f })
				.Within(1e-6));
	}

	[Test]
	public void VolumeEnvelopeMayInvertPhase()
	{
		ObjectId sourceId = (ObjectId)10U;
		NodeEnvelopeCurve volumeEnvelope =
			Curve([(0, -0.5)], 0);

		PlaybackSession session = Session(
			4,
			Schedule(Event(TimeSpan.Zero, new StartNoteCommand(sourceId))),
			new TestResolver(
				(sourceId,
					new ConstantSound(
						1.0f,
						new EnvelopeConfigurationSnapshot(
							Volume: volumeEnvelope)))));

		float[] output = new float[1];
		session.Render(0, 1, output);

		Assert.That(output[0], Is.EqualTo(-0.5f).Within(1e-6));
	}

	[Test]
	public void SemanticEnvelopeEnableCommandPausesAndResumesVolumeEnvelope()
	{
		ObjectId sourceId = (ObjectId)10U;
		NodeEnvelopeCurve volumeEnvelope =
			Curve([(0, 0), (1, 1)], 1);

		PlaybackSession session = Session(
			4,
			Schedule(
				Event(
					Frame(0, 4),
					new StartNoteCommand(sourceId)),
				Event(
					Frame(2, 4),
					new SetEnvelopeEnabledCommand(
						EnvelopeTarget.Volume,
						false)),
				Event(
					Frame(4, 4),
					new SetEnvelopeEnabledCommand(
						EnvelopeTarget.Volume,
						true))),
			new TestResolver(
				(sourceId,
					new ConstantSound(
						1.0f,
						new EnvelopeConfigurationSnapshot(
							Volume: volumeEnvelope)))));

		float[] output = new float[6];
		session.Render(0, 6, output);

		Assert.That(
			output,
			Is.EqualTo(
				new[] { 0.0f, 0.25f, 0.5f, 0.5f, 0.5f, 0.75f })
				.Within(1e-6));
	}

	[Test]
	public void NoteOffStartsVolumeEnvelopeRelease()
	{
		ObjectId sourceId = (ObjectId)10U;
		NodeEnvelopeCurve volumeEnvelope =
			Curve([(0, 1), (1, 0)], 0);

		PlaybackSession session = Session(
			4,
			Schedule(
				Event(
					Frame(0, 4),
					new StartNoteCommand(sourceId)),
				Event(
					Frame(2, 4),
					new NoteOffCommand())),
			new TestResolver(
				(sourceId,
					new ConstantSound(
						1.0f,
						new EnvelopeConfigurationSnapshot(
							Volume: volumeEnvelope)))));

		float[] output = new float[7];
		session.Render(0, 7, output);

		Assert.That(
			output,
			Is.EqualTo(
				new[] { 1.0f, 1.0f, 1.0f, 0.75f, 0.5f, 0.25f, 0.0f })
				.Within(1e-6));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NnaFadeMultipliesContinuingSustainWithoutEnteringRelease(bool scripted)
	{
		const int rate = 4;
		ObjectId oldId = (ObjectId)10U, newId = (ObjectId)11U;
		IEnvelopeCurve envelope;
		if (scripted)
		{
			envelope = new ScriptEnvelopeCurve(
				(time, release) => release < 0
					? 0.25 + 0.75 * (time <= 1 ? time : 2 - time)
					: 0.05, TimeSpan.FromSeconds(2));
		}
		else
		{
			var definition = new NodeEnvelopeDefinition((ObjectId)1U, "Varying sustain");
			definition.ReplaceCurve(
				[new(TimeSpan.Zero, 0.25), new(TimeSpan.FromSeconds(1), 1.0),
					new(TimeSpan.FromSeconds(2), 0.0)],
				0, 1, EnvelopeSustainLoopMode.PingPong);
			envelope = new NodeEnvelopeCurve(definition);
		}
		var old = new ConstantSound(1, new EnvelopeConfigurationSnapshot(Volume: envelope),
			NewNotePolicy.Fade(TimeSpan.FromSeconds(1)));
		var silent = new ConstantSound(0, EnvelopeConfigurationSnapshot.Empty);
		PlaybackSession session = Session(rate, Schedule(
			Event(Frame(0, rate), new StartNoteCommand(oldId)),
			Event(Frame(2, rate), new StartNoteCommand(newId))),
			new TestResolver((oldId, old), (newId, silent)));

		float[] first = new float[5];
		session.Render(0, first.Length, first);
		Assert.That(first, Is.EqualTo(new[] { 0.25f, 0.4375f, 0.625f,
			0.8125f * 0.75f, 1.0f * 0.5f }).Within(1e-6));
		Assert.That(session.VirtualVoices, Has.Count.EqualTo(1));
		Assert.That(session.VirtualVoices[0].SoundState.NoteOffTime, Is.Null);
		Assert.That(session.VirtualVoices[0].FadeEndFrameExclusive, Is.EqualTo(6));
		float[] last = new float[3];
		session.Render(5, last.Length, last);
		Assert.That(last, Is.EqualTo(new[] { 0.8125f * 0.25f, 0f, 0f }).Within(1e-6));
		Assert.That(session.VirtualVoices, Is.Empty);
	}

	private static NodeEnvelopeCurve Curve(
		(double TimeSeconds, double Value)[] points, int sustainIndex)
	{
		NodeEnvelopeDefinition definition = new((ObjectId)1U, "Test envelope");
		definition.ReplaceCurve(
			Array.ConvertAll(points, p =>
				new EnvelopeNode(TimeSpan.FromSeconds(p.TimeSeconds), p.Value)),
			sustainIndex, sustainIndex, EnvelopeSustainLoopMode.Forward);
		return new NodeEnvelopeCurve(definition);
	}

	private static PlaybackSession Session(
		int sampleRate,
		NoteSchedule schedule,
		ISoundResolver resolver)
		=> new(
			new RenderContext(
				new RenderConfiguration(
					sampleRate,
					new[]
					{
						new OutputChannelConfiguration(
							Vector3.Zero,
							positionalImportance: 0.0),
					})),
			schedule,
			resolver);

	private static NoteSchedule Schedule(params NoteEvent[] events)
	{
		NoteScheduleBuilder builder = new();
		foreach (NoteEvent noteEvent in events)
			builder.Append(noteEvent);
		return builder.Freeze();
	}

	private static NoteEvent Event(
		TimeSpan time,
		params NoteCommand[] commands)
		=> new(
			new MusicalTime(time, 0.0),
			ChannelTarget.Physical(0),
			commands);

	private static TimeSpan Frame(long frame, int sampleRate)
		=> FrameTime.FrameStartTime(frame, sampleRate);

	private sealed class ActiveFrameEnvelopeCurve : IEnvelopeCurve
	{
		public double GetValue(
			long activeFrame,
			int sampleRate,
			long? noteOffActiveFrame)
			=> activeFrame;
	}

	private sealed class ReleaseProbeEnvelopeCurve : IEnvelopeCurve
	{
		public double GetValue(
			long activeFrame,
			int sampleRate,
			long? noteOffActiveFrame)
			=> activeFrame
				+ 1000.0 * (noteOffActiveFrame ?? 0);
	}

	private sealed class ConstantSound : ISound
	{
		private readonly float _value;
		private readonly EnvelopeConfigurationSnapshot _envelopes;
		private readonly NewNotePolicy _policy;

		public ConstantSound(
			float value,
			EnvelopeConfigurationSnapshot envelopes,
			NewNotePolicy? policy = null)
		{
			_value = value;
			_envelopes = envelopes;
			_policy = policy ?? NewNotePolicy.Cut;
		}

		public NoteConfigurationSnapshot SnapshotNoteConfiguration()
			=> new(
				_policy,
				envelopes: _envelopes);

		public SoundState CreateState()
			=> new ConstantSoundState();

		public long? GetEndFrameExclusive(
			RenderContext context,
			SoundState state)
			=> null;

		public void Render(
			RenderContext context,
			SoundState state,
			long startFrame,
			int frameCount,
			Span<float> destination)
		{
			for (int i = 0; i < destination.Length; i++)
				destination[i] += _value;
		}
	}

	private sealed class ConstantSoundState : SoundState
	{
	}

	private sealed class TestResolver : ISoundResolver
	{
		private readonly Dictionary<ObjectId, ISound> _sounds = [];

		public TestResolver(params (ObjectId Id, ISound Sound)[] sounds)
		{
			foreach ((ObjectId id, ISound sound) in sounds)
				_sounds.Add(id, sound);
		}

		public bool TryResolve(
			ObjectId sourceId,
			bool mixdown,
			out ISound? sound)
			=> _sounds.TryGetValue(sourceId, out sound);
	}
}
