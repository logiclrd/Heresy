using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using AwesomeAssertions;

using Heresy.Core.Diagnostics;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class LazySongPlaybackTransportTests
{
	[Test]
	public async Task ActivitySubscriptionAndReadDoNotCreateAudioAndForwardChanges()
	{
		ProbeTransport? probe = null;
		int created = 0;
		using var lazy = new LazySongPlaybackTransport(() =>
		{
			created++;
			return probe = new ProbeTransport();
		});
		List<bool> changes = [];
		EventHandler handler = (_, _) => changes.Add(lazy.IsActive);
		lazy.IsActiveChanged += handler;
		Assert.That(lazy.IsActive, Is.False);
		Assert.That(created, Is.Zero);
		await lazy.PlayPatternAsync(new SongDocument(), (ObjectId)1U);
		probe!.SetActive(true);
		probe.SetActive(true);
		probe.SetActive(false);
		Assert.That(changes, Is.EqualTo(new[] { true, false }));
		lazy.IsActiveChanged -= handler;
		probe.SetActive(true);
		Assert.That(lazy.IsActive, Is.True);
		Assert.That(changes, Has.Count.EqualTo(2));
		lazy.Dispose();
		Assert.That(lazy.IsActive, Is.False);
	}

	[Test]
	public async Task StopBeforePlaybackDoesNotCreateInnerTransport()
	{
		int created = 0;
		using LazySongPlaybackTransport transport =
			new(
				() =>
				{
					created++;
					return new ProbeTransport();
				});

		transport.CurrentPreparation.Should().BeNull("polling progress must not initialize audio");
		await transport.StopAsync();

		created.Should().Be(0);
	}

	[Test]
	public async Task ManualRowsForwardOccurrenceAndTimestampThroughLazyFacade()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using var lazy = new LazySongPlaybackTransport(() =>
		{
			created++;
			return probe = new ProbeTransport();
		});
		IManualPatternPlaybackTransport manual = lazy;
		created.Should().Be(0);
		var document = new SongDocument();
		await manual.AuditionPatternRowAsync(document, (ObjectId)2U, 3,
			(ObjectId)4U, 5, 123L, selectedChannel: 1);
		var pattern = new DataPatternDefinition((ObjectId)2U, "Chord");
		var capture = pattern.CaptureChannels(4, [0, 1]);
		await manual.AuditionPatternRowAsync(document, (ObjectId)2U, 4,
			(ObjectId)4U, 5, 456L, capture: capture);
		created.Should().Be(1);
		probe!.ManualRows.Should().Equal(
			(document, (ObjectId)2U, 3, (ObjectId?)4U, (int?)5, (long?)123L, (int?)1),
			(document, (ObjectId)2U, 4, (ObjectId?)4U, (int?)5, (long?)456L, (int?)null));
		probe.Captures.Should().Equal(null, capture);
		probe.PatternCalls.Should().Be(0);
	}

	[Test]
	public async Task FirstPlayCreatesAndReusesInnerTransport()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using LazySongPlaybackTransport transport =
			new(
				() =>
				{
					created++;
					probe = new ProbeTransport();
					return probe;
				});
		SongDocument document = new();
		ObjectId patternId = (ObjectId)1U;

		await transport.PlayPatternAsync(
			document,
			patternId,
			repeat: true);
		await transport.StopAsync();

		created.Should().Be(1);
		probe!.PatternCalls.Should().Be(1);
		probe.StopCalls.Should().Be(1);
	}

	[Test]
	public async Task DiagnosticsSubscribedBeforeLazyInitializationAreForwarded()
	{
		ProbeTransport? probe = null;
		int created = 0;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			probe = new ProbeTransport();
			return probe;
		});
		List<PlaybackRuntimeDiagnosticsEventArgs> received = [];
		EventHandler<PlaybackRuntimeDiagnosticsEventArgs> handler =
			(_, e) => received.Add(e);
		((IPlaybackRuntimeDiagnosticsTransport)lazy).RuntimeDiagnostics += handler;
		created.Should().Be(0);

		await lazy.PlayPatternAsync(new SongDocument(), (ObjectId)1U);
		probe!.EmitDiagnostic();
		received.Should().ContainSingle();
		received[0].Diagnostics[0].Code.Should().Be("HRSEQ001");

		((IPlaybackRuntimeDiagnosticsTransport)lazy).RuntimeDiagnostics -= handler;
		probe.EmitDiagnostic();
		received.Should().ContainSingle();
	}

	[Test]
	public async Task HealthSubscriberSurvivesLazyCreationAndCanBeRemoved()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			probe = new ProbeTransport();
			return probe;
		});
		List<PlaybackAudioHealthChangedEventArgs> received = [];
		EventHandler<PlaybackAudioHealthChangedEventArgs> handler =
			(_, e) => received.Add(e);
		((IPlaybackAudioHealthTransport)lazy).AudioHealthChanged += handler;
		created.Should().Be(0);
		await lazy.PlayPatternAsync(new SongDocument(), (ObjectId)1U);
		probe!.EmitHealth();
		received.Should().ContainSingle();
		received[0].UnderrunCount.Should().Be(2);

		((IPlaybackAudioHealthTransport)lazy).AudioHealthChanged -= handler;
		probe.EmitHealth();
		received.Should().ContainSingle();
	}

	[Test]
	public async Task SnapshotSubscribersSurviveLazyInitializationWithoutEagerAudio()
	{
		ProbeTransport? probe = null;
		int created = 0;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			probe = new ProbeTransport();
			return probe;
		});
		List<PlaybackSnapshotInfo> received = [];
		EventHandler<PlaybackSnapshotChangedEventArgs> handler =
			(_, e) => received.Add(e.Snapshot);
		IPlaybackSnapshotTransport snapshot = lazy;
		snapshot.PlaybackSnapshotChanged += handler;
		snapshot.CurrentPlaybackSnapshot.IsActive.Should().BeFalse();
		created.Should().Be(0);
		await lazy.PlayPatternAsync(new SongDocument(), (ObjectId)1U);
		probe!.EmitSnapshot();
		received.Should().ContainSingle();
		received[0].IsActive.Should().BeTrue();
		snapshot.CurrentPlaybackSnapshot.IsActive.Should().BeTrue();
		snapshot.PlaybackSnapshotChanged -= handler;
		probe.EmitSnapshot();
		received.Should().ContainSingle();
	}

	[Test]
	public async Task SharedObjectNotificationPreservesLazinessAndForwardsToRunningTransport()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			return probe = new ProbeTransport();
		});
		SongDocument document = new();
		ObjectId filterId = (ObjectId)24U;

		await ((ILiveSynthEditTransport)lazy)
			.PublishSharedObjectEditAsync(document, filterId);
		created.Should().Be(0,
			"a shared definition edit with no existing audio must not create playback");

		await lazy.PlayPatternAsync(document, (ObjectId)1U);
		await ((ILiveSynthEditTransport)lazy)
			.PublishSharedObjectEditAsync(document, filterId);
		created.Should().Be(1);
		probe!.SharedPublished.Should().Equal(filterId);
	}

	[Test]
	public async Task F6EditorTracePassesThroughLazyDesktopFacadeWithoutNormalFallback()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			return probe = new ProbeTransport();
		});
		IEditorSequencePlaybackTransport editor = lazy;
		created.Should().Be(0,
			"the interface check itself must not initialize the audio system");

		long session = EditorCallsiteSessionIds.Next();
		SongDocument song = new();
		await editor.PlayEditorSequenceAsync(song, (ObjectId)2U, session);

		created.Should().Be(1);
		probe!.EditorSequenceId.Should().Be((ObjectId)2U);
		probe.EditorTraceId.Should().Be(session);
		probe.SequenceCalls.Should().Be(0,
			"normal playback loses the editor-only callsite metadata");

		await lazy.PlaySequenceAsync(song, (ObjectId)2U);
		probe.SequenceCalls.Should().Be(1);
	}

	[Test]
	public async Task F6PatternTraceForwardsThroughLazyFacadeWithoutNormalFallback()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			return probe = new ProbeTransport();
		});
		IEditorPatternPlaybackTransport editor = lazy;
		created.Should().Be(0);
		long session = EditorCallsiteSessionIds.Next();
		SongDocument song = new();
		await editor.PlayEditorPatternAsync(song, (ObjectId)5U, session);
		created.Should().Be(1);
		probe!.EditorPatternId.Should().Be((ObjectId)5U);
		probe.EditorPatternSession.Should().Be(session);
		probe.PatternCalls.Should().Be(0);
		await lazy.PlayPatternAsync(song, (ObjectId)5U);
		probe.PatternCalls.Should().Be(1);
	}

	[Test]
	public async Task DeactivationPreservesLazinessAndForwardsWhenActive()
	{
		int created = 0;
		ProbeTransport? probe = null;
		using LazySongPlaybackTransport lazy = new(() =>
		{
			created++;
			return probe = new ProbeTransport();
		});
		IEditorCallsiteTraceLifecycleTransport lifecycle = lazy;
		long session = EditorCallsiteSessionIds.Next();
		Assert.That(lifecycle.DeactivateEditorCallsiteTrace(session), Is.False);
		Assert.That(created, Is.Zero,
			"stopping orphaned metadata must not start an audio backend");

		await lazy.PlayEditorPatternAsync(
			new SongDocument(), (ObjectId)5U, session);
		Assert.That(created, Is.EqualTo(1));
		Assert.That(lifecycle.DeactivateEditorCallsiteTrace(session), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(probe!.DeactivatedTrace, Is.EqualTo(session));
			Assert.That(probe.StopCalls, Is.Zero,
				"deactivation must not stop audible playback");
		});
	}

	private sealed class ProbeTransport
		: ISongPlaybackTransport, IEditorSequencePlaybackTransport,
			IEditorPatternPlaybackTransport, IEditorCallsiteTraceLifecycleTransport,
			IPlaybackRuntimeDiagnosticsTransport,
			IPlaybackAudioHealthTransport, IPlaybackSnapshotTransport,
			ILiveSynthEditTransport, IManualPatternPlaybackTransport, IAudioOutputActivity
	{
		public bool IsActive { get; private set; }
		public event EventHandler? IsActiveChanged;
		public void SetActive(bool active)
		{
			IsActive = active;
			IsActiveChanged?.Invoke(this, EventArgs.Empty);
		}
		public List<(SongDocument, ObjectId, int, ObjectId?, int?, long?, int?)> ManualRows { get; } = [];
		public List<DataPatternDefinition.CapturedRow?> Captures { get; } = [];
		public Task AuditionPatternRowAsync(SongDocument document, ObjectId patternId, int row,
			ObjectId? sequenceId = null, int? sequenceEntryIndex = null, long? inputTimestamp = null,
			int? selectedChannel = null, DataPatternDefinition.CapturedRow? capture = null)
		{
			Captures.Add(capture);
			ManualRows.Add((document, patternId, row, sequenceId, sequenceEntryIndex, inputTimestamp, selectedChannel));
			return Task.CompletedTask;
		}
		public event EventHandler<PlaybackRuntimeDiagnosticsEventArgs>?
			RuntimeDiagnostics;
		public event EventHandler<PlaybackAudioHealthChangedEventArgs>?
			AudioHealthChanged;
		public event EventHandler<PlaybackSnapshotChangedEventArgs>?
			PlaybackSnapshotChanged;
		public PlaybackSnapshotInfo CurrentPlaybackSnapshot { get; private set; }
		public void EmitSnapshot()
		{
			CurrentPlaybackSnapshot = new PlaybackSnapshotInfo(
				CurrentPlaybackSnapshot.Generation + 1,
				new SongDocument(), 0);
			PlaybackSnapshotChanged?.Invoke(this,
				new PlaybackSnapshotChangedEventArgs(CurrentPlaybackSnapshot));
		}
		public void EmitHealth()
			=> AudioHealthChanged?.Invoke(this,
				new PlaybackAudioHealthChangedEventArgs(
					new PlaybackAudioHealthSnapshot(7, true, 2, null),
					isNewFault: false));

		public void EmitDiagnostic()
			=> RuntimeDiagnostics?.Invoke(this,
				new PlaybackRuntimeDiagnosticsEventArgs(
				[
					new SequencingDiagnostic(
						"HRSEQ001", "Dropped out-of-order Pattern note", 1, 3),
				]));

		public List<ObjectId> SharedPublished { get; } = [];
		public Task PublishSharedObjectEditAsync(
			SongDocument document, ObjectId objectId)
		{
			SharedPublished.Add(objectId);
			return Task.CompletedTask;
		}
		public Task PublishSynthEditAsync(
			SongDocument document, ObjectId sourceId)
			=> Task.CompletedTask;

		public int PatternCalls { get; private set; }
		public int SequenceCalls { get; private set; }
		public ObjectId? EditorSequenceId { get; private set; }
		public ObjectId? EditorPatternId { get; private set; }
		public long? EditorPatternSession { get; private set; }
		public long? EditorTraceId { get; private set; }
		public int StopCalls { get; private set; }
		public long? DeactivatedTrace { get; private set; }
		public bool DeactivateEditorCallsiteTrace(long session)
		{
			DeactivatedTrace = session;
			return true;
		}
		public Task PlayEditorSequenceAsync(
			SongDocument document, ObjectId sequenceId, long editorCallsiteSession)
		{
			EditorSequenceId = sequenceId;
			EditorTraceId = editorCallsiteSession;
			return Task.CompletedTask;
		}

		public Task PlayEditorPatternAsync(
			SongDocument document, ObjectId patternId, long editorCallsiteSession)
		{
			EditorPatternId = patternId;
			EditorPatternSession = editorCallsiteSession;
			return Task.CompletedTask;
		}

		public Task PlaySongAsync(
			SongDocument document)
			=> Task.CompletedTask;

		public Task PlaySequenceAsync(
			SongDocument document,
			ObjectId sequenceId,
			SequencePlaybackPosition? startPosition = null)
		{
			SequenceCalls++;
			return Task.CompletedTask;
		}

		public Task PlayPatternAsync(
			SongDocument document,
			ObjectId patternId,
			int startRow = 0,
			bool repeat = false)
		{
			PatternCalls++;
			return Task.CompletedTask;
		}

		public Task PlayAdHocAsync(
			SongDocument document,
			NoteSchedule schedule)
			=> Task.CompletedTask;

		public Task SendLiveEventAsync(
			SongDocument document,
			ChannelTarget target,
			IReadOnlyList<NoteCommand> commands)
			=> Task.CompletedTask;

		public Task StopAsync()
		{
			StopCalls++;
			return Task.CompletedTask;
		}

		public void Dispose()
		{
		}
	}
}
