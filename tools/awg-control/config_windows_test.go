package main

import (
	"crypto/rand"
	"encoding/base64"
	"net/netip"
	"testing"
)

func fixture() request {
	random := func() string { b := make([]byte, 32); _, _ = rand.Read(b); return base64.StdEncoding.EncodeToString(b) }
	return request{Source: netip.MustParseAddr("192.0.2.1"), Interface: 2, Address: netip.MustParseAddr("10.0.0.2"),
		Endpoint: netip.MustParseAddrPort("192.0.2.2:5555"), Echo: netip.MustParseAddr("192.0.2.3"),
		Allowed: netip.MustParsePrefix("192.0.2.3/32"), Expected: netip.MustParseAddr("192.0.2.4"),
		Private: random(), Server: random(), PSK: random(),
		Options: map[string]string{"Jc": "1", "Jmin": "20", "Jmax": "90", "S1": "1", "S2": "2", "S3": "3", "S4": "4", "H1": "21", "H2": "22", "H3": "23", "H4": "24"}}
}
func TestRejectBroadenedProfile(t *testing.T) {
	if _, err := fixture().config(); err != nil {
		t.Fatal("valid fixture rejected")
	}
	for i, mutate := range []func(*request){
		func(r *request) { r.Allowed = netip.MustParsePrefix("0.0.0.0/0") },
		func(r *request) { r.Allowed = netip.MustParsePrefix("192.0.2.7/32") },
		func(r *request) { r.Source = netip.MustParseAddr("127.0.0.1") },
		func(r *request) { r.Interface = 0 },
		func(r *request) { r.PSK = r.Private },
		func(r *request) { r.Options["Jc"] = "1\nlisten_port=9999" },
		func(r *request) { r.Options["Jmax"] = "999999" },
		func(r *request) { r.Options["Endpoint"] = "other" },
		func(r *request) { r.Endpoint = netip.MustParseAddrPort("127.0.0.1:99") },
	} {
		c := fixture()
		mutate(&c)
		if _, err := c.config(); err == nil {
			t.Fatalf("profile case %d was allowed", i)
		}
	}
}
