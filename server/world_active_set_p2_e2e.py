#!/usr/bin/env python3
"""Verify P2 basemachine restore and live delivery follow explicit active sets."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import shutil
import subprocess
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


MACHINE_A = "active-machine-a"
MACHINE_B = "active-machine-b"


def open_or_join(
    client: WorldClient, world_id: str, owner: bool, *,
    restore: bool = True,
) -> object | None:
    client.send("POS", "0", "0", "0", "0", "0")
    client.send("WORLD_OPEN" if owner else "WORLD_JOIN", world_id)
    opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] == "WORLD_ERROR":
        raise RuntimeError(f"{client.name}: world entry failed {opened}")
    if not restore:
        return None
    client.send("WORLD_RESTORE_REQ", world_id)
    return collect_restore(client, world_id)


def write_machine(
    client: WorldClient, uid: str, water: int,
) -> None:
    entity = "basemachine:" + uid
    client.acquire_simulation(entity)
    client.acquire_lease(entity)
    client.send(
        "ENTITY_FIELDS", "basemachine", uid,
        "kind", "filtration", "water_time", str(water),
    )
    echo = client.wait_for(
        {"ENTITY_FIELDS", "WORLD_ERROR"},
        predicate=lambda message: message[0] == "WORLD_ERROR"
        or (message[1] == str(client.player_id)
            and message[2] == "basemachine" and message[3] == uid),
    )
    if echo[0] == "WORLD_ERROR":
        raise RuntimeError(f"machine write failed: {echo}")


def run(binary: Path, work: Path, port: int) -> dict:
    root = work / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work / "server.log")
    host: WorldClient | None = None
    member: WorldClient | None = None
    try:
        host = WorldClient(
            "127.0.0.1", port, "host",
            "anon:00000000000000000000000000000051")
        host.send("WORLD_CREATE", "Active Set P2", 4)
        created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create failed: {created[1:]}")
        world_id = created[1]
        upload_base(host, world_id, port, b"active-set-p2")
        open_or_join(host, world_id, True)
        write_machine(host, MACHINE_A, 111)
        write_machine(host, MACHINE_B, 222)
        host.send("INWORLD")

        host.send("WORLD_CLOSE", world_id)
        closed = host.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"close failed: {closed}")
        # Discard catch-up envelopes queued by the previous INWORLD before
        # measuring the new session's restore set.
        host.pending.clear()

        # Reopen with only A active. B must remain pending until activated.
        open_or_join(host, world_id, True, restore=False)
        host.send("ENTITY_LOADED", "basemachine", MACHINE_A)
        host.send("WORLD_RESTORE_REQ", world_id)
        initial = collect_restore(host, world_id)
        host.send("INWORLD")
        if f"basemachine|{MACHINE_A}" not in initial.durable_entities:
            raise RuntimeError("active machine A missing after reopen")
        if f"basemachine|{MACHINE_B}" in initial.durable_entities:
            raise RuntimeError(
                "inactive machine B bypassed active-set restore: "
                f"{sorted(initial.durable_entities)}")
        host.send(
            "ENTITY_LOADED", "basemachine", MACHINE_A, MACHINE_B)
        activated = host.wait_for(
            {"WORLD_RESTORE_ENTITY"},
            predicate=lambda message: message[3] == "basemachine"
            and message[4] == MACHINE_B,
        )
        if "222" not in activated:
            raise RuntimeError(f"activated B did not receive current value: {activated}")

        member = WorldClient(
            "127.0.0.1", port, "member",
            "anon:00000000000000000000000000000052")
        open_or_join(member, world_id, False, restore=False)
        member.send("ENTITY_LOADED", "basemachine", MACHINE_A)
        member.send("WORLD_RESTORE_REQ", world_id)
        member_restore = collect_restore(member, world_id)
        member.send("INWORLD")
        if f"basemachine|{MACHINE_A}" not in member_restore.durable_entities:
            raise RuntimeError("member did not restore active machine A")
        if f"basemachine|{MACHINE_B}" in member_restore.durable_entities:
            raise RuntimeError("member restored inactive machine B")

        write_machine(host, MACHINE_B, 333)
        time.sleep(0.25)
        while True:
            message = member.connection.read_line(0.05)
            if message is None:
                break
            member.pending.append(message)
        leaked = [
            message for message in member.pending
            if message[0] == "ENTITY_FIELDS"
            and len(message) >= 4
            and message[2] == "basemachine"
            and message[3] == MACHINE_B
        ]
        if leaked:
            raise RuntimeError(f"inactive member received live machine B: {leaked}")

        member.send(
            "ENTITY_LOADED", "basemachine", MACHINE_A, MACHINE_B)
        caught_up = member.wait_for(
            {"WORLD_RESTORE_ENTITY"},
            predicate=lambda message: message[3] == "basemachine"
            and message[4] == MACHINE_B,
        )
        if "333" not in caught_up:
            raise RuntimeError(
                f"member activation did not materialize latest B: {caught_up}")

        host.send("WORLD_CLOSE", world_id)
        host.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        return {
            "ok": True,
            "world_id": world_id,
            "reopen_active_set": {
                "machine_a_restored": True,
                "inactive_machine_b_withheld": True,
                "activation_caught_up_to": 222,
            },
            "live_delivery": {
                "inactive_member_received_machine_b": False,
                "activation_caught_up_to": 333,
            },
            "recorded_at": dt.datetime.now(dt.timezone.utc).isoformat(),
        }
    finally:
        if member is not None:
            member.close()
        if host is not None:
            host.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    work = Path(tempfile.mkdtemp(prefix="bzm-active-set-p2-"))
    binary = work / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True)
        result = run(binary, work, choose_port())
        print(json.dumps(result, indent=2))
        return 0
    finally:
        if args.keep:
            print(f"kept test directory: {work}")
        else:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
