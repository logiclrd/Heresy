using System;

using Heresy.Core.Envelopes;
using Heresy.Core.Instruments;
using Heresy.Core.Persistence;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequences;

namespace Heresy.Core.Objects;

/// <summary>
/// Isolated deep copy of a mutable authoring document captured at a specific
/// document/audio revision. The cloned document may be consumed freely by a
/// playback worker without observing later authoring edits.
/// </summary>
public sealed class SongDocumentSnapshot
{
	private SongDocumentSnapshot(
		SongDocument document,
		uint documentRevision,
		uint audioRevision, uint auditionPreparationRevision, uint manualPreparationRevision)
	{
		Document =
			document
				?? throw new ArgumentNullException(nameof(document));
		DocumentRevision = documentRevision;
		AudioRevision = audioRevision;
		AuditionPreparationRevision = auditionPreparationRevision;
		ManualPreparationRevision = manualPreparationRevision;
	}

	public SongDocument Document { get; }

	public uint DocumentRevision { get; }

	public uint AudioRevision { get; }
	public uint AuditionPreparationRevision { get; }
	public uint ManualPreparationRevision { get; }

	// Cold preparation only: the receiver may mutate its private copy, but
	// the revision's frozen base must never be exposed to those consumers.
	internal SongDocumentSnapshot CreateDetachedCopy()
		=> new(Create(Document).Document, DocumentRevision, AudioRevision,
			AuditionPreparationRevision, ManualPreparationRevision);

	public static SongDocumentSnapshot Create(
		SongDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);

		uint documentRevision = document.DocumentRevision;
		uint audioRevision = document.AudioRevision;
		uint auditionPreparationRevision = document.AuditionPreparationRevision;
		uint manualPreparationRevision = document.ManualPreparationRevision;

		string json =
			SongDocumentJson.Serialize(
				document,
				sample =>
					sample.Asset?.FullPath
						?? System.IO.Path.Combine(
							System.IO.Path.GetTempPath(),
							$"heresy-pending-{sample.Id.Value}.sample"),
				scriptReferenceAnalyzer: null,
				pruneUnreferencedTombstones: false);

		SongDocument clone =
			SongDocumentJson.Deserialize(
				json,
				storedPath => storedPath);

		foreach ((ObjectId id, SongObject sourceObject) in document.Objects)
		{
			if (!clone.TryGet(id, out SongObject? clonedObject))
				continue;

			// Share only immutable derived resources, not authored state.
			// Empty script holders are shared too, so first compilation on
			// a worker populates the corresponding authoring version.
			switch (sourceObject, clonedObject)
			{
				case (SampleDefinition sourceSample, SampleDefinition clonedSample):
					clonedSample.Asset = sourceSample.Asset;
					clonedSample.PcmData = sourceSample.PcmData;
					clonedSample.PendingAsset = sourceSample.PendingAsset;
					break;
				case (ScriptEnvelopeDefinition sourceEnvelope, ScriptEnvelopeDefinition clonedEnvelope):
					clonedEnvelope.ShareCompilationCacheFrom(sourceEnvelope);
					break;
				case (ScriptInstrumentDefinition sourceInstrument, ScriptInstrumentDefinition clonedInstrument):
					clonedInstrument.ShareCompilationCacheFrom(sourceInstrument);
					break;
				case (ScriptPatternDefinition sourcePattern, ScriptPatternDefinition clonedPattern):
					clonedPattern.ShareCompilationCacheFrom(sourcePattern);
					break;
				case (ScriptSequenceDefinition sourceSequence, ScriptSequenceDefinition clonedSequence):
					clonedSequence.ShareCompilationCacheFrom(sourceSequence);
					break;
			}
		}

		return new SongDocumentSnapshot(
			clone,
			documentRevision,
			audioRevision, auditionPreparationRevision, manualPreparationRevision);
	}
}
