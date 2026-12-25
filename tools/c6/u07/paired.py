"""One synthetic client pair for the supervised loopback test. No remote hosts."""
import asyncio
import base64
import sys
from pathlib import Path
from time import perf_counter_ns

sys.path.insert(0, str(Path(__file__).resolve().parent))
from responder import receive, send, require, ssh, MSG_USERAUTH_REQUEST
from lab import leg
from transport import attempt
from types import SimpleNamespace


async def main():
    cfg = receive()
    port = cfg['port']
    require(1024 < port <= 65535 and cfg['epoch'] > 0)
    pins = [ssh.import_public_key(base64.b64decode(x, validate=True)) for x in cfg['pins']]
    require(len(pins) == 2 and pins[0] != pins[1])
    paths = [SimpleNamespace(index=i, port=port, epoch=cfg['epoch']) for i in range(2)]
    start = perf_counter_ns()
    traces = await asyncio.gather(*(attempt(p, [pin], 4) for p, pin in zip(paths, pins)))
    require(all(k < MSG_USERAUTH_REQUEST for t in traces for k in t.sent+t.received))
    send(dict(code='ssh_pair_v1', vad=leg(paths[0], traces[0], start),
              control=leg(paths[1], traces[1], start)))


if __name__ == '__main__':
    try:
        asyncio.run(main())
    except Exception:
        sys.exit(1)
