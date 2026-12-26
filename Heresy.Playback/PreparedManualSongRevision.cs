using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Scripting.Compilation;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Playback;

/// <summary>Immutable expression preparation for an exact manual song
/// revision. Construct off the PCM producer before delivery. Earlier
/// prepared revisions retain their evaluator maps.</summary>
public sealed class PreparedManualSongRevision
{
	private readonly Dictionary<ObjectId, (DataPatternDefinition.FrozenContent Content, string[] Expressions)> _expressions;
	private readonly Dictionary<string, Func<double, double, double>> _evaluators;
	private readonly record struct PatternShape(ObjectId Id, int Rows, int Channels);
	private readonly PatternShape[] _geometry;

	private PreparedManualSongRevision(ManualCatalog revision,
		Dictionary<ObjectId, (DataPatternDefinition.FrozenContent, string[])> expressions,
		Dictionary<string, Func<double, double, double>> evaluators)
	{
		Revision = revision;
		_expressions = expressions;
		_evaluators = evaluators;
		// Sorted value metadata, built off the PCM owner. Shape changes
		// require a new compatible recording context; no producer scans
		// mutable objects or allocates an enumerator to compare geometry.
		_geometry = revision.Objects.Select(pair => new PatternShape(pair.Key,
			pair.Value.Value.RowCount, pair.Value.Value.ChannelCount))
			.OrderBy(shape => shape.Id.Value).ToArray();
	}

	internal bool HasSameRecordingGeometry(PreparedManualSongRevision other)
		=> _geometry.AsSpan().SequenceEqual(other._geometry);

	public ManualCatalog Revision { get; }

	/// <summary>Compile newly referenced expressions, reuse unchanged
	/// inventories and previous delegates. Failure produces no partial
	/// prepared revision; the caller owns delivery/cancellation policy.</summary>
	public static PreparedManualSongRevision Prepare(ManualCatalog revision,
		PreparedManualSongRevision? previous = null, Action<bool>? expressionPreparation = null)
	{
		ArgumentNullException.ThrowIfNull(revision);
		if (revision.GetPreparedResource<PreparedManualSongRevision>() is { } ready)
			return ready;
		if (ReferenceEquals(previous?.Revision, revision))
			return revision.PublishPreparedResource(previous!);
		if (!ReferenceEquals(previous?.Revision.Metadata, revision.Metadata))
			previous = null;

		Dictionary<ObjectId, (DataPatternDefinition.FrozenContent, string[])> expressions = [];
		Dictionary<string, Func<double, double, double>> evaluators = new(StringComparer.Ordinal);
		foreach ((ObjectId id, ObjectRevision<DataPatternDefinition.FrozenContent> item) in revision.Objects)
		{
			string[] sources = previous is not null
				&& previous._expressions.TryGetValue(id, out var inventory)
				&& ReferenceEquals(inventory.Content, item.Value)
				? inventory.Expressions
				: item.Value.EnumerateParametricExpressions().Distinct(StringComparer.Ordinal).ToArray();
			expressions.Add(id, (item.Value, sources));
			foreach (string source in sources)
			{
				if (evaluators.ContainsKey(source))
					continue;
				if (previous is not null && previous._evaluators.TryGetValue(source, out var existing))
				{
					evaluators.Add(source, existing);
					continue;
				}
				expressionPreparation?.Invoke(true);
				try
				{
					var compiled = ScriptCompiler.CompileParametric(source);
					if (!compiled.Success || compiled.Program is null)
						throw new InvalidOperationException("Parametric expression failed to compile: "
							+ string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
					evaluators.Add(source, compiled.Program.Evaluate);
				}
				finally { expressionPreparation?.Invoke(false); }
			}
		}

		return revision.PublishPreparedResource(new PreparedManualSongRevision(revision, expressions, evaluators));
	}

	/// <summary>Producer-side lookup of already published preparation.
	/// No compilation, lock, HEAD traversal or fallback to another revision.</summary>
	internal static PreparedManualSongRevision Require(ManualCatalog revision)
		=> revision.GetPreparedResource<PreparedManualSongRevision>()
			?? throw new InvalidOperationException("Song revision was not prepared before delivery.");

	/// <summary>Lookup only; no compilation or mutation on producer.</summary>
	public Func<double, double, double> GetParametricEvaluator(string source)
		=> _evaluators.TryGetValue(source, out var evaluator) ? evaluator
			: throw new InvalidOperationException("An expression was not prepared for this song revision.");
}
