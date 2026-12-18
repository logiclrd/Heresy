using System;
using System.Numerics;

using AwesomeAssertions;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Configuration;
using Heresy.Render.Playback;
using Heresy.Render.Realtime;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class LivePlaybackEventTests
{
	[Test]
	public void LiveStartAndNoteOffAffectSameRunningSession()
	{
		ObjectId sourceId = (ObjectId)7U;
		SampleDefinition definition =
			new(
				sourceId,
				"Loop",
				new ExternalAssetReference("loop.wav"))
			{
				Loop =
					new SampleLoop(
						SampleLoopMode.Forward,
						0,
						2),
			};
		SampleSound sound =
			new(
				definition,
				new MemorySampleData(
					4,
					1,
					new float[] { 1.0f, 2.0f }));
		PlaybackSession session =
			new(
				new RenderContext(
					new RenderConfiguration(
						4,
						new[]
							{
								new OutputChannelConfiguration(
									Vector3.Zero,
									positionalImportance: 0.0),
							})),
				new NoteScheduleBuilder().Freeze(),
				new Resolver(sourceId, sound));
		PlaybackSessionAudioSource source =
			new(session);

		source.EnqueueLiveEvent(
			ChannelTarget.Physical(3),
			[new StartNoteCommand(sourceId)]);
		float[] first = new float[2];
		source.Render(2, first);

		source.EnqueueLiveEvent(
			ChannelTarget.Physical(3),
			[new NoteOffCommand()]);
		float[] second = new float[2];
		source.Render(2, second);

		first.Should().Equal(1.0f, 2.0f);
		second.Should().OnlyContain(value => value == 0.0f);
		session.NextFrame.Should().Be(4);
	}

	[Test]
	public void LiveEventsQueuedBeforeOneRenderPreserveOrder()
	{
		ObjectId sourceId = (ObjectId)7U;
		SampleDefinition definition =
			new(
				sourceId,
				"Loop",
				new ExternalAssetReference("loop.wav"))
			{
				Loop =
					new SampleLoop(
						SampleLoopMode.Forward,
						0,
						1),
			};
		PlaybackSession session =
			new(
				new RenderContext(
					new RenderConfiguration(
						4,
						new[]
							{
								new OutputChannelConfiguration(
									Vector3.Zero,
									positionalImportance: 0.0),
							})),
				new NoteScheduleBuilder().Freeze(),
				new Resolver(
					sourceId,
					new SampleSound(
						definition,
						new MemorySampleData(
							4,
							1,
							new float[] { 1.0f }))));
		PlaybackSessionAudioSource source =
			new(session);

		source.EnqueueLiveEvent(
			ChannelTarget.Physical(0),
			[new StartNoteCommand(sourceId)]);
		source.EnqueueLiveEvent(
			ChannelTarget.Physical(0),
			[new NoteOffCommand()]);
		float[] output = new float[1];

		source.Render(1, output);

		output[0].Should().Be(0.0f);
	}


	[Test]
	public void VirtualLiveVoicesOverlapAndReleaseIndependently()
	{
		ObjectId sourceId = (ObjectId)7U;
		SampleDefinition definition =
			new(
				sourceId,
				"Loop",
				new ExternalAssetReference("loop.wav"))
			{
				Loop =
					new SampleLoop(
						SampleLoopMode.Forward,
						0,
						1),
			};
		SampleSound sound =
			new(
				definition,
				new MemorySampleData(
					4,
					1,
					new float[] { 1.0f }));
		PlaybackSession session =
			new(
				new RenderContext(
					new RenderConfiguration(
						4,
						new[]
							{
								new OutputChannelConfiguration(
									Vector3.Zero,
									positionalImportance: 0.0),
							})),
				new NoteScheduleBuilder().Freeze(),
				new Resolver(sourceId, sound));
		PlaybackSessionAudioSource source =
			new(session);

		source.EnqueueLiveEvent(
			ChannelTarget.Virtual(100),
			[new StartNoteCommand(sourceId)]);
		source.EnqueueLiveEvent(
			ChannelTarget.Virtual(101),
			[new StartNoteCommand(sourceId)]);
		float[] both = new float[1];
		source.Render(1, both);

		source.EnqueueLiveEvent(
			ChannelTarget.Virtual(100),
			[new NoteOffCommand()]);
		float[] secondOnly = new float[1];
		source.Render(1, secondOnly);

		source.EnqueueLiveEvent(
			ChannelTarget.Virtual(101),
			[new NoteOffCommand()]);
		float[] released = new float[1];
		source.Render(1, released);

		both[0].Should().Be(2.0f);
		secondOnly[0].Should().Be(1.0f);
		released[0].Should().Be(0.0f);
	}


	[Test]
	public void LiveVirtualNoteOffCutsPreviewVoiceWhenSourceCannotTailOff()
	{
		ObjectId sourceId = (ObjectId)7U;
		PlaybackSession session =
			new(
				new RenderContext(
					new RenderConfiguration(
						4,
						new[]
						{
							new OutputChannelConfiguration(
								Vector3.Zero,
								positionalImportance: 0.0),
						})),
				new NoteScheduleBuilder().Freeze(),
				new Resolver(
					sourceId,
					new InfiniteSound()));
		PlaybackSessionAudioSource source =
			new(session);

		source.EnqueueLiveEvent(
			ChannelTarget.Virtual(42),
			[new StartNoteCommand(sourceId)]);
		float[] sounding = new float[1];
		source.Render(1, sounding);

		source.EnqueueLiveEvent(
			ChannelTarget.Virtual(42),
			[new NoteOffCommand()]);
		float[] released = new float[2];
		source.Render(2, released);

		sounding[0].Should().Be(1.0f);
		// A cut preserves the ordinary anti-click residue for the immediately
		// following frame, but the underlying indefinite voice is gone.
		released[0].Should().Be(1.0f);
		released[1].Should().Be(0.0f);
	}

	[Test]
	public void ScopedVirtualIdsOverlapAndScopedNoteOffAffectsOnlyOwner()
	{
		PlaybackSession session = CreateScopedSession();
		PlaybackSessionAudioSource source = new(session);
		source.EnqueueScopedEvent(10, ChannelTarget.Virtual(7),
			[new StartNoteCommand((ObjectId)7U)]);
		source.EnqueueScopedEvent(20, ChannelTarget.Virtual(7),
			[new StartNoteCommand((ObjectId)7U)]);
		float[] both = new float[1];
		source.Render(1, both);
		source.EnqueueScopedEvent(10, ChannelTarget.Virtual(7),
			[new NoteOffCommand()]);
		float[] remaining = new float[1];
		source.Render(1, remaining);
		Assert.That(both[0], Is.EqualTo(2f));
		Assert.That(remaining[0], Is.EqualTo(1f));
	}

	[Test]
	public void ScopedBroadcastTargetsOnlyPreexistingVoicesOfOwner()
	{
		PlaybackSession session = CreateScopedSession();
		PlaybackSessionAudioSource source = new(session);
		source.EnqueueScopedEvent(10, ChannelTarget.Virtual(3),
			[new StartNoteCommand((ObjectId)7U)]);
		source.EnqueueScopedEvent(20, ChannelTarget.Virtual(3),
			[new StartNoteCommand((ObjectId)7U)]);
		source.EnqueueScopedEvent(10, ChannelTarget.AllVirtualInScope,
			[new NoteOffCommand()]);
		float[] first = new float[1];
		source.Render(1, first);
		// Both starts and the broadcast are frame 0. No voice starts
		// strictly earlier than that broadcast.
		Assert.That(first[0], Is.EqualTo(2f));
		source.EnqueueScopedEvent(10, ChannelTarget.AllVirtualInScope,
			[new NoteOffCommand()]);
		float[] second = new float[1];
		source.Render(1, second);
		Assert.That(second[0], Is.EqualTo(1f));
	}

	[Test]
	public void GlobalVirtualBroadcastTargetsAllOwnersButNotFutureStarts()
	{
		PlaybackSession session = CreateScopedSession();
		PlaybackSessionAudioSource source = new(session);
		source.EnqueueScopedEvent(10, ChannelTarget.Virtual(3),
			[new StartNoteCommand((ObjectId)7U)]);
		source.EnqueueScopedEvent(20, ChannelTarget.Virtual(3),
			[new StartNoteCommand((ObjectId)7U)]);
		float[] first = new float[1];
		source.Render(1, first);
		source.EnqueueScopedEvent(10, ChannelTarget.AllVirtual,
			[new NoteOffCommand()]);
		source.EnqueueScopedEvent(30, ChannelTarget.Virtual(3),
			[new StartNoteCommand((ObjectId)7U)]);
		float[] second = new float[1];
		source.Render(1, second);
		Assert.That(first[0], Is.EqualTo(2f));
		Assert.That(second[0], Is.EqualTo(1f));
	}

	[Test]
	public void CancellingScopedVoicesDoesNotCutUnrelatedOwnerOrPreview()
	{
		PlaybackSession session = CreateScopedSession();
		PlaybackSessionAudioSource source = new(session);
		source.EnqueueScopedEvent(10, ChannelTarget.Virtual(5),
			[new StartNoteCommand((ObjectId)7U)]);
		source.EnqueueScopedEvent(20, ChannelTarget.Virtual(5),
			[new StartNoteCommand((ObjectId)7U)]);
		source.EnqueueLiveEvent(ChannelTarget.Virtual(5),
			[new StartNoteCommand((ObjectId)7U)]);
		float[] first = new float[1];
		source.Render(1, first);
		source.EnqueueCancelScope(10);
		float[] second = new float[3];
		source.Render(3, second);
		Assert.That(first[0], Is.EqualTo(3f));
		// Cutting the owner retains a one-frame anti-click tail;
		// afterward, only the unrelated owner and legacy preview remain.
		Assert.That(second[0], Is.EqualTo(3f));
		Assert.That(second[1], Is.EqualTo(2f));
		Assert.That(second[2], Is.EqualTo(2f));
	}

	private static PlaybackSession CreateScopedSession()
	{
		ObjectId sourceId = (ObjectId)7U;
		SampleDefinition definition = new(
			sourceId, "Loop", new ExternalAssetReference("loop.wav"))
		{
			Loop = new SampleLoop(SampleLoopMode.Forward, 0, 1),
		};
		return new PlaybackSession(
			new RenderContext(new RenderConfiguration(4,
				[new OutputChannelConfiguration(
					Vector3.Zero, positionalImportance: 0.0)])),
			new NoteScheduleBuilder().Freeze(),
			new Resolver(sourceId, new SampleSound(definition,
				new MemorySampleData(4, 1, [1.0f]))));
	}

	private sealed class InfiniteSound : ISound
	{
		public NoteConfigurationSnapshot SnapshotNoteConfiguration()
			=> NoteConfigurationSnapshot.Default;

		public SoundState CreateState()
			=> new InfiniteSoundState();

		public long? GetEndFrameExclusive(
			RenderContext context,
			SoundState state)
		{
			_ = context;
			_ = state;
			return null;
		}

		public void Render(
			RenderContext context,
			SoundState state,
			long startFrame,
			int frameCount,
			Span<float> destination)
		{
			_ = context;
			_ = state;
			_ = startFrame;
			for (int frame = 0; frame < frameCount; frame++)
				destination[frame] += 1.0f;
		}
	}

	private sealed class InfiniteSoundState : SoundState
	{
	}

	[Test]
	public void PreparedSamplePreviewUpdatesOnlyTargetedVoiceAndNewStartUsesPreparedRegion()
	{
		ObjectId id = (ObjectId)7U;
		var definition = new SampleDefinition(id, "Sample", new ExternalAssetReference("sample.wav"));
		var data = new MemorySampleData(4, 1, new float[] { 0,1,2,3,4,5,6,7 });
		definition.Loop = new SampleLoop(SampleLoopMode.Forward, 1, 5);
		var old = new SampleSound(definition, data);
		var context = new RenderContext(new RenderConfiguration(4,
			[new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0)]));
		var session = new PlaybackSession(context, new NoteScheduleBuilder().Freeze(), new Resolver(id, old));
		var first = ChannelTarget.Virtual(42);
		var second = ChannelTarget.Virtual(43);
		session.ApplyLiveEvent(first, [new StartSamplePreviewCommand(old, 1)]);
		session.Render(0, 6, new float[6]); // next old actual position = 2
		definition.Loop = new SampleLoop(SampleLoopMode.Forward, 2, 6);
		var next = new SampleSound(definition, data);
		session.ApplyLiveEvent(first, [new UpdateSamplePreviewCommand(next)]);
		var output = new float[2];
		session.Render(6, 2, output);
		Assert.That(output, Is.EqualTo(new float[] { 2, 3 }));
		definition.Region = new SampleRegion(3, 7);
		definition.Loop = new SampleLoop(SampleLoopMode.None, 0, 0);
		var newStart = new SampleSound(definition, data);
		session.ApplyLiveEvent(second, [new StartSamplePreviewCommand(newStart, 1)]);
		output = new float[2];
		session.Render(8, 2, output);
		Assert.That(output, Is.EqualTo(new float[] { 7, 9 })); // first:4,5 + second:3,4
		session.ApplyLiveEvent(first, [new NoteOffCommand()]);
		session.Render(10, 3, new float[3]); // second naturally ends
		session.ApplyLiveEvent(second, [new UpdateSamplePreviewCommand(next)]);
		output = new float[2];
		session.Render(13, 2, output);
		Assert.That(output, Is.EqualTo(new float[] { 0,0 }));
	}

	[Test]
	public void ExplicitPreviewPcmBatchPreservesPingPongPhasePitchAndOtherVoices()
	{
		ObjectId id = (ObjectId)7U;
		var definition = new SampleDefinition(id, "Sample", new ExternalAssetReference("sample.wav"));
		definition.Loop = new SampleLoop(SampleLoopMode.PingPong, 1, 5);
		var old = new SampleSound(definition, new MemorySampleData(4, 1, new float[] { 0,1,2,3,4,5,6,7 }));
		var next = new SampleSound(definition, new MemorySampleData(4, 1, new float[] { 100,101,102,103,104,105,106,107 }));
		var context = new RenderContext(new RenderConfiguration(4,
			[new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0)]));
		var session = new PlaybackSession(context, new NoteScheduleBuilder().Freeze(), new Resolver(id, old));
		session.ApplyLiveEvent(ChannelTarget.Virtual(42), [new StartSamplePreviewCommand(old, 1)]);
		session.ApplyLiveEvent(ChannelTarget.Virtual(43), [new StartSamplePreviewCommand(old, 2)]);
		session.ApplyLiveEvent(ChannelTarget.Virtual(44), [new StartSamplePreviewCommand(old, 1)]);
		session.Render(0, 4, new float[4]);
		// Ordinary region/loop updates still reject replacing the immutable data.
		session.ApplyLiveEvent(ChannelTarget.Virtual(42), [new UpdateSamplePreviewCommand(next)]);
		var oldFrame = new float[1];
		session.Render(4, 1, oldFrame);
		Assert.That(oldFrame, Is.EqualTo(new float[] { 10 })); // 4 + 2 + 4

		// First voice is on the backward leg at frame 5. Second voice
		// has twice its pitch; third is deliberately not part of the batch.
		session.ApplyLiveEvent(ChannelTarget.AllVirtual, [new ReplaceSamplePreviewPcmCommand(next, new uint[] { 42, 43, 99 })]);
		var output = new float[4];
		session.Render(5, 4, output);
		Assert.That(output, Is.EqualTo(new float[] { 210, 206, 204, 208 }));
		// An incompatible coordinate system cannot be adopted.
		definition.Loop = new SampleLoop(SampleLoopMode.Forward, 1, 5);
		var incompatible = new SampleSound(definition, new MemorySampleData(4, 1, new float[] { 200,201,202,203,204,205,206,207 }));
		session.ApplyLiveEvent(ChannelTarget.AllVirtual, [new ReplaceSamplePreviewPcmCommand(incompatible, new uint[] { 42, 43 })]);
		output = new float[1];
		session.Render(9, 1, output);
		Assert.That(output, Is.EqualTo(new float[] { 208 })); // 103 + 102 + 3
	}

	[Test]
	public void ExplicitPreviewPcmBatchDoesNotRecallExpiredOrCutNotes()
	{
		ObjectId id = (ObjectId)7U;
		var definition = new SampleDefinition(id, "Sample", new ExternalAssetReference("sample.wav"));
		var old = new SampleSound(definition, new MemorySampleData(4, 1, new float[] { 0, 1, 2, 3 }));
		var next = new SampleSound(definition, new MemorySampleData(4, 1, new float[] { 100,101,102,103 }));
		var context = new RenderContext(new RenderConfiguration(4,
			[new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0)]));
		var session = new PlaybackSession(context, new NoteScheduleBuilder().Freeze(), new Resolver(id, old));
		session.ApplyLiveEvent(ChannelTarget.Virtual(42), [new StartSamplePreviewCommand(old, 1)]);
		session.ApplyLiveEvent(ChannelTarget.Virtual(43), [new StartSamplePreviewCommand(old, 1)]);
		session.Render(0, 4, new float[4]);
		session.ApplyLiveEvent(ChannelTarget.Virtual(43), [new NoteCutCommand()]);
		session.ApplyLiveEvent(ChannelTarget.AllVirtual, [new ReplaceSamplePreviewPcmCommand(next, new uint[] { 42, 43, 44 })]);
		var output = new float[2];
		session.Render(4, 2, output);
		Assert.That(output, Is.EqualTo(new float[] { 0, 0 }));
	}

	private sealed class Resolver : ISoundResolver
	{
		private readonly ObjectId _id;
		private readonly ISound _sound;

		public Resolver(
			ObjectId id,
			ISound sound)
		{
			_id = id;
			_sound = sound;
		}

		public bool TryResolve(
			ObjectId sourceId,
			bool mixdown,
			out ISound? sound)
		{
			_ = mixdown;
			sound =
				sourceId == _id
					? _sound
					: null;
			return sound is not null;
		}
	}
}
