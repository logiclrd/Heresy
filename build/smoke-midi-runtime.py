#!/usr/bin/env python3
"""Execute the production Heresy service without a window or opening a port."""
import pathlib
import subprocess
import sys


root = pathlib.Path(sys.argv[1]).resolve()
rid = sys.argv[2]
app = root / ("Heresy.exe" if rid.startswith("win") else "Heresy")
native = root / ({"win": "DQD.MIDI.Native.dll", "linux": "libDQD.MIDI.Native.so",
                  "osx": "libDQD.MIDI.Native.dylib"}[rid.split("-")[0]])


def probe():
    run = subprocess.run([str(app), "--midi-diagnostic", "list"],
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                         cwd=root, timeout=60, text=True, errors="replace")
    print(run.stdout, flush=True)
    return run.returncode, run.stdout


code, output = probe()
if code == 0 and "MIDI available=True; authoritative=True" in output:
    print("Native provider available; inventory smoke passed (no port opened).")
elif (rid.startswith("linux") and code == 3 and "MIDI available=False" in output
      and "ALSA" in output and "load native backend" not in output):
    print("Native ABI loaded; ALSA sequencer unavailable. Native exchange not tested.")
else:
    raise SystemExit(f"Unexpected MIDI startup result: {code}")

# New process so previously pinned native images cannot conceal absence.
# Original file is restored even if verification fails.
hidden = native.with_suffix(native.suffix + ".absent")
native.rename(hidden)
try:
    code, output = probe()
    if code != 3 or "MIDI available=False" not in output or "load native backend" not in output:
        raise SystemExit(f"Missing native library did not fail gracefully: {code}")
finally:
    hidden.rename(native)
print("Missing-native fallback passed.")
