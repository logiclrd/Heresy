using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Playback;
using Heresy.Render.Configuration;
using Heresy.Render.Playback;
using Heresy.Render.Sounds;

using NUnit.Framework;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class RevisionEventHandoffTests
{
	private sealed class Resolver(SongDocument document) : IIncrementalInvocationResolver
	{
		public bool TryResolve(ObjectId id, out SongObject? source)
			=> document.TryGet(id, out source);
	}

	private sealed class SilentResolver : ISoundResolver
	{
		public bool TryResolve(ObjectId sourceId, bool mixdown, out ISound? sound)
		{
			sound = null;
			return false;
		}
	}

	private static PlaybackSession Session()
		=> new(new RenderContext(new RenderConfiguration(1000,
			[new OutputChannelConfiguration(Vector3.Zero, positionalImportance: 0.0)])),
			new NoteScheduleBuilder().Freeze(), new SilentResolver());

	private static DataPatternDefinition AddPattern(SongDocument song, string name)
	{
		var pattern = new DataPatternDefinition(song.AllocateObjectId(), name)
		{ RowCount = 4, ChannelCount = 2 };
		song.Add(pattern);
		return pattern;
	}

	private static void Prime(PreparedIncrementalAudioSource source)
		=> typeof(PreparedIncrementalAudioSource).GetMethod("FindNextEvent",
			BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(source, [1000L]);

	private static object? Pending(PreparedIncrementalAudioSource source, string field)
		=> typeof(PreparedIncrementalAudioSource).GetField(field,
			BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(source);

	[TestCase(false)]
	[TestCase(true)]
	public void PrefetchedEventRetainsExactRevisionThroughBothLookaheadSlots(bool deferAtEditorBoundary)
	{
		SongDocument song = new();
		var old = AddPattern(song, "Old");
		var next = AddPattern(song, "Next");
		old.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)99U);
		next.Grid.GetOrCreateCell(1, 1).Note = new StartPatternNote((ObjectId)98U);
		var first = song.CaptureManualSongRevision();
		using var timeline = new IncrementalRecursiveTimeline(new SequencingContext(),
			new Resolver(first.Metadata.CreateDetachedBaseSnapshot().Document));
		timeline.AddRoot(old.Id, revision: first);
		List<(long Frame, ObjectId Id, ManualCatalog? Revision)> observed = [];
		using var source = new PreparedIncrementalAudioSource(timeline, Session(),
			prepareRevisionEvent: (note, frame, owner, revision) =>
			{
				foreach (var start in note.Commands.OfType<StartNoteCommand>())
					observed.Add((frame, start.SourceId, revision));
				return note;
			});
		if (deferAtEditorBoundary)
		{
			Func<long?> boundary = () => source.NextFrame < 120 ? 120L : null;
			typeof(PreparedIncrementalAudioSource).GetField("_editorNextPositionBoundaryFrame",
				BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(source, boundary);
		}
		Prime(source);
		Assert.That(Pending(source, deferAtEditorBoundary ? "_deferredStep" : "_pendingEvent"), Is.Not.Null);
		// The deferred slot may initially hold a structural Advance at
		// the same boundary; the normal render loop resumes it in order.
		Assert.That(observed, Is.Empty);
		Assert.That(source.NextFrame, Is.Zero);
		next.Grid[1, 1]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(next, 1, 1);
		var second = song.CaptureManualSongRevision();
		timeline.AddRoot(next.Id, revision: second);
		source.Render(400, new float[400]);
		Assert.That(observed.Count, Is.EqualTo(2));
		Assert.That(observed[0].Id, Is.EqualTo((ObjectId)99U));
		Assert.That(observed[0].Frame, Is.EqualTo(120));
		Assert.That(observed[0].Revision, Is.SameAs(first));
		Assert.That(observed[1].Id, Is.EqualTo((ObjectId)98U));
		Assert.That(observed[1].Revision, Is.SameAs(second));
	}

	[Test]
	public void CancellingPrefetchedRevisionDiscardsItsEvent()
	{
		SongDocument song = new();
		var old = AddPattern(song, "Old");
		var next = AddPattern(song, "Next");
		old.Grid.GetOrCreateCell(1, 0).Note = new StartPatternNote((ObjectId)99U);
		next.Grid.GetOrCreateCell(0, 1).Note = new StartPatternNote((ObjectId)98U);
		var first = song.CaptureManualSongRevision();
		using var timeline = new IncrementalRecursiveTimeline(new SequencingContext(),
			new Resolver(first.Metadata.CreateDetachedBaseSnapshot().Document));
		long root = timeline.AddRoot(old.Id, revision: first);
		List<ManualCatalog?> observed = [];
		using var source = new PreparedIncrementalAudioSource(timeline, Session(),
			prepareRevisionEvent: (note, frame, owner, revision) =>
			{
				if (note.Commands.OfType<StartNoteCommand>().Any())
					observed.Add(revision);
				return note;
			});
		Prime(source);
		Assert.That(Pending(source, "_pendingEvent"), Is.Not.Null);
		next.Grid[0, 1]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(next, 0, 1);
		var second = song.CaptureManualSongRevision();
		timeline.AddRoot(next.Id, revision: second);
		Assert.That(source.Cancel(root), Is.True);
		Assert.That(Pending(source, "_pendingEvent"), Is.Null);
		source.Render(140, new float[140]);
		Assert.That(observed.Count, Is.EqualTo(1));
		Assert.That(observed[0], Is.SameAs(second));
	}

	[Test]
	public void ManualRowDeliveryPassesExactRevisionAndLiveEventRemainsUnversioned()
	{
		SongDocument song = new();
		var parent = AddPattern(song, "Parent");
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote((ObjectId)99U);
		var first = song.CaptureManualPatternRow(parent.Id, 0);
		using var timeline = new IncrementalRecursiveTimeline(new SequencingContext(),
			new Resolver(first.Revision.Metadata.CreateDetachedBaseSnapshot().Document));
		long root = timeline.AddManualRoot(parent.Id, first.Revision);
		List<ManualCatalog?> observed = [];
		using var source = new PreparedIncrementalAudioSource(timeline, Session(),
			manualRoot: root, prepareRevisionEvent: (note, frame, owner, revision) =>
			{
				if (note.Commands.OfType<StartNoteCommand>().Any())
					observed.Add(revision);
				return note;
			});
		source.DeliverManualRow(0, capture: first.Row, revision: first.Revision);
		source.Render(60, new float[60]);
		parent.Grid[0, 0]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(parent, 0, 0);
		var second = song.CaptureManualPatternRow(parent.Id, 0);
		source.DeliverManualRow(0, capture: second.Row, revision: second.Revision);
		source.ApplyLiveEvent(ChannelTarget.Physical(1), [new StartNoteCommand((ObjectId)98U)]);
		Assert.That(observed.Count, Is.EqualTo(3));
		Assert.That(observed[0], Is.SameAs(first.Revision));
		Assert.That(observed[1], Is.SameAs(second.Revision));
		Assert.That(observed[2], Is.Null);
	}
}
