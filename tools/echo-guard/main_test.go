package main

import (
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestIsolatedTLS(t *testing.T) {
	file := filepath.Join(t.TempDir(), "nodes")
	const host = "example.com"
	e := &endpoint{host: host, file: file}
	srv := httptest.NewTLSServer(e)
	defer srv.Close()
	pool := x509.NewCertPool()
	pool.AddCert(srv.Certificate())
	client := http.Client{Timeout: 3 * time.Second, Transport: &http.Transport{TLSClientConfig: &tls.Config{RootCAs: pool, ServerName: host}}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	token := func() string { b := make([]byte, 32); rand.Read(b); return hex.EncodeToString(b) }
	a, b := token(), token()
	write := func(s string) {
		if os.WriteFile(file, []byte(s), 0600) != nil {
			t.Fatal("write")
		}
	}
	first := fmt.Sprintf("a %x\n", sha256.Sum256([]byte(a)))
	write(first + fmt.Sprintf("b %x\n", sha256.Sum256([]byte(b))))
	check := func(method, path, authority string, status int, tokens ...string) {
		t.Helper()
		r, err := http.NewRequest(method, srv.URL+path, nil)
		if err != nil {
			t.Fatal("request")
		}
		r.Host = authority
		for _, v := range tokens {
			r.Header.Add("Authorization", "Bearer "+v)
		}
		r.Header.Set("X-Forwarded-For", "192.0.2.1")
		r.Header.Set("Forwarded", "for=192.0.2.1")
		resp, err := client.Do(r)
		if err != nil {
			t.Fatal(err)
		}
		defer resp.Body.Close()
		data, err := io.ReadAll(resp.Body)
		want := ""
		if status == 200 {
			want = "127.0.0.1\n"
		}
		if err != nil || resp.StatusCode != status || string(data) != want || resp.Header.Get("Cache-Control") != "no-store" || resp.Header.Get("Location") != "" {
			t.Fatalf("status %d expected %d or invalid body/headers", resp.StatusCode, status)
		}
	}
	const h = host + ":8443"
	check("GET", "/echo", h, 401)
	check("GET", "/echo", h, 401, token())
	check("GET", "/echo", h, 401, a, b)
	check("GET", "/echo", h, 200, b)
	write(first)
	check("GET", "/echo", h, 401, b)
	check("GET", "/echo?specula="+strings.Repeat("a", 32), h, 200, a)
	check("GET", "/echo", "wrong.invalid:8443", 403, a)
	check("POST", "/echo", h, 404, a)
	check("GET", "/admin", h, 404, a)
	check("GET", "/echo?other=x", h, 404, a)
	write(first + first)
	check("GET", "/echo", h, 503, a)
	write(first)
	for i := 10; i < 60; i++ {
		check("GET", "/echo", h, 200, a)
	}
	check("GET", "/echo", h, 429, a)
}
