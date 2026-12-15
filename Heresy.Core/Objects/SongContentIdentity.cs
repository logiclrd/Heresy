using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;

namespace Heresy.Core.Objects;

/// <summary>
/// Canonical saved-content equality, independent of document revisions,
/// unused allocator advances, prunable tombstones and asset storage paths.
/// This is the disk-representable authored state, not a restoration snapshot.
/// No filesystem reads, pruning mutations or codec work occur here.
/// </summary>
public sealed record SongContentIdentity
{
    private string Canonical { get; }

    private SongContentIdentity(string canonical) => Canonical = canonical;

    public static SongContentIdentity Capture(SongDocument document,
        IScriptObjectReferenceAnalyzer? scriptReferenceAnalyzer = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        string json = SongDocumentJson.SerializeAuthoringSnapshot(document);
        return FromSerialized(document, JsonNode.Parse(json)!.AsObject(), scriptReferenceAnalyzer);
    }

    internal static SongContentIdentity FromSerialized(SongDocument document,
        JsonObject serialized, IScriptObjectReferenceAnalyzer? scriptReferenceAnalyzer)
    {
        JsonObject root = serialized.DeepClone().AsObject();
        root.Remove("nextObjectId");
        var retained = SongDocumentJson.GetRetainedTombstoneIds(document, scriptReferenceAnalyzer);
        JsonObject tombstones = root["tombstones"]!.AsObject();
        foreach (ObjectId id in document.Tombstones.Keys)
            if (!retained.Contains(id))
                tombstones.Remove(id.Value.ToString(CultureInfo.InvariantCulture));

        JsonObject objects = root["objects"]!.AsObject();
        foreach (SampleDefinition sample in document.Objects.Values.OfType<SampleDefinition>())
        {
            JsonObject asset = objects[sample.Id.Value.ToString(CultureInfo.InvariantCulture)]!["asset"]!.AsObject();
            // Link provenance, like incidental materialization, can change
            // during Save As without creating an audio/content history edit.
            // Explicit placement edits are tracked separately.
            asset.Remove("linked");
            // An explicit Relink is authored even if the replacement has
            // identical bytes. Save As materialization preserves this ID.
            if (sample.LinkedSourceEditId is Guid linkedEdit)
                asset["linkedSourceEdit"] = linkedEdit.ToString("N");
            string? hash = sample.RetainedEncoding?.Sha256
                ?? sample.PendingAsset?.Sha256 ?? sample.Asset?.Sha256;
            if (!string.IsNullOrWhiteSpace(hash))
            {
                // Pending, persisted, relocated and historical owned bytes
                // identify the same encoding by content, not filename.
                asset["sha256"] = hash.ToLowerInvariant();
                asset.Remove("path");
            }
            // An unhydrated legacy reference with no hash cannot establish
            // byte equality: conservatively retain the original path.
        }
        return new SongContentIdentity(root.ToJsonString());
    }
}

/// <summary>
/// Saved content plus the separate obligation to persist recovered assets
/// or repair resolved manifest paths, plus authored placement identity.
/// A recovered Open can have identical
/// audio content yet still need Save.
/// Only a successful Save/Save As or replacement by a new clean document
/// should establish a clean baseline. Ordinary history replay is not Save.
/// </summary>
public sealed record SongSavedBaseline(SongContentIdentity Content, bool RequiresRecoverySave = false,
    SongPlacementIdentity? Placement = null)
{
    public bool IsModified(SongContentIdentity current, SongPlacementIdentity? placement = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        return RequiresRecoverySave || Content != current
            || (Placement ?? SongPlacementIdentity.Empty) != (placement ?? SongPlacementIdentity.Empty);
    }
}
