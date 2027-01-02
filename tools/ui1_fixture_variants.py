#!/usr/bin/env python3
"""Produce private, deterministic UI1 controls from the exact Q1 fixture.

This tool contains no authored song cells and never writes the source file.
It requires a fresh output directory, not a directory inside the repository.
The generated outputs are private qualification fixtures, not repo assets.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path

SOURCE_SIZE = 477413
SOURCE_SHA256 = "fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4"


def inventory(song):
    """Count authored cell entries, note starts and effects (not realized controls)."""
    patterns = {}
    for object_id, obj in song["objects"].items():
        if obj["type"] != "dataPattern":
            continue
        cells = obj["cells"]
        rows, channels = obj["rowCount"], obj["channelCount"]
        addresses = {(cell["row"], cell["channel"]) for cell in cells}
        if len(addresses) != len(cells) or any(
            not (0 <= row < rows and 0 <= channel < channels)
            for row, channel in addresses
        ):
            raise ValueError(f"Invalid or repeated cell address in {object_id}")
        patterns[object_id] = {
            "rows": rows,
            "channels": channels,
            "entries": len(cells),
            "noteStarts": sum((cell.get("note") or {}).get("type") == "start"
                              for cell in cells),
            "effects": sum(len(cell["effects"]) for cell in cells),
        }

    root = song["objects"][str(song["rootSequenceId"])]
    entries = root["entries"]
    occurrence_ids = [entry["patternId"] for entry in entries]
    display_rows = sum(patterns[str(entry["patternId"])]["rows"] - entry["startRow"]
                       for entry in entries)
    display_cells = sum(
        (patterns[str(entry["patternId"])]["rows"] - entry["startRow"])
        * patterns[str(entry["patternId"])]["channels"]
        for entry in entries
    )
    return {
        "patterns": patterns,
        "rootOccurrences": occurrence_ids,
        "projectedRows": display_rows,
        "projectedCells": display_cells,
    }


def read_source(path):
    source = path.read_bytes()
    if len(source) != SOURCE_SIZE or hashlib.sha256(source).hexdigest() != SOURCE_SHA256:
        raise ValueError("UI1 requires the exact original Q1 fixture (size and SHA-256 mismatch)")
    song = json.loads(source)
    expected = {
        "3": {"rows": 128, "channels": 8, "entries": 1024, "noteStarts": 1020, "effects": 897},
        "4": {"rows": 8, "channels": 8, "entries": 64, "noteStarts": 64, "effects": 64},
        "5": {"rows": 2, "channels": 1, "entries": 2, "noteStarts": 1, "effects": 0},
    }
    original_inventory = inventory(song)
    if original_inventory != {
        "patterns": expected, "rootOccurrences": [3, 4, 3],
        "projectedRows": 264, "projectedCells": 2112,
    }:
        raise ValueError("Unexpected original fixture inventory")
    return song


def variants(song):
    # All dimensions, note/source/volume fields, object IDs and root orders
    # remain unchanged in the dense/no-effect control. Removing effects also
    # changes musical behavior (including speed); this is a UI density control,
    # not an identical-schedule playback comparator.
    dense_no_effects = copy.deepcopy(song)
    for pattern_id in ("3", "4"):
        for cell in dense_no_effects["objects"][pattern_id]["cells"]:
            cell["effects"] = []

    # Retain a diagonal 1/8 subset of cells, one position in every row,
    # independent of contents, with no effects. Keep row/channel dimensions.
    # Leave the referenced nested Pattern unchanged in both controls.
    sparse_no_effects = copy.deepcopy(dense_no_effects)
    for pattern_id in ("3", "4"):
        obj = sparse_no_effects["objects"][pattern_id]
        obj["cells"] = [
            cell for cell in obj["cells"]
            if (cell["row"] + cell["channel"]) % 8 == 0
        ]

    # Increase realized-occurrence count, not the original Pattern dimensions
    # or per-occurrence density. Keep exact independent occurrence identities.
    scaled_occurrences = copy.deepcopy(song)
    entries = scaled_occurrences["objects"][str(song["rootSequenceId"])]["entries"]
    entries.extend(copy.deepcopy(entries[1:]))  # A/B/A/B/A

    return {
        "dense-no-effects.hm.json": dense_no_effects,
        "sparse-no-effects.hm.json": sparse_no_effects,
        "scaled-occurrences.hm.json": scaled_occurrences,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output_dir", type=Path, help="fresh private directory outside source repo")
    args = parser.parse_args()
    output_dir = args.output_dir.resolve()
    repo = Path(__file__).resolve().parents[1]
    if output_dir == repo or repo in output_dir.parents:
        parser.error("The private output directory must be outside the repository")
    song = read_source(args.source)
    generated = variants(song)
    manifest = {"sourceSha256": SOURCE_SHA256, "original": inventory(song), "variants": {}}

    output_dir.mkdir(parents=True, exist_ok=False)
    for name, variant in generated.items():
        data = (json.dumps(variant, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
        with (output_dir / name).open("xb") as handle:
            handle.write(data)
        manifest["variants"][name] = {
            "bytes": len(data),
            "sha256": hashlib.sha256(data).hexdigest(),
            **inventory(variant),
        }
    report = json.dumps(manifest, indent=2) + "\n"
    with (output_dir / "manifest.json").open("x", encoding="utf-8") as handle:
        handle.write(report)
    print(report, end="")


if __name__ == "__main__":
    main()
