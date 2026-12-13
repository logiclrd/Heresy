using System.Linq;

using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleImportFeedbackTests
{
	[TestCase(0, 1)]
	[TestCase(0, 5)]
	[TestCase(0, 6)]
	[TestCase(1, 1)]
	[TestCase(2, 5)]
	[TestCase(2, 6)]
	public void FailureDiagnosticLeadsWithFailuresAndEndsWithSuccessCount(int successfulFiles, int count)
	{
		var failures = Enumerable.Range(1, count)
			.Select(i => (Path: $"file-{i}.wav", Diagnostic: "Invalid audio format")).ToArray();
		string message = SampleImportFeedback.FailureMessage(successfulFiles, failures)!;
		string expected = $"{count} selected file{(count == 1 ? "" : "s")} could not be imported";
		expected += count > 5 ? "." : ":\n\n" + string.Join("\n\n",
			failures.Select(failure => $"{failure.Path}\n{failure.Diagnostic}"));
		expected += "\n\n" + (successfulFiles switch
		{
			0 => "No files were successfully imported.",
			1 => "One file was successfully imported.",
			_ => $"{successfulFiles} files were successfully imported.",
		});
		Assert.That(message, Is.EqualTo(expected));
	}

	[Test]
	public void NoFailuresProducesNoMessageBox()
	{
		Assert.That(SampleImportFeedback.FailureMessage(0, []), Is.Null);
		Assert.That(SampleImportFeedback.FailureMessage(2, []), Is.Null);
	}

	[Test]
	public void StatusReportsBothCountsWithoutPaths()
	{
		Assert.That(SampleImportFeedback.Status(2, 3), Is.EqualTo("Imported 2 samples. 3 file(s) could not be imported."));
		Assert.That(SampleImportFeedback.Status(0, 0), Is.EqualTo("No sample files were imported."));
	}
}
