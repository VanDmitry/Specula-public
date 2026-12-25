import base64
import dataclasses
import json
from pathlib import Path
import struct
import sys
import unittest

import retry_windows as w

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"retries"))
import awg_retries as reference

NOW="2026-12-19T09:53:00+03:00"
T=w.ticks(NOW)
H=w.PER_HOUR
D="A"*64
OK=(3,7,12,14,16)


def text(*codes, full=True):
    return base64.b64encode(bytes([1,int(full)])+b"".join(
        struct.pack("<BI",k,i*1000) for i,k in enumerate(codes))).decode()


def stamp(*codes, full=True, at=T, digest=D):
    return f"1|{digest}|{at}|{text(*codes,full=full)}\n".encode()


def probe(**changes):
    p=w.Observation(("N","S","P","R","A","v1"),"Q",T-100,T,"ok","https_verified",True,D)
    return dataclasses.replace(p,**changes)


def hour(*lines, p=None):
    item=p or probe()
    return w.windows([item],item.stream,NOW,w.read_stamps(lines))[1]


class WindowTests(unittest.TestCase):
    def test_strict_envelope(self):
        for item in ("", "AQF=", "AQE=", "AQIAA==",text(*OK)+"=",text(*OK)+"\n",
                     text(17),text(0),text(16,3),text(3,7,1,16),text(3,3,16),
                     text(4,16),text(7,16),text(3,7,14,16),text(3,7,13,14,16),
                     text(3,7,12,14,15,16),text(*([1]*20+[16]))):
            with self.subTest(item=item), self.assertRaises(ValueError):
                w.decode_proof(item)
        self.assertTrue(w.decode_proof(text(*([1]*19+[16]))).full)
        self.assertFalse(w.decode_proof(text(full=False)).full)

    def test_invalid_times(self):
        for a,b in [(100,99),(1,120000001)]:
            data=struct.pack("<BB B I B I",1,1,3,a,16,b)
            with self.assertRaises(ValueError):
                w.decode_proof(base64.b64encode(data).decode())
        with self.assertRaises(ValueError):
            w.ticks("2026-12-19T09:53:00")

    def test_digest_and_lf(self):
        self.assertEqual(w.row_digest(b"abc"),w.row_digest(b"abc\n"))
        with self.assertRaises(ValueError):
            w.row_digest(b"a\nb\n")
        for line in (stamp(*OK)[:-1], stamp(*OK).replace(b"\n",b"\r\n"),
                     stamp(*OK).lower(),stamp(*OK,at=T-101),stamp(*OK,digest="B"*64)):
            self.assertEqual(hour(line)["measured"],0)

    def test_late_conflict_does_not_change_success(self):
        a,b=stamp(*OK),stamp(3,4,7,12,14,16,at=T+1)
        self.assertEqual(hour(a,a,b)["no_retry"],1)
        late=w.windows([probe()],probe().stream,"2026-12-19T09:53:00.0000001+03:00",
                       w.read_stamps([a,b]))[1]
        self.assertEqual((late["proof_conflict"],late["success"],late["unmeasured"]),(1,1,1))
        self.assertIsNone(late["fraction"])

    def test_primary_binding(self):
        raw=json.dumps(dict(source="awg-new",version="2",kind="measurement",state="healthy",
            code="https_verified",at="2026-12-19T09:52:45+03:00",completedAt=NOW,
            evidence=dict(stage="https_verified",path="physical",egress="verified"),
            metrics=dict(attempts=1,tx_bytes=10,rx_bytes=20,http_status=200,https_ms=100))).encode()
        q=w.adapt_primary(raw,node="N",session="S",profile="P",role="R",target="T",method="M",
                          round_label="round",available=NOW)
        self.assertEqual(hour(stamp(*OK,digest=w.row_digest(raw)),p=q)["no_retry"],1)
        self.assertEqual(hour(stamp(*OK,digest=w.row_digest(raw+b" ")),p=q)["measured"],0)
        with self.assertRaises(ValueError):
            w.detail(q,{},T-1)

    def test_partial_is_lower_bound_only(self):
        q=hour(stamp(4,full=False))
        self.assertEqual(q["details"][0]["observed_retries"],1)
        self.assertIsNone(q["details"][0]["retries"])
        self.assertEqual(q["partial"],1)
        self.assertEqual(q["display"],"нет данных")

    def test_short_error_before_write(self):
        for key,code in (("initial_write_error",5),("initial_short",8),("initial_before_write_error",10)):
            a=hour(stamp(code,4,7,12,14,16))
            self.assertEqual((a[key],a["retry_without_initial_send"],a["measured"]),(1,1,0))
            b=hour(stamp(code,13,16),p=probe(code="agent_invalid_reply",result="agent",handshake=False))
            self.assertEqual((b[key],b["unknown"],b["failure"]),(1,1,0))
        for code in (6,9,11):
            a=hour(stamp(3,code,7,12,14,16))
            self.assertEqual((a["with_send_error"],a["no_retry"]),(1,1))

    def test_missing_and_contradiction(self):
        self.assertEqual(hour()["absent"],1)
        for codes in [(3,13,16),(3,7,12,15,16),(3,7,16)]:
            a=hour(stamp(*codes))
            self.assertEqual((a["contradiction"],a["measured"],a["success"]),(1,0,1))

    def test_stream_and_late_record_boundaries(self):
        p=probe()
        others=[]
        for i in range(len(p.stream)):
            key=list(p.stream)
            key[i]="different"
            others.append(probe(stream=tuple(key)))
        current=[probe(finished=T-j,available=T,key=str(j)) for j in (0,H-1,H,6*H,24*H)]
        q=w.windows(current+others+[probe(available=T+1)],p.stream,NOW)
        self.assertEqual([x["success"] for x in q.values()],[2,3,4])

    def test_conflicting_base_rows(self):
        a,b=probe(),probe(result="unknown",handshake=False)
        self.assertEqual(w.windows([a,a],a.stream,NOW)[1]["success"],1)
        self.assertEqual(w.windows([b,a],a.stream,NOW)[1]["conflict"],1)

    def test_h07_outcomes(self):
        src=dict(source="awg-new",round="x",at=NOW,completed=NOW,available=NOW,node="N",session="S",role="R",profile="P")
        for state,code,outcome in [("skipped","peer_state_unverified","missed"),
                                   ("skipped","fresh_not_due","planned"),
                                   ("unavailable","probe_timeout_unclassified","unknown"),
                                   ("unavailable","probe_error","error"),
                                   ("unavailable","unconfigured","disabled")]:
            p=w.adapt(dict(src,state=state,code=code),target="A",method="M")
            self.assertEqual(p.outcome,outcome)
        for override in (dict(source="xray-new"),dict(available="2026-12-19T00:00:00Z")):
            with self.assertRaises(ValueError):
                w.adapt(dict(src,**override),target="A",method="M")

    def test_better_first_attempt_share_can_hide_fewer_successes(self):
        rows=[probe(key="a"),probe(key="b",digest="B"*64,finished=T-H),
              probe(key="c",digest="C"*64,result="failed",code="handshake_timeout",handshake=False)]
        proofs=w.read_stamps([stamp(*OK),stamp(3,4,7,12,14,16,digest="B"*64),
                              stamp(3,4,13,16,digest="C"*64)])
        a=w.windows(rows,probe().stream,NOW,proofs)
        self.assertEqual((a[1]["success"],a[1]["fraction"],a[1]["failure"]),(1,0,1))
        self.assertEqual((a[6]["success"],a[6]["fraction"],a[6]["failure"]),(2,0.5,1))
        self.assertEqual(a[1]["secondary"]["failure"]["fraction"],1)

    def test_oracle_equivalence(self):
        # The independent oracle understands only codes 1..7.
        fixtures=[
            ("ok",OK),("ok",(3,1,2,7,12,14,16)),("ok",(3,1,4,7,12,14,16)),
            ("ok",(3,1,4,4,7,12,14,16)),("ok",(5,4,7,12,14,16)),
            ("ok",(3,6,7,12,14,16)),("ok",None),("failed",(3,4,7,13,16)),
            ("failed",(3,4,13,16)),("unknown",None),("plan",None),("skip",None),
            ("ok",(4,)),("ok",(3,4,7,12,14,16))]
        ours,oracle,lines=[],[],[]
        for n,(result,codes) in enumerate(fixtures):
            key=str(n)
            digest=f"{n:064X}"
            finished=T-(n%4)*H
            available=T+(n==13)*10_000
            p=probe(key=key,digest=digest,result=result,finished=finished,available=available,
                    handshake=result=="ok" or 7 in (codes or ()))
            proof=None
            if codes:
                lines.append(stamp(*codes,digest=digest,full=n!=12))
                events=tuple((i*1000,w.KINDS[k-1]) for i,k in enumerate(codes) if k<=7)
                proof=reference.Evidence(events,n!=12)
            oracle.append(reference.Probe("A",key,finished//10000,available//10000,p.outcome,proof))
            ours.append(p)
        actual=w.windows(ours,probe().stream,NOW,w.read_stamps(lines))
        expected=reference.windows(oracle,"A",T//10000)
        for hours,fields in expected.items():
            for field,value in fields.items():
                with self.subTest(hours=hours,field=field):
                    self.assertEqual(actual[hours][field],value)


if __name__=="__main__":
    unittest.main()
