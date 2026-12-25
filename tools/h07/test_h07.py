import unittest, json
from datetime import datetime, timedelta, timezone
from analysis7 import step, classify, transfer, display, dt, NEW
from feed import analyze

def sample(j=0,k="awg-new",flag="ok",**kw):
    t=datetime(2026,1,1,tzinfo=timezone.utc)+timedelta(seconds=j*181)
    state,code,stage={
        "ok":("healthy","https_verified","https_verified"),
        "plan":("skipped","fresh_not_due",None),
        "skip":("skipped","peer_state_unverified",None),
        "uncertain":("unavailable","agent_inconclusive","outer_tcp_connected"),
        "limit":("unavailable","probe_timeout_unclassified",None),
        "os":("unavailable","os_denied",None),
        "service":("failed","http_status","outer_tcp_connected"),
        "timeout":("failed","handshake_timeout","udp_attempt"),
        "tcp":("failed","tcp_failed","tcp_attempt"),
        "tls":("failed","tls_failed","outer_tcp_connected"),
        "ssh":("healthy","ssh_sample",None)
    }[flag]
    ev=dict(stage=stage,path="physical" if k!="working" else "system")
    m={}
    if flag=="ok": ev.update(egress="verified"); m.update(http_status=200,https_ms=330)
    if flag=="ssh": m["ssh_ms"]=50
    if flag not in ("plan","skip","os","limit"):
        m.update(tx_bytes=0 if flag=="tcp" else 10,rx_bytes=10 if flag in ("ok","service","tls") else 0,attempts=1)
    r=dict(at=t.isoformat(),completed=(t+timedelta(seconds=1)).isoformat(),
           available=(t+timedelta(seconds=1)).isoformat(),source=k,state=state,code=code,
           node="n",session="s",role="r",profile="p",round=str(j),gap_s=360,control_s=180,
           fresh_s=300,timeout_s=15,metrics=m,evidence=ev)
    r.update(kw)
    return r


def runseq(flags):
    state={}
    out=[]
    for i,f in enumerate(flags):
        state,v=step(state,[sample(i,flag=f)])
        out.extend(v)
    return out


class TestReplay(unittest.TestCase):
    def test_schedule(self):
        v=runseq(["timeout","plan","timeout","plan","timeout","plan","ok"])
        self.assertEqual([x["streak"] for x in v],[1,1,2,2,3,3,0])
        self.assertEqual([x["events"] for x in v if x["events"]],[["first_failure"],["sustained"],["recovered"]])
        self.assertEqual(v[1]["display_at"],v[0]["completed"])
        self.assertIsNone(v[1]["https"])
        self.assertIsNone(display(v[1],dt(v[1]["valid_until"])+timedelta(seconds=1)))
    def test_boundary(self):
        a,_=step({},[sample(flag="timeout")])
        for arg in ("node","profile","role","session","boundary"):
            _,v=step(a,[sample(1,flag="timeout",**{arg:"changed"})])
            self.assertEqual(v[0]["streak"],1)
        self.assertEqual(step(a,[sample(5,flag="timeout")])[1][0]["streak"],1)
        self.assertEqual(step(a,[sample(1,flag="plan",boundary=True)])[1][0]["display"],None)
    def test_due(self):
        a=runseq(["timeout","plan","plan","timeout"])
        self.assertEqual(a[2]["events"],["overdue"])
        self.assertEqual(a[3]["streak"],1)
    def test_omitted(self):
        a,_=step({},[sample(flag="timeout")])
        b,_=step(a,[sample(1,"working")])
        self.assertEqual(step(b,[sample(2,flag="timeout")])[1][0]["streak"],1)
    def test_unknown(self):
        for f in ("skip","uncertain","os","limit"):
            v=runseq(["timeout",f,"plan","timeout"])
            self.assertEqual(v[-1]["incident"],v[0]["incident"])
            self.assertEqual(v[-1]["streak"],1)
            self.assertIsNone(v[2]["display"])
    def test_unverified_success(self):
        a,_=step({},[sample(flag="timeout")])
        r=sample(1);del r["evidence"]["egress"]
        v=step(a,[r])[1][0]
        self.assertTrue(v["incident"])
        self.assertEqual(v["result"],"unknown")
    def test_layers(self):
        self.assertEqual(classify(sample(flag="os")),"os")
        self.assertEqual(classify(sample(flag="skip")),"admission")
        self.assertEqual(classify(sample(flag="limit")),"unknown")
        for flag,problem in [("tcp","TCP"),("tls","TLS"),("uncertain","agent_inconclusive")]:
            v=step({},[sample(k="xray-new",flag=flag)])[1][0]
            self.assertEqual(v["problem"],problem)
            self.assertIsNone(v["internal_xray"])
            self.assertEqual("внешний TCP" in v["stages"],flag!="tcp")
    def test_service(self):
        rows=[sample(k=k,flag="service") for k in ("working","direct","xray-new")]
        # Independent side traffic remains present even when echo fails.
        rows[0]["tunnel_traffic"]=True
        a=step({},rows)[1]
        self.assertTrue(all(v["result"]=="service" and "strict_divergence" not in v["events"] for v in a))
        self.assertTrue(a[0]["other_traffic"])
    def test_strict(self):
        q=[sample(k="working"),sample(k="direct"),sample(k="server",flag="ssh"),
           sample(flag="timeout",same_service=True,same_direction=True,same_protocol=True,phase_match=True)]
        self.assertIn("strict_divergence",step({},q)[1][-1]["events"])
        q[-1]["same_service"]=False
        self.assertIn("limited_comparison",step({},q)[1][-1]["events"])
        q[-1]["same_service"]=True
        q[2]["evidence"]["path"]="system"
        self.assertIn("limited_comparison",step({},q)[1][-1]["events"])
        q[1]=sample(k="direct",flag="os")
        self.assertIn("first_failure",step({},q)[1][-1]["events"])
    def test_remote(self):
        r=sample(attempt_ref="local")
        proof=lambda:step({},[r])[1][0]["server"]
        self.assertIsNone(proof()["seen"])
        r["server_fact"]=dict(attempt_ref="local",node="n",scope=["s","p","r"],source=r["source"],seen=True,sent=False,available=r["completed"],to=r["completed"],**{"from":r["at"]})
        self.assertEqual(proof(),dict(seen=True,sent=False))
        r["server_fact"]["available"]=sample(1)["available"]
        self.assertIsNone(proof()["sent"])
        r["server_fact"].update(available=r["available"],attempt_ref="other")
        self.assertIsNone(proof()["sent"])
    def test_live(self):
        stream=[sample(flag="timeout"),sample(k="windows"),sample(k="direct"),sample(k="working"),sample(k="server",flag="ssh"),sample(k="xray-new")]
        lines=[json.dumps(r) for r in stream]
        alerts=[]
        def parts():
            yield lines[0]
            self.assertEqual(len(alerts),1)
            yield from lines[1:]
        self.assertEqual(list(analyze(parts(),alerts.append)),list(analyze(lines)))
        with self.assertRaises(ValueError):list(analyze(lines,live=True))
        now=datetime.now(timezone.utc)-timedelta(seconds=1)
        fresh=[json.dumps(dict(r,at=(now-timedelta(seconds=1)).isoformat(),completed=now.isoformat(),
                              available=now.isoformat())) for r in stream]
        live=[]
        self.assertEqual(len(list(analyze(fresh,live.append,live=True))),4)
        self.assertEqual([x["kind"] for x in live],["attempt_failure"])
        with self.assertRaises(ValueError):list(analyze(lines+lines))
        with self.assertRaises(ValueError):list(analyze(lines[:3]))
    def test_late(self):
        st,_=step({},[sample(3)])
        with self.assertRaises(ValueError):step(st,[sample(0,available=sample(4)["available"])])
        with self.assertRaises(ValueError):step({},[sample(),sample()])
    def test_stream(self):
        self.assertEqual(transfer(True,1000,[(1,100)],5,2),"stalled")
        self.assertEqual(transfer(True,100,[(1,100)],5,2),"ok")
        self.assertEqual(transfer(True,1000,[(1,100),(4,900)],5,2),"slow")
        self.assertEqual(transfer(True,1000,[],5,2),"silent")
    def test_latency(self):
        st={}
        for i in range(12): st,_=step(st,[sample(i)])
        r=sample(12);r["metrics"]["https_ms"]=3500
        self.assertEqual(step(st,[r])[1][0]["events"],["slow"])

    def test_expired_after_plan(self):
        a,_=step({},[sample(flag="timeout")])
        b,_=step(a,[sample(1,flag="plan")])
        r=sample(3,flag="timeout")
        r["at"]=(dt(r["at"])-timedelta(seconds=3)).isoformat()
        v=step(b,[r])[1][0]
        self.assertEqual(v["streak"],1)
        self.assertIn("overdue",v["events"])
    def test_no_fake_https(self):
        r=sample(k="xray-new",flag="tcp")
        for value in (0,10000):
            r["metrics"]["https_ms"]=value
            self.assertIsNone(step({},[r])[1][0]["https"])

    def test_wait_ttl(self):
        v=runseq(["ok","plan"])
        self.assertEqual((dt(v[1]["valid_until"])-dt(v[1]["completed"])).total_seconds(),195)
        st,_=step({},[sample(flag="timeout")])
        self.assertIsNone(step(st,[sample(1,flag="plan",control_s=60)])[1][0]["display"])

    def test_explicit_partial_does_not_close_incident(self):
        def batch(i,flag):
            return [sample(i,flag=flag),sample(i,"working"),sample(i,"windows"),
                    sample(i,"direct"),sample(i,"server","ssh"),sample(i,"xray-new")]
        rows=batch(0,"timeout")+[sample(1,"working"),sample(1,"close")]+batch(2,"timeout")
        v=[r for r in analyze(map(json.dumps,rows)) if r["source"]=="awg-new"]
        self.assertEqual(len(v),2)
        self.assertEqual(v[0]["incident"],v[1]["incident"])
        self.assertEqual(v[1]["streak"],1)
    def test_cross_node_server_fact_and_local_error(self):
        r=sample(attempt_ref="local")
        r["server_fact"]=dict(attempt_ref="local",node="other",scope=["s","p","r"],source=r["source"],
             seen=True,sent=True,available=r["completed"],to=r["completed"],**{"from":r["at"]})
        v=step({},[r])[1][0]
        self.assertEqual(v["server"],dict(seen=None,sent=None))
        self.assertTrue(v["client_received"])
        r=sample(k="direct",flag="os",code="probe_error",evidence={"exception_type":"SocketException"})
        self.assertEqual(classify(r),"socket_error")
    def test_conflicting_controls_do_not_hide_observed_failure(self):
        r=sample(k="xray-new",flag="tcp")
        rows=[sample(k="working"),sample(k="direct",flag="service"),r]
        v=step({},rows)[1][-1]
        self.assertEqual(v["events"],["first_failure","limited_comparison"])
        self.assertFalse(v["controls"])
        self.assertIsNone(v["transport"])
