using System;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class ManualSongRevisionTests
{
	private static DataPatternDefinition AddPattern(SongDocument song, string name)
	{
		var pattern = new DataPatternDefinition(song.AllocateObjectId(), name)
		{ RowCount = 8, ChannelCount = 3 };
		song.Add(pattern);
		return pattern;
	}

	private static StartNoteCommand[] Starts(DataPatternDefinition.CapturedRow row)
		=> row.EnumerateRawSteps(new SequencingContext { ResolvePatternSourcesAtRowTime = true })
			.OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands)
			.OfType<StartNoteCommand>().ToArray();

	[Test]
	public void AuditionVolumeUsesSeparatePlaybackCaptureWhileValidatingAuthoredRevision()
	{
		var song = new SongDocument();
		var pattern = AddPattern(song, "Pattern");
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Note = new StartPatternNote();
		cell.Volume = .25;
		var original = pattern.CaptureRow(0, 0);
		var preview = original.WithAuditionNoteVolume(.75);
		var pinned = song.CaptureManualPatternRow(pattern.Id, 0, selectedChannel: 0, capture: preview);
		Assert.That(Starts(pinned.Row).Single().Volume, Is.EqualTo(.75));
		Assert.That(Starts(original).Single().Volume, Is.EqualTo(.25));
		Assert.That(cell.Volume, Is.EqualTo(.25));
		cell.Volume = .5;
		song.MarkPatternNoteFieldsChanged(pattern, 0, 0);
		Assert.Throws<InvalidOperationException>(() => song.CaptureManualPatternRow(pattern.Id, 0,
			selectedChannel: 0, capture: preview));
	}

	[Test]
	public void CompatibleGesturesPinExactSongAndRowWithoutReplacingTheBase()
	{
		SongDocument song = new();
		var parent = AddPattern(song, "Parent");
		var child = AddPattern(song, "Child");
		parent.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote(child.Id);
		child.Grid.GetOrCreateCell(0, 0).Note = new StartPatternNote();
		child.Grid[0, 0]!.Volume = .5;
		var old = song.CaptureManualPatternRow(parent.Id, 0);
		child.Grid[0, 0]!.Volume = 0;
		song.MarkPatternNoteFieldsChanged(child, 0, 0);
		var latest = song.CaptureManualPatternRow(parent.Id, 0);
		Assert.That(latest.Revision.Metadata, Is.SameAs(old.Revision.Metadata));
		Assert.That(old.Revision.Superseder, Is.SameAs(latest.Revision));
		Assert.That(latest.Revision.Objects[parent.Id], Is.SameAs(old.Revision.Objects[parent.Id]));
		Assert.That(Starts(old.Revision.Objects[child.Id].Value.CaptureRow(0)).Single().Volume, Is.EqualTo(.5));
		Assert.That(Starts(latest.Revision.Objects[child.Id].Value.CaptureRow(0)).Single().Volume, Is.EqualTo(0.0));
		Assert.That(song.CaptureManualSongRevision(), Is.SameAs(latest.Revision));

		parent.Grid[0, 0]!.Note = new StartPatternNote(child.Id, pitchMultiplier: 2);
		song.MarkPatternNoteFieldsChanged(parent, 0, 0);
		var third = song.CaptureManualPatternRow(parent.Id, 0);
		Assert.That(Starts(latest.Row).Single().PitchMultiplier, Is.EqualTo(1));
		Assert.That(Starts(third.Row).Single().PitchMultiplier, Is.EqualTo(2));
	}

	[Test]
	public void ChordCaptureValidatesSelectedCellsAndRejectsStaleRows()
	{
		SongDocument song = new();
		var pattern = AddPattern(song, "Chord");
		for (int channel = 0; channel < 3; channel++)
			pattern.Grid.GetOrCreateCell(0, channel).Note = new StartPatternNote();
		var chord = pattern.CaptureChannels(0, new[] { 0, 2 });
		var delivery = song.CaptureManualPatternRow(pattern.Id, 0, capture: chord);
		Assert.That(delivery.Row, Is.SameAs(chord));
		Assert.That(Starts(delivery.Row).Length, Is.EqualTo(2));
		pattern.Grid[0, 2]!.Volume = .25;
		song.MarkPatternNoteFieldsChanged(pattern, 0, 2);
		Assert.Throws<InvalidOperationException>(() => song.CaptureManualPatternRow(pattern.Id, 0, capture: chord));
		Assert.That(Starts(delivery.Row)[1].Volume, Is.Null);
		var single = song.CaptureManualPatternRow(pattern.Id, 0, selectedChannel: 2);
		Assert.That(Starts(single.Row).Single().Volume, Is.EqualTo(.25));
	}

	[Test]
	public void IncompatibleMembershipAndSequenceEditsStartSeparateDetachedBases()
	{
		SongDocument song = new();
		var pattern = AddPattern(song, "Pattern");
		DataSequenceDefinition sequence = new(song.AllocateObjectId(), "Order");
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 2));
		song.Add(sequence);
		var first = song.CaptureManualPatternRow(pattern.Id, 2, sequenceId: sequence.Id, sequenceEntryIndex: 0);
		Assert.Throws<ArgumentException>(() => song.CaptureManualPatternRow(pattern.Id, 1,
			sequenceId: sequence.Id, sequenceEntryIndex: 0));
		var copy = first.Revision.Metadata.CreateDetachedBaseSnapshot();
		((DataSequenceDefinition)copy.Document.Objects[sequence.Id]).Entries.Clear();
		Assert.That(song.CaptureManualPatternRow(pattern.Id, 2,
			sequenceId: sequence.Id, sequenceEntryIndex: 0).Revision, Is.SameAs(first.Revision));
		Assert.That(first.Revision.Metadata.TryGetObjectKind(sequence.Id, out var kind), Is.True);
		Assert.That(kind, Is.EqualTo(SongObjectKind.Sequence));
		sequence.Entries.Clear();
		sequence.Entries.Add(new SequenceEntry(pattern.Id, 0));
		song.MarkChanged(true);
		var second = song.CaptureManualPatternRow(pattern.Id, 0, sequenceId: sequence.Id, sequenceEntryIndex: 0);
		Assert.That(second.Revision.Metadata, Is.Not.SameAs(first.Revision.Metadata));
		Assert.That(first.Revision.Superseder, Is.Null);
		Assert.That(((DataSequenceDefinition)first.Revision.Metadata.CreateDetachedBaseSnapshot()
			.Document.Objects[sequence.Id]).Entries[0].StartRow, Is.EqualTo(2));
		song.Remove(pattern.Id);
		var third = song.CaptureManualSongRevision();
		Assert.That(third.Objects.ContainsKey(pattern.Id), Is.False);
		Assert.That(first.Revision.Objects.ContainsKey(pattern.Id), Is.True);
	}

	[Test]
	public void IncompatibleEditReleasesAuthoringBaseBeforeNextCapture()
	{
		SongDocument song = new();
		var a = AddPattern(song, "A");
		var b = AddPattern(song, "B");
		var first = song.CaptureManualSongRevision();
		Assert.That(song.ManualRevisionHeadForTesting, Is.SameAs(first));
		song.MarkChanged(false);
		Assert.That(song.ManualRevisionHeadForTesting, Is.SameAs(first));

		// Even a membership edit explicitly marked non-audio must not
		// retain removed objects in the authoring identity map.
		Assert.That(song.Remove(b.Id, affectsAudio: false), Is.True);
		Assert.That(song.ManualRevisionHeadForTesting, Is.Null);
		Assert.That(song.HasManualRevisionMembersForTesting, Is.False);
		Assert.That(first.Objects.ContainsKey(b.Id), Is.True);
		var second = song.CaptureManualSongRevision();
		Assert.That(second.Objects.ContainsKey(b.Id), Is.False);
		Assert.That(second.Objects.ContainsKey(a.Id), Is.True);
		song.MarkChanged(true);
		Assert.That(song.ManualRevisionHeadForTesting, Is.Null);
		Assert.That(song.HasManualRevisionMembersForTesting, Is.False);
		Assert.That(second.Objects.ContainsKey(a.Id), Is.True);
	}

	[Test]
	public void UnchangedSongHeadCaptureAllocatesNothing()
	{
		SongDocument song = new();
		_ = AddPattern(song, "A");
		_ = AddPattern(song, "B");
		var first = song.CaptureManualSongRevision();
		for (int i = 0; i < 256; i++)
			_ = song.CaptureManualSongRevision();
		long before = GC.GetAllocatedBytesForCurrentThread();
		var current = first;
		for (int i = 0; i < 1024; i++)
			current = song.CaptureManualSongRevision();
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(current, Is.SameAs(first));
		Assert.That(allocated, Is.Zero);
	}
}
