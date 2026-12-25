"""Offline H07 reference for one fresh AWG handshake per probe, Python 3.10+.

Input events are emitted by a trusted local adapter, never inferred from
elapsed time, packet length, byte count, text logs or timer firings.
"""
import json
from collections import Counter, defaultdict
from dataclasses import dataclass

EVENTS = ("timer", "suppressed", "initial_ok", "retry_ok", "initial_error",
          "retry_error", "handshake")
OUTCOMES = ("success", "failure", "unknown", "planned", "missed")


@dataclass(frozen=True)
class Evidence:
    # Integers in microseconds on the same monotonic clock, relative to start.
    events: tuple[tuple[int, str], ...]
    complete: bool

    def summary(self):
        if type(self.complete) is not bool:
            raise ValueError("coverage must be explicit")
        last = -1
        counts = Counter()
        first_retry = None
        for us, kind in self.events:
            if type(us) is not int or not last <= us <= 2**63 - 1 or us < 0:
                raise ValueError("invalid event time")
            if kind not in EVENTS or counts["handshake"]:
                raise ValueError("unknown event or event after handshake")
            if (self.complete and kind in ("retry_ok", "retry_error") and
                    not (counts["initial_ok"] or counts["initial_error"])):
                raise ValueError("retry without initialization")
            if kind == "retry_ok" and first_retry is None:
                first_retry = us
            counts[kind] += 1
            if counts[kind] > 65535:
                raise ValueError("counter overflow")
            last = us
        if self.complete:
            if counts["initial_ok"] + counts["initial_error"] > 1:
                raise ValueError("multiple initializations in one fresh exchange")
            if counts["handshake"] and not counts["initial_ok"] + counts["retry_ok"]:
                raise ValueError("no locally confirmed send")
        return {"v": 1, "full": self.complete, **{k: counts[k] for k in EVENTS},
                "retry_us": first_retry}

    def encode(self):
        result = json.dumps(self.summary(), separators=(",", ":")).encode("ascii")
        if len(result) > 256:
            raise ValueError("oversized summary")
        return result


@dataclass(frozen=True)
class Probe:
    # stream partitions by observer, session, profile, target role and method.
    stream: str
    probe_id: str
    finished_ms: int
    available_ms: int
    outcome: str  # final diagnostic outcome, independent of handshake
    evidence: Evidence | None = None

    def __post_init__(self):
        if not self.stream or not self.probe_id or self.outcome not in OUTCOMES:
            raise ValueError("invalid identity or outcome")
        if (type(self.finished_ms) is not int or type(self.available_ms) is not int
                or not 0 <= self.finished_ms <= self.available_ms):
            raise ValueError("invalid time")
        if self.evidence is not None:
            e = self.evidence.summary()
            if self.outcome in ("planned", "missed"):
                raise ValueError("no exchange expected")
            if self.outcome == "success" and e["full"] and not e["handshake"]:
                raise ValueError("successful AWG probe requires handshake")


def windows(probes, stream, now_ms):
    """As-of view. Include only known records, windows (now - span, now]."""
    groups = defaultdict(list)
    for p in probes:
        if p.stream == stream and p.available_ms <= now_ms:
            groups[p.probe_id].append(p)
    result = {}
    for hours in (1, 6, 24):
        start = now_ms - hours * 3600000
        counts = Counter({k: 0 for k in (*OUTCOMES, "conflict", "measured",
                         "no_retry", "one_retry", "many_retries", "unmeasured",
                         "retry_without_initial_send", "with_send_error")})
        cohorts = {"handshake": [0, 0], "failure": [0, 0]}
        for rows in groups.values():
            if not any(p.finished_ms > start for p in rows):
                continue
            p = rows[0]
            if any((q.finished_ms, q.outcome, q.evidence) !=
                   (p.finished_ms, p.outcome, p.evidence) for q in rows[1:]):
                counts["conflict"] += 1
                continue
            counts[p.outcome] += 1
            if p.outcome in ("planned", "missed"):
                continue
            e = p.evidence.summary() if p.evidence else None
            if e and (e["initial_error"] or e["retry_error"]):
                counts["with_send_error"] += 1
            # A probe may complete its handshake and then fail HTTPS.
            # The two secondary cohorts overlap and must never be added.
            if e and e["full"] and e["initial_ok"]:
                for key, eligible in (("handshake", e["handshake"]),
                                      ("failure", p.outcome == "failure")):
                    if eligible:
                        cohorts[key][0] += int(e["retry_ok"] > 0)
                        cohorts[key][1] += 1
            if p.outcome != "success":
                continue
            if not e or not e["full"]:
                counts["unmeasured"] += 1
                continue
            if not e["initial_ok"]:
                counts["retry_without_initial_send"] += 1
                continue
            counts["measured"] += 1
            counts[("no_retry", "one_retry", "many_retries")[min(e["retry_ok"], 2)]] += 1
        n = counts["one_retry"] + counts["many_retries"]
        d = counts["measured"]
        secondary = {name: {"with_retry": a, "measured": b, "fraction": a/b if b else None}
                     for name, (a, b) in cohorts.items()}
        result[hours] = {**counts, "with_retry": n, "fraction": n/d if d else None,
                         "secondary": secondary}
    return result
