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
	public void LetterGesturesRequireExactPlatformModifiers(bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		var other = isMacOS ? KeyModifiers.Control : KeyModifiers.Meta;
		foreach (var key in new[] { Key.Z, Key.Y, Key.A, Key.C, Key.X, Key.V, Key.F })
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
	public void FollowAndChordAlphanumericsAdaptButOtherKeysDoNot(bool isMacOS)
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
		foreach (var key in new[] { PhysicalKey.Escape, PhysicalKey.Minus,
			PhysicalKey.Equal, PhysicalKey.NumPadMultiply, PhysicalKey.NumPadDivide })
		{
			Assert.That(PatternChordKeyboard.TryGetCommand(key, KeyModifiers.Control | KeyModifiers.Alt,
				isMacOS, out _), Is.True);
			Assert.That(PatternChordKeyboard.TryGetCommand(key, KeyModifiers.Meta | KeyModifiers.Alt,
				isMacOS, out _), Is.False);
		}
		Assert.That(PatternChordKeyboard.TryGetCommand(PhysicalKey.Equal,
			KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift, isMacOS, out var rotate), Is.True);
		Assert.That(rotate.Kind, Is.EqualTo(PatternChordCommandKind.RotateLastToBeginning));
		Assert.That(PatternChordKeyboard.TryGetCommand(PhysicalKey.Equal,
			KeyModifiers.Meta | KeyModifiers.Alt | KeyModifiers.Shift, isMacOS, out _), Is.False);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void PatternClipboardUsesPrimaryLettersAndLiteralControlDelete(bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		var other = isMacOS ? KeyModifiers.Control : KeyModifiers.Meta;
		foreach (var (key, extra, expected) in new[]
		{
			(Key.C, KeyModifiers.None, PatternRegionClipboardCommand.Copy),
			(Key.X, KeyModifiers.None, PatternRegionClipboardCommand.Cut),
			(Key.V, KeyModifiers.None, PatternRegionClipboardCommand.PasteMerge),
			(Key.V, KeyModifiers.Shift, PatternRegionClipboardCommand.PasteOverwrite)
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
		Assert.That(PatternRegionClipboardKeyboard.TryGetCommand(Key.Delete, KeyModifiers.Control,
			isMacOS, out var clear), Is.True);
		Assert.That(clear, Is.EqualTo(PatternRegionClipboardCommand.Clear));
		Assert.That(PatternRegionClipboardKeyboard.TryGetCommand(Key.Delete, KeyModifiers.Meta,
			isMacOS, out _), Is.False);
	}
}
