"""H07. Local AWG retry diagnostics only. No UI, alarms, or network actions."""
import base64
import collections
import dataclasses
import datetime as dt
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "tools/h07"))
from analysis7 import classify

KINDS = ("timer", "suppressed", "initial_ok", "retry_ok", "initial_error",
         "retry_error", "handshake", "initial_short", "retry_short",
         "initial_before_write_error", "retry_before_write_error",
         "https_ok", "https_failed", "exit_verified", "exit_failed", "end")
PER_HOUR = 36_000_000_000  # 100 ns units, DateTimeOffset.UtcTicks
MAX_TICK = 3155378975999999999


def ticks(iso):
    if not re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|[+-]\d\d:\d\d)", iso):
        raise ValueError("ISO timestamp with offset required")
    t = dt.datetime.fromisoformat(iso.replace("Z", "+00:00")).astimezone(dt.timezone.utc)
    last = re.search(r"\.\d{6}(\d)", iso)
    return ((t.toordinal()-1)*24*PER_HOUR + (t.hour*3600+t.minute*60+t.second)*10_000_000
            + t.microsecond*10 + (int(last[1]) if last else 0))


@dataclasses.dataclass(frozen=True)
class Proof:
    events: tuple
    full: bool

    def summary(self):
        counts = collections.Counter(kind for _, kind in self.events)
        return {"v": 1, "full": self.full, **{k: counts[k] for k in KINDS},
                "retry_us": next((u for u,k in self.events if k == "retry_ok"), None)}


def decode_proof(text):
    if not isinstance(text, str) or not 4 <= len(text) <= 136:
        raise ValueError("invalid proof length")
    data = base64.b64decode(text, validate=True)
    if base64.b64encode(data).decode() != text or len(data)<2 or data[0]!=1 or data[1] not in (0,1):
        raise ValueError("noncanonical or unsupported proof")
    body = data[2:]
    if len(body)%5 or len(body)>100:
        raise ValueError("invalid event framing")
    full = bool(data[1])
    events = []
    seen = set()
    last = 0
    for code, us in struct.iter_unpack("<BI", body):
        if not (1 <= code <= len(KINDS) and last <= us <= 120_000_000):
            raise ValueError("invalid event or relative timestamp")
        if 16 in seen or (7 in seen and code < 12):
            raise ValueError("event after terminal stage")
        if code in (12,13) and seen.intersection({12,13,14,15}):
            raise ValueError("ambiguous HTTPS")
        if code in (14,15) and (seen.intersection({13,14,15}) or (full and 12 not in seen)):
            raise ValueError("ambiguous exit")
        if seen.intersection({12,13,14,15}) and code<12:
            raise ValueError("transport after result")
        if full:
            has_initial = bool(seen.intersection({3,5,8,10}))
            if code in (3,5,8,10) and has_initial:
                raise ValueError("multiple initializations")
            if code in (4,6,9,11) and not has_initial:
                raise ValueError("retry without initialization")
            if code==7 and not seen.intersection({3,4}):
                raise ValueError("handshake without confirmed send")
            if code==12 and 7 not in seen:
                raise ValueError("HTTPS without handshake")
        events.append((us,KINDS[code-1]))
        seen.add(code)
        last=us
    if full and 16 not in seen:
        raise ValueError("missing end")
    return Proof(tuple(events),full)


def row_digest(raw):
    """Call on exactly one canonical primary journal line, before enrichment."""
    import hashlib
    raw = raw.removesuffix(b"\n")
    if not raw or b"\n" in raw or b"\r" in raw:
        raise ValueError("one LF-terminated or bare canonical row expected")
    return hashlib.sha256(raw).hexdigest().upper()


def read_stamps(lines):
    """Input is an iterator of original local ASCII lines, including LF."""
    result = collections.defaultdict(list)
    total=0
    for line in lines:
        total+=len(line)
        if total>4*1024*1024:
            return {}
        if len(line)>224 or not line.endswith(b"\n"):
            continue
        try:
            v, digest, stamp, text = line[:-1].decode("ascii").split("|")
            if (v!="1" or not re.fullmatch("[0-9A-F]{64}", digest)
                    or not re.fullmatch("[1-9][0-9]{0,18}", stamp) or int(stamp)>MAX_TICK):
                continue
            result[digest].append((int(stamp), decode_proof(text)))
        except ValueError:
            continue
    return dict(result)


@dataclasses.dataclass(frozen=True)
class Observation:
    stream: tuple
    key: str
    finished: int
    available: int
    result: str
    code: str
    handshake: bool
    digest: str | None

    @property
    def outcome(self):
        return {"ok":"success", "failed":"failure", "service":"failure", "plan":"planned",
                "skip":"missed", "admission":"missed", "disabled":"disabled",
                "os":"error", "socket_error":"error", "local_error":"error"}.get(self.result,"unknown")


def adapt(row, *, target, method, digest=None):
    """Target and method are caller-supplied opaque assignment/version slots.
    Never hash the redacted replay row to look up original telemetry.
    """
    if row["source"]!="awg-new" or row.get("kind","measurement")!="measurement":
        raise ValueError("only new AWG measurements")
    stream=tuple(row[k] for k in ("node","session","profile","role"))+(target,method)
    if not all(isinstance(v,str) and v for v in (*stream,row["round"])):
        raise ValueError("missing partition")
    if digest is not None and not re.fullmatch("[0-9A-F]{64}",digest):
        raise ValueError("digest")
    start,finish,available=(ticks(row[k]) for k in ("at","completed","available"))
    if not start<=finish<=available:
        raise ValueError("time order")
    result=classify(row)
    if row["code"]=="probe_error" and result=="unknown":
        result="local_error"
    e=row.get("evidence") or {}
    handshake=result=="ok" or e.get("stage") in ("awg_handshake_confirmed","https_verified")
    return Observation(stream,row["round"],finish,available,result,row["code"],handshake,digest)


def adapt_primary(raw, *, node, session, profile, role, target, method, round_label, available):
    """Project one canonical v2 journal line. Pass only pseudonyms as labels."""
    import json
    row=json.loads(raw)
    if row.get("version")!="2" or row.get("kind")!="measurement":
        raise ValueError("primary AWG v2 measurement required")
    digest=None if row["state"]=="skipped" else row_digest(raw)
    return adapt(dict(row,node=node,session=session,profile=profile,role=role,
                      round=round_label,available=available,completed=row["completedAt"]),
                 target=target,method=method,digest=digest)


def detail(p, stamps, now):
    """Independent drill-down for L6. Does not select a lamp state."""
    if p.available>now:
        raise ValueError("probe not available")
    attached=stamps.get(p.digest,()) if p.digest else ()
    candidates={proof for at,proof in attached if p.finished<=at<=now}
    proof=next(iter(candidates)) if len(candidates)==1 else None
    status="conflict" if len(candidates)>1 else "absent"
    if proof:
        s=proof.summary()
        status="full" if proof.full else "partial"
        if (p.outcome in ("planned","missed","disabled")
            or (p.outcome=="success" and (s["https_failed"] or s["exit_failed"]))
            or (proof.full and p.outcome=="success" and not (s["handshake"] and s["https_ok"] and s["exit_verified"]))
            or (proof.full and p.handshake and not s["handshake"])
            or (proof.full and not (s["https_failed"] or s["exit_verified"] or s["exit_failed"]))
            or (proof.full and not any(s[k] for k in ("initial_ok","initial_error","initial_short","initial_before_write_error")))
            or (p.code=="unexpected_egress" and proof.full and not s["exit_failed"])
            or (p.code in ("tls_failed","https_timeout","handshake_timeout","tcp_failed") and s["https_ok"])
            or (p.code=="handshake_timeout" and s["handshake"])
            or (p.outcome=="failure" and s["exit_verified"])):
            status="contradiction"
            proof=None
    s=proof.summary() if proof else {}
    retry=s.get("retry_ok")
    full=status=="full"
    return dict(outcome=p.outcome, result=p.result, code=p.code, coverage=status,
                handshake=p.handshake or bool(s.get("handshake")),
                initial_confirmed=True if s.get("initial_ok") else False if full else None,
                initial_error=next((k for k in ("initial_error","initial_short","initial_before_write_error") if s.get(k)),None),
                retry_error=True if (s.get("retry_error") or s.get("retry_short") or s.get("retry_before_write_error")) else False if full else None,
                retries=retry if full else None, observed_retries=retry, evidence=s,
                label=("Плановое ожидание" if p.outcome=="planned" else
                       "Проверка не выполнена" if p.outcome in ("missed","disabled") else
                       "Повторов " + str(retry) if full else
                       "Неполное наблюдение, подтверждено повторов " + str(retry) if proof else
                       "Нет данных о повторах"))


def windows(observations, stream, now_iso, stamps=None):
    now=ticks(now_iso)
    groups=collections.defaultdict(list)
    for p in observations:
        if p.stream==stream and p.available<=now:
            groups[p.key].append(p)
    result={}
    for hours in (1,6,24):
        start=now-hours*PER_HOUR
        c=collections.Counter(dict.fromkeys((
            "success","failure","unknown","error","planned","missed","disabled","conflict",
            "measured","no_retry","one_retry","many_retries","unmeasured","retry_without_initial_send",
            "with_send_error","initial_write_error","initial_short","initial_before_write_error",
            "partial","absent","contradiction","proof_conflict","handshakes"),0))
        secondary={key:{"with_retry":0,"measured":0} for key in ("handshake","failure")}
        details=[]
        for rows in groups.values():
            if not any(start<p.finished<=now for p in rows):
                continue
            p=rows[0]
            if any(dataclasses.replace(q,available=p.available)!=p for q in rows[1:]):
                c["conflict"]+=1
                continue
            d=detail(p, stamps or {}, now)
            details.append({"round":p.key,**d})
            c[p.outcome]+=1
            if p.outcome in ("planned","missed","disabled"):
                continue
            c["handshakes"]+=int(d["handshake"])
            if d["initial_error"] or d["retry_error"]:
                c["with_send_error"]+=1
            if d["initial_error"]:
                c["initial_write_error" if d["initial_error"]=="initial_error" else d["initial_error"]]+=1
            if d["coverage"]!="full":
                c["proof_conflict" if d["coverage"]=="conflict" else d["coverage"]]+=1
                if p.outcome=="success":
                    c["unmeasured"]+=1
                continue
            if not d["initial_confirmed"]:
                if p.outcome=="success":
                    c["retry_without_initial_send"]+=1
                continue
            for key,eligible in (("handshake",d["handshake"]),("failure",p.outcome=="failure")):
                if eligible:
                    secondary[key]["measured"]+=1
                    secondary[key]["with_retry"]+=int(d["retries"]>0)
            if p.outcome=="success":
                c["measured"]+=1
                c[("no_retry","one_retry","many_retries")[min(2,d["retries"])]]+=1
        c["with_retry"]=c["one_retry"]+c["many_retries"]
        for cohort in secondary.values():
            cohort["fraction"]=cohort["with_retry"]/cohort["measured"] if cohort["measured"] else None
        result[hours]={**c,"fraction":c["with_retry"]/c["measured"] if c["measured"] else None,
                       "display":f"{c['with_retry']}/{c['measured']}" if c["measured"] else "нет данных",
                       "secondary":secondary,"details":details}
    return result
