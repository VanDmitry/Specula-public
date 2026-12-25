import json
import unittest
from dataclasses import replace
from awg_retries import Evidence, Probe, windows


def success(*middle):
    return Evidence(tuple(enumerate(("initial_ok", *middle, "handshake"))), True)


H = 3600000
T = 48 * H
P = Probe("A", "1", T, T, "success", success())


def hour(*rows):
    return windows(rows, "A", T)[1]


class RetryTests(unittest.TestCase):
    def test_timer_is_not_a_retry(self):
        p = replace(P, evidence=success("timer", "suppressed"))
        self.assertEqual(hour(p)["fraction"], 0)

    def test_delay_is_not_a_retry(self):
        e = Evidence(((0, "initial_ok"), (5328192, "handshake")), True)
        self.assertEqual(hour(replace(P, evidence=e))["no_retry"], 1)

    def test_one_and_many(self):
        b = replace(P, probe_id="2", evidence=success("timer", "retry_ok"))
        c = replace(P, probe_id="3", evidence=success("retry_ok", "retry_ok"))
        w = hour(P, b, c)
        self.assertEqual((w["one_retry"], w["many_retries"], w["fraction"]), (1, 1, 2/3))

    def test_failed_write(self):
        w = hour(replace(P, evidence=success("timer", "retry_error")))
        self.assertEqual((w["with_send_error"], w["with_retry"]), (1, 0))

    def test_failed_initial_write(self):
        e = Evidence(((0, "initial_error"), (2, "retry_ok"), (3, "handshake")), True)
        w = hour(replace(P, evidence=e))
        self.assertEqual(w["retry_without_initial_send"], 1)
        self.assertIsNone(w["fraction"])

    def test_no_evidence(self):
        w = hour(replace(P, evidence=None))
        self.assertEqual(w["unmeasured"], 1)
        self.assertIsNone(w["fraction"])

    def test_incomplete(self):
        w = hour(replace(P, evidence=Evidence(((4, "retry_ok"),), False)))
        self.assertEqual((w["success"], w["unmeasured"], w["measured"]), (1, 1, 0))

    def test_failed_https_after_handshake(self):
        w = hour(replace(P, outcome="failure", evidence=success("retry_ok")))
        self.assertEqual(w["failure"], 1)
        self.assertIsNone(w["fraction"])

    def test_handshake_and_failure_cohorts_overlap(self):
        failed = replace(P, probe_id="2", outcome="failure", evidence=success("retry_ok"))
        w = hour(P, failed)
        self.assertEqual(w["fraction"], 0)
        self.assertEqual(w["secondary"]["failure"]["fraction"], 1)
        self.assertEqual(w["secondary"]["handshake"]["fraction"], 0.5)

    def test_timeout_without_handshake(self):
        e = Evidence(((0, "initial_ok"), (5000000, "retry_ok")), True)
        w = hour(replace(P, outcome="failure", evidence=e))
        self.assertEqual(w["secondary"]["failure"]["fraction"], 1)
        self.assertIsNone(w["secondary"]["handshake"]["fraction"])

    def test_plan_missed_unknown(self):
        w = hour(*(replace(P, outcome=k, probe_id=k, evidence=None)
                   for k in ("planned", "missed", "unknown")))
        self.assertEqual((w["planned"], w["missed"], w["unknown"], w["measured"]), (1,1,1,0))

    def test_streams_and_late_data(self):
        w = hour(replace(P, stream="B"), replace(P, available_ms=T+1))
        self.assertEqual(w["success"], 0)

    def test_duplicates_and_late_conflict(self):
        copy = replace(P, available_ms=T+1)
        other = replace(P, available_ms=T+2, evidence=success("retry_ok"))
        self.assertEqual(windows([P, copy, other], "A", T+1)[1]["measured"], 1)
        w = windows([other, P, copy], "A", T+2)[1]
        self.assertEqual((w["conflict"], w["measured"]), (1, 0))

    def test_window_boundaries(self):
        rows = [replace(P, probe_id=str(i), finished_ms=T-i*H) for i in (0,1,6,24)]
        self.assertEqual([w["success"] for w in windows(rows, "A", T).values()], [1,2,3])

    def test_invalid_sequences(self):
        for events in (((3, "retry_ok"), (4, "initial_ok")),
                       ((1, "initial_ok"), (0, "timer")),
                       ((0, "handshake"),), ((0, "initial_ok"), (1, "initial_ok")),
                       ((0, "initial_ok"), (1, "handshake"), (2, "timer")),
                       ((1, "packet"),)):
            with self.subTest(events=events), self.assertRaises(ValueError):
                Evidence(events, True).summary()

    def test_contradictions(self):
        for fields in ({"outcome":"planned"}, {"available_ms":T-1},
                       {"evidence":Evidence((), True)}):
            with self.subTest(fields=fields), self.assertRaises(ValueError):
                replace(P, **fields)

    def test_local_summary(self):
        data = success("timer", "retry_ok").encode()
        self.assertLessEqual(len(data), 256)
        self.assertEqual(json.loads(data)["retry_us"], 2)
        self.assertNotIn(b"probe_id", data)

    def test_historical_successes_not_classified_by_duration(self):
        rows = [replace(P, probe_id=str(i), evidence=None) for i in range(90)]
        w = hour(*rows)
        self.assertEqual((w["success"], w["unmeasured"], w["fraction"]), (90,90,None))


if __name__ == "__main__":
    unittest.main()
