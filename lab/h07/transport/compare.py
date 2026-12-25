"""Cross-check only synthetic replies. No access to the operating journal."""
from pathlib import Path
import sys, json
from datetime import datetime, timezone, timedelta
lab=Path(__file__).resolve().parent.parent
sys.path[:0]=[str(lab/'windows'),str(lab/'retries')]
import retry_windows as w
import awg_retries as ref

run=Path(sys.argv[1])
def pairs(log):
    lines=(run/log).read_text(encoding="utf-8-sig").splitlines()
    assert "PASS" in lines
    records=[line.split("PAIR ")[1].split()[:4] for line in lines if "PAIR " in line]
    assert len(records)==11
    return {row[0]:row[1:] for row in records}
a,b=pairs("base.log"),pairs("candidate.log")
assert len(a)==11 and a==b
print("Matched exchange outcomes and echo request counts",len(a))
samples=[]
refs=[]
stamps={}
widths=[]
for d in sorted((run/"rounds").iterdir()):
    raw,=d.glob("specula-*.jsonl")
    stamp,=d.glob("awg-retry-*.log")
    blob=stamp.read_bytes()
    widths.append(len(blob))
    assert len(blob)<=256
    lines=w.read_stamps([blob])
    stamps.update(lines)
    data=raw.read_bytes()
    p=w.adapt_primary(data,node="lab",session="one",profile="test",role="test",
        target="memory",method="v1",round_label=d.name,available=json.loads(data)["completedAt"])
    samples.append(p)
    (avail,proof),=lines[p.digest]
    assert proof.full
    events=[]
    for us,k in proof.events:
        if k in ref.EVENTS: events.append((us,k))
        elif k.endswith(("_short","_before_write_error")):
            events.append((us,k.split("_")[0]+"_error"))
    evidence=ref.Evidence(tuple(events),True)
    check=evidence.summary()
    assert check["retry_ok"]=={"once":1,"twice":2,"timeout":2}.get(d.name,0)
    refs.append(ref.Probe("paired",d.name,p.finished//10000,avail//10000,
             p.outcome if p.outcome in ref.OUTCOMES else "unknown",evidence))
    print(d.name,p.outcome,check["retry_ok"],len(blob))
# Replays of the same experiment must not depend on today's wall clock.
now=(datetime(1,1,1,tzinfo=timezone.utc)+timedelta(microseconds=max(p.available_ms for p in refs)*1000+1000)).isoformat()
view=w.windows(samples,p.stream,now,stamps)
model=ref.windows(refs,"paired",w.ticks(now)//10000)
for hours,row in view.items():
    expected=model[hours]
    for k in ("success","failure","measured","with_retry","no_retry","one_retry",
              "many_retries","with_send_error","secondary","fraction"):
        assert expected[k]==row[k], (k,expected[k],row[k])
    assert row["display"]=="2/3"
    print(hours,row["display"],row["secondary"])
print("Longest supplemental row",max(widths))
# Exercise cancellation in the wire test above. A known cancellation is NOT
# a completed diagnostic attempt in this experiment.
clean=[p for p in samples if p.key!="cancel"]
eligible=w.windows(clean,p.stream,now,stamps)
expected=ref.windows([r for r in refs if r.probe_id!="cancel"],"paired",w.ticks(now)//10000)
for k,row in eligible.items():
    assert row["secondary"]==expected[k]["secondary"] and row["fraction"]==expected[k]["fraction"]
    print("uninterrupted",k,row["display"],row["secondary"])
(run/"eligible.json").write_text(json.dumps(eligible,ensure_ascii=False),encoding="utf-8")
