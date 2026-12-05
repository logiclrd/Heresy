using System;

namespace Heresy.Core.Instruments;

/// <summary>Explicit NNA selection at an Instrument layer; Inherit keeps
/// the child's note-start policy, including its previously captured fade.</summary>
public enum InstrumentNnaAction
{
    Inherit = 0,
    Cut = 1,
    Continue = 2,
    Off = 3,
    Fade = 4,
}

/// <summary>Data-driven Instrument's outermost blanket override.
/// UseToneNna delegates to its selected ToneSpecification.</summary>
public enum InstrumentNnaOverride
{
    UseToneNna = 0,
    Cut = 1,
    Continue = 2,
    Off = 3,
    Fade = 4,
}

/// <summary>Validated, immutable action with an optional independent nonnegative
/// Fade duration. A missing tone duration delegates to the Instrument default.
/// The default struct and old song documents mean Inherit.</summary>
public readonly record struct InstrumentNnaSetting(
    InstrumentNnaAction Action = InstrumentNnaAction.Inherit,
    TimeSpan? FadeDuration = null)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Action))
            throw new ArgumentOutOfRangeException(nameof(Action));
        if (Action == InstrumentNnaAction.Fade)
        {
            if (FadeDuration is not TimeSpan duration || duration < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(FadeDuration),
                    "NNA Fade requires a nonnegative duration.");
        }
        else if (FadeDuration is TimeSpan independent && independent < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(FadeDuration),
                "Fade duration must be nonnegative when specified.");
    }

    public static InstrumentNnaSetting Fade(TimeSpan duration)
    {
        InstrumentNnaSetting setting = new(InstrumentNnaAction.Fade, duration);
        setting.Validate();
        return setting;
    }
}
