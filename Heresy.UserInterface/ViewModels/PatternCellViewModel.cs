using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.ViewModels;

public sealed class PatternCellViewModel
{
	private PatternCellViewModel(
		int row,
		int channel,
		string noteText,
		string? pitchDetail,
		string sourceText,
		string volumeText,
		IReadOnlyList<PatternEffectViewModel> effects,
		string displayText)
	{
		Row = row;
		Channel = channel;
		NoteText = noteText;
		PitchDetail = pitchDetail;
		SourceText = sourceText;
		VolumeText = volumeText;
		Effects = effects;
		DisplayText = displayText;
	}

	public int Row { get; }
	public int Channel { get; }
	public string NoteText { get; }
	public string? PitchDetail { get; }
	public string SourceText { get; }
	public string VolumeText { get; }
	public IReadOnlyList<PatternEffectViewModel> Effects { get; }
	public int EffectCount => Effects.Count;
	public string DisplayText { get; }

	public static PatternCellViewModel Create(
		SongDocument document,
		DataPatternDefinition pattern,
		int row,
		int channel)
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(pattern);

		PatternCell? cell = pattern.Grid[row, channel];
		string noteText = FormatNote(cell?.Note, out string? pitchDetail);
		string sourceText = FormatSource(document, cell?.EffectiveSourceColumnId ?? ObjectId.None);
		string volumeText = FormatVolume(cell?.Volume);
		IReadOnlyList<PatternEffectViewModel> effects =
			cell?.Effects
				.Select(PatternEffectViewModel.Create)
				.ToArray()
			?? Array.Empty<PatternEffectViewModel>();
		string display = effects.Count == 0
			? noteText
			: $"{noteText}  +{effects.Count} fx";

		return new PatternCellViewModel(
			row,
			channel,
			noteText,
			pitchDetail,
			sourceText,
			volumeText,
			effects,
			display);
	}

	internal static string FormatVolume(double? volume)
	{
		if (!volume.HasValue)
			return "..";

		double trackerUnits = volume.Value * 64.0;
		double rounded = Math.Round(trackerUnits);
		if (Math.Abs(trackerUnits - rounded) < 1e-8)
			return ((int)rounded).ToString("D2", CultureInfo.InvariantCulture);

		return volume.Value.ToString("0.###", CultureInfo.InvariantCulture);
	}

	internal static string FormatNote(PatternNoteEntry? note, out string? pitchDetail)
	{
		pitchDetail = null;
		return note switch
		{
			null => "—",
			PatternNoteOff => "OFF",
			PatternNoteCut => "CUT",
			StartPatternNote start => FormatStart(start, out pitchDetail),
			_ => note.GetType().Name,
		};
	}

	private static string FormatStart(StartPatternNote start, out string? pitchDetail)
	{
		string speed =
			start.PlaybackSpeedMultiplier == 1.0
				? string.Empty
				: $" s×{start.PlaybackSpeedMultiplier.ToString("G4", CultureInfo.InvariantCulture)}";
		string mixdown = start.Mixdown ? " [mix]" : string.Empty;

		pitchDetail = null;
		if (ChromaticPitchPresentation.TryClassify(start.PitchMultiplier, out var pitch))
		{
			// The compact label is not an exact pitch representation. For
			// detuned notes, including ratios too wide for the Note column,
			// keep the round-trippable stored value available independently.
			if (!pitch.IsUnmarked)
			{
				string nearest = pitch.NoteName(trackerStyle: true, annotated: false);
				pitchDetail = FormattableString.Invariant(
					$"Pitch ×{start.PitchMultiplier:R} ({nearest}, {pitch.DetuningCents:+0.###;-0.###;0} cents)");
			}
			if (pitch.IsNamed)
				return $"{pitch.NoteName(trackerStyle: true)}{speed}{mixdown}";
		}

		return $"p×{start.PitchMultiplier.ToString("G4", CultureInfo.InvariantCulture)}{speed}{mixdown}";
	}

	internal static string FormatSource(
		SongDocument document,
		ObjectId id)
	{
		if (id.IsNone)
			return "—";

		if (document.TryGet(id, out SongObject? songObject)
			&& songObject is not null)
		{
			return $"{songObject.Name} <{id.Value}>";
		}

		if (document.Tombstones.TryGetValue(id, out ObjectTombstone? tombstone))
			return $"⚠ {tombstone.LastKnownName} <{id.Value}>";

		return $"⚠ <{id.Value}>";
	}
}
