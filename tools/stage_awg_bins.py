"""Stage only the approved AWG container's executable components into the local WSL lab."""
import argparse
import hashlib
import ipaddress
import json
import pathlib
import re
import subprocess
import sys


FILES = {
    "/usr/bin/awg": "awg.bin",
    "/usr/bin/amneziawg-go": "amneziawg-go",
    "/lib/ld-musl-x86_64.so.1": "ld-musl-x86_64.so.1",
}

INSTALL = r"""
set -eu
file=$1
expected=$2
directory=/opt/specula/bin
install -d -m 755 "$directory"
temporary=$(mktemp "$directory/.stage.XXXXXX")
trap 'rm -f -- "$temporary"' EXIT
cat > "$temporary"
actual=$(sha256sum "$temporary")
test "${actual%% *}" = "$expected"
if [ -e "$directory/$file" ]; then
    cmp -s "$temporary" "$directory/$file"
else
    chmod 755 "$temporary"
    mv "$temporary" "$directory/$file"
fi
"""

WRAPPER = b'#!/bin/sh\nexec /opt/specula/bin/ld-musl-x86_64.so.1 /opt/specula/bin/awg.bin "$@"\n'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--roles", required=True, type=pathlib.Path)
    parser.add_argument("--ssh-config", required=True, type=pathlib.Path)
    parser.add_argument("--distribution", default="Ubuntu")
    args = parser.parse_args()
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_.-]{0,40}", args.distribution):
        parser.error("invalid WSL distribution")
    roles = json.loads(args.roles.read_text(encoding="utf-8-sig"))
    service = str(ipaddress.IPv4Address(roles["service"]))
    ssh = ["ssh", "-F", str(args.ssh_config), "-o", "ProxyJump=none", "-o", "HostName=" + service,
           "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no", "-o", "BatchMode=yes",
           "-o", "ConnectTimeout=6", "vpn-via-jump"]
    wsl = ["wsl.exe", "-d", args.distribution, "-u", "root", "--exec"]
    binaries = {"awg": WRAPPER}
    for path, name in FILES.items():
        result = subprocess.run(ssh + [f"/usr/bin/docker exec amnezia-awg2 cat {path}"], capture_output=True,
                                check=True, timeout=30)
        if not result.stdout.startswith(b"\x7fELF") or not 1_000 <= len(result.stdout) <= 30_000_000:
            raise ValueError(f"{name} does not look like the expected Linux executable.")
        binaries[name] = result.stdout
    for name, blob in binaries.items():
        digest = hashlib.sha256(blob).hexdigest()
        subprocess.run(wsl + ["sh", "-c", INSTALL, "_", name, digest], input=blob, check=True, timeout=20)
        print(f"{name} {digest}")
    subprocess.run(wsl + ["/opt/specula/bin/awg", "--version"], check=True, timeout=8)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:
        print(f"AWG staging failed ({type(error).__name__}).", file=sys.stderr)
        sys.exit(2)
