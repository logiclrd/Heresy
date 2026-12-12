using System;
using System.IO;
using System.Security.Cryptography;

namespace Heresy.Core.Persistence;

/// <summary>
/// Complete encoded or manifest bytes staged in the destination directory.
/// Creation is exclusive; publishing a new destination never requests overwrite.
/// On failure, leave the staging entry for diagnosis until the native identity
/// layer can safely retire it. Nothing here grants authority to delete a
/// pre-existing file or supplies an atomic identity-conditioned POSIX unlink.
/// </summary>
internal sealed class StagedStorageFile
{
	private bool _published;
	private readonly string? _replaceExpectedSha256;

	private StagedStorageFile(string destinationPath, string stagingPath, string sha256, string? replaceExpectedSha256)
	{
		DestinationPath = destinationPath;
		StagingPath = stagingPath;
		Sha256 = sha256;
		_replaceExpectedSha256 = replaceExpectedSha256;
	}

	public string DestinationPath { get; }
	public string StagingPath { get; }
	public string Sha256 { get; }

	/// <summary>
	/// The caller supplies an already validated, existing canonical parent.
	/// The writer runs synchronously and must leave the stream open. An
	/// optional expected SHA-256 identifies authoritative encoded bytes.
	/// </summary>
	public static StagedStorageFile Create(
		string destinationPath, Action<Stream> write, string? expectedSha256 = null, string? replaceExpectedSha256 = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
		ArgumentNullException.ThrowIfNull(write);
		RequireDestination(destinationPath, replaceExpectedSha256);
		string directory = Path.GetDirectoryName(destinationPath)
			?? throw new ArgumentException("The destination must identify a file.", nameof(destinationPath));
		string stagingPath = Path.Combine(directory, ".heresy-stage-" + Guid.NewGuid().ToString("N") + ".tmp");
		bool created = false;
		try
		{
			using FileStream stream = new(stagingPath, FileMode.CreateNew, FileAccess.ReadWrite,
				FileShare.None);
			created = true;
			write(stream);
			stream.Flush(flushToDisk: true);
			stream.Position = 0;
			string hash = Hash(stream);
			if (expectedSha256 is not null
				&& !string.Equals(expectedSha256, hash, StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException("Staged bytes do not match the expected SHA-256.");

			return new(destinationPath, stagingPath, hash, replaceExpectedSha256);
		}
		catch (Exception ex) when (created)
		{
			throw new IOException(
				$"Could not prepare '{destinationPath}'. Staging entry retained at '{stagingPath}': {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Publish an immutable new file without overwrite. Explicit manifest
	/// replacement is separately authorized at staging and verifies the prior
	/// hash. Inspect and verify again before publication; a concurrent
	/// hostile path substitution still requires native/platform handling.
	/// </summary>
	public void PublishNew() => Publish(null);

	public void PublishReplacement(string expectedOldSha256)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(expectedOldSha256);
		Publish(expectedOldSha256);
	}

	private void Publish(string? expectedOldSha256)
	{
		if (_published)
			throw new InvalidOperationException("The staged file has already been published.");
		if (!string.Equals(_replaceExpectedSha256, expectedOldSha256, StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("The publication policy differs from the staged policy.");

		RequireDestination(DestinationPath, expectedOldSha256);
		StoragePathInspection inspection = StoragePathInspector.Inspect(StagingPath);
		if (inspection.Status != StoragePathStatus.ExistingFileEntry)
			throw new IOException($"Staging entry '{StagingPath}' is unavailable: {inspection.Status}.");

		using (FileStream stream = new(StagingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
			if (!string.Equals(Hash(stream), Sha256, StringComparison.Ordinal))
				throw new InvalidDataException($"Staging entry '{StagingPath}' changed before publication.");

		// Same-directory publication. New assets never request overwrite.
		// Manifest replacement rechecks the prior hash, but the subsequent
		// rename is not an atomic compare-and-swap.
		RequireDestination(DestinationPath, expectedOldSha256);
		File.Move(StagingPath, DestinationPath, overwrite: expectedOldSha256 is not null);
		_published = true;
	}

	private static void RequireDestination(string path, string? expectedOldSha256)
	{
		StoragePathInspection inspection = StoragePathInspector.Inspect(path);
		if (expectedOldSha256 is not null)
		{
			if (inspection.Status != StoragePathStatus.ExistingFileEntry)
				throw new IOException($"Manifest '{path}' is not an existing ordinary file entry: {inspection.Status}.");
			using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (!string.Equals(Hash(stream), expectedOldSha256, StringComparison.OrdinalIgnoreCase))
				throw new IOException($"Manifest '{path}' changed during save.");
			return;
		}
		if (inspection.Status != StoragePathStatus.Missing
			|| !string.Equals(inspection.Component, path, StringComparison.Ordinal))
		{
			throw new IOException(
				$"Destination '{path}' is not an available file in an existing directory: {inspection.Status} at '{inspection.Component}'. {inspection.Diagnostic}");
		}
	}

	private static string Hash(Stream stream)
		=> Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}
