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
