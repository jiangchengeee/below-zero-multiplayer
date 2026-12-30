#!/usr/bin/env python3
"""Real-process checks for wire shape, unknown messages and maximum frame."""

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

IDENTITY = "anon:74f9c1a83bd47e2e9613a6f4d2e8c105"
MAX_FRAME_BYTES = 512 * 1024


def read_until(
    connection: ProtocolConnection, types: set[str], timeout: float = 3.0,
) -> list[str] | None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = connection.read_line(max(0.05, deadline - time.monotonic()))
        if message is not None and message[0] in types:
            return message
    return None


def main() -> int:
    work_dir = Path(tempfile.mkdtemp(prefix="bzm-protocol-schema-"))
    binary = work_dir / "bzm-server"
    root = work_dir / "worlds"
    root.mkdir()
    port = choose_port()
    server = None
    started = time.monotonic()
    connection: ProtocolConnection | None = None
    oversized: ProtocolConnection | None = None
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True,
        )
        server = start_server(
            binary, root, port, work_dir / "server.log")

        connection = ProtocolConnection("127.0.0.1", port)
        connection.send("HELLO", "Explorer", IDENTITY, "4")
        welcome = read_until(connection, {"WELCOME"})
        if welcome is None:
            raise RuntimeError("valid handshake failed")

        cases: list[dict[str, Any]] = []
        connection.send("ROOM_LIST")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "room-list-missing-search", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"room list no-arg response: {response}")

        connection.send("ROOM_LIST", "")
        response = read_until(connection, {"ROOM_LIST_END"})
        cases.append({"name": "room-list-empty-search", "response": response})
        if response != ["ROOM_LIST_END"]:
            raise RuntimeError(f"room list empty-search response: {response}")

        connection.send("POS", "1", "2")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "too-few-args", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"too-few response: {response}")

        connection.send("NOT_A_MESSAGE", "x")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "unknown-message", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"unknown response: {response}")

        connection.send("ENTITY_FIELDS", "fire", "uid", "health")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "uneven-fields", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"uneven response: {response}")

        connection.send(
            "ROOM_CREATE", "Bad room", "9", "open", "1", "", "")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "room-limit-invalid", "response": response})
        if response != ["ERROR", "room_max_players_range"]:
            raise RuntimeError(f"room limit response: {response}")

        connection.send("ROOM_JOIN", "missing-room")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "room-not-found", "response": response})
        if response != ["ERROR", "room_not_found", "missing-room"]:
            raise RuntimeError(f"room not found response: {response}")

        connection.send("CHAT", "hello")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "chat-before-room", "response": response})
        if response != ["ERROR", "room_not_joined"]:
            raise RuntimeError(f"chat error response: {response}")

        connection.send("WORLD_LIST", "")
        response = read_until(connection, {"WORLD_LIST_END", "ERROR"})
        cases.append({"name": "world-list-empty-search", "response": response})
        if response != ["WORLD_LIST_END"]:
            raise RuntimeError(f"world list response: {response}")

        connection.send("WORLD_LIST", "", "mine")
        response = read_until(connection, {"WORLD_LIST_END", "ERROR"})
        cases.append({"name": "world-list-my-rooms", "response": response})
        if response != ["WORLD_LIST_END"]:
            raise RuntimeError(f"my rooms list response: {response}")

        connection.send("WORLD_LIST", "one", "two", "three")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "world-list-too-many-args", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"world list extra args response: {response}")

        connection.send(
            "WORLD_MEMBER_ROLE", "world_12345678", IDENTITY, "readonly")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "removed-member-role-command", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"removed role command response: {response}")

        connection.send(
            "WORLD_CREATE", "Schema World", "4", "invalid", "1")
        response = read_until(connection, {"WORLD_CREATED", "WORLD_ERROR"})
        cases.append({"name": "world-invalid-policy", "response": response})
        if response != ["WORLD_ERROR", "create", "invalid_policy"]:
            raise RuntimeError(f"world invalid policy response: {response}")

        connection.send(
            "WORLD_CREATE", "Schema World", "4", "open", "1", "extra")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "world-create-too-many-args", "response": response})
        if response != ["ERROR", "protocol_invalid"]:
            raise RuntimeError(f"world create extra args response: {response}")

        connection.send(
            "ROOM_CREATE", "Schema room", "4", "open", "1", "", "")
        created = read_until(connection, {"ROOM_CREATED", "ERROR"})
        cases.append({"name": "room-create-ok", "response": created})
        if created is None or created[0] != "ROOM_CREATED":
            raise RuntimeError(f"valid room creation failed: {created}")
        connection.send("SAVE_BEGIN", "67108865", "0")
        response = read_until(connection, {"ERROR"})
        cases.append({"name": "save-too-large", "response": response})
        if response != ["ERROR", "save_too_large"]:
            raise RuntimeError(f"save error response: {response}")

        oversized = ProtocolConnection("127.0.0.1", port)
        oversized.send("HELLO", "Oversized", IDENTITY, "4")
        if read_until(oversized, {"WELCOME"}) is None:
            raise RuntimeError("oversized probe handshake failed")
        payload = b"X " + b"a" * (MAX_FRAME_BYTES + 1) + b"\n"
        oversized.sock.sendall(payload)
        closed = oversized.read_line(3.0) is None
        if not closed:
            raise RuntimeError("server did not close oversized frame")
        cases.append({"name": "oversized-frame", "connection_closed": True,
                      "payload_bytes": len(payload)})

        result = {
            "ok": True,
            "timestamp_utc": datetime.now(timezone.utc).isoformat(),
            "duration_ms": round((time.monotonic() - started) * 1000, 2),
            "max_frame_payload_bytes": MAX_FRAME_BYTES,
            "cases": cases,
        }
        print(json.dumps(result, ensure_ascii=False, indent=2))
        return 0
    finally:
        if connection is not None:
            connection.close()
        if oversized is not None:
            oversized.close()
        stop_server(server)
        shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
