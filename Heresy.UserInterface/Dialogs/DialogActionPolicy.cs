using System;
using System.Collections.Generic;
using System.Linq;

namespace Heresy.UserInterface.Dialogs;

internal enum DialogActionRole
{
	Accept,
	Alternate,
	Cancel,
	Discard,
	Apply,
	Help,
	Reset,
}

internal enum DialogActionOrder
{
	Windows,
	Kde,
	MacOS,
	Gnome,
	Fallback,
}

internal enum DialogActionPlatform
{
	Windows,
	MacOS,
	Linux,
	Other,
}

/// <summary>
/// Physical order only. Identities and roles are supplied by the caller;
/// neither the controls nor their keyboard/operation semantics are inspected.
/// </summary>
internal static class DialogActionPolicy
{
	private static readonly DialogActionRole[] WindowsOrder =
	[
		DialogActionRole.Reset, DialogActionRole.Accept, DialogActionRole.Alternate,
		DialogActionRole.Discard, DialogActionRole.Cancel, DialogActionRole.Apply, DialogActionRole.Help,
	];

	private static readonly DialogActionRole[] KdeOrder =
	[
		DialogActionRole.Help, DialogActionRole.Reset, DialogActionRole.Accept,
		DialogActionRole.Alternate, DialogActionRole.Apply, DialogActionRole.Discard, DialogActionRole.Cancel,
	];

	private static readonly DialogActionRole[] MacOrder =
	[
		DialogActionRole.Help, DialogActionRole.Reset, DialogActionRole.Apply,
		DialogActionRole.Discard, DialogActionRole.Alternate, DialogActionRole.Cancel, DialogActionRole.Accept,
	];

	// GNOME HIG puts Cancel first in LTR locales, not merely adjacent
	// to the last affirmative action as on macOS. Keep the remaining
	// roles' relative order consistent with the prior policy.
	private static readonly DialogActionRole[] GnomeOrder =
	[
		DialogActionRole.Cancel, DialogActionRole.Help, DialogActionRole.Reset,
		DialogActionRole.Apply, DialogActionRole.Discard, DialogActionRole.Alternate, DialogActionRole.Accept,
	];

	internal static T[] Order<T>(DialogActionOrder policy, params (T Action, DialogActionRole Role)[] actions)
		where T : notnull
	{
		ArgumentNullException.ThrowIfNull(actions);
		var roles = policy switch
		{
			DialogActionOrder.Windows or DialogActionOrder.Fallback => WindowsOrder,
			DialogActionOrder.Kde => KdeOrder,
			DialogActionOrder.MacOS => MacOrder,
			DialogActionOrder.Gnome => GnomeOrder,
			_ => throw new ArgumentOutOfRangeException(nameof(policy)),
		};

		var identities = new HashSet<T>();
		foreach (var (action, role) in actions)
		{
			ArgumentNullException.ThrowIfNull(action);
			if (!identities.Add(action))
				throw new ArgumentException("Each dialog action must have a unique identity.", nameof(actions));
			if (Array.IndexOf(roles, role) < 0)
				throw new ArgumentOutOfRangeException(nameof(actions), role, "Unknown dialog action role.");
		}

		// LINQ OrderBy is stable, including when several actions have one role.
		return actions.OrderBy(action => Array.IndexOf(roles, action.Role))
			.Select(action => action.Action).ToArray();
	}

	internal static DialogActionOrder Current
		=> FromEnvironment(
			OperatingSystem.IsWindows() ? DialogActionPlatform.Windows :
			OperatingSystem.IsMacOS() ? DialogActionPlatform.MacOS :
			OperatingSystem.IsLinux() ? DialogActionPlatform.Linux : DialogActionPlatform.Other,
			Environment.GetEnvironmentVariable);

	// The production adapter and tests share the same variable lookup path.
	internal static DialogActionOrder FromEnvironment(
		DialogActionPlatform platform, Func<string, string?> getVariable)
	{
		ArgumentNullException.ThrowIfNull(getVariable);
		return platform switch
		{
			DialogActionPlatform.Windows => DialogActionOrder.Windows,
			DialogActionPlatform.MacOS => DialogActionOrder.MacOS,
			DialogActionPlatform.Linux => ResolveLinux(
				getVariable("XDG_CURRENT_DESKTOP"), getVariable("XDG_SESSION_DESKTOP"),
				getVariable("DESKTOP_SESSION"), getVariable("KDE_FULL_SESSION")),
			_ => DialogActionOrder.Fallback,
		};
	}

	internal static DialogActionOrder ResolveLinux(
		string? currentDesktop, string? sessionDesktop, string? desktopSession, string? kdeFullSession)
	{
		string[] tokens = (currentDesktop ?? "").Split(':',
			StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		foreach (string token in tokens)
		{
			if (DesktopOrder(token) is { } order)
				return order;
		}
		if (tokens.Length != 0)
			return DialogActionOrder.Fallback;

		// Older sessions (including startx): prefer explicitly named,
		// recognized session identities over the legacy KDE boolean marker.
		return DesktopOrder(sessionDesktop) ?? DesktopOrder(desktopSession) ??
			(string.Equals(kdeFullSession?.Trim(), "true", StringComparison.OrdinalIgnoreCase)
				? DialogActionOrder.Kde : DialogActionOrder.Fallback);
	}

	private static DialogActionOrder? DesktopOrder(string? identifier)
	{
		string? value = identifier?.Trim();
		if (string.Equals(value, "KDE", StringComparison.OrdinalIgnoreCase) ||
			string.Equals(value, "Plasma", StringComparison.OrdinalIgnoreCase))
			return DialogActionOrder.Kde;
		if (string.Equals(value, "GNOME", StringComparison.OrdinalIgnoreCase))
			return DialogActionOrder.Gnome;
		return null;
	}
}
