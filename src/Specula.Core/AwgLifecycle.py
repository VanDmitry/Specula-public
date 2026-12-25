"""Linux owner and observer for a single AWG request. No persistent Linux files."""
import ctypes
import json
import os
import re
import select
import signal
import socket
import struct
import subprocess
import sys
import time

libc = ctypes.CDLL(None, use_errno=True)
NEWNS, NEWPID, NEWNET = 0x20000, 0x20000000, 0x40000000
KILL = signal.SIGKILL
clock = lambda: time.clock_gettime(time.CLOCK_BOOTTIME)


def require(ok):
    if not ok:
        raise RuntimeError("lifecycle invariant")


def ns(kind, pid="self"):
    return os.stat("/proc/%s/ns/%s" % (pid, kind)).st_ino


def birth(pid):
    with open("/proc/%s/stat" % pid) as f:
        return int(f.read().rsplit(")", 1)[1].split()[19])


pause_after = set()


def send(fd, obj):
    data = json.dumps(obj, separators=(",", ":")).encode() + b"\n"
    require(len(data) <= 4096 and os.write(fd, data) == len(data))
    if obj.get("stage") in pause_after:
        signal.pause()


def run(*args, data=b""):
    return subprocess.run(args, input=data, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, check=True).stdout


def index(name):
    try:
        return socket.if_nametoindex(name)
    except OSError:
        return 0


def ip(*args):
    run("/usr/sbin/ip", *args)


def curl_echo(cfg):
    trust = ["--cacert", cfg["ca"]] if cfg.get("ca") else []
    args = ["/usr/bin/curl", "-q", "--globoff", "-4fsS", "--noproxy", "*", "--max-time", "10",
            "--max-filesize", "128", "--proto", "=https", "--resolve", cfg["resolve"],
            "--header", "Cache-Control: no-cache", "--write-out", "\n%{http_code} %{time_total}", *trust, cfg["url"]]
    header = None
    if cfg.get("bearer") is not None:
        host = cfg["resolve"].partition(":")[0]
        require(re.fullmatch(r"[a-zA-Z0-9.-]{1,253}", host) and cfg.get("ca") and
                cfg["resolve"] == host + ":8443:" + cfg["echo"] and
                re.fullmatch(r"[0-9.]+", cfg["echo"]) and
                cfg["url"] == "https://" + host + ":8443/echo?specula=" + cfg["run"] and
                re.fullmatch("[a-f0-9]{64}", cfg["bearer"]) and
                re.fullmatch("[A-Za-z0-9+/]{43}=", cfg["pin"]))
        args[-1:-1] = ["--pinnedpubkey", "sha256//" + cfg["pin"], "--header", "@-"]
        header = ("Authorization: Bearer " + cfg["bearer"] + "\n").encode("ascii")
    result = subprocess.run(args, input=header, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    body, separator, trailer = result.stdout.rpartition(b"\n")
    status, _, seconds = trailer.partition(b" ")
    # -f alone allows redirects. Require curl's own final status, never a body line.
    rc = result.returncode
    # A missing or malformed write-out is not an observed HTTP rejection.
    if cfg.get("strictResult") and not rc and (not separator or not re.fullmatch(rb"[1-5][0-9]{2}", status)
                                               or not re.fullmatch(rb"[0-9]+(?:\.[0-9]+)?", seconds)):
        return rc, "", "", 0
    if not rc and (not separator or not re.fullmatch(rb"200", status)
                   or not re.fullmatch(rb"[0-9]+(?:\.[0-9]+)?", seconds)):
        rc = 22
    return rc, seconds[:32].decode("ascii", "replace"), body.decode("ascii", "replace") if len(body) <= 128 else "", int(status) if re.fullmatch(rb"[0-9]{3}", status) else 0


def endpoint(cfg, name, event, go, ready):
    # The second network namespace has no bind mount or globally visible name.
    require(libc.unshare(NEWNET) == 0)
    send(event, dict(stage="target", target=ns("net"), targetPid=os.getpid(),
                     targetBirth=birth("self")))
    os.write(ready, b"T")
    os.close(ready)
    require(os.read(go, 1) == b"G")
    ip("link", "set", "lo", "up")
    require(index(name) > 0)
    send(event, dict(stage="arrived", targetIndex=index(name)))
    if cfg["lab"]:
        # Local substitute. Neither the dummy interface nor the socket transmits.
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as control:
            control.bind(("127.0.0.1", 0))
            send(event, dict(stage="ready", innerSocket=os.fstat(control.fileno()).st_ino))
            if cfg["lab"] == "normal":
                time.sleep(.08)
                return
            while True:
                signal.pause()
    ip("addr", "add", cfg["peer"] + "/32", "dev", name)
    ip("link", "set", name, "mtu", "1280", "up")
    ip("route", "add", cfg["echo"] + "/32", "dev", name)
    rc, seconds, body, status = curl_echo(cfg)
    handshake = run(cfg["tool"], "show", name, "latest-handshakes").splitlines()
    good = len(handshake) == 1 and int(handshake[0].split()[-1]) > 0
    send(event, dict(stage="result", handshake=good, http=rc, status=status, seconds=seconds, body=body))


def pump(udp, target):
    buf, peer = bytearray(), None
    while True:
        done, status = os.waitpid(target, os.WNOHANG)
        if done:
            require(status == 0)
            return
        ready, _, _ = select.select([0, udp], [], [], .025)
        if 0 in ready:
            data = os.read(0, 65536)
            if not data:
                os._exit(20)
            buf.extend(data)
            while len(buf) >= 2:
                size = int.from_bytes(buf[:2], "big")
                require(0 < size <= 65507)
                if len(buf) < size + 2:
                    break
                if peer:
                    udp.sendto(buf[2:size+2], peer)
                del buf[:size+2]
        if udp in ready:
            data, addr = udp.recvfrom(65507)
            if peer is None:
                peer = addr
            if addr == peer and data:
                frame = struct.pack("!H", len(data)) + data
                while frame:
                    frame = frame[os.write(1, frame):]


def worker(cfg, event, gate):
    # PID 1 is the kernel's lifetime boundary. No work before the owner confirms
    # the pidfd and our parent-death signal. EOF before the grant is fail-closed.
    require(os.getpid() == 1 and libc.prctl(1, KILL, 0, 0, 0) == 0)
    if cfg["lab"].startswith("cancel-"):
        pause_after.add(cfg["lab"][7:])
    send(event, dict(stage="armed"))
    if os.read(gate, 1) != b"G":
        os._exit(23)  # Observer refused ownership before granting any resources.
    signal.signal(signal.SIGTERM, lambda *_: os._exit(21))
    signal.signal(signal.SIGALRM, lambda *_: os._exit(22))
    signal.setitimer(signal.ITIMER_REAL, cfg["timeout"] + .5)
    require(libc.unshare(NEWNS | NEWNET) == 0)
    # MS_REC | MS_PRIVATE: never propagate mounts to the distribution.
    require(libc.mount(None, b"/", None, 0x44000, None) == 0)
    require(libc.mount(b"proc", b"/proc", b"proc", 0, None) == 0)
    require(libc.mount(b"tmpfs", b"/run", b"tmpfs", 0, b"mode=755,size=4m") == 0)
    require(ns("net") != cfg["origin"] and ns("pid") == cfg["group"])
    name = cfg["device"]
    require(not index(name))
    send(event, dict(stage="source", source=ns("net"), mount=ns("mnt")))
    ip("link", "set", "lo", "up")
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        udp.bind(("127.0.0.1", 0))
        send(event, dict(stage="bound", relaySocket=os.fstat(udp.fileno()).st_ino))
        if cfg["lab"]:
            ip("link", "add", name, "type", "dummy")
        else:
            engine = subprocess.Popen([cfg["engine"], "-f", name], stdin=subprocess.DEVNULL,
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            send(event, dict(stage="engine", enginePid=engine.pid, engineBirth=birth(engine.pid)))
            while not index(name):
                require(engine.poll() is None)
                time.sleep(.05)
            key = cfg.pop("profile").encode() + b"Endpoint = 127.0.0.1:%d\n" % udp.getsockname()[1]
            run(cfg["tool"], "setconf", name, "/dev/stdin", data=key)
        require(index(name) > 0)
        send(event, dict(stage="created", sourceIndex=index(name)))
        read, write = os.pipe()
        done, ready = os.pipe()
        target = os.fork()
        if not target:
            os.close(write)
            udp.close()
            os.close(done)
            endpoint(cfg, name, event, read, ready)
            os._exit(0)
        os.close(read)
        os.close(ready)
        require(os.read(done, 1) == b"T")
        os.close(done)
        require(ns("net", target) not in (ns("net"), cfg["origin"]))
        ip("link", "set", name, "netns", str(target))
        require(not index(name))
        send(event, dict(stage="moved"))
        os.write(write, b"G")
        os.close(write)
        if cfg["lab"] == "hang":
            signal.signal(signal.SIGTERM, signal.SIG_IGN)
        pump(udp, target)
    send(event, dict(stage="done", stopped=clock()))

def process_ids():
    return [p for p in os.listdir("/proc") if p.isdigit()]


def census(record):
    # Independent parent, still in the original network and mount namespaces.
    # Inspect identities only. Do not retain unrelated PIDs, addresses or paths.
    require(ns("net") == record["origin"] and not index(record["device"]))
    held = {"%s:[%d]" % (kind, record[key]) for key, kind in
            (("source", "net"), ("target", "net"), ("mount", "mnt"), ("group", "pid"),
             ("relaySocket", "socket"), ("innerSocket", "socket")) if key in record}
    for pid in process_ids():
        try:
            if any(os.readlink("/proc/%s/ns/%s" % (pid, k)) in held for k in ("net", "pid", "mnt")):
                return False
            for fd in os.listdir("/proc/%s/fd" % pid):
                try:
                    if os.readlink("/proc/%s/fd/%s" % (pid, fd)) in held:
                        return False
                except FileNotFoundError:
                    pass
        except (FileNotFoundError, ProcessLookupError):
            pass
    return True


def observe(cfg):
    name = "sp" + cfg["run"][:12]
    cfg.update(origin=ns("net"), device=name)
    # The kernel holds this lock until the last reference is closed. No files.
    lock = socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM)
    lock.bind("\0specula-awg-v2-" + cfg["run"])
    require(not index(name))
    started = clock()
    deadline = started + cfg["timeout"]
    proof = dict(run=cfg["run"], distro=cfg["distro"], device=name, origin=cfg["origin"],
                 intended=["pid", "mnt", "source", "relay", "device", "target", "echo"],
                 boot=open("/proc/sys/kernel/random/boot_id").read().strip(), stages=[])
    # Only the next child is placed in a new PID namespace. The observer stays outside.
    events, notify = os.pipe()
    gate, grant = os.pipe()
    require(libc.unshare(NEWPID) == 0)
    child = os.fork()
    if not child:
        try:
            os.close(grant)
            os.close(events)
            cfg["group"] = ns("pid")
            worker(cfg, notify, gate)
            os._exit(0)
        except BaseException as ex:
            send(notify, dict(stage="fault", error=type(ex).__name__,
                              errno=getattr(ex, "errno", None), line=last_line(ex)))
            os._exit(70)
    os.close(notify)
    os.close(gate)
    # A pidfd refers to this exact child even if its numeric PID is reused.
    handle = os.pidfd_open(child)
    proof.update(pid=child, birth=birth(child), group=ns("pid", child))
    require(proof["group"] != ns("pid"))
    poll = select.poll()
    poll.register(handle, select.POLLIN)
    poll.register(events, select.POLLIN)
    poll.register(0, 0)  # observe hangup without consuming the relay stream
    cancelled = None
    cause = "exit"
    result = None
    pending = b""
    os.set_blocking(events, False)
    def stop(why, hard=False):
        nonlocal cause, cancelled
        if cancelled is None:
            cancelled, cause = clock(), why
        try:
            signal.pidfd_send_signal(handle, KILL if hard else signal.SIGTERM)
        except ProcessLookupError:
            pass

    def drain():
        nonlocal pending, result
        while True:
            try:
                chunk = os.read(events, 8192)
            except BlockingIOError:
                break
            if not chunk:
                if events in registered:
                    poll.unregister(events)
                    registered.discard(events)
                break
            pending += chunk
        while b"\n" in pending:
            line, pending = pending.split(b"\n", 1)
            msg = json.loads(line)
            stage = msg.pop("stage")
            proof["stages"].append(stage)
            if stage == "result":
                result = msg
                continue
            proof.update(msg)
            if stage == "armed" and cancelled is None:
                # A stale PID/birth pair, even for an existing process, cannot authorize work.
                expected = proof["birth"] + int(cfg["lab"] == "pid-reuse")
                proof["ownerVerified"] = birth(child) == expected and ns("pid", child) == proof["group"]
                os.write(grant, b"G" if proof["ownerVerified"] else b"N")
            if cfg["lab"] and stage == "ready":
                send(1, dict(ready=True, proof=proof))
            if cfg["lab"] == "cancel-" + stage:
                stop(stage, True)
            if cfg["lab"] == "crash" and stage == "ready":
                stop("crash", True)
            if cfg["lab"] == "observer-loss" and stage == "ready":
                os._exit(71)

    registered = {events}
    while True:
        ready = dict(poll.poll(20))
        if handle in ready:
            break
        if 0 in ready:
            poll.unregister(0)
            stop("channel")
        if events in ready:
            drain()
        now = clock()
        if now >= deadline and cancelled is None:
            stop("timeout")
        if cancelled is not None and now - cancelled > .2:
            stop(cause, True)
        require(now < deadline + 2)
    _, status = os.waitpid(child, 0)
    drain()
    reaped = clock()
    os.close(handle)
    os.close(grant)
    os.close(events)
    require(not pending and os.path.exists("/proc/self/ns/net"))
    require("source" not in proof or proof["source"] != proof["origin"])
    require("target" not in proof or proof["target"] not in (proof["source"], proof["origin"]))
    clean = census(proof)
    end = clock()
    proof.update(cause=cause, status=os.waitstatus_to_exitcode(status),
                 elapsedMs=round(1000*(end-started), 3),
                 cleanupMs=round(1000*(end-(cancelled or proof.get("stopped", reaped))), 3),
                 empty=clean, reaped=True)
    require(clean and end <= deadline + 3)
    if not proof.get("ownerVerified") or cfg["lab"] == "cleanup-failure":
        return dict(code="cleanup_unknown", proof=proof)
    return dict(code="clean", proof=proof, result=result if status == 0 else None)


def last_line(ex):
    tb = ex.__traceback__
    while tb.tb_next:
        tb = tb.tb_next
    return tb.tb_lineno


def main():
    try:
        # One bounded JSON line from the owning Windows process. Never log the input.
        cfg = json.loads(sys.stdin.buffer.readline(65537))
        require(re.fullmatch("[a-f0-9]{32}", cfg["run"]) and .1 <= cfg["timeout"] <= 40)
        require(cfg["distro"] == os.environ.get("WSL_DISTRO_NAME") and os.geteuid() == 0)
        require(hasattr(os, "pidfd_open") and hasattr(signal, "pidfd_send_signal"))
        verdict = observe(cfg)
    except BaseException as ex:
        verdict = dict(code="cleanup_unknown", error=type(ex).__name__,
                       errno=getattr(ex, "errno", None), line=last_line(ex))
    send(2, verdict)
    return 0 if verdict["code"] == "clean" else 72


if __name__ == "__main__":
    sys.exit(main())
