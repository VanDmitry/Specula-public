#!/usr/bin/python3 -IS
"""Optional line for SPECULA-1. Install as one immutable, no-argument entry per slot."""
import base64
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time


def require(condition):
    if not condition:
        raise ValueError("unverified")


def binding():
    # The privilege boundary is an exact executable path with NO arguments.
    # Do not derive a slot from SSH_ORIGINAL_COMMAND, environment or stdin.
    require(len(sys.argv) == 1 and os.geteuid() == 0 and sys.flags.isolated)
    script = Path(__file__)
    root = Path("/usr/local/lib/specula-metrics")
    require(script.parent == root and script.name in ("age-a", "age-b"))
    config = script.with_suffix(".json")
    for path in (*root.parents, root, script, config):
        info = path.lstat()
        require(info.st_uid == 0 and not info.st_mode & 0o022)
        if path in (script, config):
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and not info.st_mode & 0o077)
        else:
            require(stat.S_ISDIR(info.st_mode))
    require(0 < config.stat().st_size <= 1024)
    return json.loads(config.read_bytes())


def digest(text):
    raw = base64.b64decode(text, validate=True)
    require(len(raw) == 32 and any(raw) and base64.b64encode(raw).decode() == text)
    return hashlib.sha256(raw).hexdigest().upper()


def read(container, interface, field, until):
    require(field in ("public-key", "allowed-ips", "latest-handshakes", "endpoints"))
    remaining = until - time.monotonic()
    require(remaining > 0)
    result = subprocess.run(
        ["/usr/bin/docker", "--host=unix:///var/run/docker.sock", "exec", container,
         "awg", "show", interface, field],
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        env={"PATH": "/usr/bin:/bin", "LC_ALL": "C", "HOME": "/nonexistent"},
        timeout=remaining, check=True, cwd="/")
    require(0 < len(result.stdout) <= 262144)
    return result.stdout.decode("ascii").splitlines()


def proof(pin, query=read, now=time.time):
    require(set(pin) == {"container", "interface", "client", "server", "address"})
    require(re.fullmatch("[0-9a-f]{64}", pin["container"]))
    require(re.fullmatch("[a-zA-Z0-9][a-zA-Z0-9_-]{0,14}", pin["interface"]))
    client = pin["client"]
    require(re.fullmatch("[0-9A-F]{64}", client) and client != pin["server"])
    target = ipaddress.IPv4Address(pin["address"])
    require(str(target) == pin["address"] and target.is_private and not target.is_loopback
            and not target.is_unspecified and not target.is_link_local)
    until = time.monotonic() + 2.5

    def show(field):
        return query(pin["container"], pin["interface"], field, until)

    server, = show("public-key")
    require(digest(server) == pin["server"])
    matched = []
    for line in show("allowed-ips"):
        peer, *nets = line.replace(",", " ").split()
        if digest(peer) == client:
            require(nets == [str(target) + "/32"])
            matched.append(peer)
        else:
            for net in nets:
                require(net == "(none)" or target not in ipaddress.ip_network(net))
    key, = matched

    def one(field):
        rows = [row.split() for row in show(field)]
        require(all(len(row) == 2 for row in rows))
        value, = (value for peer, value in rows if peer == key)
        return value

    # Count only full seconds known to have passed before starting the query.
    before = int(now())
    last = one("latest-handshakes")
    require(re.fullmatch("0|[1-9][0-9]{0,10}", last))
    stamp = int(last)
    require(0 <= stamp <= before)
    if stamp:
        age = max(0, before - stamp - 1)
    else:
        require(one("endpoints") == "(none)" and one("latest-handshakes") == "0")
        age = 2147483647
    require(before <= now() <= before + 4 and time.monotonic() <= until)
    return f"SPECULA-AWG-2 {client} {min(age, 2147483647)}"


def main():
    try:
        print(proof(binding()), flush=True)
        return 0
    except Exception:
        # The preceding seven metrics must remain usable. Never log the input.
        return 2


if __name__ == "__main__":
    sys.exit(main())
