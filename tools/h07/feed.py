"""One object per line. stdin for the test feed or a normalized immutable export."""
import argparse, json, sys
from analysis7 import step, classify, dt, positive, NEW
from datetime import datetime, timezone


def analyze(lines, immediate=None, live=False):
    state, pending, done = {}, {}, set()
    for line in lines:
        r=json.loads(line)
        key=(r["node"],r["round"])
        if key in done:
            raise ValueError("closed or repeated round")
        if live:
            received=datetime.now(timezone.utc)
            if dt(r["available"])>received:
                raise ValueError("future input")
            ttl=r.get("timeout_s")
            if not positive(ttl) or (received-dt(r["completed"])).total_seconds()>min(ttl,30):
                raise ValueError("archive or expired input, no live alert")
            r["available"]=received.isoformat()
        if not dt(r["at"])<=dt(r["completed"])<=dt(r["available"]):
            raise ValueError("inconsistent time")
        last=state.get(key[0])
        if last and (dt(r["at"])<=last["end"] or dt(r["available"])<last["clock"]):
            raise ValueError("late observation, no retrospective alarm")
        if key[0] in pending and pending[key[0]][0]!=key:
            raise ValueError("unclosed round, send explicit close marker")
        batch=pending.setdefault(key[0],(key,[]))[1]
        if r["source"]!="close":
            if r["source"] not in (*NEW,"direct","working","server","windows") or any(
                p["source"]==r["source"] or any(p[k]!=r[k] for k in ("session","profile","role")) for p in batch):
                raise ValueError("overlap or mixed input")
            batch.append(r)
            if immediate and r["source"] in NEW and classify(r) in ("failed","service"):
                immediate(dict(kind="attempt_failure",source=r["source"],available=r["available"],code=r["code"]))
            if len(batch)<6:
                continue
        if len(batch)<6:
            for row in batch: row["incomplete"]=True
        state,out=step(state,batch)
        done.add(key)
        del pending[key[0]]
        yield from out
    if pending:
        raise ValueError("partial input at EOF")
