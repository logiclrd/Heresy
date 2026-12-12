using System;
using System.IO;

using Heresy.Core.Persistence;

using NUnit.Framework;

namespace Heresy.Tests.Core;

[TestFixture]
public sealed class AcquiredSampleDestinationTests
{
	private string _root = null!;
	private string Destination => Path.Combine(_root, "tone.wav");

	[SetUp]
	public void Setup()
	{
		if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
			Assert.Ignore("Native destination capability requires Windows or Linux.");
		_root = Path.Combine(Path.GetTempPath(), "heresy-acquired-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_root);
	}

	[TearDown]
	public void Cleanup()
	{
		if (_root is not null && Directory.Exists(_root))
			Directory.Delete(_root, recursive: true);
	}

	private NativeFileIdentity ExistingIdentity()
		=> NativeStorageFile.Inspect(Destination).Information!.Value.Identity;

	[Test]
	public void ExclusiveCreationAcquiresFinalNameAndAbandonRemovesIt()
	{
		using var acquired = AcquiredSampleDestination.Acquire(Destination, create: true);
		Assert.That(File.Exists(Destination), Is.True);
		Assert.That(acquired.State, Is.EqualTo(SampleDestinationState.Incomplete));
		Assert.That(acquired.Abort().Status, Is.EqualTo(NativeStorageStatus.Success));
		Assert.That(File.Exists(Destination), Is.False);
	}

	[Test]
	public void ExclusiveCreationNeverOpensOccupiedName()
	{
		File.WriteAllBytes(Destination, [1, 2, 3]);
		Assert.Throws<IOException>(() => AcquiredSampleDestination.Acquire(Destination, create: true));
		Assert.That(File.ReadAllBytes(Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void ExistingAcquisitionWithoutWriteDoesNotDeleteOrTruncate()
	{
		File.WriteAllBytes(Destination, [1, 2, 3]);
		using (var acquired = AcquiredSampleDestination.Acquire(Destination, false, ExistingIdentity()))
		{
			Assert.That(acquired.State, Is.EqualTo(SampleDestinationState.UntouchedExisting));
			Assert.That(acquired.MatchesEncoding([1, 2, 3]), Is.True);
		}
		Assert.That(File.ReadAllBytes(Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void VerifiedEncodingSurvivesDisposal(bool create)
	{
		if (!create) File.WriteAllBytes(Destination, [1, 2, 3, 4, 5]);
		using (var acquired = AcquiredSampleDestination.Acquire(Destination, create,
			create ? null : ExistingIdentity()))
		{
			acquired.WriteEncoding([9, 8]);
			Assert.That(acquired.State, Is.EqualTo(SampleDestinationState.Verified));
			Assert.That(acquired.MatchesEncoding([9, 8]), Is.True);
		}
		Assert.That(File.ReadAllBytes(Destination), Is.EqualTo(new byte[] { 9, 8 }));
	}

	[Test]
	public void FailedDestructiveWriteArmsCleanupBeforeTruncation()
	{
		File.WriteAllBytes(Destination, [1, 2, 3]);
		using var acquired = AcquiredSampleDestination.Acquire(Destination, false, ExistingIdentity());
		Assert.Throws<IOException>(() => acquired.WriteEncoding([9], () => throw new IOException("Injected failure.")));
		Assert.That(acquired.State, Is.EqualTo(SampleDestinationState.Incomplete));
		Assert.That(acquired.Abort().Status, Is.EqualTo(NativeStorageStatus.Success));
		Assert.That(File.Exists(Destination), Is.False);
	}

	[Test]
	public void DifferentIdentityIsNotAuthorized()
	{
		File.WriteAllBytes(Destination, [1, 2, 3]);
		var original = ExistingIdentity();
		File.Move(Destination, Destination + ".old");
		File.WriteAllBytes(Destination, [1, 2, 3]);
		Assert.Throws<IOException>(() => AcquiredSampleDestination.Acquire(Destination, false, original));
		Assert.That(File.ReadAllBytes(Destination), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void MultiplyLinkedDestinationCannotBeTruncated()
	{
		File.WriteAllBytes(Destination, [1, 2, 3]);
		string alias = Destination + ".alias";
		Assert.That(NativeStorageFile.TryCreateHardLink(Destination, alias, ExistingIdentity()).Status,
			Is.EqualTo(NativeStorageStatus.Success));
		using (var acquired = AcquiredSampleDestination.Acquire(Destination, false, ExistingIdentity()))
			Assert.Throws<IOException>(() => acquired.WriteEncoding([9]));
		Assert.That(File.ReadAllBytes(alias), Is.EqualTo(new byte[] { 1, 2, 3 }));
	}

	[Test]
	public void LinuxSubstitutedNameIsNeverUnlinkedOnAbort()
	{
		if (!OperatingSystem.IsLinux()) Assert.Ignore("POSIX rename while open.");
		using var acquired = AcquiredSampleDestination.Acquire(Destination, create: true);
		File.Move(Destination, Destination + ".old");
		File.WriteAllBytes(Destination, [7]);
		Assert.That(acquired.Abort().Status, Is.EqualTo(NativeStorageStatus.VerificationFailed));
		Assert.That(File.ReadAllBytes(Destination), Is.EqualTo(new byte[] { 7 }));
		Assert.That(File.Exists(Destination + ".old"), Is.True);
	}
}
