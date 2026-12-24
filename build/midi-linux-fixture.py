#!/usr/bin/env python3
"""Interactive independent ALSA fixture for M2-T7.

Use DQD.MIDI release-1.0.0's tests/linux/peer.cpp shared library, not the
production backend. Only explicitly typed messages are sent to subscribers
of this fixture's owned source. No external device is selected here.
"""
import ctypes as C
import pathlib
import sys

lib = C.CDLL(str(pathlib.Path(sys.argv[1]).resolve()))
ptr, integer, byte = C.c_void_p, C.c_int, C.c_ubyte


def bind(name, *args):
    fn = getattr(lib, name)
    fn.argtypes, fn.restype = args, integer
    return fn


open_peer = bind("peer_open", C.POINTER(ptr))
close_peer = bind("peer_close", ptr)
port = bind("peer_port", ptr, integer, C.c_char_p, C.c_uint, C.c_uint)
delete = bind("peer_delete", ptr, integer)
send = bind("peer_send", ptr, integer, C.POINTER(byte), integer, integer)
read = bind("peer_read", ptr, C.POINTER(byte), C.POINTER(integer), C.POINTER(integer))


def checked(rc):
    if rc < 0:
        raise RuntimeError(f"ALSA fixture error {rc}")
    return rc


peer = ptr()
client = checked(open_peer(C.byref(peer)))


def add_source():
    checked(port(peer, 1, b"Heresy M2 Source", 1 | 32, 2))
    print(f"source {client}:1")


try:
    add_source()
    checked(port(peer, 2, b"Heresy M2 Sink", 2 | 64, 2))
    print(f"sink {client}:2")
    print("Commands: send HEX_BYTE HEX_BYTE [HEX_BYTE]; recv; drop; add; quit")
    source = True
    while True:
        try:
            args = input("fixture> ").split()
        except EOFError:
            break
        if not args:
            continue
        if args == ["quit"]:
            break
        if args == ["drop"] and source:
            checked(delete(peer, 1))
            source = False
        elif args == ["add"] and not source:
            add_source()
            source = True
        elif args == ["recv"]:
            while True:
                data, sender, dest = (byte * 3)(), integer(), integer()
                length = checked(read(peer, data, C.byref(sender), C.byref(dest)))
                if not length:
                    break
                print("RECEIVED", " ".join(f"{value:02X}" for value in data[:length]),
                      f"from {sender.value >> 8}:{sender.value & 255}")
        elif args[0] == "send" and source and len(args) in (3, 4):
            data = bytes.fromhex(" ".join(args[1:]))
            if (len(data) not in (2, 3) or not 0x80 <= data[0] < 0xf0
                    or any(value >= 128 for value in data[1:])
                    or len(data) != (2 if (data[0] & 0xf0) in (0xc0, 0xd0) else 3)):
                print("Invalid complete MIDI 1.0 channel message.")
                continue
            checked(send(peer, 1, (byte * len(data))(*data), len(data), -1))
            print("Accepted by ALSA.")
        else:
            print("Unknown command or source currently absent.")
finally:
    checked(close_peer(peer))
