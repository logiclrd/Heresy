import tempfile
import unittest
from pathlib import Path

from ui5_analyze import analyze, audio_summary, distribution


class IntegratedSummaryTests(unittest.TestCase):
    def run_journal(self, events, *, dropped=0, expired=0, footer=True):
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "journal.csv"
            lines = ["# schema=5,frequency=1000,capacity=262144,durationLimitSeconds=600",
                     "index,ticks,thread,kind,id,a,b,c,d,e,f,g,h,i,j"]
            for i, (tick, kind, ident, *args) in enumerate(events):
                lines.append(",".join(map(str, [i,tick,1,kind,ident,*args,*([0]*(10-len(args)))])))
            if footer:
                lines.append(f"# reserved={len(events)+dropped},dropped={dropped},flushed={len(events)},expired={expired}")
            p.write_text("\n".join(lines)+"\n")
            return analyze(p)

    def test_current_state_and_stop(self):
        r = self.run_journal([
            (100, "PositionInvalidate", 1, 1, 1),
            (101, "PositionPost", 1, 1, 0),
            (102, "PositionInvalidate", 1, 2, 0),
            (105, "PositionBegin", 1, 1, 2),
            (106, "PositionRoute", 1, 3, 11, 8, 2, 0, 2, 42, 9, 11, 100),
            (107, "PositionEnd", 1, 2),
            (108, "PositionRelease", 1, 2),
            (200, "StopBegin", 2),
            (202, "StopTransportBegin", 2),
            (205, "StopTransportReturn", 2),
            (206, "StopEnd", 2, 6),
            (207, "PositionPost", 1, 3, 0),
            (208, "PositionBegin", 1, 3, 3),
            (209, "PositionRoute", 1, 0, -1, 0, -1, 0, 3, 43, 9, 12, 208),
            (210, "PositionEnd", 1, 2),
            (211, "PositionRelease", 1, 3),
        ])
        self.assertTrue(r["fully_flushed_prefix"])
        self.assertEqual(r["streams"][1]["max_combined"], 1)
        self.assertEqual(r["streams"][1]["pending"], 0)
        self.assertEqual(r["streams"][1]["last_route"]["a"], 0)
        self.assertEqual(r["stops"][0]["transport_return_from_stop_begin_ms"], 5)
        self.assertEqual(r["stops"][0]["null_route_from_stop_begin_ms"], 9)
        self.assertEqual(r["distributions"]["source_position_timestamp_to_route_ms"]["median"], 6)

    def test_censor_and_retirement(self):
        for kwargs in (dict(dropped=2), dict(footer=False)):
            r = self.run_journal([(100,"PositionPost",1,1)], **kwargs)
            self.assertFalse(r["fully_flushed_prefix"])
        r = self.run_journal([(100,"PositionPost",1,1),(101,"PositionClose",1,1),
                              (102,"PositionPost",1,2)], expired=1)
        self.assertTrue(r["fully_flushed_prefix"])
        self.assertTrue(r["expired"])
        self.assertEqual(r["streams"][1]["retired_pending"],1)
        self.assertEqual(r["streams"][1]["post_after_close"],1)
        self.assertEqual(r["streams"][1]["pending"],0)

    def test_work_and_percentile(self):
        r = self.run_journal([(100,"CursorBegin",1,24,4,0),(102,"CursorEnd",1,2),
                              (103,"EditorPhaseBegin",2,7,31),
                              (105,"EditorPhaseEnd",2,7,31,2,900),
                              (106,"EditorDraw",7,1,93,3,31,1,0,0,0,0,0)])
        self.assertEqual(r["distributions"]["CursorEnd/key_24_ms"]["median"],2)
        self.assertEqual(r["distributions"]["phase_alloc_bytes/DrawCollection"]["max"],900)
        self.assertEqual(r["distributions"]["EditorDraw/cells"]["max"],93)
        self.assertNotIn("p95",distribution([1,2]))
        self.assertEqual(distribution(range(1,21))["p95"],19)

    def test_native_audio_schema(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp)/"native.csv"
            p.write_text("session_id,record,elapsed_ms,sample_rate,channels,observed_queued_frames,native_queue_target_frames,push_device_running,push_empty_observations,push_min_observed_queued_frames,fault_type,utc,device_rate,device_channels,device_period_frames,producer_over_budget\n"
                         "a,start,0,48000,2,2880,2880,0,0,2880,,2027-01-02T00:00:00Z,48000,2,512,0\n"
                         "a,stop,250,48000,2,2560,2880,1,1,0,,2027-01-02T00:00:00.250Z,48000,2,512,1\n")
            r = audio_summary(p)["a"]
            self.assertEqual(r["running_observed_queued_frames"]["median"],2560)
            self.assertEqual(r["empty_observations_first_last"],[0,1])
            p.write_text("session_id,ring_capacity_frames\n")
            with self.assertRaises(ValueError):
                audio_summary(p)


if __name__ == "__main__":
    unittest.main()
