//go:build h07

package main

import (
	"bytes"
	"encoding/json"
	"net"
	"net/netip"
	"sync"
	"testing"
	"time"
)

func TestTraceBoundary(t *testing.T) {
	for i := 0; i < 500; i++ {
		b := &singleBind{trace: newTrace()}
		p := b.trace
		b.H07Event(0)
		p.begin()
		p.finish(false, 3, time.Now())
		var wg sync.WaitGroup
		wg.Add(2)
		go func() {
			defer wg.Done()
			b.H07Event(1)
			if p.begin() {
				p.finish(true, 3, time.Now())
			}
		}()
		go func() { defer wg.Done(); b.H07Event(7) }()
		wg.Wait()
		r := result{Handshake: true, finished: time.Now()}
		x := p.proof(r)
		closed := false
		for j := 2; j < len(x); j += 5 {
			if closed && x[j] < 12 {
				t.Fatal("counted after handshake")
			}
			if x[j] == 7 {
				closed = true
			}
		}
		if !closed {
			t.Fatal("confirmation lost")
		}
	}
}
func TestIncomplete(t *testing.T) {
	b := &singleBind{trace: newTrace()}
	b.H07Event(0)
	b.trace.begin()
	b.H07Event(7)
	b.trace.finish(false, 3, time.Now())
	r := result{Handshake: true, finished: time.Now()}
	proof := b.trace.proof(r)
	if proof[1] != 0 || len(proof) != 17 {
		t.Fatal("uncertain in-flight write")
	}
	if newTrace().proof(r) != nil {
		t.Fatal("no hook must not imply zero")
	}
	b.trace = newTrace()
	b.H07Event(0)
	for i := 0; i < 40; i++ {
		b.H07Event(2)
	}
	r.RetryProof = b.trace.proof(r)
	if len(r.RetryProof) != 102 || r.RetryProof[1] != 0 {
		t.Fatal("overflow")
	}
	r.Sent = 1048576
	r.Received = 1048576
	r.Status = 200
	r.ElapsedMs = 119999.12345678
	r.Code = "unexpected_egress"
	r.FirstWriteUs = 1797600000000000
	r.FirstSentUs = r.FirstWriteUs + 1
	r.ControlEndUs = r.FirstWriteUs + 4
	r.HandshakeUs = r.FirstWriteUs + 3
	line, _ := json.Marshal(r)
	if len(line)+1 > 512 {
		t.Fatal("stdout overflow")
	}
	t.Log("full buffer", len(line)+1)
}
func TestDatagramsUnchanged(t *testing.T) {
	// Arbitrary unrelated writes before and after the initiation must not count.
	a, b := netip.MustParseAddrPort("192.0.2.1:31001"), netip.MustParseAddrPort("192.0.2.2:31002")
	q := make(chan []byte, 10)
	sock := &pipeUDP{a: a, b: b, out: q}
	x := &singleBind{socket: sock, trace: newTrace(), peer: endpoint{b}}
	x.H07Event(0)
	batch := [][]byte{{1, 2}, {3}, {4, 5, 6}, {7}}
	if x.H07Send(batch, x.peer, 2, false) != nil || x.Send(batch, x.peer) != nil {
		t.Fatal("send")
	}
	for _, buf := range append(batch, batch...) {
		if !bytes.Equal(<-q, buf) {
			t.Fatal("transport changed")
		}
	}
	if sock.writes.Load() != 8 || x.trace.n != 7 || x.trace.raw[2] != 3 {
		t.Fatal("extra datagrams")
	}
	x.socket = nil
	if x.H07Send(batch, x.peer, 2, true) != net.ErrClosed || x.trace.raw[7] != 11 {
		t.Fatal("missing pre-write error")
	}
}
