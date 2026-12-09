using System;

using Heresy.Render.Filters;
using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class CompositeAudioOutputSourceTests
{
	[Test]
	public void ActualOutgoingWaveformIsFadedAndMixedThenOwnerGetsDirectSurvivor()
	{
		var a = new RampSource(1);
		var b = new RampSource(100);
		var owner = new Owner();
		var composite = owner.Install(a, 4, 5);
		composite.ReplaceActive(b);
		var output = new float[4];
		owner.Current!.Render(4, output);
		for (int i = 0; i < 4; i++)
			Assert.That(output[i], Is.EqualTo(100 + i + (1 + i) * Gain(i, 5)).Within(0.0001));
		Assert.That(owner.Current, Is.SameAs(composite));
		Assert.That(owner.RetiredCount, Is.Zero);
		owner.Current!.Render(4, output);
		Assert.That(output, Is.EqualTo(new float[] { 104, 105, 106, 107 }));
		Assert.That(a.Frames, Is.EqualTo(5), "Never render past the fade endpoint.");
		Assert.That(b.Frames, Is.EqualTo(8));
		Assert.That(owner.RetiredCount, Is.EqualTo(1));
		Assert.That(owner.Retired[0], Is.SameAs(a));
		Assert.That(owner.Current, Is.SameAs(b));
		Assert.That(owner.Replacements, Is.EqualTo(1));
		output.AsSpan().Clear();
		owner.Current!.Render(4, output);
		Assert.That(output, Is.EqualTo(new float[] { 108, 109, 110, 111 }));
		Assert.That(owner.Replacements, Is.EqualTo(1));
	}

	[Test]
	public void ConsecutiveReplacementsKeepIndependentFadePositions()
	{
		var a = new RampSource(1);
		var b = new RampSource(20);
		var c = new RampSource(100);
		var owner = new Owner();
		var composite = owner.Install(a, 4, 5);
		composite.ReplaceActive(b);
		var output = new float[2];
		composite.Render(2, output);
		composite.ReplaceActive(c);
		Assert.That(composite.FadingCount, Is.EqualTo(2));
		composite.Render(2, output);
		for (int i = 0; i < 2; i++)
			Assert.That(output[i], Is.EqualTo(100 + i + (3 + i) * Gain(2 + i, 5)
				+ (22 + i) * Gain(i, 5)).Within(0.0001));
		composite.Render(2, output);
		Assert.That(owner.RetiredCount, Is.EqualTo(1));
		Assert.That(owner.Retired[0], Is.SameAs(a));
		Assert.That(owner.Current, Is.SameAs(composite));
		composite.Render(2, output);
		Assert.That(owner.Current, Is.SameAs(c));
		Assert.That(owner.Retired[1], Is.SameAs(b));
		Assert.That(a.Frames, Is.EqualTo(5));
		Assert.That(b.Frames, Is.EqualTo(7));
		Assert.That(c.Frames, Is.EqualTo(6));
	}

	[Test]
	public void StopFadesToNullAndRepeatedDetachDoesNotRestartFade()
	{
		var a = new RampSource(1);
		var owner = new Owner();
		var composite = owner.Install(a, 4, 5);
		composite.ReplaceActive(null);
		var output = new float[4];
		composite.Render(4, output);
		composite.ReplaceActive(null);
		Assert.That(composite.FadingCount, Is.EqualTo(1));
		composite.Render(4, output);
		Assert.That(output, Is.All.Zero);
		Assert.That(owner.Current, Is.Null);
		Assert.That(owner.RetiredCount, Is.EqualTo(1));
		Assert.That(a.Frames, Is.EqualTo(5));
	}

	[Test]
	public void NaturalCompletionDoesNotFadeOrRetireUnrelatedChildren()
	{
		var a = new RampSource(1);
		var b = new RampSource(20);
		var owner = new Owner();
		var composite = owner.Install(a, 4, 5);
		composite.ReplaceActive(b);
		composite.ReplaceActive(null, naturallyCompleted: true);
		Assert.That(owner.Retired[0], Is.SameAs(b));
		Assert.That(b.Frames, Is.Zero);
		Assert.That(owner.Current, Is.SameAs(composite));
		var output = new float[4];
		composite.Render(4, output);
		composite.Render(4, output);
		Assert.That(owner.Current, Is.Null);
		Assert.That(owner.Retired[1], Is.SameAs(a));
		Assert.That(a.Frames, Is.EqualTo(5));
	}

	[Test]
	public void SchedulerTravelsWithEachMemberAndCleanupIsDeferredToOwner()
	{
		using var firstScheduler = new FirPreparationScheduler();
		using var secondScheduler = new FirPreparationScheduler();
		var a = new RampSource(1);
		var b = new RampSource(20);
		var owner = new Owner();
		var composite = owner.Install(a, 4, 3, firstScheduler);
		composite.ReplaceActive(b, secondScheduler);
		composite.Render(4, new float[4]);
		Assert.That(a.Adoptions, Is.EqualTo(1));
		Assert.That(a.LastScheduler, Is.SameAs(firstScheduler));
		Assert.That(b.Adoptions, Is.EqualTo(1));
		Assert.That(b.LastScheduler, Is.SameAs(secondScheduler));
		Assert.That(owner.RetiredSchedulers[0], Is.SameAs(firstScheduler));
		Assert.That(owner.CurrentScheduler, Is.SameAs(secondScheduler));
	}

	[Test]
	public void AbandonReturnsAllSourcesWithoutAdditionalRendering()
	{
		var a = new RampSource(1);
		var b = new RampSource(20);
		var owner = new Owner();
		var composite = owner.Install(a, 4, 100);
		composite.ReplaceActive(b);
		composite.Abandon();
		Assert.That(owner.Current, Is.Null);
		Assert.That(owner.RetiredCount, Is.EqualTo(2));
		Assert.That(owner.Retired[0], Is.SameAs(b));
		Assert.That(owner.Retired[1], Is.SameAs(a));
		Assert.That(a.Frames + b.Frames, Is.Zero);
		Assert.Throws<InvalidOperationException>(composite.Abandon);
	}

	[Test]
	public void CompositeRenderAndCollapseAllocateNothingAfterConstruction()
	{
		var owner = new Owner();
		var composite = owner.Install(new RampSource(1), 16, 1024);
		composite.ReplaceActive(new RampSource(20));
		var output = new float[16];
		composite.Render(16, output); // warm-up
		long before = GC.GetAllocatedBytesForCurrentThread();
		for (int i = 0; i < 63; i++) composite.Render(16, output);
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.That(allocated, Is.Zero);
		Assert.That(owner.Replacements, Is.EqualTo(1));
		Assert.That(owner.RetiredCount, Is.EqualTo(1));
	}

	private static double Gain(int frame, int count)
		=> 0.5 * (1 + Math.Cos(Math.PI * frame / (count - 1)));

	private sealed class RampSource(int initial) : IAudioOutputSource, IFirPreparationAudioSource
	{
		public AudioOutputFormat Format => new(48000, 1);
		public int Frames { get; private set; }
		public int Adoptions { get; private set; }
		public FirPreparationScheduler? LastScheduler { get; private set; }
		public void AdoptPreparedFirControls() => Adoptions++;
		public void QueuePendingFirControls(FirPreparationScheduler scheduler) => LastScheduler = scheduler;
		public void Render(int frameCount, Span<float> destination)
		{
			for (int i = 0; i < frameCount; i++)
				destination[i] += initial + Frames + i;
			Frames += frameCount;
		}
	}

	private sealed class Owner : IRenderSourceOwner
	{
		public IAudioOutputSource? Current { get; private set; }
		public FirPreparationScheduler? CurrentScheduler { get; private set; }
		public IAudioOutputSource?[] Retired { get; } = new IAudioOutputSource?[8];
		public FirPreparationScheduler?[] RetiredSchedulers { get; } = new FirPreparationScheduler?[8];
		public int RetiredCount { get; private set; }
		public int Replacements { get; private set; }

		public CompositeAudioOutputSource Install(IAudioOutputSource initial, int blockFrames,
			int fadeFrames, FirPreparationScheduler? scheduler = null)
		{
			var composite = new CompositeAudioOutputSource(this, initial, scheduler, blockFrames, fadeFrames);
			Current = composite;
			return composite;
		}

		public void ReplaceRenderSource(IAudioOutputSource expected,
			IAudioOutputSource? replacement, FirPreparationScheduler? scheduler)
		{
			if (!ReferenceEquals(Current, expected)) throw new InvalidOperationException("Stale owner replacement.");
			Current = replacement;
			CurrentScheduler = scheduler;
			Replacements++;
		}

		public void RetireRenderSource(IAudioOutputSource source, FirPreparationScheduler? scheduler)
		{
			Retired[RetiredCount] = source;
			RetiredSchedulers[RetiredCount++] = scheduler;
		}
	}
}
