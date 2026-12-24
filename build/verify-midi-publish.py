#!/usr/bin/env python3
"""Validate exact DQD.MIDI 1.0.0 RID assets in a Heresy publish, not merely
presence of similarly named files. Digests from the public nupkg (2026-12-23),
nuspec source 4316dc386552b451f8ed9af10cf3a30d14637f0b."""
import hashlib
import pathlib
import struct
import sys

MANAGED = "0dc4049bc47bbd98a2106e85a0736c5d4853ebdc106002c77aa523587e7db4d8"
NATIVE = {
    "linux-x64": ("libDQD.MIDI.Native.so", "72241904430fec476935584ede10b789187e549bab9b405a0fd7d72745d238e0", 62),
    "linux-arm64": ("libDQD.MIDI.Native.so", "e8e134bcb54e562215b68d240d0c73e941e13a84cab71ad5aabf70f4fb1efa2b", 183),
    "osx-x64": ("libDQD.MIDI.Native.dylib", "2da2b0292b704ff92f04a9248c2ecbc5e8af8f8ff2cc95bed0c07da7df10e353", 0x01000007),
    "osx-arm64": ("libDQD.MIDI.Native.dylib", "1813f77fc39d681b55ad7c20bbfa1ba48787e75eeee9cc14a0763ee3c6d1b446", 0x0100000C),
    "win-x64": ("DQD.MIDI.Native.dll", "da537fd2b9d7e6d7bfaccb40c8a4605cbf528d459e432cc761be40ab9172e326", 0x8664),
    "win-arm64": ("DQD.MIDI.Native.dll", "393a8c8dc6d758e1e3b5ebbb3fdffce8839e3624b008be3e3f640c6330d9f3d5", 0xAA64),
}


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def verify_hash(path, expected):
    data = path.read_bytes()
    require(hashlib.sha256(data).hexdigest() == expected, f"Unexpected digest: {path}")
    return data


def verify(root, rid):
    file, digest, machine = NATIVE[rid]
    verify_hash(root / "DQD.MIDI.dll", MANAGED)
    data = verify_hash(root / file, digest)
    if rid.startswith("linux"):
        require(data[:6] == b"\x7fELF\x02\x01" and
                struct.unpack_from("<H", data, 18)[0] == machine, "ELF architecture mismatch")
    elif rid.startswith("osx"):
        require(struct.unpack_from("<II", data) == (0xFEEDFACF, machine), "Mach-O architecture mismatch")
    else:
        offset = struct.unpack_from("<I", data, 0x3C)[0]
        require(data[:2] == b"MZ" and data[offset:offset+4] == b"PE\0\0" and
                struct.unpack_from("<H", data, offset + 4)[0] == machine, "PE architecture mismatch")
    names = {value[0] for value in NATIVE.values()}
    found = {path.relative_to(root).as_posix() for path in root.rglob("*") if path.name in names}
    require(found == {file}, f"Unexpected duplicate/wrong native assets: {found}")
    source = pathlib.Path(__file__).resolve().parent.parent / "release/THIRD-PARTY-LICENSES/DQD.MIDI-LICENSE.md"
    notice = root / "THIRD-PARTY-LICENSES/DQD.MIDI-LICENSE.md"
    require(notice.read_text() == source.read_text(), "Missing or different MIT notice")
    print(f"DQD.MIDI 1.0.0: verified exact managed/native {rid} bytes, architecture and MIT notice")


if __name__ == "__main__":
    verify(pathlib.Path(sys.argv[1]), sys.argv[2])
