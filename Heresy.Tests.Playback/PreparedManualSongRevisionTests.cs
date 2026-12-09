using System;
using System.Diagnostics;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Playback;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class PreparedManualSongRevisionTests
{
	[TestCase(64)]
	[TestCase(1024)]
	public void ProfileCompatibleRevisionCaptureAndPreparation(int rows)
	{
		const int patterns = 32, channels = 8, warmup = 64, measured = 64;
		SongDocument song = new();
		DataPatternDefinition? edited = null;
		for (int i = 0; i < patterns; i++)
		{
			var pattern = new DataPatternDefinition(song.AllocateObjectId(), $"Pattern {i}")
			{ RowCount = rows, ChannelCount = channels };
			// Sparse but nonempty rows across the entire grid.
			for (int row = 0; row < rows; row += 8)
				pattern.Grid.GetOrCreateCell(row, 0).Note = new StartPatternNote();
			song.Add(pattern);
			edited = pattern;
		}
		var target = edited!;
		var cell = target.Grid[0, 0]!;
		cell.Effects.Add(Effect("rowTime * 2"));
		var first = song.CaptureManualSongRevision();
		var prepared = PreparedManualSongRevision.Prepare(first);
		var evaluator = prepared.GetParametricEvaluator("rowTime * 2");

		void Edit(int i)
		{
			cell.Volume = (i & 1) == 0 ? .25 : .5;
			song.MarkPatternNoteFieldsChanged(target, 0, 0);
		}
		for (int i = 0; i < warmup; i++)
		{
			Edit(i);
			prepared = PreparedManualSongRevision.Prepare(song.CaptureManualSongRevision(), prepared);
		}
		long captureBytes = 0, prepareBytes = 0, captureTicks = 0, prepareTicks = 0;
		for (int i = 0; i < measured; i++)
		{
			Edit(i);
			long before = GC.GetAllocatedBytesForCurrentThread();
			long start = Stopwatch.GetTimestamp();
			var gesture = song.CaptureManualPatternRow(target.Id, 0, selectedChannel: 0);
			long mid = Stopwatch.GetTimestamp();
			long bytes = GC.GetAllocatedBytesForCurrentThread();
			prepared = PreparedManualSongRevision.Prepare(gesture.Revision, prepared);
			long end = Stopwatch.GetTimestamp();
			prepareBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
			captureBytes += bytes - before;
			captureTicks += mid - start;
			prepareTicks += end - mid;
		}
		Assert.That(prepared.Revision.Metadata, Is.SameAs(first.Metadata));
		Assert.That(prepared.GetParametricEvaluator("rowTime * 2"), Is.SameAs(evaluator));

		var head = prepared.Revision;
		for (int i = 0; i < 256; i++)
			_ = PreparedManualSongRevision.Prepare(song.CaptureManualSongRevision(), prepared);
		long unchangedStart = GC.GetAllocatedBytesForCurrentThread();
		long t0 = Stopwatch.GetTimestamp();
		for (int i = 0; i < 1024; i++)
			prepared = PreparedManualSongRevision.Prepare(song.CaptureManualSongRevision(), prepared);
		long elapsed = Stopwatch.GetTimestamp() - t0;
		long unchangedBytes = GC.GetAllocatedBytesForCurrentThread() - unchangedStart;
		TestContext.Progress.WriteLine($"Manual revision authoring: patterns={patterns}, rows={rows}, channels={channels}, " +
			$"capture bytes/gesture={(double)captureBytes / measured:F1}, " +
			$"prepare bytes/gesture={(double)prepareBytes / measured:F1}, " +
			$"capture us/gesture={captureTicks * 1e6 / Stopwatch.Frequency / measured:F2}, " +
			$"prepare us/gesture={prepareTicks * 1e6 / Stopwatch.Frequency / measured:F2}, " +
			$"unchanged bytes={unchangedBytes}, unchanged us/HEAD={elapsed * 1e6 / Stopwatch.Frequency / 1024:F2}");
		Assert.That(prepared.Revision, Is.SameAs(head));
		Assert.That(unchangedBytes, Is.Zero);
	}

	private static ParametricPatternEffect Effect(string expression)
		=> new(ParametricEffectParameter.GlobalVolume, TimeSpan.FromSeconds(1), expression);

	[Test]
	public void ChangedExpressionsArePreparedBeforeDeliveryAndOldDelegatesRemainPinned()
	{
		SongDocument song = new();
		DataPatternDefinition pattern = new(song.AllocateObjectId(), "Pattern");
		song.Add(pattern);
		var cell = pattern.Grid.GetOrCreateCell(0, 0);
		cell.Effects.Add(Effect("elapsedSeconds + 1"));
		var first = PreparedManualSongRevision.Prepare(song.CaptureManualSongRevision());
		var original = first.GetParametricEvaluator("elapsedSeconds + 1");
		Assert.That(original(2, 0), Is.EqualTo(3));
		Assert.That(PreparedManualSongRevision.Prepare(first.Revision, first), Is.SameAs(first));
		Assert.That(PreparedManualSongRevision.Prepare(first.Revision), Is.SameAs(first));
		Assert.That(first.Revision.GetPreparedResource<PreparedManualSongRevision>(), Is.SameAs(first));

		cell.Effects.Add(Effect("rowTime * 2"));
		song.MarkDataPatternChanged(pattern, 0, 0);
		var second = PreparedManualSongRevision.Prepare(song.CaptureManualSongRevision(), first);
		Assert.That(second.GetParametricEvaluator("elapsedSeconds + 1"), Is.SameAs(original));
		Assert.That(second.GetParametricEvaluator("rowTime * 2")(0, 3), Is.EqualTo(6));
		Assert.Throws<InvalidOperationException>(() => first.GetParametricEvaluator("rowTime * 2"));
		cell.Effects.Clear();
		cell.Effects.Add(Effect("rowTime + missing"));
		song.MarkDataPatternChanged(pattern, 0, 0);
		var invalid = song.CaptureManualSongRevision();
		Assert.That(invalid.GetPreparedResource<PreparedManualSongRevision>(), Is.Null);
		Assert.Throws<InvalidOperationException>(() =>
			PreparedManualSongRevision.Prepare(invalid, second));
		Assert.That(invalid.GetPreparedResource<PreparedManualSongRevision>(), Is.Null);
		Assert.That(second.GetParametricEvaluator("rowTime * 2")(0, 3), Is.EqualTo(6));
	}
}
