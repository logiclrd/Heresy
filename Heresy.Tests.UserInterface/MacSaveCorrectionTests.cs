using System;
using System.IO;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MacSaveCorrectionTests
{
	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public void OnlyCorrectedDestinationDeterminesOverwriteRequirement(bool enteredExists, bool correctedExists)
	{
		string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var proposal = MacSaveCorrection.Create(directory, "song", 1);
			Assert.That(proposal.Path, Is.EqualTo(Path.Combine(directory, "song.hm.json")));
			string entered = Path.Combine(directory, "song");
			if (enteredExists) File.WriteAllText(entered, "unrelated");
			if (correctedExists) File.WriteAllText(proposal.Path, "existing");
			Assert.That(MacSaveCorrection.Observe(proposal.Path).Exists, Is.EqualTo(correctedExists));
			Assert.That(File.Exists(entered), Is.EqualTo(enteredExists));
		}
		finally { Directory.Delete(directory, true); }
	}

	[Test]
	public void DestinationObservationDetectsNewAndChangedFileAndRefusesDirectory()
	{
		string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var proposal = MacSaveCorrection.Create(directory, "some.v4", 0);
			Assert.That(proposal.Path, Is.EqualTo(Path.Combine(directory, "some.v4.hm")));
			var missing = MacSaveCorrection.Observe(proposal.Path);
			File.WriteAllText(proposal.Path, "existing");
			var existing = MacSaveCorrection.Observe(proposal.Path);
			Assert.That(existing, Is.Not.EqualTo(missing));
			File.AppendAllText(proposal.Path, " changed");
			Assert.That(MacSaveCorrection.Observe(proposal.Path), Is.Not.EqualTo(existing));
			File.Delete(proposal.Path);
			Directory.CreateDirectory(proposal.Path);
			Assert.Throws<IOException>(() => MacSaveCorrection.Observe(proposal.Path));
		}
		finally { Directory.Delete(directory, true); }
	}

	[TestCase("trimtest", "trimtest", 0, "trimtest.hm")]
	[TestCase("trimtest", "trimtest", 1, "trimtest.hm.json")]
	[TestCase("trimtest", "trimtest", 2, "trimtest.hm.json")]
	[TestCase("trimtest", "trimtest.json", 2, "trimtest.hm.json")]
	[TestCase("trimtest.json", "trimtest.json", 0, "trimtest.json.hm")]
	[TestCase("trimtest.json", "trimtest.json", 1, "trimtest.json.hm.json")]
	[TestCase("trimtest.json", "trimtest.json", 2, "trimtest.json.hm.json")]
	[TestCase("mix.v2", "mix.v2", 2, "mix.v2.hm.json")]
	[TestCase("song", "song.h", 1, "song.hm.json")]
	[TestCase("song", "song", 1, "song.hm.json")]
	[TestCase("song.h", "song.h", 1, "song.h.hm.json")]
	[TestCase("some.v4", "some.v4.h", 1, "some.v4.hm.json")]
	[TestCase("song.hm.json", "song.hm.json.h", 1, "song.hm.json")]
	[TestCase("song.hm.json", "song.hm.json", 1, null)]
	[TestCase("song.hm", "song.hm.json", 1, null)]
	[TestCase("song", "song.hm", 0, null)]
	[TestCase("song", "song.h", 0, "song.hm")]
	[TestCase("song.HM.JSON", "song.HM.JSON", 2, null)]
	public void ConfirmationUsesVisibleNameAndNativeApprovalOnlyForExactDestination(
		string field, string callback, int index, string? expectedLeaf)
	{
		string directory = Path.GetTempPath();
		var proposal = MacSaveCorrection.ForConfirmation(directory, field, callback, index);
		if (expectedLeaf is null)
			Assert.That(proposal, Is.Null);
		else
		{
			Assert.That(proposal, Is.Not.Null);
			Assert.That(proposal!.EnteredName, Is.EqualTo(field));
			Assert.That(proposal.Path, Is.EqualTo(Path.Combine(directory, expectedLeaf)));
			Assert.That(proposal.FilterIndex, Is.EqualTo(index));
		}
	}

	[TestCase("../song")]
	[TestCase("folder/song")]
	[TestCase(".")]
	[TestCase("..")]
	[TestCase("")]
	public void CorrectionRejectsInvalidLeaf(string name)
	{
		Assert.Throws<InvalidOperationException>(() => MacSaveCorrection.Create(Path.GetTempPath(), name, 1));
	}
}
