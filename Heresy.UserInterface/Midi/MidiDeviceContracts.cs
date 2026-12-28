using System;
using System.Collections.Immutable;
using System.Threading;

namespace Heresy.UserInterface.Midi;

public enum MidiPortDirection { Input, Output }
public enum MidiEventKind { NoteOn, NoteOff, PitchBend, ProgramChange }

/// <summary>Opaque, session-local presence/group observation. Never use a name
/// or enumeration index as a route identity.</summary>
public sealed class MidiDevicePort
{
	internal MidiDevicePort(long id, long endpointId, MidiPortDirection direction, string name,
		string detail, int group, bool unknownSupport, object token)
	{
		Id = id;
		EndpointId = endpointId;
		Direction = direction;
		Name = name;
		Detail = detail;
		Group = group;
		UnknownSupport = unknownSupport;
		Token = token;
	}

	// Route ID remains per presence/group. EndpointId is an opaque
	// session-local ID for a directional endpoint presence, shared by all
	// its groups. Providers assign distinct IDs to distinct presences;
	// neither ID proves the validity of a particular native group token.
	public long Id { get; }
	public long EndpointId { get; }
	public MidiPortDirection Direction { get; }
	public string Name { get; }
	public string Detail { get; }
	public int Group { get; }
	public bool UnknownSupport { get; }
	internal object Token { get; }
	public override string ToString() =>
		$"{Name} — group {Group}{(UnknownSupport ? " (support unknown)" : "")} [#{Id}]" +
		(string.IsNullOrWhiteSpace(Detail) ? "" : $" — {Detail}");
}

public sealed record MidiDeviceSelection(MidiDevicePort? Port, ulong? Generation, string Status)
{
	public bool IsConnected => Generation.HasValue;
	internal static MidiDeviceSelection None { get; } = new(null, null, "None");
}

public sealed record MidiDeviceState(bool Available, bool Authoritative,
	ImmutableArray<MidiDevicePort> Ports, string Status,
	MidiDeviceSelection Input, MidiDeviceSelection Output)
{
	internal static MidiDeviceState Initial { get; } = new(false, false, [],
		"Initializing MIDI…", MidiDeviceSelection.None, MidiDeviceSelection.None);
}

/// <summary>Native ingress ticks in the Stopwatch domain, sequence within
/// this input connection (gaps from unsupported messages are intentional).
/// Channel, note, velocity and program are zero-based. Value is note number,
/// raw 14-bit bend, or program; Velocity is zero for non-note events.</summary>
public readonly record struct MidiDeviceEvent(MidiDevicePort Port, ulong Generation,
	ulong Sequence, long Timestamp, int Channel, MidiEventKind Kind, int Value, int Velocity);

public sealed record MidiInputTermination(MidiDevicePort Port, ulong Generation, string Reason);

internal readonly record struct RawMidiReception(byte Status, byte Data1, byte Data2,
	int Length, long Timestamp, ulong Sequence)
{
	internal MidiDeviceEvent? Normalize(MidiDevicePort port, ulong generation)
	{
		if (Data1 >= 128 || Data2 >= 128) return null;
		MidiEventKind kind;
		int value = Data1, velocity = 0;
		switch (Status & 0xf0)
		{
			case 0x80 when Length == 3:
				kind = MidiEventKind.NoteOff; velocity = Data2; break;
			case 0x90 when Length == 3:
				kind = Data2 == 0 ? MidiEventKind.NoteOff : MidiEventKind.NoteOn;
				velocity = Data2; break;
			case 0xe0 when Length == 3:
				kind = MidiEventKind.PitchBend; value = Data1 | (Data2 << 7); break;
			case 0xc0 when Length == 2 && Data2 == 0:
				kind = MidiEventKind.ProgramChange; break;
			default: return null;
		}
		return new(port, generation, Sequence, Timestamp, Status & 15, kind, value, velocity);
	}
}

internal sealed record MidiInventorySnapshot(bool Authoritative,
	ImmutableArray<MidiDevicePort> Ports, string Status);

internal interface IMidiBackend : IDisposable
{
	MidiInventorySnapshot GetInventory();
	bool DrainTopology();
	// The host calls this on actual OS main, independently of the consumer.
	// Must be safe concurrent with worker operations and context disposal.
	void Refresh();
	IMidiRoute Open(MidiDevicePort port, CancellationToken stop);
}

internal interface IMidiRoute : IDisposable
{
	string? Terminal { get; }
	RawMidiReception? TryRead();
	void SendProgramChange(byte channel, byte program);
}

internal sealed class MidiBackendException(string message) : Exception(message);
