namespace Heresy.UserInterface.PatternEditing;

/// <summary>Shared semantic warning/seek presentation for the existing
/// native field and measured surface field. No control access is required.</summary>
internal readonly record struct PatternGridIndicationLabels(string Prefix, string? PitchTooltip, string? WarningTooltip)
{
    public static PatternGridIndicationLabels Create(FlattenedSourceEditorIndication? indication,
        ReplayRequiredSeekIndication? seek, string? pitchDetail, bool showSeekHints)
    {
        if (!showSeekHints) seek = null;
        string? tip = indication is null ? seek?.Message
            : seek is null ? indication.Message : indication.Message + " " + seek.Message;
        string? pitchTip = pitchDetail is null ? tip
            : tip is null ? pitchDetail : pitchDetail + "\n" + tip;
        string prefix = indication is null ? string.Empty
            : indication.IsConditional ? "? "
            : indication.HasVoiceSpecificEffects ? "⚠ " : "↳ ";
        if (seek is not null) prefix += seek.IsConditional ? "? " : "⏱ ";
        return new(prefix, pitchTip, tip);
    }
}
