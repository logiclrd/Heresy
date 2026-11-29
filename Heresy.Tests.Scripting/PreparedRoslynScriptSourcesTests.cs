using System;
using System.Collections.Generic;
using System.Linq;

using AwesomeAssertions;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Scripting.Compilation;

using NUnit.Framework;

namespace Heresy.Tests.Scripting;

[TestFixture]
public sealed class PreparedRoslynScriptSourcesTests
{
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
	public void SharedCacheReusesFactoriesAcrossSnapshotsButNotChangedInputs()
	{
		var cache = new IncrementalScriptCompilationCache();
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
				trace ? sequence.Id : null, trace ? pattern.Id : null, cache);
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
		var first = Prepare();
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
		pattern.RowCount = 2;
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
		Pattern(Prepare()).Should().BeSameAs(Pattern(first));
	}

	[Test]
	public void CacheIsBoundedAndInvalidSourceDoesNotPoisonCorrectedSource()
	{
		var cache = new IncrementalScriptCompilationCache(capacity: 2);
		var pattern = new ScriptPatternDefinition((ObjectId)1U, "Pattern")
		{
			Source = "Cut(0, 0);", RowCount = 1, ChannelCount = 1,
		};
		var first = cache.CompilePattern(pattern);
		pattern.Source = "Off(0, 0);";
		var second = cache.CompilePattern(pattern);
		pattern.Source = "Cut(0, 0);";
		cache.CompilePattern(pattern).Should().BeSameAs(first); // refresh LRU
		pattern.Source = "System.IO.File.ReadAllText(\"forbidden\");";
		Action invalid = () => cache.CompilePattern(pattern);
		invalid.Should().Throw<NotSupportedException>().WithMessage("*HRS2001*");
		invalid.Should().Throw<NotSupportedException>().WithMessage("*HRS2001*");
		pattern.Source = "Cut(0, 0);";
		cache.CompilePattern(pattern).Should().BeSameAs(first);
		pattern.Source = "Off(0, 0);";
		cache.CompilePattern(pattern).Should().NotBeSameAs(second);
	}
}
