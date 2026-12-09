using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class CommittedPcmProtectionTests
{
	[Test]
	public void FadeOnlyGraphAndFinalQueuedBlockRemainProtectedUntilDrain()
	{
		var protection = new CommittedPcmProtection();
		protection.ChangeAttachment(true, 12); // logical F8, graph still fading
		protection.Consume(8);
		Assert.That(protection.HasAudioToProtect, Is.True);

		int pauses = 0, resumes = 0;
		var device = new AudioDevicePauseScopes(() => pauses++, () => resumes++);
		device.Start();
		using (var scope = device.TryPause(device.Generation, () => protection.HasAudioToProtect))
		{
			Assert.That(scope, Is.Not.Null);
			Assert.That(device.IsRunning, Is.False);
			protection.EndAfterNextSubmission();
			Assert.That(protection.HasAudioToProtect, Is.True);
			protection.Submitted(12);
			Assert.That(protection.HasAudioToProtect, Is.True);
		}
		Assert.That(device.IsRunning, Is.True);
		Assert.That(pauses, Is.EqualTo(1));
		Assert.That(resumes, Is.EqualTo(2));
		protection.Consume(11);
		protection.Submitted(12); // idle silence refills queue, not protected tail
		Assert.That(protection.HasAudioToProtect, Is.True);
		protection.Consume(1);
		Assert.That(protection.HasAudioToProtect, Is.False);
		Assert.That(device.TryPause(device.Generation, () => protection.HasAudioToProtect), Is.Null);
	}

	[Test]
	public void NaturalDetachProtectsCommittedTailButNotSubsequentSilence()
	{
		var protection = new CommittedPcmProtection();
		protection.ChangeAttachment(false, 12);
		protection.Consume(8);
		protection.Submitted(12);
		protection.ChangeAttachment(false, 12); // repeated detach
		Assert.That(protection.HasAudioToProtect, Is.True);
		protection.Consume(4);
		Assert.That(protection.HasAudioToProtect, Is.False);
		protection.Submitted(12);
		Assert.That(protection.HasAudioToProtect, Is.False);
	}

	[Test]
	public void IdleClockStartsAtConsumedFrontierNotLogicalDetachOrRenderCompletion()
	{
		var protection = new CommittedPcmProtection();
		var clock = new AudioOutputIdleClock(100);
		bool Consume(int frames) => clock.ObserveConsumption(frames, protection.Consume(frames));

		// Even arbitrarily long authored silence in an attached graph is
		// activity, irrespective of sample values.
		Assert.That(Consume(5000), Is.False);
		Assert.That(clock.LastSourceFrame, Is.EqualTo(5000));
		protection.ChangeAttachment(true, 20); // F8, composite still fading
		Assert.That(Consume(1000), Is.False);
		protection.EndAfterNextSubmission();
		protection.Submitted(20);
		Assert.That(Consume(12), Is.False);
		Assert.That(clock.LastSourceFrame, Is.EqualTo(6012));
		Assert.That(Consume(13), Is.False); // 8 active, 5 idle
		Assert.That(clock.LastSourceFrame, Is.EqualTo(6020));
		Assert.That(clock.RequestedFrames, Is.EqualTo(6025));
		protection.Submitted(20); // refill of idle zeros
		Assert.That(Consume(994), Is.False);
		Assert.That(Consume(1), Is.True);
		Assert.That(Consume(1), Is.False, "Signal only once per idle interval.");
	}

	[Test]
	public void NaturalDetachAndRepeatedDetachDoNotResetConsumedIdleInterval()
	{
		var protection = new CommittedPcmProtection();
		var clock = new AudioOutputIdleClock(100);
		bool Consume(int frames) => clock.ObserveConsumption(frames, protection.Consume(frames));
		protection.ChangeAttachment(false, 10);
		Assert.That(Consume(510), Is.False);
		Assert.That(clock.LastSourceFrame, Is.EqualTo(10));
		protection.ChangeAttachment(false, 20);
		Assert.That(Consume(499), Is.False);
		Assert.That(Consume(1), Is.True);
		protection.ChangeAttachment(true, 20);
		clock.ObserveAttachment();
		Assert.That(clock.IsPauseDue, Is.False);
		Assert.That(Consume(2000), Is.False);
		Assert.That(clock.LastSourceFrame, Is.EqualTo(clock.RequestedFrames));
	}

	[Test]
	public void NoConsumptionDuringPauseCannotAdvanceIdleClock()
	{
		var protection = new CommittedPcmProtection();
		var clock = new AudioOutputIdleClock(100);
		protection.ChangeAttachment(false, 5);
		Assert.That(clock.ObserveConsumption(1004, protection.Consume(1004)), Is.False);
		for (int i = 0; i < 100; i++)
		{
			protection.Submitted(20);
			Assert.That(clock.ObserveConsumption(0, protection.Consume(0)), Is.False);
		}
		Assert.That(clock.RequestedFrames, Is.EqualTo(1004));
		Assert.That(clock.ObserveConsumption(1, protection.Consume(1)), Is.True);
	}

	[Test]
	public void NewAttachmentRevivesProtectionAndEmptyDetachDoesNot()
	{
		var protection = new CommittedPcmProtection();
		protection.ChangeAttachment(false, 0);
		Assert.That(protection.HasAudioToProtect, Is.False);
		protection.ChangeAttachment(true, 0);
		protection.Consume(100);
		Assert.That(protection.HasAudioToProtect, Is.True);
		protection.EndAfterNextSubmission();
		protection.Submitted(4);
		protection.Consume(2);
		protection.ChangeAttachment(true, 2);
		protection.Consume(2);
		Assert.That(protection.HasAudioToProtect, Is.True);
	}
}
