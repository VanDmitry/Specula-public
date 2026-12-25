// Dedicated TLS endpoint. No proxy, file handler, redirects or request logging.
package main

import (
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"encoding/hex"
	"errors"
	"flag"
	"io"
	"log"
	"net"
	"net/http"
	"net/netip"
	"os"
	"regexp"
	"runtime"
	"strings"
	"sync"
	"time"
)

var (
	pathRE  = regexp.MustCompile(`^/echo(\?specula=[0-9a-f]{32})?$`)
	idRE    = regexp.MustCompile(`^[a-zA-Z0-9_-]{1,48}$`)
	authRE  = regexp.MustCompile(`^Bearer [0-9a-f]{64}$`)
	invalid = errors.New("invalid verifier file")
)

// One identifier and SHA-256 of the ASCII token per line. Read atomically
// replaced files on each request so revocation does not require a restart.
func verifiers(path string) ([][32]byte, error) {
	f, e := os.Open(path)
	if e != nil {
		return nil, invalid
	}
	defer f.Close()
	st, e := f.Stat()
	if e != nil || !st.Mode().IsRegular() || (runtime.GOOS != "windows" && st.Mode().Perm()&0077 != 0) || st.Size() > 65536 {
		return nil, invalid
	}
	raw, e := io.ReadAll(io.LimitReader(f, 65537))
	if e != nil || len(raw) > 65536 {
		return nil, invalid
	}
	ids := map[string]bool{}
	var list [][32]byte
	for _, line := range strings.Split(string(raw), "\n") {
		if line == "" {
			continue
		}
		id, s, ok := strings.Cut(line, " ")
		v, e := hex.DecodeString(s)
		if !ok || !idRE.MatchString(id) || ids[id] || e != nil || len(v) != 32 {
			return nil, invalid
		}
		for _, prev := range list {
			if subtle.ConstantTimeCompare(prev[:], v) == 1 {
				return nil, invalid
			}
		}
		ids[id] = true
		list = append(list, [32]byte(v))
	}
	return list, nil
}

type gate struct {
	mu    sync.Mutex
	start time.Time
	total int
	hits  map[netip.Addr]int
}

func (g *gate) accept(ip netip.Addr, now time.Time) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.hits == nil || now.Sub(g.start) >= time.Minute {
		g.start = now
		g.hits = make(map[netip.Addr]int)
		g.total = 0
	}
	if g.total >= 1200 || g.hits[ip] >= 60 {
		return false
	}
	g.total++
	g.hits[ip]++
	return true
}

type endpoint struct {
	host, file string
	rate       gate
}

func (e *endpoint) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	h := w.Header()
	h.Set("Cache-Control", "no-store")
	h.Set("Connection", "close")
	h.Set("Content-Type", "text/plain; charset=us-ascii")
	addr, err := netip.ParseAddrPort(r.RemoteAddr)
	if err != nil || r.TLS == nil || !strings.EqualFold(r.TLS.ServerName, e.host) || !strings.EqualFold(r.Host, e.host+":8443") {
		w.WriteHeader(403)
		return
	}
	ip := addr.Addr().Unmap()
	if !e.rate.accept(ip, time.Now()) {
		w.WriteHeader(429)
		return
	}
	if r.Method != "GET" || !pathRE.MatchString(r.RequestURI) || r.ContentLength != 0 || len(r.TransferEncoding) != 0 || len(r.Header.Get("Expect")) != 0 {
		w.WriteHeader(404)
		return
	}
	values := r.Header.Values("Authorization")
	allowed := 0
	if len(values) == 1 && authRE.MatchString(values[0]) {
		sum := sha256.Sum256([]byte(values[0][7:]))
		keys, err := verifiers(e.file)
		if err != nil {
			w.WriteHeader(503)
			return
		}
		for _, v := range keys {
			allowed |= subtle.ConstantTimeCompare(sum[:], v[:])
		}
	}
	if allowed != 1 {
		h.Set("WWW-Authenticate", "Bearer")
		w.WriteHeader(401)
		return
	}
	io.WriteString(w, ip.String()+"\n")
}

// Bound outstanding sockets, including handshakes and slow readers.
type limited struct {
	net.Listener
	slots chan struct{}
}
type counted struct {
	net.Conn
	once    sync.Once
	release func()
}

func (c *counted) Close() error { err := c.Conn.Close(); c.once.Do(c.release); return err }
func (l *limited) Accept() (net.Conn, error) {
	l.slots <- struct{}{}
	c, err := l.Listener.Accept()
	if err != nil {
		<-l.slots
		return nil, err
	}
	return &counted{Conn: c, release: func() { <-l.slots }}, nil
}
func main() {
	bind := flag.String("bind", "", "single IPv4 address")
	host := flag.String("name", "", "TLS name")
	cert := flag.String("cert", "", "certificate file")
	key := flag.String("key", "", "key file")
	file := flag.String("verifiers", "", "private verifier file")
	flag.Parse()
	ip, err := netip.ParseAddr(*bind)
	if err != nil || !ip.Is4() || ip.IsUnspecified() || *host == "" || flag.NArg() != 0 {
		os.Exit(2)
	}
	if _, err = verifiers(*file); err != nil {
		os.Exit(2)
	}
	pair, err := tls.LoadX509KeyPair(*cert, *key)
	if err != nil || pair.Leaf == nil || pair.Leaf.VerifyHostname(*host) != nil {
		os.Exit(2)
	}
	l, err := net.Listen("tcp4", netip.AddrPortFrom(ip, 8443).String())
	if err != nil {
		os.Exit(3)
	}
	srv := http.Server{Handler: &endpoint{host: *host, file: *file}, ReadHeaderTimeout: 4 * time.Second,
		ReadTimeout: 5 * time.Second, WriteTimeout: 5 * time.Second, IdleTimeout: 5 * time.Second, MaxHeaderBytes: 4096,
		ErrorLog: log.New(io.Discard, "", 0), TLSNextProto: map[string]func(*http.Server, *tls.Conn, http.Handler){},
		TLSConfig: &tls.Config{MinVersion: tls.VersionTLS12, Certificates: []tls.Certificate{pair}, NextProtos: []string{"http/1.1"}}}
	srv.SetKeepAlivesEnabled(false)
	if srv.ServeTLS(&limited{l, make(chan struct{}, 64)}, "", "") != nil {
		os.Exit(4)
	}
}
