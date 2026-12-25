package main

import (
	"github.com/amnezia-vpn/amneziawg-go/v3/conn"
	"github.com/amnezia-vpn/amneziawg-go/v3/device"
	"github.com/amnezia-vpn/amneziawg-go/v3/tun/netstack"
	"net/netip"
)

// A process-private TCP/IP stack. There is no system TUN, DNS server or proxy.
func openStack(local netip.Addr, bind conn.Bind, settings string) (*device.Device, *netstack.Net, error) {
	tun, stack, err := netstack.CreateNetTUN([]netip.Addr{local}, nil, 1280)
	if err != nil {
		return nil, nil, err
	}
	engine := device.NewDevice(tun, bind, device.NewLogger(device.LogLevelSilent, ""))
	if err = engine.IpcSet(settings); err == nil {
		err = engine.Up()
	}
	if err != nil {
		engine.Close()
		return nil, nil, err
	}
	return engine, stack, nil
}
