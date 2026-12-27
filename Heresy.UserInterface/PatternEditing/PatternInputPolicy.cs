using System;

namespace Heresy.UserInterface.PatternEditing;

public enum PatternInputMode { Stop, Pause, Record, PlayRecord, PlayOnly }
public enum PatternVelocityMode { Off, Channel, MIDI }

/// <summary>Transport selection only; no record clock or recording UI.</summary>
public sealed class PatternInputModeState
{
	public PatternInputMode Mode { get; private set; } = PatternInputMode.Pause;
	public PatternInputMode RestingMode { get; private set; } = PatternInputMode.Pause;
	public bool IsResting => Mode is PatternInputMode.Stop or PatternInputMode.Pause;
	public bool IsRecording => Mode is PatternInputMode.Record or PatternInputMode.PlayRecord;
	public PatternInputMode EditingMode => Mode == PatternInputMode.PlayOnly ? RestingMode : Mode;

	public void Select(PatternInputMode mode)
	{
		if (!Enum.IsDefined(mode))
			throw new ArgumentOutOfRangeException(nameof(mode));
		Mode = mode;
		if (IsResting)
			RestingMode = mode;
	}

	// Play and Record independently toggle their own dimension. The Bridge
	// explicitly selects both, or returns to the remembered rest if both
	// are already selected. Compute destinations without changing state:
	// the editor commits the transition only after producer acknowledgement.
	public PatternInputMode PlayClickMode => Mode switch
	{
		PatternInputMode.Record => PatternInputMode.PlayRecord,
		PatternInputMode.PlayRecord => PatternInputMode.Record,
		PatternInputMode.PlayOnly => RestingMode,
		_ => PatternInputMode.PlayOnly,
	};
	public PatternInputMode RecordClickMode => Mode switch
	{
		PatternInputMode.PlayOnly => PatternInputMode.PlayRecord,
		PatternInputMode.PlayRecord => PatternInputMode.PlayOnly,
		PatternInputMode.Record => RestingMode,
		_ => PatternInputMode.Record,
	};
	public PatternInputMode BridgeClickMode => Mode == PatternInputMode.PlayRecord
		? RestingMode : PatternInputMode.PlayRecord;

	public void ClickPlay() => Select(PlayClickMode);
	public void ClickRecord() => Select(RecordClickMode);
	public void ClickBridge() => Select(BridgeClickMode);

	public void Escape() => Select(IsResting
		? Mode == PatternInputMode.Pause ? PatternInputMode.Stop : PatternInputMode.Pause
		: RestingMode);
}

public readonly record struct PatternGestureVolume(double Audition, double? Offered);

public sealed class PatternVelocityState
{
	public PatternVelocityState(bool inputConnected, PatternVelocityMode? restored = null,
		bool explicitChoice = false)
	{
		Mode = restored ?? (inputConnected ? PatternVelocityMode.MIDI : PatternVelocityMode.Channel);
		ExplicitChoice = explicitChoice;
		InputConnectionChanged(inputConnected);
	}

	public PatternVelocityMode Mode { get; private set; }
	public bool ExplicitChoice { get; private set; }

	public void Select(PatternVelocityMode mode)
	{
		if (!Enum.IsDefined(mode))
			throw new ArgumentOutOfRangeException(nameof(mode));
		Mode = mode;
		ExplicitChoice = true;
	}

	public void InputConnectionChanged(bool connected)
	{
		if (connected && !ExplicitChoice && Mode == PatternVelocityMode.Channel)
			Mode = PatternVelocityMode.MIDI;
	}

	public PatternGestureVolume Resolve(double channelVolume, int? midiVelocity = null)
	{
		double audition = Mode == PatternVelocityMode.MIDI && midiVelocity.HasValue
			? Quantize(midiVelocity.Value) / 64.0 : channelVolume;
		return new(audition, Mode == PatternVelocityMode.Off ? null : audition);
	}

	public static int Quantize(int velocity)
	{
		if (velocity is < 1 or > 127)
			throw new ArgumentOutOfRangeException(nameof(velocity));
		return Math.Max(1, (64 * velocity + 63) / 127);
	}
}

/// <summary>Immutable, device-independent onset information; nominal pitch is for chord display.</summary>
public readonly record struct PatternPitchedGesture(
	int RelativeSemitone, double PitchMultiplier, int? MidiVelocity, long Timestamp);
