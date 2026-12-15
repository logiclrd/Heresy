using System;

using AwesomeAssertions;

using Avalonia.Input;

using Heresy.UserInterface;
using Heresy.UserInterface.Keyboard;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FileMenuKeyboardTests
{
	[TestCase(Key.N, FileMenuCommand.New, false)]
	[TestCase(Key.O, FileMenuCommand.Open, false)]
	[TestCase(Key.S, FileMenuCommand.Save, false)]
	[TestCase(Key.Q, FileMenuCommand.Exit, false)]
	[TestCase(Key.N, FileMenuCommand.New, true)]
	[TestCase(Key.O, FileMenuCommand.Open, true)]
	[TestCase(Key.S, FileMenuCommand.Save, true)]
	[TestCase(Key.Q, FileMenuCommand.Exit, true)]
	public void PlatformPrimaryModifierResolvesFileCommands(
		Key key, FileMenuCommand expected, bool isMacOS)
	{
		var primary = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
		ApplicationShortcutKeys.PrimaryModifierForPlatform(isMacOS).Should().Be(primary);
		FileMenuKeyboard.TryGetCommand(key, primary, false, isMacOS, out FileMenuCommand command)
			.Should().BeTrue();
		command.Should().Be(expected);
		FileMenuKeyboard.TryGetCommand(key, primary, true, isMacOS, out _)
			.Should().BeFalse("focused editor handling takes precedence");
	}

	[TestCase(KeyModifiers.None, false)]
	[TestCase(KeyModifiers.Alt, false)]
	[TestCase(KeyModifiers.Meta, false)]
	[TestCase(KeyModifiers.Control | KeyModifiers.Shift, false)]
	[TestCase(KeyModifiers.Control | KeyModifiers.Alt, false)]
	[TestCase(KeyModifiers.None, true)]
	[TestCase(KeyModifiers.Alt, true)]
	[TestCase(KeyModifiers.Control, true)]
	[TestCase(KeyModifiers.Meta | KeyModifiers.Shift, true)]
	[TestCase(KeyModifiers.Meta | KeyModifiers.Control, true)]
	public void OtherModifiersDoNotTriggerFileAccelerators(KeyModifiers modifiers, bool isMacOS)
	{
		FileMenuKeyboard.TryGetCommand(Key.N, modifiers, false, isMacOS, out _)
			.Should().BeFalse();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void UnassignedPrimaryCombinationIsNotAFileCommand(bool isMacOS)
	{
		FileMenuKeyboard.TryGetCommand(Key.X,
			ApplicationShortcutKeys.PrimaryModifierForPlatform(isMacOS), false, isMacOS, out _)
			.Should().BeFalse();
	}

	[TestCase(Key.N)]
	[TestCase(Key.O)]
	[TestCase(Key.S)]
	[TestCase(Key.Q)]
	public void MenuGestureAndDispatcherUseSamePlatformModifier(Key key)
	{
		var gesture = ApplicationShortcutKeys.Gesture(key);
		var expected = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
		gesture.Key.Should().Be(key);
		gesture.KeyModifiers.Should().Be(expected);
		FileMenuKeyboard.TryGetCommand(gesture.Key, gesture.KeyModifiers, false, out _)
			.Should().BeTrue();
	}
}
