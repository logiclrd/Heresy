using System;
using System.Globalization;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>Shared, display-only classification of a positive pitch
/// multiplier relative to C4. Never use the classification to change a
/// stored multiplier or the pitch delivered to playback.</summary>
internal readonly record struct ChromaticPitchPresentation(int Semitone, double DetuningCents)
{
    internal const double UnmarkedToleranceCents = 0.1;
    internal const double NamedToleranceCents = 5.0;
    // An exact mathematical boundary converted to binary64 and back via
    // log2 may differ by a few ULPs. Do not misclassify that boundary.
    private const double BoundaryRoundoffCents = 1e-9;

    private static readonly string[] Names =
        ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    public bool IsUnmarked
        => Math.Abs(DetuningCents) <= UnmarkedToleranceCents + BoundaryRoundoffCents;

    public bool IsNamed
        => Math.Abs(DetuningCents) <= NamedToleranceCents + BoundaryRoundoffCents;

    public string DetuningSuffix => IsUnmarked ? "" : DetuningCents > 0 ? "⁺" : "⁻";

    public string NoteName(bool trackerStyle, bool annotated = true)
    {
        int pitchClass = ((Semitone % 12) + 12) % 12;
        int octave = 4 + (int)Math.Floor(Semitone / 12.0);
        string name = Names[pitchClass];
        if (trackerStyle && name.Length == 1)
            name += "-";
        return name + octave.ToString(CultureInfo.InvariantCulture)
            + (annotated ? DetuningSuffix : "");
    }

    public static bool TryClassify(double multiplier, out ChromaticPitchPresentation pitch)
    {
        if (!(multiplier > 0) || !double.IsFinite(multiplier))
        {
            pitch = default;
            return false;
        }

        double semitones = 12.0 * Math.Log2(multiplier);
        // Midpoint ties favor the lower pitch, as in the Instrument
        // Editor and Generation Trace. Even extreme finite ratios fit int.
        int nearest = (int)Math.Ceiling(semitones - 0.5 - 1e-10);
        pitch = new(nearest, (semitones - nearest) * 100.0);
        return true;
    }
}
