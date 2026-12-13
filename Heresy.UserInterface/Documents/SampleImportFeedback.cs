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

	internal static string? FailureMessage(int successfulFiles, int importedSamples,
		IReadOnlyList<(string Path, string Diagnostic)> failures)
	{
		ArgumentNullException.ThrowIfNull(failures);
		if (failures.Count == 0)
			return null;
		string summary = $"Successfully imported {successfulFiles} file{(successfulFiles == 1 ? "" : "s")} "
			+ $"({importedSamples} sample{(importedSamples == 1 ? "" : "s")}).\n"
			+ $"{failures.Count} selected file{(failures.Count == 1 ? "" : "s")} could not be imported.";
		return failures.Count > 5 ? summary : summary + "\n\n" + string.Join("\n\n",
			failures.Select(failure => $"{failure.Path}\n{failure.Diagnostic}"));
	}
}
