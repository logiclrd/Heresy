using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Threading;

using Heresy.Core.Persistence;
using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class NativeSaveDialogTests
{
	[Test]
	public void NewPathIsValidatedBeforeAcceptance()
	{
		var token = new object();
		var session = new NativeSaveDialogSession(_ => new(false, token));
		session.OnFileOk("new.wav");
		Assert.That(session.Complete("new.wav").Decision.Token, Is.SameAs(token));
	}

	[TestCase(false, 1)]
	[TestCase(true, 0)]
	public void ExistingPathUsesCallerDecisionAndRetainsOriginalToken(bool prompt, int expected)
	{
		var token = new object();
		int inspections = 0;
		var session = new NativeSaveDialogSession(_ =>
		{
			inspections++;
			return new(prompt, token);
		});
		Assert.That(session.OnOverwrite("existing.wav"), Is.EqualTo((NativeSaveOverwriteResponse)expected));
		session.OnFileOk("existing.wav");
		Assert.That(session.Complete("existing.wav").Decision.Token, Is.SameAs(token));
		Assert.That(inspections, Is.EqualTo(1));
	}

	[Test]
	public void RefusalCannotLeaveAUsablePriorCandidate()
	{
		var session = new NativeSaveDialogSession(path => path == "protected.wav"
			? throw new IOException("Protected reference.") : new(false));
		session.OnFileOk("old.wav");
		Assert.Throws<IOException>(() => session.OnOverwrite("protected.wav"));
		Assert.Throws<InvalidOperationException>(() => session.Complete("old.wav"));
		Assert.Throws<InvalidOperationException>(() => session.Complete("protected.wav"));
		session.OnFileOk("new.wav");
		Assert.That(session.Complete("new.wav").Path, Is.EqualTo("new.wav"));
	}

	[Test]
	public void RetryAfterDeclinedOverwriteRefreshesCandidate()
	{
		int inspections = 0;
		var session = new NativeSaveDialogSession(_ => new(true, ++inspections));
		session.OnOverwrite("existing.wav");
		// The native dialog stays open when its overwrite prompt is declined.
		// A subsequent attempt must inspect again, not reuse that token.
		session.OnOverwrite("existing.wav");
		session.OnFileOk("existing.wav");
		Assert.That(session.Complete("existing.wav").Decision.Token, Is.EqualTo(2));
	}

	[Test]
	public void RequiredPromptCannotBeInferredFromSuccessfulResultAlone()
	{
		var session = new NativeSaveDialogSession(_ => new(true));
		session.OnFileOk("existing.wav");
		Assert.Throws<InvalidOperationException>(() => session.Complete("existing.wav"));
	}

	[Test]
	public void FileOkBeforeOverwriteStillRequiresMatchingNativeCallback()
	{
		int inspections = 0;
		var session = new NativeSaveDialogSession(_ => new(true, ++inspections));
		session.OnFileOk("existing.wav");
		Assert.That(session.OnOverwrite("existing.wav"), Is.EqualTo(NativeSaveOverwriteResponse.Default));
		Assert.That(session.Complete("existing.wav").Decision.Token, Is.EqualTo(2));
	}

	[Test]
	public void ChangedSelectionCannotInheritPreviousAuthorization()
	{
		var session = new NativeSaveDialogSession(_ => new(true));
		session.OnOverwrite("old.wav");
		session.OnFileOk("new.wav");
		Assert.Throws<InvalidOperationException>(() => session.Complete("new.wav"));
		Assert.Throws<InvalidOperationException>(() => session.Complete("old.wav"));
		session.Reset();
		Assert.Throws<InvalidOperationException>(() => session.Complete("new.wav"));
	}

	[Test]
	public void WindowsNativeDialogConfigurationAndEventRegistration()
	{
		if (!OperatingSystem.IsWindows())
		{
			Assert.Ignore("Win32 Common Item Dialog.");
			return;
		}
		VerifyOnSta();
	}

	[SupportedOSPlatform("windows")]
	private static void VerifyOnSta()
	{
		Exception? failure = null;
		var thread = new Thread(() =>
		{
			try
			{
				WindowsNativeSaveDialog.VerifyRegistrationForTesting(new WindowsNativeSaveDialog.Options("Test save dialog",
					Path.GetTempPath(), "tone.wav", "wav", "Wave audio", "*.wav", "Move") { PreserveShellLinks = true });
				// Exercise real COM multi-filter configuration with a non-first
				// initial index as well as the existing single-filter Move.
				WindowsNativeSaveDialog.VerifyRegistrationForTesting(
					SongSaveFilePicker.CreateWindowsOptions(
						Path.Combine(Path.GetTempPath(), "song.hm.json"), JsonAssetPathMode.Absolute));
			}
			catch (Exception error) { failure = error; }
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join();
		if (failure is not null)
			ExceptionDispatchInfo.Capture(failure).Throw();
	}
}
