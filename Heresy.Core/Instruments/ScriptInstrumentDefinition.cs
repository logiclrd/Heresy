using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Core.Instruments;

/// <summary>
/// Programmable tone selection from a finite, declared list of sources.
/// The persisted expression returns a zero-based specification index, or -1
/// for silence. Explicit specifications preserve all references for import,
/// tombstones and deterministic snapshot binding.
/// </summary>
public sealed class ScriptInstrumentDefinition : InstrumentDefinitionBase
{
	public ScriptInstrumentDefinition(ObjectId id, string name) : base(id, name) { }

    /// <summary>Restricted C# expression of incoming pitchMultiplier.
    /// Returns InstrumentNnaAction.Inherit or Cut/Continue/Off/Fade;
    /// compiled at source preparation, never in the PCM callback.</summary>
    public string NnaExpression
    {
        get => _nnaExpression;
        set
        {
            if (_nnaExpression == value) return;
            _nnaExpression = value;
            NnaCompilationCache = new();
        }
    }

    private string _nnaExpression = "InstrumentNnaAction.Inherit";

    [JsonIgnore]
    public PreparedScalarScriptCache<Func<double, InstrumentNnaAction>> NnaCompilationCache { get; private set; } = new();

    /// <summary>Independent Instrument-wide default; scripted NNA Fade also uses it.</summary>
    public override TimeSpan NnaFadeDuration { get; set; } = TimeSpan.FromMilliseconds(100);

    public override InstrumentNnaSetting ResolveNna(
        double pitchMultiplier, ToneSpecification selectedTone,
        Func<double, InstrumentNnaAction>? scriptedEvaluator = null)
    {
        ArgumentNullException.ThrowIfNull(selectedTone);
        InstrumentNnaAction action = scriptedEvaluator?.Invoke(pitchMultiplier)
            ?? InstrumentNnaAction.Inherit;
        // An inherited script result delegates to the selected tone;
        // that tone may itself inherit the terminal source's NNA.
        InstrumentNnaSetting resolved = action == InstrumentNnaAction.Inherit
            ? (selectedTone.Nna.Action == InstrumentNnaAction.Fade
                ? InstrumentNnaSetting.Fade(ResolveReleaseFadeDuration(selectedTone)) : selectedTone.Nna)
            : new InstrumentNnaSetting(action,
                action == InstrumentNnaAction.Fade ? ResolveReleaseFadeDuration(selectedTone) : null);
        resolved.Validate();
        return resolved;
    }

	/// <summary>Restricted C# integer expression of pitchMultiplier (C4=1).</summary>
	public string Source
    {
        get => _source;
        set
        {
            if (_source == value) return;
            _source = value;
            SelectorCompilationCache = new();
        }
    }

    private string _source = "-1";

    [JsonIgnore]
    public PreparedScalarScriptCache<Func<double, int>> SelectorCompilationCache { get; private set; } = new();

	/// <summary>
	/// Restricted scalar expression of pitchMultiplier, multiplied by the
	/// chosen tone's stored pitch ratio on each invocation.
	/// </summary>
	public string PitchExpression
    {
        get => _pitchExpression;
        set
        {
            if (_pitchExpression == value) return;
            _pitchExpression = value;
            PitchCompilationCache = new();
        }
    }

    private string _pitchExpression = "1.0";

    [JsonIgnore]
    public PreparedScalarScriptCache<Func<double, double>> PitchCompilationCache { get; private set; } = new();

	/// <summary>
	/// Source, pitch ratio, and per-target optional Envelope overrides.
	/// Selector results are indices into this list; no dynamic ID creation.
	/// </summary>
	public List<ToneSpecification> ToneSpecifications { get; } = [];

    internal void ShareCompilationCacheFrom(ScriptInstrumentDefinition original)
    {
        if (Source == original.Source)
            SelectorCompilationCache = original.SelectorCompilationCache;
        if (PitchExpression == original.PitchExpression)
            PitchCompilationCache = original.PitchCompilationCache;
        if (NnaExpression == original.NnaExpression)
            NnaCompilationCache = original.NnaCompilationCache;
    }
}
