using System;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Reflection;

using Avalonia.Headless.NUnit;
using Heresy.UserInterface;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.Scripting.Compilation;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class DocumentCompilationWarmupTests
{
	private sealed class TempDir : IDisposable
	{
		public string Path { get; } = System.IO.Path.Combine(
			System.IO.Path.GetTempPath(), "heresy-compilation-warmup-" + Guid.NewGuid().ToString("N"));
		public TempDir() => Directory.CreateDirectory(Path);
		public void Dispose() => Directory.Delete(Path, recursive: true);
	}

	private static (SongDocument Document, ScriptEnvelopeDefinition Envelope) Song(string expression)
	{
		SongDocument document = new();
		var envelope = new ScriptEnvelopeDefinition(document.AllocateObjectId(), "Envelope")
		{ Source = expression };
		document.Add(envelope);
		return (document, envelope);
	}

	[AvaloniaTest]
	public async Task MainWindowStartsWarmupOnOpenAndCommittedScriptEditButNotRefresh()
	{
		using TempDir temp = new();
		var author = new DocumentWorkspace();
		var original = EnvelopeDocumentEditor.CreateScriptEnvelope(author, "Envelope", "0.5");
		string path = Path.Combine(temp.Path, "warmup.hm.json");
		author.SaveAs(path);
		MainWindow window = new();
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		var workspace = (DocumentWorkspace)typeof(MainWindow).GetField("_workspace", flags)!
			.GetValue(window)!;
		var warmup = (DocumentCompilationWarmup)typeof(MainWindow).GetField("_compilationWarmup", flags)!
			.GetValue(window)!;
		void Refresh() => typeof(MainWindow).GetMethod("RefreshDocumentView", flags)!
			.Invoke(window, ["Opened", null]);
		window.Show();
		try
		{
			workspace.Open(path);
			var envelope = (ScriptEnvelopeDefinition)workspace.Document.Objects[original.Id];
			Assert.That(envelope.CompilationCache.IsPrepared, Is.False);
			Refresh();
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.That(warmup.State.Error, Is.Null);
			Assert.That(envelope.CompilationCache.GetPrepared().Evaluator!(0, -1), Is.EqualTo(0.5));
			Assert.That(workspace.IsModified, Is.False);
			long generation = warmup.State.Generation;
			Refresh();
			Assert.That(warmup.State.Generation, Is.EqualTo(generation));
			var originalHolder = envelope.CompilationCache;
			envelope.Source = "0.25";
			workspace.Document.MarkChanged(affectsAudio: true);
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.That(warmup.State.Generation, Is.GreaterThan(generation));
			Assert.That(warmup.State.Progress, Is.EqualTo(new ScriptWarmupProgress(1, 1)));
			Assert.That(warmup.State.CompletedAt, Is.Not.Null);
			Assert.That(envelope.CompilationCache.GetPrepared().Evaluator!(0, -1), Is.EqualTo(0.25));
			Assert.That(originalHolder.GetPrepared().Evaluator!(0, -1), Is.EqualTo(0.5));
			generation = warmup.State.Generation;
			envelope.ReleaseDuration = TimeSpan.FromSeconds(1);
			workspace.Document.MarkChanged(affectsAudio: true);
			Assert.That(warmup.State.Generation, Is.EqualTo(generation));
			workspace.Document.MarkPatternNoteFieldsChanged();
			Assert.That(warmup.State.Generation, Is.EqualTo(generation));
			workspace.Open(path);
			var reopened = (ScriptEnvelopeDefinition)workspace.Document.Objects[original.Id];
			Assert.That(reopened.CompilationCache, Is.Not.SameAs(envelope.CompilationCache));
			Refresh();
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.That(warmup.State.Generation, Is.GreaterThan(generation));
			Assert.That(reopened.CompilationCache.IsPrepared, Is.True);
			Assert.That(workspace.IsModified, Is.False);
		}
		finally
		{
			workspace.New();
			window.Close();
		}
	}

	[Test]
	public async Task EditedInstrumentExpressionOnlyPreparesNewSlot()
	{
		var (document, envelope) = Song("0.5");
		var instrument = new Heresy.Core.Instruments.ScriptInstrumentDefinition(
			document.AllocateObjectId(), "Instrument") { Source = "-1" };
		document.Add(instrument);
		DocumentCompilationWarmup warmup = new();
		try
		{
			warmup.Start(document);
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			var envelopeHolder = envelope.CompilationCache;
			var selector = instrument.SelectorCompilationCache;
			var nna = instrument.NnaCompilationCache;
			var pitch = instrument.PitchCompilationCache;
			instrument.PitchExpression = "2.0";
			warmup.ObserveEdits(document);
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.That(warmup.State.Progress, Is.EqualTo(new ScriptWarmupProgress(1, 1)));
			Assert.That(warmup.State.CompletedAt, Is.Not.Null);
			Assert.That(envelope.CompilationCache, Is.SameAs(envelopeHolder));
			Assert.That(instrument.SelectorCompilationCache, Is.SameAs(selector));
			Assert.That(instrument.NnaCompilationCache, Is.SameAs(nna));
			Assert.That(instrument.PitchCompilationCache, Is.Not.SameAs(pitch));
			Assert.That(instrument.PitchCompilationCache.GetPrepared().Evaluator!(1), Is.EqualTo(2.0));
		}
		finally { warmup.Cancel(); }
	}

	[Test]
	public async Task ActualWarmupUsesSnapshotHoldersWithoutDirtyingSong()
	{
		var (document, envelope) = Song("0.5");
		uint revision = document.DocumentRevision, audio = document.AudioRevision;
		DocumentCompilationWarmup warmup = new();
		try
		{
			warmup.Start(document);
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.That(warmup.State.Running, Is.False);
			Assert.That(warmup.State.Error, Is.Null);
			Assert.That(warmup.State.Progress, Is.EqualTo(new ScriptWarmupProgress(1, 1)));
			Assert.That(envelope.CompilationCache.GetPrepared().Evaluator!(0, -1), Is.EqualTo(0.5));
			Assert.That(document.DocumentRevision, Is.EqualTo(revision));
			Assert.That(document.AudioRevision, Is.EqualTo(audio));
			warmup.Start(document);
			Assert.That(warmup.State.Running, Is.False);
			Assert.That(warmup.State.Progress, Is.Null, "already prepared document needs no job");
		}
		finally { warmup.Cancel(); }
	}

	[Test]
	public async Task ReplacementCancelsOldGenerationAndSerializesWorkers()
	{
		var (first, _) = Song("0.5");
		var (second, _) = Song("0.25");
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using ManualResetEventSlim release = new();
		int calls = 0;
		CancellationToken firstToken = default;
		DocumentCompilationWarmup warmup = new((snapshot, token, progress) =>
		{
			if (Interlocked.Increment(ref calls) == 1)
			{
				firstToken = token;
				progress(new(0, 1));
				entered.SetResult();
				if (!release.Wait(TimeSpan.FromSeconds(20)))
					throw new TimeoutException("Test did not release compiler");
				// Simulate a stale completion and unexpected exception
				// after a noninterruptible compiler invocation.
				progress(new(1, 1));
				throw new InvalidOperationException("stale error");
			}
			secondEntered.SetResult();
			ScriptCompilationWarmup.Prepare(snapshot, token, progress);
		});
		try
		{
			warmup.Start(first);
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
			long generation = warmup.State.Generation;
			warmup.Start(second);
			Assert.That(firstToken.IsCancellationRequested, Is.True);
			Assert.That(warmup.State.Generation, Is.GreaterThan(generation));
			Assert.That(warmup.State.Progress, Is.Null);
			Assert.That(secondEntered.Task.IsCompleted, Is.False);
			release.Set();
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.That(secondEntered.Task.IsCompletedSuccessfully, Is.True);
			Assert.That(warmup.State.Progress, Is.EqualTo(new ScriptWarmupProgress(1, 1)));
			Assert.That(warmup.State.Error, Is.Null);
			Assert.That(warmup.State.Running, Is.False);
		}
		finally { release.Set(); warmup.Cancel(); }
	}

	[Test]
	public async Task DemandCancellationReturnsBeforeCompilerAndIgnoresLateProgress()
	{
		var (document, _) = Song("0.5");
		TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using ManualResetEventSlim release = new();
		CancellationToken captured = default;
		DocumentCompilationWarmup warmup = new((_, token, progress) =>
		{
			captured = token;
			entered.SetResult();
			if (!release.Wait(TimeSpan.FromSeconds(20)))
				throw new TimeoutException("Test did not release compiler");
			progress(new(1, 1));
		});
		try
		{
			warmup.Start(document);
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
			warmup.Cancel();
			Assert.That(captured.IsCancellationRequested, Is.True);
			Assert.That(warmup.Completion.IsCompleted, Is.False);
			Assert.That(warmup.State.Running, Is.False);
			release.Set();
			await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(20));
			Assert.That(warmup.State.Progress, Is.Null);
			Assert.That(warmup.State.Error, Is.Null);
		}
		finally { release.Set(); warmup.Cancel(); }
	}
}
