using System;
using System.IO;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Exact intended destination, independent of AppKit's hidden
/// extension interpretation. Only that destination is probed for overwrite.</summary>
internal sealed record MacSaveCorrection(string Directory, string EnteredName, string Path, int FilterIndex,
	MacSaveCorrection.DestinationObservation Observation = default)
{
	internal readonly record struct DestinationObservation(bool Exists, FileAttributes Attributes,
		long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);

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

	internal static DestinationObservation Observe(string path)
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
