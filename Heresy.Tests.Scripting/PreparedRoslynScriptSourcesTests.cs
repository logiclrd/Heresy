using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AwesomeAssertions;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Persistence;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Scripting.Compilation;

using NUnit.Framework;

namespace Heresy.Tests.Scripting;

[TestFixture]
public sealed class PreparedRoslynScriptSourcesTests
{
	[Test]
	public void WarmupPreparesAllOrdinarySlotsWithoutChangingTheDocument()
	{
		SongDocument document = new();
		var pattern = new ScriptPatternDefinition((ObjectId)1U, "Pattern")
		{ Source = "Cut(0, 0);" };
		var sequence = new ScriptSequenceDefinition((ObjectId)2U, "Sequence")
		{ Source = "return null;" };
		var instrument = new ScriptInstrumentDefinition((ObjectId)3U, "Instrument")
		{ Source = "-1", PitchExpression = "2.0", NnaExpression = "InstrumentNnaAction.Fade" };
		var envelope = new ScriptEnvelopeDefinition((ObjectId)4U, "Envelope")
		{ Source = "0.5" };
		var invalid = new ScriptEnvelopeDefinition((ObjectId)5U, "Invalid")
		{ Source = "unknownScalarName" };
		var invalidPattern = new ScriptPatternDefinition((ObjectId)6U, "Invalid pattern")
		{ Source = "System.IO.File.ReadAllText(\"forbidden\");" };
		document.Add(pattern);
		document.Add(sequence);
		document.Add(instrument);
		document.Add(envelope);
		document.Add(invalid);
		document.Add(invalidPattern);
		uint revision = document.DocumentRevision, audioRevision = document.AudioRevision;
		var snapshot = SongDocumentSnapshot.Create(document);
		List<ScriptWarmupProgress> progress = [];
		ScriptCompilationWarmup.Prepare(snapshot, progress: progress.Add);
		progress.Should().Equal(Enumerable.Range(0, 8).Select(n => new ScriptWarmupProgress(n, 8)));
		pattern.CompilationCache.IsPrepared(false).Should().BeTrue();
		pattern.CompilationCache.IsPrepared(true).Should().BeFalse();
		sequence.CompilationCache.IsPrepared(false).Should().BeTrue();
		sequence.CompilationCache.IsPrepared(true).Should().BeFalse();
		instrument.SelectorCompilationCache.GetPrepared().Evaluator!(1).Should().Be(-1);
		instrument.PitchCompilationCache.GetPrepared().Evaluator!(1).Should().Be(2.0);
		instrument.NnaCompilationCache.IsPrepared.Should().BeTrue();
		envelope.CompilationCache.GetPrepared().Evaluator!(0, -1).Should().Be(0.5);
		invalid.CompilationCache.GetPrepared().Failure.Should().NotBeNullOrEmpty();
		Action read = () => invalidPattern.CompilationCache.GetPrepared(false);
		read.Should().Throw<NotSupportedException>();
		var prepared = new PreparedRoslynIncrementalScriptSources(snapshot);
		prepared.TryResolve(pattern.Id, out var resolved).Should().BeTrue();
		prepared.CompilePattern((ScriptPatternDefinition)resolved!).Should()
			.BeSameAs(pattern.CompilationCache.GetPrepared(false));
		progress.Clear();
		ScriptCompilationWarmup.Prepare(SongDocumentSnapshot.Create(document), progress: progress.Add);
		progress.Should().Equal(new ScriptWarmupProgress(0, 0));
		document.DocumentRevision.Should().Be(revision);
		document.AudioRevision.Should().Be(audioRevision);
	}

	[Test]
	public void WarmupCancellationAndEditsKeepCompletedVersionsReusable()
	{
		SongDocument document = new();
		var pattern = new ScriptPatternDefinition((ObjectId)1U, "Pattern")
		{ Source = "Cut(0, 0);" };
		var envelope = new ScriptEnvelopeDefinition((ObjectId)2U, "Envelope")
		{ Source = "0.5" };
		document.Add(pattern);
		document.Add(envelope);
		var snapshot = SongDocumentSnapshot.Create(document);
		var oldPattern = pattern.CompilationCache;
		var oldEnvelope = envelope.CompilationCache;
		pattern.Source = "Off(0, 0);";
		using CancellationTokenSource cancellation = new();
		List<ScriptWarmupProgress> progress = [];
		Action run = () => ScriptCompilationWarmup.Prepare(snapshot, cancellation.Token, p =>
		{
			progress.Add(p);
			if (p.Completed == 1)
				cancellation.Cancel();
		});
		run.Should().Throw<OperationCanceledException>();
		progress.Should().Equal(new ScriptWarmupProgress(0, 2), new ScriptWarmupProgress(1, 2));
		// Whichever slot completed first is reusable, and the changed
		// Pattern cannot receive the old snapshot's compilation.
		(oldPattern.IsPrepared(false) ^ oldEnvelope.IsPrepared).Should().BeTrue();
		pattern.CompilationCache.IsPrepared(false).Should().BeFalse();
		progress.Clear();
		ScriptCompilationWarmup.Prepare(snapshot, progress: progress.Add);
		progress.Should().Equal(new ScriptWarmupProgress(0, 1), new ScriptWarmupProgress(1, 1));
		oldPattern.IsPrepared(false).Should().BeTrue();
		oldEnvelope.IsPrepared.Should().BeTrue();
		pattern.CompilationCache.IsPrepared(false).Should().BeFalse();
		progress.Clear();
		ScriptCompilationWarmup.Prepare(SongDocumentSnapshot.Create(document), progress: progress.Add);
		progress.Should().Equal(new ScriptWarmupProgress(0, 1), new ScriptWarmupProgress(1, 1));
		pattern.CompilationCache.IsPrepared(false).Should().BeTrue();
		pattern.CompilationCache.GetPrepared(false).Should().NotBeSameAs(oldPattern.GetPrepared(false));
	}

	[Test]
	public void PreparationCapturesSnapshotAndReusesCompiledCodeAcrossInvocations()
	{
		SongDocument authoring = new();
		ScriptSequenceDefinition sequence = new((ObjectId)10U, "Root")
		{
			Source = "return sequenceIndex == 0 ? Play(_O(11)) : null;",
		};
		ScriptPatternDefinition pattern = new((ObjectId)11U, "Child")
		{
			RowCount = 1,
			ChannelCount = 1,
			Source = "Cut(0, 0);",
		};
		authoring.Add(sequence);
		authoring.Add(pattern);
		SongDocumentSnapshot snapshot = SongDocumentSnapshot.Create(authoring);

		PreparedRoslynIncrementalScriptSources prepared = new(snapshot);

		// Changes to either the authoring document or the supplied snapshot
		// cannot alter what was prepared for this playback session.
		pattern.Source = "Off(0, 0);";
		sequence.Source = "return null;";
		pattern.RowCount = 9;
		ScriptPatternDefinition snapshotPattern =
			(ScriptPatternDefinition)snapshot.Document.Objects[pattern.Id];
		snapshotPattern.Source = "Off(0, 0);";
		snapshotPattern.RowCount = 9;

		prepared.TryResolve(pattern.Id, out SongObject? resolved).Should().BeTrue();
		resolved.Should().BeOfType<ScriptPatternDefinition>()
			.Which.RowCount.Should().Be(1);

		var firstPatternFactory = prepared.CompilePattern(
			(ScriptPatternDefinition)resolved!);
		var secondPatternFactory = prepared.CompilePattern(
			(ScriptPatternDefinition)resolved!);
		firstPatternFactory.Should().BeSameAs(secondPatternFactory);

		prepared.TryResolve(sequence.Id, out SongObject? sequenceSource)
			.Should().BeTrue();
		var sequenceFactory = prepared.CompileSequence(
			(ScriptSequenceDefinition)sequenceSource!);
		sequenceFactory.Should().BeSameAs(prepared.CompileSequence(
			(ScriptSequenceDefinition)sequenceSource!));

		foreach (int _ in Enumerable.Range(0, 2))
		{
			using IncrementalRecursiveTimeline timeline =
				prepared.CreateTimeline(new SequencingContext());
			timeline.AddRoot(sequence.Id);
			List<NoteEvent> events = [];
			while (timeline.TryStep(out IncrementalPatternTimelineStep? step))
				if (step is IncrementalPatternTimelineStep.Emit emit)
					events.Add(emit.Note);

			events.Should().ContainSingle();
			events[0].Commands.Single().Should().BeOfType<NoteCutCommand>();
			timeline.Elapsed.Should().Be(TimeSpan.FromMilliseconds(120));
		}
	}

	[Test]
	public void InvalidScriptFailsOnlyWhenReferencedAndBeforeItsPlaybackStarts()
	{
		SongDocument document = new();
		ScriptPatternDefinition invalid = new((ObjectId)21U, "Invalid")
		{
			Source = "System.IO.File.ReadAllText(\"forbidden\");",
		};
		document.Add(invalid);

		PreparedRoslynIncrementalScriptSources prepared = new(
			SongDocumentSnapshot.Create(document));
		prepared.TryResolve(invalid.Id, out SongObject? source).Should().BeTrue();
		Action compileWhenUsed = () => prepared.CompilePattern(
			(ScriptPatternDefinition)source!);
		compileWhenUsed.Should().Throw<NotSupportedException>()
			.WithMessage("*HRS2001*");
	}

	[Test]
	public void ScriptedSequenceCreatesIndependentRngBoundLookupInstances()
	{
		SongDocument document = new();
		ScriptSequenceDefinition source = new((ObjectId)30U, "Random")
		{
			Source = "return sequenceIndex == 0 ? (Random() < 0.5 ? Play(_O(1)) : Play(_O(2))) : null;",
		};
		document.Add(source);
		PreparedRoslynIncrementalScriptSources prepared = new(
			SongDocumentSnapshot.Create(document));
		prepared.TryResolve(source.Id, out SongObject? resolved).Should().BeTrue();
		ISequenceEntrySourceFactory factory =
			prepared.CompileSequence((ScriptSequenceDefinition)resolved!);

		static ObjectId[] Pick(ISequenceEntrySourceFactory sourceFactory)
		{
			ISequenceEntryProvider provider = sourceFactory.Create(
				new SequencingContext(random: new DeterministicRandom(12345)));
			return Enumerable.Range(0, 4)
				.Select(i => provider.GetSequenceEntry(i, 0, i == 0 ? -1 : 0)!.PatternId)
				.ToArray();
		}

		Pick(factory).Should().Equal(Pick(factory));
	}

	[Test]
	public void ObjectHoldersReuseFactoriesAcrossSnapshotsButNotChangedInputs()
	{
		var document = new SongDocument();
		var pattern = new ScriptPatternDefinition((ObjectId)11U, "Pattern")
		{
			Source = "Cut(0, 0);", RowCount = 1, ChannelCount = 1,
		};
		var sequence = new ScriptSequenceDefinition((ObjectId)12U, "Sequence")
		{
			Source = "return sequenceIndex == 0 ? Play(_O(11)) : null;",
		};
		document.Add(pattern);
		document.Add(sequence);
		PreparedRoslynIncrementalScriptSources Prepare(bool trace = false)
			=> new(SongDocumentSnapshot.Create(document),
				trace ? sequence.Id : null, trace ? pattern.Id : null);
		IIncrementalRawPatternNoteGenerator Pattern(PreparedRoslynIncrementalScriptSources prepared)
		{
			prepared.TryResolve(pattern.Id, out var source).Should().BeTrue();
			return prepared.CompilePattern((ScriptPatternDefinition)source!);
		}
		ISequenceEntrySourceFactory Sequence(PreparedRoslynIncrementalScriptSources prepared)
		{
			prepared.TryResolve(sequence.Id, out var source).Should().BeTrue();
			return prepared.CompileSequence((ScriptSequenceDefinition)source!);
		}
		var originalPatternHolder = pattern.CompilationCache;
		var originalSequenceHolder = sequence.CompilationCache;
		var coldSnapshot = SongDocumentSnapshot.Create(document);
		var coldCopy = SongDocumentSnapshot.Create(coldSnapshot.Document);
		((ScriptPatternDefinition)coldCopy.Document.Objects[pattern.Id]).CompilationCache
			.Should().BeSameAs(originalPatternHolder);
		((ScriptSequenceDefinition)coldCopy.Document.Objects[sequence.Id]).CompilationCache
			.Should().BeSameAs(originalSequenceHolder);
		originalPatternHolder.IsPrepared(false).Should().BeFalse();
		var first = new PreparedRoslynIncrementalScriptSources(coldCopy);
		originalPatternHolder.IsPrepared(false).Should().BeTrue();
		originalSequenceHolder.IsPrepared(false).Should().BeTrue();
		var second = Prepare();
		Pattern(first).Should().BeSameAs(Pattern(second));
		Sequence(first).Should().BeSameAs(Sequence(second));
		first.TryResolve(pattern.Id, out var a);
		second.TryResolve(pattern.Id, out var b);
		a.Should().NotBeSameAs(b);
		var traced = Prepare(true);
		Pattern(traced).Should().NotBeSameAs(Pattern(first));
		Sequence(traced).Should().NotBeSameAs(Sequence(first));
		Pattern(Prepare(true)).Should().BeSameAs(Pattern(traced));
		Sequence(Prepare()).Should().BeSameAs(Sequence(first));

		// Fresh execution per snapshot, even when factories are shared.
		foreach (var prepared in new[] { first, second })
		{
			using var timeline = prepared.CreateTimeline(new SequencingContext());
			timeline.AddRoot(sequence.Id);
			List<NoteEvent> notes = [];
			while (timeline.TryStep(out var step))
				if (step is IncrementalPatternTimelineStep.Emit emit) notes.Add(emit.Note);
			notes.Should().ContainSingle();
			notes[0].Commands.Single().Should().BeOfType<NoteCutCommand>();
		}
		string unchangedPatternSource = pattern.Source;
		string unchangedSequenceSource = sequence.Source;
		pattern.Source = unchangedPatternSource;
		sequence.Source = unchangedSequenceSource;
		pattern.Name = "Renamed";
		pattern.MinorHighlightRows = 2;
		pattern.RowCount = 1;
		pattern.ChannelCount = 1;
		pattern.CompilationCache.Should().BeSameAs(originalPatternHolder);
		sequence.CompilationCache.Should().BeSameAs(originalSequenceHolder);
		pattern.RowCount = 2;
		pattern.CompilationCache.Should().NotBeSameAs(originalPatternHolder);
		var resized = Prepare();
		Pattern(resized).Should().NotBeSameAs(Pattern(first));
		pattern.ChannelCount = 2;
		Pattern(Prepare()).Should().NotBeSameAs(Pattern(resized));
		pattern.Source = "Off(0, 0);";
		sequence.Source = "return null;";
		var edited = Prepare();
		Pattern(edited).Should().NotBeSameAs(Pattern(resized));
		Sequence(edited).Should().NotBeSameAs(Sequence(first));
		pattern.Source = "Cut(0, 0);";
		pattern.RowCount = 1;
		pattern.ChannelCount = 1;
		// A reverted source creates a new holder; the previous snapshot
		// still owns and can execute the historical compiled version.
		Pattern(Prepare()).Should().NotBeSameAs(Pattern(first));
		Pattern(new PreparedRoslynIncrementalScriptSources(coldSnapshot))
			.Should().BeSameAs(Pattern(first));
		Sequence(new PreparedRoslynIncrementalScriptSources(coldSnapshot))
			.Should().BeSameAs(Sequence(first));
	}

	[Test]
	public void ConcurrentPreparationOfOneSlotCompilesOnlyOnce()
	{
		var holder = new PreparedScriptCache<object>();
		var ordinary = new object();
		var traced = new object();
		int attempts = 0;
		Parallel.For(0, 16, _ => holder.Prepare(false, () =>
		{
			Interlocked.Increment(ref attempts);
			return ordinary;
		}));
		attempts.Should().Be(1);
		holder.GetPrepared(false).Should().BeSameAs(ordinary);
		holder.IsPrepared(true).Should().BeFalse();
		holder.Prepare(true, () => traced);
		holder.GetPrepared(true).Should().BeSameAs(traced);
		holder.GetPrepared(false).Should().BeSameAs(ordinary);
	}

	[Test]
	public void UnexpectedPreparationFailureCanBeRetriedButPlaybackNeverCompiles()
	{
		var holder = new PreparedScriptCache<object>();
		Action read = () => holder.GetPrepared(false);
		read.Should().Throw<InvalidOperationException>();
		Action fail = () => holder.Prepare(false, () => throw new InvalidOperationException("Transient failure"));
		fail.Should().Throw<InvalidOperationException>().WithMessage("Transient failure");
		holder.IsPrepared(false).Should().BeFalse();
		var expected = new object();
		holder.Prepare(false, () => expected);
		holder.GetPrepared(false).Should().BeSameAs(expected);
	}

	[Test]
	public void FailureIsSharedOnlyByUnchangedVersionAndSlot()
	{
		var document = new SongDocument();
		var pattern = new ScriptPatternDefinition((ObjectId)21U, "Invalid")
		{
			Source = "System.IO.File.ReadAllText(\"forbidden\");",
		};
		document.Add(pattern);
		var old = SongDocumentSnapshot.Create(document);
		var holder = pattern.CompilationCache;
		var prepared = new PreparedRoslynIncrementalScriptSources(old);
		holder.IsPrepared(false).Should().BeTrue();
		holder.IsPrepared(true).Should().BeFalse();
		var another = new PreparedRoslynIncrementalScriptSources(SongDocumentSnapshot.Create(document));
		Action read = () => holder.GetPrepared(false);
		read.Should().Throw<NotSupportedException>().WithMessage("*HRS2001*");
		another.TryResolve(pattern.Id, out var failed);
		((ScriptPatternDefinition)failed!).CompilationCache.Should().BeSameAs(holder);
		Action failedRead = () => another.CompilePattern((ScriptPatternDefinition)failed!);
		failedRead.Should().Throw<NotSupportedException>().WithMessage("*HRS2001*");
		pattern.Source = "Cut(0, 0);";
		pattern.CompilationCache.Should().NotBeSameAs(holder);
		var corrected = new PreparedRoslynIncrementalScriptSources(SongDocumentSnapshot.Create(document));
		corrected.TryResolve(pattern.Id, out var resolved);
		corrected.CompilePattern((ScriptPatternDefinition)resolved!).Should().NotBeNull();
		prepared.TryResolve(pattern.Id, out var historical);
		Action oldRead = () => prepared.CompilePattern((ScriptPatternDefinition)historical!);
		oldRead.Should().Throw<NotSupportedException>().WithMessage("*HRS2001*");
	}

	[Test]
	public void IndependentObjectsAndDiskReloadDoNotShareHoldersOrChangePersistentContent()
	{
		var document = new SongDocument();
		var first = new ScriptPatternDefinition((ObjectId)1U, "First") { Source = "Cut(0, 0);" };
		var second = new ScriptPatternDefinition((ObjectId)2U, "Second") { Source = first.Source };
		var sequence = new ScriptSequenceDefinition((ObjectId)3U, "Sequence") { Source = "return null;" };
		document.Add(first);
		document.Add(second);
		document.Add(sequence);
		string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cache-test.hm.json");
		string before = SongDocumentJson.Serialize(document, path);
		uint revision = document.DocumentRevision;
		uint audioRevision = document.AudioRevision;
		_ = new PreparedRoslynIncrementalScriptSources(SongDocumentSnapshot.Create(document));
		first.CompilationCache.GetPrepared(false).Should().NotBeSameAs(second.CompilationCache.GetPrepared(false));
		document.DocumentRevision.Should().Be(revision);
		document.AudioRevision.Should().Be(audioRevision);
		SongDocumentJson.Serialize(document, path).Should().Be(before);
		var reopened = SongDocumentJson.Deserialize(before, path);
		var restored = (ScriptPatternDefinition)reopened.Objects[first.Id];
		restored.CompilationCache.Should().NotBeSameAs(first.CompilationCache);
		restored.CompilationCache.IsPrepared(false).Should().BeFalse();
		((ScriptSequenceDefinition)reopened.Objects[sequence.Id]).CompilationCache.IsPrepared(false).Should().BeFalse();
	}

	[Test]
	public void ConcurrentSnapshotsPrepareTheSameFactories()
	{
		var document = new SongDocument();
		var pattern = new ScriptPatternDefinition((ObjectId)1U, "Pattern") { Source = "Cut(0, 0);" };
		var sequence = new ScriptSequenceDefinition((ObjectId)2U, "Sequence") { Source = "return null;" };
		document.Add(pattern);
		document.Add(sequence);
		var a = SongDocumentSnapshot.Create(document);
		var b = SongDocumentSnapshot.Create(document);
		PreparedRoslynIncrementalScriptSources? first = null, second = null;
		Parallel.Invoke(
			() => first = new PreparedRoslynIncrementalScriptSources(a),
			() => second = new PreparedRoslynIncrementalScriptSources(b));
		var preparedFirst = first ?? throw new InvalidOperationException("First preparation did not complete.");
		var preparedSecond = second ?? throw new InvalidOperationException("Second preparation did not complete.");
		preparedFirst.TryResolve(pattern.Id, out var p1);
		preparedSecond.TryResolve(pattern.Id, out var p2);
		preparedFirst.CompilePattern((ScriptPatternDefinition)p1!).Should()
			.BeSameAs(preparedSecond.CompilePattern((ScriptPatternDefinition)p2!));
		preparedFirst.TryResolve(sequence.Id, out var s1);
		preparedSecond.TryResolve(sequence.Id, out var s2);
		preparedFirst.CompileSequence((ScriptSequenceDefinition)s1!).Should()
			.BeSameAs(preparedSecond.CompileSequence((ScriptSequenceDefinition)s2!));
	}
}
