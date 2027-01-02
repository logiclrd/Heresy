import tempfile
import unittest
from pathlib import Path

from ui4_analyze import analyze

HEADER = "index,ticks,thread,kind,id,a,b,c,d,e,f,g,h,i,j\n"


class AnalyzeTests(unittest.TestCase):
    def parse(self, rows, schema=4, status="# reserved=3,dropped=0,flushed=3\n"):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "trace.csv"
            path.write_text(f"# schema={schema},frequency=1000,capacity=32768\n"
                            + HEADER + rows + status)
            return analyze(path)

    def test_synchronous_phase(self):
        result = self.parse("0,10,1,EditorPhaseBegin,20,4,9,0,0,0,0,0,0,0,0\n"
                            "1,15,1,EditorPhaseEnd,20,4,9,5,100,1,0,0,2,3,4\n"
                            "2,16,1,EditorPhaseWork,20,2,1,3,0,0,0,0,0,0,0\n")
        self.assertTrue(result["complete_flush"])
        sample = result["samples"][0]
        self.assertEqual(sample["duration_ms"], 5)
        self.assertEqual(sample["allocated_ui_bytes"], 100)
        self.assertEqual(sample["phase"], "Realize")
        self.assertEqual(sample["work_cells_headers_rebuilds_menus_choices_descriptors_indications_ranges_tints"], [2, 1, 3, 0, 0, 0, 0, 0, 0])

    def test_historical_and_unfinished(self):
        self.assertTrue(self.parse("", 3, "# reserved=0,dropped=0,flushed=0\n")["historical_no_ui4"])
        result = self.parse("0,10,1,EditorPhaseBegin,20,4,9,0,0,0,0,0,0,0,0\n",
                            status="# reserved=4,dropped=3,flushed=1\n")
        self.assertFalse(result["complete_flush"])
        self.assertEqual(len(result["unfinished_phases"]), 1)

    def test_surface_schema_and_historical_event_meanings(self):
        result = self.parse("0,10,1,EditorSurface,4,1,128,8,2,0,20,1,10,8,128\n"
                            "1,11,1,EditorDraw,4,1,20,3,10,0,0,8,10,20,8\n"
                            "2,12,1,EditorPrimitives,4,1,120,8,40,0,0,0,0,0,0\n", schema=5)
        self.assertTrue(result["complete_flush"])
        self.assertEqual([r["kind"] for r in result["events"]],
                         ["EditorSurface", "EditorDraw", "EditorPrimitives"])
        self.assertEqual(result["events"][0]["f"], 20)

    def test_mismatched_thread(self):
        with self.assertRaises(ValueError):
            self.parse("0,10,1,EditorPhaseBegin,20,4,9,0,0,0,0,0,0,0,0\n"
                       "1,15,2,EditorPhaseEnd,20,4,9,5,100,1,0,0,2,3,4\n")


if __name__ == "__main__":
    unittest.main()
