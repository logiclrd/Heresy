using System;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Playback;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class PreparedManualSongRevisionTests
{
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
