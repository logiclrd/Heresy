using Avalonia.Input;

using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.PatternEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ApplicationShortcutPolicyTests
{
	[TestCase(false)]
	[TestCase(true)]
	public void GesturesRequireExactPlatformModifiers(bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		var other = isMacOS ? KeyModifiers.Control : KeyModifiers.Meta;
		foreach (var key in new[] { Key.Z, Key.Y, Key.A, Key.C, Key.X, Key.V, Key.F, Key.Enter, Key.Delete, Key.Home, Key.Up })
		foreach (var additional in new[] { KeyModifiers.None, KeyModifiers.Shift, KeyModifiers.Alt })
		{
			Assert.That(ApplicationShortcutKeys.Matches(new KeyEventArgs
				{ Key = key, KeyModifiers = primary | additional }, key, additional, isMacOS), Is.True);
			Assert.That(ApplicationShortcutKeys.Matches(new KeyEventArgs
				{ Key = key, KeyModifiers = other | additional }, key, additional, isMacOS), Is.False);
			Assert.That(ApplicationShortcutKeys.Matches(new KeyEventArgs
				{ Key = key, KeyModifiers = primary | other | additional }, key, additional, isMacOS), Is.False);
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FollowAndAllChordCommandsUsePrimaryModifier(bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		var other = isMacOS ? KeyModifiers.Control : KeyModifiers.Meta;
		Assert.That(PatternPlaybackFollowKeyboard.IsToggle(PhysicalKey.F, primary, isMacOS), Is.True);
		Assert.That(PatternPlaybackFollowKeyboard.IsToggle(PhysicalKey.F, other, isMacOS), Is.False);
		foreach (var key in new[] { PhysicalKey.Z, PhysicalKey.X, PhysicalKey.C,
			PhysicalKey.V, PhysicalKey.B, PhysicalKey.N, PhysicalKey.M })
		{
			Assert.That(PatternChordKeyboard.TryGetCommand(key, primary | KeyModifiers.Alt,
				isMacOS, out var command), Is.True);
			Assert.That(command.Kind, Is.EqualTo(PatternChordCommandKind.Select));
			Assert.That(PatternChordKeyboard.TryGetCommand(key, other | KeyModifiers.Alt,
				isMacOS, out _), Is.False);
		}
		foreach (var (key, index) in new[] {
			(PhysicalKey.Digit1, 0), (PhysicalKey.Digit2, 1), (PhysicalKey.Digit3, 2),
			(PhysicalKey.Digit4, 3), (PhysicalKey.Digit5, 4), (PhysicalKey.Digit6, 5),
			(PhysicalKey.Digit7, 6), (PhysicalKey.Digit8, 7), (PhysicalKey.Digit9, 8) })
		{
			Assert.That(PatternChordKeyboard.TryGetCommand(key, primary | KeyModifiers.Alt,
				isMacOS, out var command), Is.True);
			Assert.That(command.Kind, Is.EqualTo(PatternChordCommandKind.ToggleTone));
			Assert.That(command.ToneIndex, Is.EqualTo(index));
			Assert.That(PatternChordKeyboard.TryGetCommand(key, other | KeyModifiers.Alt,
				isMacOS, out _), Is.False);
			Assert.That(PatternChordKeyboard.TryGetCommand(key, primary | other | KeyModifiers.Alt,
				isMacOS, out _), Is.False);
			Assert.That(PatternChordKeyboard.TryGetCommand(key, primary | KeyModifiers.Alt | KeyModifiers.Shift,
				isMacOS, out _), Is.False);
		}
		foreach (var (key, extra, expected) in new[]
		{
			(PhysicalKey.Digit0, KeyModifiers.None, PatternChordCommandKind.Exit),
			(PhysicalKey.Minus, KeyModifiers.None, PatternChordCommandKind.RotateFirstToEnd),
			(PhysicalKey.Equal, KeyModifiers.Shift, PatternChordCommandKind.RotateLastToBeginning),
			(PhysicalKey.Equal, KeyModifiers.None, PatternChordCommandKind.EnableAll),
			(PhysicalKey.NumPadMultiply, KeyModifiers.None, PatternChordCommandKind.AddTone),
			(PhysicalKey.NumPadDivide, KeyModifiers.None, PatternChordCommandKind.RemoveTone),
		})
		{
			Assert.That(PatternChordKeyboard.TryGetCommand(key, primary | KeyModifiers.Alt | extra,
				isMacOS, out var command), Is.True);
			Assert.That(command.Kind, Is.EqualTo(expected));
			Assert.That(PatternChordKeyboard.TryGetCommand(key, other | KeyModifiers.Alt | extra,
				isMacOS, out _), Is.False);
			Assert.That(PatternChordKeyboard.TryGetCommand(key, primary | other | KeyModifiers.Alt | extra,
				isMacOS, out _), Is.False);
		}
		foreach (var modifier in new[] { primary, other, primary | other })
			Assert.That(PatternChordKeyboard.TryGetCommand(PhysicalKey.Escape, modifier | KeyModifiers.Alt,
				isMacOS, out _), Is.False);
		Assert.That(PatternChordKeyboard.TryGetCommand(PhysicalKey.Digit0, KeyModifiers.Alt,
			isMacOS, out _), Is.False);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PatternNavigationRequiresExactPrimaryModifier(bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		var other = isMacOS ? KeyModifiers.Control : KeyModifiers.Meta;
		foreach (var key in new[] { Key.Home, Key.End })
		{
			Assert.That(PatternCornerNavigationKeyboard.TryGetTopLeft(key, primary, isMacOS, out var topLeft), Is.True);
			Assert.That(topLeft, Is.EqualTo(key == Key.Home));
			foreach (var rejected in new[] { other, primary | other, primary | KeyModifiers.Shift, primary | KeyModifiers.Alt })
				Assert.That(PatternCornerNavigationKeyboard.TryGetTopLeft(key, rejected, isMacOS, out _), Is.False);
		}
		foreach (var key in new[] { Key.PageUp, Key.PageDown })
		{
			Assert.That(PatternRowBoundaryNavigationKeyboard.TryGetFirst(key, primary, isMacOS, out var first), Is.True);
			Assert.That(first, Is.EqualTo(key == Key.PageUp));
			foreach (var rejected in new[] { other, primary | other, primary | KeyModifiers.Shift, primary | KeyModifiers.Alt })
				Assert.That(PatternRowBoundaryNavigationKeyboard.TryGetFirst(key, rejected, isMacOS, out _), Is.False);
		}
		foreach (var key in new[] { Key.Up, Key.Down })
		{
			Assert.That(PatternSourceNavigationKeyboard.TryGetDelta(key, primary, isMacOS, out var delta), Is.True);
			Assert.That(delta, Is.EqualTo(key == Key.Up ? -1 : 1));
			foreach (var rejected in new[] { other, primary | other, primary | KeyModifiers.Shift, primary | KeyModifiers.Alt })
				Assert.That(PatternSourceNavigationKeyboard.TryGetDelta(key, rejected, isMacOS, out _), Is.False);
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PrimaryModifierKeyIdentityMatchesPlatform(bool isMacOS)
	{
		Assert.That(ApplicationShortcutKeys.IsPrimaryModifierKey(Key.LWin, isMacOS), Is.EqualTo(isMacOS));
		Assert.That(ApplicationShortcutKeys.IsPrimaryModifierKey(Key.RWin, isMacOS), Is.EqualTo(isMacOS));
		Assert.That(ApplicationShortcutKeys.IsPrimaryModifierKey(Key.LeftCtrl, isMacOS), Is.EqualTo(!isMacOS));
		Assert.That(ApplicationShortcutKeys.IsPrimaryModifierKey(Key.RightCtrl, isMacOS), Is.EqualTo(!isMacOS));
		Assert.That(ApplicationShortcutKeys.IsPrimaryModifierKey(Key.LeftShift, isMacOS), Is.False);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PatternClipboardUsesPrimaryModifier(bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		var other = isMacOS ? KeyModifiers.Control : KeyModifiers.Meta;
		foreach (var (key, extra, expected) in new[]
		{
			(Key.C, KeyModifiers.None, PatternRegionClipboardCommand.Copy),
			(Key.X, KeyModifiers.None, PatternRegionClipboardCommand.Cut),
			(Key.V, KeyModifiers.None, PatternRegionClipboardCommand.PasteMerge),
			(Key.V, KeyModifiers.Shift, PatternRegionClipboardCommand.PasteOverwrite),
			(Key.Delete, KeyModifiers.None, PatternRegionClipboardCommand.Clear)
		})
		{
			Assert.That(PatternRegionClipboardKeyboard.TryGetCommand(key, primary | extra,
				isMacOS, out var actual), Is.True);
			Assert.That(actual, Is.EqualTo(expected));
			Assert.That(PatternRegionClipboardKeyboard.TryGetCommand(key, other | extra,
				isMacOS, out _), Is.False);
			Assert.That(PatternRegionClipboardKeyboard.TryGetCommand(key, primary | other | extra,
				isMacOS, out _), Is.False);
		}
	}
}
