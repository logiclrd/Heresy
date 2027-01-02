#!/usr/bin/env python3
"""Generate an original, asset-free, finite UI4a measurement manifest.

No input song is read. Generate a single tier at a time, outside the repo.
The upper tier is a safety cap for this experiment, not a product limit.
"""
import argparse
import hashlib
import json
from pathlib import Path

from ui1_fixture_variants import inventory

TIERS = (1, 3, 8, 32)
WIDTHS = (4, 8, 16)
SECTIONS = ("Sequences", "Patterns", "Patches", "Filters", "Envelopes", "Instruments")


def make_song(repeats, width, density, prefix_ghost=False):
    if repeats not in TIERS or width not in WIDTHS or density not in ("sparse", "dense"):
        raise ValueError("Unsupported bounded experiment parameters")
    if prefix_ghost and (repeats != 1 or width != 8):
        raise ValueError("Prefix/ghost fixture is a separate small 8-channel trial")

    def pattern(name, rows, channels):
        cells = []
        for row in range(rows):
            for channel in range(channels):
                if density == "sparse" and channel != row % channels:
                    continue
                cell = dict(row=row, channel=channel, sourceId=1,
                            note=dict(type="start", sourceId=0, pitchMultiplier=1.0,
                                      playbackSpeedMultiplier=1.0, mixdown=False),
                            effects=[])
                # One benign tracker effect per dense cell; no recursion,
                # script, external assets, nested source or changing tempo.
                if density == "dense":
                    cell["effects"].append(dict(type="tonePortamento", parameter=1))
                cells.append(cell)
        return dict(type="dataPattern", name=name, rowCount=rows, channelCount=channels,
                    minorHighlightRows=4, majorHighlightRows=16, cells=cells)

    synth = dict(type="fmSynth", name="Quiet test oscillator",
                 graph=dict(outputNodeId=1, nodes=[
                     dict(id=1, type="oscillator", waveform="sine", frequencyHz=261.626,
                          curvature=0, minimum=-0.01, maximum=0.01,
                          exponentialMultiplier=False, constant=False)]),
                 editorLayout=dict(nodePositions=[dict(nodeId=1, x=0, y=0)],
                                   connectionRoutingHints=[], filterBatchChangesNodeIds=[]))
    entries = [dict(patternId=2, startRow=0) for _ in range(repeats)]
    objects = {"1": synth, "2": pattern("A", 128, width)}
    if prefix_ghost:
        objects["4"] = pattern("B", 16, 4)
        entries = [dict(patternId=2, startRow=16), dict(patternId=4, startRow=0),
                   dict(patternId=2, startRow=0)]
    objects["3"] = dict(type="dataSequence", name="Root", entries=entries)

    def folder(name, children):
        return dict(type="folder", name=name, children=children)

    def item(i):
        return dict(type="object", objectId=i, name=objects[str(i)]["name"])

    children = [[item(3)], [item(2)] + ([item(4)] if prefix_ghost else []),
                [item(1)], [], [], []]
    return dict(format="Heresy", version=1, nextObjectId=5, rootSequenceId=3,
                assetPathMode="relative", objects=objects, tombstones={},
                tree=folder("Song", [folder(name, items) for name, items in zip(SECTIONS, children)]))


def encode(song):
    return (json.dumps(song, indent=2, ensure_ascii=False) + "\n").encode("utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="fresh .hm.json path outside the repository")
    parser.add_argument("--repeats", type=int, choices=TIERS, default=1)
    parser.add_argument("--width", type=int, choices=WIDTHS, default=8)
    parser.add_argument("--density", choices=("sparse", "dense"), default="sparse")
    parser.add_argument("--prefix-ghost", action="store_true")
    args = parser.parse_args()
    output = args.output.resolve()
    repo = Path(__file__).resolve().parents[1]
    if output == repo or repo in output.parents or not output.name.endswith(".hm.json"):
        parser.error("Use a fresh .hm.json path outside the repository")
    song = make_song(args.repeats, args.width, args.density, args.prefix_ghost)
    data = encode(song)
    with output.open("xb") as handle:
        handle.write(data)
    print(json.dumps(dict(bytes=len(data), sha256=hashlib.sha256(data).hexdigest(),
                          **inventory(song)), indent=2))


if __name__ == "__main__":
    main()
