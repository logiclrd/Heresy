using System;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Heresy.UserInterface.Keyboard;

/// <summary>Opt-in observation of routed keyboard input. Never changes
/// focus, event handling or bindings. No text-input or document content
/// logging; key identifiers themselves may still reveal typed input.</summary>
public sealed class KeyboardDiagnosticTrace : IDisposable
{
	public static bool IsEnabled { get; } =
		Environment.GetEnvironmentVariable("HERESY_KEYBOARD_TRACE") == "1";

	private readonly IDisposable _down, _up;

	private KeyboardDiagnosticTrace()
	{
		_down = InputElement.KeyDownEvent.AddClassHandler<TopLevel>(
			(root, e) => Write(root, e, "root"), RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
			handledEventsToo: true);
		_up = InputElement.KeyUpEvent.AddClassHandler<TopLevel>(
			(root, e) => Write(root, e, "root"), RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
			handledEventsToo: true);
	}

	public static KeyboardDiagnosticTrace? StartIfEnabled()
	{
		if (!IsEnabled) return null;
		Console.Error.WriteLine($"Keyboard trace enabled: {Environment.OSVersion}, "
			+ $"Avalonia {typeof(InputElement).Assembly.GetName().Version}.");
		return new KeyboardDiagnosticTrace();
	}

	internal static void Write(TopLevel root, KeyEventArgs e, string stage)
	{
		var focused = root.FocusManager.GetFocusedElement();
		Console.Error.WriteLine($"KEY {stage} {e.RoutedEvent?.Name}/{e.Route} "
			+ $"key={e.Key} physical={e.PhysicalKey} modifiers={e.KeyModifiers} handled={e.Handled} "
			+ $"root={root.GetType().Name} source={e.Source?.GetType().Name ?? "(none)"} "
			+ $"focus={focused?.GetType().Name ?? "(none)"}");
	}

	public void Dispose()
	{
		_up.Dispose();
		_down.Dispose();
	}
}
