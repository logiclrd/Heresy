#!/usr/bin/env python3
"""Analyze UI4 phase records without relabeling historical schema 3 logs.

Use one input per trial. Output includes raw samples, correlation IDs and
incomplete/drop status; no extrapolation or p95 for tiny samples.
"""
import argparse
import csv
import json
import re
import statistics
from pathlib import Path

PHASES = dict(enumerate(("Projection", "Construct", "Grid", "RetireGrid", "Warnings",
    "Seek", "Ranges", "Tints", "Realize", "GridAttach", "InitialPresentation",
    "InitialFocus", "Host", "Attached", "LoadedFocus", "Scroll", "UnderlyingEdit",
    "IndicationsRefresh", "RangesRefresh", "HistoryEdit", "HistoryReplay",
    "RowMutation", "PrefixReveal", "Focus", "CursorReveal", "HistoryClose",
    "HostConstruct", "Inventory", "Measure", "Arrange", "DrawCollection"), 1))


def analyze(path):
    schema = frequency = None
    status = None
    header = None
    records = []
    for line in Path(path).read_text().splitlines():
        if line.startswith("# schema="):
            schema = int(re.search(r"schema=(\d+)", line)[1])
            frequency = int(re.search(r"frequency=(\d+)", line)[1])
        elif line.startswith("# reserved="):
            status = {x: int(y) for x, y in re.findall(r"(\w+)=(\d+)", line)}
        elif line.startswith("#") or not line.strip():
            continue
        elif header is None:
            header = next(csv.reader([line]))
        else:
            fields = next(csv.reader([line]))
            if len(fields) != len(header):
                raise ValueError("Incomplete or malformed CSV row (use flushed prefix)")
            records.append({k: v if k == "kind" else int(v) for k, v in zip(header, fields)})
    if schema not in (1, 2, 3, 4, 5) or not frequency:
        raise ValueError("Unrecognized journal schema or frequency")
    if any(r["index"] != i for i, r in enumerate(records)):
        raise ValueError("Noncontiguous journal index")
    pending = {}
    samples = []
    kinds = {"EditorLife", "EditorProjection", "EditorControls", "EditorStrips",
             "EditorViewport", "EditorMemory", "EditorSurface", "EditorDraw", "EditorPrimitives"}
    events = []
    work = {}
    for row in records:
        kind, key = row["kind"], row["id"]
        if kind == "EditorPhaseBegin":
            if key in pending:
                raise ValueError("Duplicate phase begin")
            pending[key] = row
        elif kind == "EditorPhaseEnd":
            begin = pending.pop(key, None)
            if begin is None or any(begin[k] != row[k] for k in ("a", "b", "thread")):
                raise ValueError("Unmatched or cross-thread synchronous phase")
            samples.append(dict(id=key, owner=row["a"], phase=PHASES.get(row["b"], row["b"]),
                start_ms=begin["ticks"] * 1000 / frequency,
                duration_ms=row["c"] * 1000 / frequency, allocated_ui_bytes=row["d"],
                collections=[row["e"], row["f"], row["g"]], repaints=row["h"],
                tabs_created=row["i"], shells_created=row["j"]))
        elif kind == "EditorPhaseWork":
            work[key] = [row[k] for k in "abcdefghi"]
        elif kind in kinds:
            events.append(row)
    groups = {}
    for sample in samples:
        sample["work_cells_headers_rebuilds_menus_choices_descriptors_indications_ranges_tints"] = work.get(sample["id"])
        key = (sample["owner"], sample["phase"])
        groups.setdefault(key, []).append(sample["duration_ms"])
    return dict(schema=schema, frequency=frequency, rows=len(records), status=status,
        complete_flush=bool(status and status["reserved"] == status["flushed"] == len(records)
                            and status["dropped"] == 0 and not pending),
        historical_no_ui4=schema < 4, unfinished_phases=list(pending.values()),
        samples=samples, events=events,
        distributions=[dict(owner=key[0], phase=key[1], n=len(values),
                            min_ms=min(values), median_ms=statistics.median(values),
                            max_ms=max(values)) for key, values in groups.items()])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace", type=Path)
    args = parser.parse_args()
    print(json.dumps(analyze(args.trace), indent=2))


if __name__ == "__main__":
    main()
