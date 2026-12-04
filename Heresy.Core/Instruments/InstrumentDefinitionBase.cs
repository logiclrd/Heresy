using System;

using Heresy.Core.Objects;

namespace Heresy.Core.Instruments;

/// <summary>Common Instrument note-start NNA resolution contract. The
/// immutable incoming pitch is the exact input used for tone selection;
/// a scripted implementation receives its precompiled pure evaluator.</summary>
public abstract class InstrumentDefinitionBase(ObjectId id, string name)
    : SongObject(id, name, isSoundSource: true)
{
    public sealed override SongObjectKind Kind => SongObjectKind.Instrument;

    /// <summary>Instrument-wide default duration, persisted under the legacy
    /// NNA name for v1 compatibility. Independent of the selected NNA action.</summary>
    public abstract TimeSpan NnaFadeDuration { get; set; }

    /// <summary>The selected tone's explicit duration wins, otherwise use
    /// this Instrument's default. NNA selection is deliberately not consulted.</summary>
    public TimeSpan ResolveReleaseFadeDuration(ToneSpecification selectedTone)
    {
        ArgumentNullException.ThrowIfNull(selectedTone);
        selectedTone.Nna.Validate();
        TimeSpan duration = selectedTone.Nna.FadeDuration ?? NnaFadeDuration;
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(NnaFadeDuration));
        return duration;
    }

    public abstract InstrumentNnaSetting ResolveNna(
        double pitchMultiplier, ToneSpecification selectedTone,
        Func<double, InstrumentNnaAction>? scriptedEvaluator = null);
}
