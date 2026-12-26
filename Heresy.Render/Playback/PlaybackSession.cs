using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.Core.Timing;
using Heresy.Core.Filters;
using Heresy.Render.Configuration;
using Heresy.Render.Envelopes;
using Heresy.Render.Filters;
using Heresy.Render.FmSynthesis;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;
using Heresy.Render.Realtime;
using Heresy.Render.Timing;

namespace Heresy.Render.Playback;

/// <summary>
/// Sequential event-to-PCM renderer. Immutable schedules and incremental
/// live notes share the same voice and effect state. Physical channels own one current
/// voice each; displaced Continue/Off/Fade voices migrate into VirtualVoices.
/// </summary>
public sealed class PlaybackSession
{
    /// <summary>The master-only final speaker bank uses the same reusable
    /// streaming DSP engine as instrument and channel filters. Each speaker
    /// owns one *mono* chain; never share one DSP history across speakers.
    /// Legacy RC choices use an explicit compatibility stage factory so old
    /// preference files retain their precise historical response.</summary>
    private sealed class OutputSpeakerFilterBank
    {
        private readonly StreamingFilterChain?[] _speaker;
        private readonly int[] _remaining;
        private readonly int[] _tails;

        public OutputSpeakerFilterBank(RenderConfiguration configuration)
        {
            int count = configuration.OutputChannelCount;
            _speaker = new StreamingFilterChain?[count];
            _remaining = new int[count];
            _tails = new int[count];
            for (int i = 0; i < count; i++)
            {
                OutputChannelConfiguration channel = configuration.OutputChannels[i];
                if (channel.FilterType == OutputFilterType.None) continue;
                FilterInstance instance;
                IStreamingFilterStageFactory? factory = null;
                if (channel.FilterType == OutputFilterType.Chain)
                    instance = channel.Filter!;
                else
                {
                    FilterDefinition definition = new(
                        (ObjectId)(uint)(0x7F000000 + i),
                        "SpeakerLegacyRc",
                        [new FilterStageDefinition(1, "speaker", FilterKind.SpeakerLegacyRc)]);
                    instance = new FilterInstance(definition);
                    instance.SetStageParameters(1, [
                        new("CutoffHz", FilterParameterValue.FromNumber(channel.CutoffHz!.Value)),
                        new("Mode", FilterParameterValue.FromChoice(
                            channel.FilterType == OutputFilterType.LowPass
                                ? "LowPass" : "HighPass")),
                    ]);
                    factory = LegacySpeakerRcFilterStageFactory.Instance;
                }
                StreamingFilterChain chain = new(
                    new FilterChain([instance]), configuration.SampleRate, 1, factory);
                _speaker[i] = chain;
                _tails[i] = chain.PreparedTailFrames;
            }
        }

        public bool HasTail
        {
            get
            {
                foreach (int remaining in _remaining)
                    if (remaining > 0) return true;
                return false;
            }
        }

        public void Apply(Span<float> samples, int channels)
        {
            if (channels != _speaker.Length || samples.Length % channels != 0)
                throw new ArgumentException("Invalid final speaker frame layout.", nameof(samples));
            Span<float> frame = stackalloc float[1];
            for (int i = 0; i < samples.Length; i += channels)
                for (int speaker = 0; speaker < channels; speaker++)
                {
                    StreamingFilterChain? chain = _speaker[speaker];
                    if (chain is null) continue;
                    float input = samples[i + speaker];
                    frame[0] = input;
                    chain.ProcessFrame(frame);
                    samples[i + speaker] = frame[0];
                    if (input != 0f)
                        _remaining[speaker] = _tails[speaker];
                    else if (_remaining[speaker] > 0)
                        _remaining[speaker]--;
                }
        }
    }

	private sealed class ActiveTempoRamp
	{
		public required long StartFrame { get; init; }
		public required double TrackerTicks { get; init; }
		public required LinearRowPlaybackOperator Operator { get; init; }
	}
	private sealed class ActiveGlobalVolumeSlide
	{
		public required long StartFrame { get; init; }
		public required int TicksPerRow { get; init; }
		public required LinearRowPlaybackOperator Operator { get; init; }
	}

	/// <summary>Optional bounded control-side diagnostic sink. Production
	/// recursive playback wires this to SequencingDiagnosticLog.</summary>
	public Action<string>? NoteFilterCommandRejected { get; set; }

	/// <summary>Already-prepared Node/Script Envelope curve provider,
	/// installed by the production snapshot factory before PCM playback.</summary>
	public IEnvelopeCurveResolver? NoteFilterEnvelopeResolver { get; set; }

	/// <summary>Immutable Envelope-name identities captured from the same
	/// frozen song as the prepared resolver, never the editable live song.</summary>
	public FilterAssignmentEnvelopeNames? FilterAssignmentNames { get; set; }

	/// <summary>Control-side diagnostic output for invalid host-channel
	/// Filter commands. The prepared playback factory rate-limits it.</summary>
	public Action<string>? ChannelFilterCommandRejected { get; set; }

	private readonly RenderContext _context;
	private readonly OutputSpeakerFilterBank? _outputSpeakerFilters;

	// A physical host is identified by its actual output host index, never
	// its nested Pattern/Sequence playback owner. Scoped virtual channels
	// use the (owner, virtual ID) pair to avoid cross-cursor aliasing.
	private readonly OrderedArrayMap<int, ChannelOutputFilterState>
		_physicalOutputFilters = new(capacity: 8);
	private readonly OrderedArrayMap<VirtualChannelIdentity, ChannelOutputFilterState>
		_targetedVirtualOutputFilters = new(capacity: 8);
	private readonly OrderedArrayMap<(long Owner, VirtualChannelIdentity Id), ChannelOutputFilterState>
		_scopedVirtualOutputFilters = new(capacity: 8);
	// Session-owned host-bus bookkeeping. Entries are cleared after each
	// segment, but dictionary capacity is retained. The rented PCM arrays
	// belong to the segment only, never to a continuing Filter history.
	private readonly Dictionary<int, float[]> _physicalHostBuses = [];
	private readonly Dictionary<VirtualChannelIdentity, float[]> _targetedVirtualHostBuses = [];
	private readonly Dictionary<(long Owner, VirtualChannelIdentity Id), float[]> _scopedVirtualHostBuses = [];
	// Only materialized filters with a confirmed final-use barrier enter
	// this set; no tombstone is kept for unmaterialized or reclaimed IDs.
	private readonly HashSet<(long Owner, VirtualChannelIdentity Id)> _retiringVirtualFilters = [];
	// Generated identities retain scalar note memory until the scheduler's
	// final-use barrier, independently of audible channels and DSP tails.
	// Presence also distinguishes a still-referenceable identity from a
	// retired one whose old voices may need a temporary anti-click host.
	private readonly record struct VirtualChannelMemory(
		double Volume, Vector3 Position, bool Surround, ResonantFilterParameters Filter)
	{
		public static VirtualChannelMemory Capture(PlaybackChannelState channel)
			=> new(channel.NoteVolume, channel.Position, channel.Surround, channel.FilterParameters);

		public void Restore(PlaybackChannelState channel, long frame)
		{
			channel.CaptureCurrentNoteVolume(Volume);
			channel.SetPosition(frame, Position);
			channel.SetSurround(frame, Surround);
			channel.SetFilterParameters(frame, Filter);
		}
	}
	private readonly Dictionary<(long Owner, VirtualChannelIdentity Id), VirtualChannelMemory>
		_scopedVirtualMemory = [];
	internal int RetainedScopedVirtualMemoryCount => _scopedVirtualMemory.Count;
	internal int RetainedScopedVirtualChannelCount => _scopedVirtualChannels.Count;
	internal int RetainedScopedVirtualFilterCount => _scopedVirtualOutputFilters.Count;
	internal int RetiringVirtualFilterCount => _retiringVirtualFilters.Count;
	private readonly NoteSchedule _schedule;
	private readonly ISoundResolver _soundResolver;
	internal ISoundResolver SoundResolverForTesting => _soundResolver;
	private readonly TrackerTickClock _tickClock;
	private readonly OrderedArrayMap<(long Owner, int Host), PlaybackChannelState>
		_channels = new(capacity: 8);
	// A completed producer's logical playback channels are reclaimed only
	// after all its voices (including displaced NNA) and tails finish.
	private readonly HashSet<long> _retiredPhysicalScopes = [];
	// Scope-unique controllers outlive the instigating note's assignment
	// to a logical channel. Descendant voices hold direct references.
	private readonly Dictionary<long, FlattenedSourceVolume> _sourceVolumes = [];
	// Displaced logical source notes are independent of producer
	// registration and the channel's current source. Keep only live
	// producers or controllers still referenced by descendant voices.
	private readonly Dictionary<long, (long Owner, int Host, FlattenedSourceVolume Source)>
		_displacedFlattenedSources = [];
	private readonly HashSet<long> _liveDisplacedSourceScopes = [];
	public int RetainedDisplacedFlattenedSourceCount => _displacedFlattenedSources.Count;
	/// <summary>Mirrors logical Past into private recursive renderers at
	/// the same frame; ordinary Past Fade is not a new-note fade.</summary>
	public Action<long, long, NoteDisplacementAction>? FlattenedPastApplied { get; set; }
	// A bound controller may outlive its producer lookup while previously
	// started descendants continue their release tails. Only controllers with
	// completion actions are held here; never retarget via the host channel.
	private readonly Dictionary<long, FlattenedSourceVolume>
		_pendingFlattenedCompletionOwners = [];
	// The *numeric* channel Envelope belongs to its host. Only a THEN
	// action captures a specific logical note at its assignment frame.
	private readonly record struct HostCompletionKey(
		int? Physical, VirtualChannelIdentity? VirtualId, long? ScopedOwner,
		int Stage, string Parameter);
	private sealed record HostCompletionBinding(
		EnvelopePlaybackState Follower, long StartFrame,
		FilterEnvelopeCompletionAction Action,
		PlaybackVoice? Voice, FlattenedSourceVolume? Scope);
	private readonly Dictionary<HostCompletionKey, HostCompletionBinding>
		_hostCompletionActions = [];
	/// <summary>On an Envelope-triggered logical Off/Cut, the incremental
	/// owner stops future source events (including one prefetched event).
	/// Existing descendant voice tails are controlled locally.</summary>
	public Action<long, long>? FlattenedCompletionStoppedProducer { get; set; }

	private readonly OrderedArrayMap<VirtualChannelIdentity, PlaybackChannelState> _targetedVirtualChannels = new(capacity: 8);
	// A Pattern's virtual ID is local to its invocation, not a global
	// playback channel. The separate live-preview map above continues
	// to use legacy identities for tracker-key audition.
	private readonly OrderedArrayMap<(long Owner, VirtualChannelIdentity Id), PlaybackChannelState>
		_scopedVirtualChannels = new(capacity: 8);
	private readonly List<PlaybackVoice> _virtualVoices = [];

	// A finished or cut NNA voice may leave residual DSP state on its own
	// forked dynamic output host. Keep processing that zero-input tail after
	// the source voice is removed; never redirect it to its original host.
	private readonly List<(ChannelOutputFilterState Filter, bool IsPerformed)> _displacedOutputTails = [];
	// Set only while applying one physical event from the coroutine.
	// Live previews and prebuilt schedules have no cancelable cursor owner.
	private long? _activePatternCursorId;
	private readonly OrderedArrayMap<(long Owner, int Host), ActiveGlobalVolumeSlide>
		_globalVolumeSlides = new(capacity: 8);
	private readonly PlaybackOperatorCollection _globalOperators = new();
	private readonly List<ActiveParametricEffect> _nativeGlobal = [];

	private ActiveTempoRamp? _activeTempoRamp;
	private int _nextEventIndex;
	private long _nextFrame;
	private ulong _nextVoiceModulationSeed = 0x4845524553590001UL;
	private double _tempo = SequencingConstants.DefaultTempo;
	private int _speed = SequencingConstants.DefaultSpeed;
	private double _globalVolume = 1.0;
	private bool _inputEnded;

	public PlaybackSession(
		RenderContext context,
		NoteSchedule schedule,
		ISoundResolver soundResolver,
		double initialTempo = SequencingConstants.DefaultTempo,
		bool applyFinalSpeakerFilters = true)
	{
		_context = context ?? throw new ArgumentNullException(nameof(context));
		_schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
		_soundResolver = soundResolver ?? throw new ArgumentNullException(nameof(soundResolver));
		// A private recursive mixer contributes an *unfiltered* speaker
		// buffer to its parent. Only the final output applies the shared
		// configuration's speaker filters, exactly once after summing all
		// voices, NNA tails and the global volume.
		if (applyFinalSpeakerFilters)
			foreach (OutputChannelConfiguration channel
				in context.Configuration.OutputChannels)
				if (channel.FilterType != OutputFilterType.None)
				{
					_outputSpeakerFilters = new OutputSpeakerFilterBank(
						context.Configuration);
					break;
				}
		if (!(initialTempo > 0.0) || !double.IsFinite(initialTempo))
			throw new ArgumentOutOfRangeException(nameof(initialTempo));
		_tempo = initialTempo;
		_tickClock = new TrackerTickClock(
			_schedule, _context.Configuration.SampleRate, initialTempo);
	}

	/// <summary>Optional non-UI reporting hook. Invoked on the PCM rendering
	/// worker only for an actual seek/retrigger on a ReplayRequired sound.</summary>
	public Action<string, long>? ReplayRequiredSeekObserved { get; set; }

	/// <summary>Optional inherited pitch factor for each native private-session
	/// frame. It bends individual child notes, not this session's tracker clock.
	/// The private renderer owns the mapping across Oxx/Qxy reconstruction.</summary>
	public Func<long, double>? InheritedPitchAtFrame { get; set; }

	public long NextFrame => _nextFrame;

	/// <summary>PCM-producer-only publication to active physical, virtual,
	/// displaced and released voices. Matching the immediately previous sound
	/// keeps incompatible historical graph generations isolated.</summary>
	public void AdoptLiveSynthParameters(ObjectId sourceId,
		ISound previousSound, ISound nextSound)
	{
		void Adopt(PlaybackVoice? voice)
		{
			if (voice is not null)
				voice.TryAdoptLiveSynth(sourceId, previousSound, nextSound);
		}
		foreach (PlaybackChannelState channel in _channels.Values)
			Adopt(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			Adopt(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			Adopt(channel.CurrentVoice);
		foreach (PlaybackVoice voice in _virtualVoices)
			Adopt(voice);
	}

	/// <summary>Count only surviving voices that have definitively missed an
	/// applicable Synth revision. Includes released and NNA-displaced voices.
	/// No history reconstruction, collections or PCM allocations.</summary>
	public int CountOlderAudioVoices()
	{
		int count = 0;
		foreach (PlaybackChannelState channel in _channels.Values)
			if (channel.CurrentVoice?.UsesOlderAudio == true)
				count++;
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			if (channel.CurrentVoice?.UsesOlderAudio == true)
				count++;
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			if (channel.CurrentVoice?.UsesOlderAudio == true)
				count++;
		foreach (PlaybackVoice voice in _virtualVoices)
			if (voice.UsesOlderAudio)
				count++;
		return count;
	}

	public int SampleRate => _context.Configuration.SampleRate;

	public int OutputChannelCount => _context.Configuration.OutputChannelCount;

	public double GlobalVolume => _globalVolume;

	public int ActiveGlobalOperatorCount => _globalOperators.Count;

	/// <summary>Producer-owned diagnostic snapshot. Read only on the producer
	/// thread or while stopped; no publication or sampling occurs implicitly.</summary>
	public PlaybackCollectionCounts GetCollectionCounts() => new(
		_channels.Count, _targetedVirtualChannels.Count, _scopedVirtualChannels.Count,
		_physicalOutputFilters.Count, _targetedVirtualOutputFilters.Count,
		_scopedVirtualOutputFilters.Count, _globalVolumeSlides.Count);


	public bool InputEnded => _inputEnded;

	/// <summary>Configure a persistent output Filter on a real physical
	/// host (across all nested playback owners). Null removes the slot.
	/// Native effects use the same host slot via a separate command path.
	/// Preparation completes before the old state is replaced.</summary>
	public void ConfigurePhysicalChannelOutputFilter(int host, FilterInstance? use)
	{
		if (host < 0) throw new ArgumentOutOfRangeException(nameof(host));
		ChannelOutputFilterState? prepared = use is null ? null
			: new ChannelOutputFilterState(use, SampleRate, OutputChannelCount);
		if (prepared is null)
			_physicalOutputFilters.Remove(host);
		else
			_physicalOutputFilters[host] = prepared;
		ClearHostCompletionActions(host, null, null);
	}

	/// <summary>Virtual output host identified by ID and, when set, its
	/// invocation owner. Null owner is the unscoped targeted virtual host.</summary>
	public void ConfigureVirtualChannelOutputFilter(
		uint virtualId, FilterInstance? use, long? scopedOwner = null)
		=> ConfigureVirtualChannelOutputFilter(VirtualChannelIdentity.Legacy(virtualId), use, scopedOwner);

	public void ConfigureVirtualChannelOutputFilter(
		VirtualChannelIdentity virtualId, FilterInstance? use, long? scopedOwner = null)
	{
		if (scopedOwner is < 0)
			throw new ArgumentOutOfRangeException(nameof(scopedOwner));
		ChannelOutputFilterState? prepared = use is null ? null
			: new ChannelOutputFilterState(use, SampleRate, OutputChannelCount);
		if (scopedOwner is long owner)
		{
			if (prepared is null)
				_scopedVirtualOutputFilters.Remove((owner, virtualId));
			else
				_scopedVirtualOutputFilters[(owner, virtualId)] = prepared;
		}
		else if (prepared is null)
			_targetedVirtualOutputFilters.Remove(virtualId);
		else
			_targetedVirtualOutputFilters[virtualId] = prepared;
		ClearHostCompletionActions(null, virtualId, scopedOwner);
	}

	public bool IsQuiescent => _inputEnded && IsAudioQuiescent;

	/// <summary>Audio-only quiescence, also applicable to an explicitly
	/// stopped private producer whose Fade did not invoke EndInput.</summary>
	public bool IsAudioQuiescent
	{
		get
		{
			if (_nextEventIndex < _schedule.Count
				|| _virtualVoices.Count != 0
				|| _displacedOutputTails.Count != 0
				|| _outputSpeakerFilters?.HasTail == true
				|| AnyChannelOutputFilterHasTail())
			{
				return false;
			}

			foreach (PlaybackChannelState channel in _channels.Values)
			{
				if (channel.CurrentVoice is not null
					|| channel.HasAntiClickTail)
				{
					return false;
				}
			}

			foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			{
				if (channel.CurrentVoice is not null
					|| channel.HasAntiClickTail)
				{
					return false;
				}
			}
			foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			{
				if (channel.CurrentVoice is not null
					|| channel.HasAntiClickTail)
					return false;
			}
			return true;
		}
	}

	public bool HasIndefiniteActiveVoices
	{
		get
		{
			if (!_inputEnded)
				return false;

			foreach (PlaybackChannelState channel in _channels.Values)
			{
				if (channel.CurrentVoice is PlaybackVoice voice
				&& voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
						voice,
						_nextFrame).HasValue)
				{
					return true;
				}
			}

			foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			{
				if (channel.CurrentVoice is PlaybackVoice voice
				&& voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
						voice,
						_nextFrame).HasValue)
				{
					return true;
				}
			}

			foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			{
				if (channel.CurrentVoice is PlaybackVoice voice
				&& voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
						voice, _nextFrame).HasValue)
					return true;
			}
			foreach (PlaybackVoice voice in _virtualVoices)
			{
				if (voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
					voice,
					_nextFrame).HasValue)
				{
					return true;
				}
			}

			return false;
		}
	}


	public double BaselineTempo => _tempo;

	public double GetEffectiveTempo(long absoluteFrame)
	{
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		UpdateTempoRamp(absoluteFrame);
		return _tempo
			+ _globalOperators.GetTotalDelta(
				PlaybackParameter.Tempo);
	}

	/// <summary>
	/// Checks all rendered voices by their actual bound sound identity.
	/// Detached anti-click tails retain PCM residue, not the original sound.
	/// Used on the single rendering worker to retire transient sources.
	/// </summary>
	public bool HasActiveSound(ISound sound)
	{
		ArgumentNullException.ThrowIfNull(sound);
		foreach (PlaybackChannelState channel in _channels.Values)
			if (ReferenceEquals(channel.CurrentVoice?.Sound, sound))
				return true;
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			if (ReferenceEquals(channel.CurrentVoice?.Sound, sound))
				return true;
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			if (ReferenceEquals(channel.CurrentVoice?.Sound, sound))
				return true;
		foreach (PlaybackVoice voice in _virtualVoices)
			if (ReferenceEquals(voice.Sound, sound))
				return true;
		return false;
	}

	public IReadOnlyList<PlaybackVoice> VirtualVoices => _virtualVoices;

	/// <summary>Next provable natural/release/fade voice-completion
	/// frame relevant to an editor-F6 Note callsite. Used only by the
	/// instrumented PCM producer to expose a short note's exact blue
	/// lifetime even when no other musical event splits its output block.
	/// Unknown or unbounded lifetimes are intentionally not predicted.
	/// Never call from the UI thread or from normal playback.</summary>
	public long? GetNextEditorOriginCompletionFrameExclusive(long fromFrame)
	{
		long? earliest = null;
		void Consider(PlaybackVoice? voice)
		{
			if (voice is null)
				return;
			bool traced = voice.EditorOriginCallsite.HasValue;
			if (!traced)
				foreach (FlattenedSourceVolume scope in voice.EnclosingSourceVolumes)
					if (scope.EditorOriginCallsite.HasValue)
					{
						traced = true;
						break;
					}
			if (!traced)
				return;
			long? end = GetEffectiveVoiceEndFrameExclusive(voice, fromFrame);
			if (end is long frame && frame > fromFrame
				&& (!earliest.HasValue || frame < earliest.Value))
				earliest = frame;
		}
		foreach (PlaybackChannelState channel in _channels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackVoice displaced in _virtualVoices)
			Consider(displaced);
		return earliest;
	}

	/// <summary>Editor-only origins whose logical source invocations are
	/// still producing, plus origins of surviving rendered voices (including
	/// displaced NNA and release). A flattened source stays active during
	/// silent gaps in its child Pattern. Called only by the PCM producer.
	/// Reusing the destination avoids per-boundary HashSet/array allocation;
	/// callers must snapshot it before publishing to another thread.</summary>
	public void CollectActiveEditorNoteCallsites(
		HashSet<SequenceCallsite> destination)
	{
		ArgumentNullException.ThrowIfNull(destination);
		destination.Clear();

		void Add(PlaybackVoice? voice)
		{
			if (voice is null)
				return;
			if (voice.EditorOriginCallsite is { } origin)
				destination.Add(origin);
			// Flattened Pattern/Sequence starts have no parent audio voice.
			// Descendants (including displaced voices) retain their
			// ancestor controllers and therefore their authored origin.
			foreach (FlattenedSourceVolume ancestor in voice.EnclosingSourceVolumes)
				if (ancestor.EditorOriginCallsite is { } source)
					destination.Add(source);
		}
		// Live producer scopes count even during a silent gap between
		// nested notes. Retired scopes can remain referenced by voices.
		foreach (FlattenedSourceVolume source in _sourceVolumes.Values)
			if (source.EditorOriginCallsite is { } activeOrigin)
				destination.Add(activeOrigin);
		foreach (PlaybackChannelState channel in _channels.Values)
			Add(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			Add(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			Add(channel.CurrentVoice);
		foreach (PlaybackVoice displaced in _virtualVoices)
			Add(displaced);
	}

	/// <summary>Independent immutable sorted snapshot for callers that
	/// need a standalone copy rather than a reusable PCM-worker scratch set.</summary>
	public SequenceCallsite[] CollectActiveEditorNoteCallsites()
	{
		HashSet<SequenceCallsite> spans = [];
		CollectActiveEditorNoteCallsites(spans);
		return spans.Count == 0 ? [] : spans.OrderBy(x => x.Start).ToArray();
	}


	/// <summary>Live source-controller registrations still owned by
	/// active producer scopes. Descendants retain their controller objects
	/// directly after a producer is retired.</summary>
	public int RetainedFlattenedSourceControllerCount => _sourceVolumes.Count;

	/// <summary>Controls only voices started by the indicated flattened
	/// source (including its descendants and displaced NNA voices).
	/// Natural producer completion deliberately does not call this.</summary>
	public void ApplyFlattenedScopeAction(
		long scopeId, NoteDisplacementAction action)
	{
		if (scopeId <= 0)
			throw new ArgumentOutOfRangeException(nameof(scopeId));
		if (!_sourceVolumes.TryGetValue(scopeId, out FlattenedSourceVolume? owner)
			&& !_pendingFlattenedCompletionOwners.TryGetValue(scopeId, out owner)
			&& _displacedFlattenedSources.TryGetValue(scopeId, out var displaced))
			owner = displaced.Source;
		ApplyFlattenedScopeActionAtFrame(scopeId, owner, action, _nextFrame);
	}

	private void ApplyFlattenedScopeActionAtFrame(
		long scopeId, FlattenedSourceVolume? owner,
		NoteDisplacementAction action, long frame, bool newNoteDisplacement = true)
	{
		if (action == NoteDisplacementAction.Continue)
			return;
		if (action == NoteDisplacementAction.Off)
			owner?.ReleaseParameterEnvelopes(frame);
		else if (action == NoteDisplacementAction.Cut)
			owner?.MarkCut();
		if (owner is not null)
			TrackFlattenedCompletionOwner(owner);
		foreach (PlaybackChannelState channel in _channels.Values)
			ApplySourceActionToChannel(channel, scopeId, action, frame, newNoteDisplacement);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			ApplySourceActionToChannel(channel, scopeId, action, frame, newNoteDisplacement);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			ApplySourceActionToChannel(channel, scopeId, action, frame, newNoteDisplacement);
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			PlaybackVoice voice = _virtualVoices[i];
			if (!VoiceBelongsToFlattenedSource(voice, scopeId))
				continue;
			if (action == NoteDisplacementAction.Cut)
			{
				PlaybackChannelState host = voice.OriginVirtualIdentity is { } virtualId
					? voice.OriginScopedVirtualOwner is long virtualOwner
						? GetScopedChannel(virtualOwner, virtualId)
						: GetVirtualChannelState(virtualId)
					: GetChannelState(voice.OriginPhysicalChannel, voice.OriginPhysicalPlaybackOwner);
				voice.AddCutTo(host.CutTailFor(voice));
				RetireDisplacedVoiceAt(i);
			}
			else if (action == NoteDisplacementAction.Off)
			{
				if (GetVoiceFlattenedScope(voice, scopeId) is { } scope)
					voice.ReleaseEnclosingEnvelopeBindings(scope, frame);
				voice.ApplyNoteOff(frame, SampleRate);
			}
			else if (action == NoteDisplacementAction.Fade)
			{
				if (newNoteDisplacement)
					voice.RequestNoteFade(frame, SampleRate, voice.Configuration.NewNoteFadeDuration);
				else
					voice.RequestNoteFade(frame, SampleRate);
			}
		}
	}

	private void TrackFlattenedCompletionOwner(FlattenedSourceVolume owner)
	{
		if (owner.HasCompletionActions && !owner.IsCut)
		{
			_pendingFlattenedCompletionOwners[owner.ScopeId] = owner;
			_hasNoteFilterCompletionActions = true;
		}
		else
			_pendingFlattenedCompletionOwners.Remove(owner.ScopeId);
	}

	private static FlattenedSourceVolume? GetVoiceFlattenedScope(
		PlaybackVoice voice, long scopeId)
	{
		foreach (FlattenedSourceVolume source in voice.EnclosingSourceVolumes)
			if (source.ScopeId == scopeId)
				return source;
		return null;
	}

	private static bool VoiceBelongsToFlattenedSource(
		PlaybackVoice voice, long scopeId)
		=> GetVoiceFlattenedScope(voice, scopeId) is not null;

	private void ApplySourceActionToChannel(
		PlaybackChannelState channel, long scopeId,
		NoteDisplacementAction action, long frame, bool newNoteDisplacement)
	{
		if (channel.CurrentFlattenedSource?.ScopeId == scopeId
			&& action == NoteDisplacementAction.Cut)
			channel.CurrentFlattenedSource = null;
		PlaybackVoice? voice = channel.CurrentVoice;
		if (voice is null || !VoiceBelongsToFlattenedSource(voice, scopeId))
			return;
		switch (action)
		{
			case NoteDisplacementAction.Cut:
				channel.CutCurrentVoice();
				break;
			case NoteDisplacementAction.Off:
				if (GetVoiceFlattenedScope(voice, scopeId) is { } scope)
					voice.ReleaseEnclosingEnvelopeBindings(scope, frame);
				voice.ApplyNoteOff(frame, SampleRate);
				CullFinishedCurrentVoice(channel, frame);
				break;
			case NoteDisplacementAction.Fade:
				// Flattened-source S76 is an explicit new-note action.
				// Its descendants use their new-note fade duration, not
				// their independent ordinary note-fade duration.
				if (newNoteDisplacement)
					voice.RequestNoteFade(frame, SampleRate, voice.Configuration.NewNoteFadeDuration);
				else
					voice.RequestNoteFade(frame, SampleRate);
				break;
		}
	}

	/// <summary>
	/// Explicit control-side preparation of bounded note-envelope FIR kernels.
	/// Invoke between PCM Render blocks on the owning playback/session thread,
	/// never from a device callback. A newly prepared candidate is consumed
	/// only if its exact complete numeric snapshot matches a later frame.
	/// This method does not itself advance any sound, envelope or DSP history.
	/// </summary>
	public int PreparePendingNoteFilterEnvelopeControls()
	{
		int prepared = 0;
		HashSet<PlaybackVoice> seen = [];
		void Consider(PlaybackVoice? voice)
		{
			if (voice is null || !seen.Add(voice)) return;
			if (voice.TryPreparePendingNoteFilterEnvelopeControls())
				prepared++;
		}
		foreach (PlaybackChannelState channel in _channels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackVoice voice in _virtualVoices)
			Consider(voice);
        foreach (ChannelOutputFilterState filter in _physicalOutputFilters.Values)
            if (filter.TryPreparePendingFirs()) prepared++;
        foreach (ChannelOutputFilterState filter in _targetedVirtualOutputFilters.Values)
            if (filter.TryPreparePendingFirs()) prepared++;
        foreach (ChannelOutputFilterState filter in _scopedVirtualOutputFilters.Values)
            if (filter.TryPreparePendingFirs()) prepared++;
        foreach (var tail in _displacedOutputTails)
            if (tail.Filter.TryPreparePendingFirs()) prepared++;
        foreach (PlaybackVoice voice in _virtualVoices)
            if (voice.DisplacedOutputFilterState?.TryPreparePendingFirs() == true)
                prepared++;
		return prepared;
	}

    /// <summary>Only the PCM owner calls this, between Render quanta.
    /// Candidates have already been prepared on a different thread;
    /// none of this code touches mutable worker-owned preparation state.</summary>
    public void AdoptPreparedFirControls()
    {
        // Every voice has exactly one current or displaced host. Avoid an
        // iterator/list/hashset allocation on each realtime PCM quantum.
        foreach (PlaybackChannelState channel in _channels.Values)
            channel.CurrentVoice?.AdoptPreparedFirControls();
        foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
            channel.CurrentVoice?.AdoptPreparedFirControls();
        foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
            channel.CurrentVoice?.AdoptPreparedFirControls();
        foreach (PlaybackVoice voice in _virtualVoices)
        {
            voice.AdoptPreparedFirControls();
            voice.DisplacedOutputFilterState?.AdoptPreparedFirs();
        }
        foreach (ChannelOutputFilterState filter in _physicalOutputFilters.Values)
            filter.AdoptPreparedFirs();
        foreach (ChannelOutputFilterState filter in _targetedVirtualOutputFilters.Values)
            filter.AdoptPreparedFirs();
        foreach (ChannelOutputFilterState filter in _scopedVirtualOutputFilters.Values)
            filter.AdoptPreparedFirs();
        foreach (var tail in _displacedOutputTails)
            tail.Filter.AdoptPreparedFirs();
    }

    /// <summary>Bounded latest-wins capture at the end of a PCM quantum.
    /// Expensive window/FFT design happens only on the scheduler thread.</summary>
    public void QueuePendingFirControls(FirPreparationScheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        foreach (PlaybackChannelState channel in _channels.Values)
            channel.CurrentVoice?.QueuePendingFirControls(scheduler);
        foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
            channel.CurrentVoice?.QueuePendingFirControls(scheduler);
        foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
            channel.CurrentVoice?.QueuePendingFirControls(scheduler);
        foreach (PlaybackVoice voice in _virtualVoices)
        {
            voice.QueuePendingFirControls(scheduler);
            voice.DisplacedOutputFilterState?.QueuePendingFirs(scheduler);
        }
        foreach (ChannelOutputFilterState filter in _physicalOutputFilters.Values)
            filter.QueuePendingFirs(scheduler);
        foreach (ChannelOutputFilterState filter in _targetedVirtualOutputFilters.Values)
            filter.QueuePendingFirs(scheduler);
        foreach (ChannelOutputFilterState filter in _scopedVirtualOutputFilters.Values)
            filter.QueuePendingFirs(scheduler);
        foreach (var tail in _displacedOutputTails)
            tail.Filter.QueuePendingFirs(scheduler);
    }

	/// <summary>Diagnostic count of non-root logical channel entries,
	/// including scopes retained for sounding voices or anti-click tails.</summary>
	public int RetainedScopedPhysicalChannelCount
	{
		get
		{
			int count = 0;
			foreach (var key in _channels.Keys)
				if (key.Owner != 0)
					count++;
			return count;
		}
	}

	/// <summary>The producer is gone. Its existing voices and cut tails
	/// remain audible; its channel state may now be reclaimed once silent.</summary>
	public void RetirePhysicalScope(long scopeId)
	{
		if (scopeId <= 0)
			throw new ArgumentOutOfRangeException(nameof(scopeId));
		_retiredPhysicalScopes.Add(scopeId);
		// No new child voice may be created once its entire producer tree
		// has retired; existing voices hold the controller directly.
		_sourceVolumes.Remove(scopeId);
		// No new descendant can appear after producer retirement. In the
		// absence of existing voices there is no possible note action target.
		if (CollectFlattenedDescendants(scopeId).Count == 0)
			_pendingFlattenedCompletionOwners.Remove(scopeId);
		ReclaimRetiredPhysicalScopes();
		ReclaimDisplacedFlattenedSources();
	}

	private void ReclaimRetiredPhysicalScopes()
	{
		if (_retiredPhysicalScopes.Count == 0)
			return;
		foreach (long scopeId in new List<long>(_retiredPhysicalScopes))
		{
			bool retained = false;
			foreach (PlaybackVoice voice in _virtualVoices)
				if (voice.OriginPhysicalPlaybackOwner == scopeId)
				{
					retained = true;
					break;
				}
			if (retained)
				continue;
			List<(long Owner, int Host)> candidates = [];
			foreach (var pair in _channels)
			{
				if (pair.Key.Owner != scopeId)
					continue;
				if (pair.Value.CurrentVoice is not null
					|| pair.Value.HasAntiClickTail)
				{
					retained = true;
					break;
				}
				candidates.Add(pair.Key);
			}
			if (retained)
				continue;
			foreach (var key in candidates)
				_channels.Remove(key);
			_retiredPhysicalScopes.Remove(scopeId);
		}
	}

	public bool TryGetChannelState(int channel, out PlaybackChannelState? state)
	{
		if (channel < 0)
			throw new ArgumentOutOfRangeException(nameof(channel));

		return _channels.TryGetValue((0, channel), out state);
	}

	public PlaybackChannelState GetChannelState(int channel)
		=> GetChannelState(channel, 0);

	/// <summary>Exact physical root onset identity. A direct or private
	/// voice retains its instance through NNA; a flattened source retains
	/// its unique scope. A handle is valid only in its original session.</summary>
	public readonly struct RootArticulation
	{
		internal RootArticulation(PlaybackSession session, int channel,
			PlaybackVoice? voice, long scope)
		{
			Session = session;
			Channel = channel;
			Voice = voice;
			FlattenedScopeId = scope;
		}

		internal PlaybackSession? Session { get; }
		public int Channel { get; }
		internal PlaybackVoice? Voice { get; }
		public long FlattenedScopeId { get; }
	}

	/// <summary>Capture the actual renderer articulation immediately after
	/// a successful root start, not a pitch, row or channel proxy.</summary>
	public RootArticulation? CaptureRootArticulation(int channel)
	{
		if (!TryGetChannelState(channel, out PlaybackChannelState? state) || state is null)
			return null;
		if (state.CurrentFlattenedSource is { } scope)
			return new(this, channel, null, scope.ScopeId);
		return state.CurrentVoice is { } voice
			? new RootArticulation(this, channel, voice, 0) : null;
	}

	/// <summary>Assign exact authored provenance after an actual root
	/// Start or Begin command has been applied. Existing direct voices and
	/// instigator scopes already own their lifetimes, so no visit-indexed
	/// history of retired voices is required.</summary>
	public void MarkScheduledRootArticulation(int channel, RootRowEmission origin)
	{
		if (!TryGetChannelState(channel, out PlaybackChannelState? state) || state is null)
			return;
		if (state.CurrentFlattenedSource is { } scope)
			scope.ScheduledRootOrigin = origin;
		else if (state.CurrentVoice is { } voice && voice.StartFrame == _nextFrame)
			voice.ScheduledRootOrigin = origin;
	}

	private static bool MatchesRootVisit(RootRowEmission? origin, RootRowVisit visit)
		=> origin is RootRowEmission value
			&& value.RootInvocationId == visit.RootInvocationId
			&& value.PatternCursorId == visit.PatternCursorId
			&& value.VisitOrdinal == visit.Ordinal;

	/// <summary>Locate the score articulation of an exact visit, including
	/// a surviving displaced direct voice or flattened instigator. Never
	/// compare authored coordinates or pitch; a later traversal is distinct.
	/// The lookup retains no new reference after the caller releases its handle.</summary>
	public RootArticulation? FindScheduledRootArticulation(int channel, RootRowVisit visit)
	{
		if (TryGetChannelState(channel, out PlaybackChannelState? state) && state is not null)
		{
			if (state.CurrentFlattenedSource is { } scope && !scope.IsCut
				&& MatchesRootVisit(scope.ScheduledRootOrigin, visit))
				return new(this, channel, null, scope.ScopeId);
			if (state.CurrentVoice is { } voice && MatchesRootVisit(voice.ScheduledRootOrigin, visit))
				return new(this, channel, voice, 0);
		}
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			PlaybackVoice voice = _virtualVoices[i];
			if (voice.OriginPhysicalPlaybackOwner == 0 && voice.OriginPhysicalChannel == channel
				&& MatchesRootVisit(voice.ScheduledRootOrigin, visit))
				return new(this, channel, voice, 0);
		}
		foreach (var displaced in _displacedFlattenedSources.Values)
			if (displaced.Owner == 0 && displaced.Host == channel && !displaced.Source.IsCut
				&& MatchesRootVisit(displaced.Source.ScheduledRootOrigin, visit))
				return new(this, channel, null, displaced.Source.ScopeId);
		return null;
	}

	/// <summary>Remember authored Pause identity on its actual voice or
	/// scope, not in a separate unbounded mapping or on the current channel.</summary>
	public void MarkManualAuthorship(RootArticulation articulation, ManualAuthoredNote note)
	{
		if (!OwnsRootArticulation(articulation)) return;
		if (articulation.Voice is { } voice) voice.ManualAuthorship = note;
		else if (TryGetChannelState(articulation.Channel, out var state)
			&& state?.CurrentFlattenedSource is { } scope
			&& scope.ScopeId == articulation.FlattenedScopeId)
			scope.ManualAuthorship = note;
	}

	/// <summary>Find the newest surviving authored articulation of this cell,
	/// or the exact gesture for physical release/retune even after NNA.</summary>
	public RootArticulation? FindManualAuthoredArticulation(ManualAuthoredNote note, bool priorCell)
		=> FindAuthoredArticulation(note, priorCell, null);

	/// <summary>Only a retained visit from an earlier moving recording
	/// generation is unconditionally supplanted here. Same-generation
	/// performances still require the editor's correction transaction;
	/// cutting those early would destroy a note that might shift back.</summary>
	public RootArticulation? FindEarlierRecordingArticulation(ManualAuthoredNote note, RootRowVisit visit)
		=> FindAuthoredArticulation(note, false, visit);

	private RootArticulation? FindAuthoredArticulation(ManualAuthoredNote note, bool priorCell,
		RootRowVisit? priorVisit)
	{
		RootArticulation? result = null;
		long latest = long.MinValue;
		void Consider(ManualAuthoredNote? other, PlaybackVoice? voice, long scope)
		{
			if (other is null || other.Id <= latest)
				return;
			bool matches = priorVisit is { } visit
				? other.Id < note.Id && other.RecordingGeneration < note.RecordingGeneration
					&& other.MatchesRecordingVisit(visit)
				: priorCell ? other.Id < note.Id && other.SameCell(note) : ReferenceEquals(other, note);
			if (!matches) return;
			latest = other.Id;
			result = new RootArticulation(this, note.Channel, voice, scope);
		}
		if (TryGetChannelState(note.Channel, out var state) && state is not null)
		{
			if (state.CurrentFlattenedSource is { IsCut: false } scope)
				Consider(scope.ManualAuthorship, null, scope.ScopeId);
			if (state.CurrentVoice is { } voice)
				Consider(voice.ManualAuthorship, voice, 0);
		}
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			var voice = _virtualVoices[i];
			if (voice.OriginPhysicalPlaybackOwner == 0 && voice.OriginPhysicalChannel == note.Channel)
				Consider(voice.ManualAuthorship, voice, 0);
		}
		foreach (var displaced in _displacedFlattenedSources.Values)
			if (displaced.Owner == 0 && displaced.Host == note.Channel && !displaced.Source.IsCut)
				Consider(displaced.Source.ManualAuthorship, null, displaced.Source.ScopeId);
		return result;
	}

	public bool OwnsRootArticulation(RootArticulation articulation)
		=> ReferenceEquals(articulation.Session, this);

	/// <summary>Only direct Sample/FM performed onsets can opt into the
	/// existing forward-only preview pitch trajectory. Enable at onset,
	/// before rendering its first sample; do not retrofit a trajectory
	/// onto a note already partway through an ordinary playback integral.</summary>
	public bool EnableRootArticulationPitch(RootArticulation articulation)
		=> OwnsRootArticulation(articulation) && articulation.Voice is { } voice
			&& voice.IsPerformed && voice.StartFrame == _nextFrame
			&& voice.Sound is SampleSound or FmSynthSound
			&& voice.TrySetExternalPitchFactor(1, _nextFrame);

	/// <summary>Prospective ratio relative to the captured exact onset
	/// pitch, even after NNA displacement or physical note release.
	/// No generalized retune of nested/mixdown/Instrument sources.</summary>
	public bool SetRootArticulationPitch(RootArticulation articulation, double ratio)
	{
		if (!OwnsRootArticulation(articulation) || articulation.Voice is not { } voice
			|| !voice.SoundState.HasExternalPreviewPitch
			|| !(ratio >= SetExternalPreviewPitchCommand.MinimumFactor
				&& ratio <= SetExternalPreviewPitchCommand.MaximumFactor))
			return false;
		if ((!TryGetChannelState(articulation.Channel, out var state)
				|| !ReferenceEquals(state?.CurrentVoice, voice)) && !_virtualVoices.Contains(voice))
			return false;
		return voice.TrySetExternalPitchFactor(ratio, _nextFrame);
	}

	/// <summary>Release or cut a particular root articulation even after
	/// ordinary NNA displacement. A stale direct voice is a no-op, never
	/// an instruction to act on a newer current voice at the same host.
	/// The caller must separately stop a flattened scope's producer.</summary>
	public bool ApplyRootArticulationAction(RootArticulation articulation,
		NoteDisplacementAction action)
	{
		if (action is not (NoteDisplacementAction.Off or NoteDisplacementAction.Cut))
			throw new ArgumentOutOfRangeException(nameof(action));
		if (!OwnsRootArticulation(articulation))
			return false;
		if (articulation.FlattenedScopeId > 0)
		{
			ApplyFlattenedScopeAction(articulation.FlattenedScopeId, action);
			return true;
		}
		if (articulation.Voice is not { } voice
			|| !TryGetChannelState(articulation.Channel, out PlaybackChannelState? channel)
			|| channel is null)
			return false;
		if (ReferenceEquals(channel.CurrentVoice, voice))
		{
			if (action == NoteDisplacementAction.Cut)
				channel.CutCurrentVoice(_nextFrame);
			else
			{
				voice.ApplyNoteOff(_nextFrame, SampleRate);
				CullFinishedCurrentVoice(channel, _nextFrame);
			}
			return true;
		}
		int index = _virtualVoices.IndexOf(voice);
		if (index < 0)
			return false;
		if (action == NoteDisplacementAction.Cut)
		{
			voice.AddCutTo(channel.CutTailFor(voice));
			RetireDisplacedVoiceAt(index);
		}
		else
			voice.ApplyNoteOff(_nextFrame, SampleRate);
		return true;
	}

	/// <summary>Recalled note volume as of the requested future musical
	/// boundary, including the currently playing voice's volume curve.</summary>
	public double GetRememberedNoteVolume(int host, long owner, long frame)
	{
		return ReadRememberedNoteVolume(GetChannelState(host, owner), frame);
	}

	/// <summary>Producer-owned read of the root channel's current remembered
	/// note Volume. An absent channel has its normal initial value; observing
	/// that value must not allocate/initialize channel state. Use the same
	/// live voice and flattened-source rules as recursive sequencing.</summary>
	public double ReadRootNoteVolume(int host)
		=> ReadRootNoteVolume(host, out _);

	/// <summary>Read the actual current volume and the last note-volume
	/// event's producer frame. Recalling an ended voice does not advance
	/// this marker. Both values are read only by the PCM owner.</summary>
	public double ReadRootNoteVolume(int host, out long eventFrame)
	{
		if (TryGetChannelState(host, out PlaybackChannelState? channel))
		{
			eventFrame = channel!.NoteVolumeEventFrame;
			return ReadRememberedNoteVolume(channel!, NextFrame);
		}
		eventFrame = -1;
		return 1.0;
	}

	/// <summary>Read an actual newly started, individually targeted Hold
	/// voice. A missing or rejected start must not establish channel memory.</summary>
	public bool TryReadVirtualOnsetVolume(ChannelTarget target, out double volume)
	{
		if (target.Kind == ChannelTargetKind.Virtual
			&& _targetedVirtualChannels.TryGetValue(target.VirtualIdentity, out var channel)
			&& channel.CurrentVoice is { } voice && voice.StartFrame == NextFrame)
		{
			volume = ReadRememberedNoteVolume(channel, NextFrame);
			return true;
		}
		volume = 1.0;
		return false;
	}

	private static double ReadRememberedNoteVolume(PlaybackChannelState channel, long frame)
		=> channel.CurrentFlattenedSource?.Read(frame)
			?? channel.CurrentVoice?.GetRememberedNoteVolume(frame)
			?? channel.NoteVolume;

	/// <summary>Owner 0 selects the ordinary parent physical channel;
	/// positive owners have independent logical channels at that host.</summary>
	public PlaybackChannelState GetChannelState(int channel, long owner)
	{
		if (channel < 0)
			throw new ArgumentOutOfRangeException(nameof(channel));

		if (owner < 0)
			throw new ArgumentOutOfRangeException(nameof(owner));
		if (!_channels.TryGetValue((owner, channel), out PlaybackChannelState? state))
		{
			ulong panbrelloSeed = unchecked(
				0x50414E4252454C4CUL
				+ 0x9E3779B97F4A7C15UL
					* ((ulong)(uint)channel + 1UL)
				+ (ulong)owner * 0xD1B54A32D192ED03UL);

			state = new PlaybackChannelState(
				_context.Configuration.OutputChannelCount,
				_context.Configuration.SampleRate,
				_tickClock,
				panbrelloSeed);
			_channels.Add((owner, channel), state);
		}

		return state;
	}

	// Diagnostic access on the session owner only; never creates channels.
	internal PlaybackVoice? GetTargetedVoiceForTesting(VirtualChannelIdentity id)
		=> _targetedVirtualChannels.TryGetValue(id, out var channel) ? channel.CurrentVoice : null;

	private PlaybackChannelState GetVirtualChannelState(VirtualChannelIdentity channelId)
	{
		if (!_targetedVirtualChannels.TryGetValue(
			channelId,
			out PlaybackChannelState? state))
		{
			ulong panbrelloSeed = unchecked(
				0x5649525455414C00UL
					+ 0x9E3779B97F4A7C15UL
						* ((ulong)channelId.Slot + 1UL)
					+ channelId.Generation * 0xD1B54A32D192ED03UL);

			state = new PlaybackChannelState(
				_context.Configuration.OutputChannelCount,
				_context.Configuration.SampleRate,
				_tickClock,
				panbrelloSeed);
			_targetedVirtualChannels.Add(
				channelId,
				state);
		}

		return state;
	}

	/// <summary>
	/// Request normal note-fade semantics for voices presently active in
	/// this session. Private PCM sources are not recursively instructed
	/// to fade their own voices. No sequencing work is performed here.
	/// </summary>
	public void RequestFadeOfActiveVoices(bool newNoteDisplacement = false)
		=> RequestFadeOfActiveVoices(newNoteDisplacement, elapsedFadeFrames: 0);

	/// <summary>Apply an already-progressing fade at the current boundary
	/// without moving the voice's note onset or source playhead.
	/// The duration is selected from each bound voice's policy.</summary>
	public void RequestFadeOfActiveVoices(bool newNoteDisplacement, long elapsedFadeFrames)
	{
		if (elapsedFadeFrames < 0)
			throw new ArgumentOutOfRangeException(nameof(elapsedFadeFrames));
		void Fade(PlaybackVoice? voice)
		{
			if (voice is null)
				return;
			voice.RequestNoteFade(_nextFrame, SampleRate,
				newNoteDisplacement ? voice.Configuration.NewNoteFadeDuration
					: voice.Configuration.NoteFadeDuration,
				elapsedFadeFrames);
		}
		foreach (PlaybackChannelState channel in _channels.Values)
			Fade(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			Fade(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			Fade(channel.CurrentVoice);
		foreach (PlaybackVoice voice in _virtualVoices)
			Fade(voice);
	}

	/// <summary>End this session's own input, releasing its active voices.
	/// Private PCM sources retain their independent internal timeline.</summary>
	public void EndInput()
	{
		if (_inputEnded)
			return;

		ProcessEventsThrough(_nextFrame);
		if (_nextEventIndex < _schedule.Count)
		{
			throw new InvalidOperationException(
				"Playback input cannot end before every scheduled event has been reached.");
		}

		void Release(PlaybackVoice? voice)
		{
			if (voice is null) return;
			voice.ApplyNoteOff(_nextFrame, SampleRate);
		}

		foreach (PlaybackChannelState channel in _channels.Values)
		{
			Release(channel.CurrentVoice);
			CullFinishedCurrentVoice(
				channel,
				_nextFrame);
		}

		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
		{
			Release(channel.CurrentVoice);
			CullFinishedCurrentVoice(
				channel,
				_nextFrame);
		}

		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
		{
			Release(channel.CurrentVoice);
			CullFinishedCurrentVoice(channel, _nextFrame);
		}
		foreach (PlaybackVoice voice in _virtualVoices)
		{
			Release(voice);
		}

		_inputEnded = true;
	}

	public void CutIndefiniteActiveVoicesAfterEndInput()
	{
		if (!_inputEnded)
		{
			throw new InvalidOperationException(
				"Indefinite voices can only be cut after playback input has ended.");
		}

		foreach (PlaybackChannelState channel in _channels.Values)
		{
			if (channel.CurrentVoice is PlaybackVoice voice
				&& voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
					voice,
					_nextFrame).HasValue)
			{
				channel.CutCurrentVoice();
			}
		}

		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
		{
			if (channel.CurrentVoice is PlaybackVoice voice
				&& voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
					voice,
					_nextFrame).HasValue)
			{
				channel.CutCurrentVoice();
			}
		}

		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
		{
			if (channel.CurrentVoice is PlaybackVoice voice
				&& voice.Sound is not IStreamingFiniteSound
				&& !GetEffectiveVoiceEndFrameExclusive(
					voice, _nextFrame).HasValue)
				channel.CutCurrentVoice();
		}

		for (int index = _virtualVoices.Count - 1;
			index >= 0;
			index--)
		{
			PlaybackVoice voice = _virtualVoices[index];
			if (voice.Sound is IStreamingFiniteSound
				|| GetEffectiveVoiceEndFrameExclusive(
					voice, _nextFrame).HasValue)
			{
				continue;
			}

			PlaybackChannelState origin =
				GetChannelState(
					voice.OriginPhysicalChannel,
					voice.OriginPhysicalPlaybackOwner);
			voice.AddCutTo(
				origin.CutTailFor(voice));
			RetireDisplacedVoiceAt(index);
		}
	}

	/// <summary>
	/// Apply an incremental Pattern event at the current output frame.
	/// Virtual(id) is local to invocationId, and broadcasts affect only
	/// voices started at strictly earlier frames. Ordinary previews keep
	/// their independent legacy virtual-channel namespace.
	/// </summary>
	public void ApplyScopedEvent(
		long invocationId, ChannelTarget target,
		IReadOnlyList<NoteCommand> commands,
		long physicalPlaybackOwner = 0)
	{
		if (invocationId < 0)
			throw new ArgumentOutOfRangeException(nameof(invocationId));
		ArgumentNullException.ThrowIfNull(commands);
		switch (target.Kind)
		{
			case ChannelTargetKind.Virtual:
			{
				PlaybackChannelState channel = GetScopedChannel(
					invocationId, target.VirtualIdentity);
				ApplyVirtualCommands(channel,
					commands, _nextFrame, cutIndefiniteAfterNoteOff: false,
					virtualChannelId: target.VirtualIdentity,
					scopedOwner: invocationId);
				if (target.VirtualIdentity.Generation != 0)
					_scopedVirtualMemory[(invocationId, target.VirtualIdentity)] =
						VirtualChannelMemory.Capture(channel);
				return;
			}
			case ChannelTargetKind.AllVirtualInScope:
			case ChannelTargetKind.AllVirtual:
				ApplyVirtualBroadcast(invocationId,
					target.Kind == ChannelTargetKind.AllVirtual,
					commands, _nextFrame);
				return;
			case ChannelTargetKind.Global:
				long? previousGlobalOwner = _activePatternCursorId;
				_activePatternCursorId = invocationId;
				try
				{
					ApplyLiveEvent(target, commands);
				}
				finally
				{
					_activePatternCursorId = previousGlobalOwner;
				}
				return;
			case ChannelTargetKind.Physical:
				// Physical owner 0 is shared by independent root Patterns.
				// Record the exact originating cursor at StartNote, so
				// cancellation can later cut only its current/NNA voices.
				long? priorCursor = _activePatternCursorId;
				_activePatternCursorId = invocationId;
				try
				{
					ApplyEvent(new NoteEvent(
						new MusicalTime(FrameTime.FrameStartTime(
							_nextFrame, _context.Configuration.SampleRate), 0),
						target, commands)
					{
						PhysicalPlaybackOwner = physicalPlaybackOwner,
					}, _nextFrame);
				}
				finally
				{
					_activePatternCursorId = priorCursor;
				}
				return;
			default:
				ApplyLiveEvent(target, commands);
				return;
		}
	}

	/// <summary>
	/// Cancel audible voices created by this Pattern cursor, both
	/// physical and scoped virtual (including displaced NNA). Physical
	/// owner zero is shared by top-level Patterns; the originating
	/// cursor identity prevents canceling their surviving sibling notes.
	/// Natural Pattern completion does not call this: notes may tail out.
	/// </summary>
	public void CancelScopedVoices(long invocationId)
	{
		if (invocationId < 0)
			throw new ArgumentOutOfRangeException(nameof(invocationId));
		for (int i = _nativeGlobal.Count - 1; i >= 0; i--)
		{
			ActiveParametricEffect active = _nativeGlobal[i];
			if (active.OwnerId != invocationId)
				continue;
			_globalOperators.Remove(active.Operator);
			_nativeGlobal.RemoveAt(i);
		}
		foreach (PlaybackChannelState channel in _channels.Values)
		{
			channel.CancelNativeParametric(invocationId);
			channel.CurrentVoice?.CancelNativeParametric(
				invocationId, _nextFrame);
			// A different invocation may still own the current physical voice.
			// Remove canceled operator contributions from its live channel state
			// immediately, even when no further continuous operator remains.
			channel.SynchronizeContinuousState(_nextFrame);
		}
		foreach (PlaybackChannelState channel in _channels.Values)
		{
			if (channel.LastNote?.CursorId == invocationId)
				channel.LastNote = null;
			if (channel.CurrentVoice?.OriginPatternCursorId == invocationId)
				channel.CutCurrentVoice();
		}
		foreach (var pair in _scopedVirtualChannels)
			if (pair.Key.Owner == invocationId)
				pair.Value.CutCurrentVoice();
		// NNA Continue/Off/Fade moves the previous scoped virtual voice
		// into the global displaced-voice pool. Cursor cancellation still
		// owns those voices; it must not accidentally cut other cursors'
		// identical virtual IDs or unrelated physical NNA voices.
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			PlaybackVoice voice = _virtualVoices[i];
			if (voice.OriginScopedVirtualOwner == invocationId)
			{
				voice.AddCutTo(GetScopedChannel(
					invocationId, voice.OriginVirtualIdentity!.Value).CutTailFor(voice));
				RetireDisplacedVoiceAt(i);
			}
			else if (voice.OriginPatternCursorId == invocationId)
			{
				voice.AddCutTo(GetChannelState(
					voice.OriginPhysicalChannel,
					voice.OriginPhysicalPlaybackOwner).CutTailFor(voice));
				RetireDisplacedVoiceAt(i);
			}
		}
	}

	/// <summary>
	/// Renderer-side final-use barrier for a generated scoped virtual
	/// identity. The scheduler must call only after all authored ownership
	/// and queued/prefetched/deferred event references are exhausted.
	/// This is not a note command and never cuts a current or displaced voice.
	/// Legacy numeric channels retain their existing persistent-filter policy.
	/// </summary>
	public void RetireScopedVirtualChannel(long owner, VirtualChannelIdentity id)
	{
		if (owner < 0 || id.Generation == 0)
			throw new ArgumentOutOfRangeException(owner < 0 ? nameof(owner) : nameof(id));
		var key = (owner, id);
		_scopedVirtualMemory.Remove(key);
		if (_scopedVirtualOutputFilters.ContainsKey(key))
		{
			_retiringVirtualFilters.Add(key);
			ReclaimRetiredVirtualFilters();
		}
	}

	private void ReclaimRetiredVirtualFilters()
	{
		if (_retiringVirtualFilters.Count == 0) return;
		List<(long Owner, VirtualChannelIdentity Id)>? reclaim = null;
		foreach (var key in _retiringVirtualFilters)
		{
			if (_scopedVirtualChannels.ContainsKey(key))
				continue;
			// An old displaced voice can still contribute a cancellation
			// anti-click tail to its originating host. Preserve that host
			// until the independent voice and the host's filter tail end.
			bool displaced = false;
			foreach (PlaybackVoice voice in _virtualVoices)
				if (voice.OriginScopedVirtualOwner == key.Owner
					&& voice.OriginVirtualIdentity == key.Id)
				{
					displaced = true;
					break;
				}
			if (displaced || (_scopedVirtualOutputFilters.TryGetValue(key, out var filter)
				&& filter.HasTail))
				continue;
			(reclaim ??= []).Add(key);
		}
		if (reclaim is null) return;
		foreach (var key in reclaim)
		{
			_scopedVirtualOutputFilters.Remove(key);
			ClearHostCompletionActions(null, key.Id, key.Owner);
			_retiringVirtualFilters.Remove(key);
		}
	}

	private PlaybackChannelState GetScopedChannel(long owner, VirtualChannelIdentity id)
	{
		if (_scopedVirtualChannels.TryGetValue(
			(owner, id), out PlaybackChannelState? channel))
			return channel;
		channel = new PlaybackChannelState(
			_context.Configuration.OutputChannelCount,
			_context.Configuration.SampleRate, _tickClock,
			unchecked(0x5649525455414C00UL
				+ (ulong)id.Slot * 0x9E3779B97F4A7C15UL
				+ id.Generation * 0xD1B54A32D192ED03UL
				+ (ulong)owner));
		if (_scopedVirtualMemory.TryGetValue((owner, id), out VirtualChannelMemory memory))
			memory.Restore(channel, _nextFrame);
		_scopedVirtualChannels.Add((owner, id), channel);
		return channel;
	}

	private void ApplyVirtualBroadcast(
		long owner, bool allOwners,
		IReadOnlyList<NoteCommand> commands, long frame)
	{
		// Snapshot the eligible channels before applying commands.
		// Same-frame starts are not pre-existing voices, even if their
		// start event was dequeued earlier in this callback.
		List<(PlaybackChannelState Channel, (long Owner, VirtualChannelIdentity Id)? Key)> eligible = [];
		foreach (var pair in _scopedVirtualChannels)
			if ((allOwners || pair.Key.Owner == owner)
				&& pair.Value.CurrentVoice is PlaybackVoice voice
				&& voice.StartFrame < frame)
				eligible.Add((pair.Value, pair.Key));
		if (allOwners)
			foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
				if (channel.CurrentVoice is PlaybackVoice voice
					&& voice.StartFrame < frame)
					eligible.Add((channel, null));
		foreach (var (channel, key) in eligible)
			foreach (NoteCommand command in commands)
			{
				// Broadcasts control existing voices, not the creation
				// of new ones or independent target memory.
				switch (command)
				{
					case NoteOffCommand:
						channel.CurrentVoice?.ApplyNoteOff(
							frame, _context.Configuration.SampleRate);
						CullFinishedCurrentVoice(channel, frame);
						break;
					case NoteCutCommand:
						channel.CutCurrentVoice();
						break;
					case SetNoteVolumeCommand volume:
						channel.SetNoteVolume(volume.Volume);
						// A broadcast cannot materialize memory for a retired
						// identity or for a channel that has never been targeted.
						if (key.HasValue && _scopedVirtualMemory.ContainsKey(key.Value))
							_scopedVirtualMemory[key.Value] = VirtualChannelMemory.Capture(channel);
						break;
					default:
						throw new NotSupportedException(
							$"Broadcast command {command.GetType().Name} is not supported.");
				}
			}

		// AllVirtual also includes displaced NNA voices, which already
		// live in the session-wide virtual pool. They have no invocation
		// scope: AllVirtualInScope must not control them.
		if (!allOwners)
			return;
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			PlaybackVoice voice = _virtualVoices[i];
			if (voice.StartFrame >= frame)
				continue;
			bool cut = false;
			foreach (NoteCommand command in commands)
			{
				switch (command)
				{
					case NoteOffCommand:
						voice.ApplyNoteOff(frame,
							_context.Configuration.SampleRate);
						break;
					case NoteCutCommand:
						cut = true;
						break;
					case SetNoteVolumeCommand volume:
						voice.SetNoteVolume(volume.Volume);
						break;
					default:
						throw new NotSupportedException(
							$"Broadcast command {command.GetType().Name} is not supported.");
				}
			}
			if (cut)
			{
				voice.AddCutTo(GetChannelState(
					voice.OriginPhysicalChannel,
					voice.OriginPhysicalPlaybackOwner).CutTailFor(voice));
				RetireDisplacedVoiceAt(i);
			}
		}
	}

	public void ApplyLiveEvent(
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands)
	{
		ArgumentNullException.ThrowIfNull(commands);

		if (target.Kind == ChannelTargetKind.AllVirtual && commands.Count == 1
			&& commands[0] is ReplaceSamplePreviewPcmCommand replace)
		{
			// Explicit voice identities, not the usual AllVirtual broadcast.
			// Applying the whole set here gives every voice the same PCM boundary.
			foreach (uint id in replace.VoiceIds)
			{
				if (_targetedVirtualChannels.TryGetValue(ChannelTarget.Virtual(id).VirtualIdentity, out var channel))
				{
					CullFinishedCurrentVoice(channel, _nextFrame);
					channel.CurrentVoice?.TryAdoptSamplePreviewPcm(replace.Sound, _context, _nextFrame);
				}
			}
			return;
		}
		if (commands.Count == 1 && commands[0] is SetExternalPreviewPitchCommand retune)
		{
			// Runtime-only, explicitly addressed control. Never instantiate
			// an absent channel, retune a replacement articulation, or let
			// a stale event recall the channel's remembered ended voice.
			if (target.Kind == ChannelTargetKind.Virtual
				&& _targetedVirtualChannels.TryGetValue(target.VirtualIdentity, out var channel)
				&& ReferenceEquals(channel.CurrentVoice?.ExternalPitchControl, retune.Control))
			{
				CullFinishedCurrentVoice(channel, _nextFrame);
				channel.CurrentVoice?.ApplyExternalPreviewPitch(retune, _nextFrame);
			}
			return;
		}
		if (commands.Count == 1 && commands[0] is StartDirectPreviewCommand direct)
		{
			if (target.Kind == ChannelTargetKind.Virtual
				&& _soundResolver.TryResolve(direct.Start.SourceId, false, out ISound? resolved)
				&& resolved is SampleSound or FmSynthSound)
				StartControlledPreview(target.VirtualIdentity, direct.Start, resolved, direct.InitialPitch);
			return;
		}
		if (target.Kind == ChannelTargetKind.Virtual && commands.Count == 1)
		{
			// Dedicated editor commands never enter authored/scoped scheduling.
			if (commands[0] is StartSamplePreviewCommand start)
			{
				var note = new StartNoteCommand(start.Sound.SourceId, PitchMultiplier: start.PitchMultiplier,
					Volume: start.InitialVolume);
				if (start.InitialPitch is { } initial)
					StartControlledPreview(target.VirtualIdentity, note, start.Sound, initial);
				else
					StartVirtualNote(GetVirtualChannelState(target.VirtualIdentity),
						note, _nextFrame, target.VirtualIdentity, null, start.Sound);
				return;
			}
			if (commands[0] is UpdateSamplePreviewCommand update)
			{
				// No materialization of an absent channel, no retired-note recall.
				if (_targetedVirtualChannels.TryGetValue(target.VirtualIdentity, out var channel))
				{
					CullFinishedCurrentVoice(channel, _nextFrame);
					channel.CurrentVoice?.TryAdoptSamplePreview(update.Sound, _context, _nextFrame, channel.AntiClickTail);
				}
				return;
			}
		}
		if (target.Kind == ChannelTargetKind.Virtual)
        {
            // Release/cut of a retired preview must not materialize a channel.
            if (commands.Count == 1 && (commands[0] is NoteOffCommand or NoteCutCommand)
                && !_targetedVirtualChannels.ContainsKey(target.VirtualIdentity))
                return;
            ApplyVirtualEvent(
				target.VirtualIdentity,
				commands,
				_nextFrame,
				cutIndefiniteAfterNoteOff: true);
			return;
		}

		TimeSpan eventTime =
			FrameTime.FrameStartTime(
				_nextFrame,
				_context.Configuration.SampleRate);
		ApplyEvent(
			new NoteEvent(
				new MusicalTime(
					eventTime,
					0.0),
				target,
				commands),
			_nextFrame);
	}

	/// <summary>
	/// Fills destination with the next sequential block of interleaved float PCM.
	/// The start frame must equal NextFrame; seeking will be layered separately.
	/// </summary>
	public void Render(
		long startFrame,
		int frameCount,
		Span<float> destination)
	{
		if (startFrame != _nextFrame)
		{
			throw new InvalidOperationException(
				$"PlaybackSession is sequential. Expected start frame {_nextFrame}, received {startFrame}.");
		}
		if (frameCount < 0)
			throw new ArgumentOutOfRangeException(nameof(frameCount));

		int outputChannelCount = _context.Configuration.OutputChannelCount;
		int requiredSamples = checked(frameCount * outputChannelCount);
		if (destination.Length != requiredSamples)
		{
			throw new ArgumentException(
				"Destination length must exactly match frame count and output channel count.",
				nameof(destination));
		}

		destination.Clear();

		long blockEnd = checked(startFrame + frameCount);
		long cursor = startFrame;

		while (cursor < blockEnd)
		{
			ProcessEventsThrough(cursor);
			ProcessNoteFilterCompletionActions(cursor);

			long nextEventFrame = Math.Min(GetNextEventFrame(),
				GetNextNoteFilterCompletionFrame(cursor));
			long segmentEnd = nextEventFrame <= cursor
				? cursor
				: Math.Min(blockEnd, nextEventFrame);

			if (segmentEnd == cursor)
				continue;

			int segmentFrames = checked((int)(segmentEnd - cursor));
			int destinationFrameOffset = checked((int)(cursor - startFrame));
			Span<float> segmentDestination = destination.Slice(
				checked(destinationFrameOffset * outputChannelCount),
				checked(segmentFrames * outputChannelCount));

			RenderSegment(cursor, segmentFrames, segmentDestination);
			cursor = segmentEnd;
		}

		// Events exactly at the end boundary affect the next frame and therefore
		// are intentionally left for the next Render call.
		SynchronizeTempoRamp(blockEnd);
		// The speaker filters own continuous state across render blocks.
		// Apply *once* after all channels, virtual/NNA voices and master
		// volume have been mixed; not inside individual voice renderers.
		_outputSpeakerFilters?.Apply(destination, outputChannelCount);
		_nextFrame = blockEnd;
	}

	private void ProcessEventsThrough(long frame)
	{
		while (_nextEventIndex < _schedule.Count)
		{
			NoteEvent noteEvent = _schedule[_nextEventIndex];
			long eventFrame = FrameTime.Ceiling(
				noteEvent.Offset.TimeOffset,
				_context.Configuration.SampleRate);

			if (eventFrame > frame)
				break;

			ApplyEvent(noteEvent, Math.Max(eventFrame, 0));
			_nextEventIndex++;
		}
	}

	// Most songs do not use completion actions; avoid a full active-voice
	// scan on every segment of their established hot playback pathway.
	private bool _hasNoteFilterCompletionActions;

	/// <summary>A provable Envelope completion splits the rendered PCM at
	/// its own frame, never at the end of the caller's arbitrary block.</summary>
	private long GetNextNoteFilterCompletionFrame(long frame)
	{
		if (!_hasNoteFilterCompletionActions) return long.MaxValue;
		long next = long.MaxValue;
		foreach (PlaybackChannelState channel in _channels.Values)
			if (channel.CurrentVoice is PlaybackVoice voice)
				next = Math.Min(next, voice.GetNextEventFilterCompletionFrame(frame));
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			if (channel.CurrentVoice is PlaybackVoice voice)
				next = Math.Min(next, voice.GetNextEventFilterCompletionFrame(frame));
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			if (channel.CurrentVoice is PlaybackVoice voice)
				next = Math.Min(next, voice.GetNextEventFilterCompletionFrame(frame));
		foreach (PlaybackVoice voice in _virtualVoices)
			next = Math.Min(next, voice.GetNextEventFilterCompletionFrame(frame));
		foreach (FlattenedSourceVolume owner in _pendingFlattenedCompletionOwners.Values)
			next = Math.Min(next, owner.NextCompletionFrame(frame));
		foreach (HostCompletionBinding binding in _hostCompletionActions.Values)
			if (HostActionTargetAlive(binding))
			{
				UpdateHostActionRelease(binding);
				if (binding.Follower.GetCompletionFrameExclusive(frame) is long end)
					next = Math.Min(next, end);
			}
		return next;
	}

	private void ProcessNoteFilterCompletionActions(long frame)
	{
		if (!_hasNoteFilterCompletionActions) return;
		ProcessFlattenedCompletionActions(frame);
		ProcessHostCompletionActions(frame);
		foreach (PlaybackChannelState channel in _channels.Values)
			ApplyCompletionToCurrentVoice(channel, frame);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			ApplyCompletionToCurrentVoice(channel, frame);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			ApplyCompletionToCurrentVoice(channel, frame);
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			PlaybackVoice voice = _virtualVoices[i];
			switch (voice.ConsumeEventFilterCompletion(frame))
			{
				case FilterEnvelopeCompletionAction.Cut:
					voice.AddCutTo(GetChannelState(
						voice.OriginPhysicalChannel,
						voice.OriginPhysicalPlaybackOwner).CutTailFor(voice));
					RetireDisplacedVoiceAt(i);
					break;
				case FilterEnvelopeCompletionAction.Off:
					voice.ApplyNoteOff(frame, SampleRate);
					break;
			}
		}
	}

	private void ProcessFlattenedCompletionActions(long frame)
	{
		// Avoid mutating the pending owner dictionary during iteration, and
		// avoid allocations on ordinary frames without any due action.
		List<(FlattenedSourceVolume Owner, FilterEnvelopeCompletionAction Action)>? due = null;
		foreach (FlattenedSourceVolume owner in _pendingFlattenedCompletionOwners.Values)
		{
			FilterEnvelopeCompletionAction action = owner.ConsumeCompletion(frame);
			if (action != FilterEnvelopeCompletionAction.None || !owner.HasCompletionActions)
				(due ??= []).Add((owner, action));
		}
		if (due is null) return;
		foreach (var item in due)
		{
			TrackFlattenedCompletionOwner(item.Owner);
			if (item.Action == FilterEnvelopeCompletionAction.None) continue;
			ApplyFlattenedScopeActionAtFrame(item.Owner.ScopeId, item.Owner,
				item.Action == FilterEnvelopeCompletionAction.Cut
					? NoteDisplacementAction.Cut : NoteDisplacementAction.Off, frame);
			// Stop any future producer events, even if its logical host has
			// been replaced or the producer has naturally retired already.
			FlattenedCompletionStoppedProducer?.Invoke(item.Owner.ScopeId, frame);
		}
	}

	private bool HostActionTargetAlive(HostCompletionBinding binding)
	{
		if (binding.Scope is FlattenedSourceVolume scope)
		{
			if (scope.IsCut) return false;
			if (_sourceVolumes.TryGetValue(scope.ScopeId, out var active)
				&& ReferenceEquals(active, scope)) return true;
			foreach (PlaybackChannelState channel in _channels.Values)
				if (channel.CurrentVoice is { } voice
					&& voice.EnclosingSourceVolumes.Contains(scope)) return true;
			foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
				if (channel.CurrentVoice is { } voice
					&& voice.EnclosingSourceVolumes.Contains(scope)) return true;
			foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
				if (channel.CurrentVoice is { } voice
					&& voice.EnclosingSourceVolumes.Contains(scope)) return true;
			foreach (PlaybackVoice voice in _virtualVoices)
				if (voice.EnclosingSourceVolumes.Contains(scope)) return true;
			return false;
		}
		if (binding.Voice is not PlaybackVoice target) return false;
		foreach (PlaybackChannelState channel in _channels.Values)
			if (ReferenceEquals(channel.CurrentVoice, target)) return true;
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			if (ReferenceEquals(channel.CurrentVoice, target)) return true;
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			if (ReferenceEquals(channel.CurrentVoice, target)) return true;
		return _virtualVoices.Contains(target);
	}

	private void UpdateHostActionRelease(HostCompletionBinding binding)
	{
		if (binding.Follower.NoteOffActiveFrame.HasValue) return;
		long? release = binding.Scope?.ParameterEnvelopeReleaseFrame;
		if (binding.Voice is PlaybackVoice voice
			&& voice.SoundState.NoteOffTime is TimeSpan relative)
			release = checked(voice.StartFrame + FrameTime.Ceiling(relative, SampleRate));
		if (release.HasValue)
			binding.Follower.NoteOff(Math.Max(binding.StartFrame, release.Value));
	}

	private void ProcessHostCompletionActions(long frame)
	{
		if (_hostCompletionActions.Count == 0) return;
		List<HostCompletionKey>? remove = null;
		Dictionary<PlaybackVoice, FilterEnvelopeCompletionAction>? voices = null;
		Dictionary<FlattenedSourceVolume, FilterEnvelopeCompletionAction>? scopes = null;
		foreach (var pair in _hostCompletionActions)
		{
			HostCompletionBinding binding = pair.Value;
			bool alive = HostActionTargetAlive(binding);
			if (alive) UpdateHostActionRelease(binding);
			long? end = alive ? binding.Follower.GetCompletionFrameExclusive(frame) : null;
			if (alive && (!end.HasValue || end.Value > frame)) continue;
			(remove ??= []).Add(pair.Key);
			if (!alive) continue;
			if (binding.Voice is PlaybackVoice voice)
			{
				if (binding.Action == FilterEnvelopeCompletionAction.Off
					&& voice.SoundState.NoteOffTime.HasValue) continue;
				voices ??= [];
				voices.TryGetValue(voice, out FilterEnvelopeCompletionAction previous);
				if (binding.Action > previous) voices[voice] = binding.Action;
			}
			else if (binding.Scope is FlattenedSourceVolume scope)
			{
				if (binding.Action == FilterEnvelopeCompletionAction.Off
					&& scope.ParameterEnvelopeReleaseFrame.HasValue) continue;
				scopes ??= [];
				scopes.TryGetValue(scope, out FilterEnvelopeCompletionAction previous);
				if (binding.Action > previous) scopes[scope] = binding.Action;
			}
		}
		if (remove is not null)
			foreach (HostCompletionKey key in remove)
				_hostCompletionActions.Remove(key);
		// All due bindings for a given original note are resolved together:
		// Cut wins over Off, regardless of assignment or dictionary order.
		if (voices is not null)
			foreach (var item in voices)
				ApplyHostCompletionToVoice(item.Key, item.Value, frame);
		if (scopes is not null)
			foreach (var item in scopes)
			{
				ApplyFlattenedScopeActionAtFrame(item.Key.ScopeId, item.Key,
					item.Value == FilterEnvelopeCompletionAction.Cut
						? NoteDisplacementAction.Cut : NoteDisplacementAction.Off, frame);
				FlattenedCompletionStoppedProducer?.Invoke(item.Key.ScopeId, frame);
			}
	}

	private void ApplyHostCompletionToVoice(PlaybackVoice voice,
		FilterEnvelopeCompletionAction action, long frame)
	{
		foreach (PlaybackChannelState channel in _channels.Values)
			if (ReferenceEquals(channel.CurrentVoice, voice))
			{
				CompleteHostCurrentVoice(channel, voice, action, frame);
				return;
			}
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			if (ReferenceEquals(channel.CurrentVoice, voice))
			{
				CompleteHostCurrentVoice(channel, voice, action, frame);
				return;
			}
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			if (ReferenceEquals(channel.CurrentVoice, voice))
			{
				CompleteHostCurrentVoice(channel, voice, action, frame);
				return;
			}
		int index = _virtualVoices.IndexOf(voice);
		if (index < 0) return;
		if (action == FilterEnvelopeCompletionAction.Cut)
		{
			voice.AddCutTo(GetChannelState(voice.OriginPhysicalChannel,
				voice.OriginPhysicalPlaybackOwner).CutTailFor(voice));
			RetireDisplacedVoiceAt(index);
		}
		else if (action == FilterEnvelopeCompletionAction.Off)
			voice.ApplyNoteOff(frame, SampleRate);
	}

	private void CompleteHostCurrentVoice(PlaybackChannelState channel,
		PlaybackVoice voice, FilterEnvelopeCompletionAction action, long frame)
	{
		if (action == FilterEnvelopeCompletionAction.Cut)
			channel.CutCurrentVoice();
		else if (action == FilterEnvelopeCompletionAction.Off)
		{
			voice.ApplyNoteOff(frame, SampleRate);
			CullFinishedCurrentVoice(channel, frame);
		}
	}

	private void ClearHostCompletionActions(
		int? physical, VirtualChannelIdentity? virtualId, long? scopedOwner)
	{
		foreach (HostCompletionKey key in _hostCompletionActions.Keys
			.Where(k => k.Physical == physical && k.VirtualId == virtualId
				&& k.ScopedOwner == scopedOwner).ToArray())
			_hostCompletionActions.Remove(key);
	}

	private void ApplyCompletionToCurrentVoice(PlaybackChannelState channel, long frame)
	{
		PlaybackVoice? voice = channel.CurrentVoice;
		if (voice is null) return;
		switch (voice.ConsumeEventFilterCompletion(frame))
		{
			case FilterEnvelopeCompletionAction.Cut:
				channel.CutCurrentVoice();
				break;
			case FilterEnvelopeCompletionAction.Off:
				voice.ApplyNoteOff(frame, SampleRate);
				CullFinishedCurrentVoice(channel, frame);
				break;
		}
	}

	private long GetNextEventFrame()
	{
		if (_nextEventIndex >= _schedule.Count)
			return long.MaxValue;

		return FrameTime.Ceiling(
			_schedule[_nextEventIndex].Offset.TimeOffset,
			_context.Configuration.SampleRate);
	}

	private void ApplyEvent(NoteEvent noteEvent, long eventFrame)
	{
		SynchronizeTempoRamp(eventFrame);

		if (noteEvent.Target.Kind == ChannelTargetKind.Global)
		{
			foreach (NoteCommand command in noteEvent.Commands)
				ApplyGlobalCommand(command, eventFrame);
			return;
		}

		if (noteEvent.Target.Kind == ChannelTargetKind.Virtual)
		{
			ApplyVirtualEvent(
				noteEvent.Target.VirtualIdentity,
				noteEvent.Commands,
				eventFrame,
				cutIndefiniteAfterNoteOff: false);
			return;
		}

		if (noteEvent.Target.Kind != ChannelTargetKind.Physical)
		{
			throw new NotSupportedException(
				$"Playback target {noteEvent.Target.Kind} is not implemented yet.");
		}

		int physicalChannel = noteEvent.Target.PhysicalChannel;
		PlaybackChannelState channel = GetChannelState(
			physicalChannel, noteEvent.PhysicalPlaybackOwner);

		foreach (NoteCommand command in noteEvent.Commands)
		{
			ApplyCommand(
				physicalChannel,
				channel,
				command,
				eventFrame,
				noteEvent.Offset.TimeOffset,
				noteEvent.PhysicalPlaybackOwner);
		}
	}

	private void ApplyVirtualEvent(
		VirtualChannelIdentity channelId,
		IReadOnlyList<NoteCommand> commands,
		long eventFrame,
		bool cutIndefiniteAfterNoteOff)
		=> ApplyVirtualCommands(GetVirtualChannelState(channelId),
			commands, eventFrame, cutIndefiniteAfterNoteOff,
			virtualChannelId: channelId);

	private void ApplyVirtualCommands(
		PlaybackChannelState channel,
		IReadOnlyList<NoteCommand> commands,
		long eventFrame,
		bool cutIndefiniteAfterNoteOff,
		VirtualChannelIdentity? virtualChannelId = null,
		long? scopedOwner = null)
	{
		foreach (NoteCommand command in commands)
		{
			switch (command)
			{
				case StartNoteCommand start:
					StartVirtualNote(
						channel,
						start,
						eventFrame,
						virtualChannelId,
						scopedOwner);
					break;

				case NoteOffCommand:
					if (channel.CurrentVoice is PlaybackVoice voice)
					{
						voice.ApplyNoteOff(
							eventFrame,
							_context.Configuration.SampleRate);

						if (cutIndefiniteAfterNoteOff
							&& voice.Sound is not INoteOffPassiveSound
							&& !GetEffectiveVoiceEndFrameExclusive(
								voice,
								eventFrame).HasValue)
						{
							channel.CutCurrentVoice();
						}
						else
						{
							CullFinishedCurrentVoice(
								channel,
								eventFrame);
						}
					}
					break;

				case NoteCutCommand:
					channel.CutCurrentVoice();
					break;
				case SetNoteVolumeCommand volume:
					channel.SetNoteVolume(volume.Volume);
					break;

				case SetNoteFilterCommand:
				case SetNoteFilterParametersCommand:
				case SetNoteFilterAssignmentsCommand:
					ApplyCurrentNoteFilterCommand(channel, command, eventFrame);
					break;

				case SetNoteFilterParameterEnvelopeCommand envelope:
					ApplyCurrentNoteFilterEnvelopeCommand(channel, envelope, eventFrame);
					break;

				case SetChannelFilterCommand:
				case SetChannelFilterParametersCommand:
				case SetChannelFilterAssignmentsCommand:
					ApplyHostFilterCommand(command, null, virtualChannelId, scopedOwner,
						eventFrame, channel);
					break;

                case SetChannelFilterParameterEnvelopeCommand envelope:
                    ApplyHostFilterEnvelopeCommand(envelope,
                        null, virtualChannelId, scopedOwner, eventFrame, channel);
                    break;

				case SeekPlaybackTimeCommand:
				case SeekSourceFrameCommand:
				case SetPlaybackOffsetCommand:
					ApplyScriptSeek(channel, command, eventFrame);
					break;

				case SetSpatialPositionCommand position:
					channel.SetPosition(eventFrame, position.Position);
					break;

				case SetSurroundCommand surround:
					channel.SetSurround(eventFrame, surround.Enabled);
					break;

				case SetResonantFilterCommand filter:
					channel.SetFilterParameters(eventFrame,
						new ResonantFilterParameters(filter.Cutoff, filter.Resonance));
					break;

				case SetResonantFilterCutoffCommand cutoff:
					channel.SetFilterCutoff(eventFrame, cutoff.Cutoff);
					break;

				case SetResonantFilterResonanceCommand resonance:
					channel.SetFilterResonance(eventFrame, resonance.Resonance);
					break;

				case SetSourceFrameOffsetCommand offset:
					ApplyNativeSourceFrameOffset(
						channel, offset, "Script virtual native offset");
					break;

				case SetCurrentVoiceDisplacementActionCommand displacement:
					if (channel.CurrentVoice is not null)
						channel.CurrentVoice.SetNewNoteActionOverride(
							displacement.Action switch
							{
								NoteDisplacementAction.Cut => NewNoteAction.Cut,
								NoteDisplacementAction.Continue => NewNoteAction.Continue,
								NoteDisplacementAction.Off => NewNoteAction.Off,
								NoteDisplacementAction.Fade => NewNoteAction.Fade,
								_ => throw new InvalidOperationException(
									$"Unsupported virtual displacement {displacement.Action}."),
							});
					break;

				case ApplyPastNoteActionCommand past:
					if (virtualChannelId.HasValue)
						ApplyPastVirtualNoteAction(
							channel, virtualChannelId.Value, scopedOwner,
							past.Action, eventFrame);
					break;

				default:
					throw new NotSupportedException(
						$"Render command {command.GetType().Name} is not supported on an explicitly targeted virtual channel.");
			}
		}
	}

	/// <summary>Resolve an authored absolute/relative seek against the voice
	/// current at the event deadline, without changing note lifetime.</summary>
	private void ApplyScriptSeek(PlaybackChannelState channel, NoteCommand command, long eventFrame)
	{
		if (channel.CurrentVoice is not PlaybackVoice voice) return;
		if (voice.Sound is IPlaybackSeekableSound seekable)
		{
			long frame = checked(eventFrame - voice.StartFrame);
			// Same frame as the first post-event PCM sample. Native
			// parametric pitch changes must already be reflected in R.
			voice.SynchronizeNativeParametric(eventFrame);
			switch (command)
			{
				case SetPlaybackOffsetCommand offset:
					seekable.SeekTime(_context, voice.SoundState, frame, offset.Offset, relative: false);
					break;
				case SeekPlaybackTimeCommand time:
					seekable.SeekTime(_context, voice.SoundState, frame, time.Time, time.Relative);
					break;
				case SeekSourceFrameCommand source:
					seekable.SeekFrame(_context, voice.SoundState, frame, source.Frame, source.Relative);
					break;
			}
		}
		else if (command is SetPlaybackOffsetCommand legacy)
		{
			// Preserve existing behavior for sounds without a seek capability.
			voice.SoundState.PlaybackOffset = legacy.Offset;
		}
	}

	/// <summary>Legacy native source-frame offset (including tracker Oxx).</summary>
	private void ApplyNativeSourceFrameOffset(
		PlaybackChannelState channel,
		SetSourceFrameOffsetCommand offset,
		string diagnosticOperation)
	{
		if (channel.CurrentVoice is not PlaybackVoice voice
			|| voice.Sound is not ISourceFrameSeekableSound seekable)
			return;
		seekable.SetSourceFrameOffset(
			voice.SoundState, offset.SourceFrameOffset);
		if (seekable.SeekCost == SourceFrameSeekCost.ReplayRequired
			&& offset.SourceFrameOffset > 0)
		{
			ReplayRequiredSeekObserved?.Invoke(
				diagnosticOperation, offset.SourceFrameOffset);
		}
	}

	/// <summary>S7x targets only displaced voices of this scoped virtual identity.</summary>
	private void ApplyPastVirtualNoteAction(
		PlaybackChannelState channel, VirtualChannelIdentity virtualChannelId,
		long? scopedOwner, TrackerPastNoteAction action, long frame)
	{
		for (int i = _virtualVoices.Count - 1; i >= 0; i--)
		{
			PlaybackVoice voice = _virtualVoices[i];
			if (voice.OriginVirtualIdentity != virtualChannelId
				|| voice.OriginScopedVirtualOwner != scopedOwner)
				continue;
			switch (action)
			{
				case TrackerPastNoteAction.Cut:
					voice.AddCutTo(channel.CutTailFor(voice));
					RetireDisplacedVoiceAt(i);
					break;
				case TrackerPastNoteAction.Off:
					voice.ApplyNoteOff(frame, SampleRate);
					break;
				case TrackerPastNoteAction.Fade:
					voice.RequestNoteFade(frame, SampleRate);
					break;
				default:
					throw new InvalidOperationException(
						$"Unsupported virtual past-note action {action}.");
			}
		}
	}

	private void StartControlledPreview(VirtualChannelIdentity channelId,
		StartNoteCommand start, ISound sound, SetExternalPreviewPitchCommand initial)
	{
		double combined = start.PitchMultiplier * start.PlaybackSpeedMultiplier * initial.Factor;
		if (!(combined > 0.0) || !double.IsFinite(combined)
			|| !(start.PitchMultiplier > 0.0) || !double.IsFinite(start.PitchMultiplier)
			|| !initial.Control.TryClaim())
			return;
		StartVirtualNote(GetVirtualChannelState(channelId), start, _nextFrame,
			channelId, null, sound, initial);
	}

	private void StartVirtualNote(
		PlaybackChannelState channel,
		StartNoteCommand start,
		long eventFrame,
		VirtualChannelIdentity? virtualChannelId,
		long? scopedOwner, ISound? preparedSound = null,
		SetExternalPreviewPitchCommand? initialPitch = null)
	{
		// Virtual channels have the same per-note NNA displacement as
		// physical channels. Previous voices retain their original scope
		// after migration to the displaced-voice pool.
		DisplaceCurrentVoice(channel, eventFrame);

		if (ParentSourceIsCut(start.ParentSourceScopes))
			return;
		ISound? sound = preparedSound;
		if (sound is null && (!_soundResolver.TryResolve(start.SourceId, start.Mixdown, out sound)
			|| sound is null))
			return;

		double inheritedPitch = ReadInheritedPitchAt(eventFrame);
		double enclosingPitch = ReadEnclosingSourcePitch(
			start.ParentSourceScopes, eventFrame);
		SoundInvocation? invocation =
			sound.CreateInvocation(
				checked(start.PitchMultiplier * inheritedPitch * enclosingPitch),
				start.PlaybackSpeedMultiplier);
		if (invocation is null)
			return;

		if (start.Volume.HasValue)
			channel.SetNoteVolume(start.Volume.Value);

		// Virtual voices inside a flattened Pattern have the same
		// enclosing logical source-note gain ancestry as physical voices.
		List<FlattenedSourceVolume> ancestors = [];
		if (start.ParentSourceScopes is { } scopes)
			foreach (long scope in scopes)
				if (_sourceVolumes.TryGetValue(scope,
					out FlattenedSourceVolume? controller))
					ancestors.Add(controller);
		List<PlaybackChannelState> enclosingVolumes = [];
		if (start.ParentOverallChannels is { } parents)
			foreach (ParentVolumeChannel parent in parents)
				enclosingVolumes.Add(GetChannelState(parent.Host, parent.Owner));
		PlaybackVoice voice = new(
			invocation.Sound,
			invocation.State,
			invocation.Configuration,
			eventFrame,
			_context.Configuration.OutputChannelCount,
			_context.Configuration.SampleRate,
			channel.FilterParameters,
			channel.NoteVolume,
			channel.OverallVolume,
			_tickClock,
			_nextVoiceModulationSeed++,
			originPhysicalChannel: 0,
			sourceGainMultiplier: start.GainMultiplier,
			enclosingVolumeChannels: enclosingVolumes,
			enclosingSourceVolumes: ancestors,
			inheritedPitch: InheritedPitchAtFrame,
			inheritedPitchAtStart: inheritedPitch,
			initialNotePitchMultiplier: start.PitchMultiplier,
			toneFilters: invocation.ToneFilters,
			eventFilter: start.EventFilterConfiguration,
			enclosingEventFilters: BuildEnclosingEventFilters(ancestors))
		{
			OriginVirtualIdentity = virtualChannelId,
			OriginScopedVirtualOwner = scopedOwner,
			OriginSourceId = start.Mixdown ? ObjectId.None : start.SourceId,
			EditorOriginCallsite = start.EditorOriginCallsite,
			IsPerformed = start.IsPerformed,
		};

		if (initialPitch is not null && !voice.InitializeExternalPreviewPitch(initialPitch))
			return;
		channel.AttachVoice(
			voice,
			eventFrame);
	}

	private void ApplyCommand(
		int physicalChannel,
		PlaybackChannelState channel,
		NoteCommand command,
		long eventFrame,
		TimeSpan eventTime,
		long physicalPlaybackOwner)
	{
		switch (command)
		{
			case BeginFlattenedSourceVolumeCommand begin:
				BeginFlattenedSource(channel, begin, eventFrame, physicalPlaybackOwner, physicalChannel);
				break;

			case ControlFlattenedSourceCommand control:
				_sourceVolumes.TryGetValue(control.ChildScopeId,
					out FlattenedSourceVolume? sourceOwner);
				ApplyFlattenedScopeActionAtFrame(
					control.ChildScopeId, sourceOwner, control.Action, eventFrame);
				break;

			case StartNoteCommand start:
				StartNote(
					physicalChannel,
					channel,
					start,
					eventFrame,
					physicalPlaybackOwner);
				break;

			case SetNoteFilterCommand:
			case SetNoteFilterParametersCommand:
			case SetNoteFilterAssignmentsCommand:
				ApplyCurrentNoteFilterCommand(channel, command, eventFrame);
				break;

			case SetNoteFilterParameterEnvelopeCommand envelope:
				ApplyCurrentNoteFilterEnvelopeCommand(channel, envelope, eventFrame);
				break;

			case SetChannelFilterCommand:
			case SetChannelFilterParametersCommand:
			case SetChannelFilterAssignmentsCommand:
				// Always target the *real physical host* regardless of
				// PhysicalPlaybackOwner/flattened logical note scope.
				ApplyHostFilterCommand(command, physicalChannel, null, null,
					eventFrame, channel);
				break;

            case SetChannelFilterParameterEnvelopeCommand envelope:
                ApplyHostFilterEnvelopeCommand(envelope,
                    physicalChannel, null, null, eventFrame, channel);
                break;

			case NoteCutCommand:
				channel.CutCurrentVoice(eventFrame);
				break;

			case NoteOffCommand:
				channel.CurrentVoice?.ApplyNoteOff(
					eventFrame,
					_context.Configuration.SampleRate);
				CullFinishedCurrentVoice(channel, eventFrame);
				break;

			case SetEnvelopeEnabledCommand envelope:
				channel.CurrentVoice?.SetEnvelopeEnabled(
					envelope.Target,
					eventFrame,
					envelope.Enabled);
				break;

			case SetGlobalVolumeCommand volume:
				SetGlobalVolume(eventFrame, volume.Volume);
				break;

			case AdjustGlobalVolumeCommand adjust:
				AdjustGlobalVolume(
					eventFrame,
					adjust.TrackerUnits);
				break;

			case SetGlobalVolumeSlideCommand slide:
				SetGlobalVolumeSlide(
					physicalChannel,
					eventFrame,
					slide.TicksPerRow ?? _speed,
					slide.TrackerUnitsPerTick,
					physicalPlaybackOwner);
				break;

			case ClearGlobalVolumeSlideCommand:
				ClearGlobalVolumeSlide(
					physicalChannel,
					eventFrame,
					physicalPlaybackOwner);
				break;

			case SetNoteVolumeCommand volume:
				channel.MarkNoteVolumeEvent(eventFrame);
				if (channel.CurrentFlattenedSource is { } source)
				{
					source.Set(eventFrame, volume.Volume);
					channel.CaptureCurrentNoteVolume(volume.Volume);
				}
				else
					channel.SetNoteVolume(volume.Volume);
				break;

			case RememberFlatteningNoteVolumeCommand remembered:
				// Starting a flattened collection is a logical note start,
				// not a modification of an older live physical voice.
				channel.CaptureCurrentNoteVolume(remembered.Volume);
				channel.MarkNoteVolumeEvent(eventFrame);
				break;

			case StartParametricEffectCommand parametric:
				if (parametric.Parameter is
					ParametricEffectParameter.NoteVolume or
					ParametricEffectParameter.PitchLinearUnits)
					{
					if (channel.CurrentVoice is { } current)
					{
						current.BeginNativeParametric(parametric, eventFrame, _activePatternCursorId);
						if (parametric.Parameter == ParametricEffectParameter.NoteVolume)
							channel.MarkNoteVolumeEvent(eventFrame);
					}
				}
				else
					channel.BeginParametric(parametric, eventFrame, _activePatternCursorId);
				break;

			case SetOverallChannelVolumeCommand volume:
				channel.SetOverallVolume(
					eventFrame,
					volume.Volume);
				break;

			case AdjustOverallChannelVolumeCommand adjust:
				channel.AdjustOverallVolume(
					eventFrame,
					adjust.TrackerUnits);
				break;

			case SetOverallChannelVolumeSlideCommand slide:
				channel.SetOverallVolumeSlide(
					eventFrame,
					_tempo,
					slide.TicksPerRow ?? _speed,
					_context.Configuration.SampleRate,
					slide.TrackerUnitsPerTick);
				break;

			case ClearOverallChannelVolumeSlideCommand:
				channel.ClearOverallVolumeSlide(eventFrame);
				break;

			case SetSurroundCommand surround:
				channel.SetSurround(eventFrame, surround.Enabled);
				break;

			case SetSpatialPositionCommand position:
				channel.SetPosition(
					eventFrame,
					position.Position);
				break;

			case AdjustSpatialXCommand adjust:
				channel.AdjustSpatialX(
					eventFrame,
					adjust.DeltaX,
					adjust.MinimumX,
					adjust.MaximumX);
				break;

			case SetSpatialXSlideCommand slide:
				channel.SetSpatialXSlide(
					eventFrame,
					_tempo,
					slide.TicksPerRow ?? _speed,
					_context.Configuration.SampleRate,
					slide.SpatialUnitsPerTick,
					slide.MinimumX,
					slide.MaximumX);
				break;

			case ClearSpatialXSlideCommand:
				channel.ClearSpatialXSlide(eventFrame);
				break;

			case SetResonantFilterCommand filter:
				channel.SetFilterParameters(
					eventFrame,
					new ResonantFilterParameters(
						filter.Cutoff,
						filter.Resonance));
				break;

			case SetResonantFilterCutoffCommand filter:
				channel.SetFilterCutoff(
					eventFrame,
					filter.Cutoff);
				break;

			case SetResonantFilterResonanceCommand filter:
				channel.SetFilterResonance(
					eventFrame,
					filter.Resonance);
				break;

			case SetPlaybackFrequencyCommand frequency:
				channel.CurrentVoice?.SetPlaybackFrequency(
					eventFrame, frequency.Frequency,
					frequency.LocalPitchContextMultiplier);
				break;

			case SeekPlaybackTimeCommand:
			case SeekSourceFrameCommand:
			case SetPlaybackOffsetCommand:
				ApplyScriptSeek(channel, command, eventFrame);
				break;

			case SetSourceFrameOffsetCommand sourceFrameOffset:
				ApplyNativeSourceFrameOffset(
					channel, sourceFrameOffset, "Oxx native offset");
				break;

			case AdjustPitchLinearUnitsCommand adjust:
				channel.CurrentVoice?.AdjustPitchLinearUnits(
					eventFrame,
					adjust.LinearUnits);
				break;

			case AdjustCurrentNoteVolumeCommand adjust:
				if (channel.CurrentFlattenedSource is not null || channel.CurrentVoice is not null)
					channel.MarkNoteVolumeEvent(eventFrame);
				if (channel.CurrentFlattenedSource is { } currentVolumeSource)
				{
					channel.CaptureCurrentNoteVolume(
						currentVolumeSource.Adjust(eventFrame, adjust.TrackerUnits));
				}
				else if (channel.CurrentVoice is not null)
				{
					double volume =
						channel.CurrentVoice.AdjustNoteVolume(
							eventFrame,
							adjust.TrackerUnits);
					channel.CaptureCurrentNoteVolume(volume);
				}
				break;

			case AdjustNoteVolumeCommand adjust:
				channel.MarkNoteVolumeEvent(eventFrame);
				if (channel.CurrentFlattenedSource is { } adjustedVolumeSource)
				{
					channel.CaptureCurrentNoteVolume(
						adjustedVolumeSource.Adjust(eventFrame, adjust.TrackerUnits));
				}
				else if (channel.CurrentVoice is not null)
				{
					double volume =
						channel.CurrentVoice.AdjustNoteVolume(
							eventFrame,
							adjust.TrackerUnits);
					channel.CaptureCurrentNoteVolume(volume);
				}
				else
				{
					channel.SetNoteVolume(
						Math.Clamp(
							channel.NoteVolume
								+ adjust.TrackerUnits / 64.0,
							0.0,
							1.0));
				}
				break;

			case SetTonePortamentoCommand tonePortamento:
				if (channel.CurrentFlattenedSource is { } flattenedPitch)
				{
					// A flattened Pattern is one logical note with a live
					// pitch baseline shared by its existing and future
					// descendants, not a single PlaybackVoice.
					RecomposeFlattenedDescendantPitch(
						flattenedPitch.ScopeId, eventFrame);
					flattenedPitch.SetTonePortamento(
						eventFrame, tonePortamento.TicksPerRow ?? _speed,
						tonePortamento.LinearUnitsPerTick,
						tonePortamento.TargetNote?.PitchMultiplier,
						tonePortamento.Glissando, tonePortamento.Instant);
				}
				else
				{
					if (channel.CurrentVoice is null
						&& tonePortamento.TargetNote is not null)
					{
						StartNote(
							physicalChannel, channel,
							tonePortamento.TargetNote, eventFrame,
							physicalPlaybackOwner);
					}
					channel.CurrentVoice?.SetTonePortamento(
						eventFrame, _tempo,
						tonePortamento.TicksPerRow ?? _speed,
						_context.Configuration.SampleRate,
						tonePortamento.LinearUnitsPerTick,
						tonePortamento.TargetNote?.PitchMultiplier,
						tonePortamento.Glissando, tonePortamento.Instant);
				}
				break;

			case ClearTonePortamentoCommand:
				if (channel.CurrentFlattenedSource is { } clearedPitch)
				{
					RecomposeFlattenedDescendantPitch(clearedPitch.ScopeId, eventFrame);
					clearedPitch.ClearTonePortamento(eventFrame);
				}
				else
					channel.CurrentVoice?.ClearTonePortamento(eventFrame);
				break;

			case SetPitchSlideCommand slide:
				channel.CurrentVoice?.SetPitchSlide(
					eventFrame,
					_tempo,
					slide.TicksPerRow ?? _speed,
					_context.Configuration.SampleRate,
					slide.LinearUnitsPerTick);
				break;

			case ClearPitchSlideCommand:
				channel.CurrentVoice?.ClearPitchSlide(eventFrame);
				break;

			case SetNoteVolumeSlideCommand slide:
				if (channel.CurrentFlattenedSource is not null || channel.CurrentVoice is not null)
					channel.MarkNoteVolumeEvent(eventFrame);
				if (channel.CurrentFlattenedSource is { } slidingVolumeSource)
					slidingVolumeSource.Slide(eventFrame,
						slide.TicksPerRow ?? _speed, slide.TrackerUnitsPerTick);
				else
					channel.CurrentVoice?.SetNoteVolumeSlide(
						eventFrame,
						_tempo,
						slide.TicksPerRow ?? _speed,
						_context.Configuration.SampleRate,
						slide.TrackerUnitsPerTick);
				break;

			case ClearNoteVolumeSlideCommand:
				if (channel.CurrentFlattenedSource is { } clearedVolumeSource)
					channel.CaptureCurrentNoteVolume(clearedVolumeSource.Clear(eventFrame));
				else if (channel.CurrentVoice is not null)
				{
					double volume =
						channel.CurrentVoice.ClearNoteVolumeSlide(eventFrame);
					channel.CaptureCurrentNoteVolume(volume);
				}
				break;

			case SetTremorCommand tremor:
				channel.SetTremor(
					eventFrame,
					_tempo,
					tremor.TicksPerRow ?? _speed,
					_context.Configuration.SampleRate,
					tremor.OnTicks,
					tremor.OffTicks);
				break;

			case ClearTremorCommand:
				channel.ClearTremor();
				break;

			case SetPanbrelloWaveformCommand waveform:
				channel.SetPanbrelloWaveform(
					eventFrame,
					waveform.Waveform);
				break;

			case SetPanbrelloCommand panbrello:
				channel.SetPanbrello(
					eventFrame,
					_tempo,
					panbrello.TicksPerRow ?? _speed,
					_context.Configuration.SampleRate,
					panbrello.Speed,
					panbrello.Depth,
					panbrello.Waveform);
				break;

			case ClearPanbrelloCommand:
				channel.ClearPanbrello(eventFrame);
				break;

			case RetriggerCurrentVoiceCommand retrigger:
				if (channel.CurrentVoice is null)
				{
					if (channel.LastNote is { } remembered
						&& channel.CurrentFlattenedSource is null
						&& !_retiredPhysicalScopes.Contains(physicalPlaybackOwner)
						&& RecallParentsAreLive(remembered.Start.ParentSourceScopes))
					{
						StartNote(physicalChannel, channel, remembered.Start with { Volume = null },
							eventFrame, physicalPlaybackOwner, remembered);
						if (channel.CurrentVoice is { } recalled)
						{
							recalled.RestoreRetriggerBaseVolume(remembered.BaseVolume);
							recalled.ApplyRetriggerVolume(eventFrame, retrigger.VolumeTransform);
							channel.CaptureCurrentNoteVolume(recalled.GetRememberedNoteVolume(eventFrame));
							channel.MarkNoteVolumeEvent(eventFrame);
						}
					}
				}
				else
				{
					PlaybackVoice voice = channel.CurrentVoice;
					voice.AddCutTo(channel.CutTailFor(voice));

					voice.ApplyRetriggerVolume(eventFrame, retrigger.VolumeTransform);
					channel.CaptureCurrentNoteVolume(voice.GetRememberedNoteVolume(eventFrame));
					channel.MarkNoteVolumeEvent(eventFrame);

					voice.Retrigger(eventFrame);
					if (voice.Sound is ISourceFrameSeekableSound retriggerSeekable
						&& retriggerSeekable.SeekCost == SourceFrameSeekCost.ReplayRequired)
						ReplayRequiredSeekObserved?.Invoke("Qxy retrigger", 0);
				}
				break;

			case SetArpeggioCommand arpeggio:
				channel.CurrentVoice?.SetArpeggio(
					eventFrame,
					_tempo,
					_context.Configuration.SampleRate,
					arpeggio.FirstSemitones,
					arpeggio.SecondSemitones);
				break;

			case ClearArpeggioCommand:
				channel.CurrentVoice?.ClearArpeggio(eventFrame);
				break;

			case SetTremoloCommand tremolo:
				channel.CurrentVoice?.SetTremolo(
					eventFrame,
					eventTime,
					_tempo,
					_context.Configuration.SampleRate,
					tremolo.Speed,
					tremolo.Depth,
					tremolo.Waveform);
				break;

			case ClearTremoloCommand:
				channel.CurrentVoice?.ClearTremolo(
					eventFrame,
					eventTime);
				break;

			case SetVibratoCommand vibrato:
				channel.CurrentVoice?.SetVibrato(
					eventFrame,
					eventTime,
					_tempo,
					_context.Configuration.SampleRate,
					vibrato.Speed,
					vibrato.Depth,
					vibrato.Waveform,
					vibrato.DepthScale);
				break;

			case ClearPitchModulationCommand:
				channel.CurrentVoice?.ClearPitchModulation(
					eventFrame,
					eventTime);
				break;

			case ApplyPastNoteActionCommand pastNote:
				ApplyPastNoteAction(
					physicalChannel,
					channel,
					pastNote.Action,
					eventFrame,
					physicalPlaybackOwner);
				ApplyPastFlattenedSources(physicalChannel, physicalPlaybackOwner,
					pastNote.Action, eventFrame);
				break;

			case SetCurrentVoiceDisplacementActionCommand displacement:
				if (channel.CurrentVoice is not null)
				{
					NewNoteAction action =
						displacement.Action switch
						{
							NoteDisplacementAction.Cut =>
								NewNoteAction.Cut,
							NoteDisplacementAction.Continue =>
								NewNoteAction.Continue,
							NoteDisplacementAction.Off =>
								NewNoteAction.Off,
							NoteDisplacementAction.Fade =>
								NewNoteAction.Fade,
							_ => throw new InvalidOperationException(
								$"Unsupported displacement action {displacement.Action}."),
						};

					channel.CurrentVoice.SetNewNoteActionOverride(action);
				}
				break;

			case SetTempoCommand tempo:
				SetBaselineTempo(
					eventFrame,
					tempo.TicksPerDiachron);
				break;

			case SetTempoRampCommand ramp:
				SetTempoRamp(
					eventFrame,
					ramp.EndingTempo,
					ramp.TrackerTicks);
				break;
			case SetSpeedCommand:
				// PatternNoteProcessor has already baked speed into event timing.
				break;

			default:
				throw new NotSupportedException(
					$"Render command {command.GetType().Name} is not implemented yet.");
		}
	}

	private void ApplyGlobalCommand(
		NoteCommand command,
		long eventFrame)
	{
		switch (command)
		{
			case StartParametricEffectCommand effect:
				if (effect.Parameter != ParametricEffectParameter.GlobalVolume)
					throw new NotSupportedException(
						"Channel parametric effect needs a physical target.");
				ActiveParametricEffect active = new(
					effect, eventFrame, _context.Configuration.SampleRate, _tickClock)
					{ OwnerId = _activePatternCursorId };
				_globalOperators.Add(active.Operator);
				_nativeGlobal.Add(active);
				break;

			case SetTempoCommand tempo:
				SetBaselineTempo(
					eventFrame,
					tempo.TicksPerDiachron);
				break;

			case SetTempoRampCommand ramp:
				SetTempoRamp(
					eventFrame,
					ramp.EndingTempo,
					ramp.TrackerTicks);
				break;
			case SetSpeedCommand speed:
				_speed = speed.TicksPerRow;
				break;

			case SetGlobalVolumeCommand volume:
				SetGlobalVolume(eventFrame, volume.Volume);
				break;
		}
	}


	/// <summary>Mutate the sole current logical note, not a channel-memory
	/// slot and never displaced NNA or previous released notes. A flattened
	/// instigator has many descendants but one controlling scope.</summary>
	/// <summary>Apply one selection or atomic parameter batch to the
	/// actual output host. The per-owner playback-channel memory is *not*
	/// the channel Filter identity; child cancellation has no rollback.</summary>
	private void ApplyHostFilterCommand(NoteCommand command,
		int? physicalHost, VirtualChannelIdentity? virtualId, long? scopedOwner,
		long eventFrame, PlaybackChannelState logicalChannel)
	{
		try
		{
			if (physicalHost is null && virtualId is null)
				throw new ArgumentException("No real physical or virtual host target.");
			ChannelOutputFilterState? previous;
			if (physicalHost is int host)
				_physicalOutputFilters.TryGetValue(host, out previous);
			else if (scopedOwner is long owner)
				_scopedVirtualOutputFilters.TryGetValue(
					(owner, virtualId!.Value), out previous);
			else
				_targetedVirtualOutputFilters.TryGetValue(virtualId!.Value, out previous);

			ChannelOutputFilterState? prepared;
			IReadOnlyList<FilterAssignmentRuntimeAction> actions = [];
			switch (command)
			{
				case SetChannelFilterCommand selection:
					FilterInstance? selectedUse = selection.Configuration;
					if (selection.FilterDefinitionId is ObjectId selected
						&& (selected.IsNone
							|| selectedUse is null
							|| selectedUse.DefinitionId != selected))
						throw new ArgumentException(
							"Selected channel Filter ID is unavailable or mismatched.");
					// Every explicit select starts a *fresh* DSP history;
					// clearing discards only this host's state.
					prepared = selectedUse is null ? null
						: new ChannelOutputFilterState(selectedUse,
							SampleRate, OutputChannelCount);
					break;
				case SetChannelFilterParametersCommand update:
					if (previous is null)
						throw new InvalidOperationException(
							"No channel-output Filter selected on the target host.");
					prepared = previous.PrepareParameterUpdate(
						update.StageId, update.Assignments, eventFrame);
					break;
				case SetChannelFilterAssignmentsCommand text:
					if (previous is null)
						throw new InvalidOperationException(
							"No channel-output Filter selected for assignments.");
					prepared = previous.PrepareTextUpdate(text.Text, eventFrame);
					if (FilterAssignmentNames is not null)
						actions = FilterAssignmentEnvelopeText.ResolveRuntimeActions(
							previous.SnapshotConfiguration(), text.Text, FilterAssignmentNames);
					break;
				default:
					throw new InvalidOperationException(
						"Unexpected channel Filter command.");
			}
			if (physicalHost is int physical)
			{
				if (prepared is null) _physicalOutputFilters.Remove(physical);
				else _physicalOutputFilters[physical] = prepared;
			}
			else if (scopedOwner is long scope)
			{
				if (prepared is null)
					_scopedVirtualOutputFilters.Remove((scope, virtualId!.Value));
				else _scopedVirtualOutputFilters[(scope, virtualId!.Value)] = prepared;
			}
			else
			{
				if (prepared is null) _targetedVirtualOutputFilters.Remove(virtualId!.Value);
				else _targetedVirtualOutputFilters[virtualId!.Value] = prepared;
			}
			if (command is SetChannelFilterCommand)
				ClearHostCompletionActions(physicalHost, virtualId, scopedOwner);
			// Reuse the typed channel parameter-Envelope command: each
			// accepted binding is prepared from a frozen curve and published
			// to the correct physical/scoped host at this command's frame.
			foreach (FilterAssignmentRuntimeAction action in actions)
				if (action.EnvelopeId.HasValue ||
					(previous?.HasParameterEnvelope(
						action.StageId, action.ParameterName) ?? false))
					ApplyHostFilterEnvelopeCommand(
						new SetChannelFilterParameterEnvelopeCommand(
							action.StageId, action.ParameterName, action.EnvelopeId),
						physicalHost, virtualId, scopedOwner, eventFrame,
						logicalChannel, action.CompletionAction);
		}
		catch (Exception failure) when (failure is ArgumentException
			or InvalidOperationException or KeyNotFoundException or OverflowException)
		{
			if (command is not SetChannelFilterAssignmentsCommand)
				ChannelFilterCommandRejected?.Invoke(failure.Message);
		}
	}

    /// <summary>One actual host owns this envelope across unrelated
    /// note starts, note releases, and flattened-child completion.</summary>
    private void ApplyHostFilterEnvelopeCommand(
        SetChannelFilterParameterEnvelopeCommand command,
        int? physicalHost, VirtualChannelIdentity? virtualId, long? scopedOwner, long frame,
        PlaybackChannelState logicalChannel,
        FilterEnvelopeCompletionAction completionAction = FilterEnvelopeCompletionAction.None)
    {
        try
        {
            ChannelOutputFilterState? previous;
            if (physicalHost is int host)
                _physicalOutputFilters.TryGetValue(host, out previous);
            else if (scopedOwner is long scope)
                _scopedVirtualOutputFilters.TryGetValue(
                    (scope, virtualId!.Value), out previous);
            else if (virtualId is VirtualChannelIdentity id)
                _targetedVirtualOutputFilters.TryGetValue(id, out previous);
            else
                throw new ArgumentException("No host for channel Filter Envelope.");
            if (previous is null)
                throw new InvalidOperationException(
                    "No channel-output Filter selected for parameter envelope.");
            IEnvelopeCurve? curve = ResolveFilterEnvelope(command.EnvelopeId);
            ChannelOutputFilterState prepared = previous.PrepareParameterEnvelopeUpdate(
                command.StageId, command.ParameterName, curve, frame);
            if (physicalHost is int physical)
                _physicalOutputFilters[physical] = prepared;
            else if (scopedOwner is long owner)
                _scopedVirtualOutputFilters[(owner, virtualId!.Value)] = prepared;
            else
                _targetedVirtualOutputFilters[virtualId!.Value] = prepared;

            // The persistent numeric Envelope above stays owned by its host.
            // The separate action follower belongs to the exact current
            // logical voice/controller, or has no target if there is none.
            FilterStageDefinition stage = previous.SnapshotConfiguration()
                .Definition.GetStage(command.StageId);
            string parameter = FilterCatalogue.GetParameters(stage.Kind)
                .First(d => string.Equals(d.Name, command.ParameterName,
                    StringComparison.OrdinalIgnoreCase)).Name.ToUpperInvariant();
            HostCompletionKey key = new(
                physicalHost, virtualId, scopedOwner, command.StageId, parameter);
            _hostCompletionActions.Remove(key);
            if (curve is not null
                && completionAction != FilterEnvelopeCompletionAction.None)
            {
                FlattenedSourceVolume? scope = logicalChannel.CurrentFlattenedSource;
                PlaybackVoice? voice = scope is null ? logicalChannel.CurrentVoice : null;
                if (scope is not null || voice is not null)
                {
                    EnvelopePlaybackState follower = new(curve, frame, SampleRate);
                    HostCompletionBinding binding = new(
                        follower, frame, completionAction, voice, scope);
                    UpdateHostActionRelease(binding);
                    _hostCompletionActions[key] = binding;
                    _hasNoteFilterCompletionActions = true;
                }
            }
        }
        catch (Exception error) when (error is ArgumentException
            or InvalidOperationException or KeyNotFoundException
            or OverflowException)
        {
            ChannelFilterCommandRejected?.Invoke(error.Message);
        }
    }

	private void ApplyCurrentNoteFilterEnvelopeCommand(
		PlaybackChannelState channel,
		SetNoteFilterParameterEnvelopeCommand command, long frame,
		FilterEnvelopeCompletionAction completionAction = FilterEnvelopeCompletionAction.None)
	{
		if (channel.CurrentFlattenedSource is FlattenedSourceVolume controller)
		{
			try
			{
				string parameter = controller.ValidateParameterEnvelope(
					command.StageId, command.ParameterName);
				IEnvelopeCurve? resolved = ResolveNoteFilterEnvelope(command);
				// Preflight the parameter and every descendant's release-aware
				// initial sample before publishing any scope-wide binding.
				FilterParameterDescriptor descriptor = FilterCatalogue.GetParameters(
					controller.EventFilterConfiguration!.Definition
						.GetStage(command.StageId).Kind).First(p =>
							string.Equals(p.Name, parameter,
								StringComparison.OrdinalIgnoreCase));
				List<(PlaybackVoice Voice, EnvelopePlaybackState? State)> updates = [];
				foreach (PlaybackVoice descendant in CollectFlattenedDescendants(controller.ScopeId))
				{
					EnvelopePlaybackState? state = descendant.PrepareEnclosingEnvelopeBinding(
						controller, resolved, frame);
					if (state is not null)
						descriptor.Normalize(FilterParameterValue.FromNumber(
							state.GetValue(frame)));
					updates.Add((descendant, state));
				}
				if (resolved is not null && updates.Count == 0)
				{
					EnvelopePlaybackState sample = new(resolved, frame, SampleRate);
					descriptor.Normalize(FilterParameterValue.FromNumber(
						sample.GetValue(frame)));
				}
				controller.PublishParameterEnvelope(
					command.StageId, parameter, resolved, frame, completionAction);
				TrackFlattenedCompletionOwner(controller);
				foreach (var update in updates)
					update.Voice.PublishEnclosingEnvelopeBinding(
						controller, command.StageId, parameter, update.State);
			}
			catch (Exception error) when (error is ArgumentException
				or InvalidOperationException or KeyNotFoundException
				or OverflowException)
			{
				NoteFilterCommandRejected?.Invoke(error.Message);
			}
			return;
		}
		if (channel.CurrentVoice is not PlaybackVoice voice)
		{
			NoteFilterCommandRejected?.Invoke(
				"No current note for Filter parameter envelope.");
			return;
		}
		try
		{
			IEnvelopeCurve? curve = ResolveNoteFilterEnvelope(command);
			voice.SetEventFilterParameterEnvelope(
				command.StageId, command.ParameterName, curve, frame,
				completionAction);
			if (curve is not null && completionAction != FilterEnvelopeCompletionAction.None)
				_hasNoteFilterCompletionActions = true;
		}
		catch (Exception error) when (error is ArgumentException
			or InvalidOperationException or KeyNotFoundException
			or OverflowException)
		{
			NoteFilterCommandRejected?.Invoke(error.Message);
		}
	}

	private IEnvelopeCurve? ResolveNoteFilterEnvelope(
		SetNoteFilterParameterEnvelopeCommand command)
        => ResolveFilterEnvelope(command.EnvelopeId);

    private IEnvelopeCurve? ResolveFilterEnvelope(ObjectId? envelopeId)
	{
		if (envelopeId is not ObjectId id) return null;
		if (id.IsNone || NoteFilterEnvelopeResolver is null
			|| !NoteFilterEnvelopeResolver.TryResolve(id, out IEnvelopeCurve? curve)
			|| curve is null)
			throw new ArgumentException(
				$"Unknown or unavailable Filter Envelope {id.Value}.");
		return curve;
	}

	private List<PlaybackVoice> CollectFlattenedDescendants(long scopeId)
	{
		List<PlaybackVoice> result = [];
		HashSet<PlaybackVoice> seen = [];
		void Consider(PlaybackVoice? voice)
		{
			if (voice is not null && seen.Add(voice)
				&& VoiceBelongsToFlattenedSource(voice, scopeId))
				result.Add(voice);
		}
		foreach (PlaybackChannelState channel in _channels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			Consider(channel.CurrentVoice);
		foreach (PlaybackVoice voice in _virtualVoices)
			Consider(voice);
		return result;
	}

	/// <summary>Validate candidate Note Filter DSP without publishing it.
	/// Runtime text uses this only at the note/control boundary. A single
	/// sample-rate-unsupported field cannot prevent valid siblings from
	/// applying, even for a flattened logical note with multiple descendants.</summary>
	private bool CanPrepareNoteTextCandidate(
		FlattenedSourceVolume? controller, PlaybackVoice? current,
		FilterInstance candidate)
	{
		try
		{
			if (controller is null)
			{
				current!.PrepareEventFilterUpdate(candidate);
			}
			else
			{
				List<PlaybackVoice> descendants =
					CollectFlattenedDescendants(controller.ScopeId);
				if (descendants.Count == 0)
				{
					// Also validate a logical source whose first nested voice
					// has not started yet, at the actual output sample rate.
					_ = new StreamingFilterChain(
						new FilterChain([candidate]), SampleRate, OutputChannelCount);
				}
				foreach (PlaybackVoice voice in descendants)
				{
					FilterChain? layers = BuildEnclosingEventFilters(
						voice.EnclosingSourceVolumes, controller, candidate);
					voice.PrepareEnclosingEventFilterUpdate(layers);
				}
			}
			return true;
		}
		catch (Exception error) when (error is ArgumentException
			or InvalidOperationException or NotSupportedException
			or KeyNotFoundException or OverflowException)
		{
			return false;
		}
	}

	private void ApplyCurrentNoteFilterCommand(
		PlaybackChannelState channel, NoteCommand command, long eventFrame)
	{
		FlattenedSourceVolume? controller = channel.CurrentFlattenedSource;
		PlaybackVoice? current = controller is null ? channel.CurrentVoice : null;
		if (controller is null && current is null)
		{
			NoteFilterCommandRejected?.Invoke("no current note on target channel");
			return;
		}
		try
		{
			FilterInstance? previous = controller is null
				? current!.GetEventFilterConfiguration()
				: controller.EventFilterConfiguration?.Clone();
			FilterInstance? candidate;
			IReadOnlyList<FilterAssignmentRuntimeAction> actions = [];
			switch (command)
			{
				case SetNoteFilterCommand selection:
					if (selection.FilterDefinitionId.HasValue
						&& (selection.Configuration is null
							|| selection.Configuration.DefinitionId
								!= selection.FilterDefinitionId.Value))
					{
						NoteFilterCommandRejected?.Invoke(
							"selected Filter ID is unavailable or mismatched");
						return;
					}
					candidate = selection.Configuration?.Clone();
					break;
				case SetNoteFilterParametersCommand parameters:
					if (previous is null)
					{
						NoteFilterCommandRejected?.Invoke(
							"no event Filter selected for current note");
						return;
					}
					candidate = previous.Clone();
					candidate.SetStageParameters(parameters.StageId,
						parameters.Assignments);
					break;
				case SetNoteFilterAssignmentsCommand text:
					if (previous is null)
					{
						NoteFilterCommandRejected?.Invoke(
							"no event Filter selected for assignments");
						return;
					}
					candidate = FilterAssignmentText.ApplyValidToClone(previous, text.Text,
                        trial => CanPrepareNoteTextCandidate(controller, current, trial));
					if (FilterAssignmentNames is not null)
						actions = FilterAssignmentEnvelopeText.ResolveRuntimeActions(
							previous, text.Text, FilterAssignmentNames);
					if (candidate.Revision == previous.Revision
                        && !actions.Any(action => action.EnvelopeId.HasValue
                            || (controller is null
                                ? current!.HasEventFilterParameterEnvelope(
                                    action.StageId, action.ParameterName)
                                : controller.ParameterEnvelopes.ContainsKey(
                                    (action.StageId, action.ParameterName.ToUpperInvariant())))))
						return; // no valid effective edits: preserve histories
					break;
				default:
					throw new InvalidOperationException(
						"Unexpected note Filter command.");
			}
			if (controller is null)
			{
				var prepared = current!.PrepareEventFilterUpdate(candidate);
				current.PublishEventFilterUpdate(
					prepared.Configuration, prepared.State);
				if (command is SetNoteFilterCommand)
					current.ClearEventFilterParameterEnvelopes();
				foreach (FilterAssignmentRuntimeAction action in actions)
					if (action.EnvelopeId.HasValue ||
						current!.HasEventFilterParameterEnvelope(
							action.StageId, action.ParameterName))
						ApplyCurrentNoteFilterEnvelopeCommand(channel,
							new SetNoteFilterParameterEnvelopeCommand(
								action.StageId, action.ParameterName, action.EnvelopeId),
							eventFrame, action.CompletionAction);
				return;
			}

			// All descendants, including existing voices displaced by NNA,
			// must be prepared before publishing the logical scope change.
			// They are owned by this exact scope, not by the physical host.
			List<(PlaybackVoice Voice, StreamingFilterChain? State)> updates = [];
			HashSet<PlaybackVoice> seen = [];
			void Consider(PlaybackVoice? voice)
			{
				if (voice is null || !seen.Add(voice)
					|| !VoiceBelongsToFlattenedSource(voice, controller.ScopeId))
					return;
				FilterChain? layers = BuildEnclosingEventFilters(
					voice.EnclosingSourceVolumes, controller, candidate);
				StreamingFilterChain? prepared =
					voice.PrepareEnclosingEventFilterUpdate(layers);
				updates.Add((voice, prepared));
			}
			foreach (PlaybackChannelState state in _channels.Values)
				Consider(state.CurrentVoice);
			foreach (PlaybackChannelState state in _scopedVirtualChannels.Values)
				Consider(state.CurrentVoice);
			foreach (PlaybackChannelState state in _targetedVirtualChannels.Values)
				Consider(state.CurrentVoice);
			foreach (PlaybackVoice voice in _virtualVoices)
				Consider(voice);
			controller.PublishEventFilterConfiguration(candidate);
			if (command is SetNoteFilterCommand)
				controller.ClearParameterEnvelopes();
			foreach (var update in updates)
			{
				update.Voice.PublishEnclosingEventFilterUpdate(update.State);
				if (command is SetNoteFilterCommand)
					update.Voice.ClearEnclosingEnvelopeBindings(controller);
			}
			foreach (FilterAssignmentRuntimeAction action in actions)
				if (action.EnvelopeId.HasValue ||
					controller.ParameterEnvelopes.ContainsKey(
						(action.StageId, action.ParameterName.ToUpperInvariant())))
					ApplyCurrentNoteFilterEnvelopeCommand(channel,
						new SetNoteFilterParameterEnvelopeCommand(
							action.StageId, action.ParameterName, action.EnvelopeId),
						eventFrame, action.CompletionAction);
		}
		catch (Exception exception) when (exception is ArgumentException
			or InvalidOperationException or KeyNotFoundException
			or OverflowException)
		{
			if (command is not SetNoteFilterAssignmentsCommand)
			NoteFilterCommandRejected?.Invoke(exception.Message);
		}
	}

	private void BeginFlattenedSource(PlaybackChannelState channel,
		BeginFlattenedSourceVolumeCommand begin, long frame, long owner, int host)
	{
		if (_sourceVolumes.ContainsKey(begin.ChildScopeId))
			throw new InvalidOperationException(
				"Flattened scope already has a volume controller.");
		channel.SynchronizeContinuousState(frame);
		if (channel.CurrentFlattenedSource is { } previous)
		{
			channel.CaptureCurrentNoteVolume(previous.Read(frame));
			RememberDisplacedFlattenedSource(previous, owner, host);
		}
		else if (channel.CurrentVoice is not null)
			channel.CaptureCurrentNoteVolume(
				channel.CurrentVoice.GetRememberedNoteVolume(frame));
		DisplaceCurrentVoice(channel, frame);
		channel.ResetPanbrelloOffsetForNewNote();
		FlattenedSourceVolume source = new(begin.ChildScopeId,
			begin.InitialVolume, _tickClock,
			_context.Configuration.SampleRate,
			begin.EventFilterConfiguration,
			begin.InitialPitchMultiplier,
			begin.EditorOriginCallsite);
		_sourceVolumes.Add(begin.ChildScopeId, source);
		channel.CurrentFlattenedSource = source;
		channel.LastNote = null;
		channel.CaptureCurrentNoteVolume(begin.InitialVolume);
		channel.MarkNoteVolumeEvent(frame);
	}

	private static FilterChain? BuildEnclosingEventFilters(
		IReadOnlyList<FlattenedSourceVolume> ancestors,
		FlattenedSourceVolume? replaced = null,
		FilterInstance? proposed = null)
	{
		// ParentSourceScopes are outer-to-inner. Each descendant's own
		// note Filter is processed before logical instigator filters;
		// therefore inherit innermost scope first. No DSP histories are
		// shared across different descendant voices.
		List<FilterInstance> layers = [];
		for (int i = ancestors.Count - 1; i >= 0; i--)
			{
				FilterInstance? filter = ReferenceEquals(ancestors[i], replaced)
					? proposed : ancestors[i].EventFilterConfiguration;
				if (filter is not null)
					layers.Add(filter);
			}
		return layers.Count == 0 ? null : new FilterChain(layers);
	}

	/// <summary>New descendants need the parent pitch at their actual
	/// start frame for tone selection, not merely a future modulation curve.
	/// The same scope ratios remain live on the voice for later retuning.</summary>
	private double ReadEnclosingSourcePitch(
		IReadOnlyList<long>? sourceScopes, long frame)
	{
		double pitch = 1.0;
		if (sourceScopes is null)
			return pitch;
		foreach (long scopeId in sourceScopes)
		{
			if (!_sourceVolumes.TryGetValue(scopeId,
				out FlattenedSourceVolume? source))
				throw new InvalidOperationException(
					"Flattened pitch controller was not activated before its descendant.");
			pitch *= source.ReadPitchRatio(frame);
		}
		if (!(pitch > 0.0) || !double.IsFinite(pitch))
			throw new InvalidOperationException(
				"Nested flattened pitch product must be positive and finite.");
		return pitch;
	}

	/// <summary>Split descendant pitch integration at an enclosing source
	/// retuning boundary. Displaced/NNA and virtual voices retain their own
	/// source scope and are never retuned merely by sharing a physical host.</summary>
	private void RecomposeFlattenedDescendantPitch(long scopeId, long frame)
	{
		HashSet<PlaybackVoice> seen = [];
		void Visit(PlaybackVoice? voice)
		{
			if (voice is null || !seen.Add(voice)
				|| !VoiceBelongsToFlattenedSource(voice, scopeId))
				return;
			voice.RecomposeEnclosingPitch(frame);
		}
		foreach (PlaybackChannelState state in _channels.Values)
			Visit(state.CurrentVoice);
		foreach (PlaybackChannelState state in _scopedVirtualChannels.Values)
			Visit(state.CurrentVoice);
		foreach (PlaybackChannelState state in _targetedVirtualChannels.Values)
			Visit(state.CurrentVoice);
		foreach (PlaybackVoice voice in _virtualVoices)
			Visit(voice);
	}

	private double ReadInheritedPitchAt(long frame)
	{
		double value = InheritedPitchAtFrame?.Invoke(frame) ?? 1.0;
		if (!(value > 0.0) || !double.IsFinite(value))
			throw new InvalidOperationException(
				"Private parent pitch modulation must be positive and finite.");
		return value;
	}

	private bool ParentSourceIsCut(IReadOnlyList<long>? parentScopes)
	{
		if (parentScopes is null) return false;
		foreach (long scopeId in parentScopes)
			if (_sourceVolumes.TryGetValue(scopeId, out FlattenedSourceVolume? scope)
				&& scope.IsCut)
				return true;
		return false;
	}

	private bool RecallParentsAreLive(IReadOnlyList<long>? scopes)
	{
		if (scopes is null) return true;
		foreach (long scope in scopes)
			if (!_sourceVolumes.TryGetValue(scope, out FlattenedSourceVolume? parent) || parent.IsCut)
				return false;
		return true;
	}

	private void StartNote(
		int physicalChannel,
		PlaybackChannelState channel,
		StartNoteCommand start,
		long eventFrame,
		long physicalPlaybackOwner,
		PlaybackChannelState.RetriggerMemory? recall = null)
	{
		if (ParentSourceIsCut(start.ParentSourceScopes))
			return;
		channel.SynchronizeContinuousState(eventFrame);

		if (channel.CurrentFlattenedSource is { } previousSource)
		{
			channel.CaptureCurrentNoteVolume(previousSource.Read(eventFrame));
			RememberDisplacedFlattenedSource(previousSource, physicalPlaybackOwner, physicalChannel);
		}
		else if (channel.CurrentVoice is not null)
			channel.CaptureCurrentNoteVolume(
				channel.CurrentVoice.GetRememberedNoteVolume(eventFrame));
		channel.CurrentFlattenedSource = null;

		DisplaceCurrentVoice(channel, eventFrame);
		channel.ResetPanbrelloOffsetForNewNote();
		channel.LastNote = null;

		double inheritedPitch = ReadInheritedPitchAt(eventFrame);
		double enclosingPitch = ReadEnclosingSourcePitch(
			start.ParentSourceScopes, eventFrame);
		SoundInvocation? invocation;
		if (recall is { } remembered)
		{
			// Already selected Instrument tone: bind fresh terminal state,
			// without executing a possibly stateful tone selector again.
			SoundInvocation? fresh = remembered.Sound.CreateInvocation(
				remembered.BoundPitch * inheritedPitch * enclosingPitch, remembered.Speed);
			invocation = fresh is null ? null : new SoundInvocation(
				fresh.Sound, fresh.State, remembered.Configuration, remembered.ToneFilters);
		}
		else
		{
			if (!_soundResolver.TryResolve(start.SourceId, start.Mixdown, out ISound? sound)
				|| sound is null)
				return;
			invocation = sound.CreateInvocation(
				checked(start.PitchMultiplier * inheritedPitch * enclosingPitch),
				start.PlaybackSpeedMultiplier);
		}
		if (invocation is null)
			return;

		// Direct volume is part of this note start. A source which cannot
		// actually start must not seed the channel volume for a later note.
		if (start.Volume.HasValue)
			channel.SetNoteVolume(start.Volume.Value);

		List<PlaybackChannelState> enclosingVolumes = [];
		if (start.ParentOverallChannels is { } parents)
			foreach (ParentVolumeChannel parent in parents)
				enclosingVolumes.Add(GetChannelState(parent.Host, parent.Owner));
		List<FlattenedSourceVolume> enclosingSources = [];
		if (start.ParentSourceScopes is { } sourceScopes)
			foreach (long sourceScope in sourceScopes)
			{
				if (!_sourceVolumes.TryGetValue(sourceScope,
					out FlattenedSourceVolume? sourceController))
					throw new InvalidOperationException(
						"Flattened source controller was not activated before its child note.");
				enclosingSources.Add(sourceController);
			}
		PlaybackVoice voice = new(
			invocation.Sound,
			invocation.State,
			invocation.Configuration,
			eventFrame,
			_context.Configuration.OutputChannelCount,
			_context.Configuration.SampleRate,
			channel.FilterParameters,
			channel.NoteVolume,
			channel.OverallVolume,
			_tickClock,
			_nextVoiceModulationSeed++,
			physicalChannel,
			sourceGainMultiplier: start.GainMultiplier,
			originPhysicalPlaybackOwner: physicalPlaybackOwner,
			enclosingVolumeChannels: enclosingVolumes,
			enclosingSourceVolumes: enclosingSources,
			inheritedPitch: InheritedPitchAtFrame,
			inheritedPitchAtStart: inheritedPitch,
			initialNotePitchMultiplier: start.PitchMultiplier,
			toneFilters: invocation.ToneFilters,
			eventFilter: start.EventFilterConfiguration,
			enclosingEventFilters: BuildEnclosingEventFilters(enclosingSources));

		voice.OriginSourceId = start.Mixdown ? ObjectId.None : start.SourceId;
		voice.EditorOriginCallsite = start.EditorOriginCallsite;
		voice.IsPerformed = start.IsPerformed;
		voice.OriginPatternCursorId = _activePatternCursorId;
		channel.AttachVoice(voice, eventFrame);
		// A private recursive source owns a producer, not a reusable
		// terminal definition. Its recall requires sequencer-side support.
		if (!start.Mixdown && (invocation.Sound is not IStreamingFiniteSound
			|| invocation.Sound is FmSynthSound))
			channel.LastNote = new(start, invocation.Sound,
				invocation.Configuration, invocation.ToneFilters,
				invocation.State.PitchMultiplier / (inheritedPitch * enclosingPitch),
				invocation.State.PlaybackSpeedMultiplier, channel.NoteVolume,
				_activePatternCursorId);
	}

	private void RememberDisplacedFlattenedSource(FlattenedSourceVolume source, long owner, int host)
	{
		if (source.IsCut)
			return;
		_displacedFlattenedSources[source.ScopeId] = (owner, host, source);
		ReclaimDisplacedFlattenedSources();
	}

	// One pass over existing voice ancestry, only when a displaced
	// source exists. The reusable scratch set never grows with history.
	private void ReclaimDisplacedFlattenedSources()
	{
		if (_displacedFlattenedSources.Count == 0)
			return;
		_liveDisplacedSourceScopes.Clear();
		foreach (PlaybackChannelState channel in _channels.Values)
			MarkLiveDisplacedSources(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _scopedVirtualChannels.Values)
			MarkLiveDisplacedSources(channel.CurrentVoice);
		foreach (PlaybackChannelState channel in _targetedVirtualChannels.Values)
			MarkLiveDisplacedSources(channel.CurrentVoice);
		foreach (PlaybackVoice voice in _virtualVoices)
			MarkLiveDisplacedSources(voice);
		ReclaimUnmarkedDisplacedFlattenedSources();
	}

	private void ReclaimUnmarkedDisplacedFlattenedSources()
	{
		foreach (var pair in _displacedFlattenedSources)
			if (!_sourceVolumes.ContainsKey(pair.Key)
				&& !_liveDisplacedSourceScopes.Contains(pair.Key))
				_displacedFlattenedSources.Remove(pair.Key);
		_liveDisplacedSourceScopes.Clear();
	}

	private void MarkLiveDisplacedSources(PlaybackVoice? voice)
	{
		if (voice is null)
			return;
		for (int i = 0; i < voice.EnclosingSourceVolumes.Count; i++)
		{
			long scopeId = voice.EnclosingSourceVolumes[i].ScopeId;
			if (_displacedFlattenedSources.ContainsKey(scopeId))
				_liveDisplacedSourceScopes.Add(scopeId);
		}
	}

	private void ApplyPastFlattenedSources(int host, long owner,
		TrackerPastNoteAction action, long frame)
	{
		if (_displacedFlattenedSources.Count == 0)
			return;
		NoteDisplacementAction scopeAction = action switch
		{
			TrackerPastNoteAction.Cut => NoteDisplacementAction.Cut,
			TrackerPastNoteAction.Off => NoteDisplacementAction.Off,
			TrackerPastNoteAction.Fade => NoteDisplacementAction.Fade,
			_ => throw new InvalidOperationException($"Unsupported past-note action {action}."),
		};
		foreach (var pair in _displacedFlattenedSources)
		{
			if (pair.Value.Owner != owner || pair.Value.Host != host)
				continue;
			FlattenedPastApplied?.Invoke(pair.Key, frame, scopeAction);
			ApplyFlattenedScopeActionAtFrame(pair.Key, pair.Value.Source,
				scopeAction, frame, newNoteDisplacement: false);
			if (scopeAction == NoteDisplacementAction.Cut)
				_displacedFlattenedSources.Remove(pair.Key);
		}
		ReclaimDisplacedFlattenedSources();
	}

	private void ApplyPastNoteAction(
		int physicalChannel,
		PlaybackChannelState channel,
		TrackerPastNoteAction action,
		long eventFrame,
		long channelOwner)
	{
		for (int index = _virtualVoices.Count - 1; index >= 0; index--)
		{
			PlaybackVoice voice = _virtualVoices[index];
			if (voice.OriginVirtualIdentity.HasValue
				|| voice.OriginPhysicalChannel != physicalChannel
				|| voice.OriginPhysicalPlaybackOwner != channelOwner)
				continue;

			switch (action)
			{
				case TrackerPastNoteAction.Cut:
					voice.AddCutTo(channel.CutTailFor(voice));
					RetireDisplacedVoiceAt(index);
					break;

				case TrackerPastNoteAction.Off:
					voice.ApplyNoteOff(
						eventFrame,
						_context.Configuration.SampleRate);
					break;

				case TrackerPastNoteAction.Fade:
					voice.RequestNoteFade(
						eventFrame,
						_context.Configuration.SampleRate);
					break;

				default:
					throw new InvalidOperationException(
						$"Unsupported past-note action {action}.");
			}
		}
	}

	private void RetireDisplacedVoiceAt(int index)
	{
		PlaybackVoice voice = _virtualVoices[index];
		if (voice.DisplacedOutputFilterState is { HasTail: true } tail)
			_displacedOutputTails.Add((tail, voice.IsPerformed));
		voice.CancelPendingLivePreparation();
		_virtualVoices.RemoveAt(index);
	}

	private ChannelOutputFilterState? ForkHostFilter(PlaybackVoice voice)
	{
		if (voice.OriginVirtualIdentity is VirtualChannelIdentity virtualId)
		{
			if (voice.OriginScopedVirtualOwner is long owner)
				return _scopedVirtualOutputFilters.TryGetValue(
					(owner, virtualId), out ChannelOutputFilterState? scoped)
					? scoped.Fork() : null;
			return _targetedVirtualOutputFilters.TryGetValue(
				virtualId, out ChannelOutputFilterState? targeted)
				? targeted.Fork() : null;
		}
		return _physicalOutputFilters.TryGetValue(
			voice.OriginPhysicalChannel, out ChannelOutputFilterState? physical)
			? physical.Fork() : null;
	}

	private void DisplaceCurrentVoice(
		PlaybackChannelState channel,
		long eventFrame)
	{
		PlaybackVoice? oldVoice = channel.DetachCurrentVoice();
		if (oldVoice is null)
			return;

		NewNoteAction action =
			oldVoice.NewNoteActionOverride
			?? oldVoice.Configuration.NewNotePolicy.Action;

		switch (action)
		{
			case NewNoteAction.Cut:
				oldVoice.AddCutTo(channel.CutTailFor(oldVoice));
				oldVoice.CancelPendingLivePreparation();
				break;

			case NewNoteAction.Continue:
				oldVoice.DisplacedOutputFilterState = ForkHostFilter(oldVoice);
				_virtualVoices.Add(oldVoice);
				break;

			case NewNoteAction.Off:
				oldVoice.ApplyNoteOff(
					eventFrame,
					_context.Configuration.SampleRate);
				// An already-complete volume envelope needs no
				// displaced-voice tail. Preserve legacy NNA bookkeeping
				// for source-level immediate Note Off (e.g. bare samples),
				// whose pool entries are retired during ordinary rendering.
				long? envelopeEnd =
					oldVoice.GetVolumeEnvelopeEndFrameExclusiveAfterNoteOff(
						eventFrame);
				if (!envelopeEnd.HasValue || eventFrame < envelopeEnd.Value)
				{
					oldVoice.DisplacedOutputFilterState = ForkHostFilter(oldVoice);
					_virtualVoices.Add(oldVoice);
				}
				else
					oldVoice.CancelPendingLivePreparation();
				break;

			case NewNoteAction.Fade:
				TimeSpan? fadeDuration =
					oldVoice.NewNoteActionOverride.HasValue
						? oldVoice.Configuration.NewNoteFadeDuration
						: oldVoice.Configuration.NewNotePolicy.FadeDuration;

				if (fadeDuration == TimeSpan.Zero)
				{
					// A zero-length displacement Fade is a Cut, including
					// the ordinary anti-click tail, without entering Release.
					oldVoice.AddCutTo(channel.CutTailFor(oldVoice));
					oldVoice.CancelPendingLivePreparation();
					break;
				}
				oldVoice.RequestNoteFade(
					eventFrame,
					_context.Configuration.SampleRate,
					fadeDuration);
				oldVoice.DisplacedOutputFilterState = ForkHostFilter(oldVoice);
				_virtualVoices.Add(oldVoice);
				break;

			default:
				throw new InvalidOperationException(
					$"Unsupported new-note action {action}.");
		}
	}

	private float _recordingBackingStartGain = 1f, _recordingBackingTargetGain = 1f;
	private long _recordingBackingRampStart, _recordingBackingRampEnd;

	/// <summary>Monitor backing contributions without changing note
	/// volumes, envelopes, voice clocks, source controllers, or NNA.
	/// Shared host/master audio filters process the resulting audible mix,
	/// while all individual voice processing continues normally.</summary>
	public void SetRecordingBackingAudibility(bool audible, bool immediate = false)
	{
		float target = audible ? 1f : 0f;
		if (target == _recordingBackingTargetGain) return;
		float current = RecordingBackingGainAt(_nextFrame);
		_recordingBackingTargetGain = target;
		_recordingBackingRampStart = _nextFrame;
		if (immediate || _nextFrame == 0 || current == target)
		{
			_recordingBackingStartGain = target;
			_recordingBackingRampEnd = _nextFrame;
		}
		else
		{
			_recordingBackingStartGain = current;
			_recordingBackingRampEnd = checked(_nextFrame + Math.Max(1,
				(int)Math.Ceiling(SampleRate * .005)));
		}
	}

	private float RecordingBackingGainAt(long frame)
	{
		if (frame >= _recordingBackingRampEnd) return _recordingBackingTargetGain;
		float progress = (float)(frame - _recordingBackingRampStart)
			/ (_recordingBackingRampEnd - _recordingBackingRampStart);
		return _recordingBackingStartGain
			+ (_recordingBackingTargetGain - _recordingBackingStartGain) * progress;
	}

	private void ApplyRecordingBackingGain(long startFrame, Span<float> buffer)
	{
		if (startFrame >= _recordingBackingRampEnd)
		{
			if (_recordingBackingTargetGain == 0f) buffer.Clear();
			return;
		}
		int channels = OutputChannelCount;
		for (int i = 0; i < buffer.Length; i += channels)
		{
			float gain = RecordingBackingGainAt(startFrame + i / channels);
			for (int c = 0; c < channels; c++)
				buffer[i + c] *= gain;
		}
	}

	private bool AnyChannelOutputFilterHasTail()
	{
		foreach (ChannelOutputFilterState state in _physicalOutputFilters.Values)
			if (state.HasTail) return true;
		foreach (ChannelOutputFilterState state in _targetedVirtualOutputFilters.Values)
			if (state.HasTail) return true;
		foreach (ChannelOutputFilterState state in _scopedVirtualOutputFilters.Values)
			if (state.HasTail) return true;
		return false;
	}

	/// <summary>Unconfigured hosts bypass the extra bus and preserve
	/// precisely the previous summation ordering. A configured host routes
	/// all participating voices to one buffer before filtering.</summary>
	private static void AccumulateHost<TKey>(
		TKey key, ReadOnlySpan<float> contribution, Span<float> destination,
		OrderedArrayMap<TKey, ChannelOutputFilterState> filters,
		Dictionary<TKey, float[]>? buses, int sampleCount) where TKey : notnull
	{
		if (!filters.ContainsKey(key))
		{
			AddBuffer(destination, contribution);
			return;
		}
		if (buses is null)
			throw new InvalidOperationException("Configured host bus was not prepared.");
		if (!buses.TryGetValue(key, out float[]? buffer))
		{
			buffer = ArrayPool<float>.Shared.Rent(sampleCount);
			buffer.AsSpan(0, sampleCount).Clear();
			buses.Add(key, buffer);
		}
		AddBuffer(buffer.AsSpan(0, sampleCount), contribution);
	}

	private void FlushHostFilters<TKey>(
		OrderedArrayMap<TKey, ChannelOutputFilterState> filters,
		Dictionary<TKey, float[]>? buses,
		Span<float> destination, int sampleCount,
        long absoluteStartFrame) where TKey : notnull
	{
		if (buses is null) return;
		foreach (var pair in filters)
		{
			bool hasBuffer = buses.TryGetValue(pair.Key, out float[]? buffer);
			if (!hasBuffer && !pair.Value.HasTail)
				continue;
			if (!hasBuffer)
			{
				buffer = ArrayPool<float>.Shared.Rent(sampleCount);
				buffer.AsSpan(0, sampleCount).Clear();
				buses.Add(pair.Key, buffer);
			}
			Span<float> samples = buffer!.AsSpan(0, sampleCount);
			pair.Value.ProcessInterleaved(samples, absoluteStartFrame,
                ChannelFilterCommandRejected);
			AddBuffer(destination, samples);
		}
	}

	private static void ReturnHostBuffers<TKey>(
		Dictionary<TKey, float[]>? buses) where TKey : notnull
	{
		if (buses is null) return;
		foreach (float[] buffer in buses.Values)
			ArrayPool<float>.Shared.Return(buffer);
		buses.Clear();
	}

	private void RenderSegment(
		long absoluteStartFrame,
		int frameCount,
		Span<float> destination)
	{
		int outputChannelCount = _context.Configuration.OutputChannelCount;
		int sampleCount = checked(frameCount * outputChannelCount);
		bool attenuateBacking = _recordingBackingTargetGain != 1f
			|| absoluteStartFrame < _recordingBackingRampEnd;
		float[] rented = ArrayPool<float>.Shared.Rent(sampleCount);
		Dictionary<int, float[]>? physicalBuses =
			_physicalOutputFilters.Count == 0 ? null : _physicalHostBuses;
		Dictionary<VirtualChannelIdentity, float[]>? virtualBuses =
			_targetedVirtualOutputFilters.Count == 0 ? null : _targetedVirtualHostBuses;
		Dictionary<(long Owner, VirtualChannelIdentity Id), float[]>? scopedBuses =
			_scopedVirtualOutputFilters.Count == 0 ? null : _scopedVirtualHostBuses;
		bool trackDisplacedSources = _displacedFlattenedSources.Count != 0;
		if (trackDisplacedSources)
			_liveDisplacedSourceScopes.Clear();

		try
		{
			foreach (KeyValuePair<(long Owner, int Host), PlaybackChannelState> pair in _channels)
			{
				PlaybackChannelState channel = pair.Value;
				Span<float> channelBuffer = rented.AsSpan(0, sampleCount);
				channelBuffer.Clear();

				if (channel.HasActiveContinuousState
					|| channel.HasActiveTremor)
				{
					for (int frame = 0; frame < frameCount; frame++)
					{
						long absoluteFrame =
							absoluteStartFrame + frame;
						channel.SynchronizeContinuousState(
							absoluteFrame);

						PlaybackVoice? voice = channel.CurrentVoice;
						channel.SynchronizeTremor(
							absoluteFrame,
							voice is not null);

						if (voice is null)
							continue;

						Span<float> outputFrame =
							channelBuffer.Slice(
								frame * outputChannelCount,
								outputChannelCount);

						bool finished = RenderVoice(
							voice,
							absoluteFrame,
							1,
							outputFrame, channel);

						double tremorGain = channel.TremorGain;
						if (tremorGain != 1.0)
						{
							for (int outputChannel = 0;
								outputChannel < outputChannelCount;
								outputChannel++)
							{
								outputFrame[outputChannel] =
									(float)(
										outputFrame[outputChannel]
										* tremorGain);
							}
						}

						if (attenuateBacking && !voice.IsPerformed)
							ApplyRecordingBackingGain(absoluteFrame, outputFrame);
						if (finished)
							channel.DetachCurrentVoice();
					}
				}
				else if (channel.CurrentVoice is { } currentVoice)
				{
					channel.SynchronizeContinuousState(
						absoluteStartFrame);

					bool finished = RenderVoice(
						currentVoice,
						absoluteStartFrame,
						frameCount,
						channelBuffer, channel);

					if (attenuateBacking && !currentVoice.IsPerformed)
						ApplyRecordingBackingGain(absoluteStartFrame, channelBuffer);
					if (finished)
						channel.DetachCurrentVoice();
				}

				for (int frame = 0; frame < frameCount; frame++)
				{
					Span<float> outputFrame = channelBuffer.Slice(
						frame * outputChannelCount,
						outputChannelCount);
					channel.RenderCutTails(outputFrame, attenuateBacking
						? RecordingBackingGainAt(absoluteStartFrame + frame) : 1f);
				}

				if (trackDisplacedSources)
					MarkLiveDisplacedSources(channel.CurrentVoice);
				AccumulateHost(pair.Key.Host, channelBuffer, destination,
					_physicalOutputFilters, physicalBuses, sampleCount);
			}

			List<VirtualChannelIdentity>? emptyVirtualChannels = null;
			foreach (KeyValuePair<VirtualChannelIdentity, PlaybackChannelState> pair
				in _targetedVirtualChannels)
			{
				PlaybackChannelState channel = pair.Value;
				Span<float> channelBuffer =
					rented.AsSpan(0, sampleCount);
				channelBuffer.Clear();

				if (channel.CurrentVoice is { } voice)
				{
					bool finished = RenderVoice(
						voice,
						absoluteStartFrame,
						frameCount,
						channelBuffer);
					if (attenuateBacking && !voice.IsPerformed)
						ApplyRecordingBackingGain(absoluteStartFrame, channelBuffer);
					if (finished)
						channel.DetachCurrentVoice();
				}

				for (int frame = 0; frame < frameCount; frame++)
				{
					Span<float> outputFrame =
						channelBuffer.Slice(
							frame * outputChannelCount,
							outputChannelCount);
					channel.RenderCutTails(outputFrame, attenuateBacking
						? RecordingBackingGainAt(absoluteStartFrame + frame) : 1f);
				}

				if (trackDisplacedSources)
					MarkLiveDisplacedSources(channel.CurrentVoice);
				AccumulateHost(pair.Key, channelBuffer, destination,
					_targetedVirtualOutputFilters, virtualBuses, sampleCount);

				if (channel.CurrentVoice is null
					&& !channel.HasAntiClickTail)
				{
					emptyVirtualChannels ??= [];
					emptyVirtualChannels.Add(pair.Key);
				}
			}

			if (emptyVirtualChannels is not null)
			{
				foreach (VirtualChannelIdentity channelId in emptyVirtualChannels)
					_targetedVirtualChannels.Remove(channelId);
			}

			// Invocation-scoped virtual channels are mixed exactly as
			// ordinary targeted virtual voices, preserving every output
			// speaker feed. Scope is an identity key, not an audio bus.
			List<(long Owner, VirtualChannelIdentity Id)>? emptyScoped = null;
			foreach (var pair in _scopedVirtualChannels)
			{
				PlaybackChannelState channel = pair.Value;
				Span<float> channelBuffer = rented.AsSpan(0, sampleCount);
				channelBuffer.Clear();
				if (channel.CurrentVoice is { } voice)
				{
					bool finished = RenderVoice(
						channel.CurrentVoice, absoluteStartFrame,
						frameCount, channelBuffer);
					if (attenuateBacking && !voice.IsPerformed)
						ApplyRecordingBackingGain(absoluteStartFrame, channelBuffer);
					if (finished)
						channel.DetachCurrentVoice();
				}
				for (int frame = 0; frame < frameCount; frame++)
					channel.RenderCutTails(channelBuffer.Slice(
						frame * outputChannelCount, outputChannelCount),
						attenuateBacking ? RecordingBackingGainAt(absoluteStartFrame + frame) : 1f);
				if (trackDisplacedSources)
					MarkLiveDisplacedSources(channel.CurrentVoice);
				AccumulateHost(pair.Key, channelBuffer, destination,
					_scopedVirtualOutputFilters, scopedBuses, sampleCount);
				if (channel.CurrentVoice is null
					&& !channel.HasAntiClickTail)
				{
					emptyScoped ??= [];
					emptyScoped.Add(pair.Key);
				}
			}
			if (emptyScoped is not null)
				foreach (var key in emptyScoped)
					_scopedVirtualChannels.Remove(key);

			// A dynamic host may outlive its displaced source voice while
			// its finite filter response decays. Render old tails before
			// the active displaced voices; freshly retired voices join next
			// segment, so none is processed twice for one PCM frame.
			for (int index = 0; index < _displacedOutputTails.Count;)
			{
				var (tail, performed) = _displacedOutputTails[index];
				Span<float> tailBuffer = rented.AsSpan(0, sampleCount);
				tailBuffer.Clear();
				tail.ProcessInterleaved(tailBuffer, absoluteStartFrame,
                    ChannelFilterCommandRejected);
				if (attenuateBacking && !performed)
					ApplyRecordingBackingGain(absoluteStartFrame, tailBuffer);
				AddBuffer(destination, tailBuffer);
				if (!tail.HasTail)
					_displacedOutputTails.RemoveAt(index);
				else
					index++;
			}

			for (int index = 0; index < _virtualVoices.Count;)
			{
				PlaybackVoice voice = _virtualVoices[index];
				Span<float> voiceBuffer = rented.AsSpan(0, sampleCount);
				voiceBuffer.Clear();

				bool finished = RenderVoice(
					voice,
					absoluteStartFrame,
					frameCount,
					voiceBuffer);

				// The NNA voice is now its own dynamic virtual host.
				// Forked history is processed once on its own output feed:
				// never run this voice through the originating physical or
				// scoped virtual host's *continuing* Filter a second time.
				if (voice.DisplacedOutputFilterState is { } displaced)
					displaced.ProcessInterleaved(voiceBuffer, absoluteStartFrame,
                        ChannelFilterCommandRejected);
				if (attenuateBacking && !voice.IsPerformed)
					ApplyRecordingBackingGain(absoluteStartFrame, voiceBuffer);
				AddBuffer(destination, voiceBuffer);

				if (finished)
					RetireDisplacedVoiceAt(index);
				else
				{
					if (trackDisplacedSources)
						MarkLiveDisplacedSources(voice);
					index++;
				}
			}

			// A host's current voice, owner-scoped child voices and anti-click
			// residue have all been summed at this boundary. Displaced
			// NNA voices have independent forked dynamic virtual hosts.
			// The configured channel Filter runs once on that complete feed,
			// before global volume and the final speaker filter stage.
			FlushHostFilters(_physicalOutputFilters, physicalBuses,
				destination, sampleCount, absoluteStartFrame);
			FlushHostFilters(_targetedVirtualOutputFilters, virtualBuses,
				destination, sampleCount, absoluteStartFrame);
			FlushHostFilters(_scopedVirtualOutputFilters, scopedBuses,
				destination, sampleCount, absoluteStartFrame);

			ApplyGlobalVolume(
				absoluteStartFrame,
				frameCount,
				outputChannelCount,
				destination);
			ReclaimRetiredPhysicalScopes();
			ReclaimRetiredVirtualFilters();
			if (trackDisplacedSources)
				ReclaimUnmarkedDisplacedFlattenedSources();
		}
		finally
		{
			ReturnHostBuffers(physicalBuses);
			ReturnHostBuffers(virtualBuses);
			ReturnHostBuffers(scopedBuses);
			ArrayPool<float>.Shared.Return(rented);
		}
	}

	private void SetBaselineTempo(
		long absoluteFrame,
		double tempo)
	{
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (!(tempo > 0.0)
			|| double.IsNaN(tempo)
			|| double.IsInfinity(tempo))
		{
			throw new ArgumentOutOfRangeException(nameof(tempo));
		}

		CommitTempoRamp(absoluteFrame);
		_tempo = tempo;
	}

	private void SetTempoRamp(
		long absoluteFrame,
		double endingTempo,
		double trackerTicks)
	{
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (!(endingTempo > 0.0)
			|| double.IsNaN(endingTempo)
			|| double.IsInfinity(endingTempo))
		{
			throw new ArgumentOutOfRangeException(nameof(endingTempo));
		}
		if (!(trackerTicks > 0.0)
			|| double.IsNaN(trackerTicks)
			|| double.IsInfinity(trackerTicks))
		{
			throw new ArgumentOutOfRangeException(nameof(trackerTicks));
		}

		CommitTempoRamp(absoluteFrame);

		LinearRowPlaybackOperator playbackOperator = new(
			PlaybackParameter.Tempo,
			totalDelta: endingTempo - _tempo,
			rowSpan: trackerTicks,
			commitOnExpire: true);
		_globalOperators.Add(playbackOperator);
		_activeTempoRamp = new ActiveTempoRamp
		{
			StartFrame = absoluteFrame,
			TrackerTicks = trackerTicks,
			Operator = playbackOperator,
		};
	}

	private void UpdateTempoRamp(long absoluteFrame)
	{
		ActiveTempoRamp? ramp = _activeTempoRamp;
		if (ramp is null)
			return;

		double rowTime = Math.Clamp(
			_tickClock.GetElapsedTicks(
				ramp.StartFrame,
				Math.Max(ramp.StartFrame, absoluteFrame)),
			0.0,
			ramp.TrackerTicks);

		ramp.Operator.Update(
			absoluteFrame
				/ (double)_context.Configuration.SampleRate,
			rowTime);
	}

	private void SynchronizeTempoRamp(long absoluteFrame)
	{
		ActiveTempoRamp? ramp = _activeTempoRamp;
		if (ramp is null)
			return;

		UpdateTempoRamp(absoluteFrame);
		double rowTime = Math.Clamp(
			_tickClock.GetElapsedTicks(
				ramp.StartFrame,
				Math.Max(ramp.StartFrame, absoluteFrame)),
			0.0,
			ramp.TrackerTicks);

		if (rowTime < ramp.TrackerTicks - 1e-9)
			return;

		CommitTempoRamp(absoluteFrame);
	}

	private void CommitTempoRamp(long absoluteFrame)
	{
		ActiveTempoRamp? ramp = _activeTempoRamp;
		if (ramp is null)
			return;

		double rowTime = Math.Clamp(
			_tickClock.GetElapsedTicks(
				ramp.StartFrame,
				Math.Max(ramp.StartFrame, absoluteFrame)),
			0.0,
			ramp.TrackerTicks);

		PlaybackParameterDeltas committed =
			_globalOperators.Expire(
				ramp.Operator,
				absoluteFrame
					/ (double)_context.Configuration.SampleRate,
				rowTime);

		_tempo += committed[PlaybackParameter.Tempo];
		_activeTempoRamp = null;
	}
	private void SetGlobalVolume(
		long absoluteFrame,
		double volume)
	{
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (double.IsNaN(volume)
			|| double.IsInfinity(volume)
			|| volume < 0.0
			|| volume > 1.0)
		{
			throw new ArgumentOutOfRangeException(nameof(volume));
		}

		_globalVolume = volume;
	}

	private void AdjustGlobalVolume(
		long absoluteFrame,
		double trackerUnits)
	{
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (double.IsNaN(trackerUnits)
			|| double.IsInfinity(trackerUnits))
		{
			throw new ArgumentOutOfRangeException(nameof(trackerUnits));
		}

		_globalVolume = Math.Clamp(
			_globalVolume + trackerUnits / 128.0,
			0.0,
			1.0);
	}

	private void SetGlobalVolumeSlide(
		int physicalChannel,
		long absoluteFrame,
		int ticksPerRow,
		double trackerUnitsPerTick,
		long physicalPlaybackOwner)
	{
		if (physicalChannel < 0)
			throw new ArgumentOutOfRangeException(nameof(physicalChannel));
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (ticksPerRow <= 0)
			throw new ArgumentOutOfRangeException(nameof(ticksPerRow));
		if (double.IsNaN(trackerUnitsPerTick)
			|| double.IsInfinity(trackerUnitsPerTick))
		{
			throw new ArgumentOutOfRangeException(
				nameof(trackerUnitsPerTick));
		}

		if (_globalVolumeSlides.ContainsKey((physicalPlaybackOwner, physicalChannel)))
		{
			CommitGlobalVolumeSlide(
				physicalChannel,
				absoluteFrame, physicalPlaybackOwner);
		}

		LinearRowPlaybackOperator playbackOperator = new(
			PlaybackParameter.GlobalVolume,
			totalDelta:
				trackerUnitsPerTick
					* Math.Max(0, ticksPerRow - 1)
					/ 128.0,
			rowSpan: ticksPerRow,
			commitOnExpire: true);
		_globalOperators.Add(playbackOperator);

		_globalVolumeSlides[(physicalPlaybackOwner, physicalChannel)] =
			new ActiveGlobalVolumeSlide
			{
				StartFrame = absoluteFrame,
				TicksPerRow = ticksPerRow,
				Operator = playbackOperator,
			};
	}

	private void ClearGlobalVolumeSlide(
		int physicalChannel,
		long absoluteFrame,
		long physicalPlaybackOwner)
	{
		if (physicalChannel < 0)
			throw new ArgumentOutOfRangeException(nameof(physicalChannel));
		if (absoluteFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		CommitGlobalVolumeSlide(
			physicalChannel,
			absoluteFrame, physicalPlaybackOwner);
	}

	private void CommitGlobalVolumeSlide(
		int physicalChannel,
		long absoluteFrame,
		long physicalPlaybackOwner)
	{
		if (!_globalVolumeSlides.Remove(
			(physicalPlaybackOwner, physicalChannel),
			out ActiveGlobalVolumeSlide? slide))
		{
			return;
		}

		double rowTime = Math.Clamp(
			_tickClock.GetElapsedTicks(
				slide.StartFrame,
				Math.Max(slide.StartFrame, absoluteFrame)),
			0.0,
			slide.TicksPerRow);

		PlaybackParameterDeltas committed =
			_globalOperators.Expire(
				slide.Operator,
				absoluteFrame
					/ (double)_context.Configuration.SampleRate,
				rowTime);

		_globalVolume = Math.Clamp(
			_globalVolume
				+ committed[PlaybackParameter.GlobalVolume],
			0.0,
			1.0);
	}

	private double GetEffectiveGlobalVolume(long absoluteFrame)
	{
		for (int index = _nativeGlobal.Count - 1; index >= 0; index--)
		{
			ActiveParametricEffect effect = _nativeGlobal[index];
			if (!effect.Advance(absoluteFrame, _globalOperators,
				out PlaybackParameterDeltas? delta))
				continue;
			_globalVolume = Math.Clamp(_globalVolume +
				delta![PlaybackParameter.GlobalVolume], 0.0, 1.0);
			_nativeGlobal.RemoveAt(index);
		}

		foreach (
			ActiveGlobalVolumeSlide slide
				in _globalVolumeSlides.Values)
		{
			double rowTime = Math.Clamp(
				_tickClock.GetElapsedTicks(
					slide.StartFrame,
					Math.Max(
						slide.StartFrame,
						absoluteFrame)),
				0.0,
				slide.TicksPerRow);

			slide.Operator.Update(
				absoluteFrame
					/ (double)_context.Configuration.SampleRate,
				rowTime);
		}

		return Math.Clamp(
			_globalVolume
				+ _globalOperators.GetTotalDelta(
					PlaybackParameter.GlobalVolume),
			0.0,
			1.0);
	}


	private void ApplyGlobalVolume(
		long absoluteStartFrame,
		int frameCount,
		int outputChannelCount,
		Span<float> destination)
	{
		for (int frame = 0; frame < frameCount; frame++)
		{
			long absoluteFrame = absoluteStartFrame + frame;
			UpdateTempoRamp(absoluteFrame);
			double effectiveVolume =
				GetEffectiveGlobalVolume(absoluteFrame);

			if (effectiveVolume == 1.0)
				continue;

			Span<float> outputFrame = destination.Slice(
				frame * outputChannelCount,
				outputChannelCount);

			for (int outputChannel = 0;
				outputChannel < outputChannelCount;
				outputChannel++)
			{
				outputFrame[outputChannel] =
					(float)(
						outputFrame[outputChannel]
						* effectiveVolume);
			}
		}
	}

	private bool RenderVoice(
		PlaybackVoice voice,
		long absoluteStartFrame,
		int frameCount,
		Span<float> destination,
		PlaybackChannelState? rememberOnFinish = null)
	{
		if (frameCount > 1
			&& (voice.HasPanningEnvelope || voice.HasActiveNativeParametric))
		{
			int panningOutputChannelCount =
				_context.Configuration.OutputChannelCount;
			for (int frame = 0; frame < frameCount; frame++)
			{
				Span<float> outputFrame = destination.Slice(
					frame * panningOutputChannelCount,
					panningOutputChannelCount);
				if (RenderVoice(
					voice,
					absoluteStartFrame + frame,
					1,
					outputFrame, rememberOnFinish))
				{
					return true;
				}
			}
			return false;
		}

		voice.SynchronizeNativeParametric(absoluteStartFrame);
		voice.SynchronizePanningEnvelope(absoluteStartFrame);

		long invocationStartFrame = absoluteStartFrame - voice.StartFrame;
		if (invocationStartFrame < 0)
			throw new InvalidOperationException("A playback voice began after the segment being rendered.");
		long? effectiveEndAbsolute =
			GetEffectiveVoiceEndFrameExclusive(
				voice,
				absoluteStartFrame);

		if (effectiveEndAbsolute.HasValue
			&& absoluteStartFrame >= effectiveEndAbsolute.Value)
		{
			rememberOnFinish?.RememberEndedVoice(voice, absoluteStartFrame);
			return true;
		}

		int activeFrames = frameCount;
		if (effectiveEndAbsolute.HasValue)
		{
			long remaining = effectiveEndAbsolute.Value - absoluteStartFrame;
			activeFrames = (int)Math.Min(activeFrames, remaining);
		}

		int outputChannelCount = _context.Configuration.OutputChannelCount;
		Span<float> activeDestination = destination.Slice(
			0,
			checked(activeFrames * outputChannelCount));

		int sourceFrames = activeFrames;
		if (voice.ConfiguredFilterTailFrames > 0
			|| voice.ToneFilterState is not null
			|| voice.EventFilterState is not null
			|| voice.EnclosingEventFilterState is not null)
		{
			long? sourceEnd = voice.Sound.GetEndFrameExclusive(
				_context, voice.SoundState);
			if (voice.SoundState.NaturalEndFrameExclusive is long natural)
				sourceEnd = sourceEnd.HasValue
					? Math.Min(sourceEnd.Value, natural) : natural;
			if (sourceEnd.HasValue)
			{
				sourceFrames = (int)Math.Min(activeFrames,
					Math.Max(0, sourceEnd.Value - invocationStartFrame));
				activeDestination.Slice(sourceFrames * outputChannelCount).Clear();
			}
		}
		if (sourceFrames > 0)
			voice.Sound.Render(
				_context, voice.SoundState, invocationStartFrame,
				sourceFrames, activeDestination.Slice(0,
					checked(sourceFrames * outputChannelCount)));

		// A streaming sound (notably a coroutine-backed private
		// Pattern/Sequence mixdown) can discover its exact end *during*
		// this Render call. Re-evaluate before deciding which voices to
		// detach: otherwise a single long tail block leaves completed
		// NNA voices and transient private sound registrations live until
		// an unrelated future Render call, even after their PCM ends.
		if (voice.Sound is IStreamingFiniteSound)
		{
			long? observedEnd = GetEffectiveVoiceEndFrameExclusive(
				voice, absoluteStartFrame + activeFrames);
			if (observedEnd.HasValue)
			{
				effectiveEndAbsolute = effectiveEndAbsolute.HasValue
					? Math.Min(effectiveEndAbsolute.Value, observedEnd.Value)
					: observedEnd.Value;
				long remaining = effectiveEndAbsolute.Value - absoluteStartFrame;
				activeFrames = remaining <= 0
					? 0
					: (int)Math.Min(activeFrames, remaining);
				activeDestination = destination.Slice(0,
					checked(activeFrames * outputChannelCount));
			}
		}

		if (voice.SoundState.NaturalEndFrameExclusive is long discovered)
		{
			long discoveredRemaining = discovered - invocationStartFrame;
			if (voice.ConfiguredFilterTailFrames > 0
				|| voice.ToneFilterState is not null
				|| voice.EventFilterState is not null
				|| voice.EnclosingEventFilterState is not null)
			{
				int sourceEnd = discoveredRemaining <= 0 ? 0
					: (int)Math.Min(activeFrames, discoveredRemaining);
				activeDestination.Slice(sourceEnd * outputChannelCount).Clear();
				long tailEnd = AddSaturating(
					discovered, voice.ConfiguredFilterTailFrames);
				long remaining = tailEnd - invocationStartFrame;
				activeFrames = remaining <= 0 ? 0
					: (int)Math.Min(activeFrames, remaining);
				activeDestination = destination.Slice(0,
					checked(activeFrames * outputChannelCount));
			}
			else
			{
				activeFrames = discoveredRemaining <= 0 ? 0
					: (int)Math.Min(activeFrames, discoveredRemaining);
				activeDestination = destination.Slice(0,
					checked(activeFrames * outputChannelCount));
			}
		}

		for (int frame = 0; frame < activeFrames; frame++)
		{
			long absoluteFrame = absoluteStartFrame + frame;
			double volume = voice.SourceGainMultiplier;
			foreach (FlattenedSourceVolume source in voice.EnclosingSourceVolumes)
				volume *= source.Read(absoluteFrame);
			foreach (PlaybackChannelState enclosing in voice.EnclosingVolumeChannels)
				volume *= enclosing.ReadEffectiveOverallVolume(absoluteFrame);
			volume *= voice.GetNoteVolume(absoluteFrame)
				* voice.GetVolumeEnvelopeValue(absoluteFrame)
				* voice.OverallVolume
				* voice.GetReleaseFadeGain(absoluteFrame)
				* voice.GetFadeGain(
					absoluteFrame,
					_context.Configuration.SampleRate);

			Span<float> outputFrame = activeDestination.Slice(
				frame * outputChannelCount,
				outputChannelCount);

			voice.ToneFilterState?.ProcessFrame(outputFrame);
			voice.SynchronizeEventFilterParameterEnvelopes(
				absoluteFrame, NoteFilterCommandRejected);
			voice.EventFilterState?.ProcessFrame(outputFrame);
			voice.SynchronizeEnclosingFilterParameterEnvelopes(
				absoluteFrame, NoteFilterCommandRejected);
			voice.EnclosingEventFilterState?.ProcessFrame(outputFrame);
			if (voice.HasFilterEnvelope)
				voice.SynchronizeFilterEnvelope(absoluteFrame);
			voice.FilterState.ProcessFrame(outputFrame);

			for (int outputChannel = 0; outputChannel < outputChannelCount; outputChannel++)
				outputFrame[outputChannel] = (float)(outputFrame[outputChannel] * volume);

			// Native IT surround is stereo phase encoding.
			if (voice.Surround && outputChannelCount == 2)
				outputFrame[1] = -outputFrame[1];

			voice.ObserveOutputFrame(outputFrame);
		}

		bool finished = (voice.SoundState.NaturalEndFrameExclusive is long naturalEnd
			&& invocationStartFrame + activeFrames
				>= AddSaturating(naturalEnd, voice.ConfiguredFilterTailFrames))
			|| (effectiveEndAbsolute.HasValue
				&& absoluteStartFrame + activeFrames >= effectiveEndAbsolute.Value);
		if (finished)
			rememberOnFinish?.RememberEndedVoice(voice, absoluteStartFrame + activeFrames);
		return finished;
	}

	private long? GetEffectiveVoiceEndFrameExclusive(
		PlaybackVoice voice,
		long absoluteFrame)
	{
		long? soundEndRelative =
			voice.Sound.GetEndFrameExclusive(
				_context,
				voice.SoundState);
		if (voice.SoundState.NaturalEndFrameExclusive is long naturalEnd)
			soundEndRelative = soundEndRelative.HasValue
				? Math.Min(soundEndRelative.Value, naturalEnd) : naturalEnd;
		if (soundEndRelative.HasValue && voice.ConfiguredFilterTailFrames > 0)
			soundEndRelative = AddSaturating(soundEndRelative.Value,
				voice.ConfiguredFilterTailFrames);
		long? effectiveEndAbsolute =
			soundEndRelative.HasValue
				? AddSaturating(
					voice.StartFrame,
					soundEndRelative.Value)
				: null;

		// Multiple releasing envelopes compose by their LAST completion,
		// not the earliest one. A child with its own sustain lifecycle must
		// also finish; an unsustained child simply supplies PCM until the
		// enclosing release ends or its natural EOF occurs.
		// An independent release fade owns the outer volume lifetime;
		// the old local-sustain retirement bound would truncate it.
		// Natural/source-internal exhaustion remains authoritative.
		long? releaseFadeEnd = voice.UpdateReleaseFadeProjection(absoluteFrame);
		if (voice.SoundState.NoteOffTime.HasValue
			&& !voice.Configuration.ReleaseFadeDuration.HasValue
			&& voice.HasLocalReleaseLifecycle)
		{
			long? localEnd = voice.GetLocalReleaseCompletionFrameExclusive(
				absoluteFrame);
			if (localEnd.HasValue)
			{
				if (voice.Sound.HasSustainRelease(voice.SoundState))
					effectiveEndAbsolute = effectiveEndAbsolute.HasValue
						? Math.Max(effectiveEndAbsolute.Value, localEnd.Value)
						: null; // Cannot bound an unresolved child release.
				else
					effectiveEndAbsolute = effectiveEndAbsolute.HasValue
						? Math.Min(effectiveEndAbsolute.Value, localEnd.Value)
						: localEnd.Value;
			}
			else
				effectiveEndAbsolute = null; // An active release has no finite end.
		}

		if (releaseFadeEnd.HasValue)
			effectiveEndAbsolute = effectiveEndAbsolute.HasValue
				? Math.Min(effectiveEndAbsolute.Value, releaseFadeEnd.Value)
				: releaseFadeEnd.Value;

		if (voice.FadeEndFrameExclusive.HasValue)
		{
			effectiveEndAbsolute =
				effectiveEndAbsolute.HasValue
					? Math.Min(
						effectiveEndAbsolute.Value,
						voice.FadeEndFrameExclusive.Value)
					: voice.FadeEndFrameExclusive.Value;
		}

		long? envelopeEnd =
			voice.GetVolumeEnvelopeEndFrameExclusiveAfterNoteOff(
				absoluteFrame);
		if (envelopeEnd.HasValue)
		{
			effectiveEndAbsolute =
				effectiveEndAbsolute.HasValue
					? Math.Min(
						effectiveEndAbsolute.Value,
						envelopeEnd.Value)
					: envelopeEnd.Value;
		}

		return effectiveEndAbsolute;
	}

	private void CullFinishedCurrentVoice(
		PlaybackChannelState channel,
		long absoluteFrame)
	{
		PlaybackVoice? voice = channel.CurrentVoice;
		if (voice is null)
			return;

		// A volume envelope can finish at this exact Note Off frame
		// even when its terminal sound (for example an Instrument-bound
		// looping SampleSound) has no source end. Use the same composed
		// source/fade/envelope deadline as the PCM renderer, not just the
		// underlying sound's natural end.
		long? effectiveEnd = GetEffectiveVoiceEndFrameExclusive(
			voice, absoluteFrame);

		if (effectiveEnd.HasValue && absoluteFrame >= effectiveEnd.Value)
		{
			channel.RememberEndedVoice(voice, absoluteFrame);
			channel.DetachCurrentVoice()?.CancelPendingLivePreparation();
		}
	}

	private static void AddBuffer(Span<float> destination, ReadOnlySpan<float> source)
	{
		for (int sample = 0; sample < destination.Length; sample++)
			destination[sample] += source[sample];
	}

	private static long AddSaturating(long left, long right)
	{
		if (right > 0 && left > long.MaxValue - right)
			return long.MaxValue;
		if (right < 0 && left < long.MinValue - right)
			return long.MinValue;
		return left + right;
	}
}
