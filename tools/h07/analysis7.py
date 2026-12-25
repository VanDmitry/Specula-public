"""Only normalized local observations. No network or operational controls."""
from datetime import datetime, timedelta, timezone
from statistics import median
from math import isfinite
from copy import deepcopy

VERSION = "H07.2.0"
NEW = ("awg-new", "xray-new")
LANES = ("working", "direct") + NEW
MSK = timezone(timedelta(hours=3))


def dt(s):
    t = datetime.fromisoformat(s)
    if t.tzinfo is None:
        raise ValueError("timezone required")
    return t


def ms(t):
    return t.astimezone(MSK).isoformat(timespec="milliseconds")


def positive(x):
    return type(x) in (float, int) and isfinite(x) and x > 0


def classify(r):
    s, c, k = r["state"], r["code"], r["source"]
    e, m = r.get("evidence") or {}, r.get("metrics") or {}
    stage = e.get("stage")
    if s == "skipped" and c == "fresh_not_due" and k in NEW:
        return "plan"
    if e.get("local_denied") or c in ("local_connect_denied","socket_access_denied","os_denied"):
        return "os"
    if c in ("peer_state_unverified","peer_busy","awg_idle_unverified","peer_state_unknown","awg_peer_unknown"):
        return "admission"
    if k=="xray-new" and s=="failed" and c in ("tcp_timeout","tcp_refused") and stage=="tcp_attempt" and str(e.get("agent_version","")).startswith("1-xray-fin01/") and m.get("attempts")==1 and m.get("tx_bytes")==m.get("rx_bytes")==0 and e.get("path")=="physical":
        return "failed"
    if s == "skipped":
        return "skip"
    if c=="unconfigured": return "disabled"
    if c=="probe_error" and e.get("exception_type")=="SocketException": return "socket_error"
    if s == "unavailable":
        return "agent" if c.startswith("agent_") else "unknown"
    if k == "server":
        return "metrics" if s=="healthy" and c=="ssh_sample" and positive(m.get("ssh_ms")) else "unknown"
    if k not in LANES:
        return "other"
    tx, rx = positive(m.get("tx_bytes")), positive(m.get("rx_bytes"))
    if k in NEW and (m.get("attempts")!=1 or e.get("path")!="physical"):
        return "unknown"
    if s == "healthy" and c=="https_verified" and e.get("egress")=="verified" and m.get("http_status")==200 and positive(m.get("https_ms")):
        if k not in NEW or (stage=="https_verified" and tx and rx):
            return "ok"
    if s!="failed" or e.get("egress")=="verified":
        return "unknown"
    if k in NEW:
        valid = (
            (k=="awg-new" and stage=="udp_attempt" and c=="handshake_timeout" and tx)
            or (k=="awg-new" and stage=="awg_handshake_confirmed" and tx and rx and
                c in ("tls_failed","http_status","unexpected_https_body","https_timeout","tcp_failed"))
            or (k=="xray-new" and stage=="tcp_attempt" and m.get("tx_bytes")==m.get("rx_bytes")==0 and c=="tcp_failed")
            or (k=="xray-new" and stage=="outer_tcp_connected" and tx and
                (c=="proxy_no_data" or (rx and c in ("tls_failed","http_status","unexpected_https_body","unexpected_egress"))))
            or (stage=="https_verified" and c=="unexpected_egress" and tx and rx))
        if not valid:
            return "unknown"
    if c in ("http_status","unexpected_https_body","unexpected_egress"):
        return "service"
    return "failed" if c in ("handshake_timeout","tcp_failed","tcp_timeout","tls_timeout","tls_failed","http_timeout","https_timeout","proxy_no_data","dns_failed") else "unknown"


def stages(r, result):
    e, m = r.get("evidence") or {}, r.get("metrics") or {}
    k, c = r["source"], r["code"]
    tag = e.get("stage")
    path = []
    def delta(a,b):
        x,y=m.get(a),m.get(b)
        if positive(x) and positive(y) and x<=y:
            return (y-x)/1000
    tcp, hs = m.get("tcp_ms"), None
    if k=="awg-new":
        tcp=None
        hs=delta("awg_write_begin_us","awg_handshake_us")
        if positive(m.get("tx_bytes")): path.append("отправка UDP")
        if positive(m.get("rx_bytes")): path.append("ответ")
        if hs is not None or tag=="awg_handshake_confirmed" or result=="ok": path.append("рукопожатие AWG")
    elif k=="xray-new":
        tcp=delta("xray_tcp_begin_us","xray_tcp_connected_us")
        if tcp is not None or tag=="outer_tcp_connected" or result=="ok": path.append("внешний TCP")
        if positive(m.get("tx_bytes")): path.append("отправка")
        if positive(m.get("rx_bytes")): path.append("приём")
    elif k in LANES:
        if positive(tcp): path.append("TCP")
        if positive(m.get("negotiation_ms")): path.append("согласование")
    if k in LANES and (result=="ok" or m.get("http_status")): path.extend(["TLS","HTTP"])
    if result=="ok": path.append("выход HTTPS")
    if result=="metrics": path.append("метрики SSH")
    problem={"handshake_timeout":"рукопожатие","tcp_failed":"TCP","tcp_timeout":"TCP",
             "tls_failed":"TLS","tls_timeout":"TLS","https_timeout":"HTTPS, стадия неизвестна",
             "proxy_no_data":"обмен после TCP","unexpected_egress":"выход","http_status":"ответ службы",
             "unexpected_https_body":"тело ответа","http_timeout":"HTTP","dns_failed":"DNS"}
    return dict(stages=path,last=path[-1] if path else None,
                problem=None if result in ("plan","ok","metrics") else problem.get(c,c),
                tcp=tcp,handshake=hs,negotiation=m.get("negotiation_ms"),
                https=m.get("https_ms") if result=="ok" else None,internal_xray=None,
                transport_stage_at=m.get("awg_write_begin_us" if k=="awg-new" else "xray_tcp_begin_us") if k in NEW else None,
                large_transfer="длительный обмен не проверялся")


def correlate(r, now):
    # A missing log is never negative evidence.
    a=r.get("server_fact") or {}
    valid=(r.get("attempt_ref") and a.get("attempt_ref")==r["attempt_ref"]
           and a.get("node")==r["node"] and a.get("source")==r["source"]
           and a.get("scope")==[r["session"],r["profile"],r["role"]]
           and dt(a["available"])<=now and dt(a["from"])<=dt(r["at"])<=dt(r["completed"])<=dt(a["to"]))
    return {k:a.get(k) if valid else None for k in ("seen","sent")}


def alternatives(rows):
    # Context, not attribution. Never infer host rules or NAT from elapsed time.
    def evidence(k):
        return rows.get(k,{}).get("evidence") or {}
    return dict(dns=evidence("windows").get("dns_status"),
                direct=rows.get("direct",{}).get("code"),
                working=rows.get("working",{}).get("code"),
                ssh=rows.get("server",{}).get("code"),ssh_path=evidence("server").get("path"),
                load=(rows.get("server",{}).get("metrics") or {}).get("load_1m"),
                nat=None,firewall=None)


def step(previous, batch):
    """Pure transition for one complete or explicitly closed partial round."""
    if not batch:
        raise ValueError("empty")
    first=batch[0]
    identity=lambda r: tuple(r[x] for x in ("node","session","profile","role","round"))
    keys=identity(first)
    if not all(keys) or any(identity(r)!=keys or not(dt(r["at"])<=dt(r["completed"])<=dt(r["available"])) for r in batch):
        raise ValueError("mixed context or invalid times")
    rows={r["source"]:r for r in batch}
    if len(batch)!=len(rows): raise ValueError("duplicate lane")
    start=min(dt(r["at"]) for r in batch)
    end=max(dt(r["completed"]) for r in batch)
    now=max(dt(r["available"]) for r in batch)
    past=previous.get(keys[0])
    if past and (now<past["clock"] or start<=past["end"]):
        raise ValueError("late or replayed round")
    gap=first.get("gap_s")
    boundary=(not past or past["context"]!=keys[:-1] or any(r.get("boundary") for r in batch)
              or any(past["schedule"]!=tuple(r.get(k) for k in ("control_s","timeout_s","fresh_s")) for r in batch)
              or not positive(gap) or (start-past["end"]).total_seconds()>gap)
    lanes={} if boundary else deepcopy(past["lanes"])
    out=[]
    working=rows.get("working")
    good=working and classify(working)=="ok"
    direct=rows.get("direct")
    ssh=rows.get("server")
    controls=bool(direct and classify(direct)=="ok" and direct["evidence"].get("path")=="physical"
                  and ssh and classify(ssh)=="metrics" and ssh["evidence"].get("path")=="physical")
    for k in LANES:
        st=lanes.setdefault(k,dict(streak=0,opened=None,sustained=False,hist=[],held=None))
        r=rows.get(k)
        if not r:
            st.update(streak=0,held=None)
            continue
        result=classify(r)
        ev=[]
        detail=stages(r,result)
        if st["held"] and start>st["held"]["expiry"]:
            st.update(streak=0,held=None)
            ev.append("overdue")
        if result=="plan":
            if r.get("incomplete"):
                st.update(streak=0,held=None)
            if not st["held"]:
                st["streak"]=0
            if st["held"] and (start>=st["held"]["due"] or now>st["held"]["expiry"]):
                st.update(held=None,streak=0)
                ev.append("overdue")
        elif result in ("failed","service"):
            st["streak"]+=1
            if not st["opened"]:
                st["opened"]=ms(now)
                ev.append("first_failure")
            if st["streak"]==3 and not st["sustained"]:
                st["sustained"]=True
                ev.append("sustained")
        elif result=="ok":
            if st["opened"]: ev.append("recovered")
            st.update(streak=0,opened=None,sustained=False)
            h=st["hist"]
            if len(h)>=12:
                base=median(h)
                if detail["https"]>base+max(25,6*1.4826*median(abs(x-base) for x in h)):
                    ev.append("slow")
            st["hist"]=(h+[detail["https"]])[-72:]
        else:
            st.update(streak=0,held=None)
        if result in ("failed","service","ok"):
            control,timeout,fresh=(r.get(i) for i in ("control_s","timeout_s","fresh_s"))
            if not all(positive(x) for x in (control,timeout,fresh)):
                st["held"]=None
            else:
                due=end+timedelta(seconds=fresh if k in NEW else control)
                expiry=due+timedelta(seconds=(control if k in NEW else 0)+timeout)
                st["held"]=dict(due=due,expiry=expiry,at=r["completed"],result=result)
        held=st["held"]
        if held and r.get("incomplete"): held=None
        if held:
            # L6: no new attempt on a planned wait. Require the next
            # control round before showing this state any longer.
            until=min(held["expiry"],end+timedelta(seconds=first["control_s"]+first["timeout_s"]))
            if now>until: held=None
        # Strict H07 needs actual phase alignment and proof of equivalence, never just a shared round.
        linked=bool(k in NEW and good and r.get("same_service") is True
                    and r.get("same_direction") is True and r.get("same_protocol") is True
                    and r.get("phase_match") is True)
        if k in NEW and result in ("failed","service") and good:
            ev.append("strict_divergence" if controls and linked and result=="failed" else "limited_comparison")
        out.append(dict(version=VERSION,node=keys[0],session=keys[1],profile=keys[2],role=keys[3],
            round=keys[4],source=k,at=r["at"],completed=r["completed"],available=ms(now),
            code=r["code"],result=result,events=ev,streak=st["streak"],incident=st["opened"],
            valid_until=ms(until) if held else None,
            display_at=held["at"] if held else None,display=held["result"] if held else None,
            controls=controls,matched=linked,server=correlate(r,now),
            path=(r.get("evidence") or {}).get("path"),
            configured=r.get("target_role"),transport=r.get("observed_transport_role"),
            exit_role=r.get("verified_egress_role"),control_target=r.get("control_role"),
            egress=(r.get("evidence") or {}).get("egress")=="verified",
            tx=(r.get("metrics") or {}).get("tx_bytes"),rx=(r.get("metrics") or {}).get("rx_bytes"),
            other_traffic=r.get("tunnel_traffic"),reason_check=alternatives(rows),
            client_received=True if result=="ok" or positive((r.get("metrics") or {}).get("rx_bytes")) else None,
            **detail))
    return {**previous,keys[0]:dict(context=keys[:-1],end=end,clock=now,lanes=lanes,
                 schedule=tuple(first.get(k) for k in ("control_s","timeout_s","fresh_s")))},out

def transfer(handshake, expected, chunks, deadline, budget):
    """Fixture with an injected clock. No socket, file or sleeps."""
    if not handshake: return "connect_failed"
    total=0
    last=0
    for at,size in chunks:
        if at<last or size<=0: raise ValueError("invalid timeline")
        if at>deadline: break
        total+=size
        last=at
        if total>=expected: return "slow" if last>budget else "ok"
    return "stalled" if total else "silent"


def display(record, now):
    if not record.get("display_at") or now>dt(record["valid_until"]):
        return None
    return record["display"]
