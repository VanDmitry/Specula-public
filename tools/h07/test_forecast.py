import json
import unittest
from forecast import PROOFS, compare


def row(t, state="ok", w=10, f=20, ip=5, lag=0):
    item = {"t": t, "available": t+lag, "fresh": state, "working_ms": w}
    if state == "ok":
        item.update(fresh_ms=f, contrast_ms=ip, proof=dict.fromkeys(PROOFS, True))
    return item


def episode(rows, outcome="failure", **extra):
    return {"series": "synthetic-A", "end": rows[-1]["t"], "rows": rows,
            "outcome": outcome, **extra}


def fixture(*test):
    train = episode([row(i*300) for i in range(12)], "quiet")
    return {"clock": "NodeA", "series": "synthetic-A", "split": 4000,
            "max_gap": 420, "episodes": [train, *test]}


def sample():
    return fixture(
        episode([row(4200, w=40, lag=10), row(4500), row(4800,"fail")],
                loss_at=5100, end=5100, sudden=False),
        episode([row(5400, f=70, lag=20), row(5700, "fail")],
                working_through=6000, end=6000, sudden=False),
        episode([row(6300, ip=40), row(6600, "fail")], sudden=False),
        episode([row(6900), row(7200, "fail")], sudden=True),
        episode([row(t, w=50 if t==7500 else 10) for t in range(7500, 9601, 300)], "quiet"),
        episode([row(9900, w=50), row(10200)], "censored"),
        episode([row(10500), row(10800,"unknown")], "unknown"))


class EvaluationTests(unittest.TestCase):
    def test_paired_and_sudden(self):
        report = compare(sample())
        self.assertEqual(report["matched_count"], 7)
        for key, hits in zip(("W", "WF", "WFI"), (1, 2, 3)):
            data = report["matched"][key]
            self.assertEqual((data["hits"], data["misses"]), (hits, 4-hits))
            self.assertEqual(data["sudden_misses"], 1)
            self.assertEqual(data["false"], 1)
            self.assertEqual(data["coverage_s"], 3900)
            self.assertAlmostEqual(data["false_per_24h"], 86400/3900)
            self.assertEqual(data["unresolved_alarms"], 1)
            self.assertEqual(data["censored"], 1)
        self.assertEqual(report["all"]["W"]["unknown_events"], 1)

    def test_separate_intervals_and_censoring(self):
        events = compare(sample())["all"]["WF"]["episodes"]
        self.assertEqual(events[0]["lead_s"], [290,590])
        self.assertEqual(events[0]["loss"], {"status":"observed", "seconds":300})
        self.assertEqual(events[1]["lead_s"], [-20,280])
        self.assertEqual(events[1]["loss"], {"status":"right_censored", "lower_s":300})
        self.assertEqual(events[2]["loss"], {"status":"unknown"})

    def test_availability_and_equal_time(self):
        for lag in (300, 301):
            d = fixture(episode([row(4100,w=40,lag=lag), row(4400,"fail")]))
            d["clock"] = "centre"
            data = compare(d)["all"]["W"]
            self.assertEqual((data["hits"],data["late"]), (0,1))

    def test_no_alarm_on_failure_itself(self):
        d = fixture(episode([row(4100), row(4400,"fail",w=40)]))
        self.assertEqual(compare(d)["all"]["WF"]["hits"], 0)

    def test_ip_comparison_requires_every_proof(self):
        for key in PROOFS:
            d = fixture(episode([row(4100,ip=70), row(4400,"fail")]))
            del d["episodes"][1]["rows"][0]["proof"][key]
            result = compare(d)
            self.assertEqual(result["matched_count"],0)
            self.assertEqual(result["matched"]["WFI"]["status"],"недостаточно наблюдений")

    def test_early_data_only_no_leakage(self):
        d = sample()
        d["episodes"][1]["rows"][0]["working_ms"] = 1000000
        self.assertEqual(compare(d)["thresholds_ms"]["working_ms"],15)
        d["episodes"][0]["rows"][-1]["available"] = 4000
        self.assertEqual(compare(d)["all"]["W"]["status"],"недостаточно наблюдений")

    def test_whole_episodes_only(self):
        d = sample()
        d["episodes"].insert(1,episode([row(3900),row(4100,"fail")]))
        r = compare(d)
        self.assertEqual((r["train_count"], r["test_count"], r["straddling_excluded"]),(1,7,1))

    def test_wait_not_attempt_and_fresh_feature_is_not_repeated(self):
        d = fixture(episode([row(4100),row(4250,"wait",w=50),row(4400,"fail")]))
        e = compare(d)["all"]["WF"]["episodes"][0]
        self.assertEqual(e["last_success"],4100)
        self.assertEqual(e["lead_s"],[-150,150])

    def test_gap_and_left_censoring(self):
        d = fixture(episode([row(4100),row(6000,"fail")]),episode([row(6400,"fail")]))
        r = compare(d)["all"]["WF"]
        self.assertEqual((r["unknown_events"],r["events"],r["coverage_s"]),(2,0,0))
        self.assertIsNone(r["false_per_24h"])
        self.assertIsNone(r["hit_fraction"])

    def test_no_false_without_control_after_horizon(self):
        rows = [row(t,w=50,lag=15) for t in range(4100,5901,300)]
        d = fixture(episode(rows + [row(6200,"fail")]))
        r = compare(d)["all"]["W"]
        self.assertEqual((r["false"],r["unresolved_alarms"],r["misses"]),(0,1,1))

    def test_no_duplicates_during_horizon(self):
        rows = [row(t,w=50) for t in range(4100,5901,300)]
        e = compare(fixture(episode(rows,"quiet")))["all"]["W"]
        self.assertEqual(e["episodes"][0]["alarms"],[4100])
        self.assertEqual((e["false"],e["unresolved_alarms"]),(0,1))

    def test_expired_archive_does_not_backdate(self):
        d = fixture(episode([row(4100,w=100,lag=7200),row(4400,"fail")]))
        d["clock"] = "centre"
        result = compare(d)["all"]["W"]
        self.assertEqual((result["stale_rows"],result["hits"]),(1,0))

    def test_quiet_and_empty_are_not_success_claims(self):
        for d in (fixture(),fixture(episode([row(4200),row(4500)],"quiet"))):
            self.assertEqual(compare(d)["all"]["WF"]["status"],"недостаточно наблюдений")

    def test_earliest_available_signal_wins(self):
        d = fixture(episode([row(4100,w=90,lag=330),row(4400,f=80),row(4700,"fail")]))
        self.assertEqual(compare(d)["all"]["WF"]["episodes"][0]["alarms"],[4400])

    def test_alarm_at_end_has_no_followup(self):
        d = fixture(episode([row(4100),row(4400,w=90)],"censored"))
        r = compare(d)["all"]["W"]
        self.assertEqual((r["false"],r["unresolved_alarms"]),(0,1))

    def test_invalid_cohort_or_clock(self):
        for edit in ({"series":"other"}, {"end":10}, {"loss_at":1}):
            d = sample()
            d["episodes"][1].update(edit)
            with self.assertRaises(ValueError):
                compare(d)
        for change in ({"available":1},{"fresh":"missing"},{"working_ms":-1},{"t":100}):
            d = sample()
            d["episodes"][1]["rows"][0].update(change)
            with self.assertRaises(ValueError):
                compare(d)


if __name__ == "__main__":
    print(json.dumps(compare(sample()), ensure_ascii=False, indent=2))
