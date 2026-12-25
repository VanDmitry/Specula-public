"""Install exactly one Specula test peer. Run on the authenticated test host."""
import base64
import contextlib
from datetime import datetime, timezone
import fcntl
import ipaddress
import json
import os
from pathlib import Path
import re
import subprocess
import sys


CONTAINER = "amnezia-awg2"
DEVICE = "awg0"
CONFIG = "/opt/amnezia/awg/awg0.conf"
ROOT = Path("/var/lib/specula")
GUARD = Path("/usr/local/bin/specula-awg-status")
GUARD_IMPL = ROOT / "awg_peer_guard.py"
REPLACE_CONFIG = r"""
set -eu
file=$1
expected=$2
temp=$(mktemp "$(dirname "$file")/.specula-conf.XXXXXX")
trap 'rm -f -- "$temp"' EXIT
cp -p "$file" "$temp"
cat >> "$temp"
actual=$(sha256sum "$file")
test "${actual%% *}" = "$expected"
mv -f "$temp" "$file"
"""


def command(*args, data=None):
    return subprocess.run(args, input=data, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          check=True, timeout=12).stdout


def in_container(*args, data=None):
    return command("/usr/bin/docker", "exec", "-i", CONTAINER, *args, data=data)


def read_peers():
    return set(in_container("awg", "show", DEVICE, "peers").decode("ascii").split())


def checksum():
    return in_container("sha256sum", CONFIG).decode("ascii").split()[0]


def validate_key(key):
    if not isinstance(key, str) or not re.fullmatch(r"[A-Za-z0-9+/]{43}=", key):
        raise ValueError("Invalid key length or encoding.")
    if len(base64.b64decode(key, validate=True)) != 32:
        raise ValueError("Invalid key length.")


def create_exclusive(path, content, mode):
    with os.fdopen(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, mode), "wb") as stream:
        stream.write(content)


def apply(request):
    peer = ipaddress.IPv4Address(request["peer"])
    server, public, psk = (request[key] for key in ("server", "public", "preshared"))
    for key in (server, public, psk):
        validate_key(key)
    if not re.fullmatch(r"specula-[a-z0-9-]{1,30}", request["label"]):
        raise ValueError("Invalid label.")
    network_data = in_container("ip", "-4", "-o", "address", "show", DEVICE).decode("ascii")
    addresses = re.findall(r" inet ([0-9./]+)", network_data)
    if len(addresses) != 1:
        raise ValueError("Unexpected server address list.")
    interface = ipaddress.IPv4Interface(addresses[0])
    if peer not in interface.network or peer in (interface.ip, interface.network.network_address, interface.network.broadcast_address):
        raise ValueError("The test address is outside the available tunnel subnet.")
    if in_container("awg", "show", DEVICE, "public-key").decode("ascii").strip() != server:
        raise ValueError("Client template does not match the live AWG server.")
    live = read_peers()
    if public in live or GUARD.exists() or GUARD_IMPL.exists():
        raise ValueError("Peer or Specula guard already exists. Inspect the previous run.")
    allowed = in_container("awg", "show", DEVICE, "allowed-ips").decode("ascii")
    for line in allowed.splitlines():
        for value in line.replace(",", " ").split()[1:]:
            if value != "(none)" and peer in ipaddress.ip_network(value, strict=False):
                raise ValueError("Test address overlaps an existing peer.")
    before = checksum()
    backup = ROOT / (request["label"] + "-" + datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ"))
    backup.mkdir(mode=0o700)
    saved = backup / "awg0.conf.before"
    command("/usr/bin/docker", "cp", f"{CONTAINER}:{CONFIG}", str(saved))
    saved.chmod(0o600)
    if command("/usr/bin/sha256sum", str(saved)).decode("ascii").split()[0] != before or checksum() != before:
        raise ValueError("Concurrent change detected before peer registration.")

    block = (f"\n[Peer]\n# {request['label']}\nPublicKey = {public}\n"
             f"PresharedKey = {psk}\nAllowedIPs = {peer}/32\n").encode("ascii")
    added = False
    persisted = False
    guard_created = False
    impl_created = False
    after = None
    try:
        in_container("awg", "set", DEVICE, "peer", public, "preshared-key", "/dev/stdin",
                     "allowed-ips", f"{peer}/32", data=(psk + "\n").encode("ascii"))
        added = True
        if read_peers() != live | {public}:
            raise RuntimeError("Unexpected live peer set after the additive change.")
        in_container("sh", "-c", REPLACE_CONFIG, "_", CONFIG, before, data=block)
        persisted = True
        after = checksum()
        create_exclusive(GUARD_IMPL, request["guard"].encode("utf-8"), 0o700)
        impl_created = True
        wrapper = (
            "#!/bin/sh\n"
            f'[ "$#" -eq 1 ] && [ "$1" = "{peer}" ] || exit 2\n'
            f'SSH_ORIGINAL_COMMAND="specula-awg-status $1" exec /usr/bin/python3 {GUARD_IMPL} '
            f"--peer {peer} --container {CONTAINER} --interface {DEVICE}\n"
        )
        create_exclusive(GUARD, wrapper.encode("ascii"), 0o755)
        guard_created = True
        check = command(str(GUARD), str(peer)).decode("ascii").strip()
        if not check.startswith(f"SPECULA-AWG-1 {peer} ") or read_peers() != live | {public}:
            raise RuntimeError("Peer guard verification failed.")
    except Exception:
        if guard_created:
            GUARD.unlink()
        if impl_created:
            GUARD_IMPL.unlink()
        if persisted and after is not None and checksum() == after:
            command("/usr/bin/docker", "cp", str(saved), f"{CONTAINER}:{CONFIG}")
        if added:
            in_container("awg", "set", DEVICE, "peer", public, "remove")
        raise
    return {"status": "registered", "backup": str(backup), "peers_before": len(live), "peers_after": len(live) + 1}


if __name__ == "__main__":
    os.umask(0o077)
    ROOT.mkdir(mode=0o700, exist_ok=True)
    try:
        with (ROOT / "peer-setup.lock").open("a") as lease:
            fcntl.flock(lease, fcntl.LOCK_EX | fcntl.LOCK_NB)
            print(json.dumps(apply(json.load(sys.stdin))))
    except Exception as error:
        # Child errors can include sensitive arguments. Emit a bounded classification.
        with contextlib.suppress(OSError):
            print(json.dumps({"status": "setup_failed", "reason": type(error).__name__}))
        sys.exit(2)
