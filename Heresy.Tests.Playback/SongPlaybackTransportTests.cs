using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using AwesomeAssertions;

using Heresy.Core.Assets;
using Heresy.Core.Envelopes;
using Heresy.Core.Samples;
using Heresy.Core.Filters;
using Heresy.Core.Diagnostics;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.Render.Realtime;
using Heresy.Render.Sounds;
using Heresy.Render.Samples;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class SongPlaybackTransportTests
{
	[Test]
	public async Task DemandProgressIsBoundToAuthoringDocumentAndClearedOnStop()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Test"));
		using var factory = new BlockingPreparationFactory();
		using SongPlaybackTransport transport = new(new TestBackend(), factory);
		Task play = transport.PlayPatternAsync(document, id);
		try
		{
			Assert.That(factory.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
			var progress = transport.CurrentPreparation;
			Assert.That(progress, Is.Not.Null);
			Assert.That(progress!.Document, Is.SameAs(document));
			Assert.That(progress.State.Phase, Is.EqualTo(PlaybackPreparationPhase.CompilingScripts));
			Task stop = transport.StopAsync();
			Assert.That(transport.CurrentPreparation, Is.Null, "stopped request no longer owns progress");
			Assert.That(play.IsCompleted, Is.False, "existing compiler invocation is not interrupted");
			factory.Release.Set();
			await Task.WhenAll(play, stop).WaitAsync(TimeSpan.FromSeconds(10));
			Assert.That(transport.CurrentPreparation, Is.Null);
		}
		finally { factory.Release.Set(); }
	}

	private sealed class BlockingPreparationFactory : IBackgroundPlaybackSourceFactory,
		IPlaybackPreparationSource, IDisposable
	{
		public System.Threading.ManualResetEventSlim Entered { get; } = new(false);
		public System.Threading.ManualResetEventSlim Release { get; } = new(false);
		private PlaybackPreparationState? _state;
		public PlaybackPreparationState? CurrentPreparation
			=> System.Threading.Volatile.Read(ref _state);

		public IAudioOutputSource Create(PlaybackRequest request)
		{
			System.Threading.Volatile.Write(ref _state,
				new PlaybackPreparationState(1, request.Snapshot, PlaybackPreparationPhase.CompilingScripts, 0, 1));
			Entered.Set();
			try
			{
				if (!Release.Wait(TimeSpan.FromSeconds(10)))
					throw new TimeoutException("Test did not release compiler.");
				return new SilentSource();
			}
			finally { System.Threading.Volatile.Write(ref _state, null); }
		}

		public void Dispose()
		{
			Entered.Dispose();
			Release.Dispose();
		}
	}

	[Test]
	public async Task FaultyDiagnosticsSubscriberCannotInterruptPlaybackOrOtherSubscribers()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Test"));
		using SongPlaybackTransport transport =
			new(new TestBackend(), new DiagnosticFactory());
		List<PlaybackRuntimeDiagnosticsEventArgs> received = [];
		((IPlaybackRuntimeDiagnosticsTransport)transport).RuntimeDiagnostics +=
			(_, _) => throw new InvalidOperationException("Observer failure");
		((IPlaybackRuntimeDiagnosticsTransport)transport).RuntimeDiagnostics +=
			(_, e) => received.Add(e);

		await transport.PlayPatternAsync(document, id);
		received.Should().ContainSingle();
	}

	[Test]
	public async Task RuntimeDiagnosticsArePublishedFromPreparedSourceAfterPlay()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(id, "Test"));

		DiagnosticFactory factory = new();
		using SongPlaybackTransport transport = new(new TestBackend(), factory);
		List<PlaybackRuntimeDiagnosticsEventArgs> events = [];
		((IPlaybackRuntimeDiagnosticsTransport)transport).RuntimeDiagnostics +=
			(_, e) => events.Add(e);

		await transport.PlayPatternAsync(document, id);
		events.Should().ContainSingle();
		events[0].Diagnostics.Should().ContainSingle();
		events[0].Diagnostics[0].Code.Should().Be("HRSEQ001");
		events[0].Diagnostics[0].Row.Should().Be(2);

		await transport.PlayPatternAsync(document, id);
		events.Should().HaveCount(2);
		events[1].Diagnostics.Should().ContainSingle();
		events[1].Diagnostics[0].Row.Should().Be(2);
	}

	private sealed class DiagnosticFactory :
		IBackgroundPlaybackSourceFactory,
		IPlaybackRuntimeDiagnosticReportProvider
	{
		private readonly Dictionary<PlaybackRequest, SequencingDiagnostic[]>
			_pending = new(ReferenceEqualityComparer.Instance);

		public IAudioOutputSource Create(PlaybackRequest request)
		{
			_pending[request] = [
				new SequencingDiagnostic("HRSEQ001",
					"Dropped out-of-order Pattern note at row 2", 2, 4),
			];
			return new SilentSource();
		}

		public bool TryTakeRuntimeDiagnostics(
			PlaybackRequest request,
			out SequencingDiagnostic[] diagnostics)
		{
			if (_pending.Remove(request, out SequencingDiagnostic[]? found))
			{
				diagnostics = found;
				return true;
			}
			diagnostics = [];
			return false;
		}
	}

	[Test]
	public async Task PlaySongTargetsCurrentRootSequence()
	{
		SongDocument document = new();
		ObjectId rootId = document.AllocateObjectId();
		document.Add(
			new Heresy.Core.Sequences.DataSequenceDefinition(
				rootId,
				"Root"));
		document.RootSequenceId = rootId;
		RecordingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport =
			new(backend, factory);

		await transport.PlaySongAsync(document);

		factory.Requests.Should().ContainSingle()
			.Which.Should()
			.BeOfType<SequencePlaybackRequest>()
			.Which.SequenceId.Should().Be(rootId);
	}

	[Test]
	public async Task PatternRequestCarriesStartAndRepeat()
	{
		SongDocument document = new();
		ObjectId patternId = document.AllocateObjectId();
		document.Add(
			new DataPatternDefinition(
				patternId,
				"Pattern"));
		RecordingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport =
			new(backend, factory);

		await transport.PlayPatternAsync(
			document,
			patternId,
			startRow: 12,
			repeat: true);

		PatternPlaybackRequest request =
			factory.Requests.Should().ContainSingle()
				.Which.Should()
				.BeOfType<PatternPlaybackRequest>()
				.Which;
		request.PatternId.Should().Be(patternId);
		request.StartRow.Should().Be(12);
		request.Repeat.Should().BeTrue();
	}

	[Test]
	public async Task EditorTraceDeactivationMatchesSessionWithoutStoppingTransport()
	{
		SongDocument document = new();
		ObjectId patternId = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(patternId, "Trace lifetime"));
		PositionTrackingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		long session = EditorCallsiteSessionIds.Next();
		await transport.PlayEditorPatternAsync(document, patternId, session);

		PlaybackPositionTimeline? timeline = factory.Timeline;
		Assert.That(timeline, Is.Not.Null);
		Assert.That(timeline!.EditorCallsiteTracingEnabled, Is.True);
		Assert.That(transport.DeactivateEditorCallsiteTrace(session + 1),
			Is.False);
		Assert.That(timeline.EditorCallsiteTracingEnabled, Is.True);
		Assert.That(transport.DeactivateEditorCallsiteTrace(session), Is.True);
		Assert.That(transport.DeactivateEditorCallsiteTrace(session), Is.False);
		Assert.Multiple(() =>
		{
			Assert.That(timeline.EditorCallsiteTracingEnabled, Is.False);
			Assert.That(backend.OpenCount, Is.EqualTo(1),
				"editor exit must not restart/stop the audio device");
		});
	}

	[Test]
	public async Task OrdinaryAdHocPlaybackDoesNotReserveSynthMultiHeadroom()
	{
		SongDocument document = new();
		RecordingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);

		await transport.PlayAdHocAsync(document, new NoteScheduleBuilder().Freeze());

		factory.Requests.Should().ContainSingle()
			.Which.Should().BeOfType<AdHocPlaybackRequest>()
			.Which.ReserveSynthMultiHeadroom.Should().BeFalse(
				"ordinary ad-hoc playback must not reserve latent Multi voices");
		backend.OpenCount.Should().Be(1);
	}

	private static DataPatternDefinition AddManualPattern(SongDocument document)
	{
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Manual rows")
		{ RowCount = 6, ChannelCount = 1 };
		document.Add(pattern);
		return pattern;
	}

	[Test]
	public async Task ConsecutiveManualRowsReuseSnapshotAndIgnoreLayoutOnlyEdits()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory();
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		long timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0, inputTimestamp: timestamp);
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		request.InitialRow.Should().Be(0);
		request.InitialTiming!.Value.InputTimestamp.Should().Be(timestamp);
		request.InitialTiming.Value.PreserveSpacing.Should().BeTrue();
		document.MarkChanged(affectsAudio: false);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 1);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 2);
		factory.Requests.Should().ContainSingle();
		factory.Sources[0].Rows.Should().Equal(1, 2);
		backend.OpenCount.Should().Be(1);
		transport.CurrentPlaybackPosition.Should().BeNull();
		transport.CurrentPlaybackSnapshot.AudioRevision.Should().Be(request.Snapshot.AudioRevision);
		document.MarkChanged(affectsAudio: true);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 3);
		factory.Requests.Should().HaveCount(2);
		((ManualPatternPlaybackRequest)factory.Requests[1]).InitialRow.Should().Be(3);
		request.InitialTiming.Value.Cancellation.IsCancellationRequested.Should().BeTrue();
		transport.CurrentPlaybackSnapshot.AudioRevision.Should().Be(document.AudioRevision);
	}

	[Test]
	public async Task ArbitraryAndRepeatedManualRowsRetainOneRequestAndInputEpoch()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory();
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		long generation = transport.CurrentPlaybackSnapshot.Generation;
		foreach (int row in new[] { 4, 1, 1, 5, 5, 0 })
			await transport.AuditionPatternRowAsync(document, pattern.Id, row);
		factory.Requests.Should().ContainSingle();
		factory.Sources[0].Rows.Should().Equal(4, 1, 1, 5, 5, 0);
		backend.OpenCount.Should().Be(1);
		transport.CurrentPlaybackSnapshot.Generation.Should().Be(generation);
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		request.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeFalse();
		foreach (var timing in factory.Sources[0].Timings)
			timing!.Value.Cancellation.Should().Be(request.InitialTiming.Value.Cancellation);
	}

	[Test]
	public async Task MixedManualChannelSelectionDoesNotResetContextAndInvalidInputIsRejected()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		pattern.ChannelCount = 2;
		var factory = new ManualFactory();
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0, selectedChannel: 1);
		long generation = transport.CurrentPlaybackSnapshot.Generation;
		await transport.AuditionPatternRowAsync(document, pattern.Id, 3);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 1, selectedChannel: 0);
		Func<Task> invalid = () => transport.AuditionPatternRowAsync(document, pattern.Id, 2, selectedChannel: 2);
		await invalid.Should().ThrowAsync<ArgumentOutOfRangeException>();
		await transport.AuditionPatternRowAsync(document, pattern.Id, 1, selectedChannel: 1);
		factory.Requests.Should().ContainSingle();
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		request.InitialSelectedChannel.Should().Be(1);
		request.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeFalse();
		factory.Sources[0].Rows.Should().Equal(3, 1, 1);
		factory.Sources[0].SelectedChannels.Should().Equal(new int?[] { null, 0, 1 });
		transport.CurrentPlaybackSnapshot.Generation.Should().Be(generation);
		backend.OpenCount.Should().Be(1);
	}

	[Test]
	public async Task ManualSequenceOwnerDocumentAndPlaybackModeResetContext()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory();
		using var transport = new SongPlaybackTransport(new TestBackend(), factory);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.AddRange([new(pattern.Id), new(pattern.Id)]);
		document.Add(sequence);
		var otherSequence = new DataSequenceDefinition(document.AllocateObjectId(), "Other Sequence");
		otherSequence.Entries.Add(new(pattern.Id));
		document.Add(otherSequence);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 4, sequence.Id, 0);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 5, sequence.Id, 1);
		factory.Requests.Should().HaveCount(2);
		factory.Sources[1].Occurrences.Should().Equal((pattern.Id, (int?)1));
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0, otherSequence.Id, 0);
		var other = new SongDocument();
		var otherPattern = AddManualPattern(other);
		await transport.AuditionPatternRowAsync(other, otherPattern.Id, 0);
		factory.Requests.Should().HaveCount(4);
		foreach (var old in factory.Requests.GetRange(0, 3))
			((ManualPatternPlaybackRequest)old).InitialTiming!.Value.Cancellation
				.IsCancellationRequested.Should().BeTrue();
		await transport.SendLiveEventAsync(other, ChannelTarget.Physical(0), [new NoteCutCommand()]);
		factory.Requests[4].Should().BeOfType<AdHocPlaybackRequest>();
		await transport.AuditionPatternRowAsync(other, otherPattern.Id, 1);
		factory.Requests[5].Should().BeOfType<ManualPatternPlaybackRequest>();
		await transport.PlayPatternAsync(other, otherPattern.Id);
		factory.Requests[6].Should().BeOfType<PatternPlaybackRequest>();
		await transport.AuditionPatternRowAsync(other, otherPattern.Id, 2);
		factory.Requests[7].Should().BeOfType<ManualPatternPlaybackRequest>();
		await transport.StopAsync();
		await transport.AuditionPatternRowAsync(other, otherPattern.Id, 3);
		factory.Requests.Should().HaveCount(9);
	}

	[Test]
	public async Task StopInvalidatesManualInitialRowAndQueuedColdDeliveries()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory { BlockFirst = true };
		using var transport = new SongPlaybackTransport(new TestBackend(), factory);
		Task first = transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		Task second, stop;
		try
		{
			Assert.That(factory.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
			second = transport.AuditionPatternRowAsync(document, pattern.Id, 1);
			stop = transport.StopAsync();
			((ManualPatternPlaybackRequest)factory.Requests[0]).InitialTiming!.Value
				.Cancellation.IsCancellationRequested.Should().BeTrue();
		}
		finally { factory.Release.Set(); }
		await Task.WhenAll(first, second, stop);
		factory.Requests.Should().ContainSingle();
		factory.Sources[0].Rows.Should().BeEmpty();
		transport.CurrentPlaybackSnapshot.IsActive.Should().BeFalse();
		await transport.AuditionPatternRowAsync(document, pattern.Id, 2);
		factory.Requests.Should().HaveCount(2);
		((ManualPatternPlaybackRequest)factory.Requests[1]).InitialTiming!.Value
			.Cancellation.IsCancellationRequested.Should().BeFalse();
	}

	[Test]
	public async Task ColdSequenceDeliveriesRetainOneOwnerAndExactOccurrenceAndTiming()
	{
		var document = new SongDocument();
		var wide = AddManualPattern(document);
		wide.ChannelCount = 3;
		var narrow = new DataPatternDefinition(document.AllocateObjectId(), "Narrow")
		{ RowCount = 2, ChannelCount = 1 };
		document.Add(narrow);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Sequence");
		sequence.Entries.AddRange([new(wide.Id), new(narrow.Id), new(wide.Id, 1)]);
		document.Add(sequence);
		var factory = new ManualFactory { BlockFirst = true };
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		long origin = System.Diagnostics.Stopwatch.GetTimestamp();
		Task first = transport.AuditionPatternRowAsync(document, wide.Id, 0, sequence.Id, 0, origin, 2);
		Task second, third;
		try
		{
			Assert.That(factory.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
			second = transport.AuditionPatternRowAsync(document, narrow.Id, 1, sequence.Id, 1, origin + 10);
			third = transport.AuditionPatternRowAsync(document, wide.Id, 1, sequence.Id, 2, origin + 20, 2);
		}
		finally { factory.Release.Set(); }
		await Task.WhenAll(first, second, third);
		long generation = transport.CurrentPlaybackSnapshot.Generation;
		Func<Task> wrong = () => transport.AuditionPatternRowAsync(document, wide.Id, 0, sequence.Id, 1);
		await wrong.Should().ThrowAsync<ArgumentException>();
		Func<Task> invalid = () => transport.AuditionPatternRowAsync(document, wide.Id, -1, sequence.Id, 2);
		await invalid.Should().ThrowAsync<ArgumentOutOfRangeException>();
		await transport.AuditionPatternRowAsync(document, wide.Id, 0, sequence.Id, 2);
		await transport.AuditionPatternRowAsync(document, wide.Id, 0, sequence.Id, 0);
		factory.Requests.Should().ContainSingle();
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		request.SequenceId.Should().Be(sequence.Id);
		request.InitialSequenceEntryIndex.Should().Be(0);
		request.InitialSelectedChannel.Should().Be(2);
		factory.Sources[0].Rows.Should().Equal(1, 1, 0, 0);
		factory.Sources[0].Occurrences.Should().Equal(
			((ObjectId?)narrow.Id, (int?)1), ((ObjectId?)wide.Id, (int?)2), ((ObjectId?)wide.Id, (int?)2), ((ObjectId?)wide.Id, (int?)0));
		factory.Sources[0].SelectedChannels.Should().Equal(new int?[] { null, 2, null, null });
		factory.Sources[0].Timings[0]!.Value.InputTimestamp.Should().Be(origin + 10);
		factory.Sources[0].Timings[1]!.Value.InputTimestamp.Should().Be(origin + 20);
		factory.Sources[0].Timings[1]!.Value.Cancellation.Should().Be(request.InitialTiming!.Value.Cancellation);
		backend.OpenCount.Should().Be(1);
		transport.CurrentPlaybackSnapshot.Generation.Should().Be(generation);
		document.MarkChanged(affectsAudio: true);
		await transport.AuditionPatternRowAsync(document, narrow.Id, 0, sequence.Id, 1);
		factory.Requests.Should().HaveCount(2);
		request.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeTrue();
	}

	[Test]
	public async Task ColdPatternEditsCaptureEachGestureAndRetainManualOwner()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote((ObjectId)42U, 1);
		var child = AddManualPattern(document);
		var childCell = child.Grid.GetOrCreateCell(0, 0);
		childCell.Note = new StartPatternNote((ObjectId)43U);
		childCell.Volume = .5;
		var factory = new ManualFactory { BlockFirst = true };
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		long origin = System.Diagnostics.Stopwatch.GetTimestamp();
		Task first = transport.AuditionPatternRowAsync(document, pattern.Id, 0, inputTimestamp: origin, selectedChannel: 0);
		Task second, third;
		try
		{
			Assert.That(factory.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
			cell.Note = new StartPatternNote((ObjectId)42U, 2);
			childCell.Volume = .25;
			document.MarkPatternNoteFieldsChanged();
			second = transport.AuditionPatternRowAsync(document, pattern.Id, 0, inputTimestamp: origin + 10, selectedChannel: 0);
			cell.Note = new StartPatternNote((ObjectId)42U, 3);
			childCell.Volume = .125;
			cell.Effects.Add(new RetriggerPatternEffect(0x22));
			document.MarkDataPatternChanged();
			third = transport.AuditionPatternRowAsync(document, pattern.Id, 0, inputTimestamp: origin + 20, selectedChannel: 0);
			cell.Note = new PatternNoteCut();
			childCell.Volume = 0;
			document.MarkDataPatternChanged();
		}
		finally { factory.Release.Set(); }
		await Task.WhenAll(first, second, third);
		factory.Requests.Should().ContainSingle();
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		var gestures = new[] { request.InitialGesture! }.Concat(factory.Sources[0].Gestures).ToArray();
		gestures.Select(g => g.Revision.Objects[child.Id].Value.CaptureRow(0)
			.EnumerateRawSteps(new SequencingContext()).OfType<RawPatternStep.Emit>()
			.SelectMany(e => e.Note.Commands).OfType<StartNoteCommand>().Single().Volume)
			.Should().Equal(.5, .25, .125);
		Assert.That(gestures[1].Revision.Metadata, Is.SameAs(gestures[0].Revision.Metadata));
		Assert.That(gestures[2].Revision.Metadata, Is.SameAs(gestures[0].Revision.Metadata));
		Assert.That(gestures[1].Revision.GetPreparedResource<PreparedManualSongRevision>(), Is.Not.Null);
		Assert.That(gestures[2].Revision.GetPreparedResource<PreparedManualSongRevision>(), Is.Not.Null);
		var captures = new[] { request.InitialCapture! }.Concat(factory.Sources[0].Captures.Select(c => c!)).ToArray();
		captures.Select(c => c.EnumerateRawSteps(new SequencingContext())
			.OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands)
			.OfType<StartNoteCommand>().Single().PitchMultiplier).Should().Equal(1, 2, 3);
		captures[2].EnumerateRawSteps(new SequencingContext()).OfType<RawPatternStep.Emit>()
			.SelectMany(e => e.Note.Commands).OfType<ApplyRetriggerCommand>().Should().ContainSingle();
		long generation = transport.CurrentPlaybackSnapshot.Generation;
		pattern.RowCount = 10;
		pattern.ChannelCount = 3;
		pattern.Grid.GetOrCreateCell(9, 2).Note = new PatternNoteCut();
		document.MarkDataPatternChanged();
		await transport.AuditionPatternRowAsync(document, pattern.Id, 9, selectedChannel: 2);
		factory.Requests.Should().ContainSingle();
		factory.Sources[0].Captures[^1]!.RowCount.Should().Be(10);
		factory.Sources[0].Captures[^1]!.ChannelCount.Should().Be(3);
		transport.CurrentPlaybackSnapshot.Generation.Should().Be(generation);
		transport.CurrentPlaybackSnapshot.AudioRevision.Should().Be(request.Snapshot.AudioRevision);
		backend.OpenCount.Should().Be(1);
		document.MarkChanged(affectsAudio: true);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		factory.Requests.Should().HaveCount(2);
		request.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeTrue();
	}

	[Test]
	public async Task ColdMixedManualDeliveriesShareOneRequestAndKeepTiming()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		pattern.ChannelCount = 2;
		var factory = new ManualFactory { BlockFirst = true };
		using var transport = new SongPlaybackTransport(new TestBackend(), factory);
		long origin = System.Diagnostics.Stopwatch.GetTimestamp();
		Task first = transport.AuditionPatternRowAsync(document, pattern.Id, 0, inputTimestamp: origin, selectedChannel: 1);
		Task second, third;
		try
		{
			Assert.That(factory.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
			second = transport.AuditionPatternRowAsync(document, pattern.Id, 1, inputTimestamp: origin + 10);
			third = transport.AuditionPatternRowAsync(document, pattern.Id, 2, inputTimestamp: origin + 20, selectedChannel: 0);
		}
		finally { factory.Release.Set(); }
		await Task.WhenAll(first, second, third);
		factory.Requests.Should().ContainSingle();
		factory.Sources[0].Rows.Should().Equal(1, 2);
		((ManualPatternPlaybackRequest)factory.Requests[0]).InitialSelectedChannel.Should().Be(1);
		factory.Sources[0].SelectedChannels.Should().Equal(new int?[] { null, 0 });
		factory.Sources[0].Timings[0]!.Value.InputTimestamp.Should().Be(origin + 10);
		factory.Sources[0].Timings[1]!.Value.InputTimestamp.Should().Be(origin + 20);
		factory.Sources[0].Timings[0]!.Value.Cancellation.Should().Be(
			((ManualPatternPlaybackRequest)factory.Requests[0]).InitialTiming!.Value.Cancellation);
	}

	[Test]
	public async Task FailedManualDeliveryRetiresSourceAndAllowsFreshSession()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory();
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		var old = factory.Sources[0];
		old.FailDelivery = true;
		Func<Task> failed = () => transport.AuditionPatternRowAsync(document, pattern.Id, 1);
		await failed.Should().ThrowAsync<InvalidOperationException>()
			.WithMessage("Rejected manual delivery");
		request.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeTrue();
		old.Disposed.Should().BeTrue();
		transport.CurrentPlaybackSnapshot.IsActive.Should().BeFalse();
		pattern.Grid.GetOrCreateCell(2, 0).Note = new PatternNoteCut();
		document.MarkDataPatternChanged();
		await transport.AuditionPatternRowAsync(document, pattern.Id, 2);
		factory.Requests.Should().HaveCount(2);
		var replacement = (ManualPatternPlaybackRequest)factory.Requests[1];
		replacement.InitialCapture!.Row.Should().Be(2);
		replacement.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeFalse();
		backend.OpenCount.Should().Be(2);
	}


	[Test]
	public async Task InvalidNewManualExpressionRetiresSessionWithoutDeliveringTheRow()
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory();
		using var transport = new SongPlaybackTransport(new TestBackend(), factory);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		var cell = pattern.Grid.GetOrCreateCell(1, 0);
		cell.Effects.Add(new ParametricPatternEffect(ParametricEffectParameter.GlobalVolume,
			TimeSpan.FromSeconds(1), "rowTime + missing"));
		document.MarkDataPatternChanged(pattern, 1, 0);
		Func<Task> failed = () => transport.AuditionPatternRowAsync(document, pattern.Id, 1);
		await failed.Should().ThrowAsync<InvalidOperationException>();
		factory.Sources[0].Gestures.Should().BeEmpty();
		factory.Sources[0].Disposed.Should().BeTrue();
		request.InitialTiming!.Value.Cancellation.IsCancellationRequested.Should().BeTrue();
		transport.CurrentPlaybackSnapshot.IsActive.Should().BeFalse();

		cell.Effects.Clear();
		cell.Effects.Add(new ParametricPatternEffect(ParametricEffectParameter.GlobalVolume,
			TimeSpan.FromSeconds(1), "-0.5"));
		document.MarkDataPatternChanged(pattern, 1, 0);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 1);
		factory.Requests.Should().HaveCount(2);
	}

	[TestCase(false)]
	[TestCase(true)]
	public async Task PatternHoldAndManualRowsReuseExactInteractiveRequest(bool holdFirst)
	{
		var document = new SongDocument();
		var pattern = AddManualPattern(document);
		var factory = new ManualFactory();
		var backend = new TestBackend();
		using var transport = new SongPlaybackTransport(backend, factory);
		ChannelTarget voice = ChannelTarget.Virtual(0x60000001);
		var start = new LivePlaybackEvent(voice, [new StartNoteCommand((ObjectId)17U)]) { PatternEntryChannel = 0 };
		var release = new LivePlaybackEvent(voice, [new NoteOffCommand()]);
		Task Hold(LivePlaybackEvent evt) => transport.SendPatternHoldEventAsync(document,
			pattern.Id, 0, null, null, evt);
		await Hold(release);
		factory.Requests.Should().BeEmpty("release cannot establish a session");
		if (holdFirst)
		{
			await Hold(start);
			await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		}
		else
		{
			await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
			await Hold(start);
		}
		await transport.AuditionPatternRowAsync(document, pattern.Id, 1);
		await Hold(release);
		factory.Requests.Should().HaveCount(1);
		var request = (ManualPatternPlaybackRequest)factory.Requests[0];
		request.IndependentHold.Should().BeTrue();
		request.DeliverInitialRow.Should().Be(!holdFirst);
		factory.Sources[0].HoldEvents.Should().HaveCount(2);
		factory.Sources[0].HoldEvents[0].Onset.Should().NotBeNull();
		factory.Sources[0].HoldEvents[0].EntryChannel.Should().Be(0);
		factory.Sources[0].HoldEvents[1].Onset.Should().BeNull();
		factory.Sources[0].Gestures.Should().HaveCount(holdFirst ? 2 : 1);
		backend.OpenCount.Should().Be(1);
		await transport.StopAsync();
		await Hold(release);
		factory.Requests.Should().HaveCount(1);
		factory.Sources[0].HoldEvents.Should().HaveCount(2);
	}

	private sealed class ManualFactory : IBackgroundPlaybackSourceFactory
	{
		public List<PlaybackRequest> Requests { get; } = [];
		public List<ManualSource> Sources { get; } = [];
		public bool BlockFirst { get; init; }
		public System.Threading.ManualResetEventSlim Entered { get; } = new(false);
		public System.Threading.ManualResetEventSlim Release { get; } = new(false);
		public IAudioOutputSource Create(PlaybackRequest request)
		{
			Requests.Add(request);
			var source = new ManualSource();
			Sources.Add(source);
			if (BlockFirst && Requests.Count == 1)
			{
				Entered.Set();
				if (!Release.Wait(TimeSpan.FromSeconds(10)))
					throw new TimeoutException("Test did not release preparation.");
			}
			return source;
		}
	}

	private sealed class ManualSource : IRevisionManualPatternAudioOutputSource, ILiveAudioOutputSource,
		IPatternHoldAudioOutputSource, IDisposable
	{
		public List<int> Rows { get; } = [];
		public List<LiveEventTiming?> Timings { get; } = [];
		public List<int?> SelectedChannels { get; } = [];
		public List<(ObjectId? Pattern, int? Order)> Occurrences { get; } = [];
		public List<DataPatternDefinition.CapturedRow?> Captures { get; } = [];
		public List<ManualPatternRowCapture> Gestures { get; } = [];
		public List<(ChannelTarget Target, ManualPatternRowCapture? Onset, int? EntryChannel)> HoldEvents { get; } = [];
		public void EnqueuePatternHold(ChannelTarget target, IReadOnlyList<NoteCommand> commands,
			ManualPatternRowCapture? onset, LiveEventTiming? timing = null, int? patternEntryChannel = null)
			=> HoldEvents.Add((target, onset, patternEntryChannel));
		public bool FailDelivery { get; set; }
		public bool Disposed { get; private set; }
		public void Dispose() => Disposed = true;
		public AudioOutputFormat Format => new(48000, 2);
		public void EnqueueManualRow(int row, LiveEventTiming? timing = null, int? selectedChannel = null,
			ObjectId? patternId = null, int? sequenceEntryIndex = null,
			DataPatternDefinition.CapturedRow? capture = null)
		{
			if (FailDelivery) throw new InvalidOperationException("Rejected manual delivery");
			Rows.Add(row);
			Timings.Add(timing);
			SelectedChannels.Add(selectedChannel);
			Occurrences.Add((patternId, sequenceEntryIndex));
			Captures.Add(capture);
		}
		public void EnqueueRevisionRow(ManualPatternRowCapture gesture, LiveEventTiming? timing = null)
		{
			EnqueueManualRow(gesture.Row.Row, timing, gesture.Row.SelectedChannel,
				gesture.Row.PatternId, gesture.SequenceEntryIndex, gesture.Row);
			Gestures.Add(gesture);
		}
		public void EnqueueLiveEvent(ChannelTarget target, IReadOnlyList<NoteCommand> commands) { }
		public void Render(int frameCount, Span<float> destination) => destination.Clear();
	}

	[Test]
	public async Task LiveAuditionStartsOneSessionAndQueuesStartThenNoteOff()
	{
		SongDocument document = new();
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport =
			new(backend, factory);

		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Physical(3),
			[new StartNoteCommand((ObjectId)17U)]);
		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Physical(3),
			[new NoteOffCommand()]);

		factory.Source.Events.Should().HaveCount(2);
		factory.Source.Events[0].Target.Should().Be(
			ChannelTarget.Physical(3));
		factory.Source.Events[0].Commands.Should().ContainSingle()
			.Which.Should().Be(
				new StartNoteCommand((ObjectId)17U));
		factory.Source.Events[1].Target.Should().Be(
			ChannelTarget.Physical(3));
		factory.Source.Events[1].Commands.Should().ContainSingle()
			.Which.Should().BeOfType<NoteOffCommand>();
		backend.OpenCount.Should().Be(1);
	}


	[Test]
	public async Task LiveEventsEnsureOneSessionAndPreserveRequestedTargets()
	{
		SongDocument document = new();
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport =
			new(backend, factory);

		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Physical(3),
			[new StartNoteCommand((ObjectId)17U)]);
		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Virtual(42),
			[new StartNoteCommand((ObjectId)18U)]);

		backend.OpenCount.Should().Be(1);
		factory.Source.Events.Should().HaveCount(2);
		factory.Source.Events[0].Target.Should().Be(
			ChannelTarget.Physical(3));
		factory.Source.Events[1].Target.Should().Be(
			ChannelTarget.Virtual(42));
	}

	[Test]
	public async Task StopInvalidatesLiveEventsWaitingForColdPreparation()
	{
		SongDocument document = new();
		var factory = new BlockingLiveFactory();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		var first = transport.SendLiveEventAsync(document, ChannelTarget.Physical(0),
			[new StartNoteCommand((ObjectId)17U)]);
		Task second;
		Task stop;
		try
		{
			Assert.That(factory.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
			second = transport.SendLiveEventAsync(document, ChannelTarget.Physical(0),
				[new StartNoteCommand((ObjectId)18U)]);
			stop = transport.StopAsync();
		}
		finally
		{
			factory.Release.Set();
		}
		await Task.WhenAll(first, second, stop);
		factory.Source.Events.Should().BeEmpty();
		await transport.SendLiveEventAsync(document, ChannelTarget.Physical(0),
			[new StartNoteCommand((ObjectId)19U)]);
		factory.Source.Events.Should().ContainSingle();
	}

	[Test]
	public async Task LiveEventAfterStopStartsFreshSession()
	{
		SongDocument document = new();
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport =
			new(backend, factory);

		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Physical(0),
			[new StartNoteCommand((ObjectId)17U)]);
		await transport.StopAsync();
		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Physical(0),
			[new StartNoteCommand((ObjectId)17U)]);

		backend.OpenCount.Should().Be(2);
	}


	[Test]
	public async Task NewLiveNoteAfterAudioEditRefreshesPlaybackSnapshot()
	{
		SongDocument document = new();
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);

		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Virtual(42),
			[new StartNoteCommand((ObjectId)17U)]);
		document.MarkChanged(affectsAudio: true);

		// Releasing the running note must not restart its old session.
		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Virtual(42),
			[new NoteOffCommand()]);
		backend.OpenCount.Should().Be(1);

		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Virtual(42),
			[new StartNoteCommand((ObjectId)17U)]);
		backend.OpenCount.Should().Be(2);
	}

	[Test]
	public async Task PreparedSamplePreviewEditsAndNewNotesKeepOneAuditionSession()
	{
		SongDocument document = new();
		var sample = new SampleDefinition(document.AllocateObjectId(), "Sample",
			new ExternalAssetReference("audition.wav"));
		document.Add(sample);
		var data = new MemorySampleData(48000, 1, new float[] { 0,1,2,3 });
		var old = new SampleSound(sample, data);
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		var first = ChannelTarget.Virtual(42);
		await transport.SendLiveEventAsync(document, first, [new UpdateSamplePreviewCommand(old)]);
		await transport.SendLiveEventAsync(document, ChannelTarget.AllVirtual,
			[new ReplaceSamplePreviewPcmCommand(old, new uint[] { 42 })]);
		Assert.That(factory.Source.Events, Is.Empty);
		await transport.SendLiveEventAsync(document, first, [new StartSamplePreviewCommand(old, 1)]);
		uint frozen = transport.CurrentPlaybackSnapshot.AudioRevision;
		sample.Loop = new SampleLoop(SampleLoopMode.Forward, 1, 3);
		document.MarkChanged(affectsAudio: true);
		var next = new SampleSound(sample, data);
		await transport.SendLiveEventAsync(document, first, [new UpdateSamplePreviewCommand(next)]);
		var encoded = new SampleSound(sample, new MemorySampleData(48000, 1, new float[] { 4,5,6,7 }));
		await transport.SendLiveEventAsync(document, ChannelTarget.AllVirtual,
			[new ReplaceSamplePreviewPcmCommand(encoded, new uint[] { 42 })]);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(43), [new StartSamplePreviewCommand(encoded, 2)]);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(factory.Source.Events.Count, Is.EqualTo(4));
		Assert.That(transport.CurrentPlaybackSnapshot.AudioRevision, Is.EqualTo(frozen));
	}

	[Test]
	public async Task ExternalPreviewRetunesNeverOpenOrReplaceAnAuditionSession()
	{
		SongDocument document = new(), unrelated = new();
		var id = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(id, "Oscillator",
			new FmSynthGraph([new FmOscillatorNode(0, FmOscillatorWaveform.Sine, 440)], 0)));
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		var target = ChannelTarget.Virtual(42);
		var token = new PreviewPitchControl();
		var retune = new SetExternalPreviewPitchCommand(token, 2.0);
		await transport.SendLiveEventAsync(document, target, [retune]);
		Assert.That(backend.OpenCount, Is.Zero);
		await transport.SendLiveEventAsync(document, target,
			[new StartDirectPreviewCommand(id, 1, new(token, 1.5))]);
		var snapshot = transport.CurrentPlaybackSnapshot;
		await transport.SendLiveEventAsync(document, target, [retune]);
		await transport.SendLiveEventAsync(unrelated, target, [retune]);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(factory.Source.Events.Count, Is.EqualTo(2));
		Assert.That(transport.CurrentPlaybackSnapshot, Is.EqualTo(snapshot));
		await transport.StopAsync();
		await transport.SendLiveEventAsync(document, target, [retune]);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(factory.Source.Events.Count, Is.EqualTo(2));
	}

	[Test]
	public async Task PlainSampleEntryReusesSessionAcrossNoteFieldEditsButNotOtherAudioChanges()
	{
		SongDocument document = new();
		ObjectId sampleId = document.AllocateObjectId();
		var sample = new SampleDefinition(sampleId, "Sample",
			new ExternalAssetReference("audition.wav"));
		document.Add(sample);
		ObjectId patternId = document.AllocateObjectId();
		document.Add(new DataPatternDefinition(patternId, "Pattern"));
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		ChannelTarget channel = ChannelTarget.Physical(0);
		async Task Start(double pitch)
			=> await transport.SendLiveEventAsync(document, channel,
				[new NoteOffCommand(), new NoteCutCommand(), new StartNoteCommand(sampleId, pitch)]);

		await Start(1);
		uint frozenRevision = transport.CurrentPlaybackSnapshot.AudioRevision;
		uint preparationRevision = document.AuditionPreparationRevision;
		for (int i = 2; i <= 5; i++)
		{
			document.MarkPatternNoteFieldsChanged();
			await Start(i);
		}
		backend.OpenCount.Should().Be(1);
		factory.Source.Events.Select(e => e.Commands.OfType<StartNoteCommand>().Single().PitchMultiplier)
			.Should().Equal(1, 2, 3, 4, 5);
		document.AudioRevision.Should().Be(frozenRevision + 4);
		document.AuditionPreparationRevision.Should().Be(preparationRevision);
		transport.CurrentPlaybackSnapshot.AudioRevision.Should().Be(frozenRevision,
			"reuse must not imply that the whole frozen document has been updated");

		// Real source changes remain invalidating, even after note edits.
		sample.SourceChannelPositions.Add(new System.Numerics.Vector3(0.5f, 0, 0));
		document.MarkChanged(affectsAudio: true);
		await Start(6);
		backend.OpenCount.Should().Be(2);
		document.MarkPatternNoteFieldsChanged();
		await Start(7);
		backend.OpenCount.Should().Be(2);

		// Recursive starts must see the new grid, not the stale snapshot.
		await transport.SendLiveEventAsync(document, channel, [new StartNoteCommand(patternId)]);
		backend.OpenCount.Should().Be(3);
		document.MarkPatternNoteFieldsChanged();
		await transport.SendLiveEventAsync(document, channel,
			[new StartNoteCommand(sampleId) { EventFilterDefinitionId = (ObjectId)999U }]);
		backend.OpenCount.Should().Be(4);
	}

	[Test]
	public async Task RapidSampleEntryQueuesEveryStartInOneSession()
	{
		SongDocument document = new();
		ObjectId id = document.AllocateObjectId();
		document.Add(new SampleDefinition(id, "Sample", new ExternalAssetReference("audition.wav")));
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		// Establish a warm session, then dispatch without awaiting each
		// command (like overlapping asynchronous tracker key handlers).
		await transport.SendLiveEventAsync(document, ChannelTarget.Physical(0), [new StartNoteCommand(id)]);
		List<Task> pending = [];
		for (int i = 2; i <= 5; i++)
		{
			document.MarkPatternNoteFieldsChanged();
			pending.Add(transport.SendLiveEventAsync(document, ChannelTarget.Physical(0),
				[new NoteOffCommand(), new NoteCutCommand(), new StartNoteCommand(id, i)]));
		}
		await Task.WhenAll(pending);
		backend.OpenCount.Should().Be(1);
		factory.Source.Events.Select(e => e.Commands.OfType<StartNoteCommand>().Single().PitchMultiplier)
			.Should().Equal(1, 2, 3, 4, 5);
	}

	[Test]
	public async Task LiveAuditionReusesSnapshotAcrossLayoutChangesOnly()
	{
		SongDocument document = new();
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);

		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Virtual(42),
			[new StartNoteCommand((ObjectId)17U)]);
		document.MarkChanged(affectsAudio: false);
		await transport.SendLiveEventAsync(
			document,
			ChannelTarget.Virtual(43),
			[new StartNoteCommand((ObjectId)17U)]);
		backend.OpenCount.Should().Be(1);
	}

	[Test]
	public async Task LiveAuditionOnDifferentDocumentUsesFreshSnapshot()
	{
		SongDocument first = new();
		SongDocument second = new();
		LiveFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);

		await transport.SendLiveEventAsync(
			first,
			ChannelTarget.Virtual(42),
			[new StartNoteCommand((ObjectId)17U)]);
		await transport.SendLiveEventAsync(
			second,
			ChannelTarget.Virtual(42),
			[new StartNoteCommand((ObjectId)17U)]);
		backend.OpenCount.Should().Be(2);
	}


	[Test]
	public async Task NewSynthNoteAfterAudioEditPublishesWithoutReopeningSession()
	{
		SongDocument document = new();
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Live",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0));
		document.Add(synth);
		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);

		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(20),
			[new StartNoteCommand(synthId)]);
		backend.OpenCount.Should().Be(1);
		factory.Source.Order.Should().Equal("Start:20");

		synth.Graph = new FmSynthGraph([new FmConstantNode(0, 0.5)], 0);
		document.MarkChanged(affectsAudio: true);

		// Releasing an already-playing voice after the edit must stay on
		// the same live renderer; the next note uses the prepared revision.
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(20),
			[new NoteOffCommand()]);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(21),
			[new StartNoteCommand(synthId)]);

		backend.OpenCount.Should().Be(1,
			"audio revisions of a direct Synth must not discard other voices");
		factory.PreparedValues.Should().Equal(0.5);
		factory.Source.Order.Should().Equal(
			"Start:20", "Off:20", "Publish", "Start:21");

		// Multiple note starts at the same revision use the cached source.
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(22),
			[new StartNoteCommand(synthId)]);
		factory.PreparedValues.Should().HaveCount(1);
		backend.OpenCount.Should().Be(1);

		// Structural changes are likewise deferred to *future* note starts;
		// the older voices are neither retargeted nor stopped here.
		synth.Graph = new FmSynthGraph(
			[new FmConstantNode(0, 0.75), new FmConstantNode(1, 0)], 0);
		document.MarkChanged(affectsAudio: true);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(23),
			[new StartNoteCommand(synthId)]);
		factory.PreparedValues.Should().Equal(0.5, 0.75);
		backend.OpenCount.Should().Be(1);
	}

	[Test]
	public async Task CommittedSynthEditPublishesIntoExistingAuditionBeforeNextNote()
	{
		SongDocument document = new();
		ObjectId synthId = document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Live",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0));
		document.Add(synth);
		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);

		// An edit before the first audition must not open audio.
		await transport.PublishSynthEditAsync(document, synthId);
		backend.OpenCount.Should().Be(0);

		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(20),
			[new StartNoteCommand(synthId)]);
		synth.Graph = new FmSynthGraph([new FmConstantNode(0, 0.5)], 0);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSynthEditAsync(document, synthId);
		factory.Source.Order.Should().Equal("Start:20", "Update");
		factory.PreparedValues.Should().Equal(0.5);
		backend.OpenCount.Should().Be(1);

		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(21),
			[new StartNoteCommand(synthId)]);
		await transport.PublishSynthEditAsync(document, synthId);
		factory.Source.Order.Should().Equal("Start:20", "Update", "Start:21");
		factory.PreparedValues.Should().HaveCount(1);
		backend.OpenCount.Should().Be(1);
	}

	[Test]
	public async Task EditingNestedSynthPublishesDirectAndTransitiveParentsInDependencyOrder()
	{
		SongDocument document = new();
		ObjectId childId = document.AllocateObjectId();
		FmSynthDefinition child = new(childId, "Child",
			new FmSynthGraph([new FmConstantNode(0, 0.25)], 0));
		document.Add(child);
		ObjectId middleId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(middleId, "Middle",
			new FmSynthGraph([
				new FmSoundSourceNode(0, childId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId outerId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(outerId, "Outer",
			new FmSynthGraph([
				new FmSoundSourceNode(0, middleId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId siblingId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(siblingId, "Sibling",
			new FmSynthGraph([
				new FmSoundSourceNode(0, childId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId unrelatedId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(unrelatedId, "Unrelated",
			new FmSynthGraph([new FmConstantNode(0, 0.75)], 0)));

		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(11),
			[new StartNoteCommand(outerId)]);

		child.Graph = new FmSynthGraph([new FmConstantNode(0, 0.5)], 0);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSynthEditAsync(document, childId);
		factory.PreparedIds.Should().Equal(childId, middleId, siblingId, outerId);
		factory.Source.Order.Should().Equal("Start:11",
			"Update", "Update", "Update", "Update");
		backend.OpenCount.Should().Be(1);

		// All affected revisions were already published for this exact
		// audio snapshot, so repeated child notifications do no work.
		await transport.PublishSynthEditAsync(document, childId);
		factory.PreparedIds.Should().HaveCount(4);
		backend.OpenCount.Should().Be(1);

		child.Graph = new FmSynthGraph([new FmConstantNode(0, 0.8)], 0);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSynthEditAsync(document, childId);
		factory.PreparedIds.Should().Equal(childId, middleId, siblingId, outerId,
			childId, middleId, siblingId, outerId);
		backend.OpenCount.Should().Be(1);
	}

	[Test]
	public async Task SharedEnvelopeAndFilterEditsPublishOnlyDependentSynthsAndParents()
	{
		SongDocument document = new();
		ObjectId envelopeId = document.AllocateObjectId();
		NodeEnvelopeDefinition envelope = new(envelopeId, "Shared Env");
		document.Add(envelope);
		ObjectId filterId = document.AllocateObjectId();
		FilterDefinition filter = new(filterId, "Shared Filter");
		document.Add(filter);
		ObjectId rootId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(rootId, "Root", new FmSynthGraph([
			new FmEnvelopeNode(0, envelopeId),
			new FmFilterNode(1, 0, new FilterInstance(filter))], 1)));
		ObjectId parentId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(parentId, "Source Parent",
			new FmSynthGraph([
				new FmSoundSourceNode(0, rootId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId filterOnlyId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(filterOnlyId, "Filter Only",
			new FmSynthGraph([
				new FmConstantNode(0, 0.25),
				new FmFilterNode(1, 0, new FilterInstance(filter))], 1)));
		ObjectId envelopeOnlyId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(envelopeOnlyId, "Envelope Only",
			new FmSynthGraph([new FmEnvelopeNode(0, envelopeId)], 0)));
		ObjectId unrelatedId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(unrelatedId, "Unrelated",
			new FmSynthGraph([new FmConstantNode(0, 0.5)], 0)));
		ObjectId unreferencedId = document.AllocateObjectId();
		document.Add(new FilterDefinition(unreferencedId, "Unreferenced"));

		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		await transport.PublishSharedObjectEditAsync(document, envelopeId);
		backend.OpenCount.Should().Be(0,
			"editing a shared object must never start an audition");

		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(11),
			[new StartNoteCommand(parentId)]);

		envelope.ReplaceCurve([new EnvelopeNode(TimeSpan.Zero, 0.75)],
			0, 0, EnvelopeSustainLoopMode.Forward);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSharedObjectEditAsync(document, envelopeId);
		factory.PreparedIds.Should().Equal(rootId, envelopeOnlyId, parentId);
		factory.Source.Order.Should().Equal(
			"Start:11", "Update", "Update", "Update");
		backend.OpenCount.Should().Be(1);

		await transport.PublishSharedObjectEditAsync(document, envelopeId);
		factory.PreparedIds.Should().HaveCount(3,
			"each dependent Synth is published only once per audio revision");

		filter.SetStageDefaults(1, [
			new("CutoffHz", FilterParameterValue.FromNumber(2300))]);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSharedObjectEditAsync(document, filterId);
		factory.PreparedIds.Should().Equal(
			rootId, envelopeOnlyId, parentId,
			rootId, filterOnlyId, parentId);
		backend.OpenCount.Should().Be(1);

		await transport.PublishSharedObjectEditAsync(document, unreferencedId);
		factory.PreparedIds.Should().HaveCount(6,
			"unreferenced changes must not republish unrelated Synths");
		factory.PreparedIds.Should().NotContain(unrelatedId);
	}


	[TestCase(false, 0)]
	[TestCase(false, 1)]
	[TestCase(false, 2)]
	[TestCase(false, 3)]
	[TestCase(false, 4)]
	[TestCase(true, 0)]
	[TestCase(true, 1)]
	[TestCase(true, 2)]
	[TestCase(true, 3)]
	[TestCase(true, 4)]
	public async Task SharedToneEnvelopeOrFilterEditPublishesThroughNestedInstruments(
		bool scriptedToneSelector, int toneReferenceKind)
	{
		// The edit is *not* referenced by a Synth Envelope/Filter node.
		// It is only reachable through an Instrument tone, which can itself
		// be selected by another Instrument before reaching the Synth.
		// Script and data Instruments both declare their tone dependencies.
		SongDocument document = new();
		ObjectId sharedId = document.AllocateObjectId();
		FilterDefinition? filter = null;
		if (toneReferenceKind == 4)
		{
			filter = new FilterDefinition(sharedId, "Tone filter");
			document.Add(filter);
		}
		else
			document.Add(new NodeEnvelopeDefinition(sharedId, "Tone envelope"));
		ObjectId leafId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(leafId, "Independent tone source",
			new FmSynthGraph([new FmConstantNode(0, 0.2)], 0)));
		ObjectId toneInstrumentId = document.AllocateObjectId();
		ToneSpecification tone = new()
		{
			SourceId = leafId,
			VolumeEnvelopeId = toneReferenceKind == 0 ? sharedId : null,
			PitchEnvelopeId = toneReferenceKind == 1 ? sharedId : null,
			PanningEnvelopeId = toneReferenceKind == 2 ? sharedId : null,
			FilterEnvelopeId = toneReferenceKind == 3 ? sharedId : null,
			FilterConfiguration = filter is null ? null : new FilterInstance(filter),
		};
		if (scriptedToneSelector)
		{
			ScriptInstrumentDefinition script =
				new(toneInstrumentId, "Script-selected tone") { Source = "0" };
			script.ToneSpecifications.Add(tone);
			document.Add(script);
		}
		else
		{
			InstrumentDefinition instrument = new(toneInstrumentId, "Data-selected tone");
			instrument.ToneSpecifications.Add(tone);
			instrument.ToneTable.Add(0);
			document.Add(instrument);
		}
		ObjectId outerInstrumentId = document.AllocateObjectId();
		InstrumentDefinition outerInstrument = new(outerInstrumentId, "Outer Instrument");
		outerInstrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = toneInstrumentId,
		});
		outerInstrument.ToneTable.Add(0);
		document.Add(outerInstrument);
		ObjectId directId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(directId, "Direct shared reference",
			toneReferenceKind == 4
				? new FmSynthGraph([
					new FmConstantNode(0, 0.1),
					new FmFilterNode(1, 0, new FilterInstance(filter!))], 1)
				: new FmSynthGraph([new FmEnvelopeNode(0, sharedId)], 0)));
		ObjectId affectedId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(affectedId, "Instrument source",
			new FmSynthGraph([
				new FmSoundSourceNode(0, outerInstrumentId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId parentId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(parentId, "Parent Synth",
			new FmSynthGraph([
				new FmSoundSourceNode(0, affectedId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId unrelatedId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(unrelatedId, "Unrelated",
			new FmSynthGraph([new FmConstantNode(0, 0.5)], 0)));

		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		await transport.PublishSharedObjectEditAsync(document, sharedId);
		backend.OpenCount.Should().Be(0);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(80),
			[new StartNoteCommand(parentId)]);

		document.MarkChanged(affectsAudio: true);
		await transport.PublishSharedObjectEditAsync(document, sharedId);
		factory.PreparedIds.Should().Equal(
			new[] { directId, affectedId, parentId },
			"the changed shared object must republish Synths through each Instrument, child before parent");
		factory.Source.Order.Should().Equal("Start:80", "Update", "Update", "Update");
		backend.OpenCount.Should().Be(1);
		factory.PreparedIds.Should().NotContain(leafId);
		factory.PreparedIds.Should().NotContain(unrelatedId);

		await transport.PublishSharedObjectEditAsync(document, sharedId);
		factory.PreparedIds.Should().HaveCount(3,
			"each dependent Synth is published only once for the frozen audio revision");
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSharedObjectEditAsync(document, sharedId);
		factory.PreparedIds.Should().Equal(
			directId, affectedId, parentId, directId, affectedId, parentId);
		backend.OpenCount.Should().Be(1);
	}

	[Test]
	public async Task ChangedSynthInsideInstrumentPublishesThroughInstrumentAndSynthParents()
	{
		SongDocument document = new();
		ObjectId leafId = document.AllocateObjectId();
		FmSynthDefinition leaf = new(leafId, "Edited leaf",
			new FmSynthGraph([new FmConstantNode(0, 0.2)], 0));
		document.Add(leaf);
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Uses leaf");
		instrument.ToneSpecifications.Add(new ToneSpecification { SourceId = leafId });
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId parentId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(parentId, "Uses Instrument",
			new FmSynthGraph([
				new FmSoundSourceNode(0, instrumentId, FmMultiNode.NeutralFrequencyHz)], 0)));
		ObjectId grandparentId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(grandparentId, "Uses Parent",
			new FmSynthGraph([
				new FmSoundSourceNode(0, parentId, FmMultiNode.NeutralFrequencyHz)], 0)));

		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(81),
			[new StartNoteCommand(grandparentId)]);
		leaf.Graph = new FmSynthGraph([new FmConstantNode(0, 0.65)], 0);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSynthEditAsync(document, leafId);
		factory.PreparedIds.Should().Equal(
			new[] { leafId, parentId, grandparentId },
			"an edited Synth under an Instrument must be prepared before its transitive parents");
		factory.Source.Order.Should().Equal("Start:81", "Update", "Update", "Update");
		backend.OpenCount.Should().Be(1);
	}


	[Test]
	public async Task SharedEditWithDirectAndInstrumentPathsStillPublishesChildBeforeParent()
	{
		// Construct the parent before its child in document enumeration.
		// A simple reverse-reference BFS would discover the parent through
		// its direct Envelope node first, then the child through an Instrument,
		// incorrectly publishing parent before child. Dependencies-first
		// ordering is required regardless of the number of paths.
		SongDocument document = new();
		ObjectId envelopeId = document.AllocateObjectId();
		document.Add(new NodeEnvelopeDefinition(envelopeId, "Shared"));
		ObjectId instrumentId = document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Tone Envelope");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = ObjectId.None,
			VolumeEnvelopeId = envelopeId,
		});
		instrument.ToneTable.Add(0);
		document.Add(instrument);
		ObjectId childId = document.AllocateObjectId();
		ObjectId parentId = document.AllocateObjectId();
		document.Add(new FmSynthDefinition(parentId, "Parent added first",
			new FmSynthGraph([
				new FmSoundSourceNode(0, childId, FmMultiNode.NeutralFrequencyHz),
				new FmEnvelopeNode(1, envelopeId),
				new FmOperatorNode(2, FmOperatorKind.Multiply, [0, 1]),
			], 2)));
		document.Add(new FmSynthDefinition(childId, "Child through Instrument",
			new FmSynthGraph([
				new FmSoundSourceNode(0, instrumentId, FmMultiNode.NeutralFrequencyHz)], 0)));

		PublishingFactory factory = new();
		TestBackend backend = new();
		using SongPlaybackTransport transport = new(backend, factory);
		await transport.SendLiveEventAsync(document, ChannelTarget.Virtual(82),
			[new StartNoteCommand(parentId)]);
		document.MarkChanged(affectsAudio: true);
		await transport.PublishSharedObjectEditAsync(document, envelopeId);
		factory.PreparedIds.Should().Equal(
			new[] { childId, parentId },
			"affected nested Synths must be published before parents even if a parent has a shorter direct dependency path");
		factory.Source.Order.Should().Equal("Start:82", "Update", "Update");
		backend.OpenCount.Should().Be(1);
	}

	private sealed class PublishingFactory :
		IBackgroundPlaybackSourceFactory, ILiveSynthSourcePreparationFactory
	{
		public PublishingLiveSource Source { get; } = new();
		public List<double> PreparedValues { get; } = [];
		public List<ObjectId> PreparedIds { get; } = [];

		public IAudioOutputSource Create(PlaybackRequest request)
			=> Source;

		public ISound PrepareLiveSynthSource(
			SongDocumentSnapshot snapshot, ObjectId sourceId)
		{
			snapshot.Document.TryGet(sourceId, out SongObject? obj)
				.Should().BeTrue();
			FmSynthDefinition synth = obj.Should()
				.BeOfType<FmSynthDefinition>().Which;
			PreparedIds.Add(sourceId);
			double value = synth.Graph.Nodes.OfType<FmConstantNode>()
				.FirstOrDefault()?.Value ?? 0;
			PreparedValues.Add(value);
			return new PublishingDummySound();
		}
	}

	private sealed class PublishingLiveSource :
		ILiveAudioOutputSource, ILiveSynthSourceRevisionOutput
	{
		public List<string> Order { get; } = [];
		public AudioOutputFormat Format => new(48000, 2);

		public void EnqueueLiveSynthSource(ObjectId sourceId, ISound sound)
		{
			sound.Should().BeOfType<PublishingDummySound>();
			Order.Add("Publish");
		}

		public void EnqueueLiveSynthParameters(ObjectId sourceId, ISound sound)
		{
			sound.Should().BeOfType<PublishingDummySound>();
			Order.Add("Update");
		}

		public void EnqueueLiveEvent(ChannelTarget target,
			IReadOnlyList<NoteCommand> commands)
		{
			string operation = commands.Any(c => c is StartNoteCommand)
				? "Start" : "Off";
			Order.Add($"{operation}:{target.VirtualChannelId}");
		}
		public void Render(int frameCount, Span<float> destination)
			=> destination.Clear();
	}

	private sealed class PublishingDummyState : SoundState { }
	private sealed class PublishingDummySound : ISound
	{
		public NoteConfigurationSnapshot SnapshotNoteConfiguration()
			=> NoteConfigurationSnapshot.Default;
		public SoundState CreateState() => new PublishingDummyState();
		public long? GetEndFrameExclusive(RenderContext context, SoundState state)
			=> null;
		public void Render(RenderContext context, SoundState state,
			long startFrame, int frameCount, Span<float> destination)
			=> destination.Clear();
	}

	private sealed class BlockingLiveFactory : IBackgroundPlaybackSourceFactory
	{
		public System.Threading.ManualResetEventSlim Entered { get; } = new(false);
		public System.Threading.ManualResetEventSlim Release { get; } = new(false);
		public LiveSource Source { get; } = new();

		public IAudioOutputSource Create(PlaybackRequest request)
		{
			Entered.Set();
			if (!Release.Wait(TimeSpan.FromSeconds(10)))
				throw new TimeoutException("Test did not release cold preparation.");
			return Source;
		}
	}

	private sealed class LiveFactory
		: IBackgroundPlaybackSourceFactory
	{
		public LiveSource Source { get; } = new();

		public IAudioOutputSource Create(
			PlaybackRequest request)
		{
			request.Should().BeOfType<AdHocPlaybackRequest>()
				.Which.ReserveSynthMultiHeadroom.Should().BeTrue(
					"live audition sessions alone need spare Multi constituents");
			return Source;
		}
	}

	private sealed class LiveSource : ILiveAudioOutputSource
	{
		public List<LivePlaybackEvent> Events { get; } = [];

		public AudioOutputFormat Format => new(48000, 2);

		public void EnqueueLiveEvent(
			ChannelTarget target,
			IReadOnlyList<NoteCommand> commands)
			=> Events.Add(
				new LivePlaybackEvent(
					target,
					commands));

		public void Render(
			int frameCount,
			Span<float> destination)
			=> destination.Clear();
	}

	private sealed class PositionTrackingFactory
		: IBackgroundPlaybackSourceFactory, IPlaybackPositionTimelineProvider
	{
		public PlaybackPositionTimeline? Timeline { get; private set; }
		private bool _pending;
		public IAudioOutputSource Create(PlaybackRequest request)
		{
			_pending = true;
			Timeline = new PlaybackPositionTimeline(request switch
			{
				PatternPlaybackRequest pattern => pattern.EditorCallsiteSession,
				SequencePlaybackRequest sequence => sequence.EditorCallsiteSession,
				_ => null,
			});
			return new SilentSource();
		}
		public bool TryTakePlaybackPositionTimeline(PlaybackRequest request,
			out PlaybackPositionTimeline? timeline)
		{
			timeline = _pending ? Timeline : null;
			_pending = false;
			return timeline is not null;
		}
	}

	private sealed class RecordingFactory
		: IBackgroundPlaybackSourceFactory
	{
		public List<PlaybackRequest> Requests { get; } = [];

		public IAudioOutputSource Create(
			PlaybackRequest request)
		{
			Requests.Add(request);
			return new SilentSource();
		}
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
		public int OpenCount { get; private set; }

		public IAudioOutputSession Open(
			AudioOutputFormat format,
			IAudioOutputSource source)
		{
			OpenCount++;
			return new TestSession(format);
		}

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
