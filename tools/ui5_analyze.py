#!/usr/bin/env python3
"""Compact schema-5 integrated UI qualification summary; no physical latency inference."""
import argparse
import csv
import json
import math
import re
import statistics
from collections import Counter, defaultdict, deque
from pathlib import Path

from ui4_analyze import PHASES

HEADER = "index,ticks,thread,kind,id,a,b,c,d,e,f,g,h,i,j".split(",")
SCOPES = {"CursorBegin": "CursorEnd", "PlaybackKeyBegin": "PlaybackKeyEnd",
          "RefreshBegin": "RefreshEnd", "StopBegin": "StopEnd",
          "EditorPhaseBegin": "EditorPhaseEnd"}
ENDS = {v: k for k, v in SCOPES.items()}


def fields(line):
    return {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", line)}


def distribution(values):
    if not values:
        return {"n": 0}
    values = sorted(values)
    result = dict(n=len(values), min=values[0], median=statistics.median(values), max=values[-1])
    # Nearest rank, reported only at n>=20 (and still a finite sample).
    if len(values) >= 20:
        result["p95"] = values[math.ceil(.95 * len(values)) - 1]
    return result


def analyze(path):
    meta = footer = None
    count = 0
    kinds, metrics, minutes = Counter(), defaultdict(list), defaultdict(lambda: defaultdict(list))
    streams = defaultdict(lambda: dict(pending=0, running=0, max_pending=0,
                                        max_running=0, max_combined=0, counts=Counter(),
                                        first_active=None, last_active=None, last_route=None,
                                        backward_rows=0, route_identities=set(), scheduled=deque(),
                                        max_active_route_gap_ms=0, last_release_version=None))
    scopes, anomalies, stops = {}, [], []
    first_tick = last_tick = None
    header_seen = False
    last_was_footer = False
    def add(name, value, row):
        metrics[name].append(value)
        minute = (row["ticks"] - first_tick) // (60 * meta["frequency"])
        minutes[minute][name].append(value)

    with Path(path).open() as f:
        for line in f:
            if line.startswith("# schema="):
                meta = fields(line)
                if meta.get("schema") != 5 or not meta.get("frequency"):
                    raise ValueError("Expected schema 5 and positive Stopwatch frequency")
                continue
            if line.startswith("# reserved="):
                footer = fields(line)
                last_was_footer = True
                continue
            if line.startswith("#") or not line.strip():
                continue
            columns = next(csv.reader([line]))
            if not header_seen:
                if columns != HEADER:
                    raise ValueError("Unexpected header")
                header_seen = True
                continue
            if not meta or len(columns) != len(HEADER):
                raise ValueError("Missing metadata or malformed journal record")
            row = {k: v if k == "kind" else int(v) for k, v in zip(HEADER, columns)}
            if row["index"] != count:
                raise ValueError("Noncontiguous record index")
            count += 1
            last_was_footer = False
            tick = row["ticks"]
            first_tick = tick if first_tick is None else min(first_tick, tick)
            last_tick = tick if last_tick is None else max(last_tick, tick)
            ms = 1000 / meta["frequency"]
            kind, ident = row["kind"], row["id"]
            kinds[kind] += 1
            if kind in SCOPES:
                scopes[(kind, ident)] = row
                if kind == "StopBegin":
                    stops.append(dict(id=ident, begin_ticks=tick, transport_begin_ticks=None,
                                      transport_return_ticks=None, end_ticks=None, null_route_ticks=None))
            elif kind in ENDS:
                begin = scopes.pop((ENDS[kind], ident), None)
                if begin is None:
                    anomalies.append(f"Unmatched {kind} {ident}")
                elif kind == "EditorPhaseEnd":
                    if any(begin[k] != row[k] for k in ("a", "b", "thread")):
                        anomalies.append(f"Mismatched editor phase {ident}")
                    add("phase_ms/" + str(PHASES.get(row["b"], row["b"])), row["c"] * ms, row)
                    add("phase_alloc_bytes/" + str(PHASES.get(row["b"], row["b"])), row["d"], row)
                else:
                    name = kind
                    if kind in ("CursorEnd", "PlaybackKeyEnd"):
                        name += "/key_" + str(begin["a"])
                    add(name + "_ms", row["a"] * ms, row)
                    if kind == "StopEnd":
                        match = next((s for s in reversed(stops) if s["id"] == ident), None)
                        if match:
                            match["end_ticks"] = tick
            elif kind in ("StopTransportBegin", "StopTransportReturn"):
                match = next((s for s in reversed(stops) if s["id"] == ident), None)
                if match:
                    match["transport_begin_ticks" if kind.endswith("Begin") else "transport_return_ticks"] = tick
                else:
                    anomalies.append(f"Unmatched {kind} {ident}")
            elif kind.startswith("Position"):
                stream = streams[ident]
                stream["counts"][kind] += 1
                if kind == "PositionPost":
                    if not stream.get("closed"):
                        stream["pending"] += 1
                        stream["scheduled"].append((row["a"],tick))
                    else:
                        stream["post_after_close"] = stream.get("post_after_close",0)+1
                elif kind == "PositionBegin":
                    stream["pending"] -= 1
                    stream["running"] += 1
                    if stream["scheduled"]:
                        version, posted = stream["scheduled"].popleft()
                        if version != row["a"] or tick < posted:
                            anomalies.append(f"Mismatched scheduled/begun version at {row['index']}")
                        else:
                            add("position_post_to_begin_ms", (tick-posted)*ms, row)
                elif kind == "PositionEnd":
                    stream["running"] -= 1
                    add("position_service_ms", row["a"] * ms, row)
                elif kind == "PositionRelease":
                    stream["last_release_version"] = row["a"]
                elif kind == "PositionClose":
                    # A posted delegate may subsequently no-op on the closed
                    # bit without recording Begin; retirement cancels it.
                    stream["retired_pending"] = stream["pending"]
                    stream["pending"] = 0
                    stream["scheduled"].clear()
                    stream["closed"] = True
                elif kind == "PositionRoute":
                    identity = [row[k] for k in "abcdefghij"]
                    previous = stream["last_route"]
                    if row["a"]:
                        stream["first_active"] = tick if stream["first_active"] is None else stream["first_active"]
                        if previous and previous["a"]:
                            stream["max_active_route_gap_ms"] = max(stream["max_active_route_gap_ms"], (tick-previous["ticks"])*ms)
                        stream["last_active"] = tick
                        stream["route_identities"].add((row["a"], row["c"], row["d"], row["g"], row["h"]))
                        if previous and previous["a"] == row["a"] and previous["g"] == row["g"] and previous["d"] == row["d"] and row["b"] < previous["b"]:
                            stream["backward_rows"] += 1  # candidate repeat/jump, not proof
                        if row["j"] > 0 and tick >= row["j"]:
                            add("source_position_timestamp_to_route_ms", (tick-row["j"])*ms, row)
                    elif stops and stops[-1]["null_route_ticks"] is None and tick >= stops[-1]["begin_ticks"]:
                        stops[-1]["null_route_ticks"] = tick
                    stream["last_route"] = dict(zip("abcdefghij", identity), ticks=tick)
                if stream["pending"] < 0 or stream["running"] < 0:
                    anomalies.append(f"Negative recorded obligation count at {row['index']}")
                stream["max_pending"] = max(stream["max_pending"], stream["pending"])
                stream["max_running"] = max(stream["max_running"], stream["running"])
                stream["max_combined"] = max(stream["max_combined"], stream["pending"]+stream["running"])
            elif kind in ("EditorSurface", "EditorDraw", "EditorPrimitives"):
                names = {"EditorSurface": "revision rows channels bands anchors cells interaction_cells labels effects text_units",
                         "EditorDraw": "revision cells columns row_headers segments separators tabs_created_cumulative layouts_created_cumulative cell_creations_cumulative effect_creations_cumulative",
                         "EditorPrimitives": "revision fills rounded lines icons"}[kind].split()
                for column, name in zip("abcdefghij", names):
                    if name != "revision":
                        add(f"{kind}/{name}", row[column], row)
            elif kind == "EditorLife":
                kinds[f"EditorLife/{row['a']}"] += 1

    if meta is None or not header_seen:
        raise ValueError("Missing schema or header")
    for stream in streams.values():
        stream["unbegun_scheduled_versions"] = list(stream.pop("scheduled"))
        stream["route_identities"] = sorted(stream["route_identities"])
        start, end = stream.pop("first_active"), stream.pop("last_active")
        stream["active_route_span_seconds"] = (end-start)/meta["frequency"] if start is not None else None
    for stop in stops:
        for key in ("transport_begin", "transport_return", "end", "null_route"):
            value = stop[key+"_ticks"]
            stop[key+"_from_stop_begin_ms"] = (value-stop["begin_ticks"])*1000/meta["frequency"] if value is not None else None
    return dict(metadata=meta, footer=footer, records=count,
                fully_flushed_prefix=bool(last_was_footer and footer and
                    footer.get("reserved")==footer.get("flushed")==count and footer.get("dropped")==0),
                expired=bool(footer and footer.get("expired")),
                observed_span_seconds=(last_tick-first_tick)/meta["frequency"] if count else 0,
                unfinished_scopes=[{"kind":k[0],"id":k[1]} for k in scopes], anomalies=anomalies,
                event_counts=dict(kinds), streams=dict(streams), stops=stops,
                distributions={k: distribution(v) for k,v in metrics.items()},
                minute_buckets={k:{name:distribution(v) for name,v in bucket.items()} for k,bucket in minutes.items()})


def audio_summary(path):
    """Per-native-session observations, not an audible timeline or underrun count."""
    sessions = defaultdict(list)
    with Path(path).open(newline="") as f:
        reader = csv.DictReader(f)
        required = {"session_id","record","elapsed_ms","sample_rate","channels",
                    "observed_queued_frames","native_queue_target_frames","push_device_running",
                    "push_empty_observations","push_min_observed_queued_frames","fault_type"}
        if not required.issubset(reader.fieldnames or []):
            raise ValueError("Expected native SDL push CSV, not legacy ring")
        for row in reader:
            if None in row or any(v is None for v in row.values()):
                raise ValueError("Malformed audio CSV")
            sessions[row["session_id"]].append(row)
    out = {}
    for ident, rows in sessions.items():
        running = [r for r in rows if r["push_device_running"] == "1"]
        out[ident] = dict(n=len(rows), first_record=rows[0]["record"], last_record=rows[-1]["record"],
                          first_utc=rows[0]["utc"], last_utc=rows[-1]["utc"],
                          elapsed_ms=float(rows[-1]["elapsed_ms"]),
                          formats=sorted(set((r["sample_rate"],r["channels"],r["device_rate"],
                                              r["device_channels"],r["device_period_frames"]) for r in rows)),
                          running_samples=len(running),
                          running_observed_queued_frames=distribution([int(r["observed_queued_frames"]) for r in running]),
                          target_frames=sorted(set(int(r["native_queue_target_frames"]) for r in rows)),
                          empty_observations_first_last=[int(rows[i]["push_empty_observations"]) for i in (0,-1)],
                          min_observed_queued_frames_last=int(rows[-1]["push_min_observed_queued_frames"]),
                          producer_over_budget_first_last=[int(rows[i]["producer_over_budget"]) for i in (0,-1)],
                          faults=sorted(set(r["fault_type"] for r in rows if r["fault_type"])))
    return out


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("journal", type=Path)
    parser.add_argument("--audio", type=Path)
    args = parser.parse_args()
    report = analyze(args.journal)
    if args.audio:
        report["audio_sessions"] = audio_summary(args.audio)
    print(json.dumps(report, indent=2, sort_keys=True))


if __name__ == "__main__":
    main()
