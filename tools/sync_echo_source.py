"""Keep one tagged UFW rule for the current IPv4 address of a VPN DNS name."""

import argparse
import ipaddress
import shlex
import socket
import subprocess


TAG = "Specula VPN egress"
UFW = "/usr/sbin/ufw"


def current_ipv4(host):
    results = socket.getaddrinfo(host, None, socket.AF_INET, socket.SOCK_STREAM)
    addresses = {ipaddress.IPv4Address(result[4][0]) for result in results}
    if len(addresses) != 1:
        raise ValueError(f"{host} must resolve to exactly one IPv4 address")
    address = addresses.pop()
    if not address.is_global or address.is_multicast:
        raise ValueError(f"{host} must resolve to a public unicast IPv4 address")
    return str(address)


def sync(host, interface, destination, port):
    current = current_ipv4(host)
    prefix = ["allow", "in", "on", interface, "from"]
    suffix = ["to", str(destination), "port", str(port), "proto", "tcp"]

    def matching_rules():
        output = subprocess.check_output([UFW, "show", "added"], text=True, timeout=20)
        for line in output.splitlines():
            arguments = shlex.split(line)
            if arguments[:6] == ["ufw", *prefix] and arguments[7:13] == suffix:
                address = ipaddress.IPv4Network(arguments[6], strict=False)
                if address.prefixlen == 32:
                    yield str(address.network_address), arguments[13:] == ["comment", TAG]

    rules = dict(matching_rules())
    if current not in rules:
        subprocess.run([UFW, *prefix, current, *suffix, "comment", TAG], check=True, timeout=20)
        if current not in dict(matching_rules()):
            raise RuntimeError("The new UFW rule is missing after the update")
    for previous, managed in rules.items():
        if managed and previous != current:
            subprocess.run([UFW, "--force", "delete", *prefix, previous, *suffix],
                           check=True, timeout=20)
    print(f"{host}: {current} is allowed on TCP/{port}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host")
    parser.add_argument("interface")
    parser.add_argument("destination", type=ipaddress.IPv4Address)
    parser.add_argument("port", type=int)
    options = parser.parse_args()
    if not 1 <= options.port <= 65535:
        parser.error("port must be in the range 1 to 65535")
    sync(options.host, options.interface, options.destination, options.port)
