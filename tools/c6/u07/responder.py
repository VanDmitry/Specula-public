"""U07 single-role worker. Only loopback. The supervisor owns the journal and HTTPS."""
import asyncio
import base64
from collections import deque
import json
from pathlib import Path
import sys
from uuid import uuid4

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parents[2] / '.build' / 'u07-deps'), str(HERE)]
from transport import Endpoint, ROLES, MSG_USERAUTH_REQUEST, now, ssh


def require(ok):
    if not ok:
        raise ValueError()


def receive():
    line = sys.stdin.buffer.readline(4097)
    if not line:
        return None
    require(len(line) <= 4096 and line.endswith(b'\n'))
    return json.loads(line)


def send(message):
    print(json.dumps(message, separators=(',', ':'), allow_nan=False), flush=True)


class Evidence:
    def __init__(self, config):
        self.source = dict(source=config['source'], role=config['role'], epoch=config['epoch'])
        self.endpoint = config['endpoint']
        self.clock = config['clockErrorMs']
        self.boot = str(uuid4())
        self.queue = deque()
        self.missing = 0
        self.last = None

    def completed(self, trace):
        if (len(self.queue) >= 64 or not trace.phases or
                any(k >= MSG_USERAUTH_REQUEST for k in trace.sent + trace.received)):
            self.missing += 1
            return
        stage = trace.phases[-1]['name']
        event = dict(self.source, eventId=str(uuid4()), endpoint=self.endpoint,
                     startUtc=trace.utc, clockErrorMs=self.clock, stage=stage, phases=trace.phases,
                     error=trace.error or (None if stage == 'write_ok' else 'eof'), tag=trace.tag)
        self.queue.append(dict(id=event['eventId'], event=event))

    def snapshot(self, server):
        coverage = dict(self.source, boot=self.boot, version=1, sinceUtc=self.since,
                        throughUtc=now(), ready=server.server.is_serving(),
                        restarts=0, limited=server.limited, missing=self.missing,
                        queued=len(self.queue)+len(server.active), ingressObserved=False)
        return dict(id=str(uuid4()), coverage=coverage)

    def ack(self, identity):
        if self.last == identity and identity is not None:
            return True
        if not self.queue or identity != self.queue[0]['id']:
            return False
        self.last = self.queue.popleft()['id']
        return True


async def run():
    require(not sys.stdin.isatty() and not sys.stdout.isatty())
    cfg = receive()
    require(set(cfg) == {'role', 'source', 'endpoint', 'epoch', 'port', 'clockErrorMs', 'hostKey'})
    require(all(type(cfg[k]) is int and 0 < cfg[k] <= 2147483647 for k in ('source', 'endpoint', 'epoch')))
    require(type(cfg['port']) is int and (cfg['port'] == 0 or 1024 < cfg['port'] <= 65535))
    require(cfg['clockErrorMs'] is None or type(cfg['clockErrorMs']) is int and 0 <= cfg['clockErrorMs'] <= 60000)
    index = ROLES.index(cfg['role'])
    key = cfg.pop('hostKey')
    if key is not None:
        key = ssh.import_private_key(base64.b64decode(key, validate=True))
        require(key.get_algorithm() == 'ssh-ed25519')
    reports = Evidence(cfg)
    server = Endpoint(index, cfg['epoch'], completed=reports.completed, host_key=key)
    await server.open(cfg['port'])
    try:
        reports.since = now()
        send(dict(port=server.port, public=base64.b64encode(server.public.export_public_key()).decode('ascii')))
        while (command := await asyncio.to_thread(receive)) is not None:
            if command == 'pause':
                server.server.close()
                await server.server.wait_closed()
                async with asyncio.timeout(4):
                    while server.active:
                        await asyncio.sleep(.01)
                send(True)
            elif command == 'next':
                send(reports.queue[0] if reports.queue else None)
            elif command == 'coverage':
                send(reports.snapshot(server))
            elif isinstance(command, dict) and set(command) == {'ack'}:
                send(reports.ack(command['ack']))
            else:
                raise ValueError()
    finally:
        await server.close()


if __name__ == '__main__':
    try:
        asyncio.run(run())
    except Exception:
        sys.exit(1)
