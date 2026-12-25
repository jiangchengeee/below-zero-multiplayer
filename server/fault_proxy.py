#!/usr/bin/env python3
"""TCP line fault proxy used only by protocol stress tests.

It forwards the game's newline-delimited protocol unchanged by default. A test
can arm a deterministic fault plan for one connected client after its join and
restore handshake has finished. The proxy never enters the mod or production
server path.
"""

from __future__ import annotations

import select
import socket
import threading
import time
from dataclasses import asdict, dataclass, field
from typing import Iterable


@dataclass(frozen=True)
class LineFaultPlan:
    """Faults applied to matching protocol lines in one direction."""

    types: frozenset[str] = frozenset()
    delay_seconds: float = 0.0
    jitter_seconds: float = 0.0
    drop_every: int = 0
    duplicate_every: int = 0
    reorder_every: int = 0
    reorder_timeout_seconds: float = 0.025
    disconnect_after: int = 0

    def matches(self, line: bytes) -> bool:
        if not self.types:
            return True
        message_type = line.split(b" ", 1)[0].rstrip(b"\r\n")
        return message_type.decode(errors="replace") in self.types

    def as_dict(self) -> dict[str, object]:
        result = asdict(self)
        result["types"] = sorted(self.types)
        return result


@dataclass
class FaultStats:
    forwarded: int = 0
    dropped: int = 0
    duplicated: int = 0
    reordered_pairs: int = 0
    delayed: int = 0
    disconnected: int = 0

    def as_dict(self) -> dict[str, int]:
        return asdict(self)


@dataclass
class _Session:
    client: socket.socket
    server: socket.socket
    upstream: LineFaultPlan | None = None
    downstream: LineFaultPlan | None = None
    closed: threading.Event = field(default_factory=threading.Event)
    lock: threading.Lock = field(default_factory=threading.Lock)
    pumps: list["_LinePump"] = field(default_factory=list)

    def close(self) -> None:
        if self.closed.is_set():
            return
        self.closed.set()
        for sock in (self.client, self.server):
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass

    def set_plans(
        self,
        upstream: LineFaultPlan | None,
        downstream: LineFaultPlan | None,
    ) -> None:
        with self.lock:
            self.upstream = upstream
            self.downstream = downstream
            for pump in self.pumps:
                pump.plan_changed()


class _LinePump(threading.Thread):
    def __init__(
        self,
        name: str,
        source: socket.socket,
        target: socket.socket,
        session: _Session,
        direction: str,
        stats: FaultStats,
        stats_lock: threading.Lock,
    ) -> None:
        super().__init__(name=name, daemon=True)
        self.source = source
        self.target = target
        self.session = session
        self.direction = direction
        self.stats = stats
        self.stats_lock = stats_lock
        self._plan_generation = 0
        self._pending: list[bytes] | None = None

    def plan_changed(self) -> None:
        self._plan_generation += 1

    def _current_plan(self) -> LineFaultPlan | None:
        with self.session.lock:
            return (
                self.session.upstream
                if self.direction == "upstream"
                else self.session.downstream
            )

    def _increment(self, name: str, amount: int = 1) -> None:
        with self.stats_lock:
            setattr(self.stats, name, getattr(self.stats, name) + amount)

    def _send(self, line: bytes) -> None:
        self.target.sendall(line)
        self._increment("forwarded")

    def _flush_pending(self) -> None:
        if self._pending is None:
            return
        pending, self._pending = self._pending, None
        for item in pending:
            self._send(item)

    def _forward(self, line: bytes, plan: LineFaultPlan, count: int) -> bool:
        if plan.disconnect_after and count >= plan.disconnect_after:
            self._increment("disconnected")
            self.session.close()
            return False
        if plan.drop_every and count % plan.drop_every == 0:
            self._increment("dropped")
            return True

        if plan.delay_seconds or plan.jitter_seconds:
            # Deterministic phases avoid timing-dependent test outcomes while
            # still exercising a mix of immediate and delayed lines.
            delay = plan.delay_seconds + plan.jitter_seconds * ((count % 3) / 2)
            if delay > 0:
                time.sleep(delay)
                self._increment("delayed")

        outgoing = [line, line] if (
            plan.duplicate_every and count % plan.duplicate_every == 0
        ) else [line]
        if len(outgoing) == 2:
            self._increment("duplicated")

        if self._pending is not None:
            # Reverse the two logical sends while keeping duplicates attached
            # to the line they copied.
            outgoing = outgoing + self._pending
            self._pending = None
            self._increment("reordered_pairs")
        elif plan.reorder_every and count % plan.reorder_every == 0:
            if self._pending is None:
                self._pending = outgoing
                return True

        for item in outgoing:
            self._send(item)
        return True

    def run(self) -> None:
        buffer = b""
        count = 0
        last_generation = self._plan_generation
        try:
            while not self.session.closed.is_set():
                plan = self._current_plan()
                wait_seconds = (
                    plan.reorder_timeout_seconds
                    if plan is not None and self._pending is not None
                    else 0.025
                )
                readable, _, _ = select.select([self.source], [], [], wait_seconds)
                if not readable:
                    # Reordering is a bounded delay. Never strand a lone
                    # mutation waiting for a "next" line that may only arrive
                    # after the client times out.
                    self._flush_pending()
                    continue
                chunk = self.source.recv(65536)
                if not chunk:
                    break
                buffer += chunk
                while b"\n" in buffer:
                    line, buffer = buffer.split(b"\n", 1)
                    line += b"\n"
                    plan = self._current_plan()
                    if plan is None:
                        self._flush_pending()
                        self._send(line)
                        continue
                    if self._plan_generation != last_generation:
                        last_generation = self._plan_generation
                        count = 0
                        self._flush_pending()
                    if not plan.matches(line):
                        # A held line must leave before any control message
                        # (for example LEASE_RELEASE) later in the stream.
                        self._flush_pending()
                        self._send(line)
                        continue
                    count += 1
                    if not self._forward(line, plan, count):
                        return
            self._flush_pending()
            if buffer:
                self._send(buffer)
        except OSError:
            pass
        finally:
            self.session.close()


class TcpFaultProxy:
    """One-listener TCP proxy with per-client directional fault plans."""

    def __init__(self, listen_host: str, listen_port: int, target_host: str,
                 target_port: int) -> None:
        self.target_host = target_host
        self.target_port = target_port
        self.listener = socket.socket()
        self.listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.listener.bind((listen_host, listen_port))
        self.listener.listen(128)
        self.listener.settimeout(0.2)
        self.address = self.listener.getsockname()
        self._stop = threading.Event()
        self._sessions: dict[int, _Session] = {}
        self._lock = threading.Lock()
        self._stats_lock = threading.Lock()
        self.stats = FaultStats()
        self._thread = threading.Thread(
            target=self._serve, name="bzm-fault-proxy", daemon=True)

    def start(self) -> None:
        self._thread.start()

    def close(self) -> None:
        self._stop.set()
        try:
            self.listener.close()
        except OSError:
            pass
        with self._lock:
            sessions = list(self._sessions.values())
            self._sessions.clear()
        for session in sessions:
            session.close()
        if self._thread.is_alive():
            self._thread.join(timeout=2)

    def arm(
        self,
        client_port: int,
        upstream: LineFaultPlan | None = None,
        downstream: LineFaultPlan | None = None,
    ) -> None:
        with self._lock:
            session = self._sessions.get(client_port)
        if session is None:
            raise KeyError(f"proxy session for client port {client_port} is gone")
        session.set_plans(upstream, downstream)

    def _serve(self) -> None:
        while not self._stop.is_set():
            try:
                client, _address = self.listener.accept()
            except socket.timeout:
                self._prune_closed_sessions()
                continue
            except OSError:
                return
            try:
                server = socket.create_connection(
                    (self.target_host, self.target_port), timeout=5)
                client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                server.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            except OSError:
                client.close()
                continue
            client_port = client.getpeername()[1]
            session = _Session(client=client, server=server)
            upstream = _LinePump(
                f"proxy-up-{client_port}", client, server, session,
                "upstream", self.stats, self._stats_lock)
            downstream = _LinePump(
                f"proxy-down-{client_port}", server, client, session,
                "downstream", self.stats, self._stats_lock)
            with session.lock:
                session.pumps = [upstream, downstream]
            with self._lock:
                self._sessions[client_port] = session
            upstream.start()
            downstream.start()

    def _prune_closed_sessions(self) -> None:
        with self._lock:
            closed = [
                port for port, session in self._sessions.items()
                if session.closed.is_set()
            ]
            for port in closed:
                del self._sessions[port]


def fault_plan(
    types: Iterable[str],
    *,
    delay: float = 0.0,
    jitter: float = 0.0,
    drop_every: int = 0,
    duplicate_every: int = 0,
    reorder_every: int = 0,
    reorder_timeout: float = 0.025,
    disconnect_after: int = 0,
) -> LineFaultPlan:
    return LineFaultPlan(
        types=frozenset(types),
        delay_seconds=delay,
        jitter_seconds=jitter,
        drop_every=drop_every,
        duplicate_every=duplicate_every,
        reorder_every=reorder_every,
        reorder_timeout_seconds=reorder_timeout,
        disconnect_after=disconnect_after,
    )
