using System.Linq;

using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleImportFeedbackTests
{
	[TestCase(1)]
	[TestCase(5)]
	[TestCase(6)]
	public void AllFailedDiagnosticListsPathsOnlyUpToFive(int count)
	{
		var failures = Enumerable.Range(1, count)
			.Select(i => (Path: $"file-{i}.wav", Diagnostic: "Invalid audio format")).ToArray();
		string message = SampleImportFeedback.AllFailedMessage(failures);
		Assert.That(message, Does.Contain($"{count} selected file(s)"));
		foreach (var failure in failures)
			Assert.That(message.Contains(failure.Path), Is.EqualTo(count <= 5));
		Assert.That(message.Contains("Invalid audio format"), Is.EqualTo(count <= 5));
	}

	[Test]
	public void PartialSuccessReportsBothCountsWithoutPaths()
	{
		Assert.That(SampleImportFeedback.Status(2, 3), Is.EqualTo("Imported 2 samples. 3 file(s) could not be imported."));
		Assert.That(SampleImportFeedback.Status(0, 0), Is.EqualTo("No sample files were imported."));
	}
}
