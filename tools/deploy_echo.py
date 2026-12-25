"""Install Specula's isolated HTTPS echo in the existing deployment user's home."""
import argparse
import base64
import pathlib
import re
import shlex
import subprocess


def ssh_from_deploy_env(path):
    settings = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        key, separator, value = line.partition("=")
        if separator and key.startswith("DEPLOY_"):
            settings[key.strip()] = value.strip().strip('"').strip("'")
    return [
        "ssh", "-p", settings["DEPLOY_PORT"], "-i", settings["DEPLOY_KEY"],
        "-o", "UserKnownHostsFile=" + settings["DEPLOY_KNOWN_HOSTS"],
        "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no", "-o", "BatchMode=yes",
        "-o", "ConnectTimeout=8", settings["DEPLOY_USER"] + "@" + settings["DEPLOY_HOST"],
    ]


REMOTE = r"""
set -eu
umask 077
name=$1
port=$2
payload=$3
directory="$HOME/.local/share/specula-echo"
unit="$HOME/.config/systemd/user/specula-echo.service"
mkdir -p "$directory" "$(dirname "$unit")"
if [ ! -e "$directory/https_echo.py" ]; then
    printf '%s' "$payload" | base64 -d > "$directory/https_echo.py"
else
    printf '%s' "$payload" | base64 -d | cmp -s - "$directory/https_echo.py"
fi
if [ ! -e "$directory/control-key.pem" ] && [ ! -e "$directory/control.crt" ]; then
    openssl req -new -x509 -newkey rsa:2048 -nodes -days 45 -subj "/CN=$name" -addext "subjectAltName=DNS:$name" -keyout "$directory/control-key.pem" -out "$directory/control.crt" 2>/dev/null
fi
test -s "$directory/control-key.pem"
test -s "$directory/control.crt"
if [ ! -e "$unit" ]; then
    cat > "$unit" <<EOF
[Unit]
Description=Specula HTTPS diagnostic control

[Service]
ExecStart=/usr/bin/python3 %h/.local/share/specula-echo/https_echo.py --bind 0.0.0.0 --port $port --cert %h/.local/share/specula-echo/control.crt --key %h/.local/share/specula-echo/control-key.pem
Restart=on-failure
NoNewPrivileges=true
UMask=0077

[Install]
WantedBy=default.target
EOF
fi
grep -q -F -- "--port $port --cert" "$unit"
systemctl --user daemon-reload
systemctl --user enable --now specula-echo.service >&2
systemctl --user is-active --quiet specula-echo.service
curl -fsS --noproxy '*' --retry 4 --retry-connrefused --max-time 3 --cacert "$directory/control.crt" --resolve "$name:$port:127.0.0.1" "https://$name:$port/echo" >/dev/null
cat "$directory/control.crt"
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--env", required=True, type=pathlib.Path)
    parser.add_argument("--dns-name", required=True)
    parser.add_argument("--port", type=int, default=8443)
    parser.add_argument("--certificate-out", required=True, type=pathlib.Path)
    args = parser.parse_args()
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9.-]{0,80}", args.dns_name) or not 1024 <= args.port <= 65535:
        parser.error("invalid unprivileged port or DNS name")
    if args.certificate_out.exists():
        parser.error("certificate destination already exists")
    body = pathlib.Path(__file__).with_name("https_echo.py").read_bytes()
    payload = base64.b64encode(body).decode("ascii")
    target = "bash -s -- " + " ".join(map(shlex.quote, [args.dns_name, str(args.port), payload]))
    result = subprocess.run(ssh_from_deploy_env(args.env) + [target], input=REMOTE.encode("utf-8"),
                            stdout=subprocess.PIPE, timeout=50)
    if result.returncode:
        parser.exit(2, f"Remote HTTPS setup did not complete (SSH exit {result.returncode}).\n")
    if not result.stdout.startswith(b"-----BEGIN CERTIFICATE-----") or len(result.stdout) > 4000:
        raise RuntimeError("Host did not return the control's public certificate.")
    with args.certificate_out.open("xb") as stream:
        stream.write(result.stdout)
    print("Specula echo is active and passed local TLS verification.")


if __name__ == "__main__":
    main()
