import unittest

from ui4_fixture import TIERS, WIDTHS, encode, make_song
from ui1_fixture_variants import inventory


class Ui4FixtureTests(unittest.TestCase):
    def test_matrix_exact_authored_and_projected_counts(self):
        for repeats in TIERS:
            for width in WIDTHS:
                for density in ("sparse", "dense"):
                    song = make_song(repeats, width, density)
                    result = inventory(song)
                    self.assertEqual(result["projectedRows"], 128 * repeats)
                    self.assertEqual(result["projectedCells"], 128 * repeats * width)
                    count = 128 * width if density == "dense" else 128
                    self.assertEqual(result["patterns"]["2"]["entries"], count)
                    self.assertEqual(result["patterns"]["2"]["noteStarts"], count)
                    self.assertEqual(result["patterns"]["2"]["effects"],
                                     count if density == "dense" else 0)
                    self.assertEqual(encode(song), encode(make_song(repeats, width, density)))
                    self.assertEqual(result["rootOccurrences"], [2] * repeats)

    def test_prefix_ghost(self):
        result = inventory(make_song(1, 8, "dense", True))
        self.assertEqual(result["rootOccurrences"], [2, 4, 2])
        self.assertEqual(result["projectedRows"], 256)
        self.assertEqual(result["projectedCells"], 240 * 8 + 16 * 4)
        self.assertEqual(result["patterns"]["4"]["channels"], 4)

    def test_invalid_tiers(self):
        for args in [(100, 8, "dense"), (1, 128, "sparse"), (1, 8, "other"),
                     (8, 8, "sparse", True)]:
            with self.assertRaises(ValueError):
                make_song(*args)


if __name__ == "__main__":
    unittest.main()
