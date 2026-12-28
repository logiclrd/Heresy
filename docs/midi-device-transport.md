# M2 application-owned MIDI device transport

M2 is the optional device-I/O foundation, not MIDI audition, Pattern
editing, Source navigation, or recording. Since M6, **Options → MIDI Devices**
selects the input route and pitch-bend sensitivity only; the default input is None.
The independent output route remains a service and diagnostic capability,
not a desktop preference. Accepting input configuration never opens, closes,
or sends on an independently selected output.
A choice is session-local, never stored in a song or user configuration.
Closing/canceling a draft does not open a route or send data. Refresh
reconciles available provider observations but does not open anything.
Since M7 the dialog lists one entry per eligible input endpoint presence
(name and provider detail; identical labels gain an endpoint session ID).
A separate Group selector is shown only for multiple reported eligible
groups, in numerical order. Deliberately choosing another endpoint retains
the previously selected group number if offered, selecting the new
endpoint's exact observation. Otherwise it defaults to group 0 if offered,
or the lowest; a single eligible group is implicit even when nonzero. Unknown support is selectable and explicitly identified
in the draft status. None has no group. Keep retains the latest application
selection without reopening, including its exact nonzero group. Select
again / reconnect explicitly chooses the currently displayed observation
even when neither selector has changed; Keep current discards a draft.
Only OK applies the selection. The current connection status and pending
draft status are separate.
If a group/presence is no longer listed, a marked exceptional choice
retains that intent; other live endpoints (including any surviving groups
on the same endpoint) remain available for deliberate selection. No
fallback or automatic reconnect occurs. A re-observation with the same
route ID does not replace the original draft descriptor; the status
identifies the retained observation and open validates its native epoch.
None explicitly clears input.

## Dependency, platform and ownership

The exact publicly released MIT-licensed [DQD.MIDI 1.0.0](https://www.nuget.org/packages/DQD.MIDI/1.0.0)
package is pinned with [1.0.0] and supplies managed and native assets
for all six release RIDs. Its source is
[release-1.0.0](https://github.com/logiclrd/DQD.MIDI/tree/release-1.0.0)
(commit 4316dc386552b451f8ed9af10cf3a30d14637f0b).
Release candidate artifact 17728987556 (build 51491226737.1) was compared
with the public package: managed and all six native assets, nuspec, README and
MIT notice are byte-identical. The package digest differs due to the repository
signature; all relevant entry digests match qualification.json.
An upstream libremidi investigation found WinMM identity hazards and
WinRT observer/callback lifetime and error-boundary issues; the separate
DQD.MIDI project addressed the requirements using classic WinRT MIDI on
Windows, ALSA sequencer on Linux, and CoreMIDI on macOS. See its
[Heresy M2 handoff](https://github.com/logiclrd/DQD.MIDI/blob/release-1.0.0/docs/heresy-m2.md)
and [transport contract](https://github.com/logiclrd/DQD.MIDI/blob/release-1.0.0/docs/transport.md).
DQD.MIDI is first and exclusive native MIDI integration; the application
prepares it on the actual native main thread during Avalonia desktop
initialization, before lazy SDL/audio creation. The headless diagnostic
also starts on actual main and services the CoreFoundation run loop on
macOS. Close awaits service shutdown with the main event loop still
serviced, after the document guard accepts close. Native process anchor
and image retention are DQD.MIDI's documented process-lifetime behavior.

The service under Heresy.UserInterface/Midi has no Avalonia, document,
audio or display dependency. The adapter is the only DQD-aware code.
The worker owns its context and routes; each control request executes
on this worker, not in a native callback or PCM path. It polls native
topology and input at 10ms (woken immediately for commands). Polling
does not replace native ingress timestamps. Refresh requests post the
provider reconciliation on native main (necessary for the latest macOS
advisory manager cache), then update the worker inventory; no worker
waits for main. A nonauthoritative inventory cannot route. DQD validates
exact native descriptors / group epochs at open; Heresy never re-resolves
a stale selection by name, index or group fallback. Each addressable
group not known unsupported is an explicit choice; group 0 is normal
for Windows/Linux and first choice where available. Unknown support is
labeled, not presumed. The flat inventory and diagnostic ID remain per
observed presence/group. A second session-local directional endpoint ID
is assigned by context-scoped DQD.MIDI SamePresenceAs independently of
group support, metadata and enumeration order, and is never used to open
or fence a route. A nonauthoritative snapshot offers no unverified ports;
retaining prior endpoint presence identity across such a snapshot does
not retain route IDs or permit opens. Native validity of the exact
descriptor/group is separate from both IDs. Neither ID is persistent.

Availability, authoritative empty inventory, selected disconnected route,
and connected generation are different states. A missing/unloadable
native library or unavailable provider disables MIDI only. An independent
output loss never invalidates an unaffected input. The accepted DQD
provider-observability limits apply (including metadata updates and
unobservable removal/disable, ID reuse before loss ingress, and macOS
directional support Unknown). No assertion of physical identity beyond
provider-visible presence is made.

## Consumer contract

The immutable MidiDeviceEvent contains session port/group, fresh
application-local connection generation, native per-route sequence and
Stopwatch-domain tick, zero-based channel, semantic kind, value and
velocity. Value is note or raw program (0–127), or bend (0–16383,
neutral 8192); note velocity/release velocity is 0–127. Note On with
zero velocity normalizes to Note Off. DQD supplies complete verified
MIDI 1.0 channel messages, not serial stream fragments: native APIs own
framing/running status and unsupported realtime/system traffic is not
exposed. Heresy checks exact supported lengths and 7-bit data again.
No clock conversion or sorting occurs. Sequence gaps from the other
channel-voice families are intentional; repeated identical messages
are not coalesced.

StateChanged is a coalescible invalidation signal for the current immutable
State; InputConnected, MessageReceived and InputTerminated are delivered
in dispatcher queue order, never on the worker or native callback.
InputTerminated carries the original port and generation once for each
successful input connection. Pending events of a retired generation are
invalidated before its native close; a handler already admitted on the
dispatcher can finish before the queued terminal. The next generation
cannot accidentally acquire the old one's state. Consumers must release
all state owned by the terminal generation, not fabricate Note Off
messages. Dispatcher delivery batches up to 128 notifications; if more
than 4096 messages await dispatch, the input is retired with an explicit
overload reason, not silently coalesced. DQD native overload/history loss
also retires the route. Output send requires the observed generation and
valid channel/program, and reports native acceptance or an error; no
automatic send, retry, pairing, echo, or fallback.

## Qualify and diagnose

Use a Release build or published package. For the shell commands below,
replace ./Heresy with .\Heresy.exe on Windows, or use
dotnet run --project Heresy -c Release -- before the arguments
from a source checkout. The diagnostic is display independent and uses
the same service and normalization path as the desktop host.

- `./Heresy --midi-diagnostic list` — inventory and status, no opens.
- `./Heresy --midi-diagnostic watch 30` — observe provider additions/removals
  for 30 seconds, no opens.
- `./Heresy --midi-diagnostic listen 60` — explicitly choose the ID of the
  intended input/group from this invocation; empty cancels. Each RECEIVE
  prints generation, sequence, native ticks, channel, kind, value, velocity.
  Disconnect the selected port while listening: expect TERMINAL for that
  generation, nonzero exit due to route loss, and no stale input. Repeat
  with an explicitly reselected current ID. New service invocations have
  independent generation namespaces; for fresh-generation verification in
  one process use the live dialog (connected status includes generation) or the fake tests.
- `./Heresy --midi-diagnostic send CHANNEL PROGRAM` — both arguments are
  decimal, zero-based integers (channel 0–15, raw program 0–127). For
  example, `./Heresy --midi-diagnostic send 0 42` prompts for the output ID
  (including group) from the current invocation and sends exactly one
  Program Change, hexadecimal bytes `C0 2A`. The group is selected by
  endpoint ID, not a separate command-line argument. Run only against a
  designated test receiver or with an explicitly chosen real device/channel/
  program. A successful SEND reports native acceptance, not delivery
  confirmation; verify receipt separately. No send takes place on opening
  or receiving. A return of 0 means success/cancel, 2 invalid arguments/
  choice, 3 unavailable/route failure.
- No-device / unavailable: list must report the difference between
  authoritative empty and unavailable. Temporarily remove only the native
  MIDI library in a disposable copy of a RID publish; list must report
  unavailable rather than crashing. Restore the library. Verify normal
  desktop startup and ordinary PC-keyboard preview/audio with None.

### Manual M2-T7 and M2-T9

For virtual exchange, explicitly create distinct fixture ports.

On Linux, use the independent fixture shared library from the
DQD.MIDI 1.0.0 Linux consumer artifact (peer-consumer/libdqd_linux_peer.so),
or compile the same exact-tag source with ALSA development headers:

```sh
git -C /path/to/DQD.MIDI show release-1.0.0:tests/linux/peer.cpp >/tmp/heresy-midi-peer.cpp
c++ -shared -fPIC /tmp/heresy-midi-peer.cpp -lasound -o /tmp/heresy-midi-peer.so
python3 build/midi-linux-fixture.py /tmp/heresy-midi-peer.so
```

In another terminal, run Heresy diagnostic listen, select Heresy M2
Source (group 0), then type in the fixture:

```
send 90 3c 64
send e0 11 53
send e0 11 53
send 80 3c 07
send 9f 3d 00
send cf 7f
drop
add
```

After drop the listener should report terminal loss; after add start a
new listener and explicitly select the newly present source. For output,
leave the fixture running. In a second terminal at the Heresy repository root:

```sh
dotnet run --project Heresy -c Release -- --midi-diagnostic send 0 42
```

Select the output ID for Heresy M2 Sink, group 0, when prompted. After
the send returns, enter `recv` in the fixture. Expect one `RECEIVED C0 2A`
line (with sender address); another `recv` should show no extra messages.
The fixture is a manual test tool, not a dependency of Heresy.

#### Windows and macOS virtual-port fixtures

On Windows create two unique loopMIDI ports, Heresy M2 Source and Heresy M2
Sink. On macOS create two intentionally named IAC buses with those names
in Audio MIDI Setup, with the IAC Driver online. Use only these designated
test ports. Set VMPK output to Source only, and avoid MIDI echo/Thru.
Start Heresy from the repository root:

```sh
dotnet run --project Heresy -c Release -- --midi-diagnostic listen 60
```

Select the input ID for Source, group 0. Play/release a key, move pitch
bend, and change program/channel where the fixture allows it. The
listener exits after 60 seconds; restart it if necessary. Remove Source
while listening (or disable the IAC endpoint so removal is observable),
verify terminal loss, then recreate/re-enable it and explicitly select
the fresh observation.

For output, use a separate raw MIDI monitor or the DQD.MIDI 1.0.0
standalone diagnostic as a receiving process. The latter is provided in
the `diagnostic/` directory of the matching OS/architecture consumer
artifact from the [qualified release workflow](https://github.com/logiclrd/DQD.MIDI/actions/runs/51491226737).
Extract the complete directory with all runtime companions, not just the
executable. On Windows use the matching `windows-2025` (x64) or
`windows-11-arm` consumer; on macOS use `macos-15-intel` / `macos-26-intel`
(x64) or `macos-15` / `macos-26` (arm64) consumer. The diagnostic is not
part of the DQD.MIDI NuGet package or the Heresy release.

In the extracted diagnostic directory, run on Windows (PowerShell):

```powershell
.\DQD.MIDI.Diagnostic.exe listen 0 300
```

On macOS (or Linux), the executable has no .exe extension:

```sh
chmod +x DQD.MIDI.Diagnostic
./DQD.MIDI.Diagnostic listen 0 300
```

Here the DQD.MIDI arguments mean group 0 and a duration of 300 seconds,
unlike Heresy's listen command which takes only the duration. Choose the
input **index** of Sink from DQD.MIDI's current snapshot; leave it running
until the sends finish. It prints raw `RX` bytes, group, generation,
sequence and Stopwatch ticks, without echoing.

A source-checkout alternative on macOS (with .NET 10 SDK and matching
native build tools) is to build the diagnostic from the exact
`release-1.0.0` DQD.MIDI checkout. Its ProjectReference build does not
automatically provide the native library; build and copy the matching
native library alongside the executable:

```sh
cmake -S native/macos -B build-macos -DCMAKE_BUILD_TYPE=Release
cmake --build build-macos --config Release --target DQD.MIDI.Native
dotnet build tools/DQD.MIDI.Diagnostic -c Release -o build-macos/diagnostic
cp build-macos/libDQD.MIDI.Native.dylib build-macos/diagnostic/
./build-macos/diagnostic/DQD.MIDI.Diagnostic listen 0 300
```

This is a source-built receiver, not the exact independent packaged
consumer; prefer the qualified artifact when available. The existing
CMake `build-macos/macos_peer` is another option (see below), but it owns
its own virtual ports rather than listening on the existing IAC bus.

In a separate terminal at the Heresy repository root, run one send per
invocation, starting with:

```sh
dotnet run --project Heresy -c Release -- --midi-diagnostic send 0 42
```

Select the output ID for Sink, group 0, and verify native acceptance and
exactly one matching message on the receiver. The following are useful
additional boundary/channel checks (all arguments decimal; expected
bytes hexadecimal):

| Arguments after `--midi-diagnostic` | Expected receiver bytes |
| --- | --- |
| `send 0 42` | `C0 2A` |
| `send 0 100` | `C0 64` |
| `send 5 42` | `C5 2A` |
| `send 15 127` | `CF 7F` |
| `send 0 0` | `C0 00` |

The receiver should see these in order, with no messages on opening or
closing the Heresy output connection. Stop the listener with Ctrl+C
when finished, or let its timer expire. Program 100 is just a raw value
in M2, not a reset command.

#### Alternative macOS independent CoreMIDI peer

Run `macos_peer` from the qualified consumer artifact's root (or
`./build-macos/macos_peer` from the matching DQD.MIDI source build).
Enter `add 0`; choose its source group 0 in Heresy listen, then enter
`emit 0 20903c64 20e01153 20e01153 20803c07 209f3d00 20cf7f00`.
The peer identifies its source/destination by the returned references
and unique IDs, not name alone. Remove/recreate with `drop 0` and
`add 0`. For output, use the same Heresy send command above with the
peer's destination group 0, then enter `recv` in the peer. For
`send 0 42`, expect `OK 1 0 20c02a00` (one UMP MIDI 1.0 word at
sink 0, encoding the two-byte message `C0 2A` in group 0); a subsequent
`recv` should return `OK 0`. Enter `quit` to stop the fixture.

#### Common input and physical checks

Choose the intended input ID in listen mode.
Send Note On 90 3C 64, bend E0 11 53, Note Off 80 3C 07, followed by
repeated identical messages; expect channel 0 NoteOn value 60 velocity
100, PitchBend value 10641, NoteOff value 60 velocity 7, and ordered
sequence/ticks without coalescing. Verify channels 0 and 15, zero-velocity
Note On as NoteOff and Program Change, then remove the input while listening.
For output run the send diagnostic and independently verify C0 2A on
the selected receiver; neither selection nor incoming programs auto-send.
Record runtime/OS and exact source, provider and fixture, bytes,
generation and terminal reason. Host incapability is not an exchange pass.

On the actual EK490+ on Linux, use Options → MIDI Devices with None, then
select the keyboard input only. Output tests are separate explicit diagnostic invocations.
Cancel another draft and verify current picks remain. Remove/reconnect
while input selected and verify status, explicit reselect, fresh connection,
then select None. In diagnostic listen, press/release keys at different
velocities, wheel minimum/center/maximum (0/8192/16383 if the keyboard
actually emits the extremes), operate the Program selector, disconnect
during a held key. Record actual values rather than requiring the device
to emit an unverified message. Run a diagnostic send only with the
owner's explicitly intended channel/program; observe receipt where possible.
Repeat selection/absence/disconnect with Windows/macOS virtual/hardware
ports. No M2 action plays notes, edits songs, or implements selector reset.
