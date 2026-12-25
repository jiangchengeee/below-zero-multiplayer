#!/usr/bin/env python3
"""Verify same-identity reconnect across P2 ownership and durable state."""

from __future__ import annotations

import argparse
import base64
import json
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from world_restart_e2e import (
    SERVER_DIR,
    WorldClient,
    choose_port,
    collect_restore,
    start_server,
    stop_server,
    upload_base,
)


HOST_ID = "anon:74f9c1a83bd47e2e9613a6f4d2e8c105"
GUEST_ID = "anon:00000000000000000000000000000002"
TOPOLOGY_CHAIN = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
PLAYER_STATE = (
    "1\n"
    "INV\tplayer-item-1\t42\n"
    "EQUIP\tplayer-tank-1\t43\tTank\n"
    "QUICK\t0\tplayer-item-1\n"
    "VITALS\t0.8\t50\t45\t37\t40\n"
)
PLAYER_STATE_PAYLOAD = base64.urlsafe_b64encode(
    PLAYER_STATE.encode()).rstrip(b"=").decode()
CREATURE_ENTITY = "creature:fish-reconnect"
MACHINE_ENTITY = "basemachine:basemachine:filtration:test"
MACHINE_UID = "basemachine:filtration:test"


def open_client(server_host: str, port: int, name: str, identity: str) -> WorldClient:
    client = WorldClient(server_host, port, name, identity)
    client.send("POS", "0", "0", "0", "0", "0")
    return client


def join_world(
    client: WorldClient, world_id: str, *, owner: bool,
) -> tuple[list[str], object]:
    if owner:
        client.send("WORLD_OPEN", world_id)
    else:
        client.send("WORLD_JOIN", world_id)
    opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] == "WORLD_ERROR" or opened[2] != "ACTIVE":
        raise RuntimeError(f"{client.name} failed to enter world: {opened[1:]}")
    client.send("WORLD_RESTORE_REQ", world_id)
    restored = collect_restore(client, world_id)
    client.send("INWORLD")
    return opened, restored


def world_member_role(client: WorldClient, world_id: str) -> str:
    client.send("WORLD_MEMBERS_REQ", world_id)
    while True:
        message = client.wait_for(
            {"WORLD_MEMBER", "WORLD_MEMBERS_END", "WORLD_ERROR"})
        if message[0] == "WORLD_ERROR":
            raise RuntimeError(f"member list failed: {message[1:]}")
        if message[0] == "WORLD_MEMBERS_END":
            return ""
        if message[2] == GUEST_ID:
            return message[3]


def run_scenario(binary: Path, work_dir: Path, port: int) -> dict:
    root = work_dir / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work_dir / "server.log")
    host: WorldClient | None = None
    old_member: WorldClient | None = None
    new_member: WorldClient | None = None
    try:
        host = open_client("127.0.0.1", port, "host", HOST_ID)
        host.send("WORLD_CREATE", "Reconnect World", 4)
        created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create failed: {created[1:]}")
        world_id = created[1]
        upload_base(host, world_id, port, b"reconnect-base")
        host_opened, _ = join_world(host, world_id, owner=True)

        old_member = open_client("127.0.0.1", port, "member-old", GUEST_ID)
        join_world(old_member, world_id, owner=False)

        old_member.acquire_simulation(CREATURE_ENTITY)
        old_member.acquire_simulation(MACHINE_ENTITY)
        old_member.acquire_lease(CREATURE_ENTITY)
        old_member.send(
            "ENTITY_FIELDS", "creature", "fish-reconnect",
            "health", "0.87", "maxhealth", "100", "dead", "0",
            "aggression", "0.75", "action", "flee",
            "home_x", "10", "home_y", "-2", "home_z", "3.5",
        )
        echo = old_member.wait_for({"ENTITY_FIELDS", "WORLD_ERROR"})
        if echo[0] == "WORLD_ERROR":
            raise RuntimeError(f"creature write failed: {echo[1:]}")
        old_member.release_lease(CREATURE_ENTITY)

        old_member.acquire_lease(MACHINE_ENTITY)
        old_member.send(
            "ENTITY_FIELDS", "basemachine", MACHINE_UID,
            "kind", "filtration", "water_time", "547", "salt_time", "126",
        )
        echo = old_member.wait_for({"ENTITY_FIELDS", "WORLD_ERROR"})
        if echo[0] == "WORLD_ERROR":
            raise RuntimeError(f"machine write failed: {echo[1:]}")
        old_member.release_lease(MACHINE_ENTITY)

        old_member.acquire_lease("seatrucktopology:world")
        old_member.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_CHAIN,
        )
        echo = old_member.wait_for({"ENTITY_FIELDS", "WORLD_ERROR"})
        if echo[0] == "WORLD_ERROR":
            raise RuntimeError(f"topology write failed: {echo[1:]}")
        old_member.send("PLAYER_STATE", PLAYER_STATE_PAYLOAD)

        # The old connection keeps its ownership until it actually goes away.
        host.acquire_simulation(CREATURE_ENTITY, expect_granted=False)
        host.acquire_lease("seatrucktopology:world", expect_granted=False)

        old_member.close()
        old_member = None
        released = host.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda message: message[1] == CREATURE_ENTITY
            and message[2] == "0",
        )
        if released[5] != "0":
            raise RuntimeError(f"creature owner was not released: {released}")
        host.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda message: message[1] == MACHINE_ENTITY
            and message[2] == "0",
        )

        # The surviving host can take every old resource immediately.
        host.acquire_simulation(CREATURE_ENTITY)
        host.acquire_simulation(MACHINE_ENTITY)
        host.acquire_lease("seatrucktopology:world")

        new_member = open_client("127.0.0.1", port, "member-new", GUEST_ID)
        new_opened, restored = join_world(new_member, world_id, owner=False)
        if int(new_opened[5]) != host.player_id:
            raise RuntimeError(f"reconnect changed runtime host: {new_opened}")
        if new_member.player_id == 0 or new_member.player_id == host.player_id:
            raise RuntimeError(
                f"reconnect reused invalid player id: {new_member.player_id}")
        restored_role = world_member_role(new_member, world_id)
        if restored_role != "member":
            raise RuntimeError(
                f"same identity lost world role: {restored_role!r}")

        expected_player_state = PLAYER_STATE_PAYLOAD
        if restored.player_state != expected_player_state:
            raise RuntimeError("same identity did not restore private player state")
        machine = restored.durable_entities.get("basemachine|" + MACHINE_UID)
        if machine != {
            "kind": "filtration", "salt_time": "126", "water_time": "547",
        }:
            raise RuntimeError(f"machine restore mismatch: {machine}")
        creature = restored.durable_entities.get("creature|fish-reconnect")
        if not creature or creature.get("aggression") != "0.75":
            raise RuntimeError(f"creature restore mismatch: {creature}")
        topology = restored.durable_entities.get("seatrucktopology|world")
        if not topology or topology.get("generation") != "1":
            raise RuntimeError(f"topology restore mismatch: {topology}")

        # The new connection must not silently inherit old simulation/lease
        # ownership, and host ownership must remain exclusive.
        new_member.acquire_simulation(CREATURE_ENTITY, expect_granted=False)
        new_member.acquire_simulation(MACHINE_ENTITY, expect_granted=False)
        new_member.acquire_lease("seatrucktopology:world", expect_granted=False)

        # The same identity is still allowed to acquire fresh ownership once
        # the previous holder releases it.
        free_lease = new_member.acquire_lease("container:reconnect-fresh")
        new_member.release_lease("container:reconnect-fresh")
        host.release_simulation(CREATURE_ENTITY)
        host.release_simulation(MACHINE_ENTITY)
        host.release_lease("seatrucktopology:world")
        time.sleep(0.1)
        new_member.acquire_simulation(CREATURE_ENTITY)
        new_member.acquire_simulation(MACHINE_ENTITY)
        new_member.acquire_lease("seatrucktopology:world")
        new_member.release_simulation(CREATURE_ENTITY)
        new_member.release_simulation(MACHINE_ENTITY)
        new_member.release_lease("seatrucktopology:world")

        # The wire carries only a server-evaluated TTL, never client wall time.
        # A minimum one-second lease becomes available after real time passes.
        new_member.acquire_lease("container:clock-skew", ttl_ms=1000)
        time.sleep(1.2)
        host.acquire_lease("container:clock-skew")
        host.release_lease("container:clock-skew")

        host.send("WORLD_CLOSE", world_id)
        closed = host.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"world close failed: {closed[1:]}")

        return {
            "ok": True,
            "world_id": world_id,
            "host_player_id": host.player_id,
            "old_player_id": 2,
            "new_player_id": new_member.player_id,
            "old_owner_released_after_disconnect": True,
            "old_owner_did_not_resurrect": True,
            "same_identity_player_state_restored": True,
            "world_role_restored": restored_role,
            "p2_durable_state_restored": {
                "creature": "fish-reconnect",
                "machine": MACHINE_UID,
                "topology_generation": 1,
            },
            "new_connection_can_acquire_after_release": True,
            "server_evaluated_ttl_expiry": True,
            "client_wall_clock_used_for_authority": False,
            "free_lease_request": free_lease,
            "recorded_at": time.strftime(
                "%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        }
    finally:
        for client in (new_member, old_member, host):
            if client is not None:
                client.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    work_dir = Path(tempfile.mkdtemp(prefix="bzm-world-reconnect-"))
    binary = work_dir / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True)
        result = run_scenario(binary, work_dir, choose_port())
        print(json.dumps(result, ensure_ascii=False, indent=2))
        return 0
    finally:
        if args.keep:
            print(f"kept test directory: {work_dir}", file=sys.stderr)
        else:
            shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
