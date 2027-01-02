using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using AwesomeAssertions;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Playback;
using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class PlaybackPositionTimelineTests
{
	[Test]
	public void FiniteTimelineSelectsCurrentRowAndClearsAtLogicalEnd()
	{
		ObjectId patternId = (ObjectId)7U;
		PlaybackPositionTimeline timeline =
			new(
				[
					new PlaybackPositionTimelineEntry(
						TimeSpan.Zero,
						new PlaybackPatternPosition(
							patternId,
							0,
							null,
							null)),
					new PlaybackPositionTimelineEntry(
						TimeSpan.FromMilliseconds(120),
						new PlaybackPatternPosition(
							patternId,
							1,
							null,
							null)),
				],
				TimeSpan.FromMilliseconds(240),
				repeat: false);

		timeline.GetPositionAt(TimeSpan.Zero)!.PatternRow
			.Should().Be(0);
		timeline.GetPositionAt(TimeSpan.FromMilliseconds(119))!.PatternRow
			.Should().Be(0);
		timeline.GetPositionAt(TimeSpan.FromMilliseconds(120))!.PatternRow
			.Should().Be(1);
		timeline.GetPositionAt(TimeSpan.FromMilliseconds(239))!.PatternRow
			.Should().Be(1);
		timeline.GetPositionAt(TimeSpan.FromMilliseconds(240))
			.Should().BeNull();
	}

	[Test]
	public void RepeatingTimelineWrapsAtCycleDuration()
	{
		ObjectId patternId = (ObjectId)7U;
		PlaybackPositionTimeline timeline =
			new(
				[
					new PlaybackPositionTimelineEntry(
						TimeSpan.Zero,
						new PlaybackPatternPosition(
							patternId,
							0,
							null,
							null)),
					new PlaybackPositionTimelineEntry(
						TimeSpan.FromMilliseconds(120),
						new PlaybackPatternPosition(
							patternId,
							1,
							null,
							null)),
				],
				TimeSpan.FromMilliseconds(240),
				repeat: true);

		timeline.GetPositionAt(TimeSpan.FromMilliseconds(250))!.PatternRow
			.Should().Be(0);
		timeline.GetPositionAt(TimeSpan.FromMilliseconds(370))!.PatternRow
			.Should().Be(1);
	}

	[Test]
	public async Task TransportPublishesInitialPositionAndClearsImmediatelyOnStop()
	{
		SongDocument document = new();
		ObjectId patternId = document.AllocateObjectId();
		document.Add(
			new DataPatternDefinition(
				patternId,
				"Pattern"));

		TimelineFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport =
			new(
				backend,
				factory);
		List<PlaybackPatternPosition?> positions = [];
		transport.PlaybackPositionChanged +=
			(_, e) => positions.Add(e.Position);

		await transport.PlayPatternAsync(
			document,
			patternId,
			repeat: true);

		transport.CurrentPlaybackPosition.Should().Be(
			new PlaybackPatternPosition(
				patternId,
				0,
				null,
				null));
		positions.Should().ContainSingle()
			.Which.Should().Be(
				transport.CurrentPlaybackPosition);

		await transport.StopAsync();

		transport.CurrentPlaybackPosition.Should().BeNull();
		positions.Should().HaveCount(2);
		positions[^1].Should().BeNull();
	}

	[Test]
	public async Task CoherentPresentationRetainsExactCursorStartAndRetiresAcrossEqualCoordinates()
	{
		SongDocument first = new(), second = new();
		ObjectId id = first.AllocateObjectId();
		first.Add(new DataPatternDefinition(id, "First"));
		second.Add(new DataPatternDefinition(second.AllocateObjectId(), "Second"));
		using var lazy = new LazySongPlaybackTransport(() => new SongPlaybackTransport(new TestBackend(), new TimelineFactory()));
		int invalidations = 0;
		lazy.PlaybackPresentationInvalidated += (_, _) => invalidations++;
		Assert.That(lazy.CurrentPlaybackPresentation, Is.EqualTo(default(PlaybackPresentationState)));
		await lazy.PlayFromCursorAsync(first, new PatternPlaybackStartLocation(id, 0), 101);
		var initial = lazy.CurrentPlaybackPresentation;
		Assert.Multiple(() =>
		{
			Assert.That(initial.Snapshot.SourceDocument, Is.SameAs(first));
			Assert.That(initial.CursorStartId, Is.EqualTo(101));
			Assert.That(initial.Position, Is.EqualTo(new PlaybackPatternPosition(id, 0, null, null)));
		});
		await lazy.PlayFromCursorAsync(second, new PatternPlaybackStartLocation(id, 0), 102);
		var replaced = lazy.CurrentPlaybackPresentation;
		Assert.Multiple(() =>
		{
			Assert.That(replaced.Snapshot.SourceDocument, Is.SameAs(second));
			Assert.That(replaced.CursorStartId, Is.EqualTo(102));
			Assert.That(replaced.TimelineId, Is.GreaterThan(initial.TimelineId));
			Assert.That(replaced.Position, Is.EqualTo(initial.Position));
			Assert.That(replaced.PositionVersion, Is.GreaterThan(initial.PositionVersion));
		});
		await lazy.StopAsync();
		var stopped = lazy.CurrentPlaybackPresentation;
		Assert.Multiple(() =>
		{
			Assert.That(stopped.Position, Is.Null);
			Assert.That(stopped.CursorStartId, Is.Null);
			Assert.That(stopped.Snapshot.IsActive, Is.False);
			Assert.That(stopped.TimelineId, Is.GreaterThan(replaced.TimelineId));
			Assert.That(invalidations, Is.GreaterThanOrEqualTo(4));
		});
	}

	private sealed class TimelineFactory
		: IBackgroundPlaybackSourceFactory,
			IPlaybackPositionTimelineProvider
	{
		private PlaybackRequest? _request;
		private PlaybackPositionTimeline? _timeline;

		public IAudioOutputSource Create(
			PlaybackRequest request)
		{
			_request = request;
			if (request is PatternPlaybackRequest pattern)
			{
				_timeline =
					new PlaybackPositionTimeline(
						[
							new PlaybackPositionTimelineEntry(
								TimeSpan.Zero,
								new PlaybackPatternPosition(
									pattern.PatternId,
									0,
									null,
									null)),
						],
						TimeSpan.FromSeconds(10),
						pattern.Repeat);
			}
			return new SilentSource();
		}

		public bool TryTakePlaybackPositionTimeline(
			PlaybackRequest request,
			out PlaybackPositionTimeline? timeline)
		{
			if (!ReferenceEquals(
				request,
				_request))
			{
				timeline = null;
				return false;
			}

			timeline = _timeline;
			_request = null;
			_timeline = null;
			return timeline is not null;
		}
	}

	private sealed class SilentSource : IAudioOutputSource
	{
		public AudioOutputFormat Format =>
			new(48000, 2);

		public void Render(
			int frameCount,
			Span<float> destination)
			=> destination.Clear();
	}

	private sealed class TestBackend : IAudioOutputBackend
	{
		public IAudioOutputSession Open(
			AudioOutputFormat format,
			IAudioOutputSource source)
			=> new TestSession(format);

		public void Dispose()
		{
		}
	}

	private sealed class TestSession : IAudioOutputSession
	{
		public TestSession(
			AudioOutputFormat format)
			=> Format = format;

		public AudioOutputFormat Format { get; }
		public bool IsRunning { get; private set; }
		public Exception? Fault => null;

		public void Start()
			=> IsRunning = true;

		public void Stop()
			=> IsRunning = false;

		public void Dispose()
		{
		}
	}
}
