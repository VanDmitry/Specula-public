package main

import (
	"context"
	"crypto/ecdh"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"fmt"
	"math/big"
	"net"
	"net/http"
	"net/netip"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// A datagram transport with memory queues only. LocalAddr is a value object,
// not a listening socket. Drop the entire first N batches (jc=2 plus init).
type pipeUDP struct {
	a, b       netip.AddrPort
	inbox, out chan []byte
	done       chan struct{}
	once       sync.Once
	writes     atomic.Int32
	drop       int32
	mode       string
}

func (p *pipeUDP) Close() error                     { p.once.Do(func() { close(p.done) }); return nil }
func (p *pipeUDP) LocalAddr() net.Addr              { return net.UDPAddrFromAddrPort(p.a) }
func (p *pipeUDP) RemoteAddr() net.Addr             { return net.UDPAddrFromAddrPort(p.b) }
func (p *pipeUDP) SetDeadline(time.Time) error      { return nil }
func (p *pipeUDP) SetReadDeadline(time.Time) error  { return nil }
func (p *pipeUDP) SetWriteDeadline(time.Time) error { return nil }
func (p *pipeUDP) Read(b []byte) (int, error) {
	select {
	case <-p.done:
		return 0, net.ErrClosed
	case v := <-p.inbox:
		return copy(b, v), nil
	}
}
func (p *pipeUDP) Write(b []byte) (int, error) {
	i := p.writes.Add(1)
	if i == 1 && p.mode == "before" {
		return 0, net.ErrClosed
	}
	if i == 3 && p.mode == "write" {
		return 0, net.ErrClosed
	}
	if i == 3 && p.mode == "short" {
		return len(b) - 1, nil
	}
	if i <= p.drop {
		return len(b), nil
	}
	select {
	case <-p.done:
		return 0, net.ErrClosed
	case p.out <- append([]byte(nil), b...):
		return len(b), nil
	}
}
func TestPaired(t *testing.T) {
	for _, mode := range []string{"normal", "once", "twice", "timeout", "cancel", "tls", "exit", "before", "short", "write", "none"} {
		t.Run(mode, func(t *testing.T) {
			t.Parallel()
			a, b := netip.MustParseAddrPort("192.0.2.1:31001"), netip.MustParseAddrPort("192.0.2.2:31002")
			lq, rq := make(chan []byte, 128), make(chan []byte, 128)
			drop := map[string]int32{"once": 3, "twice": 6, "timeout": 10000, "cancel": 10000, "before": 10000, "short": 10000, "write": 10000}[mode]
			left := &pipeUDP{a: a, b: b, inbox: lq, out: rq, done: make(chan struct{}), drop: drop, mode: mode}
			right := &pipeUDP{a: b, b: a, inbox: rq, out: lq, done: make(chan struct{})}
			one := &singleBind{peer: endpoint{b}, connect: func() (net.Conn, error) { return left, nil }, checkOnly: mode == "none"}
			two := &singleBind{peer: endpoint{a}, connect: func() (net.Conn, error) { return right, nil }}
			monitor(one)
			x, y := netip.MustParseAddr("192.0.2.10"), netip.MustParseAddr("192.0.2.11")
			key := func() *ecdh.PrivateKey {
				k, e := ecdh.X25519().GenerateKey(rand.Reader)
				if e != nil {
					t.Fatal("synthetic peer")
				}
				return k
			}
			ka, kb := key(), key()
			psk := make([]byte, 32)
			if _, err := rand.Read(psk); err != nil {
				t.Fatal("synthetic peer")
			}
			cfg := func(secret, other *ecdh.PrivateKey, peer netip.AddrPort, allowed netip.Addr) string {
				return fmt.Sprintf("private_key=%x\njc=2\njmin=10\njmax=40\ns1=15\ns2=21\ns3=8\ns4=11\nh1=10001\nh2=20002\nh3=30003\nh4=40004\npublic_key=%x\npreshared_key=%x\nendpoint=%s\nallowed_ip=%s/32\n", secret.Bytes(), other.PublicKey().Bytes(), psk, peer, allowed)
			}
			sd, server, e := openStack(y, two, cfg(kb, ka, a, x))
			if e != nil {
				t.Fatal("server")
			}
			defer sd.Close()
			cd, client, e := openStack(x, one, cfg(ka, kb, b, y))
			if e != nil {
				t.Fatal("client")
			}
			defer cd.Close()
			if mode == "none" {
				cd.Close()
				if left.writes.Load() != 0 || right.writes.Load() != 0 {
					t.Fatal("unexpected send")
				}
				t.Log("PAIR none check 0 0")
				return
			}
			l, e := server.ListenTCPAddrPort(netip.AddrPortFrom(y, 8443))
			if e != nil {
				t.Fatal("test stack")
			}
			defer l.Close()
			k, e := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
			if e != nil {
				t.Fatal("cert")
			}
			name := "control.invalid"
			cert := x509.Certificate{SerialNumber: big.NewInt(1), DNSNames: []string{name}, NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}}
			der, e := x509.CreateCertificate(rand.Reader, &cert, &cert, &k.PublicKey, k)
			if e != nil {
				t.Fatal("cert")
			}
			trusted, e := pin(der, name)
			if e != nil {
				t.Fatal("pin")
			}
			var hits atomic.Int32
			service := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				hits.Add(1)
				if r.Method != "GET" || r.URL.String() != "/echo" {
					t.Error("wrong request")
				}
				fmt.Fprint(w, x.String())
			})}
			if mode == "tls" {
				go func() {
					c, e := l.Accept()
					if e == nil {
						c.Close()
					}
				}()
			} else {
				go service.Serve(tls.NewListener(l, &tls.Config{Certificates: []tls.Certificate{{Certificate: [][]byte{der}, PrivateKey: k}}}))
			}
			defer service.Close()
			ctx, cancel := context.WithTimeout(context.Background(), 12*time.Second)
			defer cancel()
			if mode == "cancel" || mode == "short" || mode == "write" || mode == "before" {
				time.AfterFunc(250*time.Millisecond, cancel)
			}
			expect := x
			if mode == "exit" {
				expect = y
			}
			r := control(ctx, client, trusted, y, expect, echoAuth{})
			cancel()
			state, err := cd.IpcGet()
			cd.Close()
			if err != nil {
				t.Fatal("state")
			}
			r.Sent = one.tx.Load()
			r.Received = one.rx.Load()
			r.observeWrite(one)
			r.observeHandshake(state)
			finishMonitor(t, one, &r, mode)
			payload, e := json.Marshal(r)
			if e != nil || len(payload)+1 > 512 {
				t.Fatal("wire budget")
			}
			t.Log("PAIR", mode, r.Code, r.Handshake, hits.Load(), "writes", left.writes.Load(), "stdout", len(payload)+1)
			want := "tcp_timeout"
			if mode == "tls" {
				want = "tls_failed"
			} else if mode == "exit" {
				want = "unexpected_egress"
			} else if drop < 9 {
				want = "verified"
			}
			if r.Code != want || r.Handshake != (drop < 9) || (hits.Load() == 1) != (want == "verified" || mode == "exit") || hits.Load() > 1 {
				t.Errorf("want %s", want)
			}
		})
	}
}
