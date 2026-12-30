#!/usr/bin/env python3
"""Fast persistent-world E2E against the real Go server and filesystem.

Unlike the two-game tests, this script does not launch Unity. It speaks the
same TCP protocol as the mod, imports/downloads a base save, joins two players,
mutates runtime/container/battery state, restarts the Go process, and verifies
the restored materialized delta.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import shutil
import signal
import socket
import struct
import subprocess
import sys
import tempfile
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from fake_player import ProtocolConnection


REPO = Path(__file__).resolve().parent.parent
SERVER_DIR = REPO / "server-go"
PROTOCOL_VERSION = 4
IS_WINDOWS = os.name == "nt"


class WorldClient:
    def __init__(self, host: str, port: int, name: str, identity: str):
        self.name = name
        self.identity = identity
        self.connection = ProtocolConnection(host, port)
        self.pending: list[list[str]] = []
        self.lease_sequence = 0
        self.simulation_sequence = 0
        self.send("HELLO", name, identity, PROTOCOL_VERSION)
        welcome = self.wait_for({"WELCOME"})
        self.player_id = int(welcome[1])

    def send(self, typ: str, *args: Any) -> None:
        self.connection.send(typ, *args)

    def wait_for(
        self, types: set[str], timeout: float = 8.0,
        predicate: Any = None,
    ) -> list[str]:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            message = self._take(types, predicate)
            if message is not None:
                return message
            incoming = self.connection.read_line(
                max(0.05, deadline - time.monotonic()))
            if incoming is not None:
                self.pending.append(incoming)
        raise RuntimeError(f"{self.name}: timeout waiting for {sorted(types)}")

    def _take(self, types: set[str], predicate: Any) -> list[str] | None:
        for index, message in enumerate(self.pending):
            if message[0] in types and (predicate is None or predicate(message)):
                return self.pending.pop(index)
        return None

    def close(self) -> None:
        self.connection.close()

    def restore_and_enter(self, world_id: str) -> RestoreState:
        """Finish restore and fence INWORLD before another connection joins."""
        self.send("WORLD_RESTORE_REQ", world_id)
        state = collect_restore(self, world_id)
        self.send("INWORLD")
        # INWORLD has no sender echo. A same-stream round trip avoids sleeps.
        self.send("ROOM_INFO")
        reply = self.wait_for({"ROOM_INFO_END", "ERROR", "WORLD_ERROR"})
        if reply[0] != "ROOM_INFO_END":
            raise RuntimeError(f"{self.name}: world entry failed: {reply}")
        return state

    def acquire_lease(
        self, entity: str, expect_granted: bool = True,
        ttl_ms: int = 3000,
    ) -> list[str]:
        self.lease_sequence += 1
        request_id = f"{self.name}-{self.lease_sequence}"
        self.send("LEASE_ACQUIRE", request_id, entity, "transient", ttl_ms)
        response = self.wait_for(
            {"LEASE_GRANTED", "LEASE_DENIED"},
            predicate=lambda message: message[1] == request_id,
        )
        granted = response[0] == "LEASE_GRANTED"
        if granted != expect_granted:
            raise RuntimeError(f"lease {entity}: {response}")
        return response

    def release_lease(self, entity: str) -> None:
        self.send("LEASE_RELEASE", entity)

    def acquire_simulation(
        self, entity: str, expect_granted: bool = True,
        ttl_ms: int = 12000, kind: str = "transient",
    ) -> list[str]:
        self.simulation_sequence += 1
        request_id = f"sim-{self.name}-{self.simulation_sequence}"
        self.send("SIM_ACQUIRE", request_id, entity, kind, ttl_ms)
        response = self.wait_for(
            {"SIM_GRANTED", "SIM_DENIED"},
            predicate=lambda message: message[1] == request_id,
        )
        granted = response[0] == "SIM_GRANTED"
        if granted != expect_granted:
            raise RuntimeError(f"simulation {entity}: {response}")
        if granted:
            changed = self.wait_for(
                {"SIM_CHANGED"},
                predicate=lambda message: message[1] == entity
                and message[2] == str(self.player_id),
            )
            if changed[5] != response[4]:
                raise RuntimeError(
                    f"simulation epoch mismatch: grant={response} changed={changed}")
        return response

    def release_simulation(self, entity: str) -> None:
        self.send("SIM_RELEASE", entity)


@dataclass
class RestoreState:
    revision: int = 0
    containers: dict[str, dict[int, list[tuple[str, int, str]]]] = field(default_factory=dict)
    container_counts: dict[str, int] = field(default_factory=dict)
    runtime: dict[str, tuple[bool, str]] = field(default_factory=dict)
    energy: dict[str, tuple[bool, str, int, float]] = field(default_factory=dict)
    bases: dict[str, list[str] | None] = field(default_factory=dict)
    ghosts: dict[str, list[str] | None] = field(default_factory=dict)
    base_deltas: dict[str, list[str]] = field(default_factory=dict)
    durable_entities: dict[str, dict[str, str]] = field(default_factory=dict)
    player_state: str = ""

    def consume(self, message: list[str]) -> bool:
        typ = message[0]
        if typ == "WORLD_RESTORE_BEGIN":
            self.revision = int(message[2])
        elif typ == "WORLD_RESTORE_CONTAINER":
            uid, index, count = message[3], int(message[4]), int(message[5])
            items: list[tuple[str, int, str]] = []
            for pos in range(6, len(message), 3):
                items.append((message[pos], int(message[pos + 1]), message[pos + 2]))
            self.container_counts[uid] = count
            self.containers.setdefault(uid, {})[index] = items
        elif typ == "WORLD_RESTORE_SET":
            self.runtime[message[3] + "|" + message[4]] = (
                message[5] == "1", message[6])
        elif typ == "WORLD_RESTORE_ENERGY":
            self.energy[message[3] + "|" + message[4]] = (
                message[5] == "1", message[6], int(message[7]), float(message[8]))
        elif typ == "WORLD_RESTORE_BASE":
            if message[3] == "1":
                self.bases[message[4]] = message[5:]
            else:
                self.bases[message[4]] = None
        elif typ == "WORLD_RESTORE_GHOST":
            if message[3] == "1":
                self.ghosts[message[4]] = message[5:]
            else:
                self.ghosts[message[4]] = None
        elif typ == "WORLD_RESTORE_BASE_DELTA":
            self.base_deltas[message[4]] = message[4:]
        elif typ == "WORLD_RESTORE_ENTITY":
            fields: dict[str, str] = {}
            for pos in range(6, len(message), 2):
                if pos + 1 < len(message):
                    fields[message[pos]] = message[pos + 1]
            self.durable_entities[message[3] + "|" + message[4]] = fields
        elif typ == "WORLD_RESTORE_PLAYER_STATE":
            self.player_state = message[4] if message[3] == "1" else ""
        return typ == "WORLD_RESTORE_END"

    def container_items(self, uid: str) -> list[tuple[str, int, str]]:
        chunks = self.containers.get(uid, {})
        result: list[tuple[str, int, str]] = []
        for index in range(self.container_counts.get(uid, 0)):
            result.extend(chunks.get(index, []))
        return result

    def as_dict(self) -> dict[str, Any]:
        return {
            "revision": self.revision,
            "containers": {
                uid: [list(item) for item in self.container_items(uid)]
                for uid in sorted(self.containers)
            },
            "runtime": {key: list(value) for key, value in sorted(self.runtime.items())},
            "energy": {key: list(value) for key, value in sorted(self.energy.items())},
            "bases": {key: value for key, value in sorted(self.bases.items())},
            "ghosts": {key: value for key, value in sorted(self.ghosts.items())},
            "base_deltas": self.base_deltas,
            "durable_entities": self.durable_entities,
            "player_state": self.player_state,
        }


def encode_base_cells(cells: list[tuple[int, int, int, int, int, bytes]]) -> str:
    data = bytearray(struct.pack("<BI", 1, len(cells)))
    for x, y, z, cell_type, link, faces in cells:
        if len(faces) != 6:
            raise ValueError("base cell faces must contain six bytes")
        data.extend(struct.pack(
            "<iiiBBBB6s", x, y, z, cell_type, link, 0, 0, faces))
    return base64.urlsafe_b64encode(bytes(data)).rstrip(b"=").decode()


def base_delta_args(key: str) -> list[str]:
    return [
        key,
        "5", "0", "0", "0", "0", "0", "1",
        "4", "2", "4", "0", "0", "0", "0", "0", "0",
        encode_base_cells([
            (0, 0, 0, 1, 0, bytes([1, 1, 1, 1, 1, 1])),
            (1, 0, 0, 4, 3, bytes([2, 2, 0, 0, 0, 0])),
        ]),
    ]


def collect_restore(client: WorldClient, world_id: str, timeout: float = 8.0) -> RestoreState:
    state = RestoreState()
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        for index, message in enumerate(client.pending):
            if message[0].startswith("WORLD_RESTORE_"):
                client.pending.pop(index)
                if state.consume(message):
                    return state
                break
        else:
            incoming = client.connection.read_line(
                max(0.05, deadline - time.monotonic()))
            if incoming is not None:
                if incoming[0] == "WORLD_ERROR":
                    raise RuntimeError(f"restore failed: {incoming[1:]}")
                client.pending.append(incoming)
                continue
    raise RuntimeError("timed out waiting for WORLD_RESTORE_END")


def raw_tcp(port: int, host: str = "127.0.0.1") -> socket.socket:
    sock = socket.create_connection((host, port), timeout=5)
    sock.settimeout(5)
    return sock


def upload_base(
    client: WorldClient, world_id: str, port: int, blob: bytes,
    tcp_host: str = "127.0.0.1",
) -> None:
    client.send("WORLD_IMPORT_BEGIN", world_id, len(blob), 1)
    client.send("WORLD_IMPORT_FILE", world_id, "gameinfo.json", len(blob))
    client.send("WORLD_IMPORT_READY_REQ", world_id)
    ticket = client.wait_for({"WORLD_IMPORT_READY", "WORLD_ERROR"})
    if ticket[0] == "WORLD_ERROR":
        raise RuntimeError(f"import ticket failed: {ticket[1:]}")
    with raw_tcp(port, tcp_host) as sock:
        head = f"WORLD_UP_TCP {ticket[2]} {len(blob)}\n".encode()
        sock.sendall(head)
        encoded = base64.urlsafe_b64encode(blob).rstrip(b"=").decode()
        sock.sendall(f"UDATA 0 {encoded}\nUDATA_END\n".encode())
    done = client.wait_for({"WORLD_IMPORT_DONE", "WORLD_ERROR"})
    if done[0] == "WORLD_ERROR":
        raise RuntimeError(f"import failed: {done[1:]}")


def download_base(
    client: WorldClient, world_id: str, port: int,
    tcp_host: str = "127.0.0.1",
) -> bytes:
    client.send("WORLD_DOWNLOAD_REQ", world_id)
    files: list[tuple[str, int]] = []
    deadline = time.monotonic() + 8
    while time.monotonic() < deadline:
        message = client.wait_for(
            {"WORLD_DOWNLOAD_FILE", "WORLD_DOWNLOAD_READY", "WORLD_ERROR"})
        if message[0] == "WORLD_ERROR":
            raise RuntimeError(f"download failed: {message[1:]}")
        if message[0] == "WORLD_DOWNLOAD_FILE":
            files.append((message[2], int(message[3])))
            continue
        token, total, count = message[2], int(message[3]), int(message[4])
        if len(files) != count:
            raise RuntimeError("download file list is incomplete")
        break
    else:
        raise RuntimeError("download ticket timed out")

    packed = bytearray()
    with raw_tcp(port, tcp_host) as sock:
        sock.sendall(f"WORLD_DOWN_TCP {token}\n".encode())
        buffer = b""
        while True:
            while b"\n" not in buffer:
                data = sock.recv(65536)
                if not data:
                    break
                buffer += data
            if b"\n" not in buffer:
                break
            line, buffer = buffer.split(b"\n", 1)
            parts = line.decode().split(" ")
            if parts[0] == "WDATA_END":
                break
            if parts[0] != "WDATA":
                continue
            encoded = parts[2]
            encoded += "=" * (-len(encoded) % 4)
            packed.extend(base64.urlsafe_b64decode(encoded))
    if len(packed) != total:
        raise RuntimeError(f"download size {len(packed)} != {total}")
    return bytes(packed)


def choose_port() -> int:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def start_server(
    binary: Path,
    root: Path,
    port: int,
    log_path: Path,
    network: str = "tcp",
) -> subprocess.Popen[bytes]:
    log_file = log_path.open("wb")
    process_kwargs: dict[str, Any]
    if IS_WINDOWS:
        process_kwargs = {
            "creationflags": subprocess.CREATE_NEW_PROCESS_GROUP,
        }
    else:
        process_kwargs = {"start_new_session": True}
    process = subprocess.Popen(
        [str(binary), "-net", network, "-port", str(port),
         "-world-root", str(root)],
        stdin=subprocess.DEVNULL,
        stdout=log_file,
        stderr=subprocess.STDOUT,
        **process_kwargs,
    )
    process._test_log = log_file  # type: ignore[attr-defined]
    deadline = time.monotonic() + 8
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"server exited early; see {log_path}")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.2):
                return process
        except OSError:
            time.sleep(0.05)
    raise RuntimeError("server did not open its port")


def stop_server(process: subprocess.Popen[bytes]) -> None:
    if process.poll() is None:
        if IS_WINDOWS:
            process.terminate()
        else:
            process.send_signal(signal.SIGTERM)
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=5)
    process._test_log.close()  # type: ignore[attr-defined]


def run_scenario(
    binary: Path,
    work_dir: Path,
    port: int,
    network: str = "tcp",
) -> dict[str, Any]:
    root = work_dir / "worlds"
    root.mkdir()
    host_identity = "anon:74f9c1a83bd47e2e9613a6f4d2e8c105"
    guest_identity = "anon:00000000000000000000000000000002"
    server = start_server(
        binary, root, port, work_dir / "server-1.log", network)
    host: WorldClient | None = None
    guest: WorldClient | None = None
    try:
        host = WorldClient(port=port, host="127.0.0.1", name="host",
                           identity=host_identity)
        guest = WorldClient(port=port, host="127.0.0.1", name="guest",
                            identity=guest_identity)
        # New clients choose their identity before HELLO. A later IDENTITY
        # message must not switch ownership after HELLO already locked it.
        host.send("IDENTITY", "anon:ffffffffffffffffffffffffffffffff")
        guest.send("IDENTITY", "anon:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee")
        host.send("WORLD_CREATE", "Restart World", 4)
        created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create failed: {created[1:]}")
        world_id = created[1]
        base = b"compressed-base-save-fixture"
        upload_base(host, world_id, port, base)

        host.send("WORLD_OPEN", world_id)
        opened = host.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] == "WORLD_ERROR" or opened[2] != "ACTIVE":
            raise RuntimeError(f"open failed: {opened[1:]}")
        downloaded = download_base(host, world_id, port)
        if downloaded != base:
            raise RuntimeError("base save download does not match upload")
        if host.restore_and_enter(world_id).revision != 0:
            raise RuntimeError("new world restore revision should be zero")

        guest.send("WORLD_JOIN", world_id)
        joined = guest.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if joined[0] == "WORLD_ERROR" or joined[2] != "ACTIVE":
            raise RuntimeError(f"join failed: {joined[1:]}")
        if int(opened[5]) != host.player_id or int(joined[5]) != host.player_id:
            raise RuntimeError("runtime host id mismatch")
        if guest.restore_and_enter(world_id).revision != 0:
            raise RuntimeError("joined guest restore revision should be zero")

        host.send("POS", "0", "0", "0", "0", "0")
        guest.send("POS", "0", "0", "0", "0", "0")
        host.acquire_lease("container:contended")
        denied = guest.acquire_lease("container:contended", expect_granted=False)
        if denied[3] != "busy":
            raise RuntimeError(f"unexpected lease denial: {denied}")
        host.release_lease("container:contended")

        host.send("WORLD_SET", "time", "cycle", "42.5")
        host.send("CONT_SYNC_BEGIN", "restart-gen")
        host.wait_for({"CONT_SYNC_BEGIN"})
        host.send("CONT_SYNC", "source", "restart-gen", 0, 1,
                  "item-a", 42, "")
        time.sleep(0.05)
        # Exact Unity position overrides the author-cell approximation. Keep
        # the source physically far so the initial restore must filter it.
        host.send("ENTITY_CELLS", "container", "source", 500, 0, 0)
        time.sleep(0.05)
        guest.acquire_lease("container:source")
        guest.acquire_lease("container:destination")
        guest.send("CONT_MOVE", "item-a", "destination", 42)
        guest.release_lease("container:source")
        guest.release_lease("container:destination")
        time.sleep(0.1)
        host.send("CONT_SYNC_END", "restart-gen")
        host.wait_for({"CONT_SYNC"},
                      predicate=lambda message: message[2] == "source")
        guest.wait_for({"CONT_MOVE"}, predicate=lambda message: message[1] == str(guest.player_id))

        # Publish one container while the coordinator is in the far cell.
        host.send("POS", "0", "500", "0", "0", "0")
        host.send("CONT_SYNC_BEGIN", "far-container-gen")
        host.wait_for({"CONT_SYNC_BEGIN"},
                      predicate=lambda message: message[2] == "far-container-gen")
        host.send("CONT_SYNC", "far-box", "far-container-gen", 0, 1,
                  "far-item", 43, "")
        host.send("CONT_SYNC_END", "far-container-gen")
        host.wait_for({"CONT_SYNC"},
                      predicate=lambda message: message[2] == "far-box")

        host.send("ENERGY_SYNC_BEGIN", "energy-gen")
        host.wait_for({"ENERGY_SYNC_BEGIN"})
        host.send("ENERGY_SNAPSHOT", "energy-gen", "owner-1", 0, "battery-a", 42, "0.75")
        guest.acquire_lease("energy:owner-1")
        guest.send("ENERGY_SET", "owner-1", 0, "battery-b", 43, "0.9")
        time.sleep(0.1)
        host.send("ENERGY_SYNC_END", "energy-gen")
        guest.release_lease("energy:owner-1")
        guest.wait_for({"ENERGY_SET"}, predicate=lambda message: message[1] == str(guest.player_id))

        # Entity-level base geometry: two stable cells persist independently.
        host.acquire_lease("base:base-structured")
        host.send("BASE_DELTA", *base_delta_args("base-structured"))
        host.release_lease("base:base-structured")

        # Distributed durable fields: any member may own the short lease.
        host.acquire_lease("fire:fire-e2e")
        host.send("ENTITY_FIELDS", "fire", "fire-e2e", "health", "0.75", "active", "1")
        host.release_lease("fire:fire-e2e")
        guest.acquire_simulation("creature:fish-e2e")
        host.acquire_simulation("creature:fish-e2e", expect_granted=False)
        guest.send("ENTITY_FIELDS", "creature", "fish-e2e",
                   "health", "0", "maxhealth", "100", "dead", "1",
                   "target_kind", "player", "target_uid", guest.player_id,
                   "target_locked", "1", "aggression", "0.75",
                   "action", "attack", "home_x", "10", "home_y", "-2", "home_z", "3.5")
        guest.release_simulation("creature:fish-e2e")
        released = host.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda message: message[1] == "creature:fish-e2e"
            and message[2] == "0",
        )
        if released[5] != "0":
            raise RuntimeError(f"simulation release epoch: {released}")
        host.acquire_simulation("creature:fish-e2e")
        guest.acquire_lease("worlditem:drop-e2e")
        guest.send("ENTITY_FIELDS", "worlditem", "drop-e2e",
                   "tech", "42", "kind", "drop",
                   "x", "3", "y", "4", "z", "5",
                   "qx", "0", "qy", "0", "qz", "0", "qw", "1")
        guest.release_lease("worlditem:drop-e2e")
        player_state = (
            "1\n"
            "INV\tplayer-item-1\t42\n"
            "EQUIP\tplayer-tank-1\t43\tTank\n"
            "QUICK\t0\tplayer-item-1\n"
            "VITALS\t0.8\t50\t45\t37\t40\n"
        )
        player_state_payload = base64.urlsafe_b64encode(
            player_state.encode()).rstrip(b"=").decode()
        guest.send("PLAYER_STATE", player_state_payload)

        base_data = base64.b64encode(b"protobuf-base-fixture").decode()
        host.acquire_lease("base:base-a")
        host.send("BASE", "base-a", 1, 2, 3, 0, 0, 0, 1, base_data)
        host.release_lease("base:base-a")
        host.acquire_lease("base:base-b")
        host.send("BASE", "base-b", 4, 5, 6, 0, 0, 0, 1, base_data)
        host.send("BASEGONE", "base-b")
        host.release_lease("base:base-b")
        host.acquire_lease("base:base-far")
        host.send("BASE", "base-far", 500, 0, 0, 0, 0, 0, 1, base_data)
        host.release_lease("base:base-far")
        ghost_args = [
            "ghost-a", 42, "0.5", "10", "20", "30",
            "0", "0", "0", "1", "", "Z2hvc3QtYQ==", "Z2hvc3QtYmFzZQ==",
        ]
        host.acquire_lease("ghost:ghost-a")
        host.send("GHOST", *ghost_args)
        host.release_lease("ghost:ghost-a")
        second_ghost = list(ghost_args)
        second_ghost[0] = "ghost-b"
        host.acquire_lease("ghost:ghost-b")
        host.send("GHOST", *second_ghost)
        host.send("GHOSTGONE", "ghost-b")
        host.release_lease("ghost:ghost-b")

        topology_chain = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
        topology_split = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"
        topology_split_snapshot = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"
        guest.acquire_lease("seatrucktopology:world")
        denied_topology = host.acquire_lease(
            "seatrucktopology:world", expect_granted=False)
        if denied_topology[3] != "busy":
            raise RuntimeError(f"topology lease did not serialize: {denied_topology}")
        guest.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", topology_chain)
        guest.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: len(message) >= 7
            and message[2] == "seatrucktopology" and message[3] == "world"
            and message[4] == "generation" and message[5] == "1")
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: len(message) >= 7
            and message[2] == "seatrucktopology" and message[3] == "world"
            and message[4] == "generation" and message[5] == "1")
        guest.release_lease("seatrucktopology:world")
        time.sleep(0.05)

        host.acquire_lease("seatrucktopology:world")
        host.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", topology_split)
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: len(message) >= 7
            and message[2] == "seatrucktopology" and message[3] == "world"
            and message[4] == "generation" and message[5] == "2")
        guest.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: len(message) >= 7
            and message[2] == "seatrucktopology" and message[3] == "world"
            and message[4] == "generation" and message[5] == "2")
        host.release_lease("seatrucktopology:world")

        machine_entity = "basemachine:basemachine:filtration:test"
        guest.acquire_simulation(machine_entity)
        guest.acquire_lease(machine_entity)
        guest.send(
            "ENTITY_FIELDS", "basemachine", "basemachine:filtration:test",
            "kind", "filtration", "water_time", "547", "salt_time", "126")
        guest.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: len(message) >= 9
            and message[2] == "basemachine"
            and message[3] == "basemachine:filtration:test")
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: len(message) >= 9
            and message[2] == "basemachine"
            and message[3] == "basemachine:filtration:test")
        guest.release_lease(machine_entity)
        guest.release_simulation(machine_entity)
        time.sleep(0.1)

        # Abrupt coordinator loss hands ACTIVE authority to the connected
        # member instead of freezing the world.
        host.close()
        host = None
        handoff = guest.wait_for({"WORLD_COORDINATOR", "ROOM_DISSOLVED"})
        if (handoff[0] != "WORLD_COORDINATOR"
                or int(handoff[2]) != guest.player_id):
            raise RuntimeError(f"coordinator handoff failed: {handoff}")
        guest.send("WORLD_SET", "time", "cycle", "43")
        guest.send("WORLD_CLOSE", world_id)
        guest.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
    finally:
        if host is not None:
            host.close()
        if guest is not None:
            guest.close()
        stop_server(server)

    manifest_path = root / world_id / "manifest.json"
    manifest = json.loads(manifest_path.read_text())
    if manifest["creator"] != host_identity:
        raise RuntimeError(f"anonymous creator identity changed: {manifest}")
    if manifest["latest_revision"] != 22 or manifest["checkpoint_revision"] != 22:
        raise RuntimeError(f"unexpected manifest revisions: {manifest}")

    backup_stem = work_dir / "world-root-backup"
    backup_zip = Path(
        shutil.make_archive(str(backup_stem), "zip", root_dir=root))
    backup_sha256 = hashlib.sha256(backup_zip.read_bytes()).hexdigest()
    shutil.rmtree(root)
    shutil.unpack_archive(str(backup_zip), str(root))

    server = start_server(
        binary, root, port, work_dir / "server-2.log", network)
    reopened: WorldClient | None = None
    try:
        reopened = WorldClient(port=port, host="127.0.0.1", name="guest-again",
                               identity=guest_identity)
        reopened.send("WORLD_OPEN", world_id)
        opened = reopened.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] == "WORLD_ERROR":
            raise RuntimeError(f"reopen failed: {opened[1:]}")
        # The first restore is at the origin cell and filters the far base.
        reopened.send("POS", "0", "0", "0", "0", "0")
        reopened.send("WORLD_RESTORE_REQ", world_id)
        restored = collect_restore(reopened, world_id)
        if "base-far" in restored.bases:
            raise RuntimeError("far base bypassed initial spatial interest")
        if "far-box" in restored.containers:
            raise RuntimeError("far container bypassed initial spatial interest")
        if "source" in restored.containers:
            raise RuntimeError("exact far source cell was not applied")
        if "owner-1|0" in restored.energy:
            raise RuntimeError("far battery slot bypassed initial spatial interest")
        # Explicit Unity presence overrides coarse geometry: an object can be
        # active hundreds of metres away (base/time-capsule) and must receive
        # its current materialized state without moving the player first.
        reopened.send("ENTITY_LOADED", "base", "base-far")
        entered_base = reopened.wait_for(
            {"WORLD_RESTORE_BASE"},
            predicate=lambda message: message[4] == "base-far",
        )
        restored.consume(entered_base)
        reopened.send("ENTITY_LOADED", "energy", "owner-1|0")
        entered_energy = reopened.wait_for(
            {"WORLD_RESTORE_ENERGY"},
            predicate=lambda message: message[3] == "owner-1",
        )
        restored.consume(entered_energy)

        # Crossing into the far cell still materializes entities that were not
        # explicitly reported active, preserving legacy spatial fallback.
        reopened.send("POS", "0", "500", "0", "0", "0")
        entered_container = reopened.wait_for(
            {"WORLD_RESTORE_CONTAINER"},
            predicate=lambda message: message[3] == "far-box",
        )
        restored.consume(entered_container)
        entered_source = reopened.wait_for(
            {"WORLD_RESTORE_CONTAINER"},
            predicate=lambda message: message[3] == "source",
        )
        restored.consume(entered_source)
        expected = {
            "revision": 22,
            "containers": {
                "destination": [["item-a", 42, ""]],
                "far-box": [["far-item", 43, ""]],
                "source": [],
            },
            "runtime": {"time|cycle": [True, "43"]},
            "energy": {"owner-1|0": [True, "battery-b", 43, 0.9]},
            "bases": {
                "base-a": ["1", "2", "3", "0", "0", "0", "1", base_data],
                "base-b": None,
                "base-far": ["500", "0", "0", "0", "0", "0", "1", base_data],
            },
            "ghosts": {
                "ghost-a": [str(value) for value in ghost_args[1:]],
                "ghost-b": None,
            },
            "base_deltas": {
                "base-structured": base_delta_args("base-structured"),
            },
            "durable_entities": {
                "basemachine|basemachine:filtration:test": {
                    "kind": "filtration",
                    "salt_time": "126",
                    "water_time": "547",
                },
                "creature|fish-e2e": {
                    "action": "attack",
                    "aggression": "0.75",
                    "dead": "1",
                    "health": "0",
                    "home_x": "10",
                    "home_y": "-2",
                    "home_z": "3.5",
                    "maxhealth": "100",
                    "target_kind": "player",
                    "target_locked": "1",
                    "target_uid": str(guest.player_id),
                },
                "fire|fire-e2e": {
                    "active": "1",
                    "health": "0.75",
                },
                "seatrucktopology|world": {
                    "generation": "2",
                    "snapshot": topology_split_snapshot,
                },
                "worlditem|drop-e2e": {
                    "kind": "drop",
                    "qw": "1",
                    "qx": "0",
                    "qy": "0",
                    "qz": "0",
                    "tech": "42",
                    "x": "3",
                    "y": "4",
                    "z": "5",
                },
            },
            "player_state": player_state_payload,
        }
        actual = restored.as_dict()
        if actual != expected:
            raise RuntimeError(f"restored state mismatch:\nactual={actual}\nexpected={expected}")
        reopened.send("WORLD_CLOSE", world_id)
        reopened.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        return {
            "ok": True,
            "world_id": world_id,
            "revision": restored.revision,
            "network": network,
            "backup_zip": backup_zip.name,
            "backup_sha256": backup_sha256,
            "restored": actual,
        }
    finally:
        if reopened is not None:
            reopened.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--binary",
        type=Path,
        help="直接测试预编译服务端；指定后跳过 go build",
    )
    parser.add_argument(
        "--network",
        choices=("tcp", "kcp", "both"),
        default="tcp",
        help="传给服务端的 -net 模式；协议检查仍走 TCP",
    )
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    work_dir = Path(tempfile.mkdtemp(prefix="bzm-world-restart-"))
    binary = (
        args.binary.expanduser().resolve()
        if args.binary is not None
        else work_dir / ("bzm-server.exe" if IS_WINDOWS else "bzm-server")
    )
    try:
        if args.binary is None:
            subprocess.run(
                ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
                cwd=SERVER_DIR, check=True)
        elif not binary.is_file():
            raise FileNotFoundError(f"找不到服务端二进制：{binary}")
        result = run_scenario(
            binary, work_dir, choose_port(), args.network)
        print(json.dumps(result, ensure_ascii=False, indent=2))
        return 0
    finally:
        if args.keep:
            print(f"kept test directory: {work_dir}", file=sys.stderr)
        else:
            shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
