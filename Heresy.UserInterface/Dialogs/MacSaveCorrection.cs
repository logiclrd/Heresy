using System;
using System.IO;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Exact corrected destination, independent of AppKit. The entered
/// path is never probed for overwrite authorization: it will not be written.</summary>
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
		string correction = SongSaveFilePicker.RequiredFileNameCorrection(name, filterIndex + 1)
			?? throw new InvalidOperationException("The filename does not require correction.");
		return new(directory, name, System.IO.Path.Combine(directory, correction), filterIndex);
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
