using System;
using System.IO;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Caller-owned validation result. The opaque token may retain
/// the exact identity or plan that was inspected before confirmation.
/// Native acceptance does not itself perform any filesystem operation.</summary>
internal sealed record NativeSaveDestinationDecision(bool RequiresOverwritePrompt, object? Token = null);

internal sealed record NativeSaveDialogSelection(string Path, NativeSaveDestinationDecision Decision)
{
	public int FileTypeIndex { get; init; } = 1;
}

internal sealed record NativeCorrectedSaveSelection(NativeSaveDialogSelection Selection,
	SaveDestinationObservation Observation)
{
	internal NativeSaveDialogSelection Complete()
	{
		if (SaveDestinationObservation.Capture(Selection.Path) != Observation)
			throw new IOException("The corrected save destination changed before the dialog closed. Please retry.");
		return Selection;
	}
}

internal enum NativeSaveOverwriteResponse
{
	Default = 0,
	Accept = 1,
	Refuse = 2,
}

/// <summary>Platform-independent bookkeeping for the Common Item Dialog
/// callbacks. The final result must belong to a validated acceptance;
/// never manufacture a confirmation from an occupied path after Show.
/// </summary>
internal sealed class NativeSaveDialogSession
{
	private readonly Func<string, NativeSaveDestinationDecision> _inspect;
	private NativeSaveDialogSelection? _candidate;
	private string? _overwritePath;
	private string? _acceptedPath;

	public NativeSaveDialogSession(Func<string, NativeSaveDestinationDecision> inspect)
		=> _inspect = inspect ?? throw new ArgumentNullException(nameof(inspect));

	public void Reset()
	{
		_candidate = null;
		_overwritePath = null;
		_acceptedPath = null;
	}

	private NativeSaveDialogSelection Inspect(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		return new(path, _inspect(path)
			?? throw new InvalidOperationException("Destination validation returned no decision."));
	}

	// Inspect every new overwrite attempt, even at the same name after
	// the user declines a previous native confirmation.
	public NativeSaveOverwriteResponse OnOverwrite(string path)
	{
		// Some shell implementations may call OnFileOk first. Keep the
		// acceptance only if this is the very same selected pathname.
		string? accepted = string.Equals(_acceptedPath, path, StringComparison.Ordinal)
			? _acceptedPath : null;
		Reset();
		_candidate = Inspect(path);
		_overwritePath = path;
		_acceptedPath = accepted;
		return _candidate.Decision.RequiresOverwritePrompt
			? NativeSaveOverwriteResponse.Default : NativeSaveOverwriteResponse.Accept;
	}

	public void OnFileOk(string path)
	{
		_acceptedPath = null;
		// An overwrite callback has already inspected the actual shell
		// item. Retain that token rather than silently refreshing the
		// authorization after the system's confirmation dialog.
		if (_candidate is null || !string.Equals(_overwritePath, path, StringComparison.Ordinal))
		{
			Reset();
			_candidate = Inspect(path);
		}
		_acceptedPath = path;
	}

	/// <summary>Derive a complete leaf from the exact native result. Do
	/// not inherit overwrite authorization from the uncorrected path.</summary>
	internal static string? CorrectedPath(string path, int typeIndex, Func<string, int, string> correctName)
	{
		string leaf = Path.GetFileName(path);
		string corrected = correctName(leaf, typeIndex);
		if (string.Equals(leaf, corrected, StringComparison.OrdinalIgnoreCase))
			return null;
		if (!Path.IsPathFullyQualified(path) || string.IsNullOrWhiteSpace(corrected)
			|| corrected is "." or ".." || Path.GetFileName(corrected) != corrected)
			throw new InvalidOperationException("The save dialog did not supply a valid local filename.");
		return Path.Combine(Path.GetDirectoryName(path)!, corrected);
	}

	/// <summary>Explicitly authorize the actual corrected destination;
	/// confirmation is required only when the corrected leaf exists.</summary>
	internal NativeCorrectedSaveSelection? ConfirmCorrected(string path, Func<string, bool> confirmOverwrite)
	{
		Reset();
		var observed = SaveDestinationObservation.Capture(path);
		var candidate = Inspect(path);
		if ((observed.Exists || candidate.Decision.RequiresOverwritePrompt) && !confirmOverwrite(path))
			return null;
		if (SaveDestinationObservation.Capture(path) != observed)
			throw new IOException("The corrected save destination changed during confirmation. Please retry.");
		return new(candidate, observed);
	}

	public NativeSaveDialogSelection Complete(string path)
	{
		if (_candidate is null
			|| !string.Equals(_acceptedPath, path, StringComparison.Ordinal)
			|| !string.Equals(_candidate.Path, path, StringComparison.Ordinal)
			|| (_candidate.Decision.RequiresOverwritePrompt
				&& !string.Equals(_overwritePath, path, StringComparison.Ordinal)))
			throw new InvalidOperationException("The native save dialog did not return a validated and authorized destination.");
		return _candidate;
	}
}
