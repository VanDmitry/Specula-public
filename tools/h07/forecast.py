"""H07 offline replay v1. One comparable series, seconds UTC, no wall clock."""
from math import isfinite
from statistics import median
import json
import sys

HORIZON = 1800
MIN_TRAIN = 12
MODELS = {"W": ("working_ms",), "WF": ("working_ms", "fresh_ms"),
          "WFI": ("working_ms", "fresh_ms", "contrast_ms")}
PROOFS = {"same_vps", "distinct_ips", "same_protocol", "same_path_class",
          "same_service", "matched_time", "observed_endpoints", "fixed_roles"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def seconds(value):
    return type(value) is int and value >= 0


def usable_ip(row):
    proof = row.get("proof", {})
    return ("contrast_ms" in row and isinstance(proof, dict)
            and all(proof.get(key) is True for key in PROOFS))


def validate(data):
    require(data["clock"] in ("NodeA", "centre"), "choose one availability clock")
    require(seconds(data["split"]) and seconds(data["max_gap"]) and data["max_gap"] > 0,
            "invalid split or maximum gap")
    last_end = -1
    for ep in data["episodes"]:
        rows = ep["rows"]
        require(ep["series"] == data["series"] and data["series"], "mixed or empty series")
        require(rows and seconds(ep["end"]) and ep["end"] >= rows[-1]["t"], "bad end")
        require(rows[0]["t"] > last_end, "overlap or unordered episodes")
        last_end = ep["end"]
        require(ep["outcome"] in ("failure", "quiet", "censored", "unknown"), "bad outcome")
        require(type(ep.get("sudden")) in (bool, type(None)), "bad sudden label")
        prev = -1
        for i, row in enumerate(rows):
            t = row["t"]
            require(seconds(t) and t > prev and seconds(row["available"])
                    and row["available"] >= t, "invalid observation or availability")
            prev = t
            require(row["fresh"] in ("ok", "fail", "wait", "unknown", "missing"), "bad state")
            require(row["fresh"] in ("ok", "wait") or i == len(rows)-1,
                    "split at first failure, unknown or missing probe")
            for key in MODELS["WFI"]:
                if key in row:
                    x = row[key]
                    require(type(x) in (float, int) and isfinite(x) and x >= 0,
                            "nonnegative finite latency required")
            require("fresh_ms" not in row or row["fresh"] == "ok", "not a successful fresh probe")
            require(row["fresh"] != "ok" or "fresh_ms" in row, "missing fresh latency")
            require(row["fresh"] not in ("ok", "wait") or "working_ms" in row,
                    "split window at unavailable Working control")
            require("contrast_ms" not in row or row["fresh"] == "ok", "unpaired IP evidence")
        terminal = rows[-1]["fresh"]
        expected = {"failure": ("fail",), "quiet": ("ok",), "censored": ("ok", "wait"),
                    "unknown": ("unknown", "missing")}[ep["outcome"]]
        require(terminal in expected, "outcome disagrees with last probe")
        for field in ("loss_at", "working_through"):
            if field in ep:
                require(terminal == "fail" and seconds(ep[field])
                        and rows[-1]["t"] <= ep[field] <= ep["end"], "bad follow-up")
        require(not ("loss_at" in ep and "working_through" in ep), "conflicting follow-up")


def risk_window(ep, gap):
    # At most one target failure per episode. Scheduled waits are not new attempts.
    rows = ep["rows"]
    attempts = [r for r in rows if r["fresh"] != "wait"]
    if not attempts or attempts[0]["fresh"] != "ok":
        return [], None, "no_baseline"
    start = attempts[0]["t"]
    last = start
    for r in attempts[1:]:
        if r["t"] - last > gap:
            return [x for x in rows if start <= x["t"] <= last], last, "gap"
        if r["fresh"] == "ok":
            last = r["t"]
    return [x for x in rows if start <= x["t"] <= attempts[-1]["t"]], last, ep["outcome"]


def fit(train, split, gap):
    # A frozen laboratory rule. Data from the held-out period never enter it.
    history = {key: [] for key in MODELS["WFI"]}
    for ep in train:
        rows, _, status = risk_window(ep, gap)
        if status not in ("failure", "quiet"):
            continue
        for r in rows:
            if r["fresh"] not in ("ok", "wait") or r["available"] >= split:
                continue
            for key in history:
                if key in r and (key != "contrast_ms" or usable_ip(r)):
                    history[key].append(r[key])
    thresholds = {}
    for key, xs in history.items():
        if len(xs) >= MIN_TRAIN:
            centre = median(xs)
            mad = median(abs(x-centre) for x in xs)
            thresholds[key] = centre + max(3*mad, centre/2, 1)
    return thresholds, {k: len(v) for k, v in history.items()}


def follow_up(ep, t):
    if "loss_at" in ep:
        return {"status": "observed", "seconds": ep["loss_at"]-t}
    if "working_through" in ep:
        return {"status": "right_censored", "lower_s": ep["working_through"]-t}
    return {"status": "unknown"}


def replay(rows, keys, thresholds, gap):
    # No terminal labels in the trigger. At most one alarm per 30-minute horizon.
    alarms = []
    stale = 0
    for r in sorted(rows, key=lambda x: (x["available"], x["t"])):
        if r["available"]-r["t"] > gap:
            stale += 1
            continue
        if any(k in r and r[k] > thresholds[k] and (k != "contrast_ms" or usable_ip(r))
               for k in keys):
            time = r["available"]
            if not alarms or time > alarms[-1]+HORIZON:
                alarms.append(time)
    return alarms, stale


def evaluate(ep, rows, last, status, model, thresholds, gap):
    result = {"status": status, "alarms": [], "late": 0, "false": 0,
              "unresolved": 0, "coverage_s": 0, "stale_rows": 0}
    if len(rows) < 2:
        return result
    t = rows[-1]["t"]
    if status in ("unknown", "gap"):
        t = last
    evidence = [r for r in rows if r["t"] <= t and r["fresh"] in ("ok", "wait")]
    result["coverage_s"] = t-rows[0]["t"]
    issued, result["stale_rows"] = replay(evidence, MODELS[model], thresholds, gap)
    # Strictly earlier than the failed attempt. No retrospectively backdated alarms.
    for a in issued:
        if a > t or (a == t and status == "failure"):
            result["late"] += 1
        elif status == "failure" and t <= a+HORIZON:
            result["alarms"].append(a)
            result["lead_s"] = [last-a, t-a]
        elif last > a+HORIZON:
            result["false"] += 1
            result["alarms"].append(a)
        else:
            result["unresolved"] += 1
            result["alarms"].append(a)
    if status == "failure":
        result["sudden"] = ep.get("sudden")
        result["first_failure"] = t
        result["last_success"] = last
        result["loss"] = follow_up(ep, t)
    return result

def summary(details):
    events = [d for d in details if "first_failure" in d]
    hits = [d for d in events if "lead_s" in d]
    sudden = [d for d in events if d["sudden"] is True]
    coverage = sum(d["coverage_s"] for d in details)
    false = sum(d["false"] for d in details)
    return {
        "status": "evaluated" if events else "недостаточно наблюдений",
        "hits": len(hits), "events": len(events),
        "hit_fraction": f"{len(hits)}/{len(events)}" if events else None,
        "misses": len(events)-len(hits),
        "before_or_at_last_success": sum(d["lead_s"][0] >= 0 for d in hits),
        "sudden": len(sudden), "sudden_hits": sum("lead_s" in d for d in sudden),
        "sudden_misses": sum("lead_s" not in d for d in sudden),
        "unknown_speed": sum(d["sudden"] is None for d in events),
        "unknown_events": sum(d["status"] in ("unknown", "gap", "no_baseline") for d in details),
        "censored": sum(d["status"] == "censored" for d in details),
        "unresolved_alarms": sum(d["unresolved"] for d in details),
        "late": sum(d["late"] for d in details),
        "stale_rows": sum(d["stale_rows"] for d in details),
        "false": false, "coverage_s": coverage,
        "false_per_24h": false*86400/coverage if coverage else None,
        "episodes": details,
    }


def compare(data):
    validate(data)
    split, gap = data["split"], data["max_gap"]
    train = [e for e in data["episodes"] if e["end"] < split]
    test = [e for e in data["episodes"] if e["rows"][0]["t"] >= split]
    limits, counts = fit(train, split, gap)
    windows = [(ep, *risk_window(ep, gap)) for ep in test]

    def score(name, cohort):
        if not all(k in limits for k in MODELS[name]) or not cohort:
            return {"status": "недостаточно наблюдений"}
        return summary([evaluate(*entry, name, limits, gap) for entry in cohort])

    # The third variant has a paired comparison only on verified IP observations.
    def comparable(entry):
        rows = entry[1]
        ok = [r for r in rows if r["fresh"] == "ok"]
        return bool(ok) and all(usable_ip(r) for r in ok)

    matched = [entry for entry in windows if comparable(entry)]
    return {"version": "H07-offline-1", "clock": data["clock"], "split": split,
            "train_count": len(train), "test_count": len(test),
            "straddling_excluded": len(data["episodes"])-len(train)-len(test),
            "training_samples": counts, "thresholds_ms": limits,
            "matched_count": len(matched),
            "all": {k: score(k, windows) for k in ("W", "WF")},
            "matched": {k: score(k, matched) for k in MODELS}}


if __name__ == "__main__":
    json.dump(compare(json.load(sys.stdin)), sys.stdout, ensure_ascii=False, indent=2)
    print()
