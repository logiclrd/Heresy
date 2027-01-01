using System;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>The semantic text of a pitch, shared by both drawing and input
/// geometry. Splitting the label is independent of an Avalonia TextBlock.</summary>
internal readonly record struct PatternNoteLabelParts(
    string Note, string Octave, string Indicator, string Tooltip, bool Pitched)
{
    public bool Lifecycle => Note is "OFF" or "CUT";

    public static PatternNoteLabelParts Split(string noteText, string prefix)
    {
        const string mixdownSuffix = " [mix]";
        bool isMixdown = noteText.EndsWith(mixdownSuffix, StringComparison.Ordinal);
        string fullText = noteText;
        if (isMixdown)
            noteText = noteText[..^mixdownSuffix.Length];

        string indicators = prefix.Replace(" ", string.Empty);
        string tooltip = string.IsNullOrEmpty(indicators)
            ? fullText : indicators + " " + fullText;
        string mixdown = isMixdown ? mixdownSuffix : string.Empty;
        int octaveStart = noteText.Length > 2 && noteText[2] == '-' ? 3 : 2;
        bool pitched = noteText.Length > octaveStart
            && noteText[0] is >= 'A' and <= 'G'
            && noteText[1] is '-' or '#' or '♯'
            && char.IsDigit(noteText[octaveStart]);
        if (!pitched)
            return new(noteText, string.Empty, indicators + mixdown, tooltip, false);

        int end = octaveStart;
        while (end < noteText.Length && char.IsDigit(noteText[end]))
            end++;
        // The octave glyph run includes microtonal direction. Keep [mix]
        // visible before optional speed text in the indicator.
        if (end < noteText.Length && noteText[end] is '⁺' or '⁻')
            end++;
        return new(noteText[..2], noteText[2..end], indicators + mixdown + noteText[end..],
            tooltip, true);
    }
}
