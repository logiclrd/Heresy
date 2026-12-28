"""Structural regressions for UI1 variant transformations; no owner song data."""
import copy
import tempfile
import unittest
from pathlib import Path

from ui1_fixture_variants import inventory, read_source, variants


def synthetic_song():
    def pattern(rows):
        return {
            "type": "dataPattern",
            "rowCount": rows,
            "channelCount": 8,
            "cells": [
                {"row": row, "channel": channel,
                 "note": {"type": "start"}, "sourceId": 1, "volume": 20,
                 "effects": [{"type": "synthetic-test-effect"}]}
                for row in range(rows) for channel in range(8)
            ],
        }
    return {
        "rootSequenceId": 6,
        "objects": {
            "3": pattern(16), "4": pattern(8), "5": pattern(2),
            "6": {"type": "dataSequence", "entries": [
                {"patternId": pattern_id, "startRow": 0}
                for pattern_id in (3, 4, 3)
            ]},
        },
    }


class FixtureVariantsTests(unittest.TestCase):
    def test_transformations_preserve_source_and_independent_variants(self):
        source = synthetic_song()
        before = copy.deepcopy(source)
        result = variants(source)
        self.assertEqual(source, before)
        self.assertEqual(result, variants(source))

        dense = result["dense-no-effects.hm.json"]
        sparse = result["sparse-no-effects.hm.json"]
        scaled = result["scaled-occurrences.hm.json"]
        expected_dense = copy.deepcopy(source)
        for pattern_id in ("3", "4"):
            for cell in expected_dense["objects"][pattern_id]["cells"]:
                cell["effects"] = []
        self.assertEqual(expected_dense, dense)
        for pattern_id in ("3", "4"):
            authored = sparse["objects"][pattern_id]
            self.assertEqual(authored["rowCount"], len(authored["cells"]))
            self.assertEqual(authored["channelCount"], 8)
            self.assertEqual({0}, {len(cell["effects"]) for cell in authored["cells"]})
            self.assertEqual(authored["cells"], [
                cell for cell in dense["objects"][pattern_id]["cells"]
                if (cell["row"] + cell["channel"]) % 8 == 0
            ])
        self.assertEqual(sparse["objects"]["5"], source["objects"]["5"])
        self.assertEqual(inventory(scaled)["rootOccurrences"], [3, 4, 3, 4, 3])
        self.assertEqual(inventory(scaled)["projectedRows"], 64)
        self.assertEqual(inventory(scaled)["projectedCells"], 512)
        self.assertEqual(inventory(scaled)["patterns"], inventory(source)["patterns"])
        scaled["objects"]["3"]["cells"].clear()
        self.assertEqual(source, before)
        self.assertEqual(dense, expected_dense)

    def test_exact_source_gate(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "unrelated.hm.json"
            data = b"{}"
            path.write_bytes(data)
            with self.assertRaisesRegex(ValueError, "exact original Q1 fixture"):
                read_source(path)
            self.assertEqual(path.read_bytes(), data)

    def test_inventory_rejects_duplicate_and_out_of_range_addresses(self):
        for bad_row in (0, 16):
            song = synthetic_song()
            cell = copy.deepcopy(song["objects"]["3"]["cells"][0])
            cell["row"] = bad_row
            song["objects"]["3"]["cells"].append(cell)
            with self.assertRaisesRegex(ValueError, "Invalid or repeated"):
                inventory(song)


if __name__ == "__main__":
    unittest.main()
