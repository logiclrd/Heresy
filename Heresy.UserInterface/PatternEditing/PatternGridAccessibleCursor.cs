using System;
using System.Collections.Generic;
using System.Text;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Immutable description of one logical cursor stop, captured only for an
/// instantiated automation peer. No reference to a mutable cell, visual,
/// laid-out text, or the rest of the grid is retained.
/// </summary>
internal readonly record struct PatternGridAccessibleCursor(
    ObjectId PatternId, string PatternName, int? Order, int Row, int Channel,
    PatternCellField Field, int EffectIndex, ExpandedEffectField ExpandedField,
    string CellSummary, string FieldSummary, string? EffectPart)
{
    private const int MaxAnnouncedEffects = 8;

    public string FullName
        => $"Pattern {PatternName}{(Order is int order ? $", order {order + 1}" : "")}, Row {Row}, Channel {Channel + 1}: {CellSummary}";

    // Name is a contextual announcement; HelpText remains a complete,
    // independently queryable description, including the active field.
    public string Description
        => FullName + ". " + FieldSummary + (EffectPart is null ? "" : ". " + EffectPart);

    public string? ChangeFrom(PatternGridAccessibleCursor previous)
    {
        if (PatternId != previous.PatternId || PatternName != previous.PatternName || Order != previous.Order)
            return FullName;
        bool rowChanged = Row != previous.Row;
        bool channelChanged = Channel != previous.Channel;
        if (rowChanged && channelChanged)
            return $"Row {Row} Channel {Channel + 1}: {CellSummary}";
        if (rowChanged)
            return $"Row {Row}: {CellSummary}";
        if (channelChanged)
            return $"Channel {Channel + 1}: {CellSummary}";

        if (EffectIndex != previous.EffectIndex)
            return FieldSummary;
        if (Field != previous.Field || ExpandedField != previous.ExpandedField)
        {
            bool wasEffect = previous.Field is PatternCellField.EffectCommand or PatternCellField.EffectParameter
                || previous.EffectIndex >= 0;
            return wasEffect ? EffectPart ?? FieldSummary : FieldSummary;
        }

        // Same stop: announce edits only if its accessible value changed.
        // Unrelated cell changes are still reflected in HelpText.
        if (EffectPart != previous.EffectPart && EffectPart is not null)
            return EffectPart;
        return FieldSummary != previous.FieldSummary ? FieldSummary : null;
    }

    public static PatternGridAccessibleCursor Capture(SongDocument document,
        PatternEditorRow row, PatternEffectCursor cursor, int? pendingVolume)
    {
        var cell = row.Pattern.Grid[row.PatternRow, cursor.Channel];
        string note = PatternCellViewModel.FormatNote(cell?.Note, out _);
        var parts = PatternNoteLabelParts.Split(note, "");
        // Speak the word rather than depending on a screen reader's
        // pronunciation of either the ASCII or musical sharp glyph.
        // Do not change visual pitch labels or arbitrary Source names.
        string? spokenNote = cell?.Note is null ? null : note.Replace("#", " sharp ", StringComparison.Ordinal);
        string? source = SourceName(document, cell?.EffectiveSourceColumnId ?? ObjectId.None);
        string? volume = cell?.Volume is null ? null : PatternCellViewModel.FormatVolume(cell.Volume);
        if (pendingVolume is int digit)
            volume = PatternVolumePreviewRenderer.PendingText(digit, volume ?? "..") + " pending";

        int count = cell?.Effects.Count ?? 0;
        var summary = new StringBuilder();
        if (spokenNote is not null) summary.Append(spokenNote);
        if (source is not null) AppendWord(summary, source);
        if (volume is not null) AppendWord(summary, "Volume " + volume);
        if (count > 0) AppendWord(summary, "with effects");

        int effectIndex = cursor.IsExpanded ? cursor.ExpandedEffectIndex : -1;
        string field;
        string? part = null;
        if (cursor.Field is PatternCellField.EffectCommand or PatternCellField.EffectParameter || cursor.IsExpanded)
        {
            if (count == 0)
                field = "No effects";
            else if ((uint)effectIndex < (uint)count)
            {
                string position = effectIndex == 0
                    ? count == 1 ? "Only effect" : "First effect"
                    : effectIndex == count - 1 ? $"Effect {effectIndex + 1}, last effect" : $"Effect {effectIndex + 1}";
                var effect = cell!.Effects[effectIndex];
                field = position + ": " + EffectText(effect);
                part = EffectPartText(effect, cursor.ExpandedField == ExpandedEffectField.Parameter);
            }
            else
            {
                field = StackSummary(cell!.Effects);
                if (count == 1)
                    part = EffectPartText(cell.Effects[0], cursor.Field == PatternCellField.EffectParameter);
            }
        }
        else
        {
            field = cursor.Field switch
            {
                PatternCellField.Note => "Note: " + (spokenNote ?? "empty"),
                PatternCellField.Octave => "Octave: " + (parts.Pitched ? parts.Octave : "not set"),
                PatternCellField.Source => "Source: " + (source ?? "not set"),
                PatternCellField.Volume => "Volume: " + (volume ?? "not set"),
                _ => ""
            };
        }

        return new(row.Pattern.Id, row.Pattern.Name, row.SequenceEntryIndex,
            row.PatternRow, cursor.Channel, cursor.Field, effectIndex, cursor.ExpandedField,
            summary.Length == 0 ? "empty" : summary.ToString(), field, part);
    }

    private static void AppendWord(StringBuilder target, string word)
    {
        if (target.Length > 0) target.Append(' ');
        target.Append(word);
    }

    private static string? SourceName(SongDocument document, ObjectId id)
    {
        if (id.IsNone) return null;
        if (document.TryGet(id, out SongObject? value) && value is not null)
            return value.Name;
        if (document.Tombstones.TryGetValue(id, out ObjectTombstone? tombstone))
            return $"Missing source {tombstone.LastKnownName}";
        return $"Missing source {id.Value}";
    }

    private static string EffectText(PatternEffect effect)
    {
        if (PatternEffectCodec.TryDecodeTrackerSlot(effect, out char? command, out byte parameter))
            return command is char letter ? $"{letter} {parameter:X2}" : $"Empty command, parameter {parameter:X2}";
        return effect switch
        {
            SetTempoPatternEffect => "Set tempo",
            SetSpeedPatternEffect => "Set speed",
            _ => PatternEffectViewModel.Create(effect).CompactText
        };
    }

    private static string? EffectPartText(PatternEffect effect, bool parameterField)
    {
        if (!PatternEffectCodec.TryDecodeTrackerSlot(effect, out char? command, out byte parameter))
            return null;
        return parameterField ? $"Parameter: {parameter:X2}" : $"Command: {command?.ToString() ?? "empty"}";
    }

    private static string StackSummary(List<PatternEffect> effects)
    {
        int count = effects.Count;
        if (count == 1)
            return "1 effect: " + EffectText(effects[0]);

        // Accessibility can enumerate each expanded effect independently.
        // Bound the automatic announcement (and allocations) on huge stacks.
        int announced = Math.Min(count, MaxAnnouncedEffects);
        var text = new StringBuilder().Append(count).Append(" effects: ");
        for (int index = 0; index < announced; index++)
        {
            if (index > 0)
                text.Append(index == count - 1 ? " and " : ", ");
            text.Append(EffectText(effects[index]));
        }
        if (announced < count)
            text.Append(" and ").Append(count - announced).Append(" more");
        return text.ToString();
    }
}
