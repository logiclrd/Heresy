using System;

using Heresy.Core.Persistence;

namespace Heresy.Core.Samples;

/// <summary>
/// A logical unpacked asset location, independent of current file identity,
/// existence, byte hash or ownership authority. Owned locations use a
/// suffix relative to the per-song PCM root, so Save As can rebase without
/// creating a history edit. Other locations retain their absolute spelling.
/// Only authoring/history code uses this value; it is not serialized.
/// </summary>
public sealed record SampleStoragePlacement
{
    private SampleStoragePlacement(bool isOwnedRelative, string path)
    {
        IsOwnedRelative = isOwnedRelative;
        Path = path;
    }

    public bool IsOwnedRelative { get; }
    public string Path { get; }

    /// <summary>Pure lexical capture. No filesystem probes, canonicalization
    /// of directory aliases, or inference of deletion authority.</summary>
    public static SampleStoragePlacement FromPath(string manifestPath, string assetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetPath);
        if (!System.IO.Path.IsPathFullyQualified(assetPath)
            || !string.Equals(assetPath, System.IO.Path.GetFullPath(assetPath), StringComparison.Ordinal)
            || System.IO.Path.EndsInDirectorySeparator(assetPath))
            throw new ArgumentException("Asset location must be an exact normalized file path.", nameof(assetPath));

        var layout = new UnpackedSampleStorageLayout(manifestPath);
        string prefix = layout.OwnedDirectory + System.IO.Path.DirectorySeparatorChar;
        // Use exact spelling: a case-insensitive comparison could infer
        // ownership of a different directory on a case-sensitive volume.
        return assetPath.StartsWith(prefix, StringComparison.Ordinal)
            && assetPath.Length > prefix.Length
            ? new(true, assetPath[prefix.Length..]) : new(false, assetPath);
    }

    internal static SampleStoragePlacement FromLinkedPath(string assetPath)
        => new(false, SongDocumentJson.ResolveLinkedPath(assetPath));

    public string Resolve(string manifestPath)
    {
        if (!IsOwnedRelative)
            return Path;
        var layout = new UnpackedSampleStorageLayout(manifestPath);
        return System.IO.Path.Combine(layout.OwnedDirectory, Path);
    }
}

/// <summary>
/// Identity of one committed explicit Move in a history lineage. A fresh
/// edit can return to an earlier chosen location after incidental storage
/// changes; equality of the destination alone must not hide that boundary.
/// Ordinary persistence never creates an edit. Checkpoints share the value.
/// </summary>
public sealed record SamplePlacementEdit
{
    internal SamplePlacementEdit(SampleStoragePlacement destination)
    {
        Destination = destination ?? throw new ArgumentNullException(nameof(destination));
        EditId = Guid.NewGuid();
    }

    public SampleStoragePlacement Destination { get; }
    public Guid EditId { get; }
}
