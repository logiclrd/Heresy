using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Core.Samples;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.Realtime;
using Heresy.Render.Timing;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class RecordingHeadTransportTests
{
	private const int Rate = 1000, Capacity = 96;
	private static RenderConfiguration Configuration()
		=> new(Rate, [new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0.0)]);

	// Actual BufferedAudioOutputSource (the same producer used by SDL)
	// drives the production source. Only the native queue/clock is faked.
	// Each test advance observes exact consumption; queue depth stays
	// nonzero, so no inferred source-frame progression through underflow.
	private sealed class Queue : IQueuedPcmDestination
	{
		private readonly object _gate = new();
		private long _timestamp = Stopwatch.GetTimestamp();
		private long _observed;
		private int _queued;
		private float _lastSample;
		public float LastSample { get { lock (_gate) return _lastSample; } }
		public long Observed => Interlocked.Read(ref _observed);
		public long Timestamp { get { lock (_gate) return _timestamp; } }
		public long Advance(int count)
		{
			lock (_gate)
			{
				if (count >= _queued) throw new InvalidOperationException("Test queue cannot be depleted.");
				_queued -= count;
				// Deliberately decouple fake presentation counter progression
				// from dispatcher time. Exact samples use the same monotonic
				// domain and remain below real pause ingress timestamps.
				_timestamp += 1;
				return _timestamp;
			}
		}
		public int ObserveQueuedFrames()
		{
			lock (_gate)
			{
				Interlocked.Exchange(ref _observed, _timestamp);
				return _queued;
			}
		}
		public void Submit(ReadOnlySpan<float> pcm)
		{
			lock (_gate)
			{
				_queued += pcm.Length;
				if (!pcm.IsEmpty) _lastSample = pcm[^1];
			}
		}
		public void ChangeSource(bool attached, bool preserveBufferedAudio) { }
	}

	private sealed class Session : IAudioOutputSession, IAudioPresentationClockSession
	{
		private readonly IAudioOutputSource _source;
		private readonly Queue _queue = new();
		private readonly BufferedAudioOutputSource _producer;
		private readonly int _capacity;
		public long Consumed { get; private set; }
		public long NextObservationTimestamp => _queue.Timestamp + 1;
		public float LastSubmittedSample => _queue.LastSample;
		public Session(IAudioOutputSource source, int capacity)
		{
			_source = source;
			_capacity = capacity;
			_producer = new(source, capacity, 4, destination: _queue,
				presentationTimestamp: () => _queue.Observed);
		}
		public AudioOutputFormat Format => _source.Format;
		public bool IsRunning { get; private set; }
		public Exception? Fault => _producer.RenderingFault;
		public void Start() => IsRunning = true;
		public void Stop() => IsRunning = false;
		public void Dispose() => _producer.Dispose();
		public AudioPresentationPosition LookupPresentation(IAudioOutputSource source, long timestamp)
			=> _producer.LookupPresentation(source, timestamp);
		public AudioPresentationPosition LookupLatestPresentation(IAudioOutputSource source)
			=> _producer.LookupLatestPresentation(source);

		public long AdvanceTo(long frame)
		{
			Assert.That(frame, Is.GreaterThanOrEqualTo(Consumed));
			long stamp = _queue.Timestamp;
			while (Consumed < frame)
			{
				Wait(() => _producer.BufferedFrames >= _capacity - 3);
				int count = (int)Math.Min(16, frame - Consumed);
				stamp = _queue.Advance(count);
				Consumed += count;
				long expected = Consumed;
				Wait(() => LookupPresentation(_source, stamp) is { Availability: AudioPresentationAvailability.Available } p
					&& p.SourceFrame == expected);
			}
			Wait(() => _producer.BufferedFrames >= _capacity - 3);
			return stamp;
		}

		private void Wait(Func<bool> predicate)
		{
			Assert.That(SpinWait.SpinUntil(() => Fault is not null || predicate(), TimeSpan.FromSeconds(5)), Is.True);
			Assert.That(Fault, Is.Null);
		}
	}

	private sealed class Backend(int capacity = Capacity) : IAudioOutputBackend
	{
		private Session? _session;
		public Session? Current => Volatile.Read(ref _session);
		public int OpenCount { get; private set; }
		public IAudioOutputSession Open(AudioOutputFormat format, IAudioOutputSource source)
		{
			var session = new Session(source, capacity);
			OpenCount++;
			Volatile.Write(ref _session, session);
			return session;
		}
		public void Dispose() { }

		public async Task<T> Pump<T>(Task<T> task)
		{
			var timeout = Stopwatch.StartNew();
			while (!task.IsCompleted)
			{
				Assert.That(timeout.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
				if (Current is { } session) session.AdvanceTo(session.Consumed + 4);
				// The PCM acknowledgement is observed by a control task.
				// Do not run the simulated consumer hundreds of rows ahead.
				await Task.WhenAny(task, Task.Delay(10));
			}
			return await task;
		}
	}

	// Like SDL, the device survives detach and owns old sources until
	// their tails can be drained. Deliberately defer retirement so a
	// disposed-source check alone cannot accidentally pass this test.
	private sealed class RetainingBackend : IAudioOutputBackend
	{
		internal RetainingSession? Current { get; private set; }
		public IAudioOutputSession Open(AudioOutputFormat format, IAudioOutputSource source)
			=> Current = new RetainingSession(format, source);
		public void Dispose() { }
	}

	private sealed class RetainingSession(AudioOutputFormat format, IAudioOutputSource source)
		: IReplaceableAudioOutputSession, IPlaybackSourceRetirementSession
	{
		private IAudioOutputSource? _attached = source;
		private readonly List<IAudioOutputSource> _retired = [];
		internal int RetainedCount => _retired.Count;
		public AudioOutputFormat Format => format;
		public bool IsRunning { get; private set; }
		public Exception? Fault => null;
		public bool OwnsPlaybackSources => true;
		public void Start() => IsRunning = true;
		public void Stop() => IsRunning = false;
		public void ReplaceSource(IAudioOutputSource? next, bool preserveBufferedAudio = false)
		{
			if (_attached is { } old) _retired.Add(old);
			_attached = next;
		}
		public void DrainRetiredSources() { } // intentionally still held by output
		public void Dispose()
		{
			(_attached as IDisposable)?.Dispose();
			foreach (var old in _retired) (old as IDisposable)?.Dispose();
			_retired.Clear();
			_attached = null;
		}
	}

	[Test]
	public async Task DetachedSourceCannotReportAutomaticSchedulingDuringDeferredRetirement()
	{
		var backend = new RetainingBackend();
		using var transport = new SongPlaybackTransport(backend,
			new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeat") { RowCount = 8 };
		document.Add(pattern);
		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		var session = backend.Current!;
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
		await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(session.IsRunning, Is.True, "the persistent device stays open");
		Assert.That(session.RetainedCount, Is.EqualTo(1), "the old scheduler has not been disposed");
		Assert.That(transport.IsSchedulingAutomaticRows, Is.False, "detached playback has no scheduling authority");

		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(backend.Current, Is.SameAs(session));
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True, "observe the new attachment");
		await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(session.RetainedCount, Is.EqualTo(2));
		Assert.That(transport.IsSchedulingAutomaticRows, Is.False);
	}


	[Test]
	public async Task OrdinarySongContinuationKeepsActualOutputAndExplicitRestartReopens()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeated") { RowCount = 8, ChannelCount = 1 };
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Song");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 2));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 0));
		document.Add(sequence);
		document.RootSequenceId = sequence.Id;
		Assert.That(await transport.TryContinueSongAsync(document), Is.False);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.False);
		Assert.That(backend.OpenCount, Is.Zero);
		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		var session = backend.Current!;
		session.AdvanceTo(10);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
		// Neither explicit row-audition variant may replace the primary.
		await transport.AuditionPatternRowAsync(document, pattern.Id, 7, selectedChannel: 0);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 7);
		Assert.That(backend.Current, Is.SameAs(session));
		Assert.That(await backend.Pump(transport.TryContinueSongAsync(document)), Is.True);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(backend.Current, Is.SameAs(session));
		session.AdvanceTo(130);
		Assert.That(SpinWait.SpinUntil(() => transport.CurrentPlaybackPosition is
			{ PatternRow: 1, SequenceEntryIndex: 1 } p && p.SequenceId == sequence.Id, TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(await backend.Pump(transport.TryContinueSongAsync(document)), Is.True);
		Assert.That(backend.OpenCount, Is.EqualTo(1));

		await transport.RestartSongAsync(document).WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(backend.OpenCount, Is.EqualTo(2));
		var restarted = backend.Current!;
		restarted.AdvanceTo(10);
		Assert.That(SpinWait.SpinUntil(() => transport.CurrentPlaybackPosition is
			{ PatternRow: 2, SequenceEntryIndex: 0 }, TimeSpan.FromSeconds(5)), Is.True);
	}

	[Test]
	public async Task OrdinaryRecordingAdmissionAndDisengagementRetainTheActualOutput()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "A") { RowCount = 8, ChannelCount = 1 };
		document.Add(pattern);
		var other = new DataPatternDefinition(document.AllocateObjectId(), "B") { RowCount = 8, ChannelCount = 1 };
		document.Add(other);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Song");
		sequence.Entries.Add(new SequenceEntry(other.Id, 0));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 2));
		document.Add(sequence);
		document.RootSequenceId = sequence.Id;
		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		var session = backend.Current!;
		session.AdvanceTo(10);
		var first = await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 5,
			sequence.Id, 1, RecordingTraversal.PatternRepeat));
		Assert.That(first.HasValue, Is.True);
		var take = first!.Value;
		var acquired = transport.GetRecordingHeadSnapshot(take).LatestVisit;
		Assert.That(acquired.HasValue, Is.True);
		Assert.That(acquired!.Value.PatternId, Is.EqualTo(pattern.Id));
		Assert.That(acquired.Value.SequenceEntryIndex, Is.EqualTo(1));
		Assert.That(acquired.Value.Row, Is.LessThan(2), "adoption preserves actual prefix row, not selected row");
		Assert.That(backend.Current, Is.SameAs(session));
		Assert.That(await backend.Pump(transport.TryContinueSongAsync(document)), Is.True);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		var second = await backend.Pump(transport.StartRecordingAsync(document, other.Id, 5,
			sequence.Id, 0, RecordingTraversal.PatternRepeat));
		Assert.That(second.HasValue, Is.True);
		Assert.That(second!.Value.ContextId, Is.EqualTo(take.ContextId));
		Assert.That(second.Value.Generation, Is.Not.EqualTo(take.Generation));
		Assert.That(transport.GetRecordingHeadSnapshot(second.Value).LatestVisit!.Value.SequenceEntryIndex,
			Is.EqualTo(1), "actual represented occurrence wins over editor cursor");
		Assert.That(await backend.Pump(transport.DisarmRecordingAsync(second.Value,
			RecordingTraversal.PatternRepeat, standaloneCurrentPattern: true)), Is.True);
		Assert.That(backend.Current, Is.SameAs(session));
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
	}

	[Test]
	public async Task OrdinaryPauseParksActualRowWithoutNewAdmissionAndCanResumeRecording()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "A") { RowCount = 8, ChannelCount = 1 };
		document.Add(pattern);
		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		var session = backend.Current!;
		session.AdvanceTo(10);
		var pause = await backend.Pump(transport.PauseOrdinaryAsync(document, pattern.Id));
		Assert.That(pause.HasValue, Is.True);
		Assert.That(pause!.Value.Visit.Row, Is.Zero);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.False);
		Assert.That(backend.Current, Is.SameAs(session));
		session.AdvanceTo(130);
		var resumed = await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, pause.Value.Visit.Row));
		Assert.That(resumed.HasValue, Is.True);
		Assert.That(transport.GetRecordingHeadSnapshot(resumed!.Value).LatestVisit!.Value.IsCatchUp, Is.True);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(backend.Current, Is.SameAs(session));
	}

	[Test]
	public async Task OrdinaryHeadPublishesCompletedEditsAndFencesIncompatibleGeometry()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		ObjectId sample = document.AllocateObjectId();
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true))
		{
			const int frames = Rate * 2;
			writer.Write("RIFF"u8);
			writer.Write(36 + frames * 2);
			writer.Write("WAVEfmt "u8);
			writer.Write(16);
			writer.Write((short)1);
			writer.Write((short)1);
			writer.Write(Rate);
			writer.Write(Rate * 2);
			writer.Write((short)2);
			writer.Write((short)16);
			writer.Write("data"u8);
			writer.Write(frames * 2);
			for (int i = 0; i < frames; i++) writer.Write((short)8192);
		}
		document.Add(SampleDefinition.CreateImported(sample, "Constant", "constant.wav", stream.ToArray()));
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Ordinary")
			{ RowCount = 64, ChannelCount = 1 };
		document.Add(pattern);
		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		var session = backend.Current!;
		session.AdvanceTo(10);
		Assert.That(SpinWait.SpinUntil(() => transport.CurrentPlaybackPosition?.PatternRow == 0,
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(0f).Within(1e-6f));

		// This is ordinary completed-transaction publication, with no
		// Pattern Editor, explicit row delivery or recording admission.
		var cell = pattern.Grid.GetOrCreateCell(8, 0);
		cell.Note = new StartPatternNote(sample);
		cell.Volume = .5;
		document.MarkPatternNoteFieldsChanged(pattern, 8, 0);
		uint edited = document.AudioRevision;
		var pending = Task.Run(() => SpinWait.SpinUntil(() =>
			transport.CurrentPlaybackSnapshot.AudioRevision == edited
				&& transport.CurrentPlaybackSnapshot.AutomaticRevision == AutomaticRevisionState.Current,
			TimeSpan.FromSeconds(5)));
		Assert.That(await backend.Pump(pending), Is.True);
		Assert.That(session.Consumed, Is.LessThan(900));
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		session.AdvanceTo(970);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(SpinWait.SpinUntil(() => transport.CurrentPlaybackPosition?.PatternRow == 8,
			TimeSpan.FromSeconds(5)), Is.True);

		// Shape migration and even an immediate undo cannot restore
		// compatibility by equal IDs. The old audio does not stop.
		pattern.RowCount = 65;
		document.MarkDataPatternChanged(pattern);
		Assert.That(transport.CurrentPlaybackSnapshot.AutomaticRevision, Is.EqualTo(AutomaticRevisionState.Incompatible));
		Assert.That(PlaybackSnapshotIndicator.GetState(transport.CurrentPlaybackSnapshot, document),
			Is.EqualTo(PlaybackSnapshotIndicatorState.IncompatibleStructure));
		Assert.That(transport.CurrentPlaybackPosition, Is.Null);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True,
			"an incompatible displayed document is not a stopped producer");
		await transport.AuditionPatternRowAsync(document, pattern.Id, 0);
		Assert.That(backend.Current, Is.SameAs(session));
		pattern.RowCount = 64;
		document.MarkDataPatternChanged(pattern);
		session.AdvanceTo(1100);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(transport.CurrentPlaybackSnapshot.AudioRevision, Is.EqualTo(edited));
		Assert.That(transport.CurrentPlaybackPosition, Is.Null);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(transport.IsSchedulingAutomaticRows, Is.False);
		Assert.That(transport.CurrentPlaybackSnapshot.IsActive, Is.False);
		document.MarkPatternNoteFieldsChanged(pattern, 8, 0);
		Assert.That(transport.CurrentPlaybackSnapshot.IsActive, Is.False);
	}

	[Test]
	public async Task OrdinaryAuthoredEntryUsesLiveSourceAndExactTokenWithoutSuppressingScore()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		ObjectId sample = document.AllocateObjectId();
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true))
		{
			const int frames = Rate * 3;
			writer.Write("RIFF"u8);
			writer.Write(36 + frames * 2);
			writer.Write("WAVEfmt "u8);
			writer.Write(16);
			writer.Write((short)1);
			writer.Write((short)1);
			writer.Write(Rate);
			writer.Write(Rate * 2);
			writer.Write((short)2);
			writer.Write((short)16);
			writer.Write("data"u8);
			writer.Write(frames * 2);
			for (int i = 0; i < frames; i++) writer.Write((short)8192);
		}
		document.Add(SampleDefinition.CreateImported(sample, "Constant", "constant.wav", stream.ToArray()));
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Ordinary")
			{ RowCount = 64, ChannelCount = 1 };
		var unrelated = new DataPatternDefinition(document.AllocateObjectId(), "Other")
			{ RowCount = 64, ChannelCount = 2 };
		document.Add(pattern);
		document.Add(unrelated);
		var first = pattern.Grid.GetOrCreateCell(0, 0);
		first.Note = new StartPatternNote(sample);
		first.Volume = .25;
		first.Effects.Add(new TrackerNewNoteActionPatternEffect(NoteDisplacementAction.Cut));
		await transport.PlayPatternAsync(document, pattern.Id, repeat: true).WaitAsync(TimeSpan.FromSeconds(10));
		var session = backend.Current!;
		session.AdvanceTo(10);
		Assert.That(transport.TryReadManualChannelSource(document, pattern.Id, null, 0, out var source), Is.True);
		Assert.That(source, Is.EqualTo(sample));
		Assert.That(transport.TryReadManualChannelVolume(document, pattern.Id, null, 0, out var level), Is.True);
		Assert.That(level, Is.EqualTo(.25));
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.0625f).Within(1e-6f));

		var edited = pattern.Grid.GetOrCreateCell(8, 0);
		edited.Note = new StartPatternNote(); // only actual live Source memory can resolve it
		edited.Volume = .5;
		document.MarkPatternNoteFieldsChanged(pattern, 8, 0);
		var token = new ManualAuthoredNote(pattern.Id, 8, 0, ObjectId.None, true);
		var captured = pattern.CaptureRow(8, 0).WithAuditionNoteVolume(.75).WithManualAuthorship([token]);
		async Task<bool> Run(Task task) { await task; return true; }
		await backend.Pump(Run(transport.AuditionPatternRowAsync(document, pattern.Id, 8,
			selectedChannel: 0, capture: captured)));
		session.AdvanceTo(session.Consumed + 16);
		Assert.That(token.HasStarted, Is.True);
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.1875f).Within(1e-6f));
		uint revision = document.AudioRevision;
		Assert.That(await backend.Pump(Task.Run(() => SpinWait.SpinUntil(() =>
			transport.CurrentPlaybackSnapshot.AudioRevision == revision
				&& transport.CurrentPlaybackSnapshot.AutomaticRevision == AutomaticRevisionState.Current,
			TimeSpan.FromSeconds(5)))), Is.True);
		Assert.That(session.Consumed, Is.LessThan(900));
		session.AdvanceTo(980);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		await backend.Pump(Run(transport.SendPatternHoldEventAsync(document, pattern.Id, 8,
			null, null, new LivePlaybackEvent(ChannelTarget.Virtual(1),
				[new ManualAuthoredNoteControlCommand(token, NoteDisplacementAction.Cut)]))));
		session.AdvanceTo(session.Consumed + 16);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(backend.Current, Is.SameAs(session));

		// Non-authoring Hold in another editor scope can coexist with
		// the actual advancing root, without changing its channel memory.
		var hold = ChannelTarget.Virtual(0x60000001);
		await backend.Pump(Run(transport.SendPatternHoldEventAsync(document, unrelated.Id, 0,
			null, null, new LivePlaybackEvent(hold,
				[new StartNoteCommand(sample, Volume: .5)]) { PatternEntryChannel = 1 })));
		session.AdvanceTo(session.Consumed + 16);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.25f).Within(1e-6f));
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
		Assert.That(transport.TryReadManualChannelVolume(document, pattern.Id, null, 0, out level), Is.True);
		Assert.That(level, Is.EqualTo(.5));
		await backend.Pump(Run(transport.SendPatternHoldEventAsync(document, unrelated.Id, 0,
			null, null, new LivePlaybackEvent(hold, [new NoteCutCommand()]))));
		session.AdvanceTo(session.Consumed + 16);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(backend.Current, Is.SameAs(session));

		// An incompatible cursor can author its own score but cannot
		// accidentally audition a different physical channel or reset playback.
		unrelated.Grid.GetOrCreateCell(8, 1).Note = new StartPatternNote(sample);
		document.MarkPatternNoteFieldsChanged(unrelated, 8, 1);
		var invalid = unrelated.CaptureRow(8, 1);
		Assert.ThrowsAsync<InvalidOperationException>(async () =>
			await backend.Pump(Run(transport.AuditionPatternRowAsync(document, unrelated.Id, 8,
				selectedChannel: 1, capture: invalid))));
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		Assert.That(transport.CurrentPlaybackSnapshot.IsActive, Is.True);
	}

	[Test]
	public async Task QueuePresentationQuantizationAndProducerAcknowledgedPauseResumeUseSameContext()
	{
		var backend = new Backend();
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Editor")
			{ RowCount = 8, ChannelCount = 1 };
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Editor sequence");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 5));
		document.Add(sequence);

		// Cold start below StartRow is intentional and is never a manual
		// audition row delivery. Also exercises production revision pinning.
		var result = await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 1,
			sequence.Id, 0, backingAudible: false));
		Assert.That(result.HasValue, Is.True);
		var handle = result!.Value;
		var session = backend.Current!;
		var initial = transport.GetRecordingHeadSnapshot(handle);
		Assert.That(initial.Availability, Is.EqualTo(RecordingHeadAvailability.Active));
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
		await transport.AuditionPatternRowAsync(document, pattern.Id, 1, sequence.Id, 0);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
		Assert.That(backend.Current, Is.SameAs(session));
		var first = initial.LatestVisit!.Value;
		Assert.That(first.Row, Is.EqualTo(1));
		Assert.That(first.StartRow, Is.EqualTo(5));
		Assert.That(first.SequenceEntryIndex, Is.Zero);
		long start = FrameTime.Ceiling(first.StartTime, Rate);
		long before = session.AdvanceTo(start + 59);
		var immediate = transport.AdmitRecordingTarget(handle, before);
		Assert.That(immediate.HasPresentationEvidence, Is.True);
		Assert.That(immediate.Result.Visit, Is.EqualTo(first));
		Assert.That(immediate.Result.Forward, Is.False);
		// Model input after the newest consumption observation. No editor
		// retry: the same decision object must become resolved on the PCM
		// owner, not when a UI task or prepared revision completes.
		var pending = transport.AdmitRecordingTarget(handle, session.NextObservationTimestamp);
		Assert.That(pending.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Pending));
		long midpoint = session.AdvanceTo(start + 60);
		session.AdvanceTo(start + 64);

		RecordingPresentationVisit position = transport.LookupRecordingPosition(handle, midpoint);
		Assert.That(position.Visit, Is.EqualTo(first));
		Assert.That(transport.GetLatestRecordingPosition(handle).Visit, Is.EqualTo(first));
		RecordingTarget backward = transport.LookupRecordingTarget(handle, before);
		RecordingTarget forward = transport.LookupRecordingTarget(handle, midpoint);
		Assert.That(backward.Visit, Is.EqualTo(first));
		Assert.That(backward.Forward, Is.False);
		Assert.That(forward.Availability, Is.EqualTo(RecordingTargetAvailability.Editable));
		Assert.That(forward.Forward, Is.True);
		Assert.That(forward.Visit!.Value.Row, Is.EqualTo(2));
		Assert.That(SpinWait.SpinUntil(() => pending.Result.Availability != RecordingTargetAvailability.Pending,
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(pending.Result, Is.EqualTo(forward));
		Assert.That(pending.ResolveFromEditor(), Is.EqualTo(forward));
		Assert.That(transport.GetRecordingHeadSnapshot(handle).LatestVisit, Is.EqualTo(forward.Visit),
			"producer lead must not select row 2 as the containing presentation row");
		Assert.That(await backend.Pump(transport.SetRecordingBackingAudibleAsync(handle, true)), Is.True);
		Assert.That(transport.LookupRecordingTarget(handle, midpoint), Is.EqualTo(forward),
			"dispatcher delay and a backing mode change cannot affect old ingress");

		pattern.Grid.GetOrCreateCell(3, 0).Volume = .5;
		document.MarkDataPatternChanged(pattern, 3, 0);
		var updated = document.CaptureManualSongRevision();
		Assert.That(await backend.Pump(transport.PublishRecordingRevisionAsync(handle, document)),
			Is.EqualTo(RecordingRevisionPublication.Accepted));
		Assert.That(transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value.Revision, Is.SameAs(first.Revision),
			"the already acquired row must keep its original pin");

		var pause = await backend.Pump(transport.PauseRecordingAsync(handle));
		Assert.That(pause.HasValue, Is.True);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.False,
			"parking permits stationary audition although the acquired row can still be finishing");
		Assert.That(pause!.Value.Visit, Is.EqualTo(forward.Visit),
			"park at the actual most recently acquired row, not the lagging display");
		Assert.That(transport.GetRecordingHeadSnapshot(handle).Termination!.Value.Reason,
			Is.EqualTo(RecordingHeadEndReason.ResumablePause));
		Assert.That(transport.LookupRecordingTarget(handle, Stopwatch.GetTimestamp()).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));

		var resumed = await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, pause.Value.Visit.Row,
			sequence.Id, pause.Value.Visit.SequenceEntryIndex, backingAudible: false));
		Assert.That(resumed.HasValue, Is.True);
		Assert.That(transport.IsSchedulingAutomaticRows, Is.True);
		Assert.That(resumed!.Value.ContextId, Is.EqualTo(handle.ContextId));
		Assert.That(resumed.Value.Generation, Is.Not.EqualTo(handle.Generation));
		Assert.That(backend.OpenCount, Is.EqualTo(1));
		var caught = transport.GetRecordingHeadSnapshot(resumed.Value).LatestVisit!.Value;
		Assert.That(caught.IsCatchUp, Is.True);
		Assert.That(caught.Ordinal, Is.EqualTo(pause.Value.Visit.Ordinal));
		Assert.That(caught.Revision, Is.SameAs(first.Revision));
		session.AdvanceTo(Math.Max(session.Consumed, FrameTime.Ceiling(caught.StartTime + TimeSpan.FromMilliseconds(120), Rate)));
		var successor = transport.GetRecordingHeadSnapshot(resumed.Value).LatestVisit!.Value;
		Assert.That(successor.Row, Is.EqualTo(3));
		Assert.That(successor.Revision, Is.SameAs(updated));
		await transport.InvalidateRecordingAsync(handle); // old handle must not clear new generation
		Assert.That(transport.GetRecordingHeadSnapshot(resumed.Value).Availability, Is.EqualTo(RecordingHeadAvailability.Active));
		Assert.That(await transport.SetRecordingBackingAudibleAsync(handle, true), Is.False);
		Assert.That(transport.LookupRecordingTarget(handle, midpoint).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(pending.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(immediate.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(await transport.SetRecordingTraversalAsync(handle, RecordingTraversal.SequenceOneShot), Is.False);

		// F8 cancels ownership before waiting for any producer command.
		await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(transport.GetRecordingHeadSnapshot(resumed.Value).Availability,
			Is.EqualTo(RecordingHeadAvailability.Unavailable));
		Assert.That(await transport.PauseRecordingAsync(resumed.Value), Is.Null);
	}

	[Test]
	public async Task ForwardDecisionResolvesWhenActualSuccessorIsAcquiredRatherThanPresented()
	{
		// Producer lead is shorter than half the row. By the time the
		// input is admitted, its presentation mapping is known but the
		// actual successor is still not acquired. No guessed successor
		// or editor-side retry is needed when the producer gets there.
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Long enough") { RowCount = 4 };
		document.Add(pattern);
		var handle = (await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 0)))!.Value;
		var session = backend.Current!;
		var first = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		long start = FrameTime.Ceiling(first.StartTime, Rate);
		long midpoint = session.AdvanceTo(start + 60);
		Assert.That(transport.GetRecordingHeadSnapshot(handle).LatestVisit, Is.EqualTo(first));
		var decision = transport.AdmitRecordingTarget(handle, midpoint);
		Assert.That(decision.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Pending));
		Assert.That(decision.HasPresentationEvidence, Is.True,
			"presentation is already pinned; only the real visit decision is pending");
		long beforeSuccessorPresentation = session.AdvanceTo(start + 100);
		Assert.That(SpinWait.SpinUntil(() => decision.Result.Availability != RecordingTargetAvailability.Pending,
			TimeSpan.FromSeconds(5)), Is.True);
		var next = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		Assert.That(next.Row, Is.EqualTo(1));
		Assert.That(decision.Result, Is.EqualTo(new RecordingTarget(
			RecordingTargetAvailability.Editable, handle.Generation, next, true, false)));
		Assert.That(transport.LookupRecordingPosition(handle, beforeSuccessorPresentation).Visit, Is.EqualTo(first));
	}

	[Test]
	public async Task PerformedPressUsesActualProducerFifoAndExactReleaseInSilentRecord()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		ObjectId sample = document.AllocateObjectId();
		using MemoryStream stream = new();
		using (BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true))
		{
			const int frames = Rate * 2;
			writer.Write("RIFF"u8);
			writer.Write(36 + frames * 2);
			writer.Write("WAVEfmt "u8);
			writer.Write(16);
			writer.Write((short)1);
			writer.Write((short)1);
			writer.Write(Rate);
			writer.Write(Rate * 2);
			writer.Write((short)2);
			writer.Write((short)16);
			writer.Write("data"u8);
			writer.Write(frames * 2);
			for (int i = 0; i < frames; i++) writer.Write((short)8192);
		}
		document.Add(SampleDefinition.CreateImported(sample, "Constant", "constant.wav", stream.ToArray()));
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Editor") { RowCount = 16, ChannelCount = 1 };
		document.Add(pattern);
		var handle = (await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 0, backingAudible: false)))!.Value;
		var session = backend.Current!;
		// Acquisition acknowledgement can precede presentation of the
		// first row by the entire queued lead. Admit only after the
		// actual attached source has entered that row.
		var initial = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		long startFrame = FrameTime.Ceiling(initial.StartTime, Rate);
		session.AdvanceTo(Math.Max(session.Consumed, startFrame + 10));
		long firstTime = session.NextObservationTimestamp;
		var firstDecision = transport.AdmitRecordingTarget(handle, firstTime);
		Assert.That(firstDecision.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Pending));
		var first = transport.StartPerformedRecordingNote(firstDecision, 0,
			new StartNoteCommand(sample, Volume: .5))!;
		Assert.That(first, Is.Not.Null);
		// Release arrives before a right-hand presentation observation
		// and must remain ordered behind that exact pending press.
		first.Release(cut: true);
		session.AdvanceTo(session.Consumed + 20);
		Assert.That(first.Status, Is.EqualTo(RecordingPerformedNoteStatus.Released));
		Assert.That(session.LastSubmittedSample, Is.EqualTo(0f).Within(1e-6f));

		long secondTime = session.AdvanceTo(session.Consumed + 4);
		var secondDecision = transport.AdmitRecordingTarget(handle, secondTime);
		var second = transport.StartPerformedRecordingNote(secondDecision, 0,
			new StartNoteCommand(sample, Volume: .5))!;
		Assert.That(second, Is.Not.Null);
		session.AdvanceTo(session.Consumed + 16);
		Assert.That(second.Status, Is.EqualTo(RecordingPerformedNoteStatus.Started));
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		Assert.That(transport.TryReadManualChannelVolume(document, pattern.Id, null, 0, out double volume), Is.True);
		Assert.That(volume, Is.EqualTo(.5));
		Assert.That(transport.TryReadManualChannelSource(document, pattern.Id, null, 0, out ObjectId remembered), Is.True);
		Assert.That(remembered, Is.EqualTo(sample));

		first.Release(cut: true); // old press cannot cut the newer one
		session.AdvanceTo(session.Consumed + 8);
		Assert.That(session.LastSubmittedSample, Is.EqualTo(.125f).Within(1e-6f));
		second.Release();
		session.AdvanceTo(session.Consumed + 8);
		Assert.That(second.Status, Is.EqualTo(RecordingPerformedNoteStatus.Released));
		// The producer has already processed Off and removed the physical
		// press from its active array. Supplantation may still cut its
		// exact release, without consulting the current channel.
		second.CutSupplanted();
		session.AdvanceTo(session.Consumed + 32);
		Assert.That(second.Status, Is.EqualTo(RecordingPerformedNoteStatus.Released));
		Assert.That(session.LastSubmittedSample, Is.EqualTo(0f).Within(1e-6f));
		// Explicit Cut shares the performed FIFO, including admission
		// before the next output observation. It addresses the current
		// root, independently of the MIDI press's ownership token.
		long thirdTime = session.NextObservationTimestamp;
		var thirdDecision = transport.AdmitRecordingTarget(handle, thirdTime);
		var third = transport.StartPerformedRecordingNote(thirdDecision, 0,
			new StartNoteCommand(sample, Volume: .5))!;
		Assert.That(third, Is.Not.Null);
		var cutDecision = transport.AdmitRecordingTarget(handle, thirdTime);
		Assert.That(transport.PerformRecordingLifecycle(cutDecision, 0, NoteDisplacementAction.Cut), Is.True);
		session.AdvanceTo(session.Consumed + 24);
		Assert.That(third.Status, Is.EqualTo(RecordingPerformedNoteStatus.Started));
		Assert.That(session.LastSubmittedSample, Is.EqualTo(0f).Within(1e-6f));
		third.Release();

		await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
		Assert.That(transport.StartPerformedRecordingNote(secondDecision, 0, new StartNoteCommand(sample)), Is.Null);
		Assert.That(transport.PerformRecordingLifecycle(cutDecision, 0, NoteDisplacementAction.Off), Is.False);
	}

	[Test]
	public async Task DeliberateJumpChangesExactOccurrenceAtNextNaturalBoundary()
	{
		var backend = new Backend(capacity: 32);
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeated") { RowCount = 6 };
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Arrangement");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 0));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 3));
		document.Add(sequence);
		var handle = (await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 0,
			sequence.Id, 0, RecordingTraversal.PatternRepeat)))!.Value;
		var session = backend.Current!;
		var first = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		long start = FrameTime.Ceiling(first.StartTime, Rate);
		long early = session.AdvanceTo(start + 30);
		Assert.That(await backend.Pump(transport.RequestRecordingJumpAsync(handle, pattern.Id, 1, 1)), Is.True);
		Assert.That(await backend.Pump(transport.RequestRecordingJumpAsync(handle, pattern.Id, 2, 1)), Is.True);
		Assert.That(transport.GetRecordingHeadSnapshot(handle).LatestVisit, Is.EqualTo(first),
			"request acknowledgement is not a new acquisition");
		Assert.That(transport.LookupRecordingPosition(handle, early).Visit, Is.EqualTo(first));
		long mid = session.AdvanceTo(start + 60);
		var target = transport.AdmitRecordingTarget(handle, mid);
		session.AdvanceTo(start + 100);
		var destination = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		Assert.That(destination.SequenceEntryIndex, Is.EqualTo(1));
		Assert.That(destination.Row, Is.EqualTo(2));
		Assert.That(destination.StartRow, Is.EqualTo(3));
		Assert.That(destination.IsNavigationDestination, Is.True);
		Assert.That(destination.StartTime - first.StartTime, Is.EqualTo(TimeSpan.FromMilliseconds(120)));
		Assert.That(destination.RootInvocationId, Is.EqualTo(first.RootInvocationId));
		Assert.That(target.ResolveFromEditor().Visit, Is.EqualTo(destination));
		session.AdvanceTo(start + 600);
		var repeat = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		Assert.That(repeat.SequenceEntryIndex, Is.EqualTo(1));
		Assert.That(repeat.Row, Is.EqualTo(3));
		Assert.That(backend.OpenCount, Is.EqualTo(1));
	}

	[Test]
	public async Task TraversalSwitchUsesCurrentExactOccurrenceWithoutRestartingHead()
	{
		var backend = new Backend();
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Repeated") { RowCount = 3 };
		document.Add(pattern);
		var sequence = new DataSequenceDefinition(document.AllocateObjectId(), "Arrangement");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 0));
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 0));
		document.Add(sequence);
		var handle = (await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 0,
			sequence.Id, 0, RecordingTraversal.SequenceOneShot)))!.Value;
		var session = backend.Current!;
		var first = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		long start = FrameTime.Ceiling(first.StartTime, Rate);
		session.AdvanceTo(start + 360);
		var secondOccurrence = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		Assert.That(secondOccurrence.SequenceEntryIndex, Is.EqualTo(1));
		Assert.That(await backend.Pump(transport.SetRecordingTraversalAsync(handle,
			RecordingTraversal.PatternRepeat)), Is.True);
		session.AdvanceTo(start + 720);
		var wrapped = transport.GetRecordingHeadSnapshot(handle).LatestVisit!.Value;
		Assert.That(wrapped.SequenceEntryIndex, Is.EqualTo(1));
		Assert.That(wrapped.Ordinal, Is.GreaterThan(secondOccurrence.Ordinal));
		Assert.That(wrapped.RootInvocationId, Is.EqualTo(first.RootInvocationId));
		Assert.That(await backend.Pump(transport.SetRecordingTraversalAsync(handle,
			RecordingTraversal.SequenceOneShot)), Is.True);
		session.AdvanceTo(start + 1200);
		Assert.That(transport.GetRecordingHeadSnapshot(handle).Termination?.Reason,
			Is.EqualTo(RecordingHeadEndReason.NaturalEnd));
		Assert.That(backend.OpenCount, Is.EqualTo(1));
	}

	[Test]
	public async Task EditorInvalidationFencesQueriesBeforeProducerClearsPausedLatch()
	{
		var backend = new Backend();
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Editor") { RowCount = 4 };
		document.Add(pattern);
		var handle = (await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, 0)))!.Value;
		var pause = (await backend.Pump(transport.PauseRecordingAsync(handle)))!.Value;
		var invalidate = transport.InvalidateRecordingAsync(handle);
		Assert.That(transport.GetRecordingHeadSnapshot(handle).Availability, Is.EqualTo(RecordingHeadAvailability.Unavailable));
		Assert.That(transport.LookupRecordingPosition(handle, Stopwatch.GetTimestamp()).Availability,
			Is.EqualTo(RecordingHeadAvailability.Unavailable));
		// Wait on the real producer acknowledgement without using a real device clock.
		async Task<bool> CompleteInvalidation() { await invalidate; return true; }
		await backend.Pump(CompleteInvalidation());
		var resumed = (await backend.Pump(transport.StartRecordingAsync(document, pattern.Id, pause.Visit.Row)))!.Value;
		Assert.That(resumed.Generation, Is.Not.EqualTo(handle.Generation));
		Assert.That(resumed.ContextId, Is.EqualTo(handle.ContextId));
		var visit = transport.GetRecordingHeadSnapshot(resumed).LatestVisit!.Value;
		Assert.That(visit.IsCatchUp, Is.False);
		Assert.That(visit.Ordinal, Is.Not.EqualTo(pause.Visit.Ordinal));
	}


	[Test]
	public async Task PanicDuringColdStartCannotLeaveAnAdmittedHead()
	{
		var backend = new Backend();
		using SongPlaybackTransport transport = new(backend, new PlaybackRequestAudioSourceFactory(Configuration()));
		var document = new SongDocument();
		var pattern = new DataPatternDefinition(document.AllocateObjectId(), "Cold") { RowCount = 4 };
		document.Add(pattern);
		var start = transport.StartRecordingAsync(document, pattern.Id, 0);
		var stop = transport.StopAsync();
		await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(10));
		if ((await start) is { } handle)
			Assert.That(transport.GetRecordingHeadSnapshot(handle).Availability, Is.EqualTo(RecordingHeadAvailability.Unavailable));
		Assert.That(transport.IsActive, Is.False);
	}


	[Test]
	public async Task LazyQueriesAndStaleCommandsDoNotInitializeAudio()
	{
		using var lazy = new LazySongPlaybackTransport(() => throw new InvalidOperationException("Unexpected lazy activation"));
		Assert.That(lazy.IsSchedulingAutomaticRows, Is.False);
		RecordingHeadHandle stale = new(10, 20, 30);
		Assert.That(lazy.GetRecordingHeadSnapshot(stale).Availability, Is.EqualTo(RecordingHeadAvailability.Unavailable));
		Assert.That(lazy.LookupRecordingPosition(stale, 1).Availability, Is.EqualTo(RecordingHeadAvailability.Unavailable));
		Assert.That(lazy.LookupRecordingTarget(stale, 1).Availability, Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(await lazy.PauseRecordingAsync(stale), Is.Null);
		Assert.That(await lazy.SetRecordingBackingAudibleAsync(stale, true), Is.False);
		Assert.That(await lazy.SetRecordingTraversalAsync(stale, RecordingTraversal.PatternRepeat), Is.False);
		Assert.That(await lazy.RequestRecordingJumpAsync(stale, ObjectId.None, 0), Is.False);
		Assert.That(lazy.AdmitRecordingTarget(stale, 1).Result.Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(await lazy.PublishRecordingRevisionAsync(stale, new SongDocument()), Is.EqualTo(RecordingRevisionPublication.Stale));
		await lazy.InvalidateRecordingAsync(stale);
	}
}
