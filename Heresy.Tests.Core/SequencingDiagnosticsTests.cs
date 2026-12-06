using System;
using System.Linq;

using Heresy.Core.Diagnostics;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class SequencingDiagnosticsTests
{
	[Test]
	public void EmptyDiagnosticPollingDoesNotAllocate()
	{
		SequencingDiagnosticLog log = new();
		for (int i = 0; i < 256; i++)
		{
			log.TryDequeue(out _);
			log.Drain();
		}
		long before = GC.GetAllocatedBytesForCurrentThread();
		bool unexpected = false;
		for (int i = 0; i < 256; i++)
		{
			unexpected |= log.TryDequeue(out _);
			unexpected |= log.Drain().Length != 0;
		}
		long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(unexpected, Is.False);
		Assert.That(bytes, Is.Zero);
	}

	[Test]
	public void IndividualTransferAndBatchDrainPreserveFifoAndReportingCap()
	{
		SequencingDiagnosticLog log = new();
		for (int i = 0; i < 32; i++)
			log.ReportVirtualOwnershipIssue(i.ToString());
		Assert.That(log.TryDequeue(out SequencingDiagnostic? first), Is.True);
		Assert.That(first!.Message, Is.EqualTo("0"));
		log.ReportVirtualOwnershipIssue("suppressed");
		log.ReportVirtualOwnershipIssue("also suppressed");
		var rest = log.Drain();
		Assert.That(rest.Length, Is.EqualTo(32));
		for (int i = 0; i < 31; i++)
			Assert.That(rest[i].Message, Is.EqualTo((i + 1).ToString()));
		Assert.That(rest[^1].Code, Is.EqualTo(SequencingDiagnosticLog.VirtualOwnershipSuppressionCode));
		Assert.That(log.TryDequeue(out _), Is.False);
		Assert.That(log.VirtualOwnershipWarnings, Is.EqualTo(34));
	}

	[Test]
	public void EagerRawReceiverPostsWarningPerDroppedNoteAndStillEmitsChronologically()
	{
		SequencingContext context = new();
		NoteScheduleBuilder receiver = new();
		ChronologicalRawPatternNoteReceiver raw =
			new(receiver, context.Diagnostics);
		raw.Append(At(4));
		raw.Append(At(2));
		raw.Append(At(3));
		raw.Append(At(4));

		Assert.That(receiver.Freeze().Select(n => n.Offset.RowOffset),
			Is.EqualTo(new[] { 4d, 4d }));
		Assert.That(context.Diagnostics.DroppedOutOfOrderNotes, Is.EqualTo(2));
		SequencingDiagnostic[] messages = context.Diagnostics.Drain();
		Assert.That(messages, Has.Length.EqualTo(2));
		Assert.That(messages.All(m => m.Code == "HRSEQ001"), Is.True);
		Assert.That(messages.Select(m => m.Row), Is.EqualTo(new[] { 2d, 3d }));
		Assert.That(context.Diagnostics.Drain(), Is.Empty);
	}

	[Test]
	public void WarningQueueIsBoundedAcrossFlattenedAndMixdownChildren()
	{
		SequencingContext parent = new();
		SequencingContext flattened = parent.FlattenedChild();
		SequencingContext mixdown = parent.MixdownChild();
		Assert.That(flattened.Diagnostics, Is.SameAs(parent.Diagnostics));
		Assert.That(mixdown.Diagnostics, Is.SameAs(parent.Diagnostics));

		ChronologicalRawPatternNoteReceiver raw = new(
			new NoteScheduleBuilder(), flattened.Diagnostics);
		raw.Append(At(10));
		int attempts = SequencingDiagnosticLog.MaximumIndividualMessages + 1000;
		for (int i = 0; i < attempts; i++)
			raw.Append(At(1));

		Assert.That(parent.Diagnostics.DroppedOutOfOrderNotes, Is.EqualTo(attempts));
		SequencingDiagnostic[] messages = parent.Diagnostics.Drain();
		Assert.That(messages, Has.Length.EqualTo(
			SequencingDiagnosticLog.MaximumIndividualMessages + 1));
		Assert.That(messages.Take(SequencingDiagnosticLog.MaximumIndividualMessages)
			.All(m => m.Code == "HRSEQ001"), Is.True);
		Assert.That(messages.Last().Code, Is.EqualTo("HRSEQ002"));
		Assert.That(parent.Diagnostics.SuppressedWarnings,
			Is.EqualTo(attempts - SequencingDiagnosticLog.MaximumIndividualMessages));
		// A drained queue must not restart the message rate cap.
		ChronologicalRawPatternNoteReceiver later = new(
			new NoteScheduleBuilder(), mixdown.Diagnostics);
		later.Append(At(10));
		later.Append(At(0));
		Assert.That(parent.Diagnostics.Drain(), Is.Empty);
		Assert.That(parent.Diagnostics.DroppedOutOfOrderNotes,
			Is.EqualTo(attempts + 1));
	}

	[Test]
	public void ReplayRequiredSeekHintsAreCappedAcrossDrainsWithoutChangingOtherCategories()
	{
		SequencingDiagnosticLog log = new();
		for (int n = 0; n < 16; n++)
			log.ReportExpensiveSourceSeek("Oxx native offset", 256);
		Assert.That(log.Drain(), Has.Length.EqualTo(16));

		for (int n = 0; n < 100; n++)
			log.ReportExpensiveSourceSeek("Qxy retrigger", 0);
		var remainder = log.Drain();
		Assert.That(remainder.Count(x => x.Code
			== SequencingDiagnosticLog.ExpensiveSourceSeekCode),
			Is.EqualTo(16));
		Assert.That(remainder.Count(x => x.Code
			== SequencingDiagnosticLog.ExpensiveSourceSeekSuppressionCode),
			Is.EqualTo(1));
		Assert.That(log.ExpensiveSourceSeeks, Is.EqualTo(116));
		log.ReportExpensiveSourceSeek("Oxx native offset", 512);
		Assert.That(log.Drain(), Is.Empty);
		log.ReportIgnoredFlatteningEffect("Arpeggio", 1);
		Assert.That(log.Drain().Single().Code,
			Is.EqualTo(SequencingDiagnosticLog.IgnoredFlatteningEffectCode));
	}

	[Test]
	public void InvalidChannelFilterCommandsRateLimitSeparatelyFromNoteFilterErrors()
	{
		SequencingContext parent = new();
		SequencingContext child = parent.MixdownChild();
		for (int n = 0; n < 120; n++)
			child.Diagnostics.ReportChannelFilterCommandIssue("invalid stage");
		var messages = parent.Diagnostics.Drain();
		Assert.That(messages.Count(m => m.Code
			== SequencingDiagnosticLog.ChannelFilterCommandCode),
			Is.EqualTo(SequencingDiagnosticLog.MaximumIndividualMessages));
		Assert.That(messages.Count(m => m.Code
			== SequencingDiagnosticLog.ChannelFilterCommandSuppressionCode),
			Is.EqualTo(1));
		Assert.That(parent.Diagnostics.RejectedChannelFilterCommands,
			Is.EqualTo(120));
		parent.Diagnostics.ReportChannelFilterCommandIssue("unavailable");
		Assert.That(parent.Diagnostics.Drain(), Is.Empty);
		parent.Diagnostics.ReportNoteFilterCommandIssue("no note");
		Assert.That(parent.Diagnostics.Drain().Single().Code,
			Is.EqualTo(SequencingDiagnosticLog.NoteFilterCommandCode));
	}

	[Test]
	public void InvalidNoteFilterCommandsShareOneRateLimitedDiagnosticBudgetAcrossDrains()
	{
		SequencingContext root = new();
		SequencingContext child = root.FlattenedChild();
		Assert.That(child.Diagnostics, Is.SameAs(root.Diagnostics));
		for (int n = 0; n < 19; n++)
			root.Diagnostics.ReportNoteFilterCommandIssue("no current note");
		Assert.That(root.Diagnostics.Drain(), Has.Length.EqualTo(19));
		for (int n = 0; n < 100; n++)
			child.Diagnostics.ReportNoteFilterCommandIssue(
				"invalid structural stage assignment");
		SequencingDiagnostic[] messages = root.Diagnostics.Drain();
		Assert.That(messages.Count(m => m.Code
			== SequencingDiagnosticLog.NoteFilterCommandCode), Is.EqualTo(13));
		Assert.That(messages.Count(m => m.Code
			== SequencingDiagnosticLog.NoteFilterCommandSuppressionCode),
			Is.EqualTo(1));
		Assert.That(root.Diagnostics.RejectedNoteFilterCommands, Is.EqualTo(119));
		root.Diagnostics.ReportNoteFilterCommandIssue("missing definition");
		Assert.That(root.Diagnostics.Drain(), Is.Empty,
			"draining must not permit warning-spam resurgence");
		// Rate limiting note Filters must not silence unrelated diagnostics.
		root.Diagnostics.ReportExpensiveSourceSeek("Oxx", 24);
		Assert.That(root.Diagnostics.Drain().Single().Code,
			Is.EqualTo(SequencingDiagnosticLog.ExpensiveSourceSeekCode));
	}

	[Test]
	public void ConcurrentProducerAndConsumerPreserveBoundedDiagnostics()
	{
		SequencingDiagnosticLog log = new();
		System.Collections.Generic.List<SequencingDiagnostic> received = [];
		System.Threading.Tasks.Task producer = System.Threading.Tasks.Task.Run(() =>
		{
			for (int i = 0; i < 4000; i++)
				log.ReportDroppedOutOfOrderNote(1, 4);
		});

		while (!producer.IsCompleted)
			received.AddRange(log.Drain());
		producer.GetAwaiter().GetResult();
		received.AddRange(log.Drain());

		Assert.That(log.DroppedOutOfOrderNotes, Is.EqualTo(4000));
		Assert.That(received, Has.Count.EqualTo(
			SequencingDiagnosticLog.MaximumIndividualMessages + 1));
		Assert.That(received.Count(m => m.Code == "HRSEQ001"),
			Is.EqualTo(SequencingDiagnosticLog.MaximumIndividualMessages));
		Assert.That(received.Count(m => m.Code == "HRSEQ002"),
			Is.EqualTo(1));
		Assert.That(log.Drain(), Is.Empty);
	}

	[Test]
	public void SharedTimelineReportsDiscardedTimingCommandWithoutExecutingIt()
	{
		SequencingContext context = new();
		using IncrementalPatternTimeline timeline = new(context);
		timeline.Add(new TestRawSteps(), 4, context);
		while (timeline.TryStep(out _)) { }

		Assert.That(context.State.Tempo, Is.EqualTo(125));
		Assert.That(context.Diagnostics.DroppedOutOfOrderNotes, Is.EqualTo(1));
		var messages = context.Diagnostics.Drain();
		Assert.That(messages, Has.Length.EqualTo(1));
		Assert.That(messages[0].Code, Is.EqualTo("HRSEQ001"));
		Assert.That(messages[0].Row, Is.EqualTo(1));
	}

	private static NoteEvent At(double row)
		=> new(new MusicalTime(TimeSpan.Zero, row),
			ChannelTarget.Physical(0), [new NoteCutCommand()]);

	private sealed class TestRawSteps : IIncrementalRawPatternNoteGenerator
	{
		public System.Collections.Generic.IEnumerable<RawPatternStep>
			EnumerateRawSteps(SequencingContext context)
		{
			yield return new RawPatternStep.Emit(At(2));
			yield return new RawPatternStep.Emit(new NoteEvent(
				new MusicalTime(TimeSpan.Zero, 1),
				ChannelTarget.Global, [new SetTempoCommand(250)]));
			yield return new RawPatternStep.Emit(At(3));
		}
	}
}
