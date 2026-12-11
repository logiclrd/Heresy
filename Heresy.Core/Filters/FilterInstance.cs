using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Heresy.Core.Objects;

namespace Heresy.Core.Filters;

/// <summary>A resolved stage in serial processing order, including an
/// independent parameter snapshot (not mutable DSP processing state).</summary>
public sealed record ConfiguredFilterStage(
	int StageId,
	string Name,
	FilterKind Kind,
	FilterSpecificationInstance Parameters);

/// <summary>
/// One configured use of a shared Filter definition. Explicit per-stage
/// overrides are keyed by immutable stage identity, never by display name or
/// ordinal. Renames and reorders therefore preserve parameters, while
/// changing the stage type invalidates the old type's overrides.
/// </summary>
public sealed class FilterInstance
{
	private sealed class StageOverrides
	{
		public required FilterKind Kind { get; init; }
		public required long Generation { get; init; }
		public Dictionary<string, FilterParameterValue> Values { get; init; } =
			new(StringComparer.OrdinalIgnoreCase);

		public StageOverrides Clone()
			=> new()
			{
				Kind = Kind,
				Generation = Generation,
				Values = new Dictionary<string, FilterParameterValue>(
					Values, StringComparer.OrdinalIgnoreCase),
			};
	}

	private readonly FilterDefinition _definition;
	private readonly Dictionary<int, StageOverrides> _overrides = [];
	private long _revision;

	// Include dormant overrides in inspection, without exposing writable
	// dictionaries. Identity checks distinguish copies from aliased storage.
	internal int StoredOverrideStageCountForTesting => _overrides.Count;
	internal bool SharesOverrideStorageForTesting(FilterInstance other)
		=> ReferenceEquals(_overrides, other._overrides);
	internal bool SharesStageOverrideStorageForTesting(FilterInstance other, int stageId)
		=> ReferenceEquals(_overrides[stageId], other._overrides[stageId]);

	public FilterInstance(FilterDefinition definition)
	{
		_definition = definition
			?? throw new ArgumentNullException(nameof(definition));
	}

	private FilterInstance(FilterInstance other, FilterDefinition definition)
	{
		_definition = definition;
		_revision = other._revision;
		foreach ((int id, StageOverrides overrides) in other._overrides)
			_overrides.Add(id, overrides.Clone());
	}

	public ObjectId DefinitionId => _definition.Id;

	/// <summary>The shared, immutable-by-stage definition underlying this use.
	/// Authoring should not modify this definition when changing a use.</summary>
	public FilterDefinition Definition => _definition;

	/// <summary>Monotonic in-memory configuration revision for rejecting stale
	/// drafts, even when a caller modifies the same instance in place.</summary>
	public long Revision => _revision;

	/// <summary>Identifies the current definition generation, so persisted
	/// overrides cannot be rebound to a different stage topology by mistake.</summary>
	public long GetStageGenerationForPersistence(int stageId)
		=> _definition.GetStageGeneration(stageId);

	/// <summary>Constructs a new effective snapshot in the definition's
	/// current serial order. Editing the returned snapshot never changes this
	/// FilterInstance, its definition or another consumer's configuration.</summary>
	public IReadOnlyList<ConfiguredFilterStage> GetStages()
	{
		ConfiguredFilterStage[] stages =
			_definition.Stages.Select(stage =>
				new ConfiguredFilterStage(stage.StageId, stage.Name, stage.Kind,
					CreateParameters(stage))).ToArray();
		return Array.AsReadOnly(stages);
	}

	public FilterSpecificationInstance GetStageParameters(int stageId)
		=> CreateParameters(_definition.GetStage(stageId));

	public FilterSpecificationInstance GetStageParameters(string stageName)
		=> CreateParameters(_definition.GetStage(stageName));

	/// <summary>
	/// Atomically validates the complete change before saving overrides.
	/// Stage defaults remain independently editable in the shared definition.
	/// </summary>
	public void SetStageParameters(
		int stageId,
		IEnumerable<KeyValuePair<string, FilterParameterValue>> assignments)
	{
		ArgumentNullException.ThrowIfNull(assignments);
		FilterStageDefinition stage = _definition.GetStage(stageId);
		KeyValuePair<string, FilterParameterValue>[] batch = assignments.ToArray();
		FilterSpecificationInstance candidate = CreateParameters(stage);
		candidate.SetParameters(batch); // validate the whole batch first

		Dictionary<string, FilterParameterValue> values =
			_overrides.TryGetValue(stageId, out StageOverrides? previous)
				&& previous.Kind == stage.Kind
				&& previous.Generation == _definition.GetStageGeneration(stageId)
				? new(previous.Values, StringComparer.OrdinalIgnoreCase)
				: new(StringComparer.OrdinalIgnoreCase);

		foreach ((string name, _) in batch)
		{
			FilterParameterDescriptor descriptor = candidate.Parameters
				.First(p => string.Equals(p.Name, name,
					StringComparison.OrdinalIgnoreCase));
			values[descriptor.Name] = candidate.GetParameter(descriptor.Name);
		}

		if (values.Count != 0
			&& !SameValues(GetOverrides(stageId), values))
		{
			_overrides[stageId] = new StageOverrides
			{
				Kind = stage.Kind,
				Generation = _definition.GetStageGeneration(stageId),
				Values = values,
			};
			_revision = checked(_revision + 1);
		}
	}

	public void SetStageParameters(
		string stageName,
		IEnumerable<KeyValuePair<string, FilterParameterValue>> assignments)
		=> SetStageParameters(_definition.GetStage(stageName).StageId, assignments);

	public void SetStageParameter(
		int stageId, string parameterName, FilterParameterValue value)
		=> SetStageParameters(stageId,
			new[] { new KeyValuePair<string, FilterParameterValue>(
				parameterName, value) });

	/// <summary>Returns only explicit overrides, not inherited defaults.
	/// A stale stage or a changed filter type yields no active overrides.</summary>
	public IReadOnlyDictionary<string, FilterParameterValue> GetOverrides(
		int stageId)
	{
		FilterStageDefinition stage = _definition.GetStage(stageId);
		if (!_overrides.TryGetValue(stageId, out StageOverrides? overrides)
			|| overrides.Kind != stage.Kind
			|| overrides.Generation != _definition.GetStageGeneration(stageId))
			return new ReadOnlyDictionary<string, FilterParameterValue>(
				new Dictionary<string, FilterParameterValue>(
					StringComparer.OrdinalIgnoreCase));
		return new ReadOnlyDictionary<string, FilterParameterValue>(
			new Dictionary<string, FilterParameterValue>(
				overrides.Values, StringComparer.OrdinalIgnoreCase));
	}

	/// <summary>
	/// Replaces the *entire* explicit override set for one stable stage ID.
	/// Missing keys inherit future shared defaults. All numeric, structural,
	/// choice and cross-parameter constraints are checked before mutation.
	/// Returns false for exact no-op updates; even a value equal to the
	/// current default remains an explicit override when supplied.
	/// </summary>
	public bool ReplaceStageOverrides(
		int stageId,
		IEnumerable<KeyValuePair<string, FilterParameterValue>> overrides)
	{
		ArgumentNullException.ThrowIfNull(overrides);
		FilterStageDefinition stage = _definition.GetStage(stageId);
		FilterSpecificationInstance candidate = stage.CreateParameters();
		KeyValuePair<string, FilterParameterValue>[] requested = overrides.ToArray();
		candidate.SetParameters(requested);

		Dictionary<string, FilterParameterValue> validated =
			new(StringComparer.OrdinalIgnoreCase);
		foreach ((string name, _) in requested)
		{
			FilterParameterDescriptor descriptor = candidate.Parameters
				.Single(parameter => string.Equals(parameter.Name, name,
					StringComparison.OrdinalIgnoreCase));
			validated.Add(descriptor.Name, candidate.GetParameter(descriptor.Name));
		}

		if (SameValues(GetOverrides(stageId), validated))
			return false;
		if (validated.Count == 0)
			_overrides.Remove(stageId);
		else
			_overrides[stageId] = new StageOverrides
			{
				Kind = stage.Kind,
				Generation = _definition.GetStageGeneration(stageId),
				Values = validated,
			};
		_revision = checked(_revision + 1);
		return true;
	}

	private static bool SameValues(
		IReadOnlyDictionary<string, FilterParameterValue> left,
		IReadOnlyDictionary<string, FilterParameterValue> right)
		=> left.Count == right.Count
			&& left.All(item => right.TryGetValue(item.Key,
				out FilterParameterValue? value) && value == item.Value);

	// Compare authored override state, including dormant blocks. The
	// revision is a stale-draft guard, not an authored history change.
	public bool HasSameHistoryOverrides(FilterInstance other)
		=> _overrides.Count == other._overrides.Count
			&& _overrides.All(item =>
				other._overrides.TryGetValue(item.Key, out StageOverrides? block)
				&& block.Kind == item.Value.Kind
				&& block.Generation == item.Value.Generation
				&& SameValues(item.Value.Values, block.Values));

	public FilterInstance Clone() => new(this, _definition);

	/// <summary>
	/// Rebind a complete, independent copy of the configured use to another
	/// Filter definition with exactly the same authored stage topology.
	/// Unlike reconstructing from GetOverrides, this preserves even dormant
	/// overrides and the original revision, so a deep duplicate cannot lose
	/// historical authoring state. The replacement definition itself remains
	/// separate from the original definition.
	/// </summary>
	public FilterInstance CloneForDefinition(FilterDefinition target)
	{
		ArgumentNullException.ThrowIfNull(target);
		if (ReferenceEquals(target, _definition))
			return Clone();
		if (target.Stages.Count != _definition.Stages.Count
			|| target.NextStageIdForPersistence
				!= _definition.NextStageIdForPersistence)
			throw new InvalidOperationException(
				"Cannot rebind a Filter use to a different stage topology.");

		for (int index = 0; index < target.Stages.Count; index++)
		{
			FilterStageDefinition original = _definition.Stages[index];
			FilterStageDefinition replacement = target.Stages[index];
			if (original.StageId != replacement.StageId
				|| original.Kind != replacement.Kind
				|| !string.Equals(original.Name, replacement.Name,
					StringComparison.Ordinal)
				|| original.DefaultParameters.Count
					!= replacement.DefaultParameters.Count
				|| original.DefaultParameters.Any(entry =>
					!replacement.DefaultParameters.TryGetValue(
						entry.Key, out FilterParameterValue? value)
					|| value != entry.Value))
				throw new InvalidOperationException(
					"Cannot rebind a Filter use to incompatible stage definitions.");
		}

		IReadOnlyDictionary<int, long> generations =
			_definition.StageGenerationsForPersistence;
		IReadOnlyDictionary<int, long> targetGenerations =
			target.StageGenerationsForPersistence;
		if (generations.Count != targetGenerations.Count
			|| generations.Any(item =>
				!targetGenerations.TryGetValue(item.Key, out long generation)
				|| generation != item.Value))
			throw new InvalidOperationException(
				"Cannot rebind a Filter use to different stage generations.");

		return new FilterInstance(this, target);
	}

	private FilterSpecificationInstance CreateParameters(FilterStageDefinition stage)
	{
		FilterSpecificationInstance parameters = stage.CreateParameters();
		if (_overrides.TryGetValue(stage.StageId, out StageOverrides? overrides)
			&& overrides.Kind == stage.Kind
			&& overrides.Generation == _definition.GetStageGeneration(stage.StageId))
			parameters.SetParameters(overrides.Values);
		return parameters;
	}
}

/// <summary>
/// Ordered, independently owned configured layers. Composition of nested
/// Instruments adds the inner layers first, followed by the outer layers;
/// copying configurations must never share mutable parameter overrides.
/// </summary>
public sealed class FilterChain
{
	private readonly ReadOnlyCollection<FilterInstance> _layers;

	public FilterChain(IEnumerable<FilterInstance> layers)
	{
		ArgumentNullException.ThrowIfNull(layers);
		List<FilterInstance> copied = [];
		foreach (FilterInstance layer in layers)
		{
			ArgumentNullException.ThrowIfNull(layer);
			copied.Add(layer.Clone());
		}
		_layers = copied.AsReadOnly();
	}

	public int Count => _layers.Count;

	/// <summary>Returns independent copies so consumers cannot mutate an
	/// existing chain by editing an exposed layer.</summary>
	public IReadOnlyList<FilterInstance> Layers
		=> Array.AsReadOnly(_layers.Select(layer => layer.Clone()).ToArray());

	public static FilterChain Empty => new(Array.Empty<FilterInstance>());

	public FilterChain Append(FilterInstance outer)
	{
		ArgumentNullException.ThrowIfNull(outer);
		return new FilterChain(_layers.Concat(new[] { outer }));
	}

	public static FilterChain Compose(FilterChain inner, FilterChain outer)
	{
		ArgumentNullException.ThrowIfNull(inner);
		ArgumentNullException.ThrowIfNull(outer);
		return new FilterChain(inner._layers.Concat(outer._layers));
	}
}
