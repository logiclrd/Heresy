using System;
using System.Collections.Generic;
using System.Linq;

namespace Heresy.UserInterface.Documents;

/// <summary>One bounded diagnostic for a wholly failed import, and a
/// concise success/failure count for partial success. Cancellation and
/// an empty source song are not import failures.</summary>
internal static class SampleImportFeedback
{
	internal static string Status(int imported, int failed)
	{
		string success = imported == 0 ? "No sample files were imported."
			: imported == 1 ? "Imported 1 sample." : $"Imported {imported} samples.";
		return failed == 0 ? success : success + $" {failed} file(s) could not be imported.";
	}

	internal static string AllFailedMessage(IReadOnlyList<(string Path, string Diagnostic)> failures)
	{
		ArgumentNullException.ThrowIfNull(failures);
		string summary = $"{failures.Count} selected file(s) could not be imported. The files may be invalid, unsupported, or unreadable.";
		return failures.Count > 5 ? summary : summary + "\n\n" + string.Join("\n\n",
			failures.Select(failure => $"{failure.Path}\n{failure.Diagnostic}"));
	}
}
