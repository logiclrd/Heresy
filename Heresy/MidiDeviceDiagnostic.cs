using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Heresy.UserInterface.Midi;

namespace Heresy;

/// <summary>Explicit, display-independent diagnostic of the same service
/// used by the desktop host. Synchronous Main pumps the OS main thread,
/// including CoreFoundation on macOS, while console I/O runs separately.</summary>
internal sealed class MidiDeviceDiagnostic
{
	private readonly ConcurrentQueue<Action> _queue = new();
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
	[DllImport("/usr/lib/libSystem.B.dylib")]
	private static extern int pthread_main_np();
	[DllImport(CoreFoundation)]
	private static extern int CFRunLoopRunInMode(nint mode, double seconds, byte returnAfterSourceHandled);

	internal static int Run(string[] args)
	{
		var host = new MidiDeviceDiagnostic();
		return host.RunMain(args);
	}

	private int RunMain(string[] args)
	{
		bool mac = OperatingSystem.IsMacOS();
		if (mac && pthread_main_np() == 0)
			throw new InvalidOperationException("MIDI diagnostics require the actual OS main thread.");
		nint cf = mac ? NativeLibrary.Load(CoreFoundation) : 0;
		var mode = mac ? Marshal.ReadIntPtr(NativeLibrary.GetExport(cf, "kCFRunLoopDefaultMode")) : 0;
		try
		{
			var midi = MidiDeviceService.Start(_queue.Enqueue);
			using var cancellation = new CancellationTokenSource();
			ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
			Console.CancelKeyPress += cancel;
			var work = Task.Run(async () =>
			{
				try { return await Execute(midi, args, cancellation.Token); }
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 0; }
				finally { await midi.StopAsync(); }
			});
			try
			{
				while (!work.IsCompleted)
				{
					while (_queue.TryDequeue(out var action)) action();
					if (mac) _ = CFRunLoopRunInMode(mode, 0.01, 0);
					Thread.Sleep(2);
				}
				return work.GetAwaiter().GetResult();
			}
			finally { Console.CancelKeyPress -= cancel; }
		}
		finally { if (mac) NativeLibrary.Free(cf); }
	}

	private static async Task<int> Execute(MidiDeviceService midi, string[] args, CancellationToken stop)
	{
		string command = args.FirstOrDefault() ?? "list";
		int duration = 30, channel = 0, program = 0;
		bool valid = command switch
		{
			"list" => args.Length <= 1,
			"watch" or "listen" => args.Length == 2 && int.TryParse(args[1], out duration)
				&& duration is >= 1 and <= 3600,
			"send" => args.Length == 3 && int.TryParse(args[1], out channel)
				&& int.TryParse(args[2], out program) && (uint)channel <= 15 && (uint)program <= 127,
			_ => false,
		};
		if (!valid)
		{
			Console.Error.WriteLine("--midi-diagnostic list | watch SECONDS | listen SECONDS | send CHANNEL PROGRAM (zero-based)");
			return 2;
		}

		await midi.Started;
		Console.WriteLine($"OS={RuntimeInformation.OSDescription}; arch={RuntimeInformation.ProcessArchitecture}; Stopwatch.Frequency={Stopwatch.Frequency}");
		PrintState(midi.State);
		if (!midi.State.Available || !midi.State.Authoritative) return 3;
		if (command == "list") return 0;

		midi.StateChanged += () => PrintState(midi.State);
		midi.InputConnected += selected => Console.WriteLine($"CONNECTED input id={selected.Port?.Id} generation={selected.Generation}");
		midi.InputTerminated += terminal => Console.WriteLine($"TERMINAL input id={terminal.Port.Id} generation={terminal.Generation} reason={terminal.Reason}");
		midi.MessageReceived += message => Console.WriteLine($"RECEIVE id={message.Port.Id} group={message.Port.Group} generation={message.Generation} sequence={message.Sequence} ticks={message.Timestamp} channel={message.Channel} kind={message.Kind} value={message.Value} velocity={message.Velocity}");
		if (command == "watch")
		{
			await Task.Delay(TimeSpan.FromSeconds(duration), stop);
			return 0;
		}

		// The user chooses from this very invocation's current snapshot.
		// A stale index or changed observation is not resolved by display name.
		var requestedDirection = command == "listen" ? MidiPortDirection.Input : MidiPortDirection.Output;
		var ports = midi.State.Ports.Where(p => p.Direction == requestedDirection).ToArray();
		if (ports.Length == 0) { Console.WriteLine("No eligible ports."); return 3; }
		foreach (var port in ports) Console.WriteLine($"  {port.Id}: {port}");
		Console.Write($"Select explicit {requestedDirection} ID (empty cancels): ");
		string? choice = await Console.In.ReadLineAsync(stop);
		if (string.IsNullOrWhiteSpace(choice)) return 0;
		if (!long.TryParse(choice, out long id) || Array.Find(ports, p => p.Id == id) is not { } selected)
			return 2;
		if (command == "listen")
		{
			await midi.SelectInputAsync(selected);
			if (!midi.State.Input.IsConnected) { PrintState(midi.State); return 3; }
			try
			{
				var deadline = Stopwatch.GetTimestamp() + duration * Stopwatch.Frequency;
				while (Stopwatch.GetTimestamp() < deadline && midi.State.Input.IsConnected)
					await Task.Delay(20, stop);
				return midi.State.Input.IsConnected ? 0 : 3;
			}
			finally { await midi.SelectInputAsync(null); }
		}
		await midi.SelectOutputAsync(selected);
		if (midi.State.Output.Generation is not ulong generation) { PrintState(midi.State); return 3; }
		string? error = await midi.SendProgramChangeAsync(generation, channel, program);
		Console.WriteLine(error is null
			? $"SEND id={selected.Id} generation={generation}: {0xc0 | channel:X2} {program:X2} accepted (not delivery confirmation)"
			: $"SEND failed: {error}");
		await midi.SelectOutputAsync(null);
		return error is null ? 0 : 3;
	}

	private static void PrintState(MidiDeviceState state)
	{
		Console.WriteLine($"MIDI available={state.Available}; authoritative={state.Authoritative}; {state.Status}");
		foreach (var port in state.Ports) Console.WriteLine($"  {port.Direction}: {port}");
		Console.WriteLine($"Input: {state.Input.Status}; output: {state.Output.Status}");
	}
}
