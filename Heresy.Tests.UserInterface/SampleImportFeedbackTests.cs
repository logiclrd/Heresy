using System.Linq;

using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleImportFeedbackTests
{
	[TestCase(0, 0, 1)]
	[TestCase(0, 0, 5)]
	[TestCase(0, 0, 6)]
	[TestCase(1, 1, 1)]
	[TestCase(2, 2, 5)]
	[TestCase(2, 4, 6)]
	public void FailureDiagnosticAlwaysIncludesSuccessCountAndBoundsDetails(int successfulFiles, int samples, int count)
	{
		var failures = Enumerable.Range(1, count)
			.Select(i => (Path: $"file-{i}.wav", Diagnostic: "Invalid audio format")).ToArray();
		string message = SampleImportFeedback.FailureMessage(successfulFiles, samples, failures)!;
		Assert.That(message, Does.Contain($"Successfully imported {successfulFiles} file"));
		Assert.That(message, Does.Contain($"({samples} sample"));
		Assert.That(message, Does.Contain($"{count} selected file"));
		foreach (var failure in failures)
			Assert.That(message.Contains(failure.Path), Is.EqualTo(count <= 5));
		Assert.That(message.Contains("Invalid audio format"), Is.EqualTo(count <= 5));
	}

	[Test]
	public void NoFailuresProducesNoMessageBox()
	{
		Assert.That(SampleImportFeedback.FailureMessage(0, 0, []), Is.Null);
		Assert.That(SampleImportFeedback.FailureMessage(2, 4, []), Is.Null);
	}

	[Test]
	public void StatusReportsBothCountsWithoutPaths()
	{
		Assert.That(SampleImportFeedback.Status(2, 3), Is.EqualTo("Imported 2 samples. 3 file(s) could not be imported."));
		Assert.That(SampleImportFeedback.Status(0, 0), Is.EqualTo("No sample files were imported."));
	}
}
