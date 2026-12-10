using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class BackgroundPlaybackControllerTests
{
	[Test]
	public async Task SequenceRequestCapturesSongBeforeWorkerProcessesIt()
	{
		SongDocument document = new();
		ObjectId sequenceId = (ObjectId)17U;
		BlockingFactory factory = new();
		TestBackend backend = new();
		using BackgroundPlaybackController controller =
			new(backend, factory);

		Task play =
			controller.PlayAsync(
				SequencePlaybackRequest.Create(
					document,
					sequenceId,
					new SequencePlaybackPosition(2, 7)));

		factory.WaitUntilEntered();
		document.Root.Name = "Edited after submit";
		factory.Release();
		await play;

		SequencePlaybackRequest request =
			factory.Requests.Should()
				.ContainSingle()
				.Subject.Should()
				.BeOfType<SequencePlaybackRequest>()
				.Subject;
		request.Snapshot.Document.Root.Name.Should().Be("Song");
		request.SequenceId.Should().Be(sequenceId);
		request.StartPosition.Should().Be(
			new SequencePlaybackPosition(2, 7));
	}

	[Test]
	public async Task WorkerCreatesPlaybackSourceOnDedicatedThread()
	{
		SongDocument document = new();
		RecordingFactory factory = new();
		TestBackend backend = new();
		using BackgroundPlaybackController controller =
			new(backend, factory);
		int callerThread = Environment.CurrentManagedThreadId;

		await controller.PlayAsync(
			PatternPlaybackRequest.Create(
				document,
				(ObjectId)5U,
				startRow: 3,
				repeat: true));

		factory.ThreadIds.Should().ContainSingle();
		factory.ThreadIds[0].Should().NotBe(callerThread);
		backend.Opened.Should().ContainSingle();
		backend.Opened[0].Started.Should().BeTrue();
	}

	[Test]
	public async Task NewPlayStopsAndDisposesPreviousSession()
	{
		RecordingFactory factory = new();
		TestBackend backend = new();
		using BackgroundPlaybackController controller =
			new(backend, factory);
		SongDocument document = new();

		await controller.PlayAsync(
			SequencePlaybackRequest.Create(
				document,
				(ObjectId)1U));
		TestSession first = backend.Opened.Should().ContainSingle().Subject;

		await controller.PlayAsync(
			SequencePlaybackRequest.Create(
				document,
				(ObjectId)2U));

		first.Stopped.Should().BeTrue();
		first.Disposed.Should().BeTrue();
		backend.Opened.Should().HaveCount(2);
		backend.Opened[1].Started.Should().BeTrue();
	}

	[Test]
	public async Task StopIsSafeWhenNothingIsPlayingAndStopsCurrentPlayback()
	{
		RecordingFactory factory = new();
		TestBackend backend = new();
		using BackgroundPlaybackController controller =
			new(backend, factory);
		SongDocument document = new();

		await controller.StopAsync();
		await controller.PlayAsync(
			SequencePlaybackRequest.Create(
				document,
				(ObjectId)1U));
		TestSession session = backend.Opened.Should().ContainSingle().Subject;

		await controller.StopAsync();
		await controller.StopAsync();

		session.Stopped.Should().BeTrue();
		session.Disposed.Should().BeTrue();
	}

	[Test]
	public async Task AdHocRequestCarriesImmutableScheduleAndSongSnapshot()
	{
		SongDocument document = new();
		NoteSchedule schedule =
			new NoteScheduleBuilder().Freeze();
		RecordingFactory factory = new();
		TestBackend backend = new();
		using BackgroundPlaybackController controller =
			new(backend, factory);

		await controller.PlayAsync(
			AdHocPlaybackRequest.Create(
				document,
				schedule));

		AdHocPlaybackRequest request =
			factory.Requests.Should()
				.ContainSingle()
				.Subject.Should()
				.BeOfType<AdHocPlaybackRequest>()
				.Subject;
		request.Schedule.Should().BeSameAs(schedule);
		request.Snapshot.Document.Should().NotBeSameAs(document);
	}

	[Test]
	public async Task SessionHealthCountersAndFaultsAreSnapshotAndResetAtStop()
	{
		RecordingFactory factory = new();
		TestBackend backend = new();
		using BackgroundPlaybackController controller = new(backend, factory);
		SongDocument document = new();

		await controller.PlayAsync(SequencePlaybackRequest.Create(
			document, (ObjectId)1U));
		PlaybackAudioHealthSnapshot first = controller.GetAudioHealth();
		first.IsActive.Should().BeTrue();
		first.UnderrunCount.Should().Be(0);
		backend.Opened[0].SetUnderruns(4);
		backend.Opened[0].SetFault(new InvalidOperationException("Render broke"));
		PlaybackAudioHealthSnapshot updated = controller.GetAudioHealth();
		updated.SessionId.Should().Be(first.SessionId);
		updated.UnderrunCount.Should().Be(4);
		updated.Fault.Should().BeOfType<InvalidOperationException>();

		await controller.StopAsync();
		PlaybackAudioHealthSnapshot stopped = controller.GetAudioHealth();
		stopped.IsActive.Should().BeFalse();
		stopped.SessionId.Should().BeGreaterThan(first.SessionId);
		stopped.Fault.Should().BeNull();

		await controller.PlayAsync(SequencePlaybackRequest.Create(
			document, (ObjectId)2U));
		PlaybackAudioHealthSnapshot second = controller.GetAudioHealth();
		second.IsActive.Should().BeTrue();
		second.SessionId.Should().BeGreaterThan(stopped.SessionId);
		second.UnderrunCount.Should().Be(0);
		second.Fault.Should().BeNull();
	}

	[Test]
	public async Task PersistentDeviceSurvivesReplacementStopAndNewSongUntilFormatChangeOrShutdown()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend();
		using var controller = new BackgroundPlaybackController(backend, factory);
		var document = new SongDocument();
		PlaybackRequest Request(SongDocument song) =>
			AdHocPlaybackRequest.Create(song, new NoteScheduleBuilder().Freeze());

		await controller.StopAsync();
		backend.Sessions.Should().BeEmpty();
		await controller.PlayAsync(Request(document));
		var session = backend.Sessions.Should().ContainSingle().Subject;
		var health = controller.GetAudioHealth();
		await controller.PlayAsync(Request(document));
		factory.Sources[0].Disposed.Should().BeTrue();
		session.Source.Should().BeSameAs(factory.Sources[1]);
		await controller.StopAsync();
		await controller.StopAsync();
		session.Source.Should().BeNull();
		session.IsRunning.Should().BeTrue();
		factory.Sources[1].Disposed.Should().BeTrue();
		controller.GetAudioHealth().SessionId.Should().Be(health.SessionId);
		await controller.PlayAsync(Request(new SongDocument()));
		backend.Sessions.Should().ContainSingle();
		session.Source.Should().BeSameAs(factory.Sources[2]);

		factory.Format = new AudioOutputFormat(44100, 2);
		await controller.PlayAsync(Request(document));
		session.Disposed.Should().BeTrue();
		factory.Sources[2].Disposed.Should().BeTrue();
		backend.Sessions.Should().HaveCount(2);
		controller.GetAudioHealth().SessionId.Should().BeGreaterThan(health.SessionId);
		controller.Dispose();
		backend.Sessions[1].Disposed.Should().BeTrue();
		factory.Sources[3].Disposed.Should().BeTrue();
	}

	[Test]
	public async Task ManualRowCommandsTargetExactInstalledRequestWithoutReplacingSource()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend();
		using var controller = new BackgroundPlaybackController(backend, factory);
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Rows")
		{ RowCount = 4, ChannelCount = 1 };
		document.Add(pattern);
		var first = ManualPatternPlaybackRequest.Create(document, pattern.Id, 0);
		var replacement = ManualPatternPlaybackRequest.Create(document, pattern.Id, 1);
		await controller.PlayAsync(first);
		var source = factory.Sources[0];
		var session = backend.Sessions.Should().ContainSingle().Subject;
		await controller.SendManualRowAsync(first, 1);
		var capture = pattern.CaptureRow(2, 0);
		await controller.SendManualRowAsync(first, 2, selectedChannel: 0, patternId: pattern.Id, sequenceEntryIndex: 7, capture: capture);
		source.Rows.Should().Equal(1, 2);
		source.SelectedChannels.Should().Equal(new int?[] { null, 0 });
		source.Occurrences.Should().Equal((null, null), ((ObjectId?)pattern.Id, (int?)7));
		source.Captures.Should().Equal(null, capture);
		factory.Sources.Should().ContainSingle();
		session.Source.Should().BeSameAs(source);
		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		await controller.SendManualRowAsync(first, 3, new LiveEventTiming(0, cancelled.Token));
		source.Rows.Should().Equal(1, 2);
		await controller.PlayAsync(replacement);
		await controller.SendManualRowAsync(first, 3);
		await controller.SendManualRowAsync(replacement, 2);
		source.Disposed.Should().BeTrue();
		factory.Sources[1].Rows.Should().Equal(2);
		backend.Sessions.Should().ContainSingle();
		await controller.StopAsync();
		await controller.SendManualRowAsync(replacement, 3);
		factory.Sources[1].Rows.Should().Equal(2);
		session.Source.Should().BeNull();
	}

	[Test]
	public async Task FailedPreparationLeavesPersistentDeviceRunningWithSilence()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend();
		using var controller = new BackgroundPlaybackController(backend, factory);
		var request = AdHocPlaybackRequest.Create(new SongDocument(), new NoteScheduleBuilder().Freeze());
		await controller.PlayAsync(request);
		factory.Fail = true;
		Func<Task> fail = () => controller.PlayAsync(request);
		await fail.Should().ThrowAsync<InvalidOperationException>();
		var session = backend.Sessions.Should().ContainSingle().Subject;
		session.IsRunning.Should().BeTrue();
		session.Source.Should().BeNull();
		factory.Sources[0].Disposed.Should().BeTrue();
		factory.Fail = false;
		await controller.PlayAsync(request);
		backend.Sessions.Should().ContainSingle();
		session.Source.Should().BeSameAs(factory.Sources[1]);
	}

	[TestCase(44100)]
	[TestCase(48000)]
	[TestCase(96000)]
	public void IdleClockUsesRequestedFramesNotChannelsOrWallTime(int rate)
	{
		var clock = new AudioOutputIdleClock(rate);
		clock.ObserveRequest(20 * rate, true).Should().BeFalse();
		clock.ObserveRequest(10 * rate - 1, false).Should().BeFalse();
		clock.IsPauseDue.Should().BeFalse();
		clock.ObserveRequest(1, false).Should().BeTrue();
		clock.IsPauseDue.Should().BeTrue();
		clock.RequestedFrames.Should().Be(30L * rate);
		clock.LastSourceFrame.Should().Be(20L * rate);
		clock.ObserveRequest(128, false).Should().BeFalse();
		clock.ObserveRequest(128, true).Should().BeFalse();
		clock.IsPauseDue.Should().BeFalse();
		clock.ObserveRequest(10 * rate, false).Should().BeTrue();
		clock.RequestedFrames.Should().Be(40L * rate + 256);
		clock.LastSourceFrame.Should().Be(30L * rate + 256);
	}

	[Test]
	public async Task ConsumerFrameThresholdPausesOnlyDetachedSourceAndResumesSameDevice()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend();
		using var controller = new BackgroundPlaybackController(backend, factory);
		var request = AdHocPlaybackRequest.Create(new SongDocument(), new NoteScheduleBuilder().Freeze());
		await controller.PlayAsync(request);
		var session = backend.Sessions.Should().ContainSingle().Subject;
		var id = controller.GetAudioHealth().SessionId;
		// This source renders only zeroes but remains attached.
		session.RequestFrames(20 * session.Format.SampleRate);
		session.Stops.Should().Be(0);
		await controller.StopAsync();
		session.Source.Should().BeNull();
		session.RequestFrames(10 * session.Format.SampleRate - 1);
		// No wall-clock deadline. No additional consumer frames, no pause.
		await Task.Delay(150);
		session.Stops.Should().Be(0);
		session.RequestFrames(1);
		Assert.That(SpinWait.SpinUntil(() => !session.IsRunning,
			TimeSpan.FromSeconds(5)), Is.True);
		session.Stops.Should().Be(1);
		session.Disposed.Should().BeFalse();
		await controller.StopAsync();
		session.Stops.Should().Be(1);
		await controller.PlayAsync(request);
		backend.Sessions.Should().ContainSingle();
		session.IsRunning.Should().BeTrue();
		session.Starts.Should().Be(2);
		controller.GetAudioHealth().SessionId.Should().Be(id);
		session.RequestFrames(20 * session.Format.SampleRate);
		session.Stops.Should().Be(1);
		await controller.StopAsync();
		session.RequestFrames(10 * session.Format.SampleRate);
		Assert.That(SpinWait.SpinUntil(() => session.Stops == 2,
			TimeSpan.FromSeconds(5)), Is.True);
	}

	[Test]
	public async Task AttachedIdleManualRequestWakesSameSourceAndIgnoresStaleInput()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend { SupportsAttachedIdle = true };
		using var controller = new BackgroundPlaybackController(backend, factory);
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Rows")
		{ RowCount = 4, ChannelCount = 1 };
		document.Add(pattern);
		var request = ManualPatternPlaybackRequest.Create(document, pattern.Id, 0);
		var stale = ManualPatternPlaybackRequest.Create(document, pattern.Id, 1);
		await controller.PlayAsync(request);
		var session = backend.Sessions.Should().ContainSingle().Subject;
		var source = factory.Sources[0];
		session.RequestFrames(10 * session.Format.SampleRate, quiescent: true);
		Assert.That(SpinWait.SpinUntil(() => !controller.IsActive, TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(session.Source, Is.SameAs(source));
		Assert.That(source.Disposed, Is.False);
		await controller.SendManualRowAsync(stale, 1);
		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		await controller.SendManualRowAsync(request, 1, new LiveEventTiming(0, cancelled.Token));
		Assert.That(session.InputWakes, Is.Zero);
		Assert.That(controller.IsActive, Is.False);
		await controller.SendManualRowAsync(request, 2);
		Assert.That(controller.IsActive, Is.True);
		Assert.That(session.InputWakes, Is.EqualTo(1));
		Assert.That(source.Rows, Is.EqualTo(new[] { 2 }));
		Assert.That(session.Starts, Is.EqualTo(2));
		Assert.That(session.IsIdlePauseDue, Is.False);
		Assert.That(session.Source, Is.SameAs(source));
		factory.Sources.Should().ContainSingle();
		backend.Sessions.Should().ContainSingle();
		session.RequestFrames(10 * session.Format.SampleRate - 1, quiescent: true);
		await controller.SendManualRowAsync(request, 3);
		session.RequestFrames(1, quiescent: true);
		Assert.That(controller.IsActive, Is.True, "Accepted input resets stale idle readiness.");
	}

	[Test]
	public async Task IdleThresholdDuringTemporaryPauseRevokesPendingResume()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend { SupportsAttachedIdle = true };
		using var controller = new BackgroundPlaybackController(backend, factory);
		var request = AdHocPlaybackRequest.Create(new SongDocument(), new NoteScheduleBuilder().Freeze());
		await controller.PlayAsync(request);
		var session = backend.Sessions.Should().ContainSingle().Subject;
		var id = controller.GetAudioHealth().SessionId;
		// Model a threshold reached by the last native consumption just
		// before a concurrent editor pause, but observed by maintenance
		// only after physical consumption is suspended.
		session.BeginTemporaryPause();
		Assert.That(session.IsRunning, Is.False);
		session.RequestFrames(10 * session.Format.SampleRate, quiescent: true);
		Assert.That(SpinWait.SpinUntil(() => session.Stops == 1 && !controller.IsActive,
			TimeSpan.FromSeconds(5)), Is.True);
		session.EndTemporaryPause();
		Assert.That(session.IsRunning, Is.False);
		Assert.That(controller.IsActive, Is.False);
		await controller.PlayAsync(request);
		Assert.That(session.IsIdlePauseDue, Is.False);
		Assert.That(session.IsRunning, Is.True);
		Assert.That(controller.IsActive, Is.True);
		Assert.That(session.Stops, Is.EqualTo(1));
		Assert.That(controller.GetAudioHealth().SessionId, Is.EqualTo(id));
		backend.Sessions.Should().ContainSingle();
	}

	[Test]
	public async Task PhysicalActivitySpansLogicalDetachAndIdlePauseWithoutReopening()
	{
		var factory = new DisposableFactory();
		var backend = new PersistentBackend();
		using var controller = new BackgroundPlaybackController(backend, factory);
		var request = AdHocPlaybackRequest.Create(new SongDocument(), new NoteScheduleBuilder().Freeze());
		var changes = new System.Collections.Concurrent.ConcurrentQueue<bool>();
		controller.IsActiveChanged += (_, _) => changes.Enqueue(controller.IsActive);
		Assert.That(controller.IsActive, Is.False);
		await controller.PlayAsync(request);
		var session = backend.Sessions.Should().ContainSingle().Subject;
		Assert.That(controller.IsActive, Is.True);
		await controller.StopAsync();
		Assert.That(controller.IsActive, Is.True, "Logical stop is not physical pause.");
		session.RequestFrames(10 * session.Format.SampleRate);
		Assert.That(SpinWait.SpinUntil(() => changes.Count == 2,
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(controller.IsActive, Is.False);
		await controller.PlayAsync(request);
		Assert.That(controller.IsActive, Is.True);
		await controller.PlayAsync(request);
		Assert.That(controller.IsActive, Is.True);
		backend.Sessions.Should().ContainSingle();
		controller.Dispose();
		Assert.That(controller.IsActive, Is.False);
		Assert.That(changes.ToArray(), Is.EqualTo(new[] { true, false, true, false }));
	}

	[Test]
	public async Task NaturalCompletionRetiresSourceWithoutDiscardingFinalPcmThenPauses()
	{
		var factory = new DisposableFactory { CanComplete = true };
		var backend = new PersistentBackend();
		using var controller = new BackgroundPlaybackController(backend, factory);
		var request = AdHocPlaybackRequest.Create(new SongDocument(), new NoteScheduleBuilder().Freeze());
		await controller.PlayAsync(request);
		var session = backend.Sessions.Should().ContainSingle().Subject;
		var source = factory.Sources[0];
		source.Complete();
		Assert.That(SpinWait.SpinUntil(() => ReferenceEquals(controller.LastCompletedRequest, request),
			TimeSpan.FromSeconds(5)), Is.True);
		session.Source.Should().BeNull();
		session.PreservedFinalPcm.Should().BeTrue();
		source.Disposed.Should().BeTrue();
		session.RequestFrames(10 * session.Format.SampleRate);
		Assert.That(SpinWait.SpinUntil(() => !session.IsRunning,
			TimeSpan.FromSeconds(5)), Is.True);
		await controller.PlayAsync(request);
		controller.LastCompletedRequest.Should().BeNull();
		backend.Sessions.Should().ContainSingle();
		session.IsRunning.Should().BeTrue();
	}

	private sealed class DisposableFactory : IBackgroundPlaybackSourceFactory
	{
		public List<DisposableSource> Sources { get; } = [];
		public AudioOutputFormat Format { get; set; } = new(48000, 2);
		public bool Fail { get; set; }
		public bool CanComplete { get; set; }
		public IAudioOutputSource Create(PlaybackRequest request)
		{
			if (Fail) throw new InvalidOperationException("Preparation failed");
			var source = new DisposableSource(Format, CanComplete);
			Sources.Add(source);
			return source;
		}
	}

	private sealed class DisposableSource(AudioOutputFormat format, bool canComplete) : IManualPatternAudioOutputSource, INaturalPlaybackCompletion, IDisposable
	{
		public List<int> Rows { get; } = [];
		public List<int?> SelectedChannels { get; } = [];
		public List<(ObjectId? Pattern, int? Order)> Occurrences { get; } = [];
		public List<DataPatternDefinition.CapturedRow?> Captures { get; } = [];
		public void EnqueueManualRow(int row, LiveEventTiming? timing = null, int? selectedChannel = null,
			ObjectId? patternId = null, int? sequenceEntryIndex = null,
			DataPatternDefinition.CapturedRow? capture = null)
		{
			Rows.Add(row);
			SelectedChannels.Add(selectedChannel);
			Occurrences.Add((patternId, sequenceEntryIndex));
			Captures.Add(capture);
		}
		private int _complete;
		public bool CanCompleteNaturally => canComplete;
		public bool IsPlaybackComplete => Volatile.Read(ref _complete) != 0;
		public void Complete() => Volatile.Write(ref _complete, 1);
		public AudioOutputFormat Format => format;
		public bool Disposed { get; private set; }
		public void Render(int frames, Span<float> destination) => destination.Clear();
		public void Dispose() => Disposed = true;
	}

	private sealed class PersistentBackend : IAudioOutputBackend
	{
		public List<PersistentSession> Sessions { get; } = [];
		public bool SupportsAttachedIdle { get; set; }
		public IAudioOutputSession Open(AudioOutputFormat format, IAudioOutputSource source)
		{
			var session = new PersistentSession(format, source) { SupportsAttachedIdle = SupportsAttachedIdle };
			Sessions.Add(session);
			return session;
		}
		public void Dispose() { }
	}

	private sealed class PersistentSession(AudioOutputFormat format, IAudioOutputSource source)
		: IAttachedIdleAudioOutputSession
	{
		public bool SupportsAttachedIdle { get; init; }
		public int InputWakes { get; private set; }
		public void NotifyInput()
		{
			InputWakes++;
			_clock.ObserveAttachment();
			if (!IsRunning) Start();
		}
		private readonly AudioOutputIdleClock _clock = new(format.SampleRate);
		private Action? _idleThresholdReached;
		public bool IsIdlePauseDue => _clock.IsPauseDue;
		public Action? IdleThresholdReached { set => Volatile.Write(ref _idleThresholdReached, value); }
		public void RequestFrames(int count, bool quiescent = false)
		{
			if (_clock.ObserveRequest(count, Source is not null && !quiescent))
				Volatile.Read(ref _idleThresholdReached)?.Invoke();
		}
		public AudioOutputFormat Format => format;
		public IAudioOutputSource? Source { get; private set; } = source;
		private int _running, _starts, _stops, _temporaryResume;
		public void BeginTemporaryPause()
		{
			Volatile.Write(ref _temporaryResume, 1);
			Volatile.Write(ref _running, 0);
		}
		public void EndTemporaryPause()
		{
			if (Interlocked.Exchange(ref _temporaryResume, 0) != 0)
				Volatile.Write(ref _running, 1);
		}
		public bool IsRunning => Volatile.Read(ref _running) != 0;
		public int Starts => Volatile.Read(ref _starts);
		public int Stops => Volatile.Read(ref _stops);
		public bool Disposed { get; private set; }
		public Exception? Fault => null;
		public bool PreservedFinalPcm { get; private set; }
		public void ReplaceSource(IAudioOutputSource? replacement, bool preserveBufferedAudio = false)
		{
			PreservedFinalPcm = preserveBufferedAudio;
			if (Source is DisposableSource old) old.Disposed.Should().BeFalse();
			Source = replacement;
			// Native delivery resets readiness at attachment, before the
			// next consumer observation. Mirror that contract here.
			if (SupportsAttachedIdle && replacement is not null)
				_clock.ObserveAttachment();
		}
		public void Start() { Interlocked.Increment(ref _starts); Volatile.Write(ref _running, 1); }
		public void Stop()
		{
			Volatile.Write(ref _temporaryResume, 0);
			Volatile.Write(ref _running, 0);
			Interlocked.Increment(ref _stops);
		}
		public void Dispose() { Disposed = true; Source = null; }
	}

	private sealed class RecordingFactory
		: IBackgroundPlaybackSourceFactory
	{
		public List<PlaybackRequest> Requests { get; } = [];
		public List<int> ThreadIds { get; } = [];

		public IAudioOutputSource Create(
			PlaybackRequest request)
		{
			Requests.Add(request);
			ThreadIds.Add(Environment.CurrentManagedThreadId);
			return new SilentSource();
		}
	}

	private sealed class BlockingFactory
		: IBackgroundPlaybackSourceFactory
	{
		private readonly ManualResetEventSlim _entered = new();
		private readonly ManualResetEventSlim _release = new();

		public List<PlaybackRequest> Requests { get; } = [];

		public IAudioOutputSource Create(
			PlaybackRequest request)
		{
			Requests.Add(request);
			_entered.Set();
			_release.Wait();
			return new SilentSource();
		}

		public void WaitUntilEntered()
			=> _entered.Wait();

		public void Release()
			=> _release.Set();
	}

	private sealed class SilentSource : IAudioOutputSource
	{
		public AudioOutputFormat Format => new(48000, 2);

		public void Render(
			int frameCount,
			Span<float> destination)
			=> destination.Clear();
	}

	private sealed class TestBackend : IAudioOutputBackend
	{
		public List<TestSession> Opened { get; } = [];

		public IAudioOutputSession Open(
			AudioOutputFormat format,
			IAudioOutputSource source)
		{
			TestSession session = new(format);
			Opened.Add(session);
			return session;
		}

		public void Dispose()
		{
		}
	}

	private sealed class TestSession :
		IAudioOutputSession, IAudioOutputUnderrunCounter
	{
		public TestSession(AudioOutputFormat format)
			=> Format = format;

		public AudioOutputFormat Format { get; }
		public bool IsRunning => Started && !Stopped;
		private long _underruns;
		private Exception? _fault;
		public long UnderrunCount => Interlocked.Read(ref _underruns);
		public Exception? Fault => Volatile.Read(ref _fault);
		public void SetUnderruns(long count) =>
			Interlocked.Exchange(ref _underruns, count);
		public void SetFault(Exception fault) =>
			Volatile.Write(ref _fault, fault);
		public bool Started { get; private set; }
		public bool Stopped { get; private set; }
		public bool Disposed { get; private set; }

		public void Start()
			=> Started = true;

		public void Stop()
			=> Stopped = true;

		public void Dispose()
			=> Disposed = true;
	}
}
