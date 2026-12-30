#!/usr/bin/env python3
"""Real Go-process protocol version handshake acceptance."""

from __future__ import annotations

import json
import shutil
import subprocess
import tempfile
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from fake_player import ProtocolConnection
from world_restart_e2e import (
    SERVER_DIR,
    choose_port,
    start_server,
    stop_server,
)

PROTOCOL_VERSION = "4"
IDENTITY = "anon:74f9c1a83bd47e2e9613a6f4d2e8c105"


def read_until(
    connection: ProtocolConnection, types: set[str], timeout: float = 3.0,
) -> list[str] | None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = connection.read_line(max(0.05, deadline - time.monotonic()))
        if message is not None and message[0] in types:
            return message
    return None


def handshake_case(
    port: int, name: str, args: list[Any],
) -> dict[str, Any]:
    connection = ProtocolConnection("127.0.0.1", port)
    try:
        connection.send("HELLO", *args)
        message = read_until(
            connection, {"WELCOME", "PROTOCOL_REJECTED"}, timeout=3.0)
        if message is None:
            raise RuntimeError(f"{name}: no handshake response")
        # A rejected connection must not later be upgraded by a stray WELCOME.
        if message[0] == "PROTOCOL_REJECTED":
            later = read_until(connection, {"WELCOME"}, timeout=0.15)
            if later is not None:
                raise RuntimeError(f"{name}: rejected handshake later sent WELCOME")
        return {"name": name, "response": message}
    finally:
        connection.close()


def main() -> int:
    work_dir = Path(tempfile.mkdtemp(prefix="bzm-protocol-version-"))
    binary = work_dir / "bzm-server"
    root = work_dir / "worlds"
    root.mkdir()
    port = choose_port()
    server = None
    started = time.monotonic()
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True,
        )
        server = start_server(
            binary, root, port, work_dir / "server.log")
        cases = [
            handshake_case(
                port, "matching",
                ["Explorer-4C2A", IDENTITY, PROTOCOL_VERSION],
            ),
            handshake_case(
                port, "missing-version",
                ["Explorer-4C2A", IDENTITY],
            ),
            handshake_case(
                port, "malformed-version",
                ["Explorer-4C2A", IDENTITY, "not-a-version"],
            ),
            handshake_case(
                port, "previous-client",
                ["Explorer-4C2A", IDENTITY, "3"],
            ),
            handshake_case(
                port, "newer-client",
                ["Explorer-4C2A", IDENTITY, "999"],
            ),
        ]
        by_name = {case["name"]: case for case in cases}
        if by_name["matching"]["response"] != [
                "WELCOME", "1", IDENTITY, PROTOCOL_VERSION]:
            raise RuntimeError(f"matching response: {by_name['matching']}")
        if by_name["missing-version"]["response"] != [
                "PROTOCOL_REJECTED", "version_required", "0", PROTOCOL_VERSION]:
            raise RuntimeError(f"missing response: {by_name['missing-version']}")
        if by_name["malformed-version"]["response"] != [
                "PROTOCOL_REJECTED", "version_required", "0", PROTOCOL_VERSION]:
            raise RuntimeError(f"malformed response: {by_name['malformed-version']}")
        if by_name["previous-client"]["response"] != [
                "PROTOCOL_REJECTED", "version_mismatch", "3",
                PROTOCOL_VERSION]:
            raise RuntimeError(
                f"previous client response: {by_name['previous-client']}")
        if by_name["newer-client"]["response"] != [
                "PROTOCOL_REJECTED", "version_mismatch", "999", PROTOCOL_VERSION]:
            raise RuntimeError(f"mismatch response: {by_name['newer-client']}")
        result = {
            "ok": True,
            "timestamp_utc": datetime.now(timezone.utc).isoformat(),
            "duration_ms": round((time.monotonic() - started) * 1000, 2),
            "client_protocol_version": int(PROTOCOL_VERSION),
            "cases": cases,
        }
        print(json.dumps(result, ensure_ascii=False, indent=2))
        return 0
    finally:
        stop_server(server)
        shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
