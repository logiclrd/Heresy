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

	public void ClickPlay() => Click(PatternInputMode.PlayOnly);
	public void ClickRecord() => Click(PatternInputMode.Record);
	public void ClickBridge() => Click(PatternInputMode.PlayRecord);
	private void Click(PatternInputMode target) => Select(Mode == target ? RestingMode : target);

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
