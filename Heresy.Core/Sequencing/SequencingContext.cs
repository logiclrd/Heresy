using System;
using System.Collections.Generic;

using Heresy.Core.Diagnostics;
using Heresy.Core.Timing;

namespace Heresy.Core.Sequencing;

/// <summary>One logical channel whose live overall-volume automation
/// contributes to a flattened descendant's amplitude.</summary>
public readonly record struct ParentVolumeChannel(long Owner, int Host);

/// <summary>
/// Per-invocation sequencing context. Flattened children share only the
/// global tempo/speed clock with their parent: their logical Source and
/// tracker-effect channel memory belongs to the child invocation, even
/// though its note events are mapped onto physical playback host channels.
/// Sequence order Patterns reuse this context and therefore retain memory.
/// Private mixdown children also have independent channel memory and state.
/// </summary>
public sealed class SequencingContext
{
	public const ulong DefaultRootRandomSeed = 0x484552455359UL; // "HERESY"

	public SequencingContext(
		SequencingState? state = null,
		DeterministicRandom? random = null,
		double pitchMultiplier = 1.0,
		double playbackSpeedMultiplier = 1.0,
		int physicalChannelBase = 0,
		SequencingChannelStateMap? channelStates = null,
		TrackerMidiMacroConfiguration? trackerMidiMacros = null,
		SequencingDiagnosticLog? diagnostics = null,
		double gainMultiplier = 1.0,
		bool useLocalChannelMemory = false,
		long physicalPlaybackOwner = 0,
		IReadOnlyList<ParentVolumeChannel>? parentOverallChannels = null,
		ScopedSequencingChannelMemory? scopedMemory = null,
		long scopeId = 0,
		IReadOnlyList<long>? parentSourceScopes = null,
		SequencingCancellation? cancellation = null)
	{
		if (physicalChannelBase < 0)
			throw new ArgumentOutOfRangeException(nameof(physicalChannelBase));
		if (physicalPlaybackOwner < 0)
			throw new ArgumentOutOfRangeException(nameof(physicalPlaybackOwner));
		if (scopeId < 0)
			throw new ArgumentOutOfRangeException(nameof(scopeId));

		State = state ?? new SequencingState();
		Random = random ?? new DeterministicRandom(DefaultRootRandomSeed);
		PitchMultiplier = ValidateMultiplier(pitchMultiplier, nameof(pitchMultiplier));
		PlaybackSpeedMultiplier = ValidateMultiplier(playbackSpeedMultiplier, nameof(playbackSpeedMultiplier));
		GainMultiplier = ValidateGain(gainMultiplier, nameof(gainMultiplier));
		PhysicalChannelBase = physicalChannelBase;
		ScopedMemory = scopedMemory ?? new ScopedSequencingChannelMemory(channelStates);
		ScopeId = scopeId;
		ChannelStates = ScopedMemory[scopeId];
		_useLocalChannelMemory = useLocalChannelMemory || scopeId != 0;
		PhysicalPlaybackOwner = scopeId == 0 ? physicalPlaybackOwner : scopeId;
		ParentOverallChannels = parentOverallChannels ?? Array.Empty<ParentVolumeChannel>();
		ParentSourceScopes = parentSourceScopes ?? Array.Empty<long>();
		TrackerMidiMacros = trackerMidiMacros
			?? TrackerMidiMacroConfiguration.CreateImpulseTrackerDefault();
		Diagnostics = diagnostics ?? new SequencingDiagnosticLog();
		Cancellation = cancellation ?? new SequencingCancellation();
	}

	private readonly bool _useLocalChannelMemory;

	public SequencingState State { get; }
	public DeterministicRandom Random { get; }
	public SequencingChannelStateMap ChannelStates { get; }
	public ScopedSequencingChannelMemory ScopedMemory { get; }
	/// <summary>Runtime monitor ownership of this flattened invocation.</summary>
	public bool IsPerformedSource { get; set; }

	public long ScopeId { get; }
	/// <summary>Scoped renderer voice-state namespace for flattened channels.</summary>
	public long PhysicalPlaybackOwner { get; }
	/// <summary>Live overall volume of instigating channels on the path
	/// from the root to this flattened invocation.</summary>
	public IReadOnlyList<ParentVolumeChannel> ParentOverallChannels { get; }
	/// <summary>Ancestor flattening instigators, whose note volume
	/// is live for their descendants, distinct from channel overall
	/// volume and from the physical host's own note volume.</summary>
	public IReadOnlyList<long> ParentSourceScopes { get; }
	public TrackerMidiMacroConfiguration TrackerMidiMacros { get; }

	/// <summary>
	/// Bounded recoverable sequencing warnings, shared by child contexts.
	/// </summary>
	public SequencingDiagnosticLog Diagnostics { get; }

	/// <summary>Shared stop signal; never owns or mutates a cursor.</summary>
	public SequencingCancellation Cancellation { get; }

	public double PitchMultiplier { get; }
	public double PlaybackSpeedMultiplier { get; }
	/// <summary>Invoked source amplitude, independent of shared tracker volume memory.</summary>
	public double GainMultiplier { get; }

	/// <summary>
	/// Parent playback channel corresponding to local physical channel zero.
	/// </summary>
	public int PhysicalChannelBase { get; }

	/// <summary>
	/// Preparation-stage expander shared by flattened child contexts, if
	/// provided by the song compiler.
	/// </summary>
	public IFlattenedNoteSourceExpander? FlattenedSourceExpander { get; set; }

	public Func<Heresy.Core.Objects.ObjectId, bool>? IsFlattenedSource { get; set; }

	/// <summary>
	/// Data patterns normally expose their already-resolved raw note events.
	/// The song compiler enables deferred Source-column resolution so source
	/// memory is read when each row executes, including nested child changes.
	/// </summary>
	public bool ResolvePatternSourcesAtRowTime { get; set; }

	/// <summary>
	/// Absolute timeline origin while sequencers generate local-time notes.
	/// </summary>
	public TimeSpan TimelineOrigin { get; set; }

	/// <summary>Shared mailbox for future nested timing changes.</summary>
	public DeferredTempoEventQueue DeferredTempoEvents { get; private set; } = new();

	/// <summary>
	/// Nested compilers produce the child schedule but must not consume
	/// parent-time events while compiling their own future rows.
	/// </summary>
	public bool IsPreparingFlattenedChild { get; set; }


	public int MapPhysicalChannel(int localChannel)
	{
		if (localChannel < 0)
			throw new ArgumentOutOfRangeException(nameof(localChannel));

		return checked(PhysicalChannelBase + localChannel);
	}

	public ChannelTarget MapTarget(ChannelTarget target)
		=> target.Kind == ChannelTargetKind.Physical
			? ChannelTarget.Physical(MapPhysicalChannel(target.PhysicalChannel))
			: target;

	/// <summary>The local index selects independent logical state for
	/// flattened children, not a state indexed by its playback host.</summary>
	public SequencingChannelState GetPhysicalChannelState(int localChannel)
		=> ChannelStates.GetPhysical(_useLocalChannelMemory
			? CheckedLocalChannel(localChannel)
			: MapPhysicalChannel(localChannel));

	private static int CheckedLocalChannel(int channel)
		=> channel >= 0 ? channel
			: throw new ArgumentOutOfRangeException(nameof(channel));

	public SequencingContext FlattenedChild(
		double pitchMultiplier = 1.0,
		double playbackSpeedMultiplier = 1.0,
		int physicalChannelOffset = 0,
		double gainMultiplier = 1.0)
	{
		if (physicalChannelOffset < 0)
			throw new ArgumentOutOfRangeException(nameof(physicalChannelOffset));

		ParentVolumeChannel[] parents = new ParentVolumeChannel[
			ParentOverallChannels.Count + 1];
		for (int i = 0; i < ParentOverallChannels.Count; i++)
			parents[i] = ParentOverallChannels[i];
		parents[^1] = new ParentVolumeChannel(PhysicalPlaybackOwner,
			MapPhysicalChannel(physicalChannelOffset));
		long childScopeId = ScopedMemory.AllocateScope();
		long[] parentSourceScopes = new long[ParentSourceScopes.Count + 1];
		for (int i = 0; i < ParentSourceScopes.Count; i++)
			parentSourceScopes[i] = ParentSourceScopes[i];
		parentSourceScopes[^1] = childScopeId;
		try
		{
			return new SequencingContext(
			State,
			Random.CreateChild(),
			PitchMultiplier * ValidateMultiplier(pitchMultiplier, nameof(pitchMultiplier)),
			PlaybackSpeedMultiplier * ValidateMultiplier(playbackSpeedMultiplier, nameof(playbackSpeedMultiplier)),
			checked(PhysicalChannelBase + physicalChannelOffset),
			null,
			TrackerMidiMacros,
			Diagnostics,
			ValidateGain(GainMultiplier * ValidateGain(gainMultiplier, nameof(gainMultiplier)),
				nameof(gainMultiplier)),
			useLocalChannelMemory: true,
			physicalPlaybackOwner: childScopeId,
			parentOverallChannels: parents,
			scopedMemory: ScopedMemory,
			scopeId: childScopeId,
			parentSourceScopes: parentSourceScopes,
				cancellation: Cancellation)
			{
				FlattenedSourceExpander = FlattenedSourceExpander,
				IsFlattenedSource = IsFlattenedSource,
				ResolvePatternSourcesAtRowTime = ResolvePatternSourcesAtRowTime,
				TimelineOrigin = TimelineOrigin,
				DeferredTempoEvents = DeferredTempoEvents,
				IsPreparingFlattenedChild = true,
			};
		}
		catch
		{
			ScopedMemory.ForgetScope(childScopeId);
			throw;
		}
	}

	public SequencingContext MixdownChild(double pitchMultiplier = 1.0, double playbackSpeedMultiplier = 1.0)
		=> new(
			State.Clone(),
			Random.CreateChild(),
			PitchMultiplier * ValidateMultiplier(pitchMultiplier, nameof(pitchMultiplier)),
			PlaybackSpeedMultiplier * ValidateMultiplier(playbackSpeedMultiplier, nameof(playbackSpeedMultiplier)),
			physicalChannelBase: 0,
			channelStates: new SequencingChannelStateMap(),
			trackerMidiMacros: TrackerMidiMacros,
			diagnostics: Diagnostics,
			gainMultiplier: GainMultiplier, cancellation: Cancellation);

	private static double ValidateGain(double value, string paramName)
	{
		if (value < 0.0 || !double.IsFinite(value))
			throw new ArgumentOutOfRangeException(paramName);
		return value;
	}

	private static double ValidateMultiplier(double value, string paramName)
	{
		if (!(value > 0.0) || double.IsNaN(value) || double.IsInfinity(value))
			throw new ArgumentOutOfRangeException(paramName);
		return value;
	}
}
