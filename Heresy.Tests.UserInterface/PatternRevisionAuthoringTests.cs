using System;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternRevisionAuthoringTests
{
	private static NoteEvent[] Events(ObjectRevision<DataPatternDefinition.FrozenContent> revision)
		=> revision.Value.EnumerateRawSteps(new SequencingContext { ResolvePatternSourcesAtRowTime = true })
			.OfType<RawPatternStep.Emit>().Select(e => e.Note).ToArray();

	private static StartNoteCommand[] Starts(ObjectRevision<DataPatternDefinition.FrozenContent> revision)
		=> Events(revision).SelectMany(e => e.Commands).OfType<StartNoteCommand>().ToArray();

	[Test]
	public void CommittedCellEditsAdvanceOnlyChangedPatternAndPreservePinnedContents()
	{
		DocumentWorkspace work = new();
		var a = PatternDocumentEditor.CreateDataPattern(work, "A", 16, 2);
		var b = PatternDocumentEditor.CreateDataPattern(work, "B", 16, 2);
		var document = work.Document;
		PatternDocumentEditor.SetMaskedEntry(work, a, 3, 1,
			PatternEditMask.Note | PatternEditMask.Source | PatternEditMask.Volume,
			new StartPatternNote(b.Id), b.Id, .5);
		var original = document.CaptureDataPatternRevision(a);
		var untouched = document.CaptureDataPatternRevision(b);
		uint manual = document.ManualPreparationRevision;
		PatternDocumentEditor.SetVolume(work, a, 3, 1, .25);
		PatternDocumentEditor.SetVolume(work, a, 3, 1, .75);
		var changed = document.CaptureDataPatternRevision(a);
		Assert.That(original.Superseder, Is.SameAs(changed));
		Assert.That(Starts(original).Single().Volume, Is.EqualTo(.5));
		Assert.That(Starts(changed).Single().Volume, Is.EqualTo(.75));
		Assert.That(document.CaptureDataPatternRevision(b), Is.SameAs(untouched));
		Assert.That(document.ManualPreparationRevision, Is.EqualTo(manual));
		PatternDocumentEditor.SetVolume(work, a, 3, 1, .75);
		Assert.That(document.CaptureDataPatternRevision(a), Is.SameAs(changed));

		// Two distinct cell edits before capture take the conservative
		// per-Pattern comparison, preserving both committed changes.
		PatternDocumentEditor.SetVolume(work, a, 3, 1, .125);
		PatternDocumentEditor.SetNote(work, a, 7, 0, new StartPatternNote(b.Id));
		var both = document.CaptureDataPatternRevision(a);
		Assert.That(Starts(both).Length, Is.EqualTo(2));
		Assert.That(Starts(both)[0].Volume, Is.EqualTo(.125));
		Assert.That(Starts(changed).Single().Volume, Is.EqualTo(.75));
	}

	[Test]
	public void BroadEffectsLayoutAndHistoryReplayPublishNewForwardValues()
	{
		DocumentWorkspace work = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(work, "A", 8, 2);
		var document = work.Document;
		var cell = pattern.Grid.GetOrCreateCell(2, 1);
		cell.Note = new StartPatternNote(pattern.Id);
		cell.Volume = .5;
		cell.Effects.Add(new RetriggerPatternEffect(0x22));
		document.MarkDataPatternChanged();
		var context = PatternEditorContext.ForPattern(document, pattern);
		var before = PatternHistoryState.Capture(work, context);
		var first = document.CaptureDataPatternRevision(pattern);

		cell.Effects.Clear();
		cell.Effects.Add(new SetTempoPatternEffect(180));
		document.MarkDataPatternChanged();
		var edited = document.CaptureDataPatternRevision(pattern);
		Assert.That(Events(edited).SelectMany(e => e.Commands).OfType<SetTempoCommand>().Count(),
			Is.EqualTo(1));
		Assert.That(Events(first).SelectMany(e => e.Commands).OfType<ApplyRetriggerCommand>().Count(),
			Is.EqualTo(1));

		Assert.That(PatternDocumentEditor.InsertRow(work, pattern, 0, null), Is.True);
		PatternDocumentEditor.UpdateLayout(work, pattern, 12, 2, 4, 16);
		context.Refresh();
		var shifted = document.CaptureDataPatternRevision(pattern);
		Assert.That(shifted.Value.RowCount, Is.EqualTo(12));
		Assert.That(Events(shifted).Any(e => e.Offset.RowOffset == 3), Is.True);
		Assert.That(before.Restore(work, context), Is.True);
		var restored = document.CaptureDataPatternRevision(pattern);
		Assert.That(shifted.Superseder, Is.SameAs(restored));
		Assert.That(restored, Is.Not.SameAs(first));
		Assert.That(restored.Value.RowCount, Is.EqualTo(8));
		Assert.That(Events(restored).SelectMany(e => e.Commands).OfType<ApplyRetriggerCommand>().Count(),
			Is.EqualTo(1));
		Assert.That(Events(first).Any(e => e.Offset.RowOffset == 2), Is.True);
	}

	[Test]
	public void SharedMutableCellUsesBroadInvalidationIncludingOtherPatterns()
	{
		DocumentWorkspace work = new();
		var a = PatternDocumentEditor.CreateDataPattern(work, "A", 4, 2);
		var b = PatternDocumentEditor.CreateDataPattern(work, "B", 4, 2);
		PatternCell shared = new() { Note = new StartPatternNote(b.Id), Volume = .5 };
		a.Grid[0, 0] = shared;
		a.Grid[1, 0] = shared;
		b.Grid[2, 1] = shared;
		work.Document.MarkDataPatternChanged();
		var oldA = work.Document.CaptureDataPatternRevision(a);
		var oldB = work.Document.CaptureDataPatternRevision(b);
		Assert.That(shared.IsSharedByGridPositions, Is.True);
		PatternDocumentEditor.SetVolume(work, a, 0, 0, .25);
		Assert.That(Starts(work.Document.CaptureDataPatternRevision(a)).Select(n => n.Volume),
			Is.EqualTo(new double?[] { .25, .25 }));
		Assert.That(Starts(work.Document.CaptureDataPatternRevision(b)).Single().Volume, Is.EqualTo(.25));
		Assert.That(Starts(oldA).Select(n => n.Volume), Is.EqualTo(new double?[] { .5, .5 }));
		Assert.That(Starts(oldB).Single().Volume, Is.EqualTo(.5));
		a.Grid.ClearCell(0, 0);
		a.Grid.ClearCell(1, 0);
		Assert.That(shared.IsSharedByGridPositions, Is.False);
	}

	[Test]
	public void UnclassifiedChangeRefreshesCachedMetadataAndRejectsDetachedObject()
	{
		DocumentWorkspace work = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(work, "Original", 8, 2);
		var document = work.Document;
		var old = document.CaptureDataPatternRevision(pattern);
		pattern.Name = "Renamed";
		document.MarkChanged(affectsAudio: false);
		var renamed = document.CaptureDataPatternRevision(pattern);
		Assert.That(renamed.Value.Name, Is.EqualTo("Renamed"));
		Assert.That(old.Value.Name, Is.EqualTo("Original"));
		document.Remove(pattern.Id);
		Assert.Throws<InvalidOperationException>(() => document.CaptureDataPatternRevision(pattern));
	}

	[Test]
	public void UnchangedAuthoringRevisionCaptureIsAllocationFree()
	{
		DocumentWorkspace work = new();
		var pattern = PatternDocumentEditor.CreateDataPattern(work, "A", 64, 8);
		var document = work.Document;
		var first = document.CaptureDataPatternRevision(pattern);
		for (int i = 0; i < 256; i++)
			_ = document.CaptureDataPatternRevision(pattern);
		long before = GC.GetAllocatedBytesForCurrentThread();
		var current = first;
		for (int i = 0; i < 1024; i++)
			current = document.CaptureDataPatternRevision(pattern);
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(current, Is.SameAs(first));
		Assert.That(allocated, Is.Zero);
	}
}
