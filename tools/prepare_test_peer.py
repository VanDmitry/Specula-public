"""Generate a separate AWG keypair locally and register one explicitly authorized test peer."""
import argparse
import base64
import ipaddress
import json
import pathlib
import re
import secrets
import shlex
import subprocess
import sys
import zlib

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey


def template_config(path):
    text = path.read_text(encoding="utf-8-sig").strip()
    if not text.startswith("vpn://"):
        raise ValueError("Expected an Amnezia AWG export.")
    encoded = text[6:]
    decoded = base64.urlsafe_b64decode(encoded + "=" * (-len(encoded) % 4))
    saved = json.loads(zlib.decompress(decoded[4:]))
    (container,) = [item for item in saved["containers"] if "awg" in item]
    return json.loads(container["awg"]["last_config"])["config"]


def key_bytes(raw):
    return base64.b64encode(raw).decode("ascii")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--roles", required=True, type=pathlib.Path)
    parser.add_argument("--ssh-config", required=True, type=pathlib.Path)
    parser.add_argument("--template", required=True, type=pathlib.Path)
    parser.add_argument("--private-output", required=True, type=pathlib.Path)
    parser.add_argument("--cli", required=True, type=pathlib.Path)
    parser.add_argument("--peer", required=True, type=ipaddress.IPv4Address)
    parser.add_argument("--label", required=True)
    args = parser.parse_args()
    if not re.fullmatch(r"specula-[a-z0-9-]{1,30}", args.label):
        parser.error("invalid peer label")
    if args.private_output.exists():
        parser.error("protected profile already exists; verify the previous operation")
    roles = json.loads(args.roles.read_text(encoding="utf-8-sig"))
    destination = str(ipaddress.IPv4Address(roles["service"]))
    config = template_config(args.template)
    (server,) = re.findall(r"(?m)^[ \t]*PublicKey\s*=\s*([^\s]+)", config)
    key = X25519PrivateKey.generate()
    private = key_bytes(key.private_bytes(serialization.Encoding.Raw, serialization.PrivateFormat.Raw,
                                         serialization.NoEncryption()))
    public = key_bytes(key.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw))
    psk = key_bytes(secrets.token_bytes(32))
    config, count = re.subn(r"(?m)^\s*PrivateKey\s*=.*$", "PrivateKey = " + private, config)
    if count != 1:
        raise ValueError("Invalid client template structure.")
    config, count = re.subn(r"(?m)^\s*PresharedKey\s*=.*$", "PresharedKey = " + psk, config)
    if count == 0:
        config = config.replace("[Peer]", "[Peer]\nPresharedKey = " + psk)
    elif count != 1:
        raise ValueError("Invalid client template structure.")
    config, count = re.subn(r"(?m)^\s*Address\s*=.*$", f"Address = {args.peer}/32", config)
    if count != 1:
        raise ValueError("Invalid client template structure.")
    subprocess.run([str(args.cli.resolve()), "protect-stdin", str(args.private_output.resolve())],
                   input=config.encode("utf-8"), check=True, timeout=12)

    folder = pathlib.Path(__file__).parent
    request = {
        "server": server, "public": public, "preshared": psk, "peer": str(args.peer), "label": args.label,
        "guard": (folder / "awg_peer_guard.py").read_text(encoding="utf-8"),
    }
    script = (folder / "test_peer_remote.py").read_text(encoding="utf-8")
    ssh = ["ssh", "-F", str(args.ssh_config), "-o", "ProxyJump=none", "-o", "HostName=" + destination,
           "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no", "-o", "BatchMode=yes",
           "-o", "ConnectTimeout=6", "vpn-via-jump", "python3 -c " + shlex.quote(script)]
    result = subprocess.run(ssh, input=json.dumps(request).encode("utf-8"), stdout=subprocess.PIPE, timeout=60)
    reply = json.loads(result.stdout)
    if result.returncode or reply.get("status") != "registered":
        print("Peer setup was not confirmed. Inspect the server and keep the protected profile for reconciliation.", file=sys.stderr)
        return 2
    print(json.dumps({key: reply[key] for key in ("status", "backup", "peers_before", "peers_after")}))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:
        # Never include subprocess input, the existing template, or key bytes.
        print(f"Peer setup failed ({type(error).__name__}). Check state before retrying.", file=sys.stderr)
        sys.exit(2)
