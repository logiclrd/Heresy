using System;
using System.Collections.Generic;

using Heresy.UserInterface.Dialogs;

using NUnit.Framework;

using Role = Heresy.UserInterface.Dialogs.DialogActionRole;
using Order = Heresy.UserInterface.Dialogs.DialogActionOrder;
using Platform = Heresy.UserInterface.Dialogs.DialogActionPlatform;

namespace Heresy.Tests.UserInterface;

[TestFixture]
internal sealed class DialogActionPolicyTests
{
	[TestCase(Order.Windows, "RAODCPH", "AC", "AC", "ADC", "ACP", "AOC")]
	[TestCase(Order.Kde, "HRAOPDC", "AC", "AC", "ADC", "APC", "AOC")]
	[TestCase(Order.MacOS, "HRPDOCA", "CA", "CA", "DCA", "PCA", "OCA")]
	[TestCase(Order.Gnome, "CHRPDOA", "CA", "CA", "CDA", "CPA", "COA")]
	[TestCase(Order.Fallback, "RAODCPH", "AC", "AC", "ADC", "ACP", "AOC")]
	public void RoleMatrix(Order policy, string full, string okCancel, string yesNo,
		string yesNoCancel, string apply, string alternate)
	{
		void Check(string expected, params (char, Role)[] actions)
			=> Assert.That(DialogActionPolicy.Order(policy, actions), Is.EqualTo(expected.ToCharArray()));

		Check(full, ('C', Role.Cancel), ('H', Role.Help), ('O', Role.Alternate),
			('P', Role.Apply), ('D', Role.Discard), ('A', Role.Accept), ('R', Role.Reset));
		Check(okCancel, ('C', Role.Cancel), ('A', Role.Accept));
		Check(yesNo, ('A', Role.Accept), ('C', Role.Cancel)); // Yes / No (No cancels)
		Check(yesNoCancel, ('D', Role.Discard), ('C', Role.Cancel), ('A', Role.Accept));
		Check(apply, ('P', Role.Apply), ('C', Role.Cancel), ('A', Role.Accept));
		Check(alternate, ('O', Role.Alternate), ('A', Role.Accept), ('C', Role.Cancel));
		Check("H", ('H', Role.Help));
		Check("");
	}

	[TestCase(Order.Windows, "first,second,third,cancel")]
	[TestCase(Order.Kde, "first,second,third,cancel")]
	[TestCase(Order.MacOS, "cancel,first,second,third")]
	[TestCase(Order.Gnome, "cancel,first,second,third")]
	[TestCase(Order.Fallback, "first,second,third,cancel")]
	public void SameRoleActionsRetainDeclarationOrder(Order policy, string expected)
	{
		Assert.That(DialogActionPolicy.Order(policy, ("first", Role.Accept), ("cancel", Role.Cancel),
			("second", Role.Accept), ("third", Role.Accept)), Is.EqualTo(expected.Split(',')));
	}

	[Test]
	public void InvalidOrDuplicateActionDeclarationsFailRatherThanLosingActions()
	{
		Assert.Throws<ArgumentException>(() =>
			DialogActionPolicy.Order(Order.Windows, ("same", Role.Accept), ("same", Role.Cancel)));
		Assert.Throws<ArgumentOutOfRangeException>(() =>
			DialogActionPolicy.Order(Order.Windows, ("a", (Role)99)));
		Assert.Throws<ArgumentOutOfRangeException>(() =>
			DialogActionPolicy.Order((Order)99, ("a", Role.Accept)));
	}

	[TestCase(Platform.Windows, Order.Windows)]
	[TestCase(Platform.MacOS, Order.MacOS)]
	[TestCase(Platform.Other, Order.Fallback)]
	public void NonLinuxDoesNotConsultDesktopEnvironment(Platform platform, Order expected)
		=> Assert.That(DialogActionPolicy.FromEnvironment(platform,
			_ => throw new AssertionException("Unexpected desktop environment lookup")), Is.EqualTo(expected));

	[TestCase("KDE", null, null, null, Order.Kde)]
	[TestCase("Plasma", null, null, null, Order.Kde)]
	[TestCase("GNOME", null, null, null, Order.Gnome)]
	[TestCase("ubuntu:GNOME", null, null, null, Order.Gnome)]
	[TestCase("GNOME-Classic:GNOME", null, null, null, Order.Gnome)]
	[TestCase(" : gNoMe : unknown : ", "KDE", "KDE", "true", Order.Gnome)]
	[TestCase("unknown:GNOME:KDE", null, null, null, Order.Gnome)]
	[TestCase("KDE:GNOME", null, null, null, Order.Kde)]
	[TestCase("GNOME:KDE", null, null, null, Order.Gnome)]
	[TestCase(" KDE : unknown ", null, null, null, Order.Kde)]
	[TestCase("KDEish:MyGNOME:PlasmaWayland", "KDE", "Plasma", "true", Order.Fallback)]
	[TestCase("XFCE", "KDE", "GNOME", "true", Order.Fallback)]
	[TestCase("X11:Wayland:kwin:ubuntu", null, null, null, Order.Fallback)]
	[TestCase(null, null, null, null, Order.Fallback)]
	[TestCase("", "", "", "", Order.Fallback)]
	[TestCase(" \t: : ", null, null, " TRUE ", Order.Kde)]
	[TestCase(" ", " KDE ", "GNOME", "false", Order.Kde)]
	[TestCase(null, "Plasma", null, null, Order.Kde)]
	[TestCase(null, "GNOME", "KDE", "true", Order.Gnome)]
	[TestCase("::", null, "pLaSmA", null, Order.Kde)]
	[TestCase(null, null, "KDE", null, Order.Kde)]
	[TestCase(null, null, "gnome", "true", Order.Gnome)]
	[TestCase(null, "unknown", "GNOME", "true", Order.Gnome)]
	[TestCase(null, null, null, "true", Order.Kde)]
	[TestCase(null, null, null, "false", Order.Fallback)]
	[TestCase(null, null, null, "0", Order.Fallback)]
	[TestCase(null, null, null, "1", Order.Fallback)]
	[TestCase(null, null, null, "true-ish", Order.Fallback)]
	[TestCase(null, "KDE:GNOME", "KDE-plasma", "yes", Order.Fallback)]
	[TestCase(null, "gnome-ish", "/usr/share/xsessions/plasma.desktop", "false", Order.Fallback)]
	public void LinuxResolutionUsesExactTokensAndDocumentedPrecedence(
		string? primary, string? session, string? desktop, string? full, Order expected)
	{
		Assert.That(DialogActionPolicy.ResolveLinux(primary, session, desktop, full), Is.EqualTo(expected));
		Dictionary<string, string?> environment = new()
		{
			["XDG_CURRENT_DESKTOP"] = primary,
			["XDG_SESSION_DESKTOP"] = session,
			["DESKTOP_SESSION"] = desktop,
			["KDE_FULL_SESSION"] = full,
		};
		Assert.That(DialogActionPolicy.FromEnvironment(Platform.Linux, name => environment[name]),
			Is.EqualTo(expected), "production lookup adapter");
	}
}
