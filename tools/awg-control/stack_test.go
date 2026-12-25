package main

import (
	"context"
	"crypto/ecdh"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"fmt"
	"io"
	"math/big"
	"net"
	"net/http"
	"net/netip"
	"testing"
	"time"
)

func loopPort(t *testing.T) netip.AddrPort {
	s, e := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if e != nil {
		t.Fatal("reserve")
	}
	defer s.Close()
	return s.LocalAddr().(*net.UDPAddr).AddrPort()
}
func loop(local, remote netip.AddrPort) *singleBind {
	return &singleBind{peer: endpoint{remote}, connect: func() (net.Conn, error) {
		return net.DialUDP("udp4", net.UDPAddrFromAddrPort(local), net.UDPAddrFromAddrPort(remote))
	}}
}
func TestPrivateStacks(t *testing.T) {
	a, b := loopPort(t), loopPort(t)
	if a == b {
		t.Fatal("port collision")
	}
	one, two := loop(a, b), loop(b, a)
	if _, err := one.ParseEndpoint(a.String()); err == nil {
		t.Fatal("second target accepted")
	}
	x, y := netip.MustParseAddr("192.0.2.10"), netip.MustParseAddr("192.0.2.11")
	key := func() *ecdh.PrivateKey {
		k, err := ecdh.X25519().GenerateKey(rand.Reader)
		if err != nil {
			t.Fatal("key generation")
		}
		return k
	}
	ka, kb := key(), key()
	psk := make([]byte, 32)
	_, _ = rand.Read(psk)
	cfg := func(secret, other *ecdh.PrivateKey, peer netip.AddrPort, allowed netip.Addr) string {
		return fmt.Sprintf("private_key=%x\njc=2\njmin=10\njmax=40\ns1=15\ns2=21\ns3=8\ns4=11\nh1=10001\nh2=20002\nh3=30003\nh4=40004\npublic_key=%x\npreshared_key=%x\nendpoint=%s\nallowed_ip=%s/32\n", secret.Bytes(), other.PublicKey().Bytes(), psk, peer, allowed)
	}
	sd, server, err := openStack(y, two, cfg(kb, ka, a, x))
	if err != nil {
		t.Fatal("server start")
	}
	defer sd.Close()
	cd, client, err := openStack(x, one, cfg(ka, kb, b, y))
	if err != nil {
		t.Fatal("client start")
	}
	defer cd.Close()
	dest := netip.AddrPortFrom(y, 8443)
	l, err := server.ListenTCPAddrPort(dest)
	if err != nil {
		t.Fatal("private listener")
	}
	defer l.Close()
	go func() {
		c, e := l.Accept()
		if e != nil {
			return
		}
		defer c.Close()
		c.SetDeadline(time.Now().Add(4 * time.Second))
		io.Copy(c, c)
	}()
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()
	c, err := client.DialContextTCPAddrPort(ctx, dest)
	if err != nil {
		t.Fatalf("isolated TCP failed, bytes %d/%d", one.tx.Load(), one.rx.Load())
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(2 * time.Second))
	c.Write([]byte("check"))
	buf := make([]byte, 5)
	if _, e := io.ReadFull(c, buf); e != nil || string(buf) != "check" || one.rx.Load() == 0 || one.tx.Load() == 0 {
		t.Fatal("control exchange")
	}
	t.Logf("control exchange passed, tx=%d rx=%d", one.tx.Load(), one.rx.Load())
	c.Close()
	k, e := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if e != nil {
		t.Fatal("server key")
	}
	name := "control.invalid"
	cert := x509.Certificate{SerialNumber: big.NewInt(1), DNSNames: []string{name}, NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}}
	der, e := x509.CreateCertificate(rand.Reader, &cert, &cert, &k.PublicKey, k)
	if e != nil {
		t.Fatal("cert")
	}
	cred := echoAuth{fmt.Sprintf("%064x", 1), fmt.Sprintf("%032x", 2)}
	tlsListener := tls.NewListener(l, &tls.Config{Certificates: []tls.Certificate{{Certificate: [][]byte{der}, PrivateKey: k}}})
	service := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != "GET" || r.URL.String() != "/echo?specula="+cred.round || r.Header.Get("Authorization") != "Bearer "+cred.bearer || r.Host != name+":8443" {
			http.Error(w, "bad request", 400)
			return
		}
		fmt.Fprint(w, x.String())
	})}
	go service.Serve(tlsListener)
	defer service.Close()
	if _, e = pin(der, "other.invalid"); e == nil {
		t.Fatal("wrong name")
	}
	trust, e := pin(der, name)
	if e != nil {
		t.Fatal("trust")
	}
	result := control(ctx, client, trust, y, x, cred)
	result.observeWrite(one)
	state, err := cd.IpcGet()
	if err != nil {
		t.Fatal("private session state")
	}
	result.observeHandshake(state)
	if !result.Handshake || result.HandshakeUs < result.FirstSentUs || result.HandshakeUs > result.ControlEndUs {
		t.Fatal("missing engine handshake timestamp")
	}
	if result.FirstWriteUs <= 0 || result.FirstSentUs < result.FirstWriteUs ||
		result.ControlEndUs < result.FirstSentUs || result.FirstSentUs > result.ControlEndUs-int64(result.ElapsedMs*1000) {
		t.Fatal("invalid first write on the preceding control exchange")
	}
	if result.Code != "verified" || result.Status != 200 || result.ElapsedMs <= 0 {
		t.Fatal(result.Code)
	}
	if control(ctx, client, trust, y, y, cred).Code != "unexpected_egress" {
		t.Fatal("egress")
	}
}
