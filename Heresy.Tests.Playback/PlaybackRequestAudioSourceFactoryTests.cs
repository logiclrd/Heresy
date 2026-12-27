using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;

using AwesomeAssertions;

using Heresy.Core.Assets;
using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Filters;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.Filters;
using Heresy.Render.Realtime;
using Heresy.Render.Samples;
using Heresy.Render.Timing;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class PlaybackRequestAudioSourceFactoryTests
{

	[Test]
	public void DemandProgressCountsOnlyOutstandingSelectedCompilationSlots()
	{
		SongDocument document = new();
		var pattern = new ScriptPatternDefinition(document.AllocateObjectId(), "Pattern")
		{ Source = "Cut(0, 0);", RowCount = 1, ChannelCount = 1 };
		document.Add(pattern);
		var sequence = new ScriptSequenceDefinition(document.AllocateObjectId(), "Sequence")
		{ Source = "return null;" };
		document.Add(sequence);
		var instrument = new ScriptInstrumentDefinition(document.AllocateObjectId(), "Instrument")
		{ Source = "-1", PitchExpression = "2.0" };
		document.Add(instrument);
		var envelope = new ScriptEnvelopeDefinition(document.AllocateObjectId(), "Envelope")
		{ Source = "0.5" };
		document.Add(envelope);
		AddSample(document, "Probe");
		var provider = new PreparationProbeSampleProvider();
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(100), provider);
		provider.Observe = () => factory.CurrentPreparation;
		PlaybackRequest coldRequest = PatternPlaybackRequest.Create(document, pattern.Id);
		using (var cold = (IDisposable)factory.Create(coldRequest))
		{
			var state = provider.Observed!;
			state.Should().NotBeNull();
			state.Snapshot.Should().BeSameAs(coldRequest.Snapshot);
			state.Total.Should().Be(6);
			state.Completed.Should().BeInRange(2, 5);
			state.Phase.Should().Be(PlaybackPreparationPhase.CompilingScripts);
			factory.CurrentPreparation.Should().BeNull();
			factory.CompletedPreparation!.Total.Should().Be(6);
			factory.CompletedPreparation!.CompletedAt.Should().NotBeNull();
		}
		// All ordinary slots were filled by the preceding preparation.
		var warmRequest = PatternPlaybackRequest.Create(document, pattern.Id);
		using (var warm = (IDisposable)factory.Create(warmRequest))
		{
			var state = provider.Observed!;
			state.Total.Should().Be(0);
			state.Completed.Should().Be(0);
			state.Phase.Should().Be(PlaybackPreparationPhase.PreparingAudio);
			factory.CurrentPreparation.Should().BeNull();
			factory.CompletedPreparation.Should().BeNull();
		}
		// F6 needs an instrumented version even if the ordinary program is warm.
		var editorRequest = PatternPlaybackRequest.Create(document, pattern.Id) with
		{ EditorCallsiteSession = 1 };
		using (var editor = (IDisposable)factory.Create(editorRequest))
		{
			var state = provider.Observed!;
			state.Total.Should().Be(1);
			state.Completed.Should().Be(1);
			state.Phase.Should().Be(PlaybackPreparationPhase.PreparingAudio);
			pattern.CompilationCache.IsPrepared(true).Should().BeTrue();
			factory.CurrentPreparation.Should().BeNull();
			factory.CompletedPreparation!.Total.Should().Be(1);
		}
		// An invalid expression must still fail through the normal playback path.
		envelope.Source = "unknownScalarName";
		Action failure = () => factory.Create(PatternPlaybackRequest.Create(document, pattern.Id));
		failure.Should().Throw<InvalidOperationException>().WithMessage("Envelope 'Envelope' failed to compile:*");
		factory.CurrentPreparation.Should().BeNull();
		factory.CompletedPreparation.Should().BeNull();
	}

	private sealed class PreparationProbeSampleProvider : ISampleDataProvider
	{
		public Func<PlaybackPreparationState?> Observe { get; set; } = () => null;
		public PlaybackPreparationState? Observed { get; private set; }

		public ISampleData GetSampleData(SampleDefinition sample)
		{
			Observed = Observe();
			return new MemorySampleData(100, 1, [0.5f]);
		}
	}

	// #89 characterization: the target is PCM from the ordinary F6
	// request, not a separately compiled approximation of each row.
	// Keep this reference test when the manual-step source is introduced.
	[Test]
	public void ContinuousPatternReferenceIsIndependentOfRowSizedRenderBlocks()
	{
		const int rate = 1000;
		int rowFrames = checked((int)FrameTime.Ceiling(
			TimeSpan.FromMilliseconds(120), rate));
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustained sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Manual step reference")
		{ RowCount = 4, ChannelCount = 2 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = sample;
		first.Note = new StartPatternNote();
		// Row 1 has no commands. The voice must continue, not restart.
		var second = pattern.Grid.GetOrCreateCell(2, 1);
		second.SourceId = sample;
		second.Note = new StartPatternNote();
		second.Volume = 0.25;
		document.Add(pattern);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate * 2).ToArray())));

		float[] uninterrupted = new float[4 * rowFrames];
		var request = PatternPlaybackRequest.Create(document, pattern.Id, repeat: true);
		var continuous = factory.Create(request);
		using var continuousCleanup = (IDisposable)continuous;
		continuous.Render(uninterrupted.Length, uninterrupted);

		float[] steppedReference = new float[uninterrupted.Length];
		var samePattern = factory.Create(PatternPlaybackRequest.Create(document, pattern.Id, repeat: true));
		using var referenceCleanup = (IDisposable)samePattern;
		for (int row = 0; row < pattern.RowCount; row++)
			samePattern.Render(rowFrames, steppedReference.AsSpan(row * rowFrames, rowFrames));

		steppedReference.Should().Equal(uninterrupted,
			"the ordinary recursive renderer retains all state across row-sized calls");
		uninterrupted[rowFrames + rowFrames / 2].Should().BeApproximately(0.5f, 1e-6f);
		uninterrupted[3 * rowFrames + rowFrames / 2].Should().BeGreaterThan(0.5f);

		// Historical 8 implementation: replace playback with a freshly
		// compiled one-row ad-hoc schedule. A silent row loses the still
		// sounding Sample even though no note-off or cut was authored.
		var legacy = factory.Create(AdHocPlaybackRequest.Create(document,
			PatternAuditionCompiler.CompileRow(pattern, 1)));
		using var legacyCleanup = (IDisposable)legacy;
		float[] isolated = new float[rowFrames];
		legacy.Render(rowFrames, isolated);
		isolated.Should().OnlyContain(value => value == 0);
	}

	[TestCase(1000)]
	[TestCase(44100)]
	public void Q22RestartsSampleAttackAndReducesVolumeInAutomaticAndManualPlayback(int rate)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Attack and tail");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Q22")
		{ RowCount = 2, ChannelCount = 1 };
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = sample;
		cell.Note = new StartPatternNote();
		cell.Volume = 1.0;
		cell.Effects.Add(new RetriggerPatternEffect(0x22));
		document.Add(pattern);

		int At(int ms) => checked((int)FrameTime.Ceiling(TimeSpan.FromMilliseconds(ms), rate));
		float[] pcm = Enumerable.Range(0, At(200))
			.Select(i => i < At(10) ? 0.5f : 0.125f).ToArray();
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, pcm)));
		IAudioOutputSource automatic = factory.Create(PatternPlaybackRequest.Create(document, pattern.Id, repeat: true));
		using var automaticCleanup = (IDisposable)automatic;
		IAudioOutputSource manual = factory.Create(ManualPatternPlaybackRequest.Create(document, pattern.Id, 0));
		using var manualCleanup = (IDisposable)manual;
		float[] regular = new float[At(180)], stepped = new float[regular.Length];
		automatic.Render(regular.Length, regular);
		for (int offset = 0; offset < stepped.Length;)
		{
			int count = Math.Min(37, stepped.Length - offset);
			manual.Render(count, stepped.AsSpan(offset, count));
			offset += count;
		}
		stepped.Should().Equal(regular);
		// Independent PCM oracle, after the existing anti-click residue has
		// decayed but while the restarted attack plateau is still present.
		// Default A06/T125: initial start at 0 ms, retriggers at 40 and 80.
		regular[At(6)].Should().BeApproximately(0.5f, 1e-6f);
		regular[At(26)].Should().BeApproximately(0.125f, 1e-6f);
		regular[At(46)].Should().BeApproximately(0.5f * 62 / 64, 1e-6f);
		regular[At(66)].Should().BeApproximately(0.125f * 62 / 64, 1e-6f);
		regular[At(86)].Should().BeApproximately(0.5f * 60 / 64, 1e-6f);
		regular[At(126)].Should().BeApproximately(0.125f * 60 / 64, 1e-6f);
		regular[At(166)].Should().BeApproximately(0.125f * 60 / 64, 1e-6f);
	}

	[TestCase(1000)]
	[TestCase(44100)]
	public void ShortSampleRetriggersAcrossSilentGapsInAutomaticAndMixedManualPlayback(int rate)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Short attack");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Short Q")
		{ RowCount = 3, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		for (int row = 0; row < 2; row++)
			pattern.Grid.GetOrCreateCell(row, 0).Effects.Add(new RetriggerPatternEffect(0x22));
		pattern.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote();
		document.Add(pattern);
		int At(int ms) => checked((int)FrameTime.Ceiling(TimeSpan.FromMilliseconds(ms), rate));
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, At(15)).ToArray())));
		using var automatic = factory.Create(document, pattern.Id);
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		float[] expected = new float[At(360)], actual = new float[expected.Length];
		automatic.Source.Render(expected.Length, expected);
		for (int row = 0; row < 3; row++)
		{
			manual.Source.DeliverManualRow(row, row == 1 ? 0 : null);
			for (int at = At(row * 120); at < At((row + 1) * 120);)
			{
				int n = Math.Min(37, At((row + 1) * 120) - at);
				manual.Source.Render(n, actual.AsSpan(at, n));
				at += n;
			}
		}
		actual.Should().Equal(expected);
		for (int attack = 0; attack < 6; attack++)
		{
			expected[At(attack * 40 + 6)].Should().BeApproximately(0.5f * (64 - 2 * attack) / 64, 1e-6f);
			expected[At(attack * 40 + 26)].Should().Be(0);
		}
		expected[At(246)].Should().BeApproximately(0.5f, 1e-6f);
	}

	// Owner's Schism reference cases, with independently enumerated attack
	// ticks and tracker volumes. Case 9 repeats the same authored start row.
	[TestCase(1, 1000)]
	[TestCase(2, 1000)]
	[TestCase(3, 1000)]
	[TestCase(4, 1000)]
	[TestCase(5, 1000)]
	[TestCase(6, 1000)]
	[TestCase(7, 1000)]
	[TestCase(8, 1000)]
	[TestCase(9, 1000)]
	[TestCase(10, 1000)]
	[TestCase(11, 1000)]
	[TestCase(12, 1000)]
	[TestCase(13, 1000)]
	[TestCase(1, 44100)]
	[TestCase(2, 44100)]
	[TestCase(3, 44100)]
	[TestCase(4, 44100)]
	[TestCase(5, 44100)]
	[TestCase(6, 44100)]
	[TestCase(7, 44100)]
	[TestCase(8, 44100)]
	[TestCase(9, 44100)]
	[TestCase(10, 44100)]
	[TestCase(11, 44100)]
	[TestCase(12, 44100)]
	[TestCase(13, 44100)]
	public void QxyOwnerCasesHaveExactAttacksAndIndependentInitializationVolume(int example, int rate)
	{
		// Each row is (new note, explicit volume in tracker units, Q byte).
		(bool Start, int? Volume, byte? Q)[] rows = example switch
		{
			1 => [(true, null, 0x22)],
			2 => [(true, null, null), (false, null, 0x22)],
			3 => [(true, null, 0x22), (false, null, null), (false, null, 0x00)],
			4 => [(true, null, null), (false, null, 0x00)],
			5 => [(true, null, null), (false, null, null), (false, null, 0x23),
				(false, null, null), (false, null, 0x91)],
			6 => [(true, 32, null), (false, null, null), (false, null, 0x22),
				(false, null, null), (false, null, 0x93)],
			7 => [(true, null, 0x71), (true, null, null)],
			8 => [(true, 32, 0xB2), (true, null, null)],
			9 => [(true, null, 0x22), (true, null, 0x22)],
			10 => [(true, null, 0x05), (false, null, 0x05), (false, null, 0x05),
				(false, null, 0x05), (false, null, 0x05)],
			11 => [(false, null, null), (true, null, 0x04), (false, null, 0x05),
				(false, null, 0x06), (false, null, 0x07), (false, null, 0x08)],
			12 => [(true, null, 0x05), (false, null, null), (false, null, 0x05),
				(false, null, 0x05), (false, null, 0x05), (false, null, null),
				(false, null, 0x05), (false, null, 0x05), (false, null, 0x05)],
			13 => [(true, null, 0x05), (false, null, null), (false, null, 0x00),
				(false, null, 0x00), (false, null, 0x00), (false, null, null),
				(false, null, 0x00), (false, null, 0x00), (false, null, 0x00)],
			_ => throw new ArgumentOutOfRangeException(nameof(example)),
		};
		(int Tick, int Volume)[] attacks = example switch
		{
			1 => [(0, 64), (2, 62), (4, 60)],
			2 => [(0, 64), (6, 62), (8, 60), (10, 58)],
			3 => [(0, 64), (2, 62), (4, 60), (12, 58), (14, 56), (16, 54)],
			4 => [(0, 64), (6, 64), (7, 64), (8, 64), (9, 64), (10, 64), (11, 64)],
			5 => [(0, 64), (12, 62), (15, 60), (24, 61), (25, 62), (26, 63),
				(27, 64), (28, 64), (29, 64)],
			6 => [(0, 32), (12, 30), (14, 28), (16, 26), (24, 27), (27, 28)],
			7 => [(0, 64), (1, 32), (2, 16), (3, 8), (4, 4), (5, 2), (6, 64)],
			8 => [(0, 32), (2, 36), (4, 40), (6, 32)],
			9 => [(0, 64), (2, 62), (4, 60), (6, 64), (8, 62), (10, 60)],
			10 => [(0, 64), (5, 64), (10, 64), (15, 64), (20, 64), (25, 64)],
			11 => [(10, 64), (14, 64), (18, 64), (23, 64), (28, 64),
				(34, 64), (40, 64), (47, 64), (55, 64)],
			12 or 13 => [(0, 64), (5, 64), (12, 64), (17, 64), (22, 64),
				(27, 64), (36, 64), (41, 64), (46, 64), (51, 64)],
			_ => throw new ArgumentOutOfRangeException(nameof(example)),
		};
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Long attack marker");
		var ordinary = new DataPatternDefinition(document.AllocateObjectId(), "Consecutive")
		{ RowCount = rows.Length, ChannelCount = 1 };
		var authored = new DataPatternDefinition(document.AllocateObjectId(), "Manual reversed")
		{ RowCount = example == 9 ? 1 : rows.Length * 2 - 1, ChannelCount = 1 };
		int ManualRow(int row) => example == 9 ? 0 : (rows.Length - 1 - row) * 2;
		void Populate(DataPatternDefinition pattern, int row, (bool Start, int? Volume, byte? Q) spec)
		{
			if (!spec.Start && !spec.Volume.HasValue && !spec.Q.HasValue)
				return;
			var cell = pattern.Grid.GetOrCreateCell(row, 0);
			if (spec.Start)
			{
				cell.SourceId = sample;
				cell.Note = new StartPatternNote();
			}
			if (spec.Volume.HasValue)
				cell.Volume = spec.Volume.Value / 64.0;
			if (spec.Q.HasValue)
				cell.Effects.Add(new RetriggerPatternEffect(spec.Q.Value));
		}
		for (int row = 0; row < rows.Length; row++)
		{
			Populate(ordinary, row, rows[row]);
			if (example != 9 || row == 0)
				Populate(authored, ManualRow(row), rows[row]);
		}
		int speed = example == 11 ? 10 : 6;
		if (example == 11)
		{
			ordinary.Grid.GetOrCreateCell(0, 0).Effects.Add(new TrackerSpeedPatternEffect(10));
			authored.Grid.GetOrCreateCell(ManualRow(0), 0).Effects.Add(new TrackerSpeedPatternEffect(10));
		}
		for (int row = 1; row < authored.RowCount; row += 2)
			authored.Grid.GetOrCreateCell(row, 0).Note = new PatternNoteCut();
		document.Add(ordinary);
		document.Add(authored);

		int At(int ms) => checked((int)FrameTime.Ceiling(TimeSpan.FromMilliseconds(ms), rate));
		float[] pcm = Enumerable.Range(0, rate * 2)
			.Select(i => i < At(10) ? 0.5f : 0.125f).ToArray();
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, pcm)));
		IAudioOutputSource automatic = factory.Create(PatternPlaybackRequest.Create(document, ordinary.Id, repeat: true));
		using var automaticCleanup = (IDisposable)automatic;
		IAudioOutputSource manual = factory.Create(ManualPatternPlaybackRequest.Create(document, authored.Id, ManualRow(0)));
		using var manualCleanup = (IDisposable)manual;
		var delivery = (IManualPatternAudioOutputSource)manual;
		int rowFrames = At(20 * speed);
		float[] regular = new float[rows.Length * rowFrames], stepped = new float[regular.Length];
		automatic.Render(regular.Length, regular);
		for (int row = 0; row < rows.Length; row++)
		{
			if (row != 0)
				delivery.EnqueueManualRow(ManualRow(row));
			for (int offset = 0; offset < rowFrames;)
			{
				int count = Math.Min(37, rowFrames - offset);
				manual.Render(count, stepped.AsSpan(row * rowFrames + offset, count));
				offset += count;
			}
		}
		stepped.Should().Equal(regular);
		int attackIndex = 0;
		int volume = 0;
		for (int tick = 0; tick < rows.Length * speed; tick++)
		{
			bool attack = attackIndex < attacks.Length && attacks[attackIndex].Tick == tick;
			if (attack)
				volume = attacks[attackIndex++].Volume;
			// Every tick is checked for both an expected attack (or its
			// absence) and the continuing tail, after anti-click decay.
			regular[At(tick * 20 + 6)].Should().BeApproximately(
				(attack ? 0.5f : 0.125f) * volume / 64, 1e-6f, $"case {example}, tick {tick} attack");
			regular[At(tick * 20 + 16)].Should().BeApproximately(
				0.125f * volume / 64, 1e-6f, $"case {example}, tick {tick} tail");
		}
		attackIndex.Should().Be(attacks.Length);
	}

	[TestCase(1000)]
	[TestCase(44100)]
	public void ManuallyDeliveredPatternRowsMatchOrdinaryPlaybackAtExactCadence(int rate)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustained sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Manual reference")
		{ RowCount = 4, ChannelCount = 2 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new SetSpeedPatternEffect(4));
		first.Effects.Add(new SetTempoPatternEffect(250));
		first.Effects.Add(new RetriggerPatternEffect(0x02));
		var next = pattern.Grid.GetOrCreateCell(2, 1);
		next.Note = new StartPatternNote(sample);
		next.Volume = 0.25;
		next.Effects.Add(new TrackerNoteDelayPatternEffect(1));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate * 2).ToArray())));
		int rowFrames = checked((int)FrameTime.Ceiling(TimeSpan.FromMilliseconds(40), rate));
		float[] expected = new float[4 * rowFrames], actual = new float[4 * rowFrames];
		using var automatic = factory.Create(document, pattern.Id);
		automatic.Source.Render(expected.Length, expected);
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		for (int row = 0; row < pattern.RowCount; row++)
		{
			manual.Source.DeliverManualRow(row);
			int remaining = rowFrames, offset = row * rowFrames;
			while (remaining > 0)
			{
				int count = Math.Min(remaining, 37);
				manual.Source.Render(count, actual.AsSpan(offset, count));
				offset += count;
				remaining -= count;
			}
		}
		actual.Should().Equal(expected);
		manual.Source.IsComplete.Should().BeFalse();
		manual.Session.InputEnded.Should().BeFalse();
	}

	[TestCase(11025, false)]
	[TestCase(44100, false)]
	[TestCase(11025, true)]
	[TestCase(44100, true)]
	public void ExactCadenceUsesNaturalFractionalFrameBoundariesWithoutDrift(int rate, bool nested)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Boundary sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Fractional cadence")
		{ RowCount = 12, ChannelCount = 3 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new SetTempoPatternEffect(137));
		first.Effects.Add(new SetSpeedPatternEffect(5));
		for (int row = 1; row < pattern.RowCount; row++)
		{
			var cell = pattern.Grid.GetOrCreateCell(row, 0);
			cell.Note = new StartPatternNote(sample);
			cell.Volume = row % 2 == 0 ? 0.25 : 0.5;
			cell.Effects.Add(new RetriggerPatternEffect(0x02));
		}
		if (nested)
		{
			var child = new DataPatternDefinition(document.AllocateObjectId(), "Concurrent timing")
			{ RowCount = 12, ChannelCount = 1 };
			child.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerTempoPatternEffect(0x12));
			child.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
			document.Add(child);
			pattern.Grid.GetOrCreateCell(0, 2).Note = new StartPatternNote(child.Id);
			pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerTempoPatternEffect(0x13));
		}
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 2).Select(i => (i % 97) / 200f).ToArray())));
		float[] expected = new float[rate * 2], actual = new float[expected.Length];
		var times = new System.Collections.Generic.List<TimeSpan>();
		using var automatic = factory.Create(document, pattern.Id);
		automatic.Timeline.RowBegan += (id, row, _, _, time) =>
		{
			if (id == pattern.Id)
				times.Add(time);
		};
		automatic.Source.Render(expected.Length, expected);
		times.Should().HaveCount(pattern.RowCount);
		times.Any(time => (Int128)time.Ticks * rate % TimeSpan.TicksPerSecond != 0)
			.Should().BeTrue("at least one authored boundary is between sample frames");
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		var observed = new System.Collections.Generic.List<TimeSpan>();
		manual.Timeline.RowBegan += (id, row, _, _, time) =>
		{
			if (id == pattern.Id)
				observed.Add(time);
		};
		for (int row = 0; row < times.Count; row++)
		{
			int start = checked((int)FrameTime.Ceiling(times[row], rate));
			int end = row + 1 < times.Count
				? checked((int)FrameTime.Ceiling(times[row + 1], rate)) : actual.Length;
			manual.Source.NextFrame.Should().Be(start);
			manual.Source.DeliverManualRow(row);
			for (int offset = start; offset < end;)
			{
				int count = Math.Min(113, end - offset);
				manual.Source.Render(count, actual.AsSpan(offset, count));
				offset += count;
			}
		}
		observed.Should().Equal(times);
		actual.Should().Equal(expected);
	}

	[TestCase(11025, false)]
	[TestCase(44100, false)]
	[TestCase(11025, true)]
	[TestCase(44100, true)]
	public void ManualToOrdinaryAcquisitionAtFractionalBoundaryRetainsLiveVoicesAndChildren(int rate, bool sequence)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Boundary sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 4, ChannelCount = 3 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new SetTempoPatternEffect(137));
		first.Effects.Add(new SetSpeedPatternEffect(5));
		pattern.Grid.GetOrCreateCell(2, 0).Volume = 0.25;
		pattern.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Already running child")
		{ RowCount = 6, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		child.Grid.GetOrCreateCell(4, 0).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(child.Id);
		document.Add(pattern);
		document.Add(child);
		ObjectId root = sequence ? AddSequence(document, pattern.Id) : pattern.Id;
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 2).Select(i => (i % 97) / 200f).ToArray())));
		float[] expected = new float[rate], actual = new float[rate];
		using var automatic = factory.Create(document, root);
		var expectedVisits = new System.Collections.Generic.List<RootRowVisit>();
		automatic.Timeline.RootRowVisitBegan += expectedVisits.Add;
		automatic.Source.Render(expected.Length, expected);
		int transitionFrame = checked((int)FrameTime.Ceiling(expectedVisits[1].StartTime, rate));
		((Int128)expectedVisits[1].StartTime.Ticks * rate % TimeSpan.TicksPerSecond != 0)
			.Should().BeTrue("the transition is at an actual non-integral sample-frame boundary");
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), root,
			manualPattern: true, manualSequenceEntryIndex: sequence ? 0 : null);
		var actualVisits = new System.Collections.Generic.List<RootRowVisit>();
		manual.Timeline.RootRowVisitBegan += actualVisits.Add;
		if (sequence)
			manual.Source.DeliverManualRow(0, patternId: pattern.Id, sequenceEntryIndex: 0);
		else
			manual.Source.DeliverManualRow(0);
		manual.Source.Render(transitionFrame, actual.AsSpan(0, transitionFrame));
		long newRoot = sequence
			? manual.Source.StartAutomaticRootFromManual(1, pattern.Id, 0)
			: manual.Source.StartAutomaticRootFromManual(1);
		for (int offset = transitionFrame; offset < actual.Length;)
		{
			int count = Math.Min(113, actual.Length - offset);
			manual.Source.Render(count, actual.AsSpan(offset, count));
			offset += count;
		}
		actual.Should().Equal(expected);
		actualVisits.Select(v => (v.PatternId, v.SequenceId, v.SequenceEntryIndex, v.Row, v.StartTime))
			.Should().Equal(expectedVisits.Select(v => (v.PatternId, v.SequenceId, v.SequenceEntryIndex, v.Row, v.StartTime)));
		actualVisits[0].RootInvocationId.Should().Be(manual.RootInvocationId);
		actualVisits.Skip(1).Select(v => v.RootInvocationId).Should().OnlyContain(id => id == newRoot);
		manual.Source.Session.Should().BeSameAs(manual.Session);
		manual.Source.IsComplete.Should().BeFalse("the original manual producer remains parked");
		manual.Session.InputEnded.Should().BeFalse();
	}

	[TestCase(11025, false, 37)]
	[TestCase(44100, false, 113)]
	[TestCase(11025, true, 113)]
	[TestCase(44100, true, 37)]
	public void ColdSequenceOneShotRecordingMatchesActualOrdinaryPcmAndVisitBoundaries(int rate, bool sequence, int block)
	{
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Changing sample");
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Private child")
		{
			RowCount = 2, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value}), volume: .25); Cut(1, 0);",
		};
		document.Add(script);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
			{ RowCount = 5, ChannelCount = 3 };
		var first = pattern.Grid.GetOrCreateCell(1, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new SetTempoPatternEffect(137));
		first.Effects.Add(new SetSpeedPatternEffect(5));
		first.Effects.Add(new RetriggerPatternEffect(0x02));
		pattern.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(script.Id, mixdown: true);
		var delayed = pattern.Grid.GetOrCreateCell(2, 2);
		delayed.Note = new StartPatternNote(sample);
		delayed.Effects.Add(new TrackerNoteDelayPatternEffect(1));
		delayed.Effects.Add(new TrackerFinePatternDelayPatternEffect(2));
		delayed.Effects.Add(new TrackerPatternDelayPatternEffect(1));
		pattern.Grid.GetOrCreateCell(3, 0).Effects.Add(new TrackerTempoPatternEffect(0x11));
		for (int channel = 0; channel < 3; channel++)
			pattern.Grid.GetOrCreateCell(4, channel).Note = new PatternNoteCut();
		document.Add(pattern);
		ObjectId root = pattern.Id;
		if (sequence)
		{
			var arrangement = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
			arrangement.Entries.Add(new SequenceEntry(pattern.Id, 2));
			arrangement.Entries.Add(new SequenceEntry(script.Id, 0));
			document.Add(arrangement);
			root = arrangement.Id;
		}
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 4).Select(i => (i % 97) / 400f).ToArray())));
		using var reference = factory.Create(SongDocumentSnapshot.Create(document), root, startRow: 1);
		using var recording = factory.Create(SongDocumentSnapshot.Create(document), root,
			manualPattern: true, manualSequenceEntryIndex: sequence ? 0 : null);
		List<(ObjectId Pattern, int? Order, int Row, TimeSpan Start, TimeSpan End)> expectedVisits = [], actualVisits = [];
		void Capture(List<(ObjectId, int?, int, TimeSpan, TimeSpan)> list, RootRowVisit v, TimeSpan end, PatternFlowControl flow)
			=> list.Add((v.PatternId, v.SequenceEntryIndex, v.Row, v.StartTime, end));
		reference.Timeline.RootRowVisitEnded += (v, end, flow) => Capture(expectedVisits, v, end, flow);
		recording.Timeline.RootRowVisitEnded += (v, end, flow) => Capture(actualVisits, v, end, flow);
		recording.Source.StartAutomaticRootFromManual(1, sequence ? pattern.Id : null, sequence ? 0 : null);
		float[] expected = new float[rate * 3], actual = new float[rate * 3];
		reference.Source.Render(expected.Length, expected);
		for (int offset = 0; offset < actual.Length;)
		{
			int count = Math.Min(block, actual.Length - offset);
			recording.Source.Render(count, actual.AsSpan(offset, count));
			offset += count;
		}
		var terminal = recording.Timeline.LastRecordingTermination!.Value;
		terminal.Reason.Should().Be(RecordingHeadEndReason.NaturalEnd);
		actualVisits.Should().Equal(expectedVisits);
		actualVisits.Last().End.Should().Be(terminal.Time);
		int endFrame = (int)FrameTime.Ceiling(terminal.Time, rate);
		Assert.That(endFrame, Is.LessThan(actual.Length));
		actual.Take(endFrame).Should().Equal(expected.Take(endFrame));
	}


	[TestCase("DataPattern", false, 11025, 37)]
	[TestCase("DataPattern", true, 44100, 113)]
	[TestCase("DataSequence", false, 44100, 37)]
	[TestCase("ScriptSequence", false, 11025, 113)]
	[TestCase("ScriptPattern", false, 11025, 37)]
	[TestCase("ScriptPattern", true, 44100, 113)]
	public void ColdOrdinaryAutomaticHeadMatchesFrozenPcmAndActualVisits(
		string rootKind, bool repeat, int rate, int block)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Changing sample");
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Script")
		{
			RowCount = 3, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value}), volume: .25); Cut(2, 0);",
		};
		document.Add(script);
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Flattened child")
		{ RowCount = 6, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		child.Grid.GetOrCreateCell(5, 0).Note = new PatternNoteCut();
		document.Add(child);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 5, ChannelCount = 4 };
		var first = pattern.Grid.GetOrCreateCell(1, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new SetTempoPatternEffect(137));
		first.Effects.Add(new SetSpeedPatternEffect(5));
		first.Effects.Add(new RetriggerPatternEffect(0x02));
		pattern.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(script.Id, mixdown: true);
		pattern.Grid.GetOrCreateCell(1, 2).Note = new StartPatternNote(child.Id);
		var delayed = pattern.Grid.GetOrCreateCell(2, 3);
		delayed.Note = new StartPatternNote(sample);
		delayed.Effects.Add(new TrackerNoteDelayPatternEffect(1));
		delayed.Effects.Add(new TrackerFinePatternDelayPatternEffect(2));
		delayed.Effects.Add(new TrackerPatternDelayPatternEffect(1));
		pattern.Grid.GetOrCreateCell(3, 0).Effects.Add(new TrackerTempoPatternEffect(0x11));
		for (int channel = 0; channel < 4; channel++)
			pattern.Grid.GetOrCreateCell(4, channel).Note = new PatternNoteCut();
		document.Add(pattern);
		ObjectId root = pattern.Id;
		int? startRow = 1;
		if (rootKind == "ScriptPattern")
		{
			root = script.Id;
			startRow = 0;
		}
		else if (rootKind == "DataSequence")
		{
			var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Data sequence");
			sequence.Entries.Add(new SequenceEntry(pattern.Id, 1));
			sequence.Entries.Add(new SequenceEntry(script.Id, 0));
			document.Add(sequence);
			root = sequence.Id;
			startRow = null;
		}
		else if (rootKind == "ScriptSequence")
		{
			var sequence = new ScriptSequenceDefinition(document.AllocateObjectId(), "Script sequence")
			{
				Source = $"return sequenceIndex == 0 ? Play(_O({pattern.Id.Value})) : sequenceIndex == 1 ? Play(_O({script.Id.Value})) : null;",
			};
			document.Add(sequence);
			root = sequence.Id;
			startRow = null;
		}
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 4).Select(i => (i % 97) / 400f).ToArray())));
		var revision = document.CaptureManualSongRevision();
		using var reference = factory.Create(SongDocumentSnapshot.Create(document),
			root, startRow: startRow, repeatPattern: repeat);
		using var automatic = factory.CreateRevisionAwareAutomatic(revision,
			root, startRow: startRow, repeatPattern: repeat);
		long generation = automatic.Timeline.ActiveAutomaticGeneration!.Value;
		automatic.Timeline.ActiveRecordingGeneration.Should().BeNull();
		List<(ObjectId Pattern, int? Order, int Row, TimeSpan Start, TimeSpan End)> expectedVisits = [], actualVisits = [];
		reference.Timeline.RootRowVisitEnded += (v, end, _) =>
			expectedVisits.Add((v.PatternId, v.SequenceEntryIndex, v.Row, v.StartTime, end));
		automatic.Timeline.RootRowVisitEnded += (v, end, _) =>
			actualVisits.Add((v.PatternId, v.SequenceEntryIndex, v.Row, v.StartTime, end));
		float[] expected = new float[rate * 3], actual = new float[rate * 3];
		reference.Source.Render(expected.Length, expected);
		for (int offset = 0; offset < actual.Length;)
		{
			int count = Math.Min(block, actual.Length - offset);
			automatic.Source.Render(count, actual.AsSpan(offset, count));
			offset += count;
		}
		actual.Should().Equal(expected);
		// The frozen source can look ahead beyond its PCM frontier. Compare
		// only actual completed visits within the rendered time.
		TimeSpan through = FrameTime.FrameStartTime(actual.Length - 1, rate);
		actualVisits.Where(v => v.End <= through).Should().Equal(expectedVisits.Where(v => v.End <= through));
		actualVisits.Should().NotBeEmpty();
		automatic.Source.RecordingVisits!.GetSnapshot(generation).Availability.Should().Be(
			repeat ? RecordingHeadAvailability.Active : RecordingHeadAvailability.Terminal);
		automatic.Timeline.ActiveAutomaticGeneration.Should().Be(repeat ? generation : (long?)null);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void OrdinaryRootPublishesProspectivelyAndRejectsIncompatibleWithoutStopping(bool scriptedArrangement)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
		{ RowCount = 8, ChannelCount = 1 };
		var childCell = child.Grid.GetOrCreateCell(1, 0);
		childCell.Note = new StartPatternNote(sample);
		childCell.Volume = .5;
		document.Add(child);
		var backing = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 4, ChannelCount = 2 };
		backing.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id);
		document.Add(backing);
		var future = new DataPatternDefinition(document.AllocateObjectId(), "Future")
		{ RowCount = 3, ChannelCount = 2 };
		document.Add(future);
		ObjectId root;
		if (scriptedArrangement)
		{
			var sequence = new ScriptSequenceDefinition(document.AllocateObjectId(), "Script root")
			{
				Source = $"return sequenceIndex == 0 ? Play(_O({backing.Id.Value})) : sequenceIndex == 1 ? Play(_O({future.Id.Value})) : null;",
			};
			document.Add(sequence);
			root = sequence.Id;
		}
		else
		{
			var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Data root");
			sequence.Entries.Add(new SequenceEntry(backing.Id, 0));
			sequence.Entries.Add(new SequenceEntry(future.Id, 0));
			document.Add(sequence);
			root = sequence.Id;
		}
		var first = document.CaptureManualSongRevision();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.5f, rate * 2).ToArray())));
		using var plan = factory.CreateRevisionAwareAutomatic(first, root);
		long generation = plan.Timeline.ActiveAutomaticGeneration!.Value;
		var visits = new List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		float[] pcm = new float[800];
		plan.Source.Render(45, pcm.AsSpan(0, 45));
		backing.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(child.Id);
		document.MarkPatternNoteFieldsChanged(backing, 1, 1);
		childCell.Volume = .25;
		document.MarkPatternNoteFieldsChanged(child, 1, 0);
		future.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.MarkPatternNoteFieldsChanged(future, 0, 0);
		var second = document.CaptureManualSongRevision();
		plan.Source.PublishAutomaticRevision(generation, 2, second).Should().Be(RecordingRevisionPublication.NotPrepared);
		_ = PreparedManualSongRevision.Prepare(second, PreparedManualSongRevision.Require(first));
		plan.Source.PublishAutomaticRevision(generation, 2, second).Should().Be(RecordingRevisionPublication.Accepted);
		plan.Source.PublishAutomaticRevision(generation, 1, first).Should().Be(RecordingRevisionPublication.Stale);
		plan.Source.PublishRecordingRevision(generation, 3, first).Should().Be(RecordingRevisionPublication.Stale);
		document.Add(new DataPatternDefinition(document.AllocateObjectId(), "Incompatible member")
		{ RowCount = 1, ChannelCount = 1 });
		var incompatible = document.CaptureManualSongRevision();
		_ = PreparedManualSongRevision.Prepare(incompatible);
		plan.Source.PublishAutomaticRevision(generation, 3, incompatible).Should().Be(RecordingRevisionPublication.Incompatible);
		plan.Timeline.ActiveAutomaticGeneration.Should().Be(generation);
		plan.Timeline.ActiveRecordingGeneration.Should().BeNull();
		plan.Source.Render(755, pcm.AsSpan(45));
		visits[0].Revision.Should().BeSameAs(first);
		visits.Skip(1).Select(v => v.Revision).Should().OnlyContain(v => ReferenceEquals(v, second));
		visits.Should().Contain(v => v.PatternId == future.Id && v.Row == 0);
		pcm[130].Should().BeApproximately(.25f, 1e-6f, "the original child retained its exact catalog");
		pcm[250].Should().BeApproximately(.375f, 1e-6f, "new root onsets use the latest compatible catalog");
	}

	[Test]
	public void EarlyManualToAutomaticTransitionCancelsOnlyOutgoingRowScopedWork()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustained sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 3, ChannelCount = 1 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new TrackerNoteCutPatternEffect(4));
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate * 2).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		var began = new System.Collections.Generic.List<RootRowVisit>();
		var ended = new System.Collections.Generic.List<TimeSpan>();
		plan.Timeline.RootRowVisitBegan += began.Add;
		plan.Timeline.RootRowVisitEnded += (visit, end, flow) => ended.Add(end);
		plan.Source.DeliverManualRow(0);
		float[] output = new float[330];
		plan.Source.Render(45, output.AsSpan(0, 45));
		long auto = plan.Source.StartAutomaticRootFromManual(1);
		plan.Source.Render(output.Length - 45, output.AsSpan(45));
		output.Take(165).Should().OnlyContain(x => x == 0.5f);
		// Compare the complete PCM (including the existing click-suppression
		// tail after Cut) with explicit manual delivery at the same
		// boundaries, not an assumed instantaneous discontinuity.
		using var reference = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		float[] expected = new float[output.Length];
		reference.Source.DeliverManualRow(0);
		reference.Source.Render(45, expected.AsSpan(0, 45));
		reference.Source.DeliverManualRow(1);
		reference.Source.Render(120, expected.AsSpan(45, 120));
		reference.Source.DeliverManualRow(2);
		reference.Source.Render(expected.Length - 165, expected.AsSpan(165));
		output.Should().Equal(expected);
		began.Select(v => v.Row).Should().Equal(0, 1, 2);
		began.Select(v => v.StartTime).Should().Equal(TimeSpan.Zero,
			TimeSpan.FromMilliseconds(45), TimeSpan.FromMilliseconds(165));
		ended.Should().Equal(TimeSpan.FromMilliseconds(45), TimeSpan.FromMilliseconds(165),
			TimeSpan.FromMilliseconds(285));
		began[1].RootInvocationId.Should().Be(auto);
		plan.Source.IsComplete.Should().BeFalse();
		plan.Source.DeliverManualRow(0);
		float[] resumed = new float[20];
		plan.Source.Render(resumed.Length, resumed);
		resumed.Should().OnlyContain(x => x == 0.5f);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RecordingPatternRepeatUsesNaturalBeginningAndStableGeneration(bool sequenceScope)
	{
		const int rate = 1000;
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeat")
		{ RowCount = 4, ChannelCount = 1 };
		document.Add(pattern);
		ObjectId root = pattern.Id;
		if (sequenceScope)
		{
			var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
			sequence.Entries.Add(new SequenceEntry(pattern.Id, 2));
			sequence.Entries.Add(new SequenceEntry(pattern.Id, 1));
			document.Add(sequence);
			root = sequence.Id;
		}
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, new float[rate])));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), root,
			manualPattern: true, manualSequenceEntryIndex: sequenceScope ? 0 : null);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		if (sequenceScope)
			plan.Source.StartAutomaticRootFromManual(3, pattern.Id, 0,
				traversal: RecordingTraversal.PatternRepeat);
		else
			plan.Source.StartAutomaticRootFromManual(3, traversal: RecordingTraversal.PatternRepeat);
		long? generation = plan.Timeline.ActiveRecordingGeneration;
		generation.Should().NotBeNull();
		float[] audio = new float[600];
		plan.Source.Render(audio.Length, audio);
		visits.Select(v => v.Row).Should().Equal(sequenceScope
			? new[] { 3, 2, 3, 2, 3 } : new[] { 3, 0, 1, 2, 3 });
		if (sequenceScope)
			visits.Select(v => v.SequenceEntryIndex).Should().OnlyContain(i => i == 0);
		visits.Select(v => v.Ordinal).Distinct().Should().HaveCount(visits.Count);
		plan.Timeline.ActiveRecordingGeneration.Should().Be(generation);
		plan.Timeline.LastRecordingTermination.Should().BeNull();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RecordingRevisionAcquiresNextActualRowAndPinsPreviouslyStartedChildren(bool sequenceScope)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
		{ RowCount = 8, ChannelCount = 1 };
		var childCell = child.Grid.GetOrCreateCell(1, 0);
		childCell.Note = new StartPatternNote(sample);
		childCell.Volume = .5;
		document.Add(child);
		var backing = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 4, ChannelCount = 2 };
		backing.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id);
		document.Add(backing);
		ObjectId root = backing.Id;
		if (sequenceScope)
		{
			var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
			sequence.Entries.Add(new SequenceEntry(backing.Id, 0));
			document.Add(sequence);
			root = sequence.Id;
		}
		var first = document.CaptureManualSongRevision();
		var firstReady = PreparedManualSongRevision.Prepare(first);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.5f, rate * 2).ToArray())));
		using var plan = factory.CreateRevisionAware(first, root,
			manualSequenceEntryIndex: sequenceScope ? 0 : null);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(0, sequenceScope ? backing.Id : null,
			sequenceScope ? 0 : null, first);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		float[] pcm = new float[300];
		plan.Source.Render(45, pcm.AsSpan(0, 45));
		// The original backing generator has already looked beyond the
		// first row. Newly authored next-row content must not be missed.
		backing.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(child.Id);
		document.MarkPatternNoteFieldsChanged(backing, 1, 1);
		childCell.Volume = .25;
		document.MarkPatternNoteFieldsChanged(child, 1, 0);
		var second = document.CaptureManualSongRevision();
		plan.Source.PublishRecordingRevision(generation, 2, second).Should()
			.Be(RecordingRevisionPublication.NotPrepared);
		_ = PreparedManualSongRevision.Prepare(second, firstReady);
		plan.Source.PublishRecordingRevision(generation, 2, second).Should()
			.Be(RecordingRevisionPublication.Accepted);
		plan.Source.PublishRecordingRevision(generation, 1, first).Should()
			.Be(RecordingRevisionPublication.Stale);
		plan.Source.PublishRecordingRevision(generation + 1, 3, first).Should()
			.Be(RecordingRevisionPublication.Stale);
		childCell.Volume = 0;
		document.MarkPatternNoteFieldsChanged(child, 1, 0);
		_ = document.CaptureManualSongRevision(); // third unpublished state
		plan.Source.Render(255, pcm.AsSpan(45));
		visits.Select(v => v.Row).Should().Equal(0, 1, 2);
		visits[0].Revision.Should().BeSameAs(first);
		visits[1].Revision.Should().BeSameAs(second);
		visits[2].Revision.Should().BeSameAs(second);
		pcm[130].Should().BeApproximately(.25f, 1e-6f,
			"the old child acquires its still-pinned row");
		pcm[250].Should().BeApproximately(.375f, 1e-6f,
			"the new root row emitted a second child from the coherent new pin");

		// Metadata may also be incompatible even when the row geometry
		// happens to match; do not silently install it in this head.
		document.Add(new DataPatternDefinition(document.AllocateObjectId(), "New member")
			{ RowCount = 1, ChannelCount = 1 });
		var incompatible = document.CaptureManualSongRevision();
		_ = PreparedManualSongRevision.Prepare(incompatible);
		plan.Source.PublishRecordingRevision(generation, 3, incompatible).Should()
			.Be(RecordingRevisionPublication.Incompatible);
		plan.Timeline.ActiveRecordingGeneration.Should().BeNull();
		plan.Timeline.LastRecordingTermination!.Value.Reason.Should()
			.Be(RecordingHeadEndReason.IncompatibleRevision);
		plan.Timeline.PausedRecording.Should().BeNull();
		plan.Source.Render(180, new float[180]);
		visits.Select(v => v.Row).Should().Equal(0, 1, 2);
		plan.Source.RecordingVisits!.LookupFrame(generation, 250, rate).Availability.Should()
			.Be(RecordingTargetAvailability.Unavailable);
	}

	[Test]
	public void RecordingBackingGainChangesOnlyPcmAtProducerBoundaryAndStaysMutedWhenParked()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Changing sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 2).Select(i => .2f + (i % 97) / 200f).ToArray())));
		using var muted = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		using var audible = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		var mutedVisits = new System.Collections.Generic.List<RootRowVisit>();
		var audibleVisits = new System.Collections.Generic.List<RootRowVisit>();
		muted.Timeline.RootRowVisitBegan += mutedVisits.Add;
		audible.Timeline.RootRowVisitBegan += audibleVisits.Add;
		muted.Source.StartAutomaticRootFromManual(0, backingAudible: false);
		audible.Source.StartAutomaticRootFromManual(0);
		long generation = muted.Timeline.ActiveRecordingGeneration!.Value;
		float[] actual = new float[400], expected = new float[400];
		void Advance(int start, int count)
		{
			muted.Source.Render(count, actual.AsSpan(start, count));
			audible.Source.Render(count, expected.AsSpan(start, count));
		}
		Advance(0, 45);
		actual.Take(45).Should().OnlyContain(x => x == 0);
		muted.Source.IsAwaitingExternalInput.Should().BeFalse();
		muted.Source.SetRecordingBackingAudible(generation + 1, true).Should().BeFalse();
		muted.Source.SetRecordingBackingAudible(generation, true).Should().BeTrue();
		Advance(45, 75); // mid-row unmute
		actual.Skip(50).Take(70).Should().Equal(expected.Skip(50).Take(70));
		muted.Source.SetRecordingBackingAudible(generation, false).Should().BeTrue();
		Advance(120, 25); // mute at an exact row boundary
		actual.Skip(125).Take(20).Should().OnlyContain(x => x == 0);
		muted.Source.SetRecordingBackingAudible(generation, true).Should().BeTrue();
		Advance(145, 65);
		actual.Skip(150).Take(60).Should().Equal(expected.Skip(150).Take(60));
		muted.Source.SetRecordingBackingAudible(generation, false).Should().BeTrue();
		Advance(210, 15);
		muted.Timeline.ActiveRecordingGeneration.Should().Be(generation);
		muted.Source.RequestRecordingPause();
		audible.Source.RequestRecordingPause();
		Advance(225, 175);
		actual.Skip(215).Should().OnlyContain(x => x == 0);
		muted.Source.SetRecordingBackingAudible(generation, true).Should().BeFalse();
		mutedVisits.Select(v => (v.PatternId, v.Row, v.StartTime))
			.Should().Equal(audibleVisits.Select(v => (v.PatternId, v.Row, v.StartTime)));
		muted.Timeline.PausedRecording!.Value.EndTime.Should()
			.Be(audible.Timeline.PausedRecording!.Value.EndTime);
		muted.Source.Session.ReadRootNoteVolume(0, out _).Should()
			.Be(audible.Source.Session.ReadRootNoteVolume(0, out _));
	}

	[TestCase(45, 300, 0)]
	[TestCase(145, 300, 1)]
	[TestCase(45, 55, 0)]
	public void RecordingPauseAcknowledgesProducerVisitAndCatchUpDoesNotReexecuteRow(
		int pauseFrame, int resumeFrame, int pausedRow)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Changing sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 2).Select(i => (i % 97) / 200f).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		var ends = new System.Collections.Generic.List<(RootRowVisit Visit, TimeSpan End)>();
		var recording = new System.Collections.Generic.List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Timeline.RootRowVisitEnded += (visit, end, flow) => ends.Add((visit, end));
		plan.Timeline.RecordingVisitBegan += (generation, visit) => recording.Add(visit);
		long root = plan.Source.StartAutomaticRootFromManual(0);
		long originalGeneration = plan.Timeline.ActiveRecordingGeneration!.Value;
		int successorFrame = resumeFrame + 120;
		float[] actual = new float[successorFrame + 50], expected = new float[actual.Length];

		plan.Source.Render(pauseFrame, actual.AsSpan(0, pauseFrame));
		RecordingPause pause = plan.Source.RequestRecordingPause();
		pause.Generation.Should().Be(originalGeneration);
		pause.Visit.Should().Be(visits.Last());
		pause.Visit.Row.Should().Be(pausedRow);
		pause.RequestedAt.Should().Be(TimeSpan.FromMilliseconds(pauseFrame));
		pause.EndTime.Should().BeNull();
		plan.Timeline.ActiveRecordingGeneration.Should().BeNull();
		plan.Source.Render(resumeFrame - pauseFrame, actual.AsSpan(pauseFrame, resumeFrame - pauseFrame));
		visits.Select(visit => visit.Row).Should().Equal(Enumerable.Range(0, pausedRow + 1));
		if (resumeFrame > 120 * (pausedRow + 1))
			plan.Timeline.PausedRecording!.Value.EndTime.Should()
				.Be(TimeSpan.FromMilliseconds(120 * (pausedRow + 1)));

		plan.Source.StartAutomaticRootFromManual(pausedRow).Should().Be(root);
		long resumedGeneration = plan.Timeline.ActiveRecordingGeneration!.Value;
		resumedGeneration.Should().NotBe(originalGeneration);
		RootRowVisit catchUp = recording.Last();
		catchUp.IsCatchUp.Should().BeTrue();
		catchUp.Ordinal.Should().Be(pause.Visit.Ordinal);
		catchUp.StartTime.Should().Be(TimeSpan.FromMilliseconds(resumeFrame));
		plan.Source.Render(actual.Length - resumeFrame, actual.AsSpan(resumeFrame));

		visits.Select(visit => visit.Row).Should().Equal(Enumerable.Range(0, pausedRow + 2));
		visits.Last().StartTime.Should().Be(TimeSpan.FromMilliseconds(successorFrame));
		ends.Single(e => e.Visit.Ordinal == pause.Visit.Ordinal).End.Should()
			.Be(TimeSpan.FromMilliseconds(120 * (pausedRow + 1)));
		plan.Timeline.PausedRecording.Should().BeNull();
		plan.Source.RecordingVisits!.LookupFrame(resumedGeneration, resumeFrame + 59, rate)
			.Visit.Should().Be(catchUp);
		plan.Source.RecordingVisits.LookupFrame(resumedGeneration, resumeFrame + 60, rate)
			.Visit.Should().Be(visits.Last());

		// Full PCM oracle: ordinary manual delivery once at each true
		// authored acquisition, with the extra time consumed between.
		using var reference = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		reference.Source.DeliverManualRow(0);
		int offset = 0;
		if (pausedRow == 1)
		{
			reference.Source.Render(120, expected.AsSpan(0, 120));
			reference.Source.DeliverManualRow(1);
			offset = 120;
		}
		reference.Source.Render(successorFrame - offset, expected.AsSpan(offset, successorFrame - offset));
		reference.Source.DeliverManualRow(pausedRow + 1);
		reference.Source.Render(expected.Length - successorFrame, expected.AsSpan(successorFrame));
		actual.Should().Equal(expected);
	}

	[Test]
	public void RecordingPauseOfCatchUpRetainsOriginalRowAndDefersActualFlow()
	{
		const int rate = 1000;
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 5, ChannelCount = 2 };
		pattern.Grid.GetOrCreateCell(4, 0).Effects.Add(new TrackerOrderJumpPatternEffect(0));
		pattern.Grid.GetOrCreateCell(4, 1).Effects.Add(new TrackerPatternBreakPatternEffect(1));
		pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerPatternBreakPatternEffect(0));
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 4));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 4));
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, new float[rate])));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		long root = plan.Source.StartAutomaticRootFromManual(4, pattern.Id, 0,
			traversal: RecordingTraversal.PatternRepeat);

		void Advance(int count) => plan.Source.Render(count, new float[count]);
		Advance(45);
		RecordingPause original = plan.Source.RequestRecordingPause();
		Advance(10);
		plan.Source.StartAutomaticRootFromManual(4, pattern.Id, 0,
			traversal: RecordingTraversal.PatternRepeat).Should().Be(root);
		Advance(15);
		RecordingPause again = plan.Source.RequestRecordingPause();
		again.Visit.Should().Be(original.Visit);
		again.Generation.Should().NotBe(original.Generation);
		Advance(20);
		plan.Source.StartAutomaticRootFromManual(4, pattern.Id, 0,
			traversal: RecordingTraversal.PatternRepeat).Should().Be(root);
		Advance(121);

		visits.Select(v => (v.SequenceEntryIndex, v.Row)).Should().Equal(
			((int?)0, 4), ((int?)0, 1));
		visits[1].StartTime.Should().Be(TimeSpan.FromMilliseconds(210));
		Advance(120);
		plan.Timeline.LastRecordingTermination!.Value.Reason.Should().Be(RecordingHeadEndReason.ForeignFlow);
		plan.Timeline.LastRecordingTermination!.Value.Destination!.Value.SequenceEntryIndex.Should().Be(1);
	}

	[TestCase(RecordingTraversal.PatternRepeat)]
	[TestCase(RecordingTraversal.SequenceOneShot)]
	public void RecordingFlowUsesExactSequenceIndexAndActualHiddenRowDestinations(RecordingTraversal traversal)
	{
		const int rate = 1000;
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Referenced twice")
		{ RowCount = 5, ChannelCount = 2 };
		pattern.Grid.GetOrCreateCell(4, 0).Effects.Add(new TrackerOrderJumpPatternEffect(0));
		pattern.Grid.GetOrCreateCell(4, 1).Effects.Add(new TrackerPatternBreakPatternEffect(1));
		pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerPatternBreakPatternEffect(0));
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 4));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 4));
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, new float[rate])));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		var endings = new System.Collections.Generic.List<RecordingHeadTermination>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Timeline.RecordingHeadEnded += endings.Add;
		plan.Source.StartAutomaticRootFromManual(4, pattern.Id, 0, traversal: traversal);
		long? generation = plan.Timeline.ActiveRecordingGeneration;
		float[] audio = new float[600];
		plan.Source.Render(audio.Length, audio);
		endings.Should().ContainSingle();
		RecordingHeadTermination end = endings.Single();
		end.Generation.Should().Be(generation);
		end.Origin.Should().Be(visits.Last());
		plan.Timeline.ActiveRecordingGeneration.Should().BeNull();
		if (traversal == RecordingTraversal.PatternRepeat)
		{
			visits.Select(v => (v.SequenceEntryIndex, v.Row)).Should().Equal(
				((int?)0, 4), ((int?)0, 1));
			end.Reason.Should().Be(RecordingHeadEndReason.ForeignFlow);
			end.Time.Should().Be(TimeSpan.FromMilliseconds(240));
			end.Destination.Should().Be(new RecordingFlowDestination(
				sequence.Id, 1, pattern.Id, 0, 5, true));
			end.Flow.Should().Be(new PatternFlowControl(null, 0) { SourceRow = 1 });
			RecordingVisitHistory history = plan.Source.RecordingVisits!;
			history.LookupFrame(end.Generation, 59, rate).Visit.Should().Be(visits[0]);
			RecordingTarget forward = history.LookupFrame(end.Generation, 60, rate);
			forward.Visit.Should().Be(visits[1]);
			forward.Forward.Should().BeTrue();
			RecordingTarget terminal = history.LookupFrame(end.Generation, 239, rate);
			terminal.Visit.Should().Be(visits[1]);
			terminal.Forward.Should().BeFalse();
			terminal.TerminalFallback.Should().BeTrue();
			history.LookupFrame(end.Generation, 240, rate).Availability
				.Should().Be(RecordingTargetAvailability.Unavailable);
		}
		else
		{
			visits.Select(v => (v.SequenceEntryIndex, v.Row)).Should().Equal(
				((int?)0, 4), ((int?)0, 1), ((int?)1, 0), ((int?)1, 1));
			end.Reason.Should().Be(RecordingHeadEndReason.NaturalEnd);
			end.Time.Should().Be(TimeSpan.FromMilliseconds(480));
			end.Destination.Should().BeNull();
		}
		plan.Source.IsComplete.Should().BeFalse("the manual context remains parked");
	}

	[TestCase(RecordingTraversal.PatternRepeat)]
	[TestCase(RecordingTraversal.SequenceOneShot)]
	public void RecordingStandaloneOrderJumpIsAlwaysForeign(RecordingTraversal traversal)
	{
		const int rate = 1000;
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Standalone")
		{ RowCount = 3, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerOrderJumpPatternEffect(0));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, new float[rate])));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(1, traversal: traversal);
		float[] audio = new float[600];
		plan.Source.Render(audio.Length, audio);
		visits.Select(v => v.Row).Should().Equal(1);
		RecordingHeadTermination end = plan.Timeline.LastRecordingTermination!.Value;
		end.Reason.Should().Be(RecordingHeadEndReason.ForeignFlow);
		end.Origin.Should().Be(visits.Single());
		end.Destination.Should().BeNull();
		end.Time.Should().Be(TimeSpan.FromMilliseconds(120));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RecordingProductionSourceKeepsIndependentHoldAndBoundsVisitHistory(bool audible)
	{
		const int rate = 1000, block = 120;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant backing and Hold");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeat")
			{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var capture = document.CaptureManualPatternRow(pattern.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(capture) with
			{ IndependentHold = true, DeliverInitialRow = false };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, 3000).ToArray())));
		var output = factory.Create(request);
		using var cleanup = (IDisposable)output;
		float[] pcm = new float[block];
		var commands = (IRecordingHeadAudioOutputSource)output;
		// Simulate the cold transport filling committed queue PCM from
		// the parked backing before the recording command is delivered.
		output.Render(block, pcm);
		Assert.That(pcm, Is.All.Zero);
		var start = new RecordingHeadCommand(RecordingHeadCommandKind.Start, default)
		{
			PatternId = pattern.Id, Row = 0, Revision = capture.Revision,
			Traversal = RecordingTraversal.PatternRepeat, Audible = audible,
		};
		commands.EnqueueRecordingCommand(start);
		output.Render(block, pcm);
		Assert.That(start.TryRead(out var result), Is.True);
		Assert.That(result.Status, Is.EqualTo(RecordingHeadCommandStatus.Accepted));
		Assert.That(pcm, Is.All.EqualTo(audible ? .25f : 0f));
		Assert.That(factory.TryGetRecordingHistory(request, out var foundHistory, out _), Is.True);
		RecordingVisitHistory history = foundHistory!;
		long generation = result.Generation;
		long oldFrame = FrameTime.Ceiling(history.GetSnapshot(generation).LatestVisit!.Value.StartTime, rate);
		// Independent Hold must mix after backing gain, even if Record
		// has rendered the entire authored backing silently.
		var hold = (IPatternHoldAudioOutputSource)output;
		var held = ChannelTarget.Virtual(0x60000001);
		hold.EnqueuePatternHold(held, [new StartNoteCommand(sample, 1.0, Volume: .5)], capture);
		output.Render(block, pcm);
		Assert.That(pcm[^1], Is.EqualTo(audible ? .375f : .125f).Within(1e-6));
		hold.EnqueuePatternHold(held, [new NoteCutCommand()], null);
		output.Render(block, pcm);
		Assert.That(pcm[^1], Is.EqualTo(audible ? .25f : 0f).Within(1e-6));
		Assert.That(history.LookupFrame(generation, oldFrame, rate).Availability,
			Is.EqualTo(RecordingTargetAvailability.Editable));

		// Enough real repeat acquisitions to evict the preallocated visit
		// history; measure the complete committed production source path,
		// including ordinary existing row/cursor allocations.
		for (int i = 0; i < 32; i++) output.Render(block, pcm);
		long bytes = GC.GetAllocatedBytesForCurrentThread();
		long started = Stopwatch.GetTimestamp();
		const int measured = 1100;
		for (int i = 0; i < measured; i++) output.Render(block, pcm);
		long elapsed = Stopwatch.GetTimestamp() - started;
		long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
		TestContext.Progress.WriteLine($"Recording production repeat: audible={audible}, rows={measured}, " +
			$"bytes={allocated}, bytes/row={(double)allocated / measured:F1}, elapsed ms={elapsed * 1000.0 / Stopwatch.Frequency:F2}");
		var snapshot = history.GetSnapshot(generation);
		Assert.That(snapshot.Availability, Is.EqualTo(RecordingHeadAvailability.Active));
		Assert.That(snapshot.LatestVisit!.Value.Ordinal, Is.GreaterThanOrEqualTo(measured));
		Assert.That(history.LookupFrame(generation, oldFrame, rate).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
		if (!audible) Assert.That(pcm, Is.All.Zero);
		var pause = new RecordingHeadCommand(RecordingHeadCommandKind.Pause, default) { Generation = generation };
		commands.EnqueueRecordingCommand(pause);
		output.Render(block, pcm);
		Assert.That(pause.TryRead(out var paused), Is.True);
		Assert.That(paused.Pause.HasValue, Is.True);
		Assert.That(history.GetSnapshot(generation).Termination!.Value.Reason,
			Is.EqualTo(RecordingHeadEndReason.ResumablePause));
	}


	[TestCase(false)]
	[TestCase(true)]
	public void RecordingRepeatedNestedScriptKeepsProducerCollectionsBounded(bool audible)
	{
		const int rate = 1000, block = 120;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Scripted backing sample");
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Recursive")
		{
			RowCount = 2, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value})); Cut(1, 0);",
		};
		document.Add(script);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeat")
			{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(script.Id);
		document.Add(pattern);
		var capture = document.CaptureManualPatternRow(pattern.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(capture) with
			{ IndependentHold = true, DeliverInitialRow = false };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, Enumerable.Repeat(.25f, 3000).ToArray())));
		var output = factory.Create(request);
		using var cleanup = (IDisposable)output;
		var start = new RecordingHeadCommand(RecordingHeadCommandKind.Start, default)
		{
			PatternId = pattern.Id, Revision = capture.Revision,
			Traversal = RecordingTraversal.PatternRepeat, Audible = audible,
		};
		((IRecordingHeadAudioOutputSource)output).EnqueueRecordingCommand(start);
		float[] pcm = new float[block];
		for (int i = 0; i < 32; i++) output.Render(block, pcm);
		Assert.That(start.TryRead(out var result), Is.True);
		Assert.That(result.Status, Is.EqualTo(RecordingHeadCommandStatus.Accepted));
		var diagnostics = (Heresy.Render.Playback.IPlaybackCollectionDiagnostics)output;
		var counts = diagnostics.GetCollectionCounts();
		long bytes = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
		float peak = 0;
		const int measured = 1100;
		for (int i = 0; i < measured; i++)
		{
			output.Render(block, pcm);
			counts = counts.Max(diagnostics.GetCollectionCounts());
			foreach (float value in pcm) peak = Math.Max(peak, Math.Abs(value));
		}
		long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
		double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		TestContext.Progress.WriteLine($"Recording nested Script repeat: audible={audible}, rows={measured}, " +
			$"bytes={allocated}, bytes/row={(double)allocated / measured:F1}, elapsed ms={elapsed:F2}, peak={peak:R}, collections={counts}");
		Assert.That(float.IsFinite(peak), Is.True);
		if (audible) Assert.That(peak, Is.GreaterThan(0));
		else Assert.That(peak, Is.Zero);
		Assert.That(counts.PhysicalChannels, Is.LessThanOrEqualTo(8), "repeat must not retain every child scope");
		Assert.That(counts.TargetedVirtualChannels, Is.Zero);
		Assert.That(counts.ScopedVirtualChannels, Is.Zero);
		Assert.That(factory.TryGetRecordingHistory(request, out var history, out _), Is.True);
		var snapshot = history!.GetSnapshot(result.Generation);
		Assert.That(snapshot.LatestVisit!.Value.PatternId, Is.EqualTo(pattern.Id));
		Assert.That(snapshot.LatestVisit!.Value.Ordinal, Is.GreaterThanOrEqualTo(measured));
	}


	[Test]
	public void RecordingResumesExactPausedScriptOccurrenceWithoutReacquisition()
	{
		const int rate = 1000;
		var document = new SongDocument();
		var entry = new DataPatternDefinition(document.AllocateObjectId(), "Data") { RowCount = 1 };
		document.Add(entry);
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Script")
			{ RowCount = 3, ChannelCount = 1, Source = "Cut(0, 0); Cut(1, 0);" };
		document.Add(script);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(entry.Id, 0));
		sequence.Entries.Add(new SequenceEntry(script.Id, 0));
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, new float[rate])));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		List<RootRowVisit> acquired = [];
		plan.Timeline.RootRowVisitBegan += acquired.Add;
		plan.Source.StartAutomaticRootFromManual(0, entry.Id, 0);
		plan.Source.Render(135, new float[135]);
		RecordingPause pause = plan.Source.RequestRecordingPause();
		Assert.That(pause.Visit.PatternId, Is.EqualTo(script.Id));
		Assert.That(pause.Visit.SequenceEntryIndex, Is.EqualTo(1));
		Assert.That(pause.Visit.IsDataPattern, Is.False);
		plan.Source.Render(15, new float[15]);
		plan.Source.StartAutomaticRootFromManual(pause.Visit.Row, script.Id, 1);
		long resumed = plan.Timeline.ActiveRecordingGeneration!.Value;
		Assert.That(plan.Source.RecordingVisits!.GetSnapshot(resumed).LatestVisit!.Value.IsCatchUp, Is.True);
		plan.Source.Render(121, new float[121]);
		acquired.Select(v => (v.PatternId, v.Row)).Should().Equal((entry.Id, 0), (script.Id, 0), (script.Id, 1));
		acquired.Last().StartTime.Should().Be(TimeSpan.FromMilliseconds(270));
	}


	[Test]
	public void PerformedRootStartUsesActualChannelNnaAndExactDisplacedVoiceControl()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 4, ChannelCount = 1 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(30, new float[30]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var old = plan.Source.Session.CaptureRootArticulation(0)!.Value;
		var oldVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		plan.Source.ApplyRecordingRootStart(generation + 1, 0, new StartNoteCommand(sample)).Should().BeNull();
		var performed = plan.Source.ApplyRecordingRootStart(generation, 0,
			new StartNoteCommand(sample, Volume: .5))!.Value;
		var newVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		newVoice.Should().NotBeSameAs(oldVoice);
		newVoice.StartFrame.Should().Be(30);
		plan.Session.VirtualVoices.Should().ContainSingle().Which.Should().BeSameAs(oldVoice);
		plan.Session.ReadRootNoteVolume(0).Should().Be(.5);
		plan.SequencingContext.GetPhysicalChannelState(0).CurrentSourceId.Should().Be(sample);
		float[] overlap = new float[20];
		plan.Source.Render(overlap.Length, overlap);
		overlap[^1].Should().BeApproximately(.375f, 1e-6f);

		// Provisional Off and subsequent Cut must address the same old
		// articulation, even though the channel has a newer current note.
		plan.Source.ApplyRecordingArticulationAction(old, NoteDisplacementAction.Off).Should().BeTrue();
		oldVoice.SoundState.NoteOffTime.Should().NotBeNull();
		plan.Source.ApplyRecordingArticulationAction(old, NoteDisplacementAction.Cut).Should().BeTrue();
		plan.Session.VirtualVoices.Should().BeEmpty();
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(newVoice);
		newVoice.SoundState.NoteOffTime.Should().BeNull();
		plan.Source.ApplyRecordingArticulationAction(old, NoteDisplacementAction.Cut).Should().BeFalse();
		float[] after = new float[20];
		plan.Source.Render(after.Length, after);
		after[^1].Should().BeApproximately(.125f, 1e-6f);
		plan.Source.ApplyRecordingArticulationAction(performed, NoteDisplacementAction.Cut).Should().BeTrue();
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeNull();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void OrdinarySameContextAdoptionCreatesFreshAdmissionWithoutReplayingAcquiredRow(bool sequence)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Changing");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Pattern")
		{ RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		ObjectId root = sequence ? AddSequence(document, pattern.Id) : pattern.Id;
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 2).Select(i => (i % 97) / 200f).ToArray())));
		var revision = document.CaptureManualSongRevision();
		using var reference = factory.CreateRevisionAwareAutomatic(revision, root);
		using var plan = factory.CreateRevisionAwareAutomatic(revision, root);
		var visits = new List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		float[] expected = new float[300], actual = new float[300];
		reference.Source.Render(expected.Length, expected);
		plan.Source.Render(30, actual.AsSpan(0, 30));
		long head = plan.Timeline.ActiveAutomaticGeneration!.Value;
		var original = plan.Session.GetChannelState(0).CurrentVoice;
		var acquired = visits.Single();
		plan.Source.TryArmRecording(head, root, RecordingTraversal.SequenceOneShot,
			backingAudible: true, out long take).Should().BeTrue();
		take.Should().NotBe(head);
		plan.Timeline.ActiveRecordingGeneration.Should().Be(take);
		plan.Timeline.ActiveAutomaticGeneration.Should().Be(head);
		plan.Source.RecordingVisits!.GetSnapshot(take).LatestVisit.Should().Be(acquired);
		plan.Source.NextFrame.Should().Be(30);
		plan.Source.Render(25, actual.AsSpan(30, 25));
		plan.Source.DisarmRecording(take, RecordingTraversal.SequenceOneShot).Should().BeTrue();
		plan.Timeline.ActiveRecordingGeneration.Should().BeNull();
		plan.Source.Render(15, actual.AsSpan(55, 15));
		plan.Source.TryArmRecording(head, root, RecordingTraversal.SequenceOneShot,
			backingAudible: true, out long secondTake).Should().BeTrue();
		secondTake.Should().NotBe(take);
		plan.Source.DisarmRecording(take, RecordingTraversal.SequenceOneShot).Should().BeFalse();
		plan.Source.PublishRecordingRevision(take, 1, revision).Should().Be(RecordingRevisionPublication.Stale);
		plan.Source.ApplyRecordingRootStart(take, 0, new StartNoteCommand(sample)).Should().BeNull();
		plan.Timeline.ActiveAutomaticGeneration.Should().Be(head);
		plan.Source.Render(230, actual.AsSpan(70));
		actual.Should().Equal(expected);
		visits.Select(v => v.Row).Should().Equal(0, 1, 2);
		plan.Timeline.ActiveAutomaticRootInvocation.Should().Be(acquired.RootInvocationId);
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(original);
	}

	[Test]
	public void AdoptionUsesActualNoneditableScriptOccurrenceInProjectedSequence()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Script")
		{
			RowCount = 3, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value}));",
		};
		document.Add(script);
		var data = new DataPatternDefinition(document.AllocateObjectId(), "Data") { RowCount = 3, ChannelCount = 1 };
		document.Add(data);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(script.Id, 0));
		sequence.Entries.Add(new SequenceEntry(data.Id, 0));
		document.Add(sequence);
		var revision = document.CaptureManualSongRevision();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 2).ToArray())));
		using var expected = factory.CreateRevisionAwareAutomatic(revision, sequence.Id);
		using var actual = factory.CreateRevisionAwareAutomatic(revision, sequence.Id);
		float[] referencePcm = new float[500], pcm = new float[500];
		expected.Source.Render(500, referencePcm);
		actual.Source.Render(40, pcm.AsSpan(0, 40));
		var visit = actual.Timeline.ActiveAutomaticVisit!.Value;
		long head = actual.Timeline.ActiveAutomaticGeneration!.Value;
		actual.Source.TryArmRecording(head, sequence.Id, RecordingTraversal.SequenceOneShot,
			backingAudible: true, out long take, data.Id, 1).Should().BeTrue();
		actual.Source.RecordingVisits!.GetSnapshot(take).LatestVisit.Should().Be(visit);
		visit.IsDataPattern.Should().BeFalse();
		visit.SequenceEntryIndex.Should().Be(0);
		var decision = actual.Source.RecordingVisits.LookupPresentation(take,
			new(AudioPresentationAvailability.Available, 30), rate);
		decision.Availability.Should().Be(RecordingTargetAvailability.NonEditable);
		actual.Source.RecordingVisits.LookupPresentation(take,
			new(AudioPresentationAvailability.Available, 40), rate).Availability
			.Should().Be(RecordingTargetAvailability.Pending,
				"the next frame has not yet been rendered");
		actual.Source.Render(40, pcm.AsSpan(40, 40));
		actual.Source.DisarmRecording(take, RecordingTraversal.SequenceOneShot, sequence.Id).Should().BeTrue();
		actual.Source.Render(420, pcm.AsSpan(80));
		pcm.Should().Equal(referencePcm);
	}

	[Test]
	public void DisarmKeepsAlreadyAdmittedCorrectionOwnershipUntilFreshTake()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Record")
			{ RowCount = 4, ChannelCount = 1 };
		document.Add(pattern);
		var revision = document.CaptureManualSongRevision();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 2).ToArray())));
		using var plan = factory.CreateRevisionAware(revision, pattern.Id);
		long root = plan.Source.StartAutomaticRootFromManual(0, revision: revision,
			traversal: RecordingTraversal.PatternRepeat);
		plan.Source.Render(80, new float[80]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var first = plan.Timeline.ActiveAutomaticVisit!.Value;
		var decision = new RecordingTargetDecision(new(1, generation, root), 1,
			() => new(AudioPresentationAvailability.Available, 60),
			p => plan.Source.RecordingVisits!.LookupPresentation(generation, p, rate), () => true);
		var authored = new ManualAuthoredNote(ObjectId.None, -1, 0, sample, false, generation);
		plan.Source.TryApplyRecordingRootStart(decision, 0, new StartNoteCommand(sample),
			out var performed, authorship: authored).Should().BeTrue();
		plan.Source.DisarmRecording(generation, RecordingTraversal.PatternRepeat).Should().BeTrue();
		plan.Source.Render(70, new float[70]);
		authored.Row.Should().Be(1);
		plan.Source.MoveRecordingReservation(decision, 0, first, authored).Should().BeTrue();
		authored.Row.Should().Be(0);
		plan.Session.FindManualAuthoredArticulation(authored, priorCell: false).Should().Be(performed);
		long head = plan.Timeline.ActiveAutomaticGeneration!.Value;
		plan.Source.TryArmRecording(head, pattern.Id, RecordingTraversal.PatternRepeat,
			backingAudible: true, out long next).Should().BeTrue();
		next.Should().NotBe(generation);
		plan.Source.MoveRecordingReservation(decision, 0, first, authored).Should().BeFalse();
		plan.Source.ApplyRecordingArticulationAction(performed!.Value, NoteDisplacementAction.Cut).Should().BeTrue();
	}

	[Test]
	public void OrdinaryStandalonePromotionPreservesAcquisitionAndDelayedRootEmission()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId child = AddPatternWithNote(document, sample);
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Delayed")
		{
			RowCount = 3, ChannelCount = 3,
			Source = $"Note(0, 0, _O({sample.Value})); Note(0, 1, _O({sample.Value}), timeOffsetSeconds: 0.16); Note(0, 2, _O({child.Value})); Note(1, 0, _O({sample.Value}));",
		};
		document.Add(script);
		var next = new DataPatternDefinition(document.AllocateObjectId(), "Next") { RowCount = 2, ChannelCount = 3 };
		for (int channel = 0; channel < 3; channel++)
			next.Grid.GetOrCreateCell(0, channel).Note = new PatternNoteCut();
		document.Add(next);
		var root = new DataSequenceDefinition(document.AllocateObjectId(), "Song");
		root.Entries.Add(new SequenceEntry(script.Id, 1)); // skips actual row 0
		root.Entries.Add(new SequenceEntry(script.Id, 0));
		root.Entries.Add(new SequenceEntry(next.Id, 0));
		document.Add(root);
		var revision = document.CaptureManualSongRevision();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 2).Select(i => (i % 97) / 400f).ToArray())));
		using var reference = factory.CreateRevisionAwareAutomatic(revision, root.Id, startOrder: 1);
		using var actual = factory.CreateRevisionAwareAutomatic(revision, script.Id, repeatPattern: true);
		List<RootRowVisit> visits = [];
		List<(RootRowEmission Origin, long Frame)> starts = [];
		actual.Timeline.RootRowVisitBegan += visits.Add;
		actual.Source.RootRowEventApplied += (origin, frame, note) =>
		{
			if (note.Commands.Any(c => c is StartNoteCommand))
				starts.Add((origin, frame));
		};
		float[] expected = new float[650], pcm = new float[650];
		reference.Source.Render(expected.Length, expected);
		actual.Source.Render(40, pcm.AsSpan(0, 40));
		var originalVisit = visits.Single();
		long head = actual.Timeline.ActiveAutomaticGeneration!.Value;
		var originalVoice = actual.Session.GetChannelState(0).CurrentVoice;
		actual.Timeline.TryRetargetOrdinaryRoot(head, root.Id, null,
			RecordingTraversal.SequenceOneShot).Should().BeTrue();
		actual.Source.NextFrame.Should().Be(40);
		actual.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(originalVoice);
		actual.Timeline.ActiveAutomaticGeneration.Should().Be(head);
		var adopted = actual.Timeline.ActiveAutomaticVisit!.Value;
		adopted.Ordinal.Should().Be(originalVisit.Ordinal);
		adopted.PatternCursorId.Should().Be(originalVisit.PatternCursorId);
		adopted.RootInvocationId.Should().Be(originalVisit.RootInvocationId);
		adopted.SequenceEntryIndex.Should().Be(1);
		actual.Source.Render(610, pcm.AsSpan(40));
		pcm.Should().Equal(expected);
		visits.Select(v => (v.PatternId, v.SequenceEntryIndex, v.Row)).Should().Equal(
			(script.Id, (int?)null, 0), (script.Id, (int?)1, 1), (script.Id, (int?)1, 2),
			(next.Id, (int?)2, 0), (next.Id, (int?)2, 1));
		var delayed = starts.Single(e => e.Frame == 160);
		delayed.Origin.RootInvocationId.Should().Be(originalVisit.RootInvocationId);
		delayed.Origin.VisitOrdinal.Should().Be(originalVisit.Ordinal);
		starts.Single(e => e.Frame == 120).Origin.RootInvocationId.Should().Be(visits[1].RootInvocationId);
		actual.Source.IsComplete.Should().BeTrue();
	}

	[Test]
	public void DemotingSequenceOrderContinuesActualRowAndWrapsStandaloneAtZero()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeated") { RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Arrangement");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 2));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 3));
		document.Add(sequence);
		// In the old arrangement row 0 is skipped. After demotion it
		// can legitimately start the old Sequence as a private source:
		// the new root path is the Pattern, not the retired arrangement.
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sequence.Id, mixdown: true);
		document.MarkPatternNoteFieldsChanged(pattern, 0, 0);
		var revision = document.CaptureManualSongRevision();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, Enumerable.Repeat(.25f, rate * 2).ToArray())));
		using var plan = factory.CreateRevisionAwareAutomatic(revision, sequence.Id);
		List<RootRowVisit> visits = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.Render(40, new float[40]);
		var voice = plan.Session.GetChannelState(0).CurrentVoice;
		long head = plan.Timeline.ActiveAutomaticGeneration!.Value;
		plan.Timeline.TryRetargetOrdinaryRoot(head, pattern.Id, null, RecordingTraversal.PatternRepeat).Should().BeTrue();
		plan.Timeline.ActiveAutomaticGeneration.Should().Be(head);
		plan.Source.NextFrame.Should().Be(40);
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(voice);
		plan.Source.Render(400, new float[400]);
		visits.Select(v => (v.SequenceEntryIndex, v.Row)).Should().Equal(
			((int?)0, 2), ((int?)null, 3), ((int?)null, 0), ((int?)null, 1));
		visits.Select(v => v.StartTime.TotalMilliseconds).Should().Equal(0, 120, 240, 360);
	}

	[Test]
	public void OrdinaryOneShotCompletesAfterRetargetArmAndDisarm()
	{
		const int rate = 1000;
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Data") { RowCount = 3, ChannelCount = 1 };
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 2)); // all occurrences skip actual row 0
		document.Add(sequence);
		var revision = document.CaptureManualSongRevision();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate));
		using var plan = factory.CreateRevisionAwareAutomatic(revision, pattern.Id);
		plan.Source.Render(40, new float[40]);
		long head = plan.Timeline.ActiveAutomaticGeneration!.Value;
		plan.Timeline.TryRetargetOrdinaryRoot(head, sequence.Id, null,
			RecordingTraversal.SequenceOneShot).Should().BeFalse();
		// Explicit adoption of a selected compatible alias can retain
		// an actual local row below that occurrence's configured StartRow.
		plan.Timeline.TryRetargetOrdinaryRoot(head, sequence.Id, 0,
			RecordingTraversal.SequenceOneShot).Should().BeTrue();
		plan.Timeline.TryRetargetOrdinaryRoot(head, sequence.Id, null,
			RecordingTraversal.SequenceOneShot).Should().BeTrue("the exact acquired occurrence is now known");
		plan.Source.TryArmRecording(head, sequence.Id, RecordingTraversal.SequenceOneShot,
			backingAudible: true, out long take).Should().BeTrue();
		plan.Source.RecordingVisits!.GetSnapshot(take).LatestVisit!.Value.Row.Should().Be(0);
		plan.Source.RecordingVisits.GetSnapshot(take).LatestVisit!.Value.SequenceEntryIndex.Should().Be(0);
		plan.Source.DisarmRecording(take, RecordingTraversal.SequenceOneShot).Should().BeTrue();
		plan.Source.Render(340, new float[340]);
		plan.Timeline.ActiveAutomaticGeneration.Should().BeNull();
		plan.Source.IsComplete.Should().BeTrue("the parked manual lane is retired without cancelling the active row");
		plan.Source.LogicalDuration.Should().Be(TimeSpan.FromMilliseconds(360));
	}

	[Test]
	public void DisarmingRecordingInPlacePreservesExactForwardClaimAndLaterOrdinaryVisit()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeated Pattern")
		{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 2).ToArray())));
		var revision = document.CaptureManualSongRevision();
		using var plan = factory.CreateRevisionAware(revision, pattern.Id);
		var visits = new List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		long root = plan.Source.StartAutomaticRootFromManual(0, revision: revision,
			traversal: RecordingTraversal.PatternRepeat, backingAudible: false);
		plan.Source.Render(80, new float[80]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var handle = new RecordingHeadHandle(1, generation, root);
		var decision = new RecordingTargetDecision(handle, 1,
			() => new(AudioPresentationAvailability.Available, 60),
			p => plan.Source.RecordingVisits!.LookupPresentation(generation, p, rate), () => true);
		plan.Source.TryApplyRecordingRootStart(decision, 0, new StartNoteCommand(sample, Volume: .5),
			out var performed).Should().BeTrue();
		var voice = plan.Session.GetChannelState(0).CurrentVoice!;
		voice.StartFrame.Should().Be(80);
		decision.Result.Availability.Should().Be(RecordingTargetAvailability.Pending);
		plan.Source.DisarmRecording(generation, RecordingTraversal.PatternRepeat).Should().BeTrue();
		plan.Source.NextFrame.Should().Be(80);
		plan.Timeline.ActiveRecordingGeneration.Should().BeNull();
		plan.Timeline.ActiveAutomaticGeneration.Should().Be(generation);
		plan.Timeline.ActiveAutomaticRootInvocation.Should().Be(root);
		plan.Source.ApplyRecordingRootStart(generation, 0, new StartNoteCommand(sample)).Should().BeNull();

		float[] throughClaim = new float[70];
		plan.Source.Render(throughClaim.Length, throughClaim);
		decision.Result.Visit.Should().Be(visits[1]);
		plan.Session.CaptureRootArticulation(0).Should().Be(performed);
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(voice);
		throughClaim[^1].Should().BeApproximately(.125f, 1e-6f);
		plan.Source.Render(250, new float[250]);
		visits.Select(v => v.Row).Should().Equal(0, 1, 0, 1);
		plan.Session.CaptureRootArticulation(0).Should().NotBe(performed);
		var scheduled = plan.Session.GetChannelState(0).CurrentVoice!;
		plan.Session.FindScheduledRootArticulation(0, visits[3]).Should().NotBeNull();
		plan.Source.ApplyRecordingArticulationAction(performed!.Value, NoteDisplacementAction.Off);
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(scheduled);
		scheduled.SoundState.NoteOffTime.Should().BeNull();
	}

	[TestCase(NoteDisplacementAction.Cut, false)]
	[TestCase(NoteDisplacementAction.Continue, false)]
	[TestCase(NoteDisplacementAction.Off, false)]
	[TestCase(NoteDisplacementAction.Fade, false)]
	[TestCase(NoteDisplacementAction.Cut, true)]
	[TestCase(NoteDisplacementAction.Continue, true)]
	[TestCase(NoteDisplacementAction.Off, true)]
	[TestCase(NoteDisplacementAction.Fade, true)]
	public void OrdinaryPerformedRootOnsetDoesNotClaimScheduledVisitAndReleaseIsExact(
		NoteDisplacementAction nna, bool flattened)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId performedSource = sample;
		if (flattened)
		{
			var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
			{ RowCount = 8, ChannelCount = 1 };
			child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
			child.Grid.GetOrCreateCell(4, 0).Note = new StartPatternNote(sample);
			document.Add(child);
			performedSource = child.Id;
		}
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Playing")
		{ RowCount = 5, ChannelCount = 2 };
		pattern.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerNewNoteActionPatternEffect(nna));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 2).ToArray())));
		var first = document.CaptureManualSongRevision();
		using var plan = factory.CreateRevisionAwareAutomatic(first, pattern.Id);
		var visits = new List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.Render(30, new float[30]);
		long generation = plan.Timeline.ActiveAutomaticGeneration!.Value;
		var untouched = plan.Session.GetChannelState(1).CurrentVoice;
		plan.Source.ApplyOrdinaryRootStart(generation + 1, 0, new StartNoteCommand(sample)).Should().BeNull();
		plan.Source.ApplyOrdinaryRootStart(generation, 2, new StartNoteCommand(sample)).Should().BeNull();
		plan.Source.ApplyRecordingRootStart(generation, 0, new StartNoteCommand(sample)).Should().BeNull();

		// The ordinary user enters a cell away from the playback cursor.
		// Publish it for later traversal, but play the same channel now.
		var scheduled = pattern.Grid.GetOrCreateCell(2, 0);
		scheduled.Note = new StartPatternNote(sample);
		scheduled.Volume = .5;
		document.MarkPatternNoteFieldsChanged(pattern, 2, 0);
		var second = document.CaptureManualSongRevision();
		_ = PreparedManualSongRevision.Prepare(second, PreparedManualSongRevision.Require(first));
		plan.Source.PublishAutomaticRevision(generation, 1, second).Should().Be(RecordingRevisionPublication.Accepted);
		var press = plan.Source.ApplyOrdinaryRootStart(generation, 0,
			new StartNoteCommand(performedSource))!.Value;
		float[] onset = new float[40];
		plan.Source.Render(onset.Length, onset);
		onset[^1].Should().BeApproximately(.5f, 1e-6f);
		visits.Select(v => v.Row).Should().Equal(0);

		plan.Source.Render(190, new float[190]);
		visits.Select(v => v.Row).Should().Equal(0, 1, 2);
		var current = plan.Session.CaptureRootArticulation(0)!.Value;
		current.Should().NotBe(press);
		var currentVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		currentVoice.StartFrame.Should().Be((long)FrameTime.Ceiling(visits[2].StartTime, rate));
		plan.Session.FindScheduledRootArticulation(0, visits[2]).Should().Be(current);
		plan.Session.GetChannelState(1).CurrentVoice.Should().BeSameAs(untouched);
		if (nna == NoteDisplacementAction.Continue)
			plan.Session.OwnsRootArticulation(press).Should().BeTrue();

		// An exact release of the displaced or already retired press
		// must never release the newer scheduled physical articulation.
		plan.Source.ApplyRecordingArticulationAction(press, NoteDisplacementAction.Off);
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(currentVoice);
		currentVoice.SoundState.NoteOffTime.Should().BeNull();
		plan.Source.ApplyRecordingArticulationAction(press, NoteDisplacementAction.Cut);
		float[] after = new float[20];
		plan.Source.Render(after.Length, after);
		after[^1].Should().BeApproximately(.375f, 1e-6f);
		plan.Session.GetChannelState(1).CurrentVoice.Should().BeSameAs(untouched);
		plan.Source.ApplyOrdinaryRootLifecycle(generation, 0, NoteDisplacementAction.Cut).Should().BeTrue();
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeNull();
		plan.Timeline.ActiveAutomaticGeneration.Should().Be(generation);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void AuthoredPauseRowsUseOrdinaryNnaExceptExactStationaryCellReplacement(bool flattened)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId selected = sample;
		if (flattened)
		{
			var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
				{ RowCount = 4, ChannelCount = 1 };
			child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
			document.Add(child);
			selected = child.Id;
		}
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Pause")
			{ RowCount = 2, ChannelCount = 1 };
		for (int row = 0; row < 2; row++)
		{
			var cell = pattern.Grid.GetOrCreateCell(row, 0);
			cell.Note = new StartPatternNote(selected);
			cell.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		}
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		ManualAuthoredNote Deliver(int row)
		{
			var authored = new ManualAuthoredNote(pattern.Id, row, 0, selected, enableBend: !flattened);
			plan.Source.DeliverManualRow(row, 0, capture:
				pattern.CaptureRow(row, 0).WithManualAuthorship([authored]));
			return authored;
		}
		void Level(float expected)
		{
			float[] pcm = new float[20];
			plan.Source.Render(pcm.Length, pcm);
			pcm[^1].Should().BeApproximately(expected, 1e-6f);
		}
		void Cut(ManualAuthoredNote note) => plan.Source.ApplyLiveEvent(ChannelTarget.Virtual(1),
			[new ManualAuthoredNoteControlCommand(note, NoteDisplacementAction.Cut)]);
		var first = Deliver(0);
		Level(.25f);
		var second = Deliver(1);
		Level(.5f); // distinct row: ordinary Continue NNA
		var replacement = Deliver(0);
		Level(.5f); // exact old row-0 articulation Cut, unrelated row-1 survives
		Cut(first);
		Level(.5f); // stale press must not cut the replacement
		Cut(second);
		Level(.25f); // exact displaced row-1 press
		Cut(replacement);
		Level(0);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void CorrectedMovingAuthorshipSurvivesPauseAndParticipatesInStationarySupplantation(bool flattened)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId source = sample;
		if (flattened)
		{
			var child = new DataPatternDefinition(document.AllocateObjectId(), "Long child")
				{ RowCount = 8, ChannelCount = 1 };
			child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
			document.Add(child);
			source = child.Id;
		}
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 4, ChannelCount = 1 };
		// At row 1 the actual root applies Continue to the currently
		// sounding performed note, including a flattened instigator.
		pattern.Grid.GetOrCreateCell(1, 0).Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		List<RootRowVisit> visits = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(80, new float[80]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var handle = new RecordingHeadHandle(1, generation, visits[0].RootInvocationId);
		var decision = new RecordingTargetDecision(handle, 1,
			() => new(AudioPresentationAvailability.Available, 60),
			p => plan.Source.RecordingVisits!.LookupPresentation(generation, p, rate), () => true);
		var performed = new ManualAuthoredNote(ObjectId.None, -1, 0, source, false, generation);
		plan.Source.TryApplyRecordingRootStart(decision, 0, new StartNoteCommand(source),
			out var articulation, authorship: performed).Should().BeTrue();
		plan.Source.Render(70, new float[70]);
		performed.Row.Should().Be(1);
		plan.Source.MoveRecordingReservation(decision, 0, visits[0], performed).Should().BeTrue();
		performed.Row.Should().Be(0);
		plan.Session.FindManualAuthoredArticulation(performed, priorCell: false).Should().Be(articulation);
		plan.Source.RequestRecordingPause();
		plan.Source.Render(100, new float[100]);

		ManualAuthoredNote Deliver(int row)
		{
			pattern.Grid.GetOrCreateCell(row, 0).Note = new StartPatternNote(source);
			var authored = new ManualAuthoredNote(pattern.Id, row, 0, source, false);
			plan.Source.DeliverManualRow(row, 0, capture:
				pattern.CaptureRow(row, 0).WithManualAuthorship([authored]));
			return authored;
		}
		void Level(float expected)
		{
			float[] pcm = new float[20];
			plan.Source.Render(pcm.Length, pcm);
			pcm[^1].Should().BeApproximately(expected, 1e-6f);
		}
		var second = Deliver(1);
		Level(.5f); // different authored cell; normal Continue
		var replacement = Deliver(0);
		Level(.5f); // shifted ownership now makes row 0 a true supplantation
		plan.Session.FindManualAuthoredArticulation(performed, priorCell: false).Should().BeNull();
		plan.Session.FindManualAuthoredArticulation(second, priorCell: false).Should().NotBeNull();
		plan.Session.FindManualAuthoredArticulation(replacement, priorCell: false).Should().NotBeNull();
	}

	[Test]
	public void CompatibleCatchUpSupplantsEarlierGenerationPerformanceByExactVisit()
	{
		const int rate = 1000;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 4, ChannelCount = 1 };
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(30, new float[30]);
		ManualAuthoredNote Perform(int ingressFrame)
		{
			long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
			var visit = plan.Source.RecordingVisits!.GetSnapshot(generation).LatestVisit!.Value;
			var handle = new RecordingHeadHandle(1, generation, visit.RootInvocationId);
			var decision = new RecordingTargetDecision(handle, 1,
				() => new(AudioPresentationAvailability.Available, ingressFrame),
				p => plan.Source.RecordingVisits!.LookupPresentation(generation, p, rate), () => true);
			var tag = new ManualAuthoredNote(ObjectId.None, -1, 0, sample, false, generation);
			plan.Source.TryApplyRecordingRootStart(decision, 0, new StartNoteCommand(sample),
				out _, authorship: tag).Should().BeTrue();
			return tag;
		}
		var first = Perform(10);
		plan.Source.ApplyLiveEvent(ChannelTarget.Physical(0),
			[new SetCurrentVoiceDisplacementActionCommand(NoteDisplacementAction.Continue)]);
		plan.Source.RequestRecordingPause();
		plan.Source.Render(100, new float[100]);
		first.Row.Should().Be(0);
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(20, new float[20]);
		var second = Perform(140);
		float[] after = new float[150];
		plan.Source.Render(after.Length, after);
		second.Row.Should().Be(0);
		plan.Session.FindManualAuthoredArticulation(first, priorCell: false).Should().BeNull();
		plan.Session.FindManualAuthoredArticulation(second, priorCell: false).Should().NotBeNull();
		after[^1].Should().BeApproximately(.25f, 1e-6f);
	}

	[Test]
	public void PerformedFlattenedRootStartUsesCurrentTickAndStopsOnlyOwnedProducer()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
			{ RowCount = 3, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		child.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(child);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 4, ChannelCount = 1 };
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(30, new float[30]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var performed = plan.Source.ApplyRecordingRootStart(generation, 0,
			new StartNoteCommand(child.Id))!.Value;
		long scope = performed.FlattenedScopeId;
		scope.Should().BeGreaterThan(0);
		float[] onset = new float[10];
		plan.Source.Render(onset.Length, onset);
		plan.Session.GetChannelState(0, scope).CurrentVoice!.StartFrame.Should().Be(30);
		onset[^1].Should().BeApproximately(.25f, 1e-6f);
		plan.Source.ApplyRecordingArticulationAction(performed, NoteDisplacementAction.Off).Should().BeTrue();
		plan.Source.ApplyRecordingArticulationAction(performed, NoteDisplacementAction.Cut).Should().BeTrue();
		var newer = plan.Source.ApplyRecordingRootStart(generation, 0,
			new StartNoteCommand(sample, Volume: .5))!.Value;
		var newerVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		// The stopped scope's second scheduled start would be at frame 150.
		// Neither a late release nor that deadline can affect the new voice.
		plan.Source.ApplyRecordingArticulationAction(performed, NoteDisplacementAction.Cut).Should().BeTrue();
		float[] after = new float[160];
		plan.Source.Render(after.Length, after);
		plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(newerVoice);
		after[^1].Should().BeApproximately(.125f, 1e-6f);
		plan.Session.RetainedFlattenedSourceControllerCount.Should().Be(0);
		plan.Source.ApplyRecordingArticulationAction(newer, NoteDisplacementAction.Cut).Should().BeTrue();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ScheduledSupplantationCutsOnlyTheExactVisitAcrossRepeatedCell(bool flattened)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId source = sample;
		if (flattened)
		{
			var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
				{ RowCount = 4, ChannelCount = 1 };
			child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
			document.Add(child);
			source = child.Id;
		}
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeat")
			{ RowCount = 1, ChannelCount = 1 };
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote(source);
		cell.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		List<RootRowVisit> visits = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(0, traversal: RecordingTraversal.PatternRepeat);
		float[] overlap = new float[140];
		plan.Source.Render(overlap.Length, overlap);
		visits.Should().HaveCount(2);
		visits[0].Row.Should().Be(visits[1].Row);
		visits[0].Ordinal.Should().NotBe(visits[1].Ordinal);
		overlap[^1].Should().BeApproximately(.5f, 1e-6f);
		var current = plan.Session.CaptureRootArticulation(0)!.Value;
		plan.Session.FindScheduledRootArticulation(0, visits[1]).Should().Be(current);
		plan.Source.CutScheduledRecordingArticulation(visits[0], 0).Should().BeTrue();
		plan.Session.FindScheduledRootArticulation(0, visits[0]).Should().BeNull();
		plan.Session.CaptureRootArticulation(0).Should().Be(current);
		float[] after = new float[30];
		plan.Source.Render(after.Length, after);
		after[^1].Should().BeApproximately(.25f, 1e-6f);
	}

	[Test]
	public void OrdinaryRecordingCanResolveBackwardWhileTheRowIsStillRendering()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 3, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(80, new float[80]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var history = plan.Source.RecordingVisits!;
		var visit = history.GetSnapshot(generation).LatestVisit!.Value;
		history.GetSnapshot(generation).EndTime.Should().BeNull();
		var handle = new RecordingHeadHandle(1, generation, visit.RootInvocationId);
		var decision = new RecordingTargetDecision(handle, 1,
			() => new(AudioPresentationAvailability.Available, 59),
			p => history.LookupPresentation(generation, p, rate), () => true);
		decision.ResolveFromEditor().Should().Be(new RecordingTarget(
			RecordingTargetAvailability.Editable, generation, visit, false, false));
		history.LookupFrame(generation, 60, rate).Availability.Should().Be(RecordingTargetAvailability.Pending);
		plan.Source.Render(60, new float[60]);
		decision.ResolveFromProducer().Should().Be(decision.Result);
		decision.Result.Visit.Should().Be(visit);
		history.LookupFrame(generation, 60, rate).Forward.Should().BeTrue();
	}

	[Test]
	public void LiveFlattenedTempoChangeDoesNotMoveTheLockedQuantizationMidpoint()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Tempo change")
			{ RowCount = 1, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		child.Grid.GetOrCreateCell(0, 0).Effects.Add(new SetTempoPatternEffect(250));
		document.Add(child);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 3, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		List<RootRowVisit> visits = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(40, new float[40]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		plan.Source.ApplyRecordingRootStart(generation, 0, new StartNoteCommand(child.Id)).Should().NotBeNull();
		plan.Source.Render(35, new float[35]);
		var history = plan.Source.RecordingVisits!;
		history.GetSnapshot(generation).EndTime.Should().BeNull();
		history.LookupFrame(generation, 55, rate).Visit.Should().Be(visits[0]);
		plan.Source.Render(20, new float[20]);
		visits.Count.Should().BeGreaterThanOrEqualTo(2);
		visits[1].StartTime.TotalMilliseconds.Should().BeApproximately(80, .001);
		history.LookupFrame(generation, 55, rate).Visit.Should().Be(visits[0],
			"the actual midpoint changed, but the quantization reference did not");
		history.LookupFrame(generation, 60, rate).Visit.Should().Be(visits[1]);
		history.LookupFrame(generation, 60, rate).Forward.Should().BeTrue();
	}

	[TestCase(59, false)]
	[TestCase(60, true)]
	public void PendingPerformedRootStartResolvesAtBoundaryBeforeConflictingScoreStart(
		int presentationFrame, bool forward)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId child = AddPatternWithNote(document, sample);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 3, ChannelCount = 1 };
		var row0 = pattern.Grid.GetOrCreateCell(0, 0);
		row0.Note = new StartPatternNote(sample);
		row0.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(child);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		List<RootRowVisit> visits = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(0);
		plan.Source.Render(80, new float[80]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var handle = new RecordingHeadHandle(1, generation, visits[0].RootInvocationId);
		var oldVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		int observations = 0;
		var decision = new RecordingTargetDecision(handle, 1,
			() => { observations++; return new(AudioPresentationAvailability.Available, presentationFrame); },
			// Model an exceptional not-yet-observable timing publication
			// (rather than the ordinary, now synchronous backward case).
			p => !forward && plan.Source.NextFrame < 120
				? new RecordingTarget(RecordingTargetAvailability.Pending, generation, null, false, false)
				: plan.Source.RecordingVisits!.LookupPresentation(generation, p, rate), () => true);
		decision.ResolveFromEditor().Availability.Should().Be(RecordingTargetAvailability.Pending);
		plan.Source.TryApplyRecordingRootStart(decision, 0, new StartNoteCommand(sample, Volume: .5),
			out var performed).Should().BeTrue();
		performed.Should().NotBeNull();
		var performedVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		performedVoice.StartFrame.Should().Be(80);
		float[] beforeBoundary = new float[30];
		plan.Source.Render(beforeBoundary.Length, beforeBoundary);
		beforeBoundary[^1].Should().BeApproximately(.375f, 1e-6f);
		decision.Result.Availability.Should().Be(RecordingTargetAvailability.Pending);
		float[] afterBoundary = new float[30];
		plan.Source.Render(afterBoundary.Length, afterBoundary);
		decision.Result.Availability.Should().Be(RecordingTargetAvailability.Editable);
		decision.Result.Forward.Should().Be(forward);
		decision.Result.Visit.Should().Be(visits[forward ? 1 : 0]);
		observations.Should().Be(1);
		if (forward)
		{
			// The performed articulation owns row 1: the old revision's
			// child is never instantiated and the original NNA voice remains.
			plan.Session.GetChannelState(0).CurrentVoice.Should().BeSameAs(performedVoice);
			plan.Session.VirtualVoices.Should().Contain(oldVoice);
			plan.Session.RetainedFlattenedSourceControllerCount.Should().Be(0);
			afterBoundary[^1].Should().BeApproximately(.375f, 1e-6f);
		}
		else
		{
			// The performed note replaced row 0, not row 1. Cut the
			// displaced old articulation, letting row 1 play normally.
			plan.Session.VirtualVoices.Should().NotContain(oldVoice);
			plan.Session.RetainedFlattenedSourceControllerCount.Should().Be(1);
			plan.Session.GetChannelState(0).CurrentVoice.Should().BeNull();
			afterBoundary[^1].Should().BeApproximately(.125f, 1e-6f);
		}
	}

	[TestCase(NoteDisplacementAction.Off, false)]
	[TestCase(NoteDisplacementAction.Cut, false)]
	[TestCase(NoteDisplacementAction.Off, true)]
	[TestCase(NoteDisplacementAction.Cut, true)]
	public void ExplicitLifecycleActsImmediatelyAndClaimsOnlyItsAuthoredVisit(
		NoteDisplacementAction action, bool staleStart)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Lifecycle")
			{ RowCount = 2, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		var target = pattern.Grid.GetOrCreateCell(1, 0);
		target.Note = staleStart ? new StartPatternNote(sample)
			: action == NoteDisplacementAction.Off ? new PatternNoteOff() : new PatternNoteCut();
		target.Effects.Add(new SetOverallChannelVolumePatternEffect(.5));
		if (staleStart) target.Effects.Add(new TrackerNoteCutPatternEffect(2));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		List<RootRowVisit> visits = [];
		List<(RootRowEmission Origin, NoteEvent Note)> applied = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.RootRowEventApplied += (origin, _, note) => applied.Add((origin, note));
		plan.Source.StartAutomaticRootFromManual(0, traversal: RecordingTraversal.PatternRepeat);
		plan.Source.Render(80, new float[80]);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		var old = plan.Session.GetChannelState(0).CurrentVoice!;
		var handle = new RecordingHeadHandle(1, generation, visits[0].RootInvocationId);
		var decision = new RecordingTargetDecision(handle, 1,
			() => new(AudioPresentationAvailability.Available, 60),
			p => plan.Source.RecordingVisits!.LookupPresentation(generation, p, rate), () => true);
		decision.ResolveFromEditor().Availability.Should().Be(RecordingTargetAvailability.Pending);
		plan.Source.TryApplyRecordingRootLifecycle(decision, 0, action).Should().BeTrue();
		if (action == NoteDisplacementAction.Off)
			old.SoundState.NoteOffTime.Should().NotBeNull("Off executes before the quantized visit");
		else
			plan.Session.CaptureRootArticulation(0).Should().BeNull("Cut executes before the quantized visit");

		// A newer articulation arrives before the snapped-to visit.
		// Neither the old score's onset nor the authored lifecycle may
		// be executed against this newer articulation at frame 120.
		var newer = plan.Source.ApplyRecordingRootStart(generation, 0, new StartNoteCommand(sample))!.Value;
		var newerVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		float[] first = new float[70];
		plan.Source.Render(first.Length, first);
		decision.Result.Visit.Should().Be(visits[1]);
		decision.Result.Forward.Should().BeTrue();
		plan.Session.CaptureRootArticulation(0).Should().Be(newer);
		newerVoice.SoundState.NoteOffTime.Should().BeNull();
		first[^1].Should().BeApproximately(.125f, 1e-6f, "the other row commands still execute");
		var authoredCommands = applied.Where(e => e.Origin.VisitOrdinal == visits[1].Ordinal)
			.SelectMany(e => e.Note.Commands);
		authoredCommands.Where(c => c is StartNoteCommand or NoteOffCommand or NoteCutCommand).Should().BeEmpty();
		if (staleStart)
		{
			plan.Source.Render(30, new float[30]);
			plan.Session.CaptureRootArticulation(0).Should().BeNull("SCx is an independent tick action");
		}
		// Subsequent traversal of the same cell is ordinary playback.
		plan.Source.Render(370 - (int)plan.Source.NextFrame, new float[370 - (int)plan.Source.NextFrame]);
		var subsequent = applied.Where(e => e.Origin.VisitOrdinal == visits[3].Ordinal)
			.SelectMany(e => e.Note.Commands);
		subsequent.Any(c => c is StartNoteCommand or NoteOffCommand or NoteCutCommand).Should().BeTrue();
	}

	[TestCase(0)]
	[TestCase(1)]
	[TestCase(2)]
	public void RecordMonitoringPreservesPerformedAndAdvancesSilentBackingThroughNna(int sourceKind)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId source = sourceKind == 0 ? sample : AddPatternWithNote(document, sample);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 4, ChannelCount = 2 };
		var oldCell = pattern.Grid.GetOrCreateCell(0, 0);
		oldCell.Note = new StartPatternNote(sample);
		oldCell.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		pattern.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		plan.Source.StartAutomaticRootFromManual(0, backingAudible: false);
		long generation = plan.Timeline.ActiveRecordingGeneration!.Value;
		float[] backing = new float[30];
		plan.Source.Render(backing.Length, backing);
		backing.Should().OnlyContain(x => x == 0);
		var oldVoice = plan.Session.GetChannelState(0).CurrentVoice!;
		var siblingVoice = plan.Session.GetChannelState(1).CurrentVoice!;
		var performed = plan.Source.ApplyRecordingRootStart(generation, 0,
			new StartNoteCommand(source, Mixdown: sourceKind == 2, Volume: .5))!.Value;
		plan.Session.VirtualVoices.Should().Contain(oldVoice);
		float[] record = new float[10];
		plan.Source.Render(record.Length, record);
		record[^1].Should().BeApproximately(.125f, 1e-6f);
		plan.Source.SetRecordingBackingAudible(generation, true).Should().BeTrue();
		float[] together = new float[10];
		plan.Source.Render(together.Length, together);
		together[0].Should().BeApproximately(.125f, 1e-6f);
		together[^1].Should().BeApproximately(.625f, 1e-6f);
		plan.Session.CaptureRootArticulation(0).Should().Be(performed);
		plan.Source.SetRecordingBackingAudible(generation, false).Should().BeTrue();
		plan.Source.Render(record.Length, record);
		record[^1].Should().BeApproximately(.125f, 1e-6f);
		plan.Source.ApplyRecordingArticulationAction(performed, NoteDisplacementAction.Cut).Should().BeTrue();
		float[] release = new float[30];
		plan.Source.Render(release.Length, release);
		release[0].Should().BeApproximately(.125f, 1e-6f, "the performed cut tail is not backing");
		release[^1].Should().BeApproximately(0, 1e-6f);
		plan.Source.SetRecordingBackingAudible(generation, true).Should().BeTrue();
		plan.Source.Render(backing.Length, backing);
		backing[^1].Should().BeApproximately(.5f, 1e-6f);
		plan.Session.VirtualVoices.Should().Contain(oldVoice);
		plan.Session.GetChannelState(1).CurrentVoice.Should().BeSameAs(siblingVoice);
	}

	[Test]
	public void ClaimedInitialDelayedStartDoesNotClaimIntentionalPatternDelayRepeat()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeated delayed")
			{ RowCount = 1, ChannelCount = 1 };
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote(sample);
		cell.Effects.Add(new TrackerNoteDelayPatternEffect(2));
		cell.Effects.Add(new TrackerPatternDelayPatternEffect(1));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		int claims = 0;
		plan.Timeline.ClaimRecordingRootNote = (_, _, _) => { claims++; return true; };
		plan.Source.StartAutomaticRootFromManual(0, traversal: RecordingTraversal.PatternRepeat);
		float[] first = new float[159], repeat = new float[41];
		plan.Source.Render(first.Length, first);
		claims.Should().Be(1);
		first[^1].Should().BeApproximately(0, 1e-6f);
		plan.Source.Render(repeat.Length, repeat);
		claims.Should().Be(1);
		repeat[^1].Should().BeApproximately(.25f, 1e-6f);
		plan.Session.GetChannelState(0).CurrentVoice!.StartFrame.Should().Be(160);
	}

	[Test]
	public void ClaimedRootStartDoesNotInstantiateChildAndLaterVisitRunsNormally()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Constant");
		ObjectId child = AddPatternWithNote(document, sample);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Loop")
			{ RowCount = 1, ChannelCount = 2 };
		var claimedCell = pattern.Grid.GetOrCreateCell(0, 0);
		claimedCell.Note = new StartPatternNote(child);
		claimedCell.Effects.Add(new SetOverallChannelVolumePatternEffect(.5));
		pattern.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		List<RootRowVisit> visits = [];
		List<(RootRowEmission Origin, NoteEvent Note)> applied = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.RootRowEventApplied += (origin, _, note) => applied.Add((origin, note));
		int claims = 0;
		plan.Timeline.ClaimRecordingRootNote = (origin, channel, start) =>
		{
			if (origin.VisitOrdinal != visits[0].Ordinal || channel.PhysicalChannel != 0
				|| start is not StartNoteCommand note || note.SourceId != child) return false;
			claims++;
			return true;
		};
		plan.Source.StartAutomaticRootFromManual(0, traversal: RecordingTraversal.PatternRepeat);
		float[] first = new float[120], next = new float[120];
		plan.Source.Render(first.Length, first);
		claims.Should().Be(1);
		first[^1].Should().BeApproximately(.25f, 1e-6f);
		applied.Where(e => e.Origin.VisitOrdinal == visits[0].Ordinal)
			.SelectMany(e => e.Note.Commands).Should().Contain(c => c is SetOverallChannelVolumeCommand);
		applied.SelectMany(e => e.Note.Commands).Should().NotContain(c => c is BeginFlattenedSourceVolumeCommand);
		plan.Source.Render(next.Length, next);
		claims.Should().Be(1);
		applied.Where(e => e.Origin.VisitOrdinal == visits[1].Ordinal)
			.SelectMany(e => e.Note.Commands).Should().Contain(c => c is BeginFlattenedSourceVolumeCommand);
		next[^1].Should().BeGreaterThan(.25f);
	}

	[Test]
	public void RecordingRootEmissionIdentitySurvivesWallDelayAndExcludesNestedStarts()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId child = AddPatternWithNote(document, sample);
		var entry = new DataPatternDefinition(document.AllocateObjectId(), "Entry")
			{ RowCount = 1, ChannelCount = 1 };
		entry.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child);
		document.Add(entry);
		var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Delayed")
		{
			RowCount = 3, ChannelCount = 1,
			Source = $"Note(0, 0, _O({sample.Value}), timeOffsetSeconds: 0.16); Note(1, 0, _O({sample.Value}));",
		};
		document.Add(script);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(entry.Id, 0));
		sequence.Entries.Add(new SequenceEntry(script.Id, 0));
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, new float[rate])));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		List<RootRowVisit> visits = [];
		List<(RootRowEmission Origin, long Frame, NoteEvent Note)> applied = [];
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.RootRowEventApplied += (origin, frame, note) => applied.Add((origin, frame, note));
		plan.Source.StartAutomaticRootFromManual(0, entry.Id, 0);
		plan.Source.Render(480, new float[480]);
		var starts = applied.Where(e => e.Note.Commands.Any(c => c is StartNoteCommand
			or BeginFlattenedSourceVolumeCommand)).ToArray();
		starts.Select(e => e.Frame).Should().Equal(0, 240, 280);
		starts.Select(e => e.Origin.VisitOrdinal).Should().Equal(visits[0].Ordinal,
			visits[2].Ordinal, visits[1].Ordinal);
		starts.Select(e => e.Origin.EmissionOrder).Distinct().Count().Should().Be(3);
		starts.Select(e => e.Origin.RootInvocationId).Should().OnlyContain(id => id == visits[0].RootInvocationId);
		starts[2].Origin.PatternCursorId.Should().Be(visits[1].PatternCursorId);
		visits.Select(v => (v.PatternId, v.Row)).Should().Equal(
			(entry.Id, 0), (script.Id, 0), (script.Id, 1), (script.Id, 2));
	}


	[Test]
	public void ParkedManualSequenceAutomaticStartUsesRealRowBelowEntryStartRow()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Backing")
		{ RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 3));
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		var visits = new System.Collections.Generic.List<RootRowVisit>();
		plan.Timeline.RootRowVisitBegan += visits.Add;
		plan.Source.StartAutomaticRootFromManual(1, pattern.Id, 0);
		float[] output = new float[400];
		plan.Source.Render(output.Length, output);
		visits.Select(v => v.Row).Should().Equal(1, 2, 3);
		visits.Select(v => v.StartRow).Should().OnlyContain(row => row == 3);
		visits.Select(v => v.SequenceEntryIndex).Should().OnlyContain(index => index == 0);
		output.Take(240).Should().OnlyContain(x => x == 0.5f);
		using var reference = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			startOrder: 0, startRow: 1);
		float[] expected = new float[output.Length];
		reference.Source.Render(expected.Length, expected);
		output.Should().Equal(expected);
	}

	[Test]
	public void ExplicitManualDeliveryCanPlayTheHiddenPrefixWithoutChangingNaturalStart()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Prefix sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Prefix")
			{ RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 3));
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.5f, rate).ToArray())));
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		manual.Source.DeliverManualRow(0, null, pattern.Id, 0);
		float[] output = new float[100];
		manual.Source.Render(output.Length, output);
		output.Should().OnlyContain(value => value == .5f);
		using var natural = factory.Create(document, sequence.Id);
		natural.Source.Render(output.Length, output);
		output.Should().OnlyContain(value => value == 0f);
		sequence.Entries[0].StartRow.Should().Be(3);
	}

	[Test]
	public void EarlyManualRowCancelsDelayedCutAndLateWaitPreservesSampleVoice()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustained sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Early and late")
		{ RowCount = 3, ChannelCount = 1 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Effects.Add(new TrackerNoteCutPatternEffect(4));
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate * 2).ToArray())));
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		manual.Source.DeliverManualRow(0);
		float[] early = new float[45];
		manual.Source.Render(early.Length, early);
		early[^1].Should().BeApproximately(0.5f, 1e-6f);
		manual.Source.DeliverManualRow(1);
		float[] waiting = new float[400];
		manual.Source.Render(waiting.Length, waiting);
		waiting.Should().OnlyContain(x => x == 0.5f);
		manual.Source.IsComplete.Should().BeFalse();
		manual.Session.InputEnded.Should().BeFalse();
		manual.Source.DeliverManualRow(2);
		float[] cut = new float[64];
		manual.Source.Render(cut.Length, cut);
		cut[^1].Should().Be(0);
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void ManualRootWaitDoesNotPauseNestedPatternOrSequence(bool mixdown, bool sequence)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Child sample");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
		{ RowCount = 4, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		document.Add(child);
		ObjectId sourceId = sequence ? AddSequence(document, child.Id) : child.Id;
		var parent = new DataPatternDefinition(document.AllocateObjectId(), "Manual parent")
		{ RowCount = 2, ChannelCount = 1 };
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sourceId, mixdown: mixdown);
		document.Add(parent);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate).ToArray())));
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), parent.Id,
			manualPattern: true);
		manual.Source.DeliverManualRow(0);
		// The root's natural row end is at frame 120. Its child must
		// start a note at frame 240 even without any second keypress.
		float[] first = new float[300];
		manual.Source.Render(first.Length, first);
		first.Take(240).Should().OnlyContain(x => x == 0);
		first[280].Should().BeApproximately(0.5f, 1e-6f);
		manual.Source.DeliverManualRow(1);
		float[] resumed = new float[50];
		manual.Source.Render(resumed.Length, resumed);
		resumed[^1].Should().BeApproximately(0.5f, 1e-6f);
		manual.Source.IsComplete.Should().BeFalse();
	}

	[TestCase(1000)]
	[TestCase(44100)]
	public void ManualSequencePreservesWideVoicesAndReportsRepeatedOccurrenceIdentity(int rate)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var wide = new DataPatternDefinition(document.AllocateObjectId(), "Wide")
		{ RowCount = 1, ChannelCount = 3 };
		wide.Grid.GetOrCreateCell(0, 2).Note = new StartPatternNote(sample);
		var narrow = new DataPatternDefinition(document.AllocateObjectId(), "Narrow")
		{ RowCount = 1, ChannelCount = 1 };
		narrow.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		var again = new DataPatternDefinition(document.AllocateObjectId(), "Again")
		{ RowCount = 2, ChannelCount = 3 };
		again.Grid.GetOrCreateCell(0, 2).Volume = 0.5;
		again.Grid.GetOrCreateCell(1, 2).Note = new PatternNoteCut();
		document.Add(wide);
		document.Add(narrow);
		document.Add(again);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Wide narrow wide");
		sequence.Entries.AddRange([new(wide.Id), new(narrow.Id), new(again.Id), new(again.Id, 1)]);
		document.Add(sequence);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		using var automatic = factory.Create(document, sequence.Id);
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), sequence.Id,
			manualPattern: true, manualSequenceEntryIndex: 0);
		var positions = new System.Collections.Generic.List<(ObjectId Pattern, int Row, ObjectId? Sequence, int? Order, TimeSpan Time)>();
		manual.Timeline.RowBegan += (p, r, seq, o, t) => positions.Add((p, r, seq, o, t));
		(ObjectId Pattern, int Row, int Order, int? Channel)[] deliveries =
			[(wide.Id, 0, 0, null), (narrow.Id, 0, 1, 0), (again.Id, 0, 2, 2),
			 (again.Id, 1, 2, null), (again.Id, 1, 3, 2)];
		int At(int ms) => checked((int)FrameTime.Ceiling(TimeSpan.FromMilliseconds(ms), rate));
		float[] expected = new float[At(600)], actual = new float[expected.Length];
		automatic.Source.Render(expected.Length, expected);
		for (int i = 0; i < deliveries.Length; i++)
		{
			var d = deliveries[i];
			if (i == 1)
			{
				Action wrongPattern = () => manual.Source.DeliverManualRow(0, null, wide.Id, 1);
				wrongPattern.Should().Throw<ArgumentException>();
				Action wrongChannel = () => manual.Source.DeliverManualRow(0, 2, narrow.Id, 1);
				wrongChannel.Should().Throw<ArgumentOutOfRangeException>();
				Action invalidRow = () => manual.Source.DeliverManualRow(-1, null, again.Id, 3);
				invalidRow.Should().Throw<ArgumentOutOfRangeException>();
			}
			manual.Source.DeliverManualRow(d.Row, d.Channel, d.Pattern, d.Order);
			for (int at = At(i * 120); at < At((i + 1) * 120);)
			{
				int n = Math.Min(37, At((i + 1) * 120) - at);
				manual.Source.Render(n, actual.AsSpan(at, n));
				at += n;
			}
		}
		actual.Should().Equal(expected);
		positions.Should().Equal(deliveries.Select((d, i) =>
			(d.Pattern, d.Row, (ObjectId?)sequence.Id, (int?)d.Order, TimeSpan.FromMilliseconds(i * 120))));
		actual[At(60)].Should().BeApproximately(0.25f, 1e-6f);
		actual[At(180)].Should().BeApproximately(0.5f, 1e-6f);
		actual[At(300)].Should().BeApproximately(0.375f, 1e-6f);
		actual[At(420)].Should().BeApproximately(0.25f, 1e-6f);
		actual[At(540)].Should().BeApproximately(0.25f, 1e-6f);
		manual.Source.IsComplete.Should().BeFalse();
		// Backward arbitrary occurrence delivery continues without resetting
		// channel zero. Revisit the first wide Pattern, then park again.
		manual.Source.DeliverManualRow(0, 2, wide.Id, 0);
		float[] resumed = new float[At(60)];
		manual.Source.Render(resumed.Length, resumed);
		resumed[^1].Should().BeApproximately(0.375f, 1e-6f);
		positions[^1].Should().Be((wide.Id, 0, (ObjectId?)sequence.Id, (int?)0, TimeSpan.FromMilliseconds(600)));
	}

	// Drive actual manual delivery from the automatic source's authored
	// row timestamps, including cumulative row delays and tempo changes.
	private static float[] CompareManualPcm(PreparedIncrementalPlaybackFactory factory,
		SongDocument document, DataPatternDefinition pattern, int rate, int frames)
	{
		float[] expected = new float[frames], actual = new float[frames];
		var times = new System.Collections.Generic.List<TimeSpan>();
		using var automatic = factory.Create(document, pattern.Id);
		automatic.Timeline.RowBegan += (id, row, _, _, time) =>
		{
			if (id == pattern.Id)
				times.Add(time);
		};
		automatic.Source.Render(frames, expected);
		times.Should().HaveCount(pattern.RowCount);
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			manualPattern: true);
		for (int row = 0; row < times.Count; row++)
		{
			int start = checked((int)FrameTime.Ceiling(times[row], rate));
			int end = row + 1 < times.Count
				? checked((int)FrameTime.Ceiling(times[row + 1], rate)) : frames;
			manual.Source.NextFrame.Should().Be(start);
			manual.Source.DeliverManualRow(row);
			for (int offset = start; offset < end;)
			{
				int count = Math.Min(end - offset, 29);
				manual.Source.Render(count, actual.AsSpan(offset, count));
				offset += count;
			}
		}
		actual.Should().Equal(expected);
		manual.Source.IsComplete.Should().BeFalse();
		manual.Session.InputEnded.Should().BeFalse();
		return actual;
	}

	[TestCase("Continue")]
	[TestCase("Off")]
	[TestCase("Fade")]
	[TestCase("Cut")]
	public void ManualRowsPreserveScriptInstrumentNnaAndEnvelopeTails(string action)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var envelope = new ScriptEnvelopeDefinition(document.AllocateObjectId(), "Release")
		{
			Source = "releaseSeconds < 0 ? 1.0 : Math.Max(0.0, 1.0 - releaseSeconds / 0.08)",
			ReleaseDuration = TimeSpan.FromMilliseconds(80),
		};
		document.Add(envelope);
		var instrument = new ScriptInstrumentDefinition(document.AllocateObjectId(), "NNA")
		{
			Source = "0",
			NnaExpression = "InstrumentNnaAction." + action,
			NnaFadeDuration = TimeSpan.FromMilliseconds(60),
		};
		instrument.ToneSpecifications.Add(new ToneSpecification
		{ SourceId = sample, VolumeEnvelopeId = envelope.Id });
		document.Add(instrument);
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "NNA reference")
		{ RowCount = 4, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(instrument.Id);
		pattern.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(instrument.Id);
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteOff();
		pattern.Grid.GetOrCreateCell(3, 0).Effects.Add(
			new TrackerPastNoteActionPatternEffect(TrackerPastNoteAction.Cut));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		float[] pcm = CompareManualPcm(factory, document, pattern, rate, 600);
		pcm[100].Should().BeApproximately(0.25f, 1e-6f);
		if (action == "Continue")
			pcm[200].Should().BeApproximately(0.5f, 1e-6f);
		pcm[^1].Should().BeApproximately(0, 1e-6f);
	}

	[Test]
	public void ManualRowsPreserveEffectMemoryAndDelayedRowLifetimes()
	{
		const int rate = 11025;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Varying sample");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Effect memory")
		{ RowCount = 6, ChannelCount = 1 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = sample;
		first.Note = new StartPatternNote();
		first.Volume = 0.75;
		first.Effects.Add(new TrackerVolumeSlidePatternEffect(0x02));
		first.Effects.Add(new VibratoPatternEffect(0x34));
		var recalled = pattern.Grid.GetOrCreateCell(1, 0);
		recalled.Effects.Add(new TrackerVolumeSlidePatternEffect(0));
		recalled.Effects.Add(new VibratoPatternEffect(0));
		recalled.Effects.Add(new TrackerFinePatternDelayPatternEffect(2));
		recalled.Effects.Add(new TrackerPatternDelayPatternEffect(1));
		var target = pattern.Grid.GetOrCreateCell(2, 0);
		target.Note = new StartPatternNote(pitchMultiplier: 1.5);
		target.Effects.Add(new TonePortamentoPatternEffect(0x12));
		pattern.Grid.GetOrCreateCell(3, 0).Effects.Add(new TonePortamentoPatternEffect(0));
		pattern.Grid.GetOrCreateCell(4, 0).Effects.Add(new TrackerPitchSlideDownPatternEffect(0x02));
		pattern.Grid.GetOrCreateCell(5, 0).Effects.Add(new TrackerPitchSlideDownPatternEffect(0));
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Range(0, rate * 4).Select(i => (i % 101) / 200f).ToArray())));
		float[] pcm = CompareManualPcm(factory, document, pattern, rate, rate * 2);
		pcm.Any(x => x != 0).Should().BeTrue();
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void CancelManualRootRetiresCurrentAndFutureNestedWork(bool parked, bool mixdown)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Nested sample");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
		{ RowCount = 4, ChannelCount = 2 };
		child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		child.Grid.GetOrCreateCell(2, 1).Note = new StartPatternNote(sample);
		document.Add(child);
		var parent = new DataPatternDefinition(document.AllocateObjectId(), "Manual")
		{ RowCount = 2, ChannelCount = 1 };
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id, mixdown: mixdown);
		document.Add(parent);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), parent.Id,
			manualPattern: true);
		manual.Source.DeliverManualRow(0);
		float[] before = new float[parked ? 160 : 45];
		manual.Source.Render(before.Length, before);
		before[^1].Should().BeApproximately(0.25f, 1e-6f);
		manual.Source.Cancel(manual.RootInvocationId).Should().BeTrue();
		manual.Timeline.IsInvocationActive(manual.RootInvocationId).Should().BeFalse();
		Action deliver = () => manual.Source.DeliverManualRow(1);
		deliver.Should().Throw<InvalidOperationException>();
		float[] after = new float[500];
		manual.Source.Render(after.Length, after);
		after.Skip(20).Should().OnlyContain(x => Math.Abs(x) < 1e-6f);
		manual.Source.IsComplete.Should().BeTrue();
		manual.SequencingContext.ScopedMemory.ActiveScopeCount.Should().Be(0);
	}

	[Test]
	public void ParkedManualSourceObservesExternalCancellationWithoutNewDelivery()
	{
		const int rate = 1000;
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Empty")
		{ RowCount = 2, ChannelCount = 1 };
		document.Add(pattern);
		using CancellationTokenSource cancellation = new();
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate));
		using var manual = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id,
			cancellationToken: cancellation.Token, manualPattern: true);
		manual.Source.DeliverManualRow(0);
		manual.Source.Render(200, new float[200]);
		manual.Source.IsComplete.Should().BeFalse();
		cancellation.Cancel();
		Action render = () => manual.Source.Render(32, new float[32]);
		render.Should().Throw<OperationCanceledException>();
	}


	[TestCase(false)]
	[TestCase(true)]
	public void RevisionRequestQueuePreservesOldAndNewChildContents(bool mixdown)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
		{ RowCount = 8, ChannelCount = 1 };
		var cell = child.Grid.GetOrCreateCell(1, 0);
		cell.Note = new StartPatternNote(sample);
		cell.Volume = .5;
		document.Add(child);
		var parent = new DataPatternDefinition(document.AllocateObjectId(), "Parent")
		{ RowCount = 4, ChannelCount = 2 };
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id, mixdown: mixdown);
		parent.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote(child.Id, mixdown: mixdown);
		document.Add(parent);
		var first = document.CaptureManualPatternRow(parent.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(first);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate * 2).ToArray())));
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var rows = (IRevisionManualPatternAudioOutputSource)source;
		source.Render(60, new float[60]);
		cell.Volume = .25;
		document.MarkPatternNoteFieldsChanged(child, 1, 0);
		var second = document.CaptureManualPatternRow(parent.Id, 1);
		Action unprepared = () => rows.EnqueueRevisionRow(second);
		unprepared.Should().Throw<InvalidOperationException>();
		_ = PreparedManualSongRevision.Prepare(second.Revision, PreparedManualSongRevision.Prepare(first.Revision));
		rows.EnqueueRevisionRow(second);
		// An unqueued third authoring state cannot replace the queued pin.
		cell.Volume = 0;
		document.MarkPatternNoteFieldsChanged(child, 1, 0);
		_ = document.CaptureManualSongRevision();
		float[] pcm = new float[150];
		source.Render(pcm.Length, pcm);
		pcm[59].Should().BeApproximately(0f, 1e-6f);
		pcm[70].Should().BeApproximately(.25f, 1e-6f);
		pcm[130].Should().BeApproximately(.375f, 1e-6f);
	}

	[Test]
	public void DisposedManualRequestIsNotRetainedByFactoryDiagnostics()
	{
		SongDocument document = new();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Manual");
		document.Add(pattern);
		var gesture = document.CaptureManualPatternRow(pattern.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(gesture);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(1000));
		var old = (IDisposable)factory.Create(request);
		try
		{
			Assert.That(factory.TryGetOlderAudioVoiceCount(request, out _), Is.True);
		}
		finally { old.Dispose(); }
		Assert.That(factory.TryGetOlderAudioVoiceCount(request, out _), Is.False);

		// Disposing an obsolete source must not remove a replacement.
		var replacement = (IDisposable)factory.Create(request);
		try
		{
			old.Dispose();
			Assert.That(factory.TryGetOlderAudioVoiceCount(request, out _), Is.True);
		}
		finally { replacement.Dispose(); }
		Assert.That(factory.TryGetOlderAudioVoiceCount(request, out _), Is.False);
	}

	[TestCase("idle")]
	[TestCase("direct")]
	[TestCase("private")]
	public void ProfileRevisionAwareManualProducer(string shape)
	{
		const int rate = 48000, block = 256, warmup = 256, measured = 32;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Long constant");
		ObjectId sourceId = sample;
		if (shape == "private")
		{
			// A one-row private Pattern ends its input at 120 ms, releasing
			// the bare Sample well before the 1.365 s warmup finishes.
			// Keep the private timeline alive for the entire measurement.
			sourceId = AddPatternWithNote(document, sample);
			((DataPatternDefinition)document.Objects[sourceId]).RowCount = 64;
			document.MarkDataPatternChanged();
		}
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Manual")
		{ RowCount = 8, ChannelCount = 1 };
		if (shape != "idle")
			pattern.Grid.GetOrCreateCell(0, 0).Note =
				new StartPatternNote(sourceId, mixdown: shape == "private");
		document.Add(pattern);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(
			document.CaptureManualPatternRow(pattern.Id, 0));
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 8).ToArray())));
		var output = factory.Create(request);
		using var cleanup = (IDisposable)output;
		float[] pcm = new float[block];
		for (int i = 0; i < warmup; i++)
			output.Render(block, pcm);
		double[] times = new double[measured];
		long allocated = 0;
		float peak = 0, minimumBlockPeak = float.PositiveInfinity;
		for (int i = 0; i < measured; i++)
		{
			Array.Clear(pcm);
			long bytes = GC.GetAllocatedBytesForCurrentThread();
			long start = Stopwatch.GetTimestamp();
			output.Render(block, pcm);
			long end = Stopwatch.GetTimestamp();
			allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
			times[i] = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
			float blockPeak = 0;
			foreach (float value in pcm)
				blockPeak = Math.Max(blockPeak, Math.Abs(value));
			peak = Math.Max(peak, blockPeak);
			minimumBlockPeak = Math.Min(minimumBlockPeak, blockPeak);
		}
		Array.Sort(times);
		TestContext.Progress.WriteLine($"Manual revision producer: shape={shape}, blocks={measured}, " +
			$"bytes={allocated}, bytes/block={(double)allocated / measured:F1}, " +
			$"median ms={(times[15] + times[16]) / 2:F3}, max ms={times[^1]:F3}, peak={peak:R}, min block peak={minimumBlockPeak:R}");
		Assert.That(float.IsFinite(peak), Is.True);
		if (shape == "idle")
			Assert.That(peak, Is.Zero);
		else
			Assert.That(minimumBlockPeak, Is.GreaterThan(0f),
				"Every measured block must contain held audio, not retired or silent playback.");
		// Private recursive retirement has pre-existing allocation paths;
		// measure them rather than claim a universal allocation invariant.
		if (shape != "private")
			Assert.That(allocated, Is.Zero);
	}

	[TestCase(false, "idle")]
	[TestCase(true, "idle")]
	[TestCase(false, "direct")]
	[TestCase(true, "direct")]
	[TestCase(false, "private")]
	[TestCase(true, "private")]
	public void ProfileWarmedRecordingProducer(bool audible, string shape)
	{
		const int rate = 48000, block = 256, warmup = 128, measured = 32;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Long constant");
		ObjectId performedSource = sample;
		if (shape == "private")
		{
			performedSource = AddPatternWithNote(document, sample);
			((DataPatternDefinition)document.Objects[performedSource]).RowCount = 64;
			document.MarkDataPatternChanged();
		}
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Recording")
			{ RowCount = 4, ChannelCount = 2 };
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		// The long root row keeps ordinary row-acquisition work outside
		// the direct/idle measurement window. Private children still
		// have their real independent row deadlines.
		first.Effects.Add(new TrackerSpeedPatternEffect(64));
		if (shape != "idle") first.Note = new StartPatternNote(sample);
		document.Add(pattern);
		var capture = document.CaptureManualPatternRow(pattern.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(capture) with
			{ IndependentHold = true, DeliverInitialRow = false };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 4).ToArray())));
		var output = factory.Create(request);
		using var cleanup = (IDisposable)output;
		float[] pcm = new float[block];
		var start = new RecordingHeadCommand(RecordingHeadCommandKind.Start, default)
		{
			PatternId = pattern.Id, Row = 0, Revision = capture.Revision,
			Traversal = RecordingTraversal.PatternRepeat, Audible = audible,
		};
		((IRecordingHeadAudioOutputSource)output).EnqueueRecordingCommand(start);
		output.Render(block, pcm);
		start.TryRead(out var accepted).Should().BeTrue();
		accepted.Status.Should().Be(RecordingHeadCommandStatus.Accepted);
		factory.TryGetRecordingHistory(request, out var history, out _).Should().BeTrue();
		long generation = accepted.Generation;
		var visit = history!.GetSnapshot(generation).LatestVisit!.Value;
		RecordingPerformedNote? performed = null;
		if (shape != "idle")
		{
			var handle = new RecordingHeadHandle(1, generation, visit.RootInvocationId);
			long ingress = FrameTime.Ceiling(visit.StartTime, rate) + 10;
			var decision = new RecordingTargetDecision(handle, 1,
				() => new(AudioPresentationAvailability.Available, ingress),
				p => history!.LookupPresentation(generation, p, rate), () => true);
			performed = factory.TryStartPerformedRecordingNote(request, decision, 1,
				new StartNoteCommand(performedSource, Mixdown: shape == "private"),
				selectSource: true, enableBend: false);
			performed.Should().NotBeNull();
		}
		for (int i = 0; i < warmup; i++) output.Render(block, pcm);
		if (performed is not null) performed.Status.Should().Be(RecordingPerformedNoteStatus.Started);
		double[] times = new double[measured];
		long allocated = 0;
		float minimum = float.PositiveInfinity;
		for (int i = 0; i < measured; i++)
		{
			long before = GC.GetAllocatedBytesForCurrentThread(), began = Stopwatch.GetTimestamp();
			output.Render(block, pcm);
			long ended = Stopwatch.GetTimestamp();
			allocated += GC.GetAllocatedBytesForCurrentThread() - before;
			times[i] = Stopwatch.GetElapsedTime(began, ended).TotalMilliseconds;
			minimum = Math.Min(minimum, Math.Abs(pcm[^1]));
		}
		Array.Sort(times);
		TestContext.Progress.WriteLine($"Warmed recording producer: backing={audible}, shape={shape}, blocks={measured}, " +
			$"bytes={allocated}, median ms={(times[15] + times[16]) / 2:F3}, max ms={times[^1]:F3}, min end sample={minimum:R}");
		history!.GetSnapshot(generation).LatestVisit!.Value.Ordinal.Should().Be(visit.Ordinal);
		if (shape == "idle") minimum.Should().Be(0);
		else minimum.Should().BeGreaterThan(0);
		if (shape != "private") allocated.Should().Be(0L);
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void ParkedManualRootIsNotQuiescentUntilChildWorkAndAudioTailsFinish(bool mixdown, bool sequence)
	{
		const int rate = 1000;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Finite child voice");
		var child = new DataPatternDefinition(document.AllocateObjectId(), "Child")
		{ RowCount = 4, ChannelCount = 1 };
		child.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		document.Add(child);
		ObjectId childId = sequence ? AddSequence(document, child.Id) : child.Id;
		var parent = new DataPatternDefinition(document.AllocateObjectId(), "Manual")
		{ RowCount = 2, ChannelCount = 1 };
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(childId, mixdown: mixdown);
		parent.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote(sample);
		document.Add(parent);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, 80).ToArray())));
		var source = factory.Create(ManualPatternPlaybackRequest.Create(document, parent.Id, 0));
		using var cleanup = (IDisposable)source;
		var activity = (IRenderQuiescenceSource)source;
		var observer = new ActivityObserver();
		activity.SetRenderActivityObserver(observer);
		((ICommittedPlaybackSource)source).CommitForBufferedPlayback();
		var silent = new float[200];
		source.Render(silent.Length, silent);
		Assert.That(silent, Is.All.Zero);
		Assert.That(activity.IsRenderQuiescent, Is.False, "Parked root still has future child work.");
		var note = new float[80];
		source.Render(note.Length, note);
		Assert.That(note.Max(), Is.GreaterThan(0));
		Assert.That(activity.IsRenderQuiescent, Is.False);
		source.Render(1000, new float[1000]);
		Assert.That(activity.IsRenderQuiescent, Is.True);
		Assert.That(observer.Changes, Is.EqualTo(new[] { true }));
		((IManualPatternAudioOutputSource)source).EnqueueManualRow(1);
		source.Render(20, new float[20]);
		Assert.That(activity.IsRenderQuiescent, Is.False);
		source.Render(500, new float[500]);
		Assert.That(activity.IsRenderQuiescent, Is.True);
		Assert.That(observer.Changes, Is.EqualTo(new[] { true, false, true }));
		Assert.That(((INaturalPlaybackCompletion)source).IsPlaybackComplete, Is.False);
	}

	[Test]
	public void OpenEndedLiveSourcePublishesQuiescenceWithoutEndingItsInput()
	{
		const int rate = 1000;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Live sample");
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, 80).ToArray())));
		var source = factory.Create(AdHocPlaybackRequest.Create(document, new NoteScheduleBuilder().Freeze()));
		using var cleanup = (IDisposable)source;
		var activity = (IRenderQuiescenceSource)source;
		var observer = new ActivityObserver();
		activity.SetRenderActivityObserver(observer);
		source.Render(256, new float[256]);
		Assert.That(activity.IsRenderQuiescent, Is.True);
		((ILiveAudioOutputSource)source).EnqueueLiveEvent(ChannelTarget.Physical(0),
			[new StartNoteCommand(sample)]);
		var pcm = new float[10];
		source.Render(pcm.Length, pcm);
		Assert.That(pcm.Max(), Is.GreaterThan(0));
		Assert.That(activity.IsRenderQuiescent, Is.False);
		source.Render(256, new float[256]);
		source.Render(256, new float[256]);
		Assert.That(observer.Changes, Is.EqualTo(new[] { true, false, true }));
	}

	private sealed class ActivityObserver : IRenderActivityObserver
	{
		public System.Collections.Generic.List<bool> Changes { get; } = [];
		public void RenderActivityChanged(IAudioOutputSource source, bool quiescent)
			=> Changes.Add(quiescent);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ManualAndHoldRenderIndependentlyWithLiveRememberedVolume(bool holdFirst)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Manual/Hold");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Pattern")
		{ RowCount = 4, ChannelCount = 2 };
		var firstCell = pattern.Grid.GetOrCreateCell(0, 0);
		firstCell.Note = new StartPatternNote(sample);
		firstCell.Volume = 48 / 64.0;
		// This authored predecessor is deliberately NOT played. The
		// live state must not be reconstructed from its Volume.
		pattern.Grid.GetOrCreateCell(1, 0).Volume = 16 / 64.0;
		pattern.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var first = document.CaptureManualPatternRow(pattern.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(first) with
		{
			IndependentHold = true,
			DeliverInitialRow = !holdFirst,
		};
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(.25f, rate * 2).ToArray())));
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var rows = (IRevisionManualPatternAudioOutputSource)source;
		var held = (IPatternHoldAudioOutputSource)source;
		var voice = ChannelTarget.Virtual(0x60000001);
		float[] block = new float[64];
		void CheckVolume(double expected)
		{
			factory.TryReadManualChannelVolume(request, 0, out double volume).Should().BeTrue();
			volume.Should().Be(expected);
			factory.TryReadManualChannelVolume(request, 1, out double unused).Should().BeTrue();
			unused.Should().Be(1);
		}
		void RenderLevel(float expected)
		{
			source.Render(block.Length, block);
			block[^1].Should().BeApproximately(expected, 1e-6f);
		}
		CheckVolume(1);
		if (holdFirst)
		{
			held.EnqueuePatternHold(voice, [new StartNoteCommand(sample, Volume: .5)], first);
			RenderLevel(.125f);
			CheckVolume(1); // Hold's own note Volume is not the manual channel's.
			rows.EnqueueRevisionRow(first);
		}
		else
		{
			RenderLevel(.1875f);
			CheckVolume(.75);
			held.EnqueuePatternHold(voice, [new StartNoteCommand(sample, Volume: .5)], first);
		}
		RenderLevel(.3125f);
		CheckVolume(.75);
		factory.TryReadManualChannelSource(request, 0, out var selected).Should().BeTrue();
		selected.Should().Be(sample);
		// Blank row 2 did not look back through the undelivered row 1.
		var blank = document.CaptureManualPatternRow(pattern.Id, 2);
		rows.EnqueueRevisionRow(blank);
		RenderLevel(.3125f);
		CheckVolume(.75);
		var cut = document.CaptureManualPatternRow(pattern.Id, 3);
		rows.EnqueueRevisionRow(cut);
		RenderLevel(.125f);
		CheckVolume(.75);
		rows.EnqueueRevisionRow(first);
		RenderLevel(.3125f);
		held.EnqueuePatternHold(voice, [new NoteCutCommand()], null);
		RenderLevel(.1875f);
		CheckVolume(.75);

		// A Pause MIDI entry, unlike audition-only Hold, establishes the
		// logical destination's volume only when the real onset renders.
		var entered = ChannelTarget.Virtual(0x60000003);
		held.EnqueuePatternHold(entered, [new StartNoteCommand(sample, Volume: 60 / 64.0)],
			first, patternEntryChannel: 0);
		CheckVolume(.75);
		RenderLevel(.421875f); // manual remains at 48, new voice sounds at 60
		CheckVolume(60 / 64.0);
		rows.EnqueueRevisionRow(blank);
		RenderLevel(.421875f);
		CheckVolume(60 / 64.0);
		held.EnqueuePatternHold(entered, [new NoteCutCommand()], null);
		RenderLevel(.1875f); // releasing the held articulation cannot change the manual voice
		CheckVolume(60 / 64.0);
		// The real later manual volume operation regains the logical channel.
		rows.EnqueueRevisionRow(document.CaptureManualPatternRow(pattern.Id, 1));
		RenderLevel(.0625f);
		CheckVolume(.25);
	}

	[TestCase("Sample")]
	[TestCase("Instrument")]
	[TestCase("ScriptInstrument")]
	[TestCase("Pattern")]
	[TestCase("ScriptPattern")]
	[TestCase("Sequence")]
	public void PatternHoldRendersBentOnsetOnceAndCutsExactVirtualSource(string kind)
	{
		const int rate = 1000;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Ramp");
		ObjectId sourceId = sample;
		switch (kind)
		{
			case "Instrument":
				var instrument = new InstrumentDefinition(document.AllocateObjectId(), "Instrument");
				instrument.ToneSpecifications.Add(new ToneSpecification { SourceId = sample });
				instrument.ToneTable.AddRange(Enumerable.Repeat(0, 13));
				document.Add(instrument);
				sourceId = instrument.Id;
				break;
			case "ScriptInstrument":
				var scripted = new ScriptInstrumentDefinition(document.AllocateObjectId(), "Script Instrument")
				{ Source = "0" };
				scripted.ToneSpecifications.Add(new ToneSpecification { SourceId = sample });
				document.Add(scripted);
				sourceId = scripted.Id;
				break;
			case "Pattern":
				sourceId = AddPatternWithNote(document, sample);
				break;
			case "ScriptPattern":
				var script = new ScriptPatternDefinition(document.AllocateObjectId(), "Script")
				{ RowCount = 2, ChannelCount = 1, Source = $"Note(0, 0, _O({sample.Value}));" };
				document.Add(script);
				sourceId = script.Id;
				break;
			case "Sequence":
				sourceId = AddSequence(document, AddPatternWithNote(document, sample));
				break;
		}
		var root = new DataPatternDefinition(document.AllocateObjectId(), "Editor")
		{ RowCount = 1, ChannelCount = 1 };
		document.Add(root);
		var onset = document.CaptureManualPatternRow(root.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(onset) with
		{ IndependentHold = true, DeliverInitialRow = false };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, Enumerable.Range(0, 2000)
				.Select(i => .125f + i / 4096f).ToArray())));
		var source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var hold = (IPatternHoldAudioOutputSource)source;
		var target = ChannelTarget.Virtual(0x60000001);
		var other = ChannelTarget.Virtual(0x60000002);
		var token = new PreviewPitchControl();
		NoteCommand start = kind == "Sample"
			? new StartDirectPreviewCommand(sourceId, 1, new(token, 2), initialVolume: .5)
			: new StartNoteCommand(sourceId, 2, Volume: .5);
		hold.EnqueuePatternHold(target, [start], onset, patternEntryChannel: 0);
		float[] pcm = new float[8];
		source.Render(pcm.Length, pcm);
		factory.TryReadManualChannelVolume(request, 0, out double entryVolume).Should().BeTrue();
		entryVolume.Should().Be(.5, "each supported Source must establish actual onset volume");
		for (int frame = 0; frame < pcm.Length; frame++)
			Assert.That(pcm[frame], Is.EqualTo((.125f + frame * 2 / 4096f) * .5f).Within(2e-5f),
				$"{kind} must use the bent onset once at frame {frame}");
		if (kind == "Sample")
		{
			hold.EnqueuePatternHold(target, [new SetExternalPreviewPitchCommand(token, 1)], null);
			source.Render(pcm.Length, pcm);
			for (int frame = 0; frame < pcm.Length; frame++)
				Assert.That(pcm[frame], Is.EqualTo((.125f + (16 + frame) / 4096f) * .5f).Within(2e-5f));
		}
		hold.EnqueuePatternHold(other, [new StartNoteCommand(sample, Volume: .25)], onset);
		hold.EnqueuePatternHold(target, [new NoteOffCommand()], null);
		hold.EnqueuePatternHold(target, [new NoteCutCommand()], null);
		float[] remaining = new float[64];
		source.Render(remaining.Length, remaining);
		Assert.That(remaining[^1], Is.EqualTo((.125f + 63 / 4096f) * .25f).Within(2e-5f),
			"Cutting the first articulation must not cut the independent one.");
	}

	[Test]
	public void OrdinaryFiniteRootCompletionWaitsForIndependentHoldButStopsSchedulingRows()
	{
		const int rate = 1000;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Hold");
		var root = new DataPatternDefinition(document.AllocateObjectId(), "Ordinary")
		{ RowCount = 1, ChannelCount = 1 };
		document.Add(root);
		var onset = document.CaptureManualPatternRow(root.Id, 0);
		var request = PatternPlaybackRequest.Create(document, root.Id) with
		{ AutomaticRevision = onset.Revision };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, Enumerable.Repeat(.25f, 2000).ToArray())));
		var source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var hold = (IPatternHoldAudioOutputSource)source;
		var completion = (INaturalPlaybackCompletion)source;
		var target = ChannelTarget.Virtual(0x60000001);
		Assert.That(completion.CanCompleteNaturally, Is.True);
		Assert.That(factory.IsSchedulingAutomaticRows(request), Is.True);
		hold.EnqueuePatternHold(target, [new StartNoteCommand(sample, Volume: .5)], onset);
		float[] pcm = new float[160];
		source.Render(pcm.Length, pcm);
		Assert.That(pcm[^1], Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(factory.IsSchedulingAutomaticRows(request), Is.False);
		Assert.That(completion.IsPlaybackComplete, Is.False);
		hold.EnqueuePatternHold(target, [new NoteCutCommand()], null);
		source.Render(pcm.Length, pcm);
		Assert.That(pcm[^1], Is.EqualTo(0f).Within(1e-6f));
		Assert.That(completion.IsPlaybackComplete, Is.True);
	}

	[Test]
	public void PatternHoldNoteOffReleasesInstrumentEnvelopeWithoutReleasingManualVoice()
	{
		const int rate = 1000;
		var document = new SongDocument();
		ObjectId sample = AddSample(document, "Sustain");
		var envelope = new ScriptEnvelopeDefinition(document.AllocateObjectId(), "Release")
		{
			Source = "releaseSeconds < 0 ? 1.0 : Math.Max(0.0, 1.0 - releaseSeconds / 0.08)",
			ReleaseDuration = TimeSpan.FromMilliseconds(80),
		};
		document.Add(envelope);
		var instrument = new InstrumentDefinition(document.AllocateObjectId(), "Instrument");
		instrument.ToneSpecifications.Add(new ToneSpecification { SourceId = sample, VolumeEnvelopeId = envelope.Id });
		instrument.ToneTable.AddRange(Enumerable.Repeat(0, 13));
		document.Add(instrument);
		var root = new DataPatternDefinition(document.AllocateObjectId(), "Editor")
		{ RowCount = 1, ChannelCount = 1 };
		var cell = root.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote(sample);
		cell.Volume = .5;
		document.Add(root);
		var onset = document.CaptureManualPatternRow(root.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(onset) with { IndependentHold = true };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1, Enumerable.Repeat(.25f, 2000).ToArray())));
		var source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var hold = (IPatternHoldAudioOutputSource)source;
		var target = ChannelTarget.Virtual(0x60000001);
		hold.EnqueuePatternHold(target, [new StartNoteCommand(instrument.Id, 1.5, Volume: .5)], onset);
		float[] pcm = new float[40];
		source.Render(pcm.Length, pcm);
		Assert.That(pcm[^1], Is.EqualTo(.25f).Within(1e-6));
		hold.EnqueuePatternHold(target, [new NoteOffCommand()], null);
		source.Render(pcm.Length, pcm);
		Assert.That(pcm[0], Is.EqualTo(.25f).Within(1e-6));
		Assert.That(pcm[^1], Is.GreaterThan(.125f).And.LessThan(.25f));
		source.Render(pcm.Length, pcm);
		source.Render(pcm.Length, pcm);
		Assert.That(pcm[^1], Is.EqualTo(.125f).Within(1e-6),
			"The Instrument's release tail ends, but the separate manual voice stays active.");
	}

	[Test]
	public void PatternHoldFmRetunePreservesPhaseAcrossManualRowDelivery()
	{
		const int rate = 1000;
		var document = new SongDocument();
		var synth = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(synth, "Test oscillator",
			new FmSynthGraph([new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 13)], 0)));
		var root = new DataPatternDefinition(document.AllocateObjectId(), "Editor")
		{ RowCount = 2, ChannelCount = 1 };
		document.Add(root);
		var onset = document.CaptureManualPatternRow(root.Id, 0);
		var request = ManualPatternPlaybackRequest.CreateRevisionAware(onset) with
		{ IndependentHold = true, DeliverInitialRow = false };
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate));
		var source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var voice = ChannelTarget.Virtual(0x60000001);
		var hold = (IPatternHoldAudioOutputSource)source;
		var token = new PreviewPitchControl();
		hold.EnqueuePatternHold(voice, [new StartDirectPreviewCommand(synth, 1, new(token, 1.5), initialVolume: .5)], onset);
		float[] block = new float[32];
		double phase = 0;
		void Check(double factor)
		{
			source.Render(block.Length, block);
			foreach (float value in block)
			{
				Assert.That(value, Is.EqualTo(.5 * Math.Sin(2 * Math.PI * phase)).Within(2e-6));
				phase = (phase + 13 * factor / rate) % 1;
			}
		}
		Check(1.5);
		((IRevisionManualPatternAudioOutputSource)source).EnqueueRevisionRow(document.CaptureManualPatternRow(root.Id, 1));
		hold.EnqueuePatternHold(voice, [new SetExternalPreviewPitchCommand(token, .75)], null);
		Check(.75);
		hold.EnqueuePatternHold(voice, [new NoteCutCommand()], null);
		source.Render(block.Length, block);
		Assert.That(block[^1], Is.Zero.Within(1e-6));
	}


	[Test]
	public void ManualRequestQueuesInitialRowAndReusesFrozenSourceUntilStopped()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Manual request")
		{ RowCount = 3, ChannelCount = 1 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		document.Add(pattern);
		var request = ManualPatternPlaybackRequest.Create(document, pattern.Id, 0);
		// Subsequent authoring changes must not leak into the installed plan.
		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var rows = (IManualPatternAudioOutputSource)source;
		var completion = (INaturalPlaybackCompletion)source;
		completion.CanCompleteNaturally.Should().BeFalse();
		float[] first = new float[45], wait = new float[300], cut = new float[64];
		source.Render(first.Length, first);
		first[^1].Should().BeApproximately(0.25f, 1e-6f);
		rows.EnqueueManualRow(1);
		source.Render(wait.Length, wait);
		wait.Should().OnlyContain(x => x == 0.25f);
		completion.IsPlaybackComplete.Should().BeFalse();
		rows.EnqueueManualRow(2);
		source.Render(cut.Length, cut);
		cut[^1].Should().Be(0);
		Action invalid = () => rows.EnqueueManualRow(3);
		invalid.Should().Throw<ArgumentOutOfRangeException>();
		factory.TryTakePlaybackPositionTimeline(request, out _).Should().BeFalse();
	}

	[Test]
	public void ArbitraryManualRowOrderMatchesAnAuthoredPatternWithRowsInThatOrder()
	{
		const int rate = 1000, rowFrames = 120;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var authored = new DataPatternDefinition(document.AllocateObjectId(), "Selectable rows")
		{ RowCount = 5, ChannelCount = 1 };
		var reference = new DataPatternDefinition(document.AllocateObjectId(), "Authored delivery order")
		{ RowCount = 5, ChannelCount = 1 };
		void Start(DataPatternDefinition pattern, int row, bool selectSource)
		{
			var cell = pattern.Grid.GetOrCreateCell(row, 0);
			if (selectSource)
				cell.SourceId = sample;
			cell.Note = new StartPatternNote();
			cell.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Continue));
		}
		Start(authored, 0, true);
		Start(authored, 4, false);
		// A skipped row must not cut, prime memory, or otherwise execute.
		authored.Grid.GetOrCreateCell(3, 0).Note = new PatternNoteCut();
		authored.Grid.GetOrCreateCell(2, 0).Effects.Add(
			new TrackerPastNoteActionPatternEffect(TrackerPastNoteAction.Cut));
		Start(reference, 0, true);
		Start(reference, 1, false);
		Start(reference, 2, false);
		reference.Grid.GetOrCreateCell(4, 0).Effects.Add(
			new TrackerPastNoteActionPatternEffect(TrackerPastNoteAction.Cut));
		document.Add(authored);
		document.Add(reference);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		IAudioOutputSource automatic = factory.Create(PatternPlaybackRequest.Create(document, reference.Id));
		using var automaticCleanup = (IDisposable)automatic;
		float[] expected = new float[5 * rowFrames], actual = new float[expected.Length];
		automatic.Render(expected.Length, expected);
		IAudioOutputSource manual = factory.Create(ManualPatternPlaybackRequest.Create(document, authored.Id, 0));
		using var manualCleanup = (IDisposable)manual;
		var rows = (IManualPatternAudioOutputSource)manual;
		manual.Render(rowFrames, actual.AsSpan(0, rowFrames));
		int[] deliveries = [4, 4, 1, 2];
		for (int i = 0; i < deliveries.Length; i++)
		{
			rows.EnqueueManualRow(deliveries[i]);
			manual.Render(rowFrames, actual.AsSpan((i + 1) * rowFrames, rowFrames));
		}
		actual.Should().Equal(expected);
		actual[100].Should().BeApproximately(0.25f, 1e-6f);
		actual[200].Should().BeApproximately(0.5f, 1e-6f);
		actual[340].Should().BeApproximately(0.75f, 1e-6f);
		actual[460].Should().BeApproximately(0.75f, 1e-6f);
		actual[580].Should().BeApproximately(0.25f, 1e-6f);
	}

	[TestCase(1000)]
	[TestCase(44100)]
	public void MixedChannelAndFullRowRequestsMatchPhysicallyFilteredPatternPcm(int rate)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Mixed input")
		{ RowCount = 5, ChannelCount = 2 };
		var reference = new DataPatternDefinition(document.AllocateObjectId(), "Filtered")
		{ RowCount = 5, ChannelCount = 2 };
		var delayed = pattern.Grid.GetOrCreateCell(0, 1);
		delayed.Note = new StartPatternNote(sample);
		delayed.Effects.Add(new TrackerNoteDelayPatternEffect(2));
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		var second = pattern.Grid.GetOrCreateCell(1, 0);
		second.Note = new StartPatternNote(sample);
		second.Volume = 0.5;
		pattern.Grid.GetOrCreateCell(2, 1).Effects.Add(new RetriggerPatternEffect(0x22));
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(3, 0).Volume = 0.25;
		pattern.Grid.GetOrCreateCell(3, 1).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(4, 0).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(4, 1).Note = new PatternNoteCut();
		int?[] selected = [1, null, 1, 0, null];
		for (int row = 0; row < pattern.RowCount; row++)
			for (int channel = 0; channel < pattern.ChannelCount; channel++)
			{
				if (selected[row] is int only && only != channel)
					continue;
				if (pattern.Grid[row, channel] is not { } cell)
					continue;
				var target = reference.Grid.GetOrCreateCell(row, channel);
				target.Note = cell.Note;
				target.SourceId = cell.SourceId;
				target.Volume = cell.Volume;
				target.Effects.AddRange(cell.Effects);
			}
		document.Add(pattern);
		document.Add(reference);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		IAudioOutputSource automatic = factory.Create(PatternPlaybackRequest.Create(document, reference.Id, repeat: true));
		using var automaticCleanup = (IDisposable)automatic;
		var request = ManualPatternPlaybackRequest.Create(document, pattern.Id, 0, selectedChannel: 1);
		IAudioOutputSource manual = factory.Create(request);
		using var manualCleanup = (IDisposable)manual;
		var rows = (IManualPatternAudioOutputSource)manual;
		Action invalidInitial = () => ManualPatternPlaybackRequest.Create(document, pattern.Id, 0, selectedChannel: 2);
		invalidInitial.Should().Throw<ArgumentOutOfRangeException>();
		Action invalidQueued = () => rows.EnqueueManualRow(1, selectedChannel: -1);
		invalidQueued.Should().Throw<ArgumentOutOfRangeException>();
		int At(int ms) => checked((int)FrameTime.Ceiling(TimeSpan.FromMilliseconds(ms), rate));
		int rowFrames = At(120);
		float[] expected = new float[rowFrames * 5], actual = new float[expected.Length];
		automatic.Render(expected.Length, expected);
		for (int row = 0; row < 5; row++)
		{
			if (row != 0)
				rows.EnqueueManualRow(row, selectedChannel: selected[row]);
			for (int offset = 0; offset < rowFrames;)
			{
				int count = Math.Min(37, rowFrames - offset);
				manual.Render(count, actual.AsSpan(row * rowFrames + offset, count));
				offset += count;
			}
		}
		actual.Should().Equal(expected);
		actual[At(20)].Should().Be(0);
		actual[At(80)].Should().BeApproximately(0.25f, 1e-6f);
		actual[At(200)].Should().BeApproximately(0.375f, 1e-6f);
		actual[At(340)].Should().BeApproximately(0.125f + 0.25f * 58 / 64, 1e-6f);
		actual[At(460)].Should().BeApproximately(0.0625f + 0.25f * 58 / 64, 1e-6f);
		actual[At(580)].Should().Be(0);
	}

	[Test]
	public void CapturedChordExecutesOneRowAndPreservesUnselectedVoice()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Chord")
		{ RowCount = 2, ChannelCount = 3 };
		pattern.Grid.GetOrCreateCell(0, 2).Note = new StartPatternNote(sample);
		for (int ch = 0; ch < 2; ch++)
		{
			var cell = pattern.Grid.GetOrCreateCell(1, ch);
			cell.Note = new StartPatternNote(sample);
			cell.Volume = 0.5;
			cell.Effects.Add(new RetriggerPatternEffect(0x02));
		}
		pattern.Grid.GetOrCreateCell(1, 2).Note = new PatternNoteCut();
		document.Add(pattern);
		var factory = new PreparedIncrementalPlaybackFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		using var plan = factory.Create(SongDocumentSnapshot.Create(document), pattern.Id, manualPattern: true);
		plan.Source.DeliverManualRow(0, 2);
		float[] before = new float[120];
		plan.Source.Render(before.Length, before);
		var chord = pattern.CaptureChannels(1, [0, 1]);
		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		plan.Source.DeliverManualRow(1, capture: chord);
		float[] actual = new float[120];
		plan.Source.Render(actual.Length, actual);
		actual[6].Should().BeApproximately(0.5f, 1e-6f);
		actual[46].Should().BeApproximately(0.5f, 1e-6f);
		actual[86].Should().BeApproximately(0.5f, 1e-6f);
		actual[^1].Should().BeApproximately(0.5f, 1e-6f);
	}

	[TestCase(45)]
	[TestCase(120)]
	[TestCase(200)]
	public void CapturedRowsUseEditedBoundsAndDoNotReplaceSoundingContext(int delivery)
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Editing")
		{ RowCount = 2, ChannelCount = 2 };
		pattern.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.Add(new(pattern.Id));
		document.Add(sequence);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		var initial = pattern.CaptureRow(0, 1);
		var request = ManualPatternPlaybackRequest.Create(document, pattern.Id, 0,
			selectedChannel: 1, sequenceId: sequence.Id, sequenceEntryIndex: 0, capture: initial);
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var rows = (IManualPatternAudioOutputSource)source;
		// Expand beyond the prepared dimensions. Two different edits of
		// the same cell are queued before either is executed.
		pattern.RowCount = 5;
		pattern.ChannelCount = 3;
		var cell = pattern.Grid.GetOrCreateCell(4, 2);
		cell.Note = new StartPatternNote(sample);
		cell.Volume = 0.5;
		var first = pattern.CaptureRow(4, 2);
		cell.Note = null;
		cell.Volume = 1;
		var second = pattern.CaptureRow(4, 2);
		pattern.RowCount = 1;
		pattern.ChannelCount = 1;
		float[] before = new float[delivery];
		source.Render(before.Length, before);
		before[^1].Should().BeApproximately(0.25f, 1e-6f);
		Action invalid = () => rows.EnqueueManualRow(4, selectedChannel: 1,
			patternId: pattern.Id, sequenceEntryIndex: 0, capture: first);
		invalid.Should().Throw<ArgumentException>();
		rows.EnqueueManualRow(4, selectedChannel: 2, patternId: pattern.Id,
			sequenceEntryIndex: 0, capture: first);
		float[] middle = new float[60];
		source.Render(middle.Length, middle);
		middle[^1].Should().BeApproximately(0.375f, 1e-6f);
		rows.EnqueueManualRow(4, selectedChannel: 2, patternId: pattern.Id,
			sequenceEntryIndex: 0, capture: second);
		float[] after = new float[160];
		source.Render(after.Length, after);
		after[^1].Should().BeApproximately(0.5f, 1e-6f);
		((INaturalPlaybackCompletion)source).CanCompleteNaturally.Should().BeFalse();
	}

	[Test]
	public void SequenceRequestReplaysColdOccurrencesWithFrozenBoundsAndCancellation()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var wide = new DataPatternDefinition(document.AllocateObjectId(), "Wide")
		{ RowCount = 2, ChannelCount = 3 };
		wide.Grid.GetOrCreateCell(0, 2).Note = new StartPatternNote(sample);
		wide.Grid.GetOrCreateCell(1, 2).Note = new PatternNoteCut();
		var narrow = new DataPatternDefinition(document.AllocateObjectId(), "Narrow")
		{ RowCount = 4, ChannelCount = 1 };
		narrow.Grid.GetOrCreateCell(3, 0).Note = new StartPatternNote(sample);
		document.Add(wide);
		document.Add(narrow);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.AddRange([new(wide.Id), new(narrow.Id), new(wide.Id, 1)]);
		document.Add(sequence);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.25f, rate * 2).ToArray())));
		long origin = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
		var request = ManualPatternPlaybackRequest.Create(document, wide.Id, 0,
			new LiveEventTiming(origin, default), selectedChannel: 2,
			sequenceId: sequence.Id, sequenceEntryIndex: 0);
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var rows = (IManualPatternAudioOutputSource)source;
		// Mutate authoring after preparation; the queued targets are
		// checked against the original immutable playback catalog.
		narrow.RowCount = 1;
		sequence.Entries.Clear();
		Action invalid = () => rows.EnqueueManualRow(3, selectedChannel: 2, patternId: narrow.Id, sequenceEntryIndex: 1);
		invalid.Should().Throw<ArgumentOutOfRangeException>();
		Action wrong = () => rows.EnqueueManualRow(0, patternId: wide.Id, sequenceEntryIndex: 1);
		wrong.Should().Throw<ArgumentException>();
		using var cancelled = new CancellationTokenSource();
		rows.EnqueueManualRow(3, new LiveEventTiming(origin + Stopwatch.Frequency / 10, default),
			patternId: narrow.Id, sequenceEntryIndex: 1);
		rows.EnqueueManualRow(1, new LiveEventTiming(origin + Stopwatch.Frequency / 5, cancelled.Token),
			selectedChannel: 2, patternId: wide.Id, sequenceEntryIndex: 2);
		// Canceling a pending gesture intentionally ends its timing cohort.
		// Check survival through the canceled deadline before issuing a new
		// untimed Cut, rather than assuming the next cohort retains its delay.
		float[] pcm = new float[400];
		source.Render(50, pcm.AsSpan(0, 50));
		cancelled.Cancel();
		source.Render(250, pcm.AsSpan(50, 250));
		rows.EnqueueManualRow(1, selectedChannel: 2, patternId: wide.Id, sequenceEntryIndex: 2);
		source.Render(100, pcm.AsSpan(300));
		pcm[60].Should().BeApproximately(0.25f, 1e-6f);
		pcm[160].Should().BeApproximately(0.5f, 1e-6f);
		pcm[260].Should().BeApproximately(0.5f, 1e-6f);
		pcm[360].Should().BeApproximately(0.25f, 1e-6f);
		((INaturalPlaybackCompletion)source).CanCompleteNaturally.Should().BeFalse();
	}

	[Test]
	public void ManualRequestReplaysColdInputSpacingAndSkipsCancelledRows()
	{
		const int rate = 1000;
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sustain");
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Cold rows")
		{ RowCount = 3, ChannelCount = 2 };
		pattern.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(0, 0).Volume = 0.5;
		pattern.Grid.GetOrCreateCell(1, 0).Note = new PatternNoteCut();
		pattern.Grid.GetOrCreateCell(2, 0).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(2, 0).Volume = 1.0;
		// Wrong-channel traps must remain unexecuted during cold replay.
		pattern.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote(sample);
		pattern.Grid.GetOrCreateCell(2, 1).Note = new StartPatternNote(sample);
		document.Add(pattern);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate),
			new RecordingSampleProvider(new MemorySampleData(rate, 1,
				Enumerable.Repeat(0.5f, rate * 2).ToArray())));
		long origin = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
		var request = ManualPatternPlaybackRequest.Create(document, pattern.Id, 0,
			new LiveEventTiming(origin, default), selectedChannel: 0);
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		using var cancelled = new CancellationTokenSource();
		var rows = (IManualPatternAudioOutputSource)source;
		rows.EnqueueManualRow(2, new LiveEventTiming(origin + Stopwatch.Frequency / 10, default), selectedChannel: 0);
		rows.EnqueueManualRow(1, new LiveEventTiming(origin + Stopwatch.Frequency / 5, cancelled.Token), selectedChannel: 0);
		float[] before = new float[50], after = new float[250];
		source.Render(before.Length, before);
		cancelled.Cancel();
		source.Render(after.Length, after);
		before[^1].Should().BeApproximately(0.25f, 1e-6f);
		after[30].Should().BeApproximately(0.25f, 1e-6f);
		after[80].Should().BeApproximately(0.5f, 1e-6f);
		after[^1].Should().BeApproximately(0.5f, 1e-6f);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FiniteArrangementCompletesOnlyAfterItsLastSoundFinishes(bool sequence)
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "One second sample");
		ObjectId pattern = AddPatternWithNote(document, sample);
		ObjectId root = AddSequence(document, pattern);
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(100),
			new RecordingSampleProvider(new MemorySampleData(100, 1,
				Enumerable.Repeat(0.5f, 100).ToArray())));
		PlaybackRequest request = sequence
			? SequencePlaybackRequest.Create(document, root)
			: PatternPlaybackRequest.Create(document, pattern, repeat: false);
		IAudioOutputSource source = factory.Create(request);
		using var cleanup = (IDisposable)source;
		var completion = (INaturalPlaybackCompletion)source;
		completion.CanCompleteNaturally.Should().BeTrue();
		float[] first = new float[20];
		source.Render(first.Length, first);
		first[^1].Should().BeApproximately(0.5f, 1e-6f);
		completion.IsPlaybackComplete.Should().BeFalse(
			"the one-row arrangement has ended but the Sample is still sounding");
		float[] tail = new float[128];
		source.Render(tail.Length, tail);
		tail[0].Should().BeApproximately(0.5f, 1e-6f);
		tail[^1].Should().Be(0);
		completion.IsPlaybackComplete.Should().BeTrue();
	}

	[Test]
	public void SilentLiveSourceAndRepeatingPatternNeverNaturallyDetach()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Empty") { RowCount = 1, ChannelCount = 1 });
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(100));
		foreach (var request in new PlaybackRequest[]
		{
			AdHocPlaybackRequest.Create(document, new NoteScheduleBuilder().Freeze()),
			PatternPlaybackRequest.Create(document, id, repeat: true),
		})
		{
			IAudioOutputSource source = factory.Create(request);
			using var cleanup = (IDisposable)source;
			var completion = (INaturalPlaybackCompletion)source;
			float[] output = new float[1200];
			source.Render(output.Length, output);
			output.Should().OnlyContain(x => x == 0);
			completion.CanCompleteNaturally.Should().BeFalse();
			completion.IsPlaybackComplete.Should().BeFalse();
		}
	}

	[Test]
	public void TimedColdBurstRendersBetweenBatchesAtExactFramesAcrossBlocks()
	{
		SongDocument document = new();
		ObjectId first = document.AllocateObjectId(), second = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(first, "First",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0)));
		document.Add(new FmSynthDefinition(second, "Second",
			new FmSynthGraph([new FmConstantNode(0, 0.5)], 0)));
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(1000));
		var request = AdHocPlaybackRequest.Create(document, new NoteScheduleBuilder().Freeze());
		IAudioOutputSource timed = factory.Create(request), reference = factory.Create(request);
		using var timedCleanup = (IDisposable)timed;
		using var referenceCleanup = (IDisposable)reference;
		var input = (ITimedLiveAudioOutputSource)timed;
		var immediate = (ILiveAudioOutputSource)reference;
		ChannelTarget target = ChannelTarget.Physical(0);
		ObjectId[] ids = [first, second, first, second];
		int[] frames = [0, 72, 80, 115];
		NoteCommand[] Commands(ObjectId id) =>
			[new NoteOffCommand(), new NoteCutCommand(), new StartNoteCommand(id)];
		long origin = Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency;
		for (int i = 0; i < ids.Length; i++)
			input.EnqueueTimedLiveEvent(target, Commands(ids[i]),
				new LiveEventTiming(origin + frames[i] * Stopwatch.Frequency / 1000, default));

		float[] actual = new float[160], expected = new float[160];
		// Unequal blocks cross multiple scheduled deadlines.
		for (int at = 0; at < actual.Length;)
		{
			int count = Math.Min(37, actual.Length - at);
			timed.Render(count, actual.AsSpan(at, count));
			at += count;
		}
		for (int i = 0; i < ids.Length; i++)
		{
			immediate.EnqueueLiveEvent(target, Commands(ids[i]));
			int end = i + 1 < ids.Length ? frames[i + 1] : expected.Length;
			reference.Render(end - frames[i], expected.AsSpan(frames[i], end - frames[i]));
		}
		actual.Should().Equal(expected);
		actual[30].Should().BeApproximately(0.25f, 1e-6f);
		actual[77].Should().BeApproximately(0.5f, 1e-6f);
		actual[100].Should().BeApproximately(0.25f, 1e-6f);
		actual[150].Should().BeApproximately(0.5f, 1e-6f);
	}

	[TestCase(1)]
	[TestCase(37)]
	[TestCase(200)]
	public void TimedExternalPitchAppliesAtExactProducerDeadlines(int block)
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(id, "Oscillator",
			new FmSynthGraph([new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 13)], 0)));
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(1000));
		var request = AdHocPlaybackRequest.Create(document, new NoteScheduleBuilder().Freeze(),
			reserveSynthMultiHeadroom: true);
		var output = factory.Create(request);
		using var cleanup = (IDisposable)output;
		var input = (ITimedLiveAudioOutputSource)output;
		var token = new PreviewPitchControl();
		var target = ChannelTarget.Virtual(17);
		long origin = Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency;
		LiveEventTiming Timing(int frame) => new(origin + frame * Stopwatch.Frequency / 1000, default);
		input.EnqueueTimedLiveEvent(target, [new StartDirectPreviewCommand(id, 1.25, new(token, 1.5))], Timing(0));
		input.EnqueueTimedLiveEvent(target, [new SetExternalPreviewPitchCommand(token, 2)], Timing(20));
		input.EnqueueTimedLiveEvent(target, [new SetExternalPreviewPitchCommand(token, 0.75)], Timing(20));
		input.EnqueueTimedLiveEvent(target, [new SetExternalPreviewPitchCommand(token, 1)], Timing(70));
		float[] pcm = new float[120];
		for (int at = 0; at < pcm.Length;)
		{
			int count = Math.Min(block, pcm.Length - at);
			output.Render(count, pcm.AsSpan(at, count));
			at += count;
		}
		double phase = 0;
		for (int i = 0; i < pcm.Length; i++)
		{
			Assert.That(pcm[i], Is.EqualTo(Math.Sin(2 * Math.PI * phase)).Within(2e-6));
			double factor = i < 20 ? 1.5 : i < 70 ? 0.75 : 1;
			phase = (phase + 13 * 1.25 * factor / 1000) % 1;
		}
		using CancellationTokenSource cancelled = new();
		cancelled.Cancel();
		input.EnqueueTimedLiveEvent(target, [new SetExternalPreviewPitchCommand(token, 4)],
			new LiveEventTiming(origin, cancelled.Token));
		float[] stillNeutral = new float[4];
		output.Render(4, stillNeutral);
		for (int i = 0; i < stillNeutral.Length; i++)
		{
			Assert.That(stillNeutral[i], Is.EqualTo(Math.Sin(2 * Math.PI * phase)).Within(2e-6));
			phase = (phase + 13 * 1.25 / 1000) % 1;
		}
		input.EnqueueLiveEvent(target, [new NoteCutCommand()]);
		input.EnqueueLiveEvent(target, [new SetExternalPreviewPitchCommand(token, 4)]);
		float[] tail = new float[64];
		output.Render(tail.Length, tail);
		Assert.That(tail[^1], Is.Zero);
		Assert.That(((Heresy.Render.Playback.IPlaybackCollectionDiagnostics)output)
			.GetCollectionCounts().TargetedVirtualChannels, Is.Zero);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ExternalRetuneOnProductionPcmOwnerDoesNotAllocate(bool twoVoices)
	{
		const int rate = 48000, frames = 16, warmup = 512, updates = 8192;
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(id, "Oscillator",
			new FmSynthGraph([new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 317)], 0)));
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(rate));
		var output = factory.Create(AdHocPlaybackRequest.Create(document,
			new NoteScheduleBuilder().Freeze(), reserveSynthMultiHeadroom: true));
		using var cleanup = (IDisposable)output;
		var input = (ILiveAudioOutputSource)output;
		var a = new PreviewPitchControl();
		var b = new PreviewPitchControl();
		var first = ChannelTarget.Virtual(101);
		var second = ChannelTarget.Virtual(102);
		input.EnqueueLiveEvent(first, [new StartDirectPreviewCommand(id, 1, new(a, 1))]);
		if (twoVoices)
		{
			var definition = new SampleDefinition(document.AllocateObjectId(), "Loop",
				new ExternalAssetReference("synthetic.wav"))
			{ Loop = new SampleLoop(SampleLoopMode.Forward, 0, 64) };
			float[] samplePcm = Enumerable.Range(0, 64).Select(i => i / 128f).ToArray();
			var sample = new SampleSound(definition, new MemorySampleData(rate, 1, samplePcm));
			input.EnqueueLiveEvent(second, [new StartSamplePreviewCommand(sample, 1) { InitialPitch = new(b, 1) }]);
		}
		float[] pcm = new float[frames];
		long allocated = 0;
		double phase = 0, samplePosition = 0, maxError = 0;
		// Caller-thread queue construction intentionally occurs outside the
		// measurement; Render is the production live action/PCM owner.
		for (int i = 0; i < warmup + updates; i++)
		{
			double factor = 0.75 + (i % 17) / 16.0;
			double other = 1.5 - (i % 11) / 16.0;
			input.EnqueueLiveEvent(first, [new SetExternalPreviewPitchCommand(a, factor)]);
			if (twoVoices)
				input.EnqueueLiveEvent(second, [new SetExternalPreviewPitchCommand(b, other)]);
			long before = GC.GetAllocatedBytesForCurrentThread();
			output.Render(frames, pcm);
			long delta = GC.GetAllocatedBytesForCurrentThread() - before;
			if (i >= warmup) allocated += delta;
			for (int j = 0; j < frames; j++)
			{
				double expected = Math.Sin(phase * 2 * Math.PI);
				if (twoVoices)
				{
					double mapped = samplePosition % 64;
					int floor = (int)mapped;
					double p = mapped - floor;
					expected += (floor * (1 - p) + ((floor + 1) % 64) * p) / 128;
					samplePosition += other;
				}
				maxError = Math.Max(maxError, Math.Abs(expected - pcm[j]));
				phase = (phase + 317 * factor / rate) % 1;
			}
		}
		int voices = twoVoices ? 2 : 1;
		TestContext.Progress.WriteLine($"External preview: voices={voices}, block={frames}, " +
			$"measured frames={updates * frames}, updates={updates * voices}, PCM owner bytes={allocated}, max error={maxError:R}");
		Assert.That(maxError, Is.LessThan(3e-6), "every retune must actually change the predicted PCM");
		Assert.That(allocated, Is.Zero);
		Assert.That(((Heresy.Render.Playback.IPlaybackCollectionDiagnostics)output).GetCollectionCounts().TargetedVirtualChannels,
			Is.EqualTo(voices));
	}

	[Test]
	public void UntimedCancellableEventsRetainImmediateBatchSemantics()
	{
		SongDocument document = new();
		ObjectId synth = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(synth, "Immediate",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0)));
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(1000));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		using var cleanup = (IDisposable)output;
		var input = (ITimedLiveAudioOutputSource)output;
		long origin = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
		input.EnqueueTimedLiveEvent(ChannelTarget.Virtual(1), [new StartNoteCommand(synth)],
			new LiveEventTiming(origin, default, PreserveSpacing: false));
		input.EnqueueTimedLiveEvent(ChannelTarget.Virtual(2), [new StartNoteCommand(synth)],
			new LiveEventTiming(origin + Stopwatch.Frequency / 10, default, PreserveSpacing: false));
		float[] actual = new float[10];
		output.Render(actual.Length, actual);
		actual.Should().OnlyContain(x => Math.Abs(x - 0.5f) < 1e-6f);
	}

	[Test]
	public void CancelledTimedPendingNoteDoesNotStartEvenAfterItsDeadline()
	{
		SongDocument document = new();
		ObjectId synth = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(synth, "Pending",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0)));
		var factory = new PlaybackRequestAudioSourceFactory(MonoConfiguration(1000));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		using var cleanup = (IDisposable)output;
		using var cancelled = new CancellationTokenSource();
		var input = (ITimedLiveAudioOutputSource)output;
		long origin = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
		input.EnqueueTimedLiveEvent(ChannelTarget.Virtual(1), [new NoteCutCommand()],
			new LiveEventTiming(origin, cancelled.Token));
		input.EnqueueTimedLiveEvent(ChannelTarget.Virtual(2), [new StartNoteCommand(synth)],
			new LiveEventTiming(origin + Stopwatch.Frequency / 10, cancelled.Token));
		float[] before = new float[10], after = new float[200];
		output.Render(before.Length, before);
		cancelled.Cancel();
		output.Render(after.Length, after);
		before.Should().OnlyContain(x => x == 0);
		after.Should().OnlyContain(x => x == 0);
		((ILiveAudioOutputSource)output).EnqueueLiveEvent(ChannelTarget.Virtual(3),
			[new StartNoteCommand(synth)]);
		float[] fresh = new float[4];
		output.Render(fresh.Length, fresh);
		fresh.Should().OnlyContain(x => Math.Abs(x - 0.25f) < 1e-6f);
	}

	[Test]
	public void LiveFrameClockReanchorsFreshInputAfterColdCohortAndPreservesLateDeliverySpacing()
	{
		long second = Stopwatch.Frequency;
		var clock = new LiveEventFrameClock();
		clock.Schedule(0, 2 * second, 0, 1000).Should().Be(0);
		clock.Schedule(second / 10, 3 * second, 0, 1000).Should().Be(100);
		// The third old input reaches the producer late, after its deadline.
		clock.Schedule(second / 5, 3 * second, 250, 1000).Should().Be(250);
		clock.Schedule(3 * second / 10, 3 * second, 250, 1000).Should().Be(350);
		// Fresh input must not inherit a two-second preparation offset.
		clock.Schedule(3 * second, 3 * second, 400, 1000).Should().Be(400);
		clock.Schedule(4 * second, 4 * second, 410, 1000).Should().Be(410);
		clock.Reset();
		clock.Schedule(5 * second, 5 * second, 411, 1000).Should().Be(411);
	}

	[Test]
	public void PublishedSynthRevisionChangesFutureNotesWithoutRestartingExistingVoices()
	{
		SongDocument document = new();
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Live",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0));
		document.Add(synth);

		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(100));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		try
		{
			ILiveAudioOutputSource notes = (ILiveAudioOutputSource)output;
			ILiveSynthSourceRevisionOutput revisions =
				(ILiveSynthSourceRevisionOutput)output;

			notes.EnqueueLiveEvent(ChannelTarget.Virtual(10),
				[new StartNoteCommand(synthId)]);
			float[] before = new float[1];
			output.Render(1, before);
			before[0].Should().BeApproximately(0.25f, 1e-6f);

			synth.Graph = new FmSynthGraph(
				[new FmConstantNode(0, 0.5)], 0);
			document.MarkChanged(affectsAudio: true);
			revisions.EnqueueLiveSynthSource(synthId,
				factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			notes.EnqueueLiveEvent(ChannelTarget.Virtual(11),
				[new StartNoteCommand(synthId)]);
			float[] together = new float[1];
			output.Render(1, together);
			together[0].Should().BeApproximately(0.75f, 1e-6f,
				"the first voice is still on 0.25 and the second starts on 0.5");

			// Even a structural graph change can be used by the next NoteOn,
			// while the old two generations continue their original sounds.
			synth.Graph = new FmSynthGraph(
				[new FmConstantNode(0, 0.125),
				 new FmConstantNode(1, 0)], 0);
			document.MarkChanged(affectsAudio: true);
			revisions.EnqueueLiveSynthSource(synthId,
				factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			notes.EnqueueLiveEvent(ChannelTarget.Virtual(12),
				[new StartNoteCommand(synthId)]);
			float[] threeGenerations = new float[1];
			output.Render(1, threeGenerations);
			threeGenerations[0].Should().BeApproximately(0.875f, 1e-6f,
				"running voices must not be reconstructed when publishing a newer graph");

			notes.EnqueueLiveEvent(ChannelTarget.Virtual(11),
				[new NoteCutCommand()]);
			// Note Cut intentionally carries a short anti-click residue:
			// first frame must retain the waveform, then only the older
			// generation (0.25) and third generation (0.125) remain.
			float[] afterCut = new float[8];
			output.Render(afterCut.Length, afterCut);
			afterCut[0].Should().BeApproximately(0.875f, 1e-6f,
				"the anti-click tail preserves the cut voice's last sample");
			afterCut[^1].Should().BeApproximately(0.375f, 1e-6f,
				"retired newer voices must not alter older generations");
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void CommittedSynthEditsAdoptHeldVoicesWithoutNewNotesAndIsolateStructuralGenerations()
	{
		SongDocument document = new();
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Live",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(100));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		try
		{
			ILiveAudioOutputSource notes = (ILiveAudioOutputSource)output;
			ILiveSynthSourceRevisionOutput edits =
				(ILiveSynthSourceRevisionOutput)output;
			void Commit(FmSynthGraph graph)
			{
				synth.Graph = graph;
				document.MarkChanged(affectsAudio: true);
				edits.EnqueueLiveSynthParameters(synthId,
					factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(document), synthId));
			}
			float Next()
			{
				float[] pcm = new float[1];
				output.Render(1, pcm);
				return pcm[0];
			}

			notes.EnqueueLiveEvent(ChannelTarget.Virtual(10),
				[new StartNoteCommand(synthId)]);
			notes.EnqueueLiveEvent(ChannelTarget.Virtual(11),
				[new StartNoteCommand(synthId)]);
			Next().Should().BeApproximately(0.5f, 1e-6f);

			Commit(new FmSynthGraph([new FmConstantNode(0, 0.375)], 0));
			Next().Should().BeApproximately(0.75f, 1e-6f,
				"both existing voices adopt the edited scalar without NoteOn");

			Commit(new FmSynthGraph([
				new FmConstantNode(0, 0.125),
				new FmConstantNode(1, 0)], 0));
			Next().Should().BeApproximately(0.75f, 1e-6f,
				"even an unreachable node addition changes graph generation");

			notes.EnqueueLiveEvent(ChannelTarget.Virtual(12),
				[new StartNoteCommand(synthId)]);
			Next().Should().BeApproximately(0.875f, 1e-6f);

			Commit(new FmSynthGraph([
				new FmConstantNode(0, 0.2),
				new FmConstantNode(1, 0)], 0));
			Next().Should().BeApproximately(0.875f, 1e-6f,
				"a live audible scalar edit begins continuously from the last"
				+ " output, without modifying older graph generations");
			float[] scalarTransition = new float[64];
			output.Render(scalarTransition.Length, scalarTransition);
			for (int frame = 0; frame < scalarTransition.Length; frame++)
			{
				double t = Math.Min(1.0, (double)(frame + 1) / 10.0);
				double weight = t * t * (3.0 - 2.0 * t);
				double expected = 0.75 + 0.125 * (1.0 - weight)
					+ 0.2 * weight;
				scalarTransition[frame].Should().BeApproximately(
					(float)expected, 1e-6f,
					"only the newest compatible generation glides to its"
					+ " edited Constant; earlier structural generations stay frozen");
			}
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void CurrentMultiNoteAfterStructuralPublicationReceivesSubsequentMultiRevision()
	{
		// C6-C: make the real production FIFO/resolver own two oscillator-only
		// notes, structurally replace the output with a Multi, start a fresh
		// note, and then commit a compatible Multi field on THAT new note.
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthDefinition synth = new(id, "Post structural Multi",
			new FmSynthGraph([new FmConstantNode(0, 0.1)], 0));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(1000));
		IAudioOutputSource output = factory.Create(
			AdHocPlaybackRequest.Create(document, new NoteScheduleBuilder().Freeze(),
				reserveSynthMultiHeadroom: true));
		try
		{
			ILiveAudioOutputSource notes = (ILiveAudioOutputSource)output;
			ILiveSynthSourceRevisionOutput edits =
				(ILiveSynthSourceRevisionOutput)output;
			notes.EnqueueLiveEvent(ChannelTarget.Virtual(61),
				[new StartNoteCommand(id)]);
			notes.EnqueueLiveEvent(ChannelTarget.Virtual(62),
				[new StartNoteCommand(id)]);
			float[] before = new float[64];
			output.Render(before.Length, before);
			before.Should().OnlyContain(x => Math.Abs(x - 0.2f) < 1e-6f);

			FmSynthGraph Multi(int count) => new([
				new FmConstantNode(0, 0.1),
				new FmMultiNode(1, inputNodeId: 0, voiceCount: count,
					detune: 0, randomizePhase: false, gainCompensation: false),
			], 1);
			synth.Graph = Multi(7);
			document.MarkChanged(affectsAudio: true);
			edits.EnqueueLiveSynthParameters(id,
				factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			notes.EnqueueLiveEvent(ChannelTarget.Virtual(63),
				[new StartNoteCommand(id)]);
			float[] structural = new float[256];
			output.Render(structural.Length, structural);
			structural[^1].Should().BeApproximately(0.9f, 2e-5f,
				"the two old 0.1 notes must keep playing and the new Multi is 7 x 0.1");

			synth.Graph = Multi(3);
			document.MarkChanged(affectsAudio: true);
			edits.EnqueueLiveSynthParameters(id,
				factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			float[] revised = new float[512];
			output.Render(revised.Length, revised);
			revised[^1].Should().BeApproximately(0.5f, 2e-4f,
				"later Multi count change must update the fresh 7-to-3 voice,"
				+ " never the two frozen oscillator-only notes");

			synth.Graph = new FmSynthGraph([
				new FmConstantNode(0, 0.2),
				new FmMultiNode(1, inputNodeId: 0, voiceCount: 3,
					detune: 0, randomizePhase: false, gainCompensation: false),
			], 1);
			document.MarkChanged(affectsAudio: true);
			edits.EnqueueLiveSynthParameters(id,
				factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			float[] scalar = new float[512];
			output.Render(scalar.Length, scalar);
			scalar[^1].Should().BeApproximately(0.8f, 2e-4f,
				"the same current Multi note must still accept upstream edits,"
				+ " while older structural voices retain the old oscillator");
			// A growth beyond the initial seven-constituent plus reserved
			// headroom must be prepared off PCM, then *the newer note only*
			// adopts it despite two definitively older structural voices.
			synth.Graph = new FmSynthGraph([
				new FmConstantNode(0, 0.2),
				new FmMultiNode(1, inputNodeId: 0, voiceCount: 12,
					detune: 0, randomizePhase: false, gainCompensation: false),
			], 1);
			document.MarkChanged(affectsAudio: true);
			edits.EnqueueLiveSynthParameters(id,
				factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			float[] pendingPcm = new float[16];
			output.Render(pendingPcm.Length, pendingPcm);
			using FirPreparationScheduler scheduler = new();
			IFirPreparationAudioSource work = (IFirPreparationAudioSource)output;
			work.QueuePendingFirControls(scheduler);
			SpinWait.SpinUntil(
				() => scheduler.CompletedMultiExpansionCount >= 1
					|| scheduler.Fault is not null,
				TimeSpan.FromSeconds(5)).Should().BeTrue(
					"Multi expansion must be prepared outside PCM");
			scheduler.Fault.Should().BeNull();
			work.AdoptPreparedFirControls();
			float[] grown = new float[512];
			output.Render(grown.Length, grown);
			grown[^1].Should().BeApproximately(2.6f, 2e-3f,
				"one newer 12-child Multi (2.4) must coexist with"
				+ " two unmodified old notes (0.2)");

		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void LiveOscillatorRangeEditPreservesTheExistingVoicePhase()
	{
		SongDocument document = new();
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Oscillator",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100.0)], 0));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		IAudioOutputSource edited = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		try
		{
			((ILiveAudioOutputSource)control).EnqueueLiveEvent(
				ChannelTarget.Virtual(10), [new StartNoteCommand(synthId)]);
			((ILiveAudioOutputSource)edited).EnqueueLiveEvent(
				ChannelTarget.Virtual(10), [new StartNoteCommand(synthId)]);
			float[] firstControl = new float[7];
			float[] firstEdited = new float[7];
			control.Render(7, firstControl);
			edited.Render(7, firstEdited);
			firstEdited.Should().Equal(firstControl);

			synth.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100.0,
					minimum: -2.0, maximum: 2.0)], 0);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] continuedControl = new float[13];
			float[] continuedEdited = new float[13];
			control.Render(13, continuedControl);
			edited.Render(13, continuedEdited);
			for (int i = 0; i < continuedControl.Length; i++)
				continuedEdited[i].Should().BeApproximately(
					continuedControl[i] * 2.0f, 1e-5f,
					"amplitude changes while the original phase continues");
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}


	[Test]
	public void CommittedEnvelopeEditsAndReferenceChangesReachAlreadyPlayingNotes()
	{
		SongDocument document = new();
		ObjectId envelopeId = document.AllocateObjectId();
		NodeEnvelopeDefinition envelope = QuarterEnvelope(envelopeId);
		document.Add(envelope);
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Envelope",
			new FmSynthGraph([new FmEnvelopeNode(0, envelopeId)], 0));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(1000));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		try
		{
			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(80), [new StartNoteCommand(synthId)]);
			float[] pcm = new float[1];
			output.Render(1, pcm);
			pcm[0].Should().BeApproximately(0.25f, 1e-6f);

			// A shared curve edit commits without replacing the FM graph.
			envelope.ReplaceCurve([new EnvelopeNode(TimeSpan.Zero, 0.75)],
				0, 0, EnvelopeSustainLoopMode.Forward);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			output.Render(1, pcm);
			pcm[0].Should().BeApproximately(0.75f, 1e-6f,
				"the held note must evaluate the revised shared curve");

			ObjectId otherId = document.AllocateObjectId();
			NodeEnvelopeDefinition other = new(otherId, "Other");
			other.ReplaceCurve([new EnvelopeNode(TimeSpan.Zero, 0.5)],
				0, 0, EnvelopeSustainLoopMode.Forward);
			document.Add(other);
			synth.Graph = new FmSynthGraph([new FmEnvelopeNode(0, otherId)], 0);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] envelopeTransition = new float[101];
			output.Render(envelopeTransition.Length, envelopeTransition);
			for (int frame = 0; frame < envelopeTransition.Length; frame++)
			{
				double t = Math.Min(1.0, frame / 100.0);
				double weight = t * t * (3.0 - 2.0 * t);
				float expected = (float)(0.75 * (1.0 - weight) + 0.5 * weight);
				envelopeTransition[frame].Should().BeApproximately(expected, 1e-6f,
					"switching the audible shared Envelope retains the original"
					+ " note clock and joins the revised curve in 100 ms");
			}
			envelopeTransition[^1].Should().BeApproximately(0.5f, 1e-6f,
				"the same ongoing voice fully reaches the new Envelope reference");
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void LiveMultiGainAndNestedOscillatorEditsPreserveConstituentPhases()
	{
		SongDocument document = new();
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Multi", new FmSynthGraph([
			new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100.0),
			new FmMultiNode(1, inputNodeId: 0, detune: 0,
				voiceCount: 2, randomizePhase: false,
				gainCompensation: true)], 1));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		IAudioOutputSource edited = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { control, edited })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(40), [new StartNoteCommand(synthId)]);
			float[] firstControl = new float[7];
			float[] firstEdited = new float[7];
			control.Render(7, firstControl);
			edited.Render(7, firstEdited);
			firstEdited.Should().Equal(firstControl);

			synth.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100.0,
					minimum: -2.0, maximum: 2.0),
				new FmMultiNode(1, inputNodeId: 0, detune: 0,
					voiceCount: 2, randomizePhase: false,
					gainCompensation: false)], 1);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] continuedControl = new float[100];
			float[] continuedEdited = new float[100];
			control.Render(100, continuedControl);
			edited.Render(100, continuedEdited);
			for (int i = 0; i < continuedControl.Length; i++)
			{
				// The oscillator's expanded range applies immediately,
				// but disabling Multi gain compensation now crossfades
				// each constituent from 1/2 gain to 1 over 100 ms.
				// All oscillator phases must remain continuous throughout.
				double t = Math.Min(1.0, (double)i / 100);
				double smooth = t * t * (3.0 - 2.0 * t);
				float gain = (float)(2.0 + 2.0 * smooth);
				continuedEdited[i].Should().BeApproximately(
					continuedControl[i] * gain, 1e-5f,
					"all existing constituents preserve phase during smoothed gain compensation edits");
			}
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void OnlyExplicitAuditionPreparesDormantMultiCapacityForHeldNotes()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthGraph Graph(int count) => new([
			new FmConstantNode(0, 0.25),
			new FmMultiNode(1, inputNodeId: 0, detune: 0,
				voiceCount: count, randomizePhase: false,
				gainCompensation: false)], 1);
		FmSynthDefinition synth = new(id, "Multi", Graph(2));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule schedule = new NoteScheduleBuilder().Freeze();
		AdHocPlaybackRequest ordinaryRequest =
			AdHocPlaybackRequest.Create(document, schedule);
		AdHocPlaybackRequest liveRequest = AdHocPlaybackRequest.Create(
			document, schedule, reserveSynthMultiHeadroom: true);
		ordinaryRequest.ReserveSynthMultiHeadroom.Should().BeFalse();
		liveRequest.ReserveSynthMultiHeadroom.Should().BeTrue();

		IAudioOutputSource ordinary = factory.Create(ordinaryRequest);
		IAudioOutputSource live = factory.Create(liveRequest);
		try
		{
			foreach (IAudioOutputSource output in new[] { ordinary, live })
			{
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(53), [new StartNoteCommand(id)]);
				float[] initial = new float[90];
				output.Render(initial.Length, initial);
				initial.Should().OnlyContain(x => Math.Abs(x - 0.5f) < 1e-6f);
			}
			synth.Graph = Graph(4);
			document.MarkChanged(affectsAudio: true);
			var revision = factory.PrepareLiveSynthSource(
				SongDocumentSnapshot.Create(document), id);
			foreach (IAudioOutputSource output in new[] { ordinary, live })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					id, revision);

			float[] ordinaryPcm = new float[120];
			float[] livePcm = new float[120];
			ordinary.Render(ordinaryPcm.Length, ordinaryPcm);
			live.Render(livePcm.Length, livePcm);
			ordinaryPcm.Should().OnlyContain(x => Math.Abs(x - 0.5f) < 1e-6f,
				"ordinary playback must not prepare dormant Multi constituents");
			livePcm[0].Should().BeApproximately(0.5f, 1e-6f);
			double t = 100.0 / 4800.0;
			double w = t * t * (3.0 - 2.0 * t);
			livePcm[100].Should().BeApproximately(
				(float)(0.5 + 0.5 * w), 2e-6f,
				"explicitly live-editable audition starts the prepared"
				+ " children on the 100 ms clock without an onset jump");
		}
		finally
		{
			(ordinary as IDisposable)?.Dispose();
			(live as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void CuttingHeldNoteCancelsQueuedMultiExpansionBeforeWorkerAllocation()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthGraph Graph(int count) => new([
			new FmConstantNode(0, 0.015625),
			new FmMultiNode(1, 0, voiceCount: count, detune: 0,
				randomizePhase: false, gainCompensation: false)], 1);
		FmSynthDefinition synth = new(id, "Cut expansion", Graph(2));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(48000));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze(),
			reserveSynthMultiHeadroom: true));
		using ManualResetEventSlim workerEntered = new(false);
		using ManualResetEventSlim workerRelease = new(false);
		using FirPreparationScheduler worker = new();
		worker.BeforePrepareWorkItem = () =>
		{
			workerEntered.Set();
			workerRelease.Wait(TimeSpan.FromSeconds(10));
		};
		try
		{
			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(132), [new StartNoteCommand(id)]);
			output.Render(80, new float[80]);
			synth.Graph = Graph(120);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				id, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			output.Render(1, new float[1]);
			((IFirPreparationAudioSource)output).QueuePendingFirControls(worker);
			Assert.That(workerEntered.Wait(TimeSpan.FromSeconds(5)), Is.True,
				"the Multi worker must be queued before the voice is cut");

			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(132), [new NoteCutCommand()]);
			output.Render(1, new float[1]);
		}
		finally
		{
			workerRelease.Set();
		}
		try
		{
			Assert.That(SpinWait.SpinUntil(() =>
				worker.CancelledMultiExpansionCount >= 1,
				TimeSpan.FromSeconds(5)), Is.True);
			worker.PreparedMultiConstituentCount.Should().Be(0,
				"retiring the active channel must invalidate the queued plan");
			worker.Fault.Should().BeNull();
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void PacedCallbacksProfileSustainedMultiExpansionWithoutHardwareDeadlineAssumptions()
	{
		// A one-second mono 48-kHz callback simulation. The scheduling
		// jitter, missed callback deadlines and producer underruns are
		// *observations*, not CI pass/fail performance thresholds.
		const int sampleRate = 48000;
		const int framesPerCallback = 256;
		const int callbackCount = 192;
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthGraph Graph(int count) => new([
			new FmConstantNode(0, 0.01),
			new FmMultiNode(1, 0, voiceCount: count, detune: 0,
				randomizePhase: false, gainCompensation: false)], 1);
		FmSynthDefinition synth = new(id, "Paced callback stress", Graph(2));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(sampleRate));
		IAudioOutputSource raw = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze(),
			reserveSynthMultiHeadroom: true));
		BufferedAudioOutputSource buffered = new(raw,
			capacityFrames: 2048, blockFrames: 256,
			profileProducerRender: true);
		try
		{
			for (uint i = 0; i < 8; i++)
				buffered.EnqueueLiveEvent(ChannelTarget.Virtual(210 + i),
					[new StartNoteCommand(id)]);
			Assert.That(SpinWait.SpinUntil(
				() => buffered.BufferedFrames >= 512
					|| buffered.RenderingFault is not null,
				TimeSpan.FromSeconds(5)), Is.True);
			buffered.RenderingFault.Should().BeNull();
			synth.Graph = Graph(64);
			document.MarkChanged(affectsAudio: true);
			var revision = factory.PrepareLiveSynthSource(
				SongDocumentSnapshot.Create(document), id);
			((ILiveSynthSourceRevisionOutput)raw).EnqueueLiveSynthParameters(
				id, revision);

			long callbackPeriodTicks = (long)Math.Round(
				(double)Stopwatch.Frequency * framesPerCallback / sampleRate);
			long epoch = Stopwatch.GetTimestamp();
			long beforeCpu = Process.GetCurrentProcess().TotalProcessorTime.Ticks;
			long callbackAllocatedBytes = 0;
			bool samplesFinite = true;
			long maxCallbackTicks = 0;
			long maxStartJitterTicks = 0;
			long callbackOverBudget = 0;
			long lateCallbackStarts = 0;
			int minimumBufferedFrames = int.MaxValue;
			float[] pcm = new float[framesPerCallback];
			for (int i = 0; i < callbackCount; i++)
			{
				long due = epoch + i * callbackPeriodTicks;
				long remaining;
				while ((remaining = due - Stopwatch.GetTimestamp()) > 0)
				{
					if (remaining > Stopwatch.Frequency / 500)
						Thread.Sleep(1);
					else
						Thread.SpinWait(64);
				}
				long began = Stopwatch.GetTimestamp();
				long jitter = Math.Max(0, began - due);
				maxStartJitterTicks = Math.Max(maxStartJitterTicks, jitter);
				if (jitter >= callbackPeriodTicks)
					lateCallbackStarts++;
				minimumBufferedFrames = Math.Min(minimumBufferedFrames,
					(int)buffered.BufferedFrames);
				long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
				buffered.Render(framesPerCallback, pcm);
				callbackAllocatedBytes += GC.GetAllocatedBytesForCurrentThread()
					- allocatedBefore;
				long duration = Stopwatch.GetTimestamp() - began;
				maxCallbackTicks = Math.Max(maxCallbackTicks, duration);
				if (duration >= callbackPeriodTicks)
					callbackOverBudget++;
				foreach (float value in pcm)
					if (!float.IsFinite(value))
						samplesFinite = false;
			}
			samplesFinite.Should().BeTrue("audio samples must remain finite");
			callbackAllocatedBytes.Should().Be(0,
				"the device-facing callback must not allocate PCM or DSP objects");
			buffered.ProducerRenderBlockCount.Should().BeGreaterThan(0,
				"opt-in producer timing must observe actual source render blocks");
			long cpuTicks = Process.GetCurrentProcess().TotalProcessorTime.Ticks
				- beforeCpu;
			TestContext.Progress.WriteLine(
				$"Paced Multi: 8 notes, 2->64 children, " +
				$"{callbackCount} callbacks / {framesPerCallback} frames, " +
				$"wall ms={Stopwatch.GetElapsedTime(epoch).TotalMilliseconds:F2}, " +
				$"process CPU ms={TimeSpan.FromTicks(cpuTicks).TotalMilliseconds:F2}, " +
				$"max callback ms={(1000.0 * maxCallbackTicks / Stopwatch.Frequency):F3}, " +
				$"max scheduling jitter ms={(1000.0 * maxStartJitterTicks / Stopwatch.Frequency):F3}, " +
				$"callbacks over budget={callbackOverBudget}, " +
				$"late callback starts={lateCallbackStarts}, " +
				$"PCM underruns={buffered.UnderrunCount}, " +
				$"minimum buffered frames={minimumBufferedFrames}, " +
				$"callback Render allocated bytes={callbackAllocatedBytes}, " +
				$"prepared expansions={buffered.CompletedMultiExpansions}, " +
				$"producer blocks={buffered.ProducerRenderBlockCount}, " +
				$"produced frames={buffered.ProducerRenderedFrames}, " +
				$"producer render ms={buffered.ProducerRenderElapsedTime.TotalMilliseconds:F3}, " +
				$"peak producer block ms={buffered.PeakProducerRenderBlockTime.TotalMilliseconds:F3}, " +
				$"producer blocks over budget={buffered.ProducerBlocksOverBudget}, " +
				$"worker allocated bytes={buffered.MultiPreparationAllocatedBytes}, " +
				$"worker prep ms={buffered.MultiPreparationElapsedTime.TotalMilliseconds:F3}");
			buffered.RenderingFault.Should().BeNull();
		}
		finally
		{
			buffered.Dispose();
			(raw as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void BufferedLiveMultiBurstReportsWorkerCostsWithoutCallbackUnderruns()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthGraph Graph(int count) => new([
			new FmConstantNode(0, 0.015625),
			new FmMultiNode(1, 0, voiceCount: count, detune: 0,
				randomizePhase: false, gainCompensation: false)], 1);
		FmSynthDefinition synth = new(id, "Buffered stress", Graph(2));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(48000));
		IAudioOutputSource raw = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze(),
			reserveSynthMultiHeadroom: true));
		BufferedAudioOutputSource buffered = new(raw,
			capacityFrames: 512, blockFrames: 64);
		try
		{
			for (uint i = 0; i < 6; i++)
				buffered.EnqueueLiveEvent(ChannelTarget.Virtual(100 + i),
					[new StartNoteCommand(id)]);
			synth.Graph = Graph(64);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)raw).EnqueueLiveSynthParameters(
				id, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));

			TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
			long wallStart = Stopwatch.GetTimestamp();
			float max = 0;
			for (int block = 0; block < 32; block++)
			{
				Assert.That(SpinWait.SpinUntil(() =>
					buffered.BufferedFrames >= 64
						|| buffered.RenderingFault is not null,
					TimeSpan.FromSeconds(5)), Is.True,
					"buffered producer must keep filling while Multi preparation runs");
				buffered.RenderingFault.Should().BeNull();
				float[] pcm = new float[64];
				buffered.Render(64, pcm);
				pcm.Should().OnlyContain(sample => float.IsFinite(sample));
				max = Math.Max(max, pcm.Max());
			}
			buffered.UnderrunCount.Should().Be(0,
				"each controlled callback consumed only already-buffered PCM");
			buffered.RenderingFault.Should().BeNull();
			TimeSpan wall = Stopwatch.GetElapsedTime(wallStart);
			TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
			TestContext.Progress.WriteLine(
				$"Buffered Multi: 6 voices, 2->64 constituents, 2048 callback frames, " +
				$"underruns={buffered.UnderrunCount}, " +
				$"expansions={buffered.CompletedMultiExpansions}, " +
				$"cancelled={buffered.CancelledMultiExpansions}, " +
				$"prepared children={buffered.PreparedMultiConstituents}, " +
				$"peak queue={buffered.PeakPreparationQueueDepth}, " +
				$"allocated bytes={buffered.MultiPreparationAllocatedBytes}, " +
				$"worker elapsed ms={buffered.MultiPreparationElapsedTime.TotalMilliseconds:F2}, " +
				$"wall ms={wall.TotalMilliseconds:F2}, " +
				$"process CPU ms={cpu.TotalMilliseconds:F2}, " +
				$"peak sample={max:F4}");
		}
		finally
		{
			buffered.Dispose();
			(raw as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void HeldMultiExpansionPastAuditionReserveWaitsForOffPcmPreparation()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthGraph Graph(int count) => new([
			new FmConstantNode(0, 0.25),
			new FmMultiNode(1, 0, voiceCount: count, detune: 0,
				randomizePhase: false, gainCompensation: false)], 1);
		FmSynthDefinition synth = new(id, "Expansion", Graph(2));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		IAudioOutputSource output = factory.Create(
			AdHocPlaybackRequest.Create(document,
				new NoteScheduleBuilder().Freeze(),
				reserveSynthMultiHeadroom: true));
		try
		{
			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(60), [new StartNoteCommand(id)]);
			output.Render(90, new float[90]);
			synth.Graph = Graph(9);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				id, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));

			float[] pending = new float[32];
			output.Render(pending.Length, pending);
			pending.Should().OnlyContain(x => Math.Abs(x - 0.5f) < 1e-6f,
				"the submitted edit cannot construct missing child states in PCM");
			using FirPreparationScheduler worker = new();
			((IFirPreparationAudioSource)output).QueuePendingFirControls(worker);
			Assert.That(SpinWait.SpinUntil(() =>
				worker.CompletedPreparationCount >= 1,
				TimeSpan.FromSeconds(5)), Is.True,
				"the non-PCM worker must prepare the three children missing from the reserve");
			((IFirPreparationAudioSource)output).AdoptPreparedFirControls();
			float[] expanded = new float[120];
			output.Render(expanded.Length, expanded);
			expanded[0].Should().BeApproximately(0.5f, 1e-6f);
			double t = 100.0 / 4800.0;
			double w = t * t * (3.0 - 2.0 * t);
			expanded[100].Should().BeApproximately(
				(float)(0.5 + 1.75 * w), 2e-5f,
				"the three worker-prepared children and four reserve"
				+ " children must share the common 100 ms fade");
			worker.Fault.Should().BeNull();
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void CommittedMultiVoiceCountEditFadesNewConstituentsIntoLatchedNote()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		FmSynthGraph Graph(int count) => new([
			new FmConstantNode(0, 0.25),
			new FmMultiNode(1, inputNodeId: 0, detune: 0,
				voiceCount: count, randomizePhase: false,
				gainCompensation: false)], 1);
		FmSynthDefinition synth = new(id, "Live Multi", Graph(2));
		document.Add(synth);

		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(48000));
		IAudioOutputSource output = factory.Create(
			AdHocPlaybackRequest.Create(document,
				new NoteScheduleBuilder().Freeze(),
				reserveSynthMultiHeadroom: true));
		try
		{
			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(52), [new StartNoteCommand(id)]);
			float[] before = new float[90];
			output.Render(before.Length, before);
			before.Should().OnlyContain(x => Math.Abs(x - 0.5f) < 1e-6f);

			synth.Graph = Graph(4);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				id, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			float[] after = new float[150];
			output.Render(after.Length, after);
			after[0].Should().BeApproximately(0.5f, 1e-6f,
				"the existing latched note must not jump in amplitude at publication");
			after[32].Should().BeInRange(0.5f, 1.0f);
			double t = 100.0 / 4800.0;
			double w = t * t * (3.0 - 2.0 * t);
			after[100].Should().BeApproximately(
				(float)(0.5 + 0.5 * w), 2e-6f,
				"both prepared constituents fade in over 100 ms"
				+ " without restarting the original two");

			synth.Graph = Graph(1);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				id, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), id));
			float[] reduced = new float[150];
			output.Render(reduced.Length, reduced);
			reduced[0].Should().BeApproximately(after[^1], 1e-3f,
				"retirement must begin from the currently mixed level");
			reduced[100].Should().BeInRange(0.25f, reduced[0],
				"the newly retired children cannot disappear abruptly");
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void EditedParentOperatorKeepsBoundSourceChildPlaybackPosition()
	{
		SongDocument document = new();
		ObjectId childId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(childId, "Child",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100.0)], 0)));
		ObjectId parentId = document.AllocateObjectId();
		FmSynthDefinition parent = new(parentId, "Parent",
			new FmSynthGraph([
				new FmSoundSourceNode(1, childId, FmMultiNode.NeutralFrequencyHz),
				new FmConstantNode(2, 0.5),
				new FmOperatorNode(3, FmOperatorKind.Multiply, [1, 2])], 3));
		document.Add(parent);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		IAudioOutputSource edited = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { control, edited })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(40), [new StartNoteCommand(parentId)]);
			float[] firstControl = new float[7];
			float[] firstEdited = new float[7];
			control.Render(7, firstControl);
			edited.Render(7, firstEdited);
			firstEdited.Should().Equal(firstControl);

			parent.Graph = new FmSynthGraph([
				new FmSoundSourceNode(1, childId, FmMultiNode.NeutralFrequencyHz),
				new FmConstantNode(2, 1.0),
				new FmOperatorNode(3, FmOperatorKind.Multiply, [1, 2])], 3);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				parentId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), parentId));
			float[] nextControl = new float[13];
			float[] nextEdited = new float[13];
			control.Render(13, nextControl);
			edited.Render(13, nextEdited);
			for (int i = 0; i < nextControl.Length; i++)
				nextEdited[i].Should().BeApproximately(
					nextControl[i] * 2.0f, 1e-5f,
					"the bound Source child continues at its original phase");
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void FilterHistoriesSurviveUpstreamEditsWhenConfigurationIsUnchanged()
	{
		SongDocument document = new();
		ObjectId filterId = document.AllocateObjectId();
		FilterDefinition definition = new(filterId, "Lowpass");
		document.Add(definition);
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Filtered",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440.0),
				new FmFilterNode(1, 0, new FilterInstance(definition))], 1));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		IAudioOutputSource edited = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { control, edited })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(10), [new StartNoteCommand(synthId)]);
			float[] firstControl = new float[70];
			float[] firstEdited = new float[70];
			control.Render(70, firstControl);
			edited.Render(70, firstEdited);
			firstEdited.Should().Equal(firstControl);

			// The changed TailSeconds must not reconstruct IIR state.
			synth.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440.0),
				new FmFilterNode(1, 0, new FilterInstance(definition),
					tailSeconds: 0.1)], 1);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] nextControl = new float[75];
			float[] nextEdited = new float[75];
			control.Render(75, nextControl);
			edited.Render(75, nextEdited);
			for (int i = 0; i < nextControl.Length; i++)
				nextEdited[i].Should().BeApproximately(
					nextControl[i], 1e-6f,
					"Filter state and upstream oscillator phase must remain continuous");
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void LiveSourceFrequencyAndConstantEditsPreserveSamplePosition()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Ramp");
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Source",
			new FmSynthGraph([
				new FmSoundSourceNode(0, sampleId,
					FmMultiNode.NeutralFrequencyHz)], 0));
		document.Add(synth);
		float[] ramp = Enumerable.Range(0, 30)
			.Select(i => i / 20.0f).ToArray();
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(1000),
			new RecordingSampleProvider(new MemorySampleData(
				1000, 1, ramp)));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		try
		{
			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(51), [new StartNoteCommand(synthId)]);
			float[] before = new float[6];
			output.Render(before.Length, before);
			for (int i = 0; i < before.Length; i++)
				before[i].Should().BeApproximately(i / 20.0f, 1e-6f);

			// Double the rate without changing the source's base pitch.
			// Frame 6 must read sample 6, NOT retroactively jump to 12.
			synth.Graph = new FmSynthGraph([
				new FmSoundSourceNode(0, sampleId,
					FmMultiNode.NeutralFrequencyHz * 2)], 0);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] doubled = new float[3];
			output.Render(doubled.Length, doubled);
			doubled[0].Should().BeApproximately(6 / 20.0f, 1e-6f);
			doubled[1].Should().BeApproximately(8 / 20.0f, 1e-6f);
			doubled[2].Should().BeApproximately(10 / 20.0f, 1e-6f);

			// Constant mode ignores the parent pitch multiplier. With
			// a neutral note, the current rate remains 2x; the position
			// must still continue from the same phase.
			synth.Graph = new FmSynthGraph([
				new FmSoundSourceNode(0, sampleId,
					FmMultiNode.NeutralFrequencyHz * 2,
					constant: true)], 0);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] continued = new float[2];
			output.Render(2, continued);
			continued[0].Should().BeApproximately(12 / 20.0f, 1e-6f);
			continued[1].Should().BeApproximately(14 / 20.0f, 1e-6f);
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void LiveSourceConstantToggleRetunesBentNoteWithoutRewindingSample()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Ramp");
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Source",
			new FmSynthGraph([
				new FmSoundSourceNode(0, sampleId,
					FmMultiNode.NeutralFrequencyHz)], 0));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(1000),
			new RecordingSampleProvider(new MemorySampleData(1000, 1,
				Enumerable.Range(0, 30).Select(i => i / 20.0f).ToArray())));
		IAudioOutputSource output = factory.Create(AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze()));
		try
		{
			((ILiveAudioOutputSource)output).EnqueueLiveEvent(
				ChannelTarget.Virtual(52),
				[new StartNoteCommand(synthId, PitchMultiplier: 2.0)]);
			float[] before = new float[3];
			output.Render(3, before);
			before[0].Should().BeApproximately(0, 1e-6f);
			before[1].Should().BeApproximately(2 / 20.0f, 1e-6f);
			before[2].Should().BeApproximately(4 / 20.0f, 1e-6f);

			synth.Graph = new FmSynthGraph([
				new FmSoundSourceNode(0, sampleId,
					FmMultiNode.NeutralFrequencyHz, constant: true)], 0);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] after = new float[3];
			output.Render(3, after);
			after[0].Should().BeApproximately(6 / 20.0f, 1e-6f);
			after[1].Should().BeApproximately(7 / 20.0f, 1e-6f);
			after[2].Should().BeApproximately(8 / 20.0f, 1e-6f);
		}
		finally
		{
			(output as IDisposable)?.Dispose();
		}
	}


	[Test]
	public void AuthoredOnePoleCutoffEditMatchesRealtimeFmRetuneOfSameHeldHistory()
	{
		SongDocument document = new();
		ObjectId filterId = document.AllocateObjectId();
		FilterDefinition filter = new(filterId, "Lowpass");
		filter.SetStageDefaults(1, [new("CutoffHz",
			FilterParameterValue.FromNumber(250))]);
		document.Add(filter);
		ObjectId authoredId = document.AllocateObjectId();
		FmSynthDefinition authored = new(authoredId, "Authored",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440),
				new FmFilterNode(1, 0, new FilterInstance(filter))], 1));
		document.Add(authored);

		ObjectId referenceId = document.AllocateObjectId();
		FmFilterNode connected = new FmFilterNode(1, 0,
			new FilterInstance(filter));
		connected = connected.WithParameterConnection(
			connected.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 2);
		FmSynthDefinition reference = new(referenceId, "Reference",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440),
				connected,
				new FmConstantNode(2, 250)], 1));
		document.Add(reference);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource authoredOutput = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		IAudioOutputSource referenceOutput = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		try
		{
			((ILiveAudioOutputSource)authoredOutput).EnqueueLiveEvent(
				ChannelTarget.Virtual(1), [new StartNoteCommand(authoredId)]);
			((ILiveAudioOutputSource)referenceOutput).EnqueueLiveEvent(
				ChannelTarget.Virtual(1), [new StartNoteCommand(referenceId)]);
			float[] beforeA = new float[140];
			float[] beforeB = new float[140];
			authoredOutput.Render(beforeA.Length, beforeA);
			referenceOutput.Render(beforeB.Length, beforeB);
			for (int i = 0; i < beforeA.Length; i++)
				beforeA[i].Should().BeApproximately(beforeB[i], 1e-5f);

			// Both voices have identical history; the reference changes its
			// connected FM numeric cutoff and uses the existing per-frame
			// atomic realtime retune. The authored edit must match it.
			FilterInstance revision = new(filter);
			revision.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(4000));
			authored.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440),
				new FmFilterNode(1, 0, revision)], 1);
			reference.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440),
				connected, new FmConstantNode(2, 4000)], 1);
			document.MarkChanged(affectsAudio: true);
			foreach ((IAudioOutputSource output, ObjectId id) in
				new[] { (authoredOutput, authoredId),
					(referenceOutput, referenceId) })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					id, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(document), id));
			float[] afterA = new float[5200];
			float[] afterB = new float[5200];
			authoredOutput.Render(afterA.Length, afterA);
			referenceOutput.Render(afterB.Length, afterB);
			for (int i = 4800; i < afterA.Length; i++)
				afterA[i].Should().BeApproximately(afterB[i], 1e-4f,
					"after the 100 ms authored log-cutoff glide completes,"
					+ " both filters must converge to the same coefficients"
					+ " without restarting their IIR histories");
		}
		finally
		{
			(authoredOutput as IDisposable)?.Dispose();
			(referenceOutput as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void CommittedFirCutoffUsesOffThreadPreparedPlanOnTheHeldVoice()
	{
		SongDocument document = new();
		ObjectId filterId = document.AllocateObjectId();
		FilterDefinition definition = new(filterId, "FIR", [
			new FilterStageDefinition(1, "lowpass", FilterKind.FirLowPass,
				[new("CutoffHz", FilterParameterValue.FromNumber(250))])]);
		document.Add(definition);
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "FIR Synth",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 2000,
					constant: true),
				new FmFilterNode(1, 0, new FilterInstance(definition))], 1));
		document.Add(synth);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		IAudioOutputSource unchanged = factory.Create(
			AdHocPlaybackRequest.Create(document, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { edited, unchanged })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(30), [new StartNoteCommand(synthId)]);
			float[] firstA = new float[350];
			float[] firstB = new float[350];
			edited.Render(firstA.Length, firstA);
			unchanged.Render(firstB.Length, firstB);
			firstA.Should().Equal(firstB);

			FilterInstance revised = new(definition);
			revised.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(4000));
			synth.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 2000,
					constant: true),
				new FmFilterNode(1, 0, revised)], 1);
			document.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(document), synthId));
			float[] afterA = new float[550];
			float[] afterB = new float[550];
			edited.Render(afterA.Length, afterA);
			unchanged.Render(afterB.Length, afterB);
			afterA.Should().OnlyContain(sample => float.IsFinite(sample));
			float difference = Enumerable.Range(200, afterA.Length - 200)
				.Max(i => Math.Abs(afterA[i] - afterB[i]));
			difference.Should().BeGreaterThan(0.15f,
				"the prepared FIR cutoff must change the sound of the existing voice");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(unchanged as IDisposable)?.Dispose();
		}
	}


	[Test]
	public void TwoAuthoredFilterStagesAdoptTogetherWithPreservedIirHistories()
	{
		SongDocument song = new();
		ObjectId filterId = song.AllocateObjectId();
		FilterDefinition definition = new(filterId, "Serial", [
			new FilterStageDefinition(1, "first", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(200))]),
			new FilterStageDefinition(2, "second", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(300))])]);
		song.Add(definition);
		ObjectId authoredId = song.AllocateObjectId();
		FmSynthDefinition authored = new(authoredId, "Authored", new FmSynthGraph([
			new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1500),
			new FmFilterNode(1, 0, new FilterInstance(definition))], 1));
		song.Add(authored);

		FmFilterNode controlled = new(1, 0, new FilterInstance(definition));
		controlled = controlled.WithParameterConnection(
			controlled.GetPorts().Single(p => p.StageId == 1
				&& p.ParameterName == "CutoffHz"), 2);
		controlled = controlled.WithParameterConnection(
			controlled.GetPorts().Single(p => p.StageId == 2
				&& p.ParameterName == "CutoffHz"), 3);
		ObjectId controlId = song.AllocateObjectId();
		FmSynthDefinition reference = new(controlId, "FM Reference",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1500),
				controlled,
				new FmConstantNode(2, 200),
				new FmConstantNode(3, 300)], 1));
		song.Add(reference);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			((ILiveAudioOutputSource)edited).EnqueueLiveEvent(ChannelTarget.Virtual(61),
				[new StartNoteCommand(authoredId)]);
			((ILiveAudioOutputSource)control).EnqueueLiveEvent(ChannelTarget.Virtual(61),
				[new StartNoteCommand(controlId)]);
			float[] beforeA = new float[190], beforeB = new float[190];
			edited.Render(beforeA.Length, beforeA);
			control.Render(beforeB.Length, beforeB);
			for (int i = 0; i < beforeA.Length; i++)
				beforeA[i].Should().BeApproximately(beforeB[i], 1e-5f);

			FilterInstance changes = new(definition);
			changes.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(2500));
			changes.SetStageParameter(2, "CutoffHz",
				FilterParameterValue.FromNumber(4500));
			authored.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1500),
				new FmFilterNode(1, 0, changes)], 1);
			reference.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1500),
				controlled, new FmConstantNode(2, 2500),
				new FmConstantNode(3, 4500)], 1);
			song.MarkChanged(affectsAudio: true);
			foreach ((IAudioOutputSource output, ObjectId synth) in
				new[] { (edited, authoredId), (control, controlId) })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					synth, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), synth));
			float[] afterA = new float[5200], afterB = new float[5200];
			edited.Render(afterA.Length, afterA);
			control.Render(afterB.Length, afterB);
			for (int i = 4900; i < afterA.Length; i++)
				afterA[i].Should().BeApproximately(afterB[i], 1e-4f,
					"both authored serial cutoffs must finish their"
					+ " common 100 ms glide while retaining IIR histories");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void NestedMultiConstituentsAtomicallyAdoptTwoFilterProcessors()
	{
		SongDocument song = new();
		ObjectId firstId = song.AllocateObjectId();
		FilterDefinition first = new(firstId, "First", [
			new FilterStageDefinition(1, "first", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(200))])]);
		song.Add(first);
		ObjectId secondId = song.AllocateObjectId();
		FilterDefinition second = new(secondId, "Second", [
			new FilterStageDefinition(1, "second", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(350))])]);
		song.Add(second);
		ObjectId authoredId = song.AllocateObjectId();
		FmMultiNode multi = new(4, inputNodeId: 3, detune: 0,
			voiceCount: 2, randomizePhase: false, gainCompensation: true);
		FmSynthDefinition authored = new(authoredId, "Multi", new FmSynthGraph([
			new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1100),
			new FmFilterNode(2, 0, new FilterInstance(first)),
			new FmFilterNode(3, 2, new FilterInstance(second)),
			multi], 4));
		song.Add(authored);
		FmFilterNode controlledFirst = new(2, 0, new FilterInstance(first));
		controlledFirst = controlledFirst.WithParameterConnection(
			controlledFirst.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 5);
		FmFilterNode controlledSecond = new(3, 2, new FilterInstance(second));
		controlledSecond = controlledSecond.WithParameterConnection(
			controlledSecond.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 6);
		ObjectId controlId = song.AllocateObjectId();
		FmSynthDefinition reference = new(controlId, "Multi Reference",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1100),
				controlledFirst, controlledSecond, multi,
				new FmConstantNode(5, 200), new FmConstantNode(6, 350)], 4));
		song.Add(reference);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			((ILiveAudioOutputSource)edited).EnqueueLiveEvent(ChannelTarget.Virtual(61),
				[new StartNoteCommand(authoredId)]);
			((ILiveAudioOutputSource)control).EnqueueLiveEvent(ChannelTarget.Virtual(61),
				[new StartNoteCommand(controlId)]);
			float[] beforeA = new float[170], beforeB = new float[170];
			edited.Render(beforeA.Length, beforeA);
			control.Render(beforeB.Length, beforeB);
			for (int i = 0; i < beforeA.Length; i++)
				beforeA[i].Should().BeApproximately(beforeB[i], 1e-5f);
			FilterInstance revisedFirst = new(first);
			revisedFirst.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(3200));
			FilterInstance revisedSecond = new(second);
			revisedSecond.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(4500));
			authored.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1100),
				new FmFilterNode(2, 0, revisedFirst),
				new FmFilterNode(3, 2, revisedSecond), multi], 4);
			reference.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1100),
				controlledFirst, controlledSecond, multi,
				new FmConstantNode(5, 3200), new FmConstantNode(6, 4500)], 4);
			song.MarkChanged(affectsAudio: true);
			foreach ((IAudioOutputSource output, ObjectId synth) in
				new[] { (edited, authoredId), (control, controlId) })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					synth, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), synth));
			float[] afterA = new float[5200], afterB = new float[5200];
			edited.Render(afterA.Length, afterA);
			control.Render(afterB.Length, afterB);
			for (int i = 4900; i < afterA.Length; i++)
				afterA[i].Should().BeApproximately(afterB[i], 2e-4f,
					"every Multi constituent must retain both Filter"
					+ " histories through the 100 ms logarithmic glides");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void RejectedSecondFilterUpdateLeavesFirstFilterAndOldVoiceUntouched()
	{
		SongDocument song = new();
		ObjectId firstId = song.AllocateObjectId();
		FilterDefinition first = new(firstId, "First", [
			new FilterStageDefinition(1, "one", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(100))])]);
		song.Add(first);
		ObjectId secondId = song.AllocateObjectId();
		FilterDefinition second = new(secondId, "Second", [
			new FilterStageDefinition(1, "two", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(120))])]);
		song.Add(second);
		ObjectId synthId = song.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Cascade", new FmSynthGraph([
			new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 80),
			new FmFilterNode(1, 0, new FilterInstance(first)),
			new FmFilterNode(2, 1, new FilterInstance(second))], 2));
		song.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource unchanged = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { edited, unchanged })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(70), [new StartNoteCommand(synthId)]);
			float[] beforeA = new float[80], beforeB = new float[80];
			edited.Render(beforeA.Length, beforeA);
			unchanged.Render(beforeB.Length, beforeB);
			beforeA.Should().Equal(beforeB);

			FilterInstance firstChange = new(first);
			firstChange.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(250));
			FilterInstance invalidSecond = new(second);
			// Valid as an authored parameter, but above the 1000-Hz
			// output's Nyquist frequency and therefore not admissible.
			invalidSecond.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(4000));
			synth.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 80),
				new FmFilterNode(1, 0, firstChange),
				new FmFilterNode(2, 1, invalidSecond)], 2);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), synthId));
			float[] afterA = new float[140], afterB = new float[140];
			edited.Render(afterA.Length, afterA);
			unchanged.Render(afterB.Length, afterB);
			afterA.Should().Equal(afterB,
				"a later invalid coefficient must not partially commit an earlier Filter");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(unchanged as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void MixedFirAndIirRevisionAdoptsBothHistoriesAtOneBoundary()
	{
		SongDocument song = new();
		ObjectId firId = song.AllocateObjectId();
		FilterDefinition fir = new(firId, "FIR", [
			new FilterStageDefinition(1, "fir", FilterKind.FirLowPass,
				[new("CutoffHz", FilterParameterValue.FromNumber(250))])]);
		song.Add(fir);
		ObjectId iirId = song.AllocateObjectId();
		FilterDefinition iir = new(iirId, "IIR", [
			new FilterStageDefinition(1, "iir", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(300))])]);
		song.Add(iir);
		ObjectId synthId = song.AllocateObjectId();

		FmSynthGraph Graph(double firCutoff, double iirCutoff)
		{
			FilterInstance firUse = new(fir);
			firUse.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(firCutoff));
			FilterInstance iirUse = new(iir);
			iirUse.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(iirCutoff));
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 3000,
					minimum: -0.2, maximum: 0.2, constant: true),
				new FmFilterNode(1, 0, firUse),
				new FmOscillatorNode(2, FmOscillatorWaveform.Sine, 700,
					minimum: -0.2, maximum: 0.2, constant: true),
				new FmFilterNode(3, 2, iirUse),
				new FmOperatorNode(4, FmOperatorKind.Add, [1, 3])], 4);
		}

		FmSynthDefinition synth = new(synthId, "Mixed", Graph(250, 300));
		song.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource unchanged = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource firOnly = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource iirOnly = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource both = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource[] outputs = [unchanged, firOnly, iirOnly, both];
		try
		{
			foreach (IAudioOutputSource output in outputs)
			{
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(91), [new StartNoteCommand(synthId)]);
				output.Render(350, new float[350]);
			}

			void Publish(IAudioOutputSource output, double firCutoff, double iirCutoff)
			{
				synth.Graph = Graph(firCutoff, iirCutoff);
				song.MarkChanged(affectsAudio: true);
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					synthId, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), synthId));
			}

			Publish(firOnly, 4500, 300);
			Publish(iirOnly, 250, 4000);
			Publish(both, 4500, 4000);
			float[] baseline = new float[5200];
			float[] firOnlyPcm = new float[5200];
			float[] iirOnlyPcm = new float[5200];
			float[] bothPcm = new float[5200];
			unchanged.Render(baseline.Length, baseline);
			firOnly.Render(baseline.Length, firOnlyPcm);
			iirOnly.Render(baseline.Length, iirOnlyPcm);
			both.Render(baseline.Length, bothPcm);

			double firEffect = 0, iirEffect = 0;
			for (int i = 0; i < bothPcm.Length; i++)
			{
				float expected = firOnlyPcm[i] + iirOnlyPcm[i] - baseline[i];
				bothPcm[i].Should().BeApproximately(expected, 1e-4f,
					"both compatible stages must commit together without restarting the note");
				if (i >= 4900)
				{
					firEffect = Math.Max(firEffect,
						Math.Abs(firOnlyPcm[i] - baseline[i]));
					iirEffect = Math.Max(iirEffect,
						Math.Abs(iirOnlyPcm[i] - baseline[i]));
				}
			}
			firEffect.Should().BeGreaterThan(0.03,
				"the prepared FIR revision must affect existing notes");
			iirEffect.Should().BeGreaterThan(0.03,
				"the prepared IIR revision must affect existing notes");
		}
		finally
		{
			foreach (IAudioOutputSource output in outputs)
				(output as IDisposable)?.Dispose();
		}
	}


	[Test]
	public void AuthoredQAndFallbackEditsPreserveActiveFmCutoffAndIirHistory()
	{
		SongDocument song = new();
		ObjectId filterId = song.AllocateObjectId();
		const double initialQ = 0.7071067811865476;
		FilterDefinition definition = new(filterId, "SVF", [
			new FilterStageDefinition(1, "lowpass", FilterKind.SvfLowPass,
				[new("CutoffHz", FilterParameterValue.FromNumber(200)),
				 new("Q", FilterParameterValue.FromNumber(initialQ))])]);
		song.Add(definition);

		FmSynthGraph AuthoredGraph(double fallbackCutoff, double q,
			double modulatedCutoff)
		{
			FilterInstance filter = new(definition);
			filter.SetStageParameters(1, [
				new("CutoffHz", FilterParameterValue.FromNumber(fallbackCutoff)),
				new("Q", FilterParameterValue.FromNumber(q))]);
			FmFilterNode node = new(1, 0, filter);
			node = node.WithParameterConnection(
				node.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 2);
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1900),
				node, new FmConstantNode(2, modulatedCutoff)], 1);
		}

		FmSynthGraph ReferenceGraph(double q, double modulatedCutoff)
		{
			FmFilterNode node = new(1, 0, new FilterInstance(definition));
			node = node.WithParameterConnection(
				node.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 2);
			node = node.WithParameterConnection(
				node.GetPorts().Single(p => p.ParameterName == "Q"), 3);
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1900),
				node, new FmConstantNode(2, modulatedCutoff),
				new FmConstantNode(3, q)], 1);
		}

		ObjectId authoredId = song.AllocateObjectId();
		FmSynthDefinition authored = new(authoredId, "Authored",
			AuthoredGraph(200, initialQ, 1200));
		song.Add(authored);
		ObjectId referenceId = song.AllocateObjectId();
		FmSynthDefinition reference = new(referenceId, "FM Reference",
			ReferenceGraph(initialQ, 1200));
		song.Add(reference);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			((ILiveAudioOutputSource)edited).EnqueueLiveEvent(
				ChannelTarget.Virtual(94), [new StartNoteCommand(authoredId)]);
			((ILiveAudioOutputSource)control).EnqueueLiveEvent(
				ChannelTarget.Virtual(94), [new StartNoteCommand(referenceId)]);

			void Match(int frames, string why)
			{
				float[] a = new float[frames], b = new float[frames];
				edited.Render(frames, a);
				control.Render(frames, b);
				for (int i = 0; i < frames; i++)
					a[i].Should().BeApproximately(b[i], 1e-5f, why);
			}

			void Publish(IAudioOutputSource output, ObjectId id)
				=> ((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					id, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), id));

			Match(180, "the first live FM cutoff must match the authored stage");

			// Q is unconnected on the edited Filter, but CutoffHz is
			// actively driven at 1200 Hz, not its 200-Hz fallback.
			// Reference Q is itself FM-driven to create the same coefficient
			// update without reconstruction or restarting either note.
			authored.Graph = AuthoredGraph(200, 5, 1200);
			reference.Graph = ReferenceGraph(5, 1200);
			song.MarkChanged(affectsAudio: true);
			Publish(edited, authoredId);
			Publish(control, referenceId);
			Match(190, "changing unbound Q must preserve the live FM cutoff and SVF integrators");

			// Changing the authored *bound* cutoff fallback must be silent
			// while FM still drives its effective value.
			authored.Graph = AuthoredGraph(4300, 5, 1200);
			song.MarkChanged(affectsAudio: true);
			Publish(edited, authoredId);
			Match(130, "the bound cutoff fallback must not override live FM");

			// The same route must remain live after the fallback changes:
			// later modulation values still retune the preserved voice.
			authored.Graph = AuthoredGraph(4300, 5, 2700);
			reference.Graph = ReferenceGraph(5, 2700);
			song.MarkChanged(affectsAudio: true);
			Publish(edited, authoredId);
			Publish(control, referenceId);
			Match(230, "subsequent FM changes must retain the new Q and existing DSP history");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void SharedFilterQDefaultEditsApplyAlongsideActiveFmCutoff()
	{
		SongDocument song = new();
		ObjectId filterId = song.AllocateObjectId();
		const double initialQ = 0.7071067811865476;
		FilterDefinition shared = new(filterId, "Shared", [
			new FilterStageDefinition(1, "svf", FilterKind.SvfLowPass,
				[new("CutoffHz", FilterParameterValue.FromNumber(200)),
				 new("Q", FilterParameterValue.FromNumber(initialQ))])]);
		song.Add(shared);
		FmFilterNode linked = new(1, 0, new FilterInstance(shared));
		linked = linked.WithParameterConnection(
			linked.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 2);
		FmFilterNode referenceNode = linked.WithParameterConnection(
			linked.GetPorts().Single(p => p.ParameterName == "Q"), 3);

		ObjectId synthId = song.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Linked",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1600),
				linked, new FmConstantNode(2, 1100)], 1));
		song.Add(synth);
		ObjectId referenceId = song.AllocateObjectId();
		FmSynthDefinition reference = new(referenceId, "FM Reference",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1600),
				referenceNode, new FmConstantNode(2, 1100),
				new FmConstantNode(3, initialQ)], 1));
		song.Add(reference);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			((ILiveAudioOutputSource)edited).EnqueueLiveEvent(
				ChannelTarget.Virtual(92), [new StartNoteCommand(synthId)]);
			((ILiveAudioOutputSource)control).EnqueueLiveEvent(
				ChannelTarget.Virtual(92), [new StartNoteCommand(referenceId)]);
			float[] firstA = new float[160], firstB = new float[160];
			edited.Render(firstA.Length, firstA);
			control.Render(firstB.Length, firstB);
			for (int i = 0; i < firstA.Length; i++)
				firstA[i].Should().BeApproximately(firstB[i], 1e-5f);

			// The Synth graph is unchanged. Its linked Filter definition
			// supplies the new inherited Q, while cutoff stays FM-controlled.
			shared.SetStageDefaults(1, [
				new("Q", FilterParameterValue.FromNumber(4))]);
			reference.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1600),
				referenceNode, new FmConstantNode(2, 1100),
				new FmConstantNode(3, 4)], 1);
			song.MarkChanged(affectsAudio: true);
			foreach ((IAudioOutputSource output, ObjectId id) in
				new[] { (edited, synthId), (control, referenceId) })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					id, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), id));
			float[] nextA = new float[200], nextB = new float[200];
			edited.Render(nextA.Length, nextA);
			control.Render(nextB.Length, nextB);
			for (int i = 0; i < nextA.Length; i++)
				nextA[i].Should().BeApproximately(nextB[i], 1e-5f,
					"linked Q defaults must migrate without resetting FM cutoff or history");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void InvalidUnboundCoefficientWithActiveFmInputRejectsWholeVoice()
	{
		SongDocument song = new();
		ObjectId firstId = song.AllocateObjectId();
		FilterDefinition first = new(firstId, "First", [
			new FilterStageDefinition(1, "first", FilterKind.OnePole,
				[new("CutoffHz", FilterParameterValue.FromNumber(100))])]);
		song.Add(first);
		ObjectId secondId = song.AllocateObjectId();
		FilterDefinition second = new(secondId, "Second", [
			new FilterStageDefinition(1, "second", FilterKind.SvfLowPass,
				[new("CutoffHz", FilterParameterValue.FromNumber(150))])]);
		song.Add(second);
		FmFilterNode controlled = new(2, 1, new FilterInstance(second));
		controlled = controlled.WithParameterConnection(
			controlled.GetPorts().Single(p => p.ParameterName == "Q"), 3);
		ObjectId synthId = song.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Cascade", new FmSynthGraph([
			new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 80),
			new FmFilterNode(1, 0, new FilterInstance(first)),
			controlled, new FmConstantNode(3, 0.7071067811865476)], 2));
		song.Add(synth);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { edited, control })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(95), [new StartNoteCommand(synthId)]);
			float[] beforeA = new float[80], beforeB = new float[80];
			edited.Render(beforeA.Length, beforeA);
			control.Render(beforeB.Length, beforeB);
			beforeA.Should().Equal(beforeB);

			FilterInstance revisedFirst = new(first);
			revisedFirst.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(250));
			FilterInstance invalidSecond = new(second);
			// Valid in authoring, but the output is only 1000 Hz:
			// a 4000-Hz cutoff cannot pass realtime Nyquist preflight.
			invalidSecond.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(4000));
			FmFilterNode revisedBound = controlled.WithConfiguration(invalidSecond);
			synth.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 80),
				new FmFilterNode(1, 0, revisedFirst),
				revisedBound, new FmConstantNode(3, 0.7071067811865476)], 2);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), synthId));
			float[] afterA = new float[180], afterB = new float[180];
			edited.Render(afterA.Length, afterA);
			control.Render(afterB.Length, afterB);
			afterA.Should().Equal(afterB,
				"the later invalid Q-modulated stage must not partially change the first");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void LiveBiquadGainAndSaturatedLadderDriveRetuneBesideFmCutoffs()
	{
		SongDocument song = new();
		ObjectId eqId = song.AllocateObjectId();
		FilterDefinition equalizer = new(eqId, "EQ", [
			new FilterStageDefinition(1, "peak", FilterKind.BiquadPeaking,
				[new("CutoffHz", FilterParameterValue.FromNumber(600)),
				 new("GainDb", FilterParameterValue.FromNumber(0))])]);
		song.Add(equalizer);
		ObjectId ladderId = song.AllocateObjectId();
		FilterDefinition ladder = new(ladderId, "Ladder", [
			new FilterStageDefinition(1, "saturate", FilterKind.LadderSaturated,
				[new("CutoffHz", FilterParameterValue.FromNumber(900)),
				 new("Drive", FilterParameterValue.FromNumber(1))])]);
		song.Add(ladder);

		FmSynthGraph Graph(bool connectGainAndDrive, double gain, double drive)
		{
			FilterInstance eqUse = new(equalizer);
			FilterInstance ladderUse = new(ladder);
			if (!connectGainAndDrive)
			{
				eqUse.SetStageParameter(1, "GainDb",
					FilterParameterValue.FromNumber(gain));
				ladderUse.SetStageParameter(1, "Drive",
					FilterParameterValue.FromNumber(drive));
			}
			FmFilterNode eq = new(1, 0, eqUse);
			eq = eq.WithParameterConnection(
				eq.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 2);
			FmFilterNode saturation = new(3, 1, ladderUse);
			saturation = saturation.WithParameterConnection(
				saturation.GetPorts().Single(p => p.ParameterName == "CutoffHz"), 4);
			if (connectGainAndDrive)
			{
				eq = eq.WithParameterConnection(
					eq.GetPorts().Single(p => p.ParameterName == "GainDb"), 5);
				saturation = saturation.WithParameterConnection(
					saturation.GetPorts().Single(p => p.ParameterName == "Drive"), 6);
			}
			if (connectGainAndDrive)
				return new FmSynthGraph([
					new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1200),
					eq, new FmConstantNode(2, 1700), saturation,
					new FmConstantNode(4, 2500),
					new FmConstantNode(5, gain),
					new FmConstantNode(6, drive)], 3);
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 1200),
				eq, new FmConstantNode(2, 1700), saturation,
				new FmConstantNode(4, 2500)], 3);
		}

		ObjectId authoredId = song.AllocateObjectId();
		FmSynthDefinition authored = new(authoredId, "Authored",
			Graph(false, 0, 1));
		song.Add(authored);
		ObjectId referenceId = song.AllocateObjectId();
		FmSynthDefinition reference = new(referenceId, "FM Controls",
			Graph(true, 0, 1));
		song.Add(reference);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			((ILiveAudioOutputSource)edited).EnqueueLiveEvent(
				ChannelTarget.Virtual(96), [new StartNoteCommand(authoredId)]);
			((ILiveAudioOutputSource)control).EnqueueLiveEvent(
				ChannelTarget.Virtual(96), [new StartNoteCommand(referenceId)]);
			float[] firstA = new float[200], firstB = new float[200];
			edited.Render(firstA.Length, firstA);
			control.Render(firstB.Length, firstB);
			for (int i = 0; i < firstA.Length; i++)
				firstA[i].Should().BeApproximately(firstB[i], 2e-5f);

			authored.Graph = Graph(false, 12, 3);
			reference.Graph = Graph(true, 12, 3);
			song.MarkChanged(affectsAudio: true);
			foreach ((IAudioOutputSource output, ObjectId id) in
				new[] { (edited, authoredId), (control, referenceId) })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					id, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), id));
			float[] nextA = new float[230], nextB = new float[230];
			edited.Render(nextA.Length, nextA);
			control.Render(nextB.Length, nextB);
			for (int i = 0; i < nextA.Length; i++)
				nextA[i].Should().BeApproximately(nextB[i], 2e-5f,
					"GainDb and Drive changes must coexist with two active FM cutoffs");
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void ActiveFmBandPassFirsAdoptPerVoiceAuthoredHighCutoffAfterWorkerPreparation()
	{
		SongDocument song = new();
		ObjectId filterId = song.AllocateObjectId();
		FilterDefinition filter = new(filterId, "BandPass", [
			new FilterStageDefinition(1, "band", FilterKind.FirBandPass, [
				new("LowCutoffHz", FilterParameterValue.FromNumber(350)),
				new("HighCutoffHz", FilterParameterValue.FromNumber(900)),
				new("TapCount", FilterParameterValue.FromNumber(127))])]);
		song.Add(filter);
		ObjectId synthId = song.AllocateObjectId();

		FmSynthGraph Graph(double high)
		{
			FilterInstance configured = new(filter);
			configured.SetStageParameter(1, "HighCutoffHz",
				FilterParameterValue.FromNumber(high));
			FmFilterNode band = new(1, 0, configured);
			band = band.WithParameterConnection(
				band.GetPorts().Single(p => p.ParameterName == "LowCutoffHz"), 2);
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 2100,
					constant: true),
				band, new FmConstantNode(2, 350)], 1);
		}

		FmSynthDefinition synth = new(synthId, "Live FIR", Graph(900));
		song.Add(synth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { edited, control })
			{
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(79), [new StartNoteCommand(synthId)]);
				output.Render(350, new float[350]);
			}

			// Both snapshots must be accepted as compatible, but no new
			// kernel may be designed in this event's PCM callback. The
			// second revision supersedes the first before any worker runs.
			synth.Graph = Graph(3100);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), synthId));
			float[] beforeA = new float[1], beforeB = new float[1];
			edited.Render(1, beforeA);
			control.Render(1, beforeB);
			beforeA.Should().Equal(beforeB,
				"the whole voice must stay on the old FIR until worker preparation");

			synth.Graph = Graph(4500);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				synthId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), synthId));
			edited.Render(1, beforeA);
			control.Render(1, beforeB);
			beforeA.Should().Equal(beforeB,
				"superseding an unprepared revision must not partially migrate");

			using FirPreparationScheduler worker = new();
			((IFirPreparationAudioSource)edited).QueuePendingFirControls(worker);
			Assert.That(SpinWait.SpinUntil(() =>
				worker.CompletedPreparationCount >= 1,
				TimeSpan.FromSeconds(5)), Is.True,
				"an off-PCM worker should prepare this voice's FIR design");
			((IFirPreparationAudioSource)edited).AdoptPreparedFirControls();

			float[] afterA = new float[800], afterB = new float[800];
			edited.Render(afterA.Length, afterA);
			control.Render(afterB.Length, afterB);
			afterA.Should().OnlyContain(sample => float.IsFinite(sample));
			double difference = Enumerable.Range(250, 550)
				.Max(i => Math.Abs(afterA[i] - afterB[i]));
			difference.Should().BeGreaterThan(0.10,
				"the latest HighCutoffHz edit must affect the already-playing note");
			worker.Fault.Should().BeNull();
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(control as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void PreparedPerVoiceFirUsesAcceptedFmValueRatherThanEditedAuthoredFallback()
	{
		SongDocument song = new();
		ObjectId filterId = song.AllocateObjectId();
		FilterDefinition filter = new(filterId, "Band", [
			new FilterStageDefinition(1, "band", FilterKind.FirBandPass, [
				new("LowCutoffHz", FilterParameterValue.FromNumber(700)),
				new("HighCutoffHz", FilterParameterValue.FromNumber(1200)),
				new("TapCount", FilterParameterValue.FromNumber(127))])]);
		song.Add(filter);

		FmSynthGraph Graph(double fallbackLow, double high)
		{
			FilterInstance use = new(filter);
			use.SetStageParameters(1, [
				new("LowCutoffHz", FilterParameterValue.FromNumber(fallbackLow)),
				new("HighCutoffHz", FilterParameterValue.FromNumber(high))]);
			FmFilterNode band = new(1, 4, use);
			band = band.WithParameterConnection(
				band.GetPorts().Single(p => p.ParameterName == "LowCutoffHz"), 2);
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 550,
					minimum: -0.35, maximum: 0.35, constant: true),
				band, new FmConstantNode(2, 700),
				new FmOscillatorNode(3, FmOscillatorWaveform.Sine, 2100,
					minimum: -0.35, maximum: 0.35, constant: true),
				new FmOperatorNode(4, FmOperatorKind.Add, [0, 3])], 1);
		}

		ObjectId editedId = song.AllocateObjectId();
		FmSynthDefinition editedSynth = new(editedId, "Edited",
			Graph(700, 1200));
		song.Add(editedSynth);
		ObjectId referenceId = song.AllocateObjectId();
		FmSynthDefinition referenceSynth = new(referenceId, "Reference",
			Graph(700, 1200));
		song.Add(referenceSynth);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource reference = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach ((IAudioOutputSource output, ObjectId id) in new[] {
				(edited, editedId), (reference, referenceId) })
			{
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(86), [new StartNoteCommand(id)]);
				output.Render(400, new float[400]);
			}
			// Identical original histories, but only the edited branch
			// changes the bound input's *authored fallback* to 250 Hz.
			// Both actual FM signals remain 700 Hz.
			editedSynth.Graph = Graph(250, 4500);
			referenceSynth.Graph = Graph(700, 4500);
			song.MarkChanged(affectsAudio: true);
			foreach ((IAudioOutputSource output, ObjectId id) in new[] {
				(edited, editedId), (reference, referenceId) })
				((ILiveSynthSourceRevisionOutput)output).EnqueueLiveSynthParameters(
					id, factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), id));
			edited.Render(1, new float[1]);
			reference.Render(1, new float[1]);

			using FirPreparationScheduler worker = new();
			((IFirPreparationAudioSource)edited).QueuePendingFirControls(worker);
			((IFirPreparationAudioSource)reference).QueuePendingFirControls(worker);
			Assert.That(SpinWait.SpinUntil(
				() => worker.CompletedPreparationCount >= 2,
				TimeSpan.FromSeconds(5)), Is.True,
				"both active voices require their own off-loop prepared design");
			((IFirPreparationAudioSource)edited).AdoptPreparedFirControls();
			((IFirPreparationAudioSource)reference).AdoptPreparedFirControls();
			float[] actual = new float[650], expected = new float[650];
			edited.Render(actual.Length, actual);
			reference.Render(expected.Length, expected);
			for (int i = 0; i < actual.Length; i++)
				actual[i].Should().BeApproximately(expected[i], 2e-5f,
					"the published kernel must use the voice's 700-Hz FM value, not its edited 250-Hz fallback");
			worker.Fault.Should().BeNull();
		}
		finally
		{
			(edited as IDisposable)?.Dispose();
			(reference as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void BoundFirAndIirEditsRemainWholeVoiceAtomicUntilTheFirWorkerCompletes()
	{
		SongDocument song = new();
		ObjectId firId = song.AllocateObjectId();
		FilterDefinition fir = new(firId, "FIR", [
			new FilterStageDefinition(1, "band", FilterKind.FirBandPass, [
				new("LowCutoffHz", FilterParameterValue.FromNumber(350)),
				new("HighCutoffHz", FilterParameterValue.FromNumber(900)),
				new("TapCount", FilterParameterValue.FromNumber(127))])]);
		song.Add(fir);
		ObjectId iirId = song.AllocateObjectId();
		FilterDefinition iir = new(iirId, "IIR", [
			new FilterStageDefinition(1, "lowpass", FilterKind.OnePole, [
				new("CutoffHz", FilterParameterValue.FromNumber(100))])]);
		song.Add(iir);

		FmSynthGraph Graph(double high, double iirCutoff)
		{
			FilterInstance firUse = new(fir);
			firUse.SetStageParameter(1, "HighCutoffHz",
				FilterParameterValue.FromNumber(high));
			FilterInstance iirUse = new(iir);
			iirUse.SetStageParameter(1, "CutoffHz",
				FilterParameterValue.FromNumber(iirCutoff));
			FmFilterNode bound = new(1, 0, firUse);
			bound = bound.WithParameterConnection(
				bound.GetPorts().Single(p => p.ParameterName == "LowCutoffHz"), 2);
			return new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 2100,
					minimum: -0.35, maximum: 0.35, constant: true),
				bound, new FmConstantNode(2, 350),
				new FmOscillatorNode(3, FmOscillatorWaveform.Sine, 450,
					minimum: -0.35, maximum: 0.35, constant: true),
				new FmFilterNode(4, 3, iirUse),
				new FmOperatorNode(5, FmOperatorKind.Add, [1, 4])], 5);
		}

		ObjectId[] ids = new ObjectId[4];
		FmSynthDefinition[] synths = new FmSynthDefinition[4];
		for (int i = 0; i < synths.Length; i++)
		{
			ids[i] = song.AllocateObjectId();
			synths[i] = new FmSynthDefinition(ids[i], "Branch " + i,
				Graph(900, 100));
			song.Add(synths[i]);
		}
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(48000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource[] outputs = ids.Select(id =>
			factory.Create(AdHocPlaybackRequest.Create(song, empty))).ToArray();
		try
		{
			for (int i = 0; i < outputs.Length; i++)
			{
				((ILiveAudioOutputSource)outputs[i]).EnqueueLiveEvent(
					ChannelTarget.Virtual(99), [new StartNoteCommand(ids[i])]);
				outputs[i].Render(400, new float[400]);
			}
			// 0: baseline; 1: IIR-only; 2: bound-FIR-only;
			// 3: both. The IIR-only branch is prepared now but enqueued
			// only when the FIR worker is ready, so its coefficient change
			// occurs at precisely the same sample as the deferred branch.
			// Otherwise the IIR state histories are legitimately different
			// even when the two trajectories have equal final coefficients.
			synths[1].Graph = Graph(900, 5000);
			synths[2].Graph = Graph(4500, 100);
			synths[3].Graph = Graph(4500, 5000);
			song.MarkChanged(affectsAudio: true);
			for (int i = 2; i < outputs.Length; i++)
				((ILiveSynthSourceRevisionOutput)outputs[i]).EnqueueLiveSynthParameters(
					ids[i], factory.PrepareLiveSynthSource(
						SongDocumentSnapshot.Create(song), ids[i]));

			float[][] before = Enumerable.Range(0, 4)
				.Select(_ => new float[55]).ToArray();
			for (int i = 0; i < outputs.Length; i++)
				outputs[i].Render(55, before[i]);
			before[3].Should().Equal(before[0],
				"the bound FIR must block the entire FIR+IIR revision before preparation");
			before[1].Should().Equal(before[0],
				"the independent IIR reference must retain the old state until the same commit boundary");

			using FirPreparationScheduler worker = new();
			((IFirPreparationAudioSource)outputs[2]).QueuePendingFirControls(worker);
			((IFirPreparationAudioSource)outputs[3]).QueuePendingFirControls(worker);
			Assert.That(SpinWait.SpinUntil(
				() => worker.CompletedPreparationCount >= 2,
				TimeSpan.FromSeconds(5)), Is.True);
			((IFirPreparationAudioSource)outputs[2]).AdoptPreparedFirControls();
			((IFirPreparationAudioSource)outputs[3]).AdoptPreparedFirControls();
			((ILiveSynthSourceRevisionOutput)outputs[1]).EnqueueLiveSynthParameters(
				ids[1], factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), ids[1]));

			float[][] after = Enumerable.Range(0, 4)
				.Select(_ => new float[5200]).ToArray();
			for (int i = 0; i < outputs.Length; i++)
				outputs[i].Render(after[i].Length, after[i]);
			double firEffect = 0, iirEffect = 0;
			for (int i = 0; i < 5200; i++)
			{
				float expected = after[2][i] + after[1][i] - after[0][i];
				after[3][i].Should().BeApproximately(expected, 1e-4f,
					$"frame {i}: baseline={after[0][i]}, IIR-only={after[1][i]}, " +
					$"FIR-only={after[2][i]}, combined={after[3][i]}; " +
					"the complete deferred revision must equal independent branches");
				if (i < 4900) continue;
				firEffect = Math.Max(firEffect,
					Math.Abs(after[2][i] - after[0][i]));
				iirEffect = Math.Max(iirEffect,
					Math.Abs(after[1][i] - after[0][i]));
			}
			firEffect.Should().BeGreaterThan(0.05);
			iirEffect.Should().BeGreaterThan(0.05);
			worker.Fault.Should().BeNull();
		}
		finally
		{
			foreach (IAudioOutputSource output in outputs)
				(output as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void EditingReferencedGrandchildSynthUpdatesHeldSourceWithoutRewindingNestedPhases()
	{
		SongDocument song = new();
		ObjectId childId = song.AllocateObjectId();
		FmSynthDefinition child = new(childId, "Grandchild",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100)], 0));
		song.Add(child);
		ObjectId middleId = song.AllocateObjectId();
		song.Add(new FmSynthDefinition(middleId, "Middle",
			new FmSynthGraph([
				new FmSoundSourceNode(1, childId, FmMultiNode.NeutralFrequencyHz)], 1)));
		ObjectId outerId = song.AllocateObjectId();
		song.Add(new FmSynthDefinition(outerId, "Outer",
			new FmSynthGraph([
				new FmSoundSourceNode(2, middleId, FmMultiNode.NeutralFrequencyHz),
				new FmConstantNode(3, 0.5),
				new FmOperatorNode(4, FmOperatorKind.Multiply, [2, 3])], 4)));

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { control, edited })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(111), [new StartNoteCommand(outerId)]);
			float[] beforeA = new float[7], beforeB = new float[7];
			control.Render(7, beforeA);
			edited.Render(7, beforeB);
			beforeB.Should().Equal(beforeA);

			// No ancestor Synth graph changes at all. The prepared parent
			// depends on a newly compiled child from the detached snapshot.
			child.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100,
					minimum: -2, maximum: 2)], 0);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				outerId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), outerId));
			float[] controlPcm = new float[23], editedPcm = new float[23];
			control.Render(controlPcm.Length, controlPcm);
			edited.Render(editedPcm.Length, editedPcm);
			for (int i = 0; i < editedPcm.Length; i++)
				editedPcm[i].Should().BeApproximately(controlPcm[i] * 2, 1e-5f,
					"each Source level must migrate compatible child code while preserving its original oscillator phase and age");
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void CompatibleSynthSourceIdReassignmentKeepsOriginalChildPlaybackState()
	{
		SongDocument song = new();
		ObjectId firstId = song.AllocateObjectId();
		song.Add(new FmSynthDefinition(firstId, "First",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100)], 0)));
		ObjectId secondId = song.AllocateObjectId();
		song.Add(new FmSynthDefinition(secondId, "Second",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100,
					minimum: -3, maximum: 3)], 0)));
		ObjectId parentId = song.AllocateObjectId();
		FmSynthDefinition parent = new(parentId, "Parent",
			new FmSynthGraph([
				new FmSoundSourceNode(0, firstId,
					FmMultiNode.NeutralFrequencyHz)], 0));
		song.Add(parent);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { control, edited })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(112), [new StartNoteCommand(parentId)]);
			float[] firstA = new float[9], firstB = new float[9];
			control.Render(firstA.Length, firstA);
			edited.Render(firstB.Length, firstB);
			firstB.Should().Equal(firstA);

			parent.Graph = new FmSynthGraph([
				new FmSoundSourceNode(0, secondId,
					FmMultiNode.NeutralFrequencyHz)], 0);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				parentId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), parentId));
			float[] before = new float[21], after = new float[21];
			control.Render(before.Length, before);
			edited.Render(after.Length, after);
			for (int i = 0; i < after.Length; i++)
				after[i].Should().BeApproximately(before[i] * 3, 1e-5f,
					"compatible SourceId changes must inherit the sounding child's time and oscillator phase");
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void IncompatibleNestedSynthKeepsOldSourceGenerationWhileParentGainChanges()
	{
		SongDocument song = new();
		ObjectId childId = song.AllocateObjectId();
		FmSynthDefinition child = new(childId, "Child",
			new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100)], 0));
		song.Add(child);
		ObjectId parentId = song.AllocateObjectId();
		FmSynthDefinition parent = new(parentId, "Parent", new FmSynthGraph([
			new FmSoundSourceNode(0, childId, FmMultiNode.NeutralFrequencyHz),
			new FmConstantNode(1, 0.25),
			new FmOperatorNode(2, FmOperatorKind.Multiply, [0, 1])], 2));
		song.Add(parent);

		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(1000));
		NoteSchedule empty = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource control = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		IAudioOutputSource edited = factory.Create(AdHocPlaybackRequest.Create(song, empty));
		try
		{
			foreach (IAudioOutputSource output in new[] { control, edited })
				((ILiveAudioOutputSource)output).EnqueueLiveEvent(
					ChannelTarget.Virtual(113), [new StartNoteCommand(parentId)]);
			control.Render(7, new float[7]);
			edited.Render(7, new float[7]);

			// The new child graph is structurally incompatible. Only the
			// parent's independent gain change should affect this voice;
			// the original child keeps rendering its captured generation.
			child.Graph = new FmSynthGraph([
				new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 100,
					minimum: -3, maximum: 3),
				new FmConstantNode(1, 0)], 0);
			parent.Graph = new FmSynthGraph([
				new FmSoundSourceNode(0, childId, FmMultiNode.NeutralFrequencyHz),
				new FmConstantNode(1, 0.5),
				new FmOperatorNode(2, FmOperatorKind.Multiply, [0, 1])], 2);
			song.MarkChanged(affectsAudio: true);
			((ILiveSynthSourceRevisionOutput)edited).EnqueueLiveSynthParameters(
				parentId, factory.PrepareLiveSynthSource(
					SongDocumentSnapshot.Create(song), parentId));
			float[] oldVoice = new float[17], revisedParent = new float[17];
			control.Render(oldVoice.Length, oldVoice);
			edited.Render(revisedParent.Length, revisedParent);
			for (int i = 0; i < revisedParent.Length; i++)
				revisedParent[i].Should().BeApproximately(oldVoice[i] * 2, 1e-5f,
					"an incompatible referenced sound must remain on its original captured child, while independent parent edits still adopt");
		}
		finally
		{
			(control as IDisposable)?.Dispose();
			(edited as IDisposable)?.Dispose();
		}
	}

	[Test]
	public void RealtimeFactoryCapturesFreshOutputConfigurationForEachNewRequest()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Empty")
		{
			RowCount = 1, ChannelCount = 1,
		});
		RenderConfiguration selection = MonoConfiguration(1000);
		PlaybackRequestAudioSourceFactory factory = new(() => selection);
		IAudioOutputSource first =
			factory.Create(PatternPlaybackRequest.Create(document, id));
		Assert.That(first.Format.SampleRate, Is.EqualTo(1000));
		Assert.That(first.Format.ChannelCount, Is.EqualTo(1));

		selection = RenderConfiguration.Stereo(48000);
		IAudioOutputSource second =
			factory.Create(PatternPlaybackRequest.Create(document, id));
		Assert.That(second.Format.SampleRate, Is.EqualTo(48000));
		Assert.That(second.Format.ChannelCount, Is.EqualTo(2));
		Assert.That(first.Format.SampleRate, Is.EqualTo(1000),
			"The factory cannot mutate already-prepared PCM source formats.");
		(first as IDisposable)?.Dispose();
		(second as IDisposable)?.Dispose();
	}

	[Test]
	public void ScriptedPatternWarningsReachRequestScopedPlaybackDiagnosticReport()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new ScriptPatternDefinition(id, "Malformed")
		{
			RowCount = 5,
			ChannelCount = 1,
			Source = "Cut(4, 0); Off(2, 0); Cut(4, 0);",
		});

		PlaybackRequest request = PatternPlaybackRequest.Create(
			document, id, startRow: 0, repeat: false);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(100));
		IAudioOutputSource source = factory.Create(request);
		// Diagnostics now arise as the coroutine runs on its rendering worker,
		// rather than from an eager Create()-time full-song compilation.
		source.Render(512, new float[512]);
		IPlaybackRuntimeDiagnosticReportProvider diagnostics = factory;

		diagnostics.TryTakeRuntimeDiagnostics(request, out var warnings)
			.Should().BeTrue();
		warnings.Should().ContainSingle();
		warnings[0].Code.Should().Be("HRSEQ001");
		warnings[0].Row.Should().Be(2);
		warnings[0].LastAcceptedRow.Should().Be(4);
		diagnostics.TryTakeRuntimeDiagnostics(request, out var again)
			.Should().BeFalse();
		again.Should().BeEmpty();
	}

	[Test]
	public void MainPlaybackPositionFollowsLivePatternRowsWithoutGreedySchedule()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Rows")
		{
			RowCount = 3, ChannelCount = 1,
		});
		PlaybackRequest request =
			PatternPlaybackRequest.Create(document, id);
		PlaybackRequestAudioSourceFactory factory = new(MonoConfiguration(100));
		IAudioOutputSource source = factory.Create(request);
		factory.TryTakePlaybackPositionTimeline(request,
			out PlaybackPositionTimeline? positions).Should().BeTrue();
		positions.Should().NotBeNull();
		positions!.GetPositionAt(TimeSpan.Zero).Should().BeNull();
		float[] first = new float[1];
		source.Render(1, first);
		positions.GetPositionAt(TimeSpan.Zero)?.PatternId.Should().Be(id);
		positions.GetPositionAt(TimeSpan.Zero)?.PatternRow.Should().Be(0);
		source.Render(13, new float[13]);
		positions.GetPositionAt(TimeSpan.FromMilliseconds(120))
			?.PatternRow.Should().Be(1);
		positions.IsComplete(TimeSpan.FromMilliseconds(120)).Should().BeFalse();
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void FlattenedSoundSourceRowsDoNotDisplaceRequestedPlaybackHighlight(
		bool playSequence, bool nestedSequence)
	{
		// Pattern B plays Pattern A as a note (possibly via a nested
		// Sequence). The editor follows B, not A's active internal rows.
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Leaf");
		ObjectId child = AddPatternWithNote(document, sample);
		ObjectId sourceId = nestedSequence
			? AddSequence(document, child) : child;
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Containing Pattern")
		{
			RowCount = 3,
			ChannelCount = 1,
		};
		PatternCell call = parent.Grid.GetOrCreateCell(0, 0);
		call.SourceId = sourceId;
		call.Note = new StartPatternNote();
		document.Add(parent);
		ObjectId rootSequence = AddSequence(document, parentId);
		PlaybackRequest request = playSequence
			? SequencePlaybackRequest.Create(document, rootSequence)
			: PatternPlaybackRequest.Create(document, parentId);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, [0.75f])));
		IAudioOutputSource output = factory.Create(request);
		factory.TryTakePlaybackPositionTimeline(request,
			out PlaybackPositionTimeline? timeline).Should().BeTrue();
		timeline.Should().NotBeNull();

		float[] first = new float[1];
		output.Render(1, first);
		first[0].Should().BeApproximately(0.75f, 1e-6f,
			"The nested sound must still play.");
		PlaybackPatternPosition initial = timeline!.GetPositionAt(TimeSpan.Zero)!;
		initial.PatternId.Should().Be(parentId);
		initial.PatternRow.Should().Be(0);
		initial.SequenceId.Should().Be(playSequence ? rootSequence : null);
		initial.SequenceEntryIndex.Should().Be(playSequence ? 0 : null);

		// A second parent row must be followed normally even though the
		// child still belongs to the recursive playback tree.
		output.Render(14, new float[14]);
		timeline.GetPositionAt(TimeSpan.FromMilliseconds(120))!
			.Should().Be(new PlaybackPatternPosition(parentId, 1,
				playSequence ? rootSequence : null, playSequence ? 0 : null));
		timeline.Entries.Should().OnlyContain(entry =>
			entry.Position.PatternId == parentId,
			"Flattened source rows cannot steal the editor's highlight.");
		(output as IDisposable)?.Dispose();
	}

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void LiveNoteEntryAndHeldPreviewRenderPatternAndSequenceSources(
		bool nestedSequence, bool heldPreview)
	{
		// A non-Mixdown nested source is valid Pattern data. Live entry
		// bypasses the ordinary recursive row generator, but must still
		// instantiate the child without editing the Mixdown flag.
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Live child sample");
		ObjectId childId = document.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Child")
		{
			RowCount = 2,
			ChannelCount = 1,
		};
		for (int row = 0; row < 2; row++)
		{
			PatternCell cell = child.Grid.GetOrCreateCell(row, 0);
			cell.SourceId = sample;
			cell.Note = new StartPatternNote();
		}
		document.Add(child);
		ObjectId sourceId = nestedSequence
			? AddSequence(document, childId) : childId;
		ObjectId parentId = AddPatternWithNote(document, sourceId);
		DataPatternDefinition parent =
			(DataPatternDefinition)document.Objects[parentId];

		LivePlaybackEvent audition = heldPreview
			? PatternLiveEventCompiler.CompileHeldPreviewStart(
				parent, row: 0, channel: 0,
				virtualChannelId: 7, pitchMultiplier: 1)!
			: PatternLiveEventCompiler.CompileEnteredNote(
				parent, row: 0, channel: 0)!;
		audition.Commands.OfType<StartNoteCommand>()
			.Should().ContainSingle()
			.Which.Mixdown.Should().BeFalse();
		((StartPatternNote)parent.Grid[0, 0]!.Note!).Mixdown
			.Should().BeFalse("preview cannot rewrite the saved note");

		PlaybackRequest request = AdHocPlaybackRequest.Create(
			document, new NoteScheduleBuilder().Freeze());
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, [0.625f])));
		IAudioOutputSource output = factory.Create(request);
		ILiveAudioOutputSource live = (ILiveAudioOutputSource)output;
		live.EnqueueLiveEvent(audition.Target, audition.Commands);

		float[] first = new float[1];
		output.Render(1, first);
		first[0].Should().BeApproximately(0.625f, 1e-6f,
			"the child Pattern's first note must sound on live entry");

		// Row 1 starts after 120 ms at the default tracker tempo.
		float[] between = new float[11];
		output.Render(between.Length, between);
		between.Should().OnlyContain(value => value == 0,
			"the second child note must wait for its own musical row");
		float[] second = new float[1];
		output.Render(1, second);
		second[0].Should().BeApproximately(0.625f, 1e-6f,
			"the live preview must run the entire child timeline");
		(output as IDisposable)?.Dispose();
	}

	[Test]
	public void SequenceRequestRendersSampleFromSnapshot()
	{
		SongDocument document = new();
		ObjectId sampleId =
			AddSample(document, "Sample");
		ObjectId patternId =
			AddPatternWithNote(
				document,
				sampleId);
		ObjectId sequenceId =
			AddSequence(
				document,
				patternId);
		SampleDefinition original =
			(SampleDefinition)document.Objects[sampleId];

		RecordingSampleProvider samples =
			new(
				new MemorySampleData(
					100,
					1,
					new float[] { 1.0f }));
		PlaybackRequestAudioSourceFactory factory =
			new(
				MonoConfiguration(100),
				samples);

		IAudioOutputSource source =
			factory.Create(
				SequencePlaybackRequest.Create(
					document,
					sequenceId));
		float[] output = new float[1];
		source.Render(1, output);

		output[0].Should().BeApproximately(1.0f, 1e-6f);
		samples.LastDefinition.Should().NotBeSameAs(original);
		samples.LastDefinition!.Id.Should().Be(sampleId);
	}

	[Test]
	public void DefaultFactoryRendersPredecodedPcmWithoutReadingAssetPath()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		ExternalAssetReference missingAsset =
			new(
				Path.Combine(
					Path.GetTempPath(),
					$"missing-{Guid.NewGuid():N}.wav"),
				new string('0', 64));
		SampleDefinition sample =
			new(sampleId, "Memory", missingAsset);
		sample.ReloadPersistedEncoding(
			missingAsset,
			CreateWave(sample: 16384));
		document.Add(sample);
		ObjectId patternId =
			AddPatternWithNote(
				document,
				sampleId);
		ObjectId sequenceId =
			AddSequence(
				document,
				patternId);
		PlaybackRequestAudioSourceFactory factory =
			new(MonoConfiguration(8000));

		IAudioOutputSource source =
			factory.Create(
				SequencePlaybackRequest.Create(
					document,
					sequenceId));
		float[] output = new float[1];
		source.Render(1, output);

		output[0].Should().BeApproximately(0.5f, 1e-6f);
	}

	private static NodeEnvelopeDefinition QuarterEnvelope(ObjectId id)
	{
		NodeEnvelopeDefinition node = new(id, "Quarter");
		node.ReplaceCurve([new EnvelopeNode(TimeSpan.Zero, 0.25)],
			0, 0, EnvelopeSustainLoopMode.Forward);
		return node;
	}

	[Test]
	public void InstrumentAndNodeEnvelopeResolveFromSnapshot()
	{
		SongDocument document = new();
		ObjectId sampleId =
			AddSample(document, "Sample");

		ObjectId envelopeId =
			document.AllocateObjectId();
		document.Add(
			QuarterEnvelope(envelopeId));

		ObjectId instrumentId =
			document.AllocateObjectId();
		InstrumentDefinition instrument =
			new(instrumentId, "Instrument");
		instrument.ToneSpecifications.Add(
			new ToneSpecification
			{
				SourceId = sampleId,
				VolumeEnvelopeId = envelopeId,
			});
		instrument.ToneTable.Add(0);
		document.Add(instrument);

		ObjectId patternId =
			AddPatternWithNote(
				document,
				instrumentId);
		ObjectId sequenceId =
			AddSequence(
				document,
				patternId);

		PlaybackRequestAudioSourceFactory factory =
			new(
				MonoConfiguration(100),
				new RecordingSampleProvider(
					new MemorySampleData(
						100,
						1,
						new float[] { 1.0f })));

		IAudioOutputSource source =
			factory.Create(
				SequencePlaybackRequest.Create(
					document,
					sequenceId));
		float[] output = new float[1];
		source.Render(1, output);

		output[0].Should().BeApproximately(0.25f, 1e-6f);
	}

	[Test]
	public void RealtimeInstrumentToneCanStartRecursivePatternThroughProductionFactory()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId nested = AddPatternWithNote(document, sample);
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Recursive tone");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = nested,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId parent = AddPatternWithNote(document, instrumentId);
		ObjectId sequence = AddSequence(document, parent);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, [0.625f])));
		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, sequence));
		float[] block = new float[1];
		source.Render(1, block);
		block[0].Should().BeApproximately(0.625f, 1e-6f);
	}

	[Test]
	public void AdHocScheduleUsesSnapshotSoundResolver()
	{
		SongDocument document = new();
		ObjectId sampleId =
			AddSample(document, "Sample");
		NoteScheduleBuilder builder = new();
		builder.Append(
			new NoteEvent(
				new Heresy.Core.Timing.MusicalTime(
					TimeSpan.Zero,
					0.0),
				ChannelTarget.Physical(0),
				new NoteCommand[]
				{
					new StartNoteCommand(sampleId),
				}));
		NoteSchedule schedule =
			builder.Freeze();

		PlaybackRequestAudioSourceFactory factory =
			new(
				MonoConfiguration(100),
				new RecordingSampleProvider(
					new MemorySampleData(
						100,
						1,
						new float[] { 0.75f })));

		IAudioOutputSource source =
			factory.Create(
				AdHocPlaybackRequest.Create(
					document,
					schedule));
		float[] output = new float[1];
		source.Render(1, output);

		output[0].Should().BeApproximately(0.75f, 1e-6f);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void RepeatingPatternBeginsNextCycleWhileFlattenedChildIsStillActive(
		bool nestedSequence)
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Child sound");
		ObjectId childId = document.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Longer child")
		{
			RowCount = 4, ChannelCount = 1,
		};
		// This note begins 240 ms after the first invocation, well
		// beyond the parent's 120 ms repeat boundary.
		PatternCell delayed = child.Grid.GetOrCreateCell(2, 0);
		delayed.SourceId = sampleId;
		delayed.Note = new StartPatternNote();
		document.Add(child);
		ObjectId nested = nestedSequence
			? AddSequence(document, childId) : childId;
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Repeated host")
		{
			RowCount = 1, ChannelCount = 1,
		};
		PatternCell start = parent.Grid.GetOrCreateCell(0, 0);
		start.SourceId = nested;
		start.Note = new StartPatternNote();
		start.Effects.Add(new TrackerNewNoteActionPatternEffect(
			NoteDisplacementAction.Continue));
		document.Add(parent);

		PatternPlaybackRequest request =
			PatternPlaybackRequest.Create(document, parentId, repeat: true);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, [0.75f])));
		IAudioOutputSource output = factory.Create(request);
		factory.TryTakePlaybackPositionTimeline(request,
			out PlaybackPositionTimeline? position).Should().BeTrue();
		position.Should().NotBeNull();

		float[] rendered = new float[25];
		output.Render(rendered.Length, rendered);
		position!.Entries.Where(e => e.Position.PatternId == parentId)
			.Select(e => e.Offset)
			.Take(3)
			.Should().Equal(TimeSpan.Zero,
				TimeSpan.FromMilliseconds(120),
				TimeSpan.FromMilliseconds(240));
		rendered[24].Should().BeApproximately(0.75f, 1e-6f,
			"the original child must still be able to produce its late note " +
			"after the parent has repeated, with NNA Continue");
		(output as IDisposable)?.Dispose();
	}

	[Test]
	public void RepeatingPatternKeepsSampleTailAcrossAnEmptyLoopBoundary()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Long sample");
		ObjectId id = document.AllocateObjectId();
		DataPatternDefinition pattern = new(id, "Last-row note")
		{
			RowCount = 2, ChannelCount = 1,
		};
		PatternCell last = pattern.Grid.GetOrCreateCell(1, 0);
		last.SourceId = sample;
		last.Note = new StartPatternNote();
		document.Add(pattern);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(new MemorySampleData(
				100, 1, Enumerable.Repeat(0.5f, 60).ToArray())));
		PatternPlaybackRequest request =
			PatternPlaybackRequest.Create(document, id, repeat: true);
		IAudioOutputSource output = factory.Create(request);
		factory.TryTakePlaybackPositionTimeline(request,
			out PlaybackPositionTimeline? positions).Should().BeTrue();

		float[] rendered = new float[26];
		output.Render(rendered.Length, rendered);
		rendered[12].Should().BeApproximately(0.5f, 1e-6f);
		rendered[24].Should().BeApproximately(0.5f, 1e-6f,
			"looping an empty row must not cut the final row's sample tail");
		positions!.Entries.Where(e => e.Position.PatternId == id)
			.Select(e => (e.Offset, e.Position.PatternRow))
			.Take(3).Should().Equal(
				(TimeSpan.Zero, 0),
				(TimeSpan.FromMilliseconds(120), 1),
				(TimeSpan.FromMilliseconds(240), 0));
		(output as IDisposable)?.Dispose();
	}

	[Test]
	public void RepeatingPatternRestartsAtBxxBoundary()
	{
		SongDocument document = new();
		ObjectId sampleId =
			AddSample(document, "Sample");
		ObjectId patternId =
			document.AllocateObjectId();
		DataPatternDefinition pattern =
			new(patternId, "Pattern")
			{
				RowCount = 8,
				ChannelCount = 1,
			};
		PatternCell first =
			pattern.Grid.GetOrCreateCell(0, 0);
		first.SourceId = sampleId;
		first.Note = new StartPatternNote();
		pattern.Grid.GetOrCreateCell(1, 0)
			.Effects.Add(
				new TrackerOrderJumpPatternEffect(0));
		document.Add(pattern);

		// Bxx at row 1 terminates the two 120-ms tracker rows.
		long cycleFrames = FrameTime.Ceiling(
			TimeSpan.FromMilliseconds(240), 100);
		cycleFrames.Should().BeGreaterThan(1);

		PlaybackRequestAudioSourceFactory factory =
			new(
				MonoConfiguration(100),
				new RecordingSampleProvider(
					new MemorySampleData(
						100,
						1,
						new float[] { 1.0f })));
		IAudioOutputSource source =
			factory.Create(
				PatternPlaybackRequest.Create(
					document,
					patternId,
					repeat: true));
		float[] output =
			new float[checked((int)cycleFrames + 1)];

		source.Render(
			output.Length,
			output);

		output[0].Should().BeApproximately(1.0f, 1e-6f);
		output[checked((int)cycleFrames)]
			.Should().BeApproximately(1.0f, 1e-6f);
	}

	[Test]
	public void FlattenedPatternRendersThroughMappedParentChannel()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId childPattern = AddPatternWithNote(document, sample);
		ObjectId parentPattern = AddPatternWithNote(document, childPattern);
		ObjectId root = AddSequence(document, parentPattern);

		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.5f })));

		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, root));
		float[] buffer = new float[1];
		source.Render(1, buffer);
		buffer[0].Should().BeApproximately(0.5f, 1e-6f);
	}

	[Test]
	public void FlattenedSequenceRendersThroughMappedParentChannel()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId childPattern = AddPatternWithNote(document, sample);
		ObjectId childSequence = AddSequence(document, childPattern);
		ObjectId parent = AddPatternWithNote(document, childSequence);
		ObjectId root = AddSequence(document, parent);

		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.375f })));

		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, root));
		float[] buffer = new float[1];
		source.Render(1, buffer);
		buffer[0].Should().BeApproximately(0.375f, 1e-6f);
	}

	[Test]
	public void FlattenedPatternMapsChildChannelsIntoParentPhysicalChannels()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId childId = document.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Child")
		{
			RowCount = 1,
			ChannelCount = 2,
		};
		for (int channel = 0; channel < 2; channel++)
		{
			PatternCell cell = child.Grid.GetOrCreateCell(0, channel);
			cell.SourceId = sample;
			cell.Note = new StartPatternNote();
		}
		document.Add(child);
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Parent")
		{
			RowCount = 1,
			ChannelCount = 3,
		};
		PatternCell start = parent.Grid.GetOrCreateCell(0, 1);
		start.SourceId = childId;
		start.Note = new StartPatternNote();
		document.Add(parent);
		ObjectId root = AddSequence(document, parentId);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.25f })));

		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, root));
		float[] buffer = new float[1];
		source.Render(1, buffer);
		buffer[0].Should().BeApproximately(0.5f, 1e-6f);
	}

	[Test]
	public void FlattenedChildTimingIsRelativeToItsParentStart()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Offset sample");
		ObjectId childId = document.AllocateObjectId();
		DataPatternDefinition child = new(childId, "Delayed child")
		{
			RowCount = 2,
			ChannelCount = 1,
		};
		PatternCell note = child.Grid.GetOrCreateCell(1, 0);
		note.SourceId = sampleId;
		note.Note = new StartPatternNote();
		document.Add(child);
		ObjectId parent = AddPatternWithNote(document, childId);
		ObjectId root = AddSequence(document, parent);
		int noteFrame = checked((int)FrameTime.Ceiling(
			TimeSpan.FromMilliseconds(120), 100));
		noteFrame.Should().BeGreaterThan(0);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.75f })));

		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, root));
		float[] prefix = new float[noteFrame];
		source.Render(prefix.Length, prefix);
		prefix.Should().OnlyContain(value => value == 0.0f);
		float[] result = new float[1];
		source.Render(1, result);
		result[0].Should().BeApproximately(0.75f, 1e-6f);
	}

	[Test]
	public void FlattenedNestedSourceInitialPitchTransposesRealtimeSampleFrames()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Sample");
		ObjectId childId = AddPatternWithNote(document, sample);
		ObjectId parentId = document.AllocateObjectId();
		DataPatternDefinition parent = new(parentId, "Transposed")
		{
			RowCount = 1,
			ChannelCount = 1,
		};
		PatternCell note = parent.Grid.GetOrCreateCell(0, 0);
		note.SourceId = childId;
		note.Note = new StartPatternNote(pitchMultiplier: 2.0);
		document.Add(parent);
		ObjectId root = AddSequence(document, parentId);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1,
					new float[] { 0.125f, 0.25f, 0.5f, 0.75f, 1.0f })));

		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, root));
		float[] output = new float[2];
		source.Render(output.Length, output);
		output[0].Should().BeApproximately(0.125f, 1e-6f);
		output[1].Should().BeApproximately(0.5f, 1e-6f,
			"The flattened child must read source frame two at output frame one.");
	}

	[Test]
	public void FlattenedRecursivePatternCycleFailsBeforeRendering()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		DataPatternDefinition self = new(id, "Recursive")
		{
			RowCount = 1,
			ChannelCount = 1,
		};
		PatternCell cell = self.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = id;
		cell.Note = new StartPatternNote();
		document.Add(self);
		ObjectId root = AddSequence(document, id);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 1.0f })));

		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, root));
		Action render = () => source.Render(1, new float[1]);
		render.Should().Throw<InvalidOperationException>()
			.WithMessage("*cycle*");
	}

	[Test]
	public void LiveAuditionMixdownUsesRecursiveGeneratorRatherThanCompiledResolver()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Preview");
		ObjectId pattern = AddPatternWithNote(document, sample);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(new MemorySampleData(
				100, 1, [0.625f])));
		NoteSchedule schedule = new NoteScheduleBuilder().Freeze();
		IAudioOutputSource source = factory.Create(
			AdHocPlaybackRequest.Create(document, schedule));
		ILiveAudioOutputSource live = (ILiveAudioOutputSource)source;
		live.EnqueueLiveEvent(ChannelTarget.Physical(0),
			[new StartNoteCommand(pattern, Mixdown: true)]);
		float[] output = new float[1];
		source.Render(1, output);
		output[0].Should().BeApproximately(0.625f, 1e-6f);
	}

	[Test]
	public void RealtimeSequenceCanStartAtSelectedOrderRowWithoutCompilingEarlierRows()
	{
		SongDocument document = new();
		ObjectId sample = AddSample(document, "Started late");
		ObjectId patternId = document.AllocateObjectId();
		DataPatternDefinition pattern = new(patternId, "Rows")
		{
			RowCount = 4, ChannelCount = 1,
		};
		PatternCell cell = pattern.Grid.GetOrCreateCell(2, 0);
		cell.SourceId = sample;
		cell.Note = new StartPatternNote();
		document.Add(pattern);
		ObjectId sequence = AddSequence(document, patternId);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(new MemorySampleData(100, 1, [0.75f])));
		IAudioOutputSource source = factory.Create(
			SequencePlaybackRequest.Create(document, sequence,
				new SequencePlaybackPosition(0, 2)));
		float[] output = new float[1];
		source.Render(1, output);
		output[0].Should().BeApproximately(0.75f, 1e-6f);
	}

	[Test]
	public void NestedPatternMixdownRendersThroughPlaybackSnapshotResolver()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Nested sample");
		ObjectId childPatternId = AddPatternWithNote(document, sampleId);
		ObjectId parentId = AddPatternWithNote(
			document, childPatternId, mixdown: true);
		ObjectId rootId = AddSequence(document, parentId);

		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.625f })));
		IAudioOutputSource source =
			factory.Create(SequencePlaybackRequest.Create(document, rootId));
		float[] output = new float[1];
		source.Render(1, output);

		output[0].Should().BeApproximately(0.625f, 1e-6f);
	}

	[Test]
	public void NestedSequenceMixdownRendersThroughPlaybackSnapshotResolver()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Nested sample");
		ObjectId childPatternId = AddPatternWithNote(document, sampleId);
		ObjectId childSequenceId = AddSequence(document, childPatternId);
		ObjectId parentId = AddPatternWithNote(
			document, childSequenceId, mixdown: true);
		ObjectId rootId = AddSequence(document, parentId);

		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.375f })));
		IAudioOutputSource source =
			factory.Create(SequencePlaybackRequest.Create(document, rootId));
		float[] output = new float[1];
		source.Render(1, output);

		output[0].Should().BeApproximately(0.375f, 1e-6f);
	}

	[Test]
	public void NestedMixdownOffsetUsesNativeSourceFrames()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Stepped sample");
		ObjectId patternId = AddPatternWithNote(document, sampleId);
		NoteScheduleBuilder events = new();
		events.Append(
			new NoteEvent(
				new Heresy.Core.Timing.MusicalTime(TimeSpan.Zero, 0.0),
				ChannelTarget.Physical(0),
				new NoteCommand[]
				{
					new StartNoteCommand(patternId, Mixdown: true),
					new SetSourceFrameOffsetCommand(2),
				}));
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(
					100, 1, [0.1f, 0.2f, 0.3f, 0.4f])));

		IAudioOutputSource source =
			factory.Create(AdHocPlaybackRequest.Create(document, events.Freeze()));
		float[] output = new float[2];
		source.Render(2, output);

		output.Should().Equal(0.3f, 0.4f);
	}

	[Test]
	public void RecursiveNestedMixdownCyclesAreRejectedRatherThanReentered()
	{
		SongDocument document = new();
		ObjectId patternId = document.AllocateObjectId();
		DataPatternDefinition pattern = new(patternId, "Self recursive")
		{
			RowCount = 1,
			ChannelCount = 1,
		};
		PatternCell cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = patternId;
		cell.Note = new StartPatternNote(mixdown: true);
		document.Add(pattern);
		ObjectId sequenceId = AddSequence(document, patternId);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 1.0f })));

		IAudioOutputSource source =
			factory.Create(SequencePlaybackRequest.Create(document, sequenceId));
		Action render = () => source.Render(1, new float[1]);

		render.Should().Throw<InvalidOperationException>()
			.WithMessage("*cycle*");
	}

	[Test]
	public void ParallelNestedMixdownVoicesDoNotShareTheirPlaybackState()
	{
		SongDocument document = new();
		ObjectId sampleId = AddSample(document, "Sample");
		ObjectId nestedId = AddPatternWithNote(document, sampleId);
		ObjectId outerId = document.AllocateObjectId();
		DataPatternDefinition outer = new(outerId, "Parallel")
		{
			RowCount = 1,
			ChannelCount = 2,
		};
		for (int channel = 0; channel < 2; channel++)
		{
			PatternCell cell = outer.Grid.GetOrCreateCell(0, channel);
			cell.SourceId = nestedId;
			cell.Note = new StartPatternNote(mixdown: true);
		}
		document.Add(outer);
		ObjectId rootId = AddSequence(document, outerId);
		PlaybackRequestAudioSourceFactory factory = new(
			MonoConfiguration(100),
			new RecordingSampleProvider(
				new MemorySampleData(100, 1, new float[] { 0.25f })));

		IAudioOutputSource source =
			factory.Create(SequencePlaybackRequest.Create(document, rootId));
		float[] output = new float[1];
		source.Render(1, output);
		output[0].Should().BeApproximately(0.5f, 1e-6f);
	}

	[Test]
	public void MissingSequenceProducesCompilationException()
	{
		PlaybackRequestAudioSourceFactory factory =
			new(
				MonoConfiguration(100),
				new RecordingSampleProvider(
					new MemorySampleData(
						100,
						1,
						new float[] { 1.0f })));
		SequencePlaybackRequest request =
			SequencePlaybackRequest.Create(
				new SongDocument(),
				(ObjectId)999U);

		Action act = () =>
			factory.Create(request);

		PlaybackSourceCompilationException exception =
			act.Should()
				.Throw<PlaybackSourceCompilationException>()
				.Which;
		exception.Diagnostics.Should().Contain(
			diagnostic =>
				diagnostic.Code == "HRS3001");
	}

	private static RenderConfiguration MonoConfiguration(
		int sampleRate)
		=> new(
			sampleRate,
			new[]
			{
				new OutputChannelConfiguration(
					Vector3.Zero,
					positionalImportance: 0.0),
			});

	private static ObjectId AddSample(
		SongDocument document,
		string name)
	{
		ObjectId id =
			document.AllocateObjectId();
		document.Add(
			new SampleDefinition(
				id,
				name,
				new ExternalAssetReference(
					Path.Combine(
						Path.GetTempPath(),
						$"{id.Value}.wav"))));
		return id;
	}

	private static ObjectId AddPatternWithNote(
		SongDocument document,
		ObjectId sourceId,
		bool mixdown = false)
	{
		ObjectId id =
			document.AllocateObjectId();
		DataPatternDefinition pattern =
			new(id, "Pattern")
			{
				RowCount = 1,
				ChannelCount = 1,
			};
		PatternCell cell =
			pattern.Grid.GetOrCreateCell(0, 0);
		cell.SourceId = sourceId;
		cell.Note = new StartPatternNote(mixdown: mixdown);
		document.Add(pattern);
		return id;
	}

	private static ObjectId AddSequence(
		SongDocument document,
		ObjectId patternId)
	{
		ObjectId id =
			document.AllocateObjectId();
		DataSequenceDefinition sequence =
			new(id, "Sequence");
		sequence.Entries.Add(
			new SequenceEntry(patternId));
		document.Add(sequence);
		return id;
	}

	private sealed class RecordingSampleProvider
		: ISampleDataProvider
	{
		private readonly ISampleData _data;

		public RecordingSampleProvider(
			ISampleData data)
			=> _data = data;

		public SampleDefinition? LastDefinition { get; private set; }

		public ISampleData GetSampleData(
			SampleDefinition sample)
		{
			LastDefinition = sample;
			return _data;
		}
	}
	private static byte[] CreateWave(short sample)
	{
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, System.Text.Encoding.ASCII, leaveOpen: true))
		{
			writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(38);
			writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
			writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(8000);
			writer.Write(16000);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
			writer.Write(2);
			writer.Write(sample);
		}
		return stream.ToArray();
	}

}
