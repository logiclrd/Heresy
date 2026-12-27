using System;
using System.Collections.Generic;
using System.Linq;

using System.Numerics;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.Render.FmSynthesis;
using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.Core.Timing;
using Heresy.Render.Envelopes;
using Heresy.Render.Filters;
using Heresy.Core.Filters;
using Heresy.Render.Sounds;
using Heresy.Render.Samples;
using Heresy.Render.Realtime;
using Heresy.Render.Timing;

namespace Heresy.Render.Playback;

/// <summary>
/// One live note voice. The same object may be attached to a physical playback
/// channel or migrated intact into the session's virtual-voice collection.
/// </summary>
public sealed class PlaybackVoice
{
	private sealed class PitchOperatorBinding
	{
		public required IRowPlaybackOperator Operator { get; init; }
		public required long StartFrame { get; init; }
	}

	private sealed class OperatorPitchCurve : PitchCurve
	{
		private readonly PitchCurve _baseCurve;
		private readonly PitchOperatorBinding[] _operators;
		private readonly TrackerTickClock _tickClock;
		private readonly EnvelopePlaybackState? _pitchEnvelope;
		private readonly long _segmentAbsoluteStartFrame;
		private readonly int _sampleRate;
		private readonly Func<long, double>? _inheritedPitch;
		private readonly double _inheritedPitchAtStart;
		private readonly IReadOnlyList<FlattenedSourceVolume> _enclosingPitch;
		private readonly double[] _enclosingPitchAtStart;

		public OperatorPitchCurve(
			PitchCurve baseCurve,
			IReadOnlyList<PitchOperatorBinding> operators,
			TrackerTickClock tickClock,
			EnvelopePlaybackState? pitchEnvelope,
			long segmentAbsoluteStartFrame,
			int sampleRate,
			Func<long, double>? inheritedPitch,
			double inheritedPitchAtStart,
			IReadOnlyList<FlattenedSourceVolume> enclosingPitch,
			double[] enclosingPitchAtStart)
		{
			_baseCurve = baseCurve
				?? throw new ArgumentNullException(nameof(baseCurve));
			ArgumentNullException.ThrowIfNull(operators);
			_tickClock = tickClock
				?? throw new ArgumentNullException(nameof(tickClock));
			_pitchEnvelope = pitchEnvelope;
			if (segmentAbsoluteStartFrame < 0)
				throw new ArgumentOutOfRangeException(nameof(segmentAbsoluteStartFrame));
			if (sampleRate <= 0)
				throw new ArgumentOutOfRangeException(nameof(sampleRate));

			_operators = new PitchOperatorBinding[operators.Count];
			for (int i = 0; i < operators.Count; i++)
				_operators[i] = operators[i];

			_segmentAbsoluteStartFrame = segmentAbsoluteStartFrame;
			_sampleRate = sampleRate;
			_inheritedPitch = inheritedPitch;
			_inheritedPitchAtStart = inheritedPitchAtStart;
			_enclosingPitch = enclosingPitch;
			_enclosingPitchAtStart = enclosingPitchAtStart;
		}

		public override double GetMultiplier(long frameOffset)
		{
			if (frameOffset < 0)
				throw new ArgumentOutOfRangeException(nameof(frameOffset));

			long absoluteFrame = checked(
				_segmentAbsoluteStartFrame + frameOffset);
			double wallTime =
				absoluteFrame / (double)_sampleRate;
			double linearUnits = 0.0;

			foreach (PitchOperatorBinding binding in _operators)
			{
				double rowTime = Math.Max(
					0.0,
					_tickClock.GetElapsedTicks(
						binding.StartFrame,
						Math.Max(
							binding.StartFrame,
							absoluteFrame)));

				binding.Operator.Update(
					wallTime,
					rowTime);
				linearUnits +=
					binding.Operator.Deltas[
						PlaybackParameter.PitchLinearUnits];
			}

			double envelopeOctaves =
				_pitchEnvelope?.GetValue(absoluteFrame) ?? 0.0;
			double multiplier =
				_baseCurve.GetMultiplier(frameOffset)
				* Math.Pow(
					2.0,
					linearUnits
						/ TrackerVibrato.LinearSlideUnitsPerOctave
						+ envelopeOctaves);
			if (_inheritedPitch is not null)
				multiplier *= _inheritedPitch(absoluteFrame)
					/ _inheritedPitchAtStart;
			for (int index = 0; index < _enclosingPitch.Count; index++)
				multiplier *= _enclosingPitch[index].ReadPitchRatio(absoluteFrame)
					/ _enclosingPitchAtStart[index];
			if (!(multiplier > 0.0)
				|| double.IsNaN(multiplier)
				|| double.IsInfinity(multiplier))
			{
				throw new InvalidOperationException(
					"Pitch envelope produced a non-finite pitch multiplier.");
			}
			return multiplier;
		}
	}

	private sealed class ActiveVibrato
	{
		public required byte Speed { get; init; }
		public required TrackerWaveform Waveform { get; init; }
		public required double StartTickPosition { get; init; }
		public required byte StartPhase { get; init; }
		public required long RandomStartIndex { get; init; }
	
		public required FunctionalRowPlaybackOperator Operator { get; init; }
	}

	private sealed class ActiveTremolo
	{
		public required byte Speed { get; init; }
		public required TrackerWaveform Waveform { get; init; }
		public required double StartTickPosition { get; init; }
		public required byte StartPhase { get; init; }
		public required long RandomStartIndex { get; init; }
	
		public required FunctionalRowPlaybackOperator Operator { get; init; }
	}

	private sealed class ActivePitchSlide
	{
		public required long StartFrame { get; init; }
		public required int TicksPerRow { get; init; }
		public required LinearRowPlaybackOperator Operator { get; init; }
	}

	private sealed class ActiveTonePortamento
	{
		public required long StartFrame { get; init; }
		public required int TicksPerRow { get; init; }
		public required TrackerTonePortamentoCurve Curve { get; init; }
		public required FunctionalRowPlaybackOperator Operator { get; init; }
	}

	private sealed class ActiveNoteVolumeSlide
	{
		public required long StartFrame { get; init; }
		public required int TicksPerRow { get; init; }
		public required LinearRowPlaybackOperator Operator { get; init; }
	}

	private readonly float[] _previousOutputFrame;
	private readonly float[] _lastOutputFrame;
	private readonly EnvelopePlaybackState? _volumeEnvelope;
	private readonly EnvelopePlaybackState? _pitchEnvelope;
	private readonly EnvelopePlaybackState? _panningEnvelope;
	private readonly EnvelopePlaybackState? _filterEnvelope;
	private Vector3 _basePosition;
	private ResonantFilterParameters _baseFilterParameters;
	private int _outputHistoryFrames;

	private long? _fadeStartFrame;
	private long _fadeElapsedFramesAtStart;
	private long? _fadeEndFrameExclusive;
	private TimeSpan? _fadeDuration;
	private bool _noteFadeRequested;
	// Separate from explicit/NNA Fade: Note Off releases the envelope first.
	private long? _releaseFadeStartFrame;
	private long? _releaseFadeEndFrame;
	private bool _releaseFadeStarted;
	private NewNoteAction? _newNoteActionOverride;

	private readonly ulong _modulationSeed;
	private readonly TrackerTickClock _tickClock;
	private readonly int _sampleRate;
	private readonly double _initialNotePitchMultiplier;
	private readonly PlaybackOperatorCollection _operators = new();
	private readonly List<ActiveParametricEffect> _nativeParametric = [];
	private readonly List<PitchOperatorBinding> _pitchOperators = [];
	private readonly Func<long, double>? _inheritedPitch;
	private readonly double _inheritedPitchAtStart;
	private readonly double[] _enclosingPitchAtStart;

	private byte _vibratoPhase;
	private long _vibratoRandomAnchorIndex = -1;
	private ActiveVibrato? _activeVibrato;

	private byte _tremoloPhase;
	private long _tremoloRandomAnchorIndex = -1;
	private ActiveTremolo? _activeTremolo;
	private TrackerTremoloVolumeCurve? _tremoloVolumeCurve;
	private long _tremoloVolumeCurveStartFrame;

	private ActivePitchSlide? _activePitchSlide;
	private ActiveTonePortamento? _activeTonePortamento;
	private IRowPlaybackOperator? _activeArpeggioOperator;
	private ActiveNoteVolumeSlide? _activeNoteVolumeSlide;
	// Qxy changes this voice's base volume, not the initialization volume
	// recalled by the next note. Allocate no separate voice/operator.
	private double? _retriggerInitializationVolume;

	private PitchCurve _basePitchCurve = new ConstantPitchCurve(1.0);
	private long _basePitchCurveStartFrame;
	private double? _tonePortamentoTargetBaseMultiplier;
	private TrackerTonePortamentoCurve? _activeTonePortamentoCurve;
	private long _activeTonePortamentoCurveStartFrame;
	private double? _tonePortamentoContinuationBaseMultiplier;

	private PitchCurve _vibratoPitchCurve = new ConstantPitchCurve(1.0);
	private long _vibratoPitchCurveStartFrame;
	private PitchCurve _arpeggioPitchCurve = new ConstantPitchCurve(1.0);
	private long _arpeggioPitchCurveStartFrame;

	internal PlaybackVoice(
		ISound sound,
		SoundState soundState,
		NoteConfigurationSnapshot configuration,
		long startFrame,
		int outputChannelCount,
		int sampleRate,
		ResonantFilterParameters filterParameters,
		double noteVolume,
		double overallVolume,
		TrackerTickClock tickClock,
		ulong modulationSeed,
		int originPhysicalChannel,
		double sourceGainMultiplier = 1.0,
		long originPhysicalPlaybackOwner = 0,
		IReadOnlyList<PlaybackChannelState>? enclosingVolumeChannels = null,
		IReadOnlyList<FlattenedSourceVolume>? enclosingSourceVolumes = null,
		Func<long, double>? inheritedPitch = null,
		double inheritedPitchAtStart = 1.0,
		double initialNotePitchMultiplier = 1.0,
		FilterChain? toneFilters = null,
		FilterInstance? eventFilter = null,
		FilterChain? enclosingEventFilters = null)
	{
		Sound = sound ?? throw new ArgumentNullException(nameof(sound));
		SoundState = soundState ?? throw new ArgumentNullException(nameof(soundState));
		Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

		if (startFrame < 0)
			throw new ArgumentOutOfRangeException(nameof(startFrame));
		if (outputChannelCount <= 0)
			throw new ArgumentOutOfRangeException(nameof(outputChannelCount));
		if (originPhysicalChannel < 0)
			throw new ArgumentOutOfRangeException(nameof(originPhysicalChannel));
		if (originPhysicalPlaybackOwner < 0)
			throw new ArgumentOutOfRangeException(nameof(originPhysicalPlaybackOwner));
		if (sourceGainMultiplier < 0.0 || !double.IsFinite(sourceGainMultiplier))
			throw new ArgumentOutOfRangeException(nameof(sourceGainMultiplier));

		if (!(inheritedPitchAtStart > 0.0)
			|| !double.IsFinite(inheritedPitchAtStart))
			throw new ArgumentOutOfRangeException(nameof(inheritedPitchAtStart));
		if (!(initialNotePitchMultiplier > 0.0)
			|| !double.IsFinite(initialNotePitchMultiplier))
			throw new ArgumentOutOfRangeException(nameof(initialNotePitchMultiplier));
		_initialNotePitchMultiplier = initialNotePitchMultiplier;
		_inheritedPitch = inheritedPitch;
		_inheritedPitchAtStart = inheritedPitchAtStart;
		SourceGainMultiplier = sourceGainMultiplier;
		EnclosingVolumeChannels = enclosingVolumeChannels
			?? Array.Empty<PlaybackChannelState>();
		EnclosingSourceVolumes = enclosingSourceVolumes
			?? Array.Empty<FlattenedSourceVolume>();
		_enclosingPitchAtStart = new double[EnclosingSourceVolumes.Count];
		for (int index = 0; index < EnclosingSourceVolumes.Count; index++)
			_enclosingPitchAtStart[index] =
				EnclosingSourceVolumes[index].ReadPitchRatio(startFrame);
		StartFrame = startFrame;
		OriginPhysicalChannel = originPhysicalChannel;
		OriginPhysicalPlaybackOwner = originPhysicalPlaybackOwner;
		NoteVolume = noteVolume;
		OverallVolume = overallVolume;
		_tickClock = tickClock
			?? throw new ArgumentNullException(nameof(tickClock));
		_sampleRate = sampleRate;
		_modulationSeed = modulationSeed;
		// Reuse the stable per-note modulation seed for independent Synth noise.
		SoundState.SetNoiseSeed(modulationSeed);

		_previousOutputFrame = new float[outputChannelCount];
		_lastOutputFrame = new float[outputChannelCount];

		EnvelopeConfigurationSnapshot envelopes = configuration.Envelopes;
		_volumeEnvelope = CreateEnvelopeState(envelopes.Volume, startFrame, sampleRate);
		_pitchEnvelope = CreateEnvelopeState(envelopes.Pitch, startFrame, sampleRate);
		_panningEnvelope = CreateEnvelopeState(envelopes.Panning, startFrame, sampleRate);
		_filterEnvelope = CreateEnvelopeState(envelopes.Filter, startFrame, sampleRate);
		_basePosition = soundState.Position;
		_baseFilterParameters = filterParameters;

		FilterState = new ResonantFilterState(
			outputChannelCount,
			sampleRate,
			filterParameters);
		ToneFilterState = toneFilters is null || toneFilters.Count == 0
			? null
			: new StreamingFilterChain(toneFilters, sampleRate, outputChannelCount);
		_eventFilterConfiguration = eventFilter?.Clone();
		EventFilterState = eventFilter is null
			? null
			: new StreamingFilterChain(
				new FilterChain(new[] { eventFilter }),
				sampleRate, outputChannelCount);
		EnclosingEventFilterState =
			enclosingEventFilters is null || enclosingEventFilters.Count == 0
				? null : new StreamingFilterChain(enclosingEventFilters,
					sampleRate, outputChannelCount);
		foreach (FlattenedSourceVolume ancestor in EnclosingSourceVolumes)
			foreach (var binding in ancestor.ParameterEnvelopes)
				PublishEnclosingEnvelopeBinding(ancestor, binding.Key.Id,
					binding.Key.Parameter,
					PrepareEnclosingEnvelopeBinding(ancestor, binding.Value.Curve,
						binding.Value.Frame));
		RebuildEventEnvelopeRealtime();
		RebuildEnclosingEnvelopeRealtime();

		if (_pitchEnvelope is not null || _inheritedPitch is not null
			|| EnclosingSourceVolumes.Count != 0)
			RecomposePitchTrajectory(0);
	}

	/// <summary>Only the ordered PCM producer may adopt a new prepared sound.
	/// The existing SoundState and all note-level controls remain intact.</summary>
	public ISound Sound { get; private set; }

	internal ObjectId OriginSourceId { get; set; } = ObjectId.None;

	// This identity belongs to the articulation, never a channel's
	// remembered settings or a shared Synth definition.
	internal PreviewPitchControl? ExternalPitchControl { get; private set; }

	internal bool InitializeExternalPreviewPitch(SetExternalPreviewPitchCommand initial)
	{
		if (!TrySetExternalPitchFactor(initial.Factor, StartFrame))
			return false;
		ExternalPitchControl = initial.Control;
		return true;
	}

	internal void ApplyExternalPreviewPitch(SetExternalPreviewPitchCommand update, long absoluteFrame)
	{
		if (ReferenceEquals(ExternalPitchControl, update.Control))
			TrySetExternalPitchFactor(update.Factor, absoluteFrame);
	}

	internal bool TrySetExternalPitchFactor(double factor, long absoluteFrame)
	{
		long relativeFrame = checked(absoluteFrame - StartFrame);
		double trajectory = SoundState.PitchTrajectory.GetMultiplier(relativeFrame);
		double effective = trajectory * factor;
		double composed = SoundState.PitchMultiplier * SoundState.PlaybackSpeedMultiplier * effective;
		// Validate the actual composed rate at this publication boundary,
		// not just the independent ratio validated by the caller's command.
		if (!(composed > 0.0) || !double.IsFinite(composed)
			|| !double.IsFinite(effective) || !(effective > 0))
			return false;
		SoundState.SetExternalPreviewPitch(factor);
		return true;
	}

	/// <summary>Author's editor-F6-only Note invocation that actually
	/// created this voice. It follows the voice into displaced NNA history.</summary>
	internal SequenceCallsite? EditorOriginCallsite { get; set; }

	// The PCM owner holds at most one deferred, latest-wins Synth revision.
	// A bound FIR stage may need an invocation-local off-thread design
	// before the *whole* old voice can migrate in one atomic transaction.
	private FmSynthSound? _pendingLiveSynth;

	/// <summary>Sticky for this note: an applicable Synth revision was
	/// definitively incompatible. Later independent shared updates do not
	/// erase that missed revision. Only retirement clears the count.</summary>
	internal bool UsesOlderAudio { get; private set; }

	/// <summary>Explicit owner retirement/cut or a new authored revision
	/// invalidates this voice's pending expansion work. The worker may
	/// finish the child it was already constructing, but cannot publish
	/// or retain the obsolete prepared arrays afterward.</summary>
	internal void CancelPendingLivePreparation()
	{
		_pendingLiveSynth = null;
		if (Sound is FmSynthSound current)
			current.CancelPendingMultiExpansion(SoundState);
	}

	internal void TryAdoptSamplePreview(SampleSound next, RenderContext context,
		long absoluteFrame, AntiClickTail tail)
	{
		if (OriginSourceId != next.SourceId || Sound is not SampleSound current
			|| SoundState is not SampleSoundState state || state.HasNoteOffTime) return;
		SynchronizeNativeParametric(absoluteFrame);
		if (!current.TryReanchorForRegionEdit(next, context, state, absoluteFrame - StartFrame,
			out bool restarted)) return;
		if (restarted) AddCutTo(tail);
		Sound = next;
	}

	internal void TryAdoptSamplePreviewPcm(SampleSound next, RenderContext context, long absoluteFrame)
	{
		if (OriginSourceId != next.SourceId || Sound is not SampleSound current
			|| SoundState is not SampleSoundState state || state.HasNoteOffTime
			|| !current.HasSamePlaybackTimeline(next)) return;
		SynchronizeNativeParametric(absoluteFrame);
		long frame = absoluteFrame - StartFrame;
		if (state.NaturalEndFrameExclusive is long observed && observed <= frame
			|| current.GetEndFrameExclusive(context, state) is long end && end <= frame) return;
		// The candidate has the same native timeline, region and loop.
		// Do not seek, restart, cut, or re-anchor: the same unwrapped
		// trajectory preserves both fractional position and loop direction.
		Sound = next;
	}

	internal bool TryAdoptLiveSynth(ObjectId sourceId,
		ISound previousSound, ISound nextSound)
	{
		if (OriginSourceId != sourceId)
		{
			// An Instrument may select this Synth as its terminal sound.
			// Its voice is not eligible for direct-Synth migration, but it
			// still demonstrably retains the former Synth definition.
			if (ReferenceEquals(Sound, previousSound)
				|| ReferenceEquals(_pendingLiveSynth, previousSound))
				UsesOlderAudio = true;
			return false;
		}
		if (Sound is not FmSynthSound current
			|| nextSound is not FmSynthSound next
			|| (!ReferenceEquals(Sound, previousSound)
				&& !ReferenceEquals(_pendingLiveSynth, previousSound)))
		{
			// The revision was relevant to this voice but no longer has
			// a migratable predecessor. Do not confuse this with an unrelated
			// Synth publication or an off-thread preparation delay.
			UsesOlderAudio = true;
			CancelPendingLivePreparation();
			return false;
		}

		// When a second edit supersedes a not-yet-prepared first edit,
		// compare it with the actual sounding generation, not the
		// superseded candidate. Obsolete worker results cannot publish it.
		if (_pendingLiveSynth is not null)
			CancelPendingLivePreparation();
		_pendingLiveSynth = null;
		if (current.CanDeferSampleReplacementUntilFadeCompletes(
			next, SoundState))
		{
			// The currently audible old/new Sample mixture is a single
			// indivisible Source history. Keep it until its 100-ms clock
			// ends; replace only this deferred intent on later editor edits.
			// No third Sample/worker request exists yet, and the old note
			// has not definitively missed this compatible revision.
			_pendingLiveSynth = next;
			return false;
		}
		if (!current.CanPrepareMultiExpansion(next, SoundState))
		{
			UsesOlderAudio = true;
			return false;
		}
		if (current.TryPrepareRunningState(next, SoundState))
		{
			CommitPreparedLiveSynth(current, next);
			return true;
		}
		bool pending = current.RequestMultiExpansionPreparation(next, SoundState);
		pending = current.RequestBoundLiveFirPreparation(next, SoundState)
			|| pending;
		if (pending)
			_pendingLiveSynth = next;
		else
			UsesOlderAudio = true;
		return false;
	}

	/// <summary>A parent may adopt its own Filter/scalar edit while an
	/// incompatible bound child Synth keeps its old audio. That still counts
	/// as a missed applicable revision for this retained physical voice.
	/// Only mark definitive refusals; pending worker preparation is handled
	/// separately and never marked merely for being pending.</summary>
	private void CommitPreparedLiveSynth(
		FmSynthSound current, FmSynthSound revised)
	{
		bool retainedOldChild = current.RetainsIncompatibleNestedSynth(
			revised, SoundState);
		current.CommitPreparedRunningState(revised, SoundState);
		current.CancelPendingMultiExpansion(SoundState);
		Sound = revised;
		if (retainedOldChild)
			UsesOlderAudio = true;
	}

	// Monitor ownership remains with the voice through displacement.
	internal bool IsPerformed { get; set; }
	// Exact root score-onset provenance follows this voice through NNA.
	// Recursive descendants are not themselves root articulations.
	internal RootRowEmission? ScheduledRootOrigin { get; set; }
	internal ManualAuthoredNote? ManualAuthorship { get; set; }

	public SoundState SoundState { get; }

	public NoteConfigurationSnapshot Configuration { get; }

	public ResonantFilterState FilterState { get; }

	/// <summary>Inner-to-outer Instrument DSP, owned by this terminal voice.</summary>
	public StreamingFilterChain? ToneFilterState { get; }

	/// <summary>Optional *distinct* outer note-event Filter; inherited tone
	/// layers are never reconfigured by event-targeted commands. Current voice
	/// owns histories and NNA displacement retains them.</summary>
	private FilterInstance? _eventFilterConfiguration;

	// Each attachment has its own release-aware absolute active-time origin.
	// The authored base Filter configuration is never overwritten by
	// envelope samples; detach restores the current base (including any
	// edits made while the envelope was bound).
	private readonly Dictionary<(int Id, string Parameter), EnvelopePlaybackState>
		_eventFilterParameterEnvelopes = [];
	// A lifecycle action belongs to this exact voice even after NNA migration.
	private readonly Dictionary<(int Id, string Parameter), FilterEnvelopeCompletionAction>
		_eventFilterCompletionActions = [];
	private NoteFilterEnvelopeRealtimeControls? _eventEnvelopeRealtime;
	private NoteFilterEnvelopeRealtimeControls? _enclosingEnvelopeRealtime;
	public StreamingFilterChain? EventFilterState { get; private set; }

	// Every flattened ancestor contributes its own independently clocked
	// parameter envelopes. Shared controllers contain immutable curves and
	// attachment frames, never mutable EnvelopePlaybackState instances.
	private readonly Dictionary<(FlattenedSourceVolume Scope, int Id, string Parameter),
		EnvelopePlaybackState> _enclosingFilterParameterEnvelopes = [];


	/// <summary>The unique dynamic virtual output host created on NNA
	/// displacement. This is a *fork* of its original host's output DSP
	/// history, not the current physical channel Filter, and must not be
	/// reconfigured by subsequent physical-channel commands.</summary>
	internal ChannelOutputFilterState? DisplacedOutputFilterState { get; set; }

	/// <summary>Return a copy so callers cannot mutate the voice
	/// configuration outside atomic chain publication.</summary>
	internal FilterInstance? GetEventFilterConfiguration()
		=> _eventFilterConfiguration?.Clone();

	internal bool HasEventFilterParameterEnvelopes
		=> _eventFilterParameterEnvelopes.Count != 0;

	internal bool HasEventFilterParameterEnvelope(int stageId, string parameter)
		=> _eventFilterParameterEnvelopes.ContainsKey(
			(stageId, parameter.ToUpperInvariant()));

	internal void SetEventFilterParameterEnvelope(
		int stageId, string parameterName,
		IEnvelopeCurve? curve, long frame,
		FilterEnvelopeCompletionAction completionAction = FilterEnvelopeCompletionAction.None)
	{
		if (_eventFilterConfiguration is null)
			throw new InvalidOperationException(
				"No note-event Filter is selected.");
		FilterStageDefinition stage =
			_eventFilterConfiguration.Definition.GetStage(stageId);
		FilterParameterDescriptor descriptor =
			FilterCatalogue.GetParameters(stage.Kind).FirstOrDefault(p =>
				string.Equals(p.Name, parameterName,
					StringComparison.OrdinalIgnoreCase))
			?? throw new ArgumentException(
				$"Unknown note Filter parameter '{parameterName}'.");
		if (!descriptor.IsModulatable)
			throw new ArgumentException(
				$"Parameter {stage.Name}.{descriptor.Name} is structural or not numeric.");
		// Validation finishes before the binding dictionary is changed.
		var key = (stageId, descriptor.Name.ToUpperInvariant());
		if (curve is null)
			_eventFilterParameterEnvelopes.Remove(key);
		else
			_eventFilterParameterEnvelopes[key] =
				new EnvelopePlaybackState(curve, frame, _sampleRate);
		// A new binding or a numeric detachment cancels its prior action,
		// without disturbing any other parameter or unrelated note.
		_eventFilterCompletionActions.Remove(key);
		if (curve is not null && completionAction != FilterEnvelopeCompletionAction.None)
			_eventFilterCompletionActions[key] = completionAction;
		RebindEventEnvelopeRealtime();
	}

	/// <summary>The earliest provable completion on this original voice.
	/// No user note action is emitted by this pure lookup.</summary>
	internal long GetNextEventFilterCompletionFrame(long frame)
	{
		long next = long.MaxValue;
		foreach (var entry in _eventFilterCompletionActions)
			if (_eventFilterParameterEnvelopes.TryGetValue(entry.Key,
				out EnvelopePlaybackState? state)
				&& state.GetCompletionFrameExclusive(frame) is long end)
				next = Math.Min(next, end);
		return next;
	}

	/// <summary>Consume all due actions once; Cut outranks Off for the
	/// same voice. Earlier explicit Off makes a subsequent Off inert.</summary>
	internal FilterEnvelopeCompletionAction ConsumeEventFilterCompletion(long frame)
	{
		FilterEnvelopeCompletionAction result = FilterEnvelopeCompletionAction.None;
		List<(int Id, string Parameter)>? completed = null;
		foreach (var entry in _eventFilterCompletionActions)
		{
			if (!_eventFilterParameterEnvelopes.TryGetValue(entry.Key,
				out EnvelopePlaybackState? state)
				|| state.GetCompletionFrameExclusive(frame) is not long end
				|| end > frame)
				continue;
			(completed ??= []).Add(entry.Key);
			if (entry.Value == FilterEnvelopeCompletionAction.Cut)
				result = FilterEnvelopeCompletionAction.Cut;
			else if (entry.Value == FilterEnvelopeCompletionAction.Off
				&& !SoundState.NoteOffTime.HasValue
				&& result == FilterEnvelopeCompletionAction.None)
				result = FilterEnvelopeCompletionAction.Off;
		}
		if (completed is not null)
			foreach (var key in completed)
				_eventFilterCompletionActions.Remove(key);
		return result;
	}

	internal void SynchronizeEventFilterParameterEnvelopes(
		long frame, Action<string>? warn)
		=> _eventEnvelopeRealtime?.Apply(frame, EventFilterState!, warn);

	private void RebuildEventEnvelopeRealtime()
	{
		_eventEnvelopeRealtime = _eventFilterConfiguration is null
			? null : new NoteFilterEnvelopeRealtimeControls(
				new FilterChain([_eventFilterConfiguration]), _sampleRate);
		RebindEventEnvelopeRealtime();
	}

	private void RebindEventEnvelopeRealtime()
	{
		if (_eventEnvelopeRealtime is null) return;
		List<NoteFilterEnvelopeRealtimeControls.Binding> bindings = [];
		foreach (var pair in _eventFilterParameterEnvelopes)
			bindings.Add(new(0, pair.Key.Id, pair.Key.Parameter, pair.Value));
		_eventEnvelopeRealtime.SetBindings(bindings);
	}


	/// <summary>Preflight on isolated cloned state; compatible histories
	/// remain sample-exact while structural changes create fresh stage state.
	/// A failed preparation leaves both configuration and DSP untouched.</summary>
	internal (FilterInstance? Configuration, StreamingFilterChain? State)
		PrepareEventFilterUpdate(FilterInstance? proposed)
	{
		FilterInstance? copy = proposed?.Clone();
		if (copy is null)
			return (null, null);
		StreamingFilterChain candidate = EventFilterState is null
			? new StreamingFilterChain(new FilterChain(new[] { copy }),
				_sampleRate, FilterState.OutputChannelCount)
			: EventFilterState.Fork();
		if (EventFilterState is not null)
			candidate.Configure(new FilterChain(new[] { copy }));
		return (copy, candidate);
	}

	internal void ClearEventFilterParameterEnvelopes()
	{
		_eventFilterParameterEnvelopes.Clear();
		_eventFilterCompletionActions.Clear();
		RebindEventEnvelopeRealtime();
	}

	internal void PublishEventFilterUpdate(
		FilterInstance? configuration, StreamingFilterChain? state)
	{
		_eventFilterConfiguration = configuration;
		EventFilterState = state;
		RebuildEventEnvelopeRealtime();
	}

	internal EnvelopePlaybackState? PrepareEnclosingEnvelopeBinding(
		FlattenedSourceVolume scope, IEnvelopeCurve? curve, long frame)
	{
		if (curve is null) return null;
		EnvelopePlaybackState state = new(curve, frame, _sampleRate);
		if (scope.ParameterEnvelopeReleaseFrame is long released
			&& released >= frame)
			state.NoteOff(released);
		return state;
	}

	internal void PublishEnclosingEnvelopeBinding(FlattenedSourceVolume scope,
		int stageId, string parameter, EnvelopePlaybackState? state)
	{
		var key = (scope, stageId, parameter);
		if (state is null) _enclosingFilterParameterEnvelopes.Remove(key);
		else _enclosingFilterParameterEnvelopes[key] = state;
		RebindEnclosingEnvelopeRealtime();
	}

	internal void ClearEnclosingEnvelopeBindings(FlattenedSourceVolume scope)
	{
		foreach (var key in _enclosingFilterParameterEnvelopes.Keys
			.Where(key => ReferenceEquals(key.Scope, scope)).ToArray())
			_enclosingFilterParameterEnvelopes.Remove(key);
		RebindEnclosingEnvelopeRealtime();
	}

	internal void ReleaseEnclosingEnvelopeBindings(FlattenedSourceVolume scope,
		long frame)
	{
		foreach (var pair in _enclosingFilterParameterEnvelopes)
			if (ReferenceEquals(pair.Key.Scope, scope))
				pair.Value.NoteOff(frame);
	}

	internal void SynchronizeEnclosingFilterParameterEnvelopes(
		long frame, Action<string>? warn)
		=> _enclosingEnvelopeRealtime?.Apply(frame, EnclosingEventFilterState!, warn);

	private void RebuildEnclosingEnvelopeRealtime()
	{
		List<FilterInstance> layers = [];
		for (int i = EnclosingSourceVolumes.Count - 1; i >= 0; i--)
			if (EnclosingSourceVolumes[i].EventFilterConfiguration is FilterInstance filter)
				layers.Add(filter);
		_enclosingEnvelopeRealtime = layers.Count == 0 ? null
			: new NoteFilterEnvelopeRealtimeControls(new FilterChain(layers),
				_sampleRate);
		RebindEnclosingEnvelopeRealtime();
	}

	private void RebindEnclosingEnvelopeRealtime()
	{
		if (_enclosingEnvelopeRealtime is null) return;
		List<NoteFilterEnvelopeRealtimeControls.Binding> bindings = [];
		int layer = 0;
		for (int i = EnclosingSourceVolumes.Count - 1; i >= 0; i--)
		{
			FlattenedSourceVolume scope = EnclosingSourceVolumes[i];
			if (scope.EventFilterConfiguration is null) continue;
			foreach (var pair in _enclosingFilterParameterEnvelopes)
				if (ReferenceEquals(pair.Key.Scope, scope))
					bindings.Add(new(layer, pair.Key.Id, pair.Key.Parameter,
						pair.Value));
			layer++;
		}
		_enclosingEnvelopeRealtime.SetBindings(bindings);
	}

	internal void AdoptPreparedFirControls()
    {
        _eventEnvelopeRealtime?.AdoptPreparedFirs();
        _enclosingEnvelopeRealtime?.AdoptPreparedFirs();
        if (Sound is IFirPreparationSound source)
            source.AdoptPreparedFirControls(SoundState);
		if (_pendingLiveSynth is not FmSynthSound revised
			|| Sound is not FmSynthSound current)
			return;
		if (current.CanDeferSampleReplacementUntilFadeCompletes(
			revised, SoundState))
			return;
		if (!current.CanPrepareMultiExpansion(revised, SoundState))
		{
			UsesOlderAudio = true;
			CancelPendingLivePreparation();
			return;
		}
		if (current.TryPrepareRunningState(revised, SoundState))
		{
			CommitPreparedLiveSynth(current, revised);
			_pendingLiveSynth = null;
		}
		else
		{
			bool pending = current.RequestMultiExpansionPreparation(
				revised, SoundState);
			pending = current.RequestBoundLiveFirPreparation(
				revised, SoundState) || pending;
			if (!pending)
			{
				UsesOlderAudio = true;
				CancelPendingLivePreparation();
			}
		}
    }

    internal void QueuePendingFirControls(FirPreparationScheduler scheduler)
    {
        _eventEnvelopeRealtime?.QueuePendingFirs(scheduler);
        _enclosingEnvelopeRealtime?.QueuePendingFirs(scheduler);
        if (Sound is IFirPreparationSound source)
            source.QueuePendingFirControls(SoundState, scheduler);
    }

	internal bool TryPreparePendingNoteFilterEnvelopeControls()
	{
		bool prepared = _eventEnvelopeRealtime?.TryPreparePendingFirs() ?? false;
		return (_enclosingEnvelopeRealtime?.TryPreparePendingFirs() ?? false)
			|| prepared;
	}


	internal StreamingFilterChain? PrepareEnclosingEventFilterUpdate(
		FilterChain? proposed)
	{
		if (proposed is null || proposed.Count == 0)
			return null;
		if (EnclosingEventFilterState is null)
			return new StreamingFilterChain(proposed, _sampleRate,
				FilterState.OutputChannelCount);
		StreamingFilterChain candidate = EnclosingEventFilterState.Fork();
		candidate.Configure(proposed);
		return candidate;
	}

	internal void PublishEnclosingEventFilterUpdate(
		StreamingFilterChain? state)
	{
		EnclosingEventFilterState = state;
		RebuildEnclosingEnvelopeRealtime();
	}

	/// <summary>Selected flattened logical note Filters after this voice's
	/// own event layer, innermost scope first, each history private.</summary>
	public StreamingFilterChain? EnclosingEventFilterState { get; private set; }

	public int ConfiguredFilterTailFrames
	{
		get
		{
			long tail = (long)(ToneFilterState?.PreparedTailFrames ?? 0)
				+ (EventFilterState?.PreparedTailFrames ?? 0)
				+ (EnclosingEventFilterState?.PreparedTailFrames ?? 0);
			return (int)Math.Min(int.MaxValue, tail);
		}
	}

	public long StartFrame { get; }

	/// <summary>
	/// Physical tracker channel on which this voice was originally started.
	/// This identity remains stable after NNA migration to a virtual voice.
	/// </summary>
	public int OriginPhysicalChannel { get; }
	/// <summary>Logical channel owning this voice, even after NNA migration.</summary>
	public long OriginPhysicalPlaybackOwner { get; }

	/// <summary>The explicit virtual target (if any) where this voice
	/// originated. It survives NNA migration and prevents physical S7x
	/// past-note controls from stealing virtual-channel voices.</summary>
	internal VirtualChannelIdentity? OriginVirtualIdentity { get; init; }
	internal uint? OriginVirtualChannelId => OriginVirtualIdentity?.Slot;
	/// <summary>The cursor owning an invocation-local virtual target.
	/// Null denotes a legacy/global virtual target or physical voice.</summary>
	internal long? OriginScopedVirtualOwner { get; init; }
	/// <summary>Pattern cursor which created this physical voice. Unlike
	/// PhysicalPlaybackOwner, this separates independently canceled root
	/// Patterns that share physical owner zero. Retained across NNA.</summary>
	internal long? OriginPatternCursorId { get; set; }

	/// <summary>Immutable invocation-local source gain, separate from the
	/// mutable shared channel's tracker note volume.</summary>
	public double SourceGainMultiplier { get; }
	/// <summary>Caller-channel overall-volume ancestry remains live while
	/// descendant voices use their own independent logical channel memory.</summary>
	public IReadOnlyList<PlaybackChannelState> EnclosingVolumeChannels { get; }
	/// <summary>Each ancestor invocation contributes its own live note
	/// volume, even when the instigating channel has been reused since.</summary>
	internal IReadOnlyList<FlattenedSourceVolume> EnclosingSourceVolumes { get; }

	public double NoteVolume { get; internal set; }

	public double OverallVolume { get; internal set; }

	/// <summary>
	/// Persistent discrete surround routing captured from the physical channel.
	/// A displaced NNA voice retains this value after migration.
	/// </summary>
	public bool Surround { get; internal set; }

	internal bool HasPanningEnvelope => _panningEnvelope is not null;
	internal bool HasFilterEnvelope => _filterEnvelope is not null;

	public int ActiveOperatorCount => _operators.Count;

	public double BaselinePitchMultiplier
		=> _basePitchCurve is ConstantPitchCurve constant
			? constant.Multiplier
			: 1.0;

	public bool IsFading => _fadeStartFrame.HasValue;

	public bool IsNoteFadeRequested => _noteFadeRequested;

	internal NewNoteAction? NewNoteActionOverride
		=> _newNoteActionOverride;

	public long? FadeStartFrame => _fadeStartFrame;

	public long? FadeEndFrameExclusive => _fadeEndFrameExclusive;

	public TimeSpan? FadeDuration => _fadeDuration;

	internal void Retrigger(long absoluteFrame)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		long relativeFrame = absoluteFrame - StartFrame;

		SoundState.PlaybackOffset = TimeSpan.Zero;
		if (Sound is ISourceFrameSeekableSound sourceFrameSeekable)
		{
			sourceFrameSeekable.SetSourceFrameOffset(
				SoundState,
				0);
		}

		// Rearticulate this voice, not its channel or enclosing producers.
		// Preserve historical pitch-envelope values for trajectory integration.
		_volumeEnvelope?.Restart(absoluteFrame);
		_pitchEnvelope?.Restart(absoluteFrame);
		_panningEnvelope?.Restart(absoluteFrame);
		_filterEnvelope?.Restart(absoluteFrame);
		foreach (EnvelopePlaybackState envelope in _eventFilterParameterEnvelopes.Values)
			envelope.Restart(absoluteFrame);
		SoundState.NoteOffTime = null;
		SoundState.NoteOffDisposition = NoteOffDisposition.Definite;
		_fadeStartFrame = null;
		_fadeElapsedFramesAtStart = 0;
		_fadeEndFrameExclusive = null;
		_fadeDuration = null;
		_noteFadeRequested = false;
		_releaseFadeStartFrame = null;
		_releaseFadeEndFrame = null;
		_releaseFadeStarted = false;
		if (_pitchEnvelope is not null)
			RecomposePitchTrajectory(relativeFrame);
		SoundState.RestartPlaybackAt(relativeFrame);
		if (Sound is FmSynthSound synth)
			synth.RestartGraph(SoundState);
		ToneFilterState?.Reset();
		EventFilterState?.Reset();
		EnclosingEventFilterState?.Reset();

		Array.Clear(_previousOutputFrame);
		Array.Clear(_lastOutputFrame);
		_outputHistoryFrames = 0;
	}

	internal void ApplyNoteOff(long absoluteFrame, int sampleRate,
		long elapsedReleaseFrames = 0)
	{
		if (elapsedReleaseFrames < 0)
			throw new ArgumentOutOfRangeException(nameof(elapsedReleaseFrames));
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		// Note Off is a one-shot release transition. EnvelopePlaybackState
		// preserves its first release origin, so the terminal sound state
		// must not restart its release when another Off reaches this voice.
		if (SoundState.NoteOffTime.HasValue)
			return;

		// An edited Sample awaiting an earlier Source-local fade cannot
		// create a fresh onset once this note begins its release. The
		// deferred revision was eligible while held, but has now become
		// definitively missed by this still-sounding note. Invalidate its
		// worker mailbox at the same Note Off boundary, not at some later
		// block's AdoptPreparedFirControls poll; preserve the original
		// Sample mix and the one-shot release origin below.
		if (_pendingLiveSynth is FmSynthSound revised
			&& Sound is FmSynthSound current
			&& current.CanDeferSampleReplacementUntilFadeCompletes(
				revised, SoundState))
		{
			UsesOlderAudio = true;
			CancelPendingLivePreparation();
		}

		// The PlaybackVoice is the outermost Instrument envelope controller.
		// When it owns a sustain loop, the flattened terminal source receives
		// Indefinite Off: it must supply audio while that loop releases.
		SoundState.NoteOffDisposition = HasLocalSustainRelease()
			|| Configuration.ReleaseFadeDuration.HasValue
			? NoteOffDisposition.Indefinite : NoteOffDisposition.Definite;
		long relativeFrame = absoluteFrame - StartFrame;
		SoundState.NoteOffTime = FrameTime.FrameStartTime(
			relativeFrame,
			sampleRate);

		SoundState.ElapsedReleaseFrames = elapsedReleaseFrames;
		_volumeEnvelope?.NoteOff(absoluteFrame, elapsedReleaseFrames);
		_pitchEnvelope?.NoteOff(absoluteFrame, elapsedReleaseFrames);
		_panningEnvelope?.NoteOff(absoluteFrame, elapsedReleaseFrames);
		_filterEnvelope?.NoteOff(absoluteFrame, elapsedReleaseFrames);
		foreach (EnvelopePlaybackState envelope in _eventFilterParameterEnvelopes.Values)
			envelope.NoteOff(absoluteFrame, elapsedReleaseFrames);
		if (elapsedReleaseFrames != 0)
			foreach (EnvelopePlaybackState envelope in _enclosingFilterParameterEnvelopes.Values)
				envelope.NoteOff(absoluteFrame, elapsedReleaseFrames);
		UpdateReleaseFadeProjection(absoluteFrame);
	}

	/// <summary>Project the independent release ramp before rendering a
	/// block or checking its retirement. A completed zero envelope needs
	/// no ramp. Once the ramp starts, later envelope controls cannot
	/// restart its clock. Paused unfinished or unbounded releases have
	/// no invented completion time.</summary>
	internal long? UpdateReleaseFadeProjection(long absoluteFrame)
	{
		if (Configuration.ReleaseFadeDuration is not TimeSpan duration
			|| !SoundState.NoteOffTime.HasValue)
			return null;
		if (_releaseFadeStarted)
			return _releaseFadeEndFrame;

		if (_volumeEnvelope is null)
		{
			_releaseFadeStartFrame = checked(StartFrame
				+ FrameTime.Ceiling(SoundState.NoteOffTime.Value, _sampleRate)
				- SoundState.ElapsedReleaseFrames);
		}
		else
		{
			_releaseFadeStartFrame = _volumeEnvelope.IsZeroAfterCompletion
				? null : _volumeEnvelope.ProjectReleaseCompletionFrame(absoluteFrame);
		}

		_releaseFadeEndFrame = _releaseFadeStartFrame is long start
			? checked(start + FrameTime.Ceiling(duration, _sampleRate))
			: null;
		_releaseFadeStarted = _releaseFadeStartFrame is long origin
			&& origin <= absoluteFrame;
		return _releaseFadeEndFrame;
	}

	internal double GetReleaseFadeGain(long absoluteFrame)
	{
		if (_releaseFadeStartFrame is not long start || absoluteFrame < start
			|| Configuration.ReleaseFadeDuration is not TimeSpan duration)
			return 1.0;
		Int128 elapsed = ((Int128)absoluteFrame - start) * TimeSpan.TicksPerSecond;
		Int128 length = (Int128)duration.Ticks * _sampleRate;
		return elapsed >= length ? 0.0 : 1.0 - (double)elapsed / (double)length;
	}

	/// <summary>Only enabled, configured sustain loops participate in an
	/// actual release. A non-looped envelope cannot turn Definite Off into
	/// Indefinite Off merely by existing.</summary>
	private bool HasLocalSustainRelease()
	{
		if (_volumeEnvelope?.HasSustainLoop == true
			|| _pitchEnvelope?.HasSustainLoop == true
			|| _panningEnvelope?.HasSustainLoop == true
			|| _filterEnvelope?.HasSustainLoop == true)
			return true;
		foreach (EnvelopePlaybackState envelope in _eventFilterParameterEnvelopes.Values)
			if (envelope.HasSustainLoop) return true;
		foreach (EnvelopePlaybackState envelope in _enclosingFilterParameterEnvelopes.Values)
			if (envelope.HasSustainLoop) return true;
		return false;
	}

	internal bool HasLocalReleaseLifecycle => HasLocalSustainRelease();

	/// <summary>The LAST completed sustain-loop release, not just the
	/// Volume envelope. Null means either no locally-owned release or an
	/// unbounded/paused release: see HasLocalReleaseLifecycle.</summary>
	internal long? GetLocalReleaseCompletionFrameExclusive(long absoluteFrame)
	{
		long? latest = null;
		bool unbounded = false;
		void Include(EnvelopePlaybackState? envelope)
		{
			if (envelope?.HasSustainLoop != true) return;
			long? end = envelope.GetEndFrameExclusiveAfterNoteOff(absoluteFrame);
			if (!end.HasValue) unbounded = true;
			else latest = latest.HasValue ? Math.Max(latest.Value, end.Value) : end;
		}
		Include(_volumeEnvelope);
		Include(_pitchEnvelope);
		Include(_panningEnvelope);
		Include(_filterEnvelope);
		foreach (EnvelopePlaybackState envelope in _eventFilterParameterEnvelopes.Values)
			Include(envelope);
		foreach (EnvelopePlaybackState envelope in _enclosingFilterParameterEnvelopes.Values)
			Include(envelope);
		return unbounded ? null : latest;
	}

	/// <summary>A permanently-zero final Volume gain proves that all
	/// downstream audio is silent, even if other release clocks run longer.
	/// Unlike a crossing of zero, only a completed zero endpoint qualifies.</summary>
	internal long? GetVolumeEnvelopeEndFrameExclusiveAfterNoteOff(
		long absoluteFrame)
		=> _volumeEnvelope?.IsZeroAfterCompletion == true
			? _volumeEnvelope.GetEndFrameExclusiveAfterNoteOff(absoluteFrame)
			: null;

	internal void SetEnvelopeEnabled(
		EnvelopeTarget target,
		long absoluteFrame,
		bool enabled)
	{
		EnvelopePlaybackState? envelope = target switch
		{
			EnvelopeTarget.Volume => _volumeEnvelope,
			EnvelopeTarget.Pitch => _pitchEnvelope,
			EnvelopeTarget.Panning => _panningEnvelope,
			EnvelopeTarget.Filter => _filterEnvelope,
			_ => throw new ArgumentOutOfRangeException(nameof(target)),
		};

		if (target == EnvelopeTarget.Volume)
			UpdateReleaseFadeProjection(absoluteFrame);
		envelope?.SetEnabled(absoluteFrame, enabled);
		if (target == EnvelopeTarget.Volume)
			UpdateReleaseFadeProjection(absoluteFrame);

		if (target == EnvelopeTarget.Pitch && _pitchEnvelope is not null)
		{
			RecomposePitchTrajectory(
				absoluteFrame - StartFrame);
		}
		else if (target == EnvelopeTarget.Panning)
		{
			SynchronizePanningEnvelope(absoluteFrame);
		}
		else if (target == EnvelopeTarget.Filter)
		{
			SynchronizeFilterEnvelope(absoluteFrame);
		}
	}

	internal double GetVolumeEnvelopeValue(long absoluteFrame)
		=> _volumeEnvelope?.GetValue(absoluteFrame) ?? 1.0;

	internal void SetBasePosition(
		long absoluteFrame,
		Vector3 position)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		_basePosition = position;
		SynchronizePanningEnvelope(absoluteFrame);
	}

	internal void SynchronizePanningEnvelope(long absoluteFrame)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		if (_panningEnvelope is null || Surround)
		{
			SoundState.Position = _basePosition;
			return;
		}

		double baseX = _basePosition.X;
		if (baseX < -1.0 || baseX > 1.0)
		{
			SoundState.Position = _basePosition;
			return;
		}

		double envelope = Math.Clamp(
			_panningEnvelope.GetValue(absoluteFrame),
			-1.0,
			1.0);
		double excursion = 1.0 - Math.Abs(baseX);
		SoundState.Position = new Vector3(
			(float)Math.Clamp(
				baseX + envelope * excursion,
				-1.0,
				1.0),
			_basePosition.Y,
			_basePosition.Z);
	}

	internal void SetBaseFilterParameters(
		long absoluteFrame,
		ResonantFilterParameters parameters)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		_baseFilterParameters = parameters;
		SynchronizeFilterEnvelope(absoluteFrame);
	}

	internal void SynchronizeFilterEnvelope(long absoluteFrame)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));

		if (_filterEnvelope is null)
		{
			FilterState.SetParameters(_baseFilterParameters);
			return;
		}

		double cutoff = Math.Clamp(
			_filterEnvelope.GetValue(absoluteFrame),
			0.0,
			1.0);
		FilterState.SetParameters(
			new ResonantFilterParameters(
				cutoff,
				_baseFilterParameters.Resonance));
	}

	internal void BeginFade(long absoluteFrame, TimeSpan duration, int sampleRate,
		long elapsedFadeFrames = 0)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (duration < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(duration));

		if (elapsedFadeFrames < 0)
			throw new ArgumentOutOfRangeException(nameof(elapsedFadeFrames));
		long durationFrames = FrameTime.Ceiling(duration, sampleRate);
		long end = checked(absoluteFrame + Math.Max(0, durationFrames - elapsedFadeFrames));
		_fadeStartFrame = absoluteFrame;
		_fadeElapsedFramesAtStart = elapsedFadeFrames;
		_fadeDuration = duration;
		_fadeEndFrameExclusive = end;
	}

	internal void SetNewNoteActionOverride(
		NewNoteAction action)
	{
		if (!Enum.IsDefined(action))
			throw new ArgumentOutOfRangeException(nameof(action));

		_newNoteActionOverride = action;
	}

	internal void RequestNoteFade(
		long absoluteFrame,
		int sampleRate)
		=> RequestNoteFade(
			absoluteFrame,
			sampleRate,
			Configuration.NoteFadeDuration);

	internal void RequestNoteFade(
		long absoluteFrame,
		int sampleRate,
		TimeSpan? fadeDuration,
		long elapsedFadeFrames = 0)
	{
		if (elapsedFadeFrames < 0)
			throw new ArgumentOutOfRangeException(nameof(elapsedFadeFrames));
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (fadeDuration.HasValue
			&& fadeDuration.Value < TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(fadeDuration));
		}

		_noteFadeRequested = true;

		if (fadeDuration.HasValue)
		{
			BeginFade(
				absoluteFrame,
				fadeDuration.Value,
				sampleRate, elapsedFadeFrames);
		}
	}

	internal double GetFadeGain(long absoluteFrame, int sampleRate)
	{
		if (!_fadeStartFrame.HasValue || !_fadeDuration.HasValue)
			return 1.0;

		long fadeStart = _fadeStartFrame.Value;
		if (absoluteFrame < fadeStart)
			return 1.0;

		Int128 elapsed = ((Int128)absoluteFrame - fadeStart + _fadeElapsedFramesAtStart)
			* TimeSpan.TicksPerSecond;
		Int128 duration = (Int128)_fadeDuration.Value.Ticks * sampleRate;

		if (elapsed >= duration)
			return 0.0;

		return 1.0 - (double)elapsed / (double)duration;
	}

	internal void SetVibrato(
		long absoluteFrame,
		TimeSpan eventTime,
		double tempo,
		int sampleRate,
		byte speed,
		byte depth,
		TrackerWaveform waveform,
		double depthScale)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (!(tempo > 0.0) || double.IsNaN(tempo) || double.IsInfinity(tempo))
			throw new ArgumentOutOfRangeException(nameof(tempo));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (!Enum.IsDefined(waveform))
			throw new ArgumentOutOfRangeException(nameof(waveform));
		if (!(depthScale >= 0.0)
			|| double.IsNaN(depthScale)
			|| double.IsInfinity(depthScale))
		{
			throw new ArgumentOutOfRangeException(nameof(depthScale));
		}

		CommitVibratoPhaseThrough(absoluteFrame);
		if (_activeVibrato is not null)
			RemovePitchOperator(_activeVibrato.Operator);

		long randomStartIndex = 0;
		if (waveform == TrackerWaveform.Random)
			randomStartIndex = checked(++_vibratoRandomAnchorIndex);

		TrackerVibratoPitchCurve vibratoCurve = new(
			_vibratoPhase,
			speed,
			depth,
			_tickClock,
			absoluteFrame,
			waveform,
			_modulationSeed ^ 0x5649425241544F52UL,
			randomStartIndex,
			depthScale);

		FunctionalRowPlaybackOperator vibratoOperator = new(
			PlaybackParameter.PitchLinearUnits,
			(wallTimeSeconds, _) =>
			{
				long frame = WallTimeToFrame(wallTimeSeconds);
				double multiplier = vibratoCurve.GetMultiplier(
					Math.Max(0, frame - absoluteFrame));
				return TrackerVibrato.LinearSlideUnitsPerOctave
					* Math.Log2(multiplier);
			},
			commitOnExpire: false);
		AddPitchOperator(vibratoOperator, absoluteFrame);

		_activeVibrato = new ActiveVibrato
		{
			Speed = speed,
			Waveform = waveform,
			StartTickPosition = _tickClock.GetTickPosition(absoluteFrame),
			StartPhase = _vibratoPhase,
			RandomStartIndex = randomStartIndex,
			Operator = vibratoOperator,
		};

		long relativeFrame = absoluteFrame - StartFrame;
		_vibratoPitchCurve = vibratoCurve;
		_vibratoPitchCurveStartFrame = relativeFrame;
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void ClearPitchModulation(
		long absoluteFrame,
		TimeSpan eventTime)
	{
		if (absoluteFrame < StartFrame)
			return;

		CommitVibratoPhaseThrough(absoluteFrame);
		if (_activeVibrato is not null)
			RemovePitchOperator(_activeVibrato.Operator);
		_activeVibrato = null;

		long relativeFrame = absoluteFrame - StartFrame;
		_vibratoPitchCurve = new ConstantPitchCurve(1.0);
		_vibratoPitchCurveStartFrame = relativeFrame;
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void SetArpeggio(
		long absoluteFrame,
		double tempo,
		int sampleRate,
		byte firstSemitones,
		byte secondSemitones)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));

		if (_activeArpeggioOperator is not null)
			RemovePitchOperator(_activeArpeggioOperator);

		long relativeFrame = absoluteFrame - StartFrame;
		TrackerArpeggioPitchCurve arpeggioCurve = new(
			firstSemitones,
			secondSemitones,
			_tickClock,
			absoluteFrame);
		_arpeggioPitchCurve = arpeggioCurve;
		_arpeggioPitchCurveStartFrame = relativeFrame;

		_activeArpeggioOperator = new FunctionalRowPlaybackOperator(
			PlaybackParameter.PitchLinearUnits,
			(wallTimeSeconds, _) =>
			{
				long frame = WallTimeToFrame(wallTimeSeconds);
				double multiplier = arpeggioCurve.GetMultiplier(
					Math.Max(0, frame - absoluteFrame));
				return TrackerVibrato.LinearSlideUnitsPerOctave
					* Math.Log2(multiplier);
			},
			commitOnExpire: false);
		AddPitchOperator(_activeArpeggioOperator, absoluteFrame);
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void ClearArpeggio(long absoluteFrame)
	{
		if (absoluteFrame < StartFrame)
			return;

		if (_activeArpeggioOperator is not null)
		{
			RemovePitchOperator(_activeArpeggioOperator);
			_activeArpeggioOperator = null;
		}

		long relativeFrame = absoluteFrame - StartFrame;
		_arpeggioPitchCurve = new ConstantPitchCurve(1.0);
		_arpeggioPitchCurveStartFrame = relativeFrame;
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void SetTremolo(
		long absoluteFrame,
		TimeSpan eventTime,
		double tempo,
		int sampleRate,
		byte speed,
		byte depth,
		TrackerWaveform waveform)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (!Enum.IsDefined(waveform))
			throw new ArgumentOutOfRangeException(nameof(waveform));

		CommitTremoloPhaseThrough(absoluteFrame);
		if (_activeTremolo is not null)
			_operators.Remove(_activeTremolo.Operator);

		long randomStartIndex = 0;
		if (waveform == TrackerWaveform.Random)
			randomStartIndex = checked(++_tremoloRandomAnchorIndex);

		TrackerTremoloVolumeCurve tremoloCurve = new(
			_tremoloPhase,
			speed,
			depth,
			_tickClock,
			absoluteFrame,
			waveform,
			_modulationSeed ^ 0x5452454D4F4C4F00UL,
			randomStartIndex);

		FunctionalRowPlaybackOperator tremoloOperator = new(
			PlaybackParameter.NoteVolume,
			(wallTimeSeconds, _) =>
			{
				long frame = WallTimeToFrame(wallTimeSeconds);
				return tremoloCurve.GetOffsetTrackerUnits(
					Math.Max(0, frame - absoluteFrame)) / 64.0;
			},
			commitOnExpire: false);
		_operators.Add(tremoloOperator);

		_activeTremolo = new ActiveTremolo
		{
			Speed = speed,
			Waveform = waveform,
			StartTickPosition = _tickClock.GetTickPosition(absoluteFrame),
			StartPhase = _tremoloPhase,
			RandomStartIndex = randomStartIndex,
			Operator = tremoloOperator,
		};

		_tremoloVolumeCurve = tremoloCurve;
		_tremoloVolumeCurveStartFrame = absoluteFrame;
	}

	internal void ClearTremolo(
		long absoluteFrame,
		TimeSpan eventTime)
	{
		if (absoluteFrame < StartFrame)
			return;

		CommitTremoloPhaseThrough(absoluteFrame);
		if (_activeTremolo is not null)
			_operators.Remove(_activeTremolo.Operator);
		_activeTremolo = null;
		_tremoloVolumeCurve = null;
		_tremoloVolumeCurveStartFrame = absoluteFrame;
	}

	/// <summary>Snap the existing voice to a locally absolute musical pitch.
	/// Cancel persistent slides/portamento, but retain live transient vibrato,
	/// arpeggio, pitch envelopes and inherited private pitch modulation.</summary>
	internal void SetPlaybackFrequency(
		long absoluteFrame, double frequencyHz, double localPitchContext)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (!(frequencyHz > 0.0) || !double.IsFinite(frequencyHz))
			throw new ArgumentOutOfRangeException(nameof(frequencyHz));
		if (!(localPitchContext > 0.0) || !double.IsFinite(localPitchContext))
			throw new ArgumentOutOfRangeException(nameof(localPitchContext));

		long relativeFrame = absoluteFrame - StartFrame;
		if (_activePitchSlide is not null)
		{
			RemovePitchOperator(_activePitchSlide.Operator);
			_activePitchSlide = null;
		}
		if (_activeTonePortamento is not null)
		{
			RemovePitchOperator(_activeTonePortamento.Operator);
			_activeTonePortamento = null;
		}
		_tonePortamentoTargetBaseMultiplier = null;
		_activeTonePortamentoCurve = null;
		_tonePortamentoContinuationBaseMultiplier = null;

		// The temporary neutral curve measures only surviving transient
		// modulation. Do not divide out the current private-parent pitch:
		// inheritance must remain dynamically transposing this local target.
		_basePitchCurve = new ConstantPitchCurve(1.0);
		_basePitchCurveStartFrame = relativeFrame;
		RecomposePitchTrajectory(relativeFrame);
		double inheritedRatio = _inheritedPitch is null ? 1.0
			: _inheritedPitch(absoluteFrame) / _inheritedPitchAtStart;
		double transient = SoundState.PitchTrajectory.GetMultiplier(relativeFrame)
			/ inheritedRatio;
		double composedPitch = frequencyHz
			/ SequencingConstants.ReferenceC4FrequencyHz * localPitchContext;
		double newBase = composedPitch
			/ (_initialNotePitchMultiplier
				* SoundState.PlaybackSpeedMultiplier * transient);
		if (!(newBase > 0.0) || !double.IsFinite(newBase))
			throw new InvalidOperationException(
				"Absolute frequency yielded a non-finite pitch multiplier.");
		_basePitchCurve = new ConstantPitchCurve(newBase);
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void AdjustPitchLinearUnits(
		long absoluteFrame,
		double linearUnits)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (double.IsNaN(linearUnits)
			|| double.IsInfinity(linearUnits))
		{
			throw new ArgumentOutOfRangeException(nameof(linearUnits));
		}

		long relativeFrame = absoluteFrame - StartFrame;
		double currentBase = GetBasePitchMultiplier(relativeFrame);
		double adjusted =
			currentBase
			* Math.Pow(
				2.0,
				linearUnits / TrackerVibrato.LinearSlideUnitsPerOctave);

		_activeTonePortamentoCurve = null;
		_tonePortamentoContinuationBaseMultiplier = null;

		_basePitchCurve = new ConstantPitchCurve(adjusted);
		_basePitchCurveStartFrame = relativeFrame;

		RecomposePitchTrajectory(relativeFrame);
	}

	internal void SetPitchSlide(
		long absoluteFrame,
		double tempo,
		int ticksPerRow,
		int sampleRate,
		double linearUnitsPerTick)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (ticksPerRow <= 0)
			throw new ArgumentOutOfRangeException(nameof(ticksPerRow));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (double.IsNaN(linearUnitsPerTick)
			|| double.IsInfinity(linearUnitsPerTick))
		{
			throw new ArgumentOutOfRangeException(nameof(linearUnitsPerTick));
		}

		long relativeFrame = absoluteFrame - StartFrame;
		double currentBase = GetBasePitchMultiplier(relativeFrame);

		if (_activePitchSlide is not null)
		{
			RemovePitchOperator(_activePitchSlide.Operator);
			_activePitchSlide = null;
		}

		_activeTonePortamentoCurve = null;
		_tonePortamentoContinuationBaseMultiplier = null;

		_basePitchCurve = new ConstantPitchCurve(currentBase);
		_basePitchCurveStartFrame = relativeFrame;

		LinearRowPlaybackOperator pitchOperator = new(
			PlaybackParameter.PitchLinearUnits,
			totalDelta:
				linearUnitsPerTick
					* Math.Max(0, ticksPerRow - 1),
			rowSpan: ticksPerRow,
			commitOnExpire: true);
		AddPitchOperator(
			pitchOperator,
			absoluteFrame);
		_activePitchSlide = new ActivePitchSlide
		{
			StartFrame = absoluteFrame,
			TicksPerRow = ticksPerRow,
			Operator = pitchOperator,
		};

		RecomposePitchTrajectory(relativeFrame);
	}

	internal void ClearPitchSlide(long absoluteFrame)
	{
		if (absoluteFrame < StartFrame)
			return;

		long relativeFrame = absoluteFrame - StartFrame;
		double currentBase = GetBasePitchMultiplier(relativeFrame);

		if (_activePitchSlide is not null)
		{
			_operators.Expire(
				_activePitchSlide.Operator,
				GetWallTimeSeconds(absoluteFrame),
				GetOperatorRowTime(
					_activePitchSlide.StartFrame,
					_activePitchSlide.TicksPerRow,
					absoluteFrame));
			_pitchOperators.RemoveAll(
				binding => ReferenceEquals(
					binding.Operator,
					_activePitchSlide.Operator));
			_activePitchSlide = null;
		}

		_basePitchCurve = new ConstantPitchCurve(currentBase);
		_basePitchCurveStartFrame = relativeFrame;
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void SetTonePortamento(
		long absoluteFrame,
		double tempo,
		int ticksPerRow,
		int sampleRate,
		double linearUnitsPerTick,
		double? targetPitchMultiplier,
		bool glissando,
		bool instant = false)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (ticksPerRow <= 0)
			throw new ArgumentOutOfRangeException(nameof(ticksPerRow));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (double.IsNaN(linearUnitsPerTick)
			|| double.IsInfinity(linearUnitsPerTick)
			|| linearUnitsPerTick < 0.0)
		{
			throw new ArgumentOutOfRangeException(nameof(linearUnitsPerTick));
		}

		if (targetPitchMultiplier.HasValue)
		{
			if (!(targetPitchMultiplier.Value > 0.0)
				|| double.IsNaN(targetPitchMultiplier.Value)
				|| double.IsInfinity(targetPitchMultiplier.Value))
			{
				throw new ArgumentOutOfRangeException(nameof(targetPitchMultiplier));
			}

			_tonePortamentoTargetBaseMultiplier =
				targetPitchMultiplier.Value / SoundState.PitchMultiplier;
		}

		if (!_tonePortamentoTargetBaseMultiplier.HasValue)
			return;

		CommitTonePortamento(
			absoluteFrame,
			preserveContinuousContinuation: !instant);

		long relativeFrame = absoluteFrame - StartFrame;
		if (instant)
		{
			// GFF changes only the existing voice's base pitch: its
			// source position, envelopes, vibrato and other operators
			// continue without retriggering or an artificial speed ramp.
			_basePitchCurve = new ConstantPitchCurve(
				_tonePortamentoTargetBaseMultiplier.Value);
			_basePitchCurveStartFrame = relativeFrame;
			_activeTonePortamentoCurve = null;
			_activeTonePortamentoCurveStartFrame = relativeFrame;
			_tonePortamentoContinuationBaseMultiplier = null;
			RecomposePitchTrajectory(relativeFrame);
			return;
		}
		double audibleBase = GetBasePitchMultiplier(relativeFrame);
		double continuousBase =
			_tonePortamentoContinuationBaseMultiplier
				?? audibleBase;

		TrackerTonePortamentoCurve curve = new(
			continuousBase,
			_tonePortamentoTargetBaseMultiplier.Value,
			linearUnitsPerTick,
			_tickClock,
			absoluteFrame,
			ticksPerRow,
			glissando);

		FunctionalRowPlaybackOperator playbackOperator = new(
			PlaybackParameter.PitchLinearUnits,
			(_, rowTime) =>
			{
				double audible =
					curve.GetMultiplierForRowTime(rowTime);
				return TrackerVibrato.LinearSlideUnitsPerOctave
					* Math.Log2(audible / audibleBase);
			},
			commitOnExpire: true);
		AddPitchOperator(
			playbackOperator,
			absoluteFrame);

		_activeTonePortamento = new ActiveTonePortamento
		{
			StartFrame = absoluteFrame,
			TicksPerRow = ticksPerRow,
			Curve = curve,
			Operator = playbackOperator,
		};

		_activeTonePortamentoCurve = curve;
		_activeTonePortamentoCurveStartFrame = relativeFrame;
		_tonePortamentoContinuationBaseMultiplier = null;

		_basePitchCurve = new ConstantPitchCurve(audibleBase);
		_basePitchCurveStartFrame = relativeFrame;
		RecomposePitchTrajectory(relativeFrame);
	}

	internal void ClearTonePortamento(long absoluteFrame)
	{
		if (absoluteFrame < StartFrame)
			return;

		CommitTonePortamento(
			absoluteFrame,
			preserveContinuousContinuation: true);
		RecomposePitchTrajectory(
			absoluteFrame - StartFrame);
	}

	private void CommitTonePortamento(
		long absoluteFrame,
		bool preserveContinuousContinuation)
	{
		ActiveTonePortamento? active =
			_activeTonePortamento;
		if (active is null)
			return;

		long relativeFrame =
			absoluteFrame - StartFrame;
		double rowTime =
			GetOperatorRowTime(
				active.StartFrame,
				active.TicksPerRow,
				absoluteFrame);

		PlaybackParameterDeltas committed =
			_operators.Expire(
				active.Operator,
				GetWallTimeSeconds(absoluteFrame),
				rowTime);
		_pitchOperators.RemoveAll(
			binding => ReferenceEquals(
				binding.Operator,
				active.Operator));

		double baseMultiplier =
			_basePitchCurve.GetMultiplier(
				checked(
					relativeFrame
						- _basePitchCurveStartFrame));
		double committedMultiplier =
			baseMultiplier
			* Math.Pow(
				2.0,
				committed[
					PlaybackParameter.PitchLinearUnits]
					/ TrackerVibrato.LinearSlideUnitsPerOctave);

		_tonePortamentoContinuationBaseMultiplier =
			preserveContinuousContinuation
				? active.Curve.GetContinuousMultiplierForRowTime(
					rowTime)
				: null;

		_basePitchCurve =
			new ConstantPitchCurve(committedMultiplier);
		_basePitchCurveStartFrame = relativeFrame;
		_activeTonePortamento = null;
		_activeTonePortamentoCurve = null;
		_activeTonePortamentoCurveStartFrame = relativeFrame;
	}

	internal bool HasActiveNativeParametric
		=> _nativeParametric.Count != 0;

	internal void BeginNativeParametric(
		StartParametricEffectCommand command, long absoluteFrame,
		long? ownerId = null)
	{
		if (command.Parameter is not (
			ParametricEffectParameter.NoteVolume or
			ParametricEffectParameter.PitchLinearUnits))
			throw new NotSupportedException(
				"Voice-native effect requires a note-volume or pitch target.");
		ActiveParametricEffect active = new(
			command, absoluteFrame, _sampleRate, _tickClock)
			{ OwnerId = ownerId };
		if (command.Parameter == ParametricEffectParameter.PitchLinearUnits)
			AddPitchOperator(active.Operator, absoluteFrame);
		else
			_operators.Add(active.Operator);
		_nativeParametric.Add(active);
		if (command.Parameter == ParametricEffectParameter.PitchLinearUnits)
			RecomposePitchTrajectory(absoluteFrame - StartFrame);
		SynchronizeNativeParametric(absoluteFrame);
	}

	internal void CancelNativeParametric(long ownerId, long frame)
	{
		bool pitchChanged = false;
		for (int i = _nativeParametric.Count - 1; i >= 0; i--)
		{
			ActiveParametricEffect effect = _nativeParametric[i];
			if (effect.OwnerId != ownerId)
				continue;
			_nativeParametric.RemoveAt(i);
			_operators.Remove(effect.Operator);
			if (effect.Parameter == ParametricEffectParameter.PitchLinearUnits)
			{
				_pitchOperators.RemoveAll(binding =>
					ReferenceEquals(binding.Operator, effect.Operator));
				pitchChanged = true;
			}
		}
		if (pitchChanged)
			RecomposePitchTrajectory(frame - StartFrame);
	}

	internal void SynchronizeNativeParametric(long absoluteFrame)
	{
		for (int i = _nativeParametric.Count - 1; i >= 0; i--)
		{
			ActiveParametricEffect active = _nativeParametric[i];
			if (!active.Advance(absoluteFrame, _operators,
				out PlaybackParameterDeltas? committed))
				continue;
			_nativeParametric.RemoveAt(i);
			if (active.Parameter == ParametricEffectParameter.NoteVolume)
			{
				CommitNoteVolumeDelta(committed![PlaybackParameter.NoteVolume]);
			}
			else
			{
				_pitchOperators.RemoveAll(binding =>
					ReferenceEquals(binding.Operator, active.Operator));
				double delta = committed![PlaybackParameter.PitchLinearUnits];
				if (delta != 0.0)
					AdjustPitchLinearUnits(absoluteFrame, delta);
				else
					RecomposePitchTrajectory(absoluteFrame - StartFrame);
			}
		}
	}

	internal void SetNoteVolume(double volume)
	{
		CancelNoteVolumeSlide();
		NoteVolume = volume;
		_retriggerInitializationVolume = null;
	}

	internal double GetRetriggerBasePitch(long absoluteFrame)
	{
		SynchronizeNativeParametric(absoluteFrame);
		return GetBasePitchMultiplier(absoluteFrame - StartFrame);
	}

	internal void RestoreRetriggerBaseVolume(double volume)
	{
		_retriggerInitializationVolume = NoteVolume;
		NoteVolume = volume;
	}

	internal void ApplyRetriggerVolume(long absoluteFrame, byte transform)
	{
		double volume = TrackerRetrigger.ApplyVolumeTransform(
			GetBaseNoteVolume(absoluteFrame), transform);
		// Preserve the independent baseline, including the accrued slide
		// contribution which the existing retrigger policy terminates.
		CommitNoteVolumeSlide(absoluteFrame);
		_retriggerInitializationVolume ??= NoteVolume;
		NoteVolume = volume;
	}

	internal double GetRememberedNoteVolume(long absoluteFrame)
	{
		double current = GetBaseNoteVolume(absoluteFrame);
		return _retriggerInitializationVolume is double remembered
			? Math.Clamp(remembered + _operators.GetPersistentTotalDelta(
				PlaybackParameter.NoteVolume), 0.0, 1.0)
			: current;
	}

	private void CommitNoteVolumeDelta(double delta)
	{
		NoteVolume = Math.Clamp(NoteVolume + delta, 0.0, 1.0);
		if (_retriggerInitializationVolume is double remembered)
			_retriggerInitializationVolume = Math.Clamp(remembered + delta, 0.0, 1.0);
	}

	internal double AdjustNoteVolume(
		long absoluteFrame,
		double trackerUnits)
	{
		if (double.IsNaN(trackerUnits)
			|| double.IsInfinity(trackerUnits))
		{
			throw new ArgumentOutOfRangeException(nameof(trackerUnits));
		}

		double adjusted = Math.Clamp(
			GetBaseNoteVolume(absoluteFrame)
				+ trackerUnits / 64.0,
			0.0,
			1.0);

		// An independent persistent volume adjustment affects both bases;
		// it must not promote Qxy's accumulated transform into memory.
		double? remembered = _retriggerInitializationVolume.HasValue
			? Math.Clamp(GetRememberedNoteVolume(absoluteFrame)
				+ trackerUnits / 64.0, 0.0, 1.0)
			: null;
		SetNoteVolume(adjusted);
		_retriggerInitializationVolume = remembered;
		return remembered ?? adjusted;
	}

	internal void SetNoteVolumeSlide(
		long absoluteFrame,
		double tempo,
		int ticksPerRow,
		int sampleRate,
		double trackerUnitsPerTick)
	{
		if (absoluteFrame < StartFrame)
			throw new ArgumentOutOfRangeException(nameof(absoluteFrame));
		if (ticksPerRow <= 0)
			throw new ArgumentOutOfRangeException(nameof(ticksPerRow));
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (double.IsNaN(trackerUnitsPerTick)
			|| double.IsInfinity(trackerUnitsPerTick))
		{
			throw new ArgumentOutOfRangeException(nameof(trackerUnitsPerTick));
		}

		CommitNoteVolumeSlide(absoluteFrame);

		LinearRowPlaybackOperator playbackOperator = new(
			PlaybackParameter.NoteVolume,
			totalDelta:
				trackerUnitsPerTick
					* Math.Max(0, ticksPerRow - 1)
					/ 64.0,
			rowSpan: ticksPerRow,
			commitOnExpire: true);
		_operators.Add(playbackOperator);

		_activeNoteVolumeSlide =
			new ActiveNoteVolumeSlide
			{
				StartFrame = absoluteFrame,
				TicksPerRow = ticksPerRow,
				Operator = playbackOperator,
			};
	}

	internal double ClearNoteVolumeSlide(long absoluteFrame)
	{
		CommitNoteVolumeSlide(absoluteFrame);
		return _retriggerInitializationVolume ?? NoteVolume;
	}

	private void CommitNoteVolumeSlide(long absoluteFrame)
	{
		ActiveNoteVolumeSlide? slide =
			_activeNoteVolumeSlide;
		if (slide is null)
			return;

		PlaybackParameterDeltas committed =
			_operators.Expire(
				slide.Operator,
				GetWallTimeSeconds(absoluteFrame),
				GetOperatorRowTime(
					slide.StartFrame,
					slide.TicksPerRow,
					absoluteFrame));

		CommitNoteVolumeDelta(committed[PlaybackParameter.NoteVolume]);
		_activeNoteVolumeSlide = null;
	}

	private void CancelNoteVolumeSlide()
	{
		if (_activeNoteVolumeSlide is null)
			return;

		_operators.Remove(
			_activeNoteVolumeSlide.Operator);
		_activeNoteVolumeSlide = null;
	}

	internal double GetBaseNoteVolume(long absoluteFrame)
	{
		SynchronizeNativeParametric(absoluteFrame);
		ActiveNoteVolumeSlide? slide =
			_activeNoteVolumeSlide;
		if (slide is not null)
		{
			slide.Operator.Update(
				GetWallTimeSeconds(absoluteFrame),
				GetOperatorRowTime(
					slide.StartFrame,
					slide.TicksPerRow,
					absoluteFrame));
		}

		return Math.Clamp(
			NoteVolume
				+ _operators.GetPersistentTotalDelta(
					PlaybackParameter.NoteVolume),
			0.0,
			1.0);
	}

	public double GetNoteVolume(long absoluteFrame)
	{
		SynchronizeNativeParametric(absoluteFrame);
		ActiveNoteVolumeSlide? slide =
			_activeNoteVolumeSlide;
		if (slide is not null)
		{
			slide.Operator.Update(
				GetWallTimeSeconds(absoluteFrame),
				GetOperatorRowTime(
					slide.StartFrame,
					slide.TicksPerRow,
					absoluteFrame));
		}

		if (_activeTremolo is not null)
		{
			_activeTremolo.Operator.Update(
				GetWallTimeSeconds(absoluteFrame),
				Math.Max(
					0.0,
					_tickClock.GetTickPosition(absoluteFrame)
						- _activeTremolo.StartTickPosition));
		}

		return Math.Clamp(
			NoteVolume
				+ _operators.GetTotalDelta(
					PlaybackParameter.NoteVolume),
			0.0,
			1.0);
	}

	private static EnvelopePlaybackState? CreateEnvelopeState(
		IEnvelopeCurve? curve,
		long startFrame,
		int sampleRate)
		=> curve is null
			? null
			: new EnvelopePlaybackState(
				curve,
				startFrame,
				sampleRate);

	private void AddPitchOperator(
		IRowPlaybackOperator playbackOperator,
		long startFrame)
	{
		_operators.Add(playbackOperator);
		_pitchOperators.Add(
			new PitchOperatorBinding
			{
				Operator = playbackOperator,
				StartFrame = startFrame,
			});
	}

	private void RemovePitchOperator(
		IRowPlaybackOperator playbackOperator)
	{
		_operators.Remove(playbackOperator);
		_pitchOperators.RemoveAll(
			binding => ReferenceEquals(
				binding.Operator,
				playbackOperator));
	}

	private double GetOperatorRowTime(
		long startFrame,
		int ticksPerRow,
		long absoluteFrame)
		=> Math.Clamp(
			_tickClock.GetElapsedTicks(
				startFrame,
				Math.Max(startFrame, absoluteFrame)),
			0.0,
			ticksPerRow);

	private double GetWallTimeSeconds(long absoluteFrame)
		=> absoluteFrame / (double)_sampleRate;

	private long WallTimeToFrame(double wallTimeSeconds)
		=> checked((long)Math.Round(
			wallTimeSeconds * _sampleRate,
			MidpointRounding.AwayFromZero));

	private double GetTonePortamentoContinuousBaseMultiplier(
		long relativeFrame)
	{
		if (_activeTonePortamento is not null)
		{
			long absoluteFrame =
				checked(StartFrame + relativeFrame);
			return _activeTonePortamento.Curve
				.GetContinuousMultiplierForRowTime(
					GetOperatorRowTime(
						_activeTonePortamento.StartFrame,
						_activeTonePortamento.TicksPerRow,
						absoluteFrame));
		}

		if (_tonePortamentoContinuationBaseMultiplier.HasValue)
			return _tonePortamentoContinuationBaseMultiplier.Value;

		return GetBasePitchMultiplier(relativeFrame);
	}

	private double GetBasePitchMultiplier(long relativeFrame)
	{
		long absoluteFrame = checked(StartFrame + relativeFrame);
		double wallTime = GetWallTimeSeconds(absoluteFrame);

		foreach (PitchOperatorBinding binding in _pitchOperators)
		{
			if (!binding.Operator.CommitOnExpire)
				continue;

			binding.Operator.Update(
				wallTime,
				Math.Max(
					0.0,
					_tickClock.GetElapsedTicks(
						binding.StartFrame,
						Math.Max(
							binding.StartFrame,
							absoluteFrame))));
		}

		double linearUnits =
			_operators.GetPersistentTotalDelta(
				PlaybackParameter.PitchLinearUnits);

		return _basePitchCurve.GetMultiplier(
				checked(
					relativeFrame
						- _basePitchCurveStartFrame))
			* Math.Pow(
				2.0,
				linearUnits
					/ TrackerVibrato.LinearSlideUnitsPerOctave);
	}

	private void RecomposePitchTrajectory(long relativeFrame)
	{
		PitchCurve baseCurve = new OffsetPitchCurve(
			_basePitchCurve,
			checked(relativeFrame - _basePitchCurveStartFrame));

		SoundState.PitchTrajectory.SetCurve(
			relativeFrame,
			new OperatorPitchCurve(
				baseCurve,
				_pitchOperators,
				_tickClock,
				_pitchEnvelope,
				checked(StartFrame + relativeFrame),
				_sampleRate,
				_inheritedPitch,
				_inheritedPitchAtStart,
				EnclosingSourceVolumes,
				_enclosingPitchAtStart));
	}

	/// <summary>
	/// Close the current sample-position integration segment at the precise
	/// enclosing-source pitch change. The new curve reads the source's
	/// immutable chronological pitch history; no sample is restarted.
	/// </summary>
	internal void RecomposeEnclosingPitch(long absoluteFrame)
	{
		if (absoluteFrame >= StartFrame)
			RecomposePitchTrajectory(absoluteFrame - StartFrame);
	}

	private void CommitVibratoPhaseThrough(long absoluteFrame)
	{
		ActiveVibrato? vibrato = _activeVibrato;
		if (vibrato is null)
			return;

		double elapsedTicks = Math.Max(
			0.0,
			_tickClock.GetTickPosition(absoluteFrame)
				- vibrato.StartTickPosition);
		int phaseAdvance = checked(
			(int)Math.Round(
				elapsedTicks * vibrato.Speed * 4.0));

		_vibratoPhase = unchecked(
			(byte)(vibrato.StartPhase + phaseAdvance));

		if (vibrato.Waveform == TrackerWaveform.Random)
		{
			long completedAnchors =
				(long)Math.Floor(elapsedTicks + 1e-9);
			_vibratoRandomAnchorIndex =
				checked(
					vibrato.RandomStartIndex
						+ completedAnchors);
		}
	}

	private void CommitTremoloPhaseThrough(long absoluteFrame)
	{
		ActiveTremolo? tremolo = _activeTremolo;
		if (tremolo is null)
			return;

		double elapsedTicks = Math.Max(
			0.0,
			_tickClock.GetTickPosition(absoluteFrame)
				- tremolo.StartTickPosition);
		int phaseAdvance = checked(
			(int)Math.Round(
				elapsedTicks * tremolo.Speed * 4.0));

		_tremoloPhase = unchecked(
			(byte)(tremolo.StartPhase + phaseAdvance));

		if (tremolo.Waveform == TrackerWaveform.Random)
		{
			long completedAnchors =
				(long)Math.Floor(elapsedTicks + 1e-9);
			_tremoloRandomAnchorIndex =
				checked(
					tremolo.RandomStartIndex
						+ completedAnchors);
		}
	}

	private static TimeSpan GetTickDuration(double tempo)
	{
		if (!(tempo > 0.0) || double.IsNaN(tempo) || double.IsInfinity(tempo))
			throw new ArgumentOutOfRangeException(nameof(tempo));

		TimeSpan tickDuration = TimeSpan.FromSeconds(
			SequencingConstants.Diachron.TotalSeconds / tempo);
		if (tickDuration <= TimeSpan.Zero)
			throw new InvalidOperationException("Tempo produces a zero-length tracker tick.");

		return tickDuration;
	}

	internal void ObserveOutputFrame(ReadOnlySpan<float> outputFrame)
	{
		if (outputFrame.Length != _lastOutputFrame.Length)
			throw new ArgumentException("Output frame width does not match the voice.", nameof(outputFrame));

		if (_outputHistoryFrames != 0)
			_lastOutputFrame.CopyTo(_previousOutputFrame);

		outputFrame.CopyTo(_lastOutputFrame);
		if (_outputHistoryFrames < 2)
			_outputHistoryFrames++;
	}

	internal void AddCutTo(AntiClickTail tail)
	{
		ArgumentNullException.ThrowIfNull(tail);

		if (_outputHistoryFrames == 0)
			return;

		tail.AddCut(
			_previousOutputFrame,
			_lastOutputFrame,
			havePrevious: _outputHistoryFrames >= 2);
	}
}
