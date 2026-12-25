package main

import (
	"context"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"io"
	"math/bits"
	"net"
	"net/netip"
	"os"
	"regexp"
	"runtime/debug"
	"strconv"
	"strings"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
)

type request struct {
	Source               netip.Addr
	Interface            int
	Endpoint             netip.AddrPort
	Address              netip.Addr
	Allowed              netip.Prefix
	Echo                 netip.Addr
	Expected             netip.Addr
	Host                 string
	Certificate          []byte
	Bearer, Round        string
	Private, Server, PSK string
	Options              map[string]string
}

func (r request) config() (string, error) {
	if !r.Source.Is4() || !r.Source.IsGlobalUnicast() || r.Interface <= 0 || r.Interface > 1<<24 ||
		!r.Address.Is4() || !r.Address.IsPrivate() || !r.Endpoint.Addr().Is4() || r.Endpoint.Port() == 0 ||
		!r.Echo.Is4() || r.Echo == r.Endpoint.Addr() || r.Allowed != netip.PrefixFrom(r.Echo, 32) ||
		!r.Expected.Is4() || len(r.Options) != 11 {
		return "", denied
	}
	for _, ip := range []netip.Addr{r.Endpoint.Addr(), r.Echo, r.Expected} {
		if !ip.IsGlobalUnicast() || ip.IsPrivate() || ip.IsLoopback() {
			return "", denied
		}
	}
	keys := make([]string, 3)
	for i, k := range []string{r.Private, r.Server, r.PSK} {
		value, err := base64.StdEncoding.Strict().DecodeString(k)
		if err != nil || len(value) != 32 || base64.StdEncoding.EncodeToString(value) != k {
			return "", denied
		}
		keys[i] = hex.EncodeToString(value)
		clear(value)
		if keys[i] == strings.Repeat("0", 64) {
			return "", denied
		}
	}
	if keys[0] == keys[1] || keys[1] == keys[2] || keys[0] == keys[2] {
		return "", denied
	}
	var s strings.Builder
	s.WriteString("private_key=" + keys[0] + "\n")
	digits := regexp.MustCompile("^[0-9]{1,10}(-[0-9]{1,10})?$")
	for _, name := range []string{"Jc", "Jmin", "Jmax", "S1", "S2", "S3", "S4", "H1", "H2", "H3", "H4"} {
		value := r.Options[name]
		if !digits.MatchString(value) {
			return "", denied
		}
		if name[0] != 'H' {
			n, e := strconv.ParseUint(value, 10, 16)
			if e != nil || n > 1400 || name == "Jc" && n > 64 {
				return "", denied
			}
		}
		s.WriteString(strings.ToLower(name) + "=" + value + "\n")
	}
	s.WriteString("public_key=" + keys[1] + "\npreshared_key=" + keys[2] + "\nendpoint=" + r.Endpoint.String() + "\nallowed_ip=" + r.Allowed.String() + "\n")
	return s.String(), nil
}

func (r request) socket() (net.Conn, error) {
	return r.checkedSocket(nil)
}

func (r request) checkedSocket(stage *int) (net.Conn, error) {
	step := func(n int) {
		if stage != nil {
			*stage = n
		}
	}
	step(11)
	iface, e := net.InterfaceByIndex(r.Interface)
	if e != nil || iface.Flags&net.FlagUp == 0 || iface.Flags&net.FlagLoopback != 0 {
		return nil, denied
	}
	assigned := false
	step(12)
	ips, e := iface.Addrs()
	if e != nil {
		return nil, denied
	}
	for _, v := range ips {
		p, err := netip.ParsePrefix(v.String())
		if err == nil && p.Addr() == r.Source {
			assigned = true
		}
	}
	if !assigned {
		return nil, denied
	}
	step(13)
	dial := net.Dialer{Timeout: 2 * time.Second, LocalAddr: &net.UDPAddr{IP: r.Source.AsSlice()}}
	dial.Control = func(_, _ string, raw syscall.RawConn) error {
		var status error
		err := raw.Control(func(fd uintptr) {
			const unicastIF = 31
			step(14)
			idx := int(int32(bits.ReverseBytes32(uint32(r.Interface))))
			status = windows.SetsockoptInt(windows.Handle(fd), windows.IPPROTO_IP, unicastIF, idx)
			if status != nil {
				return
			}
			saved, er := windows.GetsockoptInt(windows.Handle(fd), windows.IPPROTO_IP, unicastIF)
			step(15)
			// Winsock takes IP_UNICAST_IF in network order but returns host order.
			if er != nil || saved != r.Interface {
				status = denied
			} else {
				step(17)
			}
		})
		if err != nil {
			return err
		}
		return status
	}
	c, e := dial.Dial("udp4", r.Endpoint.String())
	if e != nil {
		return nil, denied
	}
	step(18)
	if c.LocalAddr().(*net.UDPAddr).AddrPort().Addr() != r.Source {
		c.Close()
		return nil, denied
	}
	return c, nil
}

func main() {
	debug.SetTraceback("none")
	defer func() {
		if recover() != nil {
			os.Exit(2)
		}
	}()
	checkOnly := len(os.Args) == 2 && os.Args[1] == "--check"
	if len(os.Args) != 1 && !checkOnly {
		os.Exit(2)
	}
	raw, err := io.ReadAll(io.LimitReader(os.Stdin, 16385))
	if err != nil || len(raw) > 16384 {
		os.Exit(2)
	}
	var r request
	if json.Unmarshal(raw, &r) != nil {
		os.Exit(2)
	}
	clear(raw)
	config, err := r.config()
	if err != nil {
		os.Exit(2)
	}
	trust, err := pin(r.Certificate, r.Host)
	if err != nil {
		os.Exit(2)
	}
	bind := &singleBind{trace: newTrace(), peer: endpoint{r.Endpoint}, connect: r.socket}
	if checkOnly {
		stage := 10
		s, err := r.checkedSocket(&stage)
		if err != nil {
			os.Exit(stage)
		}
		s.Close()
		bind.checkOnly = true
	}
	engine, network, err := openStack(r.Address, bind, config)
	if err != nil {
		os.Exit(3)
	}
	if checkOnly {
		engine.Close()
		if bind.tx.Load() != 0 || bind.rx.Load() != 0 {
			os.Exit(19)
		}
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 12*time.Second)
	result := control(ctx, network, trust, r.Echo, r.Expected, echoAuth{r.Bearer, r.Round})
	cancel()
	state, err := engine.IpcGet()
	engine.Close()
	if err != nil {
		os.Exit(4)
	}
	result.Sent = bind.tx.Load()
	result.Received = bind.rx.Load()
	result.observeWrite(bind)
	result.observeHandshake(state)
	result.RetryProof = bind.trace.proof(result)
	if result.Sent == 0 && len(result.RetryProof) > 0 {
		json.NewEncoder(os.Stdout).Encode(struct{ RetryProof []byte }{result.RetryProof})
	}
	if result.Sent == 0 || !result.Handshake && result.Code == "verified" {
		os.Exit(5)
	}
	json.NewEncoder(os.Stdout).Encode(result)
}
