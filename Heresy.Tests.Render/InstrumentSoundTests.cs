using System;
using System.Collections.Generic;
using System.Numerics;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.Instruments;
using Heresy.Render.Playback;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class InstrumentSoundTests
{
	[Test]
	public void MiddleCSelectsMappedToneAndComposesPitch()
	{
		ObjectId sourceId = (ObjectId)10U;
		ProbeSound source = new();
		TestSoundResolver sounds = new((sourceId, source));
		InstrumentDefinition definition = Instrument((ObjectId)1U);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
			PitchMultiplier = 1.5,
		});
		definition.ToneTable.Add(0);

		InstrumentSound instrument = new(
			definition,
			sounds,
			new TestEnvelopeResolver());

		SoundInvocation? invocation =
			instrument.CreateInvocation(
				pitchMultiplier: 1.0,
				playbackSpeedMultiplier: 0.75);

		Assert.That(invocation, Is.Not.Null);
		Assert.That(invocation!.Sound, Is.SameAs(source));
		Assert.That(invocation.State.PitchMultiplier, Is.EqualTo(1.5));
		Assert.That(
			invocation.State.PlaybackSpeedMultiplier,
			Is.EqualTo(0.75));
	}

	[Test]
	public void OctaveUpSelectsToneTwelveWithTwelveDivisions()
	{
		ObjectId middleSourceId = (ObjectId)10U;
		ObjectId octaveSourceId = (ObjectId)11U;
		ProbeSound middle = new();
		ProbeSound octave = new();
		TestSoundResolver sounds = new(
			(middleSourceId, middle),
			(octaveSourceId, octave));
		InstrumentDefinition definition = Instrument((ObjectId)1U);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = middleSourceId,
		});
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = octaveSourceId,
		});
		for (int i = 0; i <= 12; i++)
			definition.ToneTable.Add(-1);
		definition.ToneTable[0] = 0;
		definition.ToneTable[12] = 1;

		InstrumentSound instrument = new(
			definition,
			sounds,
			new TestEnvelopeResolver());

		SoundInvocation? invocation =
			instrument.CreateInvocation(
				pitchMultiplier: 2.0,
				playbackSpeedMultiplier: 1.0);

		Assert.That(invocation, Is.Not.Null);
		Assert.That(invocation!.Sound, Is.SameAs(octave));
		Assert.That(invocation.State.PitchMultiplier, Is.EqualTo(2.0));
	}

	[Test]
	public void OffsetMovesMiddleCToRequestedToneTableIndex()
	{
		ObjectId sourceId = (ObjectId)10U;
		ProbeSound source = new();
		InstrumentDefinition definition = Instrument((ObjectId)1U);
		definition.Offset = 3;
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
		});
		definition.ToneTable.AddRange(new[] { -1, -1, -1, 0 });

		InstrumentSound instrument = new(
			definition,
			new TestSoundResolver((sourceId, source)),
			new TestEnvelopeResolver());

		SoundInvocation? invocation =
			instrument.CreateInvocation(1.0, 1.0);

		Assert.That(invocation, Is.Not.Null);
		Assert.That(invocation!.Sound, Is.SameAs(source));
	}

	[Test]
	public void MinusOneAndOutOfRangeToneMappingsAreSilent()
	{
		ObjectId sourceId = (ObjectId)10U;
		InstrumentDefinition definition = Instrument((ObjectId)1U);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
		});
		definition.ToneTable.Add(-1);

		InstrumentSound instrument = new(
			definition,
			new TestSoundResolver((sourceId, new ProbeSound())),
			new TestEnvelopeResolver());

		Assert.That(
			instrument.CreateInvocation(1.0, 1.0),
			Is.Null);
		Assert.That(
			instrument.CreateInvocation(2.0, 1.0),
			Is.Null);
	}

	[Test]
	public void NestedInstrumentReceivesComposedPitchBeforeItsToneLookup()
	{
		ObjectId nestedId = (ObjectId)2U;
		ObjectId lowSourceId = (ObjectId)10U;
		ObjectId highSourceId = (ObjectId)11U;
		ProbeSound low = new();
		ProbeSound high = new();
		TestSoundResolver sounds = new(
			(lowSourceId, low),
			(highSourceId, high));

		InstrumentDefinition nestedDefinition = Instrument(nestedId);
		nestedDefinition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = lowSourceId,
		});
		nestedDefinition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = highSourceId,
		});
		for (int i = 0; i <= 12; i++)
			nestedDefinition.ToneTable.Add(-1);
		nestedDefinition.ToneTable[0] = 0;
		nestedDefinition.ToneTable[12] = 1;

		InstrumentSound nested = new(
			nestedDefinition,
			sounds,
			new TestEnvelopeResolver());
		sounds.Add(nestedId, nested);

		InstrumentDefinition outerDefinition = Instrument((ObjectId)1U);
		outerDefinition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = nestedId,
			PitchMultiplier = 2.0,
		});
		outerDefinition.ToneTable.Add(0);

		InstrumentSound outer = new(
			outerDefinition,
			sounds,
			new TestEnvelopeResolver());

		SoundInvocation? invocation =
			outer.CreateInvocation(1.0, 1.0);

		Assert.That(invocation, Is.Not.Null);
		Assert.That(invocation!.Sound, Is.SameAs(high));
		Assert.That(invocation.State.PitchMultiplier, Is.EqualTo(2.0));
	}

	[Test]
	public void ChildNotePolicyIsPreservedThroughInstrumentBinding()
	{
		ObjectId sourceId = (ObjectId)10U;
		ProbeSound source = new(NewNotePolicy.Continue);
		InstrumentDefinition definition = Instrument((ObjectId)1U);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
		});
		definition.ToneTable.Add(0);

		InstrumentSound instrument = new(
			definition,
			new TestSoundResolver((sourceId, source)),
			new TestEnvelopeResolver());

		SoundInvocation? invocation =
			instrument.CreateInvocation(1.0, 1.0);

		Assert.That(
			invocation!.Configuration.NewNotePolicy,
			Is.EqualTo(NewNotePolicy.Continue));
	}

	[Test]
	public void ToneVolumeEnvelopeOverridesChildEnvelopeAndReachesPcm()
	{
		ObjectId instrumentId = (ObjectId)1U;
		ObjectId sourceId = (ObjectId)10U;
		ObjectId childEnvelopeId = (ObjectId)20U;
		ObjectId toneEnvelopeId = (ObjectId)21U;

		ConstantCurve childEnvelope = new(0.75);
		ConstantCurve toneEnvelope = new(0.25);
		ProbeSound source = new(
			NewNotePolicy.Cut,
			new EnvelopeConfigurationSnapshot(
				Volume: childEnvelope),
			value: 1.0f);

		TestSoundResolver sounds = new((sourceId, source));
		TestEnvelopeResolver envelopes = new(
			(childEnvelopeId, childEnvelope),
			(toneEnvelopeId, toneEnvelope));

		InstrumentDefinition definition = Instrument(instrumentId);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
			VolumeEnvelopeId = toneEnvelopeId,
		});
		definition.ToneTable.Add(0);

		InstrumentSound instrument = new(
			definition,
			sounds,
			envelopes);
		sounds.Add(instrumentId, instrument);

		PlaybackSession session = Session(
			1,
			Schedule(
				Event(
					TimeSpan.Zero,
					new StartNoteCommand(instrumentId))),
			sounds);
		float[] output = new float[1];

		session.Render(0, 1, output);

		Assert.That(output[0], Is.EqualTo(0.25f).Within(1e-6));
	}


	[Test]
	public void InstrumentNodeEnvelopeAndUnderlyingSourceAgreeOnRepeatedNoteOffOrigin()
	{
		ObjectId instrumentId = (ObjectId)1U;
		ObjectId sourceId = (ObjectId)10U;
		ObjectId envelopeId = (ObjectId)21U;
		ProbeSound source = new(value: 1.0f);
		TestSoundResolver sounds = new((sourceId, source));
		NodeEnvelopeDefinition node = new(envelopeId, "Short release");
		node.ReplaceCurve(
			[
				new EnvelopeNode(TimeSpan.Zero, 1),
				new EnvelopeNode(TimeSpan.FromMilliseconds(4), 0),
			], 0, 0, EnvelopeSustainLoopMode.Forward);
		NodeEnvelopeCurve release = new(node);
		InstrumentDefinition definition = Instrument(instrumentId);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
			VolumeEnvelopeId = envelopeId,
		});
		definition.ToneTable.Add(0);
		sounds.Add(instrumentId, new InstrumentSound(
			definition, sounds, new TestEnvelopeResolver((envelopeId, release))));
		PlaybackSession session = Session(
			1000,
			Schedule(
				Event(TimeSpan.Zero, new StartNoteCommand(instrumentId)),
				Event(TimeSpan.FromMilliseconds(2), new NoteOffCommand()),
				Event(TimeSpan.FromMilliseconds(4), new NoteOffCommand())),
			sounds);
		float[] output = new float[9];

		session.Render(0, 5, output.AsSpan(0, 5));
		Assert.That(
			session.GetChannelState(0).CurrentVoice!.SoundState.NoteOffTime,
			Is.EqualTo(TimeSpan.FromMilliseconds(2)),
			"Instrument release envelope and terminal source must share the first Off.");
		session.Render(5, 4, output.AsSpan(5, 4));

		Assert.That(output,
			Is.EqualTo(new float[] { 1f, 1f, 1f, 0.75f, 0.5f, 0.25f, 0f, 0f, 0f })
				.Within(1e-6f));
		Assert.That(session.GetChannelState(0).CurrentVoice, Is.Null);
	}

	[Test]
	public void UnspecifiedToneEnvelopeLeavesChildEnvelopeIntact()
	{
		ObjectId sourceId = (ObjectId)10U;
		ConstantCurve childEnvelope = new(0.75);
		ProbeSound source = new(
			NewNotePolicy.Cut,
			new EnvelopeConfigurationSnapshot(
				Volume: childEnvelope));

		InstrumentDefinition definition = Instrument((ObjectId)1U);
		definition.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = sourceId,
		});
		definition.ToneTable.Add(0);

		InstrumentSound instrument = new(
			definition,
			new TestSoundResolver((sourceId, source)),
			new TestEnvelopeResolver());

		SoundInvocation? invocation =
			instrument.CreateInvocation(1.0, 1.0);

		Assert.That(
			invocation!.Configuration.Envelopes.Volume,
			Is.SameAs(childEnvelope));
	}

    [Test]
    public void InstrumentNnaHierarchicallyInheritsChildThenToneThenBlanket()
    {
        ObjectId sampleId = (ObjectId)500U;
        ObjectId innerId = (ObjectId)501U;
        ProbeSound sample = new(NewNotePolicy.Continue);
        TestSoundResolver sounds = new((sampleId, sample));

        InstrumentDefinition inner = Instrument(innerId);
        inner.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = sampleId,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Off),
        });
        inner.ToneTable.Add(0);
        InstrumentSound innerSound = new(inner, sounds, new TestEnvelopeResolver());
        sounds.Add(innerId, innerSound);

        InstrumentDefinition outer = Instrument((ObjectId)502U);
        outer.ToneSpecifications.Add(new ToneSpecification { SourceId = innerId });
        outer.ToneTable.Add(0);
        InstrumentSound outerSound = new(outer, sounds, new TestEnvelopeResolver());
        SoundInvocation inherited = outerSound.CreateInvocation(1, 1)!;
        Assert.That(inherited.Configuration.NewNotePolicy, Is.EqualTo(NewNotePolicy.Off));

        outer.ToneSpecifications[0] = new ToneSpecification
        {
            SourceId = innerId,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Cut),
        };
        SoundInvocation toneOverride = outerSound.CreateInvocation(1, 1)!;
        Assert.That(toneOverride.Configuration.NewNotePolicy, Is.EqualTo(NewNotePolicy.Cut));

        outer.NnaOverride = InstrumentNnaOverride.Fade;
        outer.NnaFadeDuration = TimeSpan.FromMilliseconds(37);
        SoundInvocation blanket = outerSound.CreateInvocation(1, 1)!;
        Assert.That(blanket.Configuration.NewNotePolicy,
            Is.EqualTo(NewNotePolicy.Fade(TimeSpan.FromMilliseconds(37))));
        Assert.That(blanket.Configuration.NewNoteFadeDuration,
            Is.EqualTo(TimeSpan.FromMilliseconds(37)));

        // A changed Instrument definition must not mutate a bound voice.
        outer.NnaOverride = InstrumentNnaOverride.Continue;
        Assert.That(blanket.Configuration.NewNotePolicy.Action,
            Is.EqualTo(NewNoteAction.Fade));
        Assert.That(outerSound.CreateInvocation(1, 1)!.Configuration.NewNotePolicy,
            Is.EqualTo(NewNotePolicy.Continue));
    }

    [Test]
    public void DataInstrumentSelectsPerToneNnaAndRejectsInvalidFade()
    {
        ObjectId sampleId = (ObjectId)510U;
        TestSoundResolver sounds = new((sampleId, new ProbeSound(NewNotePolicy.Cut)));
        InstrumentDefinition definition = Instrument((ObjectId)511U);
        definition.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = sampleId,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Continue),
        });
        definition.ToneSpecifications.Add(new ToneSpecification
        {
            SourceId = sampleId,
            Nna = InstrumentNnaSetting.Fade(TimeSpan.FromMilliseconds(12)),
        });
        definition.ToneTable.Add(0);
        for (int n = 1; n < 12; n++) definition.ToneTable.Add(-1);
        definition.ToneTable.Add(1);
        InstrumentSound inst = new(definition, sounds, new TestEnvelopeResolver());
        Assert.That(inst.CreateInvocation(1,1)!.Configuration.NewNotePolicy,
            Is.EqualTo(NewNotePolicy.Continue));
        Assert.That(inst.CreateInvocation(2,1)!.Configuration.NewNotePolicy,
            Is.EqualTo(NewNotePolicy.Fade(TimeSpan.FromMilliseconds(12))));

        Assert.DoesNotThrow(() =>
            new InstrumentNnaSetting(InstrumentNnaAction.Fade,
                TimeSpan.Zero).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new InstrumentNnaSetting(InstrumentNnaAction.Fade,
                TimeSpan.FromTicks(-1)).Validate());
        Assert.DoesNotThrow(() =>
            new InstrumentNnaSetting(InstrumentNnaAction.Off,
                TimeSpan.FromSeconds(1)).Validate());
        Assert.DoesNotThrow(() =>
            new InstrumentNnaSetting(InstrumentNnaAction.Off,
                TimeSpan.Zero).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new InstrumentNnaSetting(InstrumentNnaAction.Off,
                TimeSpan.FromTicks(-1)).Validate());
    }

    [Test]
    public void ReleaseFadeIsResolvedIndependentlyOfNnaAndCapturedAtBinding()
    {
        ObjectId source = (ObjectId)520U;
        var sounds = new TestSoundResolver((source, new ProbeSound(NewNotePolicy.Cut)));
        var definition = Instrument((ObjectId)521U);
        definition.NnaFadeDuration = TimeSpan.FromMilliseconds(120);
        definition.ToneSpecifications.Add(new ToneSpecification { SourceId = source });
        definition.ToneTable.Add(0);
        var sound = new InstrumentSound(definition, sounds, new TestEnvelopeResolver());
        foreach (InstrumentNnaOverride action in Enum.GetValues<InstrumentNnaOverride>())
        {
            definition.NnaOverride = action;
            var configuration = sound.CreateInvocation(1, 1)!.Configuration;
            Assert.That(configuration.ReleaseFadeDuration,
                Is.EqualTo(TimeSpan.FromMilliseconds(120)));
            Assert.That(configuration.NewNoteFadeDuration, Is.EqualTo(configuration.ReleaseFadeDuration));
            if (action == InstrumentNnaOverride.Fade)
                Assert.That(configuration.NewNotePolicy, Is.EqualTo(NewNotePolicy.Fade(TimeSpan.FromMilliseconds(120))));
        }

        definition.ToneSpecifications[0] = new ToneSpecification
        {
            SourceId = source,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Continue, TimeSpan.FromMilliseconds(37)),
        };
        var frozen = sound.CreateInvocation(1, 1)!.Configuration;
        Assert.That(frozen.ReleaseFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(37)));
        Assert.That(frozen.NewNotePolicy, Is.EqualTo(NewNotePolicy.Fade(TimeSpan.FromMilliseconds(37))));
        Assert.That(frozen.NewNoteFadeDuration, Is.EqualTo(frozen.ReleaseFadeDuration));
        definition.NnaOverride = InstrumentNnaOverride.Off;
        definition.NnaFadeDuration = TimeSpan.FromMilliseconds(200);
        definition.ToneSpecifications[0] = new ToneSpecification { SourceId = source };
        Assert.That(sound.CreateInvocation(1, 1)!.Configuration.ReleaseFadeDuration,
            Is.EqualTo(TimeSpan.FromMilliseconds(200)));
        Assert.That(frozen.ReleaseFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(37)));

        var script = new ScriptInstrumentDefinition((ObjectId)522U, "Script")
        { NnaFadeDuration = TimeSpan.FromMilliseconds(80) };
        var tone = new ToneSpecification { SourceId = source,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Inherit, TimeSpan.FromMilliseconds(21)) };
        var scripted = new InstrumentSound(_ => tone, sounds, new TestEnvelopeResolver(),
            (pitch, selected) => script.ResolveNna(pitch, selected, _ => InstrumentNnaAction.Off),
            selected => script.ResolveReleaseFadeDuration(selected));
        var scriptConfiguration = scripted.CreateInvocation(1, 1)!.Configuration;
        Assert.That(scriptConfiguration.ReleaseFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(21)));
        Assert.That(scriptConfiguration.NewNoteFadeDuration, Is.EqualTo(scriptConfiguration.ReleaseFadeDuration));
        Assert.That(scriptConfiguration.NewNotePolicy, Is.EqualTo(NewNotePolicy.Off));
        Assert.That(script.ResolveNna(1, tone, _ => InstrumentNnaAction.Fade),
            Is.EqualTo(InstrumentNnaSetting.Fade(TimeSpan.FromMilliseconds(21))));
        Assert.That(script.ResolveReleaseFadeDuration(new ToneSpecification { SourceId = source }),
            Is.EqualTo(TimeSpan.FromMilliseconds(80)));

        var inheritedFadeTone = new ToneSpecification { SourceId = source,
            Nna = new InstrumentNnaSetting(InstrumentNnaAction.Fade) };
        definition.NnaOverride = InstrumentNnaOverride.UseToneNna;
        definition.ToneSpecifications[0] = inheritedFadeTone;
        Assert.That(sound.CreateInvocation(1, 1)!.Configuration.NewNotePolicy,
            Is.EqualTo(NewNotePolicy.Fade(TimeSpan.FromMilliseconds(200))));
        Assert.That(script.ResolveNna(1, inheritedFadeTone),
            Is.EqualTo(InstrumentNnaSetting.Fade(TimeSpan.FromMilliseconds(80))));
    }

	private static InstrumentDefinition Instrument(ObjectId id)
		=> new(id, "Instrument")
		{
			Divisions = 12.0,
			Offset = 0,
		};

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

	private sealed class ConstantCurve : IEnvelopeCurve
	{
		private readonly double _value;

		public ConstantCurve(double value)
			=> _value = value;

		public double GetValue(
			long activeFrame,
			int sampleRate,
			long? noteOffActiveFrame)
			=> _value;
	}

	private sealed class ProbeSound : ISound
	{
		private readonly NewNotePolicy _policy;
		private readonly EnvelopeConfigurationSnapshot _envelopes;
		private readonly float _value;

		public ProbeSound(
			NewNotePolicy? policy = null,
			EnvelopeConfigurationSnapshot? envelopes = null,
			float value = 0.0f)
		{
			_policy = policy ?? NewNotePolicy.Cut;
			_envelopes =
				envelopes ?? EnvelopeConfigurationSnapshot.Empty;
			_value = value;
		}

		public NoteConfigurationSnapshot SnapshotNoteConfiguration()
			=> new(
				_policy,
				envelopes: _envelopes);

		public SoundState CreateState()
			=> new ProbeState();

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

	private sealed class ProbeState : SoundState
	{
	}

	private sealed class TestSoundResolver : ISoundResolver
	{
		private readonly Dictionary<ObjectId, ISound> _sounds = [];

		public TestSoundResolver(
			params (ObjectId Id, ISound Sound)[] sounds)
		{
			foreach ((ObjectId id, ISound sound) in sounds)
				_sounds.Add(id, sound);
		}

		public void Add(ObjectId id, ISound sound)
			=> _sounds.Add(id, sound);

		public bool TryResolve(
			ObjectId sourceId,
			bool mixdown,
			out ISound? sound)
			=> _sounds.TryGetValue(sourceId, out sound);
	}

	private sealed class TestEnvelopeResolver : IEnvelopeCurveResolver
	{
		private readonly Dictionary<ObjectId, IEnvelopeCurve> _curves = [];

		public TestEnvelopeResolver(
			params (ObjectId Id, IEnvelopeCurve Curve)[] curves)
		{
			foreach ((ObjectId id, IEnvelopeCurve curve) in curves)
				_curves.Add(id, curve);
		}

		public bool TryResolve(
			ObjectId envelopeId,
			out IEnvelopeCurve? curve)
			=> _curves.TryGetValue(envelopeId, out curve);
	}
}
