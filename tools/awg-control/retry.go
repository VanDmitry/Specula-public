package main

import (
	"encoding/binary"
	"sync"
	"time"

	"github.com/amnezia-vpn/amneziawg-go/v3/conn"
)

// Local proof version 1. No datagrams, addresses or secrets enter this object.
// One instance per new single-peer device. Close the initiation window on the
// first authenticated handshake, independently of the result of the echo.
type retryTrace struct {
	mu                                       sync.Mutex
	start                                    time.Time
	raw                                      [102]byte
	n                                        int
	active                                   int
	armed, initial, wrote, confirmed, sealed bool
}

func newTrace() *retryTrace {
	p := &retryTrace{start: time.Now(), n: 2}
	p.raw[0], p.raw[1] = 1, 1
	return p
}

func (p *retryTrace) appendLocked(k byte, t time.Time) {
	us := t.Sub(p.start).Microseconds()
	if us < 0 || us > 1<<32-1 || p.n+5 > len(p.raw) || (p.n > 2 && uint32(us) < binary.LittleEndian.Uint32(p.raw[p.n-4:p.n])) {
		p.raw[1] = 0
		return
	}
	p.raw[p.n] = k
	binary.LittleEndian.PutUint32(p.raw[p.n+1:p.n+5], uint32(us))
	p.n += 5
}

// Only the pinned engine emits 0 (attached), 1 (timer), 2 (suppression),
// 7 (authenticated handshake) or 10/11 (failed before entering the bind).
func (b *singleBind) H07Event(k byte) {
	p := b.trace
	if p == nil {
		return
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.sealed || p.confirmed {
		return
	}
	switch k {
	case 0:
		p.armed = true
		return
	case 1, 2:
	case 7:
		if p.active != 0 || !p.wrote {
			p.raw[1] = 0
		}
		p.confirmed = true
	case 10, 11:
		k = p.classifyLocked(k == 11, 10)
	default:
		p.raw[1] = 0
		return
	}
	p.appendLocked(k, time.Now())
}

func (p *retryTrace) classifyLocked(retry bool, base byte) byte {
	if !p.initial {
		p.initial = true
		if retry {
			p.raw[1] = 0
			return base + 1
		}
		return base
	}
	// Another initiation before first confirmation is also a repeat if the
	// engine entered via staged data rather than via the retransmit timer.
	return base + 1
}

// The engine supplies the position where it appended the initiation.
// No packet inspection or inference from the number of writes.
func (b *singleBind) H07Send(bufs [][]byte, ep conn.Endpoint, index int, retry bool) error {
	return b.send(bufs, ep, index, retry)
}

func (p *retryTrace) begin() bool {
	if p == nil {
		return false
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.sealed || p.confirmed {
		return false
	}
	p.active++
	if p.active > 1 {
		p.raw[1] = 0
	}
	return true
}

func (p *retryTrace) finish(retry bool, base byte, at time.Time) {
	p.mu.Lock()
	defer p.mu.Unlock()
	p.active--
	if p.sealed || p.confirmed {
		return
	}
	if base == 3 {
		p.wrote = true
	}
	p.appendLocked(p.classifyLocked(retry, base), at)
}

// HTTPS status and egress come from the original probe, never from the
// transport. Lack of the patch, overflow or a race cannot imply zero retries.
func (p *retryTrace) proof(r result) []byte {
	if p == nil {
		return nil
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.sealed || !p.armed {
		return nil
	}
	p.sealed = true
	if p.confirmed != r.Handshake || p.active != 0 || !p.initial {
		p.raw[1] = 0
	}
	if r.Code == "verified" || r.Code == "unexpected_egress" {
		if !p.confirmed {
			p.raw[1] = 0
		}
		p.appendLocked(12, r.httpsAt)
		if r.Code == "verified" {
			p.appendLocked(14, r.egressAt)
		} else {
			p.appendLocked(15, r.egressAt)
		}
	} else {
		p.appendLocked(13, r.finished)
	}
	p.appendLocked(16, time.Now())
	return append([]byte(nil), p.raw[:p.n]...)
}
