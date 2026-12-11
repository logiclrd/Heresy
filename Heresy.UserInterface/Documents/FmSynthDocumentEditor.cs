using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Filters;
using Heresy.Core.Objects;
using Heresy.Core.Persistence;

namespace Heresy.UserInterface.Documents;

public sealed record SongFmSynthImportSource(
	string Path,
	SongDocument Document,
	IReadOnlyList<FmSynthDefinition> Synths);

/// <summary>
/// Framework-independent mutation surface for persistent FM synth objects.
/// Semantic graph changes replace the immutable graph and advance AudioRevision;
/// editor-only layout/routing changes advance only DocumentRevision.
/// </summary>
public static class FmSynthDocumentEditor
{
	public static FmSynthDefinition CreateFmSynth(
		DocumentWorkspace workspace,
		string name,
		SongTreeFolder? destinationFolder = null)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		workspace.Document.ResolveObjectDestination(
			SongTreeSection.Samples, destinationFolder);
		ObjectId id = workspace.Document.AllocateObjectId();
		FmSynthDefinition synth =
			new(
				id,
				name.Trim(),
				new FmSynthGraph(
					[
						new FmConstantNode(0, 0.0),
					],
					outputNodeId: 0));
		synth.NodePositions.Add(
			new FmSynthNodePosition(
				0,
				80.0,
				80.0));
		workspace.Document.Add(
			synth,
			affectsAudio: true,
			destinationFolder: destinationFolder);
		return synth;
	}

	public static SongFmSynthImportSource LoadImportSource(
		string songPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(songPath);
		string fullPath =
			Path.GetFullPath(songPath);
		SongDocument document =
			SongDocumentStorage.Load(fullPath);
		FmSynthDefinition[] synths =
			document.Objects
				.OrderBy(pair => pair.Key.Value)
				.Select(pair => pair.Value)
				.OfType<FmSynthDefinition>()
				.ToArray();
		return new SongFmSynthImportSource(
			fullPath,
			document,
			synths);
	}

	public static IReadOnlyList<FmSynthDefinition> ImportFromSong(
		DocumentWorkspace workspace,
		SongFmSynthImportSource source,
		IEnumerable<ObjectId> synthIds)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(synthIds);

		HashSet<ObjectId> selectedIds =
			new(synthIds);
		FmSynthDefinition[] selected =
			source.Synths
				.Where(synth =>
					selectedIds.Contains(synth.Id))
				.ToArray();
		if (selected.Length == 0)
			return Array.Empty<FmSynthDefinition>();
		if (selected.Any(synth => synth.Graph.Nodes
			.OfType<FmSoundSourceNode>().Any()))
			return FmSynthSourceImport.ImportFromSong(workspace, source, selected);

		ObjectId[] filterIds = selected.SelectMany(synth =>
			synth.Graph.Nodes.OfType<FmFilterNode>())
			.Select(filter => filter.Configuration?.DefinitionId ?? ObjectId.None)
			.Where(id => !id.IsNone).Distinct().OrderBy(id => id.Value).ToArray();
		foreach (ObjectId filterId in filterIds)
			if (!source.Document.TryGet(filterId, out SongObject? target)
				|| target is not FilterDefinition)
				throw new InvalidOperationException(
					$"Synth import requires Filter {filterId.Value}.");

		ObjectId[] envelopeIds =
			selected
				.SelectMany(synth =>
					synth.Graph.Nodes
						.OfType<FmEnvelopeNode>())
				.Select(node => node.EnvelopeId)
				.Where(id => !id.IsNone)
				.Distinct()
				.OrderBy(id => id.Value)
				.ToArray();

		Dictionary<ObjectId, EnvelopeDefinition> sourceEnvelopes = [];
		foreach (ObjectId envelopeId in envelopeIds)
		{
			if (!source.Document.TryGet(
				envelopeId,
				out SongObject? songObject)
				|| songObject is not EnvelopeDefinition envelope)
			{
				throw new InvalidOperationException(
					$"Synth import requires envelope object {envelopeId.Value}, but that envelope is missing from the source song.");
			}

			if (envelope is not NodeEnvelopeDefinition
				&& envelope is not ScriptEnvelopeDefinition)
			{
				throw new NotSupportedException(
					$"Synth import does not support source envelope type {envelope.GetType().Name} for object {envelopeId.Value}.");
			}

			sourceEnvelopes.Add(envelopeId, envelope);
		}

		foreach (FmSynthDefinition synth in selected)
		{
			if (!source.Document.TryGet(
				synth.Id,
				out SongObject? stored)
				|| !ReferenceEquals(
					stored,
					synth))
			{
				throw new InvalidOperationException(
					$"Synth object {synth.Id.Value} is not part of the selected source song.");
			}

			foreach (FmSynthNode node in synth.Graph.Nodes)
			{
				if (node is not FmConstantNode
					&& node is not FmNoiseNode
					&& node is not FmOscillatorNode
					&& node is not FmMultiNode
					&& node is not FmEnvelopeNode
					&& node is not FmFilterNode
					&& node is not FmOperatorNode)
				{
					throw new NotSupportedException(
						$"Synth import does not support node type {node.GetType().Name}.");
				}
			}
		}

		IReadOnlyDictionary<ObjectId, ObjectId> filterIdMap =
			FilterDocumentImport.ImportFromSong(workspace,
				new SongFilterImportSource(source.Path, source.Document,
					source.Document.Objects.Values.OfType<FilterDefinition>().ToArray()),
				filterIds);
		Dictionary<ObjectId, ObjectId> envelopeIdMap = [];
		foreach (ObjectId sourceId in envelopeIds)
		{
			envelopeIdMap.Add(
				sourceId,
				workspace.Document.AllocateObjectId());
		}

		Dictionary<ObjectId, ObjectId> synthIdMap = [];
		foreach (FmSynthDefinition synth in selected)
		{
			synthIdMap.Add(
				synth.Id,
				workspace.Document.AllocateObjectId());
		}

		EnvelopeDefinition[] importedEnvelopes =
			envelopeIds
				.Select(sourceId =>
					CloneEnvelope(
						sourceEnvelopes[sourceId],
						envelopeIdMap[sourceId]))
				.ToArray();
		FmSynthDefinition[] importedSynths =
			selected
				.Select(synth =>
					CloneSynth(
						synth,
						synthIdMap[synth.Id],
						envelopeIdMap, filterIdMap, workspace.Document))
				.ToArray();

		foreach (EnvelopeDefinition envelope in importedEnvelopes)
		{
			workspace.Document.Add(
				envelope,
				affectsAudio: true);
		}
		foreach (FmSynthDefinition synth in importedSynths)
		{
			workspace.Document.Add(
				synth,
				affectsAudio: true);
		}

		return importedSynths;
	}

	public static int AddConstantNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		double value,
		double x,
		double y)
	{
		int id = NextNodeId(
			ValidateSynth(
				workspace,
				synth));
		AddNode(
			workspace,
			synth,
			new FmConstantNode(
				id,
				value),
			x,
			y);
		return id;
	}

	public static int AddNoiseNode(
		DocumentWorkspace workspace, FmSynthDefinition synth,
		double x, double y)
	{
		int id = NextNodeId(ValidateSynth(workspace, synth));
		AddNode(workspace, synth, new FmNoiseNode(id), x, y);
		return id;
	}

	public static int AddOscillatorNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		FmOscillatorWaveform waveform,
		double frequencyHz,
		double x,
		double y,
		double minimum = -1.0,
		double maximum = 1.0,
		int? multiplierNodeId = null,
		bool exponentialMultiplier = false,
		bool constant = false,
		double curvature = 0.0)
	{
		int id = NextNodeId(
			ValidateSynth(
				workspace,
				synth));
		AddNode(
			workspace,
			synth,
			new FmOscillatorNode(
				id,
				waveform,
				frequencyHz,
				minimum,
				maximum,
				multiplierNodeId,
				exponentialMultiplier,
				constant,
				curvature),
			x,
			y);
		return id;
	}

	/// <summary>Creates an unassigned Sample/Instrument/Synth source with
	/// neutral C4 as its musical reference pitch.</summary>
	public static int AddSoundSourceNode(
		DocumentWorkspace workspace, FmSynthDefinition synth,
		double x, double y,
		ObjectId sourceId = default,
		double frequencyHz = 440.0 * 0.5946035575013605,
		bool constant = false)
	{
		int id = NextNodeId(ValidateSynth(workspace, synth));
		ValidateSoundSource(workspace.Document, sourceId);
		AddNode(workspace, synth,
			new FmSoundSourceNode(id, sourceId, frequencyHz,
				constant: constant), x, y);
		return id;
	}

	private static void ValidateSoundSource(SongDocument document,
		ObjectId id)
	{
		if (id.IsNone)
			return;
		if (!document.TryGet(id, out SongObject? obj)
			|| obj is not (Heresy.Core.Samples.SampleDefinition
				or Heresy.Core.Instruments.InstrumentDefinition
				or Heresy.Core.Instruments.ScriptInstrumentDefinition
				or FmSynthDefinition))
			throw new InvalidOperationException(
				$"Source object #{id.Value} is missing or is not a Sample, Instrument or Synth.");
	}

	public static int AddEnvelopeNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		ObjectId envelopeId,
		double x,
		double y)
	{
		ValidateSynth(
			workspace,
			synth);
		ValidateEnvelope(
			workspace.Document,
			envelopeId);
		int id =
			NextNodeId(
				synth.Graph);
		AddNode(
			workspace,
			synth,
			new FmEnvelopeNode(
				id,
				envelopeId),
			x,
			y);
		return id;
	}

	public static int AddMultiNode(
		DocumentWorkspace workspace, FmSynthDefinition synth,
		double x, double y)
	{
		int id = NextNodeId(ValidateSynth(workspace, synth));
		AddNode(workspace, synth, new FmMultiNode(id), x, y);
		return id;
	}

	/// <summary>Persist a per-Filter-node editor preference, without
	/// changing playback state or publishing an audio revision.</summary>
	public static bool SetFilterBatchChanges(
		DocumentWorkspace workspace, FmSynthDefinition synth,
		int nodeId, bool enabled)
	{
		ValidateSynth(workspace, synth);
		if (RequireNode(synth, nodeId) is not FmFilterNode)
			throw new InvalidOperationException(
				"Only Filter nodes have a Batch changes mode.");
		bool changed = enabled
			? synth.FilterBatchChangesNodeIds.Add(nodeId)
			: synth.FilterBatchChangesNodeIds.Remove(nodeId);
		if (changed)
			workspace.Document.MarkChanged(affectsAudio: false);
		return changed;
	}

	public static int AddFilterNode(
		DocumentWorkspace workspace, FmSynthDefinition synth,
		double x, double y)
	{
		int id = NextNodeId(ValidateSynth(workspace, synth));
		AddNode(workspace, synth, new FmFilterNode(id), x, y);
		return id;
	}

	public static void SetFilterConfiguration(
		DocumentWorkspace workspace, FmSynthDefinition synth,
		int nodeId, FilterInstance? configuration)
	{
		FmFilterNode current = RequireNode(synth, nodeId) as FmFilterNode
			?? throw new InvalidOperationException("FM node is not a Filter.");
		FilterInstance? previous = current.Configuration;
		if (configuration is not null)
			ValidateFilter(workspace.Document, configuration);
		// A new definition is a new selection, not a reuse of the old
		// definition's parameter bindings (even when stage IDs coincide).
		FmFilterNode next = new(nodeId, current.AudioInputNodeId,
			configuration, previous?.DefinitionId == configuration?.DefinitionId
				? current.Connections : null, current.TailSeconds);
		UpdateNode(workspace, synth, next);
	}

	private static void ValidateFilter(
		SongDocument document, FilterInstance configuration)
	{
		if (!document.TryGet(configuration.DefinitionId, out SongObject? found)
			|| !ReferenceEquals(found, configuration.Definition))
			throw new InvalidOperationException(
				$"Filter {configuration.DefinitionId.Value} is not the live "
				+ "shared definition in this document.");
	}

	public static int AddOperatorNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		FmOperatorKind operation,
		IEnumerable<int> inputNodeIds,
		double x,
		double y)
	{
		ArgumentNullException.ThrowIfNull(inputNodeIds);
		int id =
			NextNodeId(
				ValidateSynth(
					workspace,
					synth));
		AddNode(
			workspace,
			synth,
			new FmOperatorNode(
				id,
				operation,
				inputNodeIds),
			x,
			y);
		return id;
	}

	/// <summary>
	/// Connect an output to an oscillator multiplier or an ordered operator
	/// input. Existing slots are replaced; the slot after an operator's
	/// final input appends a new one. Invalid or cyclic graphs never commit.
	/// </summary>
	public static void ConnectNodes(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int sourceNodeId,
		int targetNodeId,
		int targetInputIndex)
	{
		ValidateSynth(workspace, synth);
		RequireNode(synth, sourceNodeId);
		FmSynthNode target = RequireNode(synth, targetNodeId);
		if (sourceNodeId == targetNodeId)
		{
			throw new InvalidOperationException(
				"An FM node cannot connect to itself.");
		}

		FmSynthNode replacement;
		switch (target)
		{
			case FmOscillatorNode oscillator
				when targetInputIndex == 0:
				if (oscillator.MultiplierNodeId == sourceNodeId)
					return;
				replacement =
					new FmOscillatorNode(
						oscillator.Id,
						oscillator.Waveform,
						oscillator.FrequencyHz,
						oscillator.Minimum,
						oscillator.Maximum,
						sourceNodeId,
						oscillator.ExponentialMultiplier,
						oscillator.Constant,
						oscillator.Curvature);
				break;

			case FmMultiNode multi when targetInputIndex == 0:
				if (multi.InputNodeId == sourceNodeId)
					return;
				replacement = multi.WithInput(sourceNodeId);
				break;

			case FmSoundSourceNode sourceNode
				when targetInputIndex == 0:
				if (sourceNode.MultiplierNodeId == sourceNodeId)
					return;
				replacement = new FmSoundSourceNode(
					sourceNode.Id, sourceNode.SourceId,
					sourceNode.FrequencyHz, sourceNodeId,
					sourceNode.ExponentialMultiplier, sourceNode.Constant);
				break;

			case FmFilterNode filter
				when targetInputIndex >= 0
					&& targetInputIndex < filter.GetPorts().Count:
				FmFilterInputPort port = filter.GetPorts()[targetInputIndex];
				if (port.SourceNodeId == sourceNodeId)
					return;
				replacement = filter.WithParameterConnection(port, sourceNodeId);
				break;

			case FmOperatorNode operation
				when targetInputIndex >= 0
					&& targetInputIndex <= operation.InputNodeIds.Count:
				int[] inputs = operation.InputNodeIds.ToArray();
				if (targetInputIndex == inputs.Length)
				{
					inputs = [.. inputs, sourceNodeId];
				}
				else
				{
					if (inputs[targetInputIndex] == sourceNodeId)
						return;
					inputs[targetInputIndex] = sourceNodeId;
				}
				replacement =
					new FmOperatorNode(
						operation.Id,
						operation.Operation,
						inputs);
				break;

			default:
				throw new InvalidOperationException(
					$"FM node {targetNodeId} has no input slot {targetInputIndex}.");
		}

		UpdateNode(workspace, synth, replacement);
	}

	/// <summary>
	/// Disconnect one exact semantic input edge. Repeated Operator sources
	/// are distinct slots; removing one operand shifts later slots and
	/// their routing hints without removing any other matching source.
	/// </summary>
	public static void DisconnectConnection(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int sourceNodeId,
		int targetNodeId,
		int targetInputIndex)
	{
		ValidateSynth(workspace, synth);
		FmSynthNode target = RequireNode(synth, targetNodeId);
		if (!ConnectionExists(
			synth.Graph, sourceNodeId, targetNodeId, targetInputIndex))
			throw new InvalidOperationException(
				"The selected FM connection is no longer present.");

		FmSynthNode replacement = target switch
		{
			FmOscillatorNode oscillator when targetInputIndex == 0 =>
				new FmOscillatorNode(oscillator.Id, oscillator.Waveform,
					oscillator.FrequencyHz, oscillator.Minimum, oscillator.Maximum,
					null, oscillator.ExponentialMultiplier, oscillator.Constant,
					oscillator.Curvature),
			FmSoundSourceNode source when targetInputIndex == 0 =>
				new FmSoundSourceNode(source.Id, source.SourceId,
					source.FrequencyHz, null, source.ExponentialMultiplier,
					source.Constant),
			FmMultiNode multi when targetInputIndex == 0 =>
				multi.WithInput(null),
			FmFilterNode filter when targetInputIndex >= 0
				&& targetInputIndex < filter.GetPorts().Count =>
				filter.WithParameterConnection(
					filter.GetPorts()[targetInputIndex], null),
			FmOperatorNode operation when targetInputIndex >= 0
				&& targetInputIndex < operation.InputNodeIds.Count =>
				RemoveOperatorInputAt(operation, targetInputIndex),
			_ => throw new InvalidOperationException(
				$"FM node {targetNodeId} has no removable input slot {targetInputIndex}."),
		};

		FmSynthGraph oldGraph = synth.Graph;
		FmSynthGraph graph = new(
			oldGraph.Nodes.Select(node =>
				node.Id == targetNodeId ? replacement : node),
			oldGraph.OutputNodeId);
		FmSoundSourceReferences.Validate(workspace.Document, synth.Id, graph);

		List<FmSynthConnectionRoutingHint> hints = [];
		foreach (FmSynthConnectionRoutingHint hint in synth.ConnectionRoutingHints)
		{
			if (hint.SourceNodeId == sourceNodeId
				&& hint.TargetNodeId == targetNodeId
				&& hint.TargetInputIndex == targetInputIndex)
				continue;

			int newIndex = hint.TargetInputIndex;
			if (target is FmOperatorNode
				&& hint.TargetNodeId == targetNodeId
				&& newIndex > targetInputIndex)
				newIndex--;

			if (!ConnectionExists(
				graph, hint.SourceNodeId, hint.TargetNodeId, newIndex))
				continue;
			hints.Add(new FmSynthConnectionRoutingHint(
				hint.SourceNodeId, hint.TargetNodeId,
				newIndex, hint.RoutePoints));
		}

		synth.Graph = graph;
		synth.ConnectionRoutingHints.Clear();
		synth.ConnectionRoutingHints.AddRange(hints);
		workspace.Document.MarkChanged(affectsAudio: true);
	}

	private static FmSynthNode RemoveOperatorInputAt(
		FmOperatorNode operation, int inputIndex)
	{
		int[] remaining = operation.InputNodeIds.Where(
			(_, index) => index != inputIndex).ToArray();
		// An empty Operator is not a valid FM node. Preserve its node ID
		// and any downstream references as a silent Constant, as RemoveNode
		// already does when deleting an Operator's final source.
		return remaining.Length == 0
			? new FmConstantNode(operation.Id, 0.0)
			: new FmOperatorNode(operation.Id, operation.Operation, remaining);
	}

	public static void UpdateNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		FmSynthNode replacement)
	{
		ArgumentNullException.ThrowIfNull(replacement);
		ValidateSynth(
			workspace,
			synth);
		if (!synth.Graph.Nodes.Any(
			node => node.Id == replacement.Id))
		{
			throw new InvalidOperationException(
				$"FM node {replacement.Id} does not exist.");
		}

		if (replacement is FmSoundSourceNode soundSource)
			ValidateSoundSource(workspace.Document, soundSource.SourceId);
		if (replacement is FmEnvelopeNode envelope)
		{
			ValidateEnvelope(
				workspace.Document,
				envelope.EnvelopeId);
		}
		if (replacement is FmFilterNode filter
			&& filter.Configuration is FilterInstance config)
			ValidateFilter(workspace.Document, config);

		FmSynthNode[] nodes =
			synth.Graph.Nodes
				.Select(node =>
					node.Id == replacement.Id
						? replacement
						: node)
				.ToArray();
		ReplaceGraph(
			workspace,
			synth,
			nodes,
			synth.Graph.OutputNodeId);
	}

	/// <summary>Permute an Operator's input occurrences in one document edit.
	/// Routing hints follow their original slot, even for duplicate sources.
	/// The permutation is validated before any mutation.</summary>
	public static bool ReorderOperatorInputs(
		DocumentWorkspace workspace, FmSynthDefinition synth, int nodeId,
		IReadOnlyList<int> oldIndicesInNewOrder)
	{
		ArgumentNullException.ThrowIfNull(oldIndicesInNewOrder);
		FmSynthGraph original = ValidateSynth(workspace, synth);
		if (RequireNode(synth, nodeId) is not FmOperatorNode operation)
			throw new InvalidOperationException("Only Operator inputs can be reordered.");

		int count = operation.InputNodeIds.Count;
		int[] newIndexByOld = new int[count];
		Array.Fill(newIndexByOld, -1);
		if (oldIndicesInNewOrder.Count != count)
			throw new ArgumentException("The input permutation must include every occurrence.",
				nameof(oldIndicesInNewOrder));
		int[] inputs = new int[count];
		bool changed = false;
		for (int i = 0; i < count; i++)
		{
			int oldIndex = oldIndicesInNewOrder[i];
			if ((uint)oldIndex >= (uint)count || newIndexByOld[oldIndex] >= 0)
				throw new ArgumentException("The input permutation must include each slot exactly once.",
					nameof(oldIndicesInNewOrder));
			newIndexByOld[oldIndex] = i;
			inputs[i] = operation.InputNodeIds[oldIndex];
			changed |= i != oldIndex;
		}
		if (!changed) return false;

		bool audioChanged = !operation.InputNodeIds.SequenceEqual(inputs);
		FmSynthGraph graph = audioChanged
			? new FmSynthGraph(original.Nodes.Select(node => node.Id == nodeId
				? new FmOperatorNode(nodeId, operation.Operation, inputs) : node),
				original.OutputNodeId)
			: original;
		FmSoundSourceReferences.Validate(workspace.Document, synth.Id, graph);
		var hints = synth.ConnectionRoutingHints.Select(hint =>
			hint.TargetNodeId == nodeId
			&& ConnectionExists(original, hint.SourceNodeId, nodeId, hint.TargetInputIndex)
				? new FmSynthConnectionRoutingHint(hint.SourceNodeId, nodeId,
					newIndexByOld[hint.TargetInputIndex], hint.RoutePoints)
				: hint).Where(hint => ConnectionExists(graph, hint.SourceNodeId,
					hint.TargetNodeId, hint.TargetInputIndex)).ToArray();
		if (!audioChanged && synth.ConnectionRoutingHints.Count == hints.Length
			&& synth.ConnectionRoutingHints.Zip(hints, Equivalent).All(equal => equal))
			return false;

		synth.Graph = graph;
		synth.ConnectionRoutingHints.Clear();
		synth.ConnectionRoutingHints.AddRange(hints);
		workspace.Document.MarkChanged(affectsAudio: audioChanged);
		return true;
	}

	public static void SetOutputNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int nodeId)
	{
		ValidateSynth(
			workspace,
			synth);
		RequireNode(
			synth,
			nodeId);
		if (synth.Graph.OutputNodeId == nodeId)
			return;

		ReplaceGraph(
			workspace,
			synth,
			synth.Graph.Nodes,
			nodeId);
	}

	public static void RemoveNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int nodeId)
	{
		ValidateSynth(
			workspace,
			synth);
		RequireNode(
			synth,
			nodeId);

		if (synth.Graph.OutputNodeId == nodeId)
		{
			throw new InvalidOperationException(
				"The FM graph output node cannot be removed. Select another output first.");
		}

		// Construct and validate the entire graph before mutating the
		// document. Detaching a source clears oscillator modulation and
		// removes ALL matching operator operands, including duplicates.
		// Operators cannot have zero inputs: preserve their node identity
		// and downstream edges as a silent constant when emptied.
		FmSynthGraph original = synth.Graph;
		FmSynthNode[] nodes =
			original.Nodes
				.Where(node => node.Id != nodeId)
				.Select(node => DisconnectInput(node, nodeId))
				.ToArray();
		FmSynthGraph replacement =
			new(nodes, original.OutputNodeId);
		FmSoundSourceReferences.Validate(workspace.Document, synth.Id, replacement);

		// Surviving operator inputs shift left when earlier operands are
		// removed. Re-index their waypoint hints to follow the original
		// connection, not whichever connection now occupies its old slot.
		List<FmSynthConnectionRoutingHint> hints = [];
		foreach (FmSynthConnectionRoutingHint hint in synth.ConnectionRoutingHints)
		{
			if (hint.SourceNodeId == nodeId
				|| hint.TargetNodeId == nodeId)
			{
				continue;
			}

			FmSynthNode oldTarget =
				original.Nodes.First(node => node.Id == hint.TargetNodeId);
			int newIndex = hint.TargetInputIndex;
			if (oldTarget is FmOperatorNode operation)
			{
				newIndex -= operation.InputNodeIds
					.Take(hint.TargetInputIndex)
					.Count(input => input == nodeId);
			}
			if (!ConnectionExists(
				replacement,
				hint.SourceNodeId,
				hint.TargetNodeId,
				newIndex))
			{
				continue;
			}
			hints.Add(
				new FmSynthConnectionRoutingHint(
					hint.SourceNodeId,
					hint.TargetNodeId,
					newIndex,
					hint.RoutePoints));
		}

		synth.Graph = replacement;
		// Avoid assigning the removed Filter's preference to a later node
		// that happens to reuse its ID.
		synth.FilterBatchChangesNodeIds.Remove(nodeId);
		synth.NodePositions.RemoveAll(
			position => position.NodeId == nodeId);
		synth.ConnectionRoutingHints.Clear();
		synth.ConnectionRoutingHints.AddRange(hints);
		workspace.Document.MarkChanged(
			affectsAudio: true);
	}

	private static FmSynthNode DisconnectInput(
		FmSynthNode node,
		int removedNodeId)
	{
		if (!node.InputNodeIds.Contains(removedNodeId)
			&& (node is not FmFilterNode filterCandidate
				|| !filterCandidate.Connections.Any(c => c.SourceNodeId == removedNodeId)))
			return node;

		return node switch
		{
			FmOscillatorNode oscillator =>
				new FmOscillatorNode(
					oscillator.Id,
					oscillator.Waveform,
					oscillator.FrequencyHz,
					oscillator.Minimum,
					oscillator.Maximum,
					multiplierNodeId: null,
					exponentialMultiplier: oscillator.ExponentialMultiplier,
					constant: oscillator.Constant,
					curvature: oscillator.Curvature),

			FmMultiNode multi => multi.WithInput(null),

			FmSoundSourceNode source =>
				new FmSoundSourceNode(source.Id, source.SourceId,
					source.FrequencyHz, multiplierNodeId: null,
					exponentialMultiplier: source.ExponentialMultiplier,
					constant: source.Constant),

			FmOperatorNode operation =>
				RemoveOperatorInputs(operation, removedNodeId),

			FmFilterNode filter =>
				new FmFilterNode(filter.Id,
					filter.AudioInputNodeId == removedNodeId
						? null : filter.AudioInputNodeId,
					filter.Configuration,
					filter.Connections.Where(c => c.SourceNodeId != removedNodeId),
					filter.TailSeconds),

			_ => throw new NotSupportedException(
				$"Cannot disconnect a source from FM node type {node.GetType().Name}."),
		};
	}

	private static FmSynthNode RemoveOperatorInputs(
		FmOperatorNode operation,
		int removedNodeId)
	{
		int[] remaining = operation.InputNodeIds
			.Where(id => id != removedNodeId)
			.ToArray();

		return remaining.Length == 0
			? new FmConstantNode(operation.Id, 0.0)
			: new FmOperatorNode(
				operation.Id,
				operation.Operation,
				remaining);
	}

	public static void MoveNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int nodeId,
		double x,
		double y)
	{
		ValidateSynth(
			workspace,
			synth);
		RequireNode(
			synth,
			nodeId);
		FmSynthNodePosition position =
			new(
				nodeId,
				x,
				y);
		int index =
			synth.NodePositions.FindIndex(
				candidate =>
					candidate.NodeId == nodeId);
		if (index >= 0)
		{
			if (synth.NodePositions[index] == position)
				return;
			synth.NodePositions[index] = position;
		}
		else
		{
			synth.NodePositions.Add(position);
		}

		workspace.Document.MarkChanged(
			affectsAudio: false);
	}

	public static void SetRoutingHint(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int sourceNodeId,
		int targetNodeId,
		int targetInputIndex,
		IEnumerable<FmSynthRoutePoint> routePoints)
	{
		ArgumentNullException.ThrowIfNull(routePoints);
		ValidateSynth(
			workspace,
			synth);
		if (!ConnectionExists(
			synth.Graph,
			sourceNodeId,
			targetNodeId,
			targetInputIndex))
		{
			throw new InvalidOperationException(
				"The routing hint must refer to an existing FM graph connection.");
		}

		FmSynthConnectionRoutingHint replacement =
			new(
				sourceNodeId,
				targetNodeId,
				targetInputIndex,
				routePoints);
		int index =
			synth.ConnectionRoutingHints.FindIndex(
				hint =>
					hint.TargetNodeId == targetNodeId
						&& hint.TargetInputIndex == targetInputIndex);
		if (index >= 0)
		{
			if (Equivalent(
				synth.ConnectionRoutingHints[index],
				replacement))
			{
				return;
			}
			synth.ConnectionRoutingHints[index] = replacement;
		}
		else
		{
			synth.ConnectionRoutingHints.Add(replacement);
		}

		workspace.Document.MarkChanged(
			affectsAudio: false);
	}

	public static void ClearRoutingHint(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		int targetNodeId,
		int targetInputIndex)
	{
		ValidateSynth(
			workspace,
			synth);
		int removed =
			synth.ConnectionRoutingHints.RemoveAll(
				hint =>
					hint.TargetNodeId == targetNodeId
						&& hint.TargetInputIndex == targetInputIndex);
		if (removed != 0)
		{
			workspace.Document.MarkChanged(
				affectsAudio: false);
		}
	}

	internal static EnvelopeDefinition CloneEnvelope(
		EnvelopeDefinition source, ObjectId targetId)
	{
		switch (source)
		{
			case NodeEnvelopeDefinition nodes:
				NodeEnvelopeDefinition clone = new(targetId, nodes.Name);
				clone.ReplaceCurve(nodes.Nodes, nodes.SustainStartIndex,
					nodes.SustainEndIndex, nodes.SustainLoopMode);
				clone.SetDisplayRange(nodes.Vmin, nodes.Vmax);
				return clone;
			case ScriptEnvelopeDefinition script:
				return new ScriptEnvelopeDefinition(targetId, script.Name)
				{
					Source = script.Source,
					ReleaseDuration = script.ReleaseDuration,
				};
			default:
				throw new NotSupportedException(
					$"Cannot import envelope type {source.GetType().Name}.");
		}
	}

	internal static FmSynthDefinition CloneSynth(
		FmSynthDefinition source,
		ObjectId targetId,
		IReadOnlyDictionary<ObjectId, ObjectId> envelopeIdMap,
		IReadOnlyDictionary<ObjectId, ObjectId> filterIdMap,
		SongDocument targetDocument,
		IReadOnlyDictionary<ObjectId, ObjectId>? sourceIdMap = null)
	{
		FmSynthNode[] nodes =
			source.Graph.Nodes
				.Select(node =>
					CloneNode(
						node,
						envelopeIdMap, filterIdMap, targetDocument, sourceIdMap))
				.ToArray();
		FmSynthDefinition result =
			new(
				targetId,
				source.Name,
				new FmSynthGraph(
					nodes,
					source.Graph.OutputNodeId));

		result.CopySourceColourFrom(source);
		result.NodePositions.AddRange(
			source.NodePositions);
		// Node IDs are retained when a Synth is imported, so carry its
		// persisted per-Filter inspector settings as with other editor layout.
		result.FilterBatchChangesNodeIds.UnionWith(
			source.FilterBatchChangesNodeIds);
		foreach (FmSynthConnectionRoutingHint hint in
			source.ConnectionRoutingHints)
		{
			result.ConnectionRoutingHints.Add(
				new FmSynthConnectionRoutingHint(
					hint.SourceNodeId,
					hint.TargetNodeId,
					hint.TargetInputIndex,
					hint.RoutePoints));
		}
		return result;
	}

	private static FmSynthNode CloneNode(
		FmSynthNode node,
		IReadOnlyDictionary<ObjectId, ObjectId> envelopeIdMap,
		IReadOnlyDictionary<ObjectId, ObjectId> filterIdMap,
		SongDocument targetDocument,
		IReadOnlyDictionary<ObjectId, ObjectId>? sourceIdMap)
		=> node switch
		{
			FmNoiseNode noise => new FmNoiseNode(
				noise.Id, noise.Minimum, noise.Maximum),
			FmConstantNode constant =>
				new FmConstantNode(
					constant.Id,
					constant.Value),
			FmOscillatorNode oscillator =>
				new FmOscillatorNode(
					oscillator.Id,
					oscillator.Waveform,
					oscillator.FrequencyHz,
					oscillator.Minimum,
					oscillator.Maximum,
					oscillator.MultiplierNodeId,
					oscillator.ExponentialMultiplier,
					oscillator.Constant,
					oscillator.Curvature),
			FmMultiNode multi => new FmMultiNode(multi.Id, multi.InputNodeId,
				multi.Distribution, multi.Detune, multi.VoiceCount,
				multi.HarmonicComponents, multi.ChordComponents,
				multi.RandomizePhase, multi.GainCompensation, multi.CycleLength),
			FmSoundSourceNode source =>
				new FmSoundSourceNode(source.Id,
					source.SourceId.IsNone ? ObjectId.None
						: (sourceIdMap ?? throw new InvalidOperationException(
							"Synth source nodes require dependency-remapped import."))[source.SourceId],
					source.FrequencyHz, source.MultiplierNodeId,
					source.ExponentialMultiplier, source.Constant),
			FmEnvelopeNode envelope =>
				new FmEnvelopeNode(
					envelope.Id,
					envelope.EnvelopeId.IsNone
						? ObjectId.None
						: envelopeIdMap[envelope.EnvelopeId]),
			FmOperatorNode operation =>
				new FmOperatorNode(
					operation.Id,
					operation.Operation,
					operation.InputNodeIds),
			FmFilterNode filter =>
				new FmFilterNode(filter.Id, filter.AudioInputNodeId,
					filter.Configuration is FilterInstance instance
						? SongDocumentJson.DeserializeFilterInstance(
							SongDocumentJson.SerializeFilterInstance(instance),
							targetDocument, filterIdMap) : null,
					filter.Connections, filter.TailSeconds),
			_ => throw new NotSupportedException(
				$"Synth import does not support node type {node.GetType().Name}."),
		};

	private static void AddNode(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		FmSynthNode node,
		double x,
		double y)
	{
		FmSynthNodePosition position =
			new(
				node.Id,
				x,
				y);
		FmSynthNode[] nodes =
			synth.Graph.Nodes
				.Concat([node])
				.ToArray();
		FmSynthGraph replacement =
			new(
				nodes,
				synth.Graph.OutputNodeId);
		FmSoundSourceReferences.Validate(workspace.Document, synth.Id, replacement);

		synth.Graph = replacement;
		synth.NodePositions.Add(position);
		PruneRoutingHints(synth);
		workspace.Document.MarkChanged(
			affectsAudio: true);
	}

	private static void ReplaceGraph(
		DocumentWorkspace workspace,
		FmSynthDefinition synth,
		IEnumerable<FmSynthNode> nodes,
		int outputNodeId)
	{
		FmSynthGraph replacement =
			new(
				nodes,
				outputNodeId);
		FmSoundSourceReferences.Validate(workspace.Document, synth.Id, replacement);
		synth.Graph = replacement;
		PruneRoutingHints(synth);
		workspace.Document.MarkChanged(
			affectsAudio: true);
	}

	private static FmSynthGraph ValidateSynth(
		DocumentWorkspace workspace,
		FmSynthDefinition synth)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentNullException.ThrowIfNull(synth);
		if (!workspace.Document.TryGet(
			synth.Id,
			out SongObject? stored)
			|| !ReferenceEquals(
				stored,
				synth))
		{
			throw new InvalidOperationException(
				"The synth is not part of the active song document.");
		}
		return synth.Graph;
	}

	private static void ValidateEnvelope(
		SongDocument document,
		ObjectId envelopeId)
	{
		if (envelopeId.IsNone)
			return;

		if (!document.TryGet(
				envelopeId,
				out SongObject? songObject)
			|| songObject is not EnvelopeDefinition)
		{
			throw new InvalidOperationException(
				$"Object {envelopeId.Value} is not a live envelope in the active song.");
		}
	}

	private static FmSynthNode RequireNode(
		FmSynthDefinition synth,
		int nodeId)
		=> synth.Graph.Nodes.FirstOrDefault(
			node => node.Id == nodeId)
			?? throw new InvalidOperationException(
				$"FM node {nodeId} does not exist.");

	private static int NextNodeId(
		FmSynthGraph graph)
	{
		int maximum =
			graph.Nodes.Max(
				node => node.Id);
		if (maximum == int.MaxValue)
		{
			throw new InvalidOperationException(
				"The FM graph has exhausted its node ID space.");
		}
		return maximum + 1;
	}

	private static void PruneRoutingHints(
		FmSynthDefinition synth)
	{
		synth.ConnectionRoutingHints.RemoveAll(
			hint =>
				!ConnectionExists(
					synth.Graph,
					hint.SourceNodeId,
					hint.TargetNodeId,
					hint.TargetInputIndex));
	}

	internal static bool ConnectionExists(
		FmSynthGraph graph,
		int sourceNodeId,
		int targetNodeId,
		int targetInputIndex)
	{
		FmSynthNode? target =
			graph.Nodes.FirstOrDefault(
				node =>
					node.Id == targetNodeId);
		if (target is FmFilterNode filter)
			return filter.GetPorts().Any(port => port.Index == targetInputIndex
				&& port.SourceNodeId == sourceNodeId);
		return target is not null
			&& targetInputIndex >= 0
			&& targetInputIndex < target.InputNodeIds.Count
			&& target.InputNodeIds[targetInputIndex] == sourceNodeId;
	}

	private static bool Equivalent(
		FmSynthConnectionRoutingHint left,
		FmSynthConnectionRoutingHint right)
		=> left.SourceNodeId == right.SourceNodeId
			&& left.TargetNodeId == right.TargetNodeId
			&& left.TargetInputIndex == right.TargetInputIndex
			&& left.RoutePoints.SequenceEqual(
				right.RoutePoints);
}
