"""Restricted OpenSSH forced command for one pre-authorized AWG test peer."""
import argparse
import ipaddress
import os
import re
import subprocess
import sys
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--peer", required=True, type=ipaddress.IPv4Address)
    parser.add_argument("--container", required=True)
    parser.add_argument("--interface", required=True)
    options = parser.parse_args()
    if os.environ.get("SSH_ORIGINAL_COMMAND") != f"specula-awg-status {options.peer}":
        return 2
    for label in (options.container, options.interface):
        if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,40}", label):
            return 2
    target = ipaddress.IPv4Network(f"{options.peer}/32")
    command = ["/usr/bin/docker", "exec", options.container, "awg", "show", options.interface]
    try:
        allowed = subprocess.run(command + ["allowed-ips"], check=True, capture_output=True, text=True, timeout=4)
        matches = []
        for line in allowed.stdout.splitlines():
            fields = line.replace(",", " ").split()
            if fields and str(target) in fields[1:]:
                matches.append(fields[0])
        if len(matches) != 1:
            return 2
        handshakes = subprocess.run(
            command + ["latest-handshakes"], check=True, capture_output=True, text=True, timeout=4
        )
        stamps = [int(parts[1]) for line in handshakes.stdout.splitlines()
                  if (parts := line.split()) and len(parts) == 2 and parts[0] == matches[0]]
        if len(stamps) != 1 or stamps[0] < 0:
            return 2
        age = int(time.time()) - stamps[0] if stamps[0] else 2_147_483_647
        if age < 0:
            return 2
        print(f"SPECULA-AWG-1 {options.peer} {age}")
        return 0
    except (OSError, ValueError, UnicodeError, subprocess.SubprocessError):
        return 2


if __name__ == "__main__":
    sys.exit(main())
