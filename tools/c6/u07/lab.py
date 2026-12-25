"""Run with python -I -S -B. No external targets, arguments, operator inputs or files."""
import asyncio
import json
from pathlib import Path
import sys
from time import perf_counter_ns as monotonic_ns
from uuid import uuid4

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parents[2] / '.build' / 'u07-deps'), str(HERE)]
from transport import (Client, Endpoint, Responder, ROLES, STEPS, Trace, attempt, now,
                       MSG_SERVICE_ACCEPT, MSG_SERVICE_REQUEST, MSG_USERAUTH_REQUEST)


class FailedWrite(Responder):
    def write_reply(self, data):
        raise ConnectionError()


class Silent(Responder):
    def _send_version(self):
        pass


class EarlyClose(Responder):
    def _send_version(self):
        self._transport.close()


def require(ok):
    if not ok:
        raise AssertionError('U07 transport assertion')


def leg(endpoint, trace, start):
    index = endpoint.index
    n = len(trace.phases)
    binding = dict(target=index+1, host=index+1, endpoint=index+1, trust=index+1,
                   port=endpoint.port, family=4, conditions=1, path='system',
                   peerConfirmed=n>0)
    item = dict(role=trace.role, attempt=str(uuid4()), epoch=trace.epoch,
                method='ssh_transport_v1', binding=binding, startUtc=trace.utc,
                offsetMs=(trace.start-start)/1e6, clockErrorMs=1, phases=trace.phases,
                elapsedMs=trace.elapsed_ms)
    if trace.tag:
        item['tag'] = trace.tag
    if n == len(STEPS):
        require(not trace.error)
        item.update(code='ssh_transport_verified', ssh_transport_ms=trace.phases[-1]['ms'])
    else:
        item.update(code='inconclusive' if trace.error == 'unknown' else 'ssh_transport_failed',
                    next=STEPS[n], reason=trace.error)
    return item


def event(endpoint, trace):
    item = dict(eventId=str(uuid4()), source=endpoint.index+1, role=trace.role,
                epoch=trace.epoch, endpoint=endpoint.index+1, startUtc=trace.utc,
                clockErrorMs=1, phases=trace.phases, stage=trace.phases[-1]['name'])
    if trace.error:
        item['error'] = trace.error
    if trace.tag:
        item['tag'] = trace.tag
    return item


async def run_case(case):
    a = Endpoint(0, 3, {'lost_a': FailedWrite, 'silent': Silent,
                        'early': EarlyClose}.get(case, Responder), 0 if case=='limited' else 2)
    b = Endpoint(1, 3, FailedWrite if case=='lost_b' else Responder)
    await a.open()
    try:
        await b.open(a.port)
        try:
            require(a.public != b.public and a.address != b.address and a.port == b.port)
            before = now()
            start = monotonic_ns()
            pins = [b.public] if case=='wrong_pin' else [a.public]
            if case=='overlap':
                # The previous generation is unique to A. Never trust B for A.
                pins = [Endpoint(0, 2).public, a.public]
            clients = await asyncio.gather(attempt(a, pins, 0.4 if case=='silent' else 3),
                                           attempt(b, [b.public]))
            for endpoint in (a, b):
                require(len(endpoint.traces)==1)
                await asyncio.wait_for(endpoint.traces[0].done.wait(), 3)
                require(not endpoint.active)
            servers = [ep.traces[0] for ep in (a, b)]
            for trace in [*clients, *servers]:
                require(all(k < MSG_USERAUTH_REQUEST for k in trace.sent + trace.received))
            for client, server in zip(clients, servers):
                if not client.error:
                    require(client.tag and client.tag==server.tag)
                    require(client.sent.count(MSG_SERVICE_REQUEST)==1)
                    require(server.received.count(MSG_SERVICE_REQUEST)==1)
                    require(server.sent.count(MSG_SERVICE_ACCEPT)==1)
                    require(client.received.count(MSG_SERVICE_ACCEPT)==1)
                    require([p['name'] for p in client.phases]==list(STEPS))
            if case in ('ok','overlap','missing_a','missing_b'):
                require(not any(c.error for c in clients))
                require(clients[0].tag!=clients[1].tag)
            elif case=='lost_b':
                require(not clients[0].error and clients[1].error and servers[1].error=='write')
            else:
                require(clients[0].error and not clients[1].error)
                if case=='lost_a':
                    require(servers[0].error=='write')
                if case=='wrong_pin':
                    require(clients[0].error=='pin_mismatch' and not clients[0].tag)
                if case=='silent':
                    require(clients[0].error=='timeout' and clients[1].elapsed_ms<clients[0].elapsed_ms)
                if case=='limited':
                    require(a.limited==1 and not clients[0].tag)
            events, coverage = [], []
            for endpoint, server in zip((a,b), servers):
                missing = case == ('missing_a' if endpoint is a else 'missing_b')
                if not missing:
                    events.append(event(endpoint,server))
                coverage.append(dict(source=endpoint.index+1,role=server.role,epoch=server.epoch,
                    boot=str(uuid4()),version=1,sinceUtc=before,throughUtc=now(),ready=True,
                    restarts=0,limited=endpoint.limited,missing=int(missing),queued=int(not missing),
                    ingressObserved=False))
            return dict(case=case, pair=dict(code='ssh_pair_v1',vad=leg(a,clients[0],start),
                        control=leg(b,clients[1],start)),events=events,coverage=coverage)
        finally:
            await b.close()
    finally:
        await a.close()


async def run():
    # Reject a forbidden type before encoding/dispatch; no auth packet is constructed.
    for cls in (Client,Responder):
        guard = object.__new__(cls)
        guard.trace = Trace(ROLES[0], 1)
        guard.abort = lambda: None
        for kind in (MSG_USERAUTH_REQUEST, 80, 90, 98):
            for check in (guard.send_packet,guard.log_received_packet):
                try:
                    check(kind)
                except Exception as exc:
                    require(type(exc).__name__=='ProtocolError')
                else:
                    raise AssertionError('unguarded SSH operation')
    return [await run_case(case) for case in
            ('ok','lost_a','lost_b','missing_a','missing_b','wrong_pin','early','silent','limited','overlap')]


if __name__ == '__main__':
    # Stdout is reserved for the typed synthetic fixture consumed by the C# test.
    json.dump(asyncio.run(run()),sys.stdout,separators=(',',':'),allow_nan=False)
