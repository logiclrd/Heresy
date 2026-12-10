using System;
using Heresy.Render.Realtime;
using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class NativeQueueDeliveryOptionsTests
{
	[TestCase(null, null, true, true, 60)]
	[TestCase("1", "1", true, true, 60)]
	[TestCase("", "", true, true, 60)]
	[TestCase(null, "0", true, false, 150)]
	[TestCase("1", "0", true, false, 150)]
	[TestCase("0", null, false, false, 0)]
	[TestCase("0", "1", false, false, 0)]
	public void DefaultAndExplicitModeSelection(string? push, string? elastic,
		bool expectedPush, bool expectedElastic, int queue)
	{
		var options = NativeQueueDeliveryOptions.Parse(push, elastic, null, null);
		Assert.That(options.Push, Is.EqualTo(expectedPush));
		Assert.That(options.Elastic, Is.EqualTo(expectedElastic));
		Assert.That(options.QueueMilliseconds, Is.EqualTo(queue));
		Assert.That(options.FadeMilliseconds, Is.EqualTo(expectedPush ? 20 : 0));
	}

	[Test]
	public void OverridesPreserveFixedModeAndRoundToWholeFrames()
	{
		var options = NativeQueueDeliveryOptions.Parse("1", "0", "43", "1");
		Assert.That(options.Elastic, Is.False);
		Assert.That(options.QueueFrames(44100), Is.EqualTo(1897));
		Assert.That(options.FadeFrames(44100), Is.EqualTo(45));
		Assert.That(options.FadeFrames(100), Is.EqualTo(2));
	}

	[TestCase("bad", null, null, null)]
	[TestCase(null, "bad", null, null)]
	[TestCase(null, null, "19", null)]
	[TestCase(null, null, "2001", null)]
	[TestCase(null, null, null, "0")]
	[TestCase(null, null, null, "5001")]
	public void InvalidNativeSettingsAreRejected(string? push, string? elastic,
		string? queue, string? fade)
	{
		Assert.Throws<ArgumentException>(() => NativeQueueDeliveryOptions.Parse(push, elastic, queue, fade));
	}

	[Test]
	public void PullIgnoresNativeOnlySettings()
	{
		Assert.That(NativeQueueDeliveryOptions.Parse("0", "bad", "bad", "bad").Push, Is.False);
	}
}
