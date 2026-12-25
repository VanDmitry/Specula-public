"""Fixed snapshots. Live evidence is deliberately kept in its own time series."""
import json
from pathlib import Path
import sys
import retry_windows as w

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"retries"))
import awg_retries as reference


def snapshot(name, source, as_of):
    output=Path(__file__).resolve().parents[4]/"windows"
    facts=[json.loads(line) for line in source.read_text(encoding="utf-8").splitlines()]
    rows=[r for r in facts if r["source"]=="awg-new"]
    probes=[w.adapt(r,target="historical-"+name,method="AWG-"+r["app_version"]) for r in rows]
    stream,={p.stream for p in probes}
    if sum(bool(r.get("boundary")) for r in rows)!=1:
        raise ValueError("split continuity boundaries before replay")
    actual=w.windows(probes,stream,as_of)
    expected=reference.windows([reference.Probe("AWG",p.key,p.finished//10000,
        p.available//10000,p.outcome) for p in probes],"AWG",w.ticks(as_of)//10000)
    timings={r["round"]:(m["awg_handshake_us"]-m["awg_write_begin_us"])/1000
             for r in rows if (m:=r["metrics"]).get("awg_handshake_us")}
    matches=0
    for hours,fields in expected.items():
        a=actual[hours]
        for field,value in fields.items():
            if a[field]!=value:
                raise ValueError(f"{hours}h disagrees on {field}")
            matches+=1
        for item in a["details"]:
            item["elapsed_to_handshake_ms"]=timings.get(item["round"])
        a["successful_handshakes_over_5s"]=sum(item["outcome"]=="success" and
            (item["elapsed_to_handshake_ms"] or 0)>5000 for item in a["details"])
        print(name,hours,"h", {k:a[k] for k in ("success","measured","with_retry","display","unknown",
            "failure","planned","missed","successful_handshakes_over_5s")})
        if a["fraction"] is not None or any(c["fraction"] is not None for c in a["secondary"].values()):
            raise ValueError("unexpected historical retry coverage")
    print("matched reference fields",matches)
    report={"as_of":as_of,"start":min(r["at"] for r in rows),
            "end":max(r["completed"] for r in rows),
            "assumption":"Separate historical AWG epoch, no counter, no extrapolated missing attempts",
            "windows":actual}
    (output/(name+".json")).write_text(json.dumps(report,ensure_ascii=False,indent=2)+"\n",encoding="utf-8")


if __name__=="__main__":
    base=Path(__file__).resolve().parents[4]
    snapshot("historical",base.parent/"data/facts.jsonl","2026-12-19T09:53:00+03:00")
    snapshot("separate-1008",base/"windows/live-1008.jsonl","2026-12-19T10:08:09.475+03:00")
