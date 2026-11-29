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

    private sealed record FilterUse(FilterInstance Configuration, bool IsDocumentDefinition);

    private readonly string _json;
    private readonly Dictionary<ObjectId, SampleHistoryPayload> _samples;
    private readonly FilterUse[] _filters;

    private SongHistorySnapshot(string json,
        Dictionary<ObjectId, SampleHistoryPayload> samples, FilterUse[] filters)
    {
        _json = json;
        _samples = samples;
        _filters = filters;
    }

    public static SongHistorySnapshot Capture(SongDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Dictionary<ObjectId, SampleHistoryPayload> samples = [];
        foreach (SampleDefinition sample in document.Objects.Values.OfType<SampleDefinition>())
            samples.Add(sample.Id, SampleHistoryPayload.Capture(sample));

        // Reuse the established domain codec, without save-time pruning or
        // asset hydration. The paths in this private representation are
        // placeholders; the owned Sample payloads are authoritative.
        string json = SongDocumentJson.Serialize(document,
            sample => Path.Combine(Path.GetTempPath(), $"heresy-history-{sample.Id.Value}.sample"),
            pruneUnreferencedTombstones: false);
        JsonObject root = JsonNode.Parse(json)!.AsObject();
        JsonObject objects = root["objects"]!.AsObject();
        List<FilterUse> filters = [];
        Dictionary<FilterDefinition, FilterDefinition> definitions =
            new(ReferenceEqualityComparer.Instance);

        void CaptureFilter(JsonObject serialized, FilterInstance configuration)
        {
            FilterDefinition definition = configuration.Definition;
            if (!definitions.TryGetValue(definition, out FilterDefinition? detached))
            {
                detached = CopyDefinition(definition);
                definitions.Add(definition, detached);
            }
            bool inDocument = document.TryGet(definition.Id, out SongObject? live)
                && ReferenceEquals(live, definition);
            serialized[FilterKey] = filters.Count;
            filters.Add(new FilterUse(configuration.CloneForDefinition(detached), inDocument));
        }

        void CaptureTones(JsonObject owner, IReadOnlyList<ToneSpecification> tones)
        {
            JsonArray serialized = owner["toneSpecifications"]!.AsArray();
            for (int index = 0; index < tones.Count; index++)
                if (tones[index].FilterConfiguration is FilterInstance configuration)
                    CaptureFilter(serialized[index]!["filterConfiguration"]!.AsObject(), configuration);
        }

        foreach (SongObject obj in document.Objects.Values)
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

        return new SongHistorySnapshot(root.ToJsonString(), samples, filters.ToArray());
    }

    /// <summary>
    /// Produce a new independent document every time, with the checkpoint's
    /// IDs, allocator, tree and authored metadata. The new document has
    /// fresh revision counters; the workspace owns publication and revision
    /// identity across replacement. Historical Sample bytes are pending
    /// song-owned assets, never references to potentially overwritten paths.
    /// </summary>
    public SongDocument Materialize()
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
            sample.RestoreInto((SampleDefinition)restored.Objects[id]);
        return restored;
    }

    private static FilterDefinition CopyDefinition(FilterDefinition source)
        => FilterJson.ReadDefinition(source.Id, source.Name, FilterJson.WriteDefinition(source));
}
