using System;
using System.Runtime.InteropServices;

using AwesomeAssertions;

using Heresy.UserInterface.Keyboard;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

/// <summary>
/// An ABI regression test, independent of an X11 display. Offsets follow
/// the public X11/extensions/XKBstr.h XkbStateRec layout, NOT the older
/// simplified field listing in some XKB extension documentation.
/// </summary>
[TestFixture]
public sealed class PlatformCapsLockQueryTests
{
    [Test]
    public void XkbStateRecMatchesNativeHeaderFieldOffsetsAndSize()
    {
        Type state = typeof(PlatformCapsLockQuery.XkbState);
        state.Should().NotBeNull();

        Offset(state, nameof(PlatformCapsLockQuery.XkbState.Group)).Should().Be(0);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.LockedGroup)).Should().Be(1);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.BaseGroup)).Should().Be(2);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.LatchedGroup)).Should().Be(4);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.Mods)).Should().Be(6);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.BaseMods)).Should().Be(7);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.LatchedMods)).Should().Be(8);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.LockedMods)).Should().Be(9);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.CompatState)).Should().Be(10);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.GrabMods)).Should().Be(11);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.CompatGrabMods)).Should().Be(12);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.LookupMods)).Should().Be(13);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.CompatLookupMods)).Should().Be(14);
        Offset(state, nameof(PlatformCapsLockQuery.XkbState.PointerButtons)).Should().Be(16);
        Marshal.SizeOf(state).Should().Be(18);
    }

    [Test]
    public void XkbPhysicalModifierAndLockedModifierReadDifferentBytes()
    {
        Type state = typeof(PlatformCapsLockQuery.XkbState);

        // Native XKB: base_mods is at offset 7 (physically depressed),
        // whereas locked_mods is at offset 9 (persistent toggle state).
        byte[] nativeBytes = new byte[Marshal.SizeOf(state)];
        GCHandle handle = GCHandle.Alloc(nativeBytes, GCHandleType.Pinned);
        try
        {
            nativeBytes[7] = 0x02; // LockMask physically down, not locked
            nativeBytes[9] = 0;
            var physicallyHeld = Marshal.PtrToStructure<PlatformCapsLockQuery.XkbState>(
                handle.AddrOfPinnedObject());
            physicallyHeld.BaseMods.Should().Be(0x02);
            physicallyHeld.LockedMods.Should().Be(0);

            nativeBytes[7] = 0;    // Key released
            nativeBytes[9] = 0x02; // LockMask remains locked
            var latchedOn = Marshal.PtrToStructure<PlatformCapsLockQuery.XkbState>(
                handle.AddrOfPinnedObject());
            latchedOn.BaseMods.Should().Be(0);
            latchedOn.LockedMods.Should().Be(0x02);
        }
        finally
        {
            handle.Free();
        }
    }

    private static int Offset(Type native, string field)
        => Marshal.OffsetOf(native, field).ToInt32();
}
