using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Envelopes;
using Heresy.Render.Filters;
using Heresy.Render.FmSynthesis;
using Heresy.Render.Instruments;
using Heresy.Render.Playback;
using Heresy.Render.Realtime;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;
using Heresy.Scripting.Compilation;
using Heresy.Scripting.Runtime;

namespace Heresy.Playback;

internal sealed class PlaybackSnapshotSoundResolver
	: ISoundResolver,
		IEnvelopeCurveResolver
{
	private readonly SongDocument _document;
	internal FilterAssignmentEnvelopeNames FilterAssignmentNames { get; }

	private readonly ISampleDataProvider _sampleDataProvider;
	private readonly Dictionary<(ObjectId, bool), ISound?> _sounds = [];
	private readonly Dictionary<ObjectId, IEnvelopeCurve?> _envelopes = [];
	private bool _preparingDirectSources;
	private readonly Dictionary<string, Func<double, double, double>> _parametricPrograms = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<ObjectId, ISound> _preparedMixdowns = new();
	private uint _nextPreparedId = uint.MaxValue;
	private readonly PreparedToneFilterStageFactory? _toneFilterPlans;
	private readonly bool _reserveSynthMultiHeadroom;

	/// <summary>
	/// Reserve an invocation-unique source identity before publishing its
	/// StartNote. This lookup is concurrency-safe on the audio consumer;
	/// prepared IDs never alias persisted document object identities.
	/// </summary>
	public ObjectId RegisterPreparedMixdown(ISound sound)
	{
		ArgumentNullException.ThrowIfNull(sound);
		while (_nextPreparedId != 0)
		{
			ObjectId id = new(_nextPreparedId--);
			if (!_document.Objects.ContainsKey(id)
				&& _preparedMixdowns.TryAdd(id, sound))
				return id;
		}
		throw new InvalidOperationException(
			"Prepared recursive mixdown exhausted the source ID space.");
	}


	/// <summary>Retire an invocation-unique source identity after its
	/// final physical, virtual or displaced voice has detached.</summary>
	public bool UnregisterPreparedMixdown(ObjectId id)
		=> _preparedMixdowns.TryRemove(id, out _);

	public PlaybackSnapshotSoundResolver(
		SongDocument document,
		ISampleDataProvider sampleDataProvider,
		int? preparedSampleRate = null,
		bool reserveSynthMultiHeadroom = false)
	{
		_document =
			document
				?? throw new ArgumentNullException(nameof(document));
		FilterAssignmentNames = FilterAssignmentEnvelopeNames.Capture(_document);
		_sampleDataProvider =
			sampleDataProvider
				?? throw new ArgumentNullException(nameof(sampleDataProvider));
		_reserveSynthMultiHeadroom = reserveSynthMultiHeadroom;
		if (preparedSampleRate.HasValue)
			_toneFilterPlans = new PreparedToneFilterStageFactory(
				preparedSampleRate.Value);
	}

	/// <summary>
	/// Resolve direct PCM-producing sources and envelopes outside the audio
	/// callback. Experimental recursive playback may dynamically address any
	/// sound object, including sources not named in the root arrangement.
	/// Nested Pattern/Sequence sources are not eagerly compiled by this
	/// preload. Producer-prepared private mixdowns register their own transient
	/// sound identities; no legacy greedy resolver remains.
	/// </summary>
	public void PrepareDirectSources()
	{
		_preparingDirectSources = true;
		try
		{
			PrepareDirectSourcesCore();
		}
		finally
		{
			_preparingDirectSources = false;
		}
	}

	private void PrepareDirectSourcesCore()
	{
		AuditionLatencyTrace.Mark("prepare.filters.begin");
		if (_toneFilterPlans is not null)
		{
			// Both Instrument kinds select from a finite, persisted list
			// of tone specifications. A script computes only the index and
			// pitch factor: it cannot invent a Filter configuration. Prepare
			// every declared tone, INCLUDING unselected script branches,
			// before any producer or realtime worker renders PCM.
			foreach (SongObject instrument in _document.Objects.Values)
			{
				IEnumerable<ToneSpecification>? tones = instrument switch
				{
					InstrumentDefinition data => data.ToneSpecifications,
					ScriptInstrumentDefinition scripted =>
						scripted.ToneSpecifications,
					_ => null,
				};
				if (tones is null)
					continue;
				foreach (ToneSpecification tone in tones)
					if (tone.FilterConfiguration is FilterInstance filter)
						_toneFilterPlans.Prewarm(filter);
			}
			_toneFilterPlans.Freeze();
		}
		AuditionLatencyTrace.Mark("prepare.filters.end");
		AuditionLatencyTrace.Mark("prepare.sounds.begin");
		foreach (SongObject source in _document.Objects.Values)
			if (source is SampleDefinition or InstrumentDefinition
				or ScriptInstrumentDefinition or FmSynthDefinition)
			{
				AuditionLatencyTrace.Mark("prepare.sound.begin", source.Id.Value);
				TryResolve(source.Id, mixdown: false, out _);
				AuditionLatencyTrace.Mark("prepare.sound.end", source.Id.Value);
			}
		AuditionLatencyTrace.Mark("prepare.sounds.end");

		// All data-grid expression sources must compile *before* any PCM work,
		// including unreachable patterns and private nested invocations.
		AuditionLatencyTrace.Mark("prepare.parametric.begin");
		foreach (DataPatternDefinition pattern in _document.Objects.Values
			.OfType<DataPatternDefinition>())
			foreach ((_, _, PatternCell cell) in pattern.Grid.EnumerateNonEmptyCells())
				foreach (ParametricPatternEffect effect in cell.Effects
					.OfType<ParametricPatternEffect>())
					PrepareParametricEvaluator(effect.Expression);

		AuditionLatencyTrace.Mark("prepare.parametric.end");
		AuditionLatencyTrace.Mark("prepare.envelopes.begin");
		foreach (SongObject source in _document.Objects.Values)
			if (source is EnvelopeDefinition)
			{
				AuditionLatencyTrace.Mark("prepare.envelope.begin", source.Id.Value);
				TryResolve(source.Id, out IEnvelopeCurve? _);
				AuditionLatencyTrace.Mark("prepare.envelope.end", source.Id.Value);
			}
		AuditionLatencyTrace.Mark("prepare.envelopes.end");
	}

	public bool TryResolve(
		ObjectId sourceId,
		bool mixdown,
		out ISound? sound)
	{
		if (_preparedMixdowns.TryGetValue(sourceId, out sound))
			return true;
		if (_sounds.TryGetValue(
				(sourceId, mixdown),
				out sound))
		{
			return sound is not null;
		}

		if (!_document.TryGet(
				sourceId,
				out SongObject? songObject)
			|| songObject is null)
		{
			_sounds[(sourceId, mixdown)] = null;
			sound = null;
			return false;
		}

		switch (songObject)
		{
			case SampleDefinition sample:
				sound =
					new SampleSound(
						sample,
						_sampleDataProvider.GetSampleData(sample));
				break;

			case InstrumentDefinition instrument:
				sound =
					new InstrumentSound(
						instrument,
						this,
						this);
				break;

			case ScriptInstrumentDefinition scripted:
				// Only explicit source preparation may populate a holder.
				if (_preparingDirectSources)
					PrepareInstrumentPrograms(scripted);
				GetInstrumentProgram(scripted);
				GetInstrumentPitchProgram(scripted);
				GetInstrumentNnaProgram(scripted);
                sound = new InstrumentSound(
                    pitch => SelectTone(scripted, pitch), this, this,
                    (pitch, tone) => SelectNna(scripted, pitch, tone));
				break;

			case FmSynthDefinition fmSynth:
				// Reject cross-object Synth/Instrument cycles before recursively
				// preparing any referenced sounds. No live-song traversal in PCM.
				FmSoundSourceReferences.Validate(_document, fmSynth.Id, fmSynth.Graph);
				sound = new FmSynthSound(fmSynth.Graph, this,
					soundResolver: this,
					preparedChildFilterFactory: _toneFilterPlans,
					reserveMultiHeadroom: _reserveSynthMultiHeadroom);
				break;

			case PatternDefinition when mixdown:
			case SequenceDefinition when mixdown:
				throw new InvalidOperationException(
					"Recursive Pattern/Sequence mixdowns must be constructed by " +
					"the incremental invocation owner, not a compiled sound resolver.");

			default:
				sound = null;
				break;
		}

		_sounds[(sourceId, mixdown)] = sound;
		return sound is not null;
	}

	public bool TryResolve(
		ObjectId envelopeId,
		out IEnvelopeCurve? curve)
	{
		if (_envelopes.TryGetValue(
				envelopeId,
				out curve))
		{
			return curve is not null;
		}

		if (!_document.TryGet(
				envelopeId,
				out SongObject? songObject)
			|| songObject is not EnvelopeDefinition envelope)
		{
			_envelopes[envelopeId] = null;
			curve = null;
			return false;
		}

		curve =
			envelope switch
			{
				NodeEnvelopeDefinition nodes =>
					new NodeEnvelopeCurve(nodes),
				ScriptEnvelopeDefinition scripted =>
					CompileScriptEnvelope(scripted),
				_ => null,
			};

		_envelopes[envelopeId] = curve;
		return curve is not null;
	}

	/// <summary>Shared pure selected-tone preflight for recursive binding.</summary>
	public ToneSpecification? SelectTone(
		SongObject definition, double pitchMultiplier)
	{
		if (!(pitchMultiplier > 0.0) || !double.IsFinite(pitchMultiplier))
			throw new ArgumentOutOfRangeException(nameof(pitchMultiplier));
		return definition switch
		{
			InstrumentDefinition table =>
				InstrumentSound.SelectTone(table, pitchMultiplier),
			ScriptInstrumentDefinition scripted =>
				SelectScriptTone(scripted, pitchMultiplier),
			_ => null,
		};
	}

	private ToneSpecification? SelectScriptTone(
		ScriptInstrumentDefinition definition, double pitchMultiplier)
	{
		int index = GetInstrumentProgram(definition)(pitchMultiplier);
		if (index == -1)
			return null;
		if ((uint)index >= (uint)definition.ToneSpecifications.Count)
			throw new InvalidOperationException(
				$"Instrument '{definition.Name}' selected invalid tone index {index}.");
		ToneSpecification tone = definition.ToneSpecifications[index];
		double factor = GetInstrumentPitchProgram(definition)(pitchMultiplier);
		double ratio = tone.PitchMultiplier * factor;
		if (!(ratio > 0.0) || !double.IsFinite(ratio))
			throw new InvalidOperationException(
				$"Instrument '{definition.Name}' produced an invalid pitch multiplier.");
		return new ToneSpecification
		{
			SourceId = tone.SourceId,
			PitchMultiplier = ratio,
			VolumeEnvelopeId = tone.VolumeEnvelopeId,
			PitchEnvelopeId = tone.PitchEnvelopeId,
			PanningEnvelopeId = tone.PanningEnvelopeId,
			FilterEnvelopeId = tone.FilterEnvelopeId,
		        Nna = tone.Nna,
            // Preserve the independently configured tone Filter while applying
			// a scripted pitch scale. Reconstructing this tone must not
			// silently discard its DSP layer.
			FilterConfiguration = tone.FilterConfiguration?.Clone(),
		};
	}

    /// <summary>Resolve the same input pitch as tone selection, without
    /// performing script compilation during a note's PCM processing.</summary>
    public InstrumentNnaSetting SelectNna(
        SongObject definition, double pitch, ToneSpecification tone)
        => definition switch
        {
            InstrumentDefinition table => table.ResolveNna(pitch, tone),
            ScriptInstrumentDefinition scripted =>
                scripted.ResolveNna(pitch, tone,
                    GetInstrumentNnaProgram(scripted)),
            _ => tone.Nna,
        };

	private static void PrepareInstrumentPrograms(ScriptInstrumentDefinition definition)
	{
		PrepareScalar(definition.SelectorCompilationCache,
			() => ScriptCompiler.CompileInstrument(definition),
			program => program.SelectToneIndex);
		GetInstrumentProgram(definition);
		PrepareScalar(definition.PitchCompilationCache,
			() => ScriptCompiler.CompileInstrumentPitch(definition),
			program => program.GetPitchScale);
		GetInstrumentPitchProgram(definition);
		PrepareScalar(definition.NnaCompilationCache,
			() => ScriptCompiler.CompileInstrumentNna(definition),
			program => program.SelectNna);
		GetInstrumentNnaProgram(definition);
	}

	private static void PrepareScalar<TProgram, TEvaluator>(
		PreparedScalarScriptCache<TEvaluator> cache,
		Func<ScriptCompilationResult<TProgram>> compile,
		Func<TProgram, TEvaluator> bind)
		where TProgram : class
		where TEvaluator : Delegate
	{
		cache.Prepare(() =>
		{
			ScriptCompilationResult<TProgram> compiled = compile();
			return compiled.Success && compiled.Program is TProgram program
				? (bind(program), null)
				: (null, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		});
	}

	// Only the failure branch formats a name-dependent message. The
	// successful PCM lookup reads an already bound delegate without allocation.
	private static T GetRequired<T>(PreparedScalarScriptCache<T> cache,
		SongObject definition, string kind, string expression = "")
		where T : Delegate
	{
		var (evaluator, failure) = cache.GetPrepared();
		return evaluator ?? throw new InvalidOperationException(
			$"{kind} '{definition.Name}'{expression} failed to compile: {failure}");
	}

	private static Func<double, InstrumentNnaAction> GetInstrumentNnaProgram(
		ScriptInstrumentDefinition definition)
		=> GetRequired(definition.NnaCompilationCache, definition, "Instrument", " NNA expression");

	private static Func<double, double> GetInstrumentPitchProgram(
		ScriptInstrumentDefinition definition)
		=> GetRequired(definition.PitchCompilationCache, definition, "Instrument", " pitch expression");

	private static Func<double, int> GetInstrumentProgram(
		ScriptInstrumentDefinition definition)
		=> GetRequired(definition.SelectorCompilationCache, definition, "Instrument");

	public Func<double, double, double> GetParametricEvaluator(string source)
		=> _parametricPrograms.TryGetValue(source,
			out Func<double, double, double>? result)
			? result
			: throw new InvalidOperationException(
				"An expression was not prepared before parametric playback.");

	private void PrepareParametricEvaluator(string source)
	{
		if (_parametricPrograms.ContainsKey(source))
			return;
		ScriptCompilationResult<IScriptParametricEvaluator> compiled =
			ScriptCompiler.CompileParametric(source);
		if (!compiled.Success || compiled.Program is null)
			throw new InvalidOperationException(
				"Parametric expression failed to compile: " +
				string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		_parametricPrograms.Add(source, compiled.Program.Evaluate);
	}

	private IEnvelopeCurve CompileScriptEnvelope(
		ScriptEnvelopeDefinition definition)
	{
		if (_preparingDirectSources)
			PrepareScalar(definition.CompilationCache,
				() => ScriptCompiler.CompileEnvelope(definition),
				program => program.Evaluate);
		return new ScriptEnvelopeCurve(
			GetRequired(definition.CompilationCache, definition, "Envelope"),
			definition.ReleaseDuration);
	}
}
