using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;

namespace Heresy.UserInterface.ViewModels;

public sealed class PatternCellViewModel
{
	private PatternCellViewModel(
		int row,
		int channel,
		string noteText,
		string sourceText,
		string volumeText,
		IReadOnlyList<PatternEffectViewModel> effects,
		string displayText)
	{
		Row = row;
		Channel = channel;
		NoteText = noteText;
		SourceText = sourceText;
		VolumeText = volumeText;
		Effects = effects;
		DisplayText = displayText;
	}

	public int Row { get; }
	public int Channel { get; }
	public string NoteText { get; }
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
		string noteText = FormatNote(cell?.Note);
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
			sourceText,
			volumeText,
			effects,
			display);
	}

	private static string FormatVolume(double? volume)
	{
		if (!volume.HasValue)
			return "..";

		double trackerUnits = volume.Value * 64.0;
		double rounded = Math.Round(trackerUnits);
		if (Math.Abs(trackerUnits - rounded) < 1e-8)
			return ((int)rounded).ToString("D2", CultureInfo.InvariantCulture);

		return volume.Value.ToString("0.###", CultureInfo.InvariantCulture);
	}

	private static string FormatNote(PatternNoteEntry? note)
		=> note switch
		{
			null => "—",
			PatternNoteOff => "OFF",
			PatternNoteCut => "CUT",
			StartPatternNote start => FormatStart(start),
			_ => note.GetType().Name,
		};

	private static string FormatStart(StartPatternNote start)
	{
		string speed =
			start.PlaybackSpeedMultiplier == 1.0
				? string.Empty
				: $" s×{start.PlaybackSpeedMultiplier.ToString("G4", CultureInfo.InvariantCulture)}";
		string mixdown = start.Mixdown ? " [mix]" : string.Empty;

		if (TryFormatTrackerPitch(
			start.PitchMultiplier,
			out string? trackerPitch))
		{
			return $"{trackerPitch}{speed}{mixdown}";
		}

		string pitch =
			$" p×{start.PitchMultiplier.ToString("G4", CultureInfo.InvariantCulture)}";
		return $"{pitch.TrimStart()}{speed}{mixdown}";
	}

	private static bool TryFormatTrackerPitch(
		double multiplier,
		out string? text)
	{
		double semitones = 12.0 * Math.Log2(multiplier);
		double rounded = Math.Round(semitones);
		if (Math.Abs(semitones - rounded) > 1e-8
			|| rounded < int.MinValue + 48.0
			|| rounded > int.MaxValue - 48.0)
		{
			text = null;
			return false;
		}

		int absoluteSemitone =
			checked(48 + (int)rounded);
		int pitchClass =
			((absoluteSemitone % 12) + 12) % 12;
		int octave =
			(int)Math.Floor(absoluteSemitone / 12.0);
		string[] names =
		[
			"C-",
			"C#",
			"D-",
			"D#",
			"E-",
			"F-",
			"F#",
			"G-",
			"G#",
			"A-",
			"A#",
			"B-",
		];
		text = $"{names[pitchClass]}{octave}";
		return true;
	}

	private static string FormatSource(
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
