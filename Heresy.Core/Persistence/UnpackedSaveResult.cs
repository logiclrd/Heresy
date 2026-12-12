namespace Heresy.Core.Persistence;

/// <summary>Separate manifest commitment from the disposition of the old
/// name. CopyOnly is an intentional non-destructive placement decision,
/// not a failed save. Warnings never imply that the manifest was rolled back.</summary>
internal enum SampleRetirementOutcomeKind
{
	CopyOnly,
	Removed,
	RetainedWarning,
	DeferredWarning,
}

internal sealed record SampleRetirementOutcome(
	SampleRetirementOutcomeKind Kind, string? OriginalPath, SampleRetirementStatus Eligibility,
	string? Diagnostic = null);

internal readonly record struct UnpackedSaveResult(bool Committed, SampleRetirementOutcome? Retirement = null);
