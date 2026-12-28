using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

using DQD.MIDI;

namespace Heresy.UserInterface.Midi;

/// <summary>Only this adapter knows the DQD.MIDI transport API. Snapshot
/// descriptors, including their private group-selection epochs, are retained
/// verbatim for open; never resolve a stale selection by name or index.</summary>
internal sealed class DqdMidiBackend(MidiContext context) : IMidiBackend
{
	private readonly List<MidiDevicePort> _previous = [];
	private readonly List<(MidiEndpoint Endpoint, long Id)> _previousEndpoints = [];
	private static long _nextPortId, _nextEndpointId;

	internal static bool IsEligibleGroup(ushort addressable, ushort unsupported, int group)
		=> (addressable & (1 << group)) != 0 && (unsupported & (1 << group)) == 0;

	internal static MidiDeviceService CreateService(Action<Action> post)
	{
		// Called on the actual OS main thread, before audio/editor startup.
		var preparation = MidiContext.TryInitializeProcess(post);
		return new(() =>
		{
			if (!preparation.IsInitialized)
				throw Failure(preparation.Error);
			var availability = MidiContext.TryCreate();
			return availability.Context is { } ctx
				? new DqdMidiBackend(ctx) : throw Failure(availability.Error);
		}, post);
	}

	private static MidiBackendException Failure(MidiTransportException? error) =>
		new(error is null ? "MIDI backend unavailable."
			: $"{error.Failure}: {Describe(error.Diagnostic)}");

	private static string Describe(MidiDiagnostic diagnostic) =>
		$"{diagnostic.Operation}: {diagnostic.Message} (native {diagnostic.NativeDomain}/{diagnostic.NativeCode})";

	internal static T Translate<T>(Func<T> action)
	{
		try { return action(); }
		catch (MidiTransportException error) { throw Failure(error); }
		catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
			or BadImageFormatException or PlatformNotSupportedException or InvalidOperationException
			or ArgumentException)
		{
			throw new MidiBackendException($"MIDI interop failure: {error.Message}");
		}
	}

	public MidiInventorySnapshot GetInventory() => Translate<MidiInventorySnapshot>(() =>
	{
		var inventory = context.GetInventory();
		var result = ImmutableArray.CreateBuilder<MidiDevicePort>();
		List<(MidiEndpoint Endpoint, long Id)> endpoints = [];
		if (inventory.IsAuthoritative)
		{
			foreach (var endpoint in inventory.Endpoints)
			{
				// Track presence even if no group is currently eligible. DQD's
				// equality includes the context; direction is explicit as well.
				var priorEndpoint = _previousEndpoints.FindIndex(p =>
					p.Endpoint.Direction == endpoint.Direction && endpoint.SamePresenceAs(p.Endpoint));
				long endpointId = priorEndpoint >= 0 ? _previousEndpoints[priorEndpoint].Id
					: Interlocked.Increment(ref _nextEndpointId);
				endpoints.Add((endpoint, endpointId));
				for (int group = 0; group < 16; group++)
				{
					if (!IsEligibleGroup(endpoint.AddressableGroups, endpoint.UnsupportedGroups, group))
						continue;
					var prior = _previous.Find(p => p.Group == group
						&& endpoint.SamePresenceAs((MidiEndpoint)p.Token));
					result.Add(new(prior?.Id ?? Interlocked.Increment(ref _nextPortId), endpointId,
						endpoint.Direction == MidiDirection.Input ? MidiPortDirection.Input : MidiPortDirection.Output,
						endpoint.Name, endpoint.Detail, group,
						endpoint.GetGroupSupport(group) == GroupSupport.Unknown, endpoint));
				}
			}
		}
		var ports = result.ToImmutable();
		_previous.Clear();
		_previous.AddRange(ports);
		// An unverified snapshot offers no live ports, but is not proof
		// of endpoint removal. DQD still decides presence on recovery.
		if (inventory.IsAuthoritative)
		{
			_previousEndpoints.Clear();
			_previousEndpoints.AddRange(endpoints);
		}
		string status = inventory.IsAuthoritative
			? ports.IsEmpty ? "MIDI available — no addressable ports." : "MIDI available."
			: "MIDI inventory not authoritative; refresh and select again.";
		if (inventory.Diagnostic is { } diagnostic) status += " " + Describe(diagnostic);
		return new(inventory.IsAuthoritative, ports, status);
	});

	public bool DrainTopology() => Translate(() =>
	{
		bool changed = false;
		// Bound work per worker turn; a fresh snapshot supersedes display
		// history, while DQD independently fences lost route generations.
		for (int i = 0; i < 256 && context.TryReadChange() is not null; i++) changed = true;
		return changed;
	});

	public void Refresh() => Translate(() => { context.Refresh(); return true; });

	public IMidiRoute Open(MidiDevicePort port, CancellationToken stop) => Translate(() =>
		new Route(port.Direction == MidiPortDirection.Input
			? context.OpenInput((MidiEndpoint)port.Token, port.Group, stop)
			: context.OpenOutput((MidiEndpoint)port.Token, port.Group, stop)));

	public void Dispose() => context.Dispose();

	private sealed class Route(MidiConnection connection) : IMidiRoute
	{
		public string? Terminal => Translate(() => connection.Terminal is { } terminal
			? terminal.Diagnostic is { } diagnostic
				? $"{terminal.Reason}: {Describe(diagnostic)}" : terminal.Reason.ToString()
			: null);

		public RawMidiReception? TryRead() => Translate<RawMidiReception?>(() =>
			connection.TryRead() is { } reception
				? new(reception.Message.Status, reception.Message.Data1, reception.Message.Data2,
					reception.Message.Length, reception.Timestamp, reception.Sequence) : null);

		public void SendProgramChange(byte channel, byte program) => Translate(() =>
		{
			connection.Send(new MidiMessage((byte)(0xc0 | channel), program));
			return true;
		});

		public void Dispose() => connection.Dispose();
	}
}
