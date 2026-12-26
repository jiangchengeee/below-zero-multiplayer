#!/usr/bin/env python3
"""Deterministic application-line TCP fault injection for protocol E2E.

The proxy forwards complete newline-delimited messages. Rules can drop,
duplicate or delay one direction; a delayed line lets later lines pass,
which also exercises application-level reordering.
"""

from __future__ import annotations

import random
import socket
import threading
from dataclasses import dataclass, field


@dataclass
class Rule:
    direction: str
    needle: bytes
    action: str
    remaining: int = 1
    probability: float = 1.0
    delay_seconds: float = 0.0
    rng: random.Random = field(default_factory=random.Random)
    matched: int = 0
    fired: int = 0


class LineFaultProxy:
    """One-listener TCP proxy with thread-safe, inspectable fault rules."""

    def __init__(self, backend_host: str, backend_port: int, name: str = "proxy"):
        self.backend_host = backend_host
        self.backend_port = backend_port
        self.name = name
        self._listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self._listener.bind(("127.0.0.1", 0))
        self._listener.listen()
        self._listener.settimeout(0.2)
        self.port = int(self._listener.getsockname()[1])
        self._rules: list[Rule] = []
        self._sockets: set[socket.socket] = set()
        self._timers: set[threading.Timer] = set()
        self._stop = threading.Event()
        self._lock = threading.Lock()
        self._accept_thread = threading.Thread(
            target=self._accept_loop, name=f"{name}-accept", daemon=True)

    def start(self) -> "LineFaultProxy":
        self._accept_thread.start()
        return self

    def add_rule(
        self,
        direction: str,
        needle: str | bytes,
        action: str,
        *,
        triggers: int = 1,
        probability: float = 1.0,
        delay_seconds: float = 0.0,
        seed: int = 1,
        prepend: bool = False,
    ) -> None:
        if direction not in {"c2s", "s2c"}:
            raise ValueError(f"invalid direction: {direction}")
        if action not in {"drop", "duplicate", "delay", "pass"}:
            raise ValueError(f"invalid action: {action}")
        if triggers <= 0 or not 0.0 <= probability <= 1.0:
            raise ValueError("triggers must be positive and probability in [0, 1]")
        encoded = needle if isinstance(needle, bytes) else needle.encode("utf-8")
        with self._lock:
            rule = Rule(
                direction=direction,
                needle=encoded,
                action=action,
                remaining=triggers,
                probability=probability,
                delay_seconds=max(0.0, delay_seconds),
                rng=random.Random(seed),
            )
            if prepend:
                self._rules.insert(0, rule)
            else:
                self._rules.append(rule)

    def wait_for_fault(
        self, action: str | None = None, timeout: float = 5.0,
    ) -> bool:
        deadline = threading.Event()
        waited = 0.0
        while waited < timeout:
            if self.stats().get(action or "", 0) > 0:
                return True
            deadline.wait(0.02)
            waited += 0.02
        return False

    def stats(self) -> dict[str, int]:
        result = {
            "matched": 0, "fired": 0, "drop": 0, "duplicate": 0,
            "delay": 0, "pass": 0,
        }
        with self._lock:
            for rule in self._rules:
                result["matched"] += rule.matched
                result["fired"] += rule.fired
                result[rule.action] += rule.fired
        return result

    def close(self) -> None:
        self._stop.set()
        try:
            self._listener.close()
        except OSError:
            pass
        with self._lock:
            sockets = list(self._sockets)
            timers = list(self._timers)
        for timer in timers:
            timer.cancel()
        for sock in sockets:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass
        self._accept_thread.join(timeout=1.0)

    def _accept_loop(self) -> None:
        while not self._stop.is_set():
            try:
                client, _ = self._listener.accept()
            except socket.timeout:
                continue
            except OSError:
                return
            try:
                backend = socket.create_connection(
                    (self.backend_host, self.backend_port), timeout=3.0)
                client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                backend.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                client.settimeout(0.2)
                backend.settimeout(0.2)
            except OSError:
                client.close()
                continue
            with self._lock:
                self._sockets.update((client, backend))
            threading.Thread(
                target=self._pump,
                args=(client, backend, "c2s"),
                name=f"{self.name}-c2s",
                daemon=True,
            ).start()
            threading.Thread(
                target=self._pump,
                args=(backend, client, "s2c"),
                name=f"{self.name}-s2c",
                daemon=True,
            ).start()

    def _pump(
        self, source: socket.socket, destination: socket.socket, direction: str,
    ) -> None:
        buffer = b""
        try:
            while not self._stop.is_set():
                try:
                    chunk = source.recv(65536)
                except socket.timeout:
                    continue
                except OSError:
                    return
                if not chunk:
                    return
                buffer += chunk
                while b"\n" in buffer:
                    line, buffer = buffer.split(b"\n", 1)
                    self._handle_line(direction, line + b"\n", destination)
        finally:
            for sock in (source, destination):
                with self._lock:
                    self._sockets.discard(sock)
                try:
                    sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                try:
                    sock.close()
                except OSError:
                    pass

    def _handle_line(
        self, direction: str, payload: bytes, destination: socket.socket,
    ) -> None:
        rule = self._claim_rule(direction, payload)
        if rule is None:
            self._send(destination, payload)
            return
        if rule.action == "pass":
            self._send(destination, payload)
            return
        if rule.action == "drop":
            return
        if rule.action == "duplicate":
            self._send(destination, payload)
            self._send(destination, payload)
            return
        timer = threading.Timer(
            rule.delay_seconds,
            self._delayed_send,
            args=(destination, payload),
        )
        timer.daemon = True
        with self._lock:
            self._timers.add(timer)
        timer.start()

    def _claim_rule(self, direction: str, payload: bytes) -> Rule | None:
        with self._lock:
            for rule in self._rules:
                if rule.direction != direction or rule.remaining <= 0:
                    continue
                if rule.needle not in payload:
                    continue
                rule.matched += 1
                if rule.rng.random() > rule.probability:
                    continue
                rule.remaining -= 1
                rule.fired += 1
                return rule
        return None

    def _delayed_send(self, destination: socket.socket, payload: bytes) -> None:
        self._send(destination, payload)
        current = threading.current_thread()
        with self._lock:
            self._timers = {
                timer for timer in self._timers if timer is not current
            }

    @staticmethod
    def _send(destination: socket.socket, payload: bytes) -> None:
        try:
            destination.sendall(payload)
        except OSError:
            pass
