using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;

using Heresy.Core.Objects;

namespace Heresy.Core.Persistence;

/// <summary>An individual manifest whose references could not be inspected.</summary>
public sealed record SampleManifestInspectionFailure(string Path, string Diagnostic);

/// <summary>Shared inspection policy for the two destructive Move operations.
/// Current and explicitly known manifests remain strict; only discovered
/// neighbours can be excluded by a scoped interactive authorization.</summary>
internal static class SampleManifestInspection
{
	public static IReadOnlyList<(ObjectId Id, string Path)> Read(string path, bool strict,
		List<SampleManifestInspectionFailure> failures, NativeFileIdentity? protectedIdentity = null)
	{
		var probe = NativeStorageFile.Inspect(path);
		if (protectedIdentity.HasValue && probe.Information?.Identity == protectedIdentity.Value)
			throw new IOException($"Cannot overwrite a song manifest '{path}'.");
		// Nonordinary entries must not be followed or treated as harmless.
		// Only ordinary unreadable files or access failures are confirmable.
		if (probe.Status != NativeStorageStatus.Success && probe.Status != NativeStorageStatus.Failed
			&& probe.Status != NativeStorageStatus.AccessDenied && probe.Status != NativeStorageStatus.SharingViolation)
			throw new IOException($"Cannot safely inspect manifest '{path}': {probe.Status}. {probe.Diagnostic}");
		try
		{
			if (probe.Status != NativeStorageStatus.Success)
				throw new IOException($"{probe.Status}. {probe.Diagnostic}");
			return SongDocumentJson.ReadAssetReferences(path, ignoreUnparseable: !strict);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
			or JsonException or InvalidDataException or ArgumentException or InvalidOperationException
			or NotSupportedException or FormatException or OverflowException)
		{
			if (strict)
				throw new IOException($"Cannot inspect manifest '{path}': {ex.Message}", ex);
			failures.Add(new(path, ex.Message));
			return Array.Empty<(ObjectId Id, string Path)>();
		}
	}

	public static SampleManifestInspectionFailure[] Unapproved(IEnumerable<SampleManifestInspectionFailure> failures,
		IReadOnlyCollection<string>? authorized)
		=> failures.Where(failure => authorized is null || !authorized.Contains(failure.Path, StringComparer.Ordinal)).ToArray();

	public static string Describe(IEnumerable<SampleManifestInspectionFailure> failures)
		=> string.Join(Environment.NewLine, failures.Select(failure => $"Cannot inspect manifest '{failure.Path}': {failure.Diagnostic}"));
}
