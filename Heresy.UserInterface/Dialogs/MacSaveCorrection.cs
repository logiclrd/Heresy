using System;
using System.IO;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Exact intended destination, independent of AppKit's hidden
/// extension interpretation. Only that destination is probed for overwrite.</summary>
internal sealed record MacSaveCorrection(string Directory, string EnteredName, string Path, int FilterIndex,
	SaveDestinationObservation Observation = default)
{
	internal static MacSaveCorrection Create(string directory, string name, int filterIndex)
	{
		if (!System.IO.Path.IsPathFullyQualified(directory)
			|| string.IsNullOrWhiteSpace(name) || name is "." or ".."
			|| name.Contains('/') || name.Contains('\0')
			|| System.IO.Path.GetFileName(name) != name)
			throw new InvalidOperationException("The save panel did not supply a valid local filename.");
		string completeName = SongSaveFilePicker.RequiredFileNameCorrection(name, filterIndex + 1) ?? name;
		return new(directory, name, System.IO.Path.Combine(directory, completeName), filterIndex);
	}

	/// <summary>Native approval is sufficient only when AppKit's proposed
	/// leaf is exactly the intended complete leaf. A hidden extension that
	/// happens to be correct is harmless; any other divergence is vetoed.</summary>
	internal static MacSaveCorrection? ForConfirmation(string directory, string fieldName,
		string? callbackName, int filterIndex)
	{
		var proposal = Create(directory, fieldName, filterIndex);
		return string.Equals(System.IO.Path.GetFileName(proposal.Path), callbackName,
			StringComparison.Ordinal) ? null : proposal;
	}

	internal static SaveDestinationObservation Observe(string path) => SaveDestinationObservation.Capture(path);
}

/// <summary>Fail closed when a corrected destination is inaccessible or
/// not an ordinary file; approval is only valid for the observed destination.</summary>
internal readonly record struct SaveDestinationObservation(bool Exists, FileAttributes Attributes,
	long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc)
{
	internal static SaveDestinationObservation Capture(string path)
	{
		FileAttributes attributes;
		try { attributes = File.GetAttributes(path); }
		catch (FileNotFoundException)
		{
			// Missing leaf only; inaccessible directories or failed
			// enumeration are not silently treated as an absent file.
			FileAttributes parent = File.GetAttributes(System.IO.Path.GetDirectoryName(path)!);
			if ((parent & FileAttributes.Directory) == 0)
				throw new IOException("The save destination directory is unavailable.");
			return default;
		}
		if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
			throw new IOException($"The corrected save destination is not an ordinary file: {path}");
		var info = new FileInfo(path);
		return new(true, attributes, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
	}
}
