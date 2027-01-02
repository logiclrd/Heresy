namespace Heresy.UserInterface.PatternEditing;

/// <summary>Selection semantics independent of Avalonia tab realization.
/// The collapsed stack and expanded fields use the same rules in both
/// the native interaction peer and the surface painter.</summary>
internal readonly record struct EffectStripDecoration(bool Expanded, bool KeyboardActive,
    PatternCellField CollapsedField, int SelectedEffectIndex, ExpandedEffectField SelectedExpandedField,
    bool Focused)
{
    public bool HasEffectField => KeyboardActive && CollapsedField is
        PatternCellField.EffectCommand or PatternCellField.EffectParameter;

    public bool WholeTab(int count, int index, bool trackerStyle)
        => KeyboardActive && (Expanded
            ? index == SelectedEffectIndex && SelectedExpandedField == ExpandedEffectField.Native
            : HasEffectField && (count > 1 || !trackerStyle));

    public bool Segment(int count, int index, ExpandedEffectField field)
        => KeyboardActive && (Expanded
            ? index == SelectedEffectIndex && SelectedExpandedField == field
            : count == 1 && (CollapsedField == PatternCellField.EffectCommand && field == ExpandedEffectField.Command
                || CollapsedField == PatternCellField.EffectParameter && field == ExpandedEffectField.Parameter));

    public bool EmptySegment(ExpandedEffectField field) => HasEffectField
        && (CollapsedField == PatternCellField.EffectCommand && field == ExpandedEffectField.Command
            || CollapsedField == PatternCellField.EffectParameter && field == ExpandedEffectField.Parameter);
}
