using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;

using AwesomeAssertions;

using Heresy.UserInterface.Keyboard;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PianoPreviewCapsLockModeTests
{
    private sealed class Query : ICapsLockQuery
    {
        public bool? Value { get; set; }
        public bool? IsCapsLockOn() => Value;
    }

    [Test]
    public void UnknownNativeStateStartsInHoldAndEachActualPressChangesLocalMode()
    {
        Query query = new() { Value = null };
        PianoPreviewCapsLockMode mode = new(query);
        mode.IsNativeStateAvailable.Should().BeFalse();
        mode.IsLatch.Should().BeFalse();

        mode.OnCapsLockPressed();
        mode.IsLatch.Should().BeTrue();
        mode.Refresh(); // focus leaves and returns without an OS query
        mode.IsLatch.Should().BeTrue();

        mode.OnCapsLockPressed();
        mode.IsLatch.Should().BeFalse();
    }

    [Test]
    public void KnownNativeStateIsAuthoritativeButUnknownNeverResetsMode()
    {
        Query query = new() { Value = true };
        PianoPreviewCapsLockMode mode = new(query);
        mode.IsNativeStateAvailable.Should().BeTrue();
        mode.IsLatch.Should().BeTrue();

        // An OS query is authoritative, even if a Caps Lock event is
        // already dispatched but the platform reports no state transition.
        mode.OnCapsLockPressed();
        mode.IsLatch.Should().BeTrue();
        query.Value = null;
        mode.Refresh();
        mode.IsNativeStateAvailable.Should().BeFalse();
        mode.IsLatch.Should().BeTrue();

        mode.OnCapsLockPressed();
        mode.IsLatch.Should().BeFalse();

        // Return to a working native query when the window is reactivated.
        query.Value = true;
        mode.Refresh();
        mode.IsNativeStateAvailable.Should().BeTrue();
        mode.IsLatch.Should().BeTrue();
        query.Value = false;
        mode.Refresh();
        mode.IsLatch.Should().BeFalse();
    }

    [Test]
    public void XephyrStyleReleaseKeydownPairIsNotASecondToggle()
    {
        PianoPreviewCapsLockMode mode = new(new Query());
        HeldPhysicalKeyRepeatState repeats = new();
        if (repeats.KeyDown(PhysicalKey.CapsLock))
            mode.OnCapsLockPressed();
        mode.IsLatch.Should().BeTrue();

        for (long time = 10; time <= 210; time += 20)
        {
            repeats.KeyUp(PhysicalKey.CapsLock, time).Should().BeTrue();
            repeats.CollectReleased(time + 1).Should().BeEmpty();
            if (repeats.KeyDown(PhysicalKey.CapsLock))
                mode.OnCapsLockPressed();
        }
        mode.IsLatch.Should().BeTrue();

        repeats.KeyUp(PhysicalKey.CapsLock, 300).Should().BeTrue();
        repeats.CollectReleased(339).Should().BeEmpty();
        repeats.CollectReleased(340).Should().Equal(PhysicalKey.CapsLock);
        if (repeats.KeyDown(PhysicalKey.CapsLock))
            mode.OnCapsLockPressed();
        mode.IsLatch.Should().BeFalse();
    }

    [AvaloniaTest]
    public void CapsLockAnywhereInOwningWindowUpdatesPreviewAndDoesNotConsumeEvent()
    {
        Query unavailable = new();
        List<PianoPreviewEvent> events = [];
        PianoTestControl test = new(
            evt =>
            {
                events.Add(evt);
                return Task.CompletedTask;
            },
            () => false,
            () => Task.CompletedTask,
            unavailable);
        TextBox otherField = new() { Text = "another focused input" };
        StackPanel stack = new();
        stack.Children.Add(test);
        stack.Children.Add(otherField);
        Window window = new() { Content = stack };
        try
        {
            window.Show();
            Border testArea = test._testArea;
            TextBlock modeLabel = test._mode;

            modeLabel.Text.Should().Be("Mode: Hold (locally tracked)");
            otherField.Focus();

            KeyEventArgs first = KeyEvent(InputElement.KeyDownEvent,
                PhysicalKey.CapsLock, Key.CapsLock);
            otherField.RaiseEvent(first);
            first.Handled.Should().BeFalse("Caps Lock is observed, not captured");
            modeLabel.Text.Should().Be("Mode: Latch (locally tracked)");

            // A Xephyr release/down repeat pair crosses a focus change.
            otherField.RaiseEvent(KeyEvent(InputElement.KeyUpEvent,
                PhysicalKey.CapsLock, Key.CapsLock));
            testArea.Focus();
            testArea.RaiseEvent(KeyEvent(InputElement.KeyDownEvent,
                PhysicalKey.CapsLock, Key.CapsLock));
            modeLabel.Text.Should().Be("Mode: Latch (locally tracked)",
                "the repeat filter is not reset by Test focus changes");

            // The mode observed in another input must be used by Test.
            testArea.RaiseEvent(KeyEvent(InputElement.KeyDownEvent,
                PhysicalKey.Z, Key.Z));
            events.Should().ContainSingle()
                .Which.Should().BeOfType<PianoPreviewNoteOn>()
                .Which.SuppressNeighbours.Should().BeTrue();

            otherField.Focus();
            modeLabel.Text.Should().Be("Mode: Latch (locally tracked)");

            // An event previously marked handled is still observed.
            // Clear only Caps Lock repeat state to simulate a newly
            // confirmed physical press, not a focus change.
            test.ClearCapsLockRepeatStateForTesting();
            KeyEventArgs handled = KeyEvent(InputElement.KeyDownEvent,
                PhysicalKey.CapsLock, Key.CapsLock);
            handled.Handled = true;
            otherField.RaiseEvent(handled);
            modeLabel.Text.Should().Be("Mode: Hold (locally tracked)");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void NativeCapsLockOffStateArrivingAfterKeyDownUpdatesOnWindowKeyUp()
    {
        Query native = new() { Value = true };
        List<PianoPreviewEvent> events = [];
        PianoTestControl test = new(
            evt =>
            {
                events.Add(evt);
                return Task.CompletedTask;
            },
            () => false,
            () => Task.CompletedTask,
            native);
        TextBox otherField = new() { Text = "Not Test" };
        StackPanel stack = new();
        stack.Children.Add(test);
        stack.Children.Add(otherField);
        Window window = new() { Content = stack };
        try
        {
            window.Show();
            TextBlock modeLabel = test._mode;
            Border testArea = test._testArea;
            modeLabel.Text.Should().Be("Mode: Latch");

            // An X11 backend may deliver the keydown while the independent
            // XKB state query still reports the old locked state.
            otherField.Focus();
            otherField.RaiseEvent(KeyEvent(InputElement.KeyDownEvent,
                PhysicalKey.CapsLock, Key.CapsLock));
            modeLabel.Text.Should().Be("Mode: Latch");

            native.Value = false; // The native state catches up on release.
            otherField.RaiseEvent(KeyEvent(InputElement.KeyUpEvent,
                PhysicalKey.CapsLock, Key.CapsLock));
            modeLabel.Text.Should().Be("Mode: Hold",
                "key release must refresh without another piano key");

            testArea.Focus();
            testArea.RaiseEvent(KeyEvent(InputElement.KeyDownEvent,
                PhysicalKey.Z, Key.Z));
            events.Should().ContainSingle()
                .Which.Should().BeOfType<PianoPreviewNoteOn>()
                .Which.SuppressNeighbours.Should().BeFalse();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AdditionalListFocusUsesSamePianoWithoutCapturingNavigation()
    {
        Query native = new() { Value = false };
        List<PianoPreviewEvent> events = [];
        ListBoxItem first = new() { Content = "First" };
        ListBoxItem second = new() { Content = "Second" };
        ListBox list = new() { ItemsSource = new[] { first, second } };
        PianoTestControl test = new(evt =>
        {
            events.Add(evt);
            return Task.CompletedTask;
        }, () => false, () => Task.CompletedTask, native, additionalAuditionTarget: list);
        TextBox otherField = new();
        StackPanel stack = new();
        stack.Children.Add(list);
        stack.Children.Add(test);
        stack.Children.Add(otherField);
        Window window = new() { Content = stack };
        try
        {
            window.Show();
            list.SelectedIndex = 0;
            first.Focus();
            list.IsKeyboardFocusWithin.Should().BeTrue();

            KeyEventArgs note = KeyEvent(InputElement.KeyDownEvent, PhysicalKey.Z, Key.Z);
            first.RaiseEvent(note);
            note.Handled.Should().BeTrue();
            list.SelectedIndex.Should().Be(0);
            PianoPreviewNoteOn started = events.Should().ContainSingle()
                .Which.Should().BeOfType<PianoPreviewNoteOn>().Subject;
            started.SuppressNeighbours.Should().BeFalse();

            first.RaiseEvent(KeyEvent(InputElement.KeyDownEvent, PhysicalKey.ArrowDown, Key.Down));
            list.SelectedIndex.Should().Be(1, "arrow keys still navigate the options");
            events.Should().ContainSingle("moving within the alternate surface is not a focus loss");

            // Hold: leaving the list releases notes, including those started
            // by a focused ListBoxItem rather than the ListBox itself.
            otherField.Focus();
            events.Should().Equal(started, new PianoPreviewNoteOff(started.PressId));
            events.Clear();

            second.Focus();
            test.IsEnabled = false;
            KeyEventArgs busy = KeyEvent(InputElement.KeyDownEvent, PhysicalKey.X, Key.X);
            second.RaiseEvent(busy);
            busy.Handled.Should().BeTrue();
            test.IsEnabled = true;
            second.RaiseEvent(KeyEvent(InputElement.KeyDownEvent, PhysicalKey.X, Key.X));
            events.Should().BeEmpty("a held press from conversion must not start when ready");
            second.RaiseEvent(KeyEvent(InputElement.KeyUpEvent, PhysicalKey.X, Key.X));
            await Task.Delay(HeldPhysicalKeyRepeatState.ReleaseGraceMilliseconds + 60);
            second.RaiseEvent(KeyEvent(InputElement.KeyDownEvent, PhysicalKey.X, Key.X));
            events.Should().ContainSingle().Which.Should().BeOfType<PianoPreviewNoteOn>();

            otherField.Focus();
            events.Clear();
            native.Value = true;
            second.Focus();
            second.RaiseEvent(KeyEvent(InputElement.KeyDownEvent, PhysicalKey.C, Key.C));
            events.Should().ContainSingle().Which.Should().BeOfType<PianoPreviewNoteOn>()
                .Which.SuppressNeighbours.Should().BeTrue();
            otherField.Focus();
            events.Should().ContainSingle("Latch does not release on focus loss");
            second.Focus();
            second.RaiseEvent(KeyEvent(InputElement.KeyDownEvent, PhysicalKey.F8, Key.F8));
            events.Last().Should().BeOfType<PianoPreviewStopAll>();
        }
        finally
        {
            window.Close();
        }
    }

    private static KeyEventArgs KeyEvent(
        RoutedEvent routedEvent, PhysicalKey physical, Key logical)
        => new()
        {
            RoutedEvent = routedEvent,
            PhysicalKey = physical,
            Key = logical,
            KeyModifiers = KeyModifiers.None,
        };

}
