using System;
using System.Collections.Generic;
using System.Linq;

namespace Heresy.UserInterface.Documents;

/// <summary>One bounded diagnostic whenever any selected file fails,
/// including partial success. Cancellation and an empty source song
/// are not import failures.</summary>
internal static class SampleImportFeedback
{
	internal static string Status(int imported, int failed)
	{
		string success = imported == 0 ? "No sample files were imported."
			: imported == 1 ? "Imported 1 sample." : $"Imported {imported} samples.";
		return failed == 0 ? success : success + $" {failed} file(s) could not be imported.";
	}

	internal static string? FailureMessage(int successfulFiles, int samples,
		IReadOnlyList<(string Path, string Diagnostic)> failures)
	{
		ArgumentNullException.ThrowIfNull(failures);
		if (failures.Count == 0)
			return null;

		string summary = $"{failures.Count} selected file{(failures.Count == 1 ? "" : "s")} could not be imported";

		if (failures.Count > 5)
			summary += ".";
		else
		{
			summary +=
				":\n\n" +
				string.Join(
					"\n\n",
					failures.Select(failure => $"{failure.Path}\n{failure.Diagnostic}"));
		}

		string sampleCountString =
			samples == successfulFiles
				? ""
				: $" ({samples} sample{(samples == 1 ? "" : "s")})";

		string success = successfulFiles switch
		{
			0 => "No files were successfully imported.",
			1 => $"One file was successfully imported{sampleCountString}.",
			_ => $"{successfulFiles} files were successfully imported{sampleCountString}.",
		};

		return summary + "\n\n" + success;
	}
}
