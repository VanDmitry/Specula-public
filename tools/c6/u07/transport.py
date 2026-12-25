"""U07 isolated transport adapter. Only sockets created by the loopback fixture.
AsyncSSH owns SSH-2 negotiation, packet validation, encryption and service parsing.
Revalidate these hooks before changing the pinned library version.
"""
import asyncio
from dataclasses import dataclass, field
from datetime import datetime, timezone
from hashlib import sha256
from time import perf_counter_ns as monotonic_ns
from unittest.mock import patch
from uuid import uuid4

import asyncssh as ssh
from asyncssh.constants import (MSG_KEXINIT, MSG_NEWKEYS, MSG_SERVICE_REQUEST,
                                MSG_SERVICE_ACCEPT, MSG_USERAUTH_REQUEST)

if ssh.__version__ != '2.24.2':
    raise RuntimeError('unverified SSH adapter version')

ROLES = ('vad', 'control')
LOOPBACK = ('127.0.0.1', '127.0.0.2')
STEPS = ('tcp', 'ident', 'kexinit', 'host_verified', 'newkeys_both', 'service_accept')
OPTIONS = dict(config=None, kex_algs=['curve25519-sha256'],
               encryption_algs=['aes128-gcm@openssh.com'], compression_algs=['none'],
               x509_trusted_certs=None, x509_trusted_cert_paths=[],
               public_key_auth=False, password_auth=False, kbdint_auth=False,
               host_based_auth=False, gss_auth=False, gss_kex=False, login_timeout=2)


def now():
    return datetime.now(timezone.utc).isoformat()


@dataclass
class Trace:
    role: str
    epoch: int
    start: int = field(default_factory=monotonic_ns)
    utc: str = field(default_factory=now)
    phases: list = field(default_factory=list)
    sent: list = field(default_factory=list)
    received: list = field(default_factory=list)
    tag: str | None = None
    error: str | None = None
    elapsed_ms: float = 0
    written: int = 0
    done: asyncio.Event = field(default_factory=asyncio.Event)

    def mark(self, name):
        self.phases.append(dict(name=name, ms=(monotonic_ns()-self.start)/1e6))


class Transport:
    """Deny all authentication and connection-layer packets on both sides."""
    def __init__(self, trace, options):
        self.trace = trace
        self.local_tag = None
        self.service_write = False
        super().__init__(asyncio.get_running_loop(), options)

    def connection_made(self, transport):
        self.trace.mark('tcp' if self.is_client() else 'accepted')
        super().connection_made(transport)

    def connection_lost(self, exc):
        try:
            super().connection_lost(exc)
        finally:
            self.trace.done.set()

    def _send_kexinit(self):
        field_name = 'server_version' if self.is_client() else 'client_version'
        if not self.get_extra_info(field_name, '').startswith('SSH-2.0-') or len(self.trace.phases) != 1:
            raise ssh.ProtocolError('ident')
        self.trace.mark('ident')
        super()._send_kexinit()

    def send_newkeys(self, key, exchange_hash):
        # The first exchange hash is the session identifier. No rekey in this probe.
        if self.local_tag is not None:
            raise ssh.ProtocolError('unexpected rekey')
        context = f'SPECULA/U07/v1/{self.trace.epoch}/{self.trace.role}/'.encode('ascii')
        self.local_tag = sha256(context + exchange_hash).hexdigest().upper()
        if self.is_client():
            if self.get_server_host_key() is None:
                raise ssh.ProtocolError('missing host key')
            self.trace.mark('host_verified')
        super().send_newkeys(key, exchange_hash)

    def log_received_packet(self, kind, *args, **kwargs):
        # AsyncSSH calls this on the decrypted payload, before dispatch.
        self.trace.received.append(kind)
        if kind >= MSG_USERAUTH_REQUEST:
            self.abort()
            raise ssh.ProtocolError('transport boundary')

    def _send(self, data):
        super()._send(data)
        self.trace.written += len(data)

    def send_packet(self, kind, *args, **kwargs):
        self.trace.sent.append(kind)
        if kind >= MSG_USERAUTH_REQUEST:
            self.abort()
            raise ssh.ProtocolError('transport boundary')
        super().send_packet(kind, *args, **kwargs)

    def process_packet(self, kind, seq, packet):
        if kind >= MSG_USERAUTH_REQUEST:
            self.abort()
            raise ssh.ProtocolError('transport boundary')
        result = super().process_packet(kind, seq, packet)
        if kind == MSG_KEXINIT:
            async def negotiated():
                await result
                self.trace.mark('kexinit')
            return negotiated()
        if kind == MSG_NEWKEYS:
            if not self.local_tag or not self._recv_encryption or not self._send_encryption:
                raise ssh.ProtocolError('incomplete key switch')
            self.trace.tag = self.local_tag
            self.trace.mark('newkeys_both')
            if self.is_client():
                self.request_service()
        return result


class Client(Transport, ssh.SSHClientConnection):
    def send_service_request(self, service):
        # The library normally sends immediately after the local NEWKEYS.
        # Wait for the peer's NEWKEYS to record a separately proven phase.
        if service != b'ssh-userauth':
            raise ssh.ProtocolError('wrong service')
        self.requested = service

    def request_service(self):
        super().send_service_request(self.requested)

    def validate_server_host_key(self, data):
        try:
            return super().validate_server_host_key(data)
        except ssh.HostKeyNotVerifiable:
            self.trace.error = 'pin_mismatch'
            raise

    def try_next_auth(self, **kwargs):
        # Called by the library only after checking the exact encrypted service
        # accept. Never call the base implementation (even the "none" method).
        if (self.trace.received[-1] != MSG_SERVICE_ACCEPT or
                self.trace.sent.count(MSG_SERVICE_REQUEST) != 1 or
                tuple(p['name'] for p in self.trace.phases) != STEPS[:-1]):
            raise ssh.ProtocolError('unexpected service acceptance')
        self.trace.mark('service_accept')
        self._transport.close()


class Responder(Transport, ssh.SSHServerConnection):
    def send_packet(self, kind, *args, **kwargs):
        if kind != MSG_SERVICE_ACCEPT:
            return super().send_packet(kind, *args, **kwargs)
        if self.trace.received[-1] != MSG_SERVICE_REQUEST or not self.trace.tag:
            raise ssh.ProtocolError('unexpected request')
        self.trace.mark('request_seen')
        self.trace.mark('reply_built')
        self.service_write = True
        try:
            super().send_packet(kind, *args, **kwargs)
        finally:
            self.service_write = False
            if self._transport:
                self._transport.close()

    def _send(self, data):
        if not self.service_write:
            return super()._send(data)
        # AsyncSSH normally suppresses ConnectionError here. Record the actual
        # return of the local transport.write separately from client receipt.
        try:
            if not self._transport or self._transport.is_closing():
                raise ConnectionError()
            self.write_reply(data)
        except OSError:
            self.trace.mark('write_failed')
            self.trace.error = 'write'
            self.abort()
        else:
            self.trace.written += len(data)
            self.trace.mark('write_ok')

    def write_reply(self, data):
        self._transport.write(data)


def client_options(index, port, public_keys):
    if not public_keys:
        raise ValueError('no_trust')
    # Options construction otherwise asks the OS for the local account name.
    with patch('asyncssh.connection.getpass.getuser', return_value=''):
        return ssh.SSHClientConnectionOptions(
            **OPTIONS, host=LOOPBACK[index], port=port, username='', client_keys=None,
            client_host_keys=None, client_host_keysign=False, agent_path=None,
            agent_identities=None, agent_forwarding=False, pkcs11_provider=None,
            known_hosts=(public_keys, [], []), server_host_key_algs=['ssh-ed25519'])


class Endpoint:
    """An ephemeral test endpoint. Addresses are fixed internally, never inputs."""
    def __init__(self, index, epoch, responder=Responder, limit=2, *, completed=None, host_key=None):
        self.index, self.epoch, self.limit = index, epoch, limit
        self.address = LOOPBACK[index]
        self.responder = responder
        self.completed = completed
        key = host_key or ssh.generate_private_key('ssh-ed25519')
        self.public = key.convert_to_public()
        self.options = ssh.SSHServerConnectionOptions(
            **OPTIONS, server_host_keys=[key], rdns_lookup=False, agent_forwarding=False)
        self.traces = []
        self.active = set()
        self.limited = 0

    def factory(self):
        owner = self
        class Limited(self.responder):
            def connection_made(self, transport):
                if len(owner.active) >= owner.limit:
                    owner.limited += 1
                    self.trace.mark('accepted')
                    self.trace.error = 'limited'
                    transport.close()
                    return
                owner.active.add(self)
                super().connection_made(transport)

            def connection_lost(self, exc):
                owner.active.discard(self)
                try:
                    super().connection_lost(exc)
                finally:
                    if owner.completed is not None:
                        owner.completed(self.trace)
        trace = Trace(ROLES[self.index], self.epoch)
        if self.completed is None:
            self.traces.append(trace)
        return Limited(trace, self.options)

    async def open(self, port=0):
        self.server = await asyncio.get_running_loop().create_server(
            self.factory, self.address, port, backlog=4)
        self.port = self.server.sockets[0].getsockname()[1]

    async def close(self):
        self.server.close()
        for conn in tuple(self.active):
            conn.abort()
        await self.server.wait_closed()


async def attempt(endpoint, pins, timeout=3):
    index = endpoint.index
    opts = client_options(index, endpoint.port, pins)
    trace = Trace(ROLES[index], endpoint.epoch)
    transport = None
    try:
        async with asyncio.timeout(timeout):
            transport, _ = await asyncio.get_running_loop().create_connection(
                lambda: Client(trace, opts), LOOPBACK[index], endpoint.port)
            if transport.get_extra_info('peername')[:2] != (LOOPBACK[index], endpoint.port):
                raise RuntimeError('unverified destination')
            await trace.done.wait()
    except TimeoutError:
        trace.error = 'timeout'
    except ConnectionRefusedError:
        trace.error = 'refused'
    except ConnectionResetError:
        trace.error = 'reset'
    finally:
        if transport:
            transport.close()
        trace.elapsed_ms = (monotonic_ns()-trace.start)/1e6
    if not trace.error and len(trace.phases) < len(STEPS):
        trace.error = 'eof' if trace.phases else 'unknown'
    return trace
