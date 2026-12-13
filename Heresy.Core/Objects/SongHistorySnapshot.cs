using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Persistence;
using Heresy.Core.Samples;
using Heresy.Core.Scripting;

namespace Heresy.Core.Objects;

/// <summary>
/// Private, reusable detached authoring checkpoint. Unlike a playback
/// snapshot, it never exposes a mutable stored document, retains historical
/// encoded Sample data, and preserves complete Filter configurations.
/// Capture and materialization are authoring-thread operations. Neither
/// publishes a document or touches asset files/codecs.
/// </summary>
public sealed class SongHistorySnapshot
{
    private const string FilterKey = "historyFilterIndex";

    private sealed record FilterUse(FilterInstance Configuration, bool IsDocumentDefinition, int DefinitionGroup);

    private readonly string _json;
    private readonly Dictionary<ObjectId, SampleHistoryPayload> _samples;
    private readonly FilterUse[] _filters;

    public SongContentIdentity SavedContent { get; }
    public SongPlacementIdentity SavedPlacement { get; }

    /// <summary>For the history cursor, compare meaningful authored state
    /// plus history-only Filter state, not persistence housekeeping.</summary>
    public static IEqualityComparer<SongHistorySnapshot> HistoryComparer { get; } =
        new AuthoredComparer();

    private SongHistorySnapshot(string json,
        Dictionary<ObjectId, SampleHistoryPayload> samples, FilterUse[] filters,
        SongContentIdentity savedContent, SongPlacementIdentity savedPlacement)
    {
        _json = json;
        _samples = samples;
        _filters = filters;
        SavedContent = savedContent;
        SavedPlacement = savedPlacement;
    }

    public static SongHistorySnapshot Capture(SongDocument document,
        IScriptObjectReferenceAnalyzer? scriptReferenceAnalyzer = null, string? manifestPath = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<ObjectId, SampleHistoryPayload> samples = [];
        foreach (SampleDefinition sample in document.Objects.Values.OfType<SampleDefinition>())
            samples.Add(sample.Id, SampleHistoryPayload.Capture(sample, manifestPath));

        // Reuse the established domain codec, without save-time pruning or
        // asset hydration. The paths in this private representation are
        // placeholders; the owned Sample payloads are authoritative.
        string json = SongDocumentJson.Serialize(document,
            sample => Path.Combine(Path.GetTempPath(), $"heresy-history-{sample.Id.Value}.sample"),
            pruneUnreferencedTombstones: false);
        JsonObject root = JsonNode.Parse(json)!.AsObject();
        SongContentIdentity savedContent = SongContentIdentity.FromSerialized(
            document, root, scriptReferenceAnalyzer);
        JsonObject objects = root["objects"]!.AsObject();
        List<FilterUse> filters = [];
        Dictionary<FilterDefinition, (FilterDefinition Definition, int Group)> definitions =
            new(ReferenceEqualityComparer.Instance);

        void CaptureFilter(JsonObject serialized, FilterInstance configuration)
        {
            FilterDefinition definition = configuration.Definition;
            if (!definitions.TryGetValue(definition, out var detached))
            {
                detached = (CopyDefinition(definition), definitions.Count);
                definitions.Add(definition, detached);
            }
            bool inDocument = document.TryGet(definition.Id, out SongObject? live)
                && ReferenceEquals(live, definition);
            serialized[FilterKey] = filters.Count;
            filters.Add(new FilterUse(configuration.CloneForDefinition(detached.Definition),
                inDocument, detached.Group));
        }

        void CaptureTones(JsonObject owner, IReadOnlyList<ToneSpecification> tones)
        {
            JsonArray serialized = owner["toneSpecifications"]!.AsArray();
            for (int index = 0; index < tones.Count; index++)
                if (tones[index].FilterConfiguration is FilterInstance configuration)
                    CaptureFilter(serialized[index]!["filterConfiguration"]!.AsObject(), configuration);
        }

        foreach (SongObject obj in document.Objects.Values.OrderBy(item => item.Id.Value))
        {
            JsonObject owner = objects[obj.Id.Value.ToString(
                System.Globalization.CultureInfo.InvariantCulture)]!.AsObject();
            switch (obj)
            {
                case InstrumentDefinition instrument:
                    CaptureTones(owner, instrument.ToneSpecifications);
                    break;
                case ScriptInstrumentDefinition script:
                    CaptureTones(owner, script.ToneSpecifications);
                    break;
                case FmSynthDefinition synth:
                    Dictionary<int, JsonObject> nodes = owner["graph"]!["nodes"]!.AsArray()
                        .Select(node => node!.AsObject())
                        .ToDictionary(node => node["id"]!.GetValue<int>());
                    foreach (FmFilterNode node in synth.Graph.Nodes.OfType<FmFilterNode>())
                        if (node.Configuration is FilterInstance configuration)
                            CaptureFilter(nodes[node.Id]["configuration"]!.AsObject(), configuration);
                    break;
            }
        }

        return new SongHistorySnapshot(root.ToJsonString(), samples, filters.ToArray(), savedContent,
            SongPlacementIdentity.Capture(document));
    }

    /// <summary>Find Samples present in both checkpoints whose explicitly
    /// authored placement changed. Creation/deletion alone is not a Move
    /// boundary. The payloads retain both historical encodings and hints;
    /// the persistence adapter must resolve and verify them before replay.</summary>
    public IReadOnlyList<ObjectId> PlacementTransitionsTo(SongHistorySnapshot target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Array.AsReadOnly(_samples
            .Where(pair => target._samples.TryGetValue(pair.Key, out SampleHistoryPayload? other)
                && pair.Value.CrossesPlacementBoundary(other))
            .Select(pair => pair.Key).OrderBy(id => id.Value).ToArray());
    }

    /// <summary>Forward checkpoint edge: common-Sample placement edits
    /// plus newly introduced Samples that already contain a Move marker.
    /// Deleting a previously moved Sample as a separate edit is ordinary
    /// membership history. The history owner stores this directed edge
    /// and uses the same inventory in both directions.</summary>
    public IReadOnlyList<ObjectId> PlacementEditsTo(SongHistorySnapshot target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Array.AsReadOnly(PlacementTransitionsTo(target)
            .Concat(target._samples.Where(pair => !_samples.ContainsKey(pair.Key)
                && pair.Value.AuthoredPlacement is not null).Select(pair => pair.Key))
            .OrderBy(id => id.Value).ToArray());
    }

    public SampleHistoryPayload GetSamplePayload(ObjectId id) => _samples[id];

    /// <summary>Refresh only incidental location hints for compatible
    /// Samples. Does not capture other live edits or alter checkpoint
    /// content, placement identity, filters, or historical encoding.
    /// </summary>
    public SongHistorySnapshot WithObservedLocationsFrom(SongDocument document, string? manifestPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<ObjectId, SampleHistoryPayload>? updated = null;
        foreach ((ObjectId id, SampleHistoryPayload payload) in _samples)
        {
            if (!document.Objects.TryGetValue(id, out SongObject? obj) || obj is not SampleDefinition sample)
                continue;
            SampleHistoryPayload refreshed = payload.WithObservedLocationFrom(sample, manifestPath);
            if (ReferenceEquals(refreshed, payload))
                continue;
            updated ??= new(_samples);
            updated[id] = refreshed;
        }
        return updated is null ? this : new SongHistorySnapshot(_json, updated, _filters, SavedContent, SavedPlacement);
    }

    /// <summary>
    /// Produce a new independent document every time, with the checkpoint's
    /// IDs, allocator, tree and authored metadata. The new document has
    /// fresh revision counters; the workspace owns publication and revision
    /// identity across replacement. Historical Sample bytes are pending
    /// song-owned assets, never references to potentially overwritten paths.
/// With a current document, an unchanged encoding and authored placement
/// may carry the current persisted reference, without reading that file.
    /// </summary>
    public SongDocument Materialize() => Materialize(null);

    public SongDocument Materialize(SongDocument? current, string? manifestPath = null,
        JsonAssetPathMode? mode = null)
    {
        Dictionary<FilterDefinition, FilterDefinition> detachedDefinitions =
            new(ReferenceEqualityComparer.Instance);
        FilterInstance RestoreFilter(JsonObject node, SongDocument document)
        {
            int index = node[FilterKey]?.GetValue<int>()
                ?? throw new InvalidOperationException("Missing history Filter sidecar.");
            FilterUse saved = _filters[index];
            FilterDefinition source = saved.Configuration.Definition;
            FilterDefinition target;
            if (saved.IsDocumentDefinition)
            {
                if (!document.TryGet(source.Id, out SongObject? obj)
                    || obj is not FilterDefinition live)
                    throw new InvalidOperationException("Missing restored shared Filter definition.");
                target = live;
            }
            else if (detachedDefinitions.TryGetValue(source, out FilterDefinition? existing))
                target = existing;
            else
            {
                // A deleted or detached definition can still be referenced
                // by an owned configured use. Keep it detached; do not
                // resurrect it in the song's object table.
                target = CopyDefinition(source);
                detachedDefinitions.Add(source, target);
            }
            return saved.Configuration.CloneForDefinition(target);
        }

        SongDocument restored = SongDocumentJson.Deserialize(_json,
            path => path, RestoreFilter);
        foreach ((ObjectId id, SampleHistoryPayload sample) in _samples)
        {
            SampleDefinition target = (SampleDefinition)restored.Objects[id];
            sample.RestoreInto(target, manifestPath, mode);
            if (current is not null && current.Objects.TryGetValue(id, out SongObject? obj)
                && obj is SampleDefinition live)
                sample.ReconcileCurrentAsset(target, live);
            SampleHistoryPayload.ConstrainToStorage(target, manifestPath, mode);
        }
        return restored;
    }

    private sealed class AuthoredComparer : IEqualityComparer<SongHistorySnapshot>
    {
        public bool Equals(SongHistorySnapshot? left, SongHistorySnapshot? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null || left.SavedContent != right.SavedContent
                || left._filters.Length != right._filters.Length
                || left._samples.Count != right._samples.Count)
                return false;
            foreach ((ObjectId id, SampleHistoryPayload sample) in left._samples)
                if (!right._samples.TryGetValue(id, out SampleHistoryPayload? other)
                    || sample.CrossesPlacementBoundary(other)
                    || !sample.Pcm.HasSameAudio(other.Pcm))
                    return false;
            for (int index = 0; index < left._filters.Length; index++)
            {
                FilterUse a = left._filters[index];
                FilterUse b = right._filters[index];
                FilterDefinition aDefinition = a.Configuration.Definition;
                FilterDefinition bDefinition = b.Configuration.Definition;
                if (a.IsDocumentDefinition != b.IsDocumentDefinition
                    || a.DefinitionGroup != b.DefinitionGroup
                    || aDefinition.Id != bDefinition.Id
                    || aDefinition.Name != bDefinition.Name
                    || !a.Configuration.HasSameHistoryOverrides(b.Configuration)
                    || !JsonNode.DeepEquals(FilterJson.WriteDefinition(aDefinition),
                        FilterJson.WriteDefinition(bDefinition)))
                    return false;
            }
            return true;
        }

        public int GetHashCode(SongHistorySnapshot snapshot)
            => snapshot.SavedContent.GetHashCode();
    }

    private static FilterDefinition CopyDefinition(FilterDefinition source)
        => FilterJson.ReadDefinition(source.Id, source.Name, FilterJson.WriteDefinition(source));
}
