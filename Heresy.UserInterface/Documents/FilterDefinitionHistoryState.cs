using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Filters;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>Immutable stage objects and detached complete identity metadata.
/// Configured uses remain in place, retaining their dormant override blocks.</summary>
internal sealed class FilterDefinitionHistoryState
{
    private readonly ObjectId _id;
    private readonly FilterStageDefinition[] _stages;
    private readonly int _next;
    private readonly IReadOnlyDictionary<int, long> _generations;

    private FilterDefinitionHistoryState(FilterDefinition definition)
    {
        _id = definition.Id;
        _stages = definition.Stages.ToArray();
        _next = definition.NextStageIdForPersistence;
        _generations = definition.StageGenerationsForPersistence;
    }

    internal static FilterDefinitionHistoryState Capture(FilterDefinition definition) => new(definition);

    internal bool SameContent(FilterDefinitionHistoryState other)
        => _id == other._id && _next == other._next
            && _generations.Count == other._generations.Count
            && _generations.All(pair => other._generations.TryGetValue(pair.Key, out long generation)
                && generation == pair.Value)
            && _stages.Length == other._stages.Length
            && _stages.Zip(other._stages).All(pair =>
                pair.First.StageId == pair.Second.StageId
                && pair.First.Name == pair.Second.Name && pair.First.Kind == pair.Second.Kind
                && pair.First.DefaultParameters.Count == pair.Second.DefaultParameters.Count
                && pair.First.DefaultParameters.All(value =>
                    pair.Second.DefaultParameters.TryGetValue(value.Key, out var otherValue)
                    && value.Value == otherValue));

    internal void Restore(DocumentWorkspace workspace, FilterDefinition definition)
    {
        FilterDocumentEditor.ValidateAttached(workspace, definition);
        if (definition.Id != _id)
            throw new InvalidOperationException("Cannot restore a Filter into a different object.");
        definition.RestoreHistoricalStages(_stages, _next, _generations);
        workspace.Document.MarkChanged(affectsAudio: true);
        workspace.NotifySharedAudioObjectCommitted(definition.Id);
    }
}
