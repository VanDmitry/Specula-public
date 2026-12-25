package main

import (
	"encoding/json"
	"testing"
	"time"
)

func TestWriteBounds(t *testing.T) {
	a := time.Now()
	b := a.Add(time.Millisecond)
	for _, pair := range [][2]time.Time{{}, {a, {}}, {b, a}, {a, b.Add(time.Second)}, {a, b}} {
		r := result{Code: "tcp_timeout", finished: b}
		r.observeWrite(&singleBind{firstWrite: pair[0], firstSent: pair[1]})
		data, err := json.Marshal(r)
		var fields map[string]any
		if err != nil || len(data) > 512 || json.Unmarshal(data, &fields) != nil || fields["Code"] != "tcp_timeout" {
			t.Fatal("wire")
		}
		if pair[0] == a && pair[1] == b {
			if len(fields) != 9 || r.FirstWriteUs != a.UnixMicro() || r.FirstSentUs != b.UnixMicro() || r.ControlEndUs != b.UnixMicro() {
				t.Fatal("bounds")
			}
		} else if len(fields) != 6 {
			t.Fatal("incomplete or inconsistent timing exposed")
		}
	}
}

func TestEngineStamp(t *testing.T) {
	const sec = "last_handshake_time_sec=11\n"
	const ns = "last_handshake_time_nsec=123456789\n"
	r := result{FirstWriteUs: 11000000, FirstSentUs: 11000001, ControlEndUs: 11500000}
	r.observeHandshake(sec + ns)
	if !r.Handshake || r.HandshakeUs != 11123456 {
		t.Fatal("engine stamp")
	}
	for _, s := range []string{sec, ns, sec + sec + ns, sec + ns + ns, sec + "last_handshake_time_nsec=0",
		sec + "last_handshake_time_nsec=700000000", sec + "last_handshake_time_nsec=invalid"} {
		r.observeHandshake(s)
		if r.HandshakeUs != 0 {
			t.Fatal("ambiguous timestamp")
		}
	}
}
