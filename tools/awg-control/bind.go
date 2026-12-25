package main

import (
	"errors"
	"github.com/amnezia-vpn/amneziawg-go/v3/conn"
	"net"
	"net/netip"
	"sync"
	"sync/atomic"
	"time"
)

// Never roam. Both directions use one connected socket with a fixed remote.
type endpoint struct{ addr netip.AddrPort }

func (e endpoint) ClearSrc()           {}
func (e endpoint) SrcToString() string { return "" }
func (e endpoint) SrcIP() netip.Addr   { return netip.Addr{} }
func (e endpoint) DstIP() netip.Addr   { return e.addr.Addr() }
func (e endpoint) DstToString() string { return e.addr.String() }
func (e endpoint) DstToBytes() []byte  { v, _ := e.addr.MarshalBinary(); return v }

type singleBind struct {
	trace                 *retryTrace
	checkOnly             bool
	peer                  endpoint
	connect               func() (net.Conn, error)
	mu                    sync.Mutex
	socket                net.Conn
	tx, rx                atomic.Int64
	firstWrite, firstSent time.Time
}

var denied = errors.New("outside control scope")

const limit = 1 << 20

func (b *singleBind) Open(port uint16) ([]conn.ReceiveFunc, uint16, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.socket != nil || port != 0 {
		return nil, 0, denied
	}
	s, err := b.connect()
	if err != nil {
		return nil, 0, err
	}
	local, ok := s.LocalAddr().(*net.UDPAddr)
	if !ok || s.RemoteAddr().String() != b.peer.addr.String() {
		s.Close()
		return nil, 0, denied
	}
	b.socket = s
	receive := func(packets [][]byte, sizes []int, eps []conn.Endpoint) (int, error) {
		n, err := s.Read(packets[0])
		if err != nil {
			return 0, err
		}
		if n < 1 || b.rx.Add(int64(n)) > limit {
			return 0, net.ErrClosed
		}
		sizes[0] = n
		eps[0] = b.peer
		return 1, nil
	}
	return []conn.ReceiveFunc{receive}, uint16(local.Port), nil
}
func (b *singleBind) Close() error {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.socket == nil {
		return nil
	}
	err := b.socket.Close()
	b.socket = nil
	return err
}
func (b *singleBind) SetMark(mark uint32) error {
	if mark != 0 {
		return denied
	}
	return nil
}
func (b *singleBind) Send(bufs [][]byte, ep conn.Endpoint) error {
	return b.send(bufs, ep, -1, false)
}
func (b *singleBind) send(bufs [][]byte, ep conn.Endpoint, index int, retry bool) error {
	tracked := index >= 0 && b.trace.begin()
	if tracked {
		defer func() {
			if tracked {
				b.trace.finish(retry, 10, time.Now())
			}
		}()
	}
	if b.checkOnly {
		return denied
	}
	if ep != b.peer {
		return denied
	}
	b.mu.Lock()
	s := b.socket
	b.mu.Unlock()
	if s == nil {
		return net.ErrClosed
	}
	for i, buf := range bufs {
		if len(buf) < 1 || b.tx.Load()+int64(len(buf)) > limit {
			return denied
		}
		before := time.Now()
		n, err := s.Write(buf)
		after := time.Now()
		b.tx.Add(int64(n))
		if tracked && i == index {
			code := byte(3)
			if err != nil {
				code = 5
			} else if n != len(buf) {
				code = 8
			}
			b.trace.finish(retry, code, after)
			tracked = false
		}
		if err != nil {
			return err
		}
		if n == len(buf) {
			b.mu.Lock()
			if b.firstWrite.IsZero() || before.Before(b.firstWrite) {
				b.firstWrite, b.firstSent = before, after
			}
			b.mu.Unlock()
		}
	}
	return nil
}
func (b *singleBind) ParseEndpoint(text string) (conn.Endpoint, error) {
	if text != b.peer.addr.String() {
		return nil, denied
	}
	return b.peer, nil
}
func (b *singleBind) BatchSize() int { return 1 }
