using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Heresy.UserInterface.Midi;

/// <summary>Application-owned MIDI control and delivery. Native context and
/// routes are owned by one non-realtime worker. Except Refresh's native-main
/// operation, the dispatcher never performs native I/O. It observes ordered
/// connection notifications and normalized events, with a generation fence
/// and one bounded, batched delivery queue.</summary>
public sealed class MidiDeviceService
{
	private sealed class Route(MidiDevicePort port, ulong generation, IMidiRoute native)
	{
		internal readonly MidiDevicePort Port = port;
		internal readonly ulong Generation = generation;
		internal readonly IMidiRoute Native = native;
		internal int Valid = 1;
	}

	private const int MaximumPendingMessages = 4096;
	private readonly Func<IMidiBackend> _create;
	private readonly Action<Action> _post;
	private readonly object _commandsGate = new(), _dispatchGate = new();
	private readonly Queue<Action> _commands = new();
	private readonly Queue<(Action Deliver, bool Message)> _deliveries = new();
	private readonly AutoResetEvent _wake = new(false);
	private readonly CancellationTokenSource _stop = new();
	private readonly CancellationToken _stopToken;
	private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private bool _stopping, _posted, _statePending;
	private int _pendingMessages;
	private IMidiBackend? _backend;
	private Route? _input, _output;
	private ulong _nextGeneration;
	private MidiDeviceState _state = MidiDeviceState.Initial;

	internal MidiDeviceService(Func<IMidiBackend> create, Action<Action> post)
	{
		_create = create;
		_post = post;
		_stopToken = _stop.Token;
		new Thread(Run) { IsBackground = true, Name = "Heresy MIDI consumer" }.Start();
	}

	/// <summary>Initialize on the actual OS main thread with a nonblocking
	/// post to that thread. All subsequent receive/control work is off-main.</summary>
	public static MidiDeviceService Start(Action<Action> post)
		=> DqdMidiBackend.CreateService(post);

	public MidiDeviceState State => Volatile.Read(ref _state);
	public Task Started => _started.Task;
	// Events run only on the supplied dispatcher; StateChanged is an
	// invalidation notification (the latest immutable state is authoritative).
	public event Action? StateChanged;
	public event Action<MidiDeviceSelection>? InputConnected;
	public event Action<MidiDeviceEvent>? MessageReceived;
	public event Action<MidiInputTermination>? InputTerminated;

	public Task SelectInputAsync(MidiDevicePort? port)
		=> Command(() => { Select(MidiPortDirection.Input, port); return true; });

	public Task SelectOutputAsync(MidiDevicePort? port)
		=> Command(() => { Select(MidiPortDirection.Output, port); return true; });

	// A modal acceptance is one ordered worker command, so two successive
	// accepts cannot interleave one dialog's output with another's input.
	internal Task ApplySelectionsAsync(bool changeInput, MidiDevicePort? input,
		bool changeOutput, MidiDevicePort? output)
		=> Command(() =>
		{
			if (changeInput) Select(MidiPortDirection.Input, input);
			if (changeOutput) Select(MidiPortDirection.Output, output);
			return true;
		});

	/// <summary>Send exactly one Program Change on an explicitly observed
	/// output generation. Null means native acceptance, not delivery.</summary>
	public Task<string?> SendProgramChangeAsync(ulong generation, int channel, int program)
	{
		if ((uint)channel > 15 || (uint)program > 127)
			return Task.FromResult<string?>("Channel must be 0–15 and program 0–127.");
		return Command<string?>(() =>
		{
			if (_output is not { } route || route.Generation != generation)
				return "Output generation is no longer connected.";
			try
			{
				if (route.Native.Terminal is { } terminal)
				{
					End(MidiPortDirection.Output, terminal);
					return terminal;
				}
				route.Native.SendProgramChange((byte)channel, (byte)program);
				return null;
			}
			catch (MidiBackendException error)
			{
				End(MidiPortDirection.Output, error.Message);
				return error.Message;
			}
		});
	}

	/// <summary>Explicitly reconcile provider state on actual OS main (e.g.
	/// CoreMIDI UMP manager cache). This never selects or opens a port.</summary>
	public async Task RefreshAsync()
	{
		_stopToken.ThrowIfCancellationRequested();
		var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var cancellation = _stopToken.Register(() => completion.TrySetCanceled(_stopToken));
		await Command(() =>
		{
			if (_backend is not { } backend)
			{
				TryCreate();
				completion.TrySetResult();
				return true;
			}
			_post(() =>
			{
				if (!ReferenceEquals(Volatile.Read(ref _backend), backend) || _stopToken.IsCancellationRequested)
				{
					completion.TrySetResult();
					return;
				}
				string? error = null;
				try { backend.Refresh(); }
				catch (MidiBackendException ex) { error = ex.Message; }
				// Worker is never waiting on the main thread.
				if (!Enqueue(() =>
				{
					try
					{
						if (!ReferenceEquals(_backend, backend)) return;
						UpdateInventory();
						if (error is not null)
							Publish(State with { Status = error + " " + State.Status });
					}
					finally { completion.TrySetResult(); }
				}))
					completion.TrySetCanceled(_stopToken);
			});
			return true;
		}).ConfigureAwait(false);
		await completion.Task.ConfigureAwait(false);
	}

	/// <summary>Stop admitting work, cancel pending opens, retire both routes
	/// and context on the worker. Completion is posted after terminal
	/// notifications, so await while the main dispatcher remains serviced.</summary>
	public Task StopAsync()
	{
		lock (_commandsGate)
		{
			if (!_stopping)
			{
				_stopping = true;
				_stop.Cancel();
				_wake.Set();
			}
		}
		return _stopped.Task;
	}

	private bool Enqueue(Action action)
	{
		lock (_commandsGate)
		{
			if (_stopping) return false;
			_commands.Enqueue(action);
			_wake.Set();
			return true;
		}
	}

	private Task<T> Command<T>(Func<T> execute)
	{
		var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
		if (!Enqueue(() =>
		{
			if (_stopToken.IsCancellationRequested) { completion.TrySetCanceled(); return; }
			try { completion.TrySetResult(execute()); }
			catch (OperationCanceledException) when (_stopToken.IsCancellationRequested)
			{ completion.TrySetCanceled(); }
			catch (Exception error) { completion.TrySetException(error); }
		}))
			completion.TrySetCanceled();
		return completion.Task;
	}

	private Action? NextCommand()
	{
		lock (_commandsGate)
			return _commands.TryDequeue(out var action) ? action : null;
	}

	private void Run()
	{
		string shutdownReason = "MIDI stopped.";
		try
		{
			TryCreate();
			_started.TrySetResult();
			while (!_stopToken.IsCancellationRequested)
			{
				// Poll native activity at 10ms on this worker. Explicit UI
				// commands also wake it immediately, including shutdown.
				// No UI timers or native callback->UI calls are necessary.
				while (NextCommand() is { } command) command();
				try
				{
					if (_backend?.DrainTopology() == true) UpdateInventory();
					PollRoutes();
				}
				catch (MidiBackendException error) { LoseBackend(error.Message); }
				_wake.WaitOne(_backend is null ? Timeout.Infinite : 10);
			}
		}
		catch (Exception error)
		{
			// Fault boundary belongs to MIDI only; preserve the diagnosis
			// and retire any routes, rather than faulting audio or the host.
			shutdownReason = $"MIDI worker failed: {error}";
		}
		finally
		{
			lock (_commandsGate)
			{
				_stopping = true;
				_stop.Cancel();
			}
			while (NextCommand() is { } command) command();
			LoseBackend(shutdownReason);
			_started.TrySetResult();
			_wake.Dispose();
			// Posted refresh guards use the cached cancellation token, not
			// the disposed owner. No native work remains registered.
			_stop.Dispose();
			QueueDelivery(() => _stopped.TrySetResult());
		}
	}

	private void TryCreate()
	{
		try
		{
			_backend = _create();
			UpdateInventory();
		}
		catch (MidiBackendException error) { LoseBackend(error.Message); }
	}

	private void UpdateInventory()
	{
		if (_backend is not { } backend) return;
		try
		{
			var snapshot = backend.GetInventory();
			Publish(State with { Available = true, Authoritative = snapshot.Authoritative,
				Ports = snapshot.Ports, Status = snapshot.Status });
			// Authoritative loss or removal invalidates the entire route,
			// not just the visible selection. A reappearing ID is never opened.
			foreach (var route in new[] { _input, _output })
				if (route is not null && (!snapshot.Authoritative ||
					!snapshot.Ports.Any(p => p.Id == route.Port.Id)))
					{
					string reason = snapshot.Authoritative ? "Endpoint removed." : "Inventory history lost.";
					try { reason = route.Native.Terminal ?? reason; }
					catch (MidiBackendException error) { reason += " " + error.Message; }
					End(route.Port.Direction, reason);
				}
		}
		catch (MidiBackendException error) { LoseBackend(error.Message); }
	}

	private void Select(MidiPortDirection direction, MidiDevicePort? port)
	{
		if (port is not null && port.Direction != direction)
			throw new ArgumentException("Incorrect MIDI port direction.", nameof(port));
		End(direction, "Selection changed.");
		if (port is null)
		{
			SetSelection(direction, MidiDeviceSelection.None);
			return;
		}
		if (_backend is not { } backend || !State.Authoritative ||
			!State.Ports.Any(p => p.Id == port.Id))
		{
			SetSelection(direction, new(port, null, "Selection no longer available; choose a current port."));
			return;
		}
		try
		{
			var native = backend.Open(port, _stopToken);
			var route = new Route(port, ++_nextGeneration, native);
			if (direction == MidiPortDirection.Input) _input = route;
			else _output = route;
			var selection = new MidiDeviceSelection(port, route.Generation, "Connected");
			SetSelection(direction, selection);
			if (direction == MidiPortDirection.Input)
				QueueDelivery(() => InputConnected?.Invoke(selection));
		}
		catch (MidiBackendException error)
		{
			SetSelection(direction, new(port, null, error.Message));
		}
	}

	private void PollRoutes()
	{
		if (_input is { } input)
		{
			try
			{
				if (input.Native.Terminal is { } terminal)
					End(MidiPortDirection.Input, terminal);
				else
				{
					// Bound each worker turn so control commands cannot starve.
					for (int i = 0; i < 1024 && input.Native.TryRead() is { } raw; i++)
					{
						if (raw.Normalize(input.Port, input.Generation) is not { } message) continue;
						if (!QueueDelivery(() =>
						{
							if (Volatile.Read(ref input.Valid) != 0) MessageReceived?.Invoke(message);
						}, message: true))
						{
							End(MidiPortDirection.Input, "Heresy MIDI dispatcher overload.");
							break;
						}
					}
					if (ReferenceEquals(_input, input) && input.Native.Terminal is { } after)
						End(MidiPortDirection.Input, after);
				}
			}
			catch (MidiBackendException error) { End(MidiPortDirection.Input, error.Message); }
		}
		if (_output is { } output)
		{
			try
			{
				if (output.Native.Terminal is { } terminal) End(MidiPortDirection.Output, terminal);
			}
			catch (MidiBackendException error) { End(MidiPortDirection.Output, error.Message); }
		}
	}

	private void End(MidiPortDirection direction, string reason)
	{
		var route = direction == MidiPortDirection.Input ? _input : _output;
		if (route is null) return;
		// Invalidate before disposing or announcing loss. Already posted
		// deliveries are fenced; an already admitted handler may finish.
		Volatile.Write(ref route.Valid, 0);
		if (direction == MidiPortDirection.Input) _input = null;
		else _output = null;
		try { route.Native.Dispose(); }
		catch (Exception error) { reason += " Disposal failure: " + error.Message; }
		SetSelection(direction, new(route.Port, null, reason));
		if (direction == MidiPortDirection.Input)
		{
			var terminal = new MidiInputTermination(route.Port, route.Generation, reason);
			QueueDelivery(() => InputTerminated?.Invoke(terminal));
		}
	}

	private void LoseBackend(string reason)
	{
		End(MidiPortDirection.Input, reason);
		End(MidiPortDirection.Output, reason);
		var backend = Interlocked.Exchange(ref _backend, null);
		try { backend?.Dispose(); }
		catch (Exception error) { reason += " Disposal failure: " + error.Message; }
		Publish(State with { Available = false, Authoritative = false, Ports = [], Status = reason });
	}

	private void SetSelection(MidiPortDirection direction, MidiDeviceSelection selection)
		=> Publish(direction == MidiPortDirection.Input
			? State with { Input = selection } : State with { Output = selection });

	private void Publish(MidiDeviceState state)
	{
		Volatile.Write(ref _state, state);
		lock (_dispatchGate)
		{
			if (_statePending) return;
			_statePending = true;
		}
		QueueDelivery(() =>
		{
			lock (_dispatchGate) _statePending = false;
			StateChanged?.Invoke();
		});
	}

	private bool QueueDelivery(Action action, bool message = false)
	{
		bool post;
		lock (_dispatchGate)
		{
			if (message && _pendingMessages >= MaximumPendingMessages) return false;
			if (message) _pendingMessages++;
			_deliveries.Enqueue((action, message));
			post = !_posted;
			_posted = true;
		}
		if (post) _post(Drain);
		return true;
	}

	private void Drain()
	{
		for (int i = 0; i < 128; i++)
		{
			Action action;
			lock (_dispatchGate)
			{
				if (!_deliveries.TryDequeue(out var delivery))
				{
					_posted = false;
					return;
				}
				if (delivery.Message) _pendingMessages--;
				action = delivery.Deliver;
			}
			action();
		}
		_post(Drain);
	}
}
