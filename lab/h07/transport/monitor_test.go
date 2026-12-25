//go:build h07

package main

import (
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"testing"
)

func monitor(b *singleBind) { b.trace = newTrace() }
func finishMonitor(t *testing.T, b *singleBind, r *result, mode string) {
	p := b.trace.proof(*r)
	r.RetryProof = p
	t.Log("TRACE", mode, base64.StdEncoding.EncodeToString(p))
	exit := 0
	var wire any = r
	if r.Sent == 0 {
		exit = 5
		wire = struct{ RetryProof []byte }{p}
	}
	msg, e := json.Marshal(wire)
	if e != nil {
		t.Fatal("marshal")
	}
	t.Log("WIRE", mode, exit, string(msg))
	if len(p) < 2 || len(p) > 102 || p[0] != 1 || p[1] != 1 {
		t.Fatal("trace coverage")
	}
	var count [17]int
	var last uint32
	for i := 2; i < len(p); i += 5 {
		count[p[i]]++
		at := binary.LittleEndian.Uint32(p[i+1:])
		if at < last {
			t.Error("event order")
		}
		last = at
	}
	expected := map[string]int{"once": 1, "twice": 2, "timeout": 2}[mode]
	if count[4] != expected || count[1] != expected {
		t.Errorf("repeat/timer count %v", count)
	}
	if count[3]+count[5]+count[8]+count[10] != 1 || count[16] != 1 || (count[7] == 1) != r.Handshake || (count[14] == 1) != (r.Code == "verified") {
		t.Errorf("phase counts %v", count)
	}
	if mode == "short" && count[8] != 1 || mode == "write" && count[5] != 1 || mode == "before" && count[10] != 1 || mode == "exit" && count[15] != 1 || mode == "tls" && count[13] != 1 {
		t.Errorf("failure kind %v", count)
	}
}
