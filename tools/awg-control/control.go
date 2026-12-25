package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/tls"
	"crypto/x509"
	"fmt"
	"io"
	"net/http"
	"net/netip"
	"regexp"
	"strconv"
	"strings"
	"time"

	"github.com/amnezia-vpn/amneziawg-go/v3/tun/netstack"
)

type result struct {
	Handshake                   bool
	Sent, Received              int64
	Code                        string
	Status                      int
	ElapsedMs                   float64
	FirstWriteUs                int64  `json:",omitempty"`
	FirstSentUs                 int64  `json:",omitempty"`
	ControlEndUs                int64  `json:",omitempty"`
	HandshakeUs                 int64  `json:",omitempty"`
	RetryProof                  []byte `json:",omitempty"`
	httpsAt, egressAt, finished time.Time
}

// The one-peer, freshly created engine timestamps handshake completion itself.
// Never infer it from receipt of an arbitrary UDP packet or from HTTP duration.
func (r *result) observeHandshake(state string) {
	var sec, nsec int64
	var seconds, fractions int
	for _, line := range strings.Split(state, "\n") {
		if v, ok := strings.CutPrefix(line, "last_handshake_time_sec="); ok {
			seconds++
			value, err := strconv.ParseInt(v, 10, 64)
			if err == nil {
				sec = value
			}
		}
		if v, ok := strings.CutPrefix(line, "last_handshake_time_nsec="); ok {
			fractions++
			value, err := strconv.ParseInt(v, 10, 64)
			if err != nil {
				value = -1
			}
			nsec = value
		}
	}
	r.Handshake = seconds == 1 && sec > 0
	r.HandshakeUs = 0
	if !r.Handshake || fractions != 1 || nsec < 0 || nsec >= 1e9 ||
		r.FirstWriteUs <= 0 || sec > r.ControlEndUs/1e6 {
		return
	}
	at := sec*1e6 + nsec/1000
	if at >= r.FirstSentUs && at <= r.ControlEndUs {
		r.HandshakeUs = at
	}
}

// The first successful UDP write is a socket observation, not a peer ACK.
func (r *result) observeWrite(b *singleBind) {
	b.mu.Lock()
	start, sent := b.firstWrite, b.firstSent
	b.mu.Unlock()
	end := r.finished
	consistent := func(a, z time.Time) bool {
		wall := z.UnixMicro() - a.UnixMicro()
		skew := wall - z.Sub(a).Microseconds()
		return wall >= 0 && !z.Before(a) && skew >= -1000 && skew <= 1000
	}
	if start.IsZero() || sent.IsZero() || end.IsZero() ||
		!consistent(start, sent) || !consistent(sent, end) || !consistent(start, end) {
		return
	}
	r.FirstWriteUs, r.FirstSentUs, r.ControlEndUs = start.UnixMicro(), sent.UnixMicro(), end.UnixMicro()
}

func pin(der []byte, name string) (*tls.Config, error) {
	cert, err := x509.ParseCertificate(der)
	if err != nil || len(name) > 253 || !regexp.MustCompile("^[a-zA-Z0-9.-]+$").MatchString(name) || cert.VerifyHostname(name) != nil {
		return nil, denied
	}
	roots := x509.NewCertPool()
	roots.AddCert(cert)
	if _, err = cert.Verify(x509.VerifyOptions{Roots: roots, DNSName: name}); err != nil {
		return nil, denied
	}
	return &tls.Config{ServerName: name, MinVersion: tls.VersionTLS12, RootCAs: roots, VerifyConnection: func(cs tls.ConnectionState) error {
		if len(cs.PeerCertificates) < 1 || !bytes.Equal(cs.PeerCertificates[0].Raw, der) {
			return denied
		}
		return nil
	}}, nil
}

// Only the pinned echo endpoint can be dialled. No DNS, environment proxy,
// redirects, retries, listener, external HTTP client or system network adapter.
type echoAuth struct{ bearer, round string }

func (a echoAuth) valid() bool {
	return a == (echoAuth{}) || (regexp.MustCompile("^[0-9a-f]{64}$").MatchString(a.bearer) && regexp.MustCompile("^[0-9a-f]{32}$").MatchString(a.round))
}

func control(ctx context.Context, stack *netstack.Net, trust *tls.Config, dest, expected netip.Addr, a echoAuth) (r result) {
	if !a.valid() {
		r.Code = "http_failed"
		return
	}
	start := time.Now()
	defer func() {
		r.finished = time.Now()
		r.ElapsedMs = float64(r.finished.Sub(start)) / float64(time.Millisecond)
	}()
	r.Code = "tcp_failed"
	c, err := stack.DialContextTCPAddrPort(ctx, netip.AddrPortFrom(dest, 8443))
	if err != nil {
		if ctx.Err() != nil {
			r.Code = "tcp_timeout"
		}
		return
	}
	defer c.Close()
	deadline, ok := ctx.Deadline()
	if !ok || c.SetDeadline(deadline) != nil {
		r.Code = "local_error"
		return
	}
	conn := tls.Client(c, trust)
	r.Code = "tls_failed"
	if conn.HandshakeContext(ctx) != nil {
		if ctx.Err() != nil {
			r.Code = "tls_timeout"
		}
		return
	}
	r.Code = "http_failed"
	query, auth := "", ""
	if a.bearer != "" {
		query = "?specula=" + a.round
		auth = "Authorization: Bearer " + a.bearer + "\r\n"
	}
	if _, err = fmt.Fprintf(conn, "GET /echo%s HTTP/1.1\r\nHost: %s:8443\r\n%sCache-Control: no-cache\r\nConnection: close\r\n\r\n", query, trust.ServerName, auth); err != nil {
		return
	}
	resp, err := http.ReadResponse(bufio.NewReader(io.LimitReader(conn, 8192)), nil)
	if err != nil {
		return
	}
	defer resp.Body.Close()
	r.Status = resp.StatusCode
	if r.Status != 200 {
		r.Code = "http_status"
		return
	}
	r.Code = "invalid_body"
	body, err := io.ReadAll(io.LimitReader(resp.Body, 129))
	if err != nil || len(body) > 128 {
		return
	}
	observed, err := netip.ParseAddr(strings.TrimSpace(string(body)))
	if err != nil {
		return
	}
	r.httpsAt = time.Now()
	r.Code = "unexpected_egress"
	if observed == expected {
		r.Code = "verified"
	}
	r.egressAt = time.Now()
	return
}
