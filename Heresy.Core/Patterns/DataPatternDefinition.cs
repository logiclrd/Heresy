using System;
using System.Collections.Generic;
using System.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;

namespace Heresy.Core.Patterns;

/// <summary>
/// Data-driven tracker pattern. The editable grid stores semantic note/effect
/// values and translates them into the same raw NoteEvent representation used
/// by scripted patterns before the common PatternNoteProcessor runs.
/// </summary>
public sealed partial class DataPatternDefinition : PatternDefinition, IDeferredSourcePatternGenerator, IReplayableRawPatternNoteGenerator
{
	public DataPatternDefinition(ObjectId id, string name) : base(id, name)
	{
		Grid = new PatternGrid(RowCount, ChannelCount);
	}

	public PatternGrid Grid { get; }

	/// <summary>
	/// Derived nonserialized inclusive Note-event footprint, shared by every
	/// editor/Sequence occurrence referencing this live Pattern object.
	/// </summary>
	public PatternNoteEventBounds NoteEventBounds => Grid.NoteEventBounds;

	// Compatibility bridge: the established processor continues to receive
	// all raw notes at once. New sequencing cursors may instead suspend the
	// underlying generator at any Emit or silent Advance step.
	public void GenerateRawNotes(
		SequencingContext context,
		INoteReceiver output,
		out double rowCount)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(output);
		foreach (RawPatternStep step in EnumerateRawSteps(context))
		{
			if (step is RawPatternStep.Emit emission)
				output.Append(emission.Note);
		}
		rowCount = RowCount;
	}

	public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		=> EnumerateRawRange(context, startRow: 0, endRowExclusive: null);

	/// <summary>
	/// Acquire only the explicitly selected authored row, using the same
	/// raw command translation as normal playback. No earlier or later
	/// cells are visited, even for an empty row. Positions remain in
	/// authored Pattern coordinates. The final Advance marks the next
	/// row coordinate, not a wall-time deadline or a command.
	/// The caller owns the supplied sequencing context and must enumerate
	/// on its owning thread, from a detached definition for playback.
	/// </summary>
	public IEnumerable<RawPatternStep> EnumerateRawRow(SequencingContext context, int row)
	{
		ArgumentNullException.ThrowIfNull(context);
		if ((uint)row >= (uint)RowCount)
			throw new ArgumentOutOfRangeException(nameof(row));
		return EnumerateRawRange(context, row, row + 1);
	}

	/// <summary>
	/// Acquire the selected channel's complete cell, including effects.
	/// Identical to full-row acquisition with all other cells absent.
	/// Global effects originating in the selected cell remain global.
	/// </summary>
	public IEnumerable<RawPatternStep> EnumerateRawChannel(
		SequencingContext context, int row, int channel)
	{
		ArgumentNullException.ThrowIfNull(context);
		if ((uint)row >= (uint)RowCount)
			throw new ArgumentOutOfRangeException(nameof(row));
		if ((uint)channel >= (uint)ChannelCount)
			throw new ArgumentOutOfRangeException(nameof(channel));
		return EnumerateRawRange(context, row, row + 1, channel);
	}

	/// <summary>Capture authored input at the gesture boundary. No channel
	/// memory is resolved here, and no mutable grid or effect list is shared
	/// with the authoring document. Cost is proportional to the selected
	/// cells, independent of Pattern length.</summary>
	public CapturedRow CaptureRow(int row, int? selectedChannel = null)
		=> new(this, row, selectedChannel);

	/// <summary>Capture a chord as one row with precisely the selected
	/// channels present. Preserve physical channel indices and the full
	/// Pattern width; no commands from other cells may leak into it.</summary>
	public CapturedRow CaptureChannels(int row, IReadOnlyList<int> channels)
	{
		ArgumentNullException.ThrowIfNull(channels);
		if (channels.Count == 0)
			throw new ArgumentException("Select at least one channel.", nameof(channels));
		var included = new HashSet<int>();
		foreach (int channel in channels)
		{
			if ((uint)channel >= (uint)ChannelCount)
				throw new ArgumentOutOfRangeException(nameof(channels));
			included.Add(channel);
		}
		return new(this, row, null, included);
	}

	/// <summary>A captured Note-column gesture, not a delivery of the authored row.
	/// SourceId=None on a start means inherit from the actual live channel.</summary>
	public readonly record struct OrdinaryNoteEntry(int Channel, StartNoteCommand? Start,
		NoteDisplacementAction? Lifecycle);

	public sealed class CapturedRow
	{
		private readonly PatternCell?[] _cells;
		private readonly HashSet<int>? _included;
		private PatternCell?[]? _auditionCells;
		private ManualAuthoredNote[]? _manualAuthorship;
		public CancellationToken AuthoredAdmissionCancellation { get; private set; }

		internal CapturedRow(DataPatternDefinition pattern, int row, int? selectedChannel,
			HashSet<int>? included = null)
		{
			if ((uint)row >= (uint)pattern.RowCount)
				throw new ArgumentOutOfRangeException(nameof(row));
			if (selectedChannel is int selected && (uint)selected >= (uint)pattern.ChannelCount)
				throw new ArgumentOutOfRangeException(nameof(selectedChannel));
			PatternId = pattern.Id;
			Row = row;
			RowCount = pattern.RowCount;
			ChannelCount = pattern.ChannelCount;
			SelectedChannel = selectedChannel;
			_included = included;
			_cells = new PatternCell?[selectedChannel.HasValue ? 1 : ChannelCount];
			int first = selectedChannel ?? 0;
			for (int i = 0; i < _cells.Length; i++)
			{
				if (included is not null && !included.Contains(first + i))
					continue;
				if (pattern.Grid[row, first + i] is not { IsEmpty: false } cell)
					continue;
				var copy = new PatternCell
				{
					Note = cell.Note,
					SourceId = cell.SourceId,
					Volume = cell.Volume,
				};
				// Note and effect records are immutable authored values.
				copy.Effects.AddRange(cell.Effects);
				_cells[i] = copy;
			}
		}

		// The frozen row's privately owned cells are never modified.
		internal CapturedRow(ObjectId patternId, int row, int rowCount,
			int channelCount, int? selectedChannel, PatternCell?[]? frozenRow)
		{
			PatternId = patternId;
			Row = row;
			RowCount = rowCount;
			ChannelCount = channelCount;
			SelectedChannel = selectedChannel;
			_cells = new PatternCell?[selectedChannel.HasValue ? 1 : channelCount];
			if (frozenRow is not null)
				Array.Copy(frozenRow, selectedChannel ?? 0, _cells, 0, _cells.Length);
		}

		internal bool MatchesFrozenRow(PatternCell?[]? row)
		{
			int first = SelectedChannel ?? 0;
			for (int i = 0; i < _cells.Length; i++)
			{
				int channel = first + i;
				if (_included is not null && !_included.Contains(channel))
					continue;
				if (!FrozenContent.SameCell(_cells[i], row?[channel]))
					return false;
			}
			return true;
		}

		public ObjectId PatternId { get; }
		public int Row { get; }
		public int RowCount { get; }
		public int ChannelCount { get; }
		public int? SelectedChannel { get; }

		public void ValidateIdentity(ObjectId patternId, int row, int? selectedChannel)
		{
			if (PatternId != patternId || Row != row || SelectedChannel != selectedChannel)
				throw new ArgumentException("Captured row does not match delivery identity.");
		}

		/// <summary>Derive a playback-only capture with an onset level for
		/// precisely the selected pitched notes. Authored content remains
		/// unchanged and is still what revision validation checks.</summary>
		public CapturedRow WithAuditionNoteVolume(double volume)
		{
			if (!(volume >= 0 && volume <= 1))
				throw new ArgumentOutOfRangeException(nameof(volume));
			var result = (CapturedRow)MemberwiseClone();
			result._auditionCells = (PatternCell?[])_cells.Clone();
			for (int i = 0; i < _cells.Length; i++)
			{
				if (_cells[i] is not { Note: StartPatternNote } cell)
					continue;
				var copy = new PatternCell { Note = cell.Note, SourceId = cell.SourceId, Volume = volume };
				copy.Effects.AddRange(cell.Effects);
				result._auditionCells[i] = copy;
			}
			return result;
		}

		/// <summary>Attach performed identities and captured fallback sources to
		/// only the entered pitches. Original authored cells remain unchanged.</summary>
		public CapturedRow WithManualAuthorship(IReadOnlyList<ManualAuthoredNote> notes,
			CancellationToken admission = default)
		{
			ArgumentNullException.ThrowIfNull(notes);
			var result = (CapturedRow)MemberwiseClone();
			result._manualAuthorship = new ManualAuthoredNote[notes.Count];
			result._auditionCells = (PatternCell?[])(_auditionCells ?? _cells).Clone();
			result.AuthoredAdmissionCancellation = admission;
			for (int n = 0; n < notes.Count; n++)
			{
				ManualAuthoredNote note = notes[n];
				int index = note.Channel - (SelectedChannel ?? 0);
				if (note.Pattern != PatternId || note.Row != Row
					|| (uint)index >= (uint)_cells.Length
					|| result._auditionCells[index] is not { Note: StartPatternNote } cell)
					throw new ArgumentException("Authored identity must match an entered pitch.", nameof(notes));
				result._manualAuthorship[n] = note;
				if (cell.EffectiveSourceSelectionId.IsNone && !note.FallbackSource.IsNone)
				{
					var copy = new PatternCell { Note = cell.Note, SourceId = note.FallbackSource, Volume = cell.Volume };
					copy.Effects.AddRange(cell.Effects);
					result._auditionCells[index] = copy;
				}
			}
			return result;
		}

		/// <summary>Extract only the entered Note columns on the authoring
		/// thread. Do not execute effects or use the stationary fallback
		/// Source from the captured editor row as live channel memory.</summary>
		public OrdinaryNoteEntry[] CaptureOrdinaryNoteEntries()
		{
			List<OrdinaryNoteEntry> entries = [];
			for (int i = 0; i < _cells.Length; i++)
			{
				int channel = i + (SelectedChannel ?? 0);
				if (_included is not null && !_included.Contains(channel)) continue;
				if (_cells[i] is not { } cell) continue;
				switch (cell.Note)
				{
					case StartPatternNote note:
						ManualAuthoredNote? authored = null;
						if (_manualAuthorship is not null)
							foreach (var gesture in _manualAuthorship)
								if (gesture.Channel == channel) { authored = gesture; break; }
						entries.Add(new(channel, TranslateStartNote(note, cell.EffectiveSourceSelectionId,
							(_auditionCells ?? _cells)[i]?.Volume) with { ManualAuthorship = authored }, null));
						break;
					case PatternNoteOff:
						entries.Add(new(channel, null, NoteDisplacementAction.Off));
						break;
					case PatternNoteCut:
						entries.Add(new(channel, null, NoteDisplacementAction.Cut));
						break;
				}
			}
			return [.. entries];
		}

		/// <summary>Translate only when delivered, with the producer's
		/// current sequencing context and effect/Source memory.</summary>
		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
			=> EnumerateRawRange(context, Row, Row + 1, SelectedChannel, null, _auditionCells ?? _cells,
				manualAuthorship: _manualAuthorship);
	}

	private IEnumerable<RawPatternStep> EnumerateRawRange(
		SequencingContext context, int startRow, int? endRowExclusive,
		int? selectedChannel = null)
		=> EnumerateRawRange(context, startRow, endRowExclusive, selectedChannel, this, null);

	private static IEnumerable<RawPatternStep> EnumerateRawRange(
		SequencingContext context, int startRow, int? endRowExclusive,
		int? selectedChannel, DataPatternDefinition? pattern, PatternCell?[]? capturedCells,
		PatternCell?[]?[]? frozenRows = null, int? frozenChannelCount = null,
		ManualAuthoredNote[]? manualAuthorship = null)
	{
		ArgumentNullException.ThrowIfNull(context);

		long nextProgressRow = (long)startRow + 100;
		long lastProgressRow = startRow;
		for (int row = startRow; row < (endRowExclusive ?? pattern!.RowCount); row++)
		{
			bool emitted = false;
			int firstChannel = selectedChannel ?? 0;
			int endChannel = selectedChannel is int selected ? selected + 1
				: frozenChannelCount ?? pattern?.ChannelCount ?? capturedCells!.Length;
			for (int channel = firstChannel; channel < endChannel; channel++)
			{
				PatternCell? cell = frozenRows is not null
					? frozenRows[row]?[channel]
					: capturedCells is not null
						? capturedCells[channel - firstChannel] : pattern!.Grid[row, channel];
				if (cell is null || cell.IsEmpty)
					continue;
				List<NoteCommand> channelCommands = [];
			List<NoteCommand> globalCommands = [];

			// Raw-note callers retain the historical immediate resolution
			// contract. Song compilation instead records Source-column changes
			// and defers omitted-source lookup until this row executes, after
			// any flattened child has changed the mapped channel state.
			bool deferSource = context.ResolvePatternSourcesAtRowTime;
			ObjectId explicitSourceId = cell.EffectiveSourceSelectionId;

			SequencingChannelState channelState =
				context.GetPhysicalChannelState(channel);
			if (deferSource)
			{
				if (!explicitSourceId.IsNone)
					channelCommands.Add(
						new SelectPatternSourceCommand(explicitSourceId));
			}
			else if (!explicitSourceId.IsNone)
			{
				channelState.CurrentSourceId = explicitSourceId;
			}
			ObjectId resolvedSourceId = deferSource
				? explicitSourceId
				: channelState.CurrentSourceId;

			bool flatteningStart = cell.Note is StartPatternNote { Mixdown: false }
				&& context.IsFlattenedSource?.Invoke(
					!resolvedSourceId.IsNone
						? resolvedSourceId
						: channelState.CurrentSourceId) == true;
			StartNoteCommand? tonePortamentoTarget = null;
			bool hasTonePortamento = false;
			foreach (PatternEffect effect in cell.Effects)
			{
				if (flatteningStart &&
					FlattenedSourceEffectPolicy.IsVoiceSpecific(effect))
					continue;
				if (effect is TonePortamentoPatternEffect
					or TonePortamentoVolumeSlidePatternEffect
					or TrackerVolumeColumnPatternEffect
						{ Kind: TrackerVolumeColumnEffectKind.TonePortamento })
				{
					hasTonePortamento = true;
					break;
				}
			}

			bool startsNewNote =
				cell.Note is StartPatternNote
					&& !hasTonePortamento
					&& (deferSource || !resolvedSourceId.IsNone);

			if (cell.Note is StartPatternNote start && hasTonePortamento)
			{
				// Tone portamento uses the note as a pitch target rather than
				// starting it immediately. Volume therefore follows the
				// current-note command path below.
				tonePortamentoTarget =
					deferSource || !resolvedSourceId.IsNone
						? TranslateStartNote(start, resolvedSourceId,
							flatteningStart ? cell.Volume : null)
						: null;
			}
			else if (cell.Note is StartPatternNote startNote)
			{
				if (startsNewNote)
				{
					StartNoteCommand command = TranslateStartNote(startNote, resolvedSourceId, cell.Volume);
					if (manualAuthorship is not null)
						foreach (ManualAuthoredNote authored in manualAuthorship)
							if (authored.Channel == channel)
							{
								command = command with { ManualAuthorship = authored, IsPerformed = true };
								break;
							}
					channelCommands.Add(command);
				}
			}
			else if (cell.Note is not null)
			{
				channelCommands.Add(TranslateNote(cell.Note));
			}

			if (cell.Volume.HasValue
				&& !startsNewNote
				&& cell.Note is not PatternNoteCut)
			{
				// A cut ends the current note immediately, so a same-row
				// pattern volume has no current voice to affect and is ignored.
				// Note-off is deliberately different: its releasing voice stays
				// attached to the channel and remains volume-controllable.
				channelCommands.Add(
					new SetNoteVolumeCommand(cell.Volume.Value));
			}

			foreach (PatternEffect effect in cell.Effects)
			{
				if (effect is EmptyTrackerPatternEffect
                    or UndefinedTrackerSpecialPatternEffect
                    or TrackerSpeedPatternEffect { Parameter: 0 })
					continue;
				if (flatteningStart
					&& effect is VibratoVolumeSlidePatternEffect vibratoCombined)
				{
					// Kxx retains only its live note-volume movement on a
					// flattened instigator. Lxx is different: both its
					// portamento and volume components are now supported
					// by that logical note's pitch/volume controllers.
					channelCommands.Add(
						new ApplyVolumeSlideCommand(vibratoCombined.Parameter));
					context.Diagnostics.ReportIgnoredFlatteningEffect(
						effect.GetType().Name, row);
					continue;
				}
				if (flatteningStart
					&& FlattenedSourceEffectPolicy.IsVoiceSpecific(effect))
				{
					context.Diagnostics.ReportIgnoredFlatteningEffect(
						effect.GetType().Name, row);
					continue;
				}

				NoteCommand command;
				bool isGlobal;

				if (effect is TonePortamentoPatternEffect tonePortamento)
				{
					command = new ApplyTonePortamentoCommand(
						tonePortamento.Parameter,
						tonePortamentoTarget);
					tonePortamentoTarget = null;
					isGlobal = false;
				}
				else if (effect is TonePortamentoVolumeSlidePatternEffect combined)
				{
					command = new ApplyTonePortamentoVolumeSlideCommand(
						combined.Parameter,
						tonePortamentoTarget);
					tonePortamentoTarget = null;
					isGlobal = false;
				}
				else if (effect is TrackerVolumeColumnPatternEffect volumeColumn)
				{
					command = new ApplyTrackerVolumeColumnCommand(
						volumeColumn.Kind,
						volumeColumn.Parameter,
						volumeColumn.Kind == TrackerVolumeColumnEffectKind.TonePortamento
							? tonePortamentoTarget
							: null);
					if (volumeColumn.Kind == TrackerVolumeColumnEffectKind.TonePortamento)
						tonePortamentoTarget = null;
					isGlobal = false;
				}
				else
				{
					command = TranslateEffect(effect, out isGlobal);
				}

				if (isGlobal)
					globalCommands.Add(command);
				else
					channelCommands.Add(command);
			}

			MusicalTime offset = new(TimeSpan.Zero, row);

			if (globalCommands.Count != 0)
			{
				emitted = true;
				yield return new RawPatternStep.Emit(new NoteEvent(
					offset,
					ChannelTarget.Global,
					globalCommands));
			}

			if (channelCommands.Count != 0)
			{
				emitted = true;
				yield return new RawPatternStep.Emit(new NoteEvent(
					offset,
					ChannelTarget.Physical(channel),
					channelCommands));
			}
			}

			// A long silent span must still cooperate. This is musical
			// progress, not an audible or state-mutating note.
			if (emitted)
				nextProgressRow = (long)row + 100;
			else if ((long)row + 1 >= nextProgressRow)
			{
				lastProgressRow = nextProgressRow;
				yield return new RawPatternStep.Advance(nextProgressRow);
				nextProgressRow += 100;
			}
		}

		int end = endRowExclusive ?? pattern!.RowCount;
		if (lastProgressRow != end)
			yield return new RawPatternStep.Advance(end);
	}

	protected override void OnDimensionsChanged(int previousRowCount, int previousChannelCount)
	{
		Grid.Resize(RowCount, ChannelCount);
	}

	private static StartNoteCommand TranslateStartNote(
		StartPatternNote start,
		ObjectId sourceId,
		double? volume = null)
		=> new(
			sourceId,
			start.PitchMultiplier,
			start.PlaybackSpeedMultiplier,
			start.Mixdown,
			volume)
		{
			EventFilterDefinitionId = start.EventFilterDefinitionId,
		};

	private static NoteCommand TranslateNote(PatternNoteEntry note)
		=> note switch
		{
			PatternNoteOff => new NoteOffCommand(),
			PatternNoteCut => new NoteCutCommand(),
			_ => throw new NotSupportedException($"Unsupported pattern note type: {note.GetType().FullName}"),
		};

	private static NoteCommand TranslateEffect(PatternEffect effect, out bool isGlobal)
	{
		ArgumentNullException.ThrowIfNull(effect);

		isGlobal = false;

		switch (effect)
		{
			case TrackerOrderJumpPatternEffect jump:
				return new ApplyTrackerOrderJumpCommand(jump.Order);

			case TrackerPatternBreakPatternEffect patternBreak:
				return new ApplyTrackerPatternBreakCommand(patternBreak.Row);

			case ParametricPatternEffect parametric:
				isGlobal =
					parametric.Parameter == ParametricEffectParameter.GlobalVolume;
				return new StartParametricEffectCommand(
					parametric.Parameter, parametric.Duration, parametric.Expression,
					parametric.CommitOnExpire);

			case SetTempoPatternEffect tempo:
				isGlobal = true;
				return new SetTempoCommand(tempo.TicksPerDiachron);

			case SetSpeedPatternEffect speed:
				isGlobal = true;
				return new SetSpeedCommand(speed.TicksPerRow);

            case TrackerSpeedPatternEffect { Parameter: > 0 } speed:
                isGlobal = true;
                return new SetSpeedCommand(speed.Parameter);

			case TrackerTempoPatternEffect tempo:
				return new ApplyTrackerTempoCommand(tempo.Parameter);

			case SetNoteVolumePatternEffect volume:
				return new SetNoteVolumeCommand(volume.Volume);

			case SetOverallChannelVolumePatternEffect volume:
				return new SetOverallChannelVolumeCommand(volume.Volume);

			case SetPlaybackFrequencyPatternEffect frequency:
				return new SetPlaybackFrequencyCommand(frequency.Frequency);

			case SetPlaybackOffsetPatternEffect offset:
				return new SetPlaybackOffsetCommand(offset.Offset);

			case VibratoPatternEffect vibrato:
				return new ApplyVibratoCommand(vibrato.Parameter);

			case FineVibratoPatternEffect vibrato:
				return new ApplyFineVibratoCommand(vibrato.Parameter);

			case VibratoVolumeSlidePatternEffect combined:
				return new ApplyVibratoVolumeSlideCommand(
					combined.Parameter);

			case TrackerVibratoWaveformPatternEffect waveform:
				return new ApplyTrackerVibratoWaveformCommand(waveform.Value);

			case TrackerMidiMacroSelectPatternEffect macro:
				return new ApplyTrackerMidiMacroSelectCommand(macro.Macro);

			case TrackerMidiMacroPatternEffect macro:
				return new ApplyTrackerMidiMacroCommand(macro.Parameter);

			case SetChannelFilterPatternEffect selected:
				return new SetChannelFilterCommand(selected.FilterDefinitionId);

			case SetNoteFilterPatternEffect selected:
				return new SetNoteFilterCommand(selected.FilterDefinitionId);

			case SetChannelFilterAssignmentsPatternEffect text:
				return new SetChannelFilterAssignmentsCommand(text.AssignmentText);

			case SetNoteFilterAssignmentsPatternEffect text:
				return new SetNoteFilterAssignmentsCommand(text.AssignmentText);

			case SetResonantFilterPatternEffect filter:
				return new SetResonantFilterCommand(
					filter.Cutoff,
					filter.Resonance);

			case PitchSlidePatternEffect slide:
				return new SetPitchSlideCommand(
					slide.LinearUnitsPerTick);

			case NoteVolumeSlidePatternEffect slide:
				return new SetNoteVolumeSlideCommand(
					slide.TrackerUnitsPerTick);

			case TrackerVolumeSlidePatternEffect slide:
				return new ApplyVolumeSlideCommand(slide.Parameter);

			case TrackerChannelVolumePatternEffect volume:
				return new ApplyTrackerChannelVolumeCommand(
					volume.Parameter);

			case TrackerChannelVolumeSlidePatternEffect slide:
				return new ApplyChannelVolumeSlideCommand(
					slide.Parameter);

			case TrackerGlobalVolumePatternEffect volume:
				return new ApplyTrackerGlobalVolumeCommand(
					volume.Parameter);

			case TrackerGlobalVolumeSlidePatternEffect slide:
				return new ApplyGlobalVolumeSlideCommand(
					slide.Parameter);

			case TrackerPitchSlideDownPatternEffect slide:
				return new ApplyPitchSlideDownCommand(slide.Parameter);

			case TrackerPitchSlideUpPatternEffect slide:
				return new ApplyPitchSlideUpCommand(slide.Parameter);

			case ArpeggioPatternEffect arpeggio:
				return new ApplyArpeggioCommand(arpeggio.Parameter);

			case TremoloPatternEffect tremolo:
				return new ApplyTremoloCommand(tremolo.Parameter);

			case TremorPatternEffect tremor:
				return new ApplyTremorCommand(tremor.Parameter);

			case PanbrelloPatternEffect panbrello:
				return new ApplyPanbrelloCommand(
					panbrello.Parameter);

			case TrackerTremoloWaveformPatternEffect waveform:
				return new ApplyTrackerTremoloWaveformCommand(waveform.Value);

			case TrackerPanbrelloWaveformPatternEffect waveform:
				return new ApplyTrackerPanbrelloWaveformCommand(
					waveform.Value);

			case TrackerGlissandoControlPatternEffect glissando:
				return new ApplyTrackerGlissandoControlCommand(glissando.Value);

			case RetriggerPatternEffect retrigger:
				return new ApplyRetriggerCommand(retrigger.Parameter);

			case SampleOffsetPatternEffect offset:
				return new ApplySampleOffsetCommand(offset.Parameter);

			case SampleOffsetHighPatternEffect offset:
				return new ApplySampleOffsetHighCommand(offset.HighOffset);

			case TrackerNoteCutPatternEffect cut:
				return new ApplyTrackerNoteCutCommand(cut.Tick);

			case TrackerNoteDelayPatternEffect delay:
				return new ApplyTrackerNoteDelayCommand(delay.Tick);

			case TrackerPatternDelayPatternEffect delay:
				return new ApplyTrackerPatternDelayCommand(delay.ExtraRows);

			case TrackerFinePatternDelayPatternEffect delay:
				return new ApplyTrackerFinePatternDelayCommand(delay.ExtraTicks);

			case TrackerPatternLoopPatternEffect loop:
				return new ApplyTrackerPatternLoopCommand(loop.RepeatCount);

			case TrackerPastNoteActionPatternEffect pastNote:
				return new ApplyTrackerPastNoteActionCommand(pastNote.Action);

			case TrackerNewNoteActionPatternEffect newNoteAction:
				return new ApplyTrackerNewNoteActionCommand(
					newNoteAction.Action);

			case TrackerEnvelopeControlPatternEffect envelope:
				return new ApplyTrackerEnvelopeControlCommand(
					envelope.Target,
					envelope.Enabled);

			case TrackerSurroundPatternEffect:
				return new SetSurroundCommand(true);

			case TrackerPanningPatternEffect panning:
				return new ApplyTrackerPanningCommand(panning.Value);

			case TrackerVolumeColumnPanningPatternEffect panning:
				return new ApplyTrackerVolumeColumnPanningCommand(
					panning.Value);

			case TrackerPanning8BitPatternEffect panning:
				return new ApplyTrackerPanning8BitCommand(
					panning.Parameter);

			case TrackerPanningSlidePatternEffect slide:
				return new ApplyPanningSlideCommand(slide.Parameter);

			default:
				throw new NotSupportedException($"Unsupported pattern effect type: {effect.GetType().FullName}");
		}
	}
}
